using System;
using System.Collections.Generic;
using System.Xml.Linq;
using Barotrauma;
using FarseerPhysics.Dynamics;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    public sealed partial class LimbCryostasis
    {
        private static float fallDamageMultiplier = 1.75f;
        private static float fallFractureProbabilityScale = 0.5f;

        private static void ConfigureFrozenLanding(XElement lockedStage)
        {
            fallDamageMultiplier = ReadConfigFloat(lockedStage, "falldamagemultiplier", 1.75f, 1f, 10f);
            fallFractureProbabilityScale = ReadConfigFloat(lockedStage, "fallfractureprobabilityscale", 0.5f, 0f, 1f);
        }

        private static void PatchFrozenLanding(Harmony patcher)
        {
            var impact = AccessTools.Method(typeof(Ragdoll), "ApplyImpact",
                new[] { typeof(Fixture), typeof(Fixture), typeof(Vector2), typeof(Vector2), typeof(Vector2) });
            if (impact != null)
                patcher.Patch(impact, transpiler: new HarmonyMethod(typeof(LimbCryostasis), nameof(RouteLandingDamage)));
        }

        private static IEnumerable<CodeInstruction> RouteLandingDamage(IEnumerable<CodeInstruction> instructions)
        {
            var addDamage = AccessTools.Method(typeof(Character), nameof(Character.AddDamage),
                new[] { typeof(Vector2), typeof(IEnumerable<Affliction>), typeof(float), typeof(bool), typeof(Vector2?),
                    typeof(Character), typeof(float), typeof(bool) });
            foreach (var instruction in instructions)
            {
                if (addDamage == null || !instruction.Calls(addDamage))
                {
                    yield return instruction;
                    continue;
                }
                // Keep the native impact tolerance, damage, and shared impact cooldown.
                // The queued normal and velocity still describe the pre-solver collision.
                yield return CodeInstruction.LoadArgument(2).MoveLabelsFrom(instruction).MoveBlocksFrom(instruction);
                yield return CodeInstruction.LoadArgument(3);
                yield return CodeInstruction.LoadArgument(5);
                yield return CodeInstruction.Call(typeof(LimbCryostasis), nameof(ApplyLandingDamage));
            }
        }

        private static bool IsDownwardLanding(Vector2 worldNormal, Vector2 velocity)
            => worldNormal.Y >= 0.65f && velocity.Y < -1f && Vector2.Dot(velocity, worldNormal) < 0f;

        private static bool IsSolidLandingSurface(Fixture fixture)
            => fixture != null && !fixture.IsSensor
                && (fixture.CollisionCategories & (Physics.CollisionWall | Physics.CollisionRepairableWall
                    | Physics.CollisionLevel | Physics.CollisionPlatform)) != 0;

        private static Limb GetLandingLimb(Character character, Vector2 worldPosition)
        {
            // Match Character.AddDamage's choice of health slot. For a folded
            // ragdoll the contacted fixture is not necessarily the nearest limb.
            Limb closest = null;
            float closestDistance = float.PositiveInfinity;
            foreach (var limb in character.AnimController.Limbs)
            {
                if (limb?.body == null) continue;
                float distance = Vector2.DistanceSquared(worldPosition, limb.WorldPosition);
                if (closest != null && !(distance < closestDistance)) continue;
                closestDistance = distance;
                closest = limb;
            }
            return closest is { Removed: false, IsSevered: false } ? closest : null;
        }

        private static AttackResult ApplyLandingDamage(Character character, Vector2 worldPosition,
            IEnumerable<Affliction> afflictions, float stun, bool playSound, Vector2? attackImpulse,
            Character attacker, float damageMultiplier, bool ignoreFriendlyFireRestrictions,
            Fixture surface, Vector2 worldNormal, Vector2 velocity)
        {
            Limb contact = null;
            float frost = 0f;
            if (IsDownwardLanding(worldNormal, velocity) && IsSolidLandingSurface(surface)
                && !character.Removed && !character.InWater && !character.GodMode && character.AnimController != null
                && character.CharacterHealth?.GetAffliction(Freeze) != null)
            {
                contact = GetLandingLimb(character, worldPosition);
                frost = FreezeStrength(character, contact);
                if (frost >= freezeDisableThreshold) damageMultiplier *= fallDamageMultiplier;
            }

            var result = character.AddDamage(worldPosition, afflictions, stun, playSound, attackImpulse,
                attacker, damageMultiplier, ignoreFriendlyFireRestrictions);
            if (contact == null || frost < freezeDisableThreshold || result.Damage <= 0f || !float.IsFinite(result.Damage)
                || fallFractureProbabilityScale <= 0f || character.Removed || GameMain.NetworkMember?.IsClient == true)
                return result;

            var target = SelectBreakTarget(contact);
            if (target == null) return result;
            float damage = character.CharacterHealth.GetDamageAfterResistances(result, contact.type);
            if (damage <= 0f || !float.IsFinite(damage)) return result;
            float stage = FreezeStage(frost, freezeSeverStartStrength, freezeSeverEndStrength);
            float threshold = MathHelper.Lerp(freezeSeverMinThresholdMultiplier, freezeSeverMaxThresholdMultiplier, stage);
            float probability = MathHelper.Lerp(freezeSeverMinProbability, freezeSeverMaxProbability, stage)
                * fallFractureProbabilityScale;
            // Use the same scaled threshold as a weapon hit, and preserve native
            // joint eligibility, replication, and our existing ice fragments.
            character.TrySeverLimbJoints(target, probability, damage / threshold,
                allowBeheading: true, causedByDamage: false);
            return result;
        }
    }
}
