using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.LuaCs;
using Barotrauma.Networking;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using HarmonyLib;
using Microsoft.Xna.Framework;
#if CLIENT
using Microsoft.Xna.Framework.Graphics;
using Barotrauma.Particles;
using Microsoft.Xna.Framework.Input;
#endif

namespace AIC.Components
{
    internal sealed partial class ChrononStasis : ItemComponent, IServerSerializable, IClientSerializable
    {
        [Serialize(3f, IsPropertySaveable.No)] public float Radius { get; set; }
        [Serialize(3f, IsPropertySaveable.No)] public float Duration { get; set; }
        [Serialize(false, IsPropertySaveable.Yes)] public bool FreezeMode { get; set; }
        private bool freezeActive;
        [Serialize(0, IsPropertySaveable.Yes)] public int SelectedSkill { get; set; }
        internal void FaultRelease(Character user)
        {
            if (SelectedSkill == 2) { if (!ZeroActive) Start(user, false, user.WorldPosition, true); }
            else Start(user, SelectedSkill == 1, SelectedSkill == 1 ? user.CursorWorldPosition : user.WorldPosition);
        }
#if CLIENT
        private int lastSelection = -1;
        internal void SelectSkill(int mode)
        {
            if (lastSelection == mode) return;
            lastSelection = mode;
            if (Authority) SelectedSkill = mode;
            else Item.CreateClientEvent(this, new Request(3, new Vector2(mode, 0)));
        }
#endif
        private bool zeroActive;
        internal bool ZeroActive => zeroActive && remaining > 0;
        internal DrifterModule ZeroModule
        {
            get
            {
                var inventory = Item.GetComponent<ItemContainer>()?.Inventory;
                if (inventory != null)
                    foreach (var item in inventory.AllItems)
                        if (item.GetComponent<DrifterModule>() is DrifterModule module) return module;
                return null;
            }
        }
        private DrifterModule runningModule;
        private Character caster;
        internal static bool HasFreezingField => Fields.Exists(f => f.freezeActive && f.remaining > 0 && !f.Item.Removed);
#if CLIENT
        private bool targeting;
        private Vector2 targetPoint;
#endif
        internal static bool ShouldFreeze(Character c)
        {
            if (c == null || c.Removed) return false;
            foreach (var field in Fields)
                if (field.freezeActive && field.remaining > 0 && !field.Item.Removed && field.anchor?.Removed != true
                    && c != field.caster && Vector2.DistanceSquared(c.WorldPosition, field.WorldCentre) <= field.CurrentRadius * field.CurrentRadius)
                    return true;
            return false;
        }
        internal static readonly List<ChrononStasis> Fields = new();
        private readonly List<StoredProjectile> shots = new();
        private readonly record struct Mark(Vector2 Point, Vector2 Direction, string Prefab, Submarine Sub)
        {
            internal Vector2 World => Point + (Sub?.Position ?? Vector2.Zero);
            internal Vector2 Draw => Point + (Sub?.DrawPosition ?? Vector2.Zero);
        }
        private readonly List<Mark> marks = new();
        private Vector2 centre;
        private Submarine anchor;
        private float remaining, age, fragments;
        private bool qHeld;
#if CLIENT
        private float particleTimer;
        private int observedMarks;
        private readonly List<(Vector2 Point, float Born, int Seed)> impacts = new();
        private void ObserveImpacts()
        {
            if (observedMarks > marks.Count) { observedMarks = 0; impacts.Clear(); }
            while (observedMarks < marks.Count)
            {
                impacts.Add((marks[observedMarks].World - WorldCentre, (float)Timing.TotalTime, observedMarks));
                observedMarks++;
            }
            impacts.RemoveAll(p => Timing.TotalTime - p.Born > 0.75);
        }
        private readonly Dictionary<string, List<ParticleEmitter>> heldEmitters = new();
        internal static bool Visible => Fields.Exists(f => f.remaining > 0 || f.fragments > 0);
        private void DrawHeldParticles(float dt)
        {
            particleTimer -= dt;
            if (particleTimer > 0) return;
            particleTimer = 0.035f;
            foreach (var mark in marks)
            {
                if (!heldEmitters.TryGetValue(mark.Prefab, out var emitters))
                {
                    emitters = new List<ParticleEmitter>();
                    var prefab = ItemPrefab.Find(null, mark.Prefab.ToIdentifier());
                    if (prefab != null)
                        foreach (var component in prefab.ConfigElement.Elements())
                            if (component.Name.LocalName.Equals("Projectile", StringComparison.OrdinalIgnoreCase))
                                foreach (var element in component.Elements())
                                    if (element.Name.LocalName.Equals("ParticleEmitter", StringComparison.OrdinalIgnoreCase))
                                        emitters.Add(new ParticleEmitter(element));
                    heldEmitters[mark.Prefab] = emitters;
                }
                Vector2 end = mark.World, start = end - mark.Direction * 22;
                float angle = -(float)Math.Atan2(mark.Direction.Y, mark.Direction.X);
                foreach (var emitter in emitters)
                    emitter.Emit(0.035f, end, null, angle, angle, 1f, 1f, 1f,
                        emitter.Prefab.Properties.ColorMultiplier, null, false, Tuple.Create(start, end));
            }
        }
#endif
        private readonly record struct Request(byte Mode, Vector2 Point) : IEventData;
        private bool Authority => GameMain.NetworkMember?.IsClient != true;
        private Vector2 WorldCentre => ZeroActive && caster?.Removed == false ? caster.WorldPosition : centre + (anchor?.Position ?? Vector2.Zero);
        private float CurrentRadius => ConvertUnits.ToDisplayUnits(Radius) * MathHelper.SmoothStep(0, 1, Math.Min(1, age / 0.18f));
        internal bool Contains(Vector2 world, bool fullRadius = false)
        {
            float radius = fullRadius ? ConvertUnits.ToDisplayUnits(Radius) : CurrentRadius;
            return remaining > 0 && Vector2.DistanceSquared(world, WorldCentre) <= radius * radius;
        }
        internal static bool KeepsAny(Vector2 world)
        {
            foreach (var field in Fields)
                if (!field.Item.Removed && field.anchor?.Removed != true && field.remaining > 0
                    && Vector2.DistanceSquared(world, field.WorldCentre) <= (field.CurrentRadius + 0.5f) * (field.CurrentRadius + 0.5f)) return true;
            return false;
        }
        internal static bool Boundary(Vector2 from, Vector2 to, out Vector2 point)
        {
            point = default; float nearest = float.MaxValue; bool found = false;
            foreach (var field in Fields)
                if (!field.Item.Removed && field.anchor?.Removed != true && field.Entry(from, to, out var hit))
                {
                    float distance = Vector2.DistanceSquared(from, hit);
                    if (distance < nearest) { nearest = distance; point = hit; found = true; }
                }
            return found;
        }
        public ChrononStasis(Item item, ContentXElement element) : base(item, element)
        { IsActive = true; Fields.Add(this); }

        private bool Start(Character c, bool freeze, Vector2 point, bool zero = false)
        {
            if (!Authority || remaining > 0 || (!zero && fragments > 0) || c == null || c.Removed || c.IsDead
                || c.IsIncapacitated || ChrononFreeze.Frozen(c) || !c.AllowInput || Item.Condition <= 0
                || c.Inventory?.GetItemInLimbSlot(InvSlotType.Bag) != Item) return false;
            if (!float.IsFinite(point.X) || !float.IsFinite(point.Y)) return false;
            if (zero && ZeroModule?.Ready != true) return false;
            caster = c; freezeActive = freeze || zero; zeroActive = zero;
            if (zero) { runningModule = ZeroModule; runningModule.Field = this; }
            anchor = freeze ? (Hull.FindHull(point)?.Submarine ?? c.Submarine) : c.Submarine;
            centre = (freeze ? point : c.WorldPosition) - (anchor?.Position ?? Vector2.Zero);
            remaining = Duration; age = 0; fragments = 0; marks.Clear(); shots.Clear();
#if CLIENT
            observedMarks = 0; impacts.Clear();
#endif
#if CLIENT
            if (!zero) SonicRefraction.AddStasis(WorldCentre, ConvertUnits.ToDisplayUnits(Radius), Duration, freezeActive);
#endif
            Sync();
            return true;
        }
        internal void Sync()
        {
#if SERVER
            Item.CreateServerEvent(this);
#endif
        }
        private bool projectilesDirty;
        private float projectileSyncTimer;
        internal void ProjectilesChanged() => projectilesDirty = true;
        public override void Update(float deltaTime, Camera cam)
        {
            // One snapshot for the whole field, not one growing snapshot per intercepted round.
            projectileSyncTimer = Math.Max(0, projectileSyncTimer - deltaTime);
            if (projectilesDirty && projectileSyncTimer == 0)
            {
                projectilesDirty = false; projectileSyncTimer = 0.1f; Sync();
            }
            if (Authority) UpdateAI(deltaTime);
#if CLIENT
            if (SkillWheel.InputBlocked) { targeting = false; qHeld = false; }
            bool freezeDown = SkillWheel.QDown(Item, "stasis");
            bool zeroDown = SkillWheel.QDown(Item, "timezero");
            bool down = freezeDown || zeroDown || SkillWheel.QDown(Item, "timeshield");
            var user = Character.Controlled;
            bool usable = GUI.KeyboardDispatcher.Subscriber == null && user != null && !user.IsDead
                && user.AllowInput && !user.IsIncapacitated && !ChrononFreeze.Frozen(user) && Item.Condition > 0
                && user.Inventory?.GetItemInLimbSlot(InvSlotType.Bag) == Item;
            if (!usable || remaining > 0 || fragments > 0) targeting = false;
            if (usable && down && !qHeld && zeroDown)
            {
                if (Authority) ToggleZero(user);
                else Item.CreateClientEvent(this, new Request(2, user.WorldPosition));
            }
            else if (usable && down && !qHeld && remaining <= 0 && fragments <= 0)
            {
                if (freezeDown) targeting = true;
                else if (Authority) Start(user, false, user.WorldPosition);
                else Item.CreateClientEvent(this, new Request(0, user.WorldPosition));
            }
            if (targeting)
            {
                targetPoint = user.CursorWorldPosition;
                SonicRefraction.PreviewStasis(targetPoint, ConvertUnits.ToDisplayUnits(Radius));
                if (!down && qHeld)
                {
                    targeting = false;
                    if (Authority) Start(user, true, targetPoint);
                    else Item.CreateClientEvent(this, new Request(1, targetPoint));
                }
            }
            qHeld = down;
#endif
            fragments = Math.Max(0, fragments - deltaTime);
            if (ZeroActive)
            {
                if (Authority && (caster == null || caster.Removed || caster.IsDead || caster.IsIncapacitated
                    || Item.Condition <= 0 || caster.Inventory?.GetItemInLimbSlot(InvSlotType.Bag) != Item
                    || runningModule != ZeroModule || runningModule?.Ready != true)) StopZero();
                else if (caster?.Removed == false)
                {
                    anchor = caster?.Submarine;
                    centre = WorldCentre - (anchor?.Position ?? Vector2.Zero);
                    if (Authority) ReleaseOutside();
#if CLIENT
                    SonicRefraction.UpdateTimeZero(Item.ID, WorldCentre, ConvertUnits.ToDisplayUnits(Radius), age, deltaTime);
#endif
                }
            }
            if (remaining <= 0) return;
            #if CLIENT
            DrawHeldParticles(deltaTime);
#endif
            age += deltaTime;
            if (!zeroActive) remaining = Math.Max(0, remaining - deltaTime);
            if (remaining == 0)
            {
                fragments = 0.45f;
                if (Authority) { Release(); Sync(); }
            }
        }
        private void ToggleZero(Character user)
        {
            if (user?.Inventory?.GetItemInLimbSlot(InvSlotType.Bag) != Item) return;
            if (ZeroActive) { if (user == caster) StopZero(); }
            else Start(user, false, user.WorldPosition, true);
        }
        internal void StopZero()
        {
            if (!zeroActive) return;
            centre = WorldCentre - (anchor?.Position ?? Vector2.Zero);
            zeroActive = false; remaining = 0; fragments = 0.45f;
            runningModule?.Stop(); runningModule = null;
            if (Authority) Release();
#if CLIENT
            SonicRefraction.EndTimeZero(Item.ID);
#endif
            Sync();
        }
        private void ReleaseOutside()
        {
            bool changed = false;
            float radius = CurrentRadius;
            for (int i = shots.Count - 1; i >= 0; i--)
            {
                // Half a display unit of hysteresis prevents float jitter from replaying edge-held rays.
                if (Vector2.DistanceSquared(marks[i].World, WorldCentre) <= (radius + 0.5f) * (radius + 0.5f)) continue;
                var mark = marks[i]; var shot = shots[i];
                if (TryAdvance(shot.StasisQuery, mark.World, mark.Direction, mark.Sub, out var next))
                {
                    shot.Point = next - (mark.Sub?.Position ?? Vector2.Zero);
                    marks[i] = new Mark(shot.Point, mark.Direction, mark.Prefab, mark.Sub);
                }
                else ReleaseAt(i);
                changed = true;
            }
            if (changed) ProjectilesChanged();
        }
        public override void UpdateBroken(float deltaTime, Camera cam) => Update(deltaTime, cam);
        internal static bool TryAdvance(Projectile query, Vector2 start, Vector2 direction, Submarine sub, out Vector2 next)
        {
            next = default;
            if (query == null || direction.LengthSquared() < 0.0001f || query.Item.Submarine != sub) return false;
            if (!Boundary(start, start + Vector2.Normalize(direction) * 50000f, out next)) return false;
            var offset = sub?.Position ?? Vector2.Zero;
            var from = ConvertUnits.ToSimUnits(start - offset);
            var to = ConvertUnits.ToSimUnits(next - offset);
            if (Vector2.DistanceSquared(from, to) < 0.000001f) return true;
            foreach (var hit in RayQuery(query, from, to, sub))
                if (BlocksFieldBoundary(query, hit)) return false;
            // Submarine and exterior bodies use distinct coordinate spaces.
            if (sub != null)
                foreach (var hit in RayQuery(query, ConvertUnits.ToSimUnits(start), ConvertUnits.ToSimUnits(next), null))
                    if (BlocksFieldBoundary(query, hit)) return false;
            return true;
        }
        // Every ray originating inside is stopped, including the caster's own shots.
        private bool Entry(Vector2 start, Vector2 end, out Vector2 point)
        {
            point = default;
            Vector2 delta = end - start, offset = start - WorldCentre;
            double radius = CurrentRadius;
            double a = (double)delta.X * delta.X + (double)delta.Y * delta.Y;
            double c = (double)offset.X * offset.X + (double)offset.Y * offset.Y - radius * radius;
            if (remaining <= 0 || radius < 1) return false;
            if (c <= 0) { point = start; return true; }
            if (a < 0.001) return false;
            double b = (double)offset.X * delta.X + (double)offset.Y * delta.Y, disc = b * b - a * c;
            if (b >= 0 || disc < 0) return false;
            // Stable near root: long hitscan rays otherwise lose precision at the circle edge.
            double t = Math.Max(0, c / (-b + Math.Sqrt(disc)));
            if (t < 0 || t > 1) return false;
            point = new Vector2((float)(start.X + delta.X * t), (float)(start.Y + delta.Y * t));
            return true;
        }
        internal static bool Intercept(Projectile projectile, Vector2 start, Vector2 end, Vector2 velocity)
        {
            if (projectile.Item.Removed) return false;
            if (!projectile.Hitscan && !ChrononPhysicalStasis.Flying(projectile)) return false;
            ChrononStasis field = null; Vector2 point = default; float best = float.MaxValue;
            foreach (var candidate in Fields)
            {
                if (candidate.Item.Removed || candidate.anchor?.Removed == true) continue;
                bool crossed = candidate.Entry(start, end, out var hit);
                if (!crossed) continue;
                float d = Vector2.DistanceSquared(start, hit);
                if (d < best) { best = d; field = candidate; point = hit; }
            }
            if (VortexShieldPack.Intercept(projectile, start, end, velocity, best)) return true;
            if (field == null) return false;
            // Let native hits before the boundary resolve first; never catch through walls.
            Vector2 localStart = ConvertUnits.ToSimUnits(start - (projectile.Item.Submarine?.Position ?? Vector2.Zero));
            Vector2 localEnd = ConvertUnits.ToSimUnits(point - (projectile.Item.Submarine?.Position ?? Vector2.Zero));
            if (Vector2.DistanceSquared(localStart, localEnd) > 0.000001f)
                foreach (var hit in projectile.DoRayCast(localStart, localEnd, projectile.Item.Submarine))
                {
                    if (BlocksFieldBoundary(projectile, hit.Fixture)) return false;
                }
            Vector2 travel = velocity.LengthSquared() > 0.0001f ? velocity : end - start;
            var dir = travel.LengthSquared() > 0.0001f ? Vector2.Normalize(travel) : Vector2.UnitX;
            if (!projectile.Hitscan)
            {
                ChrononPhysicalStasis.Capture(field, projectile, point, velocity);
                return true;
            }
#if CLIENT
            // DoHitscan is skipped: explicitly retain its native truncated launch visuals.
            if (projectile.Hitscan && Vector2.DistanceSquared(start, point) > 0.001f) projectile.LaunchProjSpecific(start, point);
            // Use resolved emitters, including inherited variant configuration.
            string prefabId = projectile.Item.Prefab.Identifier.Value;
            if (!field.heldEmitters.TryGetValue(prefabId, out var cachedEmitters) || cachedEmitters.Count == 0)
            {
                var emitters = new List<ParticleEmitter>();
                foreach (var emitter in projectile.particleEmitters)
                    emitters.Add(new ParticleEmitter(emitter.Prefab));
                field.heldEmitters[prefabId] = emitters;
            }
#endif
            if (GameMain.NetworkMember?.IsClient == true)
            {
                // Visual prediction only. The server records payloads and removes/spawns items.
                projectile.Item.body.Enabled = false;
                projectile.IsActive = false;
                return true;
            }
            var shotSub = projectile.Item.Submarine;
            Vector2 storedPoint = point - (shotSub?.Position ?? Vector2.Zero);
            var stored = StoredProjectile.Capture(projectile, storedPoint, dir, velocity);
            stored.StasisQuery = projectile;
            field.shots.Add(stored);
            field.marks.Add(new Mark(storedPoint, dir, projectile.Item.Prefab.Identifier.Value, shotSub));
            projectile.Item.body.Enabled = false;
            projectile.IsActive = false;
            Entity.Spawner.AddItemToRemoveQueue(projectile.Item);
            field.ProjectilesChanged();
            return true;
        }
        private static readonly System.Reflection.MethodInfo RayMethod = AccessTools.Method(typeof(Projectile), "DoRayCast");
        private static readonly System.Reflection.FieldInfo RayFixture = AccessTools.Field(AccessTools.Inner(typeof(Projectile), "HitscanResult"), "Fixture");
        private static IEnumerable<Fixture> RayQuery(Projectile p, Vector2 start, Vector2 end, Submarine sub)
        {
            foreach (var hit in (System.Collections.IEnumerable)RayMethod.Invoke(p, new object[] { start, end, sub }))
                yield return (Fixture)RayFixture.GetValue(hit);
        }
        private static readonly Func<Projectile, Fixture, bool> IgnoreFixture = AccessTools.MethodDelegate<Func<Projectile, Fixture, bool>>(
            AccessTools.Method(typeof(Projectile), "ShouldIgnoreCharacterFixture"));
        private static readonly Func<Projectile, Character, bool> IgnoreCharacter = AccessTools.MethodDelegate<Func<Projectile, Character, bool>>(
            AccessTools.Method(typeof(Projectile), "ShouldIgnoreCharacterCollision"));
        private static readonly AccessTools.FieldRef<Projectile, HashSet<Body>> HitBodies = AccessTools.FieldRefAccess<Projectile, HashSet<Body>>("hits");
        internal static bool BlocksFieldBoundary(Projectile projectile, Fixture fixture)
        {
            if (fixture == null || fixture.IsSensor || projectile.IgnoredBodies?.Contains(fixture.Body) == true
                || IgnoreFixture(projectile, fixture) || HitBodies(projectile).Contains(fixture.Body)) return false;
            if (fixture.Body.UserData is Limb limb && (limb.IsSevered || limb.character == null
                || limb.character.Removed || IgnoreCharacter(projectile, limb.character))) return false;
            return fixture.Body.UserData is not Submarine;
        }
        private void Release()
        {
            for (int i = shots.Count - 1; i >= 0; i--) ReleaseAt(i);
        }
        private void ReleaseAt(int index)
        {
            var shot = shots[index]; var mark = marks[index];
            // Never advance a released ray across the moving boundary before testing interception.
            shot.Spawn(mark.World, mark.Sub?.Removed == false ? mark.Sub : null);
            shots.RemoveAt(index); marks.RemoveAt(index);
        }
        protected override void RemoveComponentSpecific()
        {
#if CLIENT
            SonicRefraction.CancelNPCStasisPreview(Item.ID);
            SonicRefraction.EndTimeZero(Item.ID);
#endif
            if (zeroActive) StopZero();
            remaining = 0;
            if (Authority && shots.Count > 0 && GameMain.GameSession != null) Release();
            Fields.Remove(this);
            base.RemoveComponentSpecific();
        }
#if SERVER
        public void ServerEventRead(IReadMessage msg, Client client)
        {
            byte mode = msg.ReadByte();
            var point = new Vector2(msg.ReadSingle(), msg.ReadSingle());
            if (mode == 3)
            {
                if (client?.Character?.Inventory?.GetItemInLimbSlot(InvSlotType.Bag) == Item
                    && point.X >= 0 && point.X <= 2 && point.X == MathF.Floor(point.X)) SelectedSkill = (int)point.X;
            }
            else if (mode == 2) ToggleZero(client?.Character);
            else if (mode < 2) Start(client?.Character, mode == 1, point);
        }
        public void ServerEventWrite(IWriteMessage msg, Client client, NetEntityEvent.IData extraData = null)
        {
            msg.WriteSingle(remaining); msg.WriteSingle(age); msg.WriteUInt16(anchor?.ID ?? 0);
            msg.WriteBoolean(freezeActive); msg.WriteBoolean(zeroActive); msg.WriteUInt16(caster?.ID ?? 0);
            WriteAI(msg);
            msg.WriteSingle(centre.X); msg.WriteSingle(centre.Y);
            msg.WriteInt32(marks.Count);
            foreach (var m in marks)
            { msg.WriteSingle(m.Point.X); msg.WriteSingle(m.Point.Y); msg.WriteSingle(m.Direction.X); msg.WriteSingle(m.Direction.Y); msg.WriteString(m.Prefab); msg.WriteUInt16(m.Sub?.ID ?? 0); }
            ChrononPhysicalStasis.Write(this, msg);
        }
#endif
#if CLIENT
        public override void DrawHUD(SpriteBatch spriteBatch, Character character)
        {
            if (character != Character.Controlled || character?.Inventory?.GetItemInLimbSlot(InvSlotType.Bag) != Item
                || ZeroModule is not DrifterModule module) return;
            string status = module.Exhausted ? "耗尽 · 回满后解锁" : ZeroActive ? "开启 · Q关闭" : "待机";
            GUI.DrawString(spriteBatch, new Vector2(40, 205), $"零状态 {module.Charge:0.0}/60 · {status}",
                module.Exhausted ? Color.Orange : Color.LightCyan);
        }
        public void ClientEventWrite(IWriteMessage msg, NetEntityEvent.IData extraData = null)
        {
            var request = extraData is Item.ComponentStateEventData data && data.ComponentData is Request r ? r : new Request(0, Item.WorldPosition);
            msg.WriteByte(request.Mode); msg.WriteSingle(request.Point.X); msg.WriteSingle(request.Point.Y);
        }
        public void ClientEventRead(IReadMessage msg, float sendingTime)
        {
            bool active = remaining > 0;
            remaining = msg.ReadSingle(); age = msg.ReadSingle();
            anchor = Entity.FindEntityByID(msg.ReadUInt16()) as Submarine;
            bool wasZero = zeroActive;
            freezeActive = msg.ReadBoolean(); zeroActive = msg.ReadBoolean(); caster = Entity.FindEntityByID(msg.ReadUInt16()) as Character;
            if (wasZero && !zeroActive) SonicRefraction.EndTimeZero(Item.ID);
            ReadAI(msg);
            centre = new Vector2(msg.ReadSingle(), msg.ReadSingle());
            int count = msg.ReadInt32();
            if (!active && remaining > 0) { observedMarks = 0; impacts.Clear(); }
            marks.Clear();
            for (int i = 0; i < count; i++) marks.Add(new Mark(new Vector2(msg.ReadSingle(), msg.ReadSingle()), new Vector2(msg.ReadSingle(), msg.ReadSingle()), msg.ReadString(), Entity.FindEntityByID(msg.ReadUInt16()) as Submarine));
            ChrononPhysicalStasis.Read(this, msg);
            if (!active && remaining > 0 && !zeroActive) SonicRefraction.AddStasis(WorldCentre, ConvertUnits.ToDisplayUnits(Radius), remaining, freezeActive);
            if (active && remaining <= 0) fragments = 0.45f;
        }
        internal static void DrawAll(SpriteBatch batch, Camera camera)
        {
            foreach (var field in Fields)
            {
                if (field.remaining <= 0 && field.fragments <= 0) continue;
                Vector2 centre = field.centre + (field.anchor?.DrawPosition ?? Vector2.Zero);
                float fade = field.remaining > 0 ? 1 : field.fragments / 0.45f;
                float radius = field.CurrentRadius + (1 - fade) * 55;
                field.ObserveImpacts();
                // Live fragments slide in both directions around the surface; they are not stored shots.
                foreach (var impact in field.impacts)
                {
                    float elapsed = (float)Timing.TotalTime - impact.Born;
                    DrawImpactFragments(batch, camera, centre, impact.Point, elapsed, impact.Seed, fade);
                }
            }
        }
        internal static void DrawImpactFragments(SpriteBatch batch, Camera camera, Vector2 centre,
            Vector2 point, float elapsed, int impactSeed, float fade = 1)
        {
            float baseAngle = (float)Math.Atan2(point.Y, point.X);
            float surfaceRadius = point.Length();
            for (int i = 0; i < 18; i++)
            {
                float seed = i * 2.39996f + impactSeed * 1.73f;
                float life = 0.35f + 0.35f * (0.5f + 0.5f * (float)Math.Sin(seed * 3));
                if (elapsed >= life) continue;
                float speed = (i % 2 == 0 ? 1 : -1) * (0.65f + 0.7f * (0.5f + 0.5f * (float)Math.Cos(seed)));
                Vector2 At(float time)
                {
                    float angle = baseAngle + speed * time;
                    float r = surfaceRadius + (float)Math.Sin(seed + time * 17) * 6 * time / life
                        + (i % 4 == 0 ? time * 35 : -time * 9);
                    return centre + new Vector2((float)Math.Cos(angle), (float)Math.Sin(angle)) * r;
                }
                Vector2 head = camera.WorldToScreen(At(elapsed));
                Vector2 tail = camera.WorldToScreen(At(Math.Max(0, elapsed - 0.025f - 0.018f * (i % 3))));
                float alpha = (1 - elapsed / life) * fade;
                GUI.DrawLine(batch, tail, head, new Color(255, 157, 65) * (alpha * 0.22f), width: 4 * camera.Zoom);
                GUI.DrawLine(batch, tail, head, Color.Lerp(new Color(255, 246, 210), new Color(244, 125, 38), elapsed / life) * alpha,
                    width: (i % 3 == 0 ? 1.6f : 0.8f) * camera.Zoom);
            }
        }
#endif
    }

    public sealed class ChrononStasisPlugin : IAssemblyPlugin
    {
        private Harmony harmony;
        private sealed class Track
        {
            internal Vector2 Position;
            internal Submarine Sub;
            internal Vector2 World => Position + (Sub?.Position ?? Vector2.Zero);
            internal void Sample(Item item) { Sub = item.Submarine; Position = item.WorldPosition - (Sub?.Position ?? Vector2.Zero); }
        }
        private static ConditionalWeakTable<Projectile, Track> tracks = new();
        public void Initialize()
        {
            harmony = new Harmony("aic.chronon.stasis");
#if CLIENT
            harmony.Patch(AccessTools.Method(typeof(Projectile), "LaunchProjSpecific"),
                prefix: new HarmonyMethod(typeof(VortexShieldPack), nameof(VortexShieldPack.ReplayVisual)));
#endif
            ChrononFreeze.Install(harmony);
            harmony.Patch(AccessTools.Method(typeof(CharacterHealth), "ApplyDamage"),
                postfix: new HarmonyMethod(typeof(ChrononStasis), nameof(ChrononStasis.AIDamaged)));
            harmony.Patch(AccessTools.Method(typeof(Projectile), "DoHitscan"), prefix: new HarmonyMethod(typeof(ChrononStasisPlugin), nameof(Hitscan)) { priority = Priority.First });
            harmony.Patch(AccessTools.Method(typeof(Projectile), "Update"), prefix: new HarmonyMethod(typeof(ChrononStasisPlugin), nameof(Physical)) { priority = Priority.First });
            harmony.Patch(AccessTools.Method(typeof(Projectile), "Launch"), postfix: new HarmonyMethod(typeof(ChrononStasisPlugin), nameof(Launched)));
            harmony.Patch(AccessTools.Method(typeof(Projectile), "OnProjectileCollision"),
                prefix: new HarmonyMethod(typeof(ChrononStasisPlugin), nameof(Collision)) { priority = Priority.First });
            harmony.Patch(AccessTools.Method(typeof(FarseerPhysics.Dynamics.World), "Step", new[] { typeof(float) }),
                prefix: new HarmonyMethod(typeof(ChrononPhysicalStasis), nameof(ChrononPhysicalStasis.Step)),
                postfix: new HarmonyMethod(typeof(ChrononPhysicalStasis), nameof(ChrononPhysicalStasis.AfterStep)));
        }
        private static void Launched(Projectile __instance)
        {
            ResetTrack(__instance);
        }
        internal static void ResetTrack(Projectile projectile)
            => tracks.GetValue(projectile, _ => new Track()).Sample(projectile.Item);
        private static bool Hitscan(Projectile __instance, Vector2 dir)
        {
            Vector2 start = __instance.Item.WorldPosition;
            return !ChrononStasis.Intercept(__instance, start, start + dir * Math.Min(__instance.HitScanMaxRange, 50000f), Vector2.Zero);
        }
        private static bool Physical(Projectile __instance, float deltaTime)
        {
            if (ChrononPhysicalStasis.Frozen(__instance.Item) || VortexShieldPack.Frozen(__instance.Item)) return false;
            if (!ChrononPhysicalStasis.Flying(__instance)) return true;
            var body = __instance.Item.body;
            Vector2 velocity = body.LinearVelocity;
            Vector2 current = __instance.Item.WorldPosition;
            var track = tracks.GetValue(__instance, _ => { var t = new Track(); t.Sample(__instance.Item); return t; });
            Vector2 start = track.World;
            track.Sample(__instance.Item);
            return !ChrononStasis.Intercept(__instance, start, current + ConvertUnits.ToDisplayUnits(velocity * deltaTime), velocity);
        }
        private static bool Collision(Projectile __instance, ref bool __result)
        {
            if (ChrononPhysicalStasis.Frozen(__instance.Item) || VortexShieldPack.Frozen(__instance.Item)) { __result = false; return false; }
            if (!ChrononPhysicalStasis.Flying(__instance)) return true;
            if (__instance.Item.IsInRemoveQueue) { __result = false; return false; }
            if (!tracks.TryGetValue(__instance, out var track)) return true;
            if (!ChrononStasis.Intercept(__instance, track.World, __instance.Item.WorldPosition,
                __instance.Item.body.LinearVelocity)) return true;
            __result = false; return false;
        }
        public void PreInitPatching() { }
        public void OnLoadCompleted() { }
        public void Dispose() { VortexShieldPack.Clear(); ChrononFreeze.Clear(); ChrononPhysicalStasis.Clear(); harmony?.UnpatchSelf(); ChrononStasis.Fields.Clear(); tracks = new(); }
    }
}






