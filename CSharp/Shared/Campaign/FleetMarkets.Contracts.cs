using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;

namespace AIC.Components
{
    internal static partial class FleetMarkets
    {
        // Only civilian categories with a matching DLC store. The warehouse and the
        // player's station wallet are deliberately outside the foreign contract market.
        internal static readonly string[] ContractGoods =
            { "basicfood", "goods_essentials", "goods_mining", "goods_research" };

        internal static bool BoxedDelivery(FleetRecord ship, Location port, string category)
        {
            if (ship.BoxedCargo.Count == 0) return false;
            var buyer = new Market(port);
            return buyer.ResourcesById.TryGetValue(category, out var resource) &&
                ship.BoxedCargo.Any(pair => pair.Value > 0 && ItemPrefab.Prefabs.TryGet(pair.Key.ToIdentifier(), out var item) &&
                    buyer.Category(item) == resource);
        }

        private static float LevelOf(object resource) => (float)Amount.GetValue(resource);
        private static bool Mutable(object resource) => resource != null && !(bool)ReadOnly.GetValue(resource);
        private static int Reserve(Market market) => Math.Clamp(market.ReorderLevel, 6, 16);

        private static object PatrolResource(Location port, bool posting)
        {
            if (GetStation.Invoke(null, new object[] { port }) is not object data ||
                Resources.GetValue(data) is not object manager) return null;
            object[] args = { "security_patrolbonus".ToIdentifier(), null };
            if (!(bool)TryResource.Invoke(manager, args) || !Mutable(args[1]) || LevelOf(args[1]) > .001f ||
                (float)Maximum.GetValue(args[1]) < PatrolGain) return null;
            if (posting)
            {
                object[] security = { "security".ToIdentifier(), null };
                if (!(bool)TryResource.Invoke(manager, security) || security[1] == null ||
                    LevelOf(security[1]) >= 50f) return null;
            }
            return args[1];
        }

        private const float PatrolGain = 12;
        internal static int NestDanger(Location port)
        {
            if (port == null || GetStation.Invoke(null, new object[] { port }) is not object data ||
                Resources.GetValue(data) is not object manager) return -1;
            object[] args = { "nestdanger".ToIdentifier(), null };
            return (bool)TryResource.Invoke(manager, args) && args[1] != null ? (int)LevelOf(args[1]) : -1;
        }

        internal static bool NeedsWatch(Location port) => PatrolResource(port, true) != null;
        internal static bool FinishWatch(Location port)
        {
            var resource = PatrolResource(port, false);
            if (resource == null) return false;
            Amount.SetValue(resource, PatrolGain);
#if SERVER
            PublishResources.Invoke(GetStation.Invoke(null, new object[] { port }), new object[] { false });
#endif
            return true;
        }

        // A quote is for one named lot, possibly a partial load. Quantities in the
        // contract are physical pieces, never the port-specific DLC resource units.
        internal static StationOffer QuoteDelivery(Location issuer, int budget,
            IEnumerable<(Location Supplier, int Fee)> suppliers, ISet<string> covered)
        {
            var buyer = new Market(issuer);
            if (buyer.Player || buyer.Manager == null) return null;
            var sellers = suppliers.OrderBy(p => p.Fee).ThenBy(p => p.Supplier.LocationIndex)
                .Select(p => (Market: new Market(p.Supplier), p.Fee)).ToList();
            foreach (string category in ContractGoods)
            {
                if (covered.Contains(category) || !buyer.ResourcesById.TryGetValue(category, out var demand) ||
                    !Mutable(demand)) continue;
                float shortage = Math.Min(Reserve(buyer), (float)Maximum.GetValue(demand)) - LevelOf(demand);
                if (shortage < 1f) continue;
                foreach (var (seller, fee) in sellers)
                {
                    if (seller.Player || fee >= budget || !seller.ResourcesById.TryGetValue(category, out var supply) ||
                        !Mutable(supply)) continue;
                    float stock = LevelOf(supply);
                    float surplus = stock - Math.Max(Reserve(seller), (float)Minimum.GetValue(supply));
                    if (surplus < 1f) continue;
                    foreach (var (id, held) in ((Dictionary<Identifier, float>)Stock.GetValue(supply))
                        .OrderByDescending(x => x.Value).ThenBy(x => x.Key.Value, StringComparer.Ordinal))
                    {
                        if (held <= 0 || !ItemPrefab.Prefabs.TryGet(id, out var item) || item.DefaultPrice == null ||
                            seller.Category(item) != supply || buyer.Category(item) != demand) continue;
                        float give = FleetCrates.PhysicalRatio(supply, item), receive = FleetCrates.PhysicalRatio(demand, item);
                        if (!(give > 0 && receive > 0)) continue;
                        int pieces = Math.Min(Math.Max(1, FleetCrates.PackSize(item)),
                            (int)MathF.Floor(Math.Min(shortage * receive, Math.Min(surplus, held) * give) + .00001f));
                        if (pieces <= 0) continue;
                        int cost = LotPrice(SingleItemLot(category, item, pieces), seller, supply, stock, true);
                        if (cost <= 0 || cost > budget - fee || cost > seller.Funds(true)) continue;
                        return StationOffer.Quote(StationService.Freight, issuer, seller.Port, fee, cost, category, id.Value, pieces);
                    }
                }
            }
            return null;
        }

        // Check again at pickup. An intervening trade must not create cargo or take the
        // supplier below its own reserve. Matching the saved lot prevents replacement
        // with unrelated cargo after a boarding or a reload.
        internal static bool PickUpDelivery(StationOffer offer, FleetRecord ship, bool commit)
        {
            if (ship.Collected || ship.Occupied >= ship.Capacity ||
                (!offer.CargoEscrowed && ship.Wallet < offer.Price) ||
                !ItemPrefab.Prefabs.TryGet(offer.Item.ToIdentifier(), out var item)) return false;
            var seller = new Market(RelayCampaign.At(offer.Other));
            var buyer = new Market(RelayCampaign.At(offer.Issuer));
            if (seller.Player || buyer.Player || seller.Funds(true) < offer.Price ||
                !seller.ResourcesById.TryGetValue(offer.Category, out var supply) ||
                !buyer.ResourcesById.TryGetValue(offer.Category, out var demand) ||
                !Mutable(supply) || !Mutable(demand) ||
                Room(demand, item) < offer.Pieces) return false;
            float shortfall = Reserve(buyer) - LevelOf(demand);
            if (shortfall <= 0 || shortfall * FleetCrates.PhysicalRatio(demand, item) + .00001f < offer.Pieces)
                return false;
            var quantities = (Dictionary<Identifier, float>)Stock.GetValue(supply);
            float available = Math.Min(quantities.GetValueOrDefault(item.Identifier),
                LevelOf(supply) - Math.Max(Reserve(seller), (float)Minimum.GetValue(supply)));
            if (available <= 0 || available * FleetCrates.PhysicalRatio(supply, item) + .00001f < offer.Pieces)
                return false;
            if (seller.Category(item) != supply || buyer.Category(item) != demand) return false;
            if (!commit) return true;
            var lot = SingleItemLot(offer.Category, item, offer.Pieces);
            MoveLot(lot, supply, -1);
            seller.Credit(offer.Price);
            if (!offer.CargoEscrowed) ship.Wallet -= offer.Price;
            ship.BulkCargo.Add(lot);
            ship.Consignment = lot;
            ship.Collected = true;
            SyncContractMarket(seller);
            return true;
        }

        internal static bool Deliver(StationOffer offer, FleetRecord ship)
        {
            var lot = ship.Consignment;
            if (!ship.Collected || lot == null || lot.Category != offer.Category || lot.ItemRatio != offer.Pieces ||
                lot.Contents.Count != 1 || lot.Contents.GetValueOrDefault(offer.Item) != 1f ||
                !ItemPrefab.Prefabs.TryGet(offer.Item.ToIdentifier(), out var item)) return false;
            int index = ship.BulkCargo.FindIndex(l => ReferenceEquals(l, lot));
            if (index < 0) return false;
            var buyer = new Market(RelayCampaign.At(offer.Issuer));
            if (buyer.Player || !buyer.ResourcesById.TryGetValue(offer.Category, out var demand) ||
                !Mutable(demand) || buyer.Category(item) != demand || Room(demand, item) < offer.Pieces) return false;
            MoveLot(lot, demand, 1);
            ship.BulkCargo.RemoveAt(index);
            SyncContractMarket(buyer);
            return true;
        }

        private static void SyncContractMarket(Market market)
        {
            market.Sync();
#if SERVER
            PublishResources.Invoke(market.Data, new object[] { false });
#endif
        }
    }
}
