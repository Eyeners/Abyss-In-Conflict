using System;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.LuaCs;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    partial class GrapplePullAssist
    {
        internal bool WallAttached { get; private set; }
        private SurfaceContact contact;
        private SurfaceFrame poseFrame;
        private float wallScan, releaseLock, stepPhase, unsupported;
        private int previousHorizontal;
        private double detachedUntil;
        private float poseProgress, poseStartAngle;
        private readonly Vector2[] poseOffsets = new Vector2[5];
        private readonly float[] poseAngles = new float[3];
        private static readonly LimbType[] PoseLimbs = { LimbType.Waist, LimbType.Torso, LimbType.Head, LimbType.LeftFoot, LimbType.RightFoot };
        private static readonly LimbType[] HangingLegs = { LimbType.LeftThigh, LimbType.RightThigh,
            LimbType.LeftLeg, LimbType.RightLeg, LimbType.LeftFoot, LimbType.RightFoot };
        internal static Vector2 SupportAcceleration(Vector2 error, Vector2 relativeVelocity)
        {
            Vector2 acceleration = error * 35 + relativeVelocity * 7;
            return acceleration.LengthSquared() > 3600 ? Vector2.Normalize(acceleration) * 60 : acceleration;
        }
        private static void FollowBody(HumanoidAnimController a, Limb limb, Vector2 target)
        {
            if (!SurfaceMotion.Simulate(a.Character)) return;
            Vector2 force = SupportAcceleration(target - limb.SimPosition,
                a.Collider.LinearVelocity - limb.body.LinearVelocity) * limb.Mass;
            limb.body.ApplyForce(force);
            a.Collider.ApplyForce(-force);
        }
        private readonly GrappleBodySupport bodySupport = new();
        internal void ReleaseBodySupport() => bodySupport.Release();
        internal void SupportBody(HumanoidAnimController a)
        {
            var waist = a.GetLimb(LimbType.Waist) ?? a.GetLimb(LimbType.Torso);
            if (waist == null || waist.IsSevered || waist.Removed || waist.body?.Enabled != true)
            { bodySupport.Release(); return; }
            Vector2 offset = waist.type == LimbType.Waist ? Vector2.Zero : new Vector2(0, 0.25f);
            if (SurfaceMotion.Simulate(a.Character))
                bodySupport.Update(GameMain.World, a.Collider.FarseerBody, waist.body.FarseerBody, offset);
            else
            {
                bodySupport.Release();
                waist.body.MoveToPos(a.Collider.SimPosition + SurfaceFrame.FromAngle(a.Collider.Rotation).World(offset), 10);
            }
            // UpdateSwimming is skipped while the winch controls the character. Replace
            // its upper-body support too: a free hip hinge otherwise folds under gravity.
            var p = a.CurrentSwimParams;
            if (p == null) return;
            float scale = MathHelper.Clamp(a.RagdollParams.JointScale / 0.5f, 0.5f, 2);
            Vector2 hips = a.Collider.SimPosition;
            Support(a.GetLimb(LimbType.Waist), hips, p.TorsoTorque);
            Support(a.GetLimb(LimbType.Torso), hips + Vector2.UnitY * (0.25f * scale), p.TorsoTorque);
            Support(a.GetLimb(LimbType.Head), hips + Vector2.UnitY * (0.6f * scale), p.HeadTorque);
            // No swimming kick is running here. Keep the free legs hanging below
            // the hips instead of leaving their last walk/swim angles uncontrolled.
            foreach (var type in HangingLegs)
            {
                var leg = a.GetLimb(type);
                if (leg?.body?.Enabled != true || leg.IsSevered || leg.Removed || leg.Disabled) continue;
                leg.PullJointEnabled = false;
                leg.body.SmoothRotate(0, Math.Max(1, leg.Mass) * 12);
            }

            void Support(Limb limb, Vector2 target, float torque)
            {
                if (limb == null || limb.Removed || limb.IsSevered || limb.Disabled || limb.body?.Enabled != true) return;
                limb.PullJointEnabled = false;
                if (limb != waist)
                {
                    // The winch moves the collider/waist through a solver constraint.
                    // Its upper body must follow that driven position, not lag behind
                    // on the force-mode spring while the attached legs rise with it.
                    if (wasWinch) limb.body.MoveToPos(target, limb.type == LimbType.Head ? 5 : 10);
                    else FollowBody(a, limb, target);
                }
                limb.body.SmoothRotate(0, torque);
            }
        }
        internal bool PoseActive => WallAttached || (wearer != null && Timing.TotalTime < detachedUntil
            && !wearer.AnimController.OnGround) || (wearer != null && detachedUntil > 0
            && wearer.IsKeyDown(InputType.Down) && !wearer.AnimController.OnGround);
        internal SurfaceFrame Frame => poseFrame;

        private void ReleasePose()
        {
            bodySupport.Release();
            if (wearer?.AnimController is HumanoidAnimController a && (WallAttached || detachedUntil > 0))
            {
                a.levitatingCollider = false;
                a.Collider.FarseerBody.FixedRotation = false;
                a.ForceRefreshFloorY();
            }
            WallAttached = false; detachedUntil = 0; releaseLock = 0; wallScan = 0; previousHorizontal = 0; unsupported = 0;
        }

        private void UpdateWall(Character user, Vector2 pullDirection, bool taut, float dt)
        {
            var a = (HumanoidAnimController)user.AnimController;
            releaseLock -= dt; wallScan -= dt;
            // Expiration/landing is an exit too, even while the rope remains attached.
            if (!WallAttached && detachedUntil > 0 && !PoseActive) ReleasePose();
            if (detachedUntil > 0 && user.IsKeyDown(InputType.Down) && !a.OnGround)
                releaseLock = Math.Max(releaseLock, 0.1f);
            bool gravity = GameMain.World.Gravity.Y < -0.1f;
            bool eligible = gravity && !a.InWater && user.Submarine != null && !a.AnimationTestPose
                && !MovementState.SelectingLadder(user) && !HoverBike.Riding(user) && !HoverJetpack.Flying(user);
            if (!eligible) { if (WallAttached || detachedUntil > 0) ReleasePose(); return; }
            Vector2 input = SurfaceMotion.Input(user);
            int horizontal = (int)input.X;
            bool jump = WallAttached && horizontal != previousHorizontal && horizontal * contact.Normal.X > 0.25f;
            previousHorizontal = horizontal;
            if (jump)
            {
                WallAttached = false;
                releaseLock = 0.6f; detachedUntil = Timing.TotalTime + 2;
                if (SurfaceMotion.Simulate(user))
                {
                    var boots = MagneticBoots.Get(user);
                    boots?.Release(); boots?.WallWalk.Reset();
                    SurfaceMotion.Bodies(a, b => b.LinearVelocity += contact.Normal * 1.4f);
                    a.onGround = false;
                }
            }
            if (wallScan <= 0)
            {
                wallScan = 0.075f;
                SurfaceContact next = default;
                bool found = false;
                if (releaseLock <= 0 && (WallAttached || taut))
                {
                    for (int i = 0; i < (WallAttached ? 1 : SurfaceMotion.Normals.Length); i++)
                    {
                        Vector2 normal = WallAttached ? poseFrame.Up : SurfaceMotion.Normals[i];
                        if (Math.Abs(new SurfaceFrame(normal).Right.Y) < 0.25f) continue;
                        // Once feet are planted, payout/slack must not turn into an unsolicited jump.
                        if (!WallAttached && (Vector2.Dot(pullDirection, normal) >= -0.001f
                            || pullDirection.Y < 0.05f || horizontal * normal.X > 0.25f)) continue;
                        if (SurfaceMotion.Probe(user, normal, WallAttached ? Math.Max(1.8f, WallHeight(a) + 0.3f) : 1.25f, out var hit)
                            && (!found || hit.Distance < next.Distance)) { next = hit; found = true; }
                    }
                }
                if (!found && WallAttached && input.Y != 0)
                {
                    Vector2 ascend = poseFrame.Right * (poseFrame.Right.Y >= 0 ? 1 : -1);
                    Vector2 offset = ascend * Math.Sign(input.Y) * 0.35f;
                    foreach (var normal in SurfaceMotion.Normals)
                    {
                        if (new SurfaceFrame(normal).Code == poseFrame.Code || Math.Abs(new SurfaceFrame(normal).Right.Y) < 0.25f
                            || Vector2.Dot(normal, poseFrame.Up) < 0.49f) continue;
                        if (SurfaceMotion.Probe(user, normal, WallHeight(a) + 0.4f, out var hit, offset)
                            && (!found || hit.Distance < next.Distance)) { next = hit; found = true; }
                    }
                }
                if (found)
                {
                    float height = WallHeight(a);
                    Vector2 center = next.Point + next.Frame.Up * height;
                    bool changing = !WallAttached || poseFrame.Code != next.Frame.Code;
                    if (!changing || SurfaceMotion.Clear(user, center, next.Frame))
                    {
                        // Reacquiring a wall must never teleport/rebuild the ragdoll, even at the same angle.
                        if (changing) CapturePose(a, next.Frame);
                        contact = next; poseFrame = next.Frame; WallAttached = true; detachedUntil = 0; unsupported = 0;
                    }
                }
                else if (WallAttached && (unsupported += 0.075f) > 0.25f) ReleasePose();
            }
            if (WallAttached && !SurfaceMotion.SupportAvailable(contact.Wall, contact.Body, user.Submarine)) ReleasePose();
            if (PoseActive) AdvancePose(a, dt);
            if (!WallAttached) return;
            var magnetic = MagneticBoots.Get(user);
            magnetic?.Release(); magnetic?.WallWalk.Reset();
            stepPhase += Math.Abs(Vector2.Dot(a.Collider.LinearVelocity, poseFrame.Right)) * dt * 3.5f;
        }

        private void CapturePose(HumanoidAnimController a, SurfaceFrame frame)
        {
            a.TargetDir = frame.Right.Y >= 0 ? Direction.Right : Direction.Left;
            if (a.Direction != a.TargetDir) SurfaceMotion.Flip(a, SurfaceFrame.FromAngle(a.Collider.Rotation));
            poseProgress = 0; poseStartAngle = a.Collider.Rotation;
            for (int i = 0; i < PoseLimbs.Length; i++)
            {
                var limb = a.GetLimb(PoseLimbs[i]);
                poseOffsets[i] = limb == null ? Vector2.Zero : frame.Local(limb.SimPosition - a.Collider.SimPosition);
                if (i < 3) poseAngles[i] = limb?.Rotation ?? poseStartAngle;
            }
        }
        private void AdvancePose(HumanoidAnimController a, float dt)
        {
            if (poseProgress >= 1) return;
            float next = Math.Min(1, poseProgress + dt / 0.35f);
            float angle = PoseAngle(next);
            // Wait for the normal-distance servo to make room before rotating the capsule through a wall.
            if (!SurfaceMotion.Simulate(a.Character) || SurfaceMotion.Clear(a.Character, a.Collider.SimPosition, SurfaceFrame.FromAngle(angle)))
                poseProgress = next;
        }
        private static float Ease(float progress) => progress * progress * (3 - 2 * progress);
        private float PoseAngle(float progress) => poseStartAngle + SurfaceFrame.Wrap(poseFrame.Angle - poseStartAngle) * Ease(progress);

        private static float WallHeight(HumanoidAnimController a) => (a.upperLegLength + a.lowerLegLength) * 0.85f + 0.1f;
        private void MoveOnWall(HumanoidAnimController a, Vector2 pull, float lengthRate, float dt, float forceMultiplier = 0)
        {
            float gap = Vector2.Dot(a.Collider.SimPosition - contact.Point, contact.Normal);
            float desiredGap = WallHeight(a) * Vector2.Dot(poseFrame.Up, contact.Normal);
            Vector2 normal = contact.Normal * MathHelper.Clamp((desiredGap - gap) * 8, -1.5f, 1.5f);
            Vector2 ascending = new(contact.Normal.Y, -contact.Normal.X);
            if (ascending.Y < 0) ascending = -ascending;
            if (forceMultiplier > 0)
            {
                // Force mode only seats the feet normally to the wall. It must not
                // impose winch speed or cancel gravity along the climbing surface.
                Vector2 correction = contact.Normal * (Vector2.Dot(normal - a.Collider.LinearVelocity, contact.Normal) * Math.Min(1, dt * 10));
                Vector2 traction = ascending * Vector2.Dot(pull, ascending)
                    * (Math.Max(GameMain.World.Gravity.Length(), 9.82f) * forceMultiplier);
                SurfaceMotion.Bodies(a, b => { b.LinearVelocity += correction; b.ApplyForce(traction * b.Mass); });
                a.onGround = false;
                return;
            }
            Vector2 desired = normal + ascending * WallAlongSpeed(pull, ascending, normal, lengthRate);
            Vector2 change = (desired - a.Collider.LinearVelocity) * Math.Min(1, dt * 10);
            SurfaceMotion.Bodies(a, b =>
            {
                b.LinearVelocity += change;
                // The taut winch supports the rig; do not let individual legs sag into a kneel.
                if (!b.FarseerBody.IgnoreGravity) b.FarseerBody.ApplyForce(-GameMain.World.Gravity * b.Mass * b.FarseerBody.GravityScale);
            });
            a.onGround = false;
        }

        internal static float WallVerticalSpeed(Vector2 pull, float normalSpeed, float lengthRate)
            => WallAlongSpeed(pull, Vector2.UnitY, new Vector2(normalSpeed, 0), lengthRate);
        internal static float WallAlongSpeed(Vector2 pull, Vector2 ascending, Vector2 normalVelocity, float lengthRate)
        {
            float support = Vector2.Dot(pull, ascending);
            if (support < 0.05f && lengthRate <= 0) return 0;
            return MathHelper.Clamp((-lengthRate - Vector2.Dot(pull, normalVelocity)) / Math.Max(0.15f, support), -4, 4);
        }

        internal void Pose(HumanoidAnimController a)
        {
            if (!PoseActive) return;
            var p = a.CurrentSwimParams;
            if (p == null) return;
            var frame = poseFrame;
            // On either wall face upward. Descending is backward stepping, never a cursor-induced flip.
            a.TargetDir = frame.Right.Y >= 0 ? Direction.Right : Direction.Left;
            if (a.Direction != a.TargetDir) SurfaceMotion.Flip(a, frame);
            a.Collider.FarseerBody.FixedRotation = false;
            SurfaceMotion.AlignCollider(a, SurfaceFrame.FromAngle(PoseAngle(poseProgress)));
            a.levitatingCollider = false;
            float scale = MathHelper.Clamp(a.RagdollParams.JointScale / 0.5f, 0.5f, 2);
            Vector2 hips = a.Collider.SimPosition;
            Hold(a.GetLimb(LimbType.Waist), hips, frame.Angle, p.TorsoTorque, 0);
            Vector2 torso = hips + frame.Up * (0.25f * scale);
            Hold(a.GetLimb(LimbType.Torso), torso, frame.Angle, p.TorsoTorque, 1);
            Hold(a.GetLimb(LimbType.Head), torso + frame.Up * (0.35f * scale), frame.Angle, p.HeadTorque, 2);
            for (int i = 0; i < 2; i++)
            {
                var foot = a.GetLimb(i == 0 ? LimbType.LeftFoot : LimbType.RightFoot);
                if (foot == null || foot.Removed || foot.IsSevered || foot.Disabled || !SurfaceMotion.HealthyLeg(a, i)) continue;
                float cycle = stepPhase + i * MathHelper.Pi;
                float stride = WallAttached && Math.Abs(a.Collider.LinearVelocity.Y) > 0.1f ? (float)Math.Cos(cycle) * 0.16f : 0;
                Vector2 target = hips + frame.World(new Vector2((i == 0 ? -0.1f : 0.1f) + stride,
                    -(a.upperLegLength + a.lowerLegLength) * 0.85f));
                if (WallAttached)
                {
                    float sole = Math.Max(foot.body.Radius, 0.02f);
                    target = SurfaceMotion.ProjectToSurface(target, contact.Point, contact.Normal, frame.Up,
                        sole + Math.Max(0, (float)Math.Sin(cycle)) * (stride == 0 ? 0 : 0.07f));
                }
                target = Vector2.Lerp(hips + frame.World(poseOffsets[i + 3]), target, Ease(poseProgress));
                a.FootIK(foot, target, p.LegTorque, p.FootTorque, p.FootAngleInRadians);
            }
            // Restore the original bent-knee wall pose; native weapon hands remain available.
            void Hold(Limb limb, Vector2 target, float angle, float torque, int index)
            {
                if (limb == null || limb.Removed || limb.IsSevered || limb.Disabled || limb.body?.Enabled != true) return;
                limb.PullJointEnabled = false;
                target = Vector2.Lerp(hips + frame.World(poseOffsets[index]), target, Ease(poseProgress));
                angle = poseAngles[index] + SurfaceFrame.Wrap(angle - poseAngles[index]) * Ease(poseProgress);
                if (!wasWinch) FollowBody(a, limb, target);
                else limb.body.MoveToPos(target, limb.type == LimbType.Head ? 5 : 10);
                limb.body.SmoothRotate(angle, torque);
            }
        }
    }

    public sealed class GrappleLocomotion : IAssemblyPlugin
    {
        private Harmony harmony;
        private sealed class Saved
        {
            internal bool Active, Swimming, Standing, Restored;
            internal float Lock;
            internal Vector2 Movement;
        }
        private static bool Controls(Character c) => GrapplePullAssist.Attached(c)
            && MagneticBoots.Get(c)?.WallWalk.Active != true && MovementState.Conscious(c)
            && (!c.AnimController.InWater || GrapplePullAssist.For(c).PoseActive);
        public void Initialize()
        {
            harmony = new Harmony("aic.grapple.locomotion");
            harmony.Patch(AccessTools.Method(typeof(HumanoidAnimController), "UpdateAnim"),
                prefix: new HarmonyMethod(GetType(), nameof(Begin)) { priority = Priority.First },
                postfix: new HarmonyMethod(GetType(), nameof(End)), finalizer: new HarmonyMethod(GetType(), nameof(Restore)));
            harmony.Patch(AccessTools.Method(typeof(HumanoidAnimController), "UpdateSwimming"), prefix: new HarmonyMethod(GetType(), nameof(Swim)));
            harmony.Patch(AccessTools.Method(typeof(HumanoidAnimController), "Flip"), prefix: new HarmonyMethod(GetType(), nameof(Flip)));
            harmony.Patch(AccessTools.Method(typeof(Character), nameof(Character.TeleportTo), new[] { typeof(Vector2) }),
                prefix: new HarmonyMethod(GetType(), nameof(Teleport)));
            harmony.Patch(AccessTools.Method(typeof(GameSession), "EndRound"), postfix: new HarmonyMethod(GetType(), nameof(Clear)));
        }
        private static void Begin(HumanoidAnimController __instance, out Saved __state)
        {
            __state = null;
            if (!Controls(__instance.Character)) return;
            __state = new Saved();
            __state.Active = true; __state.Swimming = __instance.swimming; __state.Standing = __instance.forceStanding;
            __state.Lock = __instance.swimmingStateLockTimer; __state.Movement = __instance.TargetMovement;
            __instance.swimming = true; __instance.forceStanding = false; __instance.swimmingStateLockTimer = 10;
            __instance.TargetMovement = Vector2.Zero;
        }
        private static void Restore(HumanoidAnimController __instance, Saved __state)
        {
            if (__state?.Active != true || __state.Restored) return;
            __instance.swimming = __state.Swimming; __instance.forceStanding = __state.Standing;
            __instance.swimmingStateLockTimer = __state.Lock; __instance.TargetMovement = __state.Movement; __state.Restored = true;
        }
        private static void End(HumanoidAnimController __instance, Saved __state)
        {
            Restore(__instance, __state);
            var hook = GrapplePullAssist.For(__instance.Character);
            if (__state?.Active != true) { hook?.ReleaseBodySupport(); return; }
            __instance.levitatingCollider = false;
            if (hook?.PoseActive == true) { hook.ReleaseBodySupport(); hook.Pose(__instance); }
            else
            {
                hook?.SupportBody(__instance);
                __instance.Collider.SmoothRotate(0, Math.Max(1, __instance.Collider.Mass) * 15);
            }
        }
        private static bool Swim(HumanoidAnimController __instance) => !Controls(__instance.Character);
        private static bool Flip(HumanoidAnimController __instance)
        {
            var hook = GrapplePullAssist.For(__instance.Character);
            if (hook?.PoseActive != true) return true;
            __instance.TargetDir = hook.Frame.Right.Y >= 0 ? Direction.Right : Direction.Left;
            if (__instance.TargetDir != __instance.Direction) SurfaceMotion.Flip(__instance, hook.Frame);
            return false;
        }
        private static void Teleport(Character __instance) => GrapplePullAssist.For(__instance)?.Release();
        private static void Clear() => GrapplePullAssist.ClearAll();
        public void Dispose() { harmony?.UnpatchSelf(); Clear(); }
        public void PreInitPatching() { }
        public void OnLoadCompleted() { }
    }
}
