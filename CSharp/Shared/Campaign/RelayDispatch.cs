using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Xml.Linq;
using Barotrauma;
using HarmonyLib;

namespace AIC.Components
{
    internal static class RelayDispatch
    {
        internal const int MaterialCost = 2, FoodCost = 4, FuelCost = 1;
        internal const int ConstructionCost = 5000;
        private static readonly Identifier MaterialId = "constructionmaterials".ToIdentifier();
        private static readonly Identifier FoodId = "food".ToIdentifier();
        private static readonly Identifier FuelId = "reactorfuel".ToIdentifier();
        private static Type dataType, dwellerType, resourceType;
        private static MethodInfo getData, syncFromItems, syncToItems, getResource, setResource, removeDweller;
        private static Item pendingShipment;
        private static Level visited;
        private static RelayRecord garrison;
        private static readonly List<(Character Person, XElement Stored)> occupants = new();

        internal static void Install(Harmony harmony)
        {
            harmony.Patch(AccessTools.Method(typeof(GameSession), nameof(GameSession.StartRound), new[]{typeof(LevelData),typeof(bool)}),
                postfix: new HarmonyMethod(typeof(RelayDispatch), nameof(EnterRelay)));
            harmony.Patch(AccessTools.Method(typeof(GameSession), nameof(GameSession.EndRound)),
                prefix: new HarmonyMethod(typeof(RelayDispatch), nameof(LeaveRelay)));
        }

        private static void ResolveDlc()
        {
            if (getData != null) { return; }
            dataType = AccessTools.TypeByName("HomeAndHarbor.PersistentOutpostData");
            dwellerType = AccessTools.TypeByName("HomeAndHarbor.OutpostDwellerManager");
            resourceType = AccessTools.TypeByName("HomeAndHarbor.ResourceManager");
            if (dataType == null || dwellerType == null || resourceType == null) { return; }
            syncFromItems = AccessTools.Method(resourceType, "SyncResourcesWithLoadedOutpostItems");
            syncToItems = AccessTools.Method(resourceType, "SyncLoadedOutpostItemsWithResources");
            getResource = AccessTools.Method(resourceType, "GetResource");
            setResource = AccessTools.Method(resourceType, "SetResource");
            removeDweller = AccessTools.Method(dwellerType, "RemoveDweller");
            getData = AccessTools.Method(dataType, "GetPersistentOutpostData");
        }

        private static object Station(Location home)
        {
            if (home == null || GameMain.GameSession?.Campaign?.Map?.CurrentLocation != home ||
                !Level.IsLoadedOutpost || Level.Loaded.StartLocation != home) { return null; }
            ResolveDlc();
            var data = getData?.Invoke(null, new object[]{home});
            return data != null && (bool)AccessTools.Property(dataType, "IsPlayerOwned").GetValue(data) ? data : null;
        }

        private static Dictionary<string, Character> AvailableCrew(object station)
        {
            var result = new Dictionary<string, Character>();
            if (station == null) { return result; }
            var manager = AccessTools.Field(dataType, "DwellerManager").GetValue(station);
            var all = (IEnumerable<Character>)AccessTools.Property(dwellerType, "SpawnedCharacters").GetValue(manager);
            foreach (var person in all)
            {
                if (person?.Info == null || person.Removed || person.IsDead || person.IsPlayer ||
                    Entity.Spawner?.IsInRemoveQueue(person) == true) { continue; }
                var info = AccessTools.Method(dwellerType, "FindDwellerInfo").Invoke(manager, new object[]{person});
                if (info == null || (bool)AccessTools.Property(info.GetType(), "IsUnavailableForWork").GetValue(info) ||
                    (int)AccessTools.Property(info.GetType(), "AssignedWorkstationId").GetValue(info) > 0) { continue; }
                result[person.Info.Name + " (#" + person.ID + ")"] = person;
            }
            return result;
        }

        internal static IEnumerable<string> Crew(Location home) => AvailableCrew(Station(home)).Keys.OrderBy(n => n).ToArray();

        internal static bool TryDispatch(Location home, string crew1, string crew2,
            out string crewData, out string error)
        {
            crewData = ""; error = "";
            if (GameMain.NetworkMember?.IsClient == true || Entity.Spawner == null)
            { error = "请在战役中派遣施工队。"; return false; }
            if (pendingShipment != null && !pendingShipment.Removed && Entity.Spawner.IsInRemoveQueue(pendingShipment))
            { error = "上一批施工物资正在装船，请稍后再派遣。"; return false; }
            var station = Station(home);
            if (station == null)
            { error = "当前站点的居民与资源数据尚未准备好。"; return false; }
            var crew = AvailableCrew(station);
            if (crew1 == crew2 || crew1 == null || crew2 == null ||
                !crew.TryGetValue(crew1, out var first) || !crew.TryGetValue(crew2, out var second))
            { error = TextManager.Get("aic.relay.nocrew").Value; return false; }
            var outpost = Level.Loaded.StartOutpost;
            if (outpost == null) { error = "必须在前哨站内派遣施工队。"; return false; }
            var materials = Item.ItemList.Where(i => i.Prefab.Identifier == MaterialId && i.Condition > 0 &&
                i.Submarine == outpost && i.GetRootInventoryOwner() is not Character && !i.Removed &&
                !Entity.Spawner.IsInRemoveQueue(i)).Take(MaterialCost).ToArray();
            if (materials.Length != MaterialCost)
            { error = $"站点需要 {MaterialCost} 份建筑材料，可放在站点储物柜内。"; return false; }
            var resources = AccessTools.Property(dataType, "ResourceManager").GetValue(station);
            if (resources == null || setResource == null || syncFromItems == null || syncToItems == null || removeDweller == null)
            { error = "无法访问当前站点的资源数据，请稍后再试。"; return false; }
            syncFromItems.Invoke(resources, null);
            var food = getResource.Invoke(resources, new object[]{FoodId});
            var fuel = getResource.Invoke(resources, new object[]{FuelId});
            float Amount(object resource) => resource == null ? 0f : (float)AccessTools.Property(resource.GetType(), "Amount").GetValue(resource);
            float foodBefore = Amount(food), fuelBefore = Amount(fuel);
            if (foodBefore < FoodCost || fuelBefore < FuelCost)
            { error = $"站点储备需要 {FoodCost} 份口粮和 {FuelCost} 单位反应堆燃料。"; return false; }

            var manager = AccessTools.Field(dataType, "DwellerManager").GetValue(station);
            var residents = new[]{first, second};
            var snapshot = new XElement("garrison", residents.Select(SavePerson));
            var bank = GameMain.GameSession.Campaign.Bank;
            if (!bank.TryDeduct(ConstructionCost))
            { error = $"战役资金不足，需要 {ConstructionCost:N0} 马克。"; return false; }
            try
            {
                setResource.Invoke(resources, new object[]{FoodId, foodBefore - FoodCost, true, true});
                setResource.Invoke(resources, new object[]{FuelId, fuelBefore - FuelCost, true, true});
                syncToItems.Invoke(resources, null);
                foreach (var item in materials) { Entity.Spawner.AddItemToRemoveQueue(item); }
                pendingShipment = materials[0];
                foreach (var person in residents)
                {
                    removeDweller.Invoke(manager, new object[]{person, true, true});
                    // Character.Remove normally drops held equipment at its feet.
                    // It already travels with the resident in the saved inventory.
                    foreach (var held in person.HeldItems.Distinct().ToArray())
                    {
                        if (!Entity.Spawner.IsInRemoveQueue(held)) { Entity.Spawner.AddItemToRemoveQueue(held); }
                    }
                    Entity.Spawner.AddEntityToRemoveQueue(person);
                }
                home.BasePopulation = (int)AccessTools.Property(dwellerType, "CurrentPopulation").GetValue(manager);
                crewData = snapshot.ToString(SaveOptions.DisableFormatting);
                return true;
            }
            catch
            {
                bank.Give(ConstructionCost);
                throw;
            }
        }

        private static XElement SavePerson(Character person)
        {
            var element = new XElement("resident");
            var info = person.Info.Save(element);
            info.SetAttributeValue("hull", null);
            var inventory = new XElement("inventory");
            Character.SaveInventory(person.Inventory, inventory);
            var health = new XElement("health");
            person.CharacterHealth.Save(health);
            element.Add(inventory, health);
            return element;
        }

        private static void EnterRelay()
        {
            if (GameMain.NetworkMember?.IsClient == true || Level.Loaded == visited) { return; }
            visited = Level.Loaded;
            occupants.Clear();
            garrison = null;
            var station = visited?.BeaconStation;
            if (station == null) { return; }
            var record = RelayCampaign.Get(visited.LevelData);
            if (record?.Active != true || string.IsNullOrEmpty(record.CrewData)) { return; }
            var waypoints = WayPoint.WayPointList.Where(w => w.Submarine == station && w.CurrentHull != null).ToArray();
            if (waypoints.Length == 0) { return; }
            var positions = waypoints.Where(w => w.SpawnType == SpawnType.Human).ToArray();
            if (positions.Length == 0) { positions = waypoints; }
            garrison = record;
            foreach (var stored in XElement.Parse(record.CrewData).Elements("resident"))
            {
                Character spawned = null;
                try
                {
                    var xml = stored.Element("Character");
                    var info = new CharacterInfo(new ContentXElement(null, xml), CharacterInfo.GetHumanPrefabIds(xml));
                    var position = positions[occupants.Count % positions.Length].WorldPosition;
                    spawned = Character.Create(info, position, Guid.NewGuid().ToString(), hasAi: true, spawnInitialItems: false);
                    spawned.TeamID = CharacterTeamType.FriendlyNPC;
                    spawned.LoadTalents();
                    spawned.CharacterHealth.Load(stored.Element("health"));
                    spawned.SpawnInventoryItems(spawned.Inventory, new ContentXElement(null, stored.Element("inventory")));
                    occupants.Add((spawned, stored));
                }
                catch (Exception ex)
                {
                    if (spawned != null) { Entity.Spawner?.AddEntityToRemoveQueue(spawned); }
                    occupants.Add((null, stored));
                    DebugConsole.ThrowError("[AIC] Failed to restore a relay garrison resident.", ex);
                }
            }
        }

        internal static void CaptureGarrison()
        {
            if (GameMain.NetworkMember?.IsClient == true || visited != Level.Loaded || garrison == null) { return; }
            var xml = new XElement("garrison");
            foreach (var (person, stored) in occupants)
            {
                if (person == null) { xml.Add(new XElement(stored)); }
                else if (!person.Removed && !person.IsDead) { xml.Add(SavePerson(person)); }
            }
            RelayCampaign.UpdateCrew(garrison, xml.ToString(SaveOptions.DisableFormatting));
        }

        private static void LeaveRelay()
        {
            CaptureGarrison();
            occupants.Clear();
            garrison = null;
            visited = null;
        }
    }
}

