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

        /// <summary>总开关：可用电路输入 toggle / set 控制，关闭时立即还原光照。</summary>
        [Serialize(true, IsPropertySaveable.Yes)] public bool Enabled { get; set; } = true;

#if CLIENT
        private double nextApply;
        private static Harmony harmony;
        private static readonly List<HullAmbientZone> zones = new List<HullAmbientZone>();
        // 记录被我们改过环境光的 hull 及其原值，组件被删掉时恢复，避免地图一直发亮
        private static readonly Dictionary<Hull, Color> originalHullColors = new Dictionary<Hull, Color>();
        private static bool lightingDisabledByUs;
        private static double nextMaintain;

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

        public override void ReceiveSignal(Signal signal, Connection connection)
        {
            if (connection == null || signal == null) { return; }
            bool on = !string.IsNullOrWhiteSpace(signal.value) && signal.value != "0" && signal.value != "false";
            switch (connection.Name)
            {
                case "toggle":
                    if (on) { Enabled = !Enabled; }
                    break;
                case "set":
                case "set_state":
                    Enabled = on;
                    break;
            }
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
            Maintain();
        }

        /// <summary>
        /// 每帧维护：清理已删除的组件；没有组件时把光照开关和被改过的 hull 环境光恢复原样。
        /// 这样删除标记物、保存地图之后不会残留“整张图很亮、lights 反而变暗”的状态。
        /// </summary>
        private static void Maintain()
        {
            for (int i = zones.Count - 1; i >= 0; i--)
            {
                HullAmbientZone zone = zones[i];
                if (zone?.Item == null || zone.Item.Removed) { zones.RemoveAt(i); }
            }

            bool anyEnabled = false;
            bool anyDisable = false;
            bool disableHere = false;
            Submarine controlled = Character.Controlled?.Submarine;
            Submarine editing = Screen.Selected is SubEditorScreen ? SubEditorScreen.MainSub : null;

            foreach (HullAmbientZone zone in zones)
            {
                if (!zone.Enabled) { continue; }
                anyEnabled = true;
                if (!zone.DisableLighting) { continue; }
                anyDisable = true;
                Submarine sub = zone.Item.Submarine;
                if (sub == null) { continue; }
                if (controlled == sub || editing == sub) { disableHere = true; }
            }

            if (!anyEnabled || !anyDisable)
            {
                if (lightingDisabledByUs)
                {
                    GameMain.LightManager.LightingEnabled = true;
                    lightingDisabledByUs = false;
                }
                if (!anyEnabled) { RestoreHullColors(); }
                return;
            }

            GameMain.LightManager.LightingEnabled = !disableHere;
            lightingDisabledByUs = disableHere;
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

            if (!Enabled) { return; }
            Submarine sub = Item.Submarine;
            if (sub == null) { return; }

            Color color = ZoneColor;

            if (DisableLighting)
            {
                // 关掉光照渲染时整张光照贴图都不参与，hull 环境光写了也没用，
                // 这里把之前写过的还原掉，避免留下残留状态。
                RestoreHullColors();
            }
            else
            {
                foreach (Hull hull in Hull.HullList)
                {
                    if (hull == null || hull.Submarine != sub) { continue; }
                    if (!originalHullColors.ContainsKey(hull)) { originalHullColors[hull] = hull.AmbientLight; }
                    hull.AmbientLight = color;
                }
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

            // 编辑器里不会走 Level.DrawBack，用 MapEntity.Update 兜底做恢复
            harmony.Patch(
                AccessTools.Method(typeof(MapEntity), nameof(MapEntity.Update),
                    new[] { typeof(float), typeof(Camera) }),
                postfix: new HarmonyMethod(typeof(HullAmbientZone), nameof(MapEntityUpdatePostfix)));
        }

        private static void LevelDrawBackPrefix()
        {
            Maintain();

            if (Timing.TotalTime >= nextLightingLog)
            {
                nextLightingLog = Timing.TotalTime + 2.0;
                try
                {
                    System.IO.File.AppendAllText(
                        System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "aic_hullambient.log"),
                        DateTime.Now.ToString("HH:mm:ss") + "  lighting zones=" + zones.Count
                        + " enabled=" + GameMain.LightManager.LightingEnabled
                        + " controlled=" + (Character.Controlled?.Submarine?.Info?.Name ?? "null") + Environment.NewLine);
                }
                catch { }
            }
        }

#if CLIENT
        private static double nextLightingLog;

        private static void RestoreHullColors()
        {
            if (originalHullColors.Count == 0) { return; }
            foreach (KeyValuePair<Hull, Color> pair in originalHullColors)
            {
                if (pair.Key != null) { pair.Key.AmbientLight = pair.Value; }
            }
            originalHullColors.Clear();
        }

        private static void MapEntityUpdatePostfix()
        {
            if (zones.Count == 0 && originalHullColors.Count == 0 && !lightingDisabledByUs) { return; }
            if (Timing.TotalTime < nextMaintain) { return; }
            nextMaintain = Timing.TotalTime + 0.5;
            Maintain();
        }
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
                if (zone?.Item == null || zone.Item.Removed || !zone.Enabled || !zone.BrightenHeldItems) { continue; }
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
