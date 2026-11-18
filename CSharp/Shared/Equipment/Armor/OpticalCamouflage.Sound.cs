using System;
using System.Collections.Generic;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    public sealed partial class OpticalCamouflageAI
    {
        private static readonly List<Character> smokeTargets = new();
        private static double nextSmokeScan;
        private static void RefreshSmokeTargets()
        {
            if (Timing.TotalTime < nextSmokeScan) return;
            nextSmokeScan = Timing.TotalTime + 0.1;
            smokeTargets.Clear();
            if (!SmokeObscurant.HasClouds) return;
            foreach (var c in Character.CharacterList)
                if (!c.Removed && !c.IsDead && SmokeObscurant.Contains(c.WorldPosition)) smokeTargets.Add(c);
        }
        internal static bool Hidden(Character target) => Concealment.Source(target)?.Concealed == true
            || SmokeObscurant.Contains(target.WorldPosition);
        internal static bool Facing(Character observer, Vector2 point)
        {
            var head = observer.GetSeeingLimb();
            if (head?.body == null) return observer.IsFacing(point);
            Vector2 delta = point - head.WorldPosition;
            float angle = head.body.TransformedRotation;
            return delta.LengthSquared() < 1 || Vector2.Dot(Vector2.Normalize(delta),
                new Vector2((float)Math.Cos(angle), (float)Math.Sin(angle))) >= 0.34202015f;
        }
        // Use the same hull-path distance and closed-room attenuation as InspectNoises.
        internal static float SoundDistance(Character observer, Vector2 point, Hull hull, float range)
            => observer.CurrentHull != null
                ? observer.CurrentHull.GetApproximateDistance(observer.WorldPosition, point, hull, range, 2f)
                : Vector2.Distance(observer.WorldPosition, point);
        private static int HumanHearing(HumanAIController ai, Character target)
        {
            float sound = target.AiTarget?.SoundRange ?? 0;
            // Native noise investigation considers provocative carried items. Reading their
            // live pulse also respects InvisibleKiller's successful-attack sound suppression.
            if (target.Inventory != null)
                foreach (var item in target.Inventory.AllItems)
                    if (!item.Removed && item.HasTag(Tags.ProvocativeToHumanAI) && item.AiTarget?.ShouldBeIgnored() == false)
                        sound = Math.Max(sound, item.AiTarget?.SoundRange ?? 0);
            float range = sound * ai.Hearing;
            if (range <= 0) return 0;
            float distance = SoundDistance(ai.Character, target.WorldPosition, target.CurrentHull, range);
            return distance > range ? 0 : distance <= range * 0.5f ? 2 : 1;
        }
        internal static void DoorSound(Character observer, Character user, float amount)
        {
            if (!Authority || !Hidden(user) || Known(observer, user)) return;
            var state = Get(observer, user);
            // A moving door is a clue at the door, never proof of the operator's identity.
            state.Progress = Math.Min(0.95f, state.Progress + amount / AwarenessCapacity);
            state.Last = Timing.TotalTime;
            state.NoiseHoldUntil = Timing.TotalTime + 1;
            AwarenessMeter.Track(observer, user, state.Progress);
        }
        internal static void CrimeClue(Character observer, Character actor, float amount)
        {
            if (!Authority || !Hidden(actor) || Known(observer, actor)) return;
            Discover(observer, actor);
            var state = Get(observer, actor);
            state.Progress = Math.Clamp(state.Progress + amount / AwarenessCapacity, 0, 1);
            state.NoiseHoldUntil = Timing.TotalTime + 1;
            if (state.Progress >= 1 && !SmokeObscurant.Blocks(observer, actor)) state.KnownUntil = Timing.TotalTime + 8;
            AwarenessMeter.Track(observer, actor, state.Progress);
            CautiousInvestigation.HearSound(observer, actor.WorldPosition, actor.Submarine);
        }
        internal static void KillClue(Character observer, Character actor, Vector2 deathPosition, Submarine sub)
        {
            if (!Authority || Known(observer, actor)) return;
            var state = Get(observer, actor);
            // Seeing a victim fall is a clue, not proof of the hidden shooter's position.
            state.Progress = Math.Max(state.Progress, Math.Min(0.95f, state.Progress + 0.4f / AwarenessCapacity));
            state.Last = Timing.TotalTime; state.NoiseHoldUntil = Timing.TotalTime + 1;
            AwarenessMeter.Track(observer, actor, state.Progress);
            CautiousInvestigation.HearSound(observer, deathPosition, sub);
        }
    }
}
