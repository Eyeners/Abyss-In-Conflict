using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    public sealed partial class CautiousInvestigation
    {
        private const double FlightSampleInterval = 0.1;
        private sealed class Flight
        {
            internal Projectile Projectile;
            internal Character Shooter;
            internal Point Origin;
            internal Vector2 PreviousPosition;
            internal Vector2 PreviousVelocity;
            internal Submarine PreviousSub;
            internal double SampledAt, NextSample, Until;
            internal bool Smoke, Suppression;
            internal readonly HashSet<Character> Suppressed = new();
        }
        private struct ImpactSample
        {
            internal Flight Flight;
            internal Vector2 Position, Velocity;
            internal Submarine Submarine;
        }
        private sealed class Ray
        {
            internal Character Shooter;
            internal Point Origin;
            internal Vector2 End;
            internal bool Smoke, Suppression;
        }
        private static readonly List<Flight> flights = new();
        private static readonly Dictionary<Projectile, Flight> flightLookup = new();
        private static bool WatchingSmoke() => states.Values.Any(s => s.SmokeFocus
            && Timing.TotalTime - s.LastSmokeSeen < 2 && IsCautious(s.AI.Character));
        private static bool Threatening(Projectile p, Character shooter) => shooter?.Removed != true
            && p.Attack != null && (p.Attack.ItemDamage > 0 || p.Attack.StructureDamage > 0
                || p.Attack.Afflictions.Keys.Any(a => a.Strength > 0 && !a.Prefab.IsBuff));

        private void PatchProjectiles()
        {
            harmony.Patch(AccessTools.Method(typeof(Projectile), "Launch"),
                postfix: new HarmonyMethod(GetType(), nameof(Launched)));
            harmony.Patch(AccessTools.Method(typeof(Projectile), "DoHitscan"),
                prefix: new HarmonyMethod(GetType(), nameof(BeforeRay)), postfix: new HarmonyMethod(GetType(), nameof(AfterRay)));
            harmony.Patch(AccessTools.Method(typeof(Projectile), "HandleProjectileCollision"),
                prefix: new HarmonyMethod(GetType(), nameof(BeforePhysicalImpact)),
                postfix: new HarmonyMethod(GetType(), nameof(PhysicalImpact)));
        }
        private static void Launched(Projectile __instance, Character user)
        {
            if (!Authority || __instance.Hitscan
                || __instance.Item.Removed || !__instance.ProjectileActive) return;
            bool smoke = user != null && WatchingSmoke() && SmokeObscurant.Contains(user.WorldPosition);
            bool suppression = ProjectileSuppression.Strength(__instance) > 0;
            if ((!smoke && !suppression) || !Threatening(__instance, user)) return;
            var point = new Point(__instance.Item.WorldPosition, __instance.Item.Submarine);
            if (!flightLookup.TryGetValue(__instance, out var flight))
            {
                flight = new Flight(); flights.Add(flight); flightLookup.Add(__instance, flight);
            }
            flight.Projectile = __instance; flight.Shooter = user; flight.Origin = point;
            flight.Smoke = smoke; flight.Suppression = suppression; flight.Suppressed.Clear();
            flight.Until = Timing.TotalTime + 30;
            AnchorFlight(flight);
        }
        private static void BeforeRay(Projectile __instance, Vector2 dir, out Ray __state)
        {
            __state = null;
            var user = __instance.User ?? __instance.Attacker;
            if (!Authority) return;
            bool smoke = user != null && WatchingSmoke() && SmokeObscurant.Contains(user.WorldPosition);
            bool suppression = ProjectileSuppression.Strength(__instance) > 0;
            if ((!smoke && !suppression) || !Threatening(__instance, user)) return;
            Vector2 start = __instance.Item.WorldPosition;
            __state = new Ray { Shooter = user, Origin = new Point(start, __instance.Item.Submarine), Smoke = smoke, Suppression = suppression,
                End = start + dir * Math.Min(50000, __instance.HitScanMaxRange) };
        }
        private static void AfterRay(Projectile __instance, Ray __state, bool __runOriginal)
        {
            if (__state == null || !__runOriginal) return;
            // Read the native stopping rule, including penetration, rather than extending a miss through walls.
            Vector2 end = __instance.MaxTargetsToHitReached(__instance.Hits) ? __instance.Item.WorldPosition : __state.End;
            if (__state.Smoke) NoticeSegment(__state.Shooter, __state.Origin, __state.Origin.WorldPosition, end);
            if (__state.Suppression)
            {
                Span<Vector2> path = stackalloc Vector2[2]; path[0] = __state.Origin.WorldPosition; path[1] = end;
                var processed = NearbyCharacters.Rent();
                try { ProjectileSuppression.ApplyPath(__instance, __state.Shooter, __state.Origin.Submarine, path, processed); }
                finally { NearbyCharacters.Return(processed); }
            }
        }
        private static void ObserveProjectiles()
        {
            for (int i = flights.Count - 1; i >= 0; i--)
            {
                var flight = flights[i]; var p = flight.Projectile;
                if (p.Item.Removed || flight.Shooter?.Removed == true || Timing.TotalTime > flight.Until)
                { RemoveFlight(i); continue; }
                bool finished = !p.ProjectileActive || p.IsStuckToTarget;
                if (!finished && Timing.TotalTime < flight.NextSample) continue;
                NoticeFlight(flight, p.Item.WorldPosition, Velocity(p), p.Item.Submarine);
                AnchorFlight(flight);
                if (finished) RemoveFlight(i);
            }
        }
        private static Vector2 Velocity(Projectile projectile)
            => ConvertUnits.ToDisplayUnits(projectile.Item.body?.LinearVelocity ?? Vector2.Zero);
        private static void AnchorFlight(Flight flight)
        {
            var item = flight.Projectile.Item;
            flight.PreviousSub = item.Submarine;
            flight.PreviousPosition = item.WorldPosition - (item.Submarine?.Position ?? Vector2.Zero);
            flight.PreviousVelocity = Velocity(flight.Projectile);
            flight.SampledAt = Timing.TotalTime;
            flight.NextSample = Timing.TotalTime + FlightSampleInterval;
        }
        private static void RemoveFlight(int index)
        {
            flightLookup.Remove(flights[index].Projectile); flights.RemoveAt(index);
        }
        private static void ClearFlights() { flights.Clear(); flightLookup.Clear(); }
        private static void BeforePhysicalImpact(Projectile __instance, Vector2 velocity, out ImpactSample __state)
        {
            __state = default;
            if (!Authority || __instance.Hitscan || !flightLookup.TryGetValue(__instance, out var flight)) return;
            // Capture incoming velocity before native reflection/penetration/sticking changes it.
            __state = new ImpactSample { Flight = flight, Position = __instance.Item.WorldPosition,
                Velocity = ConvertUnits.ToDisplayUnits(velocity), Submarine = __instance.Item.Submarine };
        }
        private static void PhysicalImpact(Projectile __instance, bool __result, bool __runOriginal, ImpactSample __state)
        {
            if (!__runOriginal || !__result || __state.Flight == null) return;
            NoticeFlight(__state.Flight, __state.Position, __state.Velocity, __state.Submarine);
            // Never interpolate across a bounce, and never process this travelled section twice.
            if (!__instance.Item.Removed) AnchorFlight(__state.Flight);
        }
        private static void NoticeFlight(Flight flight, Vector2 end, Vector2 velocity, Submarine sub)
        {
            Span<Vector2> path = stackalloc Vector2[4];
            Vector2 start = flight.PreviousPosition + (flight.PreviousSub?.Position ?? Vector2.Zero);
            int count = BuildFlightPath(start, end, flight.PreviousVelocity, velocity,
                (float)(Timing.TotalTime - flight.SampledAt), flight.PreviousSub == sub, path);
            if (flight.Smoke) NoticePath(flight.Shooter, flight.Origin, path.Slice(0, count));
            if (flight.Suppression) ProjectileSuppression.ApplyPath(flight.Projectile, flight.Shooter, sub, path.Slice(0, count), flight.Suppressed);
        }
        // Reconstruct only the elapsed interval; no predicted future pass can alert an AI.
        // Straight/gentle arcs use one segment. Significant curvature gets at most three.
        internal static int BuildFlightPath(Vector2 start, Vector2 end, Vector2 startVelocity,
            Vector2 endVelocity, float elapsed, bool sameFrame, Span<Vector2> path)
        {
            path[0] = start;
            if (!sameFrame || elapsed <= 0 || elapsed > 0.25f)
            { path[1] = end; return 2; }
            float limit = Vector2.Distance(start, end) * 2 + 16;
            Vector2 Clamp(Vector2 tangent) => tangent.LengthSquared() > limit * limit
                ? Vector2.Normalize(tangent) * limit : tangent;
            Vector2 a = Clamp(startVelocity * elapsed), b = Clamp(endVelocity * elapsed);
            Vector2 third = Vector2.Hermite(start, a, end, b, 1f / 3);
            Vector2 twoThirds = Vector2.Hermite(start, a, end, b, 2f / 3);
            float bend = Math.Max(Vector2.DistanceSquared(third, Vector2.Lerp(start, end, 1f / 3)),
                Vector2.DistanceSquared(twoThirds, Vector2.Lerp(start, end, 2f / 3)));
            if (bend <= 8 * 8) { path[1] = end; return 2; }
            if (bend <= 32 * 32)
            { path[1] = Vector2.Hermite(start, a, end, b, 0.5f); path[2] = end; return 3; }
            path[1] = third; path[2] = twoThirds; path[3] = end; return 4;
        }
        private static void NoticeSegment(Character shooter, Point origin, Vector2 start, Vector2 end)
        {
            Span<Vector2> path = stackalloc Vector2[2]; path[0] = start; path[1] = end;
            NoticePath(shooter, origin, path);
        }
        internal static float ClosestOnPath(ReadOnlySpan<Vector2> path, Vector2 eye, out Vector2 closest)
        {
            closest = default; float distance = float.MaxValue;
            for (int i = 1; i < path.Length; i++)
            {
                Vector2 segment = path[i] - path[i - 1]; float length = segment.LengthSquared();
                if (length < 1) continue;
                float along = MathHelper.Clamp(Vector2.Dot(eye - path[i - 1], segment) / length, 0, 1);
                Vector2 point = path[i - 1] + segment * along;
                float squared = Vector2.DistanceSquared(eye, point);
                if (squared < distance) { closest = point; distance = squared; }
            }
            return distance;
        }
        private static void NoticePath(Character shooter, Point origin, ReadOnlySpan<Vector2> path)
        {
            if (states.Count == 0) return;
            var candidates = NearbyCharacters.Rent();
            try
            {
                NearbyCharacters.QueryPath(origin.Submarine, path, 250, candidates);
                foreach (var observer in candidates)
                {
                    if (observer.AIController is not HumanAIController ai || !states.TryGetValue(ai, out var state)
                        || observer == shooter || !IsCautious(observer) || !state.SmokeFocus
                        || Timing.TotalTime - state.LastSmokeSeen > 2 || observer.Submarine != origin.Submarine) continue;
                    float distance = ClosestOnPath(path, NearbyCharacters.Eye(observer), out Vector2 closest);
                    if (distance > 250 * 250) continue;
                    // Only associate the bullet with a smoke bank this guard actually observed.
                    if (!IncomingFromKnownSmoke(state, origin.WorldPosition)) continue;
                    var point = new Point(closest, observer.Submarine);
                    if (distance <= 100 * 100 ? !observer.CanSeeTarget(point, checkFacing: false) : !Sees(observer, point)) continue;
                    Stop(state);
                    LastSeenSearch.SuppressSmoke(state.AI, shooter, state.FocusWorld, state.FocusSub);
                }
            }
            finally { NearbyCharacters.Return(candidates); }
        }
    }
}
