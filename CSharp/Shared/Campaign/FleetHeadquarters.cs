using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Barotrauma;
using Barotrauma.Networking;

namespace AIC.Components
{
    internal enum FleetKind { Independent, Trader }

    internal static class FleetHeadquarters
    {
        private const string Request = "aic.hq.request.1", Reply = "aic.hq.reply.1";
        internal const string SinglePlayerCommissionPayer = "singleplayer";
        private static bool enabled;
        internal static string Feedback { get; private set; } = "";

        private static Submarine Station(Location port) =>
            port != null && Level.IsLoadedOutpost && Level.Loaded.StartLocation == port && RelayCampaign.Map?.CurrentLocation == port
                ? Level.Loaded.StartOutpost : null;

        // The builder adds a PlacedModule only when construction has actually been applied.
        // Older saved modules can be identified by the same blueprint name used by the DLC.
        internal static bool Accessible(Location port) => Station(port) is Submarine sub && RelayCampaign.Owns(port) &&
            sub.OutpostModules.Any(module => module.Category == "aicfleetcommand" ||
                module.Info?.Name == TextManager.Get("submarine.name.aic_gdf_adminmodule").Value);

        internal static bool HasShipyard(Location port) => Station(port) is Submarine sub &&
            (sub.OutpostModules.Any(m => m.Category == "shipyard" || m.Info?.OutpostModuleInfo?.ModuleFlags.Any(IsShipyard) == true) ||
             Hull.HullList.Any(h => h.Submarine == sub && h.OutpostModuleTags.Any(IsShipyard)));

        private static bool IsShipyard(Identifier tag) => tag == "ownedoutpostshipyardmodule" || tag == "shipyardmodule";
        internal sealed record BuildQuote(int Price, int Shifts, int Materials, int StartingFunds, int RepairCost);
        internal static readonly ImmutableArray<string> RepairSupplies = ImmutableArray.Create("steel", "copper", "rubber");

        private static int RepairSupplyPrice()
        {
            long total = 0;
            foreach (string id in RepairSupplies)
            {
                if (!ItemPrefab.Prefabs.TryGet(id.ToIdentifier(), out var item) || item.DefaultPrice?.Price is not > 0) return 0;
                total += item.DefaultPrice.Price;
            }
            return total <= int.MaxValue ? (int)total : 0;
        }

        internal static BuildQuote Quote(Location port, FleetModels.BuildModel model, FleetKind kind, int funding, bool repairKit = false)
        {
            if (model == null || funding is < 0 or > 2 || !Enum.IsDefined(typeof(FleetKind), kind)) return null;
            int standard = kind == FleetKind.Trader ? MerchantFloat : 3000;
            int funds = funding == 0 ? standard / 2 : funding == 1 ? standard : standard * 2;
            bool yard = HasShipyard(port);
            int repairCost = repairKit && model.Capacity >= RepairSupplies.Length ? RepairSupplyPrice() : 0;
            long price = model.BasePrice + (yard ? 0L : 4000L * model.Tier) + funds + repairCost;
            if (price > int.MaxValue) return null;
            return new BuildQuote((int)price, 2 * model.Tier + (yard ? 0 : 2), yard ? 2 * model.Tier : 0, funds, repairCost);
        }

        internal static void Install()
        {
            enabled = true;
#if SERVER
            LuaCsSetup.Instance.Networking.Receive(Request, (IReadMessage msg, Client sender) =>
            {
                if (!enabled || sender?.InGame != true || msg.LengthBytes > 1024 ||
                    RelayCampaign.Map is not Map map || msg.ReadString() != map.Seed) return;
                var port = RelayCampaign.At(msg.ReadInt32());
                string action = msg.ReadString(), fleet = msg.ReadString(), value = msg.ReadString();
                int location = msg.ReadInt32(), other = msg.ReadInt32();
                string target = msg.ReadString();
                bool spending = action is "build" or "cancelbuild" or "hire" or "renew" or "fund" or "withdraw" or "refit" or "upgrade";
                bool allowed = sender.Character is { Removed: false, IsDead: false } &&
                    CampaignMode.AllowedToManageCampaign(sender, ClientPermissions.ManageCampaign) &&
                    (!spending || CampaignMode.AllowedToManageWallets(sender));
                string result = allowed ? Execute(port, action, fleet, value, location, other, target, sender) : "denied";
                var answer = LuaCsSetup.Instance.Networking.Start(Reply);
                answer.WriteString(map.Seed);
                answer.WriteString(result);
                LuaCsSetup.Instance.Networking.Send(answer, sender.Connection);
            });
#else
            LuaCsSetup.Instance.Networking.Receive(Reply, (IReadMessage msg) =>
            {
                if (enabled && RelayCampaign.Map is Map map && msg.ReadString() == map.Seed) Report(msg.ReadString());
            });
#endif
        }

        internal static void Dispose() { enabled = false; Feedback = ""; }

#if CLIENT
        internal static void Report(string key)
        {
            Feedback = TextManager.Get("aic.hq.result." + key).Value;
            FleetHeadquartersUI.Refresh();
        }
        internal static void Send(Location port, string action, string fleet = "", string value = "",
            int location = -1, int other = -1, string target = "")
        {
            if (!enabled || port == null) return;
            if (GameMain.Client == null)
            {
                Report(Execute(port, action, fleet, value, location, other, target, null));
                return;
            }
            var msg = LuaCsSetup.Instance.Networking.Start(Request);
            msg.WriteString(RelayCampaign.Map.Seed);
            msg.WriteInt32(port.LocationIndex);
            msg.WriteString(action); msg.WriteString(fleet); msg.WriteString(value);
            msg.WriteInt32(location); msg.WriteInt32(other); msg.WriteString(target ?? "");
            LuaCsSetup.Instance.Networking.Send(msg);
        }
#endif
        private static bool Parse<T>(string text, out T parsed) where T : struct, Enum =>
            Enum.TryParse(text, true, out parsed) && Enum.IsDefined(typeof(T), parsed);

        internal const int MerchantFloat = 6000;
        internal static void RemitTradingProceeds(FleetRecord ship, int revenue)
        {
            if (!ship.PlayerOwned || !ship.Merchant || revenue <= 0) return;
            ship.SettleArrears();
            int surplus = Math.Min(revenue, ship.Wallet - MerchantFloat);
            if (surplus <= 0) return;
            var home = RelayCampaign.At(ship.HomePort);
            int remittance = Math.Min(surplus, FleetMarkets.PortWealthMarks(home, true));
            if (remittance > 0 && FleetMarkets.PortWealthMarks(home, true, remittance) >= remittance)
                ship.Wallet -= remittance;
        }

        private static string Execute(Location port, string action, string fleet, string value, int location, int other, string target, Client payer)
        {
            if (!Accessible(port)) return "denied";
            if (action == "build") return Parse(value, out FleetKind kind) && other is 0 or 1
                ? FleetCampaign.OrderHull(port, kind, target, location, other == 1, payer) : "refused";
            if (action == "cancelbuild") return FleetCampaign.CancelCommission(port, payer);
            var ship = FleetCampaign.Find(fleet);
            if (ship == null) return "gone";
            if (action == "refit") return FleetArmament.Refit(port, ship, location, value, target, other, payer);
            if (action == "upgrade")
            {
                if (Parse(value, out FleetUpgradeProject project))
                    return FleetUpgrades.Purchase(port, ship, project, other, payer);
                if (Parse(value, out FleetUpgrade category))
                    return FleetUpgrades.Purchase(port, ship, FleetUpgrades.PrimaryProject(category), other, payer);
                return "refused";
            }
            if (action == "hire")
            {
                int fee = FleetCommandContracts.Quote(ship, location);
                if (!CanPay(port, fee, payer)) return "funds";
                bool paymentFailed = false;
                bool hired = FleetCommandContracts.Hire(ship, port, location, amount =>
                {
                    bool paid = Pay(port, amount, payer);
                    paymentFailed = !paid;
                    return paid;
                });
                return hired ? "hired" : paymentFailed ? "funds" : "refused";
            }
            if (action == "renew")
            {
                if (!FleetCommandContracts.Hired(ship) || !FleetCommandContracts.BelongsTo(ship, port) || location is not (4 or 8 or 12))
                    return "refused";
                int fee = FleetCommandContracts.Quote(ship, location);
                if (!CanPay(port, fee, payer)) return "funds";
                bool paymentFailed = false;
                bool renewed = FleetCommandContracts.Renew(ship, port, location, amount =>
                {
                    bool paid = Pay(port, amount, payer);
                    paymentFailed = !paid;
                    return paid;
                });
                return renewed ? "renewed" : paymentFailed ? "funds" : "refused";
            }
            if (!ship.PlayerOwned && !FleetCommandContracts.BelongsTo(ship, port)) return "denied";
            bool done;
            switch (action)
            {
                case "mode": done = !(ship.PlayerOwned && ship.Merchant) && Parse(value, out FleetMode mode) && FleetCampaign.TrySetMode(ship, mode); break;
                case "biome": done = FleetCampaign.TrySetTradeBiome(ship, value); break;
                case "dispatch":
                    return FleetCampaign.AcceptPosting(ship, location, target);
                case "order":
                    if (ship.PlayerOwned && ship.Merchant || !Parse(value, out FleetOrder order)) return "denied";
                    return FleetCampaign.TryOrder(ship, order, location, other, target);
                case "fund":
                case "withdraw":
                    if (!ship.PlayerOwned || ship.Port != port.LocationIndex) return "dock";
                    bool withdraw = action == "withdraw";
                    if (withdraw ? ship.Wallet < 1000 : ship.Wallet > int.MaxValue - 1000) return "funds";
                    if (FleetMarkets.PortWealthMarks(port, withdraw, 1000) < 1000) return "funds";
                    ship.Wallet += withdraw ? -1000 : 1000;
                    ship.SettleArrears();
                    FleetCampaign.Changed();
                    done = true;
                    break;
                default: return "refused";
            }
            return done ? "ordered" : "refused";
        }

        private static Wallet WalletFor(Client payer) => GameMain.GameSession?.Campaign?.GetWallet(payer);

        internal static int AvailableFunds(Location port, Client payer)
        {
            var wallet = WalletFor(payer);
            if (wallet == null) return 0;
            long walletBalance = Math.Max(0, wallet.Balance);
            long total = walletBalance + FleetMarkets.PortWealthMarks(port, false);
            return (int)Math.Min(int.MaxValue, total);
        }

        internal static bool CanPay(Location port, int cost, Client payer) =>
            cost > 0 && AvailableFunds(port, payer) >= cost;

        internal static bool Pay(Location port, int cost, Client payer) => Pay(port, cost, payer, out _);

        internal static bool Pay(Location port, int cost, Client payer, out int personalPayment)
        {
            personalPayment = 0;
            if (cost <= 0) return false;
            var wallet = WalletFor(payer);
            if (wallet == null) return false;

            personalPayment = Math.Min(cost, Math.Max(0, wallet.Balance));
            int stationPayment = cost - personalPayment;
            if (stationPayment > 0 && FleetMarkets.PortWealthMarks(port, false) < stationPayment) return false;
            if (personalPayment > 0 && !wallet.TryDeduct(personalPayment)) return false;
            if (stationPayment > 0 && FleetMarkets.PortWealthMarks(port, false, stationPayment) < stationPayment)
            {
                if (personalPayment > 0) wallet.Give(personalPayment);
                return false;
            }
            return true;
        }

        internal static Client FindCommissionPayer(FleetRecord order, Client requester)
        {
            if (string.IsNullOrEmpty(order?.CommissionPayer)) return null;
            if (requester != null && requester.AccountId.ToString() == order.CommissionPayer) return requester;
#if SERVER
            return GameMain.Server?.ConnectedClients.FirstOrDefault(client => client.InGame &&
                client.AccountId.ToString() == order.CommissionPayer);
#else
            return null;
#endif
        }
    }

    internal static partial class FleetCampaign
    {
        internal static FleetRecord CommissionPending(Location port) =>
            port != null && RelayCampaign.Map is Map map && registries.TryGetValue(map, out var state)
                ? state.Commissions.FirstOrDefault(s => s.HomePort == port.LocationIndex) : null;

        internal static string OrderHull(Location port, FleetKind kind, string modelKey, int funding, bool repairKit, Client payer)
        {
            var map = RelayCampaign.Map;
            if (GameMain.NetworkMember?.IsClient == true || !FleetHeadquarters.Accessible(port)) return "denied";
            var registry = Ensure(map);
            if (CommissionPending(port) != null) return "busy";
            if (funding is < 0 or > 2 || !Enum.IsDefined(typeof(FleetKind), kind)) return "refused";
            if (string.IsNullOrEmpty(modelKey)) return "nomodel";
            var model = FleetModels.Buildable(port).FirstOrDefault(m => m.Key == modelKey);
            if (model == null) return "nomodel";
            var quote = FleetHeadquarters.Quote(port, model, kind, funding, repairKit);
            if (quote == null) return "funds";
            if (repairKit && quote.RepairCost <= 0) return "refused";
            int price = quote.Price;
            if (!FleetHeadquarters.CanPay(port, price, payer)) return "funds";
            int materials = quote.Materials;
            var sub = Level.Loaded.StartOutpost;
            var boxes = Item.ItemList.Where(i => !i.Removed && i.Condition > 0 && i.Prefab.Identifier == "constructionmaterials" &&
                i.Submarine == sub && i.GetRootInventoryOwner() is not Character && Entity.Spawner?.IsInRemoveQueue(i) == false)
                .Take(materials).ToArray();
            int virtualMaterials = materials - boxes.Length;
            var stock = FleetCrates.WarehouseStock(port);
            var materialId = "constructionmaterials".ToIdentifier();
            int storedMaterials = stock.TryGetValue(materialId, out int stored) ? stored : 0;
            if (virtualMaterials > storedMaterials) return "materials";
            var savedMaterials = FleetCrates.SavedPieces(port, "constructionmaterials".ToIdentifier());
            int ordinaryMaterials = storedMaterials - savedMaterials.Count;
            var savedToTake = virtualMaterials > ordinaryMaterials
                ? savedMaterials.Take(virtualMaterials - ordinaryMaterials).ToList()
                : new List<System.Xml.Linq.XElement>();
            int shifts = quote.Shifts;
            bool merchant = kind == FleetKind.Trader;
            var materialStates = boxes.Select(box => box.Save(new System.Xml.Linq.XElement("item")))
                .Concat(savedToTake.Select(state => new System.Xml.Linq.XElement(state))).ToList();
            var ship = new FleetRecord
            {
                Id = "commission-" + Guid.NewGuid().ToString("N"), PlayerOwned = true, Merchant = merchant,
                HomePort = port.LocationIndex, Port = port.LocationIndex, From = port.LocationIndex,
                TradeBiome = merchant ? port.Biome?.Identifier.Value ?? "" : "",
                Model = model.Model, ModelKey = model.Key, Capacity = model.Capacity,
                Mode = merchant ? FleetMode.Free : FleetMode.Command, Wallet = quote.StartingFunds,
                Activity = FleetActivity.Holding, Remaining = shifts, Duration = shifts,
                CommissionCost = price, CommissionMaterials = materials,
                CommissionFungibleMaterials = Math.Max(0, virtualMaterials - savedToTake.Count)
            };
            ship.CommissionMaterialStates.AddRange(materialStates);
            if (repairKit)
                foreach (var id in FleetHeadquarters.RepairSupplies) ship.Cargo.Add(id, 1);
            var random = new Random(ToolBox.StringToInt(ship.Id));
            var names = fleetNames[random.Next(fleetNames.Length)];
            string name = names.Name;
            int number = 1;
            while (registry.Ships.Concat(registry.Commissions).Any(s => s.Name == name)) name = names.Name + " " + ++number;
            ship.Name = name;
            ship.Captain = names.Captain;
            bool paymentFailed = false;
            bool PayAndRemovePhysical()
            {
                if (!FleetHeadquarters.Pay(port, price, payer, out int personalPayment)) { paymentFailed = true; return false; }
                ship.CommissionPersonalPayment = personalPayment;
                ship.CommissionPayer = personalPayment <= 0 ? "" :
                    payer == null ? FleetHeadquarters.SinglePlayerCommissionPayer : payer.AccountId.ToString();
                foreach (var box in boxes) Entity.Spawner.AddItemToRemoveQueue(box);
                return true;
            }
            bool paid = virtualMaterials > 0
                ? FleetCrates.TakeWarehousePieces(port,
                    new Dictionary<Identifier, int> { [materialId] = virtualMaterials },
                    savedToTake, PayAndRemovePhysical)
                : PayAndRemovePhysical();
            if (!paid) return paymentFailed ? "funds" : "materials";
            registry.Commissions.Add(ship);
            Changed();
            return "building";
        }

        private static bool TryLegacyCommissionRefund(FleetRecord order, out int cost, out int materials)
        {
            cost = 0;
            materials = 0;
            var hull = FleetModels.Resolve(order);
            if (hull == null || hull.Price <= 0 || hull.Tier < 1) return false;
            int shipyardDuration = 2 * hull.Tier;
            bool builtAtShipyard = order.Duration == shipyardDuration;
            if (!builtAtShipyard && order.Duration != shipyardDuration + 2) return false;

            long repairCost = 0;
            foreach (string id in FleetHeadquarters.RepairSupplies)
            {
                int count = order.Cargo.GetValueOrDefault(id);
                if (count <= 0) continue;
                if (!ItemPrefab.Prefabs.TryGet(id.ToIdentifier(), out var item) || item.DefaultPrice?.Price is not > 0)
                    return false;
                repairCost += (long)item.DefaultPrice.Price * count;
            }

            long total = hull.Price + (builtAtShipyard ? 0L : 4000L * hull.Tier) + order.Wallet + repairCost;
            if (total <= 0 || total > int.MaxValue) return false;
            cost = (int)total;
            materials = builtAtShipyard ? 2 * hull.Tier : 0;
            return true;
        }

        private static void AdvanceCommissions(Map map, Registry registry)
        {
            foreach (var ship in registry.Commissions.ToArray())
            {
                var home = map.Locations[ship.HomePort];
                if (!RelayCampaign.Owns(home) || --ship.Remaining > 0) continue;
                registry.Commissions.Remove(ship);
                ship.Wait(ship.Merchant ? FleetActivity.Trading : FleetActivity.Holding, 1);
                ship.CommissionCost = 0;
                ship.CommissionMaterials = 0;
                ship.CommissionPersonalPayment = 0;
                ship.CommissionPayer = "";
                ship.CommissionFungibleMaterials = 0;
                ship.CommissionMaterialStates.Clear();
                registry.Ships.Add(ship);
                FleetMarkets.EnsureInitialCargo(ship);
                FleetMarkets.Provision(ship, home, newFleet: true);
                Changed();
            }
        }

        internal static string CancelCommission(Location port, Client requester)
        {
            var order = CommissionPending(port);
            if (GameMain.NetworkMember?.IsClient == true || !FleetHeadquarters.Accessible(port) || order == null)
                return "refused";
            var registry = Ensure(RelayCampaign.Map);
            if (!registry.Commissions.Contains(order)) return "gone";
            int cost = order.CommissionCost;
            int materials = order.CommissionMaterials;
            int fungible = order.CommissionFungibleMaterials;
            if (cost <= 0)
            {
                if (!TryLegacyCommissionRefund(order, out cost, out int legacyMaterials)) return "refundunavailable";
                if (materials == 0 && fungible == 0 && order.CommissionMaterialStates.Count == 0)
                {
                    materials = legacyMaterials;
                    fungible = legacyMaterials;
                }
            }
            if (materials > 0 && fungible == 0 && order.CommissionMaterialStates.Count == 0)
                fungible = materials;

            int personalRefund = Math.Clamp(order.CommissionPersonalPayment, 0, cost);
            Wallet refundWallet = null;
            if (personalRefund > 0)
            {
                if (order.CommissionPayer == FleetHeadquarters.SinglePlayerCommissionPayer)
                {
#if SERVER
                    if (GameMain.Server != null) return "refundunavailable";
#endif
                    refundWallet = GameMain.GameSession?.Campaign?.GetWallet(null);
                }
                else if (string.IsNullOrEmpty(order.CommissionPayer)) return "refundunavailable";
                else
                {
                    var originalPayer = FleetHeadquarters.FindCommissionPayer(order, requester);
                    if (originalPayer == null) return "refundunavailable";
                    refundWallet = GameMain.GameSession?.Campaign?.GetWallet(originalPayer);
                }
                if (refundWallet == null) return "refundunavailable";
                if (refundWallet.Balance > FleetMarkets.WalletLimit - personalRefund) return "refundcapacity";
            }

            if (materials > 0 && !FleetCrates.ReturnCommissionMaterials(port,
                "constructionmaterials".ToIdentifier(), fungible, order.CommissionMaterialStates)) return "refundcapacity";
            FleetCampaign.ReturnStationPayment(port, cost - personalRefund, ownerOnly: true);
            if (personalRefund > 0) refundWallet.Give(personalRefund);
            registry.Commissions.Remove(order);
            Changed();
            return "cancelled";
        }
    }
}
