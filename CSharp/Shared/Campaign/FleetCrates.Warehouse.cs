using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Barotrauma;
using HarmonyLib;

namespace AIC.Components
{
    internal static partial class FleetCrates
    {
        private static readonly Type StationData = AccessTools.TypeByName("HomeAndHarbor.PersistentOutpostData");
        private static readonly Type BaseResource = AccessTools.TypeByName("HomeAndHarbor.Resource");
        private static readonly MethodInfo FindStation = AccessTools.Method(StationData, "GetPersistentOutpostData", new[] { typeof(Location) });
        private static readonly PropertyInfo ResourceManager = AccessTools.Property(StationData, "ResourceManager");
        private static readonly PropertyInfo AllResources = AccessTools.Property(AccessTools.TypeByName("HomeAndHarbor.ResourceManager"), "Resources");
        private static readonly PropertyInfo ReadOnly = AccessTools.Property(BaseResource, "IsReadonly");
        private static readonly PropertyInfo Amount = AccessTools.Property(BaseResource, "Amount");
        private static readonly PropertyInfo Upper = AccessTools.Property(BaseResource, "MaxAmount");
        private static readonly PropertyInfo Lower = AccessTools.Property(BaseResource, "MinAmount");
        private static readonly MethodInfo UpdateItem = AccessTools.Method(Items, "UpdateItemAmount", new[] { typeof(ItemPrefab), typeof(float) });
        private static Location lastPackedStockLocation;
        private static double nextPackedStockRefresh;

        private static int Pieces(float amount, float ratio) =>
            (int)Math.Clamp(Math.Floor(amount * (double)ratio + .00001d), 0, int.MaxValue);

        private static List<object> StationResources(Location location, out object station)
        {
            station = location == null ? null : FindStation.Invoke(null, new object[] { location });
            object manager = station == null ? null : ResourceManager.GetValue(station);
            var resources = manager == null ? new List<object>() : ((IEnumerable)AllResources.GetValue(manager)).Cast<object>()
                .Where(r => Items.IsInstanceOfType(r) && !(bool)ReadOnly.GetValue(r)).ToList();
            if (GameMain.NetworkMember?.IsClient != true && Level.IsLoadedOutpost && Level.Loaded.StartLocation == location &&
                Level.Loaded.StartOutpost is { } sub)
                foreach (var resource in resources)
                    if (CountsCargo(resource)) StocktakeRoom(resource, sub, true);
            return resources;
        }

        internal static void RefreshLoadedPackedStock(Location location)
        {
            if (GameMain.NetworkMember?.IsClient == true || location == null || !Level.IsLoadedOutpost ||
                Level.Loaded?.StartLocation != location) return;

            double now = Timing.TotalTime;
            if (lastPackedStockLocation == location && now < nextPackedStockRefresh) return;

            // Security is a live variable resource, so its getter may run many times per frame.
            // Stocktake the loaded station at most once per second instead of rescanning every item
            // resource and every station item for each security calculation.
            lastPackedStockLocation = location;
            nextPackedStockRefresh = now + 1.0;
            _ = StationResources(location, out _);
        }

        private static int Available(object resource, Identifier id, float amount, float ratio)
        {
            int held = lastCounts.TryGetValue(resource, out var prior) ? prior.Pieces.GetValueOrDefault(id) : 0;
            return Math.Max(0, Pieces(amount, ratio) - held);
        }

        internal static float TradeableUnits(object resource, ItemPrefab goods, float amount)
        {
            if (PackSize(goods) <= 1 || !lastCounts.TryGetValue(resource, out var prior)) return amount;
            return Math.Max(0, amount - prior.Pieces.GetValueOrDefault(goods.Identifier) / PhysicalRatio(resource, goods));
        }

        internal static Dictionary<Identifier,int> FungibleWarehouseStock(Location location)
        {
            var stock = new Dictionary<Identifier,int>();
            foreach (object resource in StationResources(location, out _))
                foreach (var (id, amount) in Ledger(resource))
                    if (Packed(id))
                    {
                        int count = Available(resource, id, amount, PhysicalRatio(resource, ItemPrefab.Prefabs[id]));
                        // Multiple resources can mirror the same stock. They refer to the very same pieces.
                        stock[id] = stock.TryGetValue(id, out int existing) ? Math.Min(count, existing) : count;
                    }
            return stock.Where(pair => pair.Value > 0).ToDictionary(pair => pair.Key, pair => pair.Value);
        }

        internal static bool ChangeWarehouseStock(Location location, ItemPrefab item, int delta) =>
            item != null && ChangeWarehouseStock(location, new Dictionary<Identifier,int> { [item.Identifier] = delta });

        internal static bool ChangeWarehouseStock(Location location, IReadOnlyDictionary<Identifier,int> changes,
            Func<bool> beforeCommit = null)
        {
            if (GameMain.NetworkMember?.IsClient == true || changes == null) return false;
            var resources = StationResources(location, out var station);
            var adjustments = new List<(object Resource, ItemPrefab Goods, float Units)>();
            var totals = new Dictionary<object,double>();
            foreach (var (id, pieces) in changes)
            {
                if (pieces == 0) continue;
                if (!Packed(id)) return false;
                var goods = ItemPrefab.Prefabs[id];
                var matches = resources.Where(r => Ledger(r).ContainsKey(id) || (bool)Belongs.Invoke(r, new object[] { goods })).ToList();
                if (matches.Count == 0)
                {
                    var general = resources.FirstOrDefault(r => ((Prefab)ResourcePrefab.GetValue(r)).Identifier == "workstation_goods");
                    if (general == null || pieces < 0) return false;
                    matches.Add(general);
                }
                var source = matches.OrderByDescending(r => Ledger(r).GetValueOrDefault(id) * PhysicalRatio(r, goods)).First();
                float ratio = PhysicalRatio(source, goods);
                if (pieces < 0 && matches.Any(r => Ledger(r).ContainsKey(id) &&
                    -(long)pieces > Available(r, id, Ledger(r).GetValueOrDefault(id), PhysicalRatio(r, goods)))) return false;
                if (pieces < 0 && -(long)pieces > Available(source, id, Ledger(source).GetValueOrDefault(id), ratio)) return false;
                adjustments.Add((source, goods, pieces / ratio));
                foreach (object r in matches)
                    totals[r] = totals.GetValueOrDefault(r) + pieces / (double)PhysicalRatio(r, goods);
            }
            if (resources.Count == 0 || totals.Any(p =>
                p.Value > 0 && (float)Amount.GetValue(p.Key) + p.Value > (float)Upper.GetValue(p.Key) + .00001 ||
                p.Value < 0 && (float)Amount.GetValue(p.Key) + p.Value < (float)Lower.GetValue(p.Key) - .00001)) return false;
            if (beforeCommit != null && !beforeCommit()) return false;
            foreach (var (resource, goods, units) in adjustments)
                UpdateItem.Invoke(resource, new object[] { goods, units });
#if SERVER
            if (adjustments.Count > 0 && GameMain.Server != null)
                AccessTools.Method(StationData, "ServerWriteResources").Invoke(station, new object[] { false });
#endif
            return true;
        }
    }
}
