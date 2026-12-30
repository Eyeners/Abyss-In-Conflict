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
    /// 区域光照控制（只保留两类效果）：
    ///
    /// 1. 关掉光照渲染（等价 lights 指令）：整屏均匀满亮、没有阴影，只在该潜艇内生效，
    ///    离开或删除组件都会自动恢复。
    /// 2. 可选：提亮手持物、关掉该艇所有灯的阴影。
    ///
    /// 不再往 Hull.AmbientLight 写任何东西（那套“光源填充”已按需求移除），
    /// 所以删除组件后不会在地图里留下残留亮度。
    ///
    /// 参数：
    ///   enabled              总开关，可由电路输入 toggle / set_state 控制
    ///   disablelighting      是否关闭光照渲染（等价 lights）
    ///   disableshadowcasting 是否关掉同艇所有灯的阴影
    ///   brightenhelditems    是否提亮手持物
    ///   helditembrightness   手持物提亮强度 0~255
    /// </summary>
    internal sealed class HullAmbientZone : ItemComponent
    {
        [Serialize(true, IsPropertySaveable.Yes)] public bool Enabled { get; set; } = true;
        [Serialize(true, IsPropertySaveable.Yes)] public bool DisableLighting { get; set; } = true;
        private bool disableShadowCasting;
        [Serialize(false, IsPropertySaveable.Yes)]
        public bool DisableShadowCasting
        {
            get => disableShadowCasting;
            set
            {
                disableShadowCasting = value;
#if CLIENT
                IsActive = value;
#endif
            }
        }
        [Serialize(true, IsPropertySaveable.Yes)] public bool BrightenHeldItems { get; set; } = true;
        [Serialize(255, IsPropertySaveable.Yes)] public int HeldItemBrightness { get; set; } = 255;

#if CLIENT
        private double nextApply;
        private static Harmony harmony;
        private static readonly List<HullAmbientZone> zones = new List<HullAmbientZone>();
        private static bool? previousLighting;
#endif

        public HullAmbientZone(Item item, ContentXElement element) : base(item, element)
        {
#if CLIENT
            zones.Add(this);
            EnsurePatched();
#endif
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

#if CLIENT
        protected override void RemoveComponentSpecific()
        {
            base.RemoveComponentSpecific();
            zones.Remove(this);
            if (zones.Count == 0) MaintainLighting();
        }

        public override void Update(float deltaTime, Camera cam)
        {
            if (Timing.TotalTime < nextApply) { return; }
            nextApply = Timing.TotalTime + 1.5;

            if (Item == null || Item.Removed || !Enabled || !DisableShadowCasting) { return; }

            Submarine sub = Item.Submarine;
            if (sub == null) { return; }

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
        }

        private static void EnsurePatched()
        {
            if (harmony != null) { return; }
            var patch = new Harmony("aic.hullambient");
            try
            {
                var drawMap = AccessTools.Method(typeof(GameScreen), "DrawMap",
                    new[] { typeof(GraphicsDevice), typeof(SpriteBatch), typeof(double) });
                var drawEditor = AccessTools.Method(typeof(SubEditorScreen), "Draw",
                    new[] { typeof(double), typeof(GraphicsDevice), typeof(SpriteBatch) });
                var drawItem = AccessTools.Method(typeof(Item), nameof(Item.Draw),
                    new[] { typeof(SpriteBatch), typeof(bool), typeof(bool), typeof(Color?), typeof(float?), typeof(float?) });
                if (drawMap == null || drawEditor == null || drawItem == null)
                {
                    throw new MissingMethodException("GameScreen.DrawMap, SubEditorScreen.Draw or Item.Draw");
                }

                var maintainLighting = new HarmonyMethod(typeof(HullAmbientZone), nameof(MaintainLighting));
                patch.Patch(drawMap, prefix: maintainLighting);
                patch.Patch(drawEditor, prefix: maintainLighting);
                patch.Patch(drawItem,
                    prefix: new HarmonyMethod(typeof(HullAmbientZone), nameof(ItemDrawPrefix)));
                harmony = patch;
            }
            catch (Exception e)
            {
                patch.UnpatchSelf();
                LuaCsLogger.LogError("[AIC HullAmbientZone] patch failed: " + e.Message);
            }
        }

        private static void MaintainLighting()
        {
            if (zones.Count == 0 && !previousLighting.HasValue) return;
            LightManager lights = GameMain.LightManager;
            if (lights == null) return;

            bool disableHere = false;
            Submarine controlled = Character.Controlled?.Submarine;
            Submarine editing = Screen.Selected is SubEditorScreen ? SubEditorScreen.MainSub : null;

            foreach (HullAmbientZone zone in zones)
            {
                if (!zone.Enabled || !zone.DisableLighting || zone.Item.Removed) { continue; }
                Submarine sub = zone.Item.Submarine;
                if (sub != null && (controlled == sub || editing == sub))
                {
                    disableHere = true;
                    break;
                }
            }

            if (disableHere)
            {
                previousLighting ??= lights.LightingEnabled;
                lights.LightingEnabled = false;
            }
            else if (previousLighting is bool previous)
            {
                lights.LightingEnabled = previous;
                previousLighting = null;
            }
        }

        /// <summary>
        /// 只拦截光照贴图里画手持物剪影的那一趟（back=true 且 overrideColor 是纯黑），
        /// 把黑色换成亮色，等于直接提高手持物亮度。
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

                overrideColor = new Color((byte)brightness, (byte)brightness, (byte)brightness, (byte)255);
                return;
            }
        }
#endif
    }
}
