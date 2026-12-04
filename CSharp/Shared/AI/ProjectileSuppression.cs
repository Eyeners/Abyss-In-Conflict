using System;
using System.Collections.Generic;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    // The existing Attack affliction is the opt-in and supplies its strength.
    // This adds no second pressure meter, expiry timer, or AI control policy.
    internal static class ProjectileSuppression
    {
        internal const float Radius = 50f; // display units: 0.5 m
        private static readonly Identifier Id = "aic_suppression".ToIdentifier();
        internal static float Strength(Projectile projectile)
        {
            var attack = projectile?.Attack;
            if (attack == null) return 0;
            float strength = 0;
            foreach (var affliction in attack.Afflictions.Keys)
                if (affliction.Prefab.Identifier == Id && affliction.Strength > 0) strength += affliction.Strength;
            strength *= attack.DamageMultiplier;
            return float.IsFinite(strength) ? Math.Max(0, strength) : 0;
        }
        internal static void ApplyPath(Projectile projectile, Character shooter, Submarine sub,
            ReadOnlySpan<Vector2> path, HashSet<Character> processed)
        {
            float strength = Strength(projectile);
            if (strength <= 0 || path.Length < 2 || !AfflictionPrefab.Prefabs.TryGet(Id, out var prefab)) return;
            var candidates = NearbyCharacters.Rent();
            try
            {
                NearbyCharacters.QueryPath(sub, path, Radius, candidates);
                // Native hits are already handled by Attack; collect once per sample,
                // rather than scanning the same hit list for every nearby character.
                foreach (var body in projectile.Hits)
                {
                    var struck = body.UserData as Character ?? (body.UserData as Limb)?.character;
                    if (struck != null) processed.Add(struck);
                }
                foreach (var actor in candidates)
                {
                    if (actor == shooter || !TacticalCoverSystem.Safe(actor) || actor.CharacterHealth == null
                        || processed.Contains(actor)) continue;
                    float distance = CautiousInvestigation.ClosestOnPath(path, actor.WorldPosition, out Vector2 closest);
                    Limb nearest = actor.AnimController?.MainLimb;
                    if (actor.AnimController != null)
                        foreach (var limb in actor.AnimController.Limbs)
                        {
                            if (limb.IsSevered) continue;
                            float d = CautiousInvestigation.ClosestOnPath(path, limb.WorldPosition, out Vector2 pointOnPath);
                            if (d < distance) { distance = d; closest = pointOnPath; nearest = limb; }
                        }
                    if (distance > Radius * Radius) continue;
                    BattlefieldAwareness.Observe(actor, shooter);
                    var point = new SuppressionPoint(closest, sub);
                    if (!actor.CanSeeTarget(point, checkFacing: false)) continue;
                    processed.Add(actor);
                    var affliction = prefab.Instantiate(strength * TacticalCover.SuppressionScale(actor));
                    affliction.Source = shooter;
                    if (nearest != null)
                    {
                        // Use native limb armor filtering without pretending a near miss
                        // was a projectile impact (no hit effects, impulse or gunshot damage).
                        var result = nearest.AddDamage(nearest.SimPosition + FarseerPhysics.ConvertUnits.ToSimUnits(nearest.WorldPosition - closest),
                            new[] { affliction }, playSound: false, attacker: shooter);
                        actor.CharacterHealth.ApplyDamage(nearest, result);
                    }
                    else actor.CharacterHealth.ApplyAffliction(null, affliction);
                }
            }
            finally { NearbyCharacters.Return(candidates); }
        }
        private sealed class SuppressionPoint : ISpatialEntity
        {
            public Vector2 Position { get; }
            public Submarine Submarine { get; }
            public Vector2 WorldPosition => Position + (Submarine?.Position ?? Vector2.Zero);
            public Vector2 SimPosition => FarseerPhysics.ConvertUnits.ToSimUnits(Position);
            internal SuppressionPoint(Vector2 point, Submarine sub) { Submarine = sub; Position = point - (sub?.Position ?? Vector2.Zero); }
        }
    }
}
