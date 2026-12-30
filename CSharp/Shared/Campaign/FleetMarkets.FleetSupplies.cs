using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;

namespace AIC.Components
{
    internal static partial class FleetMarkets
    {
        internal static void ProvisionVisitors(FleetRecord arriving, Location port)
        {
            if (GameMain.NetworkMember?.IsClient == true || port == null || arriving.Port != port.LocationIndex ||
                !FleetCampaign.SafePort(port)) return;
            if (arriving.LastSupplyPort != arriving.Port) arriving.LastSupplyPort = -1;
            var company = FleetCampaign.Ships.Where(s => s.Port == arriving.Port).ToArray();
            var merchants = company.Where(s => s.Merchant && (!arriving.Merchant || s == arriving)).ToArray();
            if (merchants.Length == 0) return;
            var prices = new PortPrices(port);
            foreach (var buyer in company.Where(s => !s.Merchant && (arriving.Merchant || s == arriving) && s.LastSupplyPort != s.Port))
                BuySupplies(buyer, merchants, prices);
        }

        private static bool CrewFood(ItemPrefab item) =>
            item.Tags.Contains("fooditem".ToIdentifier()) || item.Tags.Contains("vanillafooditem".ToIdentifier());

        private static void BuySupplies(FleetRecord buyer, FleetRecord[] merchants, PortPrices prices)
        {
            int room = Math.Min(3, buyer.RetailCapacity - buyer.RetailStock.Values.Sum());
            int budget = (int)Math.Max(0L, (long)buyer.Wallet - buyer.OperatingArrears - 200);
            if (room <= 0 || budget == 0) return;
            var held = buyer.Cargo.Keys.Concat(buyer.RetailStock.Keys).Concat(buyer.BoxedCargo.Keys).ToHashSet(StringComparer.OrdinalIgnoreCase);
            bool hasFood = held.Any(id => ItemPrefab.Prefabs.TryGet(id.ToIdentifier(), out var p) && CrewFood(p));
            var offers = new List<(int Priority, int Price, FleetRecord Seller, ItemPrefab Item, bool Food)>();
            foreach (var seller in merchants)
            {
                foreach (string id in seller.RetailStock.Keys.Union(seller.BoxedCargo.Keys, StringComparer.OrdinalIgnoreCase))
                {
                    if (held.Contains(id) || !ItemPrefab.Prefabs.TryGet(id.ToIdentifier(), out var item)) continue;
                    bool food = CrewFood(item);
                    if (food && hasFood) continue;
                    int priority = id switch
                    {
                        "steel" => buyer.Damage[FleetSystem.Structure] == 1 || buyer.Damage[FleetSystem.Propulsion] == 1 ? 0 : 2,
                        "copper" => buyer.Damage[FleetSystem.Electrical] == 1 ? 0 : 2,
                        "rubber" => buyer.Damage[FleetSystem.Mechanical] == 1 ? 0 : 2,
                        "weldingfueltank" when buyer.Damage[FleetSystem.Structure] == 1 && !held.Contains("steel") => 0,
                        _ => food ? 1 : -1
                    };
                    if (priority < 0) continue;
                    int stock = FleetTradeSettlement.AvailablePieces(seller, id);
                    int price = Price(prices.BasePrice(item, true), stock, true);
                    if (stock > 0 && price > 0) offers.Add((priority, price, seller, item, food));
                }
            }
            foreach (var offer in offers.OrderBy(o => o.Priority).ThenBy(o => o.Price)
                         .ThenBy(o => o.Seller.Id, StringComparer.Ordinal).ThenBy(o => o.Item.Identifier.Value, StringComparer.Ordinal))
            {
                if (room == 0) break;
                string id = offer.Item.Identifier.Value;
                if (held.Contains(id) || (offer.Food && hasFood) || offer.Price > budget ||
                    offer.Seller.Wallet > int.MaxValue - offer.Price) continue;
                FleetTradeSettlement.TakeRetailPieces(offer.Seller, id, 1);
                offer.Seller.Wallet += offer.Price;
                buyer.Wallet -= offer.Price;
                budget -= offer.Price;
                buyer.RetailStock[id] = 1;
                held.Add(id);
                hasFood |= offer.Food;
                room--;
                buyer.LastSupplyPort = buyer.Port;
            }
            if (buyer.LastSupplyPort == buyer.Port) FleetCampaign.Changed();
        }
    }
}
