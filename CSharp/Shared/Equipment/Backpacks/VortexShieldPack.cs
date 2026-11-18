using System;
using System.Collections.Generic;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    internal sealed class VortexShieldPack : ItemComponent, IServerSerializable, IClientSerializable
    {
        [Serialize(90f, IsPropertySaveable.No)] public float Reach { get; set; }
        [Serialize(90f, IsPropertySaveable.No)] public float HalfHeight { get; set; }
        [Serialize(24f, IsPropertySaveable.No)] public float HalfWidth { get; set; }
        [Serialize(1.2f, IsPropertySaveable.No)] public float OrbitSpeed { get; set; }
        internal static readonly List<VortexShieldPack> Fields = new();
        private static readonly HashSet<Item> frozenItems = new();
        private sealed class Held
        {
            internal string Prefab;
            internal Projectile Projectile;
            internal StoredProjectile Ray;
            internal float Offset, Speed, Spin;
            internal Vector2 Orbit;
            internal int CaptureId;
            internal BodyType Type;
            internal Category Collisions;
        }
        private readonly List<Held> held = new();
        private Character caster;
        internal bool Running;
        private float lease, sendTimer;
        private bool requested;
        private bool dirty;
        private float orbitPhase, orbitCos = 1, orbitSin;
        private int captureSequence;
        private void SetPhase(float phase)
        {
            orbitPhase = phase % MathHelper.TwoPi;
            orbitCos = (float)Math.Cos(orbitPhase); orbitSin = (float)Math.Sin(orbitPhase);
        }
        internal static Vector2 OrbitPosition(Vector2 orbit, float cos, float sin, float width, float height)
            => new Vector2((orbit.X * cos - orbit.Y * sin) * width, (orbit.X * sin + orbit.Y * cos) * height);
        private Vector2 LocalPosition(Held h) => OrbitPosition(h.Orbit, orbitCos, orbitSin, HalfWidth, HalfHeight);
#if CLIENT
        private static readonly Dictionary<Projectile, List<Barotrauma.Particles.ParticleEmitter>> replayVisuals = new();
        internal static void BeginReplay(Projectile p, List<Barotrauma.Particles.ParticleEmitter> emitters)
            => replayVisuals[p] = emitters ?? p.particleEmitters;
        internal static void EndReplay(Projectile p) => replayVisuals.Remove(p);
        internal static bool ReplayVisual(Projectile __instance, Vector2 startLocation, Vector2 endLocation)
        {
            if (!replayVisuals.TryGetValue(__instance, out var emitters)) return true;
            // DoHitscan already supplies world endpoints. Native LaunchProjSpecific guesses
            // submarine-local coordinates again, which can relocate a replay's tracer.
            Vector2 delta = endLocation - startLocation;
            float angle = -(float)Math.Atan2(delta.Y, delta.X);
            foreach (var emitter in emitters)
                emitter.Emit(1f, endLocation, null, angle, angle, 1f, 1f, 1f,
                    emitter.Prefab.Properties.ColorMultiplier, null, false, Tuple.Create(startLocation, endLocation));
            return false;
        }
        private readonly Dictionary<string, ItemPrefab> heldPrefabs = new();
        private readonly List<(float Offset, double Born, int Seed)> impacts = new();
        internal static bool Visible => Fields.Exists(f => !f.Item.Removed && (f.Running || f.impacts.Count > 0));
        private int lastImpactId;
        private void ObserveImpact(Held h)
        {
            if (h.CaptureId <= lastImpactId) return;
            lastImpactId = h.CaptureId;
            if (impacts.Count >= 64) impacts.RemoveAt(0);
            impacts.Add((h.Offset, Timing.TotalTime, h.CaptureId));
        }
#endif
        internal Vector2 Normal = Vector2.UnitX;
        internal Vector2 Side => new Vector2(-Normal.Y, Normal.X);
        internal Vector2 Centre => (caster?.WorldPosition ?? Item.WorldPosition) + Normal * Reach;
        private static bool Authority => GameMain.NetworkMember?.IsClient != true;
        private readonly record struct Request(bool Held) : IEventData;
        public VortexShieldPack(Item item, ContentXElement element) : base(item, element)
        { IsActive = true; Fields.Add(this); }
        private bool Usable(Character c) => c != null && !c.Removed && !c.IsDead && !c.IsIncapacitated
            && c.AllowInput && !ChrononFreeze.Frozen(c) && Item.Condition > 0
            && c.Inventory?.GetItemInLimbSlot(InvSlotType.Bag) == Item;
        private void Aim()
        {
            if (caster == null) return;
            Vector2 direction = caster.CursorWorldPosition - caster.WorldPosition;
            if (float.IsFinite(direction.X) && float.IsFinite(direction.Y) && direction.LengthSquared() > 1)
                Normal = Vector2.Normalize(direction);
        }
        private void SetHeld(Character c, bool down)
        {
            if (!Authority) return;
            if (down && Usable(c))
            {
                if (Running && caster != c) Release();
                caster = c; lease = 1; Aim();
                if (!Running) { Running = true; dirty = true; }
            }
            else if (c == caster) Release();
        }
        public override void Update(float deltaTime, Camera cam)
        {
            sendTimer -= deltaTime;
#if CLIENT
            impacts.RemoveAll(i => Timing.TotalTime - i.Born > .75);
            var user = Character.Controlled;
            bool down = Usable(user) && SkillWheel.QDown(Item, "vortexshield");
            if (down != requested || down && sendTimer <= 0)
            {
                if (Authority) SetHeld(user, down);
                else Item.CreateClientEvent(this, new Request(down));
                requested = down; sendTimer = .2f;
            }
#endif
            if (Running)
            {
                if (Authority)
                {
                    lease -= deltaTime;
                    if (!Usable(caster) || lease <= 0) Release();
                }
                if (Running) { Aim(); SetPhase(orbitPhase + OrbitSpeed * deltaTime); }
            }
            StepHeld();
#if SERVER
            if (dirty || Running && sendTimer <= 0)
            { dirty = false; sendTimer = .1f; Item.CreateServerEvent(this); }
#endif
        }
        // Intersect the finite shield midline, not its enclosing visual rectangle.
        internal static bool Cross(Vector2 from, Vector2 to, Vector2 centre, Vector2 normal,
            float halfHeight, out Vector2 point)
        {
            point = default;
            float a = Vector2.Dot(from - centre, normal), b = Vector2.Dot(to - centre, normal);
            // Only incoming rounds. Released/outgoing rounds cannot immediately recapture.
            if (a < 0 || b > 0 || a - b < .00001f) return false;
            point = Vector2.Lerp(from, to, a / (a - b));
            return Math.Abs(Vector2.Dot(point - centre, new Vector2(-normal.Y, normal.X))) <= halfHeight;
        }
        internal static bool Frozen(Item item) => item != null && frozenItems.Contains(item);
        internal static bool Intercept(Projectile p, Vector2 from, Vector2 to, Vector2 velocity, float nearerThan)
        {
            VortexShieldPack winner = null; Vector2 point = default;
            foreach (var f in Fields)
            {
                if (!f.Running || f.Item.Removed || !f.Usable(f.caster)) continue;
                if (!Cross(from, to, f.Centre, f.Normal, f.HalfHeight, out var hit)) continue;
                float d = Vector2.DistanceSquared(from, hit);
                if (d < nearerThan) { nearerThan = d; winner = f; point = hit; }
            }
            if (winner == null) return false;
            Vector2 sub = p.Item.Submarine?.Position ?? Vector2.Zero;
            foreach (var hit in p.DoRayCast(ConvertUnits.ToSimUnits(from - sub), ConvertUnits.ToSimUnits(point - sub), p.Item.Submarine))
                if (ChrononStasis.BlocksFieldBoundary(p, hit.Fixture)) return false;
            var h = new Held { Prefab = p.Item.Prefab.Identifier.Value,
                Offset = Vector2.Dot(point - winner.Centre, winner.Side), Speed = velocity.Length() };
            float normalized = h.Offset / Math.Max(1, winner.HalfHeight);
            // Inverse rotation preserves the actual entry position, without snapping to the rim.
            h.Orbit = new Vector2(normalized * winner.orbitSin, normalized * winner.orbitCos);
            h.CaptureId = Authority ? ++winner.captureSequence : 0;
#if CLIENT
            winner.ObserveImpact(h);
#endif
            if (p.Hitscan)
            {
#if CLIENT
                p.LaunchProjSpecific(from, point);
                winner.heldPrefabs[h.Prefab] = p.Item.Prefab;
#endif
                if (Authority)
                {
                    h.Ray = StoredProjectile.Capture(p, point, winner.Normal, velocity);
#if CLIENT
                    h.Ray.WorldSpaceTracer = true;
                    h.Ray.ReplayEmitters = new();
                    foreach (var emitter in p.particleEmitters)
                        h.Ray.ReplayEmitters.Add(new Barotrauma.Particles.ParticleEmitter(emitter.Prefab));
#endif
                    winner.held.Add(h);
                    Entity.Spawner.AddItemToRemoveQueue(p.Item);
                }
                p.Item.body.Enabled = false; p.IsActive = false;
            }
            else
            {
                var body = p.Item.body;
                h.Projectile = p; h.Type = body.BodyType; h.Collisions = body.CollidesWith; h.Spin = body.AngularVelocity;
                winner.held.Add(h);
                frozenItems.Add(p.Item);
                winner.StepHeld();
            }
            winner.dirty = true;
            return true;
        }
        private void StepHeld()
        {
            if (held.Count == 0 || GameMain.World?.IsLocked == true) return;
            Vector2 centre = Centre, normal = Normal, side = Side;
            float angle = (float)Math.Atan2(normal.Y, normal.X);
            for (int i = held.Count - 1; i >= 0; i--)
            {
                var h = held[i];
                if (h.Projectile == null) continue;
                var item = h.Projectile.Item; var body = item.body;
                if (item.Removed || body == null || body.Removed) { frozenItems.Remove(item); held.RemoveAt(i); dirty = true; continue; }
                if (item.ParentInventory != null) { Restore(h); frozenItems.Remove(item); held.RemoveAt(i); dirty = true; continue; }
                if (body.BodyType != BodyType.Kinematic) body.BodyType = BodyType.Kinematic;
                if (body.CollidesWith != Category.None) body.CollidesWith = Category.None;
                Vector2 local = LocalPosition(h);
                Vector2 world = centre + normal * local.X + side * local.Y;
                body.SetTransform(ConvertUnits.ToSimUnits(world - (item.Submarine?.Position ?? Vector2.Zero)),
                    angle, true);
                body.LinearVelocity = Vector2.Zero; body.AngularVelocity = 0; body.FarseerBody.ResetDynamics();
            }
        }
        private void Restore(Held h)
        {
            var item = h.Projectile?.Item; var body = item?.body;
            if (item == null || item.Removed || body?.Removed != false) return;
            body.BodyType = h.Type; body.CollidesWith = h.Collisions;
            if (item.ParentInventory == null) { body.LinearVelocity = Normal * h.Speed; body.AngularVelocity = h.Spin; }
            ChrononStasisPlugin.ResetTrack(h.Projectile);
        }
        private void Release()
        {
            if (GameMain.World?.IsLocked == true) { lease = 0; return; }
            Aim();
            StepHeld(); Running = false;
            foreach (var h in held)
            {
                if (h.Projectile != null) frozenItems.Remove(h.Projectile.Item);
                if (h.Ray != null && Authority && GameMain.GameSession != null)
                {
                    h.Ray.Direction = Normal; h.Ray.Velocity = Normal * h.Speed;
                    h.Ray.User = caster; h.Ray.Launcher = Item;
                    h.Ray.Ignored = ReturnIgnored();
                    Vector2 local = LocalPosition(h);
                    Vector2 world = Centre + Normal * local.X + Side * local.Y + Normal * 2;
                    h.Ray.Spawn(world, Hull.FindHull(world)?.Submarine);
                }
                else
                {
                    if (h.Projectile != null)
                    {
                        h.Projectile.User = caster; h.Projectile.Attacker = caster;
                        h.Projectile.Launcher = Item;
                        h.Projectile.IgnoredBodies = ReturnIgnored();
                    }
                    Restore(h);
                }
            }
            held.Clear(); dirty = true;
        }
        private List<Body> ReturnIgnored()
        {
            var bodies = new List<Body>();
            if (caster?.Removed == false && caster.AnimController != null)
            {
                bodies.Add(caster.AnimController.Collider.FarseerBody);
                foreach (var limb in caster.AnimController.Limbs)
                    if (!limb.IsSevered && limb.body != null) bodies.Add(limb.body.FarseerBody);
            }
            return bodies;
        }
        internal static void PhysicsStep()
        { foreach (var field in Fields) field.StepHeld(); }
        internal static void Clear()
        { foreach (var field in Fields) field.Release(); Fields.Clear(); frozenItems.Clear(); }
        protected override void RemoveComponentSpecific()
        { Release(); Fields.Remove(this); base.RemoveComponentSpecific(); }
#if SERVER
        public void ServerEventRead(IReadMessage msg, Client client)
        {
            bool down = msg.ReadBoolean();
            if (client?.Character == caster || client?.Character?.Inventory?.GetItemInLimbSlot(InvSlotType.Bag) == Item)
                SetHeld(client?.Character, down);
        }
        public void ServerEventWrite(IWriteMessage msg, Client client, NetEntityEvent.IData extraData = null)
        {
            msg.WriteBoolean(Running); msg.WriteUInt16(caster?.ID ?? 0);
            msg.WriteSingle(Normal.X); msg.WriteSingle(Normal.Y);
            msg.WriteSingle(orbitPhase);
            msg.WriteInt32(held.Count);
            foreach (var h in held)
            {
                msg.WriteUInt16(h.Projectile?.Item.ID ?? 0); msg.WriteSingle(h.Offset); msg.WriteSingle(h.Speed);
                msg.WriteSingle(h.Spin); msg.WriteByte((byte)h.Type); msg.WriteInt32((int)h.Collisions);
                msg.WriteString(h.Prefab ?? "");
                msg.WriteSingle(h.Orbit.X); msg.WriteSingle(h.Orbit.Y); msg.WriteInt32(h.CaptureId);
            }
        }
#endif
#if CLIENT
        internal static void DrawAll(Microsoft.Xna.Framework.Graphics.SpriteBatch batch, Camera camera)
        {
            foreach (var f in Fields)
            {
                if (f.Item.Removed || !f.Running && f.impacts.Count == 0) continue;
                var sub = f.Item.Submarine;
                Vector2 centre = f.Centre + (sub == null ? Vector2.Zero : sub.DrawPosition - sub.Position);
                Vector2 normal = f.Normal, side = f.Side;
                float angle = -(float)Math.Atan2(normal.Y, normal.X);
                float zoom = Vector2.Distance(camera.WorldToScreen(centre), camera.WorldToScreen(centre + Vector2.UnitX));
                f.impacts.RemoveAll(i => Timing.TotalTime - i.Born > .75);
                foreach (var impact in f.impacts)
                    ChrononStasis.DrawImpactFragments(batch, camera, centre + side * impact.Offset - normal * 300, normal * 300,
                        (float)(Timing.TotalTime - impact.Born), impact.Seed);
                foreach (var h in f.held)
                {
                    // Physical rounds retain their original item. Render stored rays using
                    // the projectile's world sprite, with its geometric centre on the plane.
                    if (h.Projectile != null || string.IsNullOrEmpty(h.Prefab)) continue;
                    if (!f.heldPrefabs.TryGetValue(h.Prefab, out var prefab))
                        f.heldPrefabs[h.Prefab] = prefab = ItemPrefab.Find(null, h.Prefab.ToIdentifier());
                    var sprite = prefab?.Sprite;
                    if (sprite?.Texture == null) continue;
                    Vector2 local = f.LocalPosition(h);
                    Vector2 point = centre + normal * local.X + side * local.Y;
                    var rect = sprite.SourceRect;
                    batch.Draw(sprite.Texture, camera.WorldToScreen(point), rect, Color.White,
                        angle, new Vector2(rect.Width, rect.Height) * .5f,
                        prefab.Scale * zoom, Microsoft.Xna.Framework.Graphics.SpriteEffects.None, 0);
                }
            }
        }
        public void ClientEventWrite(IWriteMessage msg, NetEntityEvent.IData extraData = null)
        { msg.WriteBoolean(extraData is Item.ComponentStateEventData d && d.ComponentData is Request r && r.Held); }
        public void ClientEventRead(IReadMessage msg, float sendingTime)
        {
            // Restore previous native state before replacing the authoritative snapshot.
            foreach (var h in held)
            {
                Restore(h);
                if (h.Projectile != null) frozenItems.Remove(h.Projectile.Item);
            }
            held.Clear(); Running = msg.ReadBoolean(); caster = Entity.FindEntityByID(msg.ReadUInt16()) as Character;
            Normal = new Vector2(msg.ReadSingle(), msg.ReadSingle());
            SetPhase(msg.ReadSingle());
            int count = msg.ReadInt32();
            for (int i = 0; i < count; i++)
            {
                ushort id = msg.ReadUInt16();
                var h = new Held { Offset = msg.ReadSingle(), Speed = msg.ReadSingle(), Spin = msg.ReadSingle(),
                    Type = (BodyType)msg.ReadByte(), Collisions = (Category)msg.ReadInt32() };
                h.Prefab = msg.ReadString();
                h.Orbit = new Vector2(msg.ReadSingle(), msg.ReadSingle()); h.CaptureId = msg.ReadInt32();
                ObserveImpact(h);
                h.Projectile = (Entity.FindEntityByID(id) as Item)?.GetComponent<Projectile>();
                if (h.Projectile != null) frozenItems.Add(h.Projectile.Item);
                if (id == 0 || h.Projectile != null) held.Add(h);
            }
            StepHeld();
        }
#endif
    }
}
