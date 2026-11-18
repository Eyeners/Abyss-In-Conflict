#if CLIENT
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.LuaCs;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace AIC.Components
{
    // The native hitscan owns damage and endpoints; only its residual image drifts.
    public sealed class SpearlauncherTrail : IAssemblyPlugin
    {
        private const float Lifetime = 0.4f;
        private static readonly Identifier Round = "aic_wardens_spearlauncher_tungsten_round".ToIdentifier();
        private sealed record Trail(Vector2[] Points, float[] Lift, EffectAnchor Anchor, double Born);
        private static readonly List<Trail> trails = new();
        private static ConditionalWeakTable<Projectile, object> emitted = new();
        private static object session;
        private static readonly Vector2[] worldPoints = new Vector2[2045];
        private static readonly Vector2[] screenPoints = new Vector2[2045];
        private static readonly Vector2[] sides = new Vector2[2045];
        private static readonly VertexPositionColor[] mesh = new VertexPositionColor[2044 * 24 * 2];
        private Harmony harmony;
        public void Initialize()
        {
            harmony = new Harmony("aic.spearlauncher.trail");
            harmony.Patch(AccessTools.Method(typeof(Projectile), "LaunchProjSpecific"),
                prefix: new HarmonyMethod(typeof(SpearlauncherTrail), nameof(Launch)));
        }
        public void PreInitPatching() { }
        public void OnLoadCompleted() { }
        public void Dispose() { harmony?.UnpatchSelf(); Clear(); }
        private static void Clear(object nextSession = null)
        { trails.Clear(); emitted = new(); session = nextSession; }
        internal static bool Active
        {
            get
            {
                if (!ReferenceEquals(session, GameMain.GameSession)) Clear(GameMain.GameSession);
                double now = Timing.TotalTime;
                trails.RemoveAll(t => now < t.Born || now - t.Born >= Lifetime);
                return trails.Count > 0;
            }
        }
        private static bool Launch(Projectile __instance, Vector2 startLocation, Vector2 endLocation)
        {
            if (__instance.Item.Prefab.Identifier != Round) return true;
            if (!ReferenceEquals(session, GameMain.GameSession)) Clear(GameMain.GameSession);
            if (emitted.TryGetValue(__instance, out _)) return false;
            emitted.Add(__instance, new object());
            // DoHitscan supplies world display coordinates, before the native
            // particle-only coordinate conversion in LaunchProjSpecific.
            float length = Vector2.Distance(startLocation, endLocation);
            if (!float.IsFinite(length) || length < 1) return false;
            Vector2 delta = endLocation - startLocation;
            Vector2 side = new(-delta.Y / length, delta.X / length);
            int samples = Math.Clamp((int)Math.Ceiling(length / 5), 1, 512);
            bool air = false;
            for (int i = 0; i <= samples; i++)
            {
                Vector2 point = Vector2.Lerp(startLocation, endLocation, i / (float)samples);
                if (!InWater(point, out var hull)) { air = true; continue; }
                Vector2 bubble = point + side * Rand.Range(-1.5f, 1.5f);
                if (!InWater(bubble, out hull)) bubble = point;
                GameMain.ParticleManager?.CreateParticle("aic_spear_microbubbles", bubble,
                    side * Rand.Range(-2f, 2f) + Vector2.UnitY * Rand.Range(4f, 10f), 0, hull);
            }
            if (!air) return false;
            int count = Math.Clamp((int)Math.Ceiling(length / 30) + 1, 2, 512);
            var points = new Vector2[count]; var lift = new float[count];
            for (int i = 0; i < count; i++)
            {
                points[i] = Vector2.Lerp(startLocation, endLocation, i / (float)(count - 1));
                lift[i] = Rand.Range(12f, 30f);
            }
            if (trails.Count >= 64) trails.RemoveAt(0);
            trails.Add(new Trail(points, lift, EffectAnchor.At(startLocation), Timing.TotalTime));
            return false;
        }
        private static bool InWater(Vector2 world, out Hull hull)
        {
            hull = Hull.FindHull(world, useWorldCoordinates: true);
            return hull == null || hull.WaterVolume > 0 && world.Y < hull.WorldSurface;
        }
        internal static Vector2 RibbonSide(Vector2 before, Vector2 point, Vector2 after)
        {
            Vector2 incoming = point - before, outgoing = after - point;
            if (incoming.LengthSquared() < 0.000001f) incoming = outgoing;
            if (outgoing.LengthSquared() < 0.000001f) outgoing = incoming;
            if (incoming.LengthSquared() < 0.000001f) return Vector2.UnitY;
            incoming.Normalize(); outgoing.Normalize();
            Vector2 tangent = incoming + outgoing;
            if (tangent.LengthSquared() < 0.000001f) tangent = outgoing;
            tangent.Normalize();
            Vector2 side = new(-tangent.Y, tangent.X), edgeNormal = new(-outgoing.Y, outgoing.X);
            return side / Math.Max(0.5f, Vector2.Dot(side, edgeNormal));
        }
        internal static void Draw(GameScreen screen, GraphicsDevice graphics, BasicEffect effect)
        {
            var cam = screen.Cam;
            bool textured = effect.TextureEnabled;
            var blend = graphics.BlendState;
            effect.TextureEnabled = false;
            graphics.BlendState = BlendState.NonPremultiplied;
            try
            {
              foreach (var trail in trails)
              {
                float age = (float)(Timing.TotalTime - trail.Born);
                float alpha = MathHelper.Clamp(1 - age / Lifetime, 0, 1);
                Vector2 offset = trail.Anchor.Offset, drawOffset = trail.Anchor.DrawOffset;
                int count = (trail.Points.Length - 1) * 4 + 1;
                // Catmull-Rom keeps the original drifting nodes while removing
                // sharp changes in slope. Shared ribbon edges eliminate line caps.
                for (int i = 0; i < count; i++)
                {
                    int segment = Math.Min(i / 4, trail.Points.Length - 2);
                    float t = (i - segment * 4) / 4f;
                    float lift = MathHelper.CatmullRom(trail.Lift[Math.Max(0, segment - 1)], trail.Lift[segment],
                        trail.Lift[segment + 1], trail.Lift[Math.Min(trail.Lift.Length - 1, segment + 2)], t);
                    Vector2 point = Vector2.Lerp(trail.Points[segment], trail.Points[segment + 1], t) + Vector2.UnitY * (lift * age);
                    worldPoints[i] = point;
                    screenPoints[i] = cam.WorldToScreen(point + drawOffset);
                }
                for (int i = 0; i < count; i++)
                    sides[i] = RibbonSide(screenPoints[Math.Max(0, i - 1)], screenPoints[i], screenPoints[Math.Min(count - 1, i + 1)]);
                int vertices = 0;
                float core = Math.Max(1.4f, 2.4f * cam.Zoom) * 0.5f;
                float outer = Math.Max(4.5f, 8 * cam.Zoom) * 0.5f;
                var glow = new Color(210, 215, 225, (int)(alpha * 90));
                var edge = new Color(210, 215, 225, 0);
                var bright = new Color(245, 240, 230, (int)(alpha * 220));
                for (int i = 1; i < count; i++)
                    AirLine(worldPoints[i - 1], worldPoints[i], screenPoints[i - 1], screenPoints[i], sides[i - 1], sides[i], 0);
                if (vertices > 0)
                {
                    foreach (var pass in effect.CurrentTechnique.Passes)
                    { pass.Apply(); graphics.DrawUserPrimitives(PrimitiveType.TriangleList, mesh, 0, vertices / 3); }
                }
                void AirLine(Vector2 a, Vector2 b, Vector2 screenA, Vector2 screenB, Vector2 sideA, Vector2 sideB, int depth)
                {
                    if (vertices + 24 > mesh.Length) return;
                    Vector2 mid = (a + b) * 0.5f;
                    bool wetA = InWater(a + offset, out _), wetB = InWater(b + offset, out _);
                    bool wetMid = InWater(mid + offset, out _);
                    if (wetA && wetB && wetMid) return;
                    if (wetA || wetB || wetMid)
                    {
                        if (depth < 6)
                        {
                            Vector2 screenMid = (screenA + screenB) * 0.5f, sideMid = (sideA + sideB) * 0.5f;
                            AirLine(a, mid, screenA, screenMid, sideA, sideMid, depth + 1);
                            AirLine(mid, b, screenMid, screenB, sideMid, sideB, depth + 1);
                        }
                        return;
                    }
                    Band(-outer, -core, edge, glow);
                    Band(-core, core, glow, glow);
                    Band(core, outer, glow, edge);
                    Band(-core, core, bright, bright);
                    void Band(float left, float right, Color leftColor, Color rightColor)
                    {
                        Vector2 al = screenA + sideA * left, ar = screenA + sideA * right;
                        Vector2 bl = screenB + sideB * left, br = screenB + sideB * right;
                        V(al, leftColor); V(ar, rightColor); V(bl, leftColor);
                        V(ar, rightColor); V(br, rightColor); V(bl, leftColor);
                    }
                    void V(Vector2 point, Color color) => mesh[vertices++] = new VertexPositionColor(new Vector3(point, 0), color);
                }
              }
            }
            finally { effect.TextureEnabled = textured; graphics.BlendState = blend; }
        }
    }
}
#endif
