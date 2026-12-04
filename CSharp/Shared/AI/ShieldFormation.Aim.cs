using System;
using System.Linq;
using Barotrauma;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    internal static partial class ShieldFormation
    {
        private static Vector2 FiringPoint(Character actor, Character enemy)
        {
            var head = enemy.AnimController.GetLimb(LimbType.Head);
            if (head != null && !head.IsSevered)
            {
                var ignored = actor.AnimController.GetAllPhysicsBodies()
                    .Concat(enemy.AnimController.GetAllPhysicsBodies());
                if (Submarine.PickBody(actor.AnimController.AimSourceSimPos, head.SimPosition,
                    ignored, LaunchMask, allowInsideFixture: true) == null)
                    return head.WorldPosition;
            }
            return enemy.AnimController.MainLimb.WorldPosition;
        }
        private static bool FormationAim(Character c)
        {
            if (!ReflectionShield.GripAuthority || !Usable(c) || MovementImpaired(c)
                || !members.TryGetValue(c, out var m) || !Valid(m.Group)) return false;
            if (MedicalAim(c)) return true;
            var g = m.Group;
            if (c == g.Leader && g.Shooters.Count == 0 && g.Holding && m.Arrived)
            {
                if (OpticalCamouflageAI.RawVisible(c, g.Enemy))
                {
                    float dx = g.Enemy.Position.X - c.Position.X;
                    if (Math.Abs(dx) > 20) g.Facing = Math.Sign(dx);
                }
                // Keep native sidearm elevation while keeping the shield on the enemy's side.
                if ((c.CursorPosition.X - c.Position.X) * g.Facing <= 0 || Combat(c) == null)
                    c.CursorPosition = c.Position + new Vector2(g.Facing * 500, 0);
                c.AnimController.TargetDir = g.Facing > 0 ? Direction.Right : Direction.Left;
                c.SetInput(InputType.Aim, false, true);
                return true;
            }
            if (Combat(c) != null || Target(c) != null) return false;
            if (c == g.Leader && !g.Holding)
            {
                // The braced shield follows the formation front, not a lunging limb
                // or a target centre briefly crossing the holder's position.
                c.CursorPosition = c.Position + new Vector2(g.Facing * 500, 0);
                c.AnimController.TargetDir = g.Facing > 0 ? Direction.Right : Direction.Left;
            }
            else
            {
                c.CursorPosition = OpticalCamouflageAI.RawVisible(c, g.Enemy)
                    ? FiringPoint(c, g.Enemy) - (c.Submarine?.Position ?? Vector2.Zero)
                    : c.Position + new Vector2(g.Facing * 500, 0);
                c.AnimController.TargetDir = c.CursorPosition.X >= c.Position.X ? Direction.Right : Direction.Left;
            }
            c.SetInput(InputType.Aim, false, true);
            return true;
        }
        private static bool ShieldAim(Character c, Item item, out Vector2 point)
        {
            point = default;
            if (!ReflectionShield.GripAuthority || !Usable(c) || !members.TryGetValue(c, out var m) || m.Group.Leader != c
                || m.Group.Shield.Item != item || !Valid(m.Group)) return false;
            point = c.Position + new Vector2(m.Group.Facing * 500, 0);
            return true;
        }
    }
}
