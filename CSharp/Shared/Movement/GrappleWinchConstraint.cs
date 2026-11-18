using FarseerPhysics;
using FarseerPhysics.Dynamics;
using FarseerPhysics.Dynamics.Joints;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    // The native collider is not jointed to the visible ragdoll. Keep the waist supported
    // when we bypass UpdateSwimming, which normally supplies that following motion.
    internal sealed class GrappleBodySupport
    {
        private World world;
        private RevoluteJoint joint;
        internal void Update(World nextWorld, Body collider, Body waist, Vector2 offset)
        {
            if (world == nextWorld && joint != null && joint.BodyA == collider
                && joint.BodyB == waist && world.JointList.Contains(joint)) return;
            Release();
            world = nextWorld;
            joint = new RevoluteJoint(collider, waist, offset, Vector2.Zero, false);
            world.Add(joint);
            collider.Awake = waist.Awake = true;
        }
        internal void Release()
        {
            if (joint != null)
            {
                joint.Enabled = false;
                if (world.JointList.Contains(joint)) world.Remove(joint);
            }
            joint = null; world = null;
        }
    }

    // A solver constraint, not a spring: slack is allowed, outward extension is not.
    // The fixtureless kinematic anchor is expressed in the wearer's submarine space.
    internal sealed class GrappleWinchConstraint
    {
        private World world;
        private Body anchor;
        private RopeJoint joint;

        internal void Update(World nextWorld, Body collider, Vector2 point, Vector2 velocity, float length)
        {
            if (world != nextWorld || joint == null || joint.BodyA != collider
                || !world.JointList.Contains(joint) || !world.BodyList.Contains(anchor))
            {
                Release();
                world = nextWorld;
                anchor = new Body { BodyType = BodyType.Kinematic, IgnoreGravity = true };
                world.Add(anchor, false);
                anchor.SetTransform(point, 0);
                joint = new RopeJoint(collider, anchor, Vector2.Zero, Vector2.Zero)
                { MaxLength = length, CollideConnected = true };
                world.Add(joint);
            }
            anchor.SetTransform(point, 0);
            anchor.LinearVelocity = velocity;
            joint.MaxLength = length;
            collider.Awake = true;
        }

        internal void Release()
        {
            if (joint != null)
            {
                joint.Enabled = false;
                if (world.JointList.Contains(joint)) world.Remove(joint);
            }
            if (anchor != null)
            {
                anchor.Enabled = false;
                if (world.BodyList.Contains(anchor)) world.Remove(anchor);
            }
            joint = null; anchor = null; world = null;
        }
    }
}
