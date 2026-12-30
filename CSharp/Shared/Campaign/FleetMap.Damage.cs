#if CLIENT
using System;
using Barotrauma;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace AIC.Components
{
    internal static partial class FleetMap
    {
        private static Texture2D gear;
        private static string DamageText(FleetDamage damage)
        {
            string result = "";
            foreach (FleetSystem system in FleetDamage.Systems)
            {
                int severity = damage[system];
                float health = damage.PreciseHealth(system);
                if (health >= FleetDamage.MaxHealth) continue;
                result += "\n" + TextManager.Get("aic.fleet.damage." + system).Value + $" · {health:0.#}%";
                if (severity > 0) result += " · " + TextManager.Get("aic.fleet.damage.level" + severity).Value;
            }
            return result;
        }

        private static bool DamageGear(SpriteBatch batch, Vector2 position, float zoom, FleetDamage damage, int losses = 0)
        {
            int severity = damage.Worst;
            if (severity == 0 && damage.Condition == 100 && losses == 0) return false;
            gear ??= CreateGear(batch.GraphicsDevice);
            Color tint = severity switch
            {
                0 => new Color(170, 199, 204),
                1 => new Color(255, 244, 164),
                2 => new Color(224, 167, 35),
                _ => new Color(246, 76, 66)
            };
            float size = Math.Max(10f, 15f * zoom);
            Vector2 center = position + new Vector2(9, -8) * zoom;
            Vector2 origin = new Vector2(gear.Width * .5f);
            batch.Draw(gear, center, null, new Color(15, 19, 20), 0f, origin, (size + 2f) / gear.Width, SpriteEffects.None, 0f);
            batch.Draw(gear, center, null, tint, 0f, origin, size / gear.Width, SpriteEffects.None, 0f);
            return Vector2.DistanceSquared(PlayerInput.MousePosition, center) < size * size * .25f;
        }

        private static Texture2D CreateGear(GraphicsDevice device)
        {
            const int side = 48;
            var pixels = new Color[side * side];
            for (int y = 0; y < side; y++)
            {
                for (int x = 0; x < side; x++)
                {
                    float dx = x + .5f - side * .5f, dy = y + .5f - side * .5f;
                    float phase = MathF.Atan2(dy, dx) * 6f;
                    float tooth = Math.Clamp((MathF.Cos(phase) + .24f) * 2f, 0f, 1f);
                    float radius = MathF.Sqrt(dx * dx + dy * dy);
                    float coverage = Math.Clamp(Math.Min(radius - 7f, 16f + 7f * tooth - radius), 0f, 1f);
                    pixels[y * side + x] = Color.White * coverage;
                }
            }
            var texture = new Texture2D(device, side, side);
            texture.SetData(pixels);
            return texture;
        }

        // Use the same crack segment endpoints and animated progress as the vanilla mission icon.
        private static void DrawMissionDamage(SpriteBatch batch, LocationConnection route, Rectangle view,
            Vector2 offset, float zoom, ref (Rectangle, RichString, bool)? tooltip)
        {
            if (route.MissionIcons.Count == 0) return;
            var segments = route.CrackSegments;
            bool trimmed = segments.Count > 2;
            var start = segments.Count > 0
                ? view.Center.ToVector2() + (segments[trimmed ? 1 : 0][0] + offset) * zoom
                : view.Center.ToVector2() + (route.Locations[0].MapPosition + offset) * zoom;
            var end = segments.Count > 0
                ? view.Center.ToVector2() + (segments[segments.Count - (trimmed ? 2 : 1)][1] + offset) * zoom
                : view.Center.ToVector2() + (route.Locations[1].MapPosition + offset) * zoom;
            foreach (var icon in route.MissionIcons)
            {
                var mission = icon.Mission;
                var damage = NativeFleetDamage.Get(mission);
                int losses = damage == null ? 0 : NativeFleetDamage.CrewLosses(mission);
                bool tracking = FleetHeadquartersUI.DrawingMap && mission is SubmarineEncounterMission;
                if (!tracking && losses == 0 && (damage == null || damage.Condition == 100)) continue;
                bool reverse = route.Locations[0] == mission.Locations[1];
                var first = reverse ? end : start;
                var axis = reverse ? start - end : end - start;
                if (axis.LengthSquared() < 1f) continue;
                // DrawConnection places the sprite at PositionBetweenLocations. The target
                // position can advance before the map animation catches up, so using it here
                // makes the interactive target drift away from the visible mission marker.
                float fraction = icon.PositionBetweenLocations;
                var pos = first + axis * MathHelper.Lerp(.15f, .85f, fraction);
                if (route.IconCount > 0)
                    pos += Vector2.Normalize(new Vector2(-axis.Y, axis.X)) * 15f * zoom *
                        MathF.Sqrt(Math.Max(0f, 1f - Math.Abs(.5f - fraction) * 2f));
                if (tracking) FleetHeadquartersUI.DrawLastLeg(batch, route, view, offset, zoom, pos, mission: mission);
                if (!view.Contains(pos)) continue;
                if (tracking)
                    FleetHeadquartersUI.DrawnNativeFleet((SubmarineEncounterMission)mission,pos,zoom);
                if (damage != null && DamageGear(batch, pos, zoom, damage, losses))
                {
                    var crew = losses > 0 ? "\n" + TextManager.GetWithVariable("aic.fleet.damage.crewloss",
                        "[count]", losses.ToString()).Value : "";
                    tooltip = Tip(pos, mission.Name.Value + NativeFleetDamage.Contact(mission) + DamageText(damage) + crew);
                }
            }
        }
    }
}
#endif
