using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using Barotrauma;
using Barotrauma.Items.Components;
using HarmonyLib;

namespace AIC.Components
{
    public sealed class VelesProsthetic : ItemComponent
    {
        internal static readonly Identifier Stabilizer = "aic_veles_ballistic_arm".ToIdentifier();
        internal static readonly Identifier Stabilization = "aic_veles_ballistic_stabilization".ToIdentifier();
        private static readonly (InvSlotType Slot, LimbType Hand)[] ArmSlots =
        {
            (InvSlotType.LeftHandProsthetic, LimbType.LeftHand),
            (InvSlotType.RightHandProsthetic, LimbType.RightHand)
        };
        internal static bool HasWorkingStabilizer(Character character, Item requiredArm = null,
            bool requireTargeting = false, Item heldWeapon = null)
        {
            foreach (var side in ArmSlots)
            {
                var handSlot = side.Hand == LimbType.LeftHand ? InvSlotType.LeftHand : InvSlotType.RightHand;
                if (heldWeapon != null && character.Inventory?.GetItemInLimbSlot(handSlot) != heldWeapon)
                    continue;
                var arm = character.Inventory?.GetItemInLimbSlot(side.Slot);
                if (arm != null && (requiredArm == null || arm == requiredArm) && !arm.Removed
                    && arm.Condition > 0 && arm.Prefab.Identifier == Stabilizer
                    && (!requireTargeting || arm.GetComponent<SmartTargeting>()?.TargetingEnabled == true)
                    && character.AnimController.GetLimb(side.Hand) is { Disabled: false, IsSevered: false })
                    return true;
            }
            return false;
        }
        public VelesProsthetic(Item item, ContentXElement element) : base(item, element) { IsActive = true; }
        internal static bool Covers(Character c, Limb limb)
        {
            if (c?.Inventory == null || limb == null) return false;
            foreach (var slot in new[] { InvSlotType.LeftHandProsthetic, InvSlotType.RightHandProsthetic,
                InvSlotType.LeftLegProsthetic, InvSlotType.RightLegProsthetic })
            {
                var item = c.Inventory.GetItemInLimbSlot(slot);
                if (item?.GetComponent<VelesProsthetic>() == null) continue;
                if (item.GetComponents<Wearable>().Any(w => w.ProstheticForLimbs.Any(l => l.HealthIndex == limb.HealthIndex))) return true;
            }
            return false;
        }
        internal static bool Biological(Affliction a) => a.Identifier == "bleeding".ToIdentifier()
            || a.Identifier == "infection".ToIdentifier()
            || a.Identifier == "infectedwound".ToIdentifier()
            || a.Identifier == "alieninfection".ToIdentifier()
            || a.Prefab.AfflictionType == "alieninfection".ToIdentifier();
        private float timer;
        public override void Update(float deltaTime, Camera cam)
        {
            if (GameMain.NetworkMember?.IsClient == true || (timer -= deltaTime) > 0) return;
            timer = 0.25f;
            if (Item.ParentInventory?.Owner is not Character c) return;
            if (Item.Prefab.Identifier == Stabilizer && Item.Condition > 0
                && AfflictionPrefab.Prefabs.TryGet(Stabilization, out var stabilization))
            {
                if (HasWorkingStabilizer(c, Item))
                    c.CharacterHealth.ApplyAffliction(null, stabilization.Instantiate(1f), allowStacking: false);
            }
            foreach (var a in c.CharacterHealth.GetAllAfflictions().ToArray())
                if (Biological(a) && Covers(c, c.CharacterHealth.GetAfflictionLimb(a)))
                    a.Strength = 0;
        }
    }
    public sealed class VelesProstheticEffects : IAssemblyPlugin
    {
        private Harmony harmony;
        private static readonly Identifier Offline = "aic_prosthetic_emp_offline".ToIdentifier();
        public void Initialize()
        {
            harmony = new Harmony("aic.veles.prosthetic.effects");
            harmony.Patch(AccessTools.Method(typeof(CharacterHealth), "ApplyAffliction"),
                prefix: new HarmonyMethod(typeof(VelesProstheticEffects), nameof(Apply)));
            harmony.Patch(AccessTools.Method(typeof(CharacterHealth), "GetVitalityDecreaseWithVitalityMultipliers",
                new[] { typeof(Affliction), typeof(float) }),
                postfix: new HarmonyMethod(typeof(VelesProstheticEffects), nameof(Vitality)));
            harmony.Patch(AccessTools.PropertyGetter(typeof(Limb), "Disabled"),
                postfix: new HarmonyMethod(typeof(VelesProstheticEffects), nameof(Disabled)));
            harmony.Patch(AccessTools.Method(typeof(Ragdoll), "HasFunctionalLimb"),
                postfix: new HarmonyMethod(typeof(VelesProstheticEffects), nameof(Functional)));
            harmony.Patch(AccessTools.Method(typeof(Character), "Update", new[] { typeof(float), typeof(Camera) }),
                prefix: new HarmonyMethod(typeof(VelesProstheticEffects), nameof(ReleaseHands)));
            harmony.Patch(AccessTools.Method(typeof(AnimController), "GetAimWobble"),
                transpiler: new HarmonyMethod(typeof(VelesProstheticEffects), nameof(PatchAimWobble)));
        }
        private static IEnumerable<CodeInstruction> PatchAimWobble(IEnumerable<CodeInstruction> instructions)
        {
            var damage = AccessTools.Method(typeof(CharacterHealth), nameof(CharacterHealth.GetLimbDamage));
            var stableDamage = AccessTools.Method(typeof(VelesProstheticEffects), nameof(AimInjury));
            foreach (var instruction in instructions)
            {
                if (instruction.Calls(damage))
                {
                    var loadHeldItem = new CodeInstruction(OpCodes.Ldarg_3);
                    loadHeldItem.labels.AddRange(instruction.labels);
                    loadHeldItem.blocks.AddRange(instruction.blocks);
                    instruction.labels.Clear();
                    instruction.blocks.Clear();
                    yield return loadHeldItem;
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = stableDamage;
                }
                yield return instruction;
            }
        }

        private static float AimInjury(CharacterHealth health, Limb hand, Identifier afflictionType, Item heldItem)
        {
            if (heldItem?.GetComponent<RangedWeapon>() != null
                && VelesProsthetic.HasWorkingStabilizer(health.Character, heldWeapon: heldItem))
                return 0f;
            return health.GetLimbDamage(hand, afflictionType);
        }
        private static bool Apply(CharacterHealth __instance, Limb targetLimb, Affliction affliction)
        {
            if (affliction == null) return true;
            var c = __instance.Character;
            if (VelesProsthetic.Biological(affliction) && VelesProsthetic.Covers(c, targetLimb)) return false;
            if (GameMain.NetworkMember?.IsClient == true || affliction.Strength <= 0
                || affliction.Identifier != "emp".ToIdentifier()) return true;
            if (!AfflictionPrefab.Prefabs.TryGet(Offline, out var prefab)) return true;
            foreach (var limb in c.AnimController.Limbs.GroupBy(l => l.HealthIndex).Select(g => g.First()))
            {
                if (targetLimb != null && limb.HealthIndex != targetLimb.HealthIndex || !VelesProsthetic.Covers(c, limb)) continue;
                float seconds = Math.Clamp(affliction.Strength * 0.1f, 0.1f, 30f);
                __instance.ApplyAffliction(limb, prefab.Instantiate(seconds), allowStacking: false);
            }
            return true;
        }
        private static void Vitality(CharacterHealth __instance, Affliction affliction, ref float __result)
        {
            if (__result > 0 && VelesProsthetic.Covers(__instance.Character, __instance.GetAfflictionLimb(affliction))) __result *= 0.5f;
        }
        private static void Disabled(Limb __instance, ref bool __result)
        {
            if (!__result && VelesProsthetic.Covers(__instance.character, __instance)
                && __instance.character.CharacterHealth.GetAffliction(Offline, __instance)?.Strength > 0) __result = true;
        }
        private static bool IsOffline(Limb limb) => limb != null
            && VelesProsthetic.Covers(limb.character, limb)
            && limb.character.CharacterHealth.GetAffliction(Offline, limb)?.Strength > 0;
        private static void Functional(Ragdoll __instance, LimbType __0, ref bool __result)
        {
            if (__result && IsOffline(__instance.GetLimb(__0))) __result = false;
        }
        private static void ReleaseHands(Character __instance)
        {
            if (GameMain.NetworkMember?.IsClient == true || __instance.Inventory == null) return;
            foreach (var pair in new[] { (LimbType.LeftHand, InvSlotType.LeftHand),
                (LimbType.RightHand, InvSlotType.RightHand) })
                if (IsOffline(__instance.AnimController.GetLimb(pair.Item1)))
                    __instance.Inventory.GetItemInLimbSlot(pair.Item2)?.Drop(__instance);
        }
        public void PreInitPatching() { }
        public void OnLoadCompleted() { }
        public void Dispose() => harmony?.UnpatchSelf();
    }
}
