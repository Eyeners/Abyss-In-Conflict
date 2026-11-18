#if CLIENT
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Barotrauma;
using Barotrauma.Items.Components;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    // Only the controlled wearer's zero-gravity surface mode rotates the view.
    internal static class MagneticSurfaceCamera
    {
        private sealed class State
        {
            internal Character Owner;
            internal object Session;
            internal float Angle, Start, Travel, Target, Elapsed, Applied, ViewAngle;
            internal bool Moving;
        }
        private static readonly Dictionary<Camera, State> states = new();
        internal static void Register(Harmony harmony)
        {
            harmony.Patch(AccessTools.Method(typeof(Camera), nameof(Camera.MoveCamera)),
                prefix: new HarmonyMethod(typeof(MagneticSurfaceCamera), nameof(Begin)),
                postfix: new HarmonyMethod(typeof(MagneticSurfaceCamera), nameof(End)),
                finalizer: new HarmonyMethod(typeof(MagneticSurfaceCamera), nameof(End)),
                transpiler: new HarmonyMethod(typeof(MagneticSurfaceCamera), nameof(LookOffset)));
            harmony.Patch(AccessTools.Method(typeof(Camera), nameof(Camera.UpdateTransform)),
                postfix: new HarmonyMethod(typeof(MagneticSurfaceCamera), nameof(Bounds)));
            harmony.Patch(AccessTools.Method(typeof(Camera), nameof(Camera.StopMovement)),
                postfix: new HarmonyMethod(typeof(MagneticSurfaceCamera), nameof(Stopped)));
            harmony.Patch(AccessTools.Method(typeof(RangedWeapon), nameof(RangedWeapon.UpdateHUDComponentSpecific)),
                postfix: new HarmonyMethod(typeof(MagneticSurfaceCamera), nameof(Crosshair)));
        }
        private static void Crosshair(RangedWeapon __instance, Camera cam)
        {
            if (cam == null || !states.ContainsKey(cam) || __instance.Item.body == null) return;
            // The vanilla HUD uses a world barrel angle as a screen direction, ignoring camera rotation.
            Vector2 origin = __instance.Item.DrawPosition;
            float angle = __instance.Item.body.TransformedRotation;
            Vector2 forward = new((float)Math.Cos(angle), (float)Math.Sin(angle));
            __instance.crosshairPos = ProjectCrosshair(cam, origin, forward, __instance.BarrelScreenPos, PlayerInput.MousePosition);
        }
        internal static Vector2 ProjectCrosshair(Camera cam, Vector2 origin, Vector2 forward, Vector2 barrel, Vector2 mouse)
        {
            Vector2 screenDirection = cam.WorldToScreen(origin + forward * 100) - cam.WorldToScreen(origin);
            if (screenDirection.LengthSquared() < 0.0001f) return barrel;
            screenDirection.Normalize();
            return Vector2.Clamp(barrel + screenDirection * Vector2.Distance(barrel, mouse),
                Vector2.Zero, cam.Resolution.ToVector2());
        }
        private static bool Main(Camera cam) => GameMain.GameScreen?.Cam == cam && Screen.Selected == GameMain.GameScreen
            && GameMain.GameSession != null;
        private static void Begin(Camera __instance, float deltaTime)
        {
            states.TryGetValue(__instance, out var s);
            if (!Main(__instance)) { if (s != null) Remove(__instance, s); return; }
            var user = Character.Controlled;
            var boots = MagneticBoots.Get(user);
            float target = boots?.IsOn == true && boots.RotateView && (boots.WallWalk.Active || boots.WallWalk.Drifting)
                && MovementState.Conscious(user) && GameMain.World.Gravity.LengthSquared() <= 0.01f
                ? boots.WallWalk.PoseFrame.Angle : 0;
            if (s == null)
            {
                if (target == 0) return;
                states[__instance] = s = new State { Owner = user, Session = GameMain.GameSession };
            }
            __instance.Rotation -= s.Applied; s.Applied = 0;
            if (s.Owner != user || !ReferenceEquals(s.Session, GameMain.GameSession))
            { s.Angle = 0; s.Target = float.NaN; s.Owner = user; s.Session = GameMain.GameSession; }
            if (!float.IsFinite(s.Target) || Math.Abs(SurfaceFrame.Wrap(target - s.Target)) > 0.0001f)
            {
                s.Start = s.Angle; s.Target = target; s.Travel = SurfaceFrame.Wrap(target - s.Angle); s.Elapsed = 0;
            }
            s.Elapsed = Math.Min(0.3f, s.Elapsed + Math.Max(0, deltaTime));
            float t = s.Elapsed / 0.3f;
            float eased = t * t * t * (t * (t * 6 - 15) + 10);
            s.Angle = SurfaceFrame.Wrap(s.Start + s.Travel * eased);
            s.ViewAngle = __instance.Rotation + __instance.AngularVelocity * deltaTime + s.Angle;
            s.Moving = true;
        }
        private static void End(Camera __instance)
        {
            if (!states.TryGetValue(__instance, out var s) || !s.Moving) return;
            s.Moving = false; s.Applied = s.Angle; __instance.Rotation += s.Applied;
            if (s.Target == 0 && s.Elapsed >= 0.3f) Remove(__instance, s);
        }
        private static Vector2 RotateLook(Vector2 offset, Camera cam)
        {
            if (!states.TryGetValue(cam, out var s) || !s.Moving) return offset;
            float sin = (float)Math.Sin(s.ViewAngle), cos = (float)Math.Cos(s.ViewAngle);
            return new Vector2(offset.X * cos - offset.Y * sin, offset.X * sin + offset.Y * cos);
        }
        internal static IEnumerable<CodeInstruction> LookOffset(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            var code = instructions.ToList();
            var target = AccessTools.PropertyGetter(__originalMethod.DeclaringType, nameof(Camera.TargetPos));
            var add = AccessTools.Method(typeof(Vector2), "op_Addition", new[] { typeof(Vector2), typeof(Vector2) });
            int match = -1;
            for (int i = 0; i + 2 < code.Count; i++)
                if (code[i].Calls(target) && code[i + 1].IsLdloc() && code[i + 2].Calls(add))
                {
                    if (match >= 0) throw new InvalidOperationException("Ambiguous surface-camera look offset.");
                    match = i + 2;
                }
            if (match < 0) throw new MissingMethodException("Surface-camera look offset was not found.");
            var load = new CodeInstruction(OpCodes.Ldarg_0);
            load.labels.AddRange(code[match].labels); load.blocks.AddRange(code[match].blocks);
            code[match].labels.Clear(); code[match].blocks.Clear();
            code.InsertRange(match, new[] { load, new CodeInstruction(OpCodes.Call,
                AccessTools.Method(typeof(MagneticSurfaceCamera), nameof(RotateLook))) });
            return code;
        }
        private static void Bounds(Camera __instance)
        {
            if (!states.ContainsKey(__instance)) return;
            Vector2 a = __instance.ScreenToWorld(Vector2.Zero), b = __instance.ScreenToWorld(new Vector2(__instance.Resolution.X, 0));
            Vector2 c = __instance.ScreenToWorld(new Vector2(0, __instance.Resolution.Y)), d = __instance.ScreenToWorld(__instance.Resolution.ToVector2());
            float left = Math.Min(Math.Min(a.X, b.X), Math.Min(c.X, d.X));
            float right = Math.Max(Math.Max(a.X, b.X), Math.Max(c.X, d.X));
            float top = Math.Max(Math.Max(a.Y, b.Y), Math.Max(c.Y, d.Y));
            float bottom = Math.Min(Math.Min(a.Y, b.Y), Math.Min(c.Y, d.Y));
            __instance.WorldView = new Rectangle((int)Math.Floor(left), (int)Math.Ceiling(top),
                (int)Math.Ceiling(right - left), (int)Math.Ceiling(top - bottom));
        }
        private static void Stopped(Camera __instance)
        {
            if (!states.TryGetValue(__instance, out var s)) return;
            // Native StopMovement already clears the camera's rotation.
            s.Applied = 0;
            if (!Main(__instance)) { states.Remove(__instance); return; }
            s.Applied = s.Angle; __instance.Rotation += s.Applied;
        }
        private static void Remove(Camera cam, State state)
        { cam.Rotation -= state.Applied; states.Remove(cam); cam.Zoom = cam.Zoom; }
        internal static void Dispose()
        { foreach (var pair in states.ToArray()) Remove(pair.Key, pair.Value); }
    }
}
#endif
