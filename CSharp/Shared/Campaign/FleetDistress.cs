using System;
using System.Linq;
using Barotrauma;

namespace AIC.Components
{
    internal static partial class FleetCampaign
    {
        private static string IncidentId(FleetRecord ship) => ship.Id + "/" + ship.DistressSerial;

        private static bool CompleteRescue(Map map, FleetRecord rescuer, LocationConnection route)
        {
            var target = Ships.FirstOrDefault(s => s.Activity == FleetActivity.Distress && IncidentId(s) == rescuer.Target &&
                Connection(map, s.From, s.To) == route);
            if (target == null) return true;
            if (FleetEncounter.WasPresent(target, route)) return false;
            // Restore enough propulsion or hull integrity for the casualty to make for a repair port.
            if (target.Damage[FleetSystem.Propulsion] == 3) target.Damage[FleetSystem.Propulsion] = 2;
            if (target.Damage[FleetSystem.Structure] == 3 && target.Damage[FleetSystem.Mechanical] >= 2)
                target.Damage[FleetSystem.Structure] = 2;
            target.Damage.PendingFire = false;
            int fee = Math.Min(240, Math.Min(target.Wallet, int.MaxValue - rescuer.Wallet));
            target.Wallet -= fee;
            rescuer.Wallet += fee;
            RefreshDistress(target);
            return true;
        }

        internal static void RefreshDistress(FleetRecord ship)
        {
            if (ship.Port >= 0) return;
            if (ship.Damage.Immobilized)
            {
                if (ship.Activity == FleetActivity.Distress) return;
                bool atLaneWorksite = ship.Port < 0 && ship.LaneWorkAtMidpoint &&
                    ship.Activity is FleetActivity.Working or FleetActivity.Holding;
                FinishDispatch(ship, "joblost");
                var partner = EscortPartner(ship);
                if (partner != null)
                {
                    var carrier = ship.Job == FleetJob.Escort ? partner : ship;
                    var escort = carrier == ship ? partner : ship;
                    EndEscort(carrier, escort);
                    // Both ships were already exposed to the incident on this leg.
                    if (ship.LegRiskSettled) partner.LegRiskSettled = true;
                }
                ship.DistressSerial++;
                ship.Job = FleetJob.Relocate;
                ship.Target = "";
                if (atLaneWorksite)
                {
                    ship.Duration = 2;
                    ship.Remaining = 1;
                }
                ship.Activity = FleetActivity.Distress;
                ClearLaneWorkState(ship);
                Changed();
            }
            else if (ship.Activity == FleetActivity.Distress)
            {
                ship.Job = FleetJob.Relocate;
                ship.Destination = -1;
                ship.Activity = FleetActivity.Sailing;
                ship.Remaining = Math.Max(1, ship.Remaining);
                Changed();
            }
        }

        private static bool ApplyIncident(FleetRecord ship, LocationConnection route, int impact)
        {
            if (impact <= 0) return true;
            var rng = new Random(Rand.Int(int.MaxValue, Rand.RandSync.Unsynced));
            int severity = ship.Damage.Hit((impact + 9) / 10, rng);
            float casualtyChance = severity == 3 ? .60f : severity == 2 ? .18f : 0;
            if (rng.NextDouble() < casualtyChance)
            {
                var alive = Enumerable.Range(0, 4).Where(slot => (ship.CrewLossMask & (1 << slot)) == 0).ToArray();
                if (alive.Length > 0) ship.CrewLossMask |= 1 << alive[rng.Next(alive.Length)];
            }
            if (ship.Damage.Condition == 0 || ship.CrewLossMask == 15)
            {
                Lost(ship, route);
                return false;
            }
            RefreshDistress(ship);
            return ship.Activity != FleetActivity.Distress;
        }
    }
}
