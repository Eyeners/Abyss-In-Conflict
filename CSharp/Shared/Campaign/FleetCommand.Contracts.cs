using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;

namespace AIC.Components
{
    internal static class FleetCommandContracts
    {
        internal static bool Hired(FleetRecord ship) => ship is { PlayerOwned: false, ContractShifts: > 0, ContractHome: >= 0 };

        internal static bool BelongsTo(FleetRecord ship, Location home) => home != null && ship != null &&
            (ship.PlayerOwned ? ship.HomePort == home.LocationIndex : Hired(ship) && ship.ContractHome == home.LocationIndex);

        private static bool WithinKnownRegion(FleetRecord ship, Location home)
        {
            if (RelayCampaign.Map is not Map map || home.Biome == null) return false;
            if (ship.Port >= 0)
            {
                var berth = RelayCampaign.At(ship.Port);
                return FleetCampaign.VisibleOnMap(berth) && berth.Biome?.Identifier == home.Biome.Identifier &&
                    FleetCampaign.SafePort(berth);
            }
            if (ship.Activity != FleetActivity.Sailing || ship.From < 0 || ship.To < 0 ||
                ship.From >= map.Locations.Count || ship.To >= map.Locations.Count) return false;
            var from = map.Locations[ship.From];
            var to = map.Locations[ship.To];
            return from?.GetConnection(to) is { Locked: false } &&
                from.Biome?.Identifier == home.Biome.Identifier && to.Biome?.Identifier == home.Biome.Identifier &&
                FleetCampaign.VisibleRoute(from, to);
        }

        internal static bool Eligible(FleetRecord ship, Location home) => home != null && RelayCampaign.Owns(home) &&
            ship is { PlayerOwned: false, ContractShifts: 0, Dispatch: null } && WithinKnownRegion(ship, home) &&
            ship.Activity is (FleetActivity.Signing or FleetActivity.Trading or FleetActivity.Holding or FleetActivity.Sailing) &&
            ship.Job is (FleetJob.None or FleetJob.Trade or FleetJob.Relocate) &&
            ship.EscortId.Length == 0 && ship.CrewLossMask != 15 && ship.Damage.Worst < 3;

        internal static IEnumerable<FleetRecord> Candidates(Location home) => FleetCampaign.Ships
            .Where(s => Eligible(s, home)).OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase);

        internal static int Strength(FleetRecord ship)
        {
            if (FleetModels.Resolve(ship) != null) return FleetCombat.PreviewStrength(ship);
            // A legacy or disabled blueprint can still be displayed on the campaign map.
            int baseline = ship.Merchant ? 7 : 12;
            int survivors = FleetPersonnel.Survivors(ship).Count();
            return (int)Math.Round(baseline * ship.Damage.WeaponFactor *
                (ship.Condition / 100f) * survivors / 4f);
        }

        internal static int Quote(FleetRecord ship, int shifts) => ship == null || shifts is not (4 or 8 or 12) ? 0 :
            (100 + 10 * Strength(ship)) * shifts;

        internal static int RaidStrength(Mission raid, LocationConnection approach, FleetDamage damage)
        {
            float difficulty = approach?.LevelData?.Difficulty ?? 0f;
            return Math.Max(6, (int)Math.Round((10 + 3 * (raid.Difficulty ?? 3) + difficulty * .15f) *
                (damage?.WeaponFactor ?? 1f)));
        }

        internal static bool Hire(FleetRecord ship, Location home, int shifts, Func<int, bool> pay)
        {
            if (GameMain.NetworkMember?.IsClient == true || !Eligible(ship, home) || pay == null) return false;
            int price = Quote(ship, shifts);
            if (price <= 0 || ship.Wallet > int.MaxValue - price || !pay(price)) return false;
            FleetCampaign.ReleaseOrder(ship);
            ship.Wallet += price;
            ship.SettleArrears();
            ship.ContractHome = home.LocationIndex;
            ship.ContractShifts = shifts;
            ship.Mode = FleetMode.Command;
            FleetCampaign.Changed();
            return true;
        }

        internal static bool Renew(FleetRecord ship, Location home, int shifts, Func<int, bool> pay)
        {
            if (GameMain.NetworkMember?.IsClient == true || !Hired(ship) || !BelongsTo(ship, home) ||
                shifts is not (4 or 8 or 12) || pay == null) return false;
            int price = Quote(ship, shifts);
            if (price <= 0 || ship.ContractShifts > int.MaxValue - shifts || !pay(price)) return false;
            ship.ContractShifts += shifts;
            ship.ContractHome = home.LocationIndex;
            ship.Mode = FleetMode.Command;
            FleetCampaign.Changed();
            return true;
        }

        internal static void Tick(FleetRecord ship)
        {
            if (!Hired(ship)) return;
            ship.ContractShifts--;
            if (ship.ContractShifts == 0 || !RelayCampaign.Owns(RelayCampaign.At(ship.ContractHome)))
            {
                FleetCampaign.ReleaseOrder(ship);
                ship.ContractHome = -1;
                ship.ContractShifts = 0;
            }
            FleetCampaign.Changed();
        }

        internal static bool AcceptsWork(FleetRecord ship, Mission mission)
        {
            if (!Hired(ship)) return true;
            int difficulty = Math.Clamp(mission.Difficulty ?? 2, 1, 4);
            int risk = mission is NestMission ? 5 + 3 * difficulty : 2 + difficulty;
            return Strength(ship) >= risk;
        }

        internal static bool Accepts(FleetRecord ship, FleetOrder order, Location target, Location other = null)
        {
            if (!Hired(ship) || order == FleetOrder.None) return true;
            if (target == null || ship.Damage.Immobilized || ship.CrewLossMask == 15) return false;
            int risk = order switch
            {
                FleetOrder.Guard or FleetOrder.PatrolRelay => 7,
                FleetOrder.Follow or FleetOrder.RepairBeacon or FleetOrder.Assist or FleetOrder.Salvage => 5,
                _ => 1
            };
            if (target.HasOutpost() && !FleetCampaign.SafePort(target)) risk += 10;
            if (other != null && target.GetConnection(other)?.LevelData?.HasHuntingGrounds == true) risk += 10;
            if (order == FleetOrder.Guard)
                risk = Math.Max(risk, (NativeFleetDamage.IncomingStrength(target) + 1) / 2);
            return Strength(ship) >= risk;
        }
    }
}
