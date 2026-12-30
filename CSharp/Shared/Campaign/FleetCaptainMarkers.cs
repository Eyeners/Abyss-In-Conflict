#if CLIENT
using System;
using System.Collections.Generic;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace AIC.Components
{
    internal static partial class FleetPort
    {
        private static readonly AccessTools.FieldRef<object, List<float>> usedIndicatorAngles =
            AccessTools.FieldRefAccess<List<float>>(typeof(GUI), "usedIndicatorAngles");

        internal static void InstallCaptainMarkers(Harmony harmony)
        {
            harmony.Patch(AccessTools.Method(typeof(CharacterHUD), nameof(CharacterHUD.Draw)),
                prefix: new HarmonyMethod(typeof(FleetPort), nameof(DrawCaptainMarkers)));
        }

        private static void DrawCaptainMarkers(SpriteBatch spriteBatch, Character character, Camera cam)
        {
            if (!enabled || captains.Count == 0 || level != Level.Loaded || character != Character.Controlled ||
                character == null || character.IsIncapacitated || character.Stun > 0f || GUI.DisableHUD ||
                CharacterHUD.HideHUD || CharacterHUD.IsCampaignInterfaceOpen || FleetMap.ShipIcon is not Sprite icon) return;

            foreach (var ship in FleetCampaign.Ships)
            {
                if (!captains.TryGetValue(ship.Id, out var captain) || captain.Removed ||
                    ship.CaptainEntity != captain.ID || captain.IsIncapacitated || captain.IsDead ||
                    captain.CampaignInteractionType != CampaignMode.InteractionType.None) continue;

                float distance = Vector2.Distance(character.WorldPosition, captain.WorldPosition);
                float opacity = MathHelper.Lerp(1f, .3f, MathUtils.InverseLerp(1000f, 3000f, distance));
                var range = new Range<float>(captain.CurrentHull == character.CurrentHull ? 500f : 100f, float.PositiveInfinity);
                DrawHorizontalCaptainIndicator(spriteBatch, captain, cam, range, icon,
                    FleetMap.ShipColor(ship) * opacity, 32f / icon.SourceRect.Height);
            }
        }

        private static void DrawHorizontalCaptainIndicator(SpriteBatch spriteBatch, Character captain, Camera cam,
            Range<float> range, Sprite icon, Color color, float scaleMultiplier)
        {
            Vector2 worldOffset = captain.DrawPosition - cam.WorldViewCenter;
            float worldDistance = worldOffset.Length();
            if (!range.Contains(worldDistance)) return;

            float alpha = MathHelper.Clamp((worldDistance - range.Start) / 100f, 0f, 1f);
            if (!float.IsPositiveInfinity(range.End))
                alpha = Math.Min(alpha, MathHelper.Clamp((range.End + 100f - worldDistance) / 100f, 0f, 1f));
            color *= alpha;

            float scale = Math.Min(64f / icon.size.X, 1f) * scaleMultiplier * GUI.Scale;
            Vector2 captainScreen = cam.WorldToScreen(captain.DrawPosition);
            Vector2 screenCenter = cam.WorldToScreen(cam.WorldViewCenter);
            float angle = MathUtils.VectorToAngle(worldOffset);

            List<float> occupiedAngles = usedIndicatorAngles(null);
            for (int attempt = 0; attempt < 10; attempt++)
            {
                bool moved = false;
                foreach (float occupied in occupiedAngles)
                {
                    float difference = MathUtils.GetShortestAngle(angle, occupied);
                    if (Math.Abs(difference) >= .05f) continue;
                    if (MathUtils.NearlyEqual(difference, 0f, .0001f)) difference = .01f;
                    angle -= MathF.Sign(difference) * (.05f - Math.Abs(difference));
                    moved = true;
                }
                if (!moved) break;
            }
            occupiedAngles.Add(angle);

            float edgeDistance = worldDistance + 10f;
            Vector2 markerPosition = screenCenter + new Vector2(
                MathF.Cos(angle) * Math.Min(GameMain.GraphicsWidth * .4f, edgeDistance),
                -MathF.Sin(angle) * Math.Min(GameMain.GraphicsHeight * .4f, edgeDistance));

            // The native indicator draws map icons at zero rotation. Fleet map icons are
            // portrait sprites, so rotate this marker a quarter turn to keep the hull level.
            icon.Draw(spriteBatch, markerPosition, color, MathHelper.PiOver2, scale,
                SpriteEffects.None, null);

            Vector2 arrowDirection = captainScreen - markerPosition;
            if (arrowDirection.LengthSquared() > .001f)
            {
                arrowDirection.Normalize();
                Vector2 arrowOffset = arrowDirection * icon.size.Y * scale * .7f;
                GUI.Arrow.Draw(spriteBatch, markerPosition + arrowOffset, color,
                    MathUtils.VectorToAngle(arrowOffset) + MathHelper.PiOver2, .5f,
                    SpriteEffects.None, null);
            }

            float markerWidth = icon.size.Y * scale;
            if (Vector2.Distance(PlayerInput.MousePosition, markerPosition) > markerWidth) return;
            Vector2 labelSize = GUIStyle.Font.MeasureString(captain.Name, false);
            float labelX = markerPosition.X + markerWidth * .7f * -MathF.Sign(markerPosition.X - screenCenter.X);
            if (markerPosition.X > screenCenter.X) labelX -= labelSize.X;
            Vector2 labelPosition = new(labelX, markerPosition.Y - labelSize.Y * .5f);
            GUI.DrawString(spriteBatch, labelPosition + Vector2.One, captain.Name, Color.Black,
                font: GUIStyle.Font);
            GUI.DrawString(spriteBatch, labelPosition, captain.Name, color, font: GUIStyle.Font);
        }
    }
}
#endif
