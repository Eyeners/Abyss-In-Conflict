using System;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics.Collision;
using FarseerPhysics.Common;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    // Physics-space surface basis. Up points away from the support; Right follows it.
    internal readonly struct SurfaceFrame
    {
        internal const byte Count = 12;
        internal readonly Vector2 Up, Right;
        internal readonly float Angle;
        private static readonly SurfaceFrame[] presets = CreatePresets();
        internal readonly byte Code;
        private static byte CodeFor(float angle)
        {
            int step = ((int)Math.Round(angle / (MathHelper.Pi / 6), MidpointRounding.AwayFromZero) + 12) % 12;
            // Keep the four original wire codes, then add the eight sloping directions.
            return step switch { 0 => 4, 3 => 2, 6 => 3, 9 => 1,
                1 => 5, 2 => 6, 4 => 7, 5 => 8, 7 => 9, 8 => 10, 10 => 11, _ => 12 };
        }
        internal SurfaceFrame(Vector2 normal)
        {
            Up = normal.LengthSquared() > 0.0001f ? Vector2.Normalize(normal) : Vector2.UnitY;
            Right = new Vector2(Up.Y, -Up.X);
            Angle = (float)Math.Atan2(-Up.X, Up.Y);
            Code = CodeFor(Angle);
        }
        internal static SurfaceFrame FromCode(byte code)
            => presets[code <= 4 ? (code == 0 ? 4 : code) : Math.Min(code, Count)];
        private static SurfaceFrame[] CreatePresets()
        {
            var result = new SurfaceFrame[Count + 1];
            for (byte code = 1; code <= Count; code++) result[code] = CreatePreset(code);
            return result;
        }
        private static SurfaceFrame CreatePreset(byte code)
        {
            if (code <= 4) return new(code switch
                { 1 => Vector2.UnitX, 2 => -Vector2.UnitX, 3 => -Vector2.UnitY, _ => Vector2.UnitY });
            int step = code switch { 5 => 1, 6 => 2, 7 => 4, 8 => 5, 9 => 7, 10 => 8, 11 => 10, _ => 11 };
            return FromAngle(step * MathHelper.Pi / 6);
        }
        internal static SurfaceFrame FromAngle(float angle) => new(new Vector2(-(float)Math.Sin(angle), (float)Math.Cos(angle)));
        internal static SurfaceFrame Nearest(Vector2 normal) => FromCode(new SurfaceFrame(normal).Code);
        // Retain a supported pose until its normal moves 5 degrees beyond the usual 15-degree boundary.
        internal static SurfaceFrame Select(Vector2 normal, SurfaceFrame? previous)
            => previous.HasValue && Vector2.Dot(normal, previous.Value.Up) >= 0.9396926f
                ? previous.Value : Nearest(normal);
        internal Vector2 World(Vector2 local) => Right * local.X + Up * local.Y;
        internal Vector2 Local(Vector2 world) => new(Vector2.Dot(world, Right), Vector2.Dot(world, Up));
        internal static float Wrap(float angle) => MathHelper.WrapAngle(angle);
    }

    internal readonly struct SurfaceContact
    {
        internal readonly Entity Wall;
        internal readonly Body Body;
        internal readonly Vector2 Point;
        internal readonly Vector2 Normal;
        internal readonly SurfaceFrame Frame;
        internal readonly float Distance;
        internal SurfaceContact(Entity wall, Body body, Vector2 point, Vector2 normal, float distance, SurfaceFrame? previous = null)
        { Wall = wall; Body = body; Point = point; Normal = normal; Frame = SurfaceFrame.Select(normal, previous); Distance = distance; }
    }

    internal static class SurfaceMotion
    {
        internal static readonly Vector2[] Normals = CreateNormals();
        private static Vector2[] CreateNormals()
        {
            var result = new Vector2[SurfaceFrame.Count];
            for (byte code = 1; code <= SurfaceFrame.Count; code++) result[code - 1] = SurfaceFrame.FromCode(code).Up;
            return result;
        }
        private const Category Solids = Physics.CollisionWall | Physics.CollisionItemBlocking | Physics.CollisionLevel | Physics.CollisionPlatform;
        internal static bool SupportAvailable(Entity entity, Body body, Submarine sub)
        {
            if (entity == null || entity.Removed || body?.Enabled != true) return false;
            if (entity is Structure structure) return structure.Submarine == sub && structure.HasBody && structure.StairDirection == Direction.None;
            if (entity is Item item && item.Submarine == sub && item.ParentInventory == null)
            {
                var door = item.GetComponent<Door>();
                return door != null && !door.IsOpen && !door.IsBroken && door.OpenState <= 0.01f;
            }
            return false;
        }
        internal static bool Simulate(Character c) => GameMain.NetworkMember?.IsClient != true || c == Character.Controlled;
        internal static float Extent(PhysicsBody body) => body.Height * 0.5f + body.Radius;
        internal static Vector2 Input(Character c) => new(
            (c.IsKeyDown(InputType.Right) ? 1 : 0) - (c.IsKeyDown(InputType.Left) ? 1 : 0),
            (c.IsKeyDown(InputType.Up) ? 1 : 0) - (c.IsKeyDown(InputType.Down) ? 1 : 0));

        internal static bool Probe(Character c, Vector2 normal, float reach, out SurfaceContact hit, Vector2 offset = default, SurfaceFrame? previous = null)
        {
            hit = default;
            var collider = c.AnimController?.Collider;
            if (collider == null) return false;
            Fixture nearest = null;
            Vector2 position = default, foundNormal = default;
            float closest = 1;
            GameMain.World.RayCast((fixture, p, n, fraction) =>
            {
                if (fixture.IsSensor || !fixture.Body.Enabled || fixture.CollidesWith == Category.None || fraction >= closest) return -1;
                if (fixture.Body.UserData is Structure wall)
                { if (!SupportAvailable(wall, fixture.Body, c.Submarine)) return -1; }
                else if (fixture.Body.UserData is Item item)
                { if (item.Removed || item.Submarine != c.Submarine || item.ParentInventory != null) return -1; }
                else return -1;
                nearest = fixture; position = p; foundNormal = n; closest = fraction;
                return fraction;
            }, collider.SimPosition + offset, collider.SimPosition + offset - normal * reach, Solids);
            if (nearest?.Body.UserData is not Entity support || !SupportAvailable(support, nearest.Body, c.Submarine)
                || SurfaceFrame.Select(foundNormal, previous).Code != new SurfaceFrame(normal).Code) return false;
            hit = new SurfaceContact(support, nearest.Body, position, foundNormal, closest * reach, previous);
            return true;
        }

        // The pose uses the nearest preset, while contact and velocity stay on the real physical plane.
        internal static Vector2 ProjectToSurface(Vector2 point, Vector2 surface, Vector2 normal, Vector2 along, float clearance = 0)
            => point + along * ((clearance - Vector2.Dot(point - surface, normal)) / Math.Max(0.9f, Vector2.Dot(along, normal)));
        internal static float SupportHeight(HumanoidAnimController a, Vector2 normal, SurfaceFrame frame)
        {
            float alignment = Math.Abs(Vector2.Dot(frame.Up, normal));
            return (a.Collider.Radius + a.Collider.Height * 0.5f * alignment + a.ColliderHeightFromFloor + 0.025f)
                / Math.Max(0.9f, alignment);
        }

        internal static bool Clear(Character c, Vector2 center, SurfaceFrame frame)
        {
            var body = c.AnimController.Collider.FarseerBody;
            var destination = new Transform(center, frame.Angle);
            foreach (var own in body.FixtureList)
            for (int a = 0; a < own.Shape.ChildCount; a++)
            {
                own.Shape.ComputeAABB(out var box, ref destination, a);
                foreach (var other in GameMain.World.QueryAABB(ref box))
                {
                    if (other.IsSensor || !other.Body.Enabled || other.CollidesWith == Category.None || (other.CollisionCategories & Solids) == 0) continue;
                    if (other.Body.UserData is Structure wall)
                    { if (wall.Submarine != c.Submarine || wall.Removed || wall.StairDirection != Direction.None) continue; }
                    else if (other.Body.UserData is Item item)
                    { if (item.Submarine != c.Submarine || item.ParentInventory != null || item.Removed) continue; }
                    else continue;
                    other.Body.GetTransform(out var transform);
                    for (int b = 0; b < other.Shape.ChildCount; b++)
                        if (Collision.TestOverlap(own.Shape, a, other.Shape, b, ref destination, ref transform)) return false;
                }
            }
            return true;
        }

        internal static void Bodies(HumanoidAnimController a, Action<PhysicsBody> change)
        {
            if (a.Collider?.Enabled == true) change(a.Collider);
            foreach (var limb in a.Limbs)
                if (!limb.Removed && !limb.IsSevered && limb.body?.Enabled == true && limb.body != a.Collider) change(limb.body);
        }

        internal static void AlignCollider(HumanoidAnimController a, SurfaceFrame frame)
        {
            if (Math.Abs(SurfaceFrame.Wrap(a.Collider.Rotation - frame.Angle)) > 0.001f)
                a.Collider.SetTransformIgnoreContacts(a.Collider.SimPosition, frame.Angle);
            a.Collider.AngularVelocity = 0;
            a.Collider.FarseerBody.FixedRotation = true;
            a.levitatingCollider = false;
        }

        internal static void Rotate(HumanoidAnimController a, SurfaceFrame previous, SurfaceFrame next, Vector2 center)
        {
            Vector2 origin = a.Collider.SimPosition;
            float angle = SurfaceFrame.Wrap(next.Angle - previous.Angle);
            foreach (var limb in a.Limbs)
            {
                if (limb.Removed || limb.IsSevered || limb.body?.Enabled != true) continue;
                limb.body.SetTransformIgnoreContacts(center + next.World(previous.Local(limb.SimPosition - origin)), limb.Rotation + angle);
                limb.body.LinearVelocity = next.World(previous.Local(limb.LinearVelocity));
                limb.body.AngularVelocity = 0;
            }
            a.Collider.SetTransformIgnoreContacts(center, next.Angle);
            a.Collider.LinearVelocity = next.World(previous.Local(a.Collider.LinearVelocity));
            a.Collider.AngularVelocity = 0;
            a.Collider.FarseerBody.FixedRotation = false;
            a.ResetPullJoints(); a.ForceRefreshFloorY(); a.strongestImpact = 0;
            a.Character.MemLocalState.Clear();
        }

        internal static void Flip(HumanoidAnimController a, SurfaceFrame frame)
        {
            a.IsFlipped = !a.IsFlipped;
            a.dir = a.Direction == Direction.Left ? Direction.Right : Direction.Left;
            foreach (var joint in a.LimbJoints)
            {
                if (!joint.IsSevered && (!joint.LimbA.IsSevered || !joint.LimbB.IsSevered)) joint.Flip();
            }
            foreach (var limb in a.Limbs)
            {
                if (limb.Removed || limb.IsSevered) continue;
                if (limb.DoesMirror)
                    limb.Flip();
                if (limb.DoesFlip || limb.IsLowerBody)
                    limb.body.SetTransformIgnoreContacts(limb.SimPosition, frame.Angle - SurfaceFrame.Wrap(limb.Rotation - frame.Angle));
            }
            foreach (var item in a.Character.HeldItems)
                if (!item.Removed && item.body != null && item.GetComponent<Barotrauma.Items.Components.Holdable>() != null)
                    item.FlipX(relativeToSub: false);
            a.WalkPos = -a.WalkPos;
        }

        internal static bool HealthyLeg(HumanoidAnimController a, int side)
        {
            var thigh = a.GetLimb(side == 0 ? LimbType.LeftThigh : LimbType.RightThigh);
            var leg = a.GetLimb(side == 0 ? LimbType.LeftLeg : LimbType.RightLeg);
            return thigh != null && !thigh.IsSevered && leg != null && !leg.IsSevered;
        }
    }
}
