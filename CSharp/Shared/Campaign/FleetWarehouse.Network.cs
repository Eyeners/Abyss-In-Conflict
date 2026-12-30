using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Networking;

namespace AIC.Components
{
    internal static partial class FleetWarehouse
    {
        private const string ActionMessage = "aic.warehouse.action.4";
        private const string StockMessage = "aic.warehouse.stock.2";
        private const int RowsPerPacket = 24;

        private static void InstallNetwork()
        {
            InstallOverviewNetwork();
#if SERVER
            LuaCsSetup.Instance.Networking.Receive(ActionMessage, (IReadMessage msg, Client player) =>
            {
                if (!enabled || player?.InGame != true || msg.LengthBytes > 1024 ||
                    !sessions.TryGetValue(player, out var session) || session.Actor != player.Character ||
                    session.Level != Level.Loaded || msg.ReadUInt16() != session.Manager.ID) return;
                int token = msg.ReadInt32();
                if (token == 0 || token != session.Token) return;
                var operation = (Operation)msg.ReadByte();
                if (operation > Operation.Deposit) return;
                Identifier id = msg.ReadString().ToIdentifier();
                int amount = msg.ReadInt32();
                ushort box = msg.ReadUInt16();
                var source = (Source)msg.ReadByte();
                if (source > Source.Outpost || amount is < 0 or > FleetCrates.MaxManifestSize) return;
                session.Token = 0;
                Transfer(session, player, id, amount, box, operation, source);
            });
#else
            LuaCsSetup.Instance.Networking.Receive(StockMessage, (IReadMessage msg) => ReadSnapshot(msg));
#endif
        }

#if SERVER
        private static void SendSnapshot(Session session, Client player, Dictionary<Identifier, int> stock,
            bool canManage, string result, bool opening, bool canOrganize, bool preview)
        {
            SendRows(player, StockMessage, stock, msg =>
            {
                msg.WriteString(session.Level.LevelData.Seed);
                msg.WriteUInt16(session.Actor.ID);
                msg.WriteUInt16(session.Manager.ID);
                msg.WriteInt32(session.Token);
                msg.WriteBoolean(opening);
                msg.WriteBoolean(canManage);
                msg.WriteBoolean(canOrganize);
                msg.WriteBoolean(preview);
                msg.WriteString(result);
            });
        }

        private static void SendRows(Client player, string channel, IReadOnlyDictionary<Identifier, int> stock,
            Action<IWriteMessage> header, IReadOnlyDictionary<Identifier,int> uncredited = null)
        {
            var rows = stock.ToArray();
            int pages = Math.Max(1, (rows.Length + RowsPerPacket - 1) / RowsPerPacket);
            for (int page = 0; page < pages; page++)
            {
                int start = page * RowsPerPacket;
                int count = Math.Min(RowsPerPacket, rows.Length - start);
                var msg = LuaCsSetup.Instance.Networking.Start(channel);
                header(msg);
                msg.WriteUInt16((ushort)page);
                msg.WriteUInt16((ushort)pages);
                msg.WriteByte((byte)count);
                for (int i = start; i < start + count; i++)
                {
                    msg.WriteString(rows[i].Key.Value);
                    msg.WriteInt32(rows[i].Value);
                    if (uncredited != null) msg.WriteInt32(uncredited.GetValueOrDefault(rows[i].Key));
                }
                LuaCsSetup.Instance.Networking.Send(msg, player.Connection);
            }
        }
#else
        private static ushort openManager;
        private static int activeToken, latestToken;
        private static Dictionary<Identifier, int>[] incoming;

        private static void ReadSnapshot(IReadMessage msg)
        {
            if (!enabled || Level.Loaded?.LevelData.Seed != msg.ReadString() ||
                Character.Controlled?.ID != msg.ReadUInt16()) return;
            ushort manager = msg.ReadUInt16();
            int token = msg.ReadInt32();
            bool opening = msg.ReadBoolean();
            bool canManage = msg.ReadBoolean();
            bool canOrganize = msg.ReadBoolean();
            bool preview = msg.ReadBoolean();
            string result = msg.ReadString();
            if (token < latestToken || (token == latestToken && incoming == null) ||
                (!opening && manager != openManager)) return;
            if (token != latestToken)
            {
                latestToken = token;
                activeToken = 0;
                incoming = null;
            }
            if (!ReadRows(msg, ref incoming, out var stock)) return;
            openManager = manager;
            activeToken = token;
            if (preview)
            {
                FleetWarehouseUI.ShowPlan(manager, stock);
                return;
            }
            if (canManage) InvalidateOverview(Level.Loaded.StartLocation);
            FleetWarehouseUI.Show(manager, stock, canManage, result, canOrganize);
        }

        private static bool ReadRows(IReadMessage msg, ref Dictionary<Identifier, int>[] chunks,
            out Dictionary<Identifier, int> stock, Dictionary<Identifier,int> uncredited = null)
        {
            stock = null;
            int page = msg.ReadUInt16(), pages = msg.ReadUInt16(), count = msg.ReadByte();
            if (page >= pages || pages > 4096 || count > RowsPerPacket) return false;
            chunks ??= new Dictionary<Identifier, int>[pages];
            if (chunks.Length != pages || chunks[page] != null) return false;
            var rows = new Dictionary<Identifier, int>(count);
            for (int i = 0; i < count; i++)
            {
                var id = msg.ReadString().ToIdentifier();
                rows[id] = msg.ReadInt32();
                if (uncredited != null)
                {
                    int reserved = msg.ReadInt32();
                    if (reserved > 0) uncredited[id] = reserved;
                }
            }
            chunks[page] = rows;
            if (chunks.Any(p => p == null)) return false;
            stock = chunks.SelectMany(p => p).ToDictionary(pair => pair.Key, pair => pair.Value);
            chunks = null;
            return true;
        }

        internal static void RequestPlan(ushort managerId) => SendAction(managerId, Operation.Preview, default, 0, 0);
        internal static void ConfirmPlan(ushort managerId) => SendAction(managerId, Operation.Organize, default, 0, 0);
        internal static void Submit(ushort managerId, Identifier goods, int quantity, ushort depositBoxId) =>
            SendAction(managerId, Operation.Transfer, goods, quantity, depositBoxId);

        internal static void SubmitDeposit(ushort managerId, Source source, ushort itemId, int amount) =>
            SendAction(managerId, Operation.Deposit, default, amount, itemId, source);

        private static void SendAction(ushort managerId, Operation operation, Identifier goods, int quantity, ushort depositBoxId,
            Source source = Source.Character)
        {
            if (!enabled || quantity is < 0 or > FleetCrates.MaxManifestSize) return;
            if (GameMain.Client == null)
            {
                var session = singlePlayer;
                if (session == null || session.Token == 0 || session.Actor != Character.Controlled ||
                    session.Manager.ID != managerId) return;
                session.Token = 0;
                Transfer(session, null, goods, quantity, depositBoxId, operation, source);
                return;
            }
            if (openManager != managerId || activeToken == 0) return;
            var msg = LuaCsSetup.Instance.Networking.Start(ActionMessage);
            msg.WriteUInt16(managerId);
            msg.WriteInt32(activeToken);
            msg.WriteByte((byte)operation);
            msg.WriteString(goods.Value ?? "");
            msg.WriteInt32(quantity);
            msg.WriteUInt16(depositBoxId);
            msg.WriteByte((byte)source);
            activeToken = 0;
            LuaCsSetup.Instance.Networking.Send(msg);
        }

        internal static void Close()
        {
            singlePlayer = null;
            openManager = 0;
            activeToken = 0;
            incoming = null;
        }
#endif
    }
}
