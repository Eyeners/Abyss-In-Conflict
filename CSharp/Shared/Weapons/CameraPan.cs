using System;
using System.Collections;
using System.Collections.Generic;
using Barotrauma;
using Barotrauma.Items.Components;
#if CLIENT
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Barotrauma.Lights;
#endif

namespace Barotrauma.Items.Components
{
    /// <summary>
    /// Adds XML-configurable, mouse-directed camera travel when this item is held while aiming.
    /// Values use the same camera-offset units as Barotrauma's Camera.OffsetAmount.
    /// </summary>
    public sealed class CameraPan : ItemComponent
    {
        [Serialize(4000f, IsPropertySaveable.No), Editable]
        public float MaxAdditionalOffset { get; set; }

        [Serialize(250f, IsPropertySaveable.No), Editable]
        public float WheelStep { get; set; }

        public CameraPan(Item item, ContentXElement element) : base(item, element) { }
    }
}

#if CLIENT
namespace AIC.Components
{
    public sealed class CameraPanHooks : IAssemblyPlugin
    {
        private static readonly FieldInfo TargetZoomField = AccessTools.Field(typeof(Camera), "targetZoom");
        private static readonly Type ConvexHullType = AccessTools.TypeByName("Barotrauma.Lights.ConvexHull");
        private static readonly MethodInfo HullRangeQueryMethod = ConvexHullType == null ? null : AccessTools.Method(ConvexHullType, "GetHullsInRange",
            new[] { typeof(Vector2), typeof(float), typeof(Submarine) });
        private static readonly MethodInfo HullIntersectsMethod = ConvexHullType == null ? null : AccessTools.Method(ConvexHullType, "Intersects",
            new[] { typeof(Rectangle) });
        private static readonly MethodInfo HullEnabledGetter = ConvexHullType == null ? null : AccessTools.PropertyGetter(ConvexHullType, "Enabled");
        private static readonly MethodInfo HullLosIntersectsMethod = ConvexHullType == null ? null : AccessTools.Method(ConvexHullType, "LosIntersects",
            new[] { typeof(Vector2), typeof(Vector2) });
        private static readonly InvSlotType[] HandSlots = { InvSlotType.RightHand, InvSlotType.LeftHand };
        private static ConditionalWeakTable<CameraPan, RangeSetting> rangeSettings = new();
        private static bool obstructionQueryActive;
        private static Camera obstructionQueryCamera;
        private static bool retrievingNativeHullRange;
        private static bool hullRangeFilterWarningLogged;
        private static bool hullShadowFilterWarningLogged;
        private static HashSet<object> nativeHullSetForPlayerOcclusion;
        private static HashSet<object> cameraPathHullSetForShadowRendering;
        private Harmony harmony;

        private sealed class RangeSetting
        {
            internal float Offset;
        }

        private struct CameraSnapshot
        {
            internal bool Active;
            internal float NativeOffset;
            internal float Zoom;
            internal float TargetZoom;
        }

        private struct ObstructionQuerySnapshot
        {
            internal bool Active;
            internal Camera Camera;
            internal HashSet<object> NativeHullSet;
            internal HashSet<object> CameraPathHullSet;
        }

        private struct HullRangeSnapshot
        {
            internal bool ExpandedForCamera;
            internal float NativeRange;
        }

        public void Initialize()
        {
            harmony = new Harmony("aic.camera.pan");
            harmony.Patch(AccessTools.Method(typeof(Character), "ControlLocalPlayer",
                    new[] { typeof(float), typeof(Camera), typeof(bool) }),
                postfix: new HarmonyMethod(typeof(CameraPanHooks), nameof(ControlLocalPlayer)));
            harmony.Patch(AccessTools.Method(typeof(Camera), nameof(Camera.MoveCamera)),
                prefix: new HarmonyMethod(typeof(CameraPanHooks), nameof(BeforeMoveCamera)),
                finalizer: new HarmonyMethod(typeof(CameraPanHooks), nameof(FinalizeMoveCamera)));
            MethodInfo updateObstructVision = AccessTools.Method(typeof(LightManager), nameof(LightManager.UpdateObstructVision),
                new[] { typeof(GraphicsDevice), typeof(SpriteBatch), typeof(Camera), typeof(Vector2) });
            if (updateObstructVision != null && HullRangeQueryMethod != null && HullIntersectsMethod != null
                && HullEnabledGetter != null && HullLosIntersectsMethod != null)
            {
                harmony.Patch(updateObstructVision,
                    prefix: new HarmonyMethod(typeof(CameraPanHooks), nameof(BeforeUpdateObstructVision)),
                    finalizer: new HarmonyMethod(typeof(CameraPanHooks), nameof(FinalizeUpdateObstructVision)));
                harmony.Patch(HullRangeQueryMethod,
                    prefix: new HarmonyMethod(typeof(CameraPanHooks), nameof(ExpandHullSearchForPannedView)),
                    postfix: new HarmonyMethod(typeof(CameraPanHooks), nameof(CaptureCameraPathHulls)));
                harmony.Patch(HullLosIntersectsMethod,
                    prefix: new HarmonyMethod(typeof(CameraPanHooks), nameof(FilterCameraOnlyHullOcclusion)));
                harmony.Patch(HullIntersectsMethod,
                    prefix: new HarmonyMethod(typeof(CameraPanHooks), nameof(IncludeCameraPathHullsInShadowPass)));
            }
            else
            {
                LuaCsLogger.LogError("[AIC CameraPan] Could not find the LOS hull query methods. CameraPan will work without extended LOS coverage.");
            }
            harmony.Patch(AccessTools.Method(typeof(GameSession), nameof(GameSession.EndRound)),
                postfix: new HarmonyMethod(typeof(CameraPanHooks), nameof(ClearSettings)));
        }

        public void Dispose()
        {
            harmony?.UnpatchSelf();
            ClearSettings();
            obstructionQueryActive = false;
            obstructionQueryCamera = null;
            nativeHullSetForPlayerOcclusion = null;
            cameraPathHullSetForShadowRendering = null;
        }

        public void PreInitPatching() { }
        public void OnLoadCompleted() { }

        private static CameraPan FindCameraPan(Item item)
        {
            if (item == null || item.Removed || item.Condition <= 0) return null;
            CameraPan cameraPan = item.GetComponent<CameraPan>();
            if (cameraPan != null) return cameraPan;

            Item nestedItem = item.OwnInventory?.FindItem(
                candidate => !candidate.Removed && candidate.Condition > 0
                    && candidate.GetComponent<CameraPan>() != null,
                recursive: true);
            return nestedItem?.GetComponent<CameraPan>();
        }

        private static CameraPan GetAimingCameraPan()
        {
            Character character = Character.Controlled;
            if (character == null || character.Removed || character.IsDead || !character.CanAim
                || character.Inventory == null || character.AnimController?.IsAiming != true
                || Screen.Selected != GameMain.GameScreen) return null;

            foreach (InvSlotType slot in HandSlots)
            {
                Item heldItem = character.Inventory.GetItemInLimbSlot(slot);
                if (heldItem?.Prefab.Identifier.Value == "aic_grapple_gun"
                    || heldItem?.Prefab.Identifier.Value == "aic_wardens_tsunami") return null;
            }

            foreach (InvSlotType slot in HandSlots)
            {
                CameraPan cameraPan = FindCameraPan(character.Inventory.GetItemInLimbSlot(slot));
                if (cameraPan != null) return cameraPan;
            }
            return null;
        }

        private static void ControlLocalPlayer(Character __instance)
        {
            if (__instance != Character.Controlled) return;
            CameraPan cameraPan = GetAimingCameraPan();
            if (cameraPan == null || GUI.KeyboardDispatcher.Subscriber != null
                || GUI.InputBlockingMenuOpen || GUI.MouseOn != null || Inventory.IsMouseOnInventory) return;

            RangeSetting setting = rangeSettings.GetValue(cameraPan, _ => new RangeSetting());
            float maxOffset = Math.Max(0f, cameraPan.MaxAdditionalOffset);
            float wheelStep = Math.Max(0f, cameraPan.WheelStep);
            if (PlayerInput.MouseWheelUpClicked()) setting.Offset = Math.Max(0f, setting.Offset - wheelStep);
            else if (PlayerInput.MouseWheelDownClicked()) setting.Offset = Math.Min(maxOffset, setting.Offset + wheelStep);
            if (setting.Offset > maxOffset) setting.Offset = maxOffset;
        }

        private static void BeforeMoveCamera(Camera __instance, out CameraSnapshot __state)
        {
            __state = default;
            if (__instance == null || GameMain.GameScreen?.Cam != __instance) return;

            CameraPan cameraPan = GetAimingCameraPan();
            if (cameraPan == null) return;

            __state.Active = true;
            __state.NativeOffset = __instance.OffsetAmount;
            __state.Zoom = __instance.Zoom;
            __state.TargetZoom = TargetZoomField?.GetValue(__instance) is float targetZoom
                ? targetZoom
                : __state.Zoom;

            RangeSetting setting = rangeSettings.GetValue(cameraPan, _ => new RangeSetting());
            float maxOffset = Math.Max(0f, cameraPan.MaxAdditionalOffset);
            setting.Offset = Math.Clamp(setting.Offset, 0f, maxOffset);

            // The native camera uses OffsetAmount for both mouse-directed travel and zoom-out.
            // Add the XML-configured travel, then restore its native value after MoveCamera.
            __instance.OffsetAmount = __state.NativeOffset + setting.Offset;
        }

        private static Exception FinalizeMoveCamera(Camera __instance, CameraSnapshot __state, Exception __exception)
        {
            if (__state.Active)
            {
                __instance.OffsetAmount = __state.NativeOffset;
                __instance.Zoom = __state.Zoom;
                TargetZoomField?.SetValue(__instance, __state.TargetZoom);
            }
            return __exception;
        }

        private static void BeforeUpdateObstructVision(Camera cam, out ObstructionQuerySnapshot __state)
        {
            __state = new ObstructionQuerySnapshot
            {
                Active = obstructionQueryActive,
                Camera = obstructionQueryCamera,
                NativeHullSet = nativeHullSetForPlayerOcclusion,
                CameraPathHullSet = cameraPathHullSetForShadowRendering
            };

            obstructionQueryActive = cam != null && cam == GameMain.GameScreen?.Cam
                && GetAimingCameraPan() != null;
            obstructionQueryCamera = obstructionQueryActive ? cam : null;
            nativeHullSetForPlayerOcclusion = null;
            cameraPathHullSetForShadowRendering = null;
        }

        private static Exception FinalizeUpdateObstructVision(Exception __exception, ObstructionQuerySnapshot __state)
        {
            obstructionQueryActive = __state.Active;
            obstructionQueryCamera = __state.Camera;
            nativeHullSetForPlayerOcclusion = __state.NativeHullSet;
            cameraPathHullSetForShadowRendering = __state.CameraPathHullSet;
            return __exception;
        }

        private static void ExpandHullSearchForPannedView(Vector2 __0, ref float __1, Submarine __2, out HullRangeSnapshot __state)
        {
            __state = new HullRangeSnapshot { NativeRange = __1 };
            if (retrievingNativeHullRange || !obstructionQueryActive || obstructionQueryCamera == null) return;

            // Expand the broad-phase query to reach the panned viewport and the path
            // from the player to it. The postfix keeps this set for shadow rendering
            // while retaining the native set for the player's local head-to-body test.
            Vector2 halfViewSize = new Vector2(
                obstructionQueryCamera.WorldView.Width * 0.5f,
                obstructionQueryCamera.WorldView.Height * 0.5f);
            float viewRadius = Math.Max(__1, halfViewSize.Length());
            // The hull query uses ParentSub-local coordinates, while the camera center is in world coordinates.
            Vector2 viewCenter = obstructionQueryCamera.WorldViewCenter;
            if (__2 != null) viewCenter -= __2.Position;
            float distanceToView = Vector2.Distance(__0, viewCenter);
            float expandedRange = Math.Max(__1, distanceToView + viewRadius);
            if (expandedRange <= __1) return;
            __1 = expandedRange;
            __state.ExpandedForCamera = true;
        }

        private static void CaptureCameraPathHulls(Vector2 __0, Submarine __2, object __result, HullRangeSnapshot __state)
        {
            if (!obstructionQueryActive || retrievingNativeHullRange || !(__result is IList expandedHulls)) return;

            IList nativeHulls = expandedHulls;
            if (__state.ExpandedForCamera)
            {
                retrievingNativeHullRange = true;
                try
                {
                    nativeHulls = HullRangeQueryMethod.Invoke(null, new object[] { __0, __state.NativeRange, __2 }) as IList;
                }
                catch (Exception e)
                {
                    if (!hullRangeFilterWarningLogged)
                    {
                        hullRangeFilterWarningLogged = true;
                        LuaCsLogger.LogError("[AIC CameraPan] Could not rebuild the native LOS hull range: " + e);
                    }
                    return;
                }
                finally
                {
                    retrievingNativeHullRange = false;
                }

                if (nativeHulls == null) return;
            }

            var nativeHullSet = new HashSet<object>();
            foreach (object hull in nativeHulls)
            {
                nativeHullSet.Add(hull);
                if (!expandedHulls.Contains(hull)) expandedHulls.Add(hull);
            }
            nativeHullSetForPlayerOcclusion = nativeHullSet;
            cameraPathHullSetForShadowRendering = new HashSet<object>();
            foreach (object hull in expandedHulls)
            {
                cameraPathHullSetForShadowRendering.Add(hull);
            }
        }

        private static bool IncludeCameraPathHullsInShadowPass(object __instance, ref bool __result)
        {
            if (!obstructionQueryActive || cameraPathHullSetForShadowRendering == null
                || !cameraPathHullSetForShadowRendering.Contains(__instance)) return true;

            try
            {
                if (HullEnabledGetter.Invoke(__instance, null) is bool enabled)
                {
                    // The shadow mesh is clipped by the render target. Allow offscreen
                    // hulls into the pass so their projected shadows can reach the view.
                    __result = enabled;
                    return false;
                }
            }
            catch (Exception e)
            {
                if (!hullShadowFilterWarningLogged)
                {
                    hullShadowFilterWarningLogged = true;
                    LuaCsLogger.LogError("[AIC CameraPan] Could not check hull state for shadow rendering: " + e);
                }
            }
            return true;
        }

        private static bool FilterCameraOnlyHullOcclusion(object __instance, ref bool __result)
        {
            if (!obstructionQueryActive || nativeHullSetForPlayerOcclusion == null
                || nativeHullSetForPlayerOcclusion.Contains(__instance)) return true;

            // Hulls added for the panned camera cast shadows into the viewport, but they
            // must not affect the separate player-local head-to-body occlusion check.
            __result = false;
            return false;
        }

        private static void ClearSettings()
        {
            rangeSettings = new ConditionalWeakTable<CameraPan, RangeSetting>();
            obstructionQueryActive = false;
            obstructionQueryCamera = null;
            retrievingNativeHullRange = false;
            hullRangeFilterWarningLogged = false;
            hullShadowFilterWarningLogged = false;
            nativeHullSetForPlayerOcclusion = null;
            cameraPathHullSetForShadowRendering = null;
        }
    }
}
#endif
