using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Networking;
using HarmonyLib;

namespace AIC.Components
{
    internal static class FleetNetwork
    {
        private const string Request = "aic.fleets.refresh.1", Snapshot = "aic.fleets.state.1";
        private static bool enabled, dirty;
#if SERVER
        private static readonly Dictionary<Client,double> recent = new();
        private static int sequence;
#else
        private static Map receiving;
        private static string[] parts;
        private static int sequence;
        private static bool awaitingState;
        private static double retryAfter;
#endif

        internal static void Install(Harmony harmony)
        {
            enabled = true;
#if SERVER
            LuaCsSetup.Instance.Networking.Receive(Request, (IReadMessage msg, Client sender) =>
            {
                if (!enabled || sender == null || !sender.InGame || RelayCampaign.Map is not Map map ||
                    msg.LengthBytes > 512 || msg.ReadString() != map.Seed) return;
                if (recent.TryGetValue(sender, out double last) && Timing.TotalTime - last < 1) return;
                recent[sender] = Timing.TotalTime;
                Send(map, new[] { sender });
            });
            harmony.Patch(AccessTools.Method(typeof(GameSession), nameof(GameSession.Update), new[]{typeof(float)}),
                postfix: new HarmonyMethod(typeof(FleetNetwork), nameof(Flush)));
#else
            harmony.Patch(AccessTools.Method(typeof(GameSession), nameof(GameSession.Update), new[]{typeof(float)}),
                postfix: new HarmonyMethod(typeof(FleetNetwork), nameof(RetryRefresh)));
            LuaCsSetup.Instance.Networking.Receive(Snapshot, (IReadMessage msg) =>
            {
                if (!enabled || RelayCampaign.Map is not Map map || msg.ReadString() != map.Seed) return;
                int serial = msg.ReadInt32(), total = msg.ReadUInt16(), index = msg.ReadUInt16();
                if (total == 0 || index >= total) return;
                if (map != receiving || serial != sequence)
                {
                    if (map == receiving && serial < sequence) return;
                    receiving = map; sequence = serial; parts = new string[total];
                }
                if (parts == null || parts.Length != total) return;
                parts[index] = msg.ReadString();
                if (parts.Any(s => s == null)) return;
                var xml = XElement.Parse(string.Concat(parts));
                parts = null;
                FleetCampaign.Load(map, xml);
                awaitingState = false;
            });
#endif
        }

        internal static void Dirty() { dirty = true; }
        internal static void Refresh()
        {
#if CLIENT
            if (!enabled || GameMain.Client == null || RelayCampaign.Map is not Map map) return;
            awaitingState = true;
            retryAfter = Timing.TotalTime + 3.0;
            var msg = LuaCsSetup.Instance.Networking.Start(Request);
            msg.WriteString(map.Seed);
            LuaCsSetup.Instance.Networking.Send(msg);
#endif
        }
#if CLIENT
        private static void RetryRefresh()
        {
            if (awaitingState && Timing.TotalTime >= retryAfter) Refresh();
        }
#endif
#if SERVER
        private static void Flush()
        {
            if (!dirty || RelayCampaign.Map is not Map map || GameMain.Server == null) return;
            dirty = false;
            recent.Keys.Where(c => !GameMain.Server.ConnectedClients.Contains(c)).ToList().ForEach(c => recent.Remove(c));
            Send(map, GameMain.Server.ConnectedClients.Where(c => c.InGame).ToArray());
        }
        private static void Send(Map map, Client[] clients)
        {
            if (clients.Length == 0 || FleetCampaign.Serialize(map, true) is not XElement data) return;
            string xml = data.ToString(SaveOptions.DisableFormatting);
            // Chunk independently of cargo and wreck count; a network string's length field is limited.
            const int limit = 2400;
            var chunks = new List<string>();
            for (int at = 0; at < xml.Length;)
            {
                int length = Math.Min(limit, xml.Length - at);
                if (char.IsHighSurrogate(xml[at + length - 1])) length--;
                chunks.Add(xml.Substring(at, length));
                at += length;
            }
            int serial = ++sequence;
            foreach (var client in clients)
                for (int i = 0; i < chunks.Count; i++)
                {
                    var msg = LuaCsSetup.Instance.Networking.Start(Snapshot);
                    msg.WriteString(map.Seed); msg.WriteInt32(serial);
                    msg.WriteUInt16((ushort)chunks.Count); msg.WriteUInt16((ushort)i);
                    msg.WriteString(chunks[i]);
                    LuaCsSetup.Instance.Networking.Send(msg, client.Connection);
                }
        }
#endif
        internal static void Dispose()
        {
            enabled = dirty = false;
            sequence = 0;
#if SERVER
            recent.Clear();
#else
            receiving = null; parts = null; awaitingState = false;
#endif
        }
    }
}
