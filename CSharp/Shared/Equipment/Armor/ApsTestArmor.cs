using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
#if CLIENT
using Microsoft.Xna.Framework.Graphics;
#endif
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    public sealed class ApsTestArmor : ItemComponent, IServerSerializable
    {
        private sealed class Classification { internal bool Explosive; }
        private static ConditionalWeakTable<ItemPrefab, Classification> classifications = new();
        internal static readonly HashSet<ApsTestArmor> Live = new();
        private PhysicsBody shell;
        private Character wearer;
        private Vector2 lastImpact;
        private double lineUntil;
        [Serialize(200f, IsPropertySaveable.No)] public float Range { get; set; }
        public ApsTestArmor(Item item, ContentXElement element) : base(item, element)
        { IsActive = true; }
        internal static bool Explosive(Item item) => item?.Prefab != null && classifications.GetValue(item.Prefab,
            p => new Classification { Explosive = p.ConfigElement.Descendants().Any(e =>
                e.Name.ToString().Equals("Explosion", StringComparison.OrdinalIgnoreCase)) }).Explosive;
        internal static bool IsShell(Fixture fixture) => fixture?.Body.UserData is ApsTestArmor;
        internal static bool Approaching(Vector2 relativePosition, Vector2 relativeVelocity)
            => Vector2.Dot(relativePosition, relativeVelocity) < -0.001f;
        private Character Equipped()
        {
            var actor = Item.ParentInventory?.Owner as Character;
            return Item.Condition > 0 && actor != null && !actor.Removed && !actor.IsDead
                && actor.Inventory.GetItemInLimbSlot(InvSlotType.OuterClothes) == Item ? actor : null;
        }
        public override void Update(float deltaTime, Camera cam)
        {
            wearer = Equipped();
            if (wearer == null) { RemoveShell(); return; }
            if (shell == null)
            {
                shell = new PhysicsBody(0, 0, ConvertUnits.ToSimUnits(Math.Max(1, Range)), 1,
                    BodyType.Kinematic, Physics.CollisionWall | Physics.CollisionItemBlocking,
                    Physics.CollisionProjectile | Physics.CollisionItem) { UserData = this };
                shell.FarseerBody.OnCollision += FilterContact;
                Live.Add(this);
            }
            shell.Submarine = wearer.Submarine;
            shell.SetTransformIgnoreContacts(wearer.SimPosition, 0);
        }
        private bool FilterContact(Fixture self, Fixture other, FarseerPhysics.Dynamics.Contacts.Contact contact)
            => other.Body.UserData is Item target && Candidate(target);
        private bool Candidate(Item target)
        {
            if (wearer == null || target == Item || target.Removed || target.ParentInventory != null
                || target.body?.Enabled != true || target.Submarine != wearer.Submarine) return false;
            var projectile = target.GetComponent<Projectile>();
            if (projectile == null && target.GetComponent<Throwable>() == null) return false;
            Vector2 relative = target.WorldPosition - wearer.WorldPosition;
            if (relative.LengthSquared() > (Range + 0.1f) * (Range + 0.1f)
                || projectile?.Hitscan != true && !Approaching(relative,
                    target.body.LinearVelocity - wearer.AnimController.Collider.LinearVelocity)
                || !Explosive(target)) return false;
            return ClearPath(wearer, target);
        }
        internal bool Accept(Projectile projectile) => Candidate(projectile.Item);
        internal void Flash(Vector2 worldPosition)
        {
            lastImpact = worldPosition - (wearer?.Submarine?.Position ?? Vector2.Zero);
            lineUntil = Timing.TotalTime + 0.15;
#if SERVER
            Item.CreateServerEvent(this);
#endif
        }
#if SERVER
        public void ServerEventWrite(IWriteMessage msg, Client client, NetEntityEvent.IData extraData = null)
        { msg.WriteSingle(lastImpact.X); msg.WriteSingle(lastImpact.Y); }
#endif
#if CLIENT
        internal bool HasLine => wearer != null && Timing.TotalTime < lineUntil;
        public void ClientEventRead(IReadMessage msg, float sendingTime)
        { lastImpact = new Vector2(msg.ReadSingle(), msg.ReadSingle()); lineUntil = Timing.TotalTime + 0.15; }
        internal void DrawLine(SpriteBatch batch, Camera camera)
        {
            if (wearer == null || Timing.TotalTime >= lineUntil) return;
            var origin = wearer.AnimController.GetLimb(LimbType.Torso)?.WorldPosition ?? wearer.WorldPosition;
            var end = lastImpact + (wearer.Submarine?.Position ?? Vector2.Zero);
            float fade = MathHelper.Clamp((float)(lineUntil - Timing.TotalTime) / 0.15f, 0, 1);
            GUI.DrawLine(batch, camera.WorldToScreen(origin), camera.WorldToScreen(end), new Color(100,220,255) * (fade * 0.35f), width: 4f * GUI.Scale);
            GUI.DrawLine(batch, camera.WorldToScreen(origin), camera.WorldToScreen(end), Color.White * fade, width: 1.5f * GUI.Scale);
        }
#endif
        // Returns the first entering point of a segment. A shot originating inside
        // the shell leaves normally, including the wearer's own explosive shots.
        internal static bool Entry(Vector2 start, Vector2 end, Vector2 center, float radius, out float fraction)
        {
            fraction = 0;
            Vector2 offset = start - center, delta = end - start;
            float a = delta.LengthSquared(), b = Vector2.Dot(offset, delta), c = offset.LengthSquared() - radius * radius;
            if (c <= 0 || a < 0.000001f || b >= 0) return false;
            float discriminant = b * b - a * c;
            if (discriminant < 0) return false;
            fraction = (-b - MathF.Sqrt(discriminant)) / a;
            return fraction >= 0 && fraction <= 1;
        }
        internal void AddRayHit(Vector2 start, Vector2 end, Submarine sub, IList hits,
            System.Reflection.ConstructorInfo constructor)
        {
            if (wearer == null || shell == null || wearer.Submarine != sub) return;
            if (!Entry(start, end, wearer.SimPosition, ConvertUnits.ToSimUnits(Range), out float fraction)) return;
            Vector2 point = Vector2.Lerp(start, end, fraction);
            hits.Add(constructor.Invoke(new object[] { shell.FarseerBody.FixtureList[0], point,
                Vector2.Normalize(point - wearer.SimPosition), fraction, sub }));
        }
        internal static bool ClearPath(Character actor, Item target)
        {
            Vector2 origin = actor.AnimController.GetLimb(LimbType.Torso)?.SimPosition ?? actor.SimPosition;
            return Submarine.PickBody(origin, target.SimPosition,
                collisionCategory: Physics.CollisionWall | Physics.CollisionLevel | Physics.CollisionPlatform,
                customPredicate: f => !f.IsSensor && (f.Body.UserData is Structure s ? s.Submarine == actor.Submarine
                    : f.Body.UserData is Item i ? i.Submarine == actor.Submarine && i.GetComponent<Door>() != null
                    : actor.Submarine == null), allowInsideFixture: true) == null;
        }
        public override void UpdateBroken(float deltaTime, Camera cam) { wearer = null; RemoveShell(); }
        private void RemoveShell()
        {
            if (shell != null) { shell.Remove(); shell = null; }
            Live.Remove(this); lineUntil = 0;
        }
        protected override void RemoveComponentSpecific()
        { RemoveShell(); base.RemoveComponentSpecific(); }
        internal static void Clear()
        { foreach (var armor in Live.ToArray()) armor.RemoveShell(); classifications = new(); }
    }

    public sealed class ApsTestPhysics : IAssemblyPlugin
    {
        private Harmony harmony;
        private static System.Reflection.FieldInfo fixtureField;
        private static System.Reflection.PropertyInfo fixtureProperty;
        private static System.Reflection.ConstructorInfo hitConstructor;
        private static void Visibility(ref Predicate<Fixture> blocksVisibilityPredicate)
        {
            if (ApsTestArmor.Live.Count == 0) return;
            var original = blocksVisibilityPredicate;
            blocksVisibilityPredicate = f => !ApsTestArmor.IsShell(f) && (original?.Invoke(f) ?? true);
        }
        private static void Pick(ref Predicate<Fixture> customPredicate)
        {
            if (ApsTestArmor.Live.Count == 0) return;
            var original = customPredicate;
            customPredicate = f => !ApsTestArmor.IsShell(f) && (original?.Invoke(f) ?? true);
        }
        private sealed class ImpactContext
        {
            internal Projectile Projectile;
            internal ApsTestArmor Armor;
        }
        private sealed class Approval { internal ApsTestArmor Armor; }
        private static ConditionalWeakTable<Projectile, Approval> approvals = new();
        [ThreadStatic] private static ImpactContext impact;
        // Only reject unwanted contacts. Accepted rounds enter the original
        // OnProjectileCollision -> impactQueue -> HandleProjectileCollision path.
        private static bool Contact(Projectile __instance, Fixture target, ref bool __result)
        {
            if (target?.Body.UserData is not ApsTestArmor armor) return true;
            if (!armor.Accept(__instance)) { __result = false; return false; }
            approvals.GetOrCreateValue(__instance).Armor = armor;
            return true;
        }
        private static bool BeginImpact(Projectile __instance, Fixture target, ref bool __result, out ImpactContext __state)
        {
            __state = impact;
            if (target?.Body.UserData is not ApsTestArmor armor) return true;
            // Physical collision response may already have stopped the round.
            // Use its approval from the contact callback; hitscans validate here.
            bool approved = approvals.TryGetValue(__instance, out var entry) && entry.Armor == armor;
            if (!approved && !armor.Accept(__instance)) { __result = false; return false; }
            impact = new ImpactContext { Projectile = __instance, Armor = armor };
            return true;
        }
        private static void EndImpact(Projectile __instance, bool __result)
        {
            if (__result && impact?.Projectile == __instance)
                impact.Armor.Flash(__instance.Item.WorldPosition);
        }
        private static void RestoreImpact(ImpactContext __state) => impact = __state;
        private static void UseTarget(ItemComponent __instance, ActionType type, ref Entity useTarget, ref Vector2? worldPosition)
        {
            if (impact?.Projectile != __instance || (type != ActionType.OnImpact && type != ActionType.OnSuccess && type != ActionType.OnFailure)) return;
            // The shell's marker isn't an Entity. Give native UseTarget effects
            // a valid target while fixing the effect origin at the impact point.
            useTarget ??= impact.Armor.Item;
            worldPosition = impact.Projectile.Item.WorldPosition;
        }
#if CLIENT
        private static void Draw(SpriteBatch __2)
        {
            if (!ApsTestArmor.Live.Any(a => a.HasLine)) return;
            __2.Begin();
            try { foreach (var armor in ApsTestArmor.Live) armor.DrawLine(__2, GameMain.GameScreen.Cam); }
            finally { __2.End(); }
        }
#endif
        private static void Raycast(Projectile __instance, Vector2 rayStart, Vector2 rayEnd, Submarine submarine, object __result)
        {
            if (ApsTestArmor.Live.Count == 0 || __result is not IList hits) return;
            for (int i = hits.Count - 1; i >= 0; i--)
            {
                var fixture = (fixtureField != null ? fixtureField.GetValue(hits[i]) : fixtureProperty?.GetValue(hits[i])) as Fixture;
                if (ApsTestArmor.IsShell(fixture)) hits.RemoveAt(i);
            }
            if (__instance.Hitscan && ApsTestArmor.Explosive(__instance.Item))
                foreach (var armor in ApsTestArmor.Live) armor.AddRayHit(rayStart, rayEnd, submarine, hits, hitConstructor);
        }
        public void Initialize()
        {
            harmony = new Harmony("aic.aps.test.physics");
            harmony.Patch(AccessTools.Method(typeof(Submarine), "CheckVisibility"), prefix: new HarmonyMethod(GetType(), nameof(Visibility)));
            foreach (string method in new[] { "PickBody", "PickBodies" })
                harmony.Patch(AccessTools.Method(typeof(Submarine), method), prefix: new HarmonyMethod(GetType(), nameof(Pick)));
            harmony.Patch(AccessTools.Method(typeof(Projectile), "OnProjectileCollision"), prefix: new HarmonyMethod(GetType(), nameof(Contact)));
            harmony.Patch(AccessTools.Method(typeof(Projectile), "HandleProjectileCollision"),
                prefix: new HarmonyMethod(GetType(), nameof(BeginImpact)),
                postfix: new HarmonyMethod(GetType(), nameof(EndImpact)),
                finalizer: new HarmonyMethod(GetType(), nameof(RestoreImpact)));
            harmony.Patch(AccessTools.Method(typeof(ItemComponent), "ApplyStatusEffects"), prefix: new HarmonyMethod(GetType(), nameof(UseTarget)));
#if CLIENT
            harmony.Patch(AccessTools.Method(typeof(GameScreen), "Draw"), postfix: new HarmonyMethod(GetType(), nameof(Draw)));
#endif
            var raycast = AccessTools.Method(typeof(Projectile), "DoRayCast");
            var hit = raycast.ReturnType.GetGenericArguments()[0];
            fixtureField = AccessTools.Field(hit, "Fixture"); fixtureProperty = AccessTools.Property(hit, "Fixture");
            hitConstructor = hit.GetConstructors(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public
                | System.Reflection.BindingFlags.NonPublic).Single(c => c.GetParameters().Length == 5);
            harmony.Patch(raycast, postfix: new HarmonyMethod(GetType(), nameof(Raycast)));
            harmony.Patch(AccessTools.Method(typeof(GameSession), "EndRound"), postfix: new HarmonyMethod(typeof(ApsTestArmor), nameof(ApsTestArmor.Clear)));
        }
        public void Dispose() { harmony?.UnpatchSelf(); ApsTestArmor.Clear(); approvals = new(); impact = null; }
        public void PreInitPatching() { }
        public void OnLoadCompleted() { }
    }
}
