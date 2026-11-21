using System;
using Barotrauma;
using Barotrauma.Items.Components;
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
        /// 把已经插进盾面的敌方肢体往外顶（位置修正为主，穿到盾后侧也会被推回；友军双向放行）。
        /// 内部 try/catch，失败也不影响盾体本身的移动。
        /// </summary>
        private static PhysicsBody Wider(PhysicsBody a, PhysicsBody b, PhysicsBody c)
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
            try
            {
                if (shield == null || __instance == null || holder == null) return;
                if (!__instance.Enabled || holder.Removed || holder.IsDead) return;

                // Pusher 和 Holdable.Body 的 Width/Height 在持握时可能是 0，
                // 几何优先用物品矩形（显示单位），拿不到再退回最大刚体。
                PhysicsBody geometry = Wider(shield.Item.body, shield.Holdable?.Body, __instance);
                if (geometry == null) return;
                float width = shield.Item.Rect.Width, height = shield.Item.Rect.Height;
                if (width <= 1f || height <= 1f) { width = geometry.Width; height = geometry.Height; }
                Vector2 center = geometry.SimPosition;
                Vector2 normal = shield.Outward(holder);
                float halfThickness = ConvertUnits.ToSimUnits(Math.Max(1f, width) * .5f);
                float halfSpan = ConvertUnits.ToSimUnits(Math.Max(1f, height) * .5f);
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
                    if (character.Submarine != holder.Submarine) continue;
                    LogPusher("candidate char=" + character.Name + " team=" + character.TeamID + " holderTeam=" + holder.TeamID
                    + " friendly=" + (character.TeamID == holder.TeamID || ShieldFormation.Friendly(holder, character) || character.IsFriendly(holder)));
                if (character.TeamID == holder.TeamID || ShieldFormation.Friendly(holder, character) || character.IsFriendly(holder)) continue;

                    var anim = character.AnimController;
                    var limbs = anim?.Limbs;
                    if (limbs == null || anim.Collider == null) continue;

                    foreach (Limb limb in limbs)
                    {
                        PhysicsBody limbBody = limb?.body;
                        if (limbBody == null) continue;

                        Vector2 relative = limbBody.SimPosition - center;
                        float along = Vector2.Dot(relative, normal);
                        if (along < -halfThickness - .30f || along > limit) continue;
                        Vector2 tangent = relative - normal * along;
                        if (tangent.LengthSquared() > spanSq) continue;

                        float correction = Math.Min(limit - along, .06f);
                        if (correction > 0f) { limbBody.FarseerBody.Position += normal * correction; }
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
            catch { }
        }

        /// <summary>
        /// Pusher 只挡敌人：友军（含同队/友好阵营）直接跳过碰撞。
        /// 原版 OnPusherCollision 只放行持有者本人，NPC 大盾会挡住队友，
        /// 友军钻进盾面后还会被解算弹出（表现为转身把队友拉回盾外）。
        /// </summary>
        private static double nextPusherLog;

        private static void LogPusher(string message)
        {
            try
            {
                System.IO.File.AppendAllText(
                    System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "aic_pusher.log"),
                    DateTime.Now.ToString("HH:mm:ss") + "  " + message + Environment.NewLine);
            }
            catch { }
        }

        private static bool PusherCollisionPrefix(Holdable __instance, FarseerPhysics.Dynamics.Fixture sender,
            FarseerPhysics.Dynamics.Fixture other, ref bool __result)
        {
            try
            {
                if (Timing.TotalTime >= nextPusherLog)
                {
                    nextPusherLog = Timing.TotalTime + 1.0;
                    string a = (sender?.Body?.UserData?.GetType().Name ?? "null");
                    string b = (other?.Body?.UserData?.GetType().Name ?? "null");
                    LogPusher("called item=" + (__instance?.Item?.Prefab?.Identifier.Value ?? "?") + " " + a + "/" + b);
                }
                ReflectionShield shield = __instance?.Item?.GetComponent<ReflectionShield>();
                if (shield?.Holder is not Character holder) return true;
                Character character = null;
                foreach (var fixture in new[] { sender, other })
                {
                    object data = fixture?.Body?.UserData;
                    character = data as Character ?? (data as Limb)?.character;
                    if (character != null) break;
                }
                if (character == null || character == holder) return true;
                LogPusher("candidate char=" + character.Name + " team=" + character.TeamID + " holderTeam=" + holder.TeamID
                    + " friendly=" + (character.TeamID == holder.TeamID || ShieldFormation.Friendly(holder, character) || character.IsFriendly(holder)));
                if (character.TeamID == holder.TeamID || ShieldFormation.Friendly(holder, character) || character.IsFriendly(holder))
                {
                    __result = false;
                    return false;
                }
            }
            catch { }
            return true;
        }

        internal static void PatchPusher(Harmony harmony)
        {
            harmony.Patch(AccessTools.Method(typeof(Holdable), "OnPusherCollision"),
                prefix: new HarmonyMethod(typeof(ReflectionShield), nameof(PusherCollisionPrefix)));
            harmony.Patch(AccessTools.Method(typeof(AnimController), "DoHoldItem"),
                prefix: new HarmonyMethod(typeof(ReflectionShield), nameof(BeginPush)),
                finalizer: new HarmonyMethod(typeof(ReflectionShield), nameof(EndPush)));
            harmony.Patch(AccessTools.Method(typeof(PhysicsBody), "MoveToTargetPosition"),
                prefix: new HarmonyMethod(typeof(ReflectionShield), nameof(MovePusher)));
        }
    }
}
