using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    internal static partial class ShieldFormation
    {
        private sealed class ReturnIntent
        {
            internal Patrol Patrol;
            internal double Until;
        }
        private static readonly Dictionary<Character, ReturnIntent> returning = new();
        private static readonly List<Character> invalidReturners = new();
        private static int ReturningCount(Patrol p) => returning.Values.Count(r => r.Patrol == p);
        internal static bool Returning(Character c) => c != null && returning.ContainsKey(c);
        private static bool ReturnValid(Character c, ReturnIntent r) => !c.Removed && !c.IsDead && !c.IsIncapacitated
            && c.IsAIControlled && c.AIController is HumanAIController && CautiousInvestigation.IsCautious(c)
            && patrols.Contains(r.Patrol) && PatrolValid(r.Patrol) && Timing.TotalTime < r.Until
            && c.Submarine == r.Patrol.Leader.Submarine
            && Vector2.DistanceSquared(c.WorldPosition, r.Patrol.Leader.WorldPosition) < 1500 * 1500;
        private static void ReleaseFollower(Patrol p, Character c, bool tryReturn)
        {
            p.Followers.Remove(c); patrolMembers.Remove(c); p.Progress.Remove(c); p.ProgressAt.Remove(c);
            Compact(p);
            var intent = new ReturnIntent { Patrol = p, Until = Timing.TotalTime + 15 };
            if (tryReturn && ReturnValid(c, intent)) returning[c] = intent;
            else retry[c] = Timing.TotalTime + 3;
        }
        internal static bool TryReturnTarget(Character c, out Character leader)
        {
            leader = null;
            if (!returning.TryGetValue(c, out var intent)) return false;
            if (!ReturnValid(c, intent)) { returning.Remove(c); return false; }
            leader = intent.Patrol.Leader;
            return true;
        }
        internal static bool FinishReturn(Character c)
        {
            if (!TryReturnTarget(c, out var leader)) return false;
            var p = returning[c].Patrol;
            if (c.CurrentHull != leader.CurrentHull || Vector2.DistanceSquared(c.Position, leader.Position) > 120 * 120
                || !OpticalCamouflageAI.Unobstructed(c, leader)) return false;
            returning.Remove(c);
            if (p.Followers.Count >= 4) return false;
            p.Followers.Add(c); patrolMembers[c] = p;
            p.Progress[c] = c.Position; p.ProgressAt[c] = Timing.TotalTime;
            Compact(p);
            return true;
        }
        private static void UpdateReturns()
        {
            invalidReturners.Clear();
            foreach (var pair in returning)
                if (!ReturnValid(pair.Key, pair.Value)) invalidReturners.Add(pair.Key);
            foreach (var character in invalidReturners) returning.Remove(character);
        }
    }
}
