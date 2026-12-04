using System;
using System.Linq;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.LuaCs;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    // Extend native rescue at its treatment stage: target selection, travel, safety,
    // CPR and objective priority remain owned by the native medical objectives.
    public sealed class HealingSprayAI : IAssemblyPlugin
    {
        private Harmony harmony;
        internal sealed class Attempt { internal float Aiming; internal double RetryAt; }
        private static ConditionalWeakTable<AIObjective, Attempt> attempts = new();
        internal static bool Matches(Identifier reduction, Affliction affliction)
            => reduction == affliction.Identifier || reduction == affliction.Prefab.AfflictionType;
        internal static Item FindSpray(Character medic) => medic?.Inventory == null ? null
            : AIObjectiveRescue.FindMedicalItem(medic.Inventory,
                i => i.Prefab.Identifier == "aic_healing_spray".ToIdentifier() && !i.Removed && i.Condition > 0);
        internal static bool NeedsSpray(Character target)
        {
            if (!AfflictionPrefab.Prefabs.TryGet("aic_minor_miracle".ToIdentifier(), out var miracle)) return false;
            var targets = new ISerializableEntity[] { target };
            foreach (var affliction in target.CharacterHealth.GetAllAfflictions())
            {
                if (affliction.Prefab.IsBuff || affliction.Strength <= 0
                    || target.CharacterHealth.GetTotalAdjustedAfflictionStrength(affliction) < affliction.Prefab.TreatmentThreshold) continue;
                foreach (var effect in miracle.effects.SelectMany(e => e.StatusEffects)
                    .Concat(miracle.periodicEffects.SelectMany(e => e.StatusEffects)))
                {
                    if (!effect.HasRequiredConditions(targets)) continue;
                    if (effect.ReduceAffliction.Any(r => r.ReduceAmount > 0 && Matches(r.AfflictionIdentifier, affliction))) return true;
                }
            }
            return false;
        }
        private static bool Treat(AIObjectiveRescue __instance, float deltaTime)
        {
            var medic = __instance.character;
            var target = __instance.Target;
            if (ShieldFormation.MedicControls(medic)) return false;
            if (target == null || target != medic && !medic.CanInteractWith(target)) return true;
            return UseSpray(medic, target, deltaTime, attempts.GetValue(__instance, _ => new Attempt()));
        }
        // Returns false while this treatment owns the hands; true permits native fallback.
        internal static bool UseSpray(Character medic, Character target, float deltaTime, Attempt state, bool keepMoving = false)
        {
            bool self = target == medic;
            if (GameMain.NetworkMember?.IsClient == true || medic?.IsAIControlled != true
                || target == null || target.Removed || target.IsDead
                || medic.IsIncapacitated || medic.Stun > 0 || !medic.CanAim || !medic.AllowInput
                || ChrononFreeze.Frozen(medic) || target.Oxygen < 0
                || (!self && !HumanAIController.IsFriendly(medic, target, onlySameTeam: true))
                || !NeedsSpray(target)) return true;
            if (Timing.TotalTime < state.RetryAt) return true;
            var item = FindSpray(medic);
            var tool = item?.GetComponent<RepairTool>();
            if (tool == null || (!self && !medic.CanSeeTarget(target))) return true;
            // One second of the existing buff is enough to wait before dosing again.
            if (target.CharacterHealth.GetAfflictionStrengthByIdentifier("aic_minor_miracle".ToIdentifier()) >= 10)
            { state.Aiming = 0; return false; }
            foreach (var other in medic.HeldItems.Where(i => i != item).ToArray())
                if (!medic.Inventory.TryPutItem(other, medic, new[] { InvSlotType.Any })) return true;
            if (!medic.HeldItems.Contains(item)
                && !medic.Inventory.TryPutItem(item, medic, new[] { InvSlotType.RightHand, InvSlotType.LeftHand })) return true;
            if (item.body == null) return true;
            if (!self) medic.DeselectCharacter();
            if (!keepMoving) medic.AIController.SteeringManager.Reset();
            Vector2 aim;
            if (self)
            {
                // The ray skips its own user, but the spray's "Character" OnUse
                // effect treats the operator: point the nozzle at the deck instead.
                aim = medic.WorldPosition + new Vector2(medic.AnimController.Dir * 1.5f, 0.9f);
            }
            else
            {
                aim = target.AnimController.MainLimb.WorldPosition;
                medic.AnimController.TargetDir = aim.X >= medic.WorldPosition.X ? Direction.Right : Direction.Left;
            }
            medic.CursorPosition = aim - (medic.Submarine?.Position ?? Vector2.Zero);
            medic.SetInput(InputType.Aim, false, true);
            Vector2 delta = aim - (item.WorldPosition + tool.TransformedBarrelPos);
            float angle = item.body.Rotation + MathHelper.ToRadians(tool.BarrelRotation);
            Vector2 direction = new Vector2((float)Math.Cos(angle), (float)Math.Sin(angle)) * item.body.Dir;
            if (delta.LengthSquared() > 1 && delta.LengthSquared() < tool.Range * tool.Range
                && Vector2.Dot(Vector2.Normalize(delta), direction) > .98f)
            {
                tool.Use(deltaTime, medic); // Actual ray, native dose, consumption, sound and particles.
                state.Aiming = 0;
            }
            else if ((state.Aiming += deltaTime) > 3)
            {
                state.Aiming = 0; state.RetryAt = Timing.TotalTime + 5;
                return true; // A blocked hand/pose must not prevent ordinary treatment.
            }
            return false;
        }
        public void Initialize()
        {
            harmony = new Harmony("aic.medical.spray.ai");
            harmony.Patch(AccessTools.Method(typeof(AIObjectiveRescue), "GiveTreatment"),
                prefix: new HarmonyMethod(typeof(HealingSprayAI), nameof(Treat)));
        }
        public void PreInitPatching() { }
        public void OnLoadCompleted() { }
        public void Dispose() { harmony?.UnpatchSelf(); attempts = new(); }
    }
}
