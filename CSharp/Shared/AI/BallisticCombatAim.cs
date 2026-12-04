using System;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using HarmonyLib;
using Microsoft.Xna.Framework;
using FarseerPhysics;

namespace AIC.Components
{
    internal static partial class ShieldFormation
    {
        private static readonly Identifier BallisticAiTag = "aic_ballistic_ai".ToIdentifier();
        private static bool BallisticWeapon(Item item) => item?.HasTag(BallisticAiTag) == true;
        private static float BallisticReach(Item item)
        {
            var rw = item?.GetComponent<RangedWeapon>();
            var p = rw?.FindProjectile(false);
            if (rw == null || p == null) return 0;
            float speed = GavelBallistics.Speed(rw, p);
            float gravity = Math.Abs(GameMain.World.Gravity.Y * (p.Item?.body?.FarseerBody?.GravityScale ?? 1f));
            if (speed <= 0.01f || gravity <= 0.01f) return 0;
            float physical = speed * speed / gravity * 0.9f;
            float declared = Math.Max(item.AiTarget?.SightRange ?? 0, item.AiTarget?.MaxSightRange ?? 0);
            return declared > 0 ? Math.Min(physical, ConvertUnits.ToSimUnits(declared)) : physical;
        }
        private static bool BallisticPoint(Character c, Item item, Character target, out Vector2 point)
        {
            point = default;
            var rw = item?.GetComponent<RangedWeapon>();
            var p = rw?.FindProjectile(false);
            if (!BallisticWeapon(item) || rw == null || p == null || item.body == null
                || target?.Removed != false || target.IsDead || target.Submarine != c.Submarine) return false;
            var origin = item.body.SimPosition + rw.TransformedBarrelPos;
            var d = target.AnimController.MainLimb.SimPosition - origin;
            if (item.GetComponent<GavelBallistics>() != null && !c.InWater && GavelBallistics.SupportsSolution(item, p))
            {
                if (!GavelBallistics.TrySolve(rw, p, origin, origin + d, out var velocity, out _)) return false;
                point = origin + Vector2.Normalize(velocity) * 300f;
                return true;
            }
            float x = Math.Abs(d.X);
            float speed = GavelBallistics.Speed(rw, p);
            float gravityScale = p.Item?.body?.FarseerBody?.GravityScale ?? 1f;
            float gravity = GameMain.World.Gravity.Y * gravityScale;
            if (speed <= 0.01f || Math.Abs(gravity) <= 0.01f)
            {
                point = target.AnimController.MainLimb.SimPosition;
                return true;
            }
            if (BallisticReach(item) > 0 && x > BallisticReach(item)) return false;

            // Use the same forward simulation as GavelTrajectory. This avoids
            // mixing display-space and simulation-space signs and also keeps a
            // valid elevated angle for close targets where the low root is steep.
            float bestError = float.MaxValue;
            float bestAngle = 0;
            float bestAbsAngle = float.MaxValue;
            const float maxFlightTime = 6f;
            for (int halfDegrees = -100; halfDegrees <= 100; halfDegrees++)
            {
                float angle = MathHelper.ToRadians(halfDegrees * 0.5f);
                float horizontalSpeed = speed * (float)Math.Cos(angle);
                if (horizontalSpeed <= 0.01f) continue;
                float flightTime = x / horizontalSpeed;
                if (flightTime <= 0 || flightTime > maxFlightTime) continue;
                float predictedY = speed * (float)Math.Sin(angle) * flightTime
                    + 0.5f * gravity * flightTime * flightTime;
                float error = Math.Abs(predictedY - d.Y);
                float absAngle = Math.Abs(angle);
                if (error < bestError - 0.001f
                    || Math.Abs(error - bestError) <= 0.001f && absAngle < bestAbsAngle)
                {
                    bestError = error;
                    bestAngle = angle;
                    bestAbsAngle = absAngle;
                }
            }
            float horizontalDirection = Math.Sign(d.X);
            if (horizontalDirection == 0) horizontalDirection = item.body.Dir;
            Vector2 direction = new(
                horizontalDirection * (float)Math.Cos(bestAngle),
                (float)Math.Sin(bestAngle));
            point = origin + direction * 300;
            return true;
        }
        private static void BallisticHold(AnimController __instance, Item item, bool aim, ref Vector2? targetPos)
        {
            if (!aim || !__instance.Character.IsAIControlled || !CrewAIEnabled(__instance.Character)
                || !BallisticWeapon(item)) return;
            var combat = Combat(__instance.Character);
            var target = combat?.Enemy ?? Target(__instance.Character);
            if (target != null && BallisticPoint(__instance.Character, item, target, out var p))
            {
                targetPos = p;
                // DoHoldItem consumes simulation coordinates, while the AI cursor is
                // submarine-local display coordinates. Keep both channels identical.
                __instance.Character.CursorPosition = ConvertUnits.ToDisplayUnits(p)
                    - (__instance.Character.Submarine?.Position ?? Vector2.Zero);
                __instance.Character.AnimController.TargetDir =
                    p.X >= __instance.Character.AnimController.AimSourceSimPos.X ? Direction.Right : Direction.Left;
            }
        }
        internal static bool HoldBallisticCombatPosition(AIObjectiveCombat combat)
        {
            var c = combat == null ? null : CombatActor(combat);
            if (c == null || !c.IsAIControlled || !CrewAIEnabled(c) || combat.Enemy?.Removed != false || combat.Enemy.IsDead
                || combat.Enemy.Submarine != c.Submarine || !c.CanSeeTarget(combat.Enemy)) return false;
            var weapon = combat.Weapon ?? c.HeldItems.FirstOrDefault(i => BallisticWeapon(i))
                ?? c.Inventory?.AllItems.FirstOrDefault(i => BallisticWeapon(i));
            var ranged = weapon?.GetComponent<RangedWeapon>();
            if (!BallisticWeapon(weapon) || ranged?.FindProjectile(false) == null) return false;
            float range = Math.Max(weapon.AiTarget?.SightRange ?? 0, weapon.AiTarget?.MaxSightRange ?? 0);
            float ballisticRange = BallisticReach(weapon);
            if (ballisticRange > 0) range = Math.Min(range > 0 ? ConvertUnits.ToSimUnits(range) : ballisticRange, ballisticRange);
            else if (range > 0) range = ConvertUnits.ToSimUnits(range);
            else range = ConvertUnits.ToSimUnits(1000);
            return Vector2.DistanceSquared(c.SimPosition, combat.Enemy.SimPosition) <= range * range;
        }
        private static void PatchBallisticAim(Harmony h) => h.Patch(AccessTools.Method(typeof(AnimController), "DoHoldItem"),
            prefix: new HarmonyMethod(typeof(ShieldFormation), nameof(BallisticHold)) { priority = Priority.Last });
    }
}
