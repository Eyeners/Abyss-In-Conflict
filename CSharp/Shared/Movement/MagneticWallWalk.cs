using System;
using System.Collections.Generic;
using Barotrauma;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using FarseerPhysics.Dynamics.Joints;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    // Zero-gravity surface walking with local support gravity; the world's gravity is never changed.
    internal sealed class MagneticWallWalk
    {
        internal bool Active { get; private set; }
        internal bool Drifting { get; private set; }
        internal static readonly HashSet<MagneticWallWalk> ActiveWalkers = new();
        internal SurfaceFrame Frame { get; private set; } = new(Vector2.UnitY);
        internal SurfaceFrame PoseFrame { get; private set; } = new(Vector2.UnitY);
        internal byte FaceCode => Active ? Frame.Code : (byte)0;
        private Entity wall;
        private Submarine characterSub;
        private HumanoidAnimController controller;
        private Vector2 localPoint, surfaceNormal;
        private Body wallBody;
        private readonly RevoluteJoint[] footJoints = new RevoluteJoint[2];
        private readonly Limb[] anchoredFeet = new Limb[2];
        private World jointWorld;
        private float scanTimer, cooldown, phase, speed, faceAge, unsupported;
        private byte? serverFace;
        private Vector2 serverCenter;
        private Vector2 previousStepPosition;
        private float gaitSpeed;
        private bool stepReady;
        private byte remoteFace;
        private static readonly LimbType[] Feet = { LimbType.LeftFoot, LimbType.RightFoot };
        private static readonly LimbType[] TransitionLimbs = { LimbType.Waist, LimbType.Torso, LimbType.Head, LimbType.LeftFoot, LimbType.RightFoot };
        private readonly Vector2[] transitionOffsets = new Vector2[5];
        private readonly float[] transitionAngles = new float[3];
        private bool turning;
        private float turnProgress, turnDuration, turnStartAngle, turnTime;
        private Vector2 turnCenter;
        private bool outerTurn;
        private bool kickHeld;
        private bool requestedKick;
        internal void RequestKick() => requestedKick = true;
        private Vector2 turnOrigin, turnCorner;
        private float Blend => turning ? turnProgress * turnProgress * (3 - 2 * turnProgress) : 1;

        internal void ReceiveFace(byte code, Vector2 center)
        { if (code <= SurfaceFrame.Count && MathUtils.IsValid(center)) { serverFace = code; serverCenter = center; } }

        internal void Reset()
        {
            ReleaseFeet(); ActiveWalkers.Remove(this);
            if (Active || Drifting)
            {
                cooldown = 0.4f;
                if (controller?.Collider != null)
                {
                    controller.levitatingCollider = false; controller.onGround = false;
                    controller.floorNormal = Vector2.UnitY; controller.ForceRefreshFloorY();
                    controller.Collider.FarseerBody.FixedRotation = false;
                    // The temporary swimming branch must not leave a half-second of air swimming.
                    controller.swimming = controller.inWater;
                    controller.swimmingStateLockTimer = 0;
                    controller.movement = Vector2.Zero;
                    controller.TargetMovement = Vector2.Zero;
                    controller.ResetPullJoints(l => l.IsLowerBody || l.type == LimbType.Torso || l.type == LimbType.Head);
                }
            }
            Active = false; wall = null; wallBody = null; controller = null;
            Drifting = false;
            scanTimer = 0; unsupported = 0; speed = 0; gaitSpeed = 0; stepReady = false;
            turning = false;
        }
        private void Detach(HumanoidAnimController a)
        {
            var frame = PoseFrame;
            Reset();
            controller = a; characterSub = a.Character.Submarine; PoseFrame = frame;
            Drifting = true; ActiveWalkers.Add(this);
            CapturePose(a);
        }
        private void CapturePose(HumanoidAnimController a)
        {
            for (int i = 0; i < TransitionLimbs.Length; i++)
            {
                var limb = a.GetLimb(TransitionLimbs[i]);
                transitionOffsets[i] = limb == null ? Vector2.Zero : limb.SimPosition - a.Collider.SimPosition;
                if (i < 3) transitionAngles[i] = limb?.Rotation ?? a.Collider.Rotation;
            }
        }
        internal void DriftPose(HumanoidAnimController a)
        {
            SurfaceMotion.AlignCollider(a, PoseFrame);
            a.onGround = false;
            for (int i = 0; i < TransitionLimbs.Length; i++)
            {
                var limb = a.GetLimb(TransitionLimbs[i]);
                if (limb == null || limb.Removed || limb.IsSevered || limb.Disabled || limb.body?.Enabled != true) continue;
                limb.PullJointEnabled = false;
                // MoveToPos damps world velocity; feed forward the drift velocity so
                // holding the pose does not brake the character or enable air swimming.
                limb.body.MoveToPos(a.Collider.SimPosition + transitionOffsets[i] + a.Collider.LinearVelocity * 0.05f, 10);
                if (i < 3) limb.body.SmoothRotate(transitionAngles[i], a.CurrentSwimParams?.TorsoTorque ?? 20);
            }
        }
        private void ReleaseFeet() { for (int i = 0; i < 2; i++) ReleaseFoot(i); }
        private void ReleaseFoot(int i)
        {
            var joint = footJoints[i];
            if (joint != null)
            {
                joint.Enabled = false;
                if (jointWorld?.JointList.Contains(joint) == true) jointWorld.Remove(joint);
            }
            footJoints[i] = null; anchoredFeet[i] = null;
        }
        private void AttachFoot(int i, Limb foot)
        {
            if (footJoints[i] != null || foot == null || foot.Removed || foot.IsSevered
                || foot.body?.Enabled != true || wallBody?.Enabled != true) return;
            Vector2 sole = foot.SimPosition - surfaceNormal * Math.Max(foot.body.Radius, 0.02f);
            float gap = Vector2.Dot(sole - localPoint, surfaceNormal);
            if (Math.Abs(gap) >= 0.25f) return;
            Vector2 contact = sole - surfaceNormal * gap;
            bool support = false;
            GameMain.World.RayCast((f, p, n, fraction) =>
            {
                if (f.IsSensor || f.Body != wallBody) return -1;
                support = true; return 0;
            }, contact + surfaceNormal * 0.1f, contact - surfaceNormal * 0.1f);
            if (!support) return;
            var joint = new RevoluteJoint(foot.body.FarseerBody, wallBody,
                foot.body.FarseerBody.GetLocalPoint(sole), wallBody.GetLocalPoint(contact), false) { CollideConnected = true };
            jointWorld = GameMain.World; jointWorld.Add(joint);
            footJoints[i] = joint; anchoredFeet[i] = foot;
        }
        private bool Enter(HumanoidAnimController a, SurfaceContact hit, Vector2? synchronizedCenter = null, Vector2? corner = null)
        {
            float height = SurfaceMotion.SupportHeight(a, hit.Normal, hit.Frame);
            Vector2 center = synchronizedCenter ?? (hit.Point + hit.Frame.Up * height);
            if (!SurfaceMotion.Clear(a.Character, center, hit.Frame)) return false;
            if (corner.HasValue)
            {
                // Check the arc, not the chord through the solid corner.
                for (int i = 1; i <= 12; i++)
                {
                    float t = i / 12f;
                    var pose = SurfaceFrame.FromAngle(a.Collider.Rotation + SurfaceFrame.Wrap(hit.Frame.Angle - a.Collider.Rotation) * t);
                    if (!SurfaceMotion.Clear(a.Character, CornerPosition(a.Collider.SimPosition, center, corner.Value, t), pose)) return false;
                }
            }
            bool changed = !Active || Frame.Code != hit.Frame.Code;
            ReleaseFeet();
            if (changed)
            {
                turnStartAngle = a.Collider.Rotation;
                PoseFrame = SurfaceFrame.FromAngle(turnStartAngle);
                turnDuration = Math.Max(0.25f, Math.Abs(SurfaceFrame.Wrap(hit.Frame.Angle - turnStartAngle)) / 4);
                turnCenter = center; turnProgress = 0; turnTime = 0; turning = true;
                outerTurn = corner.HasValue; turnCorner = corner ?? Vector2.Zero; turnOrigin = a.Collider.SimPosition;
                CapturePose(a);
            }
            Frame = hit.Frame; wall = hit.Wall; wallBody = hit.Body; localPoint = hit.Point; surfaceNormal = hit.Normal;
            characterSub = a.Character.Submarine; controller = a;
            Active = true; Drifting = false; ActiveWalkers.Add(this); faceAge = 0; unsupported = 0;
            previousStepPosition = a.Collider.SimPosition; stepReady = true; gaitSpeed = 0;
            return true;
        }
        internal bool Update(Character user, bool enabled, bool rotateView, float dt)
        {
            cooldown -= dt; faceAge += dt;
            bool kick = false;
#if CLIENT
            // IsKeyDown(Run) includes ToggleRun; replicated Run does too.
            // Only the owner's actual bound-key state may originate this action.
            kick = user == Character.Controlled && user.keys[(int)InputType.Run].Held && user.IsKeyDown(InputType.Up);
#endif
            bool kickPressed = (kick && !kickHeld) || requestedKick;
            requestedKick = false;
            kickHeld = kick;
            var a = user.AnimController as HumanoidAnimController;
            bool limp = MagneticBoots.NeedsFootAnchors(user);
            if (!enabled || a?.Collider == null || (user.IsClimbing && !limp) || a.AnimationTestPose
                || user.CurrentHull == null || user.Submarine == null || GameMain.World.Gravity.LengthSquared() > 0.01f)
            { Reset(); return false; }
            if (Drifting && (a.InWater || limp || characterSub != user.Submarine || GrapplePullAssist.Attached(user))) Reset();
            bool remote = GameMain.NetworkMember?.IsClient == true && user.IsRemotelyControlled;
            if (serverFace.HasValue)
            {
                byte code = serverFace.Value; serverFace = null; remoteFace = code;
                if (code == 0) { if (Active) Detach(a); }
                else if ((!Active || Frame.Code != code) && SurfaceMotion.Probe(user, SurfaceFrame.FromCode(code).Up, 2f, out var hit))
                    Enter(a, hit, serverCenter);
            }
            if (Active && characterSub != user.Submarine) Reset();
            if (Active && !SurfaceMotion.SupportAvailable(wall, wallBody, user.Submarine)) Detach(a);
            for (int i = 0; i < 2; i++)
            {
                var foot = anchoredFeet[i];
                if (footJoints[i] != null && (foot == null || foot.Removed || foot.IsSevered
                    || a.GetLimb(Feet[i]) != foot || jointWorld?.JointList.Contains(footJoints[i]) != true)) ReleaseFoot(i);
            }
            // Incapacitation stops active locomotion, while existing feet remain physically attached.
            if (limp) { if (!Active) return false; PreserveLimp(a); return true; }
            if (remote && remoteFace == 0) return false;
            if (user.IsAIControlled && !Active) return false;
            if (Active && !turning && kickPressed && ReflectionShield.Equipped(user)?.SingleHand != true && SurfaceMotion.Simulate(user)
                && SurfaceMotion.HealthyLeg(a, 0) && SurfaceMotion.HealthyLeg(a, 1))
            {
#if CLIENT
                if (user == Character.Controlled && GameMain.NetworkMember?.IsClient == true)
                    MagneticBoots.Get(user)?.SendKickRequest();
#endif
                Vector2 impulse = KickVelocity(a.Collider.LinearVelocity, surfaceNormal);
                Detach(a); cooldown = 0.65f;
                SurfaceMotion.Bodies(a, body => body.LinearVelocity += impulse);
                return false;
            }
            Vector2 input = SurfaceMotion.Input(user);
            float along = Active ? (rotateView ? input.X : Vector2.Dot(input, Frame.Right)) : 0;
            scanTimer -= dt;
            if (scanTimer <= 0 && cooldown <= 0 && !turning)
            {
                scanTimer = 0.075f;
                bool support = false;
                if (Active && ProbeSupport(user, a.Collider.Radius, out var current))
                {
                    support = true;
                    if (wallBody != current.Body) ReleaseFeet();
                    wall = current.Wall; wallBody = current.Body; localPoint = current.Point; surfaceNormal = current.Normal; unsupported = 0;
                }
                else if (Active) unsupported += 0.075f;
                if (!remote && (!Active || (faceAge >= 0.15f && Math.Abs(along) > 0.15f)))
                {
                    SurfaceContact best = default; bool found = false;
                    for (byte code = 1; code <= SurfaceFrame.Count; code++)
                    {
                        var candidateFrame = SurfaceFrame.FromCode(code);
                        Vector2 normal = candidateFrame.Up;
                        Vector2 offset = Vector2.Zero;
                        if (Active)
                        {
                            if (code == Frame.Code) continue;
                            float faceAlignment = Vector2.Dot(normal, Frame.Up);
                            if (faceAlignment < 0.49f && faceAge < 0.55f) continue;
                            bool into = Vector2.Dot(normal, -Frame.Right * Math.Sign(along)) >= 0.15f;
                            // At a shallower slope the next face lies beyond the current footpoint.
                            // Follow adjoining 30/60-degree faces only after the old support ends.
                            if (!into)
                            {
                                if (support || faceAlignment < 0.49f) continue;
                                offset = Frame.Right * Math.Sign(along) * 0.35f;
                            }
                        }
                        if (!Active && Vector2.Dot(input, normal) > 0.1f) continue;
                        float reach = Active ? 1.25f : SurfaceMotion.Extent(a.Collider) + a.ColliderHeightFromFloor + 0.22f;
                        if (!SurfaceMotion.Probe(user, normal, reach, out var candidate, offset, Active ? Frame : null)) continue;
                        if (!found || candidate.Distance < best.Distance) { best = candidate; found = true; }
                    }
                    if (found && Enter(a, best)) support = true;
                }
                else if (remote && !Active && remoteFace != 0
                    && SurfaceMotion.Probe(user, SurfaceFrame.FromCode(remoteFace).Up, 2f, out var remoteHit)) Enter(a, remoteHit);
                if (Active && !support && !turning && !remote && Math.Abs(along) > 0.15f)
                    support = TryOuterCorner(user, a, Math.Sign(along));
                // Losing traction retains the local pose, never the surface drive/gravity.
                if (Active && !support && !turning) { Detach(a); return false; }
            }
            if (!Active) return false;
            if (turning)
            {
                turnTime += dt;
                float progress = Math.Min(1, turnProgress + dt / turnDuration);
                if (outerTurn)
                {
                    float previousEase = turnProgress * turnProgress * (3 - 2 * turnProgress);
                    if (Vector2.DistanceSquared(a.Collider.SimPosition,
                        CornerPosition(turnOrigin, turnCenter, turnCorner, previousEase)) > 0.04f) progress = turnProgress;
                }
                float eased = progress * progress * (3 - 2 * progress);
                var pose = SurfaceFrame.FromAngle(turnStartAngle + SurfaceFrame.Wrap(Frame.Angle - turnStartAngle) * eased);
                if (!SurfaceMotion.Simulate(user)
                    || Math.Abs(SurfaceFrame.Wrap(pose.Angle - PoseFrame.Angle)) < 0.001f
                    || SurfaceMotion.Clear(user, a.Collider.SimPosition, pose))
                { turnProgress = progress; PoseFrame = pose; }
                Vector2 turnTarget = outerTurn ? CornerPosition(turnOrigin, turnCenter, turnCorner, eased) : turnCenter;
                Vector2 turnError = turnTarget - a.Collider.SimPosition;
                if (SurfaceMotion.Simulate(user))
                {
                    Vector2 desiredVelocity = turnError * (outerTurn ? 16 : 8);
                    float maximumSpeed = outerTurn ? 4 : 2.5f;
                    if (desiredVelocity.LengthSquared() > maximumSpeed * maximumSpeed)
                        desiredVelocity = Vector2.Normalize(desiredVelocity) * maximumSpeed;
                    a.Collider.LinearVelocity = Vector2.Lerp(a.Collider.LinearVelocity, desiredVelocity, Math.Min(1, dt * (outerTurn ? 20 : 12)));
                }
                speed = gaitSpeed = 0; previousStepPosition = a.Collider.SimPosition;
                // Once oriented, let the normal walking servo finish seating the collider.
                // Contact slop must not turn a completed rotation into detach/reattach cycles.
                if (turnProgress >= 1 && (!outerTurn || Vector2.DistanceSquared(a.Collider.SimPosition, turnCenter) < 0.01f))
                { turning = false; PoseFrame = Frame; }
                else if (turnTime > (outerTurn ? 4f : 1.5f)) { Detach(a); return false; }
                return true;
            }
            along = rotateView ? input.X : Vector2.Dot(input, Frame.Right);
            float targetSpeed = along * (user.IsKeyDown(InputType.Run) ? 3f : 1.8f);
            speed = MathHelper.Lerp(speed, targetSpeed, Math.Min(1, dt * 12));
            // These actions own tangential speed; adhesion only corrects the normal.
            if (FoehnCharge.Equipped(user)?.Dashing == true || ChrononPack.Equipped(user)?.Dashing == true
                || FoehnSlide.Equipped(user)?.Sliding == true)
                speed = Vector2.Dot(a.Collider.LinearVelocity, Frame.Right);
            // Animate actual travel, so a blocked collider cannot keep running its legs in place.
            float travelled = stepReady ? Vector2.Dot(a.Collider.SimPosition - previousStepPosition, Frame.Right) : 0;
            previousStepPosition = a.Collider.SimPosition; stepReady = true;
            if (Math.Abs(travelled) > 0.5f) travelled = 0;
            gaitSpeed = MathHelper.Lerp(gaitSpeed, travelled / Math.Max(dt, 0.001f), Math.Min(1, dt * 15));
            phase -= travelled * MathHelper.ToRadians(a.CurrentGroundedParams?.CycleSpeed ?? 3.15f) * 60;
            ReleaseFeet();
            if (!SurfaceMotion.Simulate(user)) return true;
            float alignment = Vector2.Dot(Frame.Up, surfaceNormal);
            float desired = SurfaceMotion.SupportHeight(a, surfaceNormal, Frame) * alignment;
            float error = desired - Vector2.Dot(a.Collider.SimPosition - localPoint, surfaceNormal);
            float normalVelocity = (MathHelper.Clamp(error * 8, -2, 2) - speed * Vector2.Dot(Frame.Right, surfaceNormal)) / alignment;
            a.Collider.LinearVelocity = Frame.Right * speed + Frame.Up * normalVelocity;
            a.onGround = true; a.floorNormal = surfaceNormal;
            return true;
        }

        internal void PreserveLimp(HumanoidAnimController a)
        {
            if (!Active || !SurfaceMotion.SupportAvailable(wall, wallBody, a.Character.Submarine)) return;
            speed = 0;
            if (SurfaceMotion.Simulate(a.Character)) for (int i = 0; i < 2; i++) AttachFoot(i, a.GetLimb(Feet[i]));
        }
        internal static Vector2 KickVelocity(Vector2 velocity, Vector2 normal)
            => normal * Math.Max(0, 3f - Vector2.Dot(velocity, normal));

        private bool ProbeSupport(Character user, float radius, out SurfaceContact hit)
        {
            if (SurfaceMotion.Probe(user, Frame.Up, 1.8f, out hit, previous: Frame)) return true;
            // A single centre ray can miss a panel seam. Confirm actual nearby support
            // within the capsule footprint; never retain traction on a timer in open air.
            Vector2 offset = Frame.Right * Math.Min(radius * 0.5f, 0.1f);
            return SurfaceMotion.Probe(user, Frame.Up, 1.8f, out hit, offset, Frame)
                || SurfaceMotion.Probe(user, Frame.Up, 1.8f, out hit, -offset, Frame);
        }

        internal static Vector2 CornerPosition(Vector2 start, Vector2 end, Vector2 corner, float t)
        {
            Vector2 from = start - corner, to = end - corner;
            float angle = (float)Math.Atan2(from.Y, from.X);
            angle += SurfaceFrame.Wrap((float)Math.Atan2(to.Y, to.X) - angle) * t;
            float radius = MathHelper.Lerp(from.Length(), to.Length(), t);
            return corner + new Vector2((float)Math.Cos(angle), (float)Math.Sin(angle)) * radius;
        }
        private bool TryOuterCorner(Character user, HumanoidAnimController a, int direction)
        {
            Vector2 foot = SurfaceMotion.ProjectToSurface(a.Collider.SimPosition, localPoint, surfaceNormal, Frame.Up);
            Vector2 forward = Frame.Right * direction;
            for (byte code = 1; code <= SurfaceFrame.Count; code++)
            {
                var next = SurfaceFrame.FromCode(code);
                // Convex faces point into the travel direction. Do not wrap through
                // 180 degrees to an unrelated back face of a thin panel.
                if (Vector2.Dot(next.Up, forward) < 0.2f || Vector2.Dot(next.Up, Frame.Up) < -0.87f) continue;
                Vector2 origin = foot + forward * 0.45f - Frame.Up * 0.3f + next.Up * 0.35f;
                if (!SurfaceMotion.Probe(user, next.Up, 1.2f, out var hit, origin - a.Collider.SimPosition)) continue;
                float cross = surfaceNormal.X * hit.Normal.Y - surfaceNormal.Y * hit.Normal.X;
                if (Math.Abs(cross) < 0.2f) continue;
                float d0 = Vector2.Dot(surfaceNormal, localPoint), d1 = Vector2.Dot(hit.Normal, hit.Point);
                Vector2 corner = new((d0 * hit.Normal.Y - surfaceNormal.Y * d1) / cross,
                    (surfaceNormal.X * d1 - d0 * hit.Normal.X) / cross);
                if (Vector2.DistanceSquared(corner, foot) > 0.36f || Vector2.DistanceSquared(corner, hit.Point) > 0.64f) continue;
                if (Enter(a, hit, corner: corner)) return true;
            }
            return false;
        }

        internal void Pose(HumanoidAnimController a)
        {
            var p = a.CurrentGroundedParams;
            var torso = a.GetLimb(LimbType.Torso);
            if (p == null || torso == null || torso.IsSevered) return;
            UpdateFacing(a);
            bool changingFacing = a.TargetDir != a.Direction;
            if (changingFacing) { ReleaseFeet(); SurfaceMotion.Flip(a, PoseFrame); }
            SurfaceMotion.AlignCollider(a, PoseFrame);
            float scale = a.RagdollParams.JointScale;
            Vector2 hips = a.Collider.SimPosition;
            Vector2 floor = SurfaceMotion.ProjectToSurface(hips, localPoint, surfaceNormal, Frame.Up);
            float support = MathHelper.Clamp(p.GetUpForce / Math.Max(scale, 0.1f), 0, 1);
            float lift = Math.Abs(gaitSpeed) > 0.05f ? (float)Math.Sin(phase * a.Dir * p.StepLiftFrequency
                + MathHelper.Pi * p.StepLiftOffset) * p.StepLiftAmount / 100f : 0;
            var waist = a.GetLimb(LimbType.Waist);
            if (waist != null) SetSupport(waist, BlendPosition(hips, waist.SimPosition + Frame.Right * speed * 0.06f, 0), support);
            Vector2 torsoTarget = floor + Frame.World(new Vector2(speed * a.TorsoLeanAmount,
                (a.TorsoPosition ?? 0.8f * scale) + lift));
            SetSupport(torso, BlendPosition(hips, torsoTarget, 1), support);
            torso.body.SmoothRotate(BlendAngle(Frame.Angle + (a.TorsoAngle ?? 0) * a.Dir, 1), p.TorsoTorque);
            var head = a.GetLimb(LimbType.Head);
            SetSupport(head, BlendPosition(hips, floor + Frame.World(new Vector2(speed * a.HeadLeanAmount,
                (a.HeadPosition ?? 1.3f * scale) + lift * p.StepLiftHeadMultiplier)), 2), support);
            if (head != null && !head.Disabled) head.body.SmoothRotate(BlendAngle(Frame.Angle + (a.HeadAngle ?? 0) * a.Dir, 2), p.HeadTorque);
            if (head != null && a.Character.IsKeyDown(InputType.Aim)) a.RotateHead(head);
            for (int i = 0; i < 2; i++)
            {
                var foot = a.GetLimb(Feet[i]);
                if (foot == null || foot.Removed || foot.Disabled || foot.IsSevered || !SurfaceMotion.HealthyLeg(a, i))
                { ReleaseFoot(i); continue; }
                int side = i == 0 ? -1 : 1;
                Vector2 step = a.StepSize ?? new Vector2(0.2f, 0.1f) * scale;
                float stride = Math.Abs(gaitSpeed) < 0.05f ? side * step.X * 0.2f : (float)Math.Cos(phase) * step.X * -side;
                float footLift = Math.Abs(gaitSpeed) < 0.05f ? 0 : Math.Max(0, (float)Math.Sin(phase) * -side) * step.Y;
                Vector2 target = SurfaceMotion.ProjectToSurface(floor + Frame.Right * stride, localPoint, surfaceNormal, Frame.Up,
                    Math.Max(foot.body.Radius, 0.02f) + footLift);
                target = BlendPosition(hips, target, i + 3);
                a.MoveLimb(foot, target, p.FootMoveStrength);
                a.FootIK(foot, target, p.LegBendTorque, p.FootTorque, p.FootAngleInRadians);
                var hand = a.GetLimb(i == 0 ? LimbType.LeftHand : LimbType.RightHand);
                var slot = i == 0 ? InvSlotType.LeftHand : InvSlotType.RightHand;
                if (hand == null || hand.Disabled || hand.IsSevered || a.Character.LockHands || a.Character.Inventory?.GetItemInLimbSlot(slot) != null) continue;
                Vector2 local = new(-(float)Math.Cos(phase) * p.HandMoveAmount.X * side,
                    p.HandClampY + Math.Abs((float)Math.Sin(phase)) * p.HandMoveAmount.Y);
                a.HandIK(hand, torso.SimPosition + Frame.World(local + a.HandMoveOffset), p.ArmMoveStrength, p.HandMoveStrength);
            }
            a.levitatingCollider = false;
        }
        private Vector2 BlendPosition(Vector2 hips, Vector2 target, int index)
            => Vector2.Lerp(hips + transitionOffsets[index], target, Blend);
        private float BlendAngle(float target, int index)
            => transitionAngles[index] + SurfaceFrame.Wrap(target - transitionAngles[index]) * Blend;
        private static void SetSupport(Limb limb, Vector2 target, float strength)
        {
            if (limb == null || limb.Disabled || limb.IsSevered) return;
            limb.PullJointEnabled = true; limb.PullJointWorldAnchorB = Vector2.Lerp(limb.SimPosition, target, strength);
        }

        internal void BeforePhysics(HumanoidAnimController a)
        {
            if (Active && GameMain.World.Gravity.LengthSquared() <= 0.01f
                && !MagneticBoots.NeedsFootAnchors(a.Character)) a.levitatingCollider = false;
        }
        internal void AfterPhysics(HumanoidAnimController a)
        {
            if (Drifting && GameMain.World.Gravity.LengthSquared() <= 0.01f && !MagneticBoots.NeedsFootAnchors(a.Character))
            { SurfaceMotion.AlignCollider(a, PoseFrame); a.onGround = false; return; }
            if (!Active || GameMain.World.Gravity.LengthSquared() > 0.01f || MagneticBoots.NeedsFootAnchors(a.Character)) return;
            a.onGround = true; a.floorNormal = surfaceNormal; a.Stairs = null;
            SurfaceMotion.AlignCollider(a, PoseFrame);
            if (!SurfaceMotion.Simulate(a.Character)) return;
            Vector2 gravity = -surfaceNormal * 9.82f;
            SurfaceMotion.Bodies(a, b =>
            {
                // Its velocity is already controlled by the surface/transition servo.
                // Adding support gravity here creates a permanent positioning error,
                // and used to make every attachment time out and restart.
                if (b == a.Collider) return;
                var body = b.FarseerBody;
                if (!body.IgnoreGravity) body.ApplyForce((gravity - GameMain.World.Gravity) * body.Mass * body.GravityScale);
            });
        }
        internal void UpdateFacing(HumanoidAnimController a)
        {
            if (turning) { a.TargetDir = a.Direction; return; }
            if (a.Character.IsRemotelyControlled) return;
            float aim = Vector2.Dot(ConvertUnits.ToSimUnits(a.Character.CursorPosition) - a.Collider.SimPosition, Frame.Right);
            if (Math.Abs(aim) > 0.25f) a.TargetDir = aim > 0 ? Direction.Right : Direction.Left;
        }
    }
}
