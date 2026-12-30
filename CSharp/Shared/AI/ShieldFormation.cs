using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using FarseerPhysics;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    // Local combat groups, not a global faction-wide formation. Native combat still owns weapons and hits.
    internal static partial class ShieldFormation
    {
        private sealed class Group
        {
            internal ReflectionShield Shield;
            internal Character Leader, Enemy;
            internal readonly List<Character> Shooters = new();
            internal Vector2 Front;
            internal Vector2? LastVisiblePoint;
            internal double SightLostAt;
            internal float Facing;
            internal double NextPlan;
            internal bool Holding;
            internal int LastLayout = -1;
            internal double LastThreat;
            internal int Capacity = 2;
            internal bool Repositioning;
            internal readonly List<Character> ShooterSnapshot = new();
        }
        private sealed class Member
        {
            internal Group Group;
            internal Character Actor;
            internal Vector2 Progress;
            internal double ProgressAt;
            internal bool Arrived;
            internal bool Medic;
            internal double BlockedShotAt;
            internal double NativeBlockedAt;
        }
        private static readonly Dictionary<Character, Member> members = new();
        private static readonly Dictionary<Character, double> retry = new();
        private static readonly List<Group> groups = new();
        private static readonly List<Group> groupSnapshot = new();
        private static readonly List<ReflectionShield> shieldSnapshot = new();
        private static readonly List<Character> retrySnapshot = new();
        private static double nextRecruit;
        private static bool crewAIDisabled;
        private static readonly AccessTools.FieldRef<AIObjective, Character> CombatActor = AccessTools.FieldRefAccess<AIObjective, Character>("character");
        private static bool CrewAIEnabled(Character c) => !(c?.AIController is HumanAIController)
            || !HumanAIController.DisableCrewAI;
        private static AIObjectiveCombat Combat(Character c) => (c?.AIController as HumanAIController)?.ObjectiveManager.Objectives
            .SelectMany(o => o.GetSubObjectivesRecursive(true)).OfType<AIObjectiveCombat>()
            .FirstOrDefault(o => !o.Abandon && !o.IsCompleted && o.Enemy?.Removed == false && !o.Enemy.IsDead
                && (o.Mode == AIObjectiveCombat.CombatMode.Offensive || o.Mode == AIObjectiveCombat.CombatMode.Defensive));
        private static Character Target(Character c)
        {
            var target = Combat(c)?.Enemy ?? ((c?.AIController as EnemyAIController)?.SelectedAiTarget?.Entity as Character);
            if (target == null || target.Removed || target.IsDead) return null;
            if (OpticalCamouflageAI.Hidden(target)) return OpticalCamouflageAI.Recognized(c, target) ? target : null;
            return OpticalCamouflageAI.Recognized(c, target) || OpticalCamouflageAI.RawVisible(c, target) ? target : null;
        }
        internal static bool Friendly(Character a, Character b) => a.AIController is HumanAIController
            ? HumanAIController.IsFriendly(a, b) : a.IsFriendly(b);
        private static IndoorsSteeringManager Steering(AIController ai) => ai is HumanAIController human
            ? human.PathSteering : ai.SteeringManager as IndoorsSteeringManager;
        private static bool Usable(Character c) => c != null && !c.Removed && !c.IsDead && !c.IsIncapacitated
            && c.IsAIControlled && (c.AIController is HumanAIController || c.AIController is EnemyAIController)
            && c.AnimController is HumanoidAnimController
            && c.CurrentHull != null && !c.InWater && !c.IsRagdolled && !c.IsForceRagdolled
            && !c.IsAttachedToController() && !ChrononFreeze.Frozen(c)
            && GameMain.World.Gravity.LengthSquared() > 0.01f
            && !HoverBike.Riding(c) && !HoverJetpack.Flying(c) && !HumanJumpClimb.ClimbingOrMantling(c);
        private static bool Valid(Group g) => Usable(g.Leader) && g.Shield.Holder == g.Leader
            && g.Shield.Item.Condition > 0 && g.Enemy?.Removed == false && !g.Enemy.IsDead
            && g.Enemy.Submarine == g.Leader.Submarine && Math.Abs(g.Enemy.Position.Y - g.Leader.Position.Y) < 100
            && (g.Enemy.Position.X - g.Leader.Position.X) * g.Facing > -250
            && Timing.TotalTime - g.LastThreat < 2;
        internal static bool Controls(Character c) => c != null && (PlayerControls(c) || Returning(c) || PatrolLeader(c) || PatrolFollower(c)
            || members.TryGetValue(c, out var m) && Valid(m.Group));
        private static bool Available(Character c) => !retry.TryGetValue(c, out var until) || Timing.TotalTime >= until;
        private static bool SameFight(Character leader, Character other, Character enemy) => Usable(other)
            && other != leader && Friendly(leader, other)
            && other.CurrentHull == leader.CurrentHull && Vector2.DistanceSquared(other.Position, leader.Position) < 700 * 700
            && (Target(other) ?? enemy) is Character threat && !threat.IsDead && !Friendly(leader, threat)
            && threat.Submarine == enemy.Submarine && Math.Abs(threat.Position.Y - enemy.Position.Y) < 150
            && (threat.Position.X - leader.Position.X) * (enemy.Position.X - leader.Position.X) > 0
            && Vector2.DistanceSquared(threat.Position, enemy.Position) < 900 * 900;
        private static Vector2 Destination(Member m)
        {
            var g = m.Group;
            if (m.Actor == g.Leader) return g.Front;
            int index = g.Shooters.IndexOf(m.Actor);
            // Closely overlapped positions, like the two sandbag occupants. No teleport/limb reconstruction.
            return new Vector2((g.Repositioning ? g.Front.X : g.Leader.Position.X)
                - g.Facing * MedicalSlotOffset(index, MedicalMask(g), true), g.Leader.Position.Y);
        }
        private static void Add(Group g, Character c)
        {
            var m = new Member { Group = g, Actor = c, Progress = c.Position, ProgressAt = Timing.TotalTime };
            members.Add(c, m);
            // Steering is owned by Step; a maximum-priority GoTo would suspend combat
            // and make nearby allies lose the combat objective used for recruitment.
        }
        private static void Drop(Character c)
        {
            if (!members.Remove(c, out var m)) return;
            m.Group.Shooters.Remove(c);
            // A former bot may already be controlled by a player when cleanup runs.
            if (!c.Removed && c.IsAIControlled)
            {
                c.ClearInput(InputType.Run); c.ClearInput(InputType.Crouch);
                if (c.AnimController is HumanoidAnimController anim) anim.Crouching = false;
            }
            Changed(m.Group);
        }
        private static void Dismiss(Group g)
        {
            foreach (var c in g.Shooters.ToArray()) Drop(c);
            Drop(g.Leader); groups.Remove(g); retry[g.Leader] = Timing.TotalTime + 2;
            Changed(g);
            // Don't hand vanilla combat a still-braced shield+gun combination that cannot move.
            if (!g.Leader.Removed && g.Leader.IsAIControlled && g.Shield.Holder == g.Leader)
            {
                StowSidearm(g);
                var inv = g.Leader.Inventory;
                inv.TryPutItem(g.Shield.Item, g.Leader, new[] {
                    inv.GetItemInLimbSlot(InvSlotType.Bag) == null ? InvSlotType.Bag : InvSlotType.Any });
            }
        }
        // Vanilla weapon selection must not stow the shield while this controller owns the leader.
        internal static bool KeepsShield(Character c, Item item) => c != null && item != null
            && ((members.TryGetValue(c, out var m) && m.Group.Leader == c && m.Group.Shield.Item == item)
                || PatrolLeader(c) && patrolMembers[c].Shield.Item == item)
            && Usable(c) && item.Condition > 0;
        private static bool KeepShield(CharacterInventory __instance, Item item, IEnumerable<InvSlotType> allowedSlots)
        {
            if (__instance.Owner is not Character c || !KeepsShield(c, item)) return true;
            return allowedSlots != null && allowedSlots.Any(s => (s & (InvSlotType.LeftHand | InvSlotType.RightHand)) != 0);
        }
        private static bool PassFriendly(Holdable __instance, FarseerPhysics.Dynamics.Fixture other, ref bool __result)
        {
            var holder = __instance.Item.GetComponent<ReflectionShield>()?.Holder;
            var actor = other?.Body.UserData as Character ?? (other?.Body.UserData as Limb)?.character;
            if (holder == null || actor == null || !Friendly(holder, actor)) return true;
            // Only the character pusher is filtered. The projectile shield body remains solid.
            __result = false;
            return false;
        }
        private static bool Plan(Group g)
        {
            if (!g.Leader.CanSeeTarget(g.Enemy)) return false;
            g.LastVisiblePoint = g.Enemy.Position;
            float direction = Math.Sign(g.Enemy.Position.X - g.Leader.Position.X);
            if (direction == 0) return false;
            float front = g.Leader.Position.X * direction;
            foreach (var c in Character.CharacterList)
                if (SameFight(g.Leader, c, g.Enemy)) front = Math.Max(front, c.Position.X * direction);
            float enemy = g.Enemy.Position.X * direction;
            // Reach the front of the nearby group, but never charge into the enemy to achieve it.
            float range = FormationRange(g);
            float current = g.Leader.Position.X * direction;
            // Already in the squad's firing band: hold ground, including against melee rushes.
            float desired = enemy - current <= range ? current : Math.Min(current + 300, enemy - range);
            var target = new Vector2(desired * direction, g.Leader.Position.Y);
            var steering = Steering(g.Leader.AIController);
            if (steering == null) return false;
            var path = steering.PathFinder.FindPath(g.Leader.SimPosition, ConvertUnits.ToSimUnits(target), g.Leader.Submarine,
                nodeFilter: n => n.Waypoint.CurrentHull != null && n.Waypoint.Submarine == g.Leader.Submarine);
            if (path == null || path.Unreachable || path.HasOutdoorsNodes) return false;
            g.Facing = direction; g.Front = target; g.NextPlan = Timing.TotalTime + 2;
            return true;
        }
        internal static bool TryFront(float leader, float front, float enemy, out float destination)
        {
            destination = Math.Clamp(Math.Min(front + 35, enemy - 450), leader - 150, leader + 300);
            return enemy - destination >= 300;
        }
        private static float FormationRange(Group g)
        {
            // Vanilla AI uses 1000 display units for ranged weapons, not projectile lifetime.
            // Evaluate actual squad weapons and keep the longest usable weapon's band.
            float range = 450;
            foreach (var c in g.Shooters.Prepend(g.Leader))
                foreach (var item in c.Inventory.AllItems)
                    if (item.Condition > 0 && item.GetComponent<RangedWeapon>() != null)
                    {
                        float declaredRange = Math.Max(item.AiTarget?.SightRange ?? 0,
                            item.AiTarget?.MaxSightRange ?? 0);
                        float ballisticRange = BallisticReach(item);
                        float usableRange = ballisticRange > 0
                            ? ConvertUnits.ToDisplayUnits(Math.Min(ConvertUnits.ToSimUnits(declaredRange > 0 ? declaredRange : 1000), ballisticRange))
                            : declaredRange > 0 ? declaredRange : 1000;
                        range = Math.Max(range, usableRange);
                    }
            return range;
        }
        internal static bool MuzzleBeyond(float muzzleX, float shieldX, Vector2 size, float rotation, float facing)
        {
            float half = ConvertUnits.ToDisplayUnits(Math.Abs((float)Math.Cos(rotation)) * size.X
                + Math.Abs((float)Math.Sin(rotation)) * size.Y) * 0.5f;
            return (muzzleX - shieldX) * facing > half + 2;
        }
        private static void Recruit()
        {
            if (Timing.TotalTime < nextRecruit) return;
            nextRecruit = Timing.TotalTime + 0.5;
            groupSnapshot.Clear();
            groupSnapshot.AddRange(groups);
            foreach (var g in groupSnapshot)
            {
                var current = Target(g.Leader) ?? g.Shooters.Select(Target).FirstOrDefault(t => t != null && !t.IsDead);
                var frontContact = g.Shooters.Prepend(g.Leader).Select(Target).FirstOrDefault(t => t != null
                    && !t.IsDead && !Friendly(g.Leader, t) && t.Submarine == g.Leader.Submarine
                    && (t.Position.X - g.Leader.Position.X) * g.Facing >= -80);
                var rearContact = g.Shooters.Select(Target).FirstOrDefault(t => t != null && !t.IsDead
                    && t.Submarine == g.Leader.Submarine && (t.Position.X - g.Leader.Position.X) * g.Facing < -250);
                current = frontContact ?? rearContact ?? current;
                if (current != null && !current.IsDead && !Friendly(g.Leader, current)
                    && current.Submarine == g.Leader.Submarine && Math.Abs(current.Position.Y - g.Leader.Position.Y) < 100
                    && (current.Position.X - g.Leader.Position.X) * g.Facing < -250)
                    Reposition(g, current);
                if (current != null && !current.Removed && !current.IsDead && !Friendly(g.Leader, current)
                    && current.Submarine == g.Leader.Submarine
                    && (current.Position.X - g.Leader.Position.X) * g.Facing > -250)
                { g.Enemy = current; g.LastThreat = Timing.TotalTime; }
                if (current != null && frontContact != null && g.Shooters.Any(c => Target(c) != current))
                    ShareContact(g.Leader, g.Shooters, current);
                if (!Valid(g))
                {
                    if (Usable(g.Leader) && g.Shield.Holder == g.Leader && g.Shield.Item.Condition > 0
                        && (g.Enemy == null || g.Enemy.IsDead || Timing.TotalTime - g.LastThreat >= 2))
                    { var patrol = AdvanceGroup(g); patrol.AdvanceEnemy = null; patrol.Destination = null; }
                    else Dismiss(g);
                    continue;
                }
                g.ShooterSnapshot.Clear();
                g.ShooterSnapshot.AddRange(g.Shooters);
                foreach (var c in g.ShooterSnapshot)
                {
                    if (!SameFight(g.Leader, c, g.Enemy) || !(TacticalCoverAI.Ranged(c) || HasSpray(c))) Drop(c);
                }
                AssignMedicalSupport(g);
                Changed(g);
            }
            shieldSnapshot.Clear();
            shieldSnapshot.AddRange(ReflectionShield.Shields);
            foreach (var shield in shieldSnapshot)
            {
                var leader = shield.Holder;
                // NPCs with a stored shield are also eligible; equip immediately on first confirmed enemy.
                leader ??= shield.Item.ParentInventory?.Owner as Character;
                if (!Usable(leader) || PlayerAssigned(leader) || !Available(leader) || members.ContainsKey(leader)
                    || patrolMembers.ContainsKey(leader) || shield.Item.Condition <= 0) continue;
                var enemy = Target(leader);
                if (enemy == null && leader.Inventory.GetItemInLimbSlot(InvSlotType.Bag) == null)
                {
                    leader.Inventory.TryPutItem(shield.Item, leader, new[] { InvSlotType.Bag });
                    continue;
                }
                if (enemy == null || !leader.CanSeeTarget(enemy)) continue;
                var g = new Group { Shield = shield, Leader = leader, Enemy = enemy, LastThreat = Timing.TotalTime };
                if (!Plan(g))
                {
                    // A missing route to the ideal front must not prevent bracing at the
                    // current reachable position. Never teleport or force an unreachable move.
                    float dx = enemy.Position.X - leader.Position.X;
                    if (Math.Abs(dx) <= 180 || enemy.Submarine != leader.Submarine
                        || Math.Abs(enemy.Position.Y - leader.Position.Y) >= 100) continue;
                    g.Front = leader.Position; g.Facing = Math.Sign(dx); g.NextPlan = Timing.TotalTime + 2;
                }
                if (!StowSidearm(g)) continue;
                if (!leader.Inventory.TryPutItem(shield.Item, leader, new[] { InvSlotType.LeftHand | InvSlotType.RightHand })) continue;
                groups.Add(g); Add(g, leader);
            }
            foreach (var g in groups)
            {
                int availableSlots = g.Capacity - g.Shooters.Count;
                if (availableSlots <= 0) continue;
                recruitmentCandidates.Clear();
                foreach (var c in Character.CharacterList)
                {
                    if (PlayerAssigned(c) || members.ContainsKey(c) || patrolMembers.ContainsKey(c)
                        || !Available(c) || !SameFight(g.Leader, c, g.Enemy)
                        || !(TacticalCoverAI.Ranged(c) || HasSpray(c)) || ReflectionShield.Equipped(c) != null) continue;
                    float distanceSquared = Vector2.DistanceSquared(c.Position, g.Leader.Position);
                    KeepNearestRecruitmentCandidate(c, distanceSquared, c.ID, availableSlots);
                }
                foreach (var candidate in recruitmentCandidates)
                { g.Shooters.Add(candidate.Character); Add(g, candidate.Character); }
                AssignMedicalSupport(g);
                Changed(g);
            }
            retrySnapshot.Clear();
            foreach (var entry in retry)
                if (entry.Key.Removed || Timing.TotalTime >= entry.Value) retrySnapshot.Add(entry.Key);
            foreach (var c in retrySnapshot) retry.Remove(c);
        }
        private static bool StowSidearm(Group g)
        {
            foreach (var i in g.Leader.HeldItems.Where(i => i != g.Shield.Item).ToArray())
                if (!g.Leader.Inventory.TryPutItem(i, g.Leader, new[] { InvSlotType.Any })) return false;
            return true;
        }
        private static void DrawSidearm(Group g)
        {
            if (g.Shield.SingleHand) return;
            var weapon = g.Leader.Inventory.AllItems.FirstOrDefault(i => i.Condition > 0 && i.GetComponent<RangedWeapon>() != null
                && (i.AllowedSlots.Contains(InvSlotType.RightHand) || i.AllowedSlots.Contains(InvSlotType.LeftHand)));
            if (weapon == null) return;
            var hand = weapon.AllowedSlots.Contains(InvSlotType.RightHand) ? InvSlotType.RightHand : InvSlotType.LeftHand;
            if (g.Shield.SetGrip(g.Leader, hand == InvSlotType.RightHand ? InvSlotType.LeftHand : InvSlotType.RightHand))
                g.Leader.Inventory.TryPutItem(weapon, g.Leader, new[] { hand });
        }
        private static void Hold(Member m)
        {
            var c = m.Actor; var g = m.Group;
            c.AnimController.TargetMovement = Vector2.Zero;
            c.ClearInput(InputType.Left); c.ClearInput(InputType.Right); c.ClearInput(InputType.Run);
            bool crouch = c == g.Leader || g.Shooters.IndexOf(c) == 0;
            if (crouch) c.SetInput(InputType.Crouch, hit: false, held: true); else c.ClearInput(InputType.Crouch);
            ((HumanoidAnimController)c.AnimController).Crouching = crouch;
        }
        internal static bool HoldAfterAim(Character c)
        {
            if (PlayerPosture(c)) return true;
            if (!members.TryGetValue(c, out var m) || !m.Arrived || !Valid(m.Group) || c.Stun > 0) return false;
            Hold(m); return true;
        }
        private static void Step(AIController ai, float deltaTime)
        {
            if (!ReflectionShield.GripAuthority || !CrewAIEnabled(ai?.Character)) return;
            // Contacts discovered by this AI update must still engage immediately.
            if (patrolMembers.TryGetValue(ai.Character, out var patrol)) EngagePatrol(patrol);
            if (StepPatrol(ai, deltaTime)) return;
            Recruit();
            var c = ai.Character;
            if (!members.TryGetValue(c, out var m)) return;
            var g = m.Group;
            // Once a recognized hostile is inside the rear slots, a fixed formation
            // no longer has a safe front. Release it immediately for native combat.
            var intruder = g.Shooters.Prepend(g.Leader).Select(Target).FirstOrDefault(t => t != null
                && !Friendly(c, t) && t.Submarine == g.Leader.Submarine
                && Math.Abs(t.Position.Y - g.Leader.Position.Y) < 100
                && (t.Position.X - g.Leader.Position.X) * g.Facing < -20
                && Vector2.DistanceSquared(t.Position, g.Leader.Position) < 250 * 250);
            if (intruder != null)
            {
                g.Enemy = intruder;
                if (g.Shooters.Count != 0 || !g.Holding) { FailFormation(g); return; }
                // A lone braced shield has no rear ranks to evacuate.
                g.Facing = Math.Sign(intruder.Position.X - g.Leader.Position.X);
                g.LastThreat = Timing.TotalTime;
            }
            if (g.Enemy?.Removed == false && !g.Enemy.IsDead
                && !g.Shooters.Prepend(g.Leader).Any(o => Usable(o) && OpticalCamouflageAI.RawVisible(o, g.Enemy)))
            {
                if (g.SightLostAt == 0) g.SightLostAt = Timing.TotalTime;
                if (Timing.TotalTime - g.SightLostAt > 3
                    && Vector2.DistanceSquared(c.Position, g.Enemy.Position) > 300 * 300)
                {
                    AdvanceGroup(g);
                    StepPatrol(ai, deltaTime);
                    return;
                }
            }
            else g.SightLostAt = 0;
            var contact = Target(c);
            if (contact != null && !Friendly(g.Leader, contact) && contact.Submarine == g.Leader.Submarine
                && Math.Abs(contact.Position.Y - g.Leader.Position.Y) < 100
                && (contact.Position.X - g.Leader.Position.X) * g.Facing < -250)
            {
                if (g.Enemy == null || g.Enemy.IsDead
                    || (g.Enemy.Position.X - g.Leader.Position.X) * g.Facing < -250) Reposition(g, contact);
            }
            if (!Valid(g))
            {
                if (Usable(g.Leader) && g.Shield.Holder == g.Leader && g.Shield.Item.Condition > 0
                    && (g.Enemy == null || g.Enemy.IsDead || Timing.TotalTime - g.LastThreat >= 2))
                { var retained = AdvanceGroup(g); retained.AdvanceEnemy = null; retained.Destination = null; }
                else Dismiss(g);
                return;
            }
            if (c == g.Leader && c.CanSeeTarget(g.Enemy))
            {
                g.LastVisiblePoint = g.Enemy.Position;
                FormationAim(c);
            }
            // Electrical/stun time is not unsuccessful movement time.
            if (c.Stun > 0 || c.SpeedMultiplier <= 0.05f || TacticalCoverAI.ElectricalMovementImpaired(c))
            { m.ProgressAt = Timing.TotalTime; m.Progress = c.Position; return; }
            if (c == g.Leader && g.Holding && Timing.TotalTime >= g.NextPlan
                && Math.Abs(g.Enemy.Position.X - c.Position.X) > FormationRange(g) + 150 && c.CanSeeTarget(g.Enemy))
            {
                if (!Plan(g)) { FailFormation(g); return; }
                g.Holding = false;
            }
            var destination = Destination(m);
            bool arrived = Math.Abs(c.Position.X - destination.X) < (m.Arrived ? 20 : 12)
                && Math.Abs(c.Position.Y - destination.Y) < 65;
            if (c == g.Leader) g.Holding = arrived;
            if (c == g.Leader && arrived) g.Repositioning = false;
            bool ready = arrived && g.Holding;
            if (m.Arrived != ready) { m.Arrived = ready; Changed(g); }
            if (m.Arrived)
            {
                // Native Aim can refuse before RangedWeapon.Use is ever called.
                // Observe that path too, rather than relying solely on the firing hook.
                bool nativeBlocked = !m.Medic && Combat(c) is AIObjectiveCombat combat && combat.isAimBlocked;
                if (!nativeBlocked) m.NativeBlockedAt = 0;
                else if (m.NativeBlockedAt == 0) m.NativeBlockedAt = Timing.TotalTime;
                if (m.NativeBlockedAt > 0 && Timing.TotalTime - m.NativeBlockedAt > 6)
                { FailFormation(g); return; }
                if (m.BlockedShotAt > 0 && Timing.TotalTime - m.BlockedShotAt > 4)
                { FailFormation(g); return; }
                m.ProgressAt = Timing.TotalTime; m.Progress = c.Position;
                Hold(m); if (c == g.Leader) DrawSidearm(g);
                if (m.Medic) StepMedical(c, g.Leader, g.Shooters, deltaTime);
                return;
            }
            if (c == g.Leader && !StowSidearm(g)) { FailFormation(g); return; }
            if (c == g.Leader) g.Shield.SetGrip(c, InvSlotType.LeftHand | InvSlotType.RightHand);
            if (Vector2.DistanceSquared(c.Position, m.Progress) > 100)
            { m.Progress = c.Position; m.ProgressAt = Timing.TotalTime; }
            if (Timing.TotalTime - m.ProgressAt > 3)
            {
                if (c == g.Leader && g.Shield.Holder == c)
                {
                    FailFormation(g); return;
                }
                retry[c] = Timing.TotalTime + 3;
                if (c == g.Leader) FailFormation(g); else { Drop(c); ResumeCombat(new[] { c }, g.Enemy); }
                return;
            }
            c.ClearInput(InputType.Crouch); ((HumanoidAnimController)c.AnimController).Crouching = false;
            if (g.Repositioning && c != g.Leader)
            { c.ClearInput(InputType.Run); PatrolAim(c, g.Facing); }
            else c.SetInput(InputType.Run, hit: false, held: true);
            if (Steering(ai) is IndoorsSteeringManager steering)
            {
                PatrolMove(c, steering, destination, c.AnimController.GetCurrentSpeed(c == g.Leader || !g.Repositioning));
                if (steering.CurrentPath?.Unreachable == true)
                { if (c == g.Leader) FailFormation(g); else { Drop(c); ResumeCombat(new[] { c }, g.Enemy); } }
            }
        }
        private static void Update(HumanAIController __instance, float deltaTime)
        {
            if (HumanAIController.DisableCrewAI)
            {
                ReleaseCrewAutomation();
                return;
            }
            if (ReflectionShield.GripAuthority && StepPlayerEscort(__instance, deltaTime)) return;
            Step(__instance, deltaTime);
        }
        private static void UpdateEnemy(EnemyAIController __instance, float deltaTime) => Step(__instance, deltaTime);
        private static bool Move(AIObjectiveCombat __instance)
        {
            var c = CombatActor(__instance);
            return CrewAIEnabled(c) && !Controls(c) && !HoldBallisticCombatPosition(__instance);
        }
        private static bool Equip(AIObjectiveCombat __instance, ref bool __result)
        {
            var c = CombatActor(__instance);
            if (!CrewAIEnabled(c)) return true;
            if (PatrolLeader(c)) { __result = false; return false; }
            if (MedicControls(c)) { __result = false; return false; }
            if (!members.TryGetValue(c, out var m) || m.Group.Leader != c || !Valid(m.Group)) return true;
            // Equip runs before Attack. Letting vanilla select a two-handed weapon here
            // would stow the shield before our Attack hook ever got a chance to act.
            if (m.Group.Holding)
            {
                DrawSidearm(m.Group);
                var sidearm = c.HeldItems.FirstOrDefault(i => i.GetComponent<RangedWeapon>() != null);
                if (sidearm != null) { __instance.Weapon = sidearm; return true; }
            }
            __result = false;
            return false;
        }
        private static bool Attack(AIObjectiveCombat __instance)
        {
            var c = CombatActor(__instance);
            if (!CrewAIEnabled(c)) return true;
            if (PatrolLeader(c)) { c.ClearInput(InputType.Shoot); return false; }
            if (MedicControls(c)) { c.ClearInput(InputType.Shoot); return false; }
            if (!members.TryGetValue(c, out var m) || !Valid(m.Group)) return true;
            if (c == m.Group.Leader && !m.Group.Holding) { c.ClearInput(InputType.Shoot); return false; }
            if (c == m.Group.Leader && !TacticalCoverAI.Ranged(c)) return false;
            if (c == m.Group.Leader)
            {
                var sidearm = c.HeldItems.FirstOrDefault(i => i.GetComponent<RangedWeapon>() != null);
                if (sidearm == null) return false;
                if (__instance.Weapon != sidearm) __instance.Weapon = sidearm;
            }
            // Formation members may aim/reload normally. Actual firing gets the geometric gate below.
            return true;
        }
        private static void Pose(HumanoidAnimController __instance)
        {
            if (!__instance.Character.IsAIControlled || !CrewAIEnabled(__instance.Character)) return;
            FormationAim(__instance.Character);
            MedicalAim(__instance.Character);
            if (PlayerPosture(__instance.Character)) return;
            if (patrolMembers.TryGetValue(__instance.Character, out var patrol) && PatrolValid(patrol))
            {
                __instance.Crouching = false;
                PatrolAim(__instance.Character, patrol.Facing);
                MedicalAim(__instance.Character);
                return;
            }
#if CLIENT
            if (!ReflectionShield.GripAuthority && ClientSlot(__instance.Character, out int slot))
            { __instance.Crouching = slot <= 1; return; }
#endif
            if (members.TryGetValue(__instance.Character, out var m) && m.Arrived && Valid(m.Group)
                && m.Actor.Stun <= 0) Hold(m);
        }
        private static void ExtendWeapon(AnimController __instance, Item item, bool aim, ref Vector2 itemPos)
        {
            if (ReflectionShield.GripAuthority && aim && item?.GetComponent<RangedWeapon>() != null
                && playerEscorts.TryGetValue(__instance.Character, out var escort) && escort.Ready && PlayerEscortValid(escort))
            { itemPos.X += ConvertUnits.ToSimUnits(20); return; }
#if CLIENT
            if (!ReflectionShield.GripAuthority)
            {
                if (aim && item?.GetComponent<RangedWeapon>() != null && ClientSlot(__instance.Character, out int slot) && slot > 0)
                    itemPos.X += ConvertUnits.ToSimUnits(20);
                return;
            }
#endif
            if (!aim || item?.GetComponent<RangedWeapon>() == null
                || !members.TryGetValue(__instance.Character, out var m) || !m.Arrived || !Valid(m.Group)) return;
            // Adjust the real native hand/weapon pose, never the projectile origin or friendly-fire filter.
            // A modest reach assists staggered rear positions; short weapons still must pass Fire's gate.
            if (m.Actor != m.Group.Leader) itemPos.X += ConvertUnits.ToSimUnits(20);
        }
        private static void Changed(Group g)
        {
#if SERVER
            int layout = groups.Contains(g) ? g.Leader.ID : 0;
            foreach (var c in g.Shooters) layout = unchecked(layout * 31 + c.ID);
            foreach (var c in new[] { g.Leader }.Concat(g.Shooters))
                layout = unchecked(layout * 2 + (members.TryGetValue(c, out var m) && m.Arrived ? 1 : 0));
            if (layout == g.LastLayout || g.Shield.Item.Removed) return;
            g.LastLayout = layout; g.Shield.Item.CreateServerEvent(g.Shield);
#endif
        }
#if SERVER
        internal static void Write(ReflectionShield shield, IWriteMessage msg)
        {
            if (WritePlayerLayout(shield, msg)) return;
            var g = groups.FirstOrDefault(g => g.Shield == shield);
            for (int i = 0; i < 5; i++)
            {
                var c = g == null ? null : i == 0 ? g.Leader : g.Shooters.ElementAtOrDefault(i - 1);
                msg.WriteUInt16(c?.ID ?? 0);
                msg.WriteBoolean(c != null && members.TryGetValue(c, out var m) && m.Arrived);
            }
        }
#endif
#if CLIENT
        private static readonly Dictionary<ReflectionShield, (ushort ID, bool Ready)[]> clientLayouts = new();
        internal static void Read(ReflectionShield shield, IReadMessage msg)
        {
            var slots = new (ushort ID, bool Ready)[5];
            for (int i = 0; i < 5; i++) slots[i] = (msg.ReadUInt16(), msg.ReadBoolean());
            clientLayouts[shield] = slots;
        }
        private static bool ClientSlot(Character c, out int slot)
        {
            slot = -1;
            if (c == null || c.Removed || c.Stun > 0 || c.IsIncapacitated) return false;
            foreach (var entry in clientLayouts)
            {
                if (entry.Key.Item.Removed || entry.Key.Holder == null || entry.Key.Item.Condition <= 0) continue;
                for (int i = 0; i < 5; i++)
                    if (entry.Value[i].ID == c.ID && entry.Value[i].Ready) { slot = i; return true; }
            }
            return false;
        }
#endif
        internal static void Patch(Harmony h)
        {
            h.Patch(AccessTools.Method(typeof(Character), "UpdateAll"),
                prefix: new HarmonyMethod(typeof(ShieldFormation), nameof(MaintainPatrols)));
            PatchPlayerAim(h);
            PatchEquipmentRetention(h);
            PatchBallisticAim(h);
            PatchMedical(h);
            h.Patch(AccessTools.Method(typeof(Holdable), "OnPusherCollision"),
                prefix: new HarmonyMethod(typeof(ShieldFormation), nameof(PassFriendly)));
            h.Patch(AccessTools.Method(typeof(CharacterInventory), "TryPutItem", new[] {
                typeof(Item), typeof(Character), typeof(IEnumerable<InvSlotType>), typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(bool) }),
                prefix: new HarmonyMethod(typeof(ShieldFormation), nameof(KeepShield)));
            h.Patch(AccessTools.Method(typeof(HumanAIController), "Update", new[] { typeof(float) }),
                postfix: new HarmonyMethod(typeof(ShieldFormation), nameof(Update)) { priority = Priority.First });
            h.Patch(AccessTools.Method(typeof(EnemyAIController), "Update", new[] { typeof(float) }),
                postfix: new HarmonyMethod(typeof(ShieldFormation), nameof(UpdateEnemy)) { priority = Priority.Last });
            h.Patch(AccessTools.Method(typeof(AIObjectiveCombat), "Move"), prefix: new HarmonyMethod(typeof(ShieldFormation), nameof(Move)));
            h.Patch(AccessTools.Method(typeof(AIObjectiveCombat), "Equip"), prefix: new HarmonyMethod(typeof(ShieldFormation), nameof(Equip)));
            h.Patch(AccessTools.Method(typeof(AIObjectiveCombat), "Attack"), prefix: new HarmonyMethod(typeof(ShieldFormation), nameof(Attack)) { priority = Priority.First });
            h.Patch(AccessTools.Method(typeof(HumanoidAnimController), "UpdateAnim", new[] { typeof(float) }),
                prefix: new HarmonyMethod(typeof(ShieldFormation), nameof(Pose)) { priority = Priority.Last });
            h.Patch(AccessTools.Method(typeof(RangedWeapon), "Use", new[] { typeof(float), typeof(Character) }),
                prefix: new HarmonyMethod(typeof(ShieldFormation), nameof(Fire)),
                finalizer: new HarmonyMethod(typeof(ShieldFormation), nameof(EndFire)));
            h.Patch(AccessTools.Method(typeof(Projectile), "Shoot"),
                prefix: new HarmonyMethod(typeof(ShieldFormation), nameof(LaunchAtMuzzle)) { priority = Priority.Last });
            // Native weapon reach and aiming remain unchanged.
        }
        internal static void Clear()
        {
            medicalStates = new();
            foreach (var c in playerEscorts.Keys.ToArray()) ReleasePlayerEscort(c);
            playerEscorts.Clear(); playerSquads.Clear(); playerLayouts.Clear(); nextPlayerRecruit = 0;
            patrols.Clear(); patrolMembers.Clear(); returning.Clear(); nextPatrol = 0;
            foreach (var g in groups.ToArray()) Dismiss(g); members.Clear(); groups.Clear(); retry.Clear(); nextRecruit = 0;
            crewAIDisabled = false;
#if CLIENT
            clientLayouts.Clear();
#endif
        }
        internal static void Removed(ReflectionShield shield)
        {
            foreach (var e in playerEscorts.Values.Where(e => e.Shield == shield).ToArray()) ReleasePlayerEscort(e.Actor);
            playerLayouts.Remove(shield);
            foreach (var g in groups.Where(g => g.Shield == shield).ToArray()) Dismiss(g);
#if CLIENT
            clientLayouts.Remove(shield);
#endif
        }
    }
}
