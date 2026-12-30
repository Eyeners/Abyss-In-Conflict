using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.LuaCs;
using FarseerPhysics;
using FarseerPhysics.Collision;
using FarseerPhysics.Dynamics;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    public sealed class TacticalCover : ItemComponent
    {
        internal static readonly HashSet<TacticalCover> Live = new();
        private static readonly Dictionary<Submarine, HashSet<TacticalCover>> bySubmarine = new();
        private static readonly HashSet<TacticalCover> external = new();
        private static readonly TacticalCover[] empty = Array.Empty<TacticalCover>();
        [Serialize(1000f, IsPropertySaveable.No)] public float SearchRange { get; set; }
        [Serialize(8f, IsPropertySaveable.No)] public float RetryDelay { get; set; }
        [Serialize(8f, IsPropertySaveable.No)] public float MoveTimeout { get; set; }
        [Serialize(200f, IsPropertySaveable.No)] public float EnemyClearance { get; set; }
        [Serialize(3f, IsPropertySaveable.No)] public float RecognitionTime { get; set; }
        [Serialize(0.75f, IsPropertySaveable.No)] public float CloseRecognitionTime { get; set; }
        [Serialize(0.5f, IsPropertySaveable.No)] public float SuppressionMultiplier { get; set; }
        internal static float SuppressionScale(Character actor)
        {
            if (actor == null) return 1;
            float multiplier = 1;
            foreach (var cover in ForSubmarine(actor?.Submarine))
                if (cover.Contains(actor.WorldPosition)
                    && float.IsFinite(cover.SuppressionMultiplier))
                    multiplier = Math.Min(multiplier, Math.Clamp(cover.SuppressionMultiplier, 0, 1));
            return multiplier;
        }
        internal static IEnumerable<TacticalCover> ForSubmarine(Submarine submarine)
            => submarine != null && bySubmarine.TryGetValue(submarine, out var covers) ? covers : submarine == null ? external : empty;
        internal readonly Character[] Occupants = new Character[2];
        private PhysicsBody configuredBody;
        private Submarine indexedSubmarine;
        internal static bool CanOccupy(Character actor) => actor != null && !actor.Removed && !actor.IsDead
            && !actor.IsIncapacitated && actor.CharacterHealth?.Vitality > 0;
        internal bool HasSpace => Array.IndexOf(Occupants, null) >= 0;
        internal bool Reserved(Character actor) => actor != null && Array.IndexOf(Occupants, actor) >= 0;
        internal bool Reserve(Character actor)
        {
            PruneOccupants();
            if (!CanOccupy(actor)) return false;
            if (Reserved(actor)) return true;
            int index = Array.IndexOf(Occupants, null);
            if (actor == null || index < 0) return false;
            Occupants[index] = actor; return true;
        }
        internal void Unreserve(Character actor)
        { for (int i = 0; i < Occupants.Length; i++) if (Occupants[i] == actor) Occupants[i] = null; }
        private void PruneOccupants()
        { for (int i = 0; i < Occupants.Length; i++) if (!CanOccupy(Occupants[i])) Occupants[i] = null; }
        internal Vector2 PositionFor(Character actor)
        {
            int index = Array.IndexOf(Occupants, actor);
            float offset = index < 0 ? 0 : (index == 0 ? -1 : 1) * Math.Min(14, ConvertUnits.ToDisplayUnits(Item.body.GetSize().X) * 0.15f);
            return Item.Position + Vector2.Transform(new Vector2(offset, 0), Matrix.CreateRotationZ(Item.body.Rotation));
        }
        internal bool Available => !Item.Removed && Item.Condition > 0 && Item.ParentInventory == null
            && Item.body?.Enabled == true;
        public TacticalCover(Item item, ContentXElement element) : base(item, element)
        { IsActive = true; Live.Add(this); Configure(); }
        private void Configure()
        {
            PruneOccupants();
            UpdateIndex();
            if (Item.body == null) return;
            bool enabled = Item.Condition > 0 && Item.ParentInventory == null;
            if (configuredBody != Item.body)
            {
                configuredBody = Item.body;
                Item.BodyType = BodyType.Static;
                Item.body.CollisionCategories = Physics.CollisionItemBlocking;
                Item.body.CollidesWith = Physics.CollisionProjectile;
            }
            if (Item.body.Enabled != enabled) Item.body.Enabled = enabled;
        }
        private void UpdateIndex()
        {
            var submarine = Item.Submarine;
            if (indexedSubmarine == submarine && (submarine != null || external.Contains(this))) return;
            if (indexedSubmarine != null && bySubmarine.TryGetValue(indexedSubmarine, out var previous))
            {
                previous.Remove(this);
                if (previous.Count == 0) bySubmarine.Remove(indexedSubmarine);
            }
            else external.Remove(this);
            indexedSubmarine = submarine;
            if (submarine == null) external.Add(this);
            else
            {
                if (!bySubmarine.TryGetValue(submarine, out var current))
                    bySubmarine.Add(submarine, current = new HashSet<TacticalCover>());
                current.Add(this);
            }
        }
        public override void Update(float deltaTime, Camera cam) => Configure();
        public override void UpdateBroken(float deltaTime, Camera cam) => Configure();
        internal Vector2 Local(Vector2 world)
            => Vector2.Transform(ConvertUnits.ToSimUnits(world - Item.WorldPosition), Matrix.CreateRotationZ(-Item.body.Rotation));
        internal bool Contains(Vector2 world, float padding = 0)
            => Available && Inside(Local(world), Item.body.GetSize() * 0.5f, ConvertUnits.ToSimUnits(padding));
        internal static bool Inside(Vector2 local, Vector2 half, float padding = 0)
            => Math.Abs(local.X) <= half.X + padding && Math.Abs(local.Y) <= half.Y + padding;
        internal bool Protects(Character actor) => actor?.Submarine == Item.Submarine && Contains(actor.WorldPosition, 4)
            && (actor.IsKeyDown(InputType.Crouch) || ActiveCrawl.IsCrawling(actor));
        internal bool Hides(Character actor)
        {
            if (!Protects(actor)) return false;
            var head = actor.AnimController?.GetLimb(LimbType.Head);
            return head == null || Contains(head.WorldPosition, 4);
        }
        protected override void RemoveComponentSpecific()
        {
            Live.Remove(this);
            if (indexedSubmarine != null && bySubmarine.TryGetValue(indexedSubmarine, out var covers))
            {
                covers.Remove(this);
                if (covers.Count == 0) bySubmarine.Remove(indexedSubmarine);
            }
            else external.Remove(this);
            Array.Clear(Occupants, 0, Occupants.Length); base.RemoveComponentSpecific();
        }
    }

    // Query the physics broadphase, never CharacterList per projectile or ray segment.
    internal static class NearbyCharacters
    {
        private static readonly Stack<HashSet<Character>> pool = new();
        private static readonly Func<Character, Limb> seeingLimb = AccessTools.MethodDelegate<Func<Character, Limb>>(
            AccessTools.Method(typeof(Character), "GetSeeingLimb"));
        internal static Vector2 Eye(Character actor) => seeingLimb(actor)?.WorldPosition ?? actor.WorldPosition;
        internal static HashSet<Character> Rent() => pool.Count > 0 ? pool.Pop() : new HashSet<Character>();
        internal static void Return(HashSet<Character> value) { value.Clear(); pool.Push(value); }
        internal static void Clear() => pool.Clear();
        internal static void QueryPath(Submarine sub, ReadOnlySpan<Vector2> path, float radius, HashSet<Character> result)
        {
            for (int i = 1; i < path.Length; i++)
            {
                Vector2 a = path[i - 1], b = path[i];
                int pieces = Math.Clamp((int)Math.Ceiling(Vector2.Distance(a, b) / 600), 1, 128);
                for (int j = 0; j < pieces; j++)
                {
                    var start = Vector2.Lerp(a, b, (float)j / pieces);
                    var end = Vector2.Lerp(a, b, (float)(j + 1) / pieces);
                    Query(sub, Vector2.Min(start, end) - Vector2.One * radius,
                        Vector2.Max(start, end) + Vector2.One * radius, result);
                }
            }
        }
        internal static void Query(Submarine sub, Vector2 minimum, Vector2 maximum, HashSet<Character> result)
        {
            Vector2 offset = sub?.Position ?? Vector2.Zero;
            var bounds = new AABB(ConvertUnits.ToSimUnits(minimum - offset), ConvertUnits.ToSimUnits(maximum - offset));
            GameMain.World.QueryAABB(fixture =>
            {
                var actor = fixture.Body.UserData as Character ?? (fixture.Body.UserData as Limb)?.character;
                if (actor != null && actor.Submarine == sub && !actor.Removed && actor.Enabled) result.Add(actor);
                return true;
            }, ref bounds);
        }
    }

    internal sealed class CoverConcealment : IConcealmentSource
    {
        internal Character Actor;
        internal TacticalCover Cover;
        private double revealedUntil;
        public bool Concealed => TacticalCoverSystem.Safe(Actor) && Cover?.Hides(Actor) == true
            && Timing.TotalTime >= revealedUntil;
        public float RecognitionTime => Cover?.RecognitionTime ?? 3;
        public float CloseRecognitionTime => Cover?.CloseRecognitionTime ?? 0.75f;
        public void Reveal(float seconds) => revealedUntil = Math.Max(revealedUntil, Timing.TotalTime + seconds);
        public void Ranges(Character observer, out float outer, out float inner) { outer = 200; inner = 100; }
    }

    public sealed class TacticalCoverSystem : IAssemblyPlugin
    {
        private sealed class Launch
        {
            internal readonly HashSet<TacticalCover> Inside = new();
        }
        private static ConditionalWeakTable<Projectile, Launch> launches = new();
        private static readonly Dictionary<Character, CoverConcealment> hidden = new();
        private static readonly HashSet<Character> nearby = new();
        private static double nextHidden;
        private static System.Reflection.FieldInfo fixtureField;
        private static System.Reflection.PropertyInfo fixtureProperty;
        private Harmony harmony;
        internal static IEnumerable<Character> HiddenCharacters => hidden.Keys;
        internal static bool Authority => GameMain.NetworkMember?.IsClient != true;
        internal static bool Safe(Character c) => c != null && !c.Removed && !c.IsDead && !c.IsIncapacitated;
        internal static IConcealmentSource Source(Character c)
            => c != null && hidden.TryGetValue(c, out var source) && Safe(c) && source.Cover?.Hides(c) == true ? source : null;
        internal static TacticalCover Containing(Character actor)
            => TacticalCover.ForSubmarine(actor?.Submarine).FirstOrDefault(c => c.Hides(actor));
        private static bool Opaque(Fixture fixture)
            => (fixture?.Body.UserData as Item)?.GetComponent<TacticalCover>() == null;
        private static void Visibility(ref Predicate<Fixture> blocksVisibilityPredicate)
        {
            if (TacticalCover.Live.Count == 0) return;
            var original = blocksVisibilityPredicate;
            blocksVisibilityPredicate = original == null ? Opaque : f => Opaque(f) && original(f);
        }
        private static void PickBody(Vector2 rayStart, ref Predicate<Fixture> customPredicate)
        {
            if (TacticalCover.Live.Count == 0) return;
            // Native muzzle placement and EnemyAI firing checks use PickBody, before
            // Projectile.DoRayCast. An actor inside cover must pass that check too.
            var original = customPredicate;
            customPredicate = fixture =>
            {
                var cover = (fixture?.Body.UserData as Item)?.GetComponent<TacticalCover>();
                if (cover != null && (!cover.Available || cover.Contains(ConvertUnits.ToDisplayUnits(rayStart)
                    + (cover.Item.Submarine?.Position ?? Vector2.Zero)))) return false;
                return original?.Invoke(fixture) ?? true;
            };
        }
        private static void Launched(Projectile __instance, Vector2 simPosition)
        {
            launches.Remove(__instance);
            var point = ConvertUnits.ToDisplayUnits(simPosition) + (__instance.Item.Submarine?.Position ?? Vector2.Zero);
            Launch launch = null;
            foreach (var cover in TacticalCover.ForSubmarine(__instance.Item.Submarine))
                if (cover.Item.Submarine == __instance.Item.Submarine && cover.Contains(point))
                    (launch ??= new Launch()).Inside.Add(cover);
            if (launch != null) launches.Add(__instance, launch);
        }
        private static void ProjectileTick(Projectile __instance)
        {
            if (!launches.TryGetValue(__instance, out var launch)) return;
            launch.Inside.RemoveWhere(c => !c.Available || c.Item.Submarine != __instance.Item.Submarine
                || !c.Contains(__instance.Item.WorldPosition, 2));
            if (launch.Inside.Count == 0) launches.Remove(__instance);
        }
        private static bool Collision(Projectile __instance, Fixture target, ref bool __result)
        {
            var cover = (target?.Body.UserData as Item)?.GetComponent<TacticalCover>();
            if (cover == null) return true;
            if (!cover.Available || launches.TryGetValue(__instance, out var launch) && launch.Inside.Contains(cover))
            { __result = false; return false; }
            return true;
        }
        private static void Raycast(Vector2 rayStart, Submarine submarine, object __result)
        {
            if (TacticalCover.Live.Count == 0 || __result is not IList hits) return;
            Vector2 origin = ConvertUnits.ToDisplayUnits(rayStart) + (submarine?.Position ?? Vector2.Zero);
            for (int i = hits.Count - 1; i >= 0; i--)
            {
                var fixture = (fixtureField != null ? fixtureField.GetValue(hits[i]) : fixtureProperty?.GetValue(hits[i])) as Fixture;
                var cover = (fixture?.Body.UserData as Item)?.GetComponent<TacticalCover>();
                if (cover != null && (!cover.Available || cover.Contains(origin))) hits.RemoveAt(i);
            }
        }
        private static void Think()
        {
            if (!Authority) return;
            TacticalCoverAI.Think();
            if (Timing.TotalTime < nextHidden) return;
            nextHidden = Timing.TotalTime + 0.1;
            foreach (var pair in hidden.ToArray())
                if (!Safe(pair.Key) || pair.Value.Cover?.Hides(pair.Key) != true) hidden.Remove(pair.Key);
            foreach (var cover in TacticalCover.Live)
            {
                if (!cover.Available) continue;
                nearby.Clear();
                var half = ConvertUnits.ToDisplayUnits(cover.Item.body.GetSize()) + Vector2.One * 100;
                NearbyCharacters.Query(cover.Item.Submarine, cover.Item.WorldPosition - half, cover.Item.WorldPosition + half, nearby);
                foreach (var actor in nearby)
                    if (Safe(actor) && cover.Hides(actor))
                    {
                        if (!hidden.TryGetValue(actor, out var source)) hidden.Add(actor, source = new CoverConcealment { Actor = actor });
                        source.Cover = cover;
                    }
            }
        }
        private static void Clear()
        { hidden.Clear(); launches = new(); nextHidden = 0; TacticalCoverAI.Clear(); NearbyCharacters.Clear(); }
        public void Initialize()
        {
            harmony = new Harmony("aic.tactical.cover");
            try
            {
                harmony.Patch(AccessTools.Method(typeof(Projectile), "Launch"), prefix: new HarmonyMethod(GetType(), nameof(Launched)));
                harmony.Patch(AccessTools.Method(typeof(Projectile), "Update"), postfix: new HarmonyMethod(GetType(), nameof(ProjectileTick)));
                foreach (string name in new[] { "OnProjectileCollision", "HandleProjectileCollision" })
                    harmony.Patch(AccessTools.Method(typeof(Projectile), name), prefix: new HarmonyMethod(GetType(), nameof(Collision)));
                var raycast = AccessTools.Method(typeof(Projectile), "DoRayCast");
                var hit = raycast.ReturnType.GetGenericArguments()[0];
                fixtureField = AccessTools.Field(hit, "Fixture"); fixtureProperty = AccessTools.Property(hit, "Fixture");
                harmony.Patch(raycast, postfix: new HarmonyMethod(GetType(), nameof(Raycast)));
                harmony.Patch(AccessTools.Method(typeof(Submarine), "CheckVisibility"), prefix: new HarmonyMethod(GetType(), nameof(Visibility)));
                harmony.Patch(AccessTools.Method(typeof(Submarine), "PickBody"), prefix: new HarmonyMethod(GetType(), nameof(PickBody)));
                harmony.Patch(AccessTools.Method(typeof(GameScreen), "Update"), postfix: new HarmonyMethod(GetType(), nameof(Think)));
                harmony.Patch(AccessTools.Method(typeof(GameSession), "EndRound"), postfix: new HarmonyMethod(GetType(), nameof(Clear)));
                TacticalCoverAI.Patch(harmony);
            }
            catch (Exception error)
            { harmony.UnpatchSelf(); Clear(); LuaCsLogger.LogError("[AIC TacticalCover] " + error); }
        }
        public void PreInitPatching() { }
        public void OnLoadCompleted() { }
        public void Dispose() { harmony?.UnpatchSelf(); Clear(); }
    }
}
