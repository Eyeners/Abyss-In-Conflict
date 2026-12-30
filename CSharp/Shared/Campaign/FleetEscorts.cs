using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;

namespace AIC.Components
{
    internal static partial class FleetCampaign
    {
        internal static FleetRecord EscortPartner(FleetRecord ship)
        {
            if (ship == null) return null;
            if (ship.Merchant)
            {
                var escort = string.IsNullOrEmpty(ship.EscortId) ? null : Find(ship.EscortId);
                return escort?.Job == FleetJob.Escort && !escort.Merchant && escort.Target == ship.Id ? escort : null;
            }
            var carrier = ship.Job == FleetJob.Escort ? Find(ship.Target) : null;
            return carrier?.Merchant == true && carrier.EscortId == ship.Id ? carrier : null;
        }

        private static void AdvanceFleetShift(Map map, List<FleetRecord> ships)
        {
            foreach (var ship in ships.Where(s => s.Port < 0 && (s.CrewLossMask == 15 || s.Damage.Immobilized)).ToArray())
            {
                if (ship.CrewLossMask == 15) Lost(ship);
                else RefreshDistress(ship);
            }
            // A carrier owns the convoy clock. A contract ending this shift must not give its escort a second turn.
            var onDuty = ships.Where(s => !s.Merchant && EscortPartner(s) != null).ToHashSet();
            foreach (var carrier in ships.Where(s => s.Merchant && s.CrewLossMask != 15).OrderBy(s => s.Id, StringComparer.Ordinal).ToArray())
            {
                Advance(map, carrier);
                if (EscortPartner(carrier) is not FleetRecord escort) continue;
                onDuty.Add(escort);
                Follow(carrier, escort);
            }
            foreach (var freelance in ships.Where(s => !s.Merchant && s.CrewLossMask != 15 && !onDuty.Contains(s))
                         .OrderBy(s => s.Id, StringComparer.Ordinal).ToArray())
                Advance(map, freelance);

            // Only ships in this batch spent a shift. A physical encounter is replayed later.
            // Finish the work before expiring a hire that has exactly one shift left.
            foreach (var ship in ships)
                FleetCommandContracts.Tick(ship);
        }

        private static FleetRecord AvailableEscort(FleetRecord carrier) => Ships.Where(s => !s.Merchant &&
            !s.Directed && s.Dispatch == null &&
            s.Port == carrier.Port && s.Activity == FleetActivity.Signing && s.Remaining <= 1 && s.Condition >= 72 &&
            s.Damage.Worst < 2 && s.CrewLossMask != 15 && s.Job == FleetJob.None).OrderByDescending(s => s.Condition).ThenBy(s => s.Id, StringComparer.Ordinal).FirstOrDefault();

        private static int EscortQuote(Passage voyage) => 150 + SailingCostPerShift * voyage.Shifts;

        private static void Follow(FleetRecord carrier, FleetRecord escort)
        {
            escort.From = carrier.From;
            escort.To = carrier.To;
            escort.Port = carrier.Port;
            escort.Destination = carrier.Destination;
            escort.Activity = carrier.Activity;
            escort.Remaining = carrier.Remaining;
            escort.Duration = carrier.Duration;
            escort.LegRiskSettled = carrier.LegRiskSettled;
            escort.LaneWorkAtMidpoint = carrier.LaneWorkAtMidpoint;
            escort.LaneWorkReturning = carrier.LaneWorkReturning;
            escort.LaneWorkHalfDuration = carrier.LaneWorkHalfDuration;
            escort.LaneWorkReturnDuration = carrier.LaneWorkReturnDuration;
        }

        private static void EndEscort(FleetRecord carrier, FleetRecord escort)
        {
            carrier.EscortId = "";
            carrier.EscortFee = 0;
            escort.Target = "";
            escort.Job = FleetJob.Relocate;
        }
    }
}
