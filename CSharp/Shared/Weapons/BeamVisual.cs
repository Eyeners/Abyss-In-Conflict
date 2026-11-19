using System;
using Barotrauma;
using Barotrauma.Items.Components;
#if CLIENT
using FarseerPhysics;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
#endif

namespace AIC.Components
{
    /// <summary>
    /// 自绘持续光束：拦截 RepairTool 的客户端视觉方法 UseProjSpecific(deltaTime, raystart, rayEnd)，
    /// 直接用它算好的射线起点/终点来画光束，所以和造伤射线完全一致，未命中时也会画满整条射程。
    ///
    /// UseProjSpecific 是客户端渲染路径（服务端只跑伤害逻辑），因此不会出现“服务端 Use 不触发、光束不画”的问题。
    /// 光束走场景绘制、不进光照贴图，lights 指令关闭光照时依然可见。
    ///
    /// 参数：
    ///   beamwidth       光束核心宽度
    ///   beamr/g/b/a     颜色与透明度
    ///   beamfadetime    停止使用后残留时间（秒）
    ///   beamstartoffset 仅在拿不到原生射线时用于向后偏移起点
    /// </summary>
    internal sealed class BeamVisual : ItemComponent
    {
        [Serialize(40f, IsPropertySaveable.Yes)] public float BeamWidth { get; set; } = 40f;
        [Serialize(255, IsPropertySaveable.Yes)] public int BeamR { get; set; } = 255;
        [Serialize(150, IsPropertySaveable.Yes)] public int BeamG { get; set; } = 150;
        [Serialize(60, IsPropertySaveable.Yes)] public int BeamB { get; set; } = 60;
        [Serialize(255, IsPropertySaveable.Yes)] public int BeamA { get; set; } = 255;
        [Serialize(0.2f, IsPropertySaveable.Yes)] public float BeamFadeTime { get; set; } = 0.2f;
        [Serialize(0f, IsPropertySaveable.Yes)] public float BeamStartOffset { get; set; } = 0f;

#if CLIENT
        internal static void Log(string message)
        {
            try
            {
                System.IO.File.AppendAllText(
                    System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "aic_beam.log"),
                    DateTime.Now.ToString("HH:mm:ss") + "  " + message + Environment.NewLine);
            }
            catch { }
        }

        private static int logCount;
        private static Harmony harmony;
        private static Texture2D pixel;
        private double lastUse = -999.0;
        private Vector2 rayStart;
        private Vector2 rayEnd;
        private bool hasRay;
#endif

        public BeamVisual(Item item, ContentXElement element) : base(item, element)
        {
            IsActive = true;
#if CLIENT
            Log("ctor item=" + (item?.Prefab?.Identifier.Value ?? "null"));
            EnsurePatched();
#endif
        }

        public override void Update(float deltaTime, Camera cam) { }

#if CLIENT
        private static void EnsurePatched()
        {
            if (harmony != null) { return; }
            try
            {
            harmony = new Harmony("aic.beamvisual");

            // 客户端视觉路径：参数里直接带着这一帧的射线起点/终点
            harmony.Patch(
                AccessTools.Method(typeof(RepairTool), nameof(RepairTool.UseProjSpecific),
                    new[] { typeof(float), typeof(Vector2), typeof(Vector2) }),
                postfix: new HarmonyMethod(typeof(BeamVisual), nameof(UseProjSpecificPostfix)));

            harmony.Patch(
                AccessTools.Method(typeof(Holdable), nameof(Holdable.Draw),
                    new[] { typeof(SpriteBatch), typeof(bool), typeof(float), typeof(Color?) }),
                postfix: new HarmonyMethod(typeof(BeamVisual), nameof(HoldableDrawPostfix)));

            harmony.Patch(
                AccessTools.Method(typeof(Item), nameof(Item.Draw),
                    new[] { typeof(SpriteBatch), typeof(bool), typeof(bool), typeof(Color?), typeof(float?), typeof(float?) }),
                postfix: new HarmonyMethod(typeof(BeamVisual), nameof(ItemDrawPostfix)));
            Log("patched ok");
            }
            catch (Exception e)
            {
                Log("patch failed: " + e);
                LuaCsLogger.LogError("[AIC BeamVisual] patch failed: " + e.Message);
            }
        }

        private static void UseProjSpecificPostfix(RepairTool __instance, Vector2 raystart, Vector2 rayEnd)
        {
            BeamVisual beam = __instance?.Item?.GetComponent<BeamVisual>();
            if (beam == null) { return; }
            beam.lastUse = Timing.TotalTime;
            // UseProjSpecific 传进来的是模拟单位，绘制要用显示单位
            beam.rayStart = ConvertUnits.ToDisplayUnits(raystart);
            beam.rayEnd = ConvertUnits.ToDisplayUnits(rayEnd);
            beam.hasRay = true;
            Log("ray item=" + (__instance.Item?.Prefab?.Identifier.Value ?? "?") + " start=" + beam.rayStart + " end=" + beam.rayEnd + " len=" + Vector2.Distance(beam.rayStart, beam.rayEnd).ToString("F0"));
        }

        private static void HoldableDrawPostfix(Holdable __instance, SpriteBatch spriteBatch)
        {
            Item item = __instance?.Item;
            if (item == null) { return; }
            BeamVisual beam = item.GetComponent<BeamVisual>();
            if (beam != null && logCount < 8)
            {
                logCount++;
                Log("holdable draw item=" + (item.Prefab?.Identifier.Value ?? "?"));
            }
            beam?.DrawBeam(spriteBatch, item.GetDrawDepth() + 0.001f);
        }

        private static void ItemDrawPostfix(Item __instance, SpriteBatch spriteBatch, bool editing, bool back)
        {
            if (__instance == null || editing || back) { return; }
            // 手持物品有时走 Holdable.Draw、有时走 Item.Draw，两边都接，实际每帧只会跑其中一条
            BeamVisual beam = __instance.GetComponent<BeamVisual>();
            if (beam != null && logCount < 8)
            {
                logCount++;
                Log("item draw item=" + (__instance.Prefab?.Identifier.Value ?? "?"));
            }
            beam?.DrawBeam(spriteBatch, __instance.GetDrawDepth() + 0.001f);
        }

        private void DrawBeam(SpriteBatch spriteBatch, float depth)
        {
            if (Item == null || Item.Removed) { return; }
            double age = Timing.TotalTime - lastUse;
            if (logCount < 8) { logCount++; Log("draw attempt item=" + (Item.Prefab?.Identifier.Value ?? "?") + " age=" + age.ToString("F2") + " hasRay=" + hasRay); }
            if (age > Math.Max(0.05, BeamFadeTime)) { return; }

            Vector2 origin;
            Vector2 end;

            if (hasRay)
            {
                origin = rayStart;
                end = rayEnd;
            }
            else
            {
                // 兜底：没有原生射线时按 RepairTool 朝向自己算一条
                RepairTool tool = Item.GetComponent<RepairTool>();
                if (tool == null || Item.body == null) { return; }
                float range = tool.Range;
                if (range <= 1f) { return; }
                float angle = Item.body.Rotation;
                Vector2 direction = new Vector2(MathF.Cos(angle), MathF.Sin(angle))
                    * (Item.body.Dir >= 0 ? 1f : -1f);
                origin = tool.TransformedBarrelPos + direction * BeamStartOffset;
                end = origin + direction * range;
            }

            Vector2 a = MathUtils.FlipY(origin);
            Vector2 b = MathUtils.FlipY(end);
            float length = Vector2.Distance(a, b);
            if (length <= 1f) { return; }
            float rotation = MathF.Atan2(b.Y - a.Y, b.X - a.X);

            Color core = new Color(
                (byte)Math.Clamp(BeamR, 0, 255),
                (byte)Math.Clamp(BeamG, 0, 255),
                (byte)Math.Clamp(BeamB, 0, 255),
                (byte)Math.Clamp(BeamA, 0, 255));

            Texture2D texture = Pixel;
            DrawQuad(spriteBatch, texture, a, length, BeamWidth * 3.0f, core * 0.18f, rotation, depth - 0.0002f);
            DrawQuad(spriteBatch, texture, a, length, BeamWidth * 1.6f, core * 0.45f, rotation, depth - 0.0001f);
            DrawQuad(spriteBatch, texture, a, length, BeamWidth, core, rotation, depth);
        }

        private static void DrawQuad(SpriteBatch batch, Texture2D texture, Vector2 start, float length,
            float width, Color color, float rotation, float depth)
        {
            batch.Draw(texture, start, null, color, rotation,
                new Vector2(0f, 0.5f), new Vector2(length, Math.Max(1f, width)),
                SpriteEffects.None, depth);
        }

        private static Texture2D Pixel
        {
            get
            {
                if (pixel == null || pixel.IsDisposed)
                {
                    pixel = new Texture2D(GameMain.Instance.GraphicsDevice, 1, 1);
                    pixel.SetData(new[] { Color.White });
                }
                return pixel;
            }
        }
#endif
    }
}
