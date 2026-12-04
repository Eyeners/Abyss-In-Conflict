#if CLIENT
using System;
using System.Collections.Generic;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace AIC.Components
{
    // Prepare before DrawMap, not during HUD composition: switching a render
    // target mid-HUD can discard the already drawn scene on some backends.
    internal static class FoehnThermalOutline
    {
        private sealed class Entry : IDisposable
        {
            internal RenderTarget2D Texture;
            internal Rectangle Bounds, Source;
            internal Color Color;
            internal double Used;
            public void Dispose() { Texture?.Dispose(); Texture = null; }
        }
        private static readonly Dictionary<Character, Entry> entries = new();
        private static readonly List<Character> expired = new();
        private static readonly List<Entry> ready = new();
        private static readonly List<CharacterSpriteParts.Part> parts = new();
        private static RenderTarget2D mask;
        private static SpriteBatch batch;
        private static Character owner;
        private static bool showDead;
        private static double nextPrepare;
        private static readonly BlendState Union = AlphaBlend(BlendFunction.Add, Blend.One, Blend.InverseSourceAlpha);
        private static readonly BlendState Maximum = AlphaBlend(BlendFunction.Max, Blend.One, Blend.One);
        private static readonly BlendState Subtract = AlphaBlend(BlendFunction.ReverseSubtract, Blend.One, Blend.One);
        private static BlendState AlphaBlend(BlendFunction function, Blend source, Blend destination) => new()
        {
            ColorWriteChannels = ColorWriteChannels.Alpha,
            AlphaBlendFunction = function, AlphaSourceBlend = source, AlphaDestinationBlend = destination
        };
        internal static void Clear()
        {
            foreach (var entry in entries.Values) entry.Dispose();
            entries.Clear(); ready.Clear(); parts.Clear(); expired.Clear(); owner = null; nextPrepare = 0;
            mask?.Dispose(); mask = null; batch?.Dispose(); batch = null;
        }
        internal static bool Ready(Character user, bool dead) => owner == user && showDead == dead;
        internal static void Hide() { owner = null; ready.Clear(); }
        internal static void Prepare(GraphicsDevice device, Camera cam, Character user, bool dead, List<Character> candidates)
        {
            if (owner == user && showDead == dead && Timing.TotalTime < nextPrepare) return;
            Hide();
            if (mask == null || mask.IsDisposed || mask.GraphicsDevice != device)
            {
                Clear();
                mask = new RenderTarget2D(device, 512, 512, false, SurfaceFormat.Color, DepthFormat.None);
                batch = new SpriteBatch(device);
            }
            var targets = device.GetRenderTargets();
            var viewport = device.Viewport;
            var oldBlend = device.BlendState; var oldDepth = device.DepthStencilState;
            var oldRaster = device.RasterizerState; var oldSampler = device.SamplerStates[0];
            try
            {
                foreach (var target in candidates)
                {
                    if (target == user || target.Removed || !target.Enabled || target.AnimController == null
                        || (!dead && target.IsDead) || Vector2.DistanceSquared(user.WorldPosition, target.WorldPosition) > 5000 * 5000) continue;
                    CharacterSpriteParts.Collect(target, parts);
                    if (!Bounds(cam.Transform, viewport.Bounds, out var bounds)) continue;
                    if (!entries.TryGetValue(target, out var entry)) entries.Add(target, entry = new Entry());
                    float resolution = Math.Min(1, 504f / Math.Max(bounds.Width, bounds.Height));
                    int width = Math.Max(1, (int)Math.Ceiling(bounds.Width * resolution));
                    int height = Math.Max(1, (int)Math.Ceiling(bounds.Height * resolution));
                    int tw = Bucket(width), th = Bucket(height);
                    if (entry.Texture == null || entry.Texture.IsDisposed || entry.Texture.Width < tw || entry.Texture.Height < th)
                    {
                        if (entry.Texture?.IsDisposed == false)
                        { tw = Math.Max(tw, entry.Texture.Width); th = Math.Max(th, entry.Texture.Height); }
                        entry.Dispose();
                        entry.Texture = new RenderTarget2D(device, tw, th, false, SurfaceFormat.Color, DepthFormat.None);
                    }
                    entry.Bounds = bounds; entry.Source = new Rectangle(0, 0, width, height); entry.Used = Timing.TotalTime;
                    entry.Color = user.TeamID != CharacterTeamType.None && user.TeamID == target.TeamID
                        ? new Color(100, 190, 255, 220) : user.IsOnFriendlyTeam(target)
                        ? new Color(235, 245, 255, 220) : new Color(255, 75, 75, 230);
                    Vector2 scale = new(width / (float)bounds.Width, height / (float)bounds.Height);
                    Matrix transform = cam.Transform * Matrix.CreateTranslation(-bounds.X, -bounds.Y, 0)
                        * Matrix.CreateScale(scale.X, scale.Y, 1);
                    device.SetRenderTarget(mask);
                    device.Clear(new Color(255, 255, 255, 0));
                    batch.Begin(SpriteSortMode.Deferred, Union, SamplerState.LinearClamp, DepthStencilState.None,
                        RasterizerState.CullNone, transformMatrix: transform);
                    foreach (var part in parts)
                        batch.Draw(part.Texture, part.Position, part.Source, Color.White, part.Rotation,
                            part.Origin, part.Scale, part.Flip, 0);
                    batch.End();
                    // Dilation of the composed alpha, followed by subtraction of
                    // that same alpha. Internal limb overlaps cannot form edges.
                    device.SetRenderTarget(entry.Texture);
                    device.Clear(new Color(255, 255, 255, 0));
                    batch.Begin(SpriteSortMode.Deferred, Maximum, SamplerState.LinearClamp);
                    for (int y = -1; y <= 1; y++)
                    for (int x = -1; x <= 1; x++)
                        if (x != 0 || y != 0)
                            batch.Draw(mask, new Vector2(x * 2 * scale.X, y * 2 * scale.Y), entry.Source, Color.White);
                    batch.End();
                    batch.Begin(SpriteSortMode.Deferred, Subtract, SamplerState.LinearClamp);
                    batch.Draw(mask, Vector2.Zero, entry.Source, Color.White);
                    batch.End();
                    ready.Add(entry);
                }
                expired.Clear();
                foreach (var pair in entries)
                    if (pair.Key.Removed || Timing.TotalTime - pair.Value.Used > 2) expired.Add(pair.Key);
                foreach (var target in expired) { entries[target].Dispose(); entries.Remove(target); }
                owner = user; showDead = dead;
                nextPrepare = Timing.TotalTime + 0.1;
            }
            finally
            {
                if (targets.Length == 0) device.SetRenderTarget(null); else device.SetRenderTargets(targets);
                device.Viewport = viewport; device.BlendState = oldBlend; device.DepthStencilState = oldDepth;
                device.RasterizerState = oldRaster; device.SamplerStates[0] = oldSampler;
            }
        }
        internal static void Draw(SpriteBatch spriteBatch)
        {
            foreach (var entry in ready)
                spriteBatch.Draw(entry.Texture, entry.Bounds, entry.Source, entry.Color);
        }
        private static int Bucket(int value)
        { int size = 32; while (size < value) size *= 2; return size; }
        private static bool Bounds(Matrix camera, Rectangle viewport, out Rectangle result)
        {
            Vector2 min = new(float.MaxValue), max = new(float.MinValue);
            foreach (var part in parts)
            {
                Vector2 origin = part.Origin;
                if ((part.Flip & SpriteEffects.FlipHorizontally) != 0) origin.X = part.Source.Width - origin.X;
                if ((part.Flip & SpriteEffects.FlipVertically) != 0) origin.Y = part.Source.Height - origin.Y;
                Matrix transform = Matrix.CreateTranslation(-origin.X, -origin.Y, 0) * Matrix.CreateScale(part.Scale)
                    * Matrix.CreateRotationZ(part.Rotation) * Matrix.CreateTranslation(part.Position.X, part.Position.Y, 0) * camera;
                for (int y = 0; y <= 1; y++)
                for (int x = 0; x <= 1; x++)
                {
                    Vector2 point = Vector2.Transform(new Vector2(x * part.Source.Width, y * part.Source.Height), transform);
                    min = Vector2.Min(min, point); max = Vector2.Max(max, point);
                }
            }
            if (parts.Count == 0) { result = Rectangle.Empty; return false; }
            result = Rectangle.Intersect(viewport, new Rectangle((int)Math.Floor(min.X) - 4, (int)Math.Floor(min.Y) - 4,
                (int)Math.Ceiling(max.X - min.X) + 8, (int)Math.Ceiling(max.Y - min.Y) + 8));
            return result.Width > 0 && result.Height > 0;
        }
    }
}
#endif
