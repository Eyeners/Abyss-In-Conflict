using System;
using System.Collections.Generic;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    public sealed class OutpostPressureWave : ItemComponent, IServerSerializable
    {
        private static readonly Identifier Impact = "aic_pressure_wave_impact".ToIdentifier();
        private const int MaxFronts = 48;
        private const float PortalHalfAngle = 1.05f;
        private readonly float range, speed, peakOverpressure, waveImpulse;
        private sealed record FrontData(ushort HullId, Vector2 Origin, Vector2 Direction,
            float Reach, bool Echo, float InitialRadius, float Carry) : IEventData;
        private sealed class Front
        {
            internal FrontData Data;
            internal Hull Room;
            internal float Radius;
            internal float? FirstStep;
            internal List<WallHit> Reflections;
        }

        private readonly record struct WallHit(Vector2 Point, Vector2 Direction, float Distance);
        private readonly List<Front> fronts = new();
        private readonly HashSet<Gap> passed = new();
        private readonly Dictionary<Hull, float> oxygenDeadlines = new();
        private readonly Dictionary<Hull, List<Character>> charactersByRoom = new();
        private readonly List<List<Character>> roomCharacterLists = new();
        private readonly List<Character> waveCharacters = new();
        private float elapsed;
        private bool frontsComplete;
        private readonly HashSet<Character> primaryHits = new(), echoHits = new();
        private readonly Dictionary<Character, Vector2> previousPositions = new();
        private bool started, finished;
        private Character attacker;
        private Hull lastRoom;
        private Vector2 lastRoomPoint;

        public OutpostPressureWave(Item item, ContentXElement element) : base(item, element)
        {
            range = Math.Max(1f, element.GetAttributeFloat("waverange", 1000f));
            speed = Math.Max(1f, element.GetAttributeFloat("wavespeed", 1200f));
            peakOverpressure = Math.Max(0f, element.GetAttributeFloat("peakoverpressure", 100f));
            waveImpulse = Math.Max(0f, element.GetAttributeFloat("waveimpulse", 0f));
            IsActive = true;
        }

        private static bool Authority => GameMain.NetworkMember?.IsClient != true;
        public override void Update(float deltaTime, Camera cam)
        {
            if (finished || Item.Removed) return;
            if (!started)
            {
                if (!Authority || Item.ParentInventory != null) return;
                if (!Item.HasTag(Impact))
                {
                    lastRoom = Item.CurrentHull;
                    lastRoomPoint = Item.Position;
                    return;
                }
                StartImpact();
                if (!started) return;
            }
            elapsed += deltaTime;
            if (Authority && !DrainOxygen(deltaTime) && frontsComplete) { Finish(); return; }
            if (frontsComplete) return;
            if (Authority) RefreshCharactersByRoom();
            bool active = false;
            // Process new children after their parents, using only the distance left in this step.
            for (int i = 0; i < fronts.Count; i++)
            {
                var front = fronts[i];
                if (front.Room.Removed || front.Radius >= front.Data.Reach) continue;
                active = true;
                float previous = front.Radius;
                front.Radius = Math.Min(front.Data.Reach, previous + (front.FirstStep ?? speed * deltaTime));
                front.FirstStep = null;
                if (Authority)
                {
                    if (charactersByRoom.TryGetValue(front.Room, out var roomCharacters))
                        SweepCharacters(front, previous, roomCharacters);
                    if (!front.Data.Echo) Propagate(front, previous);
                }
#if CLIENT
                Draw(front);
#endif
            }
            if (Authority && active)
            {
                foreach (var character in waveCharacters) previousPositions[character] = character.Position;
            }
            if (!active)
            {
                frontsComplete = true;
                previousPositions.Clear();
                waveCharacters.Clear();
                charactersByRoom.Clear();
                foreach (var roomCharacters in roomCharacterLists) roomCharacters.Clear();
            }
        }

        private bool DrainOxygen(float deltaTime)
        {
            bool draining = false;
            foreach (var (room, until) in oxygenDeadlines)
            {
                float step = Math.Min(deltaTime, until - (elapsed - deltaTime));
                if (room.Removed || step <= 0f) continue;
                room.Oxygen -= 10000000f * step;
                draining = true;
            }
            return draining;
        }

        private void StartImpact()
        {
            var hull = Hull.FindHull(Item.WorldPosition, Item.CurrentHull);
            Vector2 world = Item.WorldPosition;
            // A hit on a boundary may leave the projectile centre just outside the room.
            if (hull == null && lastRoom?.Removed == false && lastRoom.Submarine != null)
            {
                Vector2 previous = lastRoomPoint + lastRoom.Submarine.Position;
                if (Vector2.DistanceSquared(previous, world) < 128 * 128 && previous.Y >= lastRoom.WorldSurface)
                {
                    hull = lastRoom;
                    world = previous;
                }
            }
            if (hull?.Submarine == null || hull.WaterVolume > 0 && world.Y < hull.WorldSurface)
            {
                StickyFragmentCharge.PlayEffect(this);
                Finish();
                return;
            }
            attacker = Item.GetComponent<Projectile>()?.Attacker;
            StickyFragmentCharge.PlayEffect(this, ActionType.OnSecondaryUse);
            StartFront(hull, world - hull.Submarine.Position, Vector2.Zero, range, false);
        }

        private void StartFront(Hull room, Vector2 origin, Vector2 direction, float reach, bool echo, float initialRadius = 0, float carry = -1)
        {
            if (fronts.Count >= MaxFronts || reach <= 1f) return;
            oxygenDeadlines.TryAdd(room, elapsed + 60f);
            var data = new FrontData(room.ID, origin, direction, reach, echo, initialRadius, carry);
            Add(room, data);
#if SERVER
            Item.CreateServerEvent(this, data);
#endif
        }

        private void Add(Hull room, FrontData data)
        {
            started = true;
            frontsComplete = false;
            if (Item.body != null) Item.body.Enabled = false;
            Item.HiddenInGame = true;
            fronts.Add(new Front { Data = data, Room = room, Radius = data.InitialRadius,
                FirstStep = data.Carry >= 0 ? data.Carry : null });
        }

        private static bool InSector(Front front, Vector2 delta)
            => front.Data.Direction == Vector2.Zero
                || Vector2.Dot(delta, front.Data.Direction) >= delta.Length() * MathF.Cos(PortalHalfAngle);

        private void RefreshCharactersByRoom()
        {
            foreach (var roomCharacters in roomCharacterLists) roomCharacters.Clear();
            charactersByRoom.Clear();
            waveCharacters.Clear();
            foreach (var character in Character.CharacterList)
            {
                if (character.Removed || character.Submarine != Item.Submarine) continue;
                waveCharacters.Add(character);
                Hull room = character.CurrentHull;
                if (room == null) continue;
                if (!charactersByRoom.TryGetValue(room, out var roomCharacters))
                {
                    int index = charactersByRoom.Count;
                    if (index == roomCharacterLists.Count) roomCharacterLists.Add(new List<Character>());
                    roomCharacters = roomCharacterLists[index];
                    charactersByRoom.Add(room, roomCharacters);
                }
                roomCharacters.Add(character);
            }
        }

        private void SweepCharacters(Front front, float previous, List<Character> roomCharacters)
        {
            var hit = front.Data.Echo ? echoHits : primaryHits;
            foreach (var c in roomCharacters)
            {
                if (c.IsDead || hit.Contains(c)) continue;
                Vector2 delta = c.Position - front.Data.Origin;
                float distance = delta.Length();
                float oldDistance = previousPositions.TryGetValue(c, out var old)
                    ? Vector2.Distance(old, front.Data.Origin) : distance;
                if (oldDistance < previous || distance > front.Radius || !InSector(front, delta)
                    || (front.Room.WaterVolume > 0 && c.WorldPosition.Y < front.Room.WorldSurface)) continue;
                float strength = (front.Data.Reach - distance) / range;
                if (strength <= 0) continue;
                hit.Add(c);
                var body = c.AnimController?.Collider;
                if (waveImpulse > 0 && body?.Enabled == true)
                {
                    Vector2 direction = distance > 0.001f ? delta / distance : front.Data.Direction;
                    if (direction == Vector2.Zero) direction = Vector2.UnitY;
                    body.ApplyLinearImpulse(direction * (waveImpulse * strength));
                }
                OutpostOverpressure.Apply(c, attacker, peakOverpressure * strength);
            }
        }

        private static bool Reached(Front front, float previous, Vector2 point, out float distance)
        {
            Vector2 delta = point - front.Data.Origin;
            distance = delta.Length();
            return distance >= previous && distance <= front.Radius && InSector(front, delta);
        }

        private void Propagate(Front front, float previous)
        {
            Hull room = front.Room;
            foreach (var gap in room.ConnectedGaps)
            {
                if (gap.Removed || passed.Contains(gap) || gap.Open <= 0f) continue;
                var next = gap.GetOtherLinkedHull(room);
                if (next == null || next.Removed || next.Submarine != room.Submarine) continue;
                // Enter a wide opening at its nearest point, not only when its centre is reached.
                Vector2 portal = gap.Position;
                float halfOpening = gap.Size * gap.Open * 0.5f;
                if (gap.IsHorizontal)
                    portal.Y += Math.Clamp(front.Data.Origin.Y - portal.Y, -halfOpening, halfOpening);
                else
                    portal.X += Math.Clamp(front.Data.Origin.X - portal.X, -halfOpening, halfOpening);
                if (!Reached(front, previous, portal, out float distance)
                    || (next.WaterVolume > 0 && portal.Y + next.Submarine.Position.Y < next.WorldSurface)) continue;
                passed.Add(gap);
                var axis = gap.IsHorizontal ? Vector2.UnitX : Vector2.UnitY;
                if (Vector2.Dot(next.Position - room.Position, axis) < 0) axis = -axis;
                // Joined hull rectangles with a full-width open seam share a wave centre.
                float low = gap.IsHorizontal ? Math.Max(room.Rect.Y - room.Rect.Height, next.Rect.Y - next.Rect.Height)
                    : Math.Max(room.Rect.X, next.Rect.X);
                float high = gap.IsHorizontal ? Math.Min(room.Rect.Y, next.Rect.Y) : Math.Min(room.Rect.Right, next.Rect.Right);
                float center = gap.IsHorizontal ? gap.Position.Y : gap.Position.X;
                float carry = front.Radius - distance;
                if (gap.ConnectedDoor == null && high > low && center - halfOpening <= low + 2 && center + halfOpening >= high - 2)
                {
                    StartFront(next, front.Data.Origin, front.Data.Direction, front.Data.Reach, false, distance, carry);
                }
                else StartFront(next, portal, axis, front.Data.Reach - distance, false, carry: carry);
            }
            front.Reflections ??= FindReflectors(front);
            for (int i = front.Reflections.Count - 1; i >= 0; i--)
            {
                var hit = front.Reflections[i];
                if (hit.Distance > front.Radius) continue;
                front.Reflections.RemoveAt(i);
                if (room.WaterVolume > 0 && hit.Point.Y + room.Submarine.Position.Y < room.WorldSurface) continue;
                StartFront(room, hit.Point, hit.Direction, (front.Data.Reach - hit.Distance) * 0.5f,
                    true, carry: front.Radius - hit.Distance);
            }
        }

        private static List<WallHit> FindReflectors(Front front)
        {
            var nearest = new Dictionary<MapEntity, WallHit>();
            var data = front.Data;
            var room = front.Room;
            var rect = room.Rect;
            bool circle = data.Direction == Vector2.Zero;
            float half = circle ? MathHelper.Pi : PortalHalfAngle;
            float axis = MathF.Atan2(data.Direction.Y, data.Direction.X);
            int rays = circle ? 32 : 17;
            for (int i = 0; i < rays; i++)
            {
                float angle = axis - half + 2 * half * i / (circle ? rays : rays - 1);
                var direction = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
                float start = data.InitialRadius, end = data.Reach;
                if (!Clip(data.Origin.X, direction.X, rect.X - 2, rect.Right + 2, ref start, ref end)
                    || !Clip(data.Origin.Y, direction.Y, rect.Y - rect.Height - 2, rect.Y + 2, ref start, ref end)
                    || end - start < 0.1f) continue;
                // Hull edges may stop short of the physical wall. Do not probe through an open portal.
                Vector2 edge = data.Origin + direction * end;
                bool opening = false;
                foreach (var gap in room.ConnectedGaps)
                {
                    if (gap.Removed || gap.Open <= 0) continue;
                    Vector2 delta = edge - gap.Position;
                    float across = gap.IsHorizontal ? delta.X : delta.Y;
                    float along = gap.IsHorizontal ? delta.Y : delta.X;
                    if (Math.Abs(across) > (gap.IsHorizontal ? gap.Rect.Width : gap.Rect.Height) * 0.5f + 4 ||
                        Math.Abs(along) > gap.Size * gap.Open * 0.5f) continue;
                    opening = true;
                    break;
                }
                if (!opening) end = Math.Min(data.Reach, end + 24f);
                MapEntity surface = null;
                WallHit hit = default;
                GameMain.World.RayCast((fixture, point, normal, fraction) =>
                {
                    if (fixture.IsSensor || fixture.Body.UserData is not MapEntity entity || entity.Submarine != room.Submarine)
                        return -1;
                    if (!(entity is Structure { IsPlatform: false } || entity is Item door && door.GetComponent<Door>() != null))
                        return -1;
                    surface = entity;
                    hit = new WallHit(ConvertUnits.ToDisplayUnits(point), Vector2.Reflect(direction, normal),
                        start + fraction * (end - start));
                    return fraction;
                }, ConvertUnits.ToSimUnits(data.Origin + start * direction), ConvertUnits.ToSimUnits(data.Origin + end * direction));
                if (surface != null && (!nearest.TryGetValue(surface, out var other) || hit.Distance < other.Distance))
                    nearest[surface] = hit;
            }
            var hits = new List<WallHit>(nearest.Values);
            hits.Sort((a, b) => b.Distance.CompareTo(a.Distance));
            return hits;
        }

#if CLIENT
        private void Draw(Front front)
        {
            var room = front.Room;
            var offset = room.Submarine.Position;
            var anchor = new EffectAnchor(room.Submarine, offset);
            float strength = (front.Data.Reach - front.Radius) / range;
            bool circle = front.Data.Direction == Vector2.Zero;
            float half = circle ? MathHelper.Pi : PortalHalfAngle;
            float angle = MathF.Atan2(front.Data.Direction.Y, front.Data.Direction.X) - half;
            int segments = Math.Clamp((int)MathF.Ceiling(front.Radius * half * 2 / 24f), 8, 96);
            Vector2 Point(float a) => front.Data.Origin + front.Radius * new Vector2(MathF.Cos(a), MathF.Sin(a));
            Vector2 a = Point(angle);
            for (int i = 1; i <= segments; i++)
            {
                Vector2 b = Point(angle + half * 2 * i / segments);
                var r = room.Rect;
                float bottom = r.Y - r.Height;
                if (room.WaterVolume > 0) bottom = Math.Max(bottom, room.WorldSurface - offset.Y);
                float lo = 0, hi = 1;
                if (Clip(a.X, b.X - a.X, r.X, r.Right, ref lo, ref hi)
                    && Clip(a.Y, b.Y - a.Y, bottom, r.Y, ref lo, ref hi))
                    SonicRefraction.AddPressureFront(Vector2.Lerp(a, b, lo) + offset,
                        Vector2.Lerp(a, b, hi) + offset, strength, anchor);
                a = b;
            }
        }

#endif
        private static bool Clip(float p, float step, float min, float max, ref float lo, ref float hi)
        {
            if (Math.Abs(step) < 0.0001f) return p >= min && p <= max;
            float a = (min - p) / step, b = (max - p) / step;
            lo = Math.Max(lo, Math.Min(a, b));
            hi = Math.Min(hi, Math.Max(a, b));
            return hi > lo;
        }

#if CLIENT
        public void ClientEventRead(IReadMessage msg, float sendingTime)
        {
            if (!msg.ReadBoolean()) return;
            ushort id = msg.ReadUInt16();
            var data = new FrontData(id, new Vector2(msg.ReadSingle(), msg.ReadSingle()),
                new Vector2(msg.ReadSingle(), msg.ReadSingle()), msg.ReadSingle(), msg.ReadBoolean(), msg.ReadSingle(), msg.ReadSingle());
            if (Entity.FindEntityByID(id) is Hull room) Add(room, data);
        }
#endif
#if SERVER
        public void ServerEventWrite(IWriteMessage msg, Client client, NetEntityEvent.IData extraData = null)
        {
            var data = extraData is Item.ComponentStateEventData state ? state.ComponentData as FrontData : null;
            msg.WriteBoolean(data != null);
            if (data == null) return;
            msg.WriteUInt16(data.HullId);
            msg.WriteSingle(data.Origin.X); msg.WriteSingle(data.Origin.Y);
            msg.WriteSingle(data.Direction.X); msg.WriteSingle(data.Direction.Y);
            msg.WriteSingle(data.Reach); msg.WriteBoolean(data.Echo); msg.WriteSingle(data.InitialRadius); msg.WriteSingle(data.Carry);
        }
#endif
        private void Finish()
        {
            finished = true;
            IsActive = false;
            Entity.Spawner?.AddItemToRemoveQueue(Item);
        }
    }
}
