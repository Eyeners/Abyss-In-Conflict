#if CLIENT
using System;
using System.Collections.Generic;
using Barotrauma;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace AIC.Components
{
    // A short world-space effect, drawn alongside the character so normal
    // lighting/visibility composition still applies. No render-target switches.
    internal static class CamouflageHitGlitch
    {
        private static readonly List<CharacterSpriteParts.Part> parts = new();
        private static readonly Color[] colors =
        {
            new(255, 40, 85), new(40, 245, 155), new(35, 155, 255)
        };
        internal static void Clear() => parts.Clear();

        internal static float Envelope(float age)
        {
            if (!float.IsFinite(age) || age < 0 || age >= OpticalCamouflage.HitGlitchLifetime) return 0;
            return 1 - MathHelper.SmoothStep(0, 1, age / OpticalCamouflage.HitGlitchLifetime);
        }

        internal static void Draw(Character __instance, SpriteBatch spriteBatch, Camera cam)
        {
            var c = __instance;
            if (!c.Enabled || c.Removed || c.IsDead || !c.IsVisible || c.InvisibleTimer > 0
                || c.AnimController?.Collider == null || c.AnimController.SimplePhysicsEnabled) return;
            var cloak = OpticalCamouflage.Equipped(c);
            if (cloak?.Wearer != c || !cloak.HitGlitch) return;
            float age = cloak.HitGlitchAge, fade = Envelope(age);
            if (fade <= 0) return;
            CharacterSpriteParts.Collect(c, parts);
            if (parts.Count == 0) return;

            // Rotate the local scan lines with the physical body. Camera rotation
            // is applied by the existing world batch, exactly once.
            float angle = -c.AnimController.Collider.DrawRotation;
            Vector2 right = new(MathF.Cos(angle), MathF.Sin(angle));
            Vector2 down = new(-right.Y, right.X);
            if (!Frame(cam.Transform, spriteBatch.GraphicsDevice.Viewport.Bounds, right, down,
                out var center, out var size)) { parts.Clear(); return; }
            float seed = c.ID * 0.173f + (float)Math.Floor((Timing.TotalTime - age) * 31.417);
            float frame = MathF.Floor(age * 40);
            DrawPattern(spriteBatch, center, size, right, down, fade, seed, frame);
            parts.Clear();
        }

        internal static void DrawPattern(SpriteBatch spriteBatch, Vector2 center, Vector2 size,
            Vector2 right, Vector2 down, float fade, float seed, float frame)
        {
            float displacement = (2 + 3 * Hash(11, seed + frame)) * fade;
            for (int channel = 0; channel < 3; channel++)
            {
                Vector2 offset = right * ((channel - 1) * displacement)
                    + down * ((Hash(channel + 20, seed + frame) - 0.5f) * 2 * fade);
                Color tint = colors[channel] * (fade * 0.32f);
                foreach (var part in parts)
                    spriteBatch.Draw(part.Texture, part.Position + offset, part.Source, tint,
                        part.Rotation, part.Origin, part.Scale, part.Flip, Math.Max(0, part.Depth - 0.001f));
            }
            for (int i = 0; i < 9; i++)
            {
                float x = (Hash(i * 3 + 1, seed) - 0.5f) * size.X;
                float y = (Hash(i * 3 + 2, seed) - 0.5f) * size.Y;
                float blink = Hash(i + 40, seed + frame) > 0.25f ? 1 : 0.15f;
                Vector2 start = center + right * x + down * y;
                GUI.DrawLine(spriteBatch, start, start + right * (3 + Hash(i * 3 + 3, seed) * 10),
                    colors[i % 3] * (fade * blink * 0.8f), 0, 2 + i % 2);
            }
            for (int i = 0; i < 7; i++)
            {
                float y = (-0.42f + i * 0.14f) * size.Y;
                float half = size.X * (0.3f - MathF.Abs(y / size.Y) * 0.12f);
                Vector2 mid = center + down * y + right * ((Hash(i + 60, seed + frame) - 0.5f) * 6);
                GUI.DrawLine(spriteBatch, mid - right * half, mid + right * half,
                    new Color(185, 225, 255) * (fade * 0.4f), 0, 1);
            }
            for (int i = 0; i < 12; i++)
            {
                Vector2 point = center + right * ((Hash(i + 80, seed + frame) - 0.5f) * size.X * 0.75f)
                    + down * ((Hash(i + 100, seed + frame) - 0.5f) * size.Y * 0.85f);
                GUI.DrawLine(spriteBatch, point, point + right * 1.5f, Color.White * (fade * 0.55f), 0, 1);
            }
        }

        private static float Hash(int value, float seed)
            => MathF.Abs(MathF.Sin(value * 12.9898f + seed * 0.731f) * 43758.5453f) % 1;

        private static bool Frame(Matrix camera, Rectangle viewport, Vector2 right, Vector2 down,
            out Vector2 center, out Vector2 size)
        {
            Vector2 min = new(float.MaxValue), max = new(float.MinValue);
            Vector2 screenMin = min, screenMax = max;
            foreach (var part in parts)
            {
                Vector2 origin = part.Origin;
                if ((part.Flip & SpriteEffects.FlipHorizontally) != 0) origin.X = part.Source.Width - origin.X;
                if ((part.Flip & SpriteEffects.FlipVertically) != 0) origin.Y = part.Source.Height - origin.Y;
                Matrix pose = Matrix.CreateTranslation(-origin.X, -origin.Y, 0) * Matrix.CreateScale(part.Scale)
                    * Matrix.CreateRotationZ(part.Rotation) * Matrix.CreateTranslation(part.Position.X, part.Position.Y, 0);
                for (int y = 0; y <= 1; y++)
                for (int x = 0; x <= 1; x++)
                {
                    Vector2 point = Vector2.Transform(new Vector2(x * part.Source.Width, y * part.Source.Height), pose);
                    Vector2 local = new(Vector2.Dot(point, right), Vector2.Dot(point, down));
                    min = Vector2.Min(min, local); max = Vector2.Max(max, local);
                    Vector2 screen = Vector2.Transform(point, camera);
                    screenMin = Vector2.Min(screenMin, screen); screenMax = Vector2.Max(screenMax, screen);
                }
            }
            Vector2 mid = (min + max) * 0.5f;
            center = right * mid.X + down * mid.Y;
            size = Vector2.Max(max - min, new Vector2(16, 32));
            float pad = 12 * Math.Max(1, MathF.Sqrt(camera.M11 * camera.M11 + camera.M12 * camera.M12));
            return screenMax.X + pad >= viewport.Left && screenMin.X - pad <= viewport.Right
                && screenMax.Y + pad >= viewport.Top && screenMin.Y - pad <= viewport.Bottom;
        }
    }
}
#endif
