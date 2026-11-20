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
        [Serialize(false, IsPropertySaveable.Yes)] public bool DisableShadowCasting { get; set; }
        [Serialize(true, IsPropertySaveable.Yes)] public bool BrightenHeldItems { get; set; } = true;
        [Serialize(255, IsPropertySaveable.Yes)] public int HeldItemBrightness { get; set; } = 255;

#if CLIENT
        private double nextApply;
        private static Harmony harmony;
        private static readonly List<HullAmbientZone> zones = new List<HullAmbientZone>();
        private static bool lightingDisabledByUs;
        private static double nextEnvLog;

        private static void LogEnv(string message)
        {
            try
            {
                System.IO.File.AppendAllText(
                    System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "aic_env.log"),
                    DateTime.Now.ToString("HH:mm:ss") + "  " + message + Environment.NewLine);
            }
            catch { }
        }
#endif

        public HullAmbientZone(Item item, ContentXElement element) : base(item, element)
        {
            IsActive = true;
#if CLIENT
            zones.Add(this);
            EnsurePatched();
            LogEnv("ctor item=" + (Item?.Name ?? "?") + " id=" + (Item?.ID ?? -1));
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

        public override void Update(float deltaTime, Camera cam)
        {
            Apply();
        }

        private void Apply()
        {
#if CLIENT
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
#endif
        }

#if CLIENT
        private static void EnsurePatched()
        {
            if (harmony != null) { return; }
            try
            {
                harmony = new Harmony("aic.hullambient");
                LogEnv("patching...");

                // 游戏画面：每帧在关卡绘制前同步 lights 开关
                harmony.Patch(
                    AccessTools.Method(typeof(Level), nameof(Level.DrawBack),
                        new[] { typeof(GraphicsDevice), typeof(SpriteBatch), typeof(Camera) }),
                    prefix: new HarmonyMethod(typeof(HullAmbientZone), nameof(LevelDrawBackPrefix)));

                // 渲染入口强制同步：GameScreen.DrawMap / SubEditorScreen.Draw
                harmony.Patch(
                    AccessTools.Method(typeof(GameScreen), "DrawMap",
                        new[] { typeof(GraphicsDevice), typeof(SpriteBatch), typeof(double) }),
                    prefix: new HarmonyMethod(typeof(HullAmbientZone), nameof(DrawMapPrefix)));

                harmony.Patch(
                    AccessTools.Method(typeof(SubEditorScreen), "Draw",
                        new[] { typeof(double), typeof(GraphicsDevice), typeof(SpriteBatch) }),
                    prefix: new HarmonyMethod(typeof(HullAmbientZone), nameof(EditorDrawPrefix)));

                LogEnv("level+editor patched");
                // 手持物提亮
                harmony.Patch(
                    AccessTools.Method(typeof(Item), nameof(Item.Draw),
                        new[] { typeof(SpriteBatch), typeof(bool), typeof(bool), typeof(Color?), typeof(float?), typeof(float?) }),
                    prefix: new HarmonyMethod(typeof(HullAmbientZone), nameof(ItemDrawPrefix)));

                LogEnv("patched ok");
            }
            catch (Exception e)
            {
                LogEnv("patch failed: " + e);
                LuaCsLogger.LogError("[AIC HullAmbientZone] patch failed: " + e.Message);
            }
        }

        private static void LevelDrawBackPrefix()
        {
            Maintain();
        }

        private static void EditorUpdatePostfix()
        {
            Maintain();
        }

        private static void DrawMapPrefix()
        {
            Maintain();
        }

        private static void EditorDrawPrefix()
        {
            Maintain();
        }

        /// <summary>
        /// 清理已删除的组件，并同步光照渲染开关：
        /// 有启用的、且其潜艇是当前所在/正在编辑的 → 关闭光照渲染，否则恢复默认。
        /// </summary>
        private static void Maintain()
        {
            for (int i = zones.Count - 1; i >= 0; i--)
            {
                HullAmbientZone zone = zones[i];
                if (zone?.Item == null || zone.Item.Removed) { zones.RemoveAt(i); }
            }

            bool anyDisable = false;
            bool disableHere = false;
            Submarine controlled = Character.Controlled?.Submarine;
            Submarine editing = Screen.Selected is SubEditorScreen ? SubEditorScreen.MainSub : null;

            foreach (HullAmbientZone zone in zones)
            {
                if (!zone.Enabled || !zone.DisableLighting) { continue; }
                anyDisable = true;
                Submarine sub = zone.Item.Submarine;
                if (sub == null) { continue; }
                if (controlled == sub || editing == sub) { disableHere = true; }
            }

            if (!anyDisable)
            {
                if (lightingDisabledByUs)
                {
                    GameMain.LightManager.LightingEnabled = true;
                    lightingDisabledByUs = false;
                }
                return;
            }

            GameMain.LightManager.LightingEnabled = !disableHere;
            lightingDisabledByUs = disableHere;
            if (Timing.TotalTime >= nextEnvLog)
            {
                nextEnvLog = Timing.TotalTime + 2.0;
                LogEnv("maintain zones=" + zones.Count + " anyDisable=" + anyDisable
                    + " disableHere=" + disableHere + " lighting=" + GameMain.LightManager.LightingEnabled
                    + " controlled=" + (controlled?.Info?.Name ?? "null")
                    + " editing=" + (editing?.Info?.Name ?? "null"));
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
