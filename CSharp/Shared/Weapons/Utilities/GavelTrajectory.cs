#if CLIENT
using System;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.LuaCs;
using Barotrauma.Networking;
using FarseerPhysics;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace AIC.Components
{
    public sealed class GavelTrajectory : IAssemblyPlugin
    {
        private static readonly Identifier PreviewTag = "aic_ballistic_preview".ToIdentifier();
        private const float RefreshInterval = 0.1f;
        private const float Horizon = 2.4f;
        private const int Segments = 48;
        private static readonly Vector2[] points = new Vector2[Segments + 2];
        private static int obstructionIndex;
        private static Item cachedWeapon;
        private static Item cachedAmmo;
        private static Submarine cachedSub;
        private static double nextRefresh;
        private static bool valid;
        private static int cachedMode;
        private static bool cachedAuto;
        private static bool cachedSolved;
        private static Color trajectoryColor;
        private static int pointCount;
        private Harmony harmony;

        public void Initialize()
        {
            harmony = new Harmony("aic.gavel.trajectory");
            harmony.Patch(AccessTools.Method(typeof(RangedWeapon), "DrawHUD",
                new[] { typeof(SpriteBatch), typeof(Character) }),
                prefix: new HarmonyMethod(typeof(GavelTrajectory), nameof(Prepare)),
                postfix: new HarmonyMethod(typeof(GavelTrajectory), nameof(Draw)),
                finalizer: new HarmonyMethod(typeof(GavelTrajectory), nameof(RestoreCrosshair)));
        }

        public void PreInitPatching() { }
        public void OnLoadCompleted() { }
        public void Dispose()
        {
            harmony?.UnpatchSelf();
            cachedWeapon = null;
            cachedAmmo = null;
            cachedSub = null;
            valid = false;
        }

        private static void Prepare(RangedWeapon __instance, Character character,
            ref float ___crossHairPosDirtyTimer, out float? __state)
        {
            __state = null;
            var item = __instance.Item;
            if (!item.HasTag(PreviewTag)) return;
            if (character != Character.Controlled || character == null || character.IsDead
                || character.IsIncapacitated || character.InWater || item.InWater
                || item.Removed || item.Condition <= 0 || item.body == null
                || !character.IsKeyDown(InputType.Aim) || Screen.Selected?.Cam == null)
            {
                valid = false;
                return;
            }

            // False is essential: prediction must not activate ammunition containers.
            var projectile = __instance.FindProjectile(false);
            if (projectile == null || projectile.Hitscan || projectile.Item.body == null)
            {
                valid = false;
                return;
            }
            var controls = item.GetComponent<GavelBallistics>();
            int mode = controls?.GavelMode ?? 0;
            bool auto = controls?.GavelAutoSolve == true;
            if (!valid || cachedWeapon != item || cachedAmmo != projectile.Item
                || cachedMode != mode || cachedAuto != auto
                || cachedSub != item.Submarine || Timing.TotalTime >= nextRefresh)
            {
                cachedWeapon = item;
                cachedAmmo = projectile.Item;
                cachedSub = item.Submarine;
                cachedMode = mode;
                cachedAuto = auto;
                nextRefresh = Timing.TotalTime + RefreshInterval;
                Vector2 origin = item.body.SimPosition + __instance.TransformedBarrelPos;
                float angle = item.body.Rotation - (item.body.Dir == 1 ? 0 : MathHelper.Pi);
                // Native DoLaunch multiplies impulse by mass before applying it.
                float speed = GavelBallistics.Speed(__instance, projectile);
                Vector2 velocity = new Vector2((float)Math.Cos(angle), (float)Math.Sin(angle)) * speed;
                float horizon = Horizon;
                trajectoryColor = new Color(110, 210, 235, 150);
                cachedSolved = false;
                if (auto)
                {
                    Vector2 target = Screen.Selected.Cam.ScreenToWorld(PlayerInput.MousePosition);
                    target = ConvertUnits.ToSimUnits(target - (cachedSub?.Position ?? Vector2.Zero));
                    if (GavelBallistics.TrySolve(__instance, projectile, origin, target, out var solved, out var flightTime, true))
                    {
                        velocity = solved;
                        horizon = flightTime;
                        cachedSolved = true;
                    }
                    else trajectoryColor = new Color(240, 150, 80, 180);
                }
                Vector2 gravity = GameMain.World.Gravity * projectile.Item.body.FarseerBody.GravityScale;
                float damping = projectile.Item.body.FarseerBody.LinearDamping;
                pointCount = 0;
                obstructionIndex = int.MaxValue;
                Vector2 previous = item.body.SimPosition;
                var trace = new GavelBallistics.ObstacleTrace(item, projectile);
                for (int i = 0; i <= Segments; i++)
                {
                    float t = horizon * i / Segments;
                    Vector2 next = origin + GavelBallistics.Travel(velocity, gravity, damping, t);
                    // Include the weapon-to-muzzle segment so a muzzle protruding through a wall cannot bypass it.
                    if (obstructionIndex == int.MaxValue && trace.Blocked(previous, next, i > 0))
                    {
                        if (i > 0)
                            points[pointCount++] = ConvertUnits.ToDisplayUnits(trace.ObstructionPoint);
                        obstructionIndex = pointCount - 1;
                        if (!auto) break;
                    }
                    points[pointCount++] = ConvertUnits.ToDisplayUnits(next);
                    previous = next;
                }
                valid = true;
            }

            if (cachedSolved)
            {
                __state = ___crossHairPosDirtyTimer;
                ___crossHairPosDirtyTimer = float.PositiveInfinity;
            }
        }

        private static void RestoreCrosshair(ref float ___crossHairPosDirtyTimer, float? __state)
        {
            if (__state.HasValue) ___crossHairPosDirtyTimer = __state.Value;
        }

        private static void Draw(RangedWeapon __instance, SpriteBatch spriteBatch)
        {
            if (!valid || cachedWeapon != __instance.Item || Screen.Selected?.Cam == null) return;
            var camera = Screen.Selected.Cam;
            Vector2 submarineOffset = cachedSub?.Position ?? Vector2.Zero;
            for (int i = 1; i < pointCount; i++)
            {
                // Cached points remain submarine-local so a moving submarine does not leave the line behind.
                Vector2 a = camera.WorldToScreen(points[i - 1] + submarineOffset);
                Vector2 b = camera.WorldToScreen(points[i] + submarineOffset);
                if (float.IsNaN(a.X) || float.IsNaN(a.Y) || float.IsNaN(b.X) || float.IsNaN(b.Y)) continue;
                GUI.DrawLine(spriteBatch, a, b,
                    i > obstructionIndex ? new Color(245, 211, 72, 180) : trajectoryColor, width: 2);
            }
        }
    }
}
#endif
