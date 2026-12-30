using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;
using Barotrauma;

namespace AIC.Components
{
    internal enum FleetActivity { Trading, Signing, Repairing, Sailing, Working, Holding, Distress }
    internal enum FleetJob { None, Trade, Freight, Beacon, Salvage, Relocate, Escort, Rescue, Nest, VolunteerBeacon, Procurement, Supply }
    internal enum FleetMode { Free, Explore, Command }
    internal enum FleetOrder { None, Move, Guard, Work, RepairBeacon, PatrolRelay, Follow, Intercept, Salvage, Assist, RepairPort, Dispatch }

    // Contents use native DLC resource quantities. One lot occupies one wholesale cargo slot.
    internal sealed record FleetBulkLot(string Category, Dictionary<string, float> Contents, float ItemRatio = 1f)
    {
        internal XElement Save() => new XElement("bulk", new XAttribute("category", Category), new XAttribute("ratio", ItemRatio), Contents.Select(pair =>
            new XElement("part", new XAttribute("item", pair.Key), new XAttribute("amount", pair.Value))));

        internal static FleetBulkLot Read(XElement element)
        {
            string category = (string)element.Attribute("category");
            if (string.IsNullOrWhiteSpace(category)) return null;
            float ratio = 1f;
            if (element.Attribute("ratio") is XAttribute storedRatio &&
                (!float.TryParse(storedRatio.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out ratio) ||
                 !float.IsFinite(ratio) || ratio <= 0)) return null;
            var contents = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in element.Elements("part"))
            {
                string id = (string)entry.Attribute("item");
                if (string.IsNullOrWhiteSpace(id) ||
                    !float.TryParse((string)entry.Attribute("amount"), NumberStyles.Float, CultureInfo.InvariantCulture, out float amount) ||
                    !float.IsFinite(amount) || amount <= 0 || !contents.TryAdd(id, amount)) return null;
            }
            return Math.Abs(contents.Values.Sum() - 1f) <= .001f ? new FleetBulkLot(category, contents, ratio) : null;
        }
    }

    internal sealed class FleetRecord
    {
        internal const int CrateSize = 10;
        internal string Id, Name, Captain, Model, ModelKey;
        internal bool Merchant;
        internal bool PlayerOwned;
        internal int HomePort = -1;
        internal int ContractShifts, ContractHome = -1;
        internal FleetMode Mode;
        internal FleetOrder Order;
        internal int OrderLocation = -1, OrderOther = -1;
        internal string OrderShip = "", WorkMission = "";
        internal StationOffer Dispatch;
        internal int DispatchTime;
        internal bool Collected;
        internal FleetBulkLot Consignment;
        internal string DispatchResult = "";
        internal int LastFee;
        internal bool BeaconWorkReady;
        // A lane worksite is represented by the route midpoint.  Keep this
        // separate from Job so the ship can enter a work state before it
        // reaches either endpoint of the connection.
        internal bool LaneWorkAtMidpoint;
        internal bool LaneWorkReturning;
        internal int LaneWorkHalfDuration;
        internal int LaneWorkReturnDuration;
        internal string TradeBiome = "";
        internal bool Directed => (PlayerOwned || FleetCommandContracts.Hired(this)) && Mode != FleetMode.Free;
        internal bool InitialCargoIssued;
        internal int HullUpgrade, BulkheadUpgrade, EngineUpgrade, EmergencyThrusterUpgrade;
        internal int ReactorUpgrade, CircuitBreakerUpgrade, StabilizedMountUpgrade, MechanicalUpgrade;
        internal bool Provisioned;
        internal int Port = -1, From = -1, To = -1, Destination = -1, PreviousPort = -1;
        internal int OperatingArrears;
        internal int WorkTravelExpenses;
        internal int WorkTravelFunded;
        internal int WorkTravelBudget;
        internal int DispatchTravelExpenses;
        internal int DispatchTravelFunded;
        internal int DispatchTravelBudget;
        internal bool DispatchCompleted;
        internal int CommissionCost, CommissionMaterials;
        internal int CommissionPersonalPayment;
        internal string CommissionPayer = "";
        internal int CommissionFungibleMaterials;
        internal readonly List<XElement> CommissionMaterialStates = new();
        internal void SettleArrears()
        {
            int paid = Math.Min(OperatingArrears, Wallet);
            Wallet -= paid;
            OperatingArrears -= paid;
        }
        internal int Wallet, Capacity, Remaining = 1, Duration = 1;
        internal FleetDamage Damage = new();
        internal int CrewLossMask;
        internal int DistressSerial;
        internal bool LegRiskSettled;
        internal int BattleRounds, BattleStep = -1;
        internal string BattleOutcome = "";
        // Last report only, in crates. Actual inventory lives in BoxedCargo, in pieces.
        internal readonly Dictionary<string, int> BattleSalvage = new();
        internal int Condition => Damage.Condition;
        internal int JobStart = -1, JobEnd = -1;
        internal string Target = "";
        internal string EscortId = "";
        internal int EscortFee;
        internal ushort CaptainEntity;
        internal FleetActivity Activity;
        internal FleetJob Job;
        // Loose physical goods from older campaigns, salvage and shipboard stores.
        internal Dictionary<string, int> Cargo = new(StringComparer.OrdinalIgnoreCase);
        // Retained mission ore awaiting room in the issuing station's warehouse.
        internal readonly Dictionary<(int Port, Identifier Mineral), int> MiningDeliveries = new();
        internal readonly Dictionary<int, string> Armament = new();
        internal readonly Dictionary<string, int> BoxedCargo = new(StringComparer.OrdinalIgnoreCase);
        internal readonly List<FleetBulkLot> BulkCargo = new();
        internal readonly Dictionary<string, int> RetailStock = new(StringComparer.OrdinalIgnoreCase);
        internal int RetailPort = -1, LastSupplyPort = -1;
        internal int RetailCapacity => Merchant ? 32 : 16;
        // Null until this fleet's first trade. Only the original loose captain's stock can be sold.
        internal Dictionary<string, int> CaptainStock;
        internal readonly List<RecoveryLot> Recovery = new();
        // Manifests, including old ones, store pieces. A partially filled crate takes one hold slot.
        internal int BoxedSlots => BoxedCargo.Sum(pair =>
        {
            int capacity = ItemPrefab.Prefabs.TryGet(pair.Key.ToIdentifier(), out var item) ? FleetCrates.PackSize(item) : 0;
            if (capacity < 1) capacity = FleetCrates.BoxSize; // unavailable cargo retains its original hold allocation
            return 1 + (pair.Value - 1) / capacity;
        });
        internal int Occupied => Cargo.Values.Sum() + MiningDeliveries.Values.Sum() + BoxedSlots + BulkCargo.Count + Recovery.Sum(lot => lot.Slots);
        internal bool IsBeaconJob => Job is FleetJob.Beacon or FleetJob.VolunteerBeacon;
        internal bool CanVolunteerForBeacon => Dispatch == null && !Directed && !Merchant && Damage.Worst < 2 && CrewLossMask != 15 &&
            string.IsNullOrEmpty(EscortId) && string.IsNullOrEmpty(Target) && Recovery.Count == 0 &&
            (Port >= 0 && Job == FleetJob.None && Activity == FleetActivity.Signing ||
             Port < 0 && Job is (FleetJob.None or FleetJob.Relocate) && Activity == FleetActivity.Sailing);

        internal string Label
        {
            get
            {
                if (Dispatch != null && Activity != FleetActivity.Distress) return Dispatch.Title;
                string assignment = WorkMission.Length > 0 ? WorkMission : OrderShip;
                if (Order == FleetOrder.Work && Activity != FleetActivity.Distress && assignment.Length > 0 &&
                    MissionPrefab.Prefabs.TryGet(assignment.Split('/')[0].ToIdentifier(), out var job))
                    return job.Name.Value;
                if (Order == FleetOrder.Work && Activity == FleetActivity.Holding)
                    return TextManager.Get("aic.fleet.hq.workwaiting").Value;
                if (!Directed && Activity == FleetActivity.Holding)
                {
                    string plan = Job switch
                    {
                        FleetJob.Salvage => "towreck",
                        FleetJob.Rescue => "torescue",
                        FleetJob.Beacon or FleetJob.VolunteerBeacon => "tobeacon",
                        FleetJob.Escort => "escorting",
                        FleetJob.Freight => "freight",
                        FleetJob.Trade => "carrying",
                        _ when Damage.Worst >= 2 => "repairing",
                        _ => "freeplanning"
                    };
                    return TextManager.Get("aic.fleet." + plan).Value;
                }
                if (Directed && Order != FleetOrder.None &&
                    (Activity is FleetActivity.Working or FleetActivity.Holding ||
                     Activity is (FleetActivity.Sailing or FleetActivity.Signing) && Order == FleetOrder.Intercept))
                    return TextManager.Get("aic.fleet.hq.order." + Order).Value;
                string key = Activity switch
                {
                    FleetActivity.Repairing => "repairing",
                    FleetActivity.Trading => "trading",
                    FleetActivity.Signing => "signing",
                    FleetActivity.Holding => "waiting",
                    FleetActivity.Distress => "distress",
                    FleetActivity.Working => Job switch { FleetJob.Rescue => "rescuing", FleetJob.Beacon or FleetJob.VolunteerBeacon => "repairbeacon",
                        FleetJob.Nest => "nest", _ => "salvaging" },
                    _ => Job switch
                    {
                        FleetJob.Beacon or FleetJob.VolunteerBeacon => "tobeacon", FleetJob.Salvage => "towreck",
                        FleetJob.Escort => "escorting", FleetJob.Rescue => "torescue",
                        FleetJob.Freight => "freight", FleetJob.Trade => "carrying",
                        FleetJob.Relocate when !Directed => "freevoyage", _ => "sailing"
                    }
                };
                return Barotrauma.TextManager.Get("aic.fleet." + key).Value;
            }
        }

        internal XElement Save(bool snapshot)
        {
            var x = new XElement("ship", new XAttribute("id", Id), new XAttribute("name", Name),
                new XAttribute("captain", Captain), new XAttribute("model", Model), new XAttribute("merchant", Merchant),
                new XAttribute("port", Port), new XAttribute("from", From), new XAttribute("to", To),
                new XAttribute("dest", Destination), new XAttribute("previous", PreviousPort),
                new XAttribute("wallet", Wallet), new XAttribute("capacity", Capacity), new XAttribute("condition", Condition),
                new XAttribute("remaining", Remaining), new XAttribute("duration", Duration), new XAttribute("activity", Activity),
                new XAttribute("job", Job), new XAttribute("issuer", JobStart), new XAttribute("end", JobEnd),
                new XAttribute("target", Target), new XAttribute("crewloss", CrewLossMask),
                new XAttribute("incident", DistressSerial), new XAttribute("risksettled", LegRiskSettled), Damage.Save());
            x.SetAttributeValue("boxcapacity", true);
            x.SetAttributeValue("hullupgrade", HullUpgrade);
            x.SetAttributeValue("bulkheadupgrade", BulkheadUpgrade);
            x.SetAttributeValue("engineupgrade", EngineUpgrade);
            x.SetAttributeValue("emergencythrusterupgrade", EmergencyThrusterUpgrade);
            x.SetAttributeValue("reactorupgrade", ReactorUpgrade);
            x.SetAttributeValue("circuitbreakerupgrade", CircuitBreakerUpgrade);
            x.SetAttributeValue("stabilizedmountupgrade", StabilizedMountUpgrade);
            x.SetAttributeValue("mechanicalupgrade", MechanicalUpgrade);
            if (Provisioned) x.SetAttributeValue("provisioned", true);
            if (BattleRounds > 0)
            {
                var battle = new XElement("battle", new XAttribute("rounds", BattleRounds),
                    new XAttribute("step", BattleStep), new XAttribute("result", BattleOutcome));
                WriteStock(battle, "salvage", BattleSalvage);
                x.Add(battle);
            }
            if (HomePort >= 0) x.SetAttributeValue("homeport", HomePort);
            if (CommissionCost > 0) x.SetAttributeValue("commissioncost", CommissionCost);
            if (CommissionPersonalPayment > 0) x.SetAttributeValue("commissionpersonal", CommissionPersonalPayment);
            if (!string.IsNullOrEmpty(CommissionPayer)) x.SetAttributeValue("commissionpayer", CommissionPayer);
            if (CommissionMaterials > 0) x.SetAttributeValue("commissionmaterials", CommissionMaterials);
            if (CommissionFungibleMaterials > 0) x.SetAttributeValue("commissionfungiblematerials", CommissionFungibleMaterials);
            foreach (var state in CommissionMaterialStates) x.Add(new XElement("commissionmaterialstate", new XElement(state)));
            if (TradeBiome.Length > 0) x.SetAttributeValue("tradebiome", TradeBiome);
            if (ContractShifts > 0)
            {
                x.SetAttributeValue("contractshifts", ContractShifts);
                x.SetAttributeValue("contracthome", ContractHome);
            }
            if (PlayerOwned || ContractShifts > 0)
            {
                x.SetAttributeValue("playerowned", PlayerOwned);
                x.SetAttributeValue("mode", Mode);
                x.SetAttributeValue("order", Order);
                x.SetAttributeValue("orderlocation", OrderLocation);
                x.SetAttributeValue("orderother", OrderOther);
                if (OrderShip.Length > 0) x.SetAttributeValue("ordership", OrderShip);
                if (WorkMission.Length > 0) x.SetAttributeValue("workmission", WorkMission);
                if (BeaconWorkReady) x.SetAttributeValue("beaconready", true);
            }
            if (LaneWorkAtMidpoint) x.SetAttributeValue("laneworkmidpoint", true);
            if (LaneWorkReturning) x.SetAttributeValue("laneworkreturning", true);
            if (LaneWorkHalfDuration > 0) x.SetAttributeValue("laneworkhalf", LaneWorkHalfDuration);
            if (LaneWorkReturnDuration > 0) x.SetAttributeValue("laneworkreturn", LaneWorkReturnDuration);
            if (Dispatch != null)
            {
                x.Add(Dispatch.Save());
                x.SetAttributeValue("dispatchtime", DispatchTime);
                if (DispatchCompleted) x.SetAttributeValue("dispatchcompleted", true);
                if (Collected) x.SetAttributeValue("collected", true);
            }
            if (DispatchResult.Length > 0)
            {
                x.SetAttributeValue("dispatchresult", DispatchResult);
                x.SetAttributeValue("lastfee", LastFee);
            }
            if (!string.IsNullOrEmpty(ModelKey)) x.SetAttributeValue("modelkey", ModelKey);
            if (InitialCargoIssued) x.SetAttributeValue("initialcargoissued", true);
            if (OperatingArrears > 0) x.SetAttributeValue("operatingdebt", OperatingArrears);
            if (WorkTravelExpenses > 0) x.SetAttributeValue("worktravelexpenses", WorkTravelExpenses);
            if (WorkTravelFunded > 0) x.SetAttributeValue("worktravelfunded", WorkTravelFunded);
            if (WorkTravelBudget > 0) x.SetAttributeValue("worktravelbudget", WorkTravelBudget);
            if (DispatchTravelExpenses > 0) x.SetAttributeValue("dispatchtravelexpenses", DispatchTravelExpenses);
            if (DispatchTravelFunded > 0) x.SetAttributeValue("dispatchtravelfunded", DispatchTravelFunded);
            if (DispatchTravelBudget > 0) x.SetAttributeValue("dispatchtravelbudget", DispatchTravelBudget);
            if (snapshot) x.SetAttributeValue("entity", (int)CaptainEntity);
            if (!string.IsNullOrEmpty(EscortId))
            {
                x.SetAttributeValue("escort", EscortId);
                x.SetAttributeValue("escortfee", EscortFee);
            }
            WriteStock(x, "cargo", Cargo);
            foreach (var (slot, weapon) in Armament.OrderBy(p => p.Key))
                x.Add(new XElement("mount", new XAttribute("slot", slot), new XAttribute("weapon", weapon)));
            foreach (var (delivery, count) in MiningDeliveries)
                x.Add(new XElement("miningdelivery", new XAttribute("port", delivery.Port),
                    new XAttribute("item", delivery.Mineral.Value), new XAttribute("amount", count)));
            WriteStock(x, "boxed", BoxedCargo);
            foreach (var lot in BulkCargo)
            {
                var entry = lot.Save();
                if (Dispatch != null && ReferenceEquals(lot, Consignment)) entry.SetAttributeValue("offer", Dispatch.Id);
                x.Add(entry);
            }
            WriteStock(x, "retail", RetailStock);
            if (LastSupplyPort >= 0) x.SetAttributeValue("supplyport", LastSupplyPort);
            if (RetailPort >= 0) x.SetAttributeValue("retailport", RetailPort);
            if (CaptainStock != null)
                x.Add(new XElement("captainstock", CaptainStock.Where(k => k.Value > 0)
                    .Select(k => new XElement("item", new XAttribute("id", k.Key), new XAttribute("count", k.Value)))));
            foreach (var lot in Recovery)
                x.Add(new XElement("salvage", new XAttribute("source", lot.Source), new XAttribute("template", lot.Template),
                    new XAttribute("route", lot.Route), new XAttribute("draw", lot.Draw), new XAttribute("points", lot.Points),
                    new XAttribute("slots", lot.Slots)));
            return x;
        }

        private static void WriteStock(XElement ship, string row, Dictionary<string, int> stock)
        {
            foreach (var item in stock.Where(k => k.Value > 0))
                ship.Add(new XElement(row, new XAttribute("item", item.Key), new XAttribute("amount", item.Value)));
        }

        private static void ReadStock(XElement ship, string row, Dictionary<string, int> stock)
        {
            foreach (var entry in ship.Elements(row))
            {
                string id = (string)entry.Attribute("item");
                if (!string.IsNullOrWhiteSpace(id) && int.TryParse((string)entry.Attribute("amount"), out int count) && count > 0)
                    stock[id] = count;
            }
        }

        internal static FleetRecord Read(XElement x)
        {
            int Int(string key, int fallback) => (int?)x.Attribute(key) ?? fallback;
            var ship = new FleetRecord
            {
                Id = (string)x.Attribute("id"), Name = (string)x.Attribute("name"), Captain = (string)x.Attribute("captain"),
                Model = (string)x.Attribute("model"), ModelKey = (string)x.Attribute("modelkey"),
                Merchant = (bool?)x.Attribute("merchant") == true,
                HomePort = Int("homeport", -1), PlayerOwned = (bool?)x.Attribute("playerowned") == true,
                ContractShifts = Math.Max(0, Int("contractshifts", 0)), ContractHome = Int("contracthome", -1),
                TradeBiome = (string)x.Attribute("tradebiome") ?? "",
                Mode = Enum.TryParse((string)x.Attribute("mode"), out FleetMode mode) ? mode : FleetMode.Free,
                Order = Enum.TryParse((string)x.Attribute("order"), out FleetOrder order) ? order : FleetOrder.None,
                OrderLocation = Int("orderlocation", -1), OrderOther = Int("orderother", -1),
                OrderShip = (string)x.Attribute("ordership") ?? "", WorkMission = (string)x.Attribute("workmission") ?? "",
                BeaconWorkReady = (bool?)x.Attribute("beaconready") == true,
                LaneWorkAtMidpoint = (bool?)x.Attribute("laneworkmidpoint") == true ||
                    (bool?)x.Attribute("salvageatwreck") == true,
                LaneWorkReturning = (bool?)x.Attribute("laneworkreturning") == true,
                LaneWorkHalfDuration = Math.Max(0, Int("laneworkhalf", 0)),
                LaneWorkReturnDuration = Math.Max(0, Int("laneworkreturn", 0)),
                InitialCargoIssued = (bool?)x.Attribute("initialcargoissued") == true,
                Port = Int("port", -1), From = Int("from", -1), To = Int("to", -1), Destination = Int("dest", -1),
                PreviousPort = Int("previous", -1), JobStart = Int("issuer", -1), JobEnd = Int("end", -1),
                CommissionCost = Math.Max(0, Int("commissioncost", 0)), CommissionMaterials = Math.Max(0, Int("commissionmaterials", 0)),
                CommissionPersonalPayment = Math.Max(0, Int("commissionpersonal", 0)),
                CommissionPayer = (string)x.Attribute("commissionpayer") ?? "",
                CommissionFungibleMaterials = Math.Max(0, Int("commissionfungiblematerials", 0)),
                HullUpgrade = Math.Clamp(Int("hullupgrade", 0), 0, 3),
                BulkheadUpgrade = Math.Clamp(Int("bulkheadupgrade", 0), 0, 3),
                EngineUpgrade = Math.Clamp(Int("engineupgrade", 0), 0, 3),
                EmergencyThrusterUpgrade = Math.Clamp(Int("emergencythrusterupgrade", 0), 0, 3),
                ReactorUpgrade = Math.Clamp(Int("reactorupgrade", 0), 0, 3),
                CircuitBreakerUpgrade = Math.Clamp(Int("circuitbreakerupgrade", 0), 0, 3),
                StabilizedMountUpgrade = Math.Clamp(Int("stabilizedmountupgrade", 0), 0, 3),
                MechanicalUpgrade = Math.Clamp(Int("mechanicalupgrade", 0), 0, 3),
                Provisioned = (bool?)x.Attribute("provisioned") == true,
                Target = (string)x.Attribute("target") ?? "", Wallet = Math.Max(0, Int("wallet", 0)),
                EscortId = (string)x.Attribute("escort") ?? "", EscortFee = Math.Max(0, Int("escortfee", 0)),
                Capacity = Math.Max(1, Int("capacity", 40)), Damage = FleetDamage.Read(x.Element("damage"), Int("condition", 100)),
                CrewLossMask = Int("crewloss", 0) & 15,
                DistressSerial = Math.Max(0, Int("incident", 0)), LegRiskSettled = (bool?)x.Attribute("risksettled") == true,
                Remaining = Math.Max(0, Int("remaining", 1)), Duration = Math.Max(1, Int("duration", 1)),
                Activity = Enum.TryParse((string)x.Attribute("activity"), out FleetActivity state) ? state : FleetActivity.Trading,
                Job = Enum.TryParse((string)x.Attribute("job"), out FleetJob job) ? job : FleetJob.None,
                CaptainEntity = (ushort)Int("entity", 0), LastSupplyPort = Int("supplyport", -1), RetailPort = Int("retailport", -1)
            };
            if (ship.LaneWorkAtMidpoint && (ship.LaneWorkHalfDuration == 0 || ship.LaneWorkReturnDuration == 0))
            {
                ship.LaneWorkHalfDuration = Math.Max(1, ship.Duration / 2);
                ship.LaneWorkReturnDuration = Math.Max(1, ship.Duration - ship.LaneWorkHalfDuration);
            }
            ship.CommissionMaterialStates.AddRange(x.Elements("commissionmaterialstate").Elements().Select(state => new XElement(state)));
            if ((bool?)x.Attribute("boxcapacity") != true && FleetModels.Resolve(ship)?.CargoCapacity is int modelCapacity && modelCapacity > 0)
                ship.Capacity = modelCapacity;
            ship.OperatingArrears = Math.Max(0, Int("operatingdebt", 0));
            ship.WorkTravelExpenses = Math.Max(0, Int("worktravelexpenses", 0));
            ship.WorkTravelFunded = Math.Max(0, Int("worktravelfunded", 0));
            ship.WorkTravelBudget = Math.Max(0, Int("worktravelbudget", 0));
            ship.DispatchTravelExpenses = Math.Max(0, Int("dispatchtravelexpenses", 0));
            ship.DispatchTravelFunded = Math.Max(0, Int("dispatchtravelfunded", 0));
            ship.DispatchTravelBudget = Math.Max(0, Int("dispatchtravelbudget", 0));
            ship.WorkTravelFunded = Math.Min(ship.WorkTravelFunded, ship.WorkTravelExpenses);
            ship.DispatchTravelFunded = Math.Min(ship.DispatchTravelFunded, ship.DispatchTravelExpenses);
            if (x.Element("battle") is XElement battle)
            {
                ship.BattleRounds = Math.Clamp(battle.GetAttributeInt("rounds",0),0,4);
                ship.BattleStep = battle.GetAttributeInt("step",-1);
                ship.BattleOutcome = battle.GetAttributeString("result","");
                ReadStock(battle, "salvage", ship.BattleSalvage);
            }
            ReadStock(x, "cargo", ship.Cargo);
            foreach (var entry in x.Elements("mount"))
                if (int.TryParse((string)entry.Attribute("slot"), out int slot) && slot is > 0 and <= ushort.MaxValue &&
                    (string)entry.Attribute("weapon") is string weapon && !string.IsNullOrWhiteSpace(weapon))
                    ship.Armament.TryAdd(slot, weapon);
            foreach (var delivery in x.Elements("miningdelivery"))
            {
                var mineral = delivery.GetAttributeIdentifier("item", Identifier.Empty);
                if (!mineral.IsEmpty && (int?)delivery.Attribute("port") is int port && port >= 0 &&
                    (int?)delivery.Attribute("amount") is int count && count > 0)
                    ship.MiningDeliveries.TryAdd((port, mineral), count);
            }
            ReadStock(x, "boxed", ship.BoxedCargo);
            ship.Dispatch = StationOffer.Read(x.Element("offer"));
            ship.DispatchCompleted = ship.Dispatch != null && (bool?)x.Attribute("dispatchcompleted") == true;
            ship.DispatchTravelBudget = Math.Min(ship.DispatchTravelBudget, ship.Dispatch?.TravelBudget ?? 0);
            if (ship.Dispatch == null)
            {
                ship.DispatchTravelExpenses = 0;
                ship.DispatchTravelFunded = 0;
                ship.DispatchTravelBudget = 0;
                ship.DispatchCompleted = false;
            }
            ship.DispatchTime = Math.Max(0, Int("dispatchtime", 0));
            ship.Collected = ship.Dispatch?.Service == StationService.Freight && (bool?)x.Attribute("collected") == true;
            ship.DispatchResult = (string)x.Attribute("dispatchresult") ?? "";
            ship.LastFee = Math.Max(0, Int("lastfee", 0));
            if (ship.Order == FleetOrder.Dispatch && ship.Dispatch == null) ship.Order = FleetOrder.None;
            foreach (var entry in x.Elements("bulk"))
            {
                if (FleetBulkLot.Read(entry) is not FleetBulkLot lot) continue;
                ship.BulkCargo.Add(lot);
                if (ship.Collected && (string)entry.Attribute("offer") == ship.Dispatch.Id) ship.Consignment = lot;
            }
            ReadStock(x, "retail", ship.RetailStock);
            if (x.Element("captainstock") is XElement personal)
            {
                ship.CaptainStock = new(StringComparer.OrdinalIgnoreCase);
                foreach (var e in personal.Elements("item"))
                    if ((string)e.Attribute("id") is string id && (int?)e.Attribute("count") is int quantity && quantity > 0)
                        ship.CaptainStock[id] = quantity;
            }
            foreach (var e in x.Elements("salvage"))
            {
                if ((string)e.Attribute("source") is not string source || (int?)e.Attribute("points") is not int points ||
                    (int?)e.Attribute("slots") is not int slots || points <= 0 || slots <= 0) continue;
                ship.Recovery.Add(new RecoveryLot(source, (string)e.Attribute("template") ?? "", (string)e.Attribute("route") ?? "",
                    (int?)e.Attribute("draw") ?? 0, points, slots));
            }
            // In the old format a working beacon always began with one shift left.
            if (ship.Job == FleetJob.Beacon && ship.Activity == FleetActivity.Working && ship.Duration == 1)
                ship.Wait(FleetActivity.Working, 2);
            return ship;
        }

        internal void Wait(FleetActivity activity, int steps)
        {
            Activity = activity;
            Remaining = Duration = Math.Max(1, steps);
        }
    }
}
