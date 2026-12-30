using System;
using System.Linq;
using Barotrauma;

namespace AIC.Components
{
    internal static partial class FleetCampaign
    {
        internal static string AcceptPosting(FleetRecord ship, int issuer, string id)
        {
            if (GameMain.NetworkMember?.IsClient == true || !Controlled(ship) || ship.PlayerOwned && ship.Merchant ||
                RelayCampaign.Map is not Map map || !registries.TryGetValue(map, out var state)) return "denied";
            if (ship.Dispatch is StationOffer current)
                return current.Id == id && current.Issuer == issuer ? "ordered" : "jobbusy";
            var job = state.Postings.FirstOrDefault(o => o.Id == id && o.Issuer == issuer);
            if (job == null) return state.Ships.Any(s => s.Dispatch?.Id == id) ? "jobtaken" : "jobgone";
            return StartDispatch(state, ship, job, manual: true);
        }

        private static string StartDispatch(Registry state, FleetRecord ship, StationOffer offer, bool manual)
        {
            if (!state.Postings.Contains(offer)) return "jobtaken";
            if (PostingError(ship, offer, out int shifts, out int expenses) is string error) return error;
            if (!TryPostingPayment(offer, expenses, out int fee, out int payment)) return "funds";
            // Hold the entire payment before changing any orders. Later changes to the
            // station economy cannot leave a captain unpaid for completed work.
            var issuer = RelayCampaign.At(offer.Issuer);
            if (FleetMarkets.StationWealthMarks(issuer, false) < payment ||
                !FleetMarkets.ReserveContractFunds(issuer, payment)) return "jobbudget";
            var acceptedOffer = offer with
            {
                Fee = fee,
                TravelBudget = expenses,
                CargoEscrowed = offer.Service == StationService.Freight,
                FundsEscrowed = true
            };
            state.Postings.Remove(offer);
            ReleaseOrder(ship);
            if (manual)
            {
                ship.Mode = FleetMode.Command;
                ship.Order = FleetOrder.Dispatch;
                ship.OrderLocation = offer.Issuer;
                ship.OrderOther = offer.Other;
            }
            ship.Dispatch = acceptedOffer;
            ship.DispatchTravelExpenses = 0;
            ship.DispatchTravelFunded = 0;
            ship.DispatchTravelBudget = expenses;
            ship.DispatchCompleted = false;
            ship.DispatchTime = shifts + 4; // grace for damage or rerouting, separate from the quote lifetime
            ship.DispatchResult = "";
            ship.LastFee = 0;
            ship.JobStart = ship.Destination = offer.Start;
            ship.JobEnd = offer.End;
            Changed();
            return "ordered";
        }

        private static bool TryStartPosting(Map map, FleetRecord ship, Location here, double alternative)
        {
            if (ship.Directed || ship.Merchant || ship.Dispatch != null || ship.Damage.Worst >= 2 ||
                FleetCommandContracts.Hired(ship) || !registries.TryGetValue(map, out var state)) return false;
            StationOffer best = null;
            foreach (var offer in state.Postings)
            {
                if (offer.Start != here.LocationIndex && offer.Issuer != here.LocationIndex) continue;
                if (PostingError(ship, offer, out int shifts, out int expenses) != null) continue;
                double score = (PostingPayout(offer, expenses) - expenses) / (double)Math.Max(1, shifts);
                if (score <= alternative) continue;
                alternative = score;
                best = offer;
            }
            return best != null && StartDispatch(state, ship, best, manual: false) == "ordered";
        }

        private static void FinishDispatch(FleetRecord ship, string failure = null)
        {
            var offer = ship.Dispatch;
            if (offer == null) return;
            int reservedTravelSpent = Math.Max(0, offer.TravelBudget -
                Math.Clamp(ship.DispatchTravelBudget, 0, offer.TravelBudget));
            int cargoSpent = offer.CargoEscrowed && ship.Collected ? offer.Price : 0;
            int remainingPayment = Math.Max(0, offer.Payment - reservedTravelSpent - cargoSpent);
            int personalTravelSpent = Math.Max(0, ship.DispatchTravelExpenses - ship.DispatchTravelFunded);
            int serviceMargin = Math.Max(0, offer.Fee - offer.TravelBudget);
            ship.Dispatch = null;
            ship.DispatchTravelExpenses = 0;
            ship.DispatchTravelFunded = 0;
            ship.DispatchTravelBudget = 0;
            ship.DispatchCompleted = false;
            ship.DispatchTime = 0;
            ship.Collected = false;
            // On cancellation a lot bought with the ship's funds stays aboard as normal
            // trade cargo. A stolen or sunken lot is never recreated from the offer.
            ship.Consignment = null;
            ship.JobStart = ship.JobEnd = ship.Destination = -1;
            ship.Job = FleetJob.None;
            if (ship.Order == FleetOrder.Dispatch)
            {
                ship.Order = FleetOrder.None;
                ship.OrderLocation = ship.OrderOther = -1;
            }
            ship.DispatchResult = failure ?? "jobpaid";
            ship.LastFee = 0;
            if (offer.FundsEscrowed)
            {
                int intendedPayout = (int)Math.Min(int.MaxValue,
                    (long)personalTravelSpent + (failure == null ? serviceMargin : 0));
                int payout = Math.Min(remainingPayment, intendedPayout);
                payout = (int)Math.Min(payout, int.MaxValue - (long)ship.Wallet);
                if (payout > 0)
                {
                    ship.Wallet += payout;
                    ship.LastFee = payout;
                    ship.SettleArrears();
                }
                ReturnStationPayment(RelayCampaign.At(offer.Issuer), remainingPayment - payout, ownerOnly: false);
            }
            else if (failure == null)
            {
                int payout = Math.Min(remainingPayment, int.MaxValue - ship.Wallet);
                ship.Wallet += payout;
                ship.LastFee = payout;
                if (payout < remainingPayment)
                    ReturnStationPayment(RelayCampaign.At(offer.Issuer), remainingPayment - payout, ownerOnly: false);
                ship.SettleArrears();
            }
            else ReturnStationPayment(RelayCampaign.At(offer.Issuer), remainingPayment, ownerOnly: false);
            if (ship.Port >= 0) ship.Wait(ship.Directed ? FleetActivity.Holding : FleetActivity.Trading, 1);
            else if (ship.Activity == FleetActivity.Working) ship.Wait(FleetActivity.Sailing, 1);
            Changed();
        }

        // True consumes this shift. False passes the vessel to the normal sailing
        // clock, including its fuel charge, encounter delay, accident and loss rules.
        private static bool AdvanceDispatch(Map map, FleetRecord ship)
        {
            var offer = ship.Dispatch;
            if (ship.DispatchCompleted)
            {
                if (ship.Port < 0) return false;
                FinishDispatch(ship);
                return true;
            }
            var issuer = RelayCampaign.At(offer.Issuer);
            var siteError = SiteError(ship, offer);
            if (siteError != null || ship.DispatchTime <= 0)
            {
                bool atLaneWorksite = ship.Port < 0 && ship.LaneWorkAtMidpoint &&
                    ship.Activity is FleetActivity.Working or FleetActivity.Holding;
                bool outboundToWorksite = ship.Port < 0 && ship.LaneWorkAtMidpoint &&
                    ship.Activity == FleetActivity.Sailing;
                FinishDispatch(ship, siteError ?? "jobexpired");
                if (atLaneWorksite)
                {
                    if (!ReturnFromLaneWorksite(ship)) ContinueLaneCrossing(ship);
                    return true;
                }
                if (outboundToWorksite) ContinueLaneCrossing(ship);
                return ship.Port >= 0;
            }
            ship.DispatchTime--;
            if (ship.Activity == FleetActivity.Sailing) return false;
            if (offer.Service == StationService.Beacon && ship.Activity == FleetActivity.Working)
            {
                var edge = Connection(map, offer.Issuer, offer.Other);
                if (ship.From != offer.Start || ship.To != offer.End || !NeedsRepair(edge))
                {
                    bool atLaneWorksite = ship.Port < 0 && ship.LaneWorkAtMidpoint;
                    FinishDispatch(ship, "jobgone");
                    if (atLaneWorksite && !ReturnFromLaneWorksite(ship)) ContinueLaneCrossing(ship);
                    return true;
                }
                if (--ship.Remaining > 0) return true;
                edge.LevelData.IsBeaconActive = true;
                MarkMapChanged();
                if (ship.LaneWorkAtMidpoint)
                {
                    ship.DispatchCompleted = true;
                    if (!ReturnFromLaneWorksite(ship))
                    {
                        FinishDispatch(ship);
                        ContinueLaneCrossing(ship);
                    }
                    return true;
                }
                LandDirected(ship, map.Locations[offer.End]);
                FinishDispatch(ship);
                return true;
            }
            var port = RelayCampaign.At(ship.Port);
            if (port == null || ship.Damage.Immobilized || ship.CrewLossMask == 15)
            {
                FinishDispatch(ship, "disabledship");
                return true;
            }
            var start = RelayCampaign.At(offer.Start);
            Location next;
            if (port != start)
            {
                if (!CommandRoutes(ship, port).TryGetValue(start, out var approach))
                {
                    FinishDispatch(ship, "noroute");
                    return true;
                }
                next = approach.First;
            }
            else if (offer.Service == StationService.Patrol)
            {
                if (ship.Activity != FleetActivity.Working) ship.Wait(FleetActivity.Working, offer.WorkShifts);
                if (--ship.Remaining <= 0) FinishDispatch(ship, FleetMarkets.FinishWatch(issuer) ? null : "jobgone");
                return true;
            }
            else
            {
                next = map.Locations[offer.End];
                if (offer.Service == StationService.Freight)
                {
                    if (CivilianTraffic(map).Any(t => t.Mission.Destination == issuer && t.Category == offer.Category) ||
                        Ships.Any(s => s != ship && IncomingCargo(s, offer.Issuer, offer.Category)))
                    {
                        FinishDispatch(ship, "jobcovered");
                        return true;
                    }
                    if (!FleetMarkets.PickUpDelivery(offer, ship, true))
                    {
                        FinishDispatch(ship, "jobstock");
                        return true;
                    }
                }
                else
                {
                    if (!NeedsRepair(port.GetConnection(next)))
                    {
                        FinishDispatch(ship, "jobgone");
                        return true;
                    }
                    ship.Job = FleetJob.Beacon;
                }
                ship.Destination = offer.End;
            }
            bool sailed = offer.Service == StationService.Beacon && port == start
                ? SailToLaneWorksite(ship, port, next)
                : Sail(ship, port, next);
            if (!sailed)
            {
                FinishDispatch(ship, "shipfunds");
                return true;
            }
            ship.PreviousPort = port.LocationIndex;
            return false;
        }

        private static void LandDispatch(FleetRecord ship, Location reached)
        {
            var offer = ship.Dispatch;
            if (ship.DispatchCompleted)
            {
                LandDirected(ship, reached);
                FinishDispatch(ship);
                return;
            }
            if (offer.Service == StationService.Beacon && ship.Job == FleetJob.Beacon &&
                ship.From == offer.Start && ship.To == offer.End)
            {
                ship.Wait(FleetActivity.Working, offer.WorkShifts);
                return;
            }
            LandDirected(ship, reached);
            if (offer.Service != StationService.Freight || !ship.Collected) return;
            string error = SiteError(ship, offer);
            if (error == null && (ship.Port != offer.End || !FleetMarkets.Deliver(offer, ship))) error = "jobstock";
            FinishDispatch(ship, error);
        }
    }
}
