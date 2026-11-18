#if CLIENT
using System;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Items.Components;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace AIC.Components
{
    public sealed class TsunamiScope : IAssemblyPlugin
    {
        private sealed class Setting { internal int Step = 1; }
        private static ConditionalWeakTable<Item, Setting> settings = new();
        private static readonly float[] CameraSteps = { 0.14f, 0.28f, 0.42f };
        private static readonly float[] LensSteps = { 1.5f, 2f, 2.5f };
        private static readonly System.Reflection.FieldInfo Scene = AccessTools.Field(typeof(GameScreen), "renderTargetFinal");
        private static Texture2D scene;
        private Harmony harmony;
        private static RangedWeapon Held(Character c)
        {
            if (c?.Inventory == null || c.Removed || c.IsDead || !c.CanAim || !c.IsKeyDown(InputType.Aim)) return null;
            foreach (var slot in new[] { InvSlotType.RightHand, InvSlotType.LeftHand })
            {
                var item = c.Inventory.GetItemInLimbSlot(slot);
                if (item?.GetComponent<TsunamiCharge>() != null && item.Condition > 0) return item.GetComponent<RangedWeapon>();
            }
            return null;
        }
        private static void Zoom(Character __instance)
        {
            if (__instance != Character.Controlled || Screen.Selected != GameMain.GameScreen) return;
            var weapon = Held(__instance);
            if (weapon == null || !__instance.AnimController.IsAiming) return;
            var setting = settings.GetOrCreateValue(weapon.Item);
            if (GUI.KeyboardDispatcher.Subscriber == null && !GUI.InputBlockingMenuOpen && GUI.MouseOn == null)
            {
                if (PlayerInput.MouseWheelUpClicked()) setting.Step = Math.Max(0, setting.Step - 1);
                else if (PlayerInput.MouseWheelDownClicked()) setting.Step = Math.Min(2, setting.Step + 1);
            }
            var cam = Screen.Selected.Cam;
            cam.OffsetAmount += (900 - cam.OffsetAmount) * CameraSteps[setting.Step];
        }
        // Read after AIC composition, before its finalizer restores the native texture field.
        private static void Capture(GameScreen __instance) => scene = Scene.GetValue(__instance) as Texture2D;
        private static void Lens(RangedWeapon __instance, SpriteBatch spriteBatch, Character character)
        {
            if (character != Character.Controlled || Held(character) != __instance || scene == null || scene.IsDisposed
                || GUI.MouseOn != null || Inventory.IsMouseOnInventory) return;
            float scale = __instance.CrossHairScale * GUI.Scale;
            Vector2 center = __instance.crosshairPos;
            // Inner rectangle of the 256px reticle, kept clear of the bevelled corners.
            var destination = new Rectangle((int)Math.Round(center.X - 90 * scale),
                (int)Math.Round(center.Y - 43 * scale), (int)Math.Round(180 * scale), (int)Math.Round(86 * scale));
            float zoom = LensSteps[settings.GetOrCreateValue(__instance.Item).Step];
            var viewport = spriteBatch.GraphicsDevice.Viewport;
            float sx = (float)scene.Width / viewport.Width, sy = (float)scene.Height / viewport.Height;
            int width = Math.Max(1, (int)(destination.Width * sx / zoom));
            int height = Math.Max(1, (int)(destination.Height * sy / zoom));
            var source = new Rectangle((int)(center.X * sx - width * 0.5f),
                (int)(center.Y * sy - height * 0.5f), width, height);
            // Do not shift the sampled aim point near the edge of the screen.
            var clipped = Rectangle.Intersect(source, new Rectangle(0, 0, scene.Width, scene.Height));
            if (clipped.Width <= 0 || clipped.Height <= 0) return;
            var target = new Rectangle(destination.X + (int)((clipped.X - source.X) * destination.Width / (float)width),
                destination.Y + (int)((clipped.Y - source.Y) * destination.Height / (float)height),
                (int)(clipped.Width * destination.Width / (float)width), (int)(clipped.Height * destination.Height / (float)height));
            spriteBatch.Draw(scene, target, clipped, Color.White);
        }
        private static void Clear() { scene = null; settings = new(); }
        public void Initialize()
        {
            harmony = new Harmony("aic.tsunami.scope");
            harmony.Patch(AccessTools.Method(typeof(Character), "ControlLocalPlayer", new[] { typeof(float), typeof(Camera), typeof(bool) }),
                postfix: new HarmonyMethod(typeof(TsunamiScope), nameof(Zoom)));
            harmony.Patch(AccessTools.Method(typeof(GameScreen), "DrawMap"), postfix: new HarmonyMethod(typeof(TsunamiScope), nameof(Capture)));
            harmony.Patch(AccessTools.Method(typeof(RangedWeapon), "DrawHUD"), prefix: new HarmonyMethod(typeof(TsunamiScope), nameof(Lens)));
            harmony.Patch(AccessTools.Method(typeof(GameSession), "EndRound"), postfix: new HarmonyMethod(typeof(TsunamiScope), nameof(Clear)));
        }
        public void Dispose() { harmony?.UnpatchSelf(); Clear(); }
        public void PreInitPatching() { }
        public void OnLoadCompleted() { }
    }
}
#endif
