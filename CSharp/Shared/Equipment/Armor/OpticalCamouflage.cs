using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.LuaCs;
using Barotrauma.Networking;
using FarseerPhysics;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    internal sealed class OpticalCamouflage : ItemComponent, IServerSerializable, IConcealmentSource
    {
        [Serialize(1.5f, IsPropertySaveable.No)] public float StationaryDelay { get; set; }
        [Serialize(3f, IsPropertySaveable.No)] public float RecognitionTime { get; set; }
        [Serialize(0.75f, IsPropertySaveable.No)] public float CloseRecognitionTime { get; set; }
        [Serialize(true, IsPropertySaveable.No)] public bool HitGlitch { get; set; }
        internal const float HitGlitchLifetime = 0.42f;
        private ushort hitSequence;
        private double hitStarted = double.NegativeInfinity;
        internal float HitGlitchAge => (float)(Timing.TotalTime - hitStarted);
        internal Character Wearer;
        internal bool Armed;
        internal float Fade;
        private float still;
        private double revealUntil, shimmerUntil;
        private bool moving;
        internal static readonly HashSet<OpticalCamouflage> Active = new();
        internal static OpticalCamouflage Equipped(Character c)
            => c?.Inventory?.GetItemInLimbSlot(InvSlotType.Bag)?.GetComponent<OpticalCamouflage>();
        public bool Concealed => Armed && Timing.TotalTime >= revealUntil && Wearer != null;
        internal float RefractionStrength
        {
            get
            {
                float remaining = (float)Math.Clamp((shimmerUntil - Timing.TotalTime) / 0.35, 0, 1);
                return Fade * (1 + 0.75f * (float)Math.Sin(MathHelper.Pi * remaining));
            }
        }
        public OpticalCamouflage(Item item, ContentXElement element) : base(item, element) { IsActive = true; }
        public void Reveal(float seconds)
        {
            revealUntil = Math.Max(revealUntil, Timing.TotalTime + seconds);
            Sync();
        }
        internal void RegisterCamouflageHit()
        {
            if (!HitGlitch || HitGlitchAge < HitGlitchLifetime) return;
            hitSequence = unchecked((ushort)(hitSequence + 1));
            hitStarted = Timing.TotalTime;
            // This is a distinct visual event: firing also calls Reveal.
            Sync();
        }
#if CLIENT
        internal void ReadHitEvent(ushort sequence, float age)
        {
            if (sequence == hitSequence) return;
            hitSequence = sequence;
            // Late/initial state snapshots must not replay an expired hit.
            if (HitGlitch && float.IsFinite(age) && age >= 0 && age < HitGlitchLifetime)
                hitStarted = Timing.TotalTime - age;
        }
#endif
        private void Sync()
        {
#if SERVER
            Item.CreateServerEvent(this);
#endif
        }
#if SERVER
        public void ServerEventWrite(IWriteMessage msg, Client client, NetEntityEvent.IData extraData = null)
        {
            msg.WriteBoolean(Armed); msg.WriteSingle((float)Math.Max(0, revealUntil - Timing.TotalTime));
            msg.WriteUInt16(hitSequence); msg.WriteSingle(Math.Min(HitGlitchAge, HitGlitchLifetime));
        }
#endif
#if CLIENT
        public void ClientEventRead(IReadMessage msg, float sendingTime)
        {
            Armed = msg.ReadBoolean(); revealUntil = Timing.TotalTime + msg.ReadSingle();
            ReadHitEvent(msg.ReadUInt16(), msg.ReadSingle());
        }
#endif
        public override void UpdateBroken(float dt, Camera cam) => Update(dt, cam);
        public override void Update(float dt, Camera cam)
        {
            var c = Item.ParentInventory?.Owner as Character;
            if (c == null || c.Removed || c.IsDead || Item.Condition <= 0 || Equipped(c) != this)
            {
                Concealment.Unregister(Wearer, this);
                Wearer = null; Armed = false; still = Fade = 0; moving = false;
                hitStarted = double.NegativeInfinity;
                Active.Remove(this); return;
            }
            if (Wearer != c)
            {
                Concealment.Unregister(Wearer, this);
                Wearer = c; still = Fade = 0;
                if (OpticalCamouflageAI.Authority) { Armed = false; revealUntil = 0; Sync(); }
            }
            Active.Add(this);
            Concealment.Register(c, this);
            // Physics velocities are relative to the submarine. Moving ships do not break stillness.
            bool nowMoving = c.AnimController.Collider.LinearVelocity.LengthSquared() > 0.04f;
            if (!nowMoving) still += dt; else still = 0;
            if (!Armed && still >= StationaryDelay && OpticalCamouflageAI.Authority) { Armed = true; Sync(); }
            if (nowMoving && !moving) shimmerUntil = Timing.TotalTime + 0.35;
            moving = nowMoving;
            // Movement shimmers the transparent silhouette; only actual exposure restores opacity.
            float target = Concealed ? 1 : 0;
            float step = dt * (target > Fade ? 2.5f : 8f);
            Fade = target > Fade ? Math.Min(target, Fade + step) : Math.Max(target, Fade - step);
        }
        public void Ranges(Character observer, out float outer, out float inner)
        {
            var c = Wearer;
            bool stationary = c.AnimController.Collider.LinearVelocity.LengthSquared() <= 0.04f;
            int posture = ActiveCrawl.Level(c);
            if (stationary || posture == 2) { outer = 200; inner = 100; }
            else if (posture == 1 || (c.AnimController is HumanoidAnimController a && a.Crouching))
            { outer = 300; inner = 100; }
            else if (c.IsKeyDown(InputType.Run))
            {
                float native = observer?.Submarine != null ? 1000 : 800;
                if (observer?.AIController is HumanAIController ai)
                    native = observer.Submarine != null ? ai.enemySpotDistanceInside : ai.enemySpotDistanceOutside;
                else if (observer?.AIController is EnemyAIController monster)
                    native = OpticalCamouflageAI.MonsterSightRange(monster, c);
                outer = Math.Max(200, native - 200); inner = 200;
            }
            else { outer = 400; inner = 200; }
            float bonus = LastSeenSearch.Alerted(observer) ? 200 : CautiousInvestigation.IsCautious(observer) ? 100 : 0;
            outer += bonus; inner += bonus;
        }
        protected override void RemoveComponentSpecific()
        { Concealment.Unregister(Wearer, this); Active.Remove(this); base.RemoveComponentSpecific(); }
    }

    public sealed partial class OpticalCamouflageAI : IAssemblyPlugin
    {
        // Progress remains normalized for the HUD/network. Twice the capacity
        // halves every incoming clue and the normalized decay, not just the UI fill.
        private const float AwarenessCapacity = 2f;
        private sealed class Observation
        {
            internal float Progress;
            internal double Last, KnownUntil;
            internal AITarget NoiseTarget;
            internal double NoiseHoldUntil;
        }
        private static ConditionalWeakTable<Character, ConditionalWeakTable<Character, Observation>> observations = new();
        private static bool rawVision;
        private Harmony harmony;
        internal static bool Authority => GameMain.NetworkMember?.IsClient != true;
        private static Observation Get(Character observer, Character target)
            => observations.GetValue(observer, _ => new()).GetValue(target, _ => new());
        internal static bool Known(Character observer, Character target)
        {
            if (LastSeenSearch.SearchingFor(observer, target)) return false;
            // Station objectives can originate from broadcasts, patrols or delayed arrest.
            // Their existence is not evidence that camouflage was actually recognized.
            if (!Hidden(target) && observer?.AIController is HumanAIController human && !StationCrime.StationObserver(observer))
                foreach (var objective in human.ObjectiveManager.Objectives)
                    if (objective is AIObjectiveCombat combat && !BrutalSlaughter.IsPanicCombat(combat)
                        && combat.Enemy == target && !combat.Abandon && !combat.IsCompleted) return true;
            if (!Hidden(target) && observer?.AIController is EnemyAIController enemy && PerceptionCharacter(enemy.SelectedAiTarget) == target) return true;
            return observer != null && target != null && observations.TryGetValue(observer, out var targets)
                && targets.TryGetValue(target, out var state) && state.KnownUntil > Timing.TotalTime;
        }
        internal static void Forget(Character observer, Character target)
        {
            var state = Get(observer, target);
            state.Progress = 0; state.KnownUntil = 0; state.Last = Timing.TotalTime;
            AwarenessMeter.Track(observer, target, 0);
        }
        internal static bool VisibleForTracking(Character observer, Character target)
            => RawVisible(observer, target) && Discover(observer, target);
        // A tracked opponent does not become unknown just by turning, moving outside
        // the acquisition cone or fading. Only actual occlusion breaks this sight line.
        internal static bool Unobstructed(Character observer, Character target)
        {
            if (observer?.AnimController == null || target?.AnimController == null) return false;
            bool old = rawVision; rawVision = true;
            try
            {
                observer.visibilityCache.Remove(target);
                return observer.CanSeeTarget(target, checkFacing: false);
            }
            finally { rawVision = old; }
        }
        internal static bool RawVisible(Character observer, Character target)
        {
            if (observer?.AnimController == null || target?.AnimController == null) return false;
            var head = observer.GetSeeingLimb();
            // Perception controller and skeleton are separate choices: CSTRF, husks and
            // sectoids can use EnemyAI with a humanoid head. Only non-humanoid monsters
            // retain native omnidirectional acquisition; human-shaped observers use the cone.
            if (observer.AIController is EnemyAIController monster)
            {
                float range = MonsterSightRange(monster, target);
                if (range <= 0 || Vector2.DistanceSquared(observer.WorldPosition, target.WorldPosition) > range * range) return false;
            }
            if ((observer.AIController is not EnemyAIController || observer.AnimController is HumanoidAnimController)
                && head?.body != null)
            {
                float angle = head.body.TransformedRotation;
                Vector2 forward = new Vector2((float)Math.Cos(angle), (float)Math.Sin(angle));
                Vector2 delta = target.WorldPosition - head.WorldPosition;
                if (delta.LengthSquared() > 1 && Vector2.Dot(Vector2.Normalize(delta), forward) < 0.34202015f) return false;
            }
            bool old = rawVision; rawVision = true;
            try { return observer.CanSeeTarget(target); }
            finally { rawVision = old; }
        }
        private static bool Discover(Character observer, Character target, AITarget noise = null, int heard = 0)
        {
            var source = Concealment.Source(target);
            bool smoke = SmokeObscurant.Contains(target.WorldPosition);
            if (source?.Concealed != true && !smoke)
            { AwarenessMeter.Track(observer, target, 0); return true; }
            var state = Get(observer, target);
            if (observer.AIController is EnemyAIController monster)
            {
                // A weapon can be a separate native AI target. Remember its live sound,
                // not its position: removing/dropping it or its pulse fading ends the cue.
                if (noise != null && heard > 0) state.NoiseTarget = noise;
                heard = Math.Max(heard, MonsterHearing(monster, target.AiTarget));
                if (target.Inventory != null)
                    foreach (var item in target.Inventory.AllItems)
                        if (!item.Removed) heard = Math.Max(heard, MonsterHearing(monster, item.AiTarget));
                if (PerceptionCharacter(state.NoiseTarget) == target)
                    heard = Math.Max(heard, MonsterHearing(monster, state.NoiseTarget));
                else state.NoiseTarget = null;
            }
            else if (observer.AIController is HumanAIController human)
                heard = Math.Max(heard, HumanHearing(human, target));
            double now = Timing.TotalTime;
            double gap = now - state.Last;
            float elapsed = (float)Math.Clamp(gap, 0, 0.25);
            if (gap > 0.25) state.Progress = Math.Max(0, state.Progress - (float)(gap - 0.25) * 0.5f / AwarenessCapacity);
            state.Last = now;
            if (Known(observer, target))
            {
                if (heard > 0 || RawVisible(observer, target)) state.KnownUntil = now + 8;
                if (state.Progress > 0)
                { state.Progress = 1; AwarenessMeter.Track(observer, target, 1); }
                return true;
            }
            float outer = 0, inner = 0;
            if (source?.Concealed == true) source.Ranges(observer, out outer, out inner);
            float distance = Vector2.Distance(observer.WorldPosition, target.WorldPosition);
            bool visible = distance <= outer && RawVisible(observer, target)
                && !(source?.Concealed == true && PlatformOccludesRecognition(observer, target));
            float alertSpeed = LastSeenSearch.Alerted(observer) ? 2 : CautiousInvestigation.IsCautious(observer) ? 1.5f : 1;
            float normalRate = 1f / Math.Max(0.1f, source?.RecognitionTime ?? 3f);
            float closeRate = 1f / Math.Max(0.1f, source?.CloseRecognitionTime ?? 0.75f);
            // Vision and hearing contribute independently, once for this elapsed time.
            // Multiple audible items still form one hearing cue, not one cue per item.
            float visualRate = visible ? (distance <= inner ? closeRate : normalRate) : 0;
            float soundRate = heard > 0 ? (heard > 1 ? closeRate : normalRate) : 0;
            float progressRate = visible || heard > 0
                ? (visualRate + soundRate) * alertSpeed
                : now < state.NoiseHoldUntil ? 0 : -0.5f;
            state.Progress = Math.Clamp(state.Progress + elapsed * progressRate / AwarenessCapacity, 0, 1);
            AwarenessMeter.Track(observer, target, state.Progress);
            if (heard > 0 && state.Progress >= 0.2f)
                CautiousInvestigation.HearSound(observer, target.WorldPosition, target.Submarine);
            if (state.Progress < 1) return false;
            // A full sound cue inside smoke identifies a threat, not a visible body.
            if (SmokeObscurant.Blocks(observer, target)) return false;
            state.KnownUntil = now + 8; return true;
        }
        // Recognition-only cover: do not change native sight, Known(), or tracking.
        // Use the hanging character's torso rather than hands reaching above the platform.
        private static bool PlatformOccludesRecognition(Character observer, Character target)
        {
            Vector2 eye = observer.GetSeeingLimb()?.WorldPosition ?? observer.WorldPosition;
            Vector2 body = target.AnimController?.GetLimb(LimbType.Torso)?.WorldPosition ?? target.WorldPosition;
            if (Vector2.DistanceSquared(eye, body) < 0.01f) return false;
            bool blocked = false;
            void Scan(Submarine sub)
            {
                Vector2 offset = sub?.Position ?? Vector2.Zero;
                GameMain.World.RayCast((fixture, point, normal, fraction) =>
                {
                    if (fixture.IsSensor || !fixture.Body.Enabled
                        || fixture.Body.UserData is not Structure platform || platform.Removed
                        || !platform.IsPlatform || !platform.HasBody || platform.Submarine != sub) return -1;
                    blocked = true; return 0;
                }, ConvertUnits.ToSimUnits(eye - offset), ConvertUnits.ToSimUnits(body - offset), Physics.CollisionPlatform);
            }
            if (observer.Submarine == target.Submarine) Scan(target.Submarine);
            else
            {
                Scan(null);
                foreach (var sub in Submarine.Loaded)
                {
                    if (blocked) break;
                    Scan(sub);
                }
            }
            return blocked;
        }
        private static void Vision(Character __instance, ISpatialEntity target, ref bool __result)
        {
            if (!__result || __instance.AIController == null || target is not Character c) return;
            // Smoke is a real obstruction, including during the raw tracking query.
            // Fixed last-seen points are not characters, so blind suppression can continue.
            if (SmokeObscurant.Blocks(__instance, c)) { __result = false; return; }
            if (rawVision) return;
            if (!Hidden(c) && !AcquireVisible(__instance, c)) { __result = false; return; }
            if (!Discover(__instance, c)) __result = false;
            else if (!StationCrime.CrimeVisible(__instance, c)) __result = false;
        }
        private sealed class ObserverTick { internal double Next; }
        private static ConditionalWeakTable<Character, ObserverTick> observerTicks = new();
        private static void Observe(AIController __instance)
        {
            if (!Authority) return;
            var observer = __instance.Character;
            if (observer.Removed || !observer.Enabled || observer.IsDead) return;
            var tick = observerTicks.GetValue(observer, _ => new());
            if (Timing.TotalTime < tick.Next) return;
            tick.Next = Timing.TotalTime + 0.25;
            foreach (var pair in Concealment.Sources)
                ObserveTarget(observer, pair.Key, pair.Value);
            foreach (var target in TacticalCoverSystem.HiddenCharacters)
                if (!Concealment.Registered(target))
                    ObserveTarget(observer, target, Concealment.Source(target));
            RefreshSmokeTargets();
            foreach (var target in smokeTargets)
                if (Concealment.Source(target) == null) ObserveTarget(observer, target, null);
        }
        private static void ObserveTarget(Character observer, Character target, IConcealmentSource source)
        {
            if (target == null || target == observer || target.Removed || target.IsDead) return;
            if ((observer.AIController is EnemyAIController ? observer.IsFriendly(target)
                : HumanAIController.IsFriendly(observer, target)) && !StationCrime.HasIncident(observer, target)
                && !(StationCrime.StationObserver(observer) && target.IsOnPlayerTeam)) return;
            var state = Get(observer, target);
            float outer = 0;
            source?.Ranges(observer, out outer, out _);
            float range = Math.Max(1200, outer);
            if (observer.AIController is EnemyAIController monster)
            {
                float sound = target.AiTarget?.SoundRange ?? 0;
                if (target.Inventory != null)
                    foreach (var item in target.Inventory.AllItems)
                        if (!item.Removed && item.AiTarget?.Type != AITarget.TargetType.HumanOnly)
                            sound = Math.Max(sound, item.AiTarget?.SoundRange ?? 0);
                if (PerceptionCharacter(state.NoiseTarget) == target)
                    sound = Math.Max(sound, state.NoiseTarget.SoundRange);
                range = Math.Max(outer, Math.Max(MonsterSightRange(monster, target), sound * monster.Hearing));
                float maximum = monster.AIParams.MaxPerceptionDistance;
                if (maximum >= 0) range = Math.Min(range, maximum);
            }
            float distanceSquared = Vector2.DistanceSquared(observer.WorldPosition, target.WorldPosition);
            if (distanceSquared > range * range
                && (observer.AIController is not HumanAIController human || HumanHearing(human, target) == 0)) return;
            // Unknown concealed targets outside the visual band need no sight ray;
            // Discover can still update their hearing or decay the existing progress.
            if (source?.Concealed == false && !StationCrime.StationObserver(observer)
                && distanceSquared <= 1000 * 1000 && RawVisible(observer, target))
                state.KnownUntil = Timing.TotalTime + 8;
            // Decay even when native spotting does not call CanSeeTarget (back turned / out of range).
            Discover(observer, target);
        }
        private static bool StationCombatTarget(Character observer, Character target) => Authority
            && observer != null && target != null;
        internal static bool Recognized(Character observer, Character target) => observer != null && target != null
            && observations.TryGetValue(observer, out var targets) && targets.TryGetValue(target, out var state)
            && state.KnownUntil > Timing.TotalTime;
        internal static void ShareConfirmedContact(Character observer, Character target)
        {
            if (Authority && observer != null && target != null && !target.Removed && !target.IsDead)
                Get(observer, target).KnownUntil = Timing.TotalTime + 8;
        }
        private static bool AcquireVisible(Character observer, Character target)
        {
            if (Recognized(observer, target)) return true;
            if (!RawVisible(observer, target)) return false;
            Get(observer, target).KnownUntil = Timing.TotalTime + 8;
            return true;
        }
        private static void AttackedMemory(HumanAIController __instance, Character attacker, bool __runOriginal)
        {
            if (__runOriginal && Authority && attacker != null && !Hidden(attacker))
                Get(__instance.Character, attacker).KnownUntil = Timing.TotalTime + 8;
        }
        private static bool StationCombat(HumanAIController __instance, Character target)
        {
            var observer = __instance.Character;
            if (!StationCombatTarget(observer, target)) return true;
            if (Hidden(target)) return Known(observer, target) || VisibleForTracking(observer, target);
            // Preserve genuine tracking when someone turns on camouflage in plain sight
            // during combat, rather than granting this memory to every neutral passer-by.
            return AcquireVisible(observer, target);
        }
        private static bool StationCombatAct(AIObjectiveCombat __instance)
        {
            var observer = __instance.character;
            var target = __instance.Enemy;
            if (!StationCombatTarget(observer, target)) return true;
            if (!Hidden(target))
            {
                if (AcquireVisible(observer, target)) return true;
                __instance.Abandon = true;
                return false;
            }
            if (Known(observer, target) || VisibleForTracking(observer, target)) return true;
            // Also cover already queued/delayed objectives and callers that construct one directly.
            __instance.Abandon = true;
            return false;
        }
        private static void BeforeDamage(Character __instance, out OpticalCamouflage __state)
        {
            var cloak = OpticalCamouflage.Equipped(__instance);
            __state = Authority && cloak?.Concealed == true && cloak.Item.Condition > 0 ? cloak : null;
        }
        private static void Damaged(Character __instance, AttackResult __result, bool __runOriginal, OpticalCamouflage __state)
        {
            // A skipped attack (evasion / another filter) is not a received hit.
            // In multiplayer the server owns exposure, just as it owns attack outcomes.
            if (!Authority || !__runOriginal) return;
            bool affected = __result.Damage > 0 || __result.Afflictions?.Any(a => a.Strength > 0 && !a.Prefab.IsBuff) == true;
            if (affected)
            {
                if (__state != null && OpticalCamouflage.Equipped(__instance) == __state)
                    __state.RegisterCamouflageHit();
                Concealment.Reveal(__instance, 1.2f);
            }
        }
#if CLIENT
        private static void Alpha(Limb __instance, ref float __result)
        {
            var cloak = OpticalCamouflage.Equipped(__instance.character);
            if (cloak?.Wearer == __instance.character && !__instance.IsSevered)
                __result *= MathHelper.Lerp(1, 0.07f, cloak.Fade);
        }
        private static void HeldItem(Item __instance, ref Color? overrideColor)
        {
            if (__instance.ParentInventory?.Owner is not Character c) return;
            if (c.Inventory.GetItemInLimbSlot(InvSlotType.RightHand) != __instance
                && c.Inventory.GetItemInLimbSlot(InvSlotType.LeftHand) != __instance) return;
            var cloak = OpticalCamouflage.Equipped(c);
            if (cloak?.Wearer == c && cloak.Fade > 0)
                overrideColor = (overrideColor ?? __instance.SpriteColor) * MathHelper.Lerp(1, 0.07f, cloak.Fade);
        }
        internal static void QueueSurfaces()
        {
            foreach (var cloak in OpticalCamouflage.Active)
            {
                if (cloak.Fade <= 0.05f || cloak.Wearer?.AnimController == null) continue;
                foreach (var limb in cloak.Wearer.AnimController.Limbs)
                {
                    if (limb.Removed || limb.IsSevered || limb.body == null) continue;
                    float angle = limb.body.Rotation;
                    Vector2 axis = new Vector2(-(float)Math.Sin(angle), (float)Math.Cos(angle));
                    Vector2 half = axis * (limb.type == LimbType.Torso ? 19 : 10);
                    SonicRefraction.AddCamouflageSurface(limb.WorldPosition - half, limb.WorldPosition + half, cloak.RefractionStrength);
                }
            }
        }
#endif
        public void Initialize()
        {
            harmony = new Harmony("aic.optical.camouflage");
            try
            {
                harmony.Patch(AccessTools.Method(typeof(Character), "CanSeeTarget"), postfix: new HarmonyMethod(GetType(), nameof(Vision)));
                harmony.Patch(AccessTools.Method(typeof(HumanAIController), "AddCombatObjective"),
                    prefix: new HarmonyMethod(GetType(), nameof(StationCombat)) { priority = Priority.Last });
                harmony.Patch(AccessTools.Method(typeof(HumanAIController), "OnAttacked"),
                    prefix: new HarmonyMethod(GetType(), nameof(AttackedMemory)) { priority = Priority.Last });
                harmony.Patch(AccessTools.Method(typeof(AIObjectiveCombat), "Act"),
                    prefix: new HarmonyMethod(GetType(), nameof(StationCombatAct)));
                harmony.Patch(AccessTools.Method(typeof(EnemyAIController), "CanPerceive"), postfix: new HarmonyMethod(GetType(), nameof(Perception)));
                harmony.Patch(AccessTools.Method(typeof(EnemyAIController), "CanSeeTarget"), postfix: new HarmonyMethod(GetType(), nameof(MonsterVision)));
                harmony.Patch(AccessTools.Method(typeof(HumanAIController), "Update", new[] { typeof(float) }), prefix: new HarmonyMethod(GetType(), nameof(Observe)));
                harmony.Patch(AccessTools.Method(typeof(EnemyAIController), "Update", new[] { typeof(float) }), prefix: new HarmonyMethod(GetType(), nameof(Observe)));
                harmony.Patch(AccessTools.Method(typeof(Character), "ApplyAttack"),
                    prefix: new HarmonyMethod(GetType(), nameof(BeforeDamage)),
                    postfix: new HarmonyMethod(GetType(), nameof(Damaged)));
#if CLIENT
                harmony.Patch(AccessTools.PropertyGetter(typeof(Limb), "Alpha"), postfix: new HarmonyMethod(GetType(), nameof(Alpha)));
                harmony.Patch(AccessTools.Method(typeof(Character), "Draw"),
                    postfix: new HarmonyMethod(typeof(CamouflageHitGlitch), nameof(CamouflageHitGlitch.Draw)));
                harmony.Patch(AccessTools.Method(typeof(Item), "Draw", new[] { typeof(Microsoft.Xna.Framework.Graphics.SpriteBatch),
                    typeof(bool), typeof(bool), typeof(Color?), typeof(float?), typeof(float?) }),
                    prefix: new HarmonyMethod(GetType(), nameof(HeldItem)));
#endif
                harmony.Patch(AccessTools.Method(typeof(GameSession), "EndRound"), postfix: new HarmonyMethod(GetType(), nameof(Clear)));
            }
            catch (Exception e) { harmony.UnpatchSelf(); LuaCsLogger.LogError("[AIC OpticalCamouflage] " + e); }
        }
        private static void Clear()
        {
            observations = new(); observerTicks = new(); smokeTargets.Clear(); nextSmokeScan = 0;
            OpticalCamouflage.Active.Clear(); Concealment.Clear();
#if CLIENT
            CamouflageHitGlitch.Clear();
#endif
        }
        public void Dispose() { harmony?.UnpatchSelf(); Clear(); }
        public void PreInitPatching() { }
        public void OnLoadCompleted() { }
    }
}
