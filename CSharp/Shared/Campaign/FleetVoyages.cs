using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;

namespace AIC.Components
{
    internal static partial class FleetCampaign
    {
        private const int SailingCostPerShift = 50;
        private readonly record struct Passage(Location First, int Cost, int Tolls, int Shifts, Location Previous = null)
        {
            internal int Expenses => Tolls + Shifts * SailingCostPerShift;
        }

        private static void ChargeSailingShift(FleetRecord ship)
        {
            int reserved = ConsumeTravelBudget(ship, SailingCostPerShift);
            AddDispatchTravelExpense(ship, SailingCostPerShift, reserved);
            int personalCost = SailingCostPerShift - reserved;
            int paid = Math.Min(ship.Wallet, personalCost);
            ship.Wallet -= paid;
            ship.OperatingArrears += personalCost - paid;
            if (ship.Order == FleetOrder.Work) AddWorkTravelExpense(ship, SailingCostPerShift, reserved);
        }

        private static int ConsumeTravelBudget(FleetRecord ship, int expense)
        {
            if (ship?.Dispatch != null)
            {
                int paid = Math.Min(Math.Max(0, expense), ship.DispatchTravelBudget);
                ship.DispatchTravelBudget -= paid;
                return paid;
            }
            if (ship?.Order == FleetOrder.Work)
            {
                int paid = Math.Min(Math.Max(0, expense), ship.WorkTravelBudget);
                ship.WorkTravelBudget -= paid;
                return paid;
            }
            return 0;
        }

        private static int AvailableTravelBudget(FleetRecord ship) => ship?.Dispatch != null
            ? ship.DispatchTravelBudget : ship?.Order == FleetOrder.Work ? ship.WorkTravelBudget : 0;

        private static void AddWorkTravelExpense(FleetRecord ship, int expense, int funded = 0)
        {
            if (ship?.Order != FleetOrder.Work || expense <= 0) return;
            ship.WorkTravelExpenses = (int)Math.Min(int.MaxValue, (long)ship.WorkTravelExpenses + expense);
            ship.WorkTravelFunded = (int)Math.Min(int.MaxValue, (long)ship.WorkTravelFunded + funded);
        }

        private static void AddDispatchTravelExpense(FleetRecord ship, int expense, int funded = 0)
        {
            if (ship?.Dispatch == null || expense <= 0) return;
            ship.DispatchTravelExpenses = (int)Math.Min(int.MaxValue, (long)ship.DispatchTravelExpenses + expense);
            ship.DispatchTravelFunded = (int)Math.Min(int.MaxValue, (long)ship.DispatchTravelFunded + funded);
        }

        private static bool FriendlyRelayTransit(RelayRecord relay, FleetRecord ship) =>
            relay != null && ship != null && (ship.PlayerOwned || FleetCommandContracts.Hired(ship)) &&
            RelayCampaign.Owns(RelayCampaign.At(relay.Home));

        private static (int Shifts, int Toll) PassageTerms(LocationConnection route, FleetRecord ship = null)
        {
            var relay = RelayCampaign.Find(route);
            if (relay?.Active != true) return (4, 0);
            int speed = RelayUpgrades.Speed(relay.Upgrade);
            int toll = FriendlyRelayTransit(relay, ship) ? 0 : RelayUpgrades.Toll(relay.Upgrade);
            return ((4 + speed - 1) / speed, toll);
        }

        // A costly hunting ground remains traversable if it is the only usable passage.
        private static Dictionary<Location, Passage> Routes(Location origin, int funds, float slowdown = 1f,
            string biome = "", bool commanded = false, bool frontier = false, FleetRecord ship = null)
        {
            var choices = new Dictionary<Location, Passage> { [origin] = new Passage(null, 0, 0, 0) };
            var open = new PriorityQueue<Location, int>();
            open.Enqueue(origin, 0);
            while (open.TryDequeue(out Location here, out int cost))
            {
                var previous = choices[here];
                if (previous.Cost != cost) continue;
                if (frontier && here != origin && !here.Discovered) continue;
                foreach (var route in here.Connections)
                {
                    if (route.Locked || route.LevelData == null) continue;
                    var next = route.OtherLocation(here);
                    if (next == null || next.IsRadiated() || biome.Length > 0 && next.Biome?.Identifier.Value != biome) continue;
                    var terms = PassageTerms(route, ship);
                    int tolls = previous.Tolls + terms.Toll;
                    int legShifts = (int)Math.Ceiling(terms.Shifts * slowdown);
                    int shifts = previous.Shifts + legShifts;
                    int weight = cost + legShifts + terms.Toll / 600 +
                        (route.LevelData.HasHuntingGrounds ? 12 : 0) + (Dangerous(next) ? 10 : 0);
                    if ((long)tolls + shifts * SailingCostPerShift > funds || (!commanded && weight > 32) || (choices.TryGetValue(next, out var old) && old.Cost <= weight)) continue;
                    choices[next] = new Passage(previous.First ?? next, weight, tolls, shifts, here);
                    open.Enqueue(next, weight);
                }
            }
            choices.Remove(origin);
            return choices;
        }

        private static void Advance(Map map, FleetRecord ship)
        {
            if (ship.MiningDeliveries.Count > 0 && (uint)ship.Port < map.Locations.Count)
                UnloadMiningDeliveries(ship, map.Locations[ship.Port]);
            var route = ship.Port < 0 ? Connection(map, ship.From, ship.To) : null;
            if (ship.Port < 0 && (ship.LaneWorkAtMidpoint || ship.LaneWorkReturning) && route == null)
            {
                RecoverMissingLaneWorksite(map, ship);
                return;
            }
            bool onScene = route != null && FleetEncounter.WasPresent(ship, route);
            if (!onScene) ship.Damage.FieldRepair(ship);
            RefreshDistress(ship);
            if (ship.Activity == FleetActivity.Distress)
            {
                if (!onScene && ship.Damage[FleetSystem.Structure] == 3 && ship.Damage[FleetSystem.Mechanical] == 3 &&
                    Rand.Value(Rand.RandSync.Unsynced) < .10f) Lost(ship, route);
                return;
            }
            if (ship.Port < 0 && ship.LaneWorkAtMidpoint && ship.Activity == FleetActivity.Holding &&
                ship.Order == FleetOrder.PatrolRelay)
            {
                if (RelayCampaign.Find(route)?.Active == true) return;
                ship.Order = FleetOrder.None;
                ship.OrderLocation = ship.OrderOther = -1;
                ReturnFromLaneWorksite(ship);
                return;
            }
            if (ship.Dispatch != null && AdvanceDispatch(map, ship)) return;
            if (ship.Directed && ship.Port >= 0)
            {
                DirectedShift(map, ship, map.Locations[ship.Port]);
                // A station contract spends its first travel shift on departure. This keeps
                // a four-shift leg plus two shifts on site within a six-shift hire.
                if (ship.Order != FleetOrder.Work || ship.Activity != FleetActivity.Sailing) return;
            }
            if (ship.Job == FleetJob.Nest && ship.Activity == FleetActivity.Working)
            {
                AdvanceNest(map, ship);
                return;
            }
            if (route != null && ship.Activity == FleetActivity.Sailing && ship.Port < 0 &&
                !ship.LaneWorkAtMidpoint && ship.CanVolunteerForBeacon && CanReserveBeacon(route) &&
                ship.Remaining == ship.Duration)
            {
                ship.Job = FleetJob.VolunteerBeacon;
                ship.JobStart = ship.From;
                ship.JobEnd = ship.To;
                ship.LaneWorkAtMidpoint = true;
                ship.LaneWorkReturning = false;
                ship.LaneWorkHalfDuration = Math.Max(1, ship.Duration / 2);
                ship.LaneWorkReturnDuration = Math.Max(1, ship.Duration - ship.LaneWorkHalfDuration);
                ship.Duration = ship.Remaining = ship.LaneWorkHalfDuration + ship.LaneWorkReturnDuration;
            }
            if (ship.Activity == FleetActivity.Sailing)
            {
                ChargeSailingShift(ship);
                if (ship.EscortId.Length > 0 && EscortPartner(ship) is FleetRecord escort) ChargeSailingShift(escort);
            }
            if (ship.Activity == FleetActivity.Sailing && ship.LaneWorkAtMidpoint)
            {
                int midpointRemaining = ship.Duration - ship.LaneWorkHalfDuration;
                if (--ship.Remaining > midpointRemaining) return;
            }
            else if (--ship.Remaining > 0) return;
            if (ship.Activity == FleetActivity.Holding && (uint)ship.To < map.Locations.Count)
            {
                ContinueToPort(map, ship, map.Locations[ship.To]);
                return;
            }
            // Salvage and volunteer beacon work happens at the route worksite,
            // which is represented by the connection midpoint.  The old flow
            // waited for FinishLeg and therefore completed the whole crossing
            // before starting the work.
            if (ship.Activity == FleetActivity.Sailing && ship.LaneWorkAtMidpoint &&
                ship.Remaining <= ship.Duration - ship.LaneWorkHalfDuration)
            {
                ship.Wait(ship.Order == FleetOrder.PatrolRelay ? FleetActivity.Holding : FleetActivity.Working,
                    ship.Order == FleetOrder.PatrolRelay ? 1 : 2);
                return;
            }
            if (ship.Activity == FleetActivity.Working && ship.Directed && ship.LaneWorkAtMidpoint &&
                ship.Order is FleetOrder.RepairBeacon or FleetOrder.Salvage)
            {
                FinishDirectedLaneWork(map, ship);
                return;
            }
            if (ship.Activity == FleetActivity.Working) { FinishWork(map, ship); return; }
            if (ship.Activity == FleetActivity.Sailing) { FinishLeg(map, ship); return; }
            if ((uint)ship.Port >= map.Locations.Count) return;
            var port = map.Locations[ship.Port];
            if (ship.Activity == FleetActivity.Repairing && SafePort(port)) FleetMarkets.Repair(ship, port);
            if (ship.Activity == FleetActivity.Trading && SafePort(port))
            {
                int revenue = FleetMarkets.Sell(ship, port);
                FleetHeadquarters.RemitTradingProceeds(ship, revenue);
                if (ship.Job == FleetJob.Procurement && TryCollectSupplies(map, ship, port)) return;
                if (ship.Job == FleetJob.Freight && ship.Port == ship.Destination && revenue > 0 &&
                    (uint)ship.JobStart < map.Locations.Count && CanCommission(map.Locations[ship.JobStart]))
                    FleetMarkets.PayContract(map.Locations[ship.JobStart], ship, 200);
            }
            ship.SettleArrears();
            ship.Job = FleetJob.None;
            ship.Target = "";
            if (ship.Damage.Worst > 0 && SafePort(port) && FleetMarkets.CanRepair(ship, port) &&
                (ship.Activity != FleetActivity.Repairing || ship.Damage.Worst >= 2))
            {
                ship.Wait(FleetActivity.Repairing, 2);
                return;
            }
            if (ship.Activity == FleetActivity.Repairing && SafePort(port))
            {
                ship.Wait(FleetActivity.Trading, ship.Merchant ? 2 : 1);
                return;
            }
            if (!ship.Merchant && ship.Activity != FleetActivity.Signing && SafePort(port))
            {
                ship.Wait(FleetActivity.Signing, 1);
                return;
            }
            ChooseDeparture(map, ship, port);
        }

        private static bool CanCommission(Location location) => SafePort(location) && !RelayCampaign.Owns(location);

        private static void ChooseDeparture(Map map, FleetRecord ship, Location origin)
        {
            if (TransferMerchant(ship, origin)) return;
            var choices = Routes(origin, ship.Wallet, ship.Damage.PassageMultiplier, MarketBiome(ship), ship: ship);
            var markets = choices.Where(p => SafePort(p.Key)).OrderBy(p => p.Value.Cost).Take(6).ToList();
            if (ship.Damage.Immobilized) { ship.Wait(FleetActivity.Trading, 1); return; }
            if (ship.Damage.Worst >= 2)
            {
                var yard = markets.FirstOrDefault(p => FleetMarkets.CanRepair(ship, p.Key));
                if (yard.Key != null)
                {
                    ship.Job = FleetJob.Relocate;
                    ship.Destination = yard.Key.LocationIndex;
                    if (Sail(ship, origin, yard.Value.First)) return;
                }
            }
            // Rescue and salvage contracts are considered before a freelance ship looks for idle work.
            if (!ship.Merchant && ship.Damage.Worst < 2 && TryTakeWork(map, ship, origin, choices)) return;
            if (!ship.Merchant && ship.Damage.Worst < 2 && TryStartNest(map, ship, origin)) return;

            Location port = null;
            double best = 0;
            FleetRecord available = ship.Merchant ? AvailableEscort(ship) : null;
            FleetRecord hired = null;
            int contractFee = 0;
            foreach (var pair in markets)
            {
                int sale = FleetMarkets.SaleValue(ship, pair.Key);
                int margin = FleetMarkets.Profit(ship, origin, pair.Key, pair.Value.Expenses);
                int costs = pair.Value.Expenses;
                int escortedCosts = costs + pair.Value.Tolls;
                int fee = EscortQuote(pair.Value);
                bool hire = available != null && available.Wallet <= int.MaxValue - fee &&
                    ship.Wallet >= 200 + fee + escortedCosts && sale + margin > fee + escortedCosts;
                if (hire)
                {
                    int escortedMargin = FleetMarkets.Profit(ship, origin, pair.Key, fee + escortedCosts);
                    hire = sale + escortedMargin > fee + escortedCosts;
                    if (hire) { margin = escortedMargin; costs = fee + escortedCosts; }
                }
                double value = (sale + margin - costs) / (double)(2 + pair.Value.Cost);
                if (value <= best) continue;
                best = value;
                port = pair.Key;
                hired = hire ? available : null;
                contractFee = hire ? fee : 0;
            }
            if (TryStartPosting(map, ship, origin, best)) return;
            if (ship.Damage.Worst < 2 && TryPlanProcurement(ship, origin, markets, best)) return;
            if (port == null)
            {
                if (TryDispatchBeacon(ship, origin)) return;
                // Rotate empty ships between nearby markets to look for new work even when nobody wants the cargo.
                port = markets.OrderBy(p => p.Key.LocationIndex == ship.PreviousPort)
                    .ThenBy(p => p.Value.Cost).Select(p => p.Key).FirstOrDefault();
            }
            if (port == null) { ship.Wait(FleetActivity.Trading, 1); return; }
            ship.JobStart = ship.Port;
            ship.PreviousPort = ship.Port;
            ship.Destination = port.LocationIndex;
            ship.Job = best <= 0 ? FleetJob.Relocate :
                !ship.Merchant && CanCommission(origin) ? FleetJob.Freight : FleetJob.Trade;
            var passage = choices[port];
            if (best > 0) FleetMarkets.Buy(ship, origin, port, passage.Expenses + (hired == null ? 0 : passage.Tolls + contractFee));
            if (!Sail(ship, origin, choices[port].First, hired, contractFee)) Dock(ship, origin);
        }

        private static bool TryTakeWork(Map map, FleetRecord ship, Location origin, Dictionary<Location, Passage> choices)
        {
            var origins = choices.Where(e => e.Value.Cost <= 12).Select(e => e.Key).Prepend(origin);
            LocationConnection bestRoute = null;
            Location approach = null;
            string target = null;
            FleetJob job = FleetJob.None;
            double best = 0;
            foreach (var entry in origins)
            {
                foreach (var route in entry.Connections)
                {
                    if (route.Locked || route.LevelData == null || route.OtherLocation(entry).IsRadiated()) continue;
                    var terms = PassageTerms(route, ship);
                    int approachCost = entry == origin ? 0 : choices[entry].Cost;
                    int workShifts = Math.Max(2, (int)Math.Ceiling(terms.Shifts * ship.Damage.PassageMultiplier));
                    if (terms.Toll + workShifts * SailingCostPerShift +
                        (entry == origin ? 0 : choices[entry].Expenses) > ship.Wallet) continue;
                    double difficulty = 1 + approachCost + workShifts + terms.Toll / 500.0 +
                        (route.LevelData.HasHuntingGrounds ? 12 : 0) + (Dangerous(entry) || Dangerous(route.OtherLocation(entry)) ? 10 : 0);
                    foreach (var stranded in Ships.Where(s => s.Activity == FleetActivity.Distress &&
                        Connection(map, s.From, s.To) == route))
                    {
                        string incident = IncidentId(stranded);
                        if (Ships.Any(s => s.Job == FleetJob.Rescue && s.Target == incident)) continue;
                        double score = 12000 / difficulty;
                        if (score <= best) continue;
                        best = score; bestRoute = route; approach = entry; target = incident; job = FleetJob.Rescue;
                    }
                    foreach (var wreck in FleetWrecks.OnRoute(route))
                    {
                        if (ship.Occupied >= ship.Capacity || wreck.Value <= 0 ||
                            Ships.Any(s => s.Job == FleetJob.Salvage && s.Target == wreck.Id)) continue;
                        double score = Math.Min(wreck.Value, 1500) / difficulty;
                        if (score <= best) continue;
                        best = score; bestRoute = route; approach = entry; target = wreck.Id; job = FleetJob.Salvage;
                    }
                }
            }
            if (bestRoute == null) return false;
            ship.Job = job;
            ship.Target = target ?? "";
            ship.PreviousPort = ship.Port;
            ship.JobStart = approach.LocationIndex;
            ship.JobEnd = bestRoute.OtherLocation(approach).LocationIndex;
            ship.Destination = ship.JobStart;
            var next = origin == approach ? bestRoute.OtherLocation(origin) : choices[approach].First;
            if (origin == approach && job is FleetJob.Salvage or FleetJob.Rescue)
            {
                if (SailToLaneWorksite(ship, origin, next)) return true;
            }
            else if (Sail(ship, origin, next)) return true;
            ship.Job = FleetJob.None;
            ship.Target = "";
            return false;
        }

        private static bool NeedsRepair(LocationConnection route) => route?.LevelData is LevelData data &&
            data.HasBeaconStation && !data.IsBeaconActive && RelayCampaign.Find(route) == null &&
            !(Level.Loaded?.LevelData == data && Level.Loaded.CheckBeaconActive());

        private static bool TryDispatchBeacon(FleetRecord ship, Location origin)
        {
            if (!ship.CanVolunteerForBeacon || ship.Port != origin.LocationIndex || !CanCommission(origin) ||
                Controlled(ship) && origin.Faction?.IsFactionHostile == true) return false;
            foreach (var route in origin.Connections)
            {
                var neighbor = route.OtherLocation(origin);
                if (route.Locked || neighbor.IsRadiated() || !CanReserveBeacon(route)) continue;
                ship.Job = FleetJob.Beacon;
                ship.JobStart = ship.PreviousPort = origin.LocationIndex;
                ship.JobEnd = neighbor.LocationIndex;
                ship.Destination = ship.JobStart;
                if (SailToLaneWorksite(ship, origin, neighbor)) return true;
                ship.Job = FleetJob.None;
            }
            return false;
        }

        private static bool CanReserveBeacon(LocationConnection route) =>
            NeedsRepair(route) && !BeaconReserved(route);

        private static bool Sail(FleetRecord ship, Location from, Location to, FleetRecord newEscort = null,
            int fee = 0, bool laneWorksite = false)
        {
            var route = from.GetConnection(to);
            if (route?.LevelData == null || route.Locked) return false;
            var terms = PassageTerms(route, ship);
            var relay = RelayCampaign.Find(route);
            var escort = newEscort ?? EscortPartner(ship);
            int toll = terms.Toll;
            if (escort != null && relay?.Active == true && !FriendlyRelayTransit(relay, escort))
                toll += RelayUpgrades.Toll(relay.Upgrade);
            float slowdown = Math.Max(ship.Damage.PassageMultiplier, escort?.Damage.PassageMultiplier ?? 1f);
            int shifts = (int)Math.Ceiling(terms.Shifts * slowdown);
            if (laneWorksite) shifts = Math.Max(2, shifts);
            long travelCost = (long)toll + shifts * SailingCostPerShift;
            long personalTravelCost = Math.Max(0L, travelCost - AvailableTravelBudget(ship));
            if (ship.Wallet < personalTravelCost + fee ||
                (escort != null && (long)escort.Wallet + fee < shifts * SailingCostPerShift) ||
                (newEscort != null && newEscort.Wallet > int.MaxValue - fee)) return false;
            int reservedToll = Math.Min(toll, AvailableTravelBudget(ship));
            bool useReservedTravel = ship.Dispatch != null || ship.Order == FleetOrder.Work;
            if (toll > 0 && !FleetMarkets.PayToll(RelayCampaign.At(relay.Home), ship, toll, useReservedTravel)) return false;
            if (toll > 0 && ship.Dispatch != null) AddDispatchTravelExpense(ship, toll, reservedToll);
            if (toll > 0 && ship.Order == FleetOrder.Work) AddWorkTravelExpense(ship, toll, reservedToll);
            if (newEscort != null)
            {
                ship.Wallet -= fee;
                newEscort.Wallet += fee;
                ship.EscortId = newEscort.Id;
                ship.EscortFee = fee;
                newEscort.Job = FleetJob.Escort;
                newEscort.Target = ship.Id;
                newEscort.PreviousPort = newEscort.Port;
            }
            ship.Port = -1;
            ship.From = from.LocationIndex;
            ship.To = to.LocationIndex;
            ship.LegRiskSettled = false;
            ship.Wait(FleetActivity.Sailing, shifts);
            if (escort != null) Follow(ship, escort);
            return true;
        }

        internal static bool SailToLaneWorksite(FleetRecord ship, Location from, Location to)
        {
            if (!Sail(ship, from, to, laneWorksite: true)) return false;
            int fullDuration = Math.Max(1, ship.Duration);
            ship.PreviousPort = from.LocationIndex;
            ship.LaneWorkAtMidpoint = true;
            ship.LaneWorkReturning = false;
            ship.LaneWorkHalfDuration = Math.Max(1, fullDuration / 2);
            ship.LaneWorkReturnDuration = Math.Max(1, fullDuration - ship.LaneWorkHalfDuration);
            ship.Duration = ship.Remaining = ship.LaneWorkHalfDuration + ship.LaneWorkReturnDuration;
            if (ship.EscortId.Length > 0 && EscortPartner(ship) is FleetRecord escort) Follow(ship, escort);
            return true;
        }

        internal static void ContinueLaneCrossing(FleetRecord ship)
        {
            if (ship == null || !ship.LaneWorkAtMidpoint || ship.Activity != FleetActivity.Sailing) return;
            if (RelayCampaign.Map is Map map && Connection(map, ship.From, ship.To) == null)
            {
                RecoverMissingLaneWorksite(map, ship);
                return;
            }
            ClearLaneWorkState(ship);
            if (ship.EscortId.Length > 0 && EscortPartner(ship) is FleetRecord escort) Follow(ship, escort);
        }

        internal static void ClearLaneWorkState(FleetRecord ship)
        {
            if (ship == null) return;
            ship.LaneWorkAtMidpoint = false;
            ship.LaneWorkReturning = false;
            ship.LaneWorkHalfDuration = 0;
            ship.LaneWorkReturnDuration = 0;
        }

        internal static bool ReturnFromLaneWorksite(FleetRecord ship)
        {
            if (ship == null || ship.Port >= 0 || !ship.LaneWorkAtMidpoint ||
                RelayCampaign.Map is not Map map) return false;
            if (Connection(map, ship.From, ship.To) == null)
            {
                RecoverMissingLaneWorksite(map, ship);
                return true;
            }
            int returnShifts = Math.Max(1, ship.LaneWorkReturnDuration);
            (ship.From, ship.To) = (ship.To, ship.From);
            ship.Port = -1;
            ship.LaneWorkAtMidpoint = false;
            ship.LaneWorkReturning = true;
            ship.Wait(FleetActivity.Sailing, returnShifts);
            ship.Duration = returnShifts * 2;
            if (ship.EscortId.Length > 0 && EscortPartner(ship) is FleetRecord escort) Follow(ship, escort);
            return true;
        }

        private static void RecoverMissingLaneWorksite(Map map, FleetRecord ship)
        {
            int port = (uint)ship.PreviousPort < map.Locations.Count ? ship.PreviousPort :
                (uint)ship.From < map.Locations.Count ? ship.From :
                (uint)ship.To < map.Locations.Count ? ship.To : -1;
            if (port < 0) return;

            FinishDispatch(ship, "noroute");
            ship.Port = ship.From = port;
            ship.To = -1;
            ship.Destination = -1;
            ship.JobStart = ship.JobEnd = -1;
            ship.Job = FleetJob.None;
            ship.Target = "";
            ship.BeaconWorkReady = false;
            ClearLaneWorkState(ship);
            ship.Order = FleetOrder.None;
            ship.OrderLocation = ship.OrderOther = -1;
            ship.OrderShip = "";
            ship.Wait(FleetActivity.Holding, 1);
            Changed();
        }

        private static void FinishDirectedLaneWork(Map map, FleetRecord ship)
        {
            var route = Connection(map, ship.From, ship.To);
            if (route == null)
            {
                RecoverMissingLaneWorksite(map, ship);
                return;
            }
            if (ship.Order == FleetOrder.RepairBeacon)
            {
                if (NeedsRepair(route)) route.LevelData.IsBeaconActive = true;
                ship.BeaconWorkReady = false;
                ship.Order = FleetOrder.None;
                ship.OrderLocation = ship.OrderOther = -1;
                ship.OrderShip = "";
                MarkMapChanged();
                ReturnFromLaneWorksite(ship);
                return;
            }
            var wreck = FleetWrecks.OnRoute(route).FirstOrDefault(w => w.Id == ship.OrderShip);
            if (wreck != null) FleetWrecks.Lift(ship, wreck, Math.Min(wreck.Value, 1200));
            ship.BeaconWorkReady = false;
            var reached = map.Locations[ship.From];
            var salvagePort = SafePort(reached) ? reached : CommandRoutes(ship, reached)
                .Where(pair => SafePort(pair.Key))
                .OrderBy(pair => pair.Value.Cost).ThenBy(pair => pair.Key.LocationIndex)
                .Select(pair => pair.Key).FirstOrDefault();
            if (salvagePort == null)
            {
                ship.Order = FleetOrder.None;
                ship.OrderLocation = ship.OrderOther = -1;
                ship.OrderShip = "";
            }
            else
            {
                ship.OrderLocation = salvagePort.LocationIndex;
                ship.OrderOther = -1;
                ship.OrderShip = "";
            }
            ReturnFromLaneWorksite(ship);
            MarkMapChanged();
        }

        private static void FinishLeg(Map map, FleetRecord ship)
        {
            var route = Connection(map, ship.From, ship.To);
            if (route == null) return;
            var reached = map.Locations[ship.To];
            var escort = ship.EscortId.Length > 0 ? EscortPartner(ship) : null;
            // Physical encounters account for their own damage. Background risk is rolled once per completed leg.
            if (!ship.LegRiskSettled)
            {
                TryPirateEncounter(map, route, ship, escort);
                if (ship.LegRiskSettled && (!Ships.Contains(ship) || ship.Activity == FleetActivity.Distress)) return;
            }
            if (!ship.LegRiskSettled && !FleetEncounter.WasPresent(ship, route) &&
                (escort == null || !FleetEncounter.WasPresent(escort, route)))
            {
                ship.LegRiskSettled = true;
                double chance = route.LevelData.HasHuntingGrounds ? .35 : Dangerous(reached) ? .20 : .05;
                chance *= ship.Damage.RiskMultiplier;
                if (RelayCampaign.Find(route) is { Active: true, Upgrade: RelayUpgrade.Armed }) chance *= .5;
                if (escort != null) chance *= 1 - .30f * escort.Damage.WeaponFactor;
                if (Rand.Value(Rand.RandSync.Unsynced) < chance)
                {
                    int damage = Rand.Range(4, route.LevelData.HasHuntingGrounds ? 48 : 20);
                    if (escort != null)
                    {
                        escort.LegRiskSettled = true;
                        int intercepted = (int)(damage * .5f * escort.Damage.WeaponFactor);
                        damage -= intercepted;
                        ApplyIncident(escort, route, intercepted);
                    }
                    if (!ApplyIncident(ship, route, damage)) return;
                }
            }
            if (ship.LaneWorkReturning || ship.LaneWorkHalfDuration > 0)
            {
                ship.LaneWorkAtMidpoint = false;
                ship.LaneWorkReturning = false;
                ship.LaneWorkHalfDuration = 0;
                ship.LaneWorkReturnDuration = 0;
            }
            if (ship.Dispatch != null)
            {
                LandDispatch(ship, reached);
                return;
            }
            if (ship.Directed)
            {
                if (ship.Order == FleetOrder.RepairBeacon && route == Connection(map, ship.OrderLocation, ship.OrderOther))
                    ship.BeaconWorkReady = true;
                LandDirected(ship, reached);
                if (ship.Mode == FleetMode.Explore) Reveal(map, Ensure(map), reached);
                return;
            }
            if (ship.Merchant && ship.TradeBiome.Length > 0 && reached.Biome?.Identifier.Value != ship.TradeBiome)
            {
                if (TransferMerchant(ship, reached)) return;
            }
            if (ship.Damage.Worst >= 2 || EscortPartner(ship)?.Damage.Worst >= 2)
            {
                if (SafePort(reached)) { Dock(ship, reached); return; }
                ship.Job = FleetJob.Relocate;
                ship.Target = "";
                ship.Destination = -1;
                ContinueToPort(map, ship, reached);
                return;
            }
            if (ship.IsBeaconJob || ship.Job is FleetJob.Salvage or FleetJob.Rescue)
            {
                if (ship.From == ship.JobStart && ship.To == ship.JobEnd)
                {
                    if (ship.IsBeaconJob && !NeedsRepair(route))
                    {
                        ship.Job = FleetJob.Relocate;
                        ContinueToPort(map, ship, reached);
                        return;
                    }
                    ship.Wait(FleetActivity.Working, 2);
                    return;
                }
                if (ship.To == ship.JobStart)
                {
                    if (ship.Job is FleetJob.Salvage or FleetJob.Rescue &&
                        SailToLaneWorksite(ship, reached, map.Locations[ship.JobEnd])) return;
                    if (ship.IsBeaconJob && SailToLaneWorksite(ship, reached, map.Locations[ship.JobEnd])) return;
                    if (Sail(ship, reached, map.Locations[ship.JobEnd])) return;
                }
            }
            if ((ship.To == ship.Destination || ship.Condition < 45 || escort?.Condition is > 0 and < 45) &&
                SafePort(reached)) { Dock(ship, reached); return; }
            ContinueToPort(map, ship, reached);
        }

        private static void FinishWork(Map map, FleetRecord ship)
        {
            var route = Connection(map, ship.From, ship.To);
            if (route == null) return;
            bool laneWork = ship.LaneWorkAtMidpoint;
            if (ship.Job == FleetJob.Rescue)
            {
                if (!CompleteRescue(map, ship, route)) { ship.Wait(FleetActivity.Working, 1); return; }
                if (ship.Directed && ship.Order == FleetOrder.Assist)
                {
                    ship.Order = FleetOrder.None;
                    ship.OrderLocation = ship.OrderOther = -1;
                    ship.OrderShip = "";
                }
            }
            else if (ship.Job == FleetJob.Salvage)
            {
                var wreck = FleetWrecks.OnRoute(route).FirstOrDefault(w => w.Id == ship.Target);
                if (wreck != null)
                    FleetWrecks.Lift(ship, wreck, Math.Min(wreck.Value, 1200));
            }
            else if (ship.IsBeaconJob)
            {
                bool volunteer = ship.Job == FleetJob.VolunteerBeacon;
                if (NeedsRepair(route) && (volunteer ||
                    (uint)ship.JobStart < map.Locations.Count && CanCommission(map.Locations[ship.JobStart]) &&
                    FleetMarkets.PayContract(map.Locations[ship.JobStart], ship, 600)))
                    route.LevelData.IsBeaconActive = true;
                if (volunteer)
                {
                    ship.Job = FleetJob.Relocate;
                    if (laneWork)
                    {
                        ship.Destination = ship.JobStart;
                        ReturnFromLaneWorksite(ship);
                        return;
                    }
                    ContinueToPort(map, ship, map.Locations[ship.To]);
                    return;
                }
            }

            var reached = map.Locations[laneWork ? ship.From : ship.To];
            ship.Job = FleetJob.Relocate;
            ship.Target = "";
            if (laneWork && ship.Directed && ship.Order == FleetOrder.None)
            {
                ship.Destination = reached.LocationIndex;
                ReturnFromLaneWorksite(ship);
                return;
            }
            var ports = Routes(reached, ship.Wallet, ship.Damage.PassageMultiplier, ship: ship)
                .Where(e => SafePort(e.Key)).OrderBy(e => e.Value.Cost).Take(6);
            var offers = ports.Select(e => (Port: e.Key, Cost: e.Value.Cost, Tolls: e.Value.Expenses)).ToList();
            if (SafePort(reached)) offers.Add((reached, 0, 0));
            int unidentifiedValue = ship.Recovery.Sum(lot => lot.Points) * 15;
            var destination = offers.OrderByDescending(e =>
                (unidentifiedValue + FleetMarkets.SaleValue(ship, e.Port) - e.Tolls) / (double)(1 + e.Cost))
                .ThenBy(e => e.Cost).FirstOrDefault().Port;
            ship.Destination = destination?.LocationIndex ?? ship.JobStart;
            if (laneWork)
            {
                ReturnFromLaneWorksite(ship);
                return;
            }
            if (reached == destination) Dock(ship, reached);
            else ContinueToPort(map, ship, reached);
        }

        private static void ContinueToPort(Map map, FleetRecord ship, Location here)
        {
            var routes = Routes(here, ship.Wallet,
                Math.Max(ship.Damage.PassageMultiplier, EscortPartner(ship)?.Damage.PassageMultiplier ?? 1f),
                MarketBiome(ship), ship: ship);
            if ((uint)ship.Destination < map.Locations.Count && routes.TryGetValue(map.Locations[ship.Destination], out var planned) &&
                Sail(ship, here, planned.First)) return;
            if (SafePort(here)) { Dock(ship, here); return; }
            var alternative = routes.Where(e => SafePort(e.Key))
                .OrderBy(e => ship.Damage.Worst >= 2 && !FleetMarkets.CanRepair(ship, e.Key))
                .ThenBy(e => e.Value.Cost).FirstOrDefault();
            if (alternative.Key != null)
            {
                ship.Destination = alternative.Key.LocationIndex;
                if (Sail(ship, here, alternative.Value.First)) return;
            }
            // A gate or route can close after departure. Hold at this end until a port is reachable again.
            ship.Wait(FleetActivity.Holding, 1);
        }

        private static void Dock(FleetRecord ship, Location port)
        {
            if (ship.EscortId.Length > 0 && EscortPartner(ship) is FleetRecord escort)
            {
                EndEscort(ship, escort);
                Dock(escort, port);
            }
            ship.Port = port.LocationIndex;
            ship.From = ship.Port;
            ship.To = -1;
            FleetMarkets.ProvisionVisitors(ship, port);
            FleetMarkets.Provision(ship, port);
            if (ship.Damage.Worst >= 2 && FleetMarkets.CanRepair(ship, port))
                ship.Wait(FleetActivity.Repairing, 2);
            else
                ship.Wait(FleetActivity.Trading, ship.Merchant ? 2 : 1);
        }
    }
}

