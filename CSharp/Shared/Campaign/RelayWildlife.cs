using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Barotrauma;
using HarmonyLib;

namespace AIC.Components
{
    internal static class RelayWildlife
    {
        private static readonly Identifier RawFish = "rawfish".ToIdentifier();
        private static readonly Identifier FishingLog = "economylog.foodproducedbyfishing".ToIdentifier();
        private static FieldInfo resourceLocation;

        internal static void Install(Harmony harmony)
        {
            var manager = AccessTools.TypeByName("HomeAndHarbor.ResourceManager");
            resourceLocation = AccessTools.Field(manager, "Location");
            var passive = AccessTools.TypeByName("HomeAndHarbor.PassiveGenerationParams");
            var product = AccessTools.TypeByName("HomeAndHarbor.ResourceGenerator+ProducedResource");
            var check = AccessTools.TypeByName("HomeAndHarbor.CheckResourceAction");
            HarmonyMethod Hook(string name) => new HarmonyMethod(typeof(RelayWildlife), name);
            harmony.Patch(AccessTools.Method(typeof(GameSession), nameof(GameSession.StartRound), new[] { typeof(LevelData), typeof(bool) }),
                postfix: Hook(nameof(AtRoundStart)));
            harmony.Patch(AccessTools.Method(typeof(MonsterEvent), "InitEventSpecific"), prefix: Hook(nameof(AllowEncounter)));
            harmony.Patch(AccessTools.Method(passive, "CalculateGeneration"), postfix: Hook(nameof(AfterFishing)));
            harmony.Patch(AccessTools.Method(product, "GetScaledAmount"), transpiler: Hook(nameof(AddCatchBonus)));
            harmony.Patch(AccessTools.Method(check, "DetermineSuccess"), transpiler: Hook(nameof(AdjustAttackRoll)));
        }

        private static void AtRoundStart(GameSession __instance, LevelData __0)
        {
            if (GameMain.NetworkMember?.IsClient == true || __instance.EventManager == null ||
                RelayCampaign.Get(__0) is not { Active: true, Upgrade: RelayUpgrade.Fishery }) return;
            var events = __instance.EventManager;
            if (events.TryTriggerEvent("aic_relay_fish_school".ToIdentifier(), Identifier.Empty) &&
                Rand.Value(Rand.RandSync.Unsynced) < .20f)
                events.TryTriggerEvent("aic_relay_fish_predator".ToIdentifier(), Identifier.Empty);
        }

        private static bool AllowEncounter(MonsterEvent __instance, EventSet __0)
        {
            const Level.PositionType paths = Level.PositionType.MainPath | Level.PositionType.SidePath;
            if (__0 == null || (__instance.SpawnPosType & paths) == 0 || (__instance.SpawnPosType & ~paths) != 0 ||
                GameMain.NetworkMember?.IsClient == true ||
                RelayCampaign.Get(Level.Loaded?.LevelData) is not { Active: true, Upgrade: RelayUpgrade.Armed } ||
                Rand.Value(Rand.RandSync.Unsynced) >= .25f) return true;
            __instance.Finish();
            return false;
        }

        private static bool HasFishingRelay(object manager)
        {
            if (manager == null || RelayCampaign.Map is not Map map || resourceLocation.GetValue(manager) is not Location port) return false;
            foreach (var connection in port.Connections)
            {
                var relay = RelayCampaign.Find(connection);
                if (relay?.Active == true && relay.ActiveFromStep <= map.WorldStepCount &&
                    relay.UpgradeAtStep(map.WorldStepCount) == RelayUpgrade.Fishery) return true;
            }
            return false;
        }

        // The passive formula returns the new stock, while a workstation returns its catch for this shift.
        private static void AfterFishing(float __0, Identifier ___LogTextTag, object ___manager, ref float __result)
        {
            if (___LogTextTag == FishingLog && __result > __0 && HasFishingRelay(___manager))
                __result += (__result - __0) * .5f;
        }

        private static IEnumerable<CodeInstruction> AddCatchBonus(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var id = AccessTools.PropertyGetter(original.DeclaringType, "Identifier");
            var adjust = AccessTools.Method(typeof(RelayWildlife), nameof(AdjustCatch));
            foreach (var code in instructions)
            {
                if (code.opcode == OpCodes.Ret)
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(code);
                    yield return new CodeInstruction(OpCodes.Call, id);
                    yield return new CodeInstruction(OpCodes.Ldarg_2);
                    yield return new CodeInstruction(OpCodes.Call, adjust);
                }
                yield return code;
            }
        }

        private static float AdjustCatch(float amount, Identifier product, object manager)
            => product == RawFish && amount > 0 && HasFishingRelay(manager) ? amount * 1.5f : amount;

        // The DLC rolls Rand.Value against security / threshold. Adjust only the denominator
        // of that roll, leaving the underlying station security and every resource balance intact.
        private static IEnumerable<CodeInstruction> AdjustAttackRoll(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var adjust = AccessTools.Method(typeof(RelayWildlife), nameof(AttackThreshold));
            var resource = AccessTools.PropertyGetter(original.DeclaringType, "Resource");
            foreach (var code in instructions)
            {
                if (code.opcode == OpCodes.Div)
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(code);
                    yield return new CodeInstruction(OpCodes.Dup);
                    yield return new CodeInstruction(OpCodes.Call, resource);
                    yield return new CodeInstruction(OpCodes.Call, adjust);
                }
                yield return code;
            }
        }

        private static float AttackThreshold(float threshold, EventAction action, Identifier resource)
        {
            if (resource != "security".ToIdentifier() || action.ParentMission is not SubmarineEncounterMission mission ||
                mission.Locations is not { Length: >= 2 } ends || ends[0] == null || ends[1] == null ||
                RelayCampaign.Map is not Map map) return threshold;
            if (!mission.Prefab.Tags.Contains("coalitionraid".ToIdentifier()) && !mission.Prefab.Tags.Contains("separatistsraid".ToIdentifier()) &&
                !mission.Prefab.Tags.Contains("coalitionassaultnpcoutpost".ToIdentifier()) &&
                !mission.Prefab.Tags.Contains("separatistsassaultnpcoutpost".ToIdentifier())) return threshold;
            var relay = RelayCampaign.Find(ends[0].GetConnection(ends[1]));
            return relay?.Active == true && relay.ActiveFromStep <= map.WorldStepCount &&
                relay.UpgradeAtStep(map.WorldStepCount) == RelayUpgrade.Armed ? Math.Max(1f, threshold - 20f) : threshold;
        }
    }
}

