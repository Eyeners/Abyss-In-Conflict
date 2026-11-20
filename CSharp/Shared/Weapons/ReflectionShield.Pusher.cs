using System;
using Barotrauma;
using FarseerPhysics;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    internal sealed partial class ReflectionShield
    {
        private static double nextLimbLog;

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
        /// 把已经插进盾面的敌方肢体往外推（后置、独立 try/catch，绝不影响盾体本身的移动）。
        /// 只处理已经贴到盾面、且主碰撞体也在盾面附近的敌人；友军双向放行。
        /// 速度很小（目标 1.2、上限 2.5），避免关节把主碰撞体带过盾面。
        /// </summary>
        private static void LogLimb(string message)
        {
            try
            {
                System.IO.File.AppendAllText(
                    System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "aic_shield_limbs.log"),
                    DateTime.Now.ToString("HH:mm:ss") + "  " + message + Environment.NewLine);
            }
            catch { }
        }

        /// <summary>
        /// 把已经插进盾面的敌方肢体往外推（后置、独立 try/catch，绝不影响盾体本身的移动）。
        /// 位置修正为主，穿到盾后侧的头也会被顶回来；友军双向放行。
        /// </summary>
        private static PhysicsBody wider(PhysicsBody a, PhysicsBody b, PhysicsBody c)
        {
            PhysicsBody best = null;
            float bestArea = -1f;
            foreach (PhysicsBody body in new[] { a, b, c })
            {
                if (body == null) continue;
                float area = body.Width * body.Height;
                if (area > bestArea) { bestArea = area; best = body; }
            }
            return best;
        }

        internal static void PushLimbsSafe(PhysicsBody __instance, ReflectionShield shield, Character holder)
        {
            int seen = 0, subMismatch = 0, limbCount = 0, slab = 0, pushed = 0;
            float halfThickness = 0f, halfSpan = 0f;
            try
            {
                if (shield == null || __instance == null || holder == null) return;
                if (!__instance.Enabled || holder.Removed || holder.IsDead) return;

                // Pusher 和 Holdable.Body 的 Width/Height 都是 0（日志里 halfT=0.005/span=0.0），
                // 只有物品自身 body 带着 XML 里的 65 x 600，取三者里最大的那个。
                PhysicsBody geometry = wider(shield.Item.body, shield.Holdable?.Body, __instance);
                // 优先用物品矩形尺寸（显示单位），body 的 Width/Height 在持握状态下可能为 0
                float width = shield.Item.Rect.Width, height = shield.Item.Rect.Height;
                if (width <= 1f || height <= 1f) { width = geometry.Width; height = geometry.Height; }
                Vector2 center = geometry.SimPosition;
                Vector2 normal = shield.Outward(holder);
                halfThickness = ConvertUnits.ToSimUnits(Math.Max(1f, width) * .5f);
                halfSpan = ConvertUnits.ToSimUnits(Math.Max(1f, height) * .5f);
                if (halfSpan <= 0f) return;

                float limit = halfThickness + .15f;
                float spanSq = halfSpan * halfSpan;
                float reachSq = (halfSpan + 2f) * (halfSpan + 2f) + 4f;
                const float targetSpeed = 1.2f;
                const float maxSpeed = 2.5f;

                foreach (Character character in Character.CharacterList)
                {
                    if (character == null || character == holder || character.Removed || character.IsDead) continue;
                    if (Vector2.DistanceSquared(character.SimPosition, center) > reachSq) continue;
                    seen++;
                    if (character.Submarine != holder.Submarine) { subMismatch++; continue; }
                    if (ShieldFormation.Friendly(holder, character) || character.IsFriendly(holder)) continue;

                    var anim = character.AnimController;
                    var limbs = anim?.Limbs;
                    if (limbs == null || anim.Collider == null) continue;

                    foreach (Limb limb in limbs)
                    {
                        PhysicsBody limbBody = limb?.body;
                        if (limbBody == null) continue;
                        limbCount++;

                        Vector2 relative = limbBody.SimPosition - center;
                        float along = Vector2.Dot(relative, normal);
                        if (along < -halfThickness - .30f || along > limit) continue;
                        Vector2 tangent = relative - normal * along;
                        if (tangent.LengthSquared() > spanSq) continue;
                        slab++;

                        float correction = Math.Min(limit - along, .06f);
                        if (correction > 0f)
                        {
                            limbBody.FarseerBody.Position += normal * correction;
                            pushed++;
                        }
                        Vector2 velocity = limbBody.LinearVelocity;
                        float outward = Vector2.Dot(velocity, normal);
                        if (outward < targetSpeed)
                        {
                            velocity += normal * Math.Min(targetSpeed - outward, maxSpeed);
                            limbBody.LinearVelocity = velocity;
                        }
                    }
                }
            }
            catch (Exception e)
            {
                LogLimb("EX " + e.GetType().Name + ": " + e.Message);
            }
            finally
            {
                if (Timing.TotalTime >= nextLimbLog)
                {
                    nextLimbLog = Timing.TotalTime + .5;
                    if (seen > 0 || limbCount > 0)
                    {
                        LogLimb("seen=" + seen + " subMismatch=" + subMismatch + " limbs=" + limbCount
                            + " slab=" + slab + " pushed=" + pushed
                            + " halfT=" + halfThickness.ToString("0.000") + " span=" + halfSpan.ToString("0.0"));
                    }
                }
            }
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
