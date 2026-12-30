using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    internal static partial class FleetEncounter
    {
        private sealed class Trip
        {
            internal FleetRecord Ship;
            internal string SubmarinePath;
            internal LocationConnection Route;
            internal SubmarineEncounterMission Leader;
            internal bool ArmamentApplied;
        }
        private static ConditionalWeakTable<SubmarineEncounterMission, Trip> active = new();
        private static readonly Dictionary<string, LocationConnection> present = new(StringComparer.Ordinal);
        internal static bool OnScene(FleetRecord ship) => present.ContainsKey(ship.Id);
        internal static bool WasPresent(FleetRecord ship, LocationConnection route) =>
            present.TryGetValue(ship.Id, out var encounterRoute) && encounterRoute == route;

        internal static void Install(Harmony harmony)
        {
            harmony.Patch(AccessTools.Method(typeof(CampaignMode), nameof(CampaignMode.AddExtraMissions)),
                postfix: new HarmonyMethod(typeof(FleetEncounter), nameof(AddEncounter)));
            harmony.Patch(AccessTools.Method(typeof(SubmarineEncounterMission), "LoadSubmarineInfo"),
                prefix: new HarmonyMethod(typeof(FleetEncounter), nameof(LoadRecordedSubmarine)));
            harmony.Patch(AccessTools.Method(typeof(SubmarineEncounterMission), "CreateMissionPositions"),
                postfix: new HarmonyMethod(typeof(FleetEncounter), nameof(PlaceOnRoute)));
            harmony.Patch(AccessTools.Method(typeof(SubmarineEncounterMission), "InitShipCommandManager"),
                prefix: new HarmonyMethod(typeof(FleetEncounter), nameof(EquipWeapons)),
                postfix: new HarmonyMethod(typeof(FleetEncounter), nameof(BindCaptain)));
            harmony.Patch(AccessTools.Method(typeof(GameSession), nameof(GameSession.StartRound), new[] { typeof(LevelData), typeof(bool) }),
                postfix: new HarmonyMethod(typeof(FleetEncounter), nameof(FuelCampaignDesigns)));
            FleetDamageScene.Install(harmony);
            FleetPersonnel.Install(harmony);
            harmony.Patch(AccessTools.Method(typeof(ShipCommandManager), "UpdateNavigation"),
                prefix: new HarmonyMethod(typeof(FleetEncounter), nameof(GuideEscort)));
        }

        private static bool LoadRecordedSubmarine(SubmarineEncounterMission __instance, ref SubmarineInfo __result)
        {
            if (!active.TryGetValue(__instance, out var trip)) return true;
            // Each mission gets its own mutable SubmarineInfo, just as the vanilla loader provides.
            __result = new SubmarineInfo(trip.SubmarinePath);
            return false;
        }

        private static void EquipWeapons(SubmarineEncounterMission __instance)
        {
            if (GameMain.NetworkMember?.IsClient == true || !active.TryGetValue(__instance, out var trip) ||
                trip.ArmamentApplied || __instance.MissionSub == null) return;
            FleetArmament.EquipEncounter(trip.Ship, __instance.MissionSub);
            trip.ArmamentApplied = true;
        }

        private static void FuelCampaignDesigns(GameSession __instance)
        {
            // Fleets without a surviving commander never call InitShipCommandManager.
            foreach (var encounter in __instance.Missions.OfType<SubmarineEncounterMission>())
                EquipWeapons(encounter);
            if (GameMain.NetworkMember?.IsClient == true || Entity.Spawner == null ||
                !ItemPrefab.Prefabs.TryGet("fuelrod".ToIdentifier(), out var rod)) return;
            foreach (var mission in __instance.Missions.OfType<SubmarineEncounterMission>())
            {
                if (!active.TryGetValue(mission, out _) || mission.MissionSub is not { Info.IsPlayer: true } sub) continue;
                var items = sub.GetItems(false);
                var reactor = items.Find(i => i.HasTag(Tags.Reactor) && !i.NonInteractable)?.GetComponent<Reactor>();
                var inventory = reactor?.Item.OwnInventory;
                if (inventory == null || reactor.Item.Condition <= 0 || inventory.AllItems.Any() || inventory.HowManyCanBePut(rod) == 0) continue;
                // Some campaign hulls (e.g. Typhon 2) rely entirely on player starting supplies.
                var spare = items.Find(i => i.HasTag("reactorfuel".ToIdentifier()) && i.Condition > 0 &&
                    i.ParentInventory?.Owner is not Character && inventory.CanBePut(i));
                if (spare != null && inventory.TryPutItem(spare, null))
                    reactor.PowerUpImmediately();
                else
                    Entity.Spawner.AddItemToSpawnQueue(rod, inventory, spawnIfInventoryFull: false,
                        onSpawned: item => { if (item?.ParentInventory == inventory) reactor.PowerUpImmediately(); });
            }
        }

        private static void PlaceOnRoute(SubmarineEncounterMission __instance, ref Vector2 preferredSpawnPos,
            List<Vector2> ___patrolPositions)
        {
            if (!active.TryGetValue(__instance, out var trip)) return;
            var level = Level.Loaded;
            var ship = trip.Ship;
            float fraction = 1f - Math.Clamp(ship.Remaining / (float)Math.Max(1, ship.Duration), 0f, 1f);
            if (__instance.Locations[0] != level.StartLocation) fraction = 1f - fraction;
            Vector2 target = Vector2.Lerp(level.StartPosition, level.EndPosition, MathHelper.Lerp(.16f, .84f, fraction));
            bool working = ship.Activity == FleetActivity.Working;
            if (working)
            {
                var site = ship.IsBeaconJob ? level.BeaconStation : FleetWrecks.SiteHull(ship.Target);
                target = site?.WorldPosition ?? (level.StartPosition + level.EndPosition) * .5f;
            }
            var positions = level.PositionsOfInterest.Where(p => p.PositionType == Level.PositionType.MainPath)
                .Select(p => p.Position.ToVector2())
                .Where(p => Vector2.DistanceSquared(p, level.StartPosition) >= 12000f * 12000f);
            if (trip.Leader?.MissionSub is Submarine leader)
            {
                float forward = Math.Sign(level.EndPosition.X - level.StartPosition.X);
                if (__instance.Locations[0] != level.StartLocation) forward = -forward;
                target = leader.WorldPosition - new Vector2(forward * Spacing(__instance.MissionSub, leader), 0f);
                var escortSize = __instance.MissionSub.GetDockedBorders().Size;
                var clearance = new Point(escortSize.X + 500, escortSize.Y + 500);
                foreach (var candidate in positions.OrderBy(p => Vector2.DistanceSquared(p, target)))
                {
                    var resolved = __instance.MissionSub.FindSpawnPos(candidate, clearance);
                    if (!ClearOfLeader(resolved, __instance.MissionSub, leader)) continue;
                    preferredSpawnPos = resolved;
                    return;
                }
                // Retain the native safe position if no nearby main-path point fits both hulls.
                return;
            }
            Vector2? closest = positions.OrderBy(p => Vector2.DistanceSquared(p, target)).Select(p => (Vector2?)p).FirstOrDefault();
            if (closest.HasValue)
            {
                Point size = __instance.MissionSub.GetDockedBorders().Size;
                preferredSpawnPos = __instance.MissionSub.FindSpawnPos(closest.Value, new Point(size.X + 500, size.Y + 500));
            }
            if (working)
            {
                ___patrolPositions.Clear();
                ___patrolPositions.Add(preferredSpawnPos);
            }
        }

        internal static void Dispose()
        {
            active = new();
            escorts = new();
            present.Clear();
            FleetDamageScene.Dispose();
            FleetPersonnel.Dispose();
        }

        private static void AddEncounter(CampaignMode __instance, LevelData levelData, List<Mission> ___extraMissions)
        {
            present.Clear();
            if (levelData?.Type != LevelData.LevelType.LocationConnection || !FleetCampaign.HasState(__instance.Map)) return;
            var route = __instance.Map.Connections.FirstOrDefault(connection => connection.LevelData == levelData);
            if (route == null) return;
            if (!MissionPrefab.Prefabs.TryGet("aic_fleet_dugong".ToIdentifier(), out var prefab)) return;
            int a = route.Locations[0].LocationIndex, b = route.Locations[1].LocationIndex;
            var encounters = new Dictionary<string, SubmarineEncounterMission>(StringComparer.Ordinal);
            // Keep native submarine creation/initial network event ordering identical on both peers.
            foreach (var ship in FleetCampaign.Ships.Where(s => s.Port < 0 &&
                ((s.From == a && s.To == b) || (s.From == b && s.To == a)))
                .OrderBy(s => s.Job == FleetJob.Escort).ThenBy(s => s.Id, StringComparer.Ordinal))
            {
                var model = FleetModels.Resolve(ship);
                if (model == null) continue;
                Location from = __instance.Map.Locations[ship.From];
                Location to = __instance.Map.Locations[ship.To];
                var mission = (SubmarineEncounterMission)prefab.Instantiate(new[] { from, to }, null);
                var trip = new Trip { Ship = ship, Route = route, SubmarinePath = model.FilePath };
                if (ship.Job == FleetJob.Escort && FleetCampaign.EscortPartner(ship) is FleetRecord merchant)
                    encounters.TryGetValue(merchant.Id, out trip.Leader);
                active.Add(mission, trip);
                FleetPersonnel.Configure(mission, ship);
                encounters.Add(ship.Id, mission);
                ___extraMissions.Add(mission);
            }
        }

        private static void BindCaptain(SubmarineEncounterMission __instance, HumanAIController __0, ShipCommandManager ___shipCommandManager,
            List<Character> ___characters)
        {
            if (!active.TryGetValue(__instance, out var trip)) return;
            var sub = __instance.MissionSub;
            if (trip.Leader?.MissionSub is Submarine leader && ___shipCommandManager.PatrolPositions.Count == 1)
                escorts.Add(___shipCommandManager, new EscortNavigation(leader, sub, ___shipCommandManager.PatrolPositions[0]));
            void Report(string key) => __0.Character.Speak(
                TextManager.GetWithVariable(key, "[ship]", trip.Ship.Name).Value, ChatMessageType.Radio,
                identifier: key.ToIdentifier(), minDurationBetweenSimilar: 60f);
            FleetDamageScene.Attach(__instance, trip.Ship.Damage, () =>
            {
                var old = trip.Ship.Activity;
                FleetCampaign.RefreshDistress(trip.Ship);
                if (old != trip.Ship.Activity && FleetCampaign.Find(trip.Ship.Id) == trip.Ship)
                {
                    if (trip.Ship.Activity == FleetActivity.Distress) Report("aic.fleet.sos");
                    else if (old == FleetActivity.Distress) Report("aic.fleet.recovered");
                }
                FleetCampaign.Changed();
            });
            foreach (var person in ___characters) FleetPersonnel.Track(trip.Ship,person);
            if ((trip.Ship.CrewLossMask & 1) == 0) __0.Character.Info?.Rename(trip.Ship.Captain);
            FleetPort.RegisterCaptain(trip.Ship, __0.Character);
            present[trip.Ship.Id] = trip.Route;
            if (trip.Ship.Activity == FleetActivity.Distress) Report("aic.fleet.sos");
        }

        internal static bool Abandoned(SubmarineEncounterMission mission) =>
            active.TryGetValue(mission, out var trip) && trip.Ship.CrewLossMask == 15;

        internal static bool Lost(SubmarineEncounterMission mission)
        {
            if (!active.TryGetValue(mission, out var trip)) return false;
            FleetCampaign.Lost(trip.Ship, trip.Route);
            return true;
        }
    }
}
