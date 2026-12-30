#if CLIENT
using System;
using System.Collections.Generic;
using Barotrauma;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace AIC.Components
{
    internal static class RelayThumbnails
    {
        private static Dictionary<SubmarineInfo, Texture2D> textures = new();

        internal static void Add(RectTransform rect, SubmarineInfo info)
        {
            var current = textures;
            new GUICustomComponent(rect, (batch, component) =>
            {
                if (!current.TryGetValue(info, out var texture) || texture == null || texture.IsDisposed) return;
                var area = component.Rect;
                float scale = Math.Min((float)area.Width / texture.Width, (float)area.Height / texture.Height);
                var size = new Point((int)(texture.Width * scale), (int)(texture.Height * scale));
                batch.Draw(texture, new Rectangle(area.Center - new Point(size.X / 2, size.Y / 2), size), Color.White);
            }, onUpdate: (_, component) =>
            {
                // Queue each visible station once. The native module preview renderer serializes GPU jobs.
                if (current != textures || !current.TryAdd(info, null)) return;
                int longest = Math.Clamp(Math.Max(component.Rect.Width, component.Rect.Height) * 2, 192, 384);
                var dimensions = info.Dimensions;
                float scale = longest / Math.Max(1f, Math.Max(dimensions.X, dimensions.Y));
                var size = new Point(Math.Max(1, (int)(dimensions.X * scale)), Math.Max(1, (int)(dimensions.Y * scale)));
                SubmarinePreview.GenerateTexture(info, null, size, preview =>
                {
                    if (current == textures) current[info] = preview?.Texture2D;
                    else preview?.Texture2D?.Dispose();
                }, hideFactionSpecificEntities: true);
            }) { CanBeFocused = false };
        }

        internal static void Dispose()
        {
            var previous = textures;
            textures = new Dictionary<SubmarineInfo, Texture2D>();
            foreach (var texture in previous.Values)
            {
                if (texture != null) CrossThread.RequestExecutionOnMainThread(texture.Dispose);
            }
            previous.Clear();
        }
    }
}
#endif
