using System;
using Barotrauma;
using Barotrauma.Items.Components;
#if CLIENT
using System.Collections.Generic;
using System.Reflection;
using Barotrauma.LuaCs;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
#endif

namespace AIC.Components
{
    /// <summary>
    /// 后景装饰物（树、水草、挂饰）的“视差 + 摆动”组件。
    ///
    /// 视差位移公式与 SET 燃烬的 ParallaxController 一致：
    ///   pos = (world.X, -world.Y) - (worldPos - cam.WorldViewCenter) * ParallaxDepth * 0.0001
    /// 区别是本组件在绘制时把 sprite 按行切片，按正弦风场做横向位移，根部固定、顶部摆幅最大。
    ///
    /// 用法（物品 XML 内）：
    ///   &lt;BackgroundSway ParallaxDepth="800" Amplitude="10" Frequency="0.45" Slices="10" AnchorFraction="0.18" /&gt;
    ///
    /// 注意：同一物品不要再挂 SET 燃烬的 ParallaxController，否则两家的 draw 前缀都会画一遍。
    /// </summary>
    internal sealed class BackgroundSway : ItemComponent
    {
        /// <summary>视差深度，0 表示不参与视差。SET 燃烬用同一语义（1000 ≈ 0.1 像素/像素）。</summary>
        [Serialize(0f, IsPropertySaveable.Yes)] public float ParallaxDepth { get; set; }

        /// <summary>顶部最大横向摆幅（源图像素）。</summary>
        [Serialize(8f, IsPropertySaveable.Yes)] public float Amplitude { get; set; } = 8f;

        /// <summary>摆动频率（Hz）。</summary>
        [Serialize(0.45f, IsPropertySaveable.Yes)] public float Frequency { get; set; } = 0.45f;

        /// <summary>相位，0 时按物品 ID 自动错开，避免整片同步摆。</summary>
        [Serialize(0f, IsPropertySaveable.Yes)] public float Phase { get; set; }

        /// <summary>纵向切分数，1~32。越多越平滑，绘制调用也越多。</summary>
        [Serialize(10, IsPropertySaveable.Yes)] public int Slices { get; set; } = 10;

        /// <summary>根部固定比例（0~0.95），这一段完全不摆。</summary>
        [Serialize(0.18f, IsPropertySaveable.Yes)] public float AnchorFraction { get; set; } = 0.18f;

        /// <summary>整体摆幅缩放，留作阵风/天气接入。</summary>
        [Serialize(1f, IsPropertySaveable.Yes)] public float GustScale { get; set; } = 1f;

        public BackgroundSway(Item item, ContentXElement element) : base(item, element)
        {
            if (Phase == 0f && item != null)
            {
                Phase = (item.ID % 97) * 0.13f;
            }
#if CLIENT
            BackgroundSwayDraw.EnsurePatched();
            BackgroundSwayDraw.DebugLog("ctor item=" + (item?.Name ?? "?") + " id=" + (item?.ID ?? -1)
                + " depth=" + ParallaxDepth + " amp=" + Amplitude + " slices=" + Slices);
#endif
        }

#if CLIENT
        internal bool Draw(SpriteBatch batch)
        {
            if (batch == null) { return false; }
            Sprite sprite = Item?.Sprite;
            if (sprite?.Texture == null) { return false; }

            Screen screen = Screen.Selected;
            if (screen == null) { return false; }
            Camera cam = screen.Cam;
            if (cam == null) { return false; }

            int slices = Math.Clamp(Slices, 1, 32);
            Rectangle src = sprite.SourceRect;
            int sliceHeight = Math.Max(1, src.Height / slices);
            float scale = Item.Scale;
            float rotation = Item.Rotation;
            Color color = Item.GetSpriteColor(null, false);
            float depth = Item.GetDrawDepth();

            Vector2 world = Item.WorldPosition;
            Vector2 offset = world - cam.WorldViewCenter;
            offset.Y = -offset.Y;
            Vector2 drawPos = new Vector2(world.X, -world.Y) - offset * (ParallaxDepth * 0.0001f);
            BackgroundSwayDraw.LogDrawn(Item, drawPos, ParallaxDepth);

            float time = (float)Timing.TotalTime;
            float gust = Math.Max(0f, GustScale);
            for (int i = 0; i < slices; i++)
            {
                int y = src.Y + i * sliceHeight;
                int height = (i == slices - 1) ? src.Height - i * sliceHeight : sliceHeight;
                if (height <= 0) { break; }

                // t: 0 = 根部，1 = 顶部
                float t = 1f - (i + 0.5f) / slices;
                float weight = SmoothStep(AnchorFraction, 1f, t);
                float sway = MathF.Sin(time * Frequency * 6.2831853f + Phase + t * 1.1f)
                             * Amplitude * weight * weight * gust;

                Rectangle sliceSrc = new Rectangle(src.X, y, src.Width, height);
                // 每一片都以整张 sprite 的锚点为旋转中心，切片后锚点要跟着上移
                Vector2 origin = new Vector2(sprite.Origin.X, sprite.Origin.Y - i * sliceHeight);
                batch.Draw(
                    sprite.Texture,
                    drawPos + new Vector2(sway, 0f),
                    sliceSrc,
                    color,
                    rotation,
                    origin,
                    scale,
                    Item.SpriteEffects,
                    depth);
            }
            return true;
        }

        private static float SmoothStep(float edge0, float edge1, float x)
        {
            float span = MathF.Max(1e-5f, edge1 - edge0);
            float t = Math.Clamp((x - edge0) / span, 0f, 1f);
            return t * t * (3f - 2f * t);
        }
#endif
    }

#if CLIENT
    /// <summary>Item.Draw 前缀：只接管挂了 BackgroundSway 的物品，其余原样放行。</summary>
    internal static class BackgroundSwayDraw
    {
        private static Harmony harmony;
        private static bool failed;
        private static readonly HashSet<int> drawnOnce = new HashSet<int>();
        private static string logPath;

        internal static void EnsurePatched()
        {
            if (harmony != null || failed) { return; }
            try
            {
                harmony = new Harmony("aic.background.sway");
                harmony.Patch(
                    AccessTools.Method(typeof(Item), nameof(Item.Draw), new[] { typeof(SpriteBatch), typeof(bool), typeof(bool) }),
                    prefix: new HarmonyMethod(typeof(BackgroundSwayDraw), nameof(Prefix)));
                System.Reflection.MethodInfo draw6 = null;
                foreach (System.Reflection.MethodInfo candidate in typeof(Item).GetMethods(
                             System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
                {
                    if (candidate.Name == nameof(Item.Draw) && candidate.GetParameters().Length == 6) { draw6 = candidate; break; }
                }
                if (draw6 != null)
                {
                    harmony.Patch(draw6, prefix: new HarmonyMethod(typeof(BackgroundSwayDraw), nameof(Draw6Prefix)));
                    DebugLog("patched Item.Draw/6 (diagnostic)");
                }
                DebugLog("patched Item.Draw/3");
            }
            catch (Exception e)
            {
                failed = true;
                harmony = null;
                DebugLog("patch failed: " + e);
                LuaCsLogger.LogError("[AIC BackgroundSway] Item.Draw patch failed: " + e);
            }
        }

        internal static void DebugLog(string message)
        {
            try
            {
                logPath ??= System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "aic_bg_sway.log");
                System.IO.File.AppendAllText(logPath, DateTime.Now.ToString("HH:mm:ss") + "  " + message + Environment.NewLine);
            }
            catch { /* 日志失败不影响绘制 */ }
        }

        internal static void LogDrawn(Item item, Vector2 drawPos, float depth)
        {
            if (item == null || !drawnOnce.Add(item.ID)) { return; }
            DebugLog("draw " + item.Name + " id=" + item.ID + " pos=" + (int)drawPos.X + "," + (int)drawPos.Y + " depth=" + depth);
        }

        private static bool Prefix(Item __instance, SpriteBatch spriteBatch, bool editing, bool back)
        {
            if (__instance == null) { return true; }
            BackgroundSway sway = __instance.GetComponent<BackgroundSway>();
            if (sway == null) { return true; }
            // 同一物品若已被 SET 燃烬视差接管，就不要再画一遍
            if (HasForeignParallax(__instance)) { return true; }
            return !sway.Draw(spriteBatch);
        }

        /// <summary>诊断用：确认编辑器/世界渲染是否绕过了 /3 直接调 /6。</summary>
        private static void Draw6Prefix(Item __instance, bool editing, bool back)
        {
            if (__instance == null) { return; }
            if (__instance.GetComponent<BackgroundSway>() == null) { return; }
            if (!drawnOnce.Contains(-__instance.ID))
            {
                drawnOnce.Add(-__instance.ID);
                DebugLog("draw6 " + __instance.Name + " id=" + __instance.ID + " editing=" + editing + " back=" + back);
            }
        }

        private static bool HasForeignParallax(Item item)
        {
            List<ItemComponent> components = item.Components;
            if (components != null)
            {
                for (int i = 0; i < components.Count; i++)
                {
                    ItemComponent component = components[i];
                    if (component != null && component.GetType().Name == "ParallaxController") { return true; }
                }
            }
            return IsLinkedBySetParallax(item.ID);
        }

        private static MethodInfo setDepthLookup;
        private static bool setLookupResolved;

        /// <summary>
        /// SET 燃烬的视差是「控制器物品连线目标物品」实现的，深度表挂在它的静态 ParallaxManager 上。
        /// 这里反射查一次：命中的物品交给 SET 画，避免同一棵树被画两遍。
        /// </summary>
        private static bool IsLinkedBySetParallax(int entityId)
        {
            if (!setLookupResolved)
            {
                setLookupResolved = true;
                foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type type = null;
                    try { type = assembly.GetType("SETBurningAsh.Parallax.ParallaxManager", false); }
                    catch { type = null; }
                    if (type == null) { continue; }
                    setDepthLookup = type.GetMethod("TryGetParallaxDepth", BindingFlags.Public | BindingFlags.Static);
                    if (setDepthLookup != null) { break; }
                }
            }
            if (setDepthLookup == null) { return false; }
            try
            {
                object[] arguments = { entityId, 0f };
                return (bool)setDepthLookup.Invoke(null, arguments);
            }
            catch
            {
                return false;
            }
        }
    }
#endif
}
