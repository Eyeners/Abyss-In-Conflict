#if CLIENT
using System;
using System.Collections.Generic;
using Barotrauma;
using Part = AIC.Components.CharacterSpriteParts.Part;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace AIC.Components
{
    internal static class FoehnDashAfterimages
    {
        // Updates can run several times before the next draw. Sample one coherent rendered pose.
        private readonly record struct Request(Item Owner, Character Character, Vector2 Burst);
        private static readonly List<Request> pending = new();
        private sealed record Frame(Item Owner, double Born, Submarine Sub, Vector2 SubPosition, List<Part> Parts, Vector2 BurstOffset);
        private static readonly List<Frame> frames = new();
        private const float Lifetime = 0.28f;
        internal static bool Active
        {
            get
            {
                frames.RemoveAll(f => f.Owner.Removed || f.Sub?.Removed == true || Timing.TotalTime < f.Born || Timing.TotalTime - f.Born >= Lifetime);
                return pending.Count > 0 || frames.Count > 0;
            }
        }
        internal static void Remove(Item item)
        {
            pending.RemoveAll(r => r.Owner == item);
            frames.RemoveAll(f => f.Owner == item);
        }
        private static readonly Dictionary<(Texture2D, Rectangle), Texture2D> masks = new();
        private static readonly HashSet<(Texture2D, Rectangle)> failedMasks = new();
        internal static void Clear()
        {
            pending.Clear();
            frames.Clear();
            ClearMasks();
        }
        private static void ClearMasks()
        {
            foreach (var mask in masks.Values) mask.Dispose();
            masks.Clear();
            failedMasks.Clear();
        }
        internal static void PrepareMasks()
        {
            Character sampled = null;
            List<Part> pose = null;
            foreach (var request in pending)
            {
                var c = request.Character;
                if (request.Owner.Removed || c.Removed || c.InvisibleTimer > 0 || c.AnimController == null) continue;
                if (sampled != c)
                {
                    sampled = c;
                    pose = new List<Part>();
                    CharacterSpriteParts.Collect(c, pose, refreshPosition: false);
                }
                if (pose.Count > 0) Store(request.Owner, c, request.Burst, pose);
            }
            pending.Clear();
            foreach (var frame in frames)
                foreach (var part in frame.Parts)
                    if (!part.Texture.IsDisposed) Silhouette(part);
        }
        private static Texture2D Silhouette(Part part)
        {
            var key = (part.Texture, part.Source);
            if (masks.TryGetValue(key, out var mask)) return mask;
            if (failedMasks.Contains(key)) return null;
            if (part.Source.Width <= 0 || part.Source.Height <= 0) return null;
            // Cache only the selected limb region, not a copy of the full armor atlas.
            // Preserve transparency, discard the armor's RGB detail completely.
            if (masks.Count >= 128) return null;
            var pixels = new Color[part.Source.Width * part.Source.Height];
            // DXT textures cannot be read as Color[]. GPU sampling decodes them into
            // a Color render target first. Run before scene composition, never mid-batch.
            var graphics = part.Texture.GraphicsDevice;
            var previousTargets = graphics.GetRenderTargets();
            var previousViewport = graphics.Viewport;
            try
            {
                using var decoded = new RenderTarget2D(graphics, part.Source.Width, part.Source.Height,
                    false, SurfaceFormat.Color, DepthFormat.None);
                using var copier = new SpriteBatch(graphics);
                graphics.SetRenderTarget(decoded);
                graphics.Clear(Color.Transparent);
                copier.Begin(SpriteSortMode.Deferred, BlendState.Opaque, SamplerState.PointClamp);
                copier.Draw(part.Texture, new Rectangle(0, 0, part.Source.Width, part.Source.Height), part.Source, Color.White);
                copier.End();
                graphics.SetRenderTarget(null);
                decoded.GetData(pixels);
            }
            catch (Exception error)
            {
                failedMasks.Add(key);
                DebugConsole.ThrowError("[AIC] Dash silhouette texture could not be decoded: " + error.Message);
                return null;
            }
            finally
            {
                if (previousTargets.Length > 0) graphics.SetRenderTargets(previousTargets);
                else graphics.SetRenderTarget(null);
                graphics.Viewport = previousViewport;
            }
            for (int i = 0; i < pixels.Length; i++)
                pixels[i] = new Color((byte)255, (byte)255, (byte)255, pixels[i].A);
            mask = new Texture2D(part.Texture.GraphicsDevice, part.Source.Width, part.Source.Height);
            mask.SetData(pixels);
            masks.Add(key, mask);
            return mask;
        }
        internal static void Capture(Item item, Character c, Vector2 burstOffset = default)
        {
            if (c == null || c.Removed || c.InvisibleTimer > 0) return;
            var request = new Request(item, c, burstOffset);
            if (pending.Count < 64 && !pending.Contains(request)) pending.Add(request);
        }
        private static void Store(Item item, Character c, Vector2 burstOffset, List<Part> parts)
        {
            frames.Add(new Frame(item, Timing.TotalTime, c.Submarine, c.Submarine?.DrawPosition ?? Vector2.Zero, parts, burstOffset));
            int count = 0;
            for (int i = frames.Count - 1; i >= 0; i--)
                if (frames[i].Owner == item && ++count > (item.Prefab.Identifier == "aic_chronon_pack".ToIdentifier() ? 19 : 7)) frames.RemoveAt(i);
            while (frames.Count > 64) frames.RemoveAt(0);
        }
        internal static void Draw(SpriteBatch batch)
        {
            foreach (var frame in frames)
            {
                float life = MathHelper.Clamp(1 - (float)(Timing.TotalTime - frame.Born) / Lifetime, 0, 1);
                Color tint = Color.Lerp(new Color(90, 145, 175), new Color(220, 240, 250), life);
                if (frame.Owner.Prefab.Identifier == "aic_chronon_pack".ToIdentifier())
                    tint = Color.Lerp(new Color(230, 80, 5), new Color(255, 220, 110), life);
                bool chrononDash = frame.Owner.Prefab.Identifier == "aic_chronon_pack".ToIdentifier()
                    && frame.BurstOffset == Vector2.Zero;
                if (chrononDash)
                    life = MathHelper.Clamp(1 - (float)(Timing.TotalTime - frame.Born) / 0.18f, 0, 1);
                tint.A = (byte)(255 * (chrononDash ? 0.16f : 0.3f) * life * life);
                Vector2 offset = (frame.Sub?.DrawPosition ?? Vector2.Zero) - frame.SubPosition;
                offset += frame.BurstOffset * MathHelper.SmoothStep(0.25f, 1, 1 - life);
                // CharacterSpriteParts stores XNA coordinates (positive Y down).
                offset.Y = -offset.Y;
                foreach (var part in frame.Parts)
                {
                    if (part.Texture.IsDisposed) continue;
                    if (frame.BurstOffset != Vector2.Zero)
                    {
                        batch.Draw(part.Texture, part.Position + offset, part.Source,
                            Color.White * (0.22f * life * life), part.Rotation, part.Origin,
                            part.Scale, part.Flip, 0);
                        continue;
                    }
                    if (!masks.TryGetValue((part.Texture, part.Source), out var mask)) continue;
                    batch.Draw(mask, part.Position + offset, null, tint,
                        part.Rotation, part.Origin, part.Scale, part.Flip, 0);
                }
            }
        }
    }
}
#endif
