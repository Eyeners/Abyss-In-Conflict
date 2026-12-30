using System;
using System.Linq;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    internal static partial class TacticalCoverAI
    {
        internal static bool Watching(Character actor) => actor != null && states.TryGetValue(actor, out var state)
            && state.Watching && state.Cover?.Available == true;

        private static bool WatchRoute(State state, AIController ai, Vector2 destination)
        {
            var actor = state.Actor;
            Vector2 offset = actor.Submarine?.Position ?? Vector2.Zero;
            if (SmokeObscurant.Blocks(actor.WorldPosition, destination + offset)) return false;
            var path = Steering(ai)?.PathFinder.FindPath(actor.SimPosition,
                FarseerPhysics.ConvertUnits.ToSimUnits(destination), actor.Submarine,
                nodeFilter: n => n.Waypoint.CurrentHull != null && n.Waypoint.Submarine == actor.Submarine);
            if (path == null || path.Unreachable || path.HasOutdoorsNodes) return false;
            Vector2 previous = actor.WorldPosition;
            float length = 0;
            foreach (var node in path.Nodes)
            {
                if (SmokeObscurant.Blocks(previous, node.WorldPosition)) return false;
                length += Vector2.Distance(previous, node.WorldPosition); previous = node.WorldPosition;
            }
            return length + Vector2.Distance(previous, destination + offset) <= 600
                && !SmokeObscurant.Blocks(previous, destination + offset);
        }

        private static bool WatchStep(AIController ai, float dt, ref State state)
        {
            var actor = ai.Character;
            if (!Eligible(actor) || !CautiousInvestigation.TryCoverWatch(actor, out var focus)) return false;
            if (state == null) states.Add(actor, state = new State { Actor = actor });
            if (state.Cover != null && (!state.Cover.Available || !state.Cover.Reserved(actor)
                || SmokeObscurant.Contains(actor.WorldPosition) || SmokeObscurant.Contains(state.Cover.Item.WorldPosition))) Release(state);
            if (state.Cover == null && Timing.TotalTime >= state.NextPick)
            {
                state.NextPick = Timing.TotalTime + 1;
                foreach (var cover in TacticalCover.ForSubmarine(actor.Submarine).Where(c => c.Available && c.HasSpace && c.Item.CurrentHull != null
                    && c.Item.Submarine == actor.Submarine && c.Occupants.All(o => o == null || HumanAIController.IsFriendly(actor, o))
                    && Vector2.DistanceSquared(c.Item.WorldPosition, actor.WorldPosition) <= Math.Min(400, c.SearchRange) * Math.Min(400, c.SearchRange))
                    .OrderBy(c => c.Item.CurrentHull == actor.CurrentHull ? 0 : 1)
                    .ThenBy(c => Vector2.DistanceSquared(c.Item.WorldPosition, actor.WorldPosition)).Take(8))
                {
                    if (state.Failed.TryGetValue(cover, out double until) && Timing.TotalTime < until) continue;
                    if (!SafeApproach(actor.WorldPosition, cover.Item.WorldPosition, focus, 150)
                        || SmokeObscurant.Contains(cover.Item.WorldPosition) || !WatchRoute(state, ai, cover.Item.Position)) continue;
                    if (!cover.Reserve(actor)) continue;
                    state.Cover = cover; state.Watching = true; state.Enemy = null;
                    ResetTravelClock(state); AddGoTo(state, ai); break;
                }
            }
            if (state.Cover == null) return false;
            if (!Arrived(state) && Timing.TotalTime >= state.NextSightCheck)
            {
                state.NextSightCheck = Timing.TotalTime + 1;
                if (!WatchRoute(state, ai, Destination(state))) { Failed(state); return false; }
            }
            state.Inputs = true;
            actor.ClearInput(InputType.Shoot);
            actor.CursorPosition = focus - (actor.Submarine?.Position ?? Vector2.Zero);
            if (actor.CanAim) actor.SetInput(InputType.Aim, false, true);
            if (Arrived(state))
            {
                state.Holding = true; ResetTravelClock(state); Hold(actor);
            }
            else if (Stuck(state)) Failed(state);
            else Move(state, ai, dt, FarseerPhysics.ConvertUnits.ToSimUnits(Destination(state)));
            return state.Cover != null;
        }
    }
}
