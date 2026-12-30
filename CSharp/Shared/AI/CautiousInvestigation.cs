using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.LuaCs;
using FarseerPhysics;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    public sealed partial class CautiousInvestigation : IAssemblyPlugin
    {
        private static readonly Identifier Suspicious = "aic_suspicious".ToIdentifier();
        private static readonly Identifier ArmedSuspicious = "aic_suspicious_when_armed".ToIdentifier();
        private static readonly Identifier Nonlethal = "aic_nonlethal_suspicious".ToIdentifier();
        private sealed class Seen { }
        private sealed class Point : ISpatialEntity
        {
            public Vector2 Position { get; }
            public Submarine Submarine { get; }
            public Vector2 WorldPosition => Position + (Submarine?.Position ?? Vector2.Zero);
            public Vector2 SimPosition => ConvertUnits.ToSimUnits(Position);
            internal Point(Vector2 world, Submarine sub) { Submarine = sub; Position = world - (sub?.Position ?? Vector2.Zero); }
        }
        private sealed class State
        {
            internal HumanAIController AI;
            internal readonly ConditionalWeakTable<Character, Seen> Corpses = new();
            internal double Until, LastSmokeSeen, CorpseUntil;
            internal double SoundLookUntil;
            internal Point HeardPoint;
            internal Item Focus;
            internal bool SmokeFocus;
            internal Vector2 LastFocusPosition;
            internal Submarine FocusSub;
            internal Point WatchPoint;
            internal CautionObjective Objective;
            internal Vector2 FocusWorld => LastFocusPosition + (FocusSub?.Position ?? Vector2.Zero);
        }
        // Native patrol chooses hulls and paths. It never receives a hidden player's position.
        private sealed class CautionObjective : AIObjective
        {
            private sealed class ReturnToColumn : AIObjectiveGoTo
            {
                internal ReturnToColumn(Character leader, Character actor, AIObjectiveManager manager)
                    : base(leader, actor, manager, getDivingGearIfNeeded: false, minimumCloseEnoughDistance: 70)
                {
                    IsFollowOrder = true; IgnoreIfTargetDead = true;
                    ForceWalkPermanently = true; AllowGoingOutside = false;
                    SpeakIfFails = false; DebugLogWhenFails = false;
                    ExtraNodeFilter = n => n.Waypoint.CurrentHull != null && n.Waypoint.Submarine == leader.Submarine;
                }
                protected override bool AllowInFriendlySubs => true;
                protected override bool AllowInAnySub => true;
            }
            private readonly State state;
            private AIObjectiveIdle patrol;
            private AIObjectiveGoTo approach;
            private AIObjectiveGetItem equip;
            private AIObjectiveGoTo returnToColumn;
            private double nextReturn;
            private double nextEquip;
            private bool watching, arrived;
            private Point destination;
            public override Identifier Identifier { get; set; } = "aic_cautious_investigation".ToIdentifier();
            public override bool AllowAutomaticItemUnequipping => false;
            public override bool AllowMultipleInstances => true;
            protected override bool ConcurrentObjectives => true;
            protected override bool AllowInFriendlySubs => true;
            protected override bool AllowInAnySub => true;
            protected override bool AllowOutsideSubmarine => true;
            internal CautionObjective(State state) : base(state.AI.Character, state.AI.ObjectiveManager, 1f, default)
            {
                this.state = state;
                ForceWalkPermanently = true;
                AbandonWhenCannotCompleteSubObjectives = false;
            }
            protected override float GetPriority() => state != null && IsCautious(character) && !ShieldFormation.PlayerControls(character) ? 70 : 0;
            protected override bool CheckObjectiveState() => !IsCautious(character);
            private void Drop<T>(ref T objective) where T : AIObjective
            {
                if (objective == null) return;
                objective.Abandon = true; subObjectives.Remove(objective); objective = null;
            }
            protected override void Act(float deltaTime)
            {
                if (!IsCautious(character)) return;
                if (ShieldFormation.PlayerControls(character))
                { Drop(ref patrol); Drop(ref approach); Drop(ref equip); Drop(ref returnToColumn); return; }
                character.ClearInput(InputType.Shoot);
                if (ShieldFormation.TryReturnTarget(character, out var leader))
                {
                    Drop(ref patrol); Drop(ref approach); Drop(ref equip);
                    if (returnToColumn?.IsCompleted == true || returnToColumn?.Abandon == true) Drop(ref returnToColumn);
                    if (returnToColumn != null && returnToColumn.Target != leader) Drop(ref returnToColumn);
                    if (Timing.TotalTime >= nextReturn)
                        TryAddSubObjective(ref returnToColumn, () => new ReturnToColumn(leader, character, objectiveManager),
                            onCompleted: () => { ShieldFormation.FinishReturn(character); nextReturn = Timing.TotalTime + 1; },
                            onAbandon: () => { nextReturn = Timing.TotalTime + 2; });
                    return;
                }
                Drop(ref returnToColumn);
                if (ShieldFormation.PatrolFollower(character))
                { Drop(ref patrol); Drop(ref approach); Drop(ref equip); return; }
                if (ShieldFormation.PatrolLeader(character))
                { Drop(ref patrol); Drop(ref approach); Drop(ref equip); return; }
                bool watch = state.Focus != null && !state.Focus.Removed && state.Focus.Condition > 0
                    && Timing.TotalTime - state.LastSmokeSeen < 2;
                if (TacticalCoverAI.Watching(character))
                {
                    Drop(ref patrol); Drop(ref approach);
                    watching = true; arrived = false; destination = null;
                }
                else if (state.HeardPoint != null && Timing.TotalTime < state.SoundLookUntil)
                {
                    Drop(ref patrol); Drop(ref approach); watching = false;
                    HoldPosition();
                }
                else if (watch)
                {
                    if (!watching || destination != state.WatchPoint)
                    {
                        Drop(ref patrol); Drop(ref approach);
                        SteeringManager.Reset();
                        destination = state.WatchPoint; arrived = false;
                    }
                    watching = true;
                    if (destination != null && !arrived)
                    {
                        Vector2 delta = destination.WorldPosition - character.WorldPosition;
                        if ((character.InWater ? delta.LengthSquared() < 35 * 35 : Math.Abs(delta.X) < 35 && Math.Abs(delta.Y) < 100))
                            arrived = true;
                        else TryAddSubObjective(ref approach, () => new AIObjectiveGoTo(destination, character, objectiveManager,
                            minimumCloseEnoughDistance: 25)
                        {
                            SpeakIfFails = false, DebugLogWhenFails = false, CloseEnough = 30,
                            ForceWalkPermanently = true, AllowGoingOutside = character.Submarine == null
                        }, onCompleted: () => arrived = true, onAbandon: () => arrived = true);
                    }
                    if (arrived || destination == null) { Drop(ref approach); HoldPosition(); }
                }
                else
                {
                    if (watching) { Drop(ref approach); SteeringManager.Reset(); }
                    watching = false; arrived = false; destination = null;
                    TryAddSubObjective(ref patrol, () => new AIObjectiveIdle(character, objectiveManager)
                    {
                        Behavior = AIObjectiveIdle.BehaviorType.Patrol, ForceWalkPermanently = true,
                        chairCheckTimer = float.MaxValue, checkItemsTimer = float.MaxValue
                    });
                }
                if (!ShieldFormation.PatrolLeader(character) && !character.HeldItems.Any(i => i.GetComponent<RangedWeapon>() != null && i.Condition > 0)
                    && Timing.TotalTime >= nextEquip && !character.BothHandsDisabled)
                {
                    nextEquip = Timing.TotalTime + 2;
                    var weapon = character.Inventory?.AllItems.FirstOrDefault(i => i.Condition > 0 && i.GetComponent<RangedWeapon>() != null);
                    if (weapon != null)
                        TryAddSubObjective(ref equip, () => new AIObjectiveGetItem(character, weapon, objectiveManager, equip: true)
                        { SpeakIfFails = false, AllowStealing = false });
                }
                Aim();
            }
            internal void MaintainPosture()
            {
                if (ShieldFormation.PlayerControls(character)) return;
                if (ShieldFormation.Returning(character)) return;
                if (ShieldFormation.PatrolFollower(character) || ShieldFormation.PatrolLeader(character)) return;
                if (TacticalCoverAI.Watching(character)) { Aim(); return; }
                if ((watching && (arrived || destination == null)) || Timing.TotalTime < state.SoundLookUntil) HoldPosition();
                Aim();
            }
            private void HoldPosition()
            {
                // Clearing TargetMovement alone is undone by the controller's remaining steering.
                SteeringManager.Reset();
                character.AnimController.TargetMovement = Vector2.Zero;
                character.ClearInput(InputType.Left); character.ClearInput(InputType.Right);
                character.ClearInput(InputType.Up); character.ClearInput(InputType.Down); character.ClearInput(InputType.Run);
            }
            private void Aim()
            {
                character.ClearInput(InputType.Shoot);
                character.ClearInput(InputType.Run);
                Vector2 eye = character.GetSeeingLimb()?.WorldPosition ?? character.WorldPosition;
                Vector2 aim;
                if (state.HeardPoint != null && Timing.TotalTime < state.SoundLookUntil) aim = state.HeardPoint.WorldPosition;
                else if (watching) aim = state.FocusWorld;
                else
                {
                    // Follow the native patrol route, with the gun pointing in the direction of travel.
                    float direction = SteeringManager.steering.X;
                    if (Math.Abs(direction) < 0.05f) direction = character.AnimController.Dir;
                    aim = eye + new Vector2(Math.Sign(direction) * 500, 0);
                }
                character.CursorPosition = aim - (character.Submarine?.Position ?? Vector2.Zero);
                if (character.CanAim && character.HeldItems.Any(i => i.Condition > 0 && i.GetComponent<RangedWeapon>() != null))
                    character.SetInput(InputType.Aim, false, true);
                else character.ClearInput(InputType.Aim);
            }
        }
        private static readonly Dictionary<HumanAIController, State> states = new();
        private static readonly List<Item> suspiciousItems = new();
        private static readonly List<Character> corpseSnapshot = new();
        private static readonly List<KeyValuePair<Character, SoundLook>> soundLookSnapshot = new();
        private static readonly List<KeyValuePair<HumanAIController, State>> stateSnapshot = new();
        private static double nextThink;
        private Harmony harmony;
        private static bool Authority => GameMain.NetworkMember?.IsClient != true;
        private static bool Eligible(Character c) => c != null && !c.Removed && !c.IsDead && !c.IsIncapacitated
            && c.Stun <= 0 && c.IsAIControlled && c.AnimController is HumanoidAnimController
            && !BerserkAI.IsBerserk(c) && c.CharacterHealth.GetAfflictionStrengthByIdentifier("aic_panic".ToIdentifier()) <= 0;
        private static bool Fighting(HumanAIController ai)
        {
            foreach (var root in ai.ObjectiveManager.Objectives)
                foreach (var objective in root.GetSubObjectivesRecursive(true))
                    if (objective is AIObjectiveCombat combat && !combat.Abandon && !combat.IsCompleted && combat.Enemy != null && !combat.Enemy.IsDead
                        && (OpticalCamouflageAI.Recognized(ai.Character, combat.Enemy)
                            || !OpticalCamouflageAI.Hidden(combat.Enemy) && OpticalCamouflageAI.RawVisible(ai.Character, combat.Enemy))) return true;
            return false;
        }
        internal static bool IsCautious(Character observer) => observer?.AIController is HumanAIController ai
            ? states.TryGetValue(ai, out var state) && Timing.TotalTime < state.Until
                && Eligible(observer) && !LastSeenSearch.Alerted(observer) && !Fighting(ai)
            : SoundCautious(observer);
        internal static bool TryCoverWatch(Character actor, out Vector2 focus)
        {
            focus = default;
            if (!IsCautious(actor) || actor.AIController is not HumanAIController ai
                || !states.TryGetValue(ai, out var state) || !state.SmokeFocus
                || state.Focus == null || state.Focus.Removed || state.Focus.Condition <= 0
                || state.FocusSub != actor.Submarine || Timing.TotalTime - state.LastSmokeSeen >= 2
                || Timing.TotalTime < state.SoundLookUntil) return false;
            focus = state.FocusWorld; return true;
        }
        internal static bool CorpsePatrol(Character c) => IsCautious(c) && c.AIController is HumanAIController ai
            && states.TryGetValue(ai, out var state) && Timing.TotalTime < state.CorpseUntil;
        internal static void ContinueAlert(Character c)
        {
            if (!Authority || !Eligible(c) || c.AIController is not HumanAIController ai) return;
            if (!states.TryGetValue(ai, out var state)) states[ai] = state = new State { AI = ai };
            state.Until = Math.Max(state.Until, Timing.TotalTime + 20);
            state.CorpseUntil = Math.Max(state.CorpseUntil, Timing.TotalTime + 20);
            Start(state);
        }
        private static void AfterKill(Character __instance, Character target)
        {
            if (!Authority || target == null || __instance == target || HumanAIController.IsFriendly(__instance, target)) return;
            ContinueAlert(__instance);
            foreach (var c in Character.CharacterList)
                if (c != __instance && c.AIController is HumanAIController ai
                    && ai.ObjectiveManager.Objectives.OfType<AIObjectiveCombat>().Any(o => o.Enemy == target && !o.Abandon))
                    ContinueAlert(c);
        }
        private static bool Sees(Character observer, ISpatialEntity target)
        {
            if (target.Submarine != observer.Submarine) return false;
            var delta = target.WorldPosition - (observer.GetSeeingLimb()?.WorldPosition ?? observer.WorldPosition);
            var ai = (HumanAIController)observer.AIController;
            float range = observer.Submarine != null ? ai.enemySpotDistanceInside : ai.enemySpotDistanceOutside;
            if (delta.LengthSquared() > range * range) return false;
            var head = observer.GetSeeingLimb();
            if (head?.body != null && delta.LengthSquared() > 1)
            {
                float angle = head.body.TransformedRotation;
                if (Vector2.Dot(Vector2.Normalize(delta), new Vector2((float)Math.Cos(angle), (float)Math.Sin(angle))) < 0.34202015f) return false;
            }
            return observer.CanSeeTarget(target);
        }
        private static void Start(State state)
        {
            if (state.Objective != null && !state.Objective.Abandon && !state.Objective.IsCompleted) return;
            state.Objective = new CautionObjective(state);
            state.AI.ObjectiveManager.AddObjective(state.Objective);
            state.AI.SortTimer = 0;
        }
        private static void Stop(State state)
        {
            if (state.Objective == null) return;
            state.Objective.Abandon = true;
            state.AI.ObjectiveManager.Objectives.Remove(state.Objective);
            state.Objective = null;
            state.AI.Character.ClearInput(InputType.Aim);
            state.AI.SortTimer = 0;
        }
        private static void Think()
        {
            if (!Authority) return;
            ObserveProjectiles();
            if (Timing.TotalTime < nextThink) return;
            double now = Timing.TotalTime; nextThink = now + 0.4;
            soundLookSnapshot.Clear();
            foreach (var pair in soundLooks) soundLookSnapshot.Add(pair);
            foreach (var pair in soundLookSnapshot)
                if (pair.Key.Removed || pair.Key.IsDead || now >= pair.Value.Until) soundLooks.Remove(pair.Key);
            suspiciousItems.Clear();
            foreach (var item in Item.ItemList)
            {
                if (item.Removed || item.Condition <= 0) continue;
                // Loaded armed smoke grenades may still carry an older saved danger flag.
                if (item.HasTag(Nonlethal) && item.IsDangerous) item.IsDangerous = false;
                bool armed = item.HasTag(ArmedSuspicious) && item.Condition < item.MaxCondition;
                if (!item.HasTag(Suspicious) && !armed) continue;
                if (item.ParentInventory != null)
                {
                    if (item.ParentInventory.Owner is not Character holder || !holder.HeldItems.Contains(item)) continue;
                }
                suspiciousItems.Add(item);
            }
            corpseSnapshot.Clear();
            foreach (var character in Character.CharacterList)
                if (!character.Removed && character.IsDead && character.AnimController is HumanoidAnimController)
                    corpseSnapshot.Add(character);
            foreach (var actor in Character.CharacterList)
            {
                if (!Eligible(actor) || actor.AIController is not HumanAIController ai) continue;
                if (!states.TryGetValue(ai, out var state)) states[ai] = state = new State { AI = ai };
                if (LastSeenSearch.Alerted(actor) || Fighting(ai)) { Stop(state); continue; }
                foreach (var corpse in corpseSnapshot)
                {
                    if (state.Corpses.TryGetValue(corpse, out _) || (actor.TeamID != corpse.TeamID && !HumanAIController.IsFriendly(actor, corpse))
                        || !Sees(actor, corpse)) continue;
                    state.Corpses.Add(corpse, new Seen());
                    state.Until = Math.Max(state.Until, now + 20);
                    state.CorpseUntil = Math.Max(state.CorpseUntil, now + 20);
                }
                Item focus = null; float nearest = float.MaxValue;
                foreach (var item in suspiciousItems)
                {
                    float distance = Vector2.DistanceSquared(actor.WorldPosition, item.WorldPosition);
                    if (distance >= nearest || !Sees(actor, item)) continue;
                    focus = item; nearest = distance;
                }
                if (focus != null)
                {
                    bool newBank = state.Focus == null || state.Focus.Removed || state.FocusSub != focus.Submarine
                        || Vector2.DistanceSquared(state.FocusWorld, focus.WorldPosition) > 300 * 300;
                    state.Focus = focus; state.FocusSub = focus.Submarine;
                    state.LastFocusPosition = focus.WorldPosition - (focus.Submarine?.Position ?? Vector2.Zero);
                    state.LastSmokeSeen = now;
                    state.SmokeFocus = focus.GetComponent<SmokeObscurant>() != null || focus.HasTag(ArmedSuspicious);
                    if (state.WatchPoint == null || newBank)
                        state.WatchPoint = new Point(SmokeObscurant.StandOff(actor.WorldPosition, focus, 150, !actor.InWater), focus.Submarine);
                    else
                    {
                        // Follow substantial expansion, while ignoring small puff motion and focus changes.
                        Vector2 adjusted = SmokeObscurant.StandOff(state.WatchPoint.WorldPosition, focus, 150, !actor.InWater);
                        if (Vector2.DistanceSquared(adjusted, state.WatchPoint.WorldPosition) > 50 * 50)
                            state.WatchPoint = new Point(adjusted, focus.Submarine);
                    }
                    state.Until = Math.Max(state.Until, now + 12);
                }
                if (now < state.Until) Start(state); else { Stop(state); state.Focus = null; state.WatchPoint = null; }
            }
            stateSnapshot.Clear();
            foreach (var pair in states) stateSnapshot.Add(pair);
            foreach (var pair in stateSnapshot)
                if (!Eligible(pair.Key.Character)) { Stop(pair.Value); if (pair.Key.Character.Removed || pair.Key.Character.IsDead) states.Remove(pair.Key); }
        }
        private static void Posture(HumanAIController __instance)
        {
            if (Authority && !SmokeRetaliation.Active(__instance.Character)
                && states.TryGetValue(__instance, out var state) && IsCautious(__instance.Character)
                && __instance.ObjectiveManager.CurrentObjective == state.Objective) state.Objective?.MaintainPosture();
        }
        private static void BeforeHit(Character __instance, out bool __state)
            => __state = Authority && IsCautious(__instance);
        private static void RangedHit(Character __instance, Character attacker, Attack attack, AttackResult __result, bool __state)
        {
            if (!__state || __instance.AIController is not HumanAIController ai) return;
            var source = attack?.SourceItem;
            if (source?.GetComponent<Projectile>() == null && source?.GetComponent<RangedWeapon>() == null) return;
            if (__result.Damage <= 0 && __result.Afflictions?.Any(a => a.Strength > 0 && !a.Prefab.IsBuff) != true) return;
            DivertSmokeCombat(ai, attacker);
        }
        // Native OnAttacked/ally reports can request combat before ApplyAttack finishes.
        // Divert that request before it creates a pursuit of an unseen shooter inside smoke.
        internal static bool DivertSmokeCombat(HumanAIController ai, Character attacker)
        {
            var actor = ai.Character;
            if (!Authority || attacker == null || attacker == actor || attacker.Removed || attacker.IsDead
                || actor.Removed || actor.IsDead || !actor.IsAIControlled || (actor.IsIncapacitated && actor.Stun <= 0)
                || BerserkAI.IsBerserk(actor) || actor.CharacterHealth.GetAfflictionStrengthByIdentifier("aic_panic".ToIdentifier()) > 0
                || !states.TryGetValue(ai, out var state) || Timing.TotalTime >= state.Until || !state.SmokeFocus
                || LastSeenSearch.Alerted(actor) || !SmokeObscurant.Contains(attacker.WorldPosition)) return false;
            var combat = SpaceBackpackAI.ActiveCombat(actor);
            if (combat != null && !combat.Abandon && !combat.IsCompleted && combat.Enemy != attacker) return false;
            bool recent = Timing.TotalTime - state.LastSmokeSeen < 2;
            if (!recent && (state.Focus == null || state.Focus.Removed || state.Focus.Condition <= 0 || !Sees(actor, state.Focus))) return false;
            // A known smoke bank must lie on this incoming shot's direction. The shooter's
            // hidden coordinates qualify the event only; aim uses the observed bank snapshot.
            if (!IncomingFromKnownSmoke(state, attacker.WorldPosition)) return false;
            Stop(state);
            LastSeenSearch.SuppressSmoke(ai, attacker, state.FocusWorld, state.FocusSub);
            return true;
        }
        private static bool IncomingFromKnownSmoke(State state, Vector2 origin)
        {
            Vector2 observer = state.AI.Character.WorldPosition;
            var line = origin - observer;
            float length = line.LengthSquared();
            if (length < 1) return false;
            float u = MathHelper.Clamp(Vector2.Dot(state.FocusWorld - observer, line) / length, 0, 1);
            return Vector2.DistanceSquared(state.FocusWorld, observer + line * u) <= 250 * 250;
        }
        public void Initialize()
        {
            harmony = new Harmony("aic.cautious.investigation");
            try
            {
                harmony.Patch(AccessTools.Method(typeof(GameScreen), "Update"), postfix: new HarmonyMethod(GetType(), nameof(Think)));
                harmony.Patch(AccessTools.Method(typeof(HumanAIController), "Update", new[] { typeof(float) }),
                    postfix: new HarmonyMethod(GetType(), nameof(Posture)));
                PatchProjectiles();
                PatchSounds();
                harmony.Patch(AccessTools.Method(typeof(Character), "RecordKill"), postfix: new HarmonyMethod(GetType(), nameof(AfterKill)));
                harmony.Patch(AccessTools.Method(typeof(Character), "ApplyAttack"), prefix: new HarmonyMethod(GetType(), nameof(BeforeHit)),
                    postfix: new HarmonyMethod(GetType(), nameof(RangedHit)));
                harmony.Patch(AccessTools.Method(typeof(GameSession), "EndRound"), postfix: new HarmonyMethod(GetType(), nameof(Clear)));
            }
            catch (Exception e) { harmony.UnpatchSelf(); LuaCsLogger.LogError("[AIC CautiousInvestigation] " + e); }
        }
        private static void Clear()
        {
            foreach (var state in states.Values) Stop(state);
            states.Clear(); nextThink = 0;
            ClearFlights();
            soundLooks.Clear(); doorContext = null; doorTimes = new();
            suspiciousItems.Clear(); corpseSnapshot.Clear(); soundLookSnapshot.Clear(); stateSnapshot.Clear();
        }
        public void Dispose() { harmony?.UnpatchSelf(); Clear(); }
        public void PreInitPatching() { }
        public void OnLoadCompleted() { }
    }
}
