using System;
using Barotrauma;
using Barotrauma.Items.Components;
#if CLIENT
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
#endif

namespace AIC.Components
{
    /// <summary>
    /// 自绘持续光束：在同物品的 RepairTool 每次 Use 时记录时间，然后在绘制阶段
    /// 沿 RepairTool 的朝向画一条光束。长度取 RepairTool.Range（或用 BeamRange 覆盖），
    /// 所以没命中任何东西时也会画满整条射程。
    ///
    /// 只走场景绘制、不进光照贴图，所以 lights 指令关闭光照时依然可见。
    /// 参数：
    ///   beamrange       光束长度（0 = 用 RepairTool 的 Range）
    ///   beamwidth       光束核心宽度
    ///   beamr/g/b/a     颜色与透明度
    ///   beamfadetime    停止使用后光束残留时间（秒）
    ///   beamstartoffset 从枪口沿方向再往前偏移，避免光束盖住枪口贴图
    /// </summary>
    internal sealed class BeamVisual : ItemComponent
    {
        [Serialize(0f, IsPropertySaveable.Yes)] public float BeamRange { get; set; } = 0f;
        [Serialize(40f, IsPropertySaveable.Yes)] public float BeamWidth { get; set; } = 40f;
        [Serialize(255, IsPropertySaveable.Yes)] public int BeamR { get; set; } = 255;
        [Serialize(150, IsPropertySaveable.Yes)] public int BeamG { get; set; } = 150;
        [Serialize(60, IsPropertySaveable.Yes)] public int BeamB { get; set; } = 60;
        [Serialize(255, IsPropertySaveable.Yes)] public int BeamA { get; set; } = 255;
        [Serialize(0.2f, IsPropertySaveable.Yes)] public float BeamFadeTime { get; set; } = 0.2f;
        [Serialize(0f, IsPropertySaveable.Yes)] public float BeamStartOffset { get; set; } = 0f;

#if CLIENT
        private static Harmony harmony;
        private static Texture2D pixel;
        private double lastUse = -999.0;
#endif

        public BeamVisual(Item item, ContentXElement element) : base(item, element)
        {
            IsActive = true;
#if CLIENT
            EnsurePatched();
#endif
        }

        public override void Update(float deltaTime, Camera cam) { }

#if CLIENT
        private static void EnsurePatched()
        {
            if (harmony != null) { return; }
            harmony = new Harmony("aic.beamvisual");

            harmony.Patch(
                AccessTools.Method(typeof(RepairTool), nameof(RepairTool.Use), new[] { typeof(float), typeof(Character) }),
                postfix: new HarmonyMethod(typeof(BeamVisual), nameof(RepairUsePostfix)));

            harmony.Patch(
                AccessTools.Method(typeof(Holdable), nameof(Holdable.Draw),
                    new[] { typeof(SpriteBatch), typeof(bool), typeof(float), typeof(Color?) }),
                postfix: new HarmonyMethod(typeof(BeamVisual), nameof(HoldableDrawPostfix)));

            harmony.Patch(
                AccessTools.Method(typeof(Item), nameof(Item.Draw),
                    new[] { typeof(SpriteBatch), typeof(bool), typeof(bool), typeof(Color?), typeof(float?), typeof(float?) }),
                postfix: new HarmonyMethod(typeof(BeamVisual), nameof(ItemDrawPostfix)));
        }

        private static void RepairUsePostfix(RepairTool __instance)
        {
            BeamVisual beam = __instance?.Item?.GetComponent<BeamVisual>();
            if (beam != null) { beam.lastUse = Timing.TotalTime; }
        }

        private static void HoldableDrawPostfix(Holdable __instance, SpriteBatch spriteBatch)
        {
            Item item = __instance?.Item;
            if (item == null) { return; }
            item.GetComponent<BeamVisual>()?.DrawBeam(spriteBatch, item.GetDrawDepth() + 0.001f);
        }

        private static void ItemDrawPostfix(Item __instance, SpriteBatch spriteBatch, bool editing, bool back)
        {
            if (__instance == null || editing || back) { return; }
            // 手持物品由 Holdable.Draw 那一趟绘制，这里跳过避免重复
            if (__instance.ParentInventory?.Owner is Character) { return; }
            __instance.GetComponent<BeamVisual>()?.DrawBeam(spriteBatch, __instance.GetDrawDepth() + 0.001f);
        }

        private void DrawBeam(SpriteBatch spriteBatch, float depth)
        {
            if (Item == null || Item.Removed || Item.body == null) { return; }
            if (Timing.TotalTime - lastUse > Math.Max(0.05, BeamFadeTime)) { return; }

            RepairTool tool = Item.GetComponent<RepairTool>();
            if (tool == null) { return; }

            float range = BeamRange > 0f ? BeamRange : tool.Range;
            if (range <= 1f) { return; }

            float angle = Item.body.Rotation;
            Vector2 direction = new Vector2(MathF.Cos(angle), MathF.Sin(angle))
                * (Item.body.Dir >= 0 ? 1f : -1f);

            Vector2 origin = tool.TransformedBarrelPos + direction * BeamStartOffset;
            Vector2 end = origin + direction * range;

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
