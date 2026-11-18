#if CLIENT
using System;
using System.Collections.Generic;
using System.Globalization;
using Barotrauma;
using Barotrauma.LuaCs;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace AIC.Components
{
    /// <summary>
    /// 可随区域平铺、向左滚动的云层背景。
    ///
    /// 用法：在编辑器里放 <c>aic_cloudwall_far</c> / <c>aic_cloudwall_near</c> 结构，
    /// 拖动边缘改变区域大小；绘制时按区域宽度横向平铺贴图，并按时间向左偏移。
    /// 贴图必须左右无缝（本 mod 的两张云层已做环绕拼接）。
    ///
    /// 结构 XML 可调属性（写在 &lt;structure&gt; 上）：
    ///   aic_scrollspeed="12"   每秒向左滚动的像素数（世界单位），默认 12
    ///   aic_alpha="255"        透明度 0~255，默认 255
    /// </summary>
    public sealed class BackgroundCloudWall : IAssemblyPlugin
    {
        private Harmony harmony;
        private static readonly HashSet<int> drawnThisFrame = new HashSet<int>();
        private static double lastDrawTime = -1;

        public void Initialize()
        {
            harmony = new Harmony("aic.background.cloudwall");
            try
            {
                harmony.Patch(
                    AccessTools.Method(typeof(Structure), nameof(Structure.Draw),
                        new[] { typeof(SpriteBatch), typeof(bool), typeof(bool) }),
                    prefix: new HarmonyMethod(typeof(BackgroundCloudWall), nameof(DrawPrefix)));
                Log("patched Structure.Draw");
            }
            catch (Exception e)
            {
                harmony.UnpatchSelf();
                Log("patch failed: " + e);
                LuaCsLogger.LogError("[AIC CloudWall] Structure.Draw patch failed: " + e);
            }
        }

        public void Dispose() => harmony?.UnpatchSelf();
        public void PreInitPatching() { }
        public void OnLoadCompleted() { }

        private static void Log(string message)
        {
            try
            {
                System.IO.File.AppendAllText(
                    System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "aic_cloudwall.log"),
                    DateTime.Now.ToString("HH:mm:ss") + "  " + message + Environment.NewLine);
            }
            catch { /* 日志失败不影响绘制 */ }
        }

        private static bool DrawPrefix(Structure __instance, SpriteBatch spriteBatch, bool editing, bool back)
        {
            if (__instance?.Prefab == null || spriteBatch == null) { return true; }

            string identifier = __instance.Prefab.Identifier.Value;
            if (identifier == null || !identifier.StartsWith("aic_cloudwall", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            Sprite sprite = __instance.Sprite;
            Texture2D texture = sprite?.Texture;
            if (texture == null) { return true; }

            Rectangle rect = __instance.Rect;
            if (rect.Width <= 0 || rect.Height <= 0) { return true; }

            // 同一帧可能被 back/front 两个 pass 各调一次，只画一次，另一趟仍然跳过原版绘制
            double now = Timing.TotalTime;
            if (now != lastDrawTime)
            {
                lastDrawTime = now;
                drawnThisFrame.Clear();
            }
            if (!drawnThisFrame.Add(__instance.ID)) { return false; }

            ContentXElement config = __instance.Prefab.ConfigElement;
            float speed = ParseFloat(config, "aic_scrollspeed", 12f);
            float alpha = Math.Clamp(ParseFloat(config, "aic_alpha", 255f), 0f, 255f);

            Color tint = __instance.SpriteColor;
            tint = new Color(tint.R, tint.G, tint.B, (byte)(tint.A * alpha / 255f));

            Rectangle source = sprite.SourceRect;
            float tileHeight = rect.Height;
            float tileWidth = MathF.Max(1f, tileHeight * source.Width / MathF.Max(1f, source.Height));
            float offset = (float)(now * speed) % tileWidth;
            if (offset < 0f) { offset += tileWidth; }

            // 结构的 Rect 在潜艇坐标系里（原版 Structure.Draw 也是这么换到屏幕坐标）：
            //   屏幕位置 = (rect.X + sub.DrawPosition.X, -(rect.Y + sub.DrawPosition.Y))
            Vector2 subOffset = __instance.Submarine?.DrawPosition ?? Vector2.Zero;
            float left = rect.X + subOffset.X;
            float right = left + rect.Width;
            float top = -(rect.Y + subOffset.Y);
            float depth = __instance.GetDrawDepth();

            for (float x = left - offset; x < right; x += tileWidth)
            {
                float x0 = MathF.Max(x, left);
                float x1 = MathF.Min(x + tileWidth, right);
                if (x1 - x0 < 0.5f) { continue; }

                float u0 = (x0 - x) / tileWidth;
                float u1 = (x1 - x) / tileWidth;
                int srcX = source.X + (int)MathF.Floor(u0 * source.Width);
                int srcW = Math.Max(1, (int)MathF.Ceiling((u1 - u0) * source.Width));
                if (srcX + srcW > source.Right) { srcW = source.Right - srcX; }
                if (srcW <= 0) { continue; }

                Rectangle sourcePart = new Rectangle(srcX, source.Y, srcW, source.Height);
                Rectangle dest = new Rectangle(
                    (int)MathF.Round(x0),
                    (int)MathF.Round(top),
                    Math.Max(1, (int)MathF.Round(x1 - x0)),
                    Math.Max(1, (int)MathF.Round(tileHeight)));

                spriteBatch.Draw(texture, dest, sourcePart, tint, 0f, Vector2.Zero, SpriteEffects.None, depth);
            }

            return false;
        }

        private static float ParseFloat(ContentXElement element, string name, float fallback)
        {
            string raw = element?.GetAttributeString(name, "");
            if (string.IsNullOrWhiteSpace(raw)) { return fallback; }
            return float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out float value)
                ? value
                : fallback;
        }
    }
}
#endif
