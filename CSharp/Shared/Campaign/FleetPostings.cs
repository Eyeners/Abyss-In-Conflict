using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;

namespace AIC.Components
{
    internal static partial class FleetCampaign
    {
        private const int QuoteLifetime = 4;
        private const int RoutinePostingMargin = 400;
        private const int HazardPostingMargin = 1000;
        private const int BeaconPostingBonus = 150;
        private const int PatrolPostingMargin = 400;
        internal static int QuoteRemaining => RelayCampaign.Map is Map m && registries.TryGetValue(m, out var state)
            ? state.QuoteShifts : 0;

        private static bool ForeignPort(Location port) =>
            SafePort(port) && !FleetMarkets.IsOwnedPort(port);

        private static bool PostingVisible(StationOffer offer) =>
            VisibleOnMap(RelayCampaign.At(offer.Issuer)) &&
            (offer.Service != StationService.Freight || VisibleOnMap(RelayCampaign.At(offer.Other)));

        internal static IEnumerable<StationOffer> OpenPostings(Location port) =>
            port != null && RelayCampaign.Map is Map map && registries.TryGetValue(map, out var state)
                ? state.Postings.Where(o => o.Issuer == port.LocationIndex && PostingVisible(o))
                : Enumerable.Empty<StationOffer>();

        // A native convoy continues to be the sole owner of its cargo and its result.
        // AIC only uses its advertised destination to avoid duplicating a shipment.
        internal static IEnumerable<(SubmarineEncounterMission Mission, string Category)> CivilianTraffic(Map map)
        {
            foreach (var location in map.Locations)
            foreach (var mission in NativeFleetDamage.ActiveTraffic(location))
            {
                string id = mission.Prefab.Identifier.Value.ToLowerInvariant();
                string category =
                    id.Contains("transportresearch") || id.Contains("playerimportresearch") ? "goods_research" :
                    id.Contains("transportore") || id.Contains("playerimportore") ? "goods_mining" :
                    id.Contains("transportfood") || id.Contains("playerimportfood") ? "basicfood" :
                    id.Contains("transportessentials") || id.Contains("playerimportessentials") ? "goods_essentials" : null;
                if (category != null) yield return (mission, category);
            }
        }

        private static bool IncomingCargo(FleetRecord ship, int port, string category) =>
            ship.Dispatch is { Service: StationService.Freight } job && job.Issuer == port && job.Category == category ||
            ship.Job == FleetJob.Procurement && ship.JobEnd == port && ship.Target == category ||
            ship.Destination == port && ship.Job is (FleetJob.Trade or FleetJob.Freight or FleetJob.Supply) &&
            (ship.Target == category || ship.BulkCargo.Any(l => l.Category == category) ||
             FleetMarkets.BoxedDelivery(ship, RelayCampaign.At(port), category));

        internal static bool BeaconReserved(LocationConnection route, FleetRecord except = null)
        {
            if (route == null) return false;
            var map = RelayCampaign.Map;
            return Ships.Any(s => s != except &&
                (s.IsBeaconJob && Connection(map, s.JobStart, s.JobEnd) == route ||
                 s.Order == FleetOrder.RepairBeacon && Connection(map, s.OrderLocation, s.OrderOther) == route ||
                 s.Dispatch is { Service: StationService.Beacon } job && Connection(map, job.Issuer, job.Other) == route));
        }

        private static void RefreshPostings(Map map, Registry state)
        {
            state.Postings.Clear();
            state.QuoteShifts = QuoteLifetime;
            var coverage = CivilianTraffic(map).ToLookup(t => t.Mission.Destination.LocationIndex, t => t.Category);
            var beacons = new HashSet<LocationConnection>();
            foreach (var port in map.Locations)
            {
                if (port.Biome == null || !state.SeededRegions.Contains(port.Biome.Identifier) && !VisibleOnMap(port) ||
                    !ForeignPort(port)) continue;
                int index = port.LocationIndex;
                int budget = FleetMarkets.StationWealthMarks(port, false);
                if (budget < RoutinePostingMargin) continue;
                var suppliers = new List<(Location Supplier, int Fee)>();
                bool postedBeacon = false;
                foreach (var route in port.Connections)
                {
                    var other = route.OtherLocation(port);
                    if (route.Locked || route.LevelData == null || other == null || other.IsRadiated() || Dangerous(other)) continue;
                    var (shifts, toll) = PassageTerms(route);
                    int hazardMargin = route.LevelData.HasHuntingGrounds ? HazardPostingMargin : RoutinePostingMargin;
                    int freightFee = shifts * SailingCostPerShift + toll + hazardMargin;
                    int beaconFee = Math.Max(2, shifts) * SailingCostPerShift + toll + hazardMargin;
                    if (!postedBeacon && NeedsRepair(route) && !BeaconReserved(route) &&
                        budget >= beaconFee + BeaconPostingBonus && beacons.Add(route))
                    {
                        state.Postings.Add(StationOffer.Quote(StationService.Beacon, port, other,
                            beaconFee + BeaconPostingBonus));
                        budget -= beaconFee + BeaconPostingBonus;
                        postedBeacon = true;
                    }
                    if (ForeignPort(other) && StationOffer.FactionOf(other) == StationOffer.FactionOf(port))
                        suppliers.Add((other, freightFee));
                }
                if (budget >= PatrolPostingMargin && FleetMarkets.NeedsWatch(port) &&
                    !state.Ships.Any(s => s.Dispatch is { Service: StationService.Patrol } job && job.Issuer == index))
                {
                    state.Postings.Add(StationOffer.Quote(StationService.Patrol, port, null, PatrolPostingMargin));
                    budget -= PatrolPostingMargin;
                }
                if (suppliers.Count == 0 || budget < RoutinePostingMargin) continue;
                var covered = coverage[index].ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (string category in FleetMarkets.ContractGoods)
                    if (state.Ships.Any(s => IncomingCargo(s, index, category))) covered.Add(category);
                if (FleetMarkets.QuoteDelivery(port, budget, suppliers, covered) is StationOffer offer)
                    state.Postings.Add(offer);
            }
            Changed();
        }

        internal static string StationApproach(FleetRecord ship, Location target, out int shifts, out int expenses)
        {
            shifts = expenses = 0;
            if (target == null || PositionAfterLeg(ship) is not Location origin) return "position";
            if (ship.CrewLossMask == 15 || ship.Damage.Immobilized || ship.Activity == FleetActivity.Distress) return "disabledship";
            if (ship.Port < 0)
            {
                if (ship.Activity != FleetActivity.Sailing) return "jobbusy";
                shifts = ship.Remaining;
                expenses = shifts * SailingCostPerShift;
            }
            if (target == origin) return null;
            if (!CommandRoutes(ship, origin, false).TryGetValue(target, out var path)) return "noroute";
            shifts += path.Shifts;
            expenses += path.Expenses;
            return null;
        }

        private static string SiteError(FleetRecord ship, StationOffer offer)
        {
            var issuer = RelayCampaign.At(offer.Issuer);
            var other = RelayCampaign.At(offer.Other);
            if (!ForeignPort(issuer) || StationOffer.FactionOf(issuer) != offer.Sponsor) return "jobgone";
            if (offer.Service != StationService.Patrol)
            {
                if (other == null || other.IsRadiated() || Dangerous(other) ||
                    issuer.GetConnection(other) is not { Locked: false, LevelData: not null }) return "noroute";
                if (offer.Service == StationService.Freight &&
                    (!ForeignPort(other) || StationOffer.FactionOf(other) != offer.Partner)) return "jobgone";
            }
            // Independent captains do not inherit the player's personal reputation.
            if (Controlled(ship) && (issuer.Faction?.IsFactionHostile == true ||
                offer.Service == StationService.Freight && other.Faction?.IsFactionHostile == true)) return "jobhostile";
            return null;
        }

        private static int PostingMargin(StationOffer offer)
        {
            if (offer.Service == StationService.Patrol) return PatrolPostingMargin;
            var issuer = RelayCampaign.At(offer.Issuer);
            var other = RelayCampaign.At(offer.Other);
            int hazard = issuer?.GetConnection(other)?.LevelData?.HasHuntingGrounds == true
                ? HazardPostingMargin : RoutinePostingMargin;
            return offer.Service == StationService.Beacon ? hazard + BeaconPostingBonus : hazard;
        }

        private static bool TryPostingPayment(StationOffer offer, int expenses, out int fee, out int payment)
        {
            if (offer == null)
            {
                fee = payment = 0;
                return false;
            }
            long totalFee = (long)Math.Max(0, expenses) + PostingMargin(offer);
            long totalPayment = totalFee + offer.Price;
            if (totalFee <= 0 || totalFee > int.MaxValue || totalPayment > int.MaxValue)
            {
                fee = payment = 0;
                return false;
            }
            fee = (int)totalFee;
            payment = (int)totalPayment;
            return true;
        }

        internal static int PostingPayout(StationOffer offer, int expenses) =>
            offer != null && TryPostingPayment(offer, expenses, out int fee, out _) ? fee : offer?.Fee ?? 0;

        internal static string PostingError(FleetRecord ship, StationOffer offer, out int shifts, out int expenses)
        {
            shifts = expenses = 0;
            if (ship == null || ship.PlayerOwned && ship.Merchant || ship.Dispatch != null ||
                EscortPartner(ship) != null) return "jobbusy";
            if (offer == null || RelayCampaign.Map is not Map map) return "jobgone";
            if (Controlled(ship) && !PostingVisible(offer)) return "unknownport";
            var issuer = RelayCampaign.At(offer.Issuer);
            var other = RelayCampaign.At(offer.Other);
            if (SiteError(ship, offer) is string error) return error;
            if (StationApproach(ship, RelayCampaign.At(offer.Start), out shifts, out expenses) is string routeError)
                return routeError;
            shifts += offer.WorkShifts;
            var route = other == null ? null : issuer.GetConnection(other);
            if (route != null)
            {
                var terms = PassageTerms(route, ship);
                int travel = (int)Math.Ceiling(terms.Shifts * ship.Damage.PassageMultiplier);
                if (offer.Service == StationService.Beacon) travel = Math.Max(2, travel);
                shifts += travel;
                expenses += travel * SailingCostPerShift + terms.Toll;
            }
            FleetOrder risk = offer.Service == StationService.Patrol ? FleetOrder.Guard :
                offer.Service == StationService.Beacon ? FleetOrder.RepairBeacon : FleetOrder.Move;
            if (!FleetCommandContracts.Accepts(ship, risk, issuer, other)) return "contractrisk";
            if (FleetCommandContracts.Hired(ship) && ship.ContractShifts < shifts) return "jobterm";
            if (!TryPostingPayment(offer, expenses, out _, out int payment)) return "funds";
            if (offer.Service == StationService.Freight && ship.Occupied >= ship.Capacity) return "jobcargo";
            if (offer.Service == StationService.Beacon && BeaconReserved(route, ship)) return "jobtaken";
            // Clients preview the published quote. Remote DLC resource state may be stale or unavailable.
            if (GameMain.NetworkMember?.IsClient == true) return null;
            if (FleetMarkets.StationWealthMarks(issuer, false) < payment) return "jobbudget";
            if (offer.Service == StationService.Beacon && !NeedsRepair(route) ||
                offer.Service == StationService.Patrol && !FleetMarkets.NeedsWatch(issuer)) return "jobgone";
            if (offer.Service == StationService.Freight)
            {
                if (Ships.Any(s => s != ship && IncomingCargo(s, offer.Issuer, offer.Category)) ||
                    CivilianTraffic(map).Any(t => t.Mission.Destination == issuer && t.Category == offer.Category))
                    return "jobcovered";
                if (!FleetMarkets.PickUpDelivery(offer, ship, false)) return "jobstock";
            }
            return null;
        }
    }
}
