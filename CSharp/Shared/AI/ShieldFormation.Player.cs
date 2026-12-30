using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using Microsoft.Xna.Framework;
using HarmonyLib;
using FarseerPhysics;

namespace AIC.Components
{
    internal static partial class ShieldFormation
    {
        private sealed class PlayerEscort
        {
            internal Character Leader, Actor, Enemy;
            internal ReflectionShield Shield;
            internal int Slot;
            internal bool Ready;
            internal bool Medic;
            internal AIObjectiveGoTo CatchUp;
            internal double NextCatchUp;
            internal Vector2 AimPoint;
        }
        private sealed class EscortFollow : AIObjectiveGoTo
        {
            private readonly PlayerEscort escort;
            internal EscortFollow(PlayerEscort e, HumanAIController ai)
                : base(e.Leader, e.Actor, ai.ObjectiveManager, repeat: true, getDivingGearIfNeeded: true,
                    minimumCloseEnoughDistance: 80)
            {
                escort = e; IsFollowOrder = true; IgnoreIfTargetDead = true;
                AllowGoingOutside = false; SpeakIfFails = false;
            }
            protected override bool AllowInFriendlySubs => true;
            protected override bool AllowInAnySub => true;
            protected override float GetPriority() => PlayerEscortValid(escort) && Target(escort.Actor) == null
                && !PlayerClose(escort) ? 80 : 0;
        }
        private static readonly Dictionary<Character, PlayerEscort> playerEscorts = new();
        private static readonly Dictionary<ReflectionShield, List<PlayerEscort>> playerSquads = new();
        private static readonly Dictionary<ReflectionShield, int> playerLayouts = new();
        private static readonly List<PlayerEscort> playerEscortSnapshot = new();
        private static double nextPlayerRecruit;
        private static bool PlayerLeaderValid(Character c) => c != null && !c.Removed && !c.IsDead && !c.IsIncapacitated
            && !c.IsAIControlled && c.AnimController is HumanoidAnimController && c.CurrentHull != null
            && !c.InWater && !c.IsRagdolled && !ChrononFreeze.Frozen(c) && GameMain.World.Gravity.LengthSquared() > .01f
            && MagneticBoots.Get(c)?.WallWalk.Active != true;
        internal static bool EscortOrders(IEnumerable<Order> orders, Character leader, bool medical = false)
        {
            Order follow = null, combat = null;
            int highestPriority = 0;
            foreach (var order in orders)
            {
                if (order.ManualPriority <= 0) continue;
                highestPriority = Math.Max(highestPriority, order.ManualPriority);
                // Strict comparison preserves the first order on equal priorities,
                // matching the previous stable OrderByDescending selection.
                if (order.Identifier == "follow".ToIdentifier()
                    && (follow == null || order.ManualPriority > follow.ManualPriority)) follow = order;
                if ((medical ? order.Identifier == "rescue".ToIdentifier()
                    : order.Identifier == "fightintruders".ToIdentifier() || order.Identifier == "assaultenemy".ToIdentifier())
                    && (combat == null || order.ManualPriority > combat.ManualPriority)) combat = order;
            }
            return follow != null && follow.OrderGiver == leader && combat != null
                && highestPriority <= Math.Max(follow.ManualPriority, combat.ManualPriority);
        }
        private static bool PlayerEscortValid(PlayerEscort e) => PlayerLeaderValid(e.Leader) && Usable(e.Actor)
            && e.Shield.Holder == e.Leader && e.Actor.TeamID == e.Leader.TeamID
            && e.Actor.AIController is HumanAIController ai
            && (EscortOrders(ai.ObjectiveManager.CurrentOrders, e.Leader)
                || HasSpray(e.Actor) && EscortOrders(ai.ObjectiveManager.CurrentOrders, e.Leader, medical: true));
        private static bool PlayerAssigned(Character c) => c != null && playerEscorts.ContainsKey(c);
        internal static bool PlayerControls(Character c) => c != null && playerEscorts.TryGetValue(c, out var e)
            && PlayerEscortValid(e) && PlayerClose(e);
        private static bool PlayerClose(PlayerEscort e) => e.Actor.Submarine == e.Leader.Submarine
            && e.Actor.CurrentHull == e.Leader.CurrentHull
            && Vector2.DistanceSquared(e.Actor.Position, e.Leader.Position) < 400 * 400
            && Submarine.PickBody(e.Actor.SimPosition, e.Leader.SimPosition,
                e.Actor.AnimController.GetAllPhysicsBodies(), Physics.CollisionWall) == null;
        private static void ReleasePlayerEscort(Character c)
        {
            if (!playerEscorts.Remove(c, out var e)) return;
            if (playerSquads.TryGetValue(e.Shield, out var squad))
            {
                squad.Remove(e);
                if (squad.Count == 0) playerSquads.Remove(e.Shield);
            }
            if (e.CatchUp != null)
            {
                e.CatchUp.Abandon = true;
                (c.AIController as HumanAIController)?.ObjectiveManager.Objectives.Remove(e.CatchUp);
            }
            if (c.IsAIControlled)
            {
                c.ClearInput(InputType.Crouch);
                if (c.AnimController is HumanoidAnimController anim) anim.Crouching = false;
            }
            SyncPlayerLayout(e.Shield);
        }
        private static void RecruitPlayerEscorts()
        {
            if (Timing.TotalTime < nextPlayerRecruit) return;
            nextPlayerRecruit = Timing.TotalTime + .25;
            playerEscortSnapshot.Clear();
            playerEscortSnapshot.AddRange(playerEscorts.Values);
            foreach (var e in playerEscortSnapshot)
            {
                if (!PlayerEscortValid(e) || Vector2.DistanceSquared(e.Actor.WorldPosition, e.Leader.WorldPosition) > 1500 * 1500)
                { ReleasePlayerEscort(e.Actor); continue; }
                if ((e.CatchUp?.Abandon == true || e.CatchUp?.IsCompleted == true) && Timing.TotalTime >= e.NextCatchUp)
                {
                    var ai = (HumanAIController)e.Actor.AIController;
                    ai.ObjectiveManager.Objectives.Remove(e.CatchUp);
                    e.CatchUp = new EscortFollow(e, ai); ai.ObjectiveManager.AddObjective(e.CatchUp);
                    e.NextCatchUp = Timing.TotalTime + 2;
                }
            }
            foreach (var shield in ReflectionShield.Shields)
            {
                var leader = shield.Holder;
                if (!PlayerLeaderValid(leader)) continue;
                if (!playerSquads.TryGetValue(shield, out var squad))
                    playerSquads[shield] = squad = new List<PlayerEscort>(4);
                recruitmentCandidates.Clear();
                foreach (var c in Character.CharacterList)
                {
                    if (!Usable(c) || c.TeamID != leader.TeamID || !Available(c)
                        || c.AIController is not HumanAIController ai
                        || !(EscortOrders(ai.ObjectiveManager.CurrentOrders, leader)
                            || HasSpray(c) && EscortOrders(ai.ObjectiveManager.CurrentOrders, leader, medical: true))) continue;
                    float distanceSquared = Vector2.DistanceSquared(c.WorldPosition, leader.WorldPosition);
                    if (distanceSquared >= 1500 * 1500) continue;
                    KeepNearestRecruitmentCandidate(c, distanceSquared, c.ID, 4);
                }
                foreach (var candidate in recruitmentCandidates)
                {
                    var c = candidate.Character;
                    if (playerEscorts.ContainsKey(c)) continue;
                    if (squad.Count >= 4) break;
                    if (members.TryGetValue(c, out var old))
                    { if (old.Group.Leader == c) Dismiss(old.Group); else Drop(c); }
                    if (patrolMembers.TryGetValue(c, out var patrol))
                    { if (patrol.Leader == c) LeavePatrol(patrol); else ReleaseFollower(patrol, c, false); }
                    returning.Remove(c);
                    var e = new PlayerEscort { Actor = c, Leader = leader, Shield = shield };
                    playerEscorts[c] = e;
                    squad.Add(e);
                    var ai = (HumanAIController)c.AIController;
                    e.CatchUp = new EscortFollow(e, ai); ai.ObjectiveManager.AddObjective(e.CatchUp); ai.SortTimer = 0;
                    var ownShield = ReflectionShield.Equipped(c);
                    if (ownShield != null) c.Inventory.TryPutItem(ownShield.Item, c, new[] { InvSlotType.Any });
                }
                squad.Sort((a, b) => a.Slot != b.Slot ? a.Slot.CompareTo(b.Slot) : a.Actor.ID.CompareTo(b.Actor.ID));
                foreach (var escort in squad)
                    escort.Medic = HasSpray(escort.Actor) && EscortOrders(
                        ((HumanAIController)escort.Actor.AIController).ObjectiveManager.CurrentOrders, leader, medical: true);
                OrderSupport(squad, e => e.Medic, e => TacticalCoverAI.Ranged(e.Actor));
                for (int slot = 0; slot < squad.Count; slot++) squad[slot].Slot = slot;
                if (squad.Count == 0) playerSquads.Remove(shield);
                SyncPlayerLayout(shield);
            }
        }
        private static bool StepPlayerEscort(HumanAIController ai, float deltaTime)
        {
            RecruitPlayerEscorts();
            if (!playerEscorts.TryGetValue(ai.Character, out var e) || !PlayerEscortValid(e)) return false;
            var squad = playerSquads[e.Shield];
            var enemy = squad.Select(m => KnownContact(m.Actor, out var t, out _) ? t : null)
                .FirstOrDefault(t => t != null && !Friendly(e.Actor, t));
            bool visible = enemy != null && squad.Any(m => OpticalCamouflageAI.RawVisible(m.Actor, enemy));
            if (visible && squad.Any(m => m.Enemy != enemy))
            {
                ShareContact(e.Actor, squad.Where(m => m.Actor != e.Actor).Select(m => m.Actor).ToArray(), enemy);
                foreach (var m in squad) m.Enemy = enemy;
            }
            e.Enemy = enemy;
            if (!PlayerClose(e)) { SetPlayerReady(e, false); return false; }
            float facing = Math.Sign(e.Leader.AnimController.Dir);
            var c = e.Actor;
            bool moving = Math.Abs(e.Leader.AnimController.Collider.LinearVelocity.X) > .15f;
            int medicalMask = 0;
            foreach (var escort in squad) if (escort.Medic) medicalMask |= 1 << escort.Slot;
            float offset = MedicalSlotOffset(e.Slot, medicalMask, visible && !moving);
            var destination = e.Leader.Position - new Vector2(facing * offset, 0);
            if (MovementImpaired(c)) return true;
            bool arrived = Math.Abs(destination.X - c.Position.X) < 12 && Math.Abs(destination.Y - c.Position.Y) < 65;
            SetPlayerReady(e, arrived && visible && !moving);
            if (arrived && !moving) StopPatrolMove(c, ai.PathSteering);
            else PatrolMove(c, ai.PathSteering, destination, c.AnimController.GetCurrentSpeed(false),
                e.Leader.AnimController.Collider.LinearVelocity.X);
            if (enemy == null) c.ClearInput(InputType.Shoot);
            if (e.Medic) StepMedical(c, e.Leader, squad.Select(m => m.Actor), deltaTime);
            MaintainEscortAim(e);
            c.ClearInput(InputType.Run);
            PlayerPosture(c);
            return true;
        }
        private static void SetPlayerReady(PlayerEscort e, bool ready)
        {
            if (e.Ready == ready) return;
            e.Ready = ready;
            SyncPlayerLayout(e.Shield);
        }
        private static bool PlayerPosture(Character c)
        {
            if (!playerEscorts.TryGetValue(c, out var e) || !PlayerEscortValid(e) || !PlayerClose(e)) return false;
            if (MovementImpaired(c)) return false;
            MaintainEscortAim(e);
            bool crouch = e.Ready && e.Slot == 0;
            if (crouch) c.SetInput(InputType.Crouch, false, true); else c.ClearInput(InputType.Crouch);
            ((HumanoidAnimController)c.AnimController).Crouching = crouch;
            return true;
        }
        private static void MaintainEscortAim(PlayerEscort e)
        {
            var c = e.Actor;
            if (MedicalAim(c)) { e.AimPoint = c.CursorPosition; return; }
            // Native combat owns the gun's aim and its firing decision as one operation.
            if (Combat(c) != null || Target(c) != null) { e.AimPoint = c.CursorPosition; return; }
            e.AimPoint = c.Position + new Vector2(Math.Sign(e.Leader.AnimController.Dir) * 500, 0);
            if (e.Enemy?.Removed == false && !e.Enemy.IsDead)
            {
                if (OpticalCamouflageAI.RawVisible(c, e.Enemy))
                    e.AimPoint = FiringPoint(c, e.Enemy) - (c.Submarine?.Position ?? Vector2.Zero);
                else if (LastSeenSearch.TryLastSeen(c, e.Enemy, out var last))
                    e.AimPoint = last - (c.Submarine?.Position ?? Vector2.Zero);
            }
            c.CursorPosition = e.AimPoint;
            c.SetInput(InputType.Aim, false, true);
            c.AnimController.TargetDir = e.AimPoint.X >= c.Position.X ? Direction.Right : Direction.Left;
        }
        private static void BeforeEscortHold(Holdable __instance)
        {
            var c = __instance.Picker;
            if (MedicalAim(c)) return;
            if (__instance.Item.GetComponent<RangedWeapon>() == null || !PlayerControls(c)
                || MovementImpaired(c) || !c.CanAim) return;
            MaintainEscortAim(playerEscorts[c]);
        }
        private static void EscortHoldTarget(AnimController __instance, Item item, bool aim, ref Vector2? targetPos)
        {
            var c = __instance.Character;
            if (aim && ShieldAim(c, item, out var shieldPoint))
            { targetPos = ConvertUnits.ToSimUnits(shieldPoint); return; }
            // Do not replace the target used by native combat after it has approved a shot.
            if (item?.GetComponent<RangedWeapon>() != null) return;
            if (!aim || item?.GetComponent<RangedWeapon>() == null || !PlayerControls(c)
                || MovementImpaired(c) || !c.CanAim) return;
            var e = playerEscorts[c];
            MaintainEscortAim(e);
            // DoHoldItem normally uses SmoothedCursorPosition, which may still contain
            // the preceding native patrol/noise look. Use the current local aim point.
            targetPos = ConvertUnits.ToSimUnits(e.AimPoint);
        }
        private static void PatchPlayerAim(Harmony h)
        {
            h.Patch(AccessTools.Method(typeof(Holdable), "Update", new[] { typeof(float), typeof(Camera) }),
                prefix: new HarmonyMethod(typeof(ShieldFormation), nameof(BeforeEscortHold)) { priority = Priority.Last });
            h.Patch(AccessTools.Method(typeof(AnimController), "DoHoldItem"),
                prefix: new HarmonyMethod(typeof(ShieldFormation), nameof(EscortHoldTarget)) { priority = Priority.Last });
        }
        private static void SyncPlayerLayout(ReflectionShield shield)
        {
#if SERVER
            int layout = 0;
            if (playerSquads.TryGetValue(shield, out var squad))
                foreach (var e in squad)
                    layout = unchecked(layout * 31 + e.Actor.ID * 2 + (e.Ready ? 1 : 0));
            if (playerLayouts.TryGetValue(shield, out int old) && old == layout) return;
            playerLayouts[shield] = layout;
            if (!shield.Item.Removed) shield.Item.CreateServerEvent(shield);
#endif
        }
#if SERVER
        private static bool WritePlayerLayout(ReflectionShield shield, IWriteMessage msg)
        {
            if (!playerSquads.TryGetValue(shield, out var escorts) || escorts.Count == 0) return false;
            msg.WriteUInt16(escorts[0].Leader.ID); msg.WriteBoolean(false);
            for (int i = 0; i < 4; i++)
            { var e = escorts.ElementAtOrDefault(i); msg.WriteUInt16(e?.Actor.ID ?? 0); msg.WriteBoolean(e?.Ready == true); }
            return true;
        }
#endif
    }
}
