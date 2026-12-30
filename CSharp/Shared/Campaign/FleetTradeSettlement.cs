using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;

namespace AIC.Components
{
    internal enum FleetTradeSource : byte { Fleet, Character, Submarine, Outpost, Wholesale }
    internal enum FleetDelivery : byte { Immediate, Submarine, Outpost }
    internal readonly record struct FleetTradeOffer(Identifier Item, ushort EntityId, int Quantity, int Stock, int PortBasePrice, int UnitsPerOrder = 1);
    internal readonly record struct FleetTradeLine(Identifier Item, ushort EntityId, int Quantity, int Total);

    internal static class FleetTradeSettlement
    {
        internal const int MaxLines = 64, MaxUnits = 256;

        internal static bool Buying(FleetTradeSource source) => source is FleetTradeSource.Fleet or FleetTradeSource.Wholesale;

        internal static int AvailablePieces(FleetRecord ship, string id) =>
            (int)Math.Min(int.MaxValue, (long)ship.RetailStock.GetValueOrDefault(id) + ship.BoxedCargo.GetValueOrDefault(id));

        private static bool Allowed(Client player, ClientPermissions permission)
        {
#if SERVER
            return player != null && CampaignMode.AllowedToManageCampaign(player, permission);
#else
            return GameMain.Client == null || CampaignMode.AllowedToManageCampaign(permission);
#endif
        }

        internal static bool CanUseOutpost(Character actor, Client player)
        {
            var location = Level.Loaded?.StartLocation;
            return actor != null && Level.IsLoadedOutpost && Level.Loaded.StartOutpost != null &&
                location == GameMain.GameSession?.Campaign?.Map?.CurrentLocation && FleetMarkets.IsOwnedPort(location) &&
                Allowed(player, ClientPermissions.ManageCampaign);
        }

        internal static int StationFunds(Character actor, Client player) => CanUseOutpost(actor, player)
            ? FleetMarkets.PortWealthMarks(Level.Loaded.StartLocation, false) : 0;

        // CargoManager.IsItemSellable consumes pending sale counts while enumerating vanilla's tab.
        // A fleet quote must leave that tab's reservations alone, also when two players open a shop.
        private static bool Sellable(Item item, bool captain)
        {
            if (item == null || item.Removed || item.StolenDuringRound || item.IsStuckInHandSlot ||
                Entity.Spawner.IsInRemoveQueue(item) || item.GetComponent<IdCard>() != null ||
                !item.Prefab.CanBeSold || item.Prefab == FleetCrates.Prefab || item.DisallowSelling || item.ContainedItems.Any()) return false;
            if (!captain && item.SpawnedInNonPlayerOutpostOrSubmarine && !item.AllowSellingIfSpawnedInCurrentOutpost &&
                !Level.IsLoadedTeam1Outpost) return false;
            if (!item.Prefab.AllowSellingWhenBroken && item.ConditionPercentage < 90f) return false;
            for (var owner = item.Container; owner != null; owner = owner.Container)
                if (owner.OwnInventory?.Container is ItemContainer container && (!container.DrawInventory || !container.IsAccessible()))
                    return false;
            return true;
        }

        private static IEnumerable<Item> Personal(Character person, bool captain)
        {
            if (person?.Inventory == null) return Enumerable.Empty<Item>();
            var inv = person.Inventory;
            bool ProtectedSlot(Item item)
            {
                int index = inv.FindIndex(item);
                if (index < 0) return false;
                var slot = inv.SlotTypes[index];
                if (captain) return slot != InvSlotType.Any;
                const InvSlotType equipped = InvSlotType.Head | InvSlotType.InnerClothes | InvSlotType.OuterClothes |
                    InvSlotType.Headset | InvSlotType.Card | InvSlotType.Bag | CharacterInventory.HealthInterfaceSlots;
                return (slot & equipped) != 0;
            }
            return inv.FindAllItems(null, recursive: true).Distinct().Where(item =>
                Sellable(item, captain) && !ProtectedSlot(item) &&
                (item.RootContainer == null || !ProtectedSlot(item.RootContainer)));
        }

        internal static List<FleetTradeOffer> GetOffers(FleetRecord ship, Character actor, Client player, FleetTradeSource source)
        {
            var offers = new List<FleetTradeOffer>();
            var cargo = GameMain.GameSession?.Campaign?.CargoManager;
            if (ship == null || actor == null || cargo == null || Entity.Spawner == null) return offers;
            var prices = new FleetMarkets.PortPrices(Level.Loaded?.StartLocation);
            bool buying = Buying(source);
            void AddOffer(ItemPrefab prefab, ushort entityId, int quantity, int unitsPerOrder = 1)
            {
                int basePrice = prices.BasePrice(prefab, buying);
                if (basePrice > 0)
                    offers.Add(new FleetTradeOffer(prefab.Identifier, entityId, quantity,
                        AvailablePieces(ship, prefab.Identifier.Value), basePrice, unitsPerOrder));
            }
            IEnumerable<Item> items;
            switch (source)
            {
                case FleetTradeSource.Wholesale:
                    if (!ship.Merchant) return offers;
                    foreach (var (id, count) in ship.BoxedCargo)
                    {
                        if (!ItemPrefab.Prefabs.TryGet(id.ToIdentifier(), out var p)) continue;
                        int size = FleetCrates.PackSize(p);
                        if (size > 0 && count >= size && (size == 1 || FleetCrates.PrefabFor(p) != null))
                            AddOffer(p, 0, count / size, size);
                    }
                    return offers;
                case FleetTradeSource.Fleet:
                    foreach (var id in ship.RetailStock.Keys.Union(ship.BoxedCargo.Keys, StringComparer.OrdinalIgnoreCase))
                    {
                        int count = AvailablePieces(ship, id);
                        if (count > 0 && ItemPrefab.Prefabs.TryGet(id.ToIdentifier(), out var p)) AddOffer(p, 0, count);
                    }
                    if (Entity.FindEntityByID(ship.CaptainEntity) is not Character captain) return offers;
                    var goods = Personal(captain, true).GroupBy(i => i.Prefab.Identifier.Value).ToList();
                    if (ship.CaptainStock == null && GameMain.NetworkMember?.IsClient != true)
                    {
                        ship.CaptainStock = goods.ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
                        FleetCampaign.Changed();
                    }
                    items = goods.SelectMany(g => g.OrderBy(i => i.ID).Take(ship.CaptainStock?.GetValueOrDefault(g.Key) ?? 0));
                    break;
                case FleetTradeSource.Character:
                    if (!Allowed(player, ClientPermissions.SellInventoryItems)) return offers;
                    items = Personal(actor, false);
                    break;
                case FleetTradeSource.Submarine:
                case FleetTradeSource.Outpost:
                    bool station = source == FleetTradeSource.Outpost;
                    if (!Allowed(player, ClientPermissions.SellSubItems) || (station && !CanUseOutpost(actor, player))) return offers;
                    if (station)
                    {
                        foreach (var (id, pieces) in FleetCrates.WarehouseStock(Level.Loaded.StartLocation))
                            if (pieces > 0 && ItemPrefab.Prefabs.TryGet(id, out var p) && p.CanBeSold)
                                AddOffer(p, 0, pieces);
                    }
                    var sub = station ? Level.Loaded.StartOutpost : Submarine.MainSub;
                    items = CargoManager.FindAllSellableItems(sub).Where(i => Sellable(i, false) &&
                        (!station || FleetCrates.PackSize(i.Prefab) <= 1) &&
                        (i.RootContainer?.Submarine ?? i.Submarine) is Submarine owner &&
                        (station ? owner == sub : owner == sub || (owner.Info.IsPlayer && owner.TeamID == sub.TeamID && sub.IsConnectedTo(owner))));
                    break;
                default: return offers;
            }
            var sold = cargo.SoldItems.Values.SelectMany(s => s).Select(s => s.ID).ToHashSet();
            foreach (var item in items)
            {
                if (sold.Contains(item.ID)) continue;
                // The retail shelves count ordinary, full-condition goods by prefab.
                // Captain's purchases are moved as real items and preserve all instance state.
                if (source != FleetTradeSource.Fleet && (item.ConditionPercentage < 99.99f || item.Quality != 0))
                    continue;
                AddOffer(item.Prefab, item.ID, 1);
            }
            return offers;
        }

        internal static int Quote(FleetTradeOffer offer, FleetTradeSource source, int quantity, int precedingQuantity = 0)
        {
            if (quantity <= 0 || quantity > MaxUnits || quantity > offer.Quantity || offer.PortBasePrice <= 0) return 0;
            bool buy = Buying(source);
            int size = offer.UnitsPerOrder;
            if (size < 1 || size > MaxUnits || precedingQuantity < 0) return 0;
            long total = 0;
            for (int i = 0; i < quantity * size; i++)
            {
                long sold = (long)precedingQuantity * size + i;
                int stock = (int)Math.Clamp((long)offer.Stock + (buy ? -sold : sold), 0, int.MaxValue);
                int price = FleetMarkets.Price(offer.PortBasePrice, stock, buy);
                if (source == FleetTradeSource.Wholesale)
                {
                    // Share the unit counter with retail. Returning these same pieces cannot beat their box price.
                    int resale = FleetMarkets.Price(offer.PortBasePrice, stock - 1, false);
                    price = Math.Max(resale, (int)Math.Round(price * .95));
                }
                total += price;
            }
            return total is > 0 and <= int.MaxValue ? (int)total : 0;
        }

        internal static Hull DeliveryHull(Submarine sub)
        {
            if (sub == null) return null;
            var points = WayPoint.WayPointList.Where(p => p.Submarine == sub && p.CurrentHull?.Submarine == sub);
            return (points.FirstOrDefault(p => p.SpawnType == SpawnType.Cargo) ??
                points.FirstOrDefault(p => p.SpawnType == SpawnType.Human))?.CurrentHull ??
                sub.GetHulls(false).FirstOrDefault();
        }

        internal static string Execute(FleetRecord ship, Character actor, Client player, FleetTradeSource source,
            FleetDelivery delivery, bool stationFunds, IReadOnlyList<FleetTradeLine> cart)
        {
            if (GameMain.NetworkMember?.IsClient == true || ship == null || actor == null || Entity.Spawner == null ||
                cart == null || cart.Count == 0 || cart.Count > MaxLines) return "unavailable";
            bool buy = Buying(source);
            if (source == FleetTradeSource.Wholesale && !ship.Merchant) return "unavailable";
            if ((byte)delivery > (byte)FleetDelivery.Outpost ||
                (((buy && delivery == FleetDelivery.Outpost) || stationFunds || source == FleetTradeSource.Outpost) && !CanUseOutpost(actor, player)))
                return "unavailable";
            if (stationFunds && !Allowed(player, ClientPermissions.ManageMoney)) return "unavailable";
            var offers = GetOffers(ship, actor, player, source).ToDictionary(o => (o.Item, o.EntityId));
            var quotedAmounts = new Dictionary<Identifier,int>();
            var warehouseChanges = new Dictionary<Identifier,int>();
            long cost = 0;
            int units = 0;
            foreach (var line in cart)
            {
                if (!offers.Remove((line.Item, line.EntityId), out var offer) || line.Total <= 0 ||
                    line.Total != Quote(offer, source, line.Quantity, quotedAmounts.GetValueOrDefault(line.Item))) return "changed";
                quotedAmounts[line.Item] = quotedAmounts.GetValueOrDefault(line.Item) + line.Quantity;
                units += line.Quantity;
                cost += line.Total;
                if (units > MaxUnits || cost > int.MaxValue) return "full";
                if (buy && delivery == FleetDelivery.Outpost && FleetTradeDelivery.WarehouseCommodity(line))
                    warehouseChanges[line.Item] = line.Quantity * offer.UnitsPerOrder;
                else if (source == FleetTradeSource.Outpost && line.EntityId == 0)
                    warehouseChanges[line.Item] = -line.Quantity;
            }
            int marks = (int)cost;
            if (buy ? ship.Wallet > int.MaxValue - marks : ship.Wallet < marks) return "funds";
            if (!buy && units > (long)ship.RetailCapacity - ship.RetailStock.Values.Sum()) return "retailfull";
            var cargo = GameMain.GameSession.Campaign.CargoManager;
            var purchases = buy ? FleetTradeDelivery.Prepare(cart, actor, delivery, source) : null;
            if (buy && purchases == null) return "unavailable";
            Hull destination = null;
            if (purchases?.Count > 0)
            {
                if (delivery == FleetDelivery.Outpost)
                {
                    destination = FleetTradeDelivery.OutpostWarehouse(Level.Loaded.StartOutpost);
                    if (destination == null) return "nowarehouse";
                }
                if (!FleetTradeDelivery.CanDeliver(delivery, actor, player, destination)) return "unavailable";
            }
            var wallet = GameMain.GameSession.Campaign.GetWallet(player);
            string paymentError = null;
            bool Pay()
            {
                if (stationFunds)
                {
                    if (FleetMarkets.PortWealthMarks(Level.Loaded.StartLocation, receiving: !buy, change: marks) < marks)
                        paymentError = "funds";
                }
                else if (buy)
                {
                    if (!wallet.TryDeduct(marks)) paymentError = "funds";
                }
                else if (wallet.Balance > FleetMarkets.WalletLimit - marks) paymentError = "full";
                else wallet.Give(marks);
                return paymentError == null;
            }
            bool settled = warehouseChanges.Count == 0 ? Pay() :
                FleetCrates.ChangeWarehouseStock(Level.Loaded.StartLocation, warehouseChanges, Pay);
            if (!settled) return paymentError ?? (buy ? "warehousefull" : "changed");
            ship.Wallet += buy ? marks : -marks;
            foreach (var line in cart)
            {
                string key = line.Item.Value;
                if (!buy)
                {
                    if (line.EntityId != 0) Entity.Spawner.AddItemToRemoveQueue((Item)Entity.FindEntityByID(line.EntityId));
                    ship.RetailStock[key] = ship.RetailStock.GetValueOrDefault(key) + line.Quantity;
                }
                else if (line.EntityId != 0)
                {
                    ship.CaptainStock[key]--;
                }
                else
                {
                    if (source == FleetTradeSource.Wholesale)
                        RemoveStock(ship.BoxedCargo, key, line.Quantity * FleetCrates.PackSize(ItemPrefab.Prefabs[line.Item]));
                    else TakeRetailPieces(ship, key, line.Quantity);
                }
            }
            if (purchases?.Count > 0) FleetTradeDelivery.Fulfill(cargo, purchases, actor, delivery, destination);
            FleetCampaign.Changed();
            return "done";
        }

        internal static void TakeRetailPieces(FleetRecord ship, string key, int quantity)
        {
            int retail = Math.Min(quantity, ship.RetailStock.GetValueOrDefault(key));
            RemoveStock(ship.RetailStock, key, retail);
            RemoveStock(ship.BoxedCargo, key, quantity - retail);
        }

        private static void RemoveStock(Dictionary<string,int> stock, string key, int count)
        {
            if (count <= 0) return;
            int remaining = stock[key] - count;
            if (remaining == 0) stock.Remove(key);
            else stock[key] = remaining;
        }
    }
}
