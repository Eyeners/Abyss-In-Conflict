using System;
using System.Linq;
using Barotrauma;

namespace AIC.Components
{
    internal static partial class FleetCampaign
    {
        private static readonly Identifier playerNest = "nestmission_playeroutpost".ToIdentifier();

        private static bool PlayerAtOrApproaching(Map map, Location port)
        {
            if (map.CurrentLocation == port || map.SelectedLocation == port) return true;
            var level = Level.Loaded;
            return level != null && (level.StartLocation == port || level.EndLocation == port);
        }

        // Location.Save persists WorldStepsSinceUnlocked. Subtracting it from the committed map clock
        // distinguishes a later nest of the same species after a campaign save/load.
        private static string NestKey(Map map, Mission mission) =>
            $"{mission.Prefab.Identifier.Value}/{map.WorldStepCount - mission.WorldStepsSinceUnlocked}";

        private static bool AvailableNest(Mission mission, Location port) =>
            mission is NestMission && mission.Prefab.Tags.Contains(playerNest) &&
            !mission.Completed && !mission.Failed && !mission.Expired &&
            mission.Locations[0] == port && mission.Locations[1] == port &&
            !port.SelectedMissions.Contains(mission) && !GameMain.GameSession.Missions.Contains(mission);

        private static int NestFee(Mission mission)
        {
            // Home & Harbor's station nests pay the player through station effects. Their ordinary
            // cave equivalents have a monetary reward. Prefer a nonzero station reward set by a mod.
            var prefab = mission.Prefab;
            int reward = prefab.Reward;
            if (reward <= 0)
            {
                var tags = prefab.Tags;
                string ordinary = tags.Contains("playeroutpostcrawlernest".ToIdentifier()) ? "crawlernest" :
                    tags.Contains("playeroutpostmudraptornest".ToIdentifier()) ? "mudraptornest" :
                    tags.Contains("playeroutpostthreshernest".ToIdentifier()) ? "tigerthreshernest" : null;
                if (ordinary == null || !MissionPrefab.Prefabs.TryGet(ordinary.ToIdentifier(), out var paidNest)) return 0;
                reward = paidNest.Reward;
            }
            return (int)Math.Clamp(Math.Round(reward * (double)GameMain.GameSession.Campaign.Settings.MissionRewardMultiplier / 2d), 0, int.MaxValue);
        }

        private static bool TryStartNest(Map map, FleetRecord ship, Location port)
        {
            if (!SafePort(port) || !RelayCampaign.Owns(port) || PlayerAtOrApproaching(map, port) ||
                Ships.Any(s => s.Job == FleetJob.Nest && s.JobStart == port.LocationIndex)) return false;
            var nest = port.AvailableMissions.FirstOrDefault(m => AvailableNest(m, port) &&
                !ReservedByOther(ship, port, NestKey(map, m)));
            if (nest == null || !FleetMarkets.CanFundContract(port, ship, NestFee(nest))) return false;
            ship.Job = FleetJob.Nest;
            ship.JobStart = ship.JobEnd = ship.Destination = port.LocationIndex;
            ship.Target = NestKey(map, nest);
            ship.Wait(FleetActivity.Working, 2);
            return true;
        }

        private static void AdvanceNest(Map map, FleetRecord ship)
        {
            var port = (uint)ship.JobStart < map.Locations.Count ? map.Locations[ship.JobStart] : null;
            Mission nest = null;
            if (port != null && ship.Port == port.LocationIndex && SafePort(port) && RelayCampaign.Owns(port) &&
                !PlayerAtOrApproaching(map, port))
                nest = port.AvailableMissions.FirstOrDefault(m => AvailableNest(m, port) && NestKey(map, m) == ship.Target);
            if (nest != null && --ship.Remaining > 0) return;
            ship.Job = FleetJob.None;
            ship.Target = "";
            ship.Wait(FleetActivity.Trading, 1);
            if (nest == null || !FleetMarkets.PayContract(port, ship, NestFee(nest))) return;

            // The state-machine marks the contract settled first. Only the native station effects
            // run here; ApplyActionsOnComplete would also credit the player's bank, XP and talents.
            nest.Completed = true;
            nest.ApplyActions(nest.Prefab.ActionsOnComplete);
            port.SetAvailableMissions(port.AvailableMissions.Where(m => m != nest).ToList());
#if CLIENT
            map.RemoveMissionIcon(nest);
#else
            if (GameMain.GameSession.Campaign is MultiPlayerCampaign campaign)
                campaign.IncrementLastUpdateIdForFlag(MultiPlayerCampaign.NetFlags.MapAndMissions);
#endif
        }
    }
}
