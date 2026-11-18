using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;
using HarmonyLib;
using System.Collections;
using System.Reflection;

namespace AIC.Components
{
    internal sealed class BarrierGenerator : ItemComponent, IServerSerializable
    {
        private Item shield;
        private bool spawning;
        private float cooldown, quiet, previous = 3000;
        private ushort shieldId;
        [Serialize(true, IsPropertySaveable.Yes)] public bool ShieldEnabled { get; set; } = true;
        [Serialize(0f, IsPropertySaveable.Yes)] public float OverloadRemaining { get => cooldown; set => cooldown = Math.Max(0, value); }
        public BarrierGenerator(Item item, ContentXElement element) : base(item, element)
        {
            IsActive = true;
            ConfigureBody();
        }
        public override void FlipX(bool relativeToSub)
        {
            base.FlipX(relativeToSub);
            ConfigureBody();
        }
        private void ConfigureBody()
        {
            if (Item.body == null) return;
            if (Item.BodyType != BodyType.Static) Item.BodyType = BodyType.Static;
            // Body-backed items render through PhysicsBody.Draw, which reads Dir.
            Item.body.Dir = Item.FlippedX ? -1 : 1;
            Item.body.CollisionCategories = Physics.CollisionItemBlocking;
            Item.body.CollidesWith = Physics.CollisionProjectile;
        }
        public override void UpdateBroken(float dt, Camera cam) => Update(dt, cam);
        public override void Update(float dt, Camera cam)
        {
            // Also immobilize generators already present in older saves.
            ConfigureBody();
            bool authority = GameMain.NetworkMember?.IsClient != true;
            if (shield == null || shield.Removed)
            {
                shield = Item.linkedTo.OfType<Item>().FirstOrDefault(i => !i.Removed && i.GetComponent<GeneratedBarrier>() != null);
                if (shield == null && shieldId != 0) shield = Entity.FindEntityByID(shieldId) as Item;
            }
            bool active = Item.Condition > 0 && Item.ParentInventory == null;
            if (shield != null && !shield.Removed)
            {
                shield.GetComponent<GeneratedBarrier>().Owner = Item;
                if (!active)
                {
                    shield.GetComponent<GeneratedBarrier>().SetEnabled(false);
                    if (authority) { Entity.Spawner?.AddItemToRemoveQueue(shield); Item.linkedTo.Remove(shield); shield = null; shieldId = 0; Sync(); }
                    return;
                }
            }
            if (!authority) return;
            if (!active || Entity.Spawner == null) return;
            if (shield == null || shield.Removed)
            {
                if (spawning) return;
                if (!ItemPrefab.Prefabs.TryGet("aic_generated_barrier".ToIdentifier(), out var prefab)) return;
                spawning = true;
                Entity.Spawner.AddItemToSpawnQueue(prefab, Item.WorldPosition, onSpawned: spawned =>
                {
                    spawning = false;
                    if (Item.Removed || Item.Condition <= 0 || Item.ParentInventory != null) { Entity.Spawner.AddItemToRemoveQueue(spawned); return; }
                    shield = spawned; shieldId = spawned.ID;
                    Item.linkedTo.Add(spawned);
                    spawned.GetComponent<GeneratedBarrier>().Owner = Item;
                    spawned.Condition = cooldown > 0 ? 0 : spawned.MaxCondition;
                    previous = spawned.Condition;
                    Sync();
                });
                return;
            }
            float current = shield.Condition;
            if (current < previous)
            {
                quiet = 1;
                if (current <= 0 && previous > 0) { cooldown = 10; quiet = 0; Sync(); }
            }
            float recovery = dt;
            if (cooldown > 0) { recovery = Math.Max(0, dt - cooldown); cooldown = Math.Max(0, cooldown - dt); }
            else if (quiet > 0) { recovery = Math.Max(0, dt - quiet); quiet = Math.Max(0, quiet - dt); }
            if (recovery > 0) shield.Condition = Math.Min(shield.MaxCondition, current + recovery * 100);
            previous = shield.Condition;
        }
        private void Sync()
        {
#if SERVER
            Item.CreateServerEvent(this);
#endif
        }
#if SERVER
        public void ServerEventWrite(IWriteMessage msg, Client client, NetEntityEvent.IData extraData = null) { msg.WriteUInt16(shieldId); }
#endif
#if CLIENT
        public void ClientEventRead(IReadMessage msg, float sendingTime) { shieldId = msg.ReadUInt16(); }
#endif
        protected override void RemoveComponentSpecific()
        {
            if (shield != null && !shield.Removed)
            {
                shield.GetComponent<GeneratedBarrier>()?.SetEnabled(false);
                if (GameMain.NetworkMember?.IsClient != true) Entity.Spawner?.AddItemToRemoveQueue(shield);
            }
            base.RemoveComponentSpecific();
        }
    }

    internal sealed class GeneratedBarrier : ItemComponent
    {
        internal Item Owner;
        internal static bool Passes(Fixture fixture, Vector2 direction)
        {
            var shield = (fixture?.Body?.UserData as Item)?.GetComponent<GeneratedBarrier>();
            if (shield == null) return false;
            var owner = shield.Owner;
            if (owner == null || owner.Removed || owner.Condition <= 0 || shield.Item.Condition <= 0
                || owner.GetComponent<BarrierGenerator>()?.ShieldEnabled != true) return true;
            float angle = owner.body?.Rotation ?? MathHelper.ToRadians(owner.Rotation);
            var outward = new Vector2((float)Math.Cos(angle), (float)Math.Sin(angle)) * (owner.FlippedX ? -1 : 1);
            return Vector2.Dot(direction, outward) > 0.00001f;
        }
        private readonly List<PhysicsBody> segments = new();
        private float orphanTime;
        public GeneratedBarrier(Item item, ContentXElement element) : base(item, element) { IsActive = true; }
        public override void FlipX(bool relativeToSub)
        {
            base.FlipX(relativeToSub);
            if (Item.body != null) Item.body.Dir = Item.FlippedX ? -1 : 1;
        }
        internal void SetEnabled(bool enabled)
        {
            foreach (var body in segments) body.Enabled = enabled;
            if (!enabled) Item.SpriteColor = Color.Transparent;
        }
        public override void UpdateBroken(float dt, Camera cam) => Update(dt, cam);
        public override void Update(float dt, Camera cam)
        {
            if (Owner == null || Owner.Removed)
            {
                SetEnabled(false);
                orphanTime += dt;
                if (orphanTime > 3 && GameMain.NetworkMember?.IsClient != true) Entity.Spawner?.AddItemToRemoveQueue(Item);
                return;
            }
            orphanTime = 0;
            float dir = Owner.FlippedX ? -1 : 1;
            float angle = Owner.body?.Rotation ?? MathHelper.ToRadians(Owner.Rotation);
            Vector2 Rotate(Vector2 v) => new Vector2(v.X * (float)Math.Cos(angle) - v.Y * (float)Math.Sin(angle), v.X * (float)Math.Sin(angle) + v.Y * (float)Math.Cos(angle));
            // Generator height 105; shield height 250.8, with their bases aligned.
            var origin = Owner.SimPosition + Rotate(ConvertUnits.ToSimUnits(new Vector2(dir * 100, 73)));
            Item.SetTransform(origin, angle, forceSubmarine: Owner.Submarine);
            if (Item.FlippedX != Owner.FlippedX) Item.FlipX(relativeToSub: false);
            if (Item.body != null)
            {
                Item.body.Dir = dir;
                Item.body.CollidesWith = Category.None;
                Item.body.CollisionCategories = Category.None;
            }
            bool enabled = Owner.Condition > 0 && Owner.ParentInventory == null && Item.Condition > 0
                && Owner.GetComponent<BarrierGenerator>()?.ShieldEnabled == true;
            if (segments.Count == 0)
                for (int i = 0; i < 8; i++)
                {
                    float y = -1 + i * 0.25f;
                    float dx = 0.78f * (y * y - (y + 0.25f) * (y + 0.25f));
                    float length = (float)Math.Sqrt(dx * dx + 0.3135f * 0.3135f) + 0.04f;
                    var body = new PhysicsBody(0.2f, length, 0, 1, BodyType.Kinematic,
                        Physics.CollisionWall, Physics.CollisionProjectile) { UserData = Item };
                    segments.Add(body);
                }
            for (int i = 0; i < segments.Count; i++)
            {
                float y0 = -1 + i * 0.25f, y1 = y0 + 0.25f;
                Vector2 Point(float y) => new Vector2(dir * (-0.432f + 0.78f * (1 - y * y)), y * 1.254f);
                Vector2 a = Point(y0), b = Point(y1), delta = b - a;
                var body = segments[i]; body.Submarine = Owner.Submarine;
                body.SetTransformIgnoreContacts(origin + Rotate((a + b) * 0.5f), angle + (float)Math.Atan2(delta.Y, delta.X) - MathHelper.PiOver2);
                body.Enabled = enabled;
            }
            Item.SpriteColor = enabled ? Color.Lerp(new Color(255, 35, 25), new Color(40, 160, 255), MathHelper.Clamp(Item.Condition / Math.Max(1, Item.MaxCondition), 0, 1)) : Color.Transparent;
        }
        protected override void RemoveComponentSpecific()
        {
            foreach (var body in segments) body.Remove();
            segments.Clear(); base.RemoveComponentSpecific();
        }
    }

    public sealed class BarrierProjectileBlocking : IAssemblyPlugin
    {
        private Harmony harmony;
        private static FieldInfo fixtureField;
        private static PropertyInfo fixtureProperty;
        private static bool Opaque(Fixture fixture) => fixture?.Body?.UserData is not Item item
            || item.GetComponent<GeneratedBarrier>() == null;
        private static void Visibility(ref Predicate<Fixture> blocksVisibilityPredicate)
        {
            // Transparent energy barriers stop projectiles, not sight. Preserve callers'
            // own visibility rules and keep tracing to real walls behind the shield.
            var original = blocksVisibilityPredicate;
            blocksVisibilityPredicate = original == null ? Opaque : f => Opaque(f) && original(f);
        }
        private static bool Collision(Projectile __instance, Fixture target, ref bool __result)
        {
            Vector2 direction = __instance.Item.body?.LinearVelocity ?? Vector2.Zero;
            if (__instance.Hitscan)
            {
                float angle = __instance.Item.body?.Rotation ?? __instance.LaunchRotationRadians;
                direction = new Vector2((float)Math.Cos(angle), (float)Math.Sin(angle));
            }
            if (!GeneratedBarrier.Passes(target, direction)) return true;
            __result = false;
            return false;
        }
        private static void Raycast(Vector2 rayStart, Vector2 rayEnd, object __result)
        {
            if (__result is not IList hits) return;
            for (int i = hits.Count - 1; i >= 0; i--)
            {
                var fixture = (fixtureField != null ? fixtureField.GetValue(hits[i]) : fixtureProperty?.GetValue(hits[i])) as Fixture;
                if (GeneratedBarrier.Passes(fixture, rayEnd - rayStart)) hits.RemoveAt(i);
            }
        }
        private static void Damaged(Item __instance)
        {
            if (__instance.Condition <= 0) __instance.GetComponent<GeneratedBarrier>()?.SetEnabled(false);
        }
        public void Initialize()
        {
            harmony = new Harmony("aic.barrier.projectiles");
            harmony.Patch(AccessTools.Method(typeof(Submarine), "CheckVisibility"), prefix: new HarmonyMethod(typeof(BarrierProjectileBlocking), nameof(Visibility)));
            var raycast = AccessTools.Method(typeof(Projectile), "DoRayCast");
            var hitType = raycast.ReturnType.GetGenericArguments()[0];
            fixtureField = AccessTools.Field(hitType, "Fixture");
            fixtureProperty = AccessTools.Property(hitType, "Fixture");
            harmony.Patch(raycast, postfix: new HarmonyMethod(typeof(BarrierProjectileBlocking), nameof(Raycast)));
            harmony.Patch(AccessTools.Method(typeof(Projectile), "OnProjectileCollision"), prefix: new HarmonyMethod(typeof(BarrierProjectileBlocking), nameof(Collision)));
            harmony.Patch(AccessTools.Method(typeof(Projectile), "HandleProjectileCollision"), prefix: new HarmonyMethod(typeof(BarrierProjectileBlocking), nameof(Collision)));
            harmony.Patch(AccessTools.Method(typeof(Item), "AddDamage"), postfix: new HarmonyMethod(typeof(BarrierProjectileBlocking), nameof(Damaged)));
        }
        public void Dispose() => harmony?.UnpatchSelf();
        public void PreInitPatching() { }
        public void OnLoadCompleted() { }
    }
}
