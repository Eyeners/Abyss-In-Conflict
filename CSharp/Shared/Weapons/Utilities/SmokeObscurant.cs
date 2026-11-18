using System;
using System.Collections.Generic;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    // Each suspended puff is also a sonic-dispersible cloud item. No solid sight wall
    // or character collider is created: the AI checks the actual eye-to-target segment.
    internal sealed class SmokeObscurant : ItemComponent
    {
        [Serialize(140f, IsPropertySaveable.No)] public float Radius { get; set; }
        private static readonly HashSet<SmokeObscurant> active = new();
        internal static bool HasClouds => active.Count > 0;
        private float CurrentRadius => Radius * MathHelper.Clamp((Item.MaxCondition - Item.Condition) / 0.7f, 0, 1);
        public SmokeObscurant(Item item, ContentXElement element) : base(item, element) { IsActive = true; }
        public override void Update(float deltaTime, Camera cam)
        {
            if (Item.Removed || Item.Condition <= 0) { active.Remove(this); return; }
            active.Add(this);
            if (Item.body == null) return;
            Item.body.FarseerBody.GravityScale = 0;
            Item.body.FarseerBody.LinearDamping = 1.5f;
            Item.body.CollisionCategories = Physics.CollisionItem;
            Item.body.CollidesWith = Physics.CollisionWall | Physics.CollisionLevel;
        }
        internal static bool Blocks(Character observer, Character target)
        {
            if (observer == null || target == null || observer == target || !observer.IsAIControlled || active.Count == 0) return false;
            Vector2 from = observer.GetSeeingLimb()?.WorldPosition ?? observer.WorldPosition;
            return Blocks(from, target.WorldPosition);
        }
        internal static bool Contains(Vector2 point)
        {
            foreach (var cloud in active)
                if (!cloud.Item.Removed && cloud.Item.Condition > 0 && cloud.Item.ParentInventory == null
                    && Vector2.DistanceSquared(point, cloud.Item.WorldPosition) < cloud.CurrentRadius * cloud.CurrentRadius) return true;
            return false;
        }
        // Measure the outside of the connected smoke bank, not the centre of one of its puffs.
        internal static Vector2 StandOff(Vector2 from, Item focus, float clearance, bool horizontal)
        {
            Vector2 centre = focus.WorldPosition;
            Vector2 direction = horizontal ? new Vector2(from.X >= centre.X ? 1 : -1, 0) : from - centre;
            if (direction.LengthSquared() < 1) direction = Vector2.UnitX;
            direction.Normalize();
            Vector2 origin = horizontal ? new Vector2(centre.X, from.Y) : centre;
            var first = focus.GetComponent<SmokeObscurant>();
            if (first == null) return origin + direction * clearance;
            var bank = new List<SmokeObscurant> { first };
            for (int i = 0; i < bank.Count; i++)
                foreach (var cloud in active)
                {
                    if (cloud.Item.Removed || cloud.Item.Condition <= 0 || cloud.Item.ParentInventory != null
                        || cloud.Item.Submarine != focus.Submarine || bank.Contains(cloud)) continue;
                    float touching = bank[i].CurrentRadius + cloud.CurrentRadius;
                    if (Vector2.DistanceSquared(bank[i].Item.WorldPosition, cloud.Item.WorldPosition) <= touching * touching)
                        bank.Add(cloud);
                }
            float edge = 0;
            foreach (var cloud in bank)
            {
                Vector2 delta = cloud.Item.WorldPosition - origin;
                float along = Vector2.Dot(delta, direction);
                float across = delta.LengthSquared() - along * along;
                float radius = cloud.CurrentRadius;
                if (across <= radius * radius) edge = Math.Max(edge, along + (float)Math.Sqrt(Math.Max(0, radius * radius - across)));
            }
            return origin + direction * (edge + clearance);
        }
        internal static bool Blocks(Vector2 from, Vector2 to)
        {
            Vector2 segment = to - from;
            float squared = segment.LengthSquared();
            if (squared < 0.001f) return false;
            foreach (var cloud in active)
            {
                if (cloud.Item.Removed || cloud.Item.Condition <= 0 || cloud.Item.ParentInventory != null) continue;
                float radius = cloud.CurrentRadius;
                if (radius <= 1) continue;
                Vector2 centre = cloud.Item.WorldPosition;
                float along = MathHelper.Clamp(Vector2.Dot(centre - from, segment) / squared, 0, 1);
                if (Vector2.DistanceSquared(centre, from + segment * along) < radius * radius) return true;
            }
            return false;
        }
        protected override void RemoveComponentSpecific() { active.Remove(this); base.RemoveComponentSpecific(); }
    }
}
