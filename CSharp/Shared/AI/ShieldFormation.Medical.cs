using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    internal static partial class ShieldFormation
    {
        private sealed class MedicalState
        {
            internal Character Target;
            internal double NextScan;
            internal readonly HealingSprayAI.Attempt Attempt = new();
        }
        private static ConditionalWeakTable<Character, MedicalState> medicalStates = new();
        private static bool HasSpray(Character c) => HealingSprayAI.FindSpray(c) != null;
        private static void AssignMedicalSupport(Group g)
        {
            // One designated support bot; carrying a spray must not turn every gunner into a medic.
            var medic = g.Shooters.FirstOrDefault(c => members[c].Medic && HasSpray(c))
                ?? g.Shooters.FirstOrDefault(HasSpray);
            foreach (var c in g.Shooters) members[c].Medic = c == medic;
            OrderSupport(g.Shooters, c => members[c].Medic, TacticalCoverAI.Ranged);
        }
        // Stable order: front shooters, medics, one rear shooter. With no shooter,
        // preserve the medics' existing order rather than pretending there is a rear guard.
        internal static void OrderSupport<T>(List<T> squad, Func<T, bool> medic, Func<T, bool> shooter)
        {
            var support = squad.Where(medic).ToArray();
            if (support.Length == 0) return;
            squad.RemoveAll(x => support.Contains(x));
            int rear = squad.FindLastIndex(x => shooter(x));
            if (rear >= 0)
            {
                var guard = squad[rear]; squad.RemoveAt(rear);
                squad.AddRange(support); squad.Add(guard);
            }
            else squad.AddRange(support);
        }
        internal static float MedicalSlotOffset(int slot, int medicalMask, bool deployed)
        {
            float offset = 0;
            for (int i = 0; i <= slot; i++)
            {
                float gap = deployed ? (i == 0 ? 12 : i == 1 ? 16 : i == 2 ? 42 : 35) : 35;
                // Leave room for the actual spray muzzle; tightly overlapped gunner slots
                // can put its barrel beyond the patient before the spray even starts.
                if ((medicalMask & (1 << i)) != 0 || i > 0 && (medicalMask & (1 << (i - 1))) != 0)
                    gap = Math.Max(gap, 70);
                offset += gap;
            }
            return offset;
        }
        private static int MedicalMask(Group g)
        {
            int mask = 0;
            for (int i = 0; i < g.Shooters.Count; i++) if (members[g.Shooters[i]].Medic) mask |= 1 << i;
            return mask;
        }
        internal static bool MedicControls(Character c) => ReflectionShield.GripAuthority && Usable(c)
            && (playerEscorts.TryGetValue(c, out var e) && e.Medic && PlayerControls(c)
                || PatrolMedic(c)
                || members.TryGetValue(c, out var m) && m.Medic && Valid(m.Group));
        private static bool PatrolMedic(Character c) => c != null && patrolMembers.TryGetValue(c, out var p)
            && PatrolValid(p) && p.Followers.FirstOrDefault(HasSpray) == c;
        private static bool MedicalReady(Character c) => MedicControls(c) && !MovementImpaired(c)
            && (PatrolMedic(c) || (playerEscorts.TryGetValue(c, out var e) ? e.Ready
                : members.TryGetValue(c, out var m) && m.Arrived && m.Group.Holding));
        private static bool MedicalTarget(Character medic, Character target)
        {
            var tool = HealingSprayAI.FindSpray(medic)?.GetComponent<RepairTool>();
            return tool != null && target != null && target != medic && !target.Removed && !target.IsDead
                && target.Submarine == medic.Submarine && Friendly(medic, target) && target.Oxygen >= 0
                && Vector2.DistanceSquared(medic.WorldPosition, target.WorldPosition) < tool.Range * tool.Range
                && target.CharacterHealth.GetAfflictionStrengthByIdentifier("aic_minor_miracle".ToIdentifier()) < 10
                && HealingSprayAI.NeedsSpray(target) && medic.CanSeeTarget(target);
        }
        private static void StepMedical(Character medic, Character leader, IEnumerable<Character> squad, float dt)
        {
            if (!MedicalReady(medic)) return;
            medic.ClearInput(InputType.Shoot);
            var state = medicalStates.GetValue(medic, _ => new MedicalState());
            if (Timing.TotalTime >= state.NextScan)
            {
                state.NextScan = Timing.TotalTime + .35;
                var next = squad.Prepend(leader).Where(c => MedicalTarget(medic, c))
                    .OrderBy(c => c.CharacterHealth.Vitality / Math.Max(1, c.CharacterHealth.MaxVitality))
                    .ThenBy(c => c.ID).FirstOrDefault();
                if (next != state.Target) state.Attempt.Aiming = 0;
                state.Target = next;
            }
            if (state.Target == null || state.Target.Removed || state.Target.IsDead) return;
            if (HealingSprayAI.UseSpray(medic, state.Target, dt, state.Attempt, keepMoving: PatrolMedic(medic))) state.Target = null;
        }
        private static bool MedicalAim(Character c)
        {
            if (!MedicalReady(c) || !medicalStates.TryGetValue(c, out var state)
                || state.Target == null || state.Target.Removed || state.Target.IsDead) return false;
            c.CursorPosition = state.Target.AnimController.MainLimb.WorldPosition - (c.Submarine?.Position ?? Vector2.Zero);
            c.AnimController.TargetDir = c.CursorPosition.X >= c.Position.X ? Direction.Right : Direction.Left;
            c.SetInput(InputType.Aim, false, true);
            return true;
        }
        private static bool FormationRescue(AIObjectiveRescue __instance) => !MedicControls(__instance.character);
        private static void MedicalHold(AnimController __instance, Item item, bool aim, ref Vector2? targetPos)
        {
            if (aim && item?.GetComponent<RepairTool>() != null && MedicalAim(__instance.Character))
                targetPos = ConvertUnits.ToSimUnits(__instance.Character.CursorPosition);
        }
        private static void PatchMedical(Harmony h)
        {
            h.Patch(AccessTools.Method(typeof(AIObjectiveRescue), "Act"),
                prefix: new HarmonyMethod(typeof(ShieldFormation), nameof(FormationRescue)));
            h.Patch(AccessTools.Method(typeof(AnimController), "DoHoldItem"),
                prefix: new HarmonyMethod(typeof(ShieldFormation), nameof(MedicalHold)) { priority = Priority.Last });
        }
    }
}
