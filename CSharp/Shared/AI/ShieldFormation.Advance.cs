using System;
using System.Linq;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    internal static partial class ShieldFormation
    {
        private static bool KnownContact(Character observer, out Character enemy, out Vector2 world)
        {
            enemy = Target(observer); world = default;
            if (enemy != null)
            {
                if (!LastSeenSearch.TryLastSeen(observer, enemy, out world)) world = enemy.WorldPosition;
                return !Friendly(observer, enemy);
            }
            return LastSeenSearch.TryFormationContact(observer, out enemy, out world) && !Friendly(observer, enemy);
        }
        private static bool UnseenContact(Character c) => KnownContact(c, out var enemy, out _)
            && !OpticalCamouflageAI.RawVisible(c, enemy);
        private static Patrol AdvanceGroup(Group g)
        {
            var p = new Patrol { Leader = g.Leader, Shield = g.Shield, Facing = g.Facing,
                RetainedFormation = true, PatrolAnchor = g.Leader.Position,
                LeaderProgress = g.Leader.Position, LeaderProgressAt = Timing.TotalTime,
                AdvanceEnemy = g.Enemy, AdvanceUntil = Timing.TotalTime + 8,
                AdvancePoint = g.LastVisiblePoint ?? g.Leader.Position };
            foreach (var observer in g.Shooters.Prepend(g.Leader))
                if (LastSeenSearch.TryLastSeen(observer, g.Enemy, out var world))
                { p.AdvancePoint = world - (g.Leader.Submarine?.Position ?? Vector2.Zero); break; }
            foreach (var c in g.Shooters.ToArray())
            {
                p.Followers.Add(c); p.Progress[c] = c.Position; p.ProgressAt[c] = Timing.TotalTime;
                Drop(c); patrolMembers[c] = p;
            }
            Drop(g.Leader); groups.Remove(g); Changed(g);
            patrolMembers[g.Leader] = p; patrols.Add(p);
            return p;
        }
        private static bool AdvancePatrol(Patrol p)
        {
            if (p.AdvanceEnemy != null && (p.AdvanceEnemy.Removed || p.AdvanceEnemy.IsDead
                || Timing.TotalTime >= p.AdvanceUntil))
            {
                if (p.AdvanceEnemy?.Removed == false && !p.AdvanceEnemy.IsDead)
                { FailPatrol(p, p.AdvanceEnemy); return false; }
                if (!p.RetainedFormation) { retry[p.Leader] = Timing.TotalTime + 3; LeavePatrol(p); return false; }
                p.AdvanceEnemy = null; p.Destination = null; p.PatrolAnchor = p.Leader.Position;
                p.LeaderProgressAt = Timing.TotalTime;
                return true;
            }
            foreach (var observer in p.Followers.Prepend(p.Leader))
            {
                if (!KnownContact(observer, out var enemy, out var world)) continue;
                var local = world - (p.Leader.Submarine?.Position ?? Vector2.Zero);
                // This local controller cannot lead a stacked formation through ladders/other floors.
                if (Math.Abs(local.Y - p.Leader.Position.Y) >= 100) continue;
                bool observed = OpticalCamouflageAI.RawVisible(observer, enemy);
                if (p.AdvanceEnemy != enemy || observed)
                {
                    if (p.AdvanceEnemy != enemy)
                    { p.LeaderProgress = p.Leader.Position; p.LeaderProgressAt = Timing.TotalTime; }
                    p.AdvanceEnemy = enemy;
                    p.AdvancePoint = observed ? enemy.WorldPosition - (p.Leader.Submarine?.Position ?? Vector2.Zero) : local;
                    p.AdvanceUntil = Timing.TotalTime + 8;
                }
                break;
            }
            if (p.AdvanceEnemy == null) return true;
            var delta = p.AdvancePoint - p.Leader.Position;
            if (Math.Abs(delta.X) > 30)
            {
                float facing = Math.Sign(delta.X);
                if (p.Facing != facing) { p.Facing = facing; Compact(p); }
            }
            p.Destination = Math.Abs(delta.X) > 80 ? p.AdvancePoint : null;
            return true;
        }
    }
}
