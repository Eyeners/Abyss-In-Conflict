using System;
using System.Linq;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Networking;

namespace AIC.Components
{
    internal static class RelayNetwork
    {
        private enum Order : byte { Refresh, Build, Upgrade }
        private const string Request = "aic.relay.request.v3", Reply = "aic.relay.snapshot.v3";
        private static bool enabled;
        internal static string Feedback { get; private set; } = "";

        internal static void Install()
        {
            enabled = true;
#if SERVER
            LuaCsSetup.Instance.Networking.Receive(Request, (IReadMessage msg, Client sender) =>
            {
                if (!enabled || sender == null || !sender.InGame || RelayCampaign.Map == null) return;
                if (msg.LengthBytes > 4096 || msg.ReadString() != RelayCampaign.Map.Seed) return;
                Order order = (Order)msg.ReadByte();
                if (order == Order.Refresh) { SendSnapshot(sender, ""); return; }
                if (order != Order.Build && order != Order.Upgrade) return;
                if (!CampaignMode.AllowedToManageCampaign(sender, ClientPermissions.ManageCampaign))
                {
                    SendSnapshot(sender, "你没有管理战役的权限。");
                    return;
                }
                if (!CampaignMode.AllowedToManageWallets(sender))
                {
                    SendSnapshot(sender, "你没有管理战役资金的权限。");
                    return;
                }
                int home = msg.ReadInt32(), other = msg.ReadInt32();
                string result = order == Order.Build
                    ? RelayCampaign.Build(home, other, msg.ReadString(), msg.ReadString(), msg.ReadString())
                    : RelayCampaign.Refit(home, other, (RelayUpgrade)msg.ReadByte(), (RelayUpgrade)msg.ReadByte());
                SendSnapshot(sender, result);
            });
#else
            LuaCsSetup.Instance.Networking.Receive(Reply, (IReadMessage msg) =>
            {
                if (!enabled || RelayCampaign.Map == null || msg.ReadString() != RelayCampaign.Map.Seed) return;
                string feedback = msg.ReadString();
                foreach (var xml in XElement.Parse(msg.ReadString()).Elements("aicCurrentRelay"))
                    RelayCampaign.ApplyReplica(RelayRecord.Read(xml));
                if (!string.IsNullOrEmpty(feedback)) Feedback = feedback;
            });
#endif
        }

        internal static void Disable() { enabled = false; Feedback = ""; }

        internal static void Changed()
        {
#if SERVER
            if (GameMain.Server == null) return;
            foreach (var client in GameMain.Server.ConnectedClients.Where(c => c.InGame)) SendSnapshot(client, "");
#endif
        }

#if SERVER
        private static void SendSnapshot(Client client, string feedback)
        {
            var msg = LuaCsSetup.Instance.Networking.Start(Reply);
            msg.WriteString(RelayCampaign.Map.Seed);
            msg.WriteString(feedback);
            msg.WriteString(new XElement("relays", RelayCampaign.Records.Select(r => r.Serialize(false)))
                .ToString(SaveOptions.DisableFormatting));
            LuaCsSetup.Instance.Networking.Send(msg, client.Connection);
        }
#else
        internal static void Refresh()
        {
            if (GameMain.Client == null || RelayCampaign.Map == null) return;
            var msg = LuaCsSetup.Instance.Networking.Start(Request);
            msg.WriteString(RelayCampaign.Map.Seed);
            msg.WriteByte((byte)Order.Refresh);
            LuaCsSetup.Instance.Networking.Send(msg);
        }

        internal static void Build(int home, int other, string template, string first, string second)
        {
            if (GameMain.Client == null)
            {
                Feedback = RelayCampaign.Build(home, other, template, first, second);
                return;
            }
            var msg = LuaCsSetup.Instance.Networking.Start(Request);
            msg.WriteString(RelayCampaign.Map.Seed);
            msg.WriteByte((byte)Order.Build);
            msg.WriteInt32(home);
            msg.WriteInt32(other);
            msg.WriteString(template);
            msg.WriteString(first);
            msg.WriteString(second);
            LuaCsSetup.Instance.Networking.Send(msg);
            Feedback = "正在派遣施工队…";
        }

        internal static void Upgrade(int home, int other, RelayUpgrade choice)
        {
            var destination = RelayCampaign.At(other);
            var station = destination == null ? null : RelayCampaign.Find(RelayCampaign.At(home)?.GetConnection(destination));
            if (station == null) return;
            if (GameMain.Client == null)
            {
                Feedback = RelayCampaign.Refit(home, other, station.Upgrade, choice);
                return;
            }
            var msg = LuaCsSetup.Instance.Networking.Start(Request);
            msg.WriteString(RelayCampaign.Map.Seed);
            msg.WriteByte((byte)Order.Upgrade);
            msg.WriteInt32(home);
            msg.WriteInt32(other);
            msg.WriteByte((byte)station.Upgrade);
            msg.WriteByte((byte)choice);
            LuaCsSetup.Instance.Networking.Send(msg);
            Feedback = "正在提交中继站升级…";
        }
#endif
    }
}

