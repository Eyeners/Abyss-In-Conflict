using System;
using Barotrauma;
using Barotrauma.Items.Components;
#if CLIENT
using System.Collections.Generic;
using FarseerPhysics;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
#endif

namespace AIC.Components
{
    /// <summary>
    /// 自绘持续光束。
    ///
    /// 触发：RepairTool.UseProjSpecific(deltaTime, raystart, rayEnd) —— 客户端视觉路径，
    /// 参数直接是这一帧造伤射线的起点/终点（模拟单位，这里转成显示单位）。
    ///
    /// 绘制：GameScreen.DrawMap 结束后自己开一个 SpriteBatch 画，而不是挂在物品绘制上。
    /// 因为手持武器在开火时可能整个物品都不参与绘制（只靠 LightComponent 出光），
    /// 挂在 Holdable.Draw / Item.Draw 上会出现“射线有了但绘制根本没被调用”的情况。
    /// 这样画出来的光束也不经过光照贴图，lights 关闭时依然可见。
    /// </summary>
    internal sealed class BeamVisual : ItemComponent
    {
        [Serialize(40f, IsPropertySaveable.Yes)] public float BeamWidth { get; set; } = 40f;
        [Serialize(255, IsPropertySaveable.Yes)] public int BeamR { get; set; } = 255;
        [Serialize(150, IsPropertySaveable.Yes)] public int BeamG { get; set; } = 150;
        [Serialize(60, IsPropertySaveable.Yes)] public int BeamB { get; set; } = 60;
        [Serialize(255, IsPropertySaveable.Yes)] public int BeamA { get; set; } = 255;
        [Serialize(0.2f, IsPropertySaveable.Yes)] public float BeamFadeTime { get; set; } = 0.2f;

#if CLIENT
        private static Harmony harmony;
        private static Texture2D pixel;
        private static readonly List<BeamVisual> activeBeams = new List<BeamVisual>();

        private double lastUse;
        private Vector2 rayStart;
        private Vector2 rayEnd;
        private bool hasRay;

#endif

        public BeamVisual(Item item, ContentXElement element) : base(item, element)
        {
#if CLIENT
            EnsurePatched();
#endif
        }

#if CLIENT
        protected override void RemoveComponentSpecific()
        {
            base.RemoveComponentSpecific();
            if (!hasRay) { return; }
            activeBeams.Remove(this);
            hasRay = false;
        }

        private static void EnsurePatched()
        {
            if (harmony != null) { return; }
            var patch = new Harmony("aic.beamvisual");
            try
            {
                var useTool = AccessTools.Method(typeof(RepairTool), nameof(RepairTool.UseProjSpecific),
                    new[] { typeof(float), typeof(Vector2), typeof(Vector2) });
                var drawMap = AccessTools.Method(typeof(GameScreen), "DrawMap",
                    new[] { typeof(GraphicsDevice), typeof(SpriteBatch), typeof(double) });
                if (useTool == null || drawMap == null)
                {
                    throw new MissingMethodException("RepairTool.UseProjSpecific or GameScreen.DrawMap");
                }

                patch.Patch(useTool, postfix: new HarmonyMethod(typeof(BeamVisual), nameof(UseProjSpecificPostfix)));
                patch.Patch(drawMap, postfix: new HarmonyMethod(typeof(BeamVisual), nameof(DrawMapPostfix)));
                harmony = patch;
            }
            catch (Exception e)
            {
                patch.UnpatchSelf();
                LuaCsLogger.LogError("[AIC BeamVisual] patch failed: " + e.Message);
            }
        }

        private static void UseProjSpecificPostfix(RepairTool __instance, Vector2 raystart, Vector2 rayEnd)
        {
            BeamVisual beam = __instance?.Item?.GetComponent<BeamVisual>();
            if (beam == null || beam.Item.Removed) { return; }
            beam.lastUse = Timing.TotalTime;
            beam.rayStart = ConvertUnits.ToDisplayUnits(raystart);
            beam.rayEnd = ConvertUnits.ToDisplayUnits(rayEnd);
            if (!beam.hasRay)
            {
                activeBeams.Add(beam);
                beam.hasRay = true;
            }
        }

        /// <summary>DrawMap 结束时统一绘制光束（此时光照贴图已经合成完，光束不会被压暗）。</summary>
        private static void DrawMapPostfix(SpriteBatch spriteBatch)
        {
            if (spriteBatch == null || activeBeams.Count == 0) { return; }

            double now = Timing.TotalTime;
            for (int i = activeBeams.Count - 1; i >= 0; i--)
            {
                BeamVisual beam = activeBeams[i];
                if (beam.Item.Removed || now - beam.lastUse > Math.Max(0.05, beam.BeamFadeTime))
                {
                    activeBeams.RemoveAt(i);
                    beam.hasRay = false;
                }
            }
            if (activeBeams.Count == 0) { return; }

            Camera cam = Screen.Selected?.Cam;
            if (cam == null) { return; }

            bool batchOpen = false;
            try
            {
                spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.Additive, SamplerState.LinearClamp,
                    DepthStencilState.None, RasterizerState.CullNone, null, cam.Transform);
                batchOpen = true;

                foreach (BeamVisual beam in activeBeams)
                {
                    beam.DrawBeam(spriteBatch);
                }
            }
            catch (Exception)
            {
            }
            finally
            {
                if (batchOpen) { try { spriteBatch.End(); } catch { } }
            }
        }

        private void DrawBeam(SpriteBatch spriteBatch)
        {
            Vector2 a = MathUtils.FlipY(rayStart);
            Vector2 b = MathUtils.FlipY(rayEnd);
            float length = Vector2.Distance(a, b);
            if (length <= 1f) { return; }
            float rotation = MathF.Atan2(b.Y - a.Y, b.X - a.X);

            Color core = new Color(
                (byte)Math.Clamp(BeamR, 0, 255),
                (byte)Math.Clamp(BeamG, 0, 255),
                (byte)Math.Clamp(BeamB, 0, 255),
                (byte)Math.Clamp(BeamA, 0, 255));

            Texture2D beamTex = BeamTexture;
            if (beamTex != null)
            {
                // 原版核弹枪的蓝青色 tracer（ParticleAtlas 169,441 的 1x68 竖条），加法混合 + 紫色着色
                Rectangle src = new Rectangle(169, 441, 1, 68);
                float alpha = Math.Clamp(BeamA, 0, 255) / 255f;
                Color tint = new Color(
                    (byte)Math.Clamp(BeamR, 0, 255),
                    (byte)Math.Clamp(BeamG, 0, 255),
                    (byte)Math.Clamp(BeamB, 0, 255),
                    (byte)255) * alpha;

                // 贴图长轴是 Y，旋转 -90° 让 +Y 对齐射线方向；origin 放在起点端
                spriteBatch.Draw(beamTex, a, src, tint, rotation - MathHelper.PiOver2,
                    new Vector2(0.5f, 0f), new Vector2(BeamWidth, length / src.Height),
                    SpriteEffects.None, 0f);
                return;
            }

            Texture2D texture = Pixel;
            DrawQuad(spriteBatch, texture, a, length, BeamWidth * 3.0f, core * 0.18f, rotation, 0f);
            DrawQuad(spriteBatch, texture, a, length, BeamWidth * 1.6f, core * 0.45f, rotation, 0f);
            DrawQuad(spriteBatch, texture, a, length, BeamWidth, core, rotation, 0f);
        }

        private static Texture2D beamTexture;
        private static bool beamTextureTried;

        private Texture2D BeamTexture
        {
            get
            {
                if (beamTextureTried) { return beamTexture; }
                beamTextureTried = true;
                try
                {
                    string path = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Content", "Particles", "ParticleAtlas.png");
                    if (!System.IO.File.Exists(path))
                    {
                        return beamTexture;
                    }
                    using (System.IO.FileStream stream = System.IO.File.OpenRead(path))
                    {
                        beamTexture = Texture2D.FromStream(GameMain.Instance.GraphicsDevice, stream);
                    }
                }
                catch (Exception)
                {
                }
                return beamTexture;
            }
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
