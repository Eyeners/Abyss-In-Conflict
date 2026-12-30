using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;

namespace AIC.Components
{
    internal static partial class FleetMarkets
    {
        internal sealed class ProcurementQuotes
        {
            private readonly Dictionary<Location,Market> ports = new();

            private Market At(Location port)
            {
                if (!ports.TryGetValue(port, out var market)) ports.Add(port, market = new Market(port));
                return market;
            }

            internal int Profit(FleetRecord ship, Location supplier, Location buyer, int reservedCosts, out Identifier item)
            {
                var lot = ProcurementLot(ship, At(supplier), At(buyer), reservedCosts, Identifier.Empty);
                item = lot.Lots == null ? Identifier.Empty : lot.Lots[0].Lot.Category.ToIdentifier();
                return lot.Profit;
            }
        }

        private readonly record struct SupplyLot(List<BulkOffer> Lots, int Profit);

        private static SupplyLot ProcurementLot(FleetRecord ship, Market source, Market target, int tolls, Identifier specific)
        {
            if (source.Port == target.Port || ship.Occupied >= ship.Capacity) return default;
            int budget = ProcurementBudget(ship, source, tolls);
            int funds = target.Funds(false);
            if (budget <= 0 || funds <= 0) return default;
            // Older saves identify a planned procurement by item instead of by category.
            if (!specific.IsEmpty && !source.ResourcesById.ContainsKey(specific.Value))
            {
                if (!ItemPrefab.Prefabs.TryGet(specific, out var prefab)) return default;
                var resource = source.Category(prefab);
                string category = source.ResourcesById.FirstOrDefault(pair => pair.Value == resource).Key;
                if (category == null) return default;
                specific = category.ToIdentifier();
            }
            var inbound = new Inbound();
            funds -= Unload(ship, target, false, inbound);
            var best = default(SupplyLot);
            foreach (var group in Offers(ship, source, target, inbound, procurement:true, specific).GroupBy(q => q.Lot.Category))
            {
                var lots = SelectLots(group, budget, funds, ship.Capacity - ship.Occupied);
                int profit = lots.Sum(q => q.Revenue - q.Cost);
                if (profit > best.Profit) best = new SupplyLot(lots, profit);
            }
            return best;
        }

        // Reprice both ports after arrival, before the first unit leaves the supplier's inventory.
        internal static int Procure(FleetRecord ship, Location supplier, Location buyer, int routeCosts, Identifier item)
        {
            if (item.IsEmpty) return 0;
            var source = new Market(supplier);
            var lot = ProcurementLot(ship, source, new Market(buyer), routeCosts, item);
            if (lot.Lots == null || lot.Profit <= routeCosts) return 0;
            Purchase(ship, source, lot.Lots);
            return lot.Lots.Count;
        }
    }
}
