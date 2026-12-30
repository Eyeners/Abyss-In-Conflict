using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.LuaCs;
using FarseerPhysics.Dynamics.Joints;
using HarmonyLib;
using Microsoft.Xna.Framework;
using MeleeWeapon = Barotrauma.Items.Components.MeleeWeapon;
using Throwable = Barotrauma.Items.Components.Throwable;
#if CLIENT
using Barotrauma.Particles;
using Microsoft.Xna.Framework.Graphics;
#endif

namespace AIC.Components
{
    /// <summary>
    /// Adds limb-local cryostasis and a separate thermal severance state.
    /// The native damage and severing calls remain the source of truth.
    /// </summary>
    public sealed partial class LimbCryostasis : IAssemblyPlugin
    {
        private static readonly Identifier Freeze = "aic_limb_freeze".ToIdentifier();
        private static readonly Identifier Incineration = "aic_incineration".ToIdentifier();
        private static float freezeSeverStartStrength = 25.0f;
        private static float freezeSeverEndStrength = 75.0f;
        private static float freezeSeverMinProbability = 0.15f;
        private static float freezeSeverMaxProbability = 0.95f;
        private static float freezeSeverMinThresholdMultiplier = 1.0f;
        private static float freezeSeverMaxThresholdMultiplier = 0.25f;
        private static float freezeSlowStartStrength = 25.0f;
        private static float freezeSlowFullStrength = 75.0f;
        private static float incinerationSeverThreshold = 99.0f;
        private static float freezeJointLockThreshold = 75.0f;
        private static float freezeDisableThreshold = 75.0f;
        private static float maxAimWobble = MathHelper.ToRadians(8f);
        private static float minMeleeSpeed = 0.55f;
        private static readonly Func<AnimController, float> AimClock =
            AccessTools.MethodDelegate<Func<AnimController, float>>(AccessTools.Method(typeof(AnimController), "GetAimWobbleTime"));
        private static readonly System.Reflection.MethodInfo EndSwing = AccessTools.Method(typeof(MeleeWeapon), "EndHit");
        private const string FrozenFragmentVisualIdentifier = "aic_limb_freeze_fragment_visual";

        private Harmony harmony;
        private static ConditionalWeakTable<Character, HashSet<Limb>> thermalQueued = new();
        private static ConditionalWeakTable<Character, Dictionary<Limb, double>> thermalRetryAt = new();
        private static ConditionalWeakTable<Character, Dictionary<LimbJoint, JointLockState>> lockedJoints = new();
        private static ConditionalWeakTable<Character, HashSet<Limb>> destroyedParts = new();
#if CLIENT
        private static ConditionalWeakTable<Character, Dictionary<Limb, LimbMaskState>> limbMasks = new();
        private static ParticleEmitter frozenFragmentEmitter;
        private static readonly Dictionary<(Texture2D Texture, Rectangle Source), byte[]> sourceAlpha = new();
        private static readonly HashSet<Texture2D> maskTextures = new();
        private static readonly AccessTools.FieldRef<Sprite, Vector2> SpriteOffset =
            AccessTools.FieldRefAccess<Sprite, Vector2>("offset");
#endif

        private sealed class JointLockState
        {
            private const float AngleTolerance = 0.035f;
            private readonly RevoluteJoint hinge;
            private readonly bool limitEnabled;
            private readonly float lower, upper, direction;
            internal bool Active;

            internal JointLockState(LimbJoint joint)
            {
                hinge = joint.revoluteJoint;
                limitEnabled = joint.LimitEnabled;
                lower = joint.LowerLimit;
                upper = joint.UpperLimit;
                direction = joint.Dir;
                // LimbJoint.Flip mirrors live limits. Set them only on entering the lock.
                float angle = joint.JointAngle;
                hinge.SetLimits(angle - AngleTolerance, angle + AngleTolerance);
                joint.LimitEnabled = true;
            }

            internal bool Matches(LimbJoint joint) => joint.revoluteJoint == hinge;

            internal void Restore(LimbJoint joint)
            {
                if (!Matches(joint)) return;
                if (joint.Dir == direction) hinge.SetLimits(lower, upper);
                else hinge.SetLimits(-upper, -lower);
                joint.LimitEnabled = limitEnabled;
            }
        }

#if CLIENT
        private sealed class ThermalImpact
        {
            internal Vector2 NormalizedCenter;
            internal double Born;
            internal bool IsFallback;
        }

        // Coordinates are in the unflipped limb's pixel space. World motion and
        // turning should never require a new readback of the clothing textures.
        private readonly record struct MaskLayer(Texture2D Texture, Rectangle Source, Vector2 Origin,
            float Scale, float Rotation, byte Opacity);

        private sealed class LimbMaskState
        {
            internal readonly List<MaskLayer> Layers = new();
            internal readonly List<ThermalImpact> Impacts = new();
            internal int LayerCount;
            internal float FrontDepth;
            internal bool HasOwnDepth;
            internal bool Dirty;
            internal float Freeze;
            internal Vector2 BaseOrigin;
            internal Point BaseSize;
            internal Rectangle Bounds;
            internal byte[] Alpha;
            internal Texture2D Frost, Heat;
            internal Color[] Pixels;
            internal double LastUpdate = double.NegativeInfinity;

            internal void Record(MaskLayer layer, float depth, bool ownDepth)
            {
                // An accessory sorted against a different limb (e.g. a backpack
                // sorted against the waist) must not move the entire torso mask.
                if (LayerCount == 0 || (ownDepth && !HasOwnDepth))
                {
                    FrontDepth = depth;
                    HasOwnDepth = ownDepth;
                }
                else if (ownDepth == HasOwnDepth) FrontDepth = Math.Min(FrontDepth, depth);
                if (LayerCount == Layers.Count)
                {
                    Layers.Add(layer);
                    Dirty = true;
                }
                else if (Layers[LayerCount] != layer)
                {
                    Layers[LayerCount] = layer;
                    Dirty = true;
                }
                LayerCount++;
            }
        }
#endif

        public void Initialize()
        {
            harmony = new Harmony("aic.limb.cryostasis");
            var severByDamage = AccessTools.Method(typeof(Character), "TrySeverLimbJointsByDamage",
                new[] { typeof(Limb), typeof(float), typeof(AttackResult), typeof(bool), typeof(Character), typeof(float) });
            if (severByDamage != null)
                harmony.Patch(severByDamage, prefix: new HarmonyMethod(typeof(LimbCryostasis), nameof(BeforeTrySeverByDamage)));

            harmony.Patch(AccessTools.Method(typeof(Character), nameof(Character.TrySeverLimbJoints),
                new[] { typeof(Limb), typeof(float), typeof(float), typeof(bool), typeof(bool), typeof(Character) }),
                prefix: new HarmonyMethod(typeof(LimbCryostasis), nameof(AdjustFrozenHit)));

            var update = AccessTools.Method(typeof(Character), "Update", new[] { typeof(float), typeof(Camera) });
            if (update != null)
                harmony.Patch(update, postfix: new HarmonyMethod(typeof(LimbCryostasis), nameof(AfterCharacterUpdate)));

            var severJoint = AccessTools.Method(typeof(Ragdoll), "SeverLimbJoint");
            if (severJoint != null)
                harmony.Patch(severJoint,
                    postfix: new HarmonyMethod(typeof(LimbCryostasis), nameof(AfterSeverLimbJoint)),
                    transpiler: new HarmonyMethod(typeof(LimbCryostasis), nameof(FilterBloodVisuals)));

            harmony.Patch(AccessTools.Method(typeof(Limb), nameof(Limb.AddDamage),
                new[] { typeof(Vector2), typeof(IEnumerable<Affliction>), typeof(bool), typeof(float), typeof(float), typeof(Character) }),
                transpiler: new HarmonyMethod(typeof(LimbCryostasis), nameof(FilterBloodVisuals)));

            var revive = AccessTools.Method(typeof(Character), "Revive", new[] { typeof(bool), typeof(bool) });
            if (revive != null)
                harmony.Patch(revive, postfix: new HarmonyMethod(typeof(LimbCryostasis), nameof(AfterRevive)));

            var canMove = AccessTools.PropertyGetter(typeof(Character), nameof(Character.CanMove));
            if (canMove != null)
                harmony.Patch(canMove, postfix: new HarmonyMethod(typeof(LimbCryostasis), nameof(AfterCanMove)));
            PatchFrozenActions(harmony);
            PatchFrozenLanding(harmony);
            PatchFrozenProgression(harmony);

            var disabled = AccessTools.PropertyGetter(typeof(Limb), nameof(Limb.Disabled));
            if (disabled != null)
                harmony.Patch(disabled, postfix: new HarmonyMethod(typeof(LimbCryostasis), nameof(AfterLimbDisabled)));

            harmony.Patch(AccessTools.Method(typeof(Ragdoll), nameof(Ragdoll.HasFunctionalLimb)),
                postfix: new HarmonyMethod(typeof(LimbCryostasis), nameof(AfterFunctionalLimb)));
            harmony.Patch(AccessTools.PropertyGetter(typeof(Character), nameof(Character.BothHandsDisabled)),
                postfix: new HarmonyMethod(typeof(LimbCryostasis), nameof(AfterBothHandsDisabled)));
            // The local function suffix changes between client and server builds.
            var climbingLimb = AccessTools.GetDeclaredMethods(typeof(AnimController)).FirstOrDefault(m =>
                m.Name.StartsWith("<UpdateClimbing>g__GetClimbingLimb|", StringComparison.Ordinal) && m.ReturnType == typeof(Limb));
            if (climbingLimb != null)
                harmony.Patch(climbingLimb, postfix: new HarmonyMethod(typeof(LimbCryostasis), nameof(AfterClimbingLimb)));
            var use = new HarmonyMethod(typeof(LimbCryostasis), nameof(AllowHeldUse)) { priority = Priority.First };
            harmony.Patch(AccessTools.Method(typeof(Item), nameof(Item.Use)), prefix: use);
            harmony.Patch(AccessTools.Method(typeof(Item), nameof(Item.SecondaryUse)), prefix: use);
            harmony.Patch(AccessTools.Method(typeof(AnimController), "DoHoldItem"),
                prefix: new HarmonyMethod(typeof(LimbCryostasis), nameof(HoldFrozenGrip)) { priority = Priority.Last });
            harmony.Patch(AccessTools.Method(typeof(AnimController), "GetAimWobble"),
                postfix: new HarmonyMethod(typeof(LimbCryostasis), nameof(AfterAimWobble)));
            harmony.Patch(AccessTools.Method(typeof(MeleeWeapon), nameof(MeleeWeapon.Update)),
                prefix: new HarmonyMethod(typeof(LimbCryostasis), nameof(StopFrozenSwing)),
                transpiler: new HarmonyMethod(typeof(LimbCryostasis), nameof(ScaleSwingMotion)));
            harmony.Patch(AccessTools.Method(typeof(Throwable), nameof(Throwable.Update)),
                transpiler: new HarmonyMethod(typeof(LimbCryostasis), nameof(FilterThrowInput)));

#if CLIENT
            harmony.Patch(AccessTools.Method(typeof(Ragdoll), "SeverLimbJointProjSpecific"),
                prefix: new HarmonyMethod(typeof(LimbCryostasis), nameof(BeforeSeverVisuals)));
            harmony.Patch(AccessTools.Method(typeof(Limb), "AddDamageProjSpecific"),
                transpiler: new HarmonyMethod(typeof(LimbCryostasis), nameof(FilterBloodVisuals)));
            harmony.Patch(AccessTools.Method(typeof(CharacterHealth), "UpdateBleedingProjSpecific"),
                prefix: new HarmonyMethod(typeof(LimbCryostasis), nameof(UpdateBleedingVisuals)));

            var draw = AccessTools.Method(typeof(Limb), "Draw",
                new[] { typeof(SpriteBatch), typeof(Camera), typeof(Color?), typeof(bool) });
            if (draw != null)
            {
                harmony.Patch(draw,
                    prefix: new HarmonyMethod(typeof(LimbCryostasis), nameof(BeforeLimbDraw)),
                    transpiler: new HarmonyMethod(typeof(LimbCryostasis), nameof(CaptureVisibleLayers)),
                    postfix: new HarmonyMethod(typeof(LimbCryostasis), nameof(AfterLimbDraw)));
                harmony.Patch(AccessTools.Method(typeof(Limb), "DrawWearable"),
                    transpiler: new HarmonyMethod(typeof(LimbCryostasis), nameof(CaptureVisibleLayers)));
            }
            var remove = AccessTools.Method(typeof(Character), "Remove", Type.EmptyTypes);
            if (remove != null)
                harmony.Patch(remove, postfix: new HarmonyMethod(typeof(LimbCryostasis), nameof(AfterCharacterRemoved)));
            harmony.Patch(AccessTools.Method(typeof(Attack), "DoDamageToLimb"),
                postfix: new HarmonyMethod(typeof(LimbCryostasis), nameof(AfterDamageToLimb)));
            var applyDamage = AccessTools.Method(typeof(CharacterHealth), "ApplyDamage",
                new[] { typeof(Limb), typeof(AttackResult), typeof(bool), typeof(bool) });
            if (applyDamage != null)
                harmony.Patch(applyDamage, postfix: new HarmonyMethod(typeof(LimbCryostasis), nameof(AfterApplyDamage)));
#endif
        }

        public void PreInitPatching() { }
        public void OnLoadCompleted()
        {
            if (AfflictionPrefab.Prefabs.TryGet(Freeze, out var freezePrefab))
            {
                var config = freezePrefab.configElement;
                var stages = config.Elements()
                    .Where(element => element.Name.LocalName.Equals("Effect", StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                if (stages.Length >= 3)
                {
                    var gradualStage = stages[1];
                    var lockedStage = stages[2];
                    freezeSeverStartStrength = ReadConfigFloat(gradualStage, "minstrength", 25.0f, 0.0f, 99.0f);
                    freezeSeverEndStrength = ReadConfigFloat(gradualStage, "maxstrength", 75.0f,
                        freezeSeverStartStrength + 1.0f, 1000.0f);
                    freezeSeverMinProbability = ReadConfigFloat(gradualStage, "minfractureprobability", 0.15f, 0.0f, 1.0f);
                    freezeSeverMaxProbability = ReadConfigFloat(gradualStage, "maxfractureprobability", 0.95f, 0.0f, 1.0f);
                    freezeSeverMinThresholdMultiplier = ReadConfigFloat(gradualStage, "fracturethresholdstart", 1.0f, 0.05f, 2.0f);
                    freezeSeverMaxThresholdMultiplier = ReadConfigFloat(gradualStage, "fracturethresholdfull", 0.25f, 0.05f, 2.0f);
                    freezeSlowStartStrength = freezeSeverStartStrength;
                    freezeSlowFullStrength = freezeSeverEndStrength;
                    maxAimWobble = MathHelper.ToRadians(ReadConfigFloat(gradualStage, "maxaimwobbledegrees", 8f, 0f, 90f));
                    minMeleeSpeed = ReadConfigFloat(gradualStage, "minmeleespeed", 0.55f, 0.05f, 1f);
                    freezeJointLockThreshold = ReadConfigFloat(lockedStage, "jointlockthreshold", 75.0f, 1.0f, 1000.0f);
                    freezeDisableThreshold = ReadConfigFloat(lockedStage, "minstrength", freezeJointLockThreshold, 1.0f, 1000.0f);
                    ConfigureFrozenActions(gradualStage);
                    ConfigureFrozenLanding(lockedStage);
                    ConfigureFrozenProgression(gradualStage);
                }
            }
            if (AfflictionPrefab.Prefabs.TryGet(Incineration, out var incinerationPrefab))
            {
                var stage = incinerationPrefab.configElement.Elements()
                    .FirstOrDefault(element => element.Name.LocalName.Equals("Effect", StringComparison.OrdinalIgnoreCase));
                if (stage != null)
                    incinerationSeverThreshold = ReadConfigFloat(stage, "severthreshold", 99.0f, 1.0f, 1000.0f);
            }
#if CLIENT
            frozenFragmentEmitter = null;
            var prefab = ItemPrefab.Find(null, FrozenFragmentVisualIdentifier.ToIdentifier());
            if (prefab == null) return;
            foreach (var component in prefab.ConfigElement.Elements())
            {
                if (!component.Name.LocalName.Equals("Projectile", StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var element in component.Elements())
                {
                    if (element.Name.LocalName.Equals("ParticleEmitter", StringComparison.OrdinalIgnoreCase))
                    {
                        frozenFragmentEmitter = new ParticleEmitter(element);
                        return;
                    }
                }
            }
#endif
        }

        public void Dispose()
        {
            harmony?.UnpatchSelf();
            thermalQueued = new();
            thermalRetryAt = new();
            foreach (var entry in lockedJoints)
                foreach (var pair in entry.Value) pair.Value.Restore(pair.Key);
            lockedJoints = new();
            destroyedParts = new();
#if CLIENT
            foreach (var texture in maskTextures) texture?.Dispose();
            maskTextures.Clear();
            limbMasks = new();
            sourceAlpha.Clear();
#endif
        }

        private static float ReadConfigFloat(XElement config, string name, float fallback, float minimum, float maximum)
        {
            float value = config.GetAttributeFloat(name, fallback);
            return float.IsFinite(value) ? MathHelper.Clamp(value, minimum, maximum) : fallback;
        }

        private static bool BeforeTrySeverByDamage(AttackResult __2, ref bool __result)
        {
            var afflictions = __2.Afflictions;
            if (afflictions == null || afflictions.Count == 0) return true;
            bool freezeOnly = false;
            foreach (var affliction in afflictions)
            {
                if (affliction == null || affliction.Strength <= 0.0f) continue;
                if (affliction.Prefab.Identifier != Freeze) return true;
                freezeOnly = true;
            }
            if (!freezeOnly) return true;
            __result = false;
            return false;
        }

        // The game has already applied armor and resistances to the actual impact.
        // Change only the target and inputs to its single severance roll.
        private static void AdjustFrozenHit(ref Limb __0, ref float __1, ref float __2, ref bool __4)
        {
            if (!__4 || __2 <= 0.0f || !float.IsFinite(__2) || __0?.character == null || __0.IsSevered
                || GameMain.NetworkMember?.IsClient == true) return;
            float freeze = FreezeStrength(__0.character, __0);
            if (freeze < freezeSeverStartStrength) return;
            var target = SelectBreakTarget(__0);
            if (target == null) return;
            float stage = FreezeStage(freeze, freezeSeverStartStrength, freezeSeverEndStrength);
            float threshold = MathHelper.Lerp(freezeSeverMinThresholdMultiplier, freezeSeverMaxThresholdMultiplier, stage);
            __0 = target;
            __1 = MathHelper.Lerp(freezeSeverMinProbability, freezeSeverMaxProbability, stage);
            __2 /= threshold;
            __4 = false; // The staged probability already includes the effect of brittleness.
        }

        private static float FreezeStage(float strength, float start, float full)
            => MathHelper.Clamp((strength - start) / Math.Max(1.0f, full - start), 0.0f, 1.0f);

        private static Limb SelectBreakTarget(Limb hit)
        {
            var controller = hit?.character?.AnimController;
            if (controller == null || hit.IsSevered || hit == controller.MainLimb
                || hit.type is LimbType.Torso or LimbType.Waist) return null;
            // Keep the actual neck and the attack's native allowBeheading flag.
            if (hit.type == LimbType.Head) return hit;

            // Human health slots include three physical segments. Only the distal
            // body of the elbow/knee is a valid live target for the native roll.
            if (controller is HumanoidAnimController)
            {
                var type = hit.type switch
                {
                    LimbType.LeftArm or LimbType.LeftHand => LimbType.LeftForearm,
                    LimbType.RightArm or LimbType.RightHand => LimbType.RightForearm,
                    LimbType.LeftThigh or LimbType.LeftFoot => LimbType.LeftLeg,
                    LimbType.RightThigh or LimbType.RightFoot => LimbType.RightLeg,
                    _ => hit.type
                };
                if (type != hit.type)
                {
                    foreach (var joint in hit.GetConnectedJoints())
                    {
                        var adjacent = joint.LimbA == hit ? joint.LimbB : joint.LimbA;
                        if (adjacent?.type == type && adjacent.HealthIndex == hit.HealthIndex && !adjacent.IsSevered)
                            return adjacent;
                    }
                }
            }
            // Creature rigs may share a health slot across unrelated body parts.
            return hit;
        }

        private static void AfterCharacterUpdate(Character __instance, float deltaTime)
        {
            if (__instance == null || __instance.Removed || __instance.AnimController == null
                || __instance.CharacterHealth == null) return;

            if (destroyedParts.TryGetValue(__instance, out var destroyed))
            {
                destroyed.RemoveWhere(static part => part.Removed || !part.IsSevered);
                if (destroyed.Count == 0) destroyedParts.Remove(__instance);
            }
            bool hasFreeze = __instance.CharacterHealth.GetAffliction(Freeze) != null;
            bool checkBurn = GameMain.NetworkMember?.IsClient != true
                && __instance.CharacterHealth.GetAffliction(Incineration) != null;
#if CLIENT
            UpdateLimbMasks(__instance, hasFreeze);
#endif
            if (hasFreeze)
            {
                if (__instance.IsClimbing && (GameMain.NetworkMember?.IsClient != true || __instance == Character.Controlled)
                    && __instance.BothHandsDisabled && FrozenHandSlots(__instance) != InvSlotType.None)
                    __instance.StopClimbing();
                ReleaseFrozenAttackLatch(__instance);
                UpdateFrozenJoints(__instance, deltaTime);
            }
            else ReleaseFrozenJoints(__instance);

            if (!checkBurn) return;
            foreach (var limb in __instance.AnimController.Limbs)
            {
                if (limb == null || limb.Removed || limb.IsSevered || limb.body == null) continue;
                if (!IsSeverableAppendage(limb.type)) continue;
                float incineration = __instance.CharacterHealth.GetAffliction(Incineration, limb)?.Strength ?? 0.0f;
                if (incineration < incinerationSeverThreshold) continue;
                var retryAt = thermalRetryAt.GetOrCreateValue(__instance);
                double now = Timing.TotalTime;
                if (retryAt.TryGetValue(limb, out double nextAttempt) && now < nextAttempt) continue;
                var queued = thermalQueued.GetOrCreateValue(__instance);
                if (!queued.Add(limb)) continue;

                bool severed = TrySeverBurntAppendage(__instance, limb);
                if (severed)
                {
                    retryAt.Remove(limb);
                }
                else
                {
                    queued.Remove(limb);
                    // Some limbs cannot be severed in the current character state.
                    // Keep incineration active without retrying the native operation
                    // every update tick.
                    retryAt[limb] = now + 0.5;
                }
            }
        }

        private static void UpdateFrozenJoints(Character character, float deltaTime)
        {
            bool canAnimate = !character.IsDead && !character.IsRagdolled && character.CanMove;
            lockedJoints.TryGetValue(character, out var states);
            foreach (var joint in character.AnimController.LimbJoints)
            {
                if (joint?.revoluteJoint is not { Enabled: true } hinge || joint.IsSevered
                    || joint.LimbA is not { Removed: false, IsSevered: false } a
                    || joint.LimbB is not { Removed: false, IsSevered: false } b
                    || !hinge.BodyA.Enabled || !hinge.BodyB.Enabled) continue;

                bool armOrLegA = IsSeverableAppendage(a.type), armOrLegB = IsSeverableAppendage(b.type);
                if (!armOrLegA && !armOrLegB) continue;
                // Let the shoulders and hips fold when the native ragdoll takes over.
                // A frozen knee or elbow can stay rigid without supporting the torso.
                if (!canAnimate && (!armOrLegA || !armOrLegB)) continue;
                float strength = Math.Max(armOrLegA ? FreezeStrength(character, a) : 0f,
                                          armOrLegB ? FreezeStrength(character, b) : 0f);
                if (strength >= freezeJointLockThreshold)
                {
                    states ??= lockedJoints.GetOrCreateValue(character);
                    if (!states.TryGetValue(joint, out var state) || !state.Matches(joint))
                        states[joint] = state = new JointLockState(joint);
                    state.Active = true;
                }
                else if (canAnimate && strength > freezeSlowStartStrength)
                {
                    DampJoint(hinge, FreezeStage(strength, freezeSlowStartStrength, freezeSlowFullStrength), deltaTime);
                }
            }

            if (states == null) return;
            foreach (var pair in states)
            {
                if (pair.Value.Active)
                {
                    pair.Value.Active = false;
                    continue;
                }
                pair.Value.Restore(pair.Key);
                states.Remove(pair.Key);
            }
            if (states.Count == 0) lockedJoints.Remove(character);
        }

        private static void ReleaseFrozenJoints(Character character)
        {
            if (!lockedJoints.TryGetValue(character, out var states)) return;
            foreach (var pair in states) pair.Value.Restore(pair.Key);
            lockedJoints.Remove(character);
        }

        private static void DampJoint(RevoluteJoint hinge, float stage, float deltaTime)
        {
            // Resist bending only. Equal and opposite impulses leave translation
            // and the angular momentum of the pair unchanged.
            var a = hinge.BodyA;
            var b = hinge.BodyB;
            float speed = hinge.JointSpeed;
            if (deltaTime <= 0f || Math.Abs(speed) < 0.0001f || (!a.Awake && !b.Awake)
                || a.BodyType != FarseerPhysics.BodyType.Dynamic || b.BodyType != FarseerPhysics.BodyType.Dynamic
                || a.FixedRotation || b.FixedRotation) return;
            // Farseer exposes inertia about the origin, but impulses use the center of mass.
            float ia = a.Inertia - a.Mass * a.LocalCenter.LengthSquared();
            float ib = b.Inertia - b.Mass * b.LocalCenter.LengthSquared();
            if (ia <= 0f || ib <= 0f) return;
            float damping = 1f - MathF.Pow(1f - 0.95f * stage, deltaTime * 60f);
            float impulse = speed * damping / (1f / ia + 1f / ib);
            if (!float.IsFinite(impulse)) return;
            a.ApplyAngularImpulse(impulse);
            b.ApplyAngularImpulse(-impulse);
        }

        private static float FreezeStrength(Character character, Limb limb)
            => limb == null || character?.CharacterHealth == null
                ? 0.0f
                : character.CharacterHealth.GetAffliction(Freeze, limb)?.Strength ?? 0.0f;

        // Human arms, forearms and hands share one health slot per side. Disabled
        // also means "in use by the animation", so it cannot identify a frozen grip.
        private static float HandStrength(Character c, LimbType type)
        {
            var hand = c.AnimController.GetLimb(type);
            return hand is { Removed: false, IsSevered: false } ? FreezeStrength(c, hand) : 0f;
        }

        private static bool HasFrost(Character c) => c is { Removed: false, IsDead: false, AnimController: HumanoidAnimController }
            && c.CharacterHealth?.GetAfflictionStrengthByIdentifier(Freeze, true) > 0f;

        internal static InvSlotType FrozenHandSlots(Character c)
        {
            var slots = InvSlotType.None;
            if (!HasFrost(c)) return slots;
            if (HandStrength(c, LimbType.LeftHand) >= freezeDisableThreshold) slots |= InvSlotType.LeftHand;
            if (HandStrength(c, LimbType.RightHand) >= freezeDisableThreshold) slots |= InvSlotType.RightHand;
            return slots;
        }

        private static void AfterFunctionalLimb(Ragdoll __instance, LimbType limbType, bool acceptProsthetics, ref bool __result)
        {
            // HasIntactLimb passes false for anatomical checks such as fitting a prosthesis.
            if (!__result || !acceptProsthetics || limbType is not (LimbType.LeftHand or LimbType.RightHand)) return;
            var c = __instance.Character;
            if (HasFrost(c) && HandStrength(c, limbType) >= freezeDisableThreshold) __result = false;
        }

        private static void AfterBothHandsDisabled(Character __instance, ref bool __result)
        {
            if (__result) return;
            var frozen = FrozenHandSlots(__instance);
            if (frozen == InvSlotType.None) return;
            var anim = __instance.AnimController;
            __result = ((frozen & InvSlotType.LeftHand) != 0 || !anim.HasFunctionalLimb(LimbType.LeftHand))
                && ((frozen & InvSlotType.RightHand) != 0 || !anim.HasFunctionalLimb(LimbType.RightHand));
        }

        private static void AfterClimbingLimb(AnimController __instance, ref Limb __result)
        {
            // The ladder animation falls back to pulling the upper arm when a hand is missing.
            if (__result == null) return;
            var hand = __result.type switch
            {
                LimbType.LeftHand or LimbType.LeftArm => LimbType.LeftHand,
                LimbType.RightHand or LimbType.RightArm => LimbType.RightHand,
                _ => LimbType.None
            };
            var c = __instance.Character;
            if (hand != LimbType.None && HasFrost(c) && HandStrength(c, hand) >= freezeDisableThreshold)
                __result = null;
        }

        private static float GripStrength(Character c, Item item)
        {
            if (item == null || c?.Inventory == null || !HasFrost(c)) return 0f;
            float left = c.Inventory.GetItemInLimbSlot(InvSlotType.LeftHand) == item ? HandStrength(c, LimbType.LeftHand) : 0f;
            float right = c.Inventory.GetItemInLimbSlot(InvSlotType.RightHand) == item ? HandStrength(c, LimbType.RightHand) : 0f;
            return Math.Max(left, right);
        }

        internal static bool IsGripFrozen(Character c, Item item) => GripStrength(c, item) >= freezeDisableThreshold;

        private static bool AllowHeldUse(Item __instance, Character __1) => !IsGripFrozen(__1, __instance);

        private static bool AllowThrow(bool allowed, Throwable throwable)
            => allowed && !IsGripFrozen(throwable.Picker, throwable.Item);

        private static IEnumerable<CodeInstruction> FilterThrowInput(IEnumerable<CodeInstruction> instructions)
        {
            // Throwable reads input in Update. Reuse its own cancel branch to clear
            // both wind-up and release without touching grenades already in flight.
            var allowInput = AccessTools.PropertyGetter(typeof(Character), nameof(Character.AllowInput));
            var allowThrow = AccessTools.Method(typeof(LimbCryostasis), nameof(AllowThrow));
            foreach (var instruction in instructions)
            {
                yield return instruction;
                if (!instruction.Calls(allowInput)) continue;
                yield return new CodeInstruction(OpCodes.Ldarg_0);
                yield return new CodeInstruction(OpCodes.Call, allowThrow);
            }
        }

        private static void HoldFrozenGrip(AnimController __instance, Item item, ref Vector2 itemPos, ref bool aim,
            ref bool aimMelee, ref Vector2? targetPos)
        {
            if (!IsGripFrozen(__instance.Character, item)) return;
            // The zero-offset native pose follows the hand instead of pulling it toward the cursor.
            itemPos = Vector2.Zero;
            aim = aimMelee = false;
            targetPos = null;
        }

        private static void AfterAimWobble(AnimController __instance, Item heldItem, ref float __result)
        {
            var character = __instance.Character;
            float grip = FreezeStage(GripStrength(character, heldItem), freezeSlowStartStrength, freezeSlowFullStrength);
            float head = HeadFreezeStage(character);
            if (grip <= 0f && head <= 0f) return;
            float time = AimClock(__instance);
            __result += grip * maxAimWobble * (0.7f * MathF.Sin(9f * time) + 0.3f * MathF.Sin(23f * time))
                + head * maxHeadAimWobble * (0.8f * MathF.Sin(5.5f * time) + 0.2f * MathF.Sin(13f * time));
        }

        private static void StopFrozenSwing(MeleeWeapon __instance, Queue<FarseerPhysics.Dynamics.Fixture> ___impactQueue,
            bool ___hitting, ref float ___hitPos)
        {
            if (!IsGripFrozen(__instance.Picker, __instance.Item)) return;
            ___impactQueue.Clear();
            if (___hitting) EndSwing.Invoke(__instance, null);
            ___hitPos = 0f;
        }

        private static float SwingStep(float dt, MeleeWeapon weapon)
        {
            float strength = GripStrength(weapon.Picker, weapon.Item);
            if (strength >= freezeDisableThreshold) return 0f;
            return dt * MathHelper.Lerp(1f, minMeleeSpeed, FreezeStage(strength, freezeSlowStartStrength, freezeSlowFullStrength));
        }

        private static IEnumerable<CodeInstruction> ScaleSwingMotion(IEnumerable<CodeInstruction> instructions)
        {
            // Only scale hitPos += dt * windup and hitPos -= dt * swing.
            // Reload, effects, collisions and normal animation keep real time.
            var hitPos = AccessTools.Field(typeof(MeleeWeapon), "hitPos");
            var step = AccessTools.Method(typeof(LimbCryostasis), nameof(SwingStep));
            bool afterPosition = false;
            foreach (var instruction in instructions)
            {
                yield return instruction;
                if (afterPosition && instruction.opcode == OpCodes.Ldarg_1)
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_0);
                    yield return new CodeInstruction(OpCodes.Call, step);
                }
                afterPosition = instruction.LoadsField(hitPos);
            }
        }

        private static float LegFreezeStrength(Character character, bool left)
        {
            if (character?.AnimController == null) return 0.0f;
            LimbType thigh = left ? LimbType.LeftThigh : LimbType.RightThigh;
            LimbType leg = left ? LimbType.LeftLeg : LimbType.RightLeg;
            LimbType foot = left ? LimbType.LeftFoot : LimbType.RightFoot;
            return Math.Max(FreezeStrength(character, character.AnimController.GetLimb(thigh)),
                Math.Max(FreezeStrength(character, character.AnimController.GetLimb(leg)),
                    FreezeStrength(character, character.AnimController.GetLimb(foot))));
        }

        private static void AfterCanMove(Character __instance, ref bool __result)
        {
            if (!__result || __instance?.CharacterHealth == null || __instance.IsDead
                || __instance.AnimController is not HumanoidAnimController) return;
            if (BothLegsFrozen(__instance)) __result = false;
        }

        private static bool BothLegsFrozen(Character character)
            => LegFreezeStrength(character, true) >= freezeDisableThreshold
                && LegFreezeStrength(character, false) >= freezeDisableThreshold;

        private static void AfterLimbDisabled(Limb __instance, ref bool __result)
        {
            // Standing enables the head, torso and waist pull joints even for disabled limbs.
            // Disabling those limbs skips the anchor update and pins them to the old position.
            if (__result || __instance?.character?.CharacterHealth == null || __instance.IsSevered
                || !IsSeverableAppendage(__instance.type) || __instance.character.IsDead
                || __instance.character.IsRagdolled) return;
            if (FreezeStrength(__instance.character, __instance) >= freezeDisableThreshold) __result = true;
        }

        private static bool TrySeverBurntAppendage(Character character, Limb limb)
        {
            if (character.GodMode) return false;
            var target = SelectBreakTarget(limb);
            return target != null && character.TrySeverLimbJoints(target, 1.0f, 0.0f,
                allowBeheading: false, causedByDamage: false);
        }

        private enum BreakEffect { None, Ice, Ash }

        private static BreakEffect EffectFor(Limb limb, float? iceThreshold = null)
        {
            var character = limb?.character;
            if (character?.CharacterHealth == null || limb.type is LimbType.Torso or LimbType.Waist)
                return BreakEffect.None;
            bool ash = limb.type != LimbType.Head
                && character.CharacterHealth.GetAffliction(Incineration, limb)?.Strength >= incinerationSeverThreshold;
            if (!ash && FreezeStrength(character, limb) < (iceThreshold ?? freezeSeverStartStrength))
                return BreakEffect.None;
            if (limb == character.AnimController?.MainLimb) return BreakEffect.None;
            return ash ? BreakEffect.Ash : BreakEffect.Ice;
        }

        // The native ragdoll marks every newly detached body before it creates gore.
        // Inspect the detached side only: frost on the parent must not disguise a normal cut.
        private static Limb DetachedRoot(LimbJoint joint)
        {
            if (joint?.LimbA == null || joint.LimbB == null || joint.LimbA.IsSevered == joint.LimbB.IsSevered)
                return null;
            return joint.LimbB.IsSevered ? joint.LimbB : joint.LimbA;
        }

        private static void AfterSeverLimbJoint(Ragdoll __instance, LimbJoint __0, bool __2, bool __result)
        {
            if (!__result || __instance?.Character == null) return;
            var root = DetachedRoot(__0);
            var effect = EffectFor(root);
            if (effect == BreakEffect.None) return;
            var character = __instance.Character;
            var hidden = destroyedParts.GetOrCreateValue(character);
            var branch = new HashSet<Limb> { root };
            var pending = new Queue<Limb>();
            pending.Enqueue(root);
            while (pending.Count > 0)
            {
                var part = pending.Dequeue();
                hidden.Add(part);
#if CLIENT
                if (!__2)
                {
                    if (effect == BreakEffect.Ash) EmitAsh(character, part.WorldPosition);
                    else EmitFrozenFragments(character, part.WorldPosition);
                }
#endif
                part.SkipSeveredFadeOutTimer();
                // The wrist/ankle joint is intact even though the hand/foot is already severed.
                foreach (var joint in part.GetConnectedJoints())
                {
                    var next = joint.LimbA == part ? joint.LimbB : joint.LimbA;
                    if (next?.IsSevered == true && branch.Add(next)) pending.Enqueue(next);
                }
            }
        }

        // Filter only the visual reads in the impact and severing paths. Changing
        // disableSeverEffects on Ragdoll itself would also disable gameplay events and drops.
        private static IEnumerable<CodeInstruction> FilterBloodVisuals(IEnumerable<CodeInstruction> instructions,
            System.Reflection.MethodBase original)
        {
            bool sever = original.DeclaringType == typeof(Ragdoll);
            var decal = AccessTools.PropertyGetter(typeof(Character), nameof(Character.BloodDecalName));
#if CLIENT
            var blood = AccessTools.PropertyGetter(typeof(Character), nameof(Character.BloodEmitters));
            var damage = AccessTools.PropertyGetter(typeof(Character), nameof(Character.DamageEmitters));
#endif
            foreach (var instruction in instructions)
            {
                yield return instruction;
                if (instruction.Calls(decal))
                {
                    yield return CodeInstruction.LoadArgument(sever ? 1 : 0);
                    yield return CodeInstruction.Call(typeof(LimbCryostasis),
                        sever ? nameof(SeverDecal) : nameof(ImpactDecal));
                }
#if CLIENT
                else if (!sever && (instruction.Calls(blood) || instruction.Calls(damage)))
                {
                    yield return CodeInstruction.LoadArgument(0);
                    yield return CodeInstruction.Call(typeof(LimbCryostasis), nameof(ImpactEmitters));
                }
#endif
            }
        }

        private static Identifier SeverDecal(Identifier decal, LimbJoint joint)
            => EffectFor(DetachedRoot(joint)) == BreakEffect.None ? decal : default;

        private static Identifier ImpactDecal(Identifier decal, Limb limb)
            => SuppressImpactBlood(limb) ? default : decal;

        // Hit particles and decals are emitted before the roll, including on a
        // successful fracture in the gradual stage. Leave the damage itself intact.
        private static bool SuppressImpactBlood(Limb limb)
            => IsDestroyed(limb) || EffectFor(limb) != BreakEffect.None;

        private static bool IsDestroyed(Limb limb)
            => limb?.IsSevered == true && destroyedParts.TryGetValue(limb.character, out var hidden)
                && hidden.Contains(limb);

        private static bool IsSeverableAppendage(LimbType type)
            => type is LimbType.LeftArm or LimbType.RightArm
                or LimbType.LeftForearm or LimbType.RightForearm
                or LimbType.LeftHand or LimbType.RightHand
                or LimbType.LeftThigh or LimbType.RightThigh
                or LimbType.LeftLeg or LimbType.RightLeg
                or LimbType.LeftFoot or LimbType.RightFoot;

#if CLIENT
        private static bool BeforeLimbDraw(Limb __instance)
        {
            if (IsDestroyed(__instance)) return false;
            if (TryGetMask(__instance, out var state)) state.LayerCount = 0;
            return true;
        }

        private static void BeforeSeverVisuals(LimbJoint __0, ref bool __2)
        {
            if (EffectFor(DetachedRoot(__0)) != BreakEffect.None) __2 = true;
        }

        private static IEnumerable<ParticleEmitter> ImpactEmitters(IEnumerable<ParticleEmitter> emitters, Limb limb)
            => SuppressImpactBlood(limb) ? Array.Empty<ParticleEmitter>() : emitters;

        private static bool UpdateBleedingVisuals(CharacterHealth __instance, Limb __1, ref float __2)
        {
            if (!AllowBleedingVisuals(__1)) return false;
            __2 = ScaleBleedingTime(__2, __instance, __1);
            return __2 > 0f;
        }

        private static bool AllowBleedingVisuals(Limb limb)
        {
            if (limb?.character == null) return true;
            if (IsDestroyed(limb) || EffectFor(limb, freezeSeverEndStrength) != BreakEffect.None) return false;
            // Bleeding may be assigned to the upper arm/thigh for the entire health slot.
            if (limb.character.AnimController is HumanoidAnimController
                && destroyedParts.TryGetValue(limb.character, out var hidden))
            {
                foreach (var part in hidden)
                    if (part.IsSevered && part.HealthIndex == limb.HealthIndex) return false;
            }
            return true;
        }

        private static void EmitAsh(Character character, Vector2 position)
        {
            var manager = GameMain.ParticleManager;
            if (manager == null) return;
            var hull = character.CurrentHull;
            var dust = manager.CreateParticle("dustcloud", position, Vector2.UnitY * 10.0f, 0.0f, hull);
            if (dust != null) dust.Size *= 0.48f;
            for (int i = 0; i < 14; i++)
            {
                var velocity = Rand.Vector(Rand.Range(12.0f, 46.0f)) + Vector2.UnitY * 14.0f;
                var ash = manager.CreateParticle("explosiondebris", position + Rand.Vector(6.0f), velocity, 0.0f, hull);
                if (ash != null) ash.Size *= Rand.Range(0.15f, 0.32f);
            }
        }

        private static void EmitFrozenFragments(Character character, Vector2 position)
        {
            if (frozenFragmentEmitter == null || GameMain.ParticleManager == null) return;
            var hull = character.CurrentHull;
            for (int i = 0; i < 12; i++)
            {
                float angle = Rand.Range(0.0f, MathHelper.TwoPi);
                frozenFragmentEmitter.Emit(0.05f, position, hull, angle, angle, 1.0f, 1.0f, 1.0f,
                    new Color(180, 220, 255, 255), null, false, Tuple.Create(position, position));
            }
        }

        private static void AfterDamageToLimb(Attack __instance, Limb targetLimb, Vector2 worldPosition)
        {
            if (targetLimb?.character == null || targetLimb.IsSevered || targetLimb.body == null
                || targetLimb.ActiveSprite?.Texture == null || __instance?.Afflictions == null) return;
            if (!__instance.Afflictions.Keys.Any(a => a?.Prefab?.Identifier == Incineration)) return;
            AddThermalImpact(targetLimb, worldPosition, isFallback: false);
        }

        private static void AfterApplyDamage(Limb hitLimb, AttackResult attackResult)
        {
            if (hitLimb?.character == null || hitLimb.IsSevered || attackResult.Afflictions == null
                || !attackResult.Afflictions.Any(a => a?.Prefab?.Identifier == Incineration)) return;
            // Replicated damage may arrive without the original attack's world point.
            // Use the struck limb center as a client-side fallback in that case.
            AddThermalImpact(hitLimb, hitLimb.WorldPosition, isFallback: true);
        }

        private static void AddThermalImpact(Limb limb, Vector2 worldPosition, bool isFallback)
        {
            var sprite = limb.ActiveSprite;
            if (sprite?.Texture == null || sprite.SourceRect.Width <= 0 || sprite.SourceRect.Height <= 0) return;
            var states = limbMasks.GetOrCreateValue(limb.character);
            if (!states.TryGetValue(limb, out var state))
            {
                state = new LimbMaskState();
                states.Add(limb, state);
            }
            // Alpha readback and texture uploads belong to the update pass.
            Vector2 center = ToSpritePoint(limb, sprite, worldPosition);
            if (!MathUtils.IsValid(center)) return;
            Vector2 normalizedCenter = new(center.X / sprite.SourceRect.Width, center.Y / sprite.SourceRect.Height);
            if (isFallback && state.Impacts.Any(impact => !impact.IsFallback
                && Timing.TotalTime - impact.Born < 0.15)) return;
            if (!isFallback)
                state.Impacts.RemoveAll(impact => impact.IsFallback && Timing.TotalTime - impact.Born < 0.15);
            var previous = state.Impacts.LastOrDefault();
            if (previous != null && Timing.TotalTime - previous.Born < 0.05
                && (MathF.Pow((previous.NormalizedCenter.X - normalizedCenter.X) * sprite.SourceRect.Width, 2)
                    + MathF.Pow((previous.NormalizedCenter.Y - normalizedCenter.Y) * sprite.SourceRect.Height, 2)) < 400.0f) return;
            if (state.Impacts.Count >= 8) state.Impacts.RemoveAt(0);
            state.Impacts.Add(new ThermalImpact { NormalizedCenter = normalizedCenter, Born = Timing.TotalTime, IsFallback = isFallback });
            state.LastUpdate = double.NegativeInfinity;
        }

        private static Vector2 ToSpritePoint(Limb limb, Sprite sprite, Vector2 worldPosition)
        {
            float scale = limb.Scale * limb.TextureScale;
            if (scale <= 0.0001f) return new Vector2(float.NaN, float.NaN);
            Vector2 screenDelta = new Vector2(worldPosition.X - limb.body.DrawPosition.X,
                -(worldPosition.Y - limb.body.DrawPosition.Y)) - SpriteOffset(sprite);
            float angle = limb.body.DrawRotation - sprite.rotation;
            float cosine = MathF.Cos(angle), sine = MathF.Sin(angle);
            Vector2 local = new((screenDelta.X * cosine - screenDelta.Y * sine) / scale,
                (screenDelta.X * sine + screenDelta.Y * cosine) / scale);
            var flip = LimbFlip(limb);
            if ((flip & SpriteEffects.FlipHorizontally) != 0) local.X = -local.X;
            if ((flip & SpriteEffects.FlipVertically) != 0) local.Y = -local.Y;
            return UnflippedOrigin(sprite, sprite.Origin, flip) + local;
        }

        private static byte[] GetSourceAlpha((Texture2D Texture, Rectangle Source) key)
        {
            if (key.Texture == null || key.Texture.IsDisposed || key.Source.Width <= 0 || key.Source.Height <= 0) return null;
            if (sourceAlpha.TryGetValue(key, out var cached)) return cached;
            var graphics = key.Texture.GraphicsDevice;
            var previousTargets = graphics.GetRenderTargets();
            var previousViewport = graphics.Viewport;
            var decodedPixels = new Color[key.Source.Width * key.Source.Height];
            try
            {
                using var decoded = new RenderTarget2D(graphics, key.Source.Width, key.Source.Height,
                    false, SurfaceFormat.Color, DepthFormat.None);
                using var batch = new SpriteBatch(graphics);
                graphics.SetRenderTarget(decoded);
                graphics.Clear(Color.Transparent);
                batch.Begin(SpriteSortMode.Deferred, BlendState.Opaque, SamplerState.PointClamp);
                batch.Draw(key.Texture, new Rectangle(0, 0, key.Source.Width, key.Source.Height), key.Source, Color.White);
                batch.End();
                graphics.SetRenderTarget(null);
                decoded.GetData(decodedPixels);
            }
            catch (Exception error)
            {
                DebugConsole.ThrowError("[AIC] Could not decode thermal limb sprite alpha: " + error.Message);
                return null;
            }
            finally
            {
                if (previousTargets.Length > 0) graphics.SetRenderTargets(previousTargets);
                else graphics.SetRenderTarget(null);
                graphics.Viewport = previousViewport;
            }
            var result = new byte[decodedPixels.Length];
            for (int i = 0; i < result.Length; i++) result[i] = decodedPixels[i].A;
            sourceAlpha.Add(key, result);
            return result;
        }

        private static bool TryGetMask(Limb limb, out LimbMaskState state)
        {
            state = null;
            return limb.character != null && limbMasks.TryGetValue(limb.character, out var states)
                && states.TryGetValue(limb, out state);
        }

        // Observe only submitted sprites. This follows the game's hide/replace
        // decisions, head sheet selection and wearable-specific scale and pivot.
        private static IEnumerable<CodeInstruction> CaptureVisibleLayers(IEnumerable<CodeInstruction> instructions)
        {
            var calculate = AccessTools.Method(typeof(Limb), "CalculateDrawParameters");
            foreach (var instruction in instructions)
            {
                yield return instruction;
                if (instruction.Calls(calculate))
                {
                    yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Dup);
                    yield return CodeInstruction.LoadArgument(0);
                    yield return CodeInstruction.LoadArgument(1);
                    yield return CodeInstruction.LoadArgument(6);
                    yield return CodeInstruction.Call(typeof(LimbCryostasis), nameof(RecordWearable));
                }
                else if (instruction.operand is System.Reflection.MethodInfo method
                    && method.DeclaringType == typeof(PhysicsBody) && method.Name == "Draw")
                {
                    yield return CodeInstruction.LoadArgument(0);
                    yield return CodeInstruction.Call(typeof(LimbCryostasis), nameof(RecordBody));
                }
            }
        }

        private static SpriteEffects LimbFlip(Limb limb)
        {
            var flip = limb.Dir < 0 ? SpriteEffects.FlipHorizontally : SpriteEffects.None;
            if (limb.Params.MirrorHorizontally) flip ^= SpriteEffects.FlipHorizontally;
            if (limb.Params.MirrorVertically) flip ^= SpriteEffects.FlipVertically;
            return flip;
        }

        private static Vector2 UnflippedOrigin(Sprite sprite, Vector2 origin, SpriteEffects flip)
        {
            if ((flip & SpriteEffects.FlipHorizontally) != 0) origin.X = sprite.SourceRect.Width - origin.X;
            if ((flip & SpriteEffects.FlipVertically) != 0) origin.Y = sprite.SourceRect.Height - origin.Y;
            // FlipProjSpecific mirrors pivots in place, occasionally losing a fraction of a pixel.
            return new Vector2(MathF.Round(origin.X * 1024), MathF.Round(origin.Y * 1024)) / 1024;
        }

        private static void RecordBody(Limb limb)
        {
            // Additional non-exclusive conditional sprites use the same drawing path.
            if (!TryGetMask(limb, out var state) || state.LayerCount != 0 || !limb.body.Enabled) return;
            var sprite = limb.ActiveSprite;
            if (sprite?.Texture == null || sprite.SourceRect.IsEmpty) return;
            state.Record(new MaskLayer(sprite.Texture, sprite.SourceRect,
                UnflippedOrigin(sprite, sprite.Origin, LimbFlip(limb)), 1f, 0f, 255), sprite.Depth, true);
        }

        private static void RecordWearable((Color Color, Vector2 Origin, float Rotation, float Scale, float Depth) draw,
            Limb limb, WearableSprite wearable, SpriteEffects flip)
        {
            if (draw.Color.A == 0 || !TryGetMask(limb, out var state)) return;
            var body = limb.ActiveSprite;
            var sprite = wearable.Sprite;
            float scale = draw.Scale / (limb.Scale * limb.TextureScale);
            if (body == null || sprite?.Texture == null || sprite.SourceRect.IsEmpty
                || !float.IsFinite(scale) || scale <= 0f || draw.Scale <= 0f) return;
            var origin = draw.Origin;
            Vector2 offset = SpriteOffset(body) - SpriteOffset(sprite);
            if (offset != Vector2.Zero)
                origin += Vector2.Transform(offset, Matrix.CreateRotationZ(-draw.Rotation - sprite.rotation)) / draw.Scale;
            // Cancel the shared body rotation before caching. A left-facing
            // wearable rotates in the opposite direction in texture space.
            float relative = sprite.rotation - body.rotation - wearable.Rotation * limb.Dir;
            if (flip == SpriteEffects.FlipHorizontally || flip == SpriteEffects.FlipVertically) relative = -relative;
            byte opacity = (byte)Math.Min(255f, MathF.Round(draw.Color.A / Math.Max(0.001f, limb.Alpha)));
            state.Record(new MaskLayer(sprite.Texture, sprite.SourceRect,
                UnflippedOrigin(sprite, origin, flip), scale, relative, opacity), draw.Depth,
                wearable.InheritLimbDepth && (wearable.DepthLimb == LimbType.None || wearable.DepthLimb == limb.type));
        }

        // Ragdoll.SetupDrawOrder allocates a small depth interval per limb.
        // The current depth includes the temporary character offset until Ragdoll.Draw returns.
        private static float MaskDepth(float body, float front, int count)
        {
            float step = Math.Min(0.00005f, 0.0009f / Math.Max(1, count));
            // A replacement sprite can explicitly sit at another limb's depth.
            if (Math.Abs(front - body) >= step) return front - step * 0.06f;
            return Math.Min(body - step * 0.78f, MathF.BitDecrement(front));
        }

        private static void AfterLimbDraw(Limb __instance, SpriteBatch __0, bool __runOriginal)
        {
            var limb = __instance;
            if (!__runOriginal || limb.IsSevered || limb.Removed || limb.Alpha <= 0f || limb.body == null
                || !TryGetMask(limb, out var state)) return;
            if (state.LayerCount < state.Layers.Count)
            {
                state.Layers.RemoveRange(state.LayerCount, state.Layers.Count - state.LayerCount);
                state.Dirty = true;
            }
            var sprite = limb.ActiveSprite;
            if (state.LayerCount == 0 || sprite == null) return;
            var flip = LimbFlip(limb);
            var pivot = UnflippedOrigin(sprite, sprite.Origin, flip);
            if (state.BaseOrigin != pivot || state.BaseSize != sprite.SourceRect.Size)
            {
                state.BaseOrigin = pivot;
                state.BaseSize = sprite.SourceRect.Size;
                state.Dirty = true;
            }
            if (state.Alpha == null) return;
            Vector2 position = new Vector2(limb.body.DrawPosition.X, -limb.body.DrawPosition.Y) + SpriteOffset(sprite);
            Vector2 origin = pivot - new Vector2(state.Bounds.X, state.Bounds.Y);
            if ((flip & SpriteEffects.FlipHorizontally) != 0) origin.X = state.Bounds.Width - origin.X;
            if ((flip & SpriteEffects.FlipVertically) != 0) origin.Y = state.Bounds.Height - origin.Y;
            float rotation = sprite.rotation - limb.body.DrawRotation;
            float scale = limb.Scale * limb.TextureScale;
            float alpha = MathHelper.Clamp(limb.Alpha, 0f, 1f);
            float depth = MaskDepth(sprite.Depth, state.FrontDepth, limb.character.AnimController.Limbs.Length);
            if (state.Freeze >= 1f && state.Frost != null && !state.Frost.IsDisposed)
            {
                float strength = MathHelper.Clamp(state.Freeze / 100f, 0.25f, 1f);
                __0.Draw(state.Frost, position, null, new Color(255, 255, 255, (int)(255 * alpha * strength)),
                    rotation, origin, scale, flip, depth);
            }
            if (state.Impacts.Count > 0 && state.Heat != null && !state.Heat.IsDisposed)
                __0.Draw(state.Heat, position, null, new Color(255, 255, 255, (int)(255 * alpha)),
                    rotation, origin, scale, flip, MathF.BitDecrement(depth));
        }

        // Only update GPU resources outside the game's open character batch.
        // Keep the previous complete mask until a new outfit has been composed.
        private static void UpdateLimbMasks(Character character, bool hasFreeze)
        {
            if (!limbMasks.TryGetValue(character, out var states))
            {
                if (!hasFreeze) return;
                states = limbMasks.GetOrCreateValue(character);
            }
            if (hasFreeze)
            {
                foreach (var limb in character.AnimController.Limbs)
                {
                    if (limb == null || limb.Removed || limb.IsSevered || states.ContainsKey(limb)) continue;
                    if (FreezeStrength(character, limb) >= 1f) states.Add(limb, new LimbMaskState());
                }
            }

            double now = Timing.TotalTime;
            foreach (var pair in states)
            {
                var limb = pair.Key;
                var state = pair.Value;
                bool valid = !limb.Removed && !limb.IsSevered && limb.character == character;
                state.Freeze = valid && hasFreeze ? FreezeStrength(character, limb) : 0f;
                float heat = valid && state.Impacts.Count > 0
                    ? character.CharacterHealth.GetAffliction(Incineration, limb)?.Strength ?? 0f : 0f;
                if (heat < 1f) state.Impacts.Clear();
                if (state.Freeze < 1f && state.Impacts.Count == 0)
                {
                    ReleaseTextures(state);
                    states.Remove(limb);
                    continue;
                }
                if (state.Layers.Count == 0) continue;
                if (state.Dirty)
                {
                    if (!BuildSilhouette(state)) continue;
                    state.Dirty = false;
                    state.LastUpdate = double.NegativeInfinity;
                    ReleaseTextures(state);
                }
                if (state.Alpha == null) continue;
                if (state.Freeze >= 1f && state.Frost == null)
                {
                    state.Frost = NewMaskTexture(state);
                    FillFrost(state);
                    state.Frost.SetData(state.Pixels);
                }
                if (state.Impacts.Count > 0 && now - state.LastUpdate >= 0.10)
                {
                    state.Heat ??= NewMaskTexture(state);
                    FillHeat(state, heat, now);
                    state.Heat.SetData(state.Pixels);
                }
            }
            if (states.Count == 0) limbMasks.Remove(character);
        }

        // Map all visible layers to one alpha silhouette. Padding is allowed on
        // every side, so a coat or helmet can extend past the naked sprite's rect.
        private static bool BuildSilhouette(LimbMaskState state)
        {
            Vector2 min = Vector2.Zero, max = new(state.BaseSize.X, state.BaseSize.Y);
            foreach (var layer in state.Layers)
            {
                float c = MathF.Cos(layer.Rotation) * layer.Scale;
                float s = MathF.Sin(layer.Rotation) * layer.Scale;
                Vector2 dx = new(c, s), dy = new(-s, c);
                Vector2 corner = state.BaseOrigin - dx * layer.Origin.X - dy * layer.Origin.Y;
                dx *= layer.Source.Width;
                dy *= layer.Source.Height;
                min = Vector2.Min(min, corner + Vector2.Min(dx, Vector2.Zero) + Vector2.Min(dy, Vector2.Zero));
                max = Vector2.Max(max, corner + Vector2.Max(dx, Vector2.Zero) + Vector2.Max(dy, Vector2.Zero));
            }
            int left = (int)MathF.Floor(min.X), top = (int)MathF.Floor(min.Y);
            int width = (int)MathF.Ceiling(max.X) - left, height = (int)MathF.Ceiling(max.Y) - top;
            if (width <= 0 || height <= 0 || (long)width * height > 4096 * 4096) return false;
            var alpha = new byte[width * height];
            foreach (var layer in state.Layers)
            {
                var source = GetSourceAlpha((layer.Texture, layer.Source));
                if (source == null) return false;
                float c = MathF.Cos(layer.Rotation) / layer.Scale;
                float s = MathF.Sin(layer.Rotation) / layer.Scale;
                for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    float dx = left + x + 0.5f - state.BaseOrigin.X;
                    float dy = top + y + 0.5f - state.BaseOrigin.Y;
                    float u = layer.Origin.X + dx * c + dy * s;
                    float v = layer.Origin.Y - dx * s + dy * c;
                    if (u < 0 || v < 0 || u >= layer.Source.Width || v >= layer.Source.Height) continue;
                    int i = y * width + x;
                    int a = SampleAlpha(source, layer.Source, u, v) * layer.Opacity / 255;
                    alpha[i] = (byte)(a + (alpha[i] * (255 - a) + 127) / 255);
                }
            }
            state.Bounds = new Rectangle(left, top, width, height);
            state.Alpha = alpha;
            state.Pixels = new Color[alpha.Length];
            return true;
        }

        private static int SampleAlpha(byte[] alpha, Rectangle rect, float u, float v)
        {
            // Sample at texel centers, clamping to this sprite's own atlas region.
            u = Math.Max(0, u - 0.5f);
            v = Math.Max(0, v - 0.5f);
            int x = (int)u, y = (int)v;
            int x1 = Math.Min(x + 1, rect.Width - 1);
            int top = y * rect.Width, bottom = Math.Min(y + 1, rect.Height - 1) * rect.Width;
            float a = MathHelper.Lerp(alpha[top + x], alpha[top + x1], u - x);
            float b = MathHelper.Lerp(alpha[bottom + x], alpha[bottom + x1], u - x);
            return (int)MathF.Round(MathHelper.Lerp(a, b, v - y));
        }

        private static Texture2D NewMaskTexture(LimbMaskState state)
        {
            var texture = new Texture2D(state.Layers[0].Texture.GraphicsDevice, state.Bounds.Width, state.Bounds.Height);
            maskTextures.Add(texture);
            return texture;
        }

        private static void ReleaseTextures(LimbMaskState state)
        {
            if (state.Frost != null && maskTextures.Remove(state.Frost)) state.Frost.Dispose();
            if (state.Heat != null && maskTextures.Remove(state.Heat)) state.Heat.Dispose();
            state.Frost = state.Heat = null;
        }

        private static void FillFrost(LimbMaskState state)
        {
            int width = state.Bounds.Width;
            var pixels = state.Pixels;
            var alpha = state.Alpha;
            for (int y = state.Bounds.Top; y < state.Bounds.Bottom; y++)
            for (int x = state.Bounds.Left; x < state.Bounds.Right; x++)
            {
                int index = (y - state.Bounds.Top) * width + x - state.Bounds.Left;
                float source = alpha[index] / 255.0f;
                if (source <= 0.0f) { pixels[index] = Color.Transparent; continue; }

                float diagonalA = MathF.Abs(MathF.Sin(x * 0.11f + MathF.Sin(y * 0.047f) * 2.3f));
                float diagonalB = MathF.Abs(MathF.Sin(y * 0.13f + MathF.Sin(x * 0.061f) * 1.7f));
                float crack = Math.Max(1.0f - diagonalA, 1.0f - diagonalB);
                float cellNoise = FrostCellNoise(x / 4, y / 4);
                float vein = MathHelper.Clamp((crack - 0.78f) * 4.2f, 0.0f, 1.0f);
                float coverage = 0.36f + vein * 0.44f + cellNoise * 0.09f;
                Color color = Color.Lerp(new Color(80, 170, 230), new Color(225, 247, 255), vein);
                color.A = (byte)(255 * source * coverage);
                pixels[index] = color;
            }
        }

        private static float FrostCellNoise(int x, int y)
        {
            unchecked
            {
                uint value = (uint)(x * 374761393 + y * 668265263);
                value = (value ^ (value >> 13)) * 1274126177;
                value ^= value >> 16;
                return (value & 0x00FFFFFF) / 16777215.0f;
            }
        }

        private static void FillHeat(LimbMaskState state, float strength, double now)
        {
            state.LastUpdate = now;
            int width = state.Bounds.Width, height = state.Bounds.Height;
            float maximumRadius = MathF.Sqrt(width * width + height * height);
            float edgeSoftness = Math.Max(2.0f, Math.Min(width, height) * 0.06f);
            float opacity = MathHelper.Clamp(strength / 100.0f * 0.78f, 0.12f, 0.78f);
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int index = y * width + x;
                float coverage = 0.0f;
                float nearestDistance = float.MaxValue;
                foreach (var impact in state.Impacts)
                {
                    float dx = state.Bounds.X + x - impact.NormalizedCenter.X * state.BaseSize.X;
                    float dy = state.Bounds.Y + y - impact.NormalizedCenter.Y * state.BaseSize.Y;
                    float distance = MathF.Sqrt(dx * dx + dy * dy);
                    nearestDistance = Math.Min(nearestDistance, distance);
                    float age = (float)Math.Max(0, now - impact.Born);
                    float radius = Math.Max(2.0f, maximumRadius * MathHelper.Clamp(age / 3.0f, 0.025f, 1.0f));
                    coverage = Math.Max(coverage,
                        MathHelper.Clamp((radius + edgeSoftness - distance) / edgeSoftness, 0.0f, 1.0f));
                }
                byte pixelAlpha = (byte)(state.Alpha[index] * coverage * opacity);
                if (pixelAlpha == 0) { state.Pixels[index] = Color.Transparent; continue; }
                float heat = MathHelper.Clamp(nearestDistance / Math.Max(1.0f, maximumRadius), 0.0f, 1.0f);
                var color = Color.Lerp(new Color(30, 16, 8), new Color(255, 115, 25), heat);
                color.A = pixelAlpha;
                state.Pixels[index] = color;
            }
        }
#endif

        private static void AfterRevive(Character __instance)
        {
            ReleaseFrozenJoints(__instance);
            thermalQueued.Remove(__instance);
            thermalRetryAt.Remove(__instance);
            destroyedParts.Remove(__instance);
#if CLIENT
            ReleaseLimbMasks(__instance);
#endif
        }

#if CLIENT
        private static void ReleaseLimbMasks(Character character)
        {
            if (!limbMasks.TryGetValue(character, out var states)) return;
            foreach (var state in states.Values)
                ReleaseTextures(state);
            limbMasks.Remove(character);
        }

        private static void AfterCharacterRemoved(Character __instance)
        {
            destroyedParts.Remove(__instance);
            ReleaseLimbMasks(__instance);
        }
#endif
    }
}


