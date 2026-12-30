using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;

namespace AIC.Components
{
    internal static partial class FleetMarkets
    {
        private static readonly string[] merchantGoods = {
            "copper", "steel", "tin", "rubber", "plastic", "aluminium", "silicon", "lithium",
            "organicfiber", "ethanol", "titanium", "zinc", "fpgacircuit", "fuelrod", "antibiotics"
        };
        private static readonly string[] freelanceGoods = {
            "weldingfueltank", "antibleeding1", "batterycell", "weldingtool", "wire", "oxygentank",
            "wrench", "screwdriver", "flashlight", "stabilozine", "handheldsonar", "steel"
        };

        internal static void Provision(FleetRecord ship, Location port, bool newFleet = false)
        {
            if (GameMain.NetworkMember?.IsClient == true || port == null || ship.Port != port.LocationIndex ||
                ship.RetailPort == port.LocationIndex || !FleetCampaign.SafePort(port)) return;
            port.CreateStores();
            var prices = new PortPrices(port);
            var merchants = port.Stores?.Values.Where(s => s.CustomStoreType.IsEmpty).ToArray() ??
                Array.Empty<Location.StoreInfo>();
            var campaign = GameMain.GameSession?.Campaign;
            var reservations = campaign?.Map?.CurrentLocation == port ? campaign.CargoManager : null;
            var random = new Random(ToolBox.StringToInt(ship.Id + ":" + port.LocationIndex + ":" + campaign?.Map?.WorldStepCount));
            var manifest = (ship.Merchant ? merchantGoods : freelanceGoods).OrderBy(_ => random.Next()).ToArray();
            // Leave a quarter of the display space available for buying a visiting player's items.
            int room = ship.RetailCapacity * 3 / 4 - ship.RetailStock.Values.Sum();
            int budget = Math.Min(ship.Wallet / 3, ship.Merchant ? 4500 : 1500);
            bool storeChanged = false;
            foreach (string id in manifest)
            {
                if (room <= 0 || budget <= 0) break;
                if (!ItemPrefab.Prefabs.TryGet(id.ToIdentifier(), out var item) ||
                    !item.CanBeSold || item.DefaultPrice == null) continue;
                int existing = ship.RetailStock.GetValueOrDefault(id);
                int wanted = Math.Min(room, (ship.Merchant ? random.Next(2, 5) : random.Next(1, 3)) - existing);
                foreach (var shop in merchants)
                {
                    if (wanted <= 0) break;
                    var stock = shop.Stock.FirstOrDefault(entry => entry.ItemPrefabIdentifier == item.Identifier);
                    if (stock == null || item.GetPriceInfo(shop)?.HasLifetimeLimit == true) continue;
                    int reserved = 1 + (reservations?.GetPurchasedItemCount(shop, item) ?? 0);
                    while (wanted > 0 && stock.Quantity > reserved)
                    {
                        int price = Price(prices.BasePrice(item, true), stock.Quantity, true);
                        if (price <= 0 || price > budget || shop.Balance > WalletLimit - price) break;
                        stock.Quantity--;
                        shop.Balance += price;
                        ship.RetailStock[id] = ++existing;
                        ship.Wallet -= price;
                        budget -= price;
                        wanted--;
                        room--;
                        storeChanged = true;
                    }
                }
                // A newly created ship can arrive with goods purchased before entering this campaign.
                if (newFleet && wanted > 0)
                {
                    int price = Price(item.DefaultPrice.Price, 2, true);
                    int count = price > 0 ? Math.Min(wanted, budget / price) : 0;
                    if (count == 0) continue;
                    ship.RetailStock[id] = existing + count;
                    ship.Wallet -= count * price;
                    budget -= count * price;
                    room -= count;
                }
            }
            if (storeChanged) port.NotifyStoresChanged();
            ship.RetailPort = port.LocationIndex;
            ship.Provisioned = true;
            FleetCampaign.Changed();
        }
    }
}
