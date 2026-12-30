using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;
using FarseerPhysics;
using FarseerPhysics.Dynamics;

namespace AIC.Components
{
    internal static partial class ShieldFormation
    {
        private sealed class Patrol
        {
            internal Character Leader;
            internal ReflectionShield Shield;
            internal readonly List<Character> Followers = new();
            internal float Speed, Facing;
            internal Vector2? Destination;
            internal double NextDestination;
            internal Vector2 LeaderProgress;
            internal double LeaderProgressAt;
            internal Character AdvanceEnemy;
            internal Vector2 AdvancePoint;
            internal double AdvanceUntil;
            internal bool RetainedFormation;
            internal Vector2 PatrolAnchor;
            internal double EngageFailedAt;
            internal readonly Dictionary<Vector2, double> FailedDestinations = new();
            internal readonly Dictionary<Character, Vector2> Progress = new();
            internal readonly Dictionary<Character, double> ProgressAt = new();
            internal readonly List<Character> EngageObservers = new(5);
            internal readonly List<Character> EngageFollowers = new(4);
        }
        private readonly struct RecruitmentCandidate
        {
            internal readonly Character Character;
            internal readonly float DistanceSquared;
            internal readonly int TieBreaker;

            internal RecruitmentCandidate(Character character, float distanceSquared, int tieBreaker)
            {
                Character = character;
                DistanceSquared = distanceSquared;
                TieBreaker = tieBreaker;
            }
        }
        private static readonly List<Patrol> patrols = new();
        private static readonly List<Patrol> patrolSnapshot = new();
        private static readonly List<Character> followerSnapshot = new(4);
        private static readonly List<RecruitmentCandidate> recruitmentCandidates = new(4);
        private static readonly Dictionary<Character, Patrol> patrolMembers = new();
        private static double nextPatrol;
        private static void KeepNearestRecruitmentCandidate(Character character, float distanceSquared, int tieBreaker, int limit)
        {
            int insertAt = 0;
            while (insertAt < recruitmentCandidates.Count)
            {
                var existing = recruitmentCandidates[insertAt];
                int distanceOrder = existing.DistanceSquared.CompareTo(distanceSquared);
                if (distanceOrder > 0 || distanceOrder == 0 && existing.TieBreaker > tieBreaker) break;
                insertAt++;
            }
            if (insertAt >= limit) return;
            recruitmentCandidates.Insert(insertAt, new RecruitmentCandidate(character, distanceSquared, tieBreaker));
            if (recruitmentCandidates.Count > limit) recruitmentCandidates.RemoveAt(recruitmentCandidates.Count - 1);
        }
        internal static float PatrolSlotX(float leader, float facing, int index) => leader - facing * 35 * (index + 1);
        internal static bool PatrolReached(Vector2 position, Vector2 goal) => Math.Abs(position.X - goal.X) <= 30
            && Math.Abs(position.Y - goal.Y) < 100;
        internal static float PatrolCruiseSpeed(float slowest) => Math.Max(0, slowest) * .8f;
        internal static float PatrolFollowVelocity(float error, float forwardSpeed, float availableSpeed)
            => MathHelper.Clamp(forwardSpeed + error * .08f, -availableSpeed, availableSpeed);
        internal static float PatrolLimitedSpeed(Character c, float speed)
            => c.ApplyTemporarySpeedLimits(speed) * Math.Max(0, c.SpeedMultiplier);
        private static bool MovementImpaired(Character c) => c.Stun > 0 || c.SpeedMultiplier <= .05f
            || TacticalCoverAI.ElectricalMovementImpaired(c);
        private static void StopPatrolMove(Character c, IndoorsSteeringManager steering)
        {
            steering?.Reset(); c.AnimController.TargetMovement = Vector2.Zero;
            c.ClearInput(InputType.Left); c.ClearInput(InputType.Right);
        }
        private static void Compact(Patrol p)
        {
            // Nearest to the front gets the first slot, including after a turn or removal.
            p.Followers.Sort((a, b) =>
            {
                int order = (b.Position.X * p.Facing).CompareTo(a.Position.X * p.Facing);
                return order != 0 ? order : a.ID.CompareTo(b.ID);
            });
            var medic = p.Followers.FirstOrDefault(HasSpray);
            OrderSupport(p.Followers, c => c == medic, TacticalCoverAI.Ranged);
        }
        private static void PatrolAim(Character c, float facing)
        {
            // A living downed target still has an active native combat objective.
            // Never replace its downward aim with the patrol's horizontal look.
            if (Combat(c) != null) return;
            c.CursorPosition = c.Position + new Vector2(facing * 500, 0);
            c.SetInput(InputType.Aim, false, true);
            c.AnimController.TargetDir = facing > 0 ? Direction.Right : Direction.Left;
        }
        private static void PatrolMove(Character c, IndoorsSteeringManager steering, Vector2 destination, float speed, float forwardSpeed = 0)
        {
            if (steering == null) return;
            // This runs AFTER AI.Update applied and consumed the frame's speed modifiers.
            // Do not call ApplyMovementLimits a second time (it multiplies speed and resets them).
            float limitedSpeed = PatrolLimitedSpeed(c, speed);
            bool advancing = patrolMembers.TryGetValue(c, out var advancePatrol) && advancePatrol.AdvanceEnemy != null;
            steering.Reset(); steering.SteeringSeek(ConvertUnits.ToSimUnits(destination), 10,
                nodeFilter: n => advancing ? n.Waypoint.CurrentHull != null && n.Waypoint.Submarine == c.Submarine
                    : n.Waypoint.CurrentHull == c.CurrentHull);
            steering.Update(limitedSpeed);
            // Close, level slots need precise movement; a waypoint's arrival tolerance can
            // otherwise stop several people at the same node. Keep the path fallback for walls.
            if (Math.Abs(destination.Y - c.Position.Y) < 40 && Math.Abs(destination.X - c.Position.X) < 220
                && Submarine.PickBody(c.SimPosition, ConvertUnits.ToSimUnits(destination),
                    c.AnimController.GetAllPhysicsBodies(), Physics.CollisionWall) == null)
            {
                float horizontal = PatrolFollowVelocity(destination.X - c.Position.X, forwardSpeed, limitedSpeed);
                c.AnimController.TargetMovement = new Vector2(horizontal, 0);
            }
        }
        internal static bool PatrolLeader(Character c) => c != null && patrolMembers.TryGetValue(c, out var p)
            && p.Leader == c && PatrolValid(p);
        internal static bool PatrolFollower(Character c) => c != null && patrolMembers.TryGetValue(c, out var p)
            && p.Leader != c && PatrolValid(p);
        private static bool PatrolValid(Patrol p) => Usable(p.Leader)
            && (p.RetainedFormation || p.AdvanceEnemy != null && Timing.TotalTime < p.AdvanceUntil || CautiousInvestigation.CorpsePatrol(p.Leader))
            && p.Shield.Item.Condition > 0 && p.Shield.Item.ParentInventory?.Owner == p.Leader
            && !members.ContainsKey(p.Leader);
        internal static void PatrolSpeed(Character c, ref float speed)
        {
            // Followers keep their natural maximum speed, so a gap can actually close.
            if (c != null && patrolMembers.TryGetValue(c, out var p) && p.Leader == c && PatrolValid(p) && p.Speed > 0)
                speed = Math.Min(speed, p.Speed / Math.Max(.05f, c.SpeedMultiplier));
        }
        private static void LeavePatrol(Patrol p)
        {
            foreach (var c in p.Followers.Prepend(p.Leader))
            {
                if (c.Removed || !c.IsAIControlled) continue;
                StopPatrolMove(c, Steering(c.AIController));
                c.ClearInput(InputType.Run); c.ClearInput(InputType.Crouch); c.ClearInput(InputType.Shoot);
            }
            patrolMembers.Remove(p.Leader);
            foreach (var c in p.Followers) patrolMembers.Remove(c);
            patrols.Remove(p);
        }
        private static void MaintainPatrols()
        {
            if (HumanAIController.DisableCrewAI)
            {
                ReleaseCrewAutomation();
                return;
            }
            crewAIDisabled = false;
            if (ReflectionShield.GripAuthority) UpdatePatrols();
        }
        private static void ReleaseCrewAutomation()
        {
            if (crewAIDisabled) return;
            crewAIDisabled = true;
            foreach (var actor in playerEscorts.Keys.ToArray()) ReleasePlayerEscort(actor);
            playerEscorts.Clear();
            playerSquads.Clear();
            playerLayouts.Clear();
            foreach (var patrol in patrols.ToArray()) LeavePatrol(patrol);
            foreach (var group in groups.ToArray()) Dismiss(group);
            members.Clear();
            retry.Clear();
        }
        private static void UpdatePatrols()
        {
            UpdateReturns();
            patrolSnapshot.Clear();
            patrolSnapshot.AddRange(patrols);
            foreach (var p in patrolSnapshot) EngagePatrol(p);
            if (Timing.TotalTime < nextPatrol) return;
            nextPatrol = Timing.TotalTime + .5;
            patrolSnapshot.Clear();
            patrolSnapshot.AddRange(patrols);
            foreach (var p in patrolSnapshot)
            {
                if (!AdvancePatrol(p)) continue;
                if (!PatrolValid(p)) { LeavePatrol(p); continue; }
                followerSnapshot.Clear();
                followerSnapshot.AddRange(p.Followers);
                foreach (var c in followerSnapshot)
                    if (!Usable(c) || !p.RetainedFormation && p.AdvanceEnemy == null && !CautiousInvestigation.IsCautious(c)
                        || (p.AdvanceEnemy == null ? c.CurrentHull != p.Leader.CurrentHull : c.Submarine != p.Leader.Submarine)
                        || Vector2.DistanceSquared(c.Position, p.Leader.Position) > 700 * 700)
                    { ReleaseFollower(p, c, tryReturn: true); }
            }
            foreach (var shield in ReflectionShield.Shields)
            {
                var c = shield.Item.ParentInventory?.Owner as Character;
                if (!Usable(c) || PlayerAssigned(c) || !Available(c) || Returning(c) || patrolMembers.ContainsKey(c) || members.ContainsKey(c)
                    || !(CautiousInvestigation.CorpsePatrol(c) || UnseenContact(c))) continue;
                // Reserve nearby shield carriers as followers before creating another leader.
                if (patrols.Any(existing => PatrolValid(existing) && existing.Followers.Count + ReturningCount(existing) < 4
                    && existing.Leader.CurrentHull == c.CurrentHull && Friendly(existing.Leader, c)
                    && Vector2.DistanceSquared(existing.Leader.Position, c.Position) < 500 * 500)) continue;
                var p = new Patrol { Leader = c, Shield = shield, Facing = Math.Sign(c.AnimController.Dir),
                    LeaderProgress = c.Position, LeaderProgressAt = Timing.TotalTime };
                if (!StowSidearm(new Group { Leader = c, Shield = shield })
                    || !shield.SetGrip(c, InvSlotType.LeftHand | InvSlotType.RightHand)) continue;
                patrols.Add(p); patrolMembers[c] = p;
                AdvancePatrol(p);
            }
            foreach (var p in patrols)
            {
                bool added = false;
                int availableSlots = 4 - p.Followers.Count - ReturningCount(p);
                recruitmentCandidates.Clear();
                if (availableSlots > 0)
                {
                    int characterOrder = 0;
                    foreach (var c in Character.CharacterList)
                    {
                        int tieBreaker = characterOrder++;
                        if (!Usable(c) || PlayerAssigned(c) || members.ContainsKey(c)
                            || patrolMembers.ContainsKey(c) || Returning(c) || !Available(c)
                            || !Friendly(p.Leader, c) || c.CurrentHull != p.Leader.CurrentHull
                            || p.AdvanceEnemy == null && !CautiousInvestigation.IsCautious(c)) continue;
                        float distanceSquared = Vector2.DistanceSquared(c.Position, p.Leader.Position);
                        if (distanceSquared >= 500 * 500) continue;
                        KeepNearestRecruitmentCandidate(c, distanceSquared, tieBreaker, availableSlots);
                    }
                }
                foreach (var candidate in recruitmentCandidates)
                {
                    var c = candidate.Character;
                    p.Followers.Add(c); patrolMembers[c] = p;
                    added = true;
                    p.Progress[c] = c.Position; p.ProgressAt[c] = Timing.TotalTime;
                    var carriedShield = ReflectionShield.Equipped(c);
                    if (carriedShield != null)
                        c.Inventory.TryPutItem(carriedShield.Item, c, new[] {
                            c.Inventory.GetItemInLimbSlot(InvSlotType.Bag) == null ? InvSlotType.Bag : InvSlotType.Any });
                    if (!c.HeldItems.Any(i => i.GetComponent<RangedWeapon>() != null))
                    {
                        var weapon = c.Inventory.AllItems.FirstOrDefault(i => i.Condition > 0 && i.GetComponent<RangedWeapon>() != null);
                        if (weapon != null) c.Inventory.TryPutItem(weapon, c, weapon.AllowedSlots.Where(CharacterInventory.IsHandSlotType));
                    }
                }
                // Don't change slots on every refresh just because two bodies momentarily overlap.
                if (added) Compact(p);
                float slowestSpeed = p.Leader.AnimController.GetCurrentSpeed(false)
                    * Math.Max(.05f, p.Leader.SpeedMultiplier);
                foreach (var c in p.Followers)
                    if (!MovementImpaired(c))
                        slowestSpeed = Math.Min(slowestSpeed,
                            c.AnimController.GetCurrentSpeed(false) * Math.Max(.05f, c.SpeedMultiplier));
                p.Speed = PatrolCruiseSpeed(slowestSpeed);
            }
        }
        private static bool StepPatrol(AIController ai, float deltaTime)
        {
            var c = ai.Character;
            if (!patrolMembers.TryGetValue(c, out var p) || !PatrolValid(p)) return false;
            c.ClearInput(InputType.Run); c.ClearInput(InputType.Shoot);
            c.ClearInput(InputType.Crouch);
            if (c.AnimController is HumanoidAnimController humanoid) humanoid.Crouching = false;
            if (c == p.Leader)
            {
                if (!AdvancePatrol(p)) return false;
                StowSidearm(new Group { Leader = c, Shield = p.Shield });
                var leaderSteering = Steering(ai);
                if (MovementImpaired(c))
                { p.LeaderProgress = c.Position; p.LeaderProgressAt = Timing.TotalTime; return true; }
                // Native idle patrol changes hulls and may never advance in a one-room test map.
                // Use existing reachable waypoints inside the room, not hidden enemy positions.
                if (p.Destination is Vector2 reached && PatrolReached(c.Position, reached))
                { p.Destination = null; StopPatrolMove(c, leaderSteering); }
                if (leaderSteering != null && p.Destination == null && p.AdvanceEnemy == null
                    && Timing.TotalTime >= p.NextDestination)
                {
                    p.Destination = null; p.NextDestination = Timing.TotalTime + 2;
                    foreach (var point in WayPoint.WayPointList.Where(w => w.CurrentHull == c.CurrentHull && w.Submarine == c.Submarine
                        && Math.Abs(w.Position.Y - c.Position.Y) < 100
                        && Vector2.DistanceSquared(w.Position, c.Position) > 100 * 100
                        && Vector2.DistanceSquared(w.Position, c.Position) < 600 * 600
                        && (!p.RetainedFormation || Vector2.DistanceSquared(w.Position, p.PatrolAnchor) < 400 * 400)
                        && (!p.FailedDestinations.TryGetValue(w.Position, out var until) || Timing.TotalTime >= until))
                        .OrderByDescending(w => (w.Position.X - c.Position.X) * p.Facing))
                    {
                        var path = leaderSteering.PathFinder.FindPath(c.SimPosition, point.SimPosition, c.Submarine,
                            nodeFilter: n => n.Waypoint.CurrentHull == c.CurrentHull);
                        if (path == null || path.Unreachable || path.HasOutdoorsNodes) continue;
                        p.Destination = point.Position;
                        p.LeaderProgress = c.Position; p.LeaderProgressAt = Timing.TotalTime;
                        float nextFacing = Math.Sign(point.Position.X - c.Position.X);
                        if (p.Facing != nextFacing) { p.Facing = nextFacing; Compact(p); }
                        break;
                    }
                }
                if (leaderSteering != null && p.Destination is Vector2 goal)
                {
                    bool regroup = p.AdvanceEnemy != null && p.Followers.Any(f => !MovementImpaired(f)
                        && Math.Abs(f.Position.X - PatrolSlotX(c.Position.X, p.Facing, p.Followers.IndexOf(f))) > 140);
                    if (regroup) { StopPatrolMove(c, leaderSteering); p.LeaderProgressAt = Timing.TotalTime; }
                    else PatrolMove(c, leaderSteering, goal, c.AnimController.GetCurrentSpeed(false));
                    if (Vector2.DistanceSquared(c.Position, p.LeaderProgress) > 100)
                    { p.LeaderProgress = c.Position; p.LeaderProgressAt = Timing.TotalTime; }
                    if (leaderSteering.CurrentPath?.Unreachable == true || Timing.TotalTime - p.LeaderProgressAt > 3)
                    {
                        if (p.AdvanceEnemy?.Removed == false && !p.AdvanceEnemy.IsDead)
                        { FailPatrol(p, p.AdvanceEnemy); return false; }
                        p.FailedDestinations[goal] = Timing.TotalTime + 5;
                        p.Destination = null; p.NextDestination = Timing.TotalTime + .5;
                        StopPatrolMove(c, leaderSteering);
                    }
                }
                else StopPatrolMove(c, leaderSteering);
                PatrolAim(c, p.Facing);
                p.Shield.SetGrip(c, InvSlotType.LeftHand | InvSlotType.RightHand);
                return true;
            }
            var destination = new Vector2(PatrolSlotX(p.Leader.Position.X, p.Facing, p.Followers.IndexOf(c)), p.Leader.Position.Y);
            PatrolAim(c, p.Facing);
            if (PatrolMedic(c)) StepMedical(c, p.Leader, p.Followers, deltaTime);
            if (MovementImpaired(c))
            { p.ProgressAt[c] = Timing.TotalTime; p.Progress[c] = c.Position; return true; }
            var steering = Steering(ai);
            float forwardSpeed = p.Leader.AnimController.Collider.LinearVelocity.X;
            if (Math.Abs(c.Position.X - destination.X) < 3 && Math.Abs(forwardSpeed) < .1f)
            { steering?.Reset(); c.AnimController.TargetMovement = Vector2.Zero; p.ProgressAt[c] = Timing.TotalTime; }
            else if (steering != null)
            {
                PatrolMove(c, steering, destination, c.AnimController.GetCurrentSpeed(false), forwardSpeed);
                if (Vector2.DistanceSquared(c.Position, p.Progress[c]) > 100)
                { p.Progress[c] = c.Position; p.ProgressAt[c] = Timing.TotalTime; }
                if (steering.CurrentPath?.Unreachable == true || Timing.TotalTime - p.ProgressAt[c] > 3)
                {
                    ReleaseFollower(p, c, tryReturn: true);
                }
            }
            return true;
        }
    }
}
