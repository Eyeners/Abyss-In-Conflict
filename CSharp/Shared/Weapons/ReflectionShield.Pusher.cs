using System;
using Barotrauma;
using FarseerPhysics;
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

        /// <summary>
        /// 敌方肢体推出（后置、独立 try/catch，绝不影响盾体本身的移动）。
        /// 只推已经贴在盾面附近的敌方肢体，速度很小；友军双向放行。
        /// </summary>
        private static void PushLimbsPostfix(PhysicsBody __instance)
        {
            try
            {
                var context = pushContext;
                var shield = context.Shield;
                if (shield == null || shield.Holdable?.Pusher != __instance || shield.Holder is not Character holder) return;
                if (!__instance.Enabled || holder.Removed || holder.IsDead) return;

                Vector2 center = __instance.SimPosition;
                Vector2 normal = shield.Outward(holder);
                float halfThickness = ConvertUnits.ToSimUnits(Math.Max(1f, __instance.Width) * .5f);
                float halfSpan = ConvertUnits.ToSimUnits(Math.Max(1f, __instance.Height) * .5f);
                if (halfSpan <= 0f) return;

                const float targetSpeed = 1.5f;
                const float maxSpeed = 3f;
                float spanSq = halfSpan * halfSpan;
                float reachSq = (halfSpan + 2f) * (halfSpan + 2f) + 4f;

                foreach (Character character in Character.CharacterList)
                {
                    if (character == null || character == holder || character.Removed || character.IsDead) continue;
                    if (character.Submarine != holder.Submarine) continue;
                    if (ShieldFormation.Friendly(holder, character) || character.IsFriendly(holder)) continue;
                    if (Vector2.DistanceSquared(character.SimPosition, center) > reachSq) continue;

                    var anim = character.AnimController;
                    var limbs = anim?.Limbs;
                    if (limbs == null) continue;

                    // 只处理已经贴到盾面的单位，避免影响远处路过者
                    Vector2 mainRelative = anim.Collider.SimPosition - center;
                    float mainAlong = Vector2.Dot(mainRelative, normal);
                    if (mainAlong < -halfThickness - .6f || mainAlong > halfThickness + .6f) continue;

                    foreach (Limb limb in limbs)
                    {
                        PhysicsBody limbBody = limb?.body;
                        if (limbBody == null) continue;

                        Vector2 relative = limbBody.SimPosition - center;
                        float along = Vector2.Dot(relative, normal);
                        if (along < -halfThickness || along > halfThickness + .2f) continue;
                        Vector2 tangent = relative - normal * along;
                        if (tangent.LengthSquared() > spanSq) continue;

                        Vector2 velocity = limbBody.LinearVelocity;
                        float outward = Vector2.Dot(velocity, normal);
                        float missing = targetSpeed - outward;
                        if (missing <= 0f) continue;

                        velocity += normal * Math.Min(missing, maxSpeed);
                        if (velocity.LengthSquared() > maxSpeed * maxSpeed)
                        {
                            velocity = Vector2.Normalize(velocity) * maxSpeed;
                        }
                        limbBody.LinearVelocity = velocity;
                    }
                }
            }
            catch
            {
                // 绝不因为肢体推出失败而影响盾的主碰撞阻挡
            }
        }

        internal static void PatchPusher(Harmony harmony)
        {
            harmony.Patch(AccessTools.Method(typeof(AnimController), "DoHoldItem"),
                prefix: new HarmonyMethod(typeof(ReflectionShield), nameof(BeginPush)),
                finalizer: new HarmonyMethod(typeof(ReflectionShield), nameof(EndPush)));
            harmony.Patch(AccessTools.Method(typeof(PhysicsBody), "MoveToTargetPosition"),
                prefix: new HarmonyMethod(typeof(ReflectionShield), nameof(MovePusher)),
                postfix: new HarmonyMethod(typeof(ReflectionShield), nameof(PushLimbsPostfix)));
        }
    }
}
