using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;

namespace AIC.Components
{
    internal static partial class FleetCampaign
    {
        private static bool TryPlanProcurement(FleetRecord ship, Location origin,
            List<KeyValuePair<Location, Passage>> markets, double bestDirectScore)
        {
            if (ship.Occupied >= ship.Capacity || markets.Count == 0) return false;
            var buyers = markets.Select(m => m.Key).ToList();
            if (SafePort(origin)) buyers.Add(origin); // A ship can fetch supplies for the port where it spotted the shortage.
            var quotes = new FleetMarkets.ProcurementQuotes();
            (Location Supplier, Location Buyer, Identifier Item, Passage Outbound) best = default;
            double bestScore = bestDirectScore;
            foreach (var (supplier, outbound) in markets)
            {
                var deliveries = Routes(supplier, ship.Wallet - outbound.Tolls, ship: ship);
                foreach (var buyer in buyers)
                {
                    if (!deliveries.TryGetValue(buyer, out var delivery)) continue;
                    int tolls = outbound.Tolls + delivery.Tolls;
                    int margin = quotes.Profit(ship, supplier, buyer, tolls, out Identifier item);
                    double score = (margin - tolls) / (double)(4 + outbound.Cost + delivery.Cost);
                    if (score <= bestScore) continue;
                    bestScore = score;
                    best = (supplier, buyer, item, outbound);
                }
            }
            if (best.Supplier == null || !Sail(ship, origin, best.Outbound.First)) return false;
            // These fields are part of both the campaign save and the multiplayer fleet snapshot.
            ship.Job = FleetJob.Procurement;
            ship.JobStart = ship.Destination = best.Supplier.LocationIndex;
            ship.JobEnd = best.Buyer.LocationIndex;
            ship.PreviousPort = origin.LocationIndex;
            ship.Target = best.Item.Value;
            return true;
        }

        private static bool TryCollectSupplies(Map map, FleetRecord ship, Location supplier)
        {
            if (ship.Port != ship.JobStart || ship.Damage.Worst >= 2 ||
                (uint)ship.JobEnd >= map.Locations.Count || string.IsNullOrEmpty(ship.Target)) return false;
            var buyer = map.Locations[ship.JobEnd];
            if (!SafePort(buyer) || !Routes(supplier, ship.Wallet, ship: ship).TryGetValue(buyer, out var delivery)) return false;

            var item = ship.Target.ToIdentifier();
            var escort = ship.Merchant ? AvailableEscort(ship) : null;
            int fee = escort == null ? 0 : EscortQuote(delivery);
            bool hired = escort != null && escort.Wallet <= int.MaxValue - fee &&
                FleetMarkets.Procure(ship, supplier, buyer, 2 * delivery.Tolls + fee, item) > 0;
            if (!hired && FleetMarkets.Procure(ship, supplier, buyer, delivery.Tolls, item) <= 0) return false;

            ship.Job = FleetJob.Supply;
            ship.PreviousPort = supplier.LocationIndex;
            ship.Destination = buyer.LocationIndex;
            if (Sail(ship, supplier, delivery.First, hired ? escort : null, hired ? fee : 0)) return true;
            // A relay owner may be unable to receive a toll. The cargo has been paid for and remains aboard.
            ship.Job = FleetJob.None;
            ship.Target = "";
            Dock(ship, supplier);
            return true;
        }
    }
}
