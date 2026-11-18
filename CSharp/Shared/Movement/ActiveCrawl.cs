using System;
using System.Collections.Generic;
using Barotrauma;
using Barotrauma.LuaCs;
using HarmonyLib;
using System.Reflection;
using System.Reflection.Emit;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    public sealed class ActiveCrawl : IAssemblyPlugin
    {
        private Harmony harmony;
        private static readonly Identifier Id = "aic_active_crawl".ToIdentifier();
        private static readonly Identifier KneelId = "aic_active_kneel".ToIdentifier();
        private sealed class InputState { internal bool Up, Down; internal float Phase, DeltaTime, Transition; internal int PoseLevel; internal Vector2 Origin; internal readonly Dictionary<Limb, Vector2> Starts = new(); }
        private static readonly Dictionary<Character, InputState> inputs = new();
        private static bool Authority => GameMain.NetworkMember?.IsClient != true;
        private static bool Prone(Character c) => !UpperBodyOnly(c)
            && (Level(c) == 2 || LowPostureCollider.Suppressed(c))
            && FoehnSlide.Equipped(c)?.Sliding != true && FoehnCharge.Equipped(c)?.Dashing != true
            && FoehnJetJump.Equipped(c)?.Flying != true && MagneticBoots.Get(c)?.WallWalk.Active != true;
        internal static bool IsCrawling(Character c) =>
            Level(c) > 0;
        internal static bool UpperBodyOnly(Character c) => c != null && !c.Removed
            && c.SpeciesName == "aic_exsequent_frame_hlf01".ToIdentifier()
            && c.AnimController?.GetLimb(LimbType.Torso) is Limb torso && !torso.IsSevered
            && (c.AnimController.GetLimb(LimbType.Waist) is not Limb waist || waist.IsSevered);
        internal static int Level(Character c) => UpperBodyOnly(c) ? 1
            : (c?.CharacterHealth?.GetAffliction(Id)?.Strength ?? 0) > 0 ? 2
            : (c?.CharacterHealth?.GetAffliction(KneelId)?.Strength ?? 0) > 0 ? 1 : 0;
        private static bool Valid(Character c) => MovementState.ActiveOnLand(c)
            && c.AnimController is HumanoidAnimController a && (a.CanWalk || UpperBodyOnly(c))
            && a.TryGetCollider(1, out var small) && small != null
            && !HoverBike.Riding(c) && !HoverJetpack.Flying(c) && !MovementState.SelectingLadder(c);
        private static void Set(Character c, int level)
        {
            if (Level(c) == level) return;
            c.CharacterHealth.ReduceAfflictionOnAllLimbs(Id, float.MaxValue);
            c.CharacterHealth.ReduceAfflictionOnAllLimbs(KneelId, float.MaxValue);
            if (level > 0)
            {
                if (!AfflictionPrefab.Prefabs.TryGet(level == 2 ? Id : KneelId, out var prefab)) return;
                c.CharacterHealth.ApplyAffliction(null, prefab.Instantiate(1));
            }
            c.HealthUpdateInterval = 0;
#if SERVER
            GameMain.Server?.CreateEntityEvent(c, new Character.CharacterStatusEventData(forceAfflictionData: true, forceLimbSeveringData: false, disableSeverEffects: false));
#endif
        }
        internal static void SetAILevel(Character c, int level)
        {
            if (Authority && c?.IsAIControlled == true && !c.Removed && c.CharacterHealth != null
                && (level == 0 || Valid(c))) Set(c, level);
        }
        private static void Input(Character c, bool blocked)
        {
            if (!Authority || c == null || c.Removed) return;
            if (UpperBodyOnly(c)) return;
            if (!inputs.TryGetValue(c, out var state)) inputs[c] = state = new InputState();
            bool crouch = c.IsKeyDown(InputType.Crouch);
            bool up = crouch && c.IsKeyDown(InputType.Up), down = crouch && c.IsKeyDown(InputType.Down);
            bool enter = down && !state.Down, leave = up && !state.Up;
            state.Up = up; state.Down = down;
            if (blocked || !c.AllowInput || !Valid(c) || HumanJumpClimb.Controlling(c)) return;
            if (!c.IsKeyDown(InputType.Crouch)) return;
            if (leave) Set(c, Math.Max(0, Level(c) - 1));
            else if (enter && !up && c.AnimController.OnGround
                && FoehnSlide.Equipped(c)?.Sliding != true
                && FoehnJetJump.Equipped(c)?.Flying != true) Set(c, Math.Min(2, Level(c) + 1));
        }
#if CLIENT
        private static void LocalInput(Character __instance)
        {
            if (__instance != Character.Controlled) return;
            bool blocked = Character.DisableControls || Screen.Selected != GameMain.GameScreen
                || GUI.InputBlockingMenuOpen || GUI.PauseMenuOpen || GameSession.IsTabMenuOpen
                || GUI.KeyboardDispatcher.Subscriber != null;
            Input(__instance, blocked);
            if (!Authority && blocked && __instance.IsKeyDown(InputType.Crouch))
            {
                __instance.ClearInput(InputType.Up);
                __instance.ClearInput(InputType.Down);
            }
        }
#endif
#if SERVER
        private static void RemoteInput(Character __instance)
        {
            if (__instance.IsRemotePlayer && !__instance.AnimController.Frozen) Input(__instance, false);
        }
#endif
        private static void Update(Character __instance)
        {
            if (Authority && IsCrawling(__instance) && !Valid(__instance)) Set(__instance, 0);
        }
        private static void AnimationStep(HumanoidAnimController __instance, float deltaTime)
        {
            var c = __instance.Character;
            if (!IsCrawling(c) && !Prone(c) && !inputs.ContainsKey(c)) return;
            if (!inputs.TryGetValue(c, out var state)) inputs[c] = state = new InputState();
            state.DeltaTime = MathHelper.Clamp(deltaTime, 0, 0.1f);
            int level = Prone(c) ? 2 : Level(c);
            if (state.PoseLevel != level)
            {
                state.PoseLevel = level; state.Transition = 0; state.Starts.Clear();
                state.Origin = __instance.Collider.SimPosition;
                foreach (var limb in __instance.Limbs)
                    if (!limb.Removed && !limb.IsSevered) state.Starts[limb] = limb.SimPosition;
            }
            else state.Transition += state.DeltaTime;
        }
        private static void Speed(AnimController __instance, ref float __result)
        {
            if (IsCrawling(__instance.Character) && Valid(__instance.Character))
                __result = __instance.GetSpeed(AnimationType.Walk) * (UpperBodyOnly(__instance.Character)
                    ? 0.8f * FreeArms(__instance.Character) / 2f : Level(__instance.Character) == 1 ? 0.8f : 0.6f);
        }
        private static int FreeArms(Character c)
        {
            int count = 0;
            for (int i = 0; i < 2; i++)
            {
                var hand = c.AnimController.GetLimb(i == 0 ? LimbType.LeftHand : LimbType.RightHand);
                var forearm = c.AnimController.GetLimb(i == 0 ? LimbType.LeftForearm : LimbType.RightForearm);
                if (hand?.body != null && !hand.IsSevered && !hand.Disabled
                    && forearm != null && !forearm.IsSevered
                    && c.Inventory?.GetItemInLimbSlot(i == 0 ? InvSlotType.LeftHand : InvSlotType.RightHand) == null) count++;
            }
            return count;
        }
        private static void UpperBodyPose(HumanoidAnimController __instance)
        {
            if (!__instance.Frozen && UpperBodyOnly(__instance.Character)) CrawlPose(__instance);
        }
        private static void StandingCrawlPose(HumanoidAnimController __instance)
        {
            if (!UpperBodyOnly(__instance.Character)) CrawlPose(__instance);
        }
        private static void CrawlPose(HumanoidAnimController __instance)
        {
            var a = __instance;
            var c = a.Character;
            if (Level(c) != 1 || !Valid(c) || !a.OnGround) return;
            bool upperOnly = UpperBodyOnly(c);
            if (!inputs.TryGetValue(c, out var state)) inputs[c] = state = new InputState();
            float scale = MathHelper.Clamp(a.RagdollParams.JointScale / 0.5f, 0.5f, 2), dir = a.Dir;
            float movement = MathHelper.Clamp(Math.Abs(a.TargetMovement.X), 0, 1);
            if (upperOnly && FreeArms(c) == 0) movement = 0;
            state.Phase += state.DeltaTime * movement * 7;
            Vector2 floor = a.GetColliderBottom();
            float blend = MathHelper.SmoothStep(0, 1, MathHelper.Clamp(state.Transition / 0.45f, 0, 1));
            // Keep the existing foot support underneath the body during the change.
            var leftFoot = a.GetLimb(LimbType.LeftFoot);
            var rightFoot = a.GetLimb(LimbType.RightFoot);
            if (!upperOnly && leftFoot != null && rightFoot != null && state.Starts.TryGetValue(leftFoot, out var lf)
                && state.Starts.TryGetValue(rightFoot, out var rf))
            {
                float supportX = (lf.X + rf.X) * 0.5f + dir * 0.45f * scale;
                floor.X = MathHelper.Lerp(supportX + a.Collider.SimPosition.X - state.Origin.X, floor.X, blend);
            }
            Vector2 hips = floor + new Vector2(-dir * 0.18f, upperOnly ? 0.30f : 0.53f) * scale;
            Vector2 torso = hips + new Vector2(dir * 0.30f, 0.08f) * scale;
            if (!upperOnly) CrawlLimb(a, state, a.GetLimb(LimbType.Waist), hips, -dir * 1.1f);
            CrawlLimb(a, state, a.GetLimb(LimbType.Torso), torso, -dir * 1.3f);
            CrawlLimb(a, state, a.GetLimb(LimbType.Head), torso + new Vector2(dir * 0.31f, 0.15f) * scale, -dir * 0.25f);
            for (int i = 0; i < 2; i++)
            {
                float cycle = state.Phase + i * MathHelper.Pi;
                float stride = (float)Math.Cos(cycle) * 0.15f * movement;
                float lift = Math.Max(0, (float)Math.Sin(cycle)) * 0.09f * movement;
                Vector2 knee = floor + new Vector2(dir * (-0.15f + stride), 0.16f + lift) * scale;
                Vector2 foot = knee + new Vector2(-dir * 0.30f, -0.05f) * scale;
                if (!upperOnly)
                {
                    CrawlSegment(a, state, a.GetLimb(i == 0 ? LimbType.LeftThigh : LimbType.RightThigh), hips, knee);
                    CrawlSegment(a, state, a.GetLimb(i == 0 ? LimbType.LeftLeg : LimbType.RightLeg), knee, foot);
                    CrawlLimb(a, state, a.GetLimb(i == 0 ? LimbType.LeftFoot : LimbType.RightFoot), foot, dir * 0.9f);
                }
                var slot = i == 0 ? InvSlotType.LeftHand : InvSlotType.RightHand;
                if (c.Inventory?.GetItemInLimbSlot(slot) != null) continue;
                Vector2 shoulder = torso + new Vector2(dir * 0.15f, 0.04f) * scale;
                Vector2 palm = floor + new Vector2(dir * (0.48f - stride), 0.09f + lift) * scale;
                Vector2 elbow = (shoulder + palm) * 0.5f + new Vector2(-dir * 0.12f, 0.02f) * scale;
                CrawlSegment(a, state, a.GetLimb(i == 0 ? LimbType.LeftArm : LimbType.RightArm), shoulder, elbow);
                CrawlSegment(a, state, a.GetLimb(i == 0 ? LimbType.LeftForearm : LimbType.RightForearm), elbow, palm);
                CrawlLimb(a, state, a.GetLimb(i == 0 ? LimbType.LeftHand : LimbType.RightHand), palm, 0);
            }
        }
        private static void CrawlSegment(HumanoidAnimController a, InputState state, Limb limb, Vector2 start, Vector2 end)
            => CrawlLimb(a, state, limb, (start + end) * 0.5f, (float)Math.Atan2(end.Y - start.Y, end.X - start.X) + MathHelper.PiOver2);
        private static void CrawlLimb(HumanoidAnimController a, InputState state, Limb limb, Vector2 target, float angle)
        {
            if (limb?.body == null || limb.IsSevered || limb.Disabled) return;
            float blend = MathHelper.SmoothStep(0, 1, MathHelper.Clamp(state.Transition / 0.45f, 0, 1));
            if (state.Starts.TryGetValue(limb, out var start))
                target = Vector2.Lerp(start + new Vector2(a.Collider.SimPosition.X - state.Origin.X, 0), target, blend);
            // Return to the original magnetic-wall style position controller.
            // Keep native force accumulation and joint ownership intact.
            if (limb.PullJointEnabled) limb.PullJointWorldAnchorB = target;
            limb.body.MoveToPos(target, 8);
            limb.body.SmoothRotate(limb.body.Rotation + MathUtils.GetShortestAngle(limb.body.Rotation, angle) * blend,
                Math.Max(1, limb.Mass) * 15);
        }
        private static void Remove(Character __instance)
        {
            inputs.Remove(__instance);
        }
        // Keep the crawling IK branch at rest. Native crouch idle pulls the feet
        // under the body with a hard-coded leg torque of 100, regardless of XML.
        // Alter only the animation branch predicate, never TargetMovement/velocity.
        private static bool UseCrouchIdle(bool stationary, HumanoidAnimController a)
            => stationary && !((IsCrawling(a.Character) || Prone(a.Character)) && Valid(a.Character));
        internal static Vector2 ProneFootTarget(Vector2 hips, Vector2 floor, float dir, float scale,
            float phase, float movement, bool left)
        {
            float cycle = phase + (left ? 0 : MathHelper.Pi);
            return new Vector2(hips.X - dir * (0.72f + (float)Math.Cos(cycle) * 0.07f * movement) * scale,
                floor.Y + (0.06f + Math.Max(0, (float)Math.Sin(cycle)) * 0.05f * movement) * scale);
        }
        private static void ProneFeet(Ragdoll __instance, Limb __0, ref Vector2 __1)
        {
            if (__instance is not HumanoidAnimController a) return;
            if (__0 == null || (__0.type != LimbType.LeftFoot && __0.type != LimbType.RightFoot)
                || __0.IsSevered || __0.Disabled || a.Frozen || !a.OnGround || !Prone(a.Character) || !Valid(a.Character)) return;
            var hips = a.GetLimb(LimbType.Waist) ?? a.GetLimb(LimbType.Torso);
            if (hips == null || hips.IsSevered) return;
            float scale = MathHelper.Clamp(a.RagdollParams.JointScale / 0.5f, 0.5f, 2);
            var target = ProneFootTarget(hips.SimPosition, a.GetColliderBottom(), a.Dir, scale,
                a.WalkPos, MathHelper.Clamp(Math.Abs(a.TargetMovement.X), 0, 1), __0.type == LimbType.LeftFoot);
            if (inputs.TryGetValue(a.Character, out var state) && state.Starts.TryGetValue(__0, out var start))
            {
                float blend = MathHelper.SmoothStep(0, 1, MathHelper.Clamp(state.Transition / 0.45f, 0, 1));
                target = Vector2.Lerp(start + new Vector2(a.Collider.SimPosition.X - state.Origin.X, 0), target, blend);
            }
            __1 = target;
        }
        private static IEnumerable<CodeInstruction> Standing(IEnumerable<CodeInstruction> instructions)
        {
            int matches = 0;
            foreach (var instruction in instructions)
            {
                yield return instruction;
                if (instruction.operand is MethodInfo method && method.DeclaringType == typeof(MathUtils)
                    && method.Name == nameof(MathUtils.NearlyEqual))
                {
                    matches++;
                    yield return new CodeInstruction(OpCodes.Ldarg_0);
                    yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(ActiveCrawl), nameof(UseCrouchIdle)));
                }
            }
            if (matches != 1) throw new InvalidOperationException("ActiveCrawl: native standing animation predicate changed.");
        }
        private static void Clear()
        {
            inputs.Clear();
        }
        public void Initialize()
        {
            harmony = new Harmony("aic.activecrawl");
            try
            {
#if CLIENT
                harmony.Patch(AccessTools.Method(typeof(Character), "ControlLocalPlayer", new[] { typeof(float), typeof(Camera), typeof(bool) }), postfix: new HarmonyMethod(typeof(ActiveCrawl), nameof(LocalInput)));
#endif
#if SERVER
                harmony.Patch(AccessTools.Method(typeof(Character), "UpdateNetInput", Type.EmptyTypes), postfix: new HarmonyMethod(typeof(ActiveCrawl), nameof(RemoteInput)));
#endif
                harmony.Patch(AccessTools.Method(typeof(Character), "Update", new[] { typeof(float), typeof(Camera) }), postfix: new HarmonyMethod(typeof(ActiveCrawl), nameof(Update)));
                harmony.Patch(AccessTools.Method(typeof(HumanoidAnimController), "UpdateAnim"),
                    prefix: new HarmonyMethod(typeof(ActiveCrawl), nameof(AnimationStep)) { priority = Priority.First },
                    postfix: new HarmonyMethod(typeof(ActiveCrawl), nameof(UpperBodyPose)) { priority = Priority.Last });
                harmony.Patch(AccessTools.Method(typeof(AnimController), "GetCurrentSpeed"), postfix: new HarmonyMethod(typeof(ActiveCrawl), nameof(Speed)) { priority = Priority.Last });
                harmony.Patch(AccessTools.Method(typeof(HumanoidAnimController), "UpdateStanding"),
                    postfix: new HarmonyMethod(typeof(ActiveCrawl), nameof(StandingCrawlPose)),
                    transpiler: new HarmonyMethod(typeof(ActiveCrawl), nameof(Standing)));
                // Both the translation target and leg IK must agree; changing only
                // one leaves the other pulling a foot across the prone torso.
                harmony.Patch(AccessTools.Method(typeof(Ragdoll), "MoveLimb"),
                    prefix: new HarmonyMethod(typeof(ActiveCrawl), nameof(ProneFeet)));
                harmony.Patch(AccessTools.Method(typeof(HumanoidAnimController), "FootIK"),
                    prefix: new HarmonyMethod(typeof(ActiveCrawl), nameof(ProneFeet)));
                harmony.Patch(AccessTools.Method(typeof(Character), "Remove", Type.EmptyTypes), prefix: new HarmonyMethod(typeof(ActiveCrawl), nameof(Remove)));
                harmony.Patch(AccessTools.Method(typeof(GameSession), "EndRound"), prefix: new HarmonyMethod(typeof(ActiveCrawl), nameof(Clear)));
            }
            catch { harmony.UnpatchSelf(); throw; }
        }
        public void Dispose() { harmony?.UnpatchSelf(); Clear(); }
        public void PreInitPatching() { }
        public void OnLoadCompleted() { }
    }
}
