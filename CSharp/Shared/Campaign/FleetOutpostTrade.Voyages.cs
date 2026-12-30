using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Barotrauma;
using HarmonyLib;

namespace AIC.Components
{
    internal static partial class FleetOutpostTrade
    {
        private static readonly ConditionalWeakTable<Location, XElement> savedMissions = new();

        private static void InstallVoyages(Harmony harmony)
        {
            HarmonyMethod Hook(string name) => new HarmonyMethod(typeof(FleetOutpostTrade), name);
            harmony.Patch(AccessTools.Method(typeof(SubmarineEncounterMission), "LoadItemsRecursive"), prefix: Hook(nameof(LoadCargo)));
            harmony.Patch(AccessTools.Method(typeof(Mission), "ApplyActionsOnComplete"), prefix: Hook(nameof(LeaveLeg)));
            harmony.Patch(AccessTools.Method(typeof(SubmarineEncounterMission), "EndMissionSpecific"), prefix: Hook(nameof(EndEncounter)));
            harmony.Patch(AccessTools.Method(typeof(Mission), "ContinuePathTowardsDestination"),
                prefix: Hook(nameof(BeforeNextLeg)), postfix: Hook(nameof(AfterNextLeg)));
            harmony.Patch(AccessTools.Method(typeof(Location), nameof(Location.Save)), postfix: Hook(nameof(Save)));
            harmony.Patch(AccessTools.Method(typeof(Location), nameof(Location.LoadMissions)), postfix: Hook(nameof(Read)));
            harmony.Patch(AccessTools.Method(typeof(Location), nameof(Location.InstantiateLoadedMissions)), postfix: Hook(nameof(Restore)));
        }

        private static bool LoadCargo(SubmarineEncounterMission __instance, ContentXElement __1)
        {
            if (__1 != null || !cargo.TryGetValue(__instance, out var shipment)) return true;
            if (GameMain.NetworkMember?.IsClient == true) return false;
            var sub = __instance.MissionSub;
            foreach (var (id, quantity) in shipment.Goods)
            {
                if (!ItemPrefab.Prefabs.TryGet(id, out var goods)) continue;
                var box = FleetCrates.PrefabFor(goods);
                var prefab = box ?? goods;
                var position = __instance.GetCargoSpawnPosition(prefab, out _, sub);
                if (!position.HasValue) continue;
                int available = (int)Math.Floor(quantity + .00001d);
                while (available > 0)
                {
                    int count = box == null ? 1 : Math.Min(available, FleetCrates.PackSize(goods));
                    available -= count;
                    Entity.Spawner.AddItemToSpawnQueue(prefab, position.Value, onSpawned: entity =>
                    {
                        if (!cargo.TryGetValue(__instance, out var active) || active != shipment || __instance.Completed || sub.Removed)
                        {
                            Entity.Spawner.AddEntityToRemoveQueue(entity);
                            return;
                        }
                        entity.Submarine = sub;
                        entity.FindHull();
                        __instance.DisallowStealingIfNeeded(entity);
                        foreach (var rack in __instance.cargoContainersInSub)
                            if (rack.Inventory.TryPutItem(entity, null)) break;
                        foreach (var tag in __instance.Prefab.Tags) entity.AddTag(tag);
                        if (box != null) FleetCrates.Configure(entity, goods, count);
                        shipment.OnBoard.Add((entity, id, count));
                    });
                }
            }
            return false;
        }

        private static bool Aboard(Item item, Submarine sub) =>
            !item.Removed && item.Condition > 0 && (item.GetRootInventoryOwner() switch
            {
                Character character => !character.IsOnPlayerTeam && character.Submarine == sub,
                Item root => root.Submarine == sub,
                _ => item.Submarine == sub
            });

        private static Dictionary<Identifier, double> Remaining(Shipment shipment, SubmarineEncounterMission mission)
        {
            var remaining = new Dictionary<Identifier, double>(shipment.Goods);
            foreach (var (item, id, count) in shipment.OnBoard)
            {
                int aboard = Aboard(item, mission.MissionSub) ? count : 0;
                if (aboard > 0 && item.GetComponent<AICFreightManifest>() is AICFreightManifest box)
                    aboard = Math.Clamp(box.Quantity, 0, count);
                if (aboard != count) remaining[id] = Math.Max(0, remaining[id] - count + aboard);
            }
            return remaining;
        }

        private static void LeaveLeg(Mission __instance)
        {
            if (__instance is not SubmarineEncounterMission mission || !cargo.TryGetValue(mission, out var shipment)) return;
            shipment.Goods = Remaining(shipment, mission);
            // Once delivered or assigned to the next leg, the onboard cargo is no longer loot at this location.
            foreach (var (item, _, _) in shipment.OnBoard)
                if (Aboard(item, mission.MissionSub)) Entity.Spawner.AddEntityToRemoveQueue(item);
            shipment.OnBoard.Clear();
        }

        private static void EndEncounter(SubmarineEncounterMission __instance)
        {
            if (!cargo.TryGetValue(__instance, out var shipment)) return;
            shipment.Goods = Remaining(shipment, __instance);
            shipment.OnBoard.Clear();
        }

        private static void BeforeNextLeg(Mission __instance, out HashSet<Mission> __state)
        {
            __state = __instance.MorePathToDestinationRemaining && cargo.TryGetValue(__instance, out _)
                ? __instance.PathToDestination[1].AvailableMissions.ToHashSet() : null;
        }

        private static void AfterNextLeg(Mission __instance, HashSet<Mission> __state)
        {
            if (__state == null) return;
            var next = __instance.PathToDestination[1].AvailableMissions.FirstOrDefault(m =>
                !__state.Contains(m) && m.Prefab == __instance.Prefab && m.OriginLocation == __instance.OriginLocation &&
                m.Destination == __instance.Destination);
            if (next != null && cargo.TryGetValue(__instance, out var shipment))
            {
                cargo.Add(next, shipment);
                cargo.Remove(__instance);
            }
        }

        // Location.Save emits exactly one row per available mission, in enumeration order.
        private static void Save(Location __instance, XElement __result)
        {
            var rows = __result.Element("missions");
            if (rows == null) return;
            foreach (var (row, mission) in rows.Elements("mission").Zip(__instance.AvailableMissions))
            {
                if (mission is not SubmarineEncounterMission sub || !cargo.TryGetValue(mission, out var shipment)) continue;
                row.Add(new XElement("aicfreight", new XAttribute("category", shipment.Category.Value),
                    Remaining(shipment, sub).Where(p => p.Value > 0).Select(p => new XElement("good",
                        new XAttribute("id", p.Key.Value), new XAttribute("quantity", p.Value)))));
            }
        }

        private static void Read(Location __instance, XElement __0)
        {
            savedMissions.Remove(__instance);
            var rows = __0.Element("missions");
            if (rows?.Elements("mission").Any(m => m.Element("aicfreight") != null) == true)
                savedMissions.Add(__instance, new XElement(rows));
        }

        private static void Restore(Location __instance)
        {
            if (!savedMissions.TryGetValue(__instance, out var rows)) return;
            savedMissions.Remove(__instance);
            if (GameMain.NetworkMember?.IsClient == true) return;
            // Vanilla skips prefabs missing from the current mod list, and may then append new initial missions.
            var missions = __instance.AvailableMissions.GroupBy(m => m.Prefab.Identifier)
                .ToDictionary(g => g.Key, g => new Queue<Mission>(g));
            foreach (var row in rows.Elements("mission"))
            {
                var id = ((string)row.Attribute("prefabid") ?? "").ToIdentifier();
                if (!missions.TryGetValue(id, out var group) || !group.TryDequeue(out var mission) ||
                    row.Element("aicfreight") is not XElement freight) continue;
                var shipment = new Shipment { Category = ((string)freight.Attribute("category") ?? "").ToIdentifier() };
                if (shipment.Category.IsEmpty) continue;
                foreach (var entry in freight.Elements("good"))
                    if ((string)entry.Attribute("id") is string item && double.TryParse((string)entry.Attribute("quantity"),
                        NumberStyles.Float, CultureInfo.InvariantCulture, out double value) && double.IsFinite(value) && value > 0)
                        shipment.Goods[item.ToIdentifier()] = value;
                cargo.Add(mission, shipment);
            }
        }
    }
}
