#if CLIENT
using System;
using System.Collections.Generic;
using Barotrauma;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace AIC.Components
{
    public sealed partial class SonicRefraction
    {
        private const double PressureSampleLifetime = 0.05;
        private const int MaxPressureSegments = 4096;
        private readonly record struct PressureSegment(Vector2 From, Vector2 To, float Strength,
            EffectAnchor Anchor, double Born);
        private static readonly Queue<PressureSegment> pressureSegments = new();
        private static double latestPressureSample;

        internal static void AddPressureFront(Vector2 from, Vector2 to, float strength, EffectAnchor anchor)
        {
            if (!(strength > 0) || Vector2.DistanceSquared(from, to) < 0.01f) return;
            latestPressureSample = Timing.TotalTime;
            if (pressureSegments.Count >= MaxPressureSegments) pressureSegments.Dequeue();
            pressureSegments.Enqueue(new PressureSegment(from, to, Math.Min(strength, 1f), anchor, Timing.TotalTime));
        }

        private static void ExpirePressureFronts()
        {
            while (pressureSegments.TryPeek(out var oldest))
            {
                double age = Timing.TotalTime - oldest.Born;
                if (age >= 0 && age < PressureSampleLifetime) break;
                pressureSegments.Dequeue();
            }
        }

        private static void DrawPressureFronts(Camera camera, GraphicsDevice graphics, Viewport viewport)
        {
            int capacity = pressureSegments.Count * 18;
            if (vertices.Length < capacity) vertices = new VertexPositionColorTexture[Math.Max(capacity, vertices.Length * 2)];
            int count = 0;
            Vector2 inverseScreen = new Vector2(1f / viewport.Width, 1f / viewport.Height);
            foreach (var segment in pressureSegments)
            {
                if (segment.Anchor.Submarine?.Removed == true) continue;
                Vector2 offset = segment.Anchor.DrawOffset;
                Vector2 a = camera.WorldToScreen(segment.From + offset);
                Vector2 b = camera.WorldToScreen(segment.To + offset);
                float width = (12 + 24 * segment.Strength) * camera.Zoom;
                if (Math.Min(a.X, b.X) > viewport.Width + width || Math.Max(a.X, b.X) < -width ||
                    Math.Min(a.Y, b.Y) > viewport.Height + width || Math.Max(a.Y, b.Y) < -width) continue;
                Vector2 axis = b - a;
                if (axis.LengthSquared() < 0.01f) continue;
                Vector2 normal = Vector2.Normalize(new Vector2(-axis.Y, axis.X));
                float fade = (float)(1 - (Timing.TotalTime - segment.Born) / PressureSampleLifetime);
                float amplitude = MathF.Sqrt(segment.Strength) * fade;
                Vector2 shift = normal * (48f * amplitude * camera.Zoom);
                Vector2 side = normal * width;

                VertexPositionColorTexture Vertex(Vector2 position, Vector2 displacement)
                    => new VertexPositionColorTexture(new Vector3(position, 0), Color.White,
                        (position + displacement) * inverseScreen);
                var leftA = Vertex(a - side, Vector2.Zero);
                var leftB = Vertex(b - side, Vector2.Zero);
                var troughA = Vertex(a - side * 0.35f, -shift * 0.3f);
                var troughB = Vertex(b - side * 0.35f, -shift * 0.3f);
                var crestA = Vertex(a, shift);
                var crestB = Vertex(b, shift);
                var rightA = Vertex(a + side, Vector2.Zero);
                var rightB = Vertex(b + side, Vector2.Zero);
                vertices[count++] = leftA; vertices[count++] = leftB; vertices[count++] = troughA;
                vertices[count++] = troughA; vertices[count++] = leftB; vertices[count++] = troughB;
                vertices[count++] = troughA; vertices[count++] = troughB; vertices[count++] = crestA;
                vertices[count++] = crestA; vertices[count++] = troughB; vertices[count++] = crestB;
                vertices[count++] = crestA; vertices[count++] = crestB; vertices[count++] = rightA;
                vertices[count++] = rightA; vertices[count++] = crestB; vertices[count++] = rightB;
            }
            if (count == 0) return;
            foreach (var pass in effect.CurrentTechnique.Passes)
            {
                pass.Apply();
                graphics.DrawUserPrimitives(PrimitiveType.TriangleList, vertices, 0, count / 3);
            }
        }

        private static void DrawPressureHighlight(Camera camera)
        {
            copyBatch.Begin(SpriteSortMode.Deferred, BlendState.Additive);
            foreach (var segment in pressureSegments)
            {
                if (segment.Born != latestPressureSample || segment.Anchor.Submarine?.Removed == true) continue;
                float fade = MathHelper.Clamp(1f - (float)((Timing.TotalTime - segment.Born) / PressureSampleLifetime), 0, 1);
                var offset = segment.Anchor.DrawOffset;
                GUI.DrawLine(copyBatch, camera.WorldToScreen(segment.From + offset), camera.WorldToScreen(segment.To + offset),
                    new Color(195, 222, 238) * (0.52f * MathF.Sqrt(segment.Strength) * fade),
                    width: Math.Max(1f, 2.2f * camera.Zoom));
            }
            copyBatch.End();
        }
    }
}
#endif
