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

            // GameScreen.DrawMap 每帧会先跑几趟 DrawBack（背层/光照缓冲），最后才用 DrawFront
            // 在主画面画一次（back=false）。背层那几趟里画云层会被写进光照缓冲，
            // 光照缓冲不是每帧重建，表现就是整块云层一明一灭地闪。
            // 这里只让主画面那一趟画，背层通道直接跳过原版 sprite。
            if (back) { return false; }

            Rectangle rect = __instance.Rect;
            if (rect.Width <= 0 || rect.Height <= 0) { return true; }

            // 每帧可能被多个绘制通道各调一次；这里每次都画，不再用 TotalTime 去重。
            // TotalTime 是逻辑帧（固定步长）刷新的，渲染帧率更高时连续两帧会拿到同一个值，
            // 去重会把第二帧整层跳过，表现就是整块云层闪烁。
            double now = Timing.TotalTime;

            ContentXElement config = __instance.Prefab.ConfigElement;
            float speed = ParseFloat(config, "aic_scrollspeed", 12f);
            float alpha = Math.Clamp(ParseFloat(config, "aic_alpha", 255f), 0f, 255f);

            Color tint = __instance.SpriteColor;
            tint = new Color(tint.R, tint.G, tint.B, (byte)(tint.A * alpha / 255f));

            Rectangle source = sprite.SourceRect;
            float tileHeight = rect.Height;
            float tileWidth = MathF.Max(1f, tileHeight * source.Width / MathF.Max(1f, source.Height));

            // 区域特别宽时限制平铺段数，避免一帧几百次 draw call
            const float MaxTiles = 96f;
            if (rect.Width / tileWidth > MaxTiles)
            {
                tileWidth = rect.Width / MaxTiles;
            }

            float offset = (float)(now * speed) % tileWidth;
            if (offset < 0f) { offset += tileWidth; }

            // 结构的 Rect 在潜艇坐标系里（原版 Structure.Draw 也是这么换到屏幕坐标）：
            //   屏幕位置 = (rect.X + sub.DrawPosition.X, -(rect.Y + sub.DrawPosition.Y))
            Vector2 subOffset = __instance.Submarine?.DrawPosition ?? Vector2.Zero;
            float left = rect.X + subOffset.X;
            float right = left + rect.Width;
            float top = -(rect.Y + subOffset.Y);
            // 用贴图自带的固定深度：两个云层深度不同，不会像 GetDrawDepth() 那样在同一位置打平而互相闪烁
            float depth = sprite.Depth;

            // 按整数像素边界逐段推进：相邻两段共用同一个边界，
            // 不会因为各自四舍五入而在接缝处留下 1px 空隙（拉大后表现为闪烁的细线）
            int cursorX = (int)MathF.Round(left);
            int topPx = (int)MathF.Round(top);
            int heightPx = Math.Max(1, (int)MathF.Round(tileHeight));

            for (float x = left - offset; x < right; x += tileWidth)
            {
                float segmentEnd = MathF.Min(x + tileWidth, right);
                int segmentEndX = (int)MathF.Round(segmentEnd);
                if (segmentEndX <= cursorX) { continue; }

                float u0 = (cursorX - x) / tileWidth;
                float u1 = (segmentEndX - x) / tileWidth;
                int srcX = source.X + (int)MathF.Floor(u0 * source.Width);
                int srcW = Math.Max(1, (int)MathF.Ceiling((u1 - u0) * source.Width));
                if (srcX + srcW > source.Right) { srcW = source.Right - srcX; }
                if (srcW <= 0) { continue; }

                spriteBatch.Draw(
                    texture,
                    new Rectangle(cursorX, topPx, segmentEndX - cursorX, heightPx),
                    new Rectangle(srcX, source.Y, srcW, source.Height),
                    tint, 0f, Vector2.Zero, SpriteEffects.None, depth);

                cursorX = segmentEndX;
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
