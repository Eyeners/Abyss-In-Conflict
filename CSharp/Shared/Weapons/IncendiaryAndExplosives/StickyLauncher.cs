using System;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using HarmonyLib;
using Microsoft.Xna.Framework;
#if CLIENT
using Barotrauma.Particles;
#endif

namespace AIC.Components
{
    public sealed class StickyLauncherMagazine : ItemComponent
    {
        private static readonly Identifier RoundId = "aic_sticky_launcher_round".ToIdentifier();
        private int pending;
        private bool hasLoaded;
        private int burstRemaining;
        private Character shooter;
        private static readonly Action<RangedWeapon, float> SetReloadTimer =
            AccessTools.MethodDelegate<Action<RangedWeapon, float>>(AccessTools.PropertySetter(typeof(RangedWeapon), "ReloadTimer"));

        public StickyLauncherMagazine(Item item, ContentXElement element) : base(item, element) => IsActive = true;

        internal bool Full => Item.OwnInventory?.AllItems.Count(round => round.Prefab.Identifier == RoundId) == 4;
        internal bool CanStart => shooter == null && Full;
        internal bool Reloading => shooter == null && Item.GetComponent<RangedWeapon>()?.ReloadTimer > 0f;
        internal bool Continuing { get; private set; }

        internal void BeginBurst(Character character, RangedWeapon weapon)
        {
            if (Continuing || character == null) return;
            shooter = character;
            burstRemaining = 3;
            SetReloadTimer(weapon, 1f / 15f);
        }

        public override void Update(float deltaTime, Camera cam)
        {
            var weapon = Item.GetComponent<RangedWeapon>();
            if (weapon == null || Item.Removed || weapon.ReloadTimer > 0f) return;
            if (shooter != null)
            {
                bool fired = false;
                if (!shooter.Removed && !shooter.IsDead && !shooter.IsIncapacitated
                    && Item.Condition > 0f && shooter.HasEquippedItem(Item, predicate: CharacterInventory.IsHandSlotType))
                {
                    Continuing = true;
                    try { fired = weapon.Use(deltaTime, shooter); }
                    finally { Continuing = false; }
                }
                if (fired && --burstRemaining > 0)
                    SetReloadTimer(weapon, 1f / 15f);
                else
                {
                    shooter = null;
                    SetReloadTimer(weapon, 2.4f);
                    if (GameMain.NetworkMember?.IsClient != true)
                        StickyFragmentCharge.PlayEffect(this, ActionType.OnSecondaryUse);
                }
                return;
            }
            if (pending > 0 || GameMain.NetworkMember?.IsClient == true
                || Item.OwnInventory is not { } inventory || Entity.Spawner == null) return;
            int missing = inventory.Capacity - inventory.AllItems.Count();
            if (missing <= 0) { hasLoaded = true; return; }
            var prefab = ItemPrefab.Find(null, RoundId);
            if (prefab == null) return;
            pending = missing;
            for (int i = 0; i < missing; i++)
            {
                Entity.Spawner.AddItemToSpawnQueue(prefab, inventory, onSpawned: round =>
                {
                    pending--;
                    if (Item.Removed || round.ParentInventory != inventory)
                        Entity.Spawner.AddItemToRemoveQueue(round);
                    if (pending == 0 && !Item.Removed && Full)
                    {
                        if (hasLoaded) StickyFragmentCharge.PlayEffect(this);
                        hasLoaded = true;
                    }
                });
            }
        }
    }

    public sealed class StickyFragmentCharge : ItemComponent, IServerSerializable
    {
        private const float FuseSeconds = 2f;
        private readonly float fragmentRange;
        private readonly float minimumRangeFactor;
        private readonly float tracerSpeedMultiplier;
        private readonly Identifier impactTriggerTag;
        private readonly Attack fragmentAttack;
        private bool launched, spent;
        private Body attachedBody;
        private Entity attachedEntity;
        private float age;
        private readonly Vector2[] fragmentEnds;
        private readonly Vector2?[] bounceEnds;
        private readonly float ricochetChance;
        private readonly int maxRicochets;
        private Vector2 burstOrigin;
        private Vector2? impactOrigin;

        public StickyFragmentCharge(Item item, ContentXElement element) : base(item, element)
        {
            fragmentEnds = new Vector2[Math.Clamp(element.GetAttributeInt("fragmentcount", 14), 1, byte.MaxValue)];
            ricochetChance = Math.Clamp(element.GetAttributeFloat("ricochetchance", 0f), 0f, 1f);
            maxRicochets = Math.Clamp(element.GetAttributeInt("maxricochets", 0), 0, fragmentEnds.Length);
            if (maxRicochets > 0 && ricochetChance > 0)
                bounceEnds = new Vector2?[fragmentEnds.Length];
            fragmentRange = element.GetAttributeFloat("fragmentrange", 175f);
            minimumRangeFactor = Math.Clamp(element.GetAttributeFloat("minimumrangefactor", 0.65f), 0f, 1f);
            tracerSpeedMultiplier = Math.Max(0.1f, element.GetAttributeFloat("tracerspeedmultiplier", 1f));
            impactTriggerTag = element.GetAttributeString("impacttriggertag", "").ToIdentifier();
            var attack = element.GetChildElement("FragmentAttack");
            if (attack != null) fragmentAttack = new Attack(attack, item.Prefab.Identifier.Value, item);
        }

        internal void Launch()
        {
            age = 0f;
            impactOrigin = null;
            launched = true;
            IsActive = true;
        }

        internal void CaptureImpactOrigin(Fixture target, Vector2 velocity)
        {
            if (impactTriggerTag == Identifier.Empty || impactOrigin.HasValue || !Item.HasTag(impactTriggerTag)) return;
            Vector2 origin = Item.SimPosition;
            target.Body.GetTransform(out var transform);
            if (!target.Shape.TestPoint(ref transform, ref origin)) return;

            var rotation = Item.body.Rotation;
            Vector2 direction = velocity.LengthSquared() > 0.0001f
                ? Vector2.Normalize(velocity) : new Vector2(MathF.Cos(rotation), MathF.Sin(rotation));
            // Recast toward the impact from the incoming side to recover the entry surface.
            if (Submarine.PickBody(origin - direction * ConvertUnits.ToSimUnits(100f), origin,
                customPredicate: fixture => fixture == target) != null)
                impactOrigin = Submarine.LastPickedPosition - direction * ConvertUnits.ToSimUnits(1f);
        }

        public override void Update(float deltaTime, Camera cam)
        {
            if (!launched || spent || Item.Removed || GameMain.NetworkMember?.IsClient == true
                || Item.ParentInventory != null || Entity.Spawner == null) return;
            var projectile = Item.GetComponent<Projectile>();
            attachedBody ??= projectile.StickTarget;
            if (attachedBody != null && attachedEntity == null)
                attachedEntity = attachedBody.UserData switch
                {
                    Limb limb => limb.character,
                    Holdable holdable => holdable.Item,
                    Entity entity => entity,
                    _ => null
                };
            age += deltaTime;
            if (impactTriggerTag != Identifier.Empty && !Item.HasTag(impactTriggerTag)) return;
            if (impactTriggerTag == Identifier.Empty && age < FuseSeconds && attachedEntity?.Removed != true
                && (attachedBody == null || projectile.StickTarget != null)) return;
            spent = true;
            if (fragmentAttack != null) Burst(projectile);
            PlayEffect(this);
            Entity.Spawner.AddItemToRemoveQueue(Item);
        }

        private void Burst(Projectile projectile)
        {
            Vector2 origin = impactOrigin ?? Item.SimPosition;
            var submarine = Item.Submarine;
            Vector2 offset = submarine?.Position ?? Vector2.Zero;
            burstOrigin = ConvertUnits.ToDisplayUnits(origin) + offset;
            float range = ConvertUnits.ToSimUnits(fragmentRange);
            float rotation = Rand.Range(0f, MathHelper.TwoPi);
            float sector = MathHelper.TwoPi / fragmentEnds.Length;
            int bounces = 0;
            for (int i = 0; i < fragmentEnds.Length; i++)
            {
                float angle = rotation + sector * (i + Rand.Range(-0.45f, 0.45f));
                var direction = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
                Vector2 end = origin + direction * (range * Rand.Range(minimumRangeFactor, 1f));
                var hit = Trace(origin, end);
                Vector2 point = hit == null ? end : Submarine.LastPickedPosition;
                fragmentEnds[i] = ConvertUnits.ToDisplayUnits(point) + offset;
                if (hit == null) continue;
                Body second = null;
                if (bounceEnds != null && bounces < maxRicochets && Submarine.LastPickedFraction > 0
                    && (hit.UserData is Structure || hit.UserData is Item obstacle && obstacle.GetComponent<Door>() != null)
                    && Rand.Range(0f, 1f) < ricochetChance)
                {
                    Vector2 normal = Submarine.LastPickedNormal;
                    const float clearance = 0.005f;
                    float remaining = Vector2.Distance(point, end);
                    if (remaining > clearance && Vector2.Dot(direction, normal) < 0)
                    {
                        Vector2 reflected = Vector2.Reflect(direction, normal);
                        Vector2 tangent = new Vector2(-normal.Y, normal.X);
                        float side = Vector2.Dot(reflected, tangent) < 0 ? -1f : 1f;
                        float angleOut = Math.Min(MathHelper.ToRadians(89.9f),
                            MathF.Acos(Math.Clamp(Vector2.Dot(reflected, normal), 0f, 1f)) + MathHelper.ToRadians(5f));
                        Vector2 outgoing = normal * MathF.Cos(angleOut) + tangent * (side * MathF.Sin(angleOut));
                        Vector2 tail = point + outgoing * remaining;
                        second = Trace(point + outgoing * clearance, tail);
                        bounceEnds[i] = ConvertUnits.ToDisplayUnits(second == null ? tail : Submarine.LastPickedPosition) + offset;
                        bounces++;
                    }
                }
                Damage(hit, fragmentEnds[i]);
                if (second != null) Damage(second, bounceEnds[i].Value);
            }

            Body Trace(Vector2 start, Vector2 end) => Submarine.PickBody(start, end,
                    collisionCategory: Physics.CollisionWall | Physics.CollisionRepairableWall
                        | Physics.CollisionLevel | Physics.CollisionCharacter | Physics.CollisionItem
                        | Physics.CollisionItemBlocking,
                    customPredicate: fixture => IsFragmentTarget(fixture, submarine), allowInsideFixture: true);
            void Damage(Body hit, Vector2 hitWorld)
            {
                if (hit.UserData is Limb limb)
                    fragmentAttack.DoDamageToLimb(projectile.Attacker, limb, hitWorld, 1f, playSound: false);
                else if ((hit.UserData is Holdable holdable ? holdable.Item : hit.UserData as IDamageable) is { } target)
                    fragmentAttack.DoDamage(projectile.Attacker, target, hitWorld, 1f, playSound: false);
            }
#if SERVER
            Item.CreateServerEvent(this);
#endif
#if CLIENT
            DrawTracers();
#endif
        }

#if SERVER
        public void ServerEventWrite(IWriteMessage msg, Client client, NetEntityEvent.IData extraData = null)
        {
            msg.WriteSingle(burstOrigin.X);
            msg.WriteSingle(burstOrigin.Y);
            foreach (var end in fragmentEnds)
            {
                msg.WriteSingle(end.X);
                msg.WriteSingle(end.Y);
            }
            if (bounceEnds == null) return;
            for (int i = 0; i < bounceEnds.Length; i++)
            {
                if (bounceEnds[i] is not Vector2 end) continue;
                msg.WriteByte((byte)i);
                msg.WriteSingle(end.X);
                msg.WriteSingle(end.Y);
            }
            msg.WriteByte(byte.MaxValue);
        }
#endif
#if CLIENT
        public void ClientEventRead(IReadMessage msg, float sendingTime)
        {
            burstOrigin = new Vector2(msg.ReadSingle(), msg.ReadSingle());
            for (int i = 0; i < fragmentEnds.Length; i++)
                fragmentEnds[i] = new Vector2(msg.ReadSingle(), msg.ReadSingle());
            if (bounceEnds != null)
            {
                Array.Clear(bounceEnds, 0, bounceEnds.Length);
                for (int i = msg.ReadByte(); i != byte.MaxValue; i = msg.ReadByte())
                    bounceEnds[i] = new Vector2(msg.ReadSingle(), msg.ReadSingle());
            }
            DrawTracers();
        }

        private void DrawTracers()
        {
            var prefab = ParticleManager.FindPrefab("aic_sticky_fragment_tracer");
            if (prefab == null) return;
            for (int i = 0; i < fragmentEnds.Length; i++)
            {
                DrawSegment(burstOrigin, fragmentEnds[i]);
                if (bounceEnds?[i] is Vector2 end) DrawSegment(fragmentEnds[i], end);
            }
            void DrawSegment(Vector2 start, Vector2 end)
            {
                Vector2 delta = end - start;
                float length = delta.Length();
                if (length < 1f) return;
                Vector2 direction = delta / length;
                float streakLength = MathF.Min(Rand.Range(15f, 23f), length * 0.5f);
                float speed = Rand.Range(1300f, 1750f) * tracerSpeedMultiplier;
                Vector2 center = start + direction * (streakLength * 0.5f);
                var particle = GameMain.ParticleManager?.CreateParticle(prefab, center, direction * speed,
                    -MathF.Atan2(delta.Y, delta.X), Hull.FindHull(center));
                if (particle == null) return;
                particle.Size = new Vector2(streakLength, Rand.Range(1.4f, 1.8f));
                // End the streak when its front edge reaches the authoritative hit point.
                particle.SetLifeTime((length - streakLength) / speed);
            }
        }
#endif

        private bool IsFragmentTarget(Fixture fixture, Submarine submarine)
        {
            if (fixture.IsSensor || fixture.Body == Item.body?.FarseerBody) return false;
            return fixture.Body.UserData switch
            {
                Limb limb => !limb.character.Removed && limb.character.Submarine == submarine,
                Holdable holdable => holdable.CanPush && holdable.Item.Submarine == submarine
                    && holdable.Item.Prefab.DamagedByProjectiles,
                Item item => !item.Removed && item.Submarine == submarine && item.ParentInventory == null
                    && (item.GetComponent<Door>() != null || item.Prefab.DamagedByProjectiles),
                Structure structure => structure.Submarine == submarine,
                _ => submarine == null && (fixture.CollisionCategories & Physics.CollisionLevel) != 0
            };
        }

        internal static void PlayEffect(ItemComponent component, ActionType action = ActionType.OnUse)
        {
            component.ApplyStatusEffects(action, 1f);
#if SERVER
            GameMain.NetworkMember?.CreateEntityEvent(component.Item,
                new Item.ApplyStatusEffectEventData(action, component, worldPosition: component.Item.WorldPosition));
#endif
        }
    }

    public sealed class StickyLauncherPlugin : IAssemblyPlugin
    {
        private Harmony harmony;
        private sealed record ShieldAttachment(Character Holder, float Side);
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Projectile, ShieldAttachment>
            ShieldAttachments = new();
        private static readonly AccessTools.FieldRef<Projectile, FarseerPhysics.Dynamics.Joints.Joint> StickJoint =
            AccessTools.FieldRefAccess<Projectile, FarseerPhysics.Dynamics.Joints.Joint>("stickJoint");

        private static bool CanFire(RangedWeapon __instance) =>
            __instance.Item.GetComponent<StickyLauncherMagazine>() is not { } magazine
            || magazine.Continuing || magazine.CanStart;

        private static void AfterFire(RangedWeapon __instance, Character character, bool __result)
        {
            if (__result) __instance.Item.GetComponent<StickyLauncherMagazine>()?.BeginBurst(character, __instance);
        }

        private static void ReloadPose(Item item, ref bool aim, ref float holdAngle)
        {
            if (item.GetComponent<StickyLauncherMagazine>()?.Reloading != true) return;
            aim = false;
            holdAngle = MathHelper.ToRadians(-32f);
        }

        private static readonly Action<Projectile, Body, Vector2> StickToTarget =
            AccessTools.MethodDelegate<Action<Projectile, Body, Vector2>>(AccessTools.Method(typeof(Projectile), "StickToTarget"));

        private static void AttachToHeldShield(Projectile __instance, Fixture target, bool __runOriginal, bool __result)
        {
            if (!__runOriginal || __instance.Hitscan || __instance.RemoveOnHit
                || (!__instance.StickToItems && !__instance.DoesStick)
                || target.Body.UserData is not Holdable { CanPush: true } holdable
                || holdable.Item is not { Removed: false } shield
                || !shield.Prefab.DamagedByProjectiles
                || shield.ParentInventory?.Owner is not Character holder
                || !holder.HasEquippedItem(shield, predicate: CharacterInventory.IsHandSlotType)
                || __instance.Item.body?.Enabled != true) return;
            if (!__instance.IsStuckToTarget && __result)
            {
                float rotation = __instance.Item.body.Rotation;
                StickToTarget(__instance, target.Body, new Vector2(MathF.Cos(rotation), MathF.Sin(rotation)));
            }
            if (__instance.StickTarget == target.Body && !ShieldAttachments.TryGetValue(__instance, out _))
            {
                float offset = __instance.Item.SimPosition.X - target.Body.Position.X;
                ShieldAttachments.Add(__instance, new ShieldAttachment(holder,
                    MathF.Abs(offset) < 0.001f ? 1f : MathF.Sign(offset) * holder.AnimController.Dir));
            }
        }

        private static void KeepShieldSide(Projectile __instance)
        {
            if (!ShieldAttachments.TryGetValue(__instance, out var attachment)) return;
            if (__instance.StickTarget?.UserData is not Holdable holdable
                || holdable.Item.ParentInventory?.Owner != attachment.Holder)
            {
                ShieldAttachments.Remove(__instance);
                return;
            }
            var joint = StickJoint(__instance);
            if (joint == null) return;
            Vector2 anchor = joint.WorldAnchorA;
            float offset = anchor.X - joint.BodyA.Position.X;
            if (offset * attachment.Holder.AnimController.Dir * attachment.Side >= 0f) return;
            anchor.X -= 2f * offset;
            joint.WorldAnchorA = anchor;
            __instance.Item.SetTransform(__instance.Item.SimPosition + new Vector2(-2f * offset, 0f),
                __instance.Item.body.Rotation);
        }

        private static void CheckShieldTarget(Projectile __instance, ref bool __result)
        {
            if (__instance.StickTarget?.UserData is Holdable holdable)
                __result |= holdable.Item.Removed || !__instance.StickTarget.Enabled;
        }

        private static void StartFuse(Projectile __instance)
        {
            if (__instance.Item.ParentInventory == null && __instance.Item.body?.Enabled == true
                && GameMain.NetworkMember?.IsClient != true
                && __instance.Item.GetComponent<StickyFragmentCharge>() is { } charge)
            {
                charge.Launch();
                if (__instance.Launcher?.GetComponent<StickyLauncherMagazine>() is { } magazine)
                    StickyFragmentCharge.PlayEffect(magazine, ActionType.OnSuccess);
            }
        }

        private static void CaptureFragmentImpact(Projectile __instance, Fixture target, Vector2 velocity, bool __runOriginal)
        {
            if (__runOriginal && GameMain.NetworkMember?.IsClient != true)
                __instance.Item.GetComponent<StickyFragmentCharge>()?.CaptureImpactOrigin(target, velocity);
        }

        public void Initialize()
        {
            harmony = new Harmony("aic.sticky.launcher");
            harmony.Patch(AccessTools.Method(typeof(RangedWeapon), nameof(RangedWeapon.Use)),
                prefix: new HarmonyMethod(typeof(StickyLauncherPlugin), nameof(CanFire)),
                postfix: new HarmonyMethod(typeof(StickyLauncherPlugin), nameof(AfterFire)));
            harmony.Patch(AccessTools.Method(typeof(Projectile), nameof(Projectile.Shoot)),
                postfix: new HarmonyMethod(typeof(StickyLauncherPlugin), nameof(StartFuse)));
            harmony.Patch(AccessTools.Method(typeof(AnimController), "DoHoldItem"),
                prefix: new HarmonyMethod(typeof(StickyLauncherPlugin), nameof(ReloadPose)));
            harmony.Patch(AccessTools.Method(typeof(Projectile), "HandleProjectileCollision"),
                postfix: new HarmonyMethod(typeof(StickyLauncherPlugin), nameof(AttachToHeldShield)));
            harmony.Patch(AccessTools.Method(typeof(Projectile), "HandleProjectileCollision"),
                postfix: new HarmonyMethod(typeof(StickyLauncherPlugin), nameof(CaptureFragmentImpact)));
            harmony.Patch(AccessTools.Method(typeof(Projectile), "StickTargetRemoved"),
                postfix: new HarmonyMethod(typeof(StickyLauncherPlugin), nameof(CheckShieldTarget)));
            harmony.Patch(AccessTools.Method(typeof(Projectile), nameof(Projectile.Update)),
                postfix: new HarmonyMethod(typeof(StickyLauncherPlugin), nameof(KeepShieldSide)));
        }
        public void PreInitPatching() { }
        public void OnLoadCompleted() { }
        public void Dispose() => harmony?.UnpatchSelf();
    }
}
