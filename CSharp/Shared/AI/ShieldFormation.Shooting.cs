using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    internal static partial class ShieldFormation
    {
        internal sealed class ShotContext
        {
            internal RangedWeapon Weapon;
            internal Character Shooter;
            internal Vector2 Muzzle;
        }
        [ThreadStatic] private static ShotContext shotContext;
        // Same mask as Projectile.Shoot's shoulder-to-muzzle test, plus characters for safety.
        private const Category LaunchMask = Category.Cat1 | Category.Cat2 | Category.Cat6 | Category.Cat8;
        private static readonly Func<RangedWeapon, Character, float> Spread = AccessTools.MethodDelegate<Func<RangedWeapon, Character, float>>(
            AccessTools.Method(typeof(RangedWeapon), "GetSpread"));
        private static Character BodyCharacter(Body body) => body.UserData is Limb limb ? limb.character : body.UserData as Character;
        internal static bool ClearLaunchSegment(Vector2 shoulder, Vector2 muzzle, IEnumerable<Body> ignored,
            Predicate<Fixture> passBehindMuzzle)
        {
            // Query the endpoint too: a barrel still inside a person/structure must never be approved.
            // PickBody ignores segments shorter than .01 sim units, even with allowInsideFixture.
            if (Submarine.PickBody(muzzle, muzzle + new Vector2(0.02f, 0), ignored, LaunchMask,
                allowInsideFixture: true) != null) return false;
            return Submarine.PickBody(shoulder, muzzle, ignored, LaunchMask,
                customPredicate: f => !passBehindMuzzle(f), allowInsideFixture: true) == null;
        }
        private static ReflectionShield NearbyShield(Character actor, RangedWeapon weapon)
        {
            ReflectionShield best = null; float distance = 700 * 700;
            foreach (var shield in ReflectionShield.Shields)
            {
                var holder = shield.Holder;
                if (holder == null || holder.Submarine != actor.Submarine || holder.CurrentHull != actor.CurrentHull
                    || holder != actor && !Friendly(actor, holder)) continue;
                float d = Vector2.DistanceSquared(actor.Position, holder.Position);
                if (d < distance) { best = shield; distance = d; }
            }
            return best;
        }
        private static bool Fire(RangedWeapon __instance, Character character, out ShotContext __state)
        {
            __state = shotContext; shotContext = null;
            if (character == null) return true;
            if (!CrewAIEnabled(character)) return true;
            // This is an NPC formation firing policy, not a restriction on player controls.
            // Native Shoot already ignores the shooter's own held equipment.
            if (!character.IsAIControlled) return true;
            // Keep this gate outside formation membership: disbanding or losing a shield
            // must not disable muzzle-to-ally checks for the same NPC.
            if (__instance.Item.body != null)
            {
                var weapon = __instance.Item;
                var start = weapon.body.SimPosition + __instance.TransformedBarrelPos;
                float heading = weapon.body.Rotation + (weapon.body.Dir < 0 ? MathHelper.Pi : 0);
                float cone = Spread(__instance, character);
                var ignoredActor = character.AnimController.GetAllPhysicsBodies();
                for (int i = 0; i < (cone == 0 ? 1 : 3); i++)
                {
                    float a = heading + (i == 0 ? 0 : i == 1 ? -cone : cone);
                    var enemy = Target(character);
                    float length = enemy != null && enemy.Submarine == character.Submarine
                        ? Math.Min(20, Vector2.Distance(start, enemy.SimPosition)) : 20;
                    var end = start + new Vector2((float)Math.Cos(a), (float)Math.Sin(a)) * length;
                    foreach (var hit in Submarine.PickBodies(start, end, ignoredActor,
                        Physics.CollisionCharacter, allowInsideFixture: true))
                        if (BodyCharacter(hit) is Character ally && ally != character && Friendly(character, ally)) return false;
                }
            }
            if (MedicControls(character)) return false;
            var shield = NearbyShield(character, __instance);
            var gun = __instance.Item;
            if (shield != null && gun.body != null && gun.Submarine == character.Submarine
                && shield.Item.Submarine == gun.Submarine)
            {
                Vector2 muzzle = gun.body.SimPosition + __instance.TransformedBarrelPos;
                var ignored = character.AnimController.GetAllPhysicsBodies().ToList();
                foreach (var held in character.HeldItems)
                {
                    if (held.body != null) ignored.Add(held.body.FarseerBody);
                    if (held.GetComponent<Holdable>()?.Pusher is PhysicsBody pusher) ignored.Add(pusher.FarseerBody);
                }
                // Enemy overlap is a valid hit. This affects only the preflight query,
                // never the projectile's own collision/ignored-body list.
                foreach (var enemy in Character.CharacterList)
                    if (enemy != character && enemy.Submarine == character.Submarine && !Friendly(character, enemy))
                        ignored.AddRange(enemy.AnimController.GetAllPhysicsBodies());
                var holdable = shield.Item.GetComponent<Holdable>();
                bool BehindMuzzle(Fixture f)
                {
                    var actor = BodyCharacter(f.Body);
                    return actor != null && Friendly(character, actor)
                        || f.Body == shield.Item.body?.FarseerBody
                        || f.Body == holdable?.Body?.FarseerBody || f.Body == holdable?.Pusher?.FarseerBody;
                }
                // Endpoint remains strict: friends, shield and walls at the muzzle reject.
                // Only the already traversed shoulder segment exempts the friendly formation.
                if (!ClearLaunchSegment(character.AnimController.AimSourceSimPos, muzzle, ignored, BehindMuzzle)) return false;
                shotContext = new ShotContext { Weapon = __instance, Shooter = character, Muzzle = muzzle };
            }
            return true; // Native Aim/Attack/Shoot retain a single consistent firing path.
        }
        private static void EndFire(ShotContext __state) => shotContext = __state;
        private static void LaunchAtMuzzle(Projectile __instance, Character user, ref Vector2 weaponPos, Vector2 spawnPos)
        {
            var context = shotContext;
            if (context == null || context.Shooter != user || __instance.Launcher != context.Weapon.Item
                || Vector2.DistanceSquared(spawnPos, context.Muzzle) > 0.000001f) return;
            // The barrel already exists here, and the path was checked above. Prevent vanilla's
            // friendly shoulder obstruction from moving the spawn backwards through the bearer.
            weaponPos = spawnPos;
        }
    }
}
