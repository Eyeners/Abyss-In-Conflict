using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Barotrauma;
using System.Collections;
using HarmonyLib;

namespace AIC.Components
{
    internal static partial class FleetCrates
    {
        private const string SaveVersion = "aicfreightversion";
        private static readonly FieldInfo Stock = AccessTools.Field(Items, "itemAmountsByIdentifier");
        private static readonly MethodInfo Belongs = AccessTools.Method(Items, "BelongsIn");
        private static readonly MethodInfo Valid = AccessTools.Method(Items, "IsValidResourceItem");
        private static readonly MethodInfo CountLoaded = AccessTools.Method(Items, "CountItemsInLoadedOutpost");
        private static readonly MethodInfo SyncLoadedFuel = AccessTools.Method(Items, "SyncWithLoadedOutpostItems");
        private static readonly ConditionalWeakTable<Item,Item> depositedRods = new();
        [ThreadStatic] private static HashSet<Item> movingShelfGoods;
        private static readonly FieldInfo ResourcePrefab = AccessTools.Field(Items, "Prefab");
        [ThreadStatic] private static object filtering;
        private sealed class Stocktake
        {
            internal WeakReference<Submarine> Outpost;
            internal readonly Dictionary<Identifier,int> Pieces = new();
            internal bool Initialized;
        }
        private static readonly ConditionalWeakTable<object,Stocktake> lastCounts = new();
        private static Stocktake LastCount(object resource, Submarine outpost)
        {
            var counts = lastCounts.GetOrCreateValue(resource);
            if (counts.Outpost == null || !counts.Outpost.TryGetTarget(out var current) || current != outpost)
            {
                counts.Outpost = new WeakReference<Submarine>(outpost);
                counts.Initialized = false;
            }
            return counts;
        }

        private sealed record CargoRule(bool Accepts);
        private static readonly ConditionalWeakTable<object,CargoRule> rules = new();

        private static bool CountsCargo(object resource)
        {
            if (!catalogReady) ReadCatalog();
            var rule = rules.GetValue(ResourcePrefab.GetValue(resource), _ => new CargoRule(cargo.Any(id =>
                ItemPrefab.Prefabs.TryGet(id, out var goods) && PackSize(goods) > 1 &&
                (bool)Belongs.Invoke(resource, new object[] { goods }))));
            return rule.Accepts || Ledger(resource).Keys.Any(Packed);
        }

        internal static void Install(Harmony harmony)
        {
            void Patch(MethodBase method, string pre = null, string post = null, string final = null) => harmony.Patch(method,
                prefix: pre == null ? null : new HarmonyMethod(typeof(FleetCrates), pre),
                postfix: post == null ? null : new HarmonyMethod(typeof(FleetCrates), post),
                finalizer: final == null ? null : new HarmonyMethod(typeof(FleetCrates), final));
            Patch(Items.GetConstructors().Single(), post:nameof(ReadVersion));
            Patch(AccessTools.Method(Items, "Save"), post:nameof(WriteVersion));
            Patch(AccessTools.Method(Items, "SetItemsToMatchResources"), nameof(BeforePush), final:nameof(Restore));
            Patch(AccessTools.Method(Items, "SetResourceToMatchItems"), nameof(BeforePull), final:nameof(Restore));
            Patch(AccessTools.Method(Items, "GetOutpostItems"), post:nameof(FilterNative));
            Patch(AccessTools.Method(Items, "OnOutpostExitedResourceSpecific"), post:nameof(AfterExit));
            Patch(CountLoaded, nameof(CountAtStation));
            Patch(AccessTools.Constructor(typeof(Item), new[] { typeof(Microsoft.Xna.Framework.Rectangle), typeof(ItemPrefab),
                typeof(Submarine), typeof(bool), typeof(ushort) }), post:nameof(RememberFactoryItem));
            InstallHarvest(harmony);
            InstallProvisions(harmony);
#if CLIENT
            harmony.Patch(AccessTools.Method(typeof(Inventory), "DrawSlot"),
                postfix:new HarmonyMethod(typeof(AICFreightManifest), nameof(AICFreightManifest.DrawSlot)));
            harmony.Patch(AccessTools.Method(typeof(Item), "ReadSpawnData"),
                postfix:new HarmonyMethod(typeof(AICFreightManifest), nameof(AICFreightManifest.ReadSpawn)));
#endif
        }

        private static Dictionary<Identifier,float> Ledger(object resource) =>
            (Dictionary<Identifier,float>)Stock.GetValue(resource);

        private static bool Packed(Identifier id) => ItemPrefab.Prefabs.TryGet(id, out var item) && PackSize(item) > 1;

        private static void ReadVersion(object __instance, XElement element)
        {
            if (element == null) return;
            if (element.Element("AICStoredItems") is { } savedItems)
                loadedItemsByResource.AddOrUpdate(__instance, new XElement(savedItems));
            // These products used the DLC's individual item counts before their first
            // packed-storage save. Keep the same withdrawable quantity on upgrade.
            if (element.Attribute(SaveVersion) != null && element.Attribute("aicworkstationboxes") == null)
            {
                if (!catalogReady) ReadCatalog();
                var previous = Ledger(__instance);
                foreach (var id in previous.Keys.Where(workshopProducts.Contains).ToArray()) previous[id] /= BoxSize;
            }
            foreach (var data in element.Elements("AICFreightShelf"))
            {
                Identifier id = ((string)data.Attribute("item") ?? "").ToIdentifier();
                if (!id.IsEmpty && int.TryParse((string)data.Attribute("pieces"), out int count) && count > 0)
                    lastCounts.GetOrCreateValue(__instance).Pieces[id] = count;
            }
            if ((int?)element.Attribute(SaveVersion) >= 2) return;
            var migration = legacy.GetOrCreateValue(__instance);
            foreach (var saved in element.Elements("AICFreightAbsorbed"))
            {
                Identifier id = ((string)saved.Attribute("item") ?? "").ToIdentifier();
                if (!id.IsEmpty && int.TryParse((string)saved.Attribute("pieces"), out int count) && count > 0)
                    migration.Pieces[id] = count;
            }
            if (element.Attribute(SaveVersion) != null) return;
            var ledger = Ledger(__instance);
            foreach (var id in ledger.Keys.Where(Packed).ToArray()) ledger[id] /= BoxSize;
        }

        private static void WriteVersion(object __instance, XElement __result)
        {
            WriteStoredPieces(__instance, __result);
            SaveProvisions(__instance, __result);
            __result.SetAttributeValue("aicworkstationboxes", 1);
            bool pending = legacy.TryGetValue(__instance, out var migration);
            __result.SetAttributeValue(SaveVersion, pending ? 1 : 2);
            if (pending)
                foreach (var (id, count) in migration.Pieces)
                    __result.Add(new XElement("AICFreightAbsorbed", new XAttribute("item", id), new XAttribute("pieces", count)));
            if (lastCounts.TryGetValue(__instance, out var state))
                foreach (var (id, count) in state.Pieces)
                    __result.Add(new XElement("AICFreightShelf", new XAttribute("item", id), new XAttribute("pieces", count)));
        }

        // Temporarily hide only the boxed commodities from the vanilla item synchronizer. Reactors,
        // construction materials and other unboxed resources still run the original code.
        private sealed class Mask
        {
            internal readonly object Previous = filtering;
            internal readonly Dictionary<Identifier,float> Amounts;
            internal Mask(object resource)
            {
                var ledger = Ledger(resource);
                Amounts = ledger.Where(x => Packed(x.Key)).ToDictionary(x => x.Key, x => x.Value);
                foreach (var id in Amounts.Keys) ledger.Remove(id);
                filtering = resource;
            }
        }

        private static void Restore(object __instance, Mask __state)
        {
            if (__state == null) return;
            var ledger = Ledger(__instance);
            foreach (var (id, value) in __state.Amounts) ledger[id] = value;
            filtering = __state.Previous;
        }

        private static void FilterNative(object __instance, ref IEnumerable<Item> __result)
        {
            if (IsReactorFuelResource(__instance))
                __result = __result.Where(i => !i.IsInRemoveQueue || !depositedRods.TryGetValue(i, out _));
            if (ReferenceEquals(filtering, __instance))
                __result = __result.Where(i => i.Prefab != Prefab && PackSize(i.Prefab) <= 1);
        }

        private static bool IsReactorFuelResource(object resource)
        {
            var id = ((Prefab)ResourcePrefab.GetValue(resource)).Identifier;
            return id == "basicfuel" || id == "advancedfuel" || id == "superfuel";
        }

        private sealed class LegacyStation { internal readonly Dictionary<Identifier,int> Pieces = new(); }
        private static readonly ConditionalWeakTable<object,LegacyStation> legacy = new();
        private static readonly Identifier External = "aic_privatefreight".ToIdentifier();
        internal static void MarkWithdrawn(Item item)
        {
            if (item != null && !item.HasTag(External)) item.AddTag(External);
        }

        // Loose shelf stock remains on the shelf. Only its change since the previous physical
        // stocktake is added to the ledger, preserving all off-screen production and trade.
        private static void StocktakeRoom(object resource, Submarine outpost, bool entering)
        {
            var last = LastCount(resource, outpost);
            var ledger = Ledger(resource);
            var counts = new Dictionary<Identifier,int>();
            var accepts = new Dictionary<ItemPrefab,bool>();
            bool upgrading = legacy.TryGetValue(resource, out var migration);
            bool Accepts(ItemPrefab goods)
            {
                if (!accepts.TryGetValue(goods, out bool included))
                    accepts.Add(goods, included = PackSize(goods) > 1 && (ledger.ContainsKey(goods.Identifier) ||
                        (bool)Belongs.Invoke(resource, new object[] { goods })));
                return included;
            }
            if (stockByResource.TryGetValue(resource, out var stored))
                foreach (var (id, pieces) in stored.Items)
                    if (pieces.Count > 0 && ItemPrefab.Prefabs.TryGet(id, out var goods) && Accepts(goods))
                        counts[id] = pieces.Count;
            foreach (var item in outpost.GetItems(false))
            {
                if (item.Submarine != outpost || item.Removed || item.HasTag(External) ||
                    item.GetRootInventoryOwner() is Character || item.RootContainer is { } root && root.Submarine != outpost ||
                    movingShelfGoods?.Contains(item) == true || Entity.Spawner?.IsInRemoveQueue(item) == true) continue;
                var goods = item.Prefab;
                if (goods == Prefab)
                {
                    if (!TryRead(item, out goods, out int pieces) || !Accepts(goods)) continue;
                    // v1's generated warehouse crates were flagged as outpost supplies. The ledger already owns
                    // their contents. Remove only this projection. Unattributed/player property is left in place.
                    int projected = upgrading ? migration.Pieces.GetValueOrDefault(goods.Identifier) : 0;
                    if (upgrading && !item.HasTag(StationHarvest) && item.SpawnedInNonPlayerOutpostOrSubmarine &&
                        (string.IsNullOrEmpty(item.OriginalLocationSeed) || item.OriginalLocationSeed == Level.Loaded?.LevelData?.Seed) &&
                        Pieces(ledger.GetValueOrDefault(goods.Identifier), PhysicalRatio(resource, goods)) - projected >= pieces && Entity.Spawner != null)
                    {
                        Entity.Spawner.AddEntityToRemoveQueue(item);
                        migration.Pieces[goods.Identifier] = projected + pieces;
                    }
                    else counts[goods.Identifier] = counts.GetValueOrDefault(goods.Identifier) + pieces;
                    continue;
                }
                if (Accepts(goods) && (bool)Valid.Invoke(resource, new object[] { item }))
                    counts[goods.Identifier] = counts.GetValueOrDefault(goods.Identifier) + 1;
            }
            foreach (var id in last.Pieces.Keys.Union(counts.Keys).ToArray())
            {
                int observed = counts.GetValueOrDefault(id);
                float ratio = PhysicalRatio(resource, ItemPrefab.Prefabs[id]);
                float prior = ledger.GetValueOrDefault(id);
                int shown = last.Pieces.GetValueOrDefault(id);
                if (!last.Initialized)
                {
                    // The saved physical baseline can exceed the current ledger after an off-screen shift.
                    // Legacy fixtures with no baseline may already be represented in the ledger as well.
                    if (entering || upgrading) shown = Math.Max(shown, Pieces(prior, ratio));
                    shown = Math.Min(shown, observed);
                }
                if (observed != shown)
                {
                    float delta = (observed - shown) / ratio;
                    if (movingShelfGoods == null) ReduceOpeningStock(resource, id, delta);
                    ledger[id] = Math.Max(0f, prior + delta);
                }
            }
            last.Pieces.Clear();
            foreach (var pair in counts) last.Pieces.Add(pair.Key, pair.Value);
            last.Initialized = true;
        }

        // The first push can precede entity restoration. Keep checking the loaded room until
        // its actual end-of-round exit, including across manual saves at a different outpost.
        private static void AfterExit(object __instance, Submarine outpost)
        {
            if (outpost != null && lastCounts.TryGetValue(__instance, out var sighting) && sighting.Initialized &&
                sighting.Outpost?.TryGetTarget(out var seen) == true && seen == outpost)
                legacy.Remove(__instance);
        }

        private static void BeforePull(object __instance, Submarine outpost, out Mask __state)
        {
            __state = null;
            if (!CountsCargo(__instance)) return;
            StocktakeRoom(__instance, outpost, false);
            __state = new Mask(__instance);
        }

        private static void BeforePush(object __instance, Submarine outpost, out Mask __state)
        {
            __state = null;
            if (!CountsCargo(__instance)) return;
            StocktakeRoom(__instance, outpost, true);
            __state = new Mask(__instance);
        }

        private static bool CountAtStation(object __instance, Identifier identifierOrTag, ref float __result)
        {
            if (!Level.IsLoadedOutpost || identifierOrTag.IsEmpty || filtering == __instance) return true;
            var matched = (IEnumerable<ItemPrefab>)Match.Invoke(null, new object[] { identifierOrTag, Identifier.Empty });
            var matches = matched.ToArray();
            var boxed = matches.Where(p => PackSize(p) > 1).ToArray();
            if (boxed.Length == 0) return true;
            object manager = AccessTools.Field(__instance.GetType(), "Manager").GetValue(__instance);
            var sub = (Submarine)AccessTools.Method(manager.GetType(), "GetLoadedOutpost").Invoke(manager, null);
            if (sub == null) return true;
            __result = boxed.Sum(p => Ledger(__instance).GetValueOrDefault(p.Identifier));
            if (matches.Length > boxed.Length)
            {
                var previous = filtering;
                filtering = __instance;
                try { __result += (float)CountLoaded.Invoke(__instance, new object[] { identifierOrTag }); }
                finally { filtering = previous; }
            }
            return false;
        }
    }
}
