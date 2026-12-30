using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Barotrauma;
using HarmonyLib;

namespace AIC.Components
{
    internal sealed record RecoveryLot(string Source, string Template, string Route, int Draw, int Points, int Slots);

    internal sealed class FleetWreck
    {
        internal string Id, Name, Model, Template, Route;
        internal string HullModelKey;
        internal int Points, Draws, ReportedValue;
        internal readonly Dictionary<string, int> Cargo = new(StringComparer.Ordinal);
        internal int Value => ReportedValue >= 0 ? ReportedValue : Points + Cargo.Sum(e => FleetWrecks.UnitCost(e.Key) * e.Value);
    }

    internal static partial class FleetWrecks
    {
        private static readonly ConditionalWeakTable<Map, List<FleetWreck>> records = new();
        private static List<FleetWreck> Records(Map map) => records.GetOrCreateValue(map);
        private static bool Client => GameMain.NetworkMember?.IsClient == true;
        internal static IEnumerable<FleetWreck> Active(Map map) => map == null ? Enumerable.Empty<FleetWreck>() :
            Records(map).Where(w => w.Value > 0);

        internal static IEnumerable<FleetWreck> OnRoute(LocationConnection connection)
        {
            var map = RelayCampaign.Map;
            return connection?.LevelData == null || map == null ? Enumerable.Empty<FleetWreck>() :
                Records(map).Where(w => w.Route == connection.LevelData.Seed && w.Value > 0);
        }

        internal static XElement Save(Map map)
        {
            if (!Client) CaptureLoot();
            return Serialize(map, false);
        }

        internal static XElement Summary(Map map) => Serialize(map, true);

        private static XElement Serialize(Map map, bool summary)
        {
            var xml = new XElement("aicWrecks");
            if (map == null) return xml;
            foreach (var w in Records(map))
            {
                var e = new XElement("wreck", new XAttribute("id", w.Id), new XAttribute("route", w.Route),
                    new XAttribute("name", w.Name), new XAttribute("model", w.Model), new XAttribute("template", w.Template));
                if (w.HullModelKey != null) e.SetAttributeValue("hullmodelkey", w.HullModelKey);
                if (summary) e.SetAttributeValue("value", w.Value);
                else
                {
                    e.SetAttributeValue("points", w.Points);
                    e.SetAttributeValue("draws", w.Draws);
                    foreach (var item in w.Cargo)
                        e.Add(new XElement("item", new XAttribute("id", item.Key), new XAttribute("n", item.Value)));
                }
                xml.Add(e);
            }
            return xml;
        }

        internal static void Load(Map map, XElement xml)
        {
            if (map == null) return;
            var list = Records(map);
            list.Clear();
            foreach (var e in xml?.Elements("wreck") ?? Enumerable.Empty<XElement>())
            {
                var w = new FleetWreck { Id = (string)e.Attribute("id"), Route = (string)e.Attribute("route"),
                    Name = (string)e.Attribute("name") ?? "", Model = (string)e.Attribute("model") ?? "",
                    HullModelKey = (string)e.Attribute("hullmodelkey"),
                    Template = (string)e.Attribute("template") ?? "", Points = Math.Max(0, e.GetAttributeInt("points", 0)),
                    Draws = e.GetAttributeInt("draws", 0), ReportedValue = e.GetAttributeInt("value", -1) };
                if (string.IsNullOrEmpty(w.Id) || string.IsNullOrEmpty(w.Route) || list.Any(s => s.Id == w.Id)) continue;
                foreach (var item in e.Elements("item"))
                {
                    string key = (string)item.Attribute("id");
                    int n = item.GetAttributeInt("n", 0);
                    if (!string.IsNullOrEmpty(key) && n > 0) w.Cargo[key] = n;
                }
                list.Add(w);
            }
        }

        internal static void Lose(LocationConnection connection, FleetRecord ship)
        {
            var goods = new Dictionary<string, int>(ship.Cargo, StringComparer.OrdinalIgnoreCase);
            foreach (var (item, count) in ship.RetailStock)
                goods[item] = goods.GetValueOrDefault(item) + count;
            // Bulk freight contributes to the wreck's finite salvage budget. Only named physical goods
            // above can be recovered as exact items, including the unsold retail stock.
            int points = ship.Recovery.Sum(lot => lot.Points) +
                ship.BulkCargo.Sum(lot => FleetMarkets.BulkWreckValue(lot)) +
                ship.BoxedCargo.Sum(pair => pair.Value * UnitCost(pair.Key));
            Lose(connection, ship.Id, ship.Name, ship.Model, goods, points, ship.ModelKey ?? "");
        }

        internal static void Lose(LocationConnection connection, string id, string name, string model, IReadOnlyDictionary<string,int> cargo,
            int recoveredHullPoints = 0, string modelKey = null)
        {
            var map = RelayCampaign.Map;
            if (Client || map == null || connection?.LevelData == null || string.IsNullOrEmpty(id) || Records(map).Any(w => w.Id == id)) return;
            var original = modelKey == null ? null : FleetModels.FileFor(model, modelKey);
            var exact = MatchingWreck(model, original);
            string template = SelectTemplate(exact);
            var w = new FleetWreck { Id = id, Route = connection.LevelData.Seed, Name = name ?? model ?? "Wreck",
                HullModelKey = original == null ? null : modelKey,
                Model = model ?? "", Template = template, ReportedValue = -1,
                Points = 35 + 4 * Containers(template).Count + Math.Abs(ToolBox.StringToInt(id) % 16) + Math.Max(0, recoveredHullPoints) };
            if (cargo != null) foreach (var pair in cargo)
                if (pair.Value > 0) w.Cargo[pair.Key] = pair.Value;
            Records(map).Add(w);
            FleetCampaign.Changed();
        }

        internal static int UnitCost(string item)
        {
            if (!ItemPrefab.Prefabs.TryGet(item.ToIdentifier(), out var prefab)) return 5;
            return Math.Clamp((prefab.GetMinPrice() ?? 60) / 15, 2, 35);
        }

        internal static void Step(Map map)
        {
            if (map == null || Client) return;
            CaptureLoot();
            var wrecks = Records(map);
            foreach (var w in wrecks)
            {
                if (IsAtSite(w)) continue;
                int erosion = Math.Max(2, (int)Math.Ceiling(w.Value * 0.06));
                int fromStructure = Math.Min(w.Points, erosion);
                w.Points -= fromStructure;
                erosion -= fromStructure;
                foreach (var item in w.Cargo.Keys.OrderBy(id => id, StringComparer.Ordinal).ToArray())
                {
                    if (erosion <= 0) break;
                    int unit = UnitCost(item);
                    int n = Math.Min(w.Cargo[item], (erosion + unit - 1) / unit);
                    Remove(w.Cargo, item, n);
                    erosion -= unit * n;
                }
            }
            wrecks.RemoveAll(w => w.Value <= 0 && !IsAtSite(w));
        }

        private static void Remove(Dictionary<string,int> cargo, string id, int n)
        {
            int left = cargo[id] - n;
            if (left <= 0) cargo.Remove(id);
            else cargo[id] = left;
        }

        private static int TransferCargo(FleetWreck w, int budget, ref int maxItems, IDictionary<string,int> cargo)
        {
            int used = 0;
            foreach (string id in w.Cargo.Keys.OrderBy(id => id, StringComparer.Ordinal).ToArray())
            {
                int unit = UnitCost(id);
                int n = Math.Min(maxItems, Math.Min(w.Cargo[id], (budget - used) / unit));
                if (n <= 0) continue;
                cargo.TryGetValue(id, out int old);
                cargo[id] = old + n;
                Remove(w.Cargo, id, n);
                maxItems -= n;
                used += n * unit;
            }
            return used;
        }

        internal static void Lift(FleetRecord ship, FleetWreck w, int budget)
        {
            if (Client || w == null || budget <= 0) return;
            int slots = Math.Max(0, ship.Capacity - ship.Occupied);
            var site = sites.Find(s => s.Record == w && !s.Hull.Removed);
            if (site != null)
            {
                LiftAtSite(ship, site, budget, slots);
                return;
            }
            budget -= TransferCargo(w, budget, ref slots, ship.Cargo);
            if (slots == 0 || budget <= 0 || w.Points == 0) return;
            var pool = Pool(w);
            if (pool.Count == 0) return;
            int minimum = pool.Min(p => p.Price);
            int points = (int)Math.Min((long)minimum * slots, Math.Min(w.Points, budget));
            if (points < minimum) return;
            // Even a run of the cheapest possible draws will fit. Other salvagers start after this reserved range.
            int reserved = points / minimum;
            ship.Recovery.Add(new RecoveryLot(w.Id, w.Template, w.Route, w.Draws, points, reserved));
            w.Draws += reserved;
            w.Points -= points;
        }

        internal static void Unpack(FleetRecord ship)
        {
            if (Client || ship == null || ship.Recovery.Count == 0) return;
            foreach (var lot in ship.Recovery)
            {
                var source = new FleetWreck { Id = lot.Source, Template = lot.Template, Route = lot.Route,
                    Points = lot.Points, Draws = lot.Draw };
                Draw(source, lot.Points, lot.Slots, ship.Cargo);
            }
            ship.Recovery.Clear();
            FleetCampaign.Changed();
        }
    }
}

