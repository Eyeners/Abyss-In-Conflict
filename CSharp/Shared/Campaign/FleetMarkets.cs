using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Barotrauma;
using HarmonyLib;

namespace AIC.Components
{
    internal static partial class FleetMarkets
    {
        // Barotrauma.Wallet and the DLC station wallet clamp to this same maximum.
        internal const int MarksPerWealth = 1000;
        internal const int WalletLimit = int.MaxValue / 2;
        // Physical item counts differ from DLC resource units (notably food, fuel and ores).
        private static readonly Type Station = AccessTools.TypeByName("HomeAndHarbor.PersistentOutpostData");
        private static readonly Type Manager = AccessTools.TypeByName("HomeAndHarbor.ResourceManager");
        private static readonly Type Resource = AccessTools.TypeByName("HomeAndHarbor.Resource");
        private static readonly Type Items = AccessTools.TypeByName("HomeAndHarbor.Resources.ItemResource");
        private static readonly MethodInfo GetStation = AccessTools.Method(Station, "GetPersistentOutpostData", new[]{typeof(Location)});
        private static readonly PropertyInfo Resources = AccessTools.Property(Station, "ResourceManager");
        private static readonly PropertyInfo Wallet = AccessTools.Property(Station, "OutpostWalletBalance");
        private static readonly PropertyInfo Owned = AccessTools.Property(Station, "IsPlayerOwned");
        private static readonly MethodInfo TryResource = AccessTools.Method(Manager, "TryGetResource");
        private static readonly PropertyInfo Amount = AccessTools.Property(Resource, "Amount");
        private static readonly PropertyInfo Minimum = AccessTools.Property(Resource, "MinAmount");
        private static readonly PropertyInfo Maximum = AccessTools.Property(Resource, "MaxAmount");
        private static readonly PropertyInfo ReadOnly = AccessTools.Property(Resource, "IsReadonly");
        private static readonly FieldInfo Stock = AccessTools.Field(Items, "itemAmountsByIdentifier");
        private static readonly PropertyInfo Ratio = AccessTools.Property(Items, "ItemRatio");
        private static readonly MethodInfo Belongs = AccessTools.Method(Items, "BelongsIn");
        private static readonly MethodInfo Modify = AccessTools.Method(Items, "Modify", new[]{typeof(IEnumerable<ItemPrefab>),typeof(float)});
        private static readonly MethodInfo UpdateAmount = AccessTools.Method(Items, "UpdateItemAmount", new[]{typeof(ItemPrefab),typeof(float)});
        private static readonly MethodInfo Push = AccessTools.Method(Manager, "SyncLoadedOutpostItemsWithResources");
        private static readonly MethodInfo Pull = AccessTools.Method(Manager, "SyncResourcesWithLoadedOutpostItems");
#if SERVER
        private static readonly MethodInfo PublishResources = AccessTools.Method(Station, "ServerWriteResources", new[]{typeof(bool)});
#endif
        private static Level lastCaptureLevel;
        private static double lastCaptureTime = -1;
        private static readonly string[] Categories = { "goods_mining", "basicfood", "rawfish", "rawplant", "goods_essentials", "goods_research",
            "basicfuel", "goods_toolsequipment", "goods_essentials_raw", "security_weaponammo", "security_weapons", "luxuryfood" };

        // Capture manual inventory changes before DLC production and fleet trades are evaluated.
        // Multiple catch-up steps in a frame share that capture while item spawn/removal is queued.
        internal static void BeforeWorldStep()
        {
            if (!Level.IsLoadedOutpost || GameMain.NetworkMember?.IsClient == true ||
                (lastCaptureLevel == Level.Loaded && lastCaptureTime == Timing.TotalTime)) return;
            lastCaptureLevel = Level.Loaded;
            lastCaptureTime = Timing.TotalTime;
            if (GetStation.Invoke(null,new object[]{Level.Loaded.StartLocation}) is object data &&
                Resources.GetValue(data) is object manager) Pull.Invoke(manager,null);
        }

        private sealed class Market
        {
            internal readonly object Data, Manager, Wealth;
            internal readonly List<object> Goods = new();
            internal readonly Dictionary<string,object> ResourcesById = new(StringComparer.OrdinalIgnoreCase);
            internal readonly bool Player;
            internal readonly Location Port;
            private PortPrices prices;
            internal PortPrices Prices => prices ??= new PortPrices(Port);
            private readonly Dictionary<ItemPrefab,object> categories = new();
            internal Market(Location port)
            {
                Port = port;
                if (port == null || !port.HasOutpost()) return;
                Data = GetStation.Invoke(null, new object[]{port});
                if (Data == null) return;
                Player = (bool)Owned.GetValue(Data);
                Manager = Resources.GetValue(Data);
                if (Manager == null) return;
                foreach (string id in Categories)
                    if (Items.IsInstanceOfType(Get(id, out var r) ? r : null))
                    {
                        Goods.Add(r);
                        ResourcesById.Add(id, r);
                    }
                Get("wealth", out Wealth);
                if (Get("currentpopulation", out var population))
                    TargetStock = (int)Math.Clamp((float)Amount.GetValue(population) * 4f, 8f, 128f);
            }

            private bool Get(string id, out object result)
            {
                result = null;
                if (Manager == null) return false;
                object[] args = {id.ToIdentifier(),null};
                bool found = (bool)TryResource.Invoke(Manager,args);
                result = args[1];
                return found;
            }
            internal int TargetStock { get; } = 32;
            internal int ReorderLevel => TargetStock / 4;
            internal int Funds(bool receiving)
            {
                if (Player) return receiving ? WalletLimit - (int)Wallet.GetValue(Data) : (int)Wallet.GetValue(Data);
                return WealthFunds(receiving);
            }
            private int WealthFunds(bool receiving)
            {
                if (Wealth == null || (bool)ReadOnly.GetValue(Wealth)) return 0;
                float balance = (float)Amount.GetValue(Wealth);
                float limit = receiving ? (float)Maximum.GetValue(Wealth) - balance : balance - (float)Minimum.GetValue(Wealth);
                return (int)Math.Clamp(Math.Floor(limit * MarksPerWealth + .01d), 0, int.MaxValue);
            }
            internal void Credit(int marks)
            {
                if (Player) Wallet.SetValue(Data,(int)Wallet.GetValue(Data) + marks);
                else
                {
                    Amount.SetValue(Wealth,(float)Amount.GetValue(Wealth) + marks / (float)MarksPerWealth);
#if SERVER
                    PublishResources.Invoke(Data, new object[] { false });
#endif
                }
            }
            internal int PurchaseFunds => FleetCampaign.BuyingAllowance(Port, WealthFunds(false));
            internal void PayForGoods(int marks)
            {
                FleetCampaign.BuyingAllowance(Port, WealthFunds(false), marks);
                Amount.SetValue(Wealth, (float)Amount.GetValue(Wealth) - marks / (float)MarksPerWealth);
#if SERVER
                PublishResources.Invoke(Data, new object[] { false });
#endif
            }
            internal object Category(ItemPrefab item)
            {
                if (!categories.TryGetValue(item, out var category))
                {
                    category = Goods.FirstOrDefault(g => ((Dictionary<Identifier,float>)Stock.GetValue(g)).GetValueOrDefault(item.Identifier) > 0)
                        ?? Goods.FirstOrDefault(g => (bool)Belongs.Invoke(g,new object[]{item}));
                    categories.Add(item, category);
                }
                return category;
            }
            internal void Sync()
            {
                if (Manager != null && Level.IsLoadedOutpost && Level.Loaded.StartLocation == Port) Push.Invoke(Manager,null);
            }
        }

        private static int Room(object resource, ItemPrefab prefab) => (int)Math.Clamp(Math.Floor(((float)Maximum.GetValue(resource) -
            (float)Amount.GetValue(resource)) * (double)FleetCrates.PhysicalRatio(resource, prefab)),0,int.MaxValue);
        private static void Move(object resource, ItemPrefab prefab, int count) =>
            Modify.Invoke(resource,new object[]{new[]{prefab},count / FleetCrates.PhysicalRatio(resource, prefab)});

        internal static bool IsOwnedPort(Location port) => port != null &&
            GetStation.Invoke(null, new object[] { port }) is object data && (bool)Owned.GetValue(data);

        // Keep owner-only transfers separate from NPC issuers' escrow and refunds.
        internal static int PortWealthMarks(Location port, bool receiving, int change = 0) =>
            IsOwnedPort(port) ? StationWealthMarks(port, receiving, change) : 0;

        internal static int StationWealthMarks(Location port, bool receiving, int change = 0)
        {
            if (port == null || GetStation.Invoke(null, new object[] { port }) is not object data ||
                Resources.GetValue(data) is not object manager) return 0;
            object[] args = { "wealth".ToIdentifier(), null };
            if (!(bool)TryResource.Invoke(manager, args) || args[1] is not object wealth || (bool)ReadOnly.GetValue(wealth)) return 0;
            float balance = (float)Amount.GetValue(wealth);
            float limit = receiving ? (float)Maximum.GetValue(wealth) - balance : balance - (float)Minimum.GetValue(wealth);
            // Allow for the DLC storing whole-mark transactions in a floating-point resource.
            int available = (int)Math.Clamp(Math.Floor((double)limit * MarksPerWealth + .01), 0, int.MaxValue);
            if (change > 0 && change <= available)
            {
                Amount.SetValue(wealth, balance + (receiving ? change : -change) / (float)MarksPerWealth);
#if SERVER
                PublishResources.Invoke(data, new object[] { false });
#endif
            }
            return available;
        }

        internal static bool TryDepositSalvage(Location port, ItemPrefab item)
        {
            if (port == null || item == null) return false;
            var market = new Market(port);
            var category = market.Category(item);
            if (category == null || Room(category,item) < 1) return false;
            Move(category,item,1);
            return true;
        }

        internal static bool PayContract(Location issuer, FleetRecord ship, int fee)
        {
            var port = new Market(issuer);
            if (fee <= 0 || port.Funds(false) < fee || ship.Wallet > int.MaxValue - fee) return false;
            port.Credit(-fee);
            ship.Wallet += fee;
            return true;
        }

        internal static bool ReserveContractFunds(Location issuer, int fee)
        {
            if (fee < 0) return false;
            if (fee == 0) return true;
            var port = new Market(issuer);
            if (port.Funds(false) < fee) return false;
            port.Credit(-fee);
            return true;
        }

        internal static int RefundContractFunds(Location issuer, int fee)
        {
            if (fee <= 0) return 0;
            var port = new Market(issuer);
            int refund = Math.Min(fee, port.Funds(true));
            if (refund > 0) port.Credit(refund);
            return refund;
        }

        internal static int ContractFundsAvailable(Location issuer) => issuer == null ? 0 : new Market(issuer).Funds(false);

        internal static bool ContractPaymentFitsWallet(FleetRecord ship, int fee) =>
            ship != null && fee > 0 && ship.Wallet <= int.MaxValue - fee;

        internal static bool CanFundContract(Location issuer, FleetRecord ship, int fee) =>
            fee > 0 && ship.Wallet <= int.MaxValue - fee && new Market(issuer).Funds(false) >= fee;
        internal static bool PayToll(Location owner, FleetRecord ship, int fee, bool useReservedTravel = false)
        {
            if (fee == 0) return true;
            var port = new Market(owner);
            int reserve = !useReservedTravel ? 0 : Math.Min(fee,
                ship.Dispatch != null ? ship.DispatchTravelBudget : ship.Order == FleetOrder.Work ? ship.WorkTravelBudget : 0);
            int shipPayment = fee - reserve;
            if (fee < 0 || ship.Wallet < shipPayment || port.Funds(true) < fee) return false;
            port.Credit(fee);
            ship.Wallet -= shipPayment;
            if (ship.Dispatch != null) ship.DispatchTravelBudget -= reserve;
            else if (ship.Order == FleetOrder.Work) ship.WorkTravelBudget -= reserve;
            return true;
        }
        internal static void Repair(FleetRecord ship, Location port)
        {
            foreach (var system in FleetDamage.Systems.OrderByDescending(s => ship.Damage[s]).ToArray())
            {
                int grade = ship.Damage[system];
                if (grade > 0 && PayToll(port, ship, grade * 80)) ship.Damage[system]--;
            }
        }
        internal static bool CanRepair(FleetRecord ship, Location port)
        {
            if (ship.Damage.Worst == 0 || ship.Wallet < 80) return false;
            int available = Math.Min(ship.Wallet, new Market(port).Funds(true));
            return FleetDamage.Systems.Any(s => ship.Damage[s] > 0 && ship.Damage[s] * 80 <= available);
        }
        internal static int Profit(FleetRecord ship, Location origin, Location destination, int tolls = 0) => TradePlan(ship,origin,destination,tolls,false);
        internal static void Buy(FleetRecord ship, Location origin, Location destination, int tolls = 0) => TradePlan(ship,origin,destination,tolls,true);

        private readonly record struct BulkOffer(FleetBulkLot Lot, object Supply, int Cost, int Revenue, ItemPrefab BoxItem);

        // A box stores actual pieces. A port may value the same contents in different resource units.
        private static FleetBulkLot SingleItemLot(string category, ItemPrefab item, float pieces) =>
            new FleetBulkLot(category, new Dictionary<string, float> { [item.Identifier.Value] = 1f }, pieces);

        private static IEnumerable<BulkOffer> Offers(FleetRecord ship, Market source, Market target,
            Inbound inbound, bool procurement, Identifier specific = default)
        {
            int space = ship.Capacity - ship.Occupied;
            foreach (var (category, supply) in source.ResourcesById)
            {
                if (!specific.IsEmpty && specific != category.ToIdentifier() ||
                    !target.ResourcesById.TryGetValue(category, out var demand) ||
                    (bool)ReadOnly.GetValue(supply) || (bool)ReadOnly.GetValue(demand)) continue;
                double from = (float)Amount.GetValue(supply);
                double to = inbound.Level(demand);
                int slots = space;
                foreach (var (id, amount) in ((Dictionary<Identifier, float>)Stock.GetValue(supply))
                             .OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key.Value, StringComparer.Ordinal))
                {
                    if (slots <= 0) break;
                    if (amount <= 0 || !ItemPrefab.Prefabs.TryGet(id, out var item) || item.DefaultPrice == null ||
                        source.Category(item) != supply || target.Category(item) != demand) continue;
                    if (procurement && to > target.ReorderLevel && !target.Prices.InDemand(item)) continue;
                    bool boxed = FleetCrates.PrefabFor(item) != null;
                    float sourceRatio = FleetCrates.PhysicalRatio(supply, item);
                    float targetRatio = FleetCrates.PhysicalRatio(demand, item);
                    if (!(sourceRatio > 0 && targetRatio > 0)) continue;
                    float pieces = boxed ? FleetRecord.CrateSize : sourceRatio;
                    double withdrawn = pieces / (double)sourceRatio;
                    double delivered = pieces / (double)targetRatio;
                    float available = source.Player ? FleetCrates.TradeableUnits(supply, item, amount) : amount;
                    int count = (int)Math.Clamp(Math.Floor((Math.Min(available, from - (float)Minimum.GetValue(supply)) + .000001) / withdrawn), 0, slots);
                    for (int i = 0; i < count; i++)
                    {
                        var lot = SingleItemLot(category, item, pieces);
                        int cost = LotPrice(lot, source, supply, from, true);
                        int revenue = SaleQuote(lot, target, demand, to);
                        if (cost <= 0 || revenue <= cost) break;
                        yield return new BulkOffer(lot, supply, cost, revenue, boxed ? item : null);
                        from -= withdrawn;
                        to += delivered;
                        slots--;
                    }
                }
            }
        }

        private static double ResourceUnits(FleetBulkLot lot, object resource, string id, float share) =>
            lot.ItemRatio * (double)share / FleetCrates.PhysicalRatio(resource, ItemPrefab.Prefabs[id.ToIdentifier()]);

        private static int SaleQuote(FleetBulkLot lot, Market market, object resource, double stock)
        {
            if (lot.Contents.Keys.Any(id => !ItemPrefab.Prefabs.TryGet(id.ToIdentifier(), out var item) || market.Category(item) != resource)) return 0;
            double units = lot.Contents.Sum(kv => ResourceUnits(lot, resource, kv.Key, kv.Value));
            bool shortage = lot.Contents.Keys.Any(id => market.Prices.InDemand(ItemPrefab.Prefabs[id.ToIdentifier()]));
            if (stock + units > Math.Min(market.TargetStock * (shortage ? 2 : 1), (float)Maximum.GetValue(resource)) + .00001) return 0;
            return LotPrice(lot, market, resource, stock + units, false);
        }

        private static int LotPrice(FleetBulkLot lot, Market market, object resource, double amount, bool buy)
        {
            double value = 0;
            foreach (var (id, share) in lot.Contents)
            {
                if (!ItemPrefab.Prefabs.TryGet(id.ToIdentifier(), out var item) || market.Category(item) != resource) return 0;
                value += share * (double)market.Prices.BasePrice(item, buy);
            }
            int basePrice = RoundedPrice(value * lot.ItemRatio);
            if (basePrice == 0) return 0;
            // Use one price step per four resource units in the combined category.
            // The buyer's marginal lookup in Price adds one; align sale and purchase at the same stock boundary.
            int stock = (int)Math.Clamp(Math.Floor(amount * 8 / market.TargetStock), 0, int.MaxValue);
            return Price(basePrice, buy ? stock : stock - 1, buy);
        }

        private static void MoveLot(FleetBulkLot lot, object resource, int direction)
        {
            foreach (var (id, share) in lot.Contents)
                UpdateAmount.Invoke(resource, new object[] { ItemPrefab.Prefabs[id.ToIdentifier()], (float)(direction * ResourceUnits(lot, resource, id, share)) });
        }

        internal static int BulkWreckValue(FleetBulkLot lot) =>
            (int)Math.Clamp(Math.Round(lot.ItemRatio * lot.Contents.Sum(kv => (double)kv.Value * FleetWrecks.UnitCost(kv.Key))), 1, int.MaxValue);

        private sealed class Inbound
        {
            private readonly Dictionary<object,double> delivered = new();
            private readonly Dictionary<(object,string),double> items = new();
            internal double Level(object resource) => (float)Amount.GetValue(resource) + delivered.GetValueOrDefault(resource);
            internal double ItemAdded(object resource, string id) => items.GetValueOrDefault((resource, id));
            internal void Add(object resource, string id, double amount)
            {
                delivered[resource] = delivered.GetValueOrDefault(resource) + amount;
                items[(resource, id)] = ItemAdded(resource, id) + amount;
            }
        }

        private static int ProcurementBudget(FleetRecord ship, Market source, int tolls) =>
            Math.Min((int)Math.Max(0L, (long)ship.Wallet - 200 - Math.Max(0, tolls)), source.Funds(true));

        private static List<BulkOffer> SelectLots(IEnumerable<BulkOffer> offers, int budget, int funds, int space)
        {
            var queues = offers.GroupBy(o => o.Lot.Category)
                .Select(group => new Queue<BulkOffer>(group)).ToList();
            var result = new List<BulkOffer>();
            while (result.Count < space)
            {
                // Only the next marginal lot in each category can be sold at this quote.
                Queue<BulkOffer> best = null;
                int bestMargin = 0;
                foreach (var queue in queues)
                {
                    if (!queue.TryPeek(out var offer) || offer.Cost > budget || offer.Revenue > funds) continue;
                    int margin = offer.Revenue - offer.Cost;
                    if (margin <= bestMargin) continue;
                    best = queue;
                    bestMargin = margin;
                }
                if (best == null) break;
                var next = best.Dequeue();
                result.Add(next);
                budget -= next.Cost;
                funds -= next.Revenue;
            }
            return result;
        }

        private static void Purchase(FleetRecord ship, Market source, List<BulkOffer> lots)
        {
            if (lots.Count == 0) return;
            foreach (var offer in lots)
            {
                MoveLot(offer.Lot, offer.Supply, -1);
                if (offer.BoxItem == null) ship.BulkCargo.Add(offer.Lot);
                else
                {
                    string id = offer.BoxItem.Identifier.Value;
                    ship.BoxedCargo[id] = ship.BoxedCargo.GetValueOrDefault(id) + FleetRecord.CrateSize;
                }
            }
            int cost = lots.Sum(o => o.Cost);
            source.Credit(cost);
            ship.Wallet -= cost;
            source.Sync();
        }

        private static int TradePlan(FleetRecord ship, Location origin, Location destination, int tolls, bool commit)
        {
            if (origin == destination || ship.Occupied >= ship.Capacity) return 0;
            var source = new Market(origin);
            var target = new Market(destination);
            int budget = ProcurementBudget(ship, source, tolls);
            if (budget <= 0 || target.PurchaseFunds <= 0) return 0;
            var inbound = new Inbound();
            int funds = target.PurchaseFunds - Unload(ship, target, false, inbound);
            var lots = SelectLots(Offers(ship, source, target, inbound, procurement:false), budget, funds,
                ship.Capacity - ship.Occupied);
            if (commit) Purchase(ship, source, lots);
            return lots.Sum(o => o.Revenue - o.Cost);
        }

        internal static int SaleValue(FleetRecord ship, Location port) => Unload(ship, new Market(port), false);

        internal static int Sell(FleetRecord ship, Location port)
        {
            FleetWrecks.Unpack(ship);
            return Unload(ship, new Market(port), true);
        }

        private static int Unload(FleetRecord ship, Market market, bool commit, Inbound inbound = null)
        {
            inbound ??= new Inbound();
            int funds = Math.Min(market.PurchaseFunds, int.MaxValue - ship.Wallet);
            if (funds <= 0) return 0;
            int total = 0;
            var deliveries = new List<(FleetBulkLot Lot, object Resource)>();
            var boxSales = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var (id, pieces) in ship.BoxedCargo)
            {
                if (!ItemPrefab.Prefabs.TryGet(id.ToIdentifier(), out var item) || market.Category(item) is not object resource ||
                    (bool)ReadOnly.GetValue(resource)) continue;
                string category = market.ResourcesById.First(pair => pair.Value == resource).Key;
                for (int left = pieces; left > 0;)
                {
                    int count = Math.Min(FleetRecord.CrateSize, left);
                    var lot = SingleItemLot(category, item, count);
                    int price = SaleQuote(lot, market, resource, inbound.Level(resource));
                    if (price <= 0 || price > funds) break;
                    inbound.Add(resource, id, ResourceUnits(lot, resource, id, 1));
                    funds -= price;
                    total += price;
                    left -= count;
                    if (commit) boxSales[id] = pieces - left;
                }
            }
            foreach (var lot in ship.BulkCargo.OrderByDescending(l => ship.Job == FleetJob.Supply && ship.Target == l.Category))
            {
                if (ReferenceEquals(lot, ship.Consignment)) continue;
                if (!market.ResourcesById.TryGetValue(lot.Category, out var resource) || (bool)ReadOnly.GetValue(resource)) continue;
                int price = SaleQuote(lot, market, resource, inbound.Level(resource));
                if (price <= 0 || price > funds) continue;
                foreach (var (id, share) in lot.Contents) inbound.Add(resource, id, ResourceUnits(lot, resource, id, share));
                funds -= price;
                total += price;
                if (commit) deliveries.Add((lot, resource));
            }

            // Old manifests and salvaged items keep their exact physical item counts.
            var looseSales = new List<(string Id, ItemPrefab Item, int Count, object Resource, Location.StoreInfo Shop, PurchasedItem Entry)>();
            foreach (var (id, quantity) in ship.Cargo.OrderByDescending(p => ship.Job == FleetJob.Supply && ship.Target == p.Key))
            {
                if (!ItemPrefab.Prefabs.TryGet(id.ToIdentifier(), out var prefab) || prefab.DefaultPrice == null) continue;
                var resource = market.Category(prefab);
                var shop = resource == null ? market.Port?.Stores?.Values.FirstOrDefault(s => prefab.GetPriceInfo(s) != null) : null;
                if (resource == null && shop == null || resource != null && (bool)ReadOnly.GetValue(resource)) continue;
                var entry = shop?.Stock.FirstOrDefault(p => p.ItemPrefabIdentifier == prefab.Identifier);
                int current = entry?.Quantity ?? 0;
                int room = quantity;
                float ratio = 1;
                if (resource != null)
                {
                    ratio = FleetCrates.PhysicalRatio(resource, prefab);
                    double existing = ((Dictionary<Identifier,float>)Stock.GetValue(resource)).GetValueOrDefault(prefab.Identifier);
                    current = (int)Math.Floor((existing + inbound.ItemAdded(resource, id)) * ratio + .0001);
                    room = (int)Math.Clamp(Math.Floor(((float)Maximum.GetValue(resource) - inbound.Level(resource)) * ratio + .0001), 0, quantity);
                }
                int count = Math.Min(room, Math.Max(0, (market.Prices.InDemand(prefab) ? 16 : 8) - current));
                int bid = market.Prices.BasePrice(prefab, false);
                int sold = 0;
                for (; sold < count; sold++)
                {
                    int price = Price(bid, current + sold, false);
                    if (price <= 0 || funds < price) break;
                    funds -= price;
                    total += price;
                }
                if (sold == 0) continue;
                if (resource != null) inbound.Add(resource, id, sold / (double)ratio);
                if (commit) looseSales.Add((id, prefab, sold, resource, shop, entry));
            }
            if (commit && total > 0)
            {
                foreach (var (id, count) in boxSales)
                {
                    var item = ItemPrefab.Prefabs[id.ToIdentifier()];
                    var resource = market.Category(item);
                    Move(resource, item, count);
                    int left = ship.BoxedCargo[id] - count;
                    if (left == 0) ship.BoxedCargo.Remove(id);
                    else ship.BoxedCargo[id] = left;
                }
                foreach (var (lot, resource) in deliveries)
                {
                    MoveLot(lot, resource, 1);
                    ship.BulkCargo.Remove(lot);
                }
                foreach (var (id, item, count, resource, shop, entry) in looseSales)
                {
                    if (resource != null) UpdateAmount.Invoke(resource, new object[] { item, count / FleetCrates.PhysicalRatio(resource, item) });
                    else if (entry != null) entry.Quantity += count;
                    else shop.Stock.Add(new PurchasedItem(item, count, 0));
                    if (ship.Cargo[id] == count) ship.Cargo.Remove(id);
                    else ship.Cargo[id] -= count;
                }
                market.PayForGoods(total);
                ship.Wallet += total;
                market.Sync();
            }
            return total;
        }
    }
}
