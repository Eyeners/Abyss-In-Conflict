using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.LuaCs;
using HarmonyLib;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    public sealed class LastSeenSearch : IAssemblyPlugin
    {
        private const double LoseDelay = 0.6, SearchTime = 8, SuppressionTime = 1.5;
        private sealed class Point : ISpatialEntity
        {
            public Vector2 Position { get; }
            public Submarine Submarine { get; }
            public Vector2 WorldPosition => Position + (Submarine?.Position ?? Vector2.Zero);
            public Vector2 SimPosition => ConvertUnits.ToSimUnits(Position);
            internal Point(Vector2 world, Submarine sub) { Submarine = sub; Position = world - (sub?.Position ?? Vector2.Zero); }
        }
        private sealed class Contact { internal double LastAnySeen; }
        private sealed class State
        {
            internal HumanAIController AI;
            internal Character Target;
            internal Point LastPosition;
            internal AIObjectiveCombat.CombatMode Mode;
            internal bool Searching, HasLastSeen, SmokeResponse;
            internal double Until, SuppressUntil;
            internal SearchObjective Objective;
        }
        private sealed class SearchObjective : AIObjective
        {
            private readonly State state;
            private AIObjectiveGoTo goTo;
            private AIObjectiveGetItem equip;
            private bool checkedPosition;
            private double nextEquip, smokeFireStart = -1;
            private float smokeFireDuration;
            public override Identifier Identifier { get; set; } = "aic_search_last_seen".ToIdentifier();
            protected override bool AllowInFriendlySubs => true;
            protected override bool AllowInAnySub => true;
            protected override bool AllowOutsideSubmarine => true;
            public override bool AllowAutomaticItemUnequipping => false;
            protected override bool ConcurrentObjectives => state?.SmokeResponse == true;
            internal SearchObjective(State state) : base(state.AI.Character, state.AI.ObjectiveManager, 1f, default)
            {
                this.state = state;
                AbandonWhenCannotCompleteSubObjectives = false;
            }
            protected override float GetPriority() => Valid(state) && state.Searching
                && !ShieldFormation.Controls(character)
                && !SmokeRetaliation.Active(character)
                ? AIObjectiveManager.MaxObjectivePriority - (state.SmokeResponse ? 0 : 5) : 0;
            protected override bool CheckObjectiveState() => !Valid(state) || !state.Searching || Timing.TotalTime >= state.Until;
            protected override void Act(float deltaTime)
            {
                if (CheckObjectiveState()) { Abandon = true; return; }
                var point = state.LastPosition;
                if (point == null || point.Submarine?.Removed == true) { Abandon = true; return; }
                if (state.SmokeResponse)
                {
                    // The observed smoke is an aiming point, never a destination to rush into.
                    // Equip/blocked shots/charging all remain stationary and keep the gun raised.
                    if (!character.HeldItems.Any(i => i.Condition > 0 && i.GetComponent<RangedWeapon>() != null)
                        && Timing.TotalTime >= nextEquip && character.Stun <= 0 && !character.BothHandsDisabled)
                    {
                        nextEquip = Timing.TotalTime + 1;
                        var weapon = character.Inventory?.AllItems.FirstOrDefault(i => i.Condition > 0 && i.GetComponent<RangedWeapon>() != null);
                        if (weapon != null)
                            TryAddSubObjective(ref equip, () => new AIObjectiveGetItem(character, weapon, objectiveManager, equip: true)
                            { SpeakIfFails = false, AllowStealing = false });
                    }
                    double elapsed = smokeFireStart < 0 ? 0 : Timing.TotalTime - smokeFireStart;
                    bool firing = smokeFireStart < 0 || elapsed < smokeFireDuration;
                    bool ready = Suppress(character, point, deltaTime, elapsed, state.Target, firing, continuous: true);
                    if (ready && smokeFireStart < 0)
                    {
                        smokeFireStart = Timing.TotalTime;
                        var gun = character.HeldItems.Select(i => i.GetComponent<RangedWeapon>()).FirstOrDefault(w => w != null);
                        smokeFireDuration = 0.25f + Math.Max((float)SuppressionTime, (gun?.MaxChargeTime ?? 0) + 0.5f);
                    }
                    return;
                }
                if (state.Mode != AIObjectiveCombat.CombatMode.Arrest && state.HasLastSeen && Timing.TotalTime < state.SuppressUntil && Suppress(character, point, deltaTime,
                    Timing.TotalTime - (state.Until - SearchTime), null)) return;
                character.ClearInput(InputType.Shoot);
                character.ClearInput(InputType.Aim);
                if (!checkedPosition)
                {
                    TryAddSubObjective(ref goTo, () => new AIObjectiveGoTo(point, character, objectiveManager)
                    {
                        SpeakIfFails = false, DebugLogWhenFails = false,
                        AllowGoingOutside = character.Submarine == null, CloseEnough = 65
                    }, onCompleted: () => checkedPosition = true, onAbandon: () => checkedPosition = true);
                    return;
                }
                // Scan around the fixed remembered point, never around the hidden character.
                float side = Math.Sin(Timing.TotalTime * 1.7) > 0 ? 1 : -1;
                character.CursorPosition = point.WorldPosition - (character.Submarine?.Position ?? Vector2.Zero)
                    + new Vector2(side * 150, 30);
            }
            internal void MaintainSmokePosture()
            {
                if (state.SmokeResponse && state.LastPosition != null)
                    AimAndHold(character, state.LastPosition, Timing.TotalTime - (state.Until - SearchTime), state.Target, clearShoot: false);
            }
        }
        private static readonly Dictionary<HumanAIController, State> states = new();
        private static readonly Dictionary<Character, Contact> contacts = new();
        private static readonly List<State> stateSnapshot = new();
        private static readonly List<KeyValuePair<Character, Contact>> contactSnapshot = new();
        private static readonly HashSet<Character> trackedTargets = new();
        private sealed class RemovedCombat { }
        private static ConditionalWeakTable<AIObjectiveCombat, RemovedCombat> removedCombats = new();
        private static double nextThink;
        private Harmony harmony;
        private static bool Authority => GameMain.NetworkMember?.IsClient != true;
        private static bool Valid(State state) => state.AI?.Character is Character actor && !actor.Removed && !actor.IsDead
            && (!actor.IsIncapacitated || (state.SmokeResponse && actor.Stun > 0)) && actor.IsAIControlled && state.Target != null && !state.Target.Removed
            && !state.Target.IsDead && !BerserkAI.IsBerserk(actor)
            && actor.CharacterHealth.GetAfflictionStrengthByIdentifier("aic_panic".ToIdentifier()) <= 0
            && (state.SmokeResponse || StationCrime.StationPursuit(actor, state.Target) || !HumanAIController.IsFriendly(actor, state.Target));
        internal static bool Alerted(Character observer) => observer?.AIController is HumanAIController ai
            && states.TryGetValue(ai, out var state) && state.Target?.Removed == false && !state.Target.IsDead
            && state.Searching && Timing.TotalTime < state.Until;
        internal static bool SearchingFor(Character observer, Character target) => observer?.AIController is HumanAIController ai
            && states.TryGetValue(ai, out var state) && state.Searching && state.Target == target;
        internal static bool Pursuing(Character observer, Character target) => observer?.AIController is HumanAIController ai
            && states.TryGetValue(ai, out var state) && state.Target == target;
        internal static bool TryLastSeen(Character observer, Character target, out Vector2 world)
        {
            world = default;
            if (observer?.AIController is not HumanAIController ai || !states.TryGetValue(ai, out var state)
                || state.Target != target || !state.HasLastSeen || state.LastPosition == null) return false;
            world = state.LastPosition.WorldPosition; return true;
        }
        internal static bool TryFormationContact(Character observer, out Character target, out Vector2 world)
        {
            target = null; world = default;
            if (observer?.AIController is not HumanAIController ai || !states.TryGetValue(ai, out var state)
                || !Valid(state) || !state.HasLastSeen || state.LastPosition == null
                || state.Searching && Timing.TotalTime >= state.Until) return false;
            target = state.Target; world = state.LastPosition.WorldPosition; return true;
        }
        internal static void SuppressSmoke(HumanAIController ai, Character attacker, Vector2 observedSmoke, Submarine sub)
        {
            if (!Authority) return;
            if (states.TryGetValue(ai, out var previous))
            {
                if (previous.SmokeResponse && previous.Searching && previous.Target == attacker && Timing.TotalTime < previous.Until) return;
                Stop(previous);
            }
            var state = new State { AI = ai, Target = attacker, Mode = AIObjectiveCombat.CombatMode.Defensive,
                LastPosition = new Point(observedSmoke, sub), SmokeResponse = true };
            states[ai] = state;
            if (!contacts.ContainsKey(attacker)) contacts[attacker] = new Contact { LastAnySeen = Timing.TotalTime };
            Begin(state);
        }

        private static bool Witness(Character observer, Character target)
        {
            if (observer == target || observer.Removed || observer.IsDead || observer.IsIncapacitated
                || observer.AIController == null
                || (HumanAIController.IsFriendly(observer, target)
                    && !(StationCrime.StationObserver(observer) && target.IsOnPlayerTeam))) return false;
            if (observer.CharacterHealth.GetAfflictionStrengthByIdentifier("aic_panic".ToIdentifier()) > 0
                && !OpticalCamouflageAI.Known(observer, target)) return false;
            bool tracking = observer.AIController is HumanAIController trackingAI
                && states.TryGetValue(trackingAI, out var tracked) && tracked.Target == target && !tracked.Searching;
            if (observer.AIController is EnemyAIController trackingEnemy && trackingEnemy.SelectedAiTarget?.Entity == target)
                tracking = true;
            if (tracking) return OpticalCamouflageAI.Unobstructed(observer, target);
            if (observer.Submarine != target.Submarine) return false;
            float range = 1000;
            if (observer.AIController is HumanAIController human)
                range = observer.Submarine != null ? human.enemySpotDistanceInside : human.enemySpotDistanceOutside;
            else if (observer.AIController is EnemyAIController enemy)
                range = target.AiTarget?.SightRange * enemy.Sight ?? 0;
            if (Vector2.DistanceSquared(observer.WorldPosition, target.WorldPosition) > range * range) return false;
            return OpticalCamouflageAI.VisibleForTracking(observer, target);
        }
        private static void Think()
        {
            if (!Authority || Timing.TotalTime < nextThink) return;
            double now = Timing.TotalTime;
            nextThink = now + 0.15;
            var characters = Character.CharacterList;
            foreach (var actor in characters)
            {
                if (actor.Removed || actor.IsDead || actor.IsIncapacitated || !actor.IsAIControlled
                    || BerserkAI.IsBerserk(actor) || actor.AIController is not HumanAIController ai) continue;
                var combat = SpaceBackpackAI.ActiveCombat(actor);
                if (combat?.Enemy == null || BrutalSlaughter.IsPanicCombat(combat) || combat.Abandon || combat.IsCompleted
                    || (combat.Mode != AIObjectiveCombat.CombatMode.Offensive && combat.Mode != AIObjectiveCombat.CombatMode.Defensive
                        && !(combat.Mode == AIObjectiveCombat.CombatMode.Arrest && StationCrime.StationObserver(actor)))) continue;
                if (!states.TryGetValue(ai, out var state) || state.Target != combat.Enemy)
                {
                    if (state != null) Stop(state);
                    states[ai] = state = new State { AI = ai, Target = combat.Enemy, Mode = combat.Mode,
                        LastPosition = new Point(actor.WorldPosition, actor.Submarine) };
                }
                if (!contacts.ContainsKey(state.Target)) contacts[state.Target] = new Contact { LastAnySeen = now };
            }
            stateSnapshot.Clear();
            stateSnapshot.AddRange(states.Values);
            trackedTargets.Clear();
            foreach (var state in stateSnapshot) trackedTargets.Add(state.Target);
            contactSnapshot.Clear();
            foreach (var pair in contacts) contactSnapshot.Add(pair);
            foreach (var pair in contactSnapshot)
            {
                var target = pair.Key;
                if (target.Removed || target.IsDead || !trackedTargets.Contains(target))
                { contacts.Remove(target); continue; }
                bool anyVisible = false;
                foreach (var observer in characters)
                {
                    if (!Witness(observer, target)) continue;
                    anyVisible = true;
                    if (observer.AIController is HumanAIController ai && states.TryGetValue(ai, out var own) && own.Target == target)
                    {
                        own.LastPosition = new Point(target.WorldPosition, target.Submarine);
                        own.HasLastSeen = true;
                        own.SmokeResponse = false;
                        if (own.Searching)
                        {
                            Stop(own);
                            own.AI.AddCombatObjective(own.Mode, target);
                        }
                    }
                }
                if (anyVisible) pair.Value.LastAnySeen = now;
            }
            foreach (var state in stateSnapshot)
            {
                if (!Valid(state) || (state.Searching && now >= state.Until))
                { Stop(state); states.Remove(state.AI); continue; }
                if (!state.Searching && contacts.TryGetValue(state.Target, out var contact)
                    && now - contact.LastAnySeen >= LoseDelay) Begin(state);
            }
        }
        private static void Begin(State state)
        {
            state.Searching = true;
            state.Until = Timing.TotalTime + SearchTime;
            state.SuppressUntil = Timing.TotalTime + SuppressionTime;
            OpticalCamouflageAI.Forget(state.AI.Character, state.Target);
            // Abandon only combat against this target. Existing orders remain on the manager.
            foreach (var root in state.AI.ObjectiveManager.Objectives.ToArray())
                foreach (var objective in root.GetSubObjectivesRecursive(true).ToArray())
                    if (objective is AIObjectiveCombat combat && combat.Enemy == state.Target)
                    {
                        removedCombats.GetValue(combat, _ => new());
                        combat.Abandon = true;
                        state.AI.ObjectiveManager.Objectives.Remove(combat);
                    }
            state.AI.Character.ClearInput(InputType.Shoot);
            state.Objective = new SearchObjective(state);
            state.AI.ObjectiveManager.AddObjective(state.Objective);
            state.AI.SortTimer = 0;
        }
        private static void Stop(State state)
        {
            if (state.Objective != null)
            {
                state.Objective.Abandon = true;
                state.AI.ObjectiveManager.Objectives.Remove(state.Objective);
                state.Objective = null;
                state.AI.Character.ClearInput(InputType.Shoot);
                state.AI.Character.ClearInput(InputType.Aim);
            }
            state.Searching = false;
            state.AI.SortTimer = 0;
        }
        private static bool NewCombat(HumanAIController __instance, Character target)
        {
            if (!Authority) return true;
            if (SmokeRetaliation.Active(__instance.Character)) return false;
            if (CautiousInvestigation.DivertSmokeCombat(__instance, target)) return false;
            if (!states.TryGetValue(__instance, out var state) || !state.Searching || state.Target != target) return true;
            if (!Witness(__instance.Character, target)) return false;
            Stop(state); return true;
        }
        private static bool CombatAct(AIObjectiveCombat __instance)
            => !Authority || !SearchingFor(__instance.character, __instance.Enemy);
        private static void CombatPriority(AIObjectiveCombat __instance, ref float __result)
        {
            if (Authority && SearchingFor(__instance.character, __instance.Enemy)) __result = 0;
        }
        private static bool Deselected(AIObjectiveCombat __instance) => !removedCombats.TryGetValue(__instance, out _);
        private static void Posture(HumanAIController __instance)
        {
            if (Authority && !SmokeRetaliation.Active(__instance.Character)
                && states.TryGetValue(__instance, out var state) && Valid(state) && state.Searching
                && __instance.ObjectiveManager.CurrentObjective == state.Objective) state.Objective?.MaintainSmokePosture();
        }
        private static Item AimAndHold(Character actor, Point point, double elapsed, Character smokeAttacker, bool clearShoot = true)
        {
            Vector2 aim = point.WorldPosition;
            if (smokeAttacker != null) aim += new Vector2((float)Math.Cos(elapsed * 8) * 30, (float)Math.Sin(elapsed * 12) * 60);
            actor.CursorPosition = aim - (actor.Submarine?.Position ?? Vector2.Zero);
            actor.AIController.SteeringManager.Reset();
            actor.AnimController.TargetMovement = Vector2.Zero;
            actor.ClearInput(InputType.Left); actor.ClearInput(InputType.Right); actor.ClearInput(InputType.Run);
            if (clearShoot) actor.ClearInput(InputType.Shoot);
            var weapon = actor.HeldItems.FirstOrDefault(i => i.Condition > 0 && i.GetComponent<RangedWeapon>() != null);
            if (weapon != null && actor.CanAim) actor.SetInput(InputType.Aim, false, true);
            else actor.ClearInput(InputType.Aim);
            return weapon;
        }
        private static bool Suppress(Character actor, Point point, float dt, double elapsed, Character smokeAttacker,
            bool fire = true, bool continuous = false)
        {
            Item weapon = AimAndHold(actor, point, elapsed, smokeAttacker);
            if (weapon == null || actor.Stun > 0 || !actor.CanAim || !actor.CanSeeTarget(point, checkFacing: false)) return false;
            if (continuous && elapsed <= 0 && weapon.GetComponent<RangedWeapon>()?.ReloadTimer > 0) return false;
            Vector2 delta = actor.CursorWorldPosition - actor.WorldPosition;
            float length = delta.Length();
            if (length < 100) return false;
            Vector2 direction = delta / length;
            foreach (var other in Character.CharacterList)
            {
                if (other == actor || other == smokeAttacker || other.Removed || other.IsDead || !HumanAIController.IsFriendly(actor, other)) continue;
                Vector2 offset = other.WorldPosition - actor.WorldPosition;
                float along = Vector2.Dot(offset, direction);
                if (along > 0 && along < length && (offset - direction * along).LengthSquared() < 50 * 50) return false;
            }
            // Continuous native Use lets charge weapons charge; their own reload timer limits fire rate.
            if (fire && elapsed >= 0.25 && (continuous || elapsed % 0.55 < 0.2))
            {
                actor.SetInput(InputType.Shoot, false, true);
                weapon.Use(dt, actor);
            }
            return true;
        }
        public void Initialize()
        {
            harmony = new Harmony("aic.last.seen.search");
            try
            {
                harmony.Patch(AccessTools.Method(typeof(GameScreen), "Update"), postfix: new HarmonyMethod(GetType(), nameof(Think)));
                harmony.Patch(AccessTools.Method(typeof(HumanAIController), "AddCombatObjective"), prefix: new HarmonyMethod(GetType(), nameof(NewCombat)));
                harmony.Patch(AccessTools.Method(typeof(HumanAIController), "Update", new[] { typeof(float) }),
                    postfix: new HarmonyMethod(GetType(), nameof(Posture)));
                harmony.Patch(AccessTools.Method(typeof(AIObjectiveCombat), "Act"), prefix: new HarmonyMethod(GetType(), nameof(CombatAct)));
                harmony.Patch(AccessTools.Method(typeof(AIObjectiveCombat), "GetPriority"), postfix: new HarmonyMethod(GetType(), nameof(CombatPriority)));
                harmony.Patch(AccessTools.Method(typeof(AIObjectiveCombat), "OnDeselected"), prefix: new HarmonyMethod(GetType(), nameof(Deselected)));
                harmony.Patch(AccessTools.Method(typeof(GameSession), "EndRound"), postfix: new HarmonyMethod(GetType(), nameof(Clear)));
            }
            catch (Exception e) { harmony.UnpatchSelf(); LuaCsLogger.LogError("[AIC LastSeenSearch] " + e); }
        }
        private static void Clear()
        {
            foreach (var state in states.Values) Stop(state);
            states.Clear(); contacts.Clear(); removedCombats = new(); nextThink = 0;
            stateSnapshot.Clear(); contactSnapshot.Clear(); trackedTargets.Clear();
        }
        public void Dispose() { harmony?.UnpatchSelf(); Clear(); }
        public void PreInitPatching() { }
        public void OnLoadCompleted() { }
    }
}
