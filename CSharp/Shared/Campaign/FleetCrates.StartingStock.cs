using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Barotrauma;
using HarmonyLib;

namespace AIC.Components
{
    internal static partial class FleetCrates
    {
        private const string ProvisionsVersion = "aicstartingprovisions";
        private static readonly Dictionary<string,string[]> staples = new(StringComparer.OrdinalIgnoreCase)
        {
            ["rawplant"] = new[] { "halophytegrain", "banana" },
            ["rawfish"] = new[] { "ferrulusflesh", "tatterfishfillet" },
            ["basicfood"] = new[] { "halophytegrain_cooked", "ferrulusflesh_cooked" },
            ["luxuryfood"] = new[] { "potroast", "bananapudding" },
            ["goods_essentials"] = new[] { "antibleeding1", "weldingfueltank", "oxygentank" },
            ["goods_toolsequipment"] = new[] { "wrench", "screwdriver" },
            ["goods_mining"] = new[] { "chalcopyrite", "cassiterite" },
            ["security_weapons"] = new[] { "revolver", "rifle", "laserrevolver" },
            ["security_weaponammo"] = new[] { "revolverround", "riflebullet", "gloopcontainer" }
        };
        private sealed class OpeningStock
        {
            internal bool Finished;
            internal readonly Dictionary<Identifier,float> Baseline = new();
        }
        private static readonly ConditionalWeakTable<object,OpeningStock> openingStocks = new();
        private sealed record Repack(object Resource, ItemPrefab Source, ItemPrefab Staple, float Units, int Pieces);

        private static void InstallProvisions(Harmony harmony)
        {
            var manager = AccessTools.TypeByName("HomeAndHarbor.ResourceManager");
            harmony.Patch(manager.GetConstructors().Single(), postfix:new HarmonyMethod(typeof(FleetCrates), nameof(StartingResources)));
            harmony.Patch(AccessTools.Method(Items, "UpdateItemAmount", new[]{typeof(Identifier),typeof(float)}),
                prefix:new HarmonyMethod(typeof(FleetCrates), nameof(TrackConsumption)));
        }

        private static void ReduceOpeningStock(object resource, Identifier id, float delta)
        {
            if (delta < 0 && openingStocks.TryGetValue(resource, out var stock) && !stock.Finished &&
                stock.Baseline.TryGetValue(id, out float initial))
                stock.Baseline[id] = Math.Max(0, initial + delta);
        }

        private static void TrackConsumption(object __instance, Identifier prefabIdentifier, float amountToAdd)
        {
            if (amountToAdd >= 0 || !Packed(prefabIdentifier)) return;
            float physical = Math.Min(-amountToAdd, Ledger(__instance).GetValueOrDefault(prefabIdentifier)) * (float)Ratio.GetValue(__instance);
            if (physical <= 0) return;
            object manager = AccessTools.Field(Items, "Manager").GetValue(__instance);
            foreach (object r in (IEnumerable)AllResources.GetValue(manager))
                if (openingStocks.TryGetValue(r, out var stock) && !stock.Finished && stock.Baseline.ContainsKey(prefabIdentifier))
                    ReduceOpeningStock(r, prefabIdentifier, -physical / (float)Ratio.GetValue(r));
        }

        private static List<object> ProvisionResources(Location port, out object station)
        {
            // Refresh loose shelf reservations at the loaded outpost. Include read-only mirrors in
            // the conservation test even though warehouse transactions cannot edit those leaves.
            StationResources(port, out station);
            var manager = station == null ? null : ResourceManager.GetValue(station);
            return manager == null ? new() : ((IEnumerable)AllResources.GetValue(manager)).Cast<object>()
                .Where(Items.IsInstanceOfType).ToList();
        }

        private static void StartingResources(object __instance, XElement element)
        {
            var all = ((IEnumerable)AllResources.GetValue(__instance)).Cast<object>().Where(Items.IsInstanceOfType).ToList();
            BindStoredPieces(__instance, all, element);
            foreach (object resource in all)
            {
                var id = ((Prefab)ResourcePrefab.GetValue(resource)).Identifier;
                if (!staples.ContainsKey(id.Value)) continue;
                var stock = openingStocks.GetOrCreateValue(resource);
                XElement saved = element?.Elements().FirstOrDefault(x => (string)x.Attribute("identifier") == id.Value);
                stock.Finished = (bool?)saved?.Attribute(ProvisionsVersion) == true;
                if (stock.Finished) continue;
                if (saved?.Attribute(ProvisionsVersion) != null)
                {
                    foreach (var entry in saved.Elements("AICOpeningStock"))
                        if ((string)entry.Attribute("id") is string key && (float?)entry.Attribute("units") is float units && units > 0)
                            stock.Baseline[key.ToIdentifier()] = units;
                }
                else foreach (var (key, units) in Ledger(resource)) stock.Baseline[key] = units;
            }
            if (element != null) return;
            var plan = PlanProvisions(all, wholePieces:false);
            ApplyPlan(plan);
            FinishProvisions(all);
        }

        private static void SaveProvisions(object resource, XElement element)
        {
            if (!openingStocks.TryGetValue(resource, out var stock)) return;
            element.SetAttributeValue(ProvisionsVersion, stock.Finished);
            if (!stock.Finished)
                foreach (var (id, units) in stock.Baseline)
                    if (units > 0) element.Add(new XElement("AICOpeningStock", new XAttribute("id", id), new XAttribute("units", units)));
        }

        private static void FinishProvisions(List<object> all)
        {
            foreach (var resource in all)
                if (openingStocks.TryGetValue(resource, out var stock)) { stock.Finished = true; stock.Baseline.Clear(); }
        }

        private static List<Repack> PlanProvisions(List<object> all, bool wholePieces)
        {
            var result = new List<Repack>();
            var assigned = new HashSet<Identifier>();
            var overlapping = new Dictionary<ItemPrefab,object[]>();
            object[] Mirrors(ItemPrefab p)
            {
                if (!overlapping.TryGetValue(p, out var mirrors))
                    overlapping.Add(p, mirrors = all.Where(r => Ledger(r).ContainsKey(p.Identifier) ||
                        (bool)Belongs.Invoke(r, new object[] { p })).ToArray());
                return mirrors;
            }
            foreach (var resource in all)
            {
                if (!openingStocks.TryGetValue(resource, out var old) || old.Finished || (bool)ReadOnly.GetValue(resource)) continue;
                string category = ((Prefab)ResourcePrefab.GetValue(resource)).Identifier.Value;
                if (!staples.TryGetValue(category, out var choices)) continue;
                var ledger = Ledger(resource);
                // Respect faction/biome variants selected by the native resource generator.
                var applicable = new HashSet<ItemPrefab>();
                foreach (object rule in (IEnumerable)AccessTools.Method(Items, "GetApplicableGeneratedItems").Invoke(resource, null))
                {
                    var r = rule.GetType();
                    var pattern = (Identifier)AccessTools.Property(r, "Identifier").GetValue(rule);
                    var except = (Identifier)AccessTools.Property(r, "ExcludedItem").GetValue(rule);
                    applicable.UnionWith((IEnumerable<ItemPrefab>)Match.Invoke(null, new object[] { pattern, except }));
                }
                var destinations = choices.Select(id => ItemPrefab.Prefabs.TryGet(id.ToIdentifier(), out var p) ? p : null)
                    .Where(p => p != null && applicable.Contains(p) && PackSize(p) > 1).ToArray();
                if (destinations.Length == 0) continue;
                foreach (var (key, baseline) in old.Baseline.OrderBy(x => x.Key.Value, StringComparer.Ordinal))
                {
                    if (baseline <= 0 || !ItemPrefab.Prefabs.TryGet(key, out var source) || !applicable.Contains(source) ||
                        PackSize(source) <= 1 || destinations.Contains(source) || assigned.Contains(key)) continue;
                    var mirrors = Mirrors(source);
                    // Different mirrored leaves can mean different security, medical or production values.
                    var dest = destinations.FirstOrDefault(p => Mirrors(p).SequenceEqual(mirrors));
                    if (dest == null || mirrors.Any(r => (bool)ReadOnly.GetValue(r))) continue;
                    float ratio = PhysicalRatio(resource, source);
                    float available = Math.Min(baseline, TradeableUnits(resource, source, ledger.GetValueOrDefault(key)));
                    // A stale mirror is skipped. Calling the native updater would otherwise also repair that mirror.
                    if (mirrors.Any(r => Math.Abs(Ledger(r).GetValueOrDefault(key) * PhysicalRatio(r, source) -
                            ledger.GetValueOrDefault(key) * ratio) > .0001 ||
                        Math.Abs(Ledger(r).GetValueOrDefault(dest.Identifier) * PhysicalRatio(r, dest) -
                            ledger.GetValueOrDefault(dest.Identifier) * ratio) > .0001)) continue;
                    int count = Pieces(available, ratio);
                    float units = wholePieces ? count / ratio : available;
                    if (units <= 0) continue;
                    result.Add(new Repack(resource, source, dest, units, count));
                    assigned.Add(key);
                }
            }
            return result;
        }

        private static void ApplyPlan(List<Repack> plan)
        {
            foreach (var move in plan)
            {
                UpdateItem.Invoke(move.Resource, new object[]{move.Source, -move.Units});
                UpdateItem.Invoke(move.Resource, new object[]{move.Staple, move.Units});
            }
        }

        private static string Signature(Location port, List<Repack> plan)
        {
            if (plan.Count == 0) return "";
            var text = new StringBuilder().Append(port.LocationIndex);
            foreach (var p in plan)
                text.Append('|').Append(((Prefab)ResourcePrefab.GetValue(p.Resource)).Identifier.Value).Append('/')
                    .Append(p.Source.Identifier.Value).Append('/').Append(p.Staple.Identifier.Value).Append('/').Append(p.Pieces)
                    .Append('/').Append(p.Units.ToString("R",CultureInfo.InvariantCulture));
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
        }

        internal static Dictionary<Identifier,int> PreviewLegacyProvisions(Location port, out string token)
        {
            var all = ProvisionResources(port, out _);
            var plan = PlanProvisions(all, wholePieces:true);
            token = Signature(port, plan);
            var delta = new Dictionary<Identifier,int>();
            foreach (var p in plan)
            {
                delta[p.Source.Identifier] = delta.GetValueOrDefault(p.Source.Identifier) - p.Pieces;
                delta[p.Staple.Identifier] = delta.GetValueOrDefault(p.Staple.Identifier) + p.Pieces;
            }
            return delta;
        }

        internal static bool ApplyLegacyProvisions(Location port, string token)
        {
            if (GameMain.NetworkMember?.IsClient == true || string.IsNullOrEmpty(token)) return false;
            var all = ProvisionResources(port, out var station);
            var plan = PlanProvisions(all, wholePieces:true);
            if (token != Signature(port, plan)) return false;
            ApplyPlan(plan);
            FinishProvisions(all);
#if SERVER
            if (GameMain.Server != null) AccessTools.Method(StationData, "ServerWriteResources").Invoke(station, new object[] { false });
#endif
            return true;
        }
    }
}
