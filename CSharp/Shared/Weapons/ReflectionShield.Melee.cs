using System;
using Barotrauma;
using FarseerPhysics;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    internal sealed partial class ReflectionShield
    {
        // Segment against the actual rotated body, in simulation units. No enlarged aura.
        internal static bool MeleeIntersection(Vector2 start, Vector2 end, Vector2 centre,
            Vector2 size, float rotation, out float fraction)
        {
            float cos = (float)Math.Cos(rotation), sin = (float)Math.Sin(rotation);
            Vector2 Local(Vector2 p)
            {
                p -= centre;
                return new Vector2(p.X * cos + p.Y * sin, -p.X * sin + p.Y * cos);
            }
            var a = Local(start); var delta = Local(end) - a;
            float enter = 0, exit = 1;
            bool Axis(float origin, float direction, float half)
            {
                if (Math.Abs(direction) < .000001f) return Math.Abs(origin) <= half;
                float near = (-half - origin) / direction, far = (half - origin) / direction;
                if (near > far) (near, far) = (far, near);
                enter = Math.Max(enter, near); exit = Math.Min(exit, far);
                return enter <= exit;
            }
            bool hit = Axis(a.X, delta.X, size.X * .5f) && Axis(a.Y, delta.Y, size.Y * .5f);
            fraction = enter;
            return hit;
        }

        private static Character interceptAttacker;
        private static double interceptTime;

        private static ReflectionShield MeleeBlocker(Limb limb, Character victim, Vector2 end, out Vector2 point)
        {
            point = default;
            if (Shields.Count == 0 || limb?.attack == null || limb.attack.Ranged
                || limb.character == null || victim == null || victim == limb.character) return null;
            var start = ConvertUnits.ToSimUnits(limb.WorldPosition);
            var root = ConvertUnits.ToSimUnits(limb.character.AnimController.MainLimb.WorldPosition);
            end = ConvertUnits.ToSimUnits(end);
            ReflectionShield nearest = null;
            float distance = float.PositiveInfinity;
            foreach (var shield in Shields)
            {
                if (shield.Item.Removed || shield.Holder is not Character holder || holder == limb.character) continue;
                var body = shield.ShieldBody;
                if (body == null || !body.Enabled) continue;
                var centre = body.SimPosition + ConvertUnits.ToSimUnits(shield.Item.Submarine?.Position ?? Vector2.Zero);
                // Check the connected attack path in order: body -> head/claw -> victim.
                bool hit = MeleeIntersection(root, start, centre, body.GetSize(), body.Rotation, out float fraction);
                Vector2 hitStart = root, hitEnd = start;
                float travelled = 0;
                if (!hit)
                {
                    // A head/claw can already protrude through the shield. Its connection
                    // to the attacker's body must not let a bite originate behind the shield.
                    hit = MeleeIntersection(start, end, centre, body.GetSize(), body.Rotation, out fraction);
                    hitStart = start; hitEnd = end; travelled = Vector2.Distance(root, start);
                }
                travelled += fraction * Vector2.Distance(hitStart, hitEnd);
                if (!hit || travelled >= distance) continue;
                nearest = shield; distance = travelled;
                interceptAttacker = limb.character; interceptTime = Timing.TotalTime;
                point = ConvertUnits.ToDisplayUnits(Vector2.Lerp(hitStart, hitEnd, fraction));
            }
            return nearest;
        }

        private static void MeleeTarget(Limb __instance, ref IDamageable damageTarget,
            ref Vector2 attackSimPos, ref float distance, ref Limb targetLimb, out Attack __state)
        {
            __state = null;
            if (damageTarget is not Character victim) return;
            // The native caller expresses the aim point in the attacker's physics frame.
            Vector2 end = ConvertUnits.ToDisplayUnits(attackSimPos) + (__instance.Submarine?.Position ?? Vector2.Zero);
            var shield = MeleeBlocker(__instance, victim, end, out var point);
            if (shield == null) return;
            damageTarget = shield.Item; targetLimb = null;
            attackSimPos = ConvertUnits.ToSimUnits(point - (__instance.Submarine?.Position ?? Vector2.Zero));
            distance = -1; // Recalculate range to the intercepted surface, not the person behind it.
            // Held items use a separate solid Pusher. Native Contact detection only
            // looks for item.body, so recognize an actual contact with either body.
            if (__instance.attack.HitDetectionType == HitDetection.Contact && __instance.body != null)
                for (var edge = __instance.body.FarseerBody.ContactList; edge != null; edge = edge.Next)
                {
                    var contact = edge.Contact;
                    if (contact?.IsTouching != true) continue;
                    var a = contact.FixtureA.Body; var b = contact.FixtureB.Body;
                    var pusher = shield.Holdable?.Pusher?.FarseerBody;
                    var body = shield.ShieldBody.FarseerBody;
                    if (a != body && b != body && (pusher == null || a != pusher && b != pusher)) continue;
                    __state = __instance.attack;
                    __state.HitDetectionType = HitDetection.Distance;
                    distance = 0; // Physical contact already established; keep native timer/forces/cooldown.
                    break;
                }
        }

        private static void EndMeleeTarget(Attack __state)
        { if (__state != null) __state.HitDetectionType = HitDetection.Contact; }

        private static void MeleeExecute(Limb __instance, ref IDamageable damageTarget, ref Limb targetLimb)
        {
            // Also protect direct ExecuteAttack calls and network attack events.
            if (damageTarget is not Character victim) return;
            var shield = MeleeBlocker(__instance, victim, targetLimb?.WorldPosition ?? victim.WorldPosition, out _);
            if (shield == null) return;
            damageTarget = shield.Item; targetLimb = null;
        }

        /// <summary>
        /// 攻击被盾拦下后，原版 EnemyAIController.UpdateLimbAttack 会返回 false，
        /// 于是 UpdateAttack 调 IgnoreTarget 放弃持盾者（表现为“几次之后不再索敌”）。
        /// 这里在这一帧确实被盾拦截时把结果改回 true，保留原版的攻击计时与后续行为。
        /// </summary>
        private static void LimbAttackResult(EnemyAIController __instance, ref bool __result)
        {
            if (__result || interceptAttacker == null || __instance?.Character != interceptAttacker) return;
            if (Timing.TotalTime - interceptTime > .25) return;
            __result = true;
        }

        internal static void PatchMelee(Harmony harmony)
        {
            harmony.Patch(AccessTools.Method(typeof(Limb), "UpdateAttack"),
                prefix: new HarmonyMethod(typeof(ReflectionShield), nameof(MeleeTarget)) { priority = Priority.Last },
                finalizer: new HarmonyMethod(typeof(ReflectionShield), nameof(EndMeleeTarget)));
            harmony.Patch(AccessTools.Method(typeof(Limb), "ExecuteAttack"),
                prefix: new HarmonyMethod(typeof(ReflectionShield), nameof(MeleeExecute)) { priority = Priority.Last });
            harmony.Patch(
                AccessTools.Method(typeof(EnemyAIController), "UpdateLimbAttack",
                    new[] { typeof(float), typeof(Vector2), typeof(IDamageable), typeof(float), typeof(Limb) }),
                postfix: new HarmonyMethod(typeof(ReflectionShield), nameof(LimbAttackResult)));
        }
    }
}
