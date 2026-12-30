using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Barotrauma;
using Barotrauma.Items.Components;
using HarmonyLib;

namespace AIC.Components
{
    internal static class StockkeeperStation
    {
        internal const string WorkstationId = "aicstockkeeperworkstation";
        internal static readonly Identifier JobId = "aicstockkeeper".ToIdentifier();

        internal static void Install(Harmony harmony) =>
            harmony.Patch(AccessTools.Method(typeof(ConversationAction), "TryStartConversation", new[] { typeof(Character), typeof(Character) }),
                prefix: new HarmonyMethod(typeof(StockkeeperStation), nameof(OpenFromTalk)));

        private static bool OpenFromTalk(ConversationAction __instance, Character __0, Character __1)
        {
            if (__instance.ParentEvent?.Prefab.Identifier != "aicstockkeeperconversation") return true;
            if (GameMain.NetworkMember?.IsClient != true && __0 != null && __1 != null &&
                FindStaffed(__0.CurrentHull?.Submarine, __0) != null)
                FleetWarehouse.Request(__1, __0);
            return false;
        }

        internal static Item FindStaffed(Submarine station, Character speaker = null) =>
            OutpostWorkforce.FindStaffed(station, WorkstationId, speaker);

        internal static bool IsResident(Submarine station, Character actor) =>
            actor?.Info != null && OutpostWorkforce.Residents(OutpostWorkforce.LoadedOutpost(station))
                .Any(r => OutpostWorkforce.ResidentInfo(r) == actor.Info);

        internal static bool HasAvailableAssignee(object outpostData, int workstationId) =>
            workstationId > 0 && OutpostWorkforce.Residents(outpostData)
                .Any(r => OutpostWorkforce.AvailableAssignment(r) == workstationId);
    }

    internal static class OutpostWorkforce
    {
        private static readonly Type Data = AccessTools.TypeByName("HomeAndHarbor.PersistentOutpostData");
        private static readonly Type Dweller = AccessTools.TypeByName("HomeAndHarbor.OutpostDwellerInfo");
        private static readonly MethodInfo GetData = AccessTools.Method(Data, "GetPersistentOutpostData");
        private static readonly PropertyInfo PlayerOwned = AccessTools.Property(Data, "IsPlayerOwned");
        private static readonly FieldInfo Manager = AccessTools.Field(Data, "DwellerManager");
        private static readonly PropertyInfo Population = AccessTools.Property(AccessTools.TypeByName("HomeAndHarbor.OutpostDwellerManager"), "DwellerInfos");
        private static readonly FieldInfo Info = AccessTools.Field(Dweller, "CharacterInfo");
        private static readonly PropertyInfo Unavailable = AccessTools.Property(Dweller, "IsUnavailableForWork");
        private static readonly PropertyInfo Assignment = AccessTools.Property(Dweller, "AssignedWorkstationId");
        private static readonly MethodInfo FindWorkstation = AccessTools.Method(AccessTools.TypeByName("HomeAndHarbor.WorkstationComponent"), "FindWorkstationWithID");

        internal static object LoadedOutpost(Submarine station) =>
            station != null && Level.IsLoadedOutpost && Level.Loaded.StartOutpost == station && Level.Loaded.StartLocation is { } port
                ? GetData.Invoke(null, new object[] { port }) : null;

        internal static IEnumerable<object> Residents(object data) =>
            data != null && (bool)PlayerOwned.GetValue(data) && Manager.GetValue(data) is { } manager
                ? ((IEnumerable)Population.GetValue(manager)).Cast<object>() : Enumerable.Empty<object>();

        internal static CharacterInfo ResidentInfo(object resident) => (CharacterInfo)Info.GetValue(resident);
        internal static int AvailableAssignment(object resident) =>
            (bool)Unavailable.GetValue(resident) ? 0 : (int)Assignment.GetValue(resident);

        internal static Item FindStaffed(Submarine station, string prefab, Character speaker)
        {
            foreach (var resident in Residents(LoadedOutpost(station)))
            {
                if (speaker != null && (speaker.Info == null || ResidentInfo(resident) != speaker.Info)) continue;
                int id = AvailableAssignment(resident);
                if (id == 0) continue;
                var desk = (FindWorkstation.Invoke(null, new object[] { id }) as ItemComponent)?.Item;
                if (desk?.Prefab.Identifier == prefab && !desk.Removed && desk.Submarine == station)
                    return desk;
            }
            return null;
        }
    }
}
