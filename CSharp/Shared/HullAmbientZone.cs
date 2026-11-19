using System;
using Barotrauma;
using Barotrauma.Items.Components;
#if CLIENT
using System.Collections.Generic;
using Barotrauma.Lights;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
#endif

namespace AIC.Components
{
    /// <summary>
    /// 区域环境光。
    ///
    /// 1. hull 环境光：把所在潜艇所有 Hull 的 AmbientLight 设为指定颜色。
    ///    引擎会把 hull 矩形画成一块平光（LightManager.RenderLightMap），
    ///    所以整块区域均匀、无衰减、无阴影，适合开阔场景的底光。
    /// 2. 手持物提亮：引擎渲染光照贴图时会把角色手里的物品画成纯黑剪影
    ///    （LightManager.DrawCharacters → Item.Draw(..., Color.Black, ...)），
    ///    这里把这一趟的黑色换成亮色，否则补多少光手持物都是黑的。
    ///
    /// 参数：
    ///   r/g/b/a              hull 环境光颜色，a 同时是强度
    ///   brightenhelditems    是否提亮手持物
    ///   helditembrightness   手持物提亮强度 0~255
    ///   disableshadowcasting 是否关掉同艇所有灯的阴影
    ///
    /// 光照是客户端渲染，效果都用 #if CLIENT 包住；换关/读档后 hull 会重建，
    /// 所以按固定间隔重复应用一次。
    /// </summary>
    internal sealed class HullAmbientZone : ItemComponent
    {
        [Serialize(235, IsPropertySaveable.Yes)] public int R { get; set; } = 235;
        [Serialize(240, IsPropertySaveable.Yes)] public int G { get; set; } = 240;
        [Serialize(255, IsPropertySaveable.Yes)] public int B { get; set; } = 255;
        [Serialize(255, IsPropertySaveable.Yes)] public int A { get; set; } = 255;

        [Serialize(true, IsPropertySaveable.Yes)] public bool BrightenHeldItems { get; set; } = true;
        [Serialize(255, IsPropertySaveable.Yes)] public int HeldItemBrightness { get; set; } = 255;

        [Serialize(false, IsPropertySaveable.Yes)] public bool DisableShadowCasting { get; set; }

        /// <summary>
        /// 直接关掉光照渲染（等价于控制台 lights 指令）：整屏均匀全亮、没有明暗，
        /// 背景层也不会被光照贴图乘成过曝。只在该潜艇内生效，离开自动恢复。
        /// </summary>
        [Serialize(true, IsPropertySaveable.Yes)] public bool DisableLighting { get; set; }

#if CLIENT
        private double nextApply;
        private static Harmony harmony;
        private static readonly List<HullAmbientZone> zones = new List<HullAmbientZone>();

        internal Color ZoneColor => new Color(
            (byte)Math.Clamp(R, 0, 255),
            (byte)Math.Clamp(G, 0, 255),
            (byte)Math.Clamp(B, 0, 255),
            (byte)Math.Clamp(A, 0, 255));
#endif

        public HullAmbientZone(Item item, ContentXElement element) : base(item, element)
        {
            IsActive = true;
#if CLIENT
            zones.Add(this);
            EnsurePatched();
#endif
        }

        public override void OnItemLoaded()
        {
            base.OnItemLoaded();
            Apply();
        }

        public override void Update(float deltaTime, Camera cam)
        {
            Apply();
#if CLIENT
            UpdateLightingState();
#endif
        }

#if CLIENT
        /// <summary>
        /// 在游戏画面和潜艇编辑器里都保持与 lights 指令一致的状态：
        /// 只看「当前是否处于该潜艇（或正在编辑它）」，不依赖 Level.DrawBack，
        /// 也不依赖 Character.Controlled（编辑器里没有控制角色）。
        /// </summary>
        private static void UpdateLightingState()
        {
            bool anyZone = false;
            bool disableHere = false;

            for (int i = zones.Count - 1; i >= 0; i--)
            {
                HullAmbientZone zone = zones[i];
                if (zone?.Item == null || zone.Item.Removed) { zones.RemoveAt(i); continue; }
                if (!zone.DisableLighting) { continue; }

                anyZone = true;
                Submarine sub = zone.Item.Submarine;
                if (sub == null) { continue; }

                if (Character.Controlled?.Submarine == sub) { disableHere = true; }
                else if (Screen.Selected is SubEditorScreen && SubEditorScreen.MainSub == sub) { disableHere = true; }
            }

            if (anyZone) { GameMain.LightManager.LightingEnabled = !disableHere; }
        }
#endif

        private void Apply()
        {
#if CLIENT
            if (Timing.TotalTime < nextApply) { return; }
            nextApply = Timing.TotalTime + 1.5;

            if (Item == null || Item.Removed)
            {
                if (DisableLighting) { GameMain.LightManager.LightingEnabled = true; }
                return;
            }

            Submarine sub = Item.Submarine;
            if (sub == null) { return; }

            Color color = ZoneColor;

            foreach (Hull hull in Hull.HullList)
            {
                if (hull == null || hull.Submarine != sub) { continue; }
                hull.AmbientLight = color;
            }

            if (!DisableShadowCasting) { return; }

            foreach (Item other in Item.ItemList)
            {
                if (other == null || other.Submarine != sub) { continue; }
                LightComponent light = other.GetComponent<LightComponent>();
                if (light == null) { continue; }
                light.CastShadows = false;
            }

            foreach (MapEntity entity in MapEntity.MapEntityList)
            {
                if (entity is not Structure structure || structure.Submarine != sub) { continue; }
                foreach (LightSource source in structure.Lights)
                {
                    source.CastShadows = false;
                }
            }
#endif
        }

#if CLIENT
        private static void EnsurePatched()
        {
            if (harmony != null) { return; }
            harmony = new Harmony("aic.hullambient");
            harmony.Patch(
                AccessTools.Method(typeof(Item), nameof(Item.Draw),
                    new[] { typeof(SpriteBatch), typeof(bool), typeof(bool), typeof(Color?), typeof(float?), typeof(float?) }),
                prefix: new HarmonyMethod(typeof(HullAmbientZone), nameof(ItemDrawPrefix)));

            // 在关卡绘制之前决定是否关闭光照渲染（等价 lights 指令），
            // 这样自由镜头移到潜艇外也不会被光照贴图洗白。
            harmony.Patch(
                AccessTools.Method(typeof(Level), nameof(Level.DrawBack),
                    new[] { typeof(GraphicsDevice), typeof(SpriteBatch), typeof(Camera) }),
                prefix: new HarmonyMethod(typeof(HullAmbientZone), nameof(LevelDrawBackPrefix)));
        }

        private static void LevelDrawBackPrefix()
        {
            bool anyDisable = false;
            bool disableHere = false;
            Submarine sub = Character.Controlled?.Submarine;
            for (int i = zones.Count - 1; i >= 0; i--)
            {
                HullAmbientZone zone = zones[i];
                if (zone?.Item == null || zone.Item.Removed) { zones.RemoveAt(i); continue; }
                if (!zone.DisableLighting) { continue; }
                anyDisable = true;
                if (sub != null && zone.Item.Submarine == sub) { disableHere = true; }
            }
            if (!anyDisable) { return; }
            GameMain.LightManager.LightingEnabled = !disableHere;

            if (Timing.TotalTime >= nextLightingLog)
            {
                nextLightingLog = Timing.TotalTime + 2.0;
                try
                {
                    System.IO.File.AppendAllText(
                        System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "aic_hullambient.log"),
                        DateTime.Now.ToString("HH:mm:ss") + "  lighting disableHere=" + disableHere
                        + " enabled=" + GameMain.LightManager.LightingEnabled
                        + " controlled=" + (Character.Controlled?.Submarine?.Info?.Name ?? "null") + Environment.NewLine);
                }
                catch { }
            }
        }

#if CLIENT
        private static double nextLightingLog;
#endif

        /// <summary>
        /// 只拦截光照贴图里画手持物剪影的那一趟（back=true 且 overrideColor 是纯黑），
        /// 把黑色换成区域颜色，等于直接提高手持物亮度。
        /// </summary>
        private static void ItemDrawPrefix(Item __instance, bool back, ref Color? overrideColor)
        {
            if (!back || !overrideColor.HasValue || overrideColor.Value != Color.Black) { return; }
            if (__instance?.ParentInventory?.Owner is not Character character) { return; }

            Submarine sub = character.Submarine;
            if (sub == null) { return; }

            foreach (HullAmbientZone zone in zones)
            {
                if (zone?.Item == null || zone.Item.Removed || !zone.BrightenHeldItems) { continue; }
                if (zone.Item.Submarine != sub) { continue; }

                int brightness = Math.Clamp(zone.HeldItemBrightness, 0, 255);
                if (brightness <= 0) { continue; }

                Color color = zone.ZoneColor;
                overrideColor = new Color(
                    (byte)Math.Clamp(color.R * brightness / 255, 0, 255),
                    (byte)Math.Clamp(color.G * brightness / 255, 0, 255),
                    (byte)Math.Clamp(color.B * brightness / 255, 0, 255),
                    (byte)255);
                return;
            }
        }
#endif
    }
}
