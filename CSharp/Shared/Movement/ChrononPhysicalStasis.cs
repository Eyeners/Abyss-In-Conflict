using System.Collections.Generic;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    // Preserve the original item and its rope/joints. Only airborne, active projectiles enter here.
    internal static class ChrononPhysicalStasis
    {
        private sealed class Held
        {
            internal ChrononStasis Field;
            internal Projectile Projectile;
            internal Submarine Sub;
            internal Vector2 Position, Velocity;
            internal float Rotation, Spin;
            internal BodyType Type;
            internal Category Collisions;
            internal Vector2 World => ConvertUnits.ToDisplayUnits(Position) + (Sub?.Position ?? Vector2.Zero);
        }
        private static readonly Dictionary<Item, Held> held = new();
        private static readonly List<Item> release = new();
        internal static bool Any => held.Count > 0;
        internal static bool Frozen(Item item) => item != null && held.ContainsKey(item);
        internal static bool Flying(Projectile p) => p != null && !p.Hitscan && p.ProjectileActive
            && !p.IsStuckToTarget && p.Item.ParentInventory == null && !p.Item.Removed && !p.Item.IsInRemoveQueue
            && p.Item.body?.Enabled == true && !Frozen(p.Item) && !VortexShieldPack.Frozen(p.Item);
        internal static void Capture(ChrononStasis field, Projectile p, Vector2 point, Vector2 velocity)
        {
            if (held.ContainsKey(p.Item)) return;
            var body = p.Item.body;
            var state = new Held { Field = field, Projectile = p, Sub = p.Item.Submarine,
                Position = ConvertUnits.ToSimUnits(point - (p.Item.Submarine?.Position ?? Vector2.Zero)),
                Velocity = velocity, Rotation = body.Rotation, Spin = body.AngularVelocity,
                Type = body.BodyType, Collisions = body.CollidesWith };
            // Collision callbacks run while World is locked. Register immediately so subsequent
            // contacts are rejected, but defer all body/fixture mutation until Step has returned.
            held.Add(p.Item, state);
            if (GameMain.World?.IsLocked != true) Hold(state);
            field.ProjectilesChanged();
        }
        private static void Hold(Held state)
        {
            var body = state.Projectile.Item.body;
            if (body == null || body.Removed || GameMain.World?.IsLocked == true) return;
            if (body.BodyType == BodyType.Kinematic && body.CollidesWith == Category.None
                && body.SimPosition == state.Position && body.Rotation == state.Rotation
                && body.LinearVelocity == Vector2.Zero && body.AngularVelocity == 0) return;
            if (body.BodyType != BodyType.Kinematic) body.BodyType = BodyType.Kinematic;
            if (body.CollidesWith != Category.None) body.CollidesWith = Category.None;
            if (body.SimPosition != state.Position || body.Rotation != state.Rotation)
                body.SetTransform(state.Position, state.Rotation, true);
            body.LinearVelocity = Vector2.Zero; body.AngularVelocity = 0;
            body.FarseerBody.ResetDynamics();
        }
        private static void Release(Item item)
        {
            if (!held.Remove(item, out var state)) return;
            var body = item.body;
            if (!item.Removed && body?.Removed == false)
            {
                body.BodyType = state.Type; body.CollidesWith = state.Collisions;
                if (item.ParentInventory == null)
                { body.LinearVelocity = state.Velocity; body.AngularVelocity = state.Spin; }
                ChrononStasisPlugin.ResetTrack(state.Projectile);
            }
            if (GameMain.NetworkMember?.IsClient != true && !state.Field.Item.Removed) state.Field.ProjectilesChanged();
        }
        internal static void Step()
        {
            if (GameMain.World?.IsLocked == true) return;
            VortexShieldPack.PhysicsStep();
            if (held.Count == 0) return;
            release.Clear();
            foreach (var pair in held)
            {
                var state = pair.Value;
                if (pair.Key.Removed || pair.Key.ParentInventory != null || state.Sub?.Removed == true)
                { release.Add(pair.Key); continue; }
                if (!ChrononStasis.KeepsAny(state.World))
                {
                    if (!ChrononStasis.TryAdvance(state.Projectile, state.World, state.Velocity, state.Sub, out var next))
                    { release.Add(pair.Key); continue; }
                    state.Position = ConvertUnits.ToSimUnits(next - (state.Sub?.Position ?? Vector2.Zero));
                    state.Field.ProjectilesChanged();
                }
                Hold(state);
            }
            foreach (var item in release) Release(item);
            release.Clear();
        }
        // Capture during continuous collision detection must be committed before the next item update.
        internal static void AfterStep()
        {
            if (GameMain.World?.IsLocked == true) return;
            VortexShieldPack.PhysicsStep();
            foreach (var state in held.Values) Hold(state);
        }
        internal static void Clear()
        {
            foreach (var item in new List<Item>(held.Keys)) Release(item);
        }
#if SERVER
        internal static void Write(ChrononStasis field, IWriteMessage msg)
        {
            int count = 0; foreach (var state in held.Values) if (state.Field == field) count++;
            msg.WriteInt32(count);
            foreach (var pair in held)
            {
                var s = pair.Value; if (s.Field != field) continue;
                msg.WriteUInt16(pair.Key.ID); msg.WriteUInt16(s.Sub?.ID ?? 0);
                msg.WriteSingle(s.Position.X); msg.WriteSingle(s.Position.Y); msg.WriteSingle(s.Rotation);
                msg.WriteSingle(s.Velocity.X); msg.WriteSingle(s.Velocity.Y); msg.WriteSingle(s.Spin);
                msg.WriteByte((byte)s.Type); msg.WriteInt32((int)s.Collisions);
            }
        }
#endif
#if CLIENT
        internal static void Read(ChrononStasis field, IReadMessage msg)
        {
            var present = new HashSet<Item>();
            int count = msg.ReadInt32();
            for (int i = 0; i < count; i++)
            {
                var item = Entity.FindEntityByID(msg.ReadUInt16()) as Item;
                var sub = Entity.FindEntityByID(msg.ReadUInt16()) as Submarine;
                var position = new Vector2(msg.ReadSingle(), msg.ReadSingle()); float rotation = msg.ReadSingle();
                var velocity = new Vector2(msg.ReadSingle(), msg.ReadSingle()); float spin = msg.ReadSingle();
                var type = (BodyType)msg.ReadByte(); var collisions = (Category)msg.ReadInt32();
                var projectile = item?.GetComponent<Projectile>();
                if (projectile == null || item.Removed || item.body == null) continue;
                present.Add(item);
                var state = new Held { Field = field, Projectile = projectile, Sub = sub, Position = position,
                    Rotation = rotation, Velocity = velocity, Spin = spin, Type = type, Collisions = collisions };
                held[item] = state; Hold(state);
            }
            foreach (var item in new List<Item>(held.Keys))
                if (held[item].Field == field && !present.Contains(item)) Release(item);
        }
#endif
    }
}
