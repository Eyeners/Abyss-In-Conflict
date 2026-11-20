#if CLIENT
using System;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace AIC.Components
{
    /// <summary>
    /// 树类背景贴画（identifier 以 aic_tree 开头）的“刚体式摇摆”。
    ///
    /// 结构没有可动的物理刚体和关节，所以不是真正的物理模拟，而是绘制时
    /// 以底部根部为支点做整体小角度摆动（像一根被风吹的刚性杆），
    /// 视觉效果接近刚体摆动，开销只有一次额外的旋转绘制。
    ///
    /// 幅度/频率在下面常量里调；相位按结构 ID 打散，避免整片树同步摆。
    /// </summary>
    public sealed class TreeSway : IAssemblyPlugin
    {
        private const float Frequency = 0.5f;      // Hz
        private const float MaxAngleDegrees = 1.4f; // 最大摆角（度）

        private Harmony harmony;

        public void Initialize()
        {
            harmony = new Harmony("aic.treesway");
            try
            {
                harmony.Patch(
                    AccessTools.Method(typeof(Structure), nameof(Structure.Draw),
                        new[] { typeof(SpriteBatch), typeof(bool), typeof(bool) }),
                    prefix: new HarmonyMethod(typeof(TreeSway), nameof(DrawPrefix)));

                harmony.Patch(
                    AccessTools.Method(typeof(Structure), nameof(Structure.Draw),
                        new[] { typeof(SpriteBatch), typeof(bool), typeof(bool), typeof(Effect) }),
                    prefix: new HarmonyMethod(typeof(TreeSway), nameof(DrawPrefixWithEffect)));
            }
            catch (Exception e)
            {
                harmony.UnpatchSelf();
                LuaCsLogger.LogError("[AIC TreeSway] patch failed: " + e.Message);
            }
        }

        public void Dispose() => harmony?.UnpatchSelf();
        public void PreInitPatching() { }
        public void OnLoadCompleted() { }

        private static bool DrawPrefix(Structure __instance, SpriteBatch batch) => Draw(__instance, batch);
        private static bool DrawPrefixWithEffect(Structure __instance, SpriteBatch batch, Effect effect) => Draw(__instance, batch);

        private static bool Draw(Structure structure, SpriteBatch batch)
        {
            if (structure?.Prefab?.Sprite == null || batch == null) { return true; }
            string id = structure.Prefab.Identifier.Value ?? string.Empty;
            if (!id.StartsWith("aic_tree", StringComparison.Ordinal)) { return true; }

            Sprite sprite = structure.Prefab.Sprite;
            if (sprite.Texture == null) { return true; }

            Rectangle src = sprite.SourceRect;
            if (src.Width <= 0 || src.Height <= 0) { return true; }

            Rectangle rect = structure.Rect;
            // 以矩形底边中点为支点：世界坐标 y 向上，FlipY 后就是屏幕上的底部
            Vector2 anchor = MathUtils.FlipY(new Vector2(rect.Center.X, rect.Y));

            float scale = structure.Scale;
            float phase = (structure.ID % 97) * 0.31f;
            float angle = MathF.Sin((float)Timing.TotalTime * Frequency * 6.2831853f + phase)
                          * MathHelper.ToRadians(MaxAngleDegrees);

            // 原点用像素单位（底边中点），保证是绕根部旋转而不是绕贴图中心
            Vector2 origin = new Vector2(src.Width * 0.5f, src.Height);
            float depth = Math.Min(structure.GetDrawDepth(), 0.999f);

            batch.Draw(sprite.Texture, anchor, src, Color.White, angle, origin, scale, sprite.effects, depth);
            return false;
        }
    }
}
#endif
