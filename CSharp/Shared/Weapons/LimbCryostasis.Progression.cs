using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Xml.Linq;
using Barotrauma;
using HarmonyLib;

namespace AIC.Components
{
    public sealed partial class LimbCryostasis
    {
        private static readonly Identifier PoisonType = "poison".ToIdentifier();
        private static readonly Identifier ParalysisType = "paralysis".ToIdentifier();
        private static readonly Identifier HuskInfection = "huskinfection".ToIdentifier();
        private static float maxProgressionSlowdown = 1f;

        private static void ConfigureFrozenProgression(XElement gradualStage)
            => maxProgressionSlowdown = ReadConfigFloat(gradualStage, "progressionslowdown", 1f, 0f, 1f);

        private static void PatchFrozenProgression(Harmony patcher)
        {
            var updateArgs = new[] { typeof(CharacterHealth), typeof(Limb), typeof(float) };
            patcher.Patch(AccessTools.DeclaredMethod(typeof(Affliction), nameof(Affliction.Update), updateArgs),
                transpiler: new HarmonyMethod(typeof(LimbCryostasis), nameof(ScaleAfflictionProgression)));
            patcher.Patch(AccessTools.DeclaredMethod(typeof(AfflictionBleeding), nameof(Affliction.Update), updateArgs),
                transpiler: new HarmonyMethod(typeof(LimbCryostasis), nameof(ScaleBloodlossProgression)));
            patcher.Patch(AccessTools.DeclaredMethod(typeof(AfflictionHusk), "ApplyDamage", new[] { typeof(float) }),
                prefix: new HarmonyMethod(typeof(LimbCryostasis), nameof(AllowHuskTransitionDamage)));
        }

        private static bool IsHuskInfection(Affliction affliction)
            => affliction.Prefab.Identifier == HuskInfection && !affliction.Prefab.IsBuff;

        private static float AfflictionProgressionRate(Affliction affliction, CharacterHealth health)
        {
            var prefab = affliction.Prefab;
            if (prefab.IsBuff || (prefab.AfflictionType != PoisonType && prefab.AfflictionType != ParalysisType
                && prefab.Identifier != HuskInfection)) return 1f;
            return FrozenProgressionRate(health, null);
        }

        private static float FrozenProgressionRate(CharacterHealth health, Limb bleedingLimb)
        {
            if (maxProgressionSlowdown <= 0f || health?.Character is not { IsDead: false, Removed: false } character
                || health.GetAfflictionStrengthByIdentifier(Freeze, true) <= freezeSlowStartStrength) return 1f;

            float Slowdown(Limb limb) => FreezeStage(FreezeStrength(character, limb), freezeSlowStartStrength, freezeSlowFullStrength);
            if (bleedingLimb is { HealthIndex: >= 0 })
                return 1f - maxProgressionSlowdown * Slowdown(bleedingLimb);

            // Count health slots, since e.g. a human hand and forearm can share
            // the same affliction. A single frozen slot only contributes its share.
            if (character.AnimController?.Limbs is not { } limbs) return 1f;
            ulong slots = 0;
            HashSet<int> overflow = null;
            int count = 0;
            float sum = 0f;
            foreach (var limb in limbs)
            {
                if (!IsFreezableBodyPart(limb) || limb.HealthIndex < 0) continue;
                int index = limb.HealthIndex;
                if (index < 64)
                {
                    ulong slot = 1UL << index;
                    if ((slots & slot) != 0) continue;
                    slots |= slot;
                }
                else if (!(overflow ??= new HashSet<int>()).Add(index))
                {
                    continue;
                }
                count++;
                sum += Slowdown(limb);
            }
            return count == 0 ? 1f : 1f - maxProgressionSlowdown * (sum / count);
        }

        private static float ScaleBleedingTime(float deltaTime, CharacterHealth health, Limb limb)
            => deltaTime * FrozenProgressionRate(health, limb);

        private static bool AllowHuskTransitionDamage(AfflictionHusk __instance, Character ___character, ref float __0)
        {
            if (!IsHuskInfection(__instance)) return true;
            float rate = FrozenProgressionRate(___character?.CharacterHealth, null);
            __0 *= rate;
            return rate > 0f;
        }

        private static void ApplyStageStatusEffect(Affliction affliction, ActionType type, StatusEffect effect,
            float deltaTime, CharacterHealth health, Limb limb, float rate)
        {
            // Keep cures and negative doses running, including poisons' native
            // reduction of husk infection. Continuous harm and interval clocks
            // use the scaled time. Skip at zero for instantaneous effects too.
            if (rate < 1f && effect.ReduceAffliction.Count == 0
                && effect.Afflictions.Exists(static applied => applied.Strength > 0f))
            {
                if (rate <= 0f) return;
                deltaTime *= rate;
            }
            affliction.ApplyStatusEffect(type, effect, deltaTime, health, limb);
        }

        private static float PeriodicDueThreshold(float rate)
            => rate > 0f ? 0f : float.NegativeInfinity;

        private static int FindProgressionSite(List<CodeInstruction> code, Func<int, bool> matches)
        {
            int found = -1;
            for (int i = 0; i < code.Count; i++)
            {
                if (!matches(i)) continue;
                if (found >= 0) return -1;
                found = i;
            }
            return found;
        }

        private static IEnumerable<CodeInstruction> ScaleAfflictionProgression(IEnumerable<CodeInstruction> instructions, ILGenerator il)
        {
            var code = instructions.ToList();
            var apply = AccessTools.Method(typeof(Affliction), nameof(Affliction.ApplyStatusEffect));
            int growth = FindProgressionSite(code, i => i >= 1 && i + 2 < code.Count
                && code[i].opcode == OpCodes.Ldarg_3 && code[i + 1].opcode == OpCodes.Mul
                && code[i - 1].operand is MethodInfo method && method.Name == "get_StrengthChange"
                && code[i + 2].opcode == OpCodes.Ldc_R4 && Equals(code[i + 2].operand, 1f));
            int periodic = FindProgressionSite(code, i => i + 8 < code.Count
                && code[i].opcode == OpCodes.Ldarg_3 && code[i + 1].opcode == OpCodes.Sub
                && code[i + 4].operand is FieldInfo field && field.Name == "PeriodicEffectTimers"
                && code[i + 7].opcode == OpCodes.Ldc_R4 && Equals(code[i + 7].operand, 0f)
                && (code[i + 8].opcode == OpCodes.Bgt_Un || code[i + 8].opcode == OpCodes.Bgt_Un_S));
            int stage = FindProgressionSite(code, i => i >= 3 && code[i].Calls(apply)
                && code[i - 3].opcode == OpCodes.Ldarg_3 && code[i - 2].opcode == OpCodes.Ldarg_1
                && code[i - 1].opcode == OpCodes.Ldarg_2);
            if (growth < 0 || periodic < 0 || stage < 0)
            {
                DebugConsole.ThrowError("[AIC] Could not match the native affliction progression in Affliction.Update.");
                return code;
            }

            // Compute once per update. Do not slow natural recovery, medicine,
            // or the visual effects associated with the current strength.
            var rate = il.DeclareLocal(typeof(float));
            var result = new List<CodeInstruction>(code.Count + 12)
            {
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldarg_1),
                CodeInstruction.Call(typeof(LimbCryostasis), nameof(AfflictionProgressionRate)),
                CodeInstruction.StoreLocal(rate.LocalIndex)
            };
            for (int i = 0; i < code.Count; i++)
            {
                var instruction = code[i];
                if (i == periodic + 7 || i == stage)
                {
                    result.Add(CodeInstruction.LoadLocal(rate.LocalIndex).MoveLabelsFrom(instruction).MoveBlocksFrom(instruction));
                    result.Add(CodeInstruction.Call(typeof(LimbCryostasis),
                        i == stage ? nameof(ApplyStageStatusEffect) : nameof(PeriodicDueThreshold)));
                    continue;
                }
                result.Add(instruction);
                if (i == growth || i == periodic)
                {
                    result.Add(CodeInstruction.LoadLocal(rate.LocalIndex));
                    result.Add(new CodeInstruction(OpCodes.Mul));
                }
            }
            return result;
        }

        private static IEnumerable<CodeInstruction> ScaleBloodlossProgression(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var bloodloss = AccessTools.PropertySetter(typeof(CharacterHealth), nameof(CharacterHealth.BloodlossAmount));
            int site = FindProgressionSite(code, i => i + 3 < code.Count
                && code[i].opcode == OpCodes.Ldarg_3 && code[i + 1].opcode == OpCodes.Mul
                && code[i + 2].opcode == OpCodes.Add && code[i + 3].Calls(bloodloss));
            if (site < 0)
            {
                DebugConsole.ThrowError("[AIC] Could not match bloodloss generation in AfflictionBleeding.Update.");
                return code;
            }
            // Leave the base.Update time intact so the wound still heals.
            code.InsertRange(site + 1, new[]
            {
                new CodeInstruction(OpCodes.Ldarg_1),
                new CodeInstruction(OpCodes.Ldarg_2),
                CodeInstruction.Call(typeof(LimbCryostasis), nameof(ScaleBleedingTime))
            });
            return code;
        }
    }
}
