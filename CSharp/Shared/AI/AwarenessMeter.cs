using System;
using System.Collections.Generic;
using Barotrauma;
using Barotrauma.LuaCs;
using Barotrauma.Networking;
using HarmonyLib;
#if CLIENT
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
#endif

namespace AIC.Components
{
    // The meter displays recognition; it never advances recognition or creates an AI target.
    public sealed class AwarenessMeter : IAssemblyPlugin
    {
        private const string Message = "aic.stealth.awareness";
        private sealed class Reading
        {
            internal float Progress;
            internal double Updated, Completed;
#if CLIENT
            internal float Display;
            internal double Drawn;
#endif
        }
        private static readonly Dictionary<(Character Observer, Character Target), Reading> readings = new();
        private static readonly List<(Character Observer, Character Target)> expired = new();
        private Harmony harmony;
#if SERVER
        private static double nextSync;
        private static readonly Dictionary<Character, List<(Character Observer, Reading Reading)>> syncByTarget = new();
#endif
#if CLIENT
        private static bool receiving;
#endif

        internal static void Track(Character observer, Character target, float progress)
        {
            if (!OpticalCamouflageAI.Authority || observer == null || target == null || observer == target
                || observer.AIController == null || observer.Removed || observer.IsDead
                || (!(StationCrime.StationObserver(observer) && target.IsOnPlayerTeam)
                    && (observer.AIController is EnemyAIController ? observer.IsFriendly(target)
                        : HumanAIController.IsFriendly(observer, target)))) return;
            var key = (observer, target);
            if (progress <= 0) { readings.Remove(key); return; }
            if (!readings.TryGetValue(key, out var reading))
            {
                // Already known opponents must not repeatedly restart a completed indicator.
                if (progress >= 1) return;
                readings.Add(key, reading = new Reading());
            }
            if (progress >= 1 && reading.Progress < 1) reading.Completed = Timing.TotalTime;
            reading.Progress = Math.Clamp(progress, 0, 1);
            reading.Updated = Timing.TotalTime;
        }

        private static void Update()
        {
            double now = Timing.TotalTime;
            expired.Clear();
            foreach (var pair in readings)
                if (pair.Key.Observer.Removed || pair.Key.Observer.IsDead || pair.Key.Target.Removed || pair.Key.Target.IsDead
                    || now - pair.Value.Updated > 0.6
                    || (pair.Value.Progress >= 1 && now - pair.Value.Completed > 0.8)) expired.Add(pair.Key);
            foreach (var key in expired) readings.Remove(key);
#if SERVER
            if (GameMain.Server == null || now < nextSync) return;
            nextSync = now + 0.1;
            syncByTarget.Clear();
            foreach (var pair in readings)
            {
                if (!syncByTarget.TryGetValue(pair.Key.Target, out var entries))
                    syncByTarget.Add(pair.Key.Target, entries = new List<(Character Observer, Reading Reading)>());
                entries.Add((pair.Key.Observer, pair.Value));
            }
            foreach (var client in GameMain.Server.ConnectedClients)
            {
                var target = client.Character;
                if (target == null) continue;
                if (!syncByTarget.TryGetValue(target, out var entries))
                {
                    var empty = LuaCsSetup.Instance.Networking.Start(Message);
                    empty.WriteUInt16(target.ID);
                    empty.WriteByte(0);
                    LuaCsSetup.Instance.Networking.Send(empty, client.Connection);
                    continue;
                }
                byte count = (byte)Math.Min(64, entries.Count);
                var message = LuaCsSetup.Instance.Networking.Start(Message);
                message.WriteUInt16(target.ID);
                message.WriteByte(count);
                for (int i = 0; i < count; i++)
                {
                    var entry = entries[i];
                    message.WriteUInt16(entry.Observer.ID);
                    message.WriteByte(entry.Reading.Progress >= 1 ? (byte)255 : (byte)Math.Min(254, Math.Round(entry.Reading.Progress * 255)));
                }
                LuaCsSetup.Instance.Networking.Send(message, client.Connection);
            }
#endif
        }

#if CLIENT
        private static readonly HashSet<(Character Observer, Character Target)> received = new();
        private static void Receive(IReadMessage message)
        {
            if (!receiving) return;
            ushort targetId = message.ReadUInt16();
            int count = message.ReadByte();
            var target = Character.Controlled;
            received.Clear();
            double now = Timing.TotalTime;
            for (int i = 0; i < count; i++)
            {
                ushort observerId = message.ReadUInt16();
                float progress = message.ReadByte() / 255f;
                if (target == null || target.ID != targetId || Entity.FindEntityByID(observerId) is not Character observer) continue;
                var key = (observer, target);
                received.Add(key);
                if (!readings.TryGetValue(key, out var reading)) readings.Add(key, reading = new Reading());
                if (progress >= 1 && reading.Progress < 1) reading.Completed = now;
                reading.Progress = progress; reading.Updated = now;
            }
            expired.Clear();
            foreach (var pair in readings)
                if (!received.Contains(pair.Key)) expired.Add(pair.Key);
            foreach (var key in expired) readings.Remove(key);
        }

        // DrawFront already has the world camera transform. Inverse zoom keeps the icon the same screen size.
        private static void Draw(Character __instance, SpriteBatch spriteBatch, Camera cam)
        {
            var target = Character.Controlled;
            if (GUI.DisableHUD || target == null || target.IsDead || __instance.Removed || !__instance.Enabled || __instance.IsDead
                || __instance.InvisibleTimer > 0 || __instance.AnimController == null
                || !readings.TryGetValue((__instance, target), out var reading)) return;
            double now = Timing.TotalTime;
            if (now - reading.Updated > 0.6 || (reading.Progress >= 1 && now - reading.Completed > 0.8)) return;
            float dt = (float)Math.Clamp(now - reading.Drawn, 0, 0.1);
            reading.Drawn = now;
            // Completion is exact; partial readings interpolate the server's 10 Hz snapshots.
            reading.Display = reading.Progress >= 1 ? 1
                : MathHelper.Lerp(reading.Display, reading.Progress, 1 - (float)Math.Exp(-dt * 20));
            float scale = GUI.Scale / Math.Max(cam.Zoom, 0.01f);
            Vector2 head = __instance.AnimController.SimplePhysicsEnabled ? __instance.DrawPosition
                : __instance.GetSeeingLimb()?.body?.DrawPosition ?? __instance.DrawPosition;
            Vector2 center = new Vector2(head.X, -head.Y) - new Vector2(0, 33 * scale);
            Color red = new Color(235, 55, 48);
            Color track = new Color(40, 15, 15, 235);
            Color yellow = new Color(255, 216, 45);
            Vector2 top = center + new Vector2(0, -14) * scale;
            Vector2 left = center + new Vector2(-16, 13) * scale;
            Vector2 right = center + new Vector2(16, 13) * scale;
            // Yellow travels inside the border: apex -> left corner -> right corner -> apex.
            Edge(spriteBatch, top, left, red, track, scale);
            Edge(spriteBatch, left, right, red, track, scale);
            Edge(spriteBatch, right, top, red, track, scale);
            float side = Vector2.Distance(top, left), bottom = Vector2.Distance(left, right);
            float remaining = reading.Display * (side * 2 + bottom);
            Fill(spriteBatch, top, left, yellow, scale, ref remaining);
            Fill(spriteBatch, left, right, yellow, scale, ref remaining);
            Fill(spriteBatch, right, top, yellow, scale, ref remaining);
            GUI.DrawLine(spriteBatch, center + new Vector2(0, -5) * scale,
                center + new Vector2(0, 3) * scale, red, width: 3 * scale);
            GUI.DrawLine(spriteBatch, center + new Vector2(-0.5f, 8) * scale,
                center + new Vector2(0.5f, 8) * scale, red, width: 3 * scale);
        }
        private static void Edge(SpriteBatch batch, Vector2 from, Vector2 to, Color red, Color track, float scale)
        {
            GUI.DrawLine(batch, from, to, red, width: 5 * scale);
            GUI.DrawLine(batch, from, to, track, width: 3 * scale);
        }
        private static void Fill(SpriteBatch batch, Vector2 from, Vector2 to, Color color, float scale, ref float remaining)
        {
            if (remaining <= 0) return;
            float length = Vector2.Distance(from, to);
            GUI.DrawLine(batch, from, Vector2.Lerp(from, to, Math.Min(1, remaining / length)), color, width: 3 * scale);
            remaining -= length;
        }
#endif
        private static void Clear()
        {
            readings.Clear(); expired.Clear();
#if SERVER
            nextSync = 0; syncByTarget.Clear();
#endif
#if CLIENT
            received.Clear();
#endif
        }
        public void Initialize()
        {
            harmony = new Harmony("aic.stealth.awareness");
            try
            {
                harmony.Patch(AccessTools.Method(typeof(GameScreen), "Update"), postfix: new HarmonyMethod(GetType(), nameof(Update)));
                harmony.Patch(AccessTools.Method(typeof(GameSession), "EndRound"), postfix: new HarmonyMethod(GetType(), nameof(Clear)));
#if CLIENT
                harmony.Patch(AccessTools.Method(typeof(Character), "DrawFront", new[] { typeof(SpriteBatch), typeof(Camera) }),
                    postfix: new HarmonyMethod(GetType(), nameof(Draw)));
                receiving = true;
                LuaCsSetup.Instance.Networking.Receive(Message, (IReadMessage message) => Receive(message));
#endif
            }
            catch (Exception e) { Dispose(); LuaCsLogger.LogError("[AIC AwarenessMeter] " + e); }
        }
        public void Dispose()
        {
#if CLIENT
            receiving = false;
#endif
            harmony?.UnpatchSelf(); Clear();
        }
        public void PreInitPatching() { }
        public void OnLoadCompleted() { }
    }
}
