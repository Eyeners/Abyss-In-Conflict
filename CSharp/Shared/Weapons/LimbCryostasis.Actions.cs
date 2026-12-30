using System.Collections.Generic;
using System.Reflection.Emit;
using System.Xml.Linq;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    public sealed partial class LimbCryostasis
    {
        private static float maxHeadAimWobble = MathHelper.ToRadians(6f);
        private static float minHeadSightMultiplier = 0.60f;

        private static void ConfigureFrozenActions(XElement gradualStage)
        {
            maxHeadAimWobble = MathHelper.ToRadians(ReadConfigFloat(gradualStage, "maxheadaimwobbledegrees", 6f, 0f, 90f));
            minHeadSightMultiplier = ReadConfigFloat(gradualStage, "minheadsightmultiplier", 0.60f, 0f, 1f);
        }

        private static void PatchFrozenActions(Harmony patcher)
        {
            patcher.Patch(AccessTools.PropertyGetter(typeof(Character), nameof(Character.AllowInput)),
                postfix: new HarmonyMethod(typeof(LimbCryostasis), nameof(AfterAllowInput)));
            var incapacity = new HarmonyMethod(typeof(LimbCryostasis), nameof(UseFreezeIncapacityCheck));
            patcher.Patch(AccessTools.Method(typeof(AICharacter), nameof(Character.Update), new[] { typeof(float), typeof(Camera) }),
                transpiler: incapacity);
            patcher.Patch(AccessTools.Method(typeof(AnimController), "UpdateConstantTorque"),
                transpiler: incapacity);
            patcher.Patch(AccessTools.Method(typeof(Limb), nameof(Limb.UpdateAttack),
                    new[] { typeof(float), typeof(Vector2), typeof(IDamageable), typeof(AttackResult).MakeByRefType(),
                        typeof(float), typeof(Limb) }),
                prefix: new HarmonyMethod(typeof(LimbCryostasis), nameof(AllowLimbAttack)));
            patcher.Patch(AccessTools.Method(typeof(EnemyAIController), "IsValidAttack"),
                postfix: new HarmonyMethod(typeof(LimbCryostasis), nameof(AfterValidLimbAttack)));
            patcher.Patch(AccessTools.PropertyGetter(typeof(EnemyAIController), "Sight"),
                postfix: new HarmonyMethod(typeof(LimbCryostasis), nameof(AfterCreatureSight)));
        }

        private static bool IsBodyFullyFrozen(Character character)
        {
            if (character is not { Removed: false, IsDead: false, AnimController.Limbs: { } limbs }
                || (character.CharacterHealth?.GetAfflictionStrengthByIdentifier(Freeze, true) ?? 0f) < freezeDisableThreshold)
                return false;

            bool found = false;
            ulong checkedSlots = 0;
            foreach (var limb in limbs)
            {
                if (!IsFreezableBodyPart(limb)) continue;
                int index = limb.HealthIndex;
                if (index < 0) continue;
                found = true;
                if (index < 64)
                {
                    // Several physical bodies can share the same affliction slot.
                    ulong slot = 1UL << index;
                    if ((checkedSlots & slot) != 0) continue;
                    checkedSlots |= slot;
                }
                if (FreezeStrength(character, limb) < freezeDisableThreshold) return false;
            }
            return found;
        }

        private static bool IsFreezableBodyPart(Limb limb)
            => limb is { Removed: false, IsSevered: false, body: not null } && (!limb.Params.Hide || !limb.Params.IgnoreCollisions);

        private static void AfterAllowInput(Character __instance, ref bool __result)
        {
            if (__result && IsBodyFullyFrozen(__instance)) __result = false;
        }

        private static bool IsIncapacitatedForActions(Character character)
            => character.IsIncapacitated || IsBodyFullyFrozen(character);

        private static IEnumerable<CodeInstruction> UseFreezeIncapacityCheck(IEnumerable<CodeInstruction> instructions)
        {
            // Keep the native AI/simple-physics transition and suppress powered limb
            // torque. Other reads of IsIncapacitated (health, death) stay untouched.
            var native = AccessTools.PropertyGetter(typeof(Character), nameof(Character.IsIncapacitated));
            var check = AccessTools.Method(typeof(LimbCryostasis), nameof(IsIncapacitatedForActions));
            foreach (var instruction in instructions)
            {
                if (instruction.Calls(native))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = check;
                }
                yield return instruction;
            }
        }

        private static bool IsAttackFrozen(Limb limb)
        {
            var character = limb?.character;
            if (character is not { Removed: false, IsDead: false, AnimController: { } anim }
                || (character.CharacterHealth?.GetAfflictionStrengthByIdentifier(Freeze, true) ?? 0f) < freezeDisableThreshold)
                return false;
            if (FreezeStrength(character, limb) >= freezeDisableThreshold || IsBodyFullyFrozen(character))
                return true;

            bool prone = character.IsKnockedDownOrRagdolled || (!anim.InWater && !anim.CanWalk)
                || (anim is HumanoidAnimController && BothLegsFrozen(character));
            if (!prone || anim.Limbs == null) return false;
            foreach (var part in anim.Limbs)
            {
                if (IsFreezableBodyPart(part) && part.HealthIndex >= 0 && FreezeStrength(character, part) >= freezeDisableThreshold)
                    return true;
            }
            return false;
        }

        private static bool AllowLimbAttack(Limb __instance, ref AttackResult __3, ref bool __result)
        {
            if (!IsAttackFrozen(__instance)) return true;
            if (__instance.attack?.IsRunning == true) __instance.attack.ResetAttackTimer();
            __3 = default;
            __result = false;
            return false;
        }

        private static void AfterValidLimbAttack(Limb __0, ref bool __result)
        {
            if (__result && IsAttackFrozen(__0)) __result = false;
        }

        private static void ReleaseFrozenAttackLatch(Character character)
        {
            if (character.AIController is not EnemyAIController enemy) return;
            var attackLimb = enemy.AttackLimb;
            bool canReset = attackLimb?.attack?.IsRunning == true;
            var latch = enemy.LatchOntoAI;
            bool attached = latch?.IsAttached == true;
            if (!canReset && !attached) return;
            if (attackLimb != null ? !IsAttackFrozen(attackLimb) : !IsBodyFullyFrozen(character)) return;

            if (canReset) attackLimb.attack.ResetAttackTimer();
            if (attached) latch.DeattachFromBody(true, 0f);
        }

        private static float HeadFreezeStage(Character character)
        {
            if (character is not { Removed: false, IsDead: false, AnimController: { } anim }
                || (character.CharacterHealth?.GetAfflictionStrengthByIdentifier(Freeze, true) ?? 0f) <= freezeSlowStartStrength)
                return 0f;
            var head = anim.GetLimb(LimbType.Head);
            if (head is not { Removed: false, IsSevered: false }) return 0f;
            return FreezeStage(FreezeStrength(character, head), freezeSlowStartStrength, freezeSlowFullStrength);
        }

        private static void AfterCreatureSight(EnemyAIController __instance, ref float __result)
            => __result *= MathHelper.Lerp(1f, minHeadSightMultiplier, HeadFreezeStage(__instance.Character));
    }
}
