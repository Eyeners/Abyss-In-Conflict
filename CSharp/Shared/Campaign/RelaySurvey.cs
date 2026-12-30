#if CLIENT
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace AIC.Components
{
    internal sealed class RelaySurvey
    {
        private const float Coverage = 30000f; // 300 metres in display units
        private static readonly ConditionalWeakTable<Item, RelaySurvey> Charts = new();
        private readonly List<(Vector2 Start, Vector2 End)> edges = new();
        private Level level;
        private Vector2 lastCenter;
        private float lastRadius;
        private double refreshAt;

        internal static void Install(Harmony harmony) =>
            harmony.Patch(AccessTools.Method(typeof(Sonar), "DrawSonar"),
                postfix: new HarmonyMethod(typeof(RelaySurvey), nameof(Draw)));

        private static void Draw(Sonar __instance, SpriteBatch spriteBatch, Rectangle rect)
        {
            var loaded = Level.Loaded;
            if (loaded?.BeaconStation == null || __instance.CurrentMode != Sonar.Mode.Passive ||
                RelayCampaign.Get(loaded.LevelData) is not { Active: true, Upgrade: RelayUpgrade.Survey } ||
                __instance.Item.Condition <= 0 || __instance.Voltage < __instance.MinVoltage ||
                (__instance.UseTransducers && !__instance.ConnectedTransducers.Any())) return;
            var pos = __instance.GetTransducerPos();
            var beacon = loaded.BeaconStation.WorldPosition;
            if (Vector2.DistanceSquared(pos, beacon) > Coverage * Coverage) return;
            float scale = __instance.DisplayScale;
            if (scale <= 0 || __instance.DisplayRadius <= 1) return;
            var origin = pos + __instance.DisplayOffset;
            float radius = (__instance.DisplayRadius - 1) / scale;
            var chart = Charts.GetValue(__instance.Item, _ => new RelaySurvey());
            if (chart.level != loaded || Timing.TotalTime >= chart.refreshAt ||
                Math.Abs(radius - chart.lastRadius) > 100 || Vector2.DistanceSquared(chart.lastCenter, origin) > 500 * 500)
                chart.Refresh(loaded, origin, radius, beacon);
            var screenCenter = rect.Center.ToVector2();
            var projection = new Vector2(scale, -scale);
            var tint = new Color(86, 164, 153, 160);
            foreach (var edge in chart.edges)
            {
                Vector2 a = edge.Start - origin, b = edge.End - origin;
                if (Clip(ref a, ref b, radius))
                    GUI.DrawLine(spriteBatch, screenCenter + a * projection, screenCenter + b * projection, tint);
            }
        }

        private void Refresh(Level loaded, Vector2 origin, float radius, Vector2 beacon)
        {
            level = loaded;
            lastCenter = origin;
            lastRadius = radius;
            refreshAt = Timing.TotalTime + 0.5;
            edges.Clear();
            int depth = 1 + (int)Math.Ceiling(Math.Min(radius + 500, 2 * Coverage) / Level.GridCellSize);
            foreach (var cell in loaded.GetCells(origin, depth))
            {
                if (cell.Body != null && cell.Body.BodyType != BodyType.Static) continue;
                foreach (var edge in cell.Edges)
                {
                    if (!edge.IsSolid) continue;
                    var a = edge.Point1 + cell.Translation - beacon;
                    var b = edge.Point2 + cell.Translation - beacon;
                    if (Clip(ref a, ref b, Coverage)) edges.Add((a + beacon, b + beacon));
                }
            }
        }

        // Clip both ends, including walls that cross the display with both endpoints outside.
        private static bool Clip(ref Vector2 a, ref Vector2 b, float radius)
        {
            var d = b - a;
            float length = d.LengthSquared();
            if (length < 0.0001f) return false;
            float t = -Vector2.Dot(a, d) / length;
            float halfChordSquared = (radius * radius - (a + t * d).LengthSquared()) / length;
            if (halfChordSquared <= 0) return false;
            float halfChord = (float)Math.Sqrt(halfChordSquared);
            float lo = Math.Max(0, t - halfChord), hi = Math.Min(1, t + halfChord);
            if (lo >= hi) return false;
            b = a + hi * d;
            a += lo * d;
            return true;
        }
    }
}
#endif
