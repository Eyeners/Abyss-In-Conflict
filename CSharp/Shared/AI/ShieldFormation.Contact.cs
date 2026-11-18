using System;
using System.Linq;
using Barotrauma;

namespace AIC.Components
{
    internal static partial class ShieldFormation
    {
        private static void ShareContact(Character leader, Character[] allies, Character enemy)
        {
            foreach (var c in new[] { leader }.Concat(allies))
            {
                if (!Usable(c) || Friendly(c, enemy)) continue;
                // Only called with a contact already recognized by a member. A quiet kill
                // supplies an alert clue instead, never a contact with the hidden killer.
                OpticalCamouflageAI.ShareConfirmedContact(c, enemy);
                PatrolAim(c, Math.Sign(enemy.Position.X - c.Position.X));
                if (c.AIController is HumanAIController human && Target(c) != enemy)
                {
                    // Native AddCombatObjective can retain the old target when two enemies
                    // are within 300 display units. Explicit squad contact replaces only combat.
                    foreach (var old in human.ObjectiveManager.Objectives.OfType<AIObjectiveCombat>()
                        .Where(o => o.Enemy != enemy && (o.Mode == AIObjectiveCombat.CombatMode.Offensive
                            || o.Mode == AIObjectiveCombat.CombatMode.Defensive)).ToArray())
                    { old.Abandon = true; human.ObjectiveManager.Objectives.Remove(old); }
                    human.AddCombatObjective(AIObjectiveCombat.CombatMode.Offensive, enemy);
                    human.SortTimer = 0;
                }
            }
        }
        private static void Reposition(Group g, Character enemy)
        {
            g.Enemy = enemy; g.LastThreat = Timing.TotalTime;
            g.Facing = Math.Sign(enemy.Position.X - g.Leader.Position.X);
            g.Repositioning = true; g.Holding = false;
            if (!Plan(g)) { g.Front = g.Leader.Position; g.NextPlan = Timing.TotalTime + 2; }
            ShareContact(g.Leader, g.Shooters.ToArray(), enemy);
            foreach (var c in new[] { g.Leader }.Concat(g.Shooters))
                if (members.TryGetValue(c, out var member))
                { member.Arrived = false; member.Progress = c.Position; member.ProgressAt = Timing.TotalTime; }
            Changed(g);
        }
        private static bool EngagePatrol(Patrol p)
        {
            if (!Usable(p.Leader)) return false;
            var observers = p.Followers.Prepend(p.Leader).Where(Usable).ToArray();
            var enemy = observers.Select(Target)
                .FirstOrDefault(t => t != null && !t.IsDead && !Friendly(p.Leader, t)
                    && observers.Any(o => OpticalCamouflageAI.RawVisible(o, t))
                    && t.Submarine == p.Leader.Submarine && Math.Abs(t.Position.Y - p.Leader.Position.Y) < 100);
            if (enemy == null) { p.EngageFailedAt = 0; return false; }
            var followers = p.Followers.Where(Usable).Take(4).ToArray();
            var g = new Group { Leader = p.Leader, Shield = p.Shield, Enemy = enemy,
                LastThreat = Timing.TotalTime, Capacity = 4, Repositioning = true };
            // An already held shield is enough to engage. Requiring a free inventory
            // slot to stow the sidearm can otherwise hold the entire squad in patrol forever.
            if (g.Shield.Holder != g.Leader
                && (!StowSidearm(g) || !g.Shield.SetGrip(g.Leader, InvSlotType.LeftHand | InvSlotType.RightHand)))
            {
                if (p.EngageFailedAt == 0) p.EngageFailedAt = Timing.TotalTime;
                if (Timing.TotalTime - p.EngageFailedAt > 1.5)
                {
                    FailPatrol(p, enemy);
                }
                return false;
            }
            // Commit the transition only after the shield is ready. A temporarily
            // blocked inventory/hand must not destroy the existing patrol squad.
            LeavePatrol(p);
            groups.Add(g); Add(g, g.Leader);
            foreach (var c in followers) { g.Shooters.Add(c); Add(g, c); }
            AssignMedicalSupport(g);
            Reposition(g, enemy);
            return true;
        }
    }
}
