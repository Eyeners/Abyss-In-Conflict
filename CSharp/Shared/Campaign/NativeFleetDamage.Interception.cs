using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using HarmonyLib;

namespace AIC.Components
{
    internal static partial class NativeFleetDamage
    {
        private static string Identity(Leg leg)
        {
            if (!Client && string.IsNullOrEmpty(leg.Target)) leg.Target = Guid.NewGuid().ToString("N");
            return leg.Target ?? "";
        }

        internal static bool EligibleTarget(SubmarineEncounterMission raid) =>
            raid != null && !raid.Completed && !raid.Expired && !raid.Failed && Eligible(raid) &&
            raid.Prefab.Type != defense && raid.Prefab.TimeLimitWorldSteps > 0 &&
            raid.Locations is { Length: >= 2 } ends && ends[0] != null && ends[1] != null &&
            FleetCampaign.VisibleRoute(ends[0], ends[1]) &&
            (raid.Destination != null && RelayCampaign.Owns(raid.Destination) && AttackingPort(raid,raid.Destination) ||
             GameMain.GameSession?.Campaign?.GetFaction(raid.Faction)?.IsFactionHostile == true);

        // Before the first save a raid may have no GUID. Resolve the request by mission
        // key in that case, then pin the accepted order to the persistent leg identity.
        private static string MissionKey(SubmarineEncounterMission raid) => "native:" + Key(raid) + ":";

        internal static string TargetId(SubmarineEncounterMission raid) =>
            raid != null ? MissionKey(raid) + (Find(RelayCampaign.Map,raid,false)?.Target ?? "") : "";

        internal static string InterceptIdentity(Map map, string id)
        {
            var raid = TargetRaid(map, id);
            return raid != null && Find(map, raid, true) is Leg leg ? Identity(leg) : id;
        }

        internal static SubmarineEncounterMission TargetRaid(Map map, string id)
        {
            if (string.IsNullOrEmpty(id) || map == null) return null;
            return map.Locations.SelectMany(p => available(p)).OfType<SubmarineEncounterMission>()
                .FirstOrDefault(m => EligibleTarget(m) && (MissionKey(m) == id || TargetId(m) == id || Find(map,m,false) is Leg leg && leg.Target == id));
        }

        // Use the mission's native blueprint selection with the same seeded level and difficulty as spawning.
        // The temporary instance owns the selection fields until a real encounter initializes.
        private static readonly System.Reflection.MethodInfo copyMission = AccessTools.Method(typeof(object),"MemberwiseClone");
        private static readonly AccessTools.FieldRef<SubmarineEncounterMission, LevelData> levelForHull =
            AccessTools.FieldRefAccess<SubmarineEncounterMission, LevelData>("levelData");
        private static readonly AccessTools.FieldRef<SubmarineEncounterMission, float> difficultyForHull =
            AccessTools.FieldRefAccess<SubmarineEncounterMission, float>("missionDifficulty");
        private static readonly Func<SubmarineEncounterMission,SubmarineInfo> selectHull =
            AccessTools.MethodDelegate<Func<SubmarineEncounterMission,SubmarineInfo>>(
                AccessTools.Method(typeof(SubmarineEncounterMission),"LoadSubmarineInfo"));

        private static SubmarineInfo ResolveHull(SubmarineEncounterMission raid, LocationConnection route, Leg leg)
        {
            if (!string.IsNullOrEmpty(leg.ModelKey) && FleetModels.Resolve(leg.Model,leg.ModelKey) is SubmarineInfo recorded)
                return recorded;
            if (route?.LevelData == null) return null;
            var hull = raid.MissionSubInfo;
            if (hull == null)
            {
                var copy = (SubmarineEncounterMission)copyMission.Invoke(raid,null);
                levelForHull(copy) = route.LevelData;
                var settings = raid.Prefab.ConfigElement;
                float difficulty = settings.GetAttributeBool("difficultybasedonfurthestexploredlevel",false)
                    ? RelayCampaign.Map.GetHighestVisitedLevelDifficulty() : route.LevelData.Difficulty;
                difficultyForHull(copy) = Math.Clamp(difficulty,settings.GetAttributeFloat("minforceddifficulty",0f),
                    settings.GetAttributeFloat("maxforceddifficulty",100f));
                hull = selectHull(copy);
            }
            if (hull == null) return null;
            leg.Model = System.IO.Path.GetFileNameWithoutExtension(hull.FilePath);
            leg.ModelKey = FleetModels.KeyForPath(hull.FilePath);
            return hull;
        }

        private static FleetCombat.Vessel Enemy(SubmarineInfo hull, Leg leg) => new FleetCombat.Vessel(leg.Damage,
            FleetArmament.Slots(hull).Where(s => s.Armed).Select(s => s.Weapon), leg.CrewLossMask) { Tier = hull.Tier };

        private static void UseRecordedHull(SubmarineEncounterMission __instance, ref SubmarineInfo __result)
        {
            if (!Eligible(__instance) || __instance.Locations is not { Length: >= 2 } ends ||
                ends[0] == null || !available(ends[0]).Contains(__instance)) return;
            var leg = Find(RelayCampaign.Map,__instance,false);
            if (leg == null || string.IsNullOrEmpty(leg.ModelKey)) return;
            if (FleetModels.FileFor(leg.Model,leg.ModelKey) is BaseSubFile file && file.Path != __result?.FilePath)
                __result = new SubmarineInfo(file.Path.Value);
        }

        private static void FinishEnemy(LocationConnection route, SubmarineEncounterMission raid, Leg leg, FleetCombat.Vessel enemy)
        {
            leg.CrewLossMask = enemy.CrewLossMask;
            if (enemy.Destroyed)
                FleetWrecks.Lose(route, Identity(leg), raid.Name.Value, leg.Model, null, modelKey: leg.ModelKey);
        }

        // Native missions only change legs at world commit. Fleet orders also advance live,
        // so follow the remaining native path for those shifts without moving the mission twice.
        private static (Location from, Location to, float progress) Course(Map map, SubmarineEncounterMission raid, int elapsed)
        {
            var from = raid.Locations[0];
            var to = raid.Locations[1];
            var path = raid.PathToDestination;
            int index = path.IsDefaultOrEmpty ? -1 : path.IndexOf(to);
            int duration = raid.Prefab.TimeLimitWorldSteps;
            float progress = raid.WorldStepsSinceUnlocked + Fraction(map, raid);
            for (int i = 0; i < elapsed; i++)
            {
                var relay = RelayCampaign.Find(from.GetConnection(to));
                progress += RelayTraffic.SpeedAt(relay, map.WorldStepCount + i, raid);
                if (progress < duration) continue;
                if (index < 0 || index + 1 >= path.Length || !raid.MorePathToDestinationRemaining)
                    return (from, to, duration);
                from = to;
                to = path[++index];
                progress = 0;
            }
            return (from, to, progress);
        }

        internal static Location Rendezvous(Map map, SubmarineEncounterMission raid, Location here)
        {
            var (from, to, progress) = Course(map, raid, FleetCampaign.UncommittedSteps(map));
            return here == to && progress < raid.Prefab.TimeLimitWorldSteps ? from : to;
        }

        // A ship that receives a new target at sea can turn on its current lane. Keep the
        // same physical position and paid toll. Travel already completed becomes the return time.
        private static void FaceTarget(FleetRecord ship, int a, int b, float position)
        {
            if (ship.Port >= 0 || ship.Activity != FleetActivity.Sailing || ship.Duration <= 0 ||
                ship.Remaining <= 0 || ship.Remaining > ship.Duration || FleetEncounter.OnScene(ship)) return;
            int travelled = ship.Duration - ship.Remaining;
            float along = travelled / (float)ship.Duration;
            bool reverse = ship.From == a && ship.To == b ? position < along :
                           ship.From == b && ship.To == a ? 1f - position < along :
                           ship.From == a || ship.From == b;
            if (!reverse) return;
            if (travelled == 0)
            {
                ship.Port = ship.From;
                ship.To = -1;
                ship.Wait(FleetActivity.Holding, 1);
            }
            else
            {
                (ship.From, ship.To) = (ship.To, ship.From);
                ship.Remaining = travelled;
            }
            ship.Destination = b;
        }

        internal static void AimIntercept(Map map, FleetRecord ship, SubmarineEncounterMission raid)
        {
            if (raid == null || ship.Port >= 0) return;
            var (from, to, progress) = Course(map, raid, FleetCampaign.UncommittedSteps(map));
            FaceTarget(ship, from.LocationIndex, to.LocationIndex, progress / raid.Prefab.TimeLimitWorldSteps);
        }

        private static bool Crossed(FleetRecord ship, int a, int b, float previous, float next)
        {
            if (ship.Port >= 0)
                return ship.Port == a && previous <= 0f || ship.Port == b && next >= 1f;
            if (ship.Activity != FleetActivity.Sailing || ship.Duration <= 0) return false;
            bool matching = ship.From == a && ship.To == b;
            if (!matching && !(ship.From == b && ship.To == a))
                return ship.To == b && ship.Remaining == 1 && next >= 1f;
            float start = Math.Clamp(1f - ship.Remaining / (float)ship.Duration,0f,1f);
            float end = Math.Min(1f,start + 1f / ship.Duration);
            float gapBefore = (matching ? start : 1f-start) - previous;
            float gapAfter = (matching ? end : 1f-end) - next;
            return gapBefore * gapAfter <= .000001f;
        }

        private static void EndIntercept(FleetRecord ship)
        {
            ship.Order = FleetOrder.None;
            ship.OrderShip = "";
            ship.OrderLocation = ship.OrderOther = -1;
        }

        // Resolve only after all successor missions have been created. Never retarget an
        // orphaned order to another ship of the same type on a busy connection.
        internal static void ReconcileOrders(Map map)
        {
            foreach (var ship in FleetCampaign.Ships)
            {
                if (ship.Order != FleetOrder.Intercept) continue;
                var raid = TargetRaid(map, ship.OrderShip);
                if (raid == null) EndIntercept(ship);
                else
                {
                    string id = Identity(Find(map, raid, true));
                    int destination = raid.Locations[1].LocationIndex;
                    if (ship.OrderLocation == destination && ship.OrderShip == id) continue;
                    ship.OrderLocation = destination;
                    ship.OrderShip = id;
                }
                FleetCampaign.Changed();
            }
        }

        internal static void Crossings(Map map, SubmarineEncounterMission raid, int elapsed)
        {
            if (Client || !EligibleTarget(raid)) return;
            var leg = Find(map,raid,true);
            if (InScene(raid, leg)) return;
            int step = map.WorldStepCount + elapsed;
            if (step <= leg.LastPassageStep) return;
            leg.LastPassageStep = step;
            if (!FleetCampaign.Ships.Any(s => s.Order == FleetOrder.Intercept)) return;
            string id = Identity(leg);
            var (from, to, progress) = Course(map, raid, elapsed - 1);
            var route = from.GetConnection(to);
            int duration = raid.Prefab.TimeLimitWorldSteps;
            if (route == null || progress >= duration || !FleetCampaign.VisibleRoute(from, to)) return;
            var relay = RelayCampaign.Find(route);
            float start = progress / duration;
            float end = Math.Min(1f, (progress + RelayTraffic.SpeedAt(relay,step-1,raid)) / duration);
            var orderIds = new HashSet<string>(StringComparer.Ordinal) { id, TargetId(raid), MissionKey(raid) };
            var pursuing = FleetCampaign.Ships.Where(s => s.Order == FleetOrder.Intercept && orderIds.Contains(s.OrderShip) &&
                s.Directed && s.CrewLossMask != 15 && !s.Damage.Immobilized && !FleetEncounter.OnScene(s)).ToArray();
            int a = from.LocationIndex, b = to.LocationIndex;
            foreach (var ship in pursuing) FaceTarget(ship, a, b, start);
            var patrol = pursuing.Where(s => Crossed(s,a,b,start,end)).OrderBy(s => s.Id,StringComparer.Ordinal).ToArray();
            if (patrol.Length == 0) return;
            if (ResolveHull(raid,route,leg) is not SubmarineInfo hull)
            {
                DebugConsole.AddWarning($"[AIC] Intercept{Contact(raid)} at {a}->{b}: missing encounter blueprint.");
                return;
            }
            DebugConsole.NewMessage($"[AIC] Intercept{Contact(raid)} at {a}->{b}, step {step}: " +
                string.Join(", ", patrol.Select(s => s.Name)));
            var enemy = Enemy(hull,leg);
            bool stopped = FleetCampaign.FightRaid(route, enemy, patrol, 0f);
            foreach (var ship in patrol) EndIntercept(ship);
            FinishEnemy(route,raid,leg,enemy);
            if (stopped) FleetCampaign.MarkRaidRepelled(map,raid);
            FleetCampaign.Changed();
        }
    }
}
