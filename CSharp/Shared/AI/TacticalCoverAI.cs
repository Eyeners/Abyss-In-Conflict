using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Items.Components;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    internal static partial class TacticalCoverAI
    {
        private sealed class Config
        {
            internal readonly bool Enabled;
            internal Config(CharacterParams p) => Enabled = p.MainElement.GetAttributeBool("aicusecover", true);
        }
        private sealed class State
        {
            internal Character Actor, Enemy;
            internal TacticalCover Cover;
            internal CoverGoTo GoTo;
            internal readonly Dictionary<TacticalCover, double> Failed = new();
            internal double NextPick, Started, ProgressAt;
            internal Vector2 ProgressPosition, ExitPosition;
            internal Item LastWeapon;
            internal bool Waiting, AmmoRetreat, AtRear;
            internal int CrawlBefore = -1;
            internal bool Evacuating;
            internal bool Holding;
            internal bool Inputs;
            internal bool Watching;
            internal double NextSightCheck, ObstructedSince = -1;
        }
        private sealed class CoverPoint : ISpatialEntity
        {
            private readonly State state;
            internal CoverPoint(State state) { this.state = state; }
            public Vector2 Position => Destination(state);
            public Vector2 WorldPosition => Position + (Submarine?.Position ?? Vector2.Zero);
            public Vector2 SimPosition => FarseerPhysics.ConvertUnits.ToSimUnits(Position);
            public Submarine Submarine => state.Cover?.Item.Submarine ?? state.Actor.Submarine;
        }
        private sealed class CoverGoTo : AIObjectiveGoTo
        {
            private readonly State state;
            internal CoverGoTo(State state, HumanAIController ai)
                : base(new CoverPoint(state), state.Actor, ai.ObjectiveManager, getDivingGearIfNeeded: false)
            {
                this.state = state;
                CloseEnough = 5;
                SpeakIfFails = false;
                AllowGoingOutside = false;
                ForceWalkPermanently = false;
                ExtraNodeFilter = node => node.Waypoint.CurrentHull != null && node.Waypoint.Submarine == state.Actor.Submarine;
            }
            protected override bool AllowInFriendlySubs => true;
            protected override bool AllowInAnySub => true;
            protected override float GetPriority() => state.Evacuating || state.AmmoRetreat && !state.AtRear || Valid(state) && !Arrived(state) ? AIObjectiveManager.MaxObjectivePriority : 0;
        }
        private static readonly Dictionary<Character, State> states = new();
        private static ConditionalWeakTable<CharacterParams, Config> configs = new();
        private static double nextCleanup;
        private static double nextOwnerCheck;
        private static bool externalEnemyControl;
        internal static bool Ranged(Character actor) => actor != null && actor.HeldItems.Any(i => i.Condition > 0
            && (i.GetComponent<RangedWeapon>() != null || i.HasTag("weapon".ToIdentifier()) && i.GetComponent<RepairTool>() != null));
        private static Character Target(AIController ai, bool allowRetreat = false)
        {
            if (ai is HumanAIController human)
                return human.ObjectiveManager.Objectives.OfType<AIObjectiveCombat>().FirstOrDefault(c => !c.Abandon && !c.IsCompleted
                    && !BrutalSlaughter.IsPanicCombat(c) && (c.Mode == AIObjectiveCombat.CombatMode.Offensive
                        || c.Mode == AIObjectiveCombat.CombatMode.Defensive || allowRetreat && c.Mode == AIObjectiveCombat.CombatMode.Retreat))?.Enemy;
            if (ai is EnemyAIController monster && monster.IsInAggressiveState)
                return monster.SelectedAiTarget?.Entity as Character
                    ?? (monster.SelectedAiTarget?.Entity as Item)?.ParentInventory?.Owner as Character;
            return null;
        }
        private static bool Eligible(Character actor, bool allowStun = false, bool allowUnarmed = false) => TacticalCover.CanOccupy(actor)
            && (TacticalCoverSystem.Safe(actor) || allowStun && actor.Stun > 0 && !actor.IsUnconscious) && actor.IsAIControlled
            && (Ranged(actor) || allowUnarmed && !Melee(actor))
            && actor.AnimController is HumanoidAnimController && !actor.InWater && actor.CurrentHull != null
            && (allowStun && actor.Stun > 0 || !actor.IsRagdolled && !actor.IsForceRagdolled && actor.Stun <= 0) && !actor.IsAttachedToController()
            && !HoverBike.Riding(actor) && !HoverJetpack.Flying(actor) && !HumanJumpClimb.ClimbingOrMantling(actor)
            && GameMain.World.Gravity.LengthSquared() > 0.01f
            && !BerserkAI.IsBerserk(actor) && actor.CharacterHealth.GetAfflictionStrengthByIdentifier("aic_panic".ToIdentifier()) <= 0
            && configs.GetValue(actor.Params, p => new Config(p)).Enabled;
        private static bool Melee(Character actor) => actor != null && actor.HeldItems.Any(i => i.Condition > 0
            && i.Components.Any(component => component.GetType().Name == "MeleeWeapon"));
        private static ItemComponent RangedComponent(Item item) => (ItemComponent)item?.GetComponent<RangedWeapon>()
            ?? (item?.HasTag("weapon".ToIdentifier()) == true ? item.GetComponent<RepairTool>() : null);
        private static bool Empty(State state)
        {
            Item first = null;
            foreach (var item in state.Actor.HeldItems)
            {
                var component = RangedComponent(item);
                if (component == null) continue;
                first ??= item;
                if (item.Condition > 0 && !component.IsEmpty(state.Actor))
                { state.LastWeapon = item; return false; }
            }
            if (first != null) { state.LastWeapon = first; return true; }
            return state.LastWeapon != null && !state.LastWeapon.Removed && state.LastWeapon.IsOwnedBy(state.Actor)
                && (state.LastWeapon.Condition <= 0 || RangedComponent(state.LastWeapon)?.IsEmpty(state.Actor) == true);
        }
        private static bool Eligible(State state, bool allowStun = false) => Eligible(state.Actor, allowStun,
            allowUnarmed: state.AmmoRetreat || Empty(state));
        private static Vector2 Destination(State state) => state.Evacuating || state.Waiting || state.AmmoRetreat
            ? state.ExitPosition : state.Cover?.PositionFor(state.Actor) ?? state.Actor.Position;
        private static void ResetTravelClock(State state)
        {
            state.Started = state.ProgressAt = Timing.TotalTime;
            state.ProgressPosition = state.Actor.Position;
        }
        private static bool PauseForStun(State state)
        {
            if (state?.Cover == null || state.Actor.Stun <= 0 || !Eligible(state, allowStun: true)
                || !state.Cover.Available || state.Actor.Submarine != state.Cover.Item.Submarine
                || !state.Evacuating && !state.AmmoRetreat && !Valid(state)) return false;
            ResetTravelClock(state);
            state.Holding = false;
            state.Actor.ClearInput(InputType.Crouch);
            state.Actor.ClearInput(InputType.Run);
            if (state.Actor.AnimController is HumanoidAnimController animation) animation.Crouching = false;
            return true;
        }
        internal static bool ElectricalMovementImpaired(Character actor)
            // Vanilla spasm starts at 40; residual charge below that is not an exemption.
            => actor.CharacterHealth.GetAfflictionStrengthByIdentifier("electricshock".ToIdentifier()) >= 40
                || actor.CharacterHealth.GetAfflictionStrengthByIdentifier("electricshockwearoff".ToIdentifier()) > 0;
        private static Character Intruder(TacticalCover cover, AIController ai)
        {
            var target = Target(ai);
            if (TacticalCoverSystem.Safe(target) && target.Submarine == cover.Item.Submarine && cover.Contains(target.WorldPosition)) return target;
            if (ai is HumanAIController human)
                foreach (var combat in human.ObjectiveManager.Objectives.OfType<AIObjectiveCombat>())
                    if (!combat.Abandon && !combat.IsCompleted && !BrutalSlaughter.IsPanicCombat(combat)
                        && TacticalCoverSystem.Safe(combat.Enemy) && combat.Enemy.Submarine == cover.Item.Submarine
                        && cover.Contains(combat.Enemy.WorldPosition)) return combat.Enemy;
            return null;
        }
        private static bool Valid(State state) => state.Cover?.Available == true && (state.Waiting || state.Cover.Reserved(state.Actor))
            && (Ranged(state.Actor) || !Melee(state.Actor) && Empty(state))
            && state.Actor.Submarine == state.Cover.Item.Submarine
            && (state.Watching ? CautiousInvestigation.TryCoverWatch(state.Actor, out _) : TacticalCoverSystem.Safe(state.Enemy) && !Melee(state.Enemy));
        private static bool Arrived(State state)
        {
            if (!Valid(state)) return false;
            if (state.Waiting) return Math.Abs(state.Actor.Position.X - state.ExitPosition.X) <= (state.Holding ? 12 : 6)
                && Math.Abs(state.Actor.Position.Y - state.ExitPosition.Y) <= 60;
            var local = state.Cover.Local(state.Actor.WorldPosition)
                - state.Cover.Local(Destination(state) + (state.Actor.Submarine?.Position ?? Vector2.Zero));
            // A standing collider can be above the cover before crouching lowers it.
            return Math.Abs(local.X) <= FarseerPhysics.ConvertUnits.ToSimUnits(state.Holding ? 12 : 6)
                && Math.Abs(local.Y) <= state.Cover.Item.body.GetSize().Y * 0.5f + FarseerPhysics.ConvertUnits.ToSimUnits(60);
        }
        private static void Release(State state)
        {
            state.ObstructedSince = -1; state.NextSightCheck = 0;
            state.Watching = false;
            state.Evacuating = false;
            state.Holding = false;
            state.Waiting = state.AmmoRetreat = state.AtRear = false;
            RestoreCrawl(state);
            state.Cover?.Unreserve(state.Actor);
            state.Cover = null;
            if (state.GoTo != null)
            {
                state.GoTo.Abandon = true;
                if (state.Actor.AIController is HumanAIController human)
                { human.ObjectiveManager.Objectives.Remove(state.GoTo); human.SortTimer = 0; }
                state.GoTo = null;
            }
            if (state.Inputs && !state.Actor.Removed)
            {
                state.Actor.ClearInput(InputType.Crouch); state.Actor.ClearInput(InputType.Run);
                if (state.Actor.AnimController is HumanoidAnimController animation) animation.Crouching = false;
            }
            state.Inputs = false;
        }
        private static void Failed(State state)
        {
            if (state.Cover != null) state.Failed[state.Cover] = Timing.TotalTime + Math.Max(0.5f, state.Cover.RetryDelay);
            Release(state); state.NextPick = Timing.TotalTime + 0.25;
        }
        private static IndoorsSteeringManager Steering(AIController ai)
            => ai is HumanAIController human ? human.PathSteering : ai.SteeringManager as IndoorsSteeringManager;
        internal static bool SafeApproach(Vector2 start, Vector2 end, Vector2 enemy, float clearance)
        {
            Vector2 threat = enemy - start, travel = end - start;
            float distanceSquared = threat.LengthSquared();
            if (distanceSquared < 0.01f) return false;
            // Do not pick a point beyond the known opponent, even if it is empty.
            if (Vector2.Dot(travel, threat) >= distanceSquared) return false;
            float t = travel.LengthSquared() < 0.01f ? 0 : Math.Clamp(Vector2.Dot(threat, travel) / travel.LengthSquared(), 0, 1);
            float minimum = Math.Min(Math.Max(0, clearance), (float)Math.Sqrt(distanceSquared));
            return Vector2.DistanceSquared(start + travel * t, enemy) + 0.01f >= minimum * minimum;
        }
        private static bool Reachable(State state, AIController ai, Vector2 destination, float enemyClearance = -1)
        {
            Vector2 enemy = state.Enemy?.Position ?? Vector2.Zero;
            if (enemyClearance >= 0 && !SafeApproach(state.Actor.Position, destination, enemy, enemyClearance)) return false;
            var path = Steering(ai)?.PathFinder.FindPath(state.Actor.SimPosition,
                FarseerPhysics.ConvertUnits.ToSimUnits(destination), state.Actor.Submarine,
                nodeFilter: n => n.Waypoint.CurrentHull != null && n.Waypoint.Submarine == state.Actor.Submarine);
            if (path == null || path.Unreachable || path.HasOutdoorsNodes) return false;
            if (enemyClearance >= 0)
            {
                Vector2 previous = state.Actor.Position;
                foreach (var node in path.Nodes)
                {
                    if (!SafeApproach(previous, node.Position, enemy, enemyClearance)) return false;
                    previous = node.Position;
                }
                if (!SafeApproach(previous, destination, enemy, enemyClearance)) return false;
            }
            return true;
        }
        private static Vector2 RearPosition(State state, TacticalCover cover)
        {
            float side = state.Enemy.WorldPosition.X >= cover.Item.WorldPosition.X ? -1 : 1;
            int rank = 0;
            var occupied = states.Values.Where(s => s != state && s.Cover == cover && (s.Waiting || s.AmmoRetreat))
                .Select(s => s.ExitPosition.X).ToArray();
            float extent = FarseerPhysics.ConvertUnits.ToDisplayUnits(cover.Item.body.GetSize().Length()) * 0.5f;
            float x;
            do { x = cover.Item.Position.X + side * (extent + 45 + 45 * rank++); }
            while (occupied.Any(other => Math.Abs(other - x) < 30));
            return new Vector2(x, state.Actor.Position.Y);
        }
        private static void AddGoTo(State state, AIController ai)
        {
            if (ai is HumanAIController human)
            { state.GoTo = new CoverGoTo(state, human); human.ObjectiveManager.AddObjective(state.GoTo); human.SortTimer = 0; }
        }
        private static void RestoreCrawl(State state)
        {
            if (state.CrawlBefore >= 0 && ActiveCrawl.Level(state.Actor) == 2)
                ActiveCrawl.SetAILevel(state.Actor, state.CrawlBefore);
            state.CrawlBefore = -1;
        }
        private static void Crawl(State state)
        {
            if (state.CrawlBefore < 0) state.CrawlBefore = ActiveCrawl.Level(state.Actor);
            ActiveCrawl.SetAILevel(state.Actor, 2);
            state.Actor.ClearInput(InputType.Run);
        }
        private static bool BeginAmmoRetreat(State state, AIController ai)
        {
            Vector2 rear = RearPosition(state, state.Cover);
            if (!Reachable(state, ai, rear)) return false;
            state.Cover.Unreserve(state.Actor);
            state.Waiting = state.Holding = false;
            state.AmmoRetreat = true; state.AtRear = false; state.ExitPosition = rear;
            ResetTravelClock(state); Crawl(state);
            if (state.GoTo == null) AddGoTo(state, ai);
            return true;
        }
        private static bool Pick(State state, AIController ai)
        {
            var steering = Steering(ai);
            if (steering == null || Empty(state)) return false;
            foreach (var cover in TacticalCover.Live)
                foreach (var occupant in cover.Occupants.ToArray())
                    if (occupant != null && (!states.TryGetValue(occupant, out var reserved) || reserved.Cover != cover
                        || !Eligible(reserved, allowStun: true))) cover.Unreserve(occupant);
            foreach (var cover in TacticalCover.ForSubmarine(state.Actor.Submarine).Where(c => c.Available && c.Item.CurrentHull != null
                && c.Item.Submarine == state.Actor.Submarine
                && c.Occupants.All(o => o == null || HumanAIController.IsFriendly(state.Actor, o))
                && Intruder(c, ai) == null
                && Vector2.DistanceSquared(c.Item.WorldPosition, state.Actor.WorldPosition) <= c.SearchRange * c.SearchRange
                && (!state.Failed.TryGetValue(c, out double until) || Timing.TotalTime >= until))
                .OrderBy(c => c.Item.CurrentHull == state.Actor.CurrentHull ? 0 : 1)
                .ThenBy(c => c.HasSpace ? 0 : 1)
                .ThenBy(c => Vector2.DistanceSquared(c.Item.WorldPosition, state.Actor.WorldPosition)).Take(8))
            {
                if (!cover.HasSpace && Reachable(state, ai, cover.Item.Position, cover.EnemyClearance))
                {
                    foreach (var occupant in cover.Occupants)
                        if (occupant != null && states.TryGetValue(occupant, out var watcher) && watcher.Watching)
                        { Release(watcher); watcher.NextPick = Timing.TotalTime + 4; break; }
                }
                bool waiting = !cover.HasSpace;
                Vector2 point = waiting ? RearPosition(state, cover) : cover.Item.Position;
                if (!Reachable(state, ai, point, cover.EnemyClearance))
                { state.Failed[cover] = Timing.TotalTime + cover.RetryDelay; continue; }
                state.Cover = cover; state.Waiting = waiting; state.ExitPosition = point;
                if (!waiting && !cover.Reserve(state.Actor)) { state.Cover = null; continue; }
                state.Started = state.ProgressAt = Timing.TotalTime;
                state.ProgressPosition = state.Actor.Position;
                AddGoTo(state, ai);
                return true;
            }
            return false;
        }
        private static void Hold(Character actor, bool standing = false)
        {
            actor.AIController.SteeringManager.Reset();
            actor.AnimController.TargetMovement = Vector2.Zero;
            actor.ClearInput(InputType.Left); actor.ClearInput(InputType.Right);
            actor.ClearInput(InputType.Run);
            if (standing) actor.ClearInput(InputType.Crouch);
            else actor.SetInput(InputType.Crouch, hit: false, held: true);
            // HumanAI writes Crouching directly from its ceiling check before clearing
            // inputs. Setting an input alone cannot retain the actual animation state.
            if (actor.AnimController is HumanoidAnimController animation) animation.Crouching = !standing;
        }
        private static bool BeginExit(State state, AIController ai)
        {
            var cover = state.Cover;
            var steering = Steering(ai);
            if (cover == null || steering == null) return false;
            // Both occupants are inside the protective volume. Leave its bounds;
            // no enemy-facing side or intervening-wall test belongs to this cover.
            float width = FarseerPhysics.ConvertUnits.ToDisplayUnits(cover.Item.body.GetSize().Length()) * 0.5f + 60;
            float direction = state.Actor.WorldPosition.X >= state.Enemy.WorldPosition.X ? 1 : -1;
            foreach (float side in new[] { direction, -direction })
            {
                Vector2 destination = new Vector2(cover.Item.Position.X + width * side, state.Actor.Position.Y);
                var path = steering.PathFinder.FindPath(state.Actor.SimPosition,
                    FarseerPhysics.ConvertUnits.ToSimUnits(destination), state.Actor.Submarine,
                    nodeFilter: n => n.Waypoint.CurrentHull != null && n.Waypoint.Submarine == state.Actor.Submarine);
                if (path == null || path.Unreachable || path.HasOutdoorsNodes) continue;
                Failed(state);
                state.Cover = cover; state.Evacuating = true; state.ExitPosition = destination;
                state.Started = state.ProgressAt = Timing.TotalTime; state.ProgressPosition = state.Actor.Position;
                if (ai is HumanAIController human)
                { state.GoTo = new CoverGoTo(state, human); human.ObjectiveManager.AddObjective(state.GoTo); human.SortTimer = 0; }
                return true;
            }
            Failed(state); return false;
        }
        private static void Step(AIController ai, float deltaTime)
        {
            if (!TacticalCoverSystem.Authority) return;
            var actor = ai.Character;
            states.TryGetValue(actor, out var state);
            if (ShieldFormation.Controls(actor))
            { if (state != null) Release(state); return; }
            if (state == null && TacticalCover.Live.Count == 0) return;
            if (PauseForStun(state)) return;
            // Recovery also affects evacuation, not just entering the cover.
            if (state?.Cover != null && Eligible(state) && ElectricalMovementImpaired(actor)) ResetTravelClock(state);
            var enemy = Target(ai, allowRetreat: state?.Cover != null);
            if (enemy == null && (state == null || state.Cover == null || state.Watching)
                && WatchStep(ai, deltaTime, ref state)) return;
            if (state?.Watching == true)
            {
                // A confirmed enemy promotes the same reservation to combat.
                if (enemy != null) { state.Watching = false; state.Enemy = enemy; }
                else Release(state);
            }
            // A blocked firing line can hand combat over to our existing last-seen
            // search. Keep this position for that search's lifetime, without granting
            // sight or taking a fresh enemy position through an obstruction.
            if (enemy == null && state?.Cover != null && LastSeenSearch.SearchingFor(actor, state.Enemy)) enemy = state.Enemy;
            if (enemy == null && state?.Cover != null && LastSeenSearch.Pursuing(actor, state.Enemy)) enemy = state.Enemy;
            if (enemy == null && state?.Cover != null && !state.AtRear && Empty(state)) enemy = state.Enemy;
            var intruder = state?.Cover != null && !state.Evacuating ? Intruder(state.Cover, ai) : null;
            if (state?.Cover != null && Eligible(actor) && !state.Evacuating
                && intruder != null
                && state.Cover.Contains(actor.WorldPosition, 6))
            { state.Enemy = intruder; BeginExit(state, ai); }
            if (state?.Evacuating == true)
            {
                if (!Eligible(actor) || !state.Cover.Available || !state.Cover.Contains(actor.WorldPosition, 12)
                    || Timing.TotalTime - state.Started > state.Cover.MoveTimeout || state.GoTo?.Abandon == true)
                { Release(state); state.NextPick = 0; }
                else { Move(state, ai, deltaTime, FarseerPhysics.ConvertUnits.ToSimUnits(state.ExitPosition)); return; }
            }
            if (!(state == null ? Eligible(actor) : Eligible(state))
                || enemy != null && (Melee(enemy) || state?.Enemy != enemy && !Ranged(enemy)))
            { if (state != null) { Release(state); state.Enemy = null; } return; }
            if (!TacticalCoverSystem.Safe(enemy))
            {
                if (state != null) { Release(state); state.Enemy = null; }
                return;
            }
            if (TacticalCover.Live.Count == 0)
            {
                if (state != null) { Release(state); state.Enemy = null; }
                return;
            }
            if (state == null) states.Add(actor, state = new State { Actor = actor });
            // Switching between ranged opponents does not invalidate this volume cover.
            if (state.Enemy != enemy) { state.Enemy = enemy; state.NextPick = 0; state.ObstructedSince = -1; }
            bool empty = Empty(state);
            if (state.Cover != null && !state.Evacuating && empty && !state.AmmoRetreat)
            {
                if (!BeginAmmoRetreat(state, ai))
                { Release(state); state.NextPick = Timing.TotalTime + 1; return; }
            }
            if (state.AmmoRetreat)
            {
                if (!empty && Ranged(actor)) { Release(state); state.NextPick = 0; }
                else if (!state.Cover.Available || state.Cover.Item.Submarine != actor.Submarine)
                { Release(state); return; }
                else
                {
                    Crawl(state);
                    if (state.AtRear) return; // Native combat is free to find/reload ammunition here.
                    if (Math.Abs(actor.Position.X - state.ExitPosition.X) <= 8 && Math.Abs(actor.Position.Y - state.ExitPosition.Y) <= 60)
                    {
                        state.AtRear = true;
                        if (state.GoTo != null)
                        {
                            state.GoTo.Abandon = true;
                            if (ai is HumanAIController human) { human.ObjectiveManager.Objectives.Remove(state.GoTo); human.SortTimer = 0; }
                            state.GoTo = null;
                        }
                        ai.SteeringManager.Reset(); return;
                    }
                    if (Stuck(state)) { Failed(state); return; }
                    Move(state, ai, deltaTime, FarseerPhysics.ConvertUnits.ToSimUnits(state.ExitPosition), crawl: true); return;
                }
            }
            if (state.Cover != null && !Valid(state)) { Release(state); state.NextPick = 0; }
            if (state.Cover == null && Timing.TotalTime >= state.NextPick)
            { state.NextPick = Timing.TotalTime + 1; Pick(state, ai); }
            if (state.Cover == null) return;
            if (state.Waiting && state.Cover.HasSpace && !empty && Timing.TotalTime >= state.NextPick)
            {
                state.NextPick = Timing.TotalTime + 1;
                if (Reachable(state, ai, state.Cover.Item.Position, state.Cover.EnemyClearance) && state.Cover.Reserve(actor))
                { state.Waiting = state.Holding = false; ResetTravelClock(state); }
            }
            state.Inputs = true;
            if (Arrived(state))
            {
                if (DeadAngle(state))
                {
                    Failed(state);
                    // Give the existing combat/search controller time to reposition
                    // rather than immediately reserving another equally blind slot.
                    state.NextPick = Timing.TotalTime + 4;
                    return;
                }
                // Time spent holding cover is not failed travel time. If displaced,
                // allow a fresh approach instead of instantly blacklisting this cover.
                state.Started = state.ProgressAt = Timing.TotalTime;
                state.ProgressPosition = actor.Position;
                state.Holding = true;
                Hold(actor, standing: state.Waiting);
                return;
            }
            if (Stuck(state)) { Failed(state); return; }
            if (!SafeApproach(actor.Position, Destination(state), state.Enemy.Position, state.Cover.EnemyClearance))
            { Failed(state); return; }
            Move(state, ai, deltaTime, FarseerPhysics.ConvertUnits.ToSimUnits(Destination(state)));
        }
        private static bool Stuck(State state)
        {
            var actor = state.Actor;
            if (Vector2.DistanceSquared(actor.Position, state.ProgressPosition) >= 10 * 10)
            { state.ProgressPosition = actor.Position; state.ProgressAt = state.Started = Timing.TotalTime; }
            bool tryingToMove = actor.AnimController.TargetMovement.LengthSquared() > 0.01f
                || actor.IsKeyDown(InputType.Left) || actor.IsKeyDown(InputType.Right);
            if (!tryingToMove) state.ProgressAt = Timing.TotalTime;
            return Timing.TotalTime - state.Started > state.Cover.MoveTimeout || tryingToMove && Timing.TotalTime - state.ProgressAt > 3;
        }
        private static void Move(State state, AIController ai, float deltaTime, Vector2 destination, bool crawl = false)
        {
            var actor = state.Actor;
            state.Holding = false;
            state.Inputs = true;
            if (crawl) { Crawl(state); actor.SetInput(InputType.Crouch, hit: false, held: true); actor.ClearInput(InputType.Run); }
            else { actor.ClearInput(InputType.Crouch); actor.SetInput(InputType.Run, hit: false, held: true); }
            if (actor.AnimController is HumanoidAnimController animation) animation.Crouching = crawl;
            // Own movement for both controllers until the center is reached. Native
            // combat may otherwise replace GoTo steering with a firing-distance retreat.
            if (Steering(ai) is IndoorsSteeringManager steering)
            {
                steering.Reset();
                steering.SteeringSeek(destination, 10, nodeFilter: node => node.Waypoint.Submarine == actor.Submarine);
                steering.Update(actor.AnimController.GetCurrentSpeed(!crawl));
                if (steering.CurrentPath?.Unreachable == true) Failed(state);
            }
        }
        private static void Human(HumanAIController __instance, float deltaTime) => Step(__instance, deltaTime);
        private static void BeforeAnimation(HumanoidAnimController __instance)
        {
            if (!TacticalCoverSystem.Authority || !states.TryGetValue(__instance.Character, out var state)) return;
            if (PauseForStun(state)) return;
            if (state.AmmoRetreat && Eligible(state)) { Crawl(state); return; }
            if (!state.Holding || state.Evacuating) return;
            if (!Eligible(state)) { Release(state); return; }
            if (!Arrived(state)) { state.Holding = false; return; }
            Hold(state.Actor, standing: state.Waiting);
        }
        private static void Monster(EnemyAIController __instance, float deltaTime, bool __runOriginal)
        {
            if (!TacticalCoverSystem.Authority) return;
            if (Timing.TotalTime >= nextOwnerCheck)
            {
                nextOwnerCheck = Timing.TotalTime + 5;
                externalEnemyControl = Harmony.GetPatchInfo(AccessTools.Method(typeof(EnemyAIController), "Update", new[] { typeof(float) }))
                    ?.Owners.Contains("XCOM_LeoExpand_harmonyPath") == true;
            }
            // This patch owns EnemyAI movement already; do not fight its guard controller.
            if (__runOriginal && !externalEnemyControl) Step(__instance, deltaTime);
            else if (states.TryGetValue(__instance.Character, out var state)) Release(state);
        }
        internal static void Patch(Harmony harmony)
        {
            PatchAim(harmony);
            harmony.Patch(AccessTools.Method(typeof(HumanoidAnimController), "UpdateAnim", new[] { typeof(float) }),
                prefix: new HarmonyMethod(typeof(TacticalCoverAI), nameof(BeforeAnimation)) { priority = Priority.Last });
            harmony.Patch(AccessTools.Method(typeof(HumanAIController), "Update", new[] { typeof(float) }),
                postfix: new HarmonyMethod(typeof(TacticalCoverAI), nameof(Human)) { priority = Priority.Last });
            harmony.Patch(AccessTools.Method(typeof(EnemyAIController), "Update", new[] { typeof(float) }),
                postfix: new HarmonyMethod(typeof(TacticalCoverAI), nameof(Monster)) { priority = Priority.Last });
        }
        internal static void Think()
        {
            if (Timing.TotalTime < nextCleanup) return;
            nextCleanup = Timing.TotalTime + 0.5;
            foreach (var state in states.Values.ToArray())
            {
                if (state.Watching && Target(state.Actor.AIController) is Character combatEnemy)
                { state.Watching = false; state.Enemy = combatEnemy; state.ObstructedSince = -1; }
                bool paused = PauseForStun(state);
                if (!paused && (!Eligible(state) || !state.Evacuating && !state.AmmoRetreat && state.Cover != null && !Valid(state))) Release(state);
                foreach (var cover in state.Failed.Keys.ToArray())
                    if (!cover.Available || state.Failed[cover] <= Timing.TotalTime) state.Failed.Remove(cover);
                if (!paused && !TacticalCoverSystem.Safe(state.Actor)) states.Remove(state.Actor);
                else if (state.Cover == null && state.Enemy == null) states.Remove(state.Actor);
            }
        }
        internal static void Clear()
        { foreach (var state in states.Values) Release(state); states.Clear(); configs = new(); nextCleanup = nextOwnerCheck = 0; externalEnemyControl = false; }
    }
}
