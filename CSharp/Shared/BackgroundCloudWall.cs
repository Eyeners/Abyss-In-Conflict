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
        private static int callLog;
        private static double nextDiagnostic;

        /// <summary>前 40 次绘制调用的诊断记录，用来确认每帧被哪几条绘制通道各调了一次。</summary>
        private static void LogCall(Structure structure, SpriteBatch batch, bool editing, bool back)
        {
            if (callLog >= 40) { return; }
            callLog++;
            try
            {
                Log("call#" + callLog + " back=" + back + " editing=" + editing
                    + " batch=" + batch?.GetHashCode() + " screen=" + (Screen.Selected?.GetType().Name ?? "-")
                    + " id=" + structure?.ID + " rect=" + structure?.Rect);
            }
            catch { }
        }

        public void Initialize()
        {
            harmony = new Harmony("aic.background.cloudwall");
            try
            {
                harmony.Patch(
                    AccessTools.Method(typeof(Structure), nameof(Structure.Draw),
                        new[] { typeof(SpriteBatch), typeof(bool), typeof(bool) }),
                    prefix: new HarmonyMethod(typeof(BackgroundCloudWall), nameof(DrawPrefix)));

                // 带 damageEffect 的 4 参重载是真正的绘制实现。只打 3 参重载时，
                // 走 4 参直调的那几趟会退回原版绘制 —— 表现就是背景在“正确缩放”和
                // “原始贴图”之间来回闪。两个重载都要拦。
                harmony.Patch(
                    AccessTools.Method(typeof(Structure), nameof(Structure.Draw),
                        new[] { typeof(SpriteBatch), typeof(bool), typeof(bool), typeof(Effect) }),
                    prefix: new HarmonyMethod(typeof(BackgroundCloudWall), nameof(DrawPrefixWithEffect)));
                Log("patched Structure.Draw (3-arg and 4-arg)");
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

        private static bool DrawPrefixWithEffect(Structure __instance, SpriteBatch spriteBatch, bool editing, bool back, Effect damageEffect)
        {
            return DrawPrefix(__instance, spriteBatch, editing, back);
        }

        private static bool DrawPrefix(Structure __instance, SpriteBatch spriteBatch, bool editing, bool back)
        {
            if (__instance?.Prefab == null || spriteBatch == null) { return true; }

            string identifier = __instance.Prefab.Identifier.Value;
            if (identifier == null || !IsCloudWallIdentifier(identifier))
            {
                return true;
            }

            Sprite sprite = __instance.Sprite;
            Texture2D texture = sprite?.Texture;
            if (texture == null) { return true; }

            // 诊断：把所有 aic_ 背景结构的实际参数记下来，便于确认画面里到底画了什么
            if (identifier.StartsWith("aic_", StringComparison.OrdinalIgnoreCase) && Timing.TotalTime >= nextDiagnostic)
            {
                nextDiagnostic = Timing.TotalTime + 1.0;
                Sprite spr = sprite;
                Log("diag " + identifier
                    + " rect=" + __instance.Rect
                    + " texScale=" + __instance.TextureScale
                    + " scale=" + __instance.Scale
                    + " spriteDepth=" + spr.Depth
                    + " drawDepth=" + __instance.GetDrawDepth()
                    + " tex=" + spr.SourceRect);
            }

            Rectangle rect = __instance.Rect;
            if (rect.Width <= 0 || rect.Height <= 0) { return true; }

            LogCall(__instance, spriteBatch, editing, back);

            // 原版结构在每个绘制通道里都会画；这里同样每次都画，不做去重。
            // （用 Timing.TotalTime 去重会把同一逻辑帧里的第二次渲染整层跳过，表现为整块闪。）
            double now = Timing.TotalTime;

            ContentXElement config = __instance.Prefab.ConfigElement;
            float speed = ParseFloat(config, "aic_scrollspeed", 12f);
            float alpha = Math.Clamp(ParseFloat(config, "aic_alpha", 255f), 0f, 255f);

            Color tint = __instance.SpriteColor;
            // aic_tint：整体亮度倍率 0~255。背景层在强环境光下会被光照贴图乘到接近满亮，
            // 想压暗（避免过曝）就把它调低；和 aic_alpha 独立。
            float tintScale = Math.Clamp(ParseFloat(config, "aic_tint", 255f), 0f, 255f) / 255f;
            tint = new Color(
                (byte)Math.Clamp(tint.R * tintScale, 0f, 255f),
                (byte)Math.Clamp(tint.G * tintScale, 0f, 255f),
                (byte)Math.Clamp(tint.B * tintScale, 0f, 255f),
                (byte)(tint.A * alpha / 255f));

            Rectangle source = sprite.SourceRect;
            float aspect = source.Height / (float)MathF.Max(1, source.Width);

            // 平铺尺寸以「原版结构的贴图尺寸」为基准：source * TextureScale * Scale。
            // 这样编辑器里调整材质缩放（texturescale）或结构缩放（scale）时，背景层会跟着变。
            // aic_tilescale 在这个基准上再乘倍数；aic_tilewidth 则直接指定世界宽度（两者二选一）。
            float nativeWidth = source.Width * __instance.TextureScale.X * MathF.Max(0.01f, __instance.Scale);
            float nativeHeight = source.Height * __instance.TextureScale.Y * MathF.Max(0.01f, __instance.Scale);
            float tileScale = MathF.Max(0.01f, ParseFloat(config, "aic_tilescale", 1f));
            float explicitWidth = ParseFloat(config, "aic_tilewidth", 0f);

            float tileWidth;
            float tileHeight;
            if (explicitWidth > 0f)
            {
                tileWidth = explicitWidth;
                tileHeight = tileWidth * aspect;
            }
            else
            {
                tileWidth = MathF.Max(16f, nativeWidth * tileScale);
                tileHeight = MathF.Max(16f, nativeHeight * tileScale);
            }

            // 极端情况下限制一下单结构平铺数量
            const float MaxTilesPerAxis = 64f;
            if (rect.Width / tileWidth > MaxTilesPerAxis) { tileWidth = rect.Width / MaxTilesPerAxis; }
            if (rect.Height / tileHeight > MaxTilesPerAxis) { tileHeight = rect.Height / MaxTilesPerAxis; }

            float offset = (float)(now * speed) % tileWidth;
            if (offset < 0f) { offset += tileWidth; }

            // 结构的 Rect 在潜艇坐标系里（原版 Structure.Draw 也是这么换到屏幕坐标）：
            //   屏幕位置 = (rect.X + sub.DrawPosition.X, -(rect.Y + sub.DrawPosition.Y))
            Vector2 subOffset = __instance.Submarine?.DrawPosition ?? Vector2.Zero;
            float left = rect.X + subOffset.X;
            float top = -(rect.Y + subOffset.Y);
            // 用原版 Structure.GetDrawDepth() 算深度（带潜艇/船体层级，遮挡关系和原版一致），
            // 再叠加一个由 sprite.Depth 决定的小偏移：同一条潜艇里多层云如果拿到相同的
            // GetDrawDepth()，镜头上下移动时会互相抢层而闪烁；加上固定偏移后相对顺序恒定。
            float depth = __instance.GetDrawDepth() + sprite.Depth * 0.01f;

            int leftPx = (int)MathF.Round(left);
            int topPx = (int)MathF.Round(top);
            int rightPx = leftPx + Math.Max(1, (int)MathF.Round(rect.Width));
            int bottomPx = topPx + Math.Max(1, (int)MathF.Round(rect.Height));

            // 多铺一列：滚动偏移会让整排图案左移，只铺 ceil(W/tileW) 列时
            // 最右边会空出一条（最多一个 tile 宽）。多了这一列就从右侧补回来，形成环绕。
            int columns = Math.Max(1, (int)MathF.Ceiling(rect.Width / tileWidth) + 1);

            // 垂直方向：默认按固定高度平铺；top/bottom 只画一条固定高度的带，
            // 贴在结构的上/下边缘，用来做「天空在最上、沙地在脚下、云海在最下」的分层。
            float bottom = top + rect.Height;
            string anchor = (config?.GetAttributeString("aic_anchor", "tile") ?? "tile").Trim().ToLowerInvariant();
            int rows;
            float firstRowTop;
            if (anchor == "top")
            {
                rows = 1;
                firstRowTop = top;
            }
            else if (anchor == "bottom")
            {
                rows = 1;
                firstRowTop = bottom - tileHeight;
            }
            else
            {
                rows = Math.Max(1, (int)MathF.Ceiling(rect.Height / tileHeight));
                firstRowTop = top;
            }

            for (int column = 0; column < columns; column++)
            {
                float cellLeft = left - offset + column * tileWidth;
                float cellRight = cellLeft + tileWidth;
                int x0 = Math.Max(leftPx, (int)MathF.Round(cellLeft));
                int x1 = Math.Min(rightPx, (int)MathF.Round(cellRight));
                if (x1 <= x0) { continue; }

                float u0 = (x0 - cellLeft) / tileWidth;
                float u1 = (x1 - cellLeft) / tileWidth;
                int srcX = source.X + (int)MathF.Floor(u0 * source.Width);
                int srcW = Math.Max(1, (int)MathF.Ceiling((u1 - u0) * source.Width));
                if (srcX + srcW > source.Right) { srcW = source.Right - srcX; }
                if (srcW <= 0) { continue; }

                for (int row = 0; row < rows; row++)
                {
                    float cellTop = firstRowTop + row * tileHeight;
                    float cellBottom = cellTop + tileHeight;
                    int y0 = Math.Max(topPx, (int)MathF.Round(cellTop));
                    int y1 = Math.Min(bottomPx, (int)MathF.Round(cellBottom));
                    if (y1 <= y0) { continue; }

                    float v0 = (y0 - cellTop) / tileHeight;
                    float v1 = (y1 - cellTop) / tileHeight;
                    int srcY = source.Y + (int)MathF.Floor(v0 * source.Height);
                    int srcH = Math.Max(1, (int)MathF.Ceiling((v1 - v0) * source.Height));
                    if (srcY + srcH > source.Bottom) { srcH = source.Bottom - srcY; }
                    if (srcH <= 0) { continue; }

                    spriteBatch.Draw(
                        texture,
                        new Rectangle(x0, y0, x1 - x0, y1 - y0),
                        new Rectangle(srcX, srcY, srcW, srcH),
                        tint, 0f, Vector2.Zero, SpriteEffects.None, depth);
                }
            }

            return false;
        }

        private static bool IsCloudWallIdentifier(string identifier)
        {
            // 会滚动的层走自绘（需要按时间偏移平铺）；静态背景层交给原版 Structure.Draw。
            return identifier.StartsWith("aic_cloudwall", StringComparison.OrdinalIgnoreCase)
                || identifier.StartsWith("aic_cloudsea", StringComparison.OrdinalIgnoreCase)
                || identifier.StartsWith("aic_cloud_fg", StringComparison.OrdinalIgnoreCase);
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
