using System;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    internal sealed partial class ReflectionShield
    {
        private struct PushContext
        {
            internal ReflectionShield Shield;
            internal float DeltaTime;
        }
        [ThreadStatic] private static PushContext pushContext;
        private static void BeginPush(Item item, float deltaTime, out PushContext __state)
        {
            __state = pushContext;
            var shield = item?.GetComponent<ReflectionShield>();
            pushContext = new PushContext { Shield = shield, DeltaTime = deltaTime };
        }
        private static void EndPush(PushContext __state) => pushContext = __state;

        internal static Vector2 PushVelocity(Vector2 current, Vector2 target, float deltaTime)
        {
            if (deltaTime <= 0 || deltaTime > .1f) return Vector2.Zero;
            var velocity = (target - current) / deltaTime;
            float length = velocity.Length();
            return length > 8 ? velocity * (8 / length) : velocity;
        }

        private static bool MovePusher(PhysicsBody __instance)
        {
            var context = pushContext;
            var shield = context.Shield;
            if (shield == null || shield.Holdable?.Pusher != __instance || shield.Holder is not Character holder
                || !__instance.Enabled || !__instance.TargetPosition.HasValue) return true;
            // Vanilla teleports this body with SetTransformIgnoreContacts every hold update.
            // Drive its dynamic body instead so the solver and continuous collision can act.
            var goal = __instance.TargetPosition.Value;
            var normal = shield.Outward(holder);
            bool blocked = false;
            for (var edge = __instance.FarseerBody.ContactList; edge != null; edge = edge.Next)
            {
                if (edge.Contact?.IsTouching != true || !edge.Contact.Enabled) continue;
                var other = edge.Other;
                var actor = other.UserData as Character ?? (other.UserData as Limb)?.character;
                if (actor == null || actor.Removed || actor.IsDead || ShieldFormation.Friendly(holder, actor)) continue;
                if (actor.Submarine != holder.Submarine || Vector2.Dot(actor.SimPosition - __instance.SimPosition, normal) <= 0) continue;
                blocked = true; break;
            }
            if (blocked && Vector2.Dot(goal - __instance.SimPosition, normal) > .03f)
            {
                // A stopped shield must also stop forward walking, rather than let its
                // bearer walk through it. Keep tangential motion and external backward forces.
                var collider = holder.AnimController.Collider;
                var velocity = collider.LinearVelocity;
                float toward = Vector2.Dot(velocity, normal);
                if (toward > 0) collider.LinearVelocity = velocity - normal * toward;
                var movement = holder.AnimController.TargetMovement;
                toward = Vector2.Dot(movement, normal);
                if (toward > 0) holder.AnimController.TargetMovement = movement - normal * toward;
            }
            __instance.FarseerBody.IsBullet = true;
            __instance.LinearVelocity = PushVelocity(__instance.SimPosition, goal, context.DeltaTime);
            if (__instance.TargetRotation.HasValue && context.DeltaTime > 0 && context.DeltaTime <= .1f)
                __instance.AngularVelocity = MathHelper.Clamp(
                    MathUtils.GetShortestAngle(__instance.Rotation, __instance.TargetRotation.Value) / context.DeltaTime, -12, 12);
            __instance.TargetPosition = null; __instance.TargetRotation = null;
            return false;
        }

        internal static void PatchPusher(Harmony harmony)
        {
            harmony.Patch(AccessTools.Method(typeof(AnimController), "DoHoldItem"),
                prefix: new HarmonyMethod(typeof(ReflectionShield), nameof(BeginPush)),
                finalizer: new HarmonyMethod(typeof(ReflectionShield), nameof(EndPush)));
            harmony.Patch(AccessTools.Method(typeof(PhysicsBody), "MoveToTargetPosition"),
                prefix: new HarmonyMethod(typeof(ReflectionShield), nameof(MovePusher)));
        }
    }
}
