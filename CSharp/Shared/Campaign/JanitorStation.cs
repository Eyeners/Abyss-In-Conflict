using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    internal static class JanitorStation
    {
        internal const string WorkstationId = "aicjanitorworkstation";
        private static readonly Identifier JobId = "aicjanitor".ToIdentifier();
        private static readonly FieldInfo HullDecals = AccessTools.Field(typeof(Hull), "decals");
#if SERVER
        private static readonly NetEntityEvent.IData DecalUpdate =
            (NetEntityEvent.IData)Activator.CreateInstance(AccessTools.Inner(typeof(Hull), "DecalEventData"));
#endif

        internal static void Install(Harmony harmony)
        {
            Type WorkType(string name) => AccessTools.TypeByName("HomeAndHarbor." + name);
            HarmonyMethod Hook(string method) => new HarmonyMethod(typeof(JanitorStation), method);
            // This is the DLC's once-per-visit catch-up, after station entities have been restored.
            harmony.Patch(AccessTools.Method(WorkType("OutpostBuilder"), "InfestVents"),
                prefix: Hook(nameof(OnReturn)));
            harmony.Patch(AccessTools.PropertyGetter(WorkType("InfestableVentComponent"), "CanBeInfested"),
                postfix: Hook(nameof(CheckVent)));
            // Both native nest spawns and the scurrywag's breeding effect use this world-position overload.
            harmony.Patch(AccessTools.Method(typeof(EntitySpawner), nameof(EntitySpawner.AddCharacterToSpawnQueue),
                new[] { typeof(Identifier), typeof(Vector2), typeof(Action<Character>) }), prefix: Hook(nameof(CheckSpawn)));
            JanitorBags.Install(harmony);
#if CLIENT
            harmony.Patch(AccessTools.Method(WorkType("OutpostDwellerManagementUI"), "CreateWorkstationSkillColumn"),
                prefix: Hook(nameof(DrawAssignmentIcon)));
            harmony.Patch(AccessTools.Method(WorkType("OutpostDwellerManagementUI"), "UpdateCharacterNameAndJobBlocks"),
                postfix: Hook(nameof(DrawResidentIcon)));
#endif
        }

        // The saved assignments are already available when the DLC rolls for infestation,
        // even if the live NPC has not yet started its workstation AI objective.
        internal static bool IsStaffed(Submarine station, Character speaker = null) =>
            OutpostWorkforce.FindStaffed(station, WorkstationId, speaker) != null;

        private static void OnReturn(Submarine __0, int __1)
        {
            if (__1 > 0) CleanShift(__0);
        }

        internal static void CleanShift(Submarine station)
        {
            if (GameMain.NetworkMember?.IsClient == true || !IsStaffed(station)) return;
            JanitorBags.CollectBodies(station);
            foreach (var hull in station.GetHulls(alsoFromConnectedSubs: false))
            {
                if (hull.DecalCount == 0) continue;
                var decals = (List<Decal>)HullDecals.GetValue(hull);
                if (decals.RemoveAll(d => d.Prefab.Identifier.Value is "blood" or "blackblood" or "vomitsplatter") == 0) continue;
#if SERVER
                GameMain.NetworkMember?.CreateEntityEvent(hull, DecalUpdate);
#endif
            }
        }

        private static void CheckVent(ItemComponent __instance, ref bool __result)
        {
            if (__result && GameMain.NetworkMember?.IsClient != true && IsStaffed(__instance.Item.CurrentHull?.Submarine))
                __result = false;
        }

        private static bool CheckSpawn(Identifier __0, Vector2 __1) =>
            __0 != "scurrywag" || !IsStaffed(Hull.FindHull(__1)?.Submarine);

#if CLIENT
        private static bool DrawAssignmentIcon(ItemComponent __0, GUILayoutGroup __1, float __2)
        {
            var id = __0.Item.Prefab.Identifier;
            if (id != WorkstationId && id != StockkeeperStation.WorkstationId) return true;
            if (!JobPrefab.Prefabs.TryGet(id == WorkstationId ? JobId : StockkeeperStation.JobId, out var job)) return true;
            var column = new GUIFrame(new RectTransform(new Vector2(__2, 0.6f), __1.RectTransform), null);
            new GUIImage(new RectTransform(Vector2.One, column.RectTransform, Anchor.Center, scaleBasis: ScaleBasis.Smallest),
                job.IconSmall, scaleToFit: true) { ToolTip = job.Name };
            return false;
        }

        private static void DrawResidentIcon(Character __0, GUITextBlock __2)
        {
            const string iconTag = "aic.workstation.roleicon";
            var icon = __2.GetChildByUserData(iconTag) as GUIImage;
            var job = __0.Info?.Job?.Prefab;
            if (job?.Identifier != JobId && job?.Identifier != StockkeeperStation.JobId)
            {
                if (icon != null)
                {
                    __2.Padding -= new Vector4(icon.Rect.Width + GUI.IntScale(3), 0f, 0f, 0f);
                    icon.RectTransform.Parent = null;
                }
                return;
            }
            if (icon == null)
            {
                int size = Math.Max(1, Math.Min(__2.Rect.Height, GUI.IntScale(20)));
                icon = new GUIImage(new RectTransform(new Point(size), __2.RectTransform, Anchor.CenterLeft),
                    job.IconSmall, scaleToFit: true) { UserData = iconTag, CanBeFocused = false };
                __2.Padding += new Vector4(size + GUI.IntScale(3), 0f, 0f, 0f);
            }
            else icon.Sprite = job.IconSmall;
        }
#endif
    }
}
