using System.Linq;
using Barotrauma;

namespace AIC.Components
{
    internal static partial class ShieldFormation
    {
        private static void ResumeCombat(Character[] actors, Character enemy)
        {
            foreach (var actor in actors)
            {
                returning.Remove(actor);
                retry[actor] = Timing.TotalTime + 10;
                if (!Usable(actor)) continue;
                // Remove automatic formation contact objectives before handing the
                // same enemy to vanilla, avoiding a stale defensive target winning priority.
                if (actor.AIController is HumanAIController manager)
                    foreach (var old in manager.ObjectiveManager.Objectives.OfType<AIObjectiveCombat>()
                        .Where(o => o.Mode == AIObjectiveCombat.CombatMode.Offensive
                            || o.Mode == AIObjectiveCombat.CombatMode.Defensive).ToArray())
                    { old.Abandon = true; manager.ObjectiveManager.Objectives.Remove(old); }
                Steering(actor.AIController)?.Reset();
                actor.AnimController.TargetMovement = Microsoft.Xna.Framework.Vector2.Zero;
                actor.ClearInput(InputType.Run); actor.ClearInput(InputType.Crouch); actor.ClearInput(InputType.Shoot);
                if (actor.AnimController is HumanoidAnimController anim) anim.Crouching = false;
                if (enemy?.Removed == false && !enemy.IsDead && !Friendly(actor, enemy)
                    && actor.AIController is HumanAIController human)
                {
                    human.AddCombatObjective(AIObjectiveCombat.CombatMode.Offensive, enemy);
                    human.SortTimer = 0;
                }
            }
        }
        private static void FailFormation(Group g)
        {
            var actors = g.Shooters.Prepend(g.Leader).ToArray();
            var enemy = g.Enemy;
            Dismiss(g);
            ResumeCombat(actors, enemy);
        }
        private static void FailPatrol(Patrol p, Character enemy)
        {
            var actors = p.Followers.Prepend(p.Leader).ToArray();
            LeavePatrol(p);
            ResumeCombat(actors, enemy);
        }
    }
}
