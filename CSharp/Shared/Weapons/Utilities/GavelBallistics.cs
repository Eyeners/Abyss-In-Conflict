using System;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    public sealed class BallisticAmmunition : ItemComponent
    {
        [Serialize(false, IsPropertySaveable.No)]
        public bool DelayWallImpact { get; set; }

        public BallisticAmmunition(Item item, ContentXElement element) : base(item, element) { }
    }

    public sealed class GavelBallistics : ItemComponent
    {
        private const double PhysicsStep = 1.0 / 60.0;
        [Serialize(false, IsPropertySaveable.Yes)]
        public bool GavelIndirect { get; set; }

        [Serialize(-1, IsPropertySaveable.Yes)]
        public int GavelMode
        {
            get => gavelMode is >= 0 and <= 2 ? gavelMode : GavelIndirect ? 2 : 0;
            set => gavelMode = value;
        }
        private int gavelMode = -1;

        // Saves from the two-mode version used a boolean for the 45% setting.

        [Serialize(false, IsPropertySaveable.Yes)]
        public bool GavelAutoSolve { get; set; }

        public GavelBallistics(Item item, ContentXElement element) : base(item, element) { }

        internal static float ImpulseMultiplier(Item weapon) =>
            weapon.GetComponent<GavelBallistics>()?.GavelMode switch
            {
                1 => 0.60f,
                2 => 0.45f,
                _ => 1f
            };

        private static void TravelFactors(float time, float damping, out float velocityFactor, out float gravityFactor)
        {
            double steps = time / PhysicsStep;
            double decay = Math.Clamp(1.0 - PhysicsStep * damping, 0.0, 1.0);
            if (1.0 - decay < 0.000001)
            {
                velocityFactor = time;
                gravityFactor = (float)(0.5 * time * (time + PhysicsStep));
                return;
            }
            double sum = decay * (1.0 - Math.Pow(decay, steps)) / (1.0 - decay);
            velocityFactor = (float)(PhysicsStep * sum);
            gravityFactor = (float)(PhysicsStep * PhysicsStep * decay * (steps - sum) / (1.0 - decay));
        }

        internal static Vector2 Travel(Vector2 velocity, Vector2 gravity, float damping, float time)
        {
            TravelFactors(time, damping, out float velocityFactor, out float gravityFactor);
            return velocity * velocityFactor + gravity * gravityFactor;
        }

        internal static float Speed(RangedWeapon weapon, Projectile projectile) =>
            MathHelper.Clamp((projectile.LaunchImpulse + weapon.LaunchImpulse) * ImpulseMultiplier(weapon.Item),
                0f, NetConfig.MaxPhysicsBodyVelocity * 0.95f);

        internal static bool SupportsSolution(Item weapon, Projectile projectile) =>
            !weapon.InWater && !projectile.Hitscan && projectile.Item.body != null;

        internal sealed class ObstacleTrace
        {
            private readonly Submarine sub;
            private readonly Item weapon;
            private readonly Projectile projectile;
            private readonly System.Collections.Generic.HashSet<FarseerPhysics.Dynamics.Body> passed;
            private int remaining;

            internal ObstacleTrace(Item weapon, Projectile projectile)
            {
                this.weapon = weapon;
                this.projectile = projectile;
                sub = weapon.Submarine;
                remaining = projectile.RemoveOnHit ? 0 : Math.Max(0, projectile.MaxTargetsToHit - 1);
                if (projectile.MaxStructuresToHit > 0)
                    remaining = Math.Min(remaining, projectile.MaxStructuresToHit - 1);
                if (remaining > 0) passed = new();
            }

            internal bool Blocked(Vector2 start, Vector2 end, bool allowPenetration = true)
            {
                if (Vector2.DistanceSquared(start, end) < 0.000001f) return false;
                while (true)
                {
                    var body = Submarine.CheckVisibility(start, end, ignoreLevel: sub != null, ignoreSubs: true,
                        blocksVisibilityPredicate: candidate => (passed == null || !passed.Contains(candidate.Body))
                            && candidate.Body.UserData is not Holdable
                            && (candidate.Body.UserData is not Item obstacle
                                || (obstacle.GetComponent<GeneratedBarrier>() == null
                                    && obstacle.GetComponent<TacticalCover>() == null))
                            && (candidate.Body.UserData is Entity entity ? entity.Submarine == sub : sub == null));
                    var limit = body == null ? end : Submarine.LastPickedPosition;
                    if (Submarine.PickBody(start, limit,
                        collisionCategory: Physics.CollisionWall | Physics.CollisionItemBlocking | Physics.CollisionItem,
                        customPredicate: candidate => BlocksProjectile(candidate, start, end - start)) != null)
                    {
                        ObstructionPoint = Submarine.LastPickedPosition;
                        return true;
                    }
                    if (body == null) return false;
                    ObstructionPoint = limit;
                    if (!allowPenetration || remaining == 0
                        || !(body.UserData is Structure
                            || body.UserData is Item item && item.GetComponent<Door>() != null)) return true;
                    passed.Add(body);
                    remaining--;
                }
            }

            internal Vector2 ObstructionPoint { get; private set; }

            private bool BlocksProjectile(Fixture candidate, Vector2 start, Vector2 direction)
            {
                if ((candidate.CollidesWith & Physics.CollisionProjectile) == 0
                    || projectile.IgnoredBodies?.Contains(candidate.Body) == true) return false;
                if (candidate.Body.UserData is Holdable { CanPush: true } holdable)
                    return holdable.Item.Submarine == sub && !holdable.Item.Removed
                        && holdable.Item != weapon
                        && (weapon.GetRootInventoryOwner() is not Character shooter
                            || holdable.Item.GetRootInventoryOwner() != shooter);
                if (candidate.Body.UserData is not Item item || item.Submarine != sub || item.Removed) return false;
                if (item.GetComponent<GeneratedBarrier>() != null) return !GeneratedBarrier.Passes(candidate, direction);
                if (item.GetComponent<TacticalCover>() is not { Available: true } cover) return false;
                return !cover.Contains(ConvertUnits.ToDisplayUnits(start) + (sub?.Position ?? Vector2.Zero));
            }
        }

        internal static bool TrySolve(RangedWeapon weapon, Projectile projectile, Vector2 origin,
            Vector2 target, out Vector2 velocity, out float flightTime, bool allowObstruction = false)
        {
            velocity = default;
            flightTime = 0f;
            if (!SupportsSolution(weapon.Item, projectile)) return false;
            float speed = Speed(weapon, projectile);
            Vector2 gravity = GameMain.World.Gravity * projectile.Item.body.FarseerBody.GravityScale;
            Vector2 displacement = target - origin;
            if (speed < 0.01f || displacement.LengthSquared() < 0.0001f) return false;
            float damping = projectile.Item.body.FarseerBody.LinearDamping;
            float speedSquared = speed * speed;
            const float maximumTime = 6f;
            float left = 0.0001f, right = maximumTime;
            // Find the minimum required launch speed between the low and high roots.
            for (int i = 0; i < 28; i++)
            {
                float first = MathHelper.Lerp(left, right, 1f / 3f);
                float second = MathHelper.Lerp(left, right, 2f / 3f);
                if (RequiredVelocity(first).LengthSquared() < RequiredVelocity(second).LengthSquared())
                    right = second;
                else left = first;
            }
            float minimum = (left + right) * 0.5f;
            if (RequiredVelocity(minimum).LengthSquared() > speedSquared) return false;
            float low = FindRoot(0.0001f, minimum, true);
            Vector2 lowVelocity = RequiredVelocity(low);
            if (ClearPath(low, lowVelocity))
            {
                velocity = lowVelocity;
                flightTime = low;
                return true;
            }
            if (RequiredVelocity(maximumTime).LengthSquared() >= speedSquared)
            {
                float high = FindRoot(minimum, maximumTime, false);
                Vector2 highVelocity = RequiredVelocity(high);
                if (ClearPath(high, highVelocity))
                {
                    velocity = highVelocity;
                    flightTime = high;
                    return true;
                }
            }
            if (!allowObstruction) return false;
            velocity = lowVelocity;
            flightTime = low;
            return true;

            Vector2 RequiredVelocity(float time)
            {
                TravelFactors(time, damping, out float velocityFactor, out float gravityFactor);
                return (displacement - gravity * gravityFactor) / velocityFactor;
            }

            float FindRoot(float start, float end, bool lowArc)
            {
                for (int i = 0; i < 22; i++)
                {
                    float middle = (start + end) * 0.5f;
                    bool above = RequiredVelocity(middle).LengthSquared() > speedSquared;
                    if (above == lowArc) start = middle;
                    else end = middle;
                }
                return (start + end) * 0.5f;
            }

            bool ClearPath(float time, Vector2 launch)
            {
                var trace = new ObstacleTrace(weapon.Item, projectile);
                if (trace.Blocked(weapon.Item.SimPosition, origin, false)) return false;
                Vector2 previous = origin;
                int steps = Math.Max(1, (int)MathF.Ceiling(time / 0.05f));
                for (int step = 1; step <= steps; step++)
                {
                    float t = time * step / steps;
                    Vector2 next = origin + Travel(launch, gravity, damping, t);
                    if (trace.Blocked(previous, next)) return false;
                    previous = next;
                }
                return true;
            }
        }
    }

    public sealed class GavelBallisticsPlugin : IAssemblyPlugin
    {
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Projectile, ImpactCount> Impacts = new();
        private sealed class ImpactCount { public int Count; }
        [ThreadStatic] private static Projectile passingImpact;
        private Harmony harmony;

        private static Vector2 AimTarget(Character user, Item item)
        {
            Vector2 target = user.CursorWorldPosition;
#if CLIENT
            if (user == Character.Controlled && Screen.Selected?.Cam is Camera camera)
                target = camera.ScreenToWorld(PlayerInput.MousePosition);
#endif
            return ConvertUnits.ToSimUnits(target - (item.Submarine?.Position ?? Vector2.Zero));
        }

        private static void AimHold(AnimController __instance, Item item, bool aim, ref Vector2? targetPos)
        {
            var user = __instance.Character;
            if (!aim || user.IsAIControlled || user.InWater || item.body == null
                || item.GetComponent<GavelBallistics>()?.GavelAutoSolve != true) return;
            var weapon = item.GetComponent<RangedWeapon>();
            var projectile = weapon?.FindProjectile(false);
            if (projectile == null) return;
            Vector2 origin = item.body.SimPosition + weapon.TransformedBarrelPos;
            if (GavelBallistics.TrySolve(weapon, projectile, origin, AimTarget(user, item), out var velocity, out _, true))
                targetPos = item.body.SimPosition + Vector2.Normalize(velocity) * 300f;
        }

        private static void PrepareShot(Projectile __instance, Character user, Vector2 spawnPos,
            ref float rotation, ref float launchImpulseModifier)
        {
            if (__instance.Item.GetComponent<BallisticAmmunition>()?.DelayWallImpact == true)
                Impacts.Remove(__instance);
            var item = __instance.Launcher;
            if (item?.GetComponent<GavelBallistics>() is not { } controls || item.body == null) return;
            if (controls.GavelMode != 0)
                launchImpulseModifier = (__instance.LaunchImpulse + launchImpulseModifier)
                    * GavelBallistics.ImpulseMultiplier(item) - __instance.LaunchImpulse;
            if (!controls.GavelAutoSolve || user == null || user.IsAIControlled || user.InWater) return;
            var weapon = item.GetComponent<RangedWeapon>();
            if (weapon == null || !GavelBallistics.TrySolve(weapon, __instance, spawnPos,
                AimTarget(user, item), out var velocity, out _, true))
                return;
            float barrel = item.body.Rotation - (item.body.Dir == 1 ? 0f : MathHelper.Pi);
            rotation += MathF.Atan2(velocity.Y, velocity.X) - barrel;
        }

        private static void BeginImpact(Projectile __instance, FarseerPhysics.Dynamics.Fixture target, out Projectile __state)
        {
            __state = passingImpact;
            passingImpact = null;
            if (__instance.Item.GetComponent<BallisticAmmunition>()?.DelayWallImpact != true) return;
            var hit = Impacts.GetOrCreateValue(__instance);
            if (++hit.Count < __instance.MaxTargetsToHit
                && (target.Body.UserData is Structure
                    || target.Body.UserData is Item item && item.GetComponent<Door>() != null))
                passingImpact = __instance;
        }

        private static void EndImpact(Projectile __state) => passingImpact = __state;

        private static bool ImpactEffect(ItemComponent __instance, ActionType type) =>
            type != ActionType.OnImpact || __instance != passingImpact;

#if SERVER
        private static bool BroadcastImpact(NetEntityEvent.IData extraData) =>
            passingImpact == null || extraData is not Item.ApplyStatusEffectEventData effect
            || effect.ActionType != ActionType.OnImpact || effect.TargetItemComponent != passingImpact;
#endif

        public void Initialize()
        {
            harmony = new Harmony("aic.gavel.ballistics");
            harmony.Patch(AccessTools.Method(typeof(AnimController), "DoHoldItem"),
                prefix: new HarmonyMethod(typeof(GavelBallisticsPlugin), nameof(AimHold)) { priority = Priority.Last });
            harmony.Patch(AccessTools.Method(typeof(Projectile), nameof(Projectile.Shoot)),
                prefix: new HarmonyMethod(typeof(GavelBallisticsPlugin), nameof(PrepareShot)));
            harmony.Patch(AccessTools.Method(typeof(Projectile), "HandleProjectileCollision"),
                prefix: new HarmonyMethod(typeof(GavelBallisticsPlugin), nameof(BeginImpact)),
                finalizer: new HarmonyMethod(typeof(GavelBallisticsPlugin), nameof(EndImpact)));
            harmony.Patch(AccessTools.Method(typeof(ItemComponent), "ApplyStatusEffects"),
                prefix: new HarmonyMethod(typeof(GavelBallisticsPlugin), nameof(ImpactEffect)));
#if SERVER
            harmony.Patch(AccessTools.DeclaredMethod(typeof(GameServer), "CreateEntityEvent"),
                prefix: new HarmonyMethod(typeof(GavelBallisticsPlugin), nameof(BroadcastImpact)));
#endif
        }
        public void PreInitPatching() { }
        public void OnLoadCompleted() { }
        public void Dispose() => harmony?.UnpatchSelf();
    }
}
