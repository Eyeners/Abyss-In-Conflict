using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Items.Components;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    internal static partial class FleetEncounter
    {
        private static ConditionalWeakTable<ShipCommandManager, EscortNavigation> escorts = new();
        private static readonly Func<ShipCommandManager, CharacterTeamType, bool> Friendly =
            AccessTools.MethodDelegate<Func<ShipCommandManager, CharacterTeamType, bool>>(
                AccessTools.Method(typeof(ShipCommandManager), "IsFriendlyTeam"));
        private static readonly Action<ShipCommandManager, ShipCommandManager.NavigationStates> SetNavigation =
            AccessTools.MethodDelegate<Action<ShipCommandManager, ShipCommandManager.NavigationStates>>(
                AccessTools.PropertySetter(typeof(ShipCommandManager), nameof(ShipCommandManager.NavigationState)));

        private static float Spacing(Submarine escort, Submarine leader) =>
            (escort.Borders.Width + leader.Borders.Width) * .5f + 1000f;

        // Barotrauma's submarine borders use a top edge with Y increasing upwards.
        private static bool ClearOfLeader(Vector2 position, Submarine escort, Submarine leader)
        {
            var a = escort.GetDockedBorders();
            var b = leader.GetDockedBorders();
            float x = leader.WorldPosition.X - position.X, y = leader.WorldPosition.Y - position.Y;
            return a.Right + 500f < b.Left + x || b.Right + x + 500f < a.Left ||
                a.Y + 500f < b.Y - b.Height + y || b.Y + y + 500f < a.Y - a.Height;
        }

        private sealed class EscortNavigation
        {
            internal readonly Submarine Leader;
            internal readonly Vector2 Destination;
            private readonly List<Vector2> trail = new();
            private readonly float spacing;
            internal readonly List<Submarine> Threats = new();

            internal EscortNavigation(Submarine leader, Submarine escort, Vector2 destination)
            {
                Leader = leader;
                Destination = destination;
                spacing = Spacing(escort, leader);
                trail.Add(escort.WorldPosition);
                trail.Add(leader.WorldPosition);
            }

            internal Vector2 FollowPosition(Vector2 position)
            {
                if (Vector2.DistanceSquared(position, trail[^1]) >= 250f * 250f) trail.Add(position);
                float remaining = spacing;
                for (int i = trail.Count - 1; i >= 0; i--)
                {
                    float length = Vector2.Distance(position, trail[i]);
                    if (length >= remaining)
                    {
                        var target = Vector2.Lerp(position, trail[i], remaining / length);
                        if (i > 0) trail.RemoveRange(0, i);
                        return target;
                    }
                    remaining -= length;
                    position = trail[i];
                }
                return trail[0];
            }
        }

        // Runs on the captain's ordinary navigation tick. Native pathfinding and gun crews remain in control.
        private static void GuideEscort(ShipCommandManager __instance, List<Submarine> ___targetSubmarines)
        {
            if (!escorts.TryGetValue(__instance, out var convoy) || !__instance.AllowPatrolling ||
                __instance.PatrolPositions.Count != 1) return;
            foreach (var sub in convoy.Threats) ___targetSubmarines.Remove(sub);
            convoy.Threats.Clear();
            var leader = convoy.Leader;
            if (leader.Removed || leader.AtDamageDepth)
            {
                __instance.PatrolPositions[0] = convoy.Destination;
                escorts.Remove(__instance);
            }
            else
            {
                var escort = __instance.CommandedSubmarine;
                __instance.PatrolPositions[0] = convoy.FollowPosition(leader.WorldPosition);
                foreach (var m in GameMain.GameSession.Missions)
                {
                    if (m is not SubmarineEncounterMission encounter || encounter.MissionSub is not Submarine enemy ||
                        enemy.Removed || enemy == escort || enemy == leader || enemy.AtDamageDepth ||
                        Friendly(__instance, enemy.TeamID) || ___targetSubmarines.Contains(enemy)) continue;
                    const float rangeSquared = Sonar.DefaultSonarRange * Sonar.DefaultSonarRange;
                    if (Vector2.DistanceSquared(enemy.WorldPosition, leader.WorldPosition) > rangeSquared &&
                        Vector2.DistanceSquared(enemy.WorldPosition, escort.WorldPosition) > rangeSquared) continue;
                    ___targetSubmarines.Add(enemy);
                    convoy.Threats.Add(enemy);
                }
            }
            if (convoy.Threats.Count == 0 && __instance.NavigationState != ShipCommandManager.NavigationStates.Patrol &&
                !___targetSubmarines.Exists(s => !s.Removed && !Friendly(__instance, s.TeamID)))
                SetNavigation(__instance, ShipCommandManager.NavigationStates.Patrol);
        }
    }
}
