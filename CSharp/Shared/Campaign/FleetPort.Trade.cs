using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Networking;

namespace AIC.Components
{
    internal static partial class FleetPort
    {
        private const string TradeRequest = "aic.fleet.trade.request.4";
        private const string TradeReply = "aic.fleet.trade.reply.4";
        private const string Presence = "aic.fleet.trade.presence.1";
        private const string Transfer = "aic.fleet.trade.transfer.1";
        private const int RowsPerPacket = 24;
        private static readonly Dictionary<AIObjectiveManager, Character> customers = new();

        private static void AttendCustomer(ushort captainId, Character customer)
        {
            if (Entity.FindEntityByID(captainId) is not Character captain ||
                captain.AIController is not HumanAIController ai) return;
            customers[ai.ObjectiveManager] = customer;
            StandFacing(ai, customer);
        }

        private static bool WaitForCustomer(AIObjectiveManager __instance)
        {
            if (!customers.TryGetValue(__instance, out var buyer)) return true;
            if (buyer.Removed || buyer.IsIncapacitated ||
                __instance.character.AIController is not HumanAIController ai) return true;
            // Vanilla WaitTimer only applies to the player's own team. Preserve the visiting NPC's
            // current objective and resume its normal execution as soon as the conversation closes.
            StandFacing(ai, buyer);
            return false;
        }

        private static void StandFacing(HumanAIController ai, Character customer)
        {
            ai.SteeringManager.Reset();
            ai.Character.AnimController.TargetMovement = Microsoft.Xna.Framework.Vector2.Zero;
            ai.FaceTarget(customer);
        }

#if SERVER
        private sealed record Session(FleetRecord Ship, Character Actor, ushort Captain, FleetTradeSource Source, int Token, int RequestId)
        {
            internal double LastSeen = Timing.TotalTime;
        }
        private static readonly Dictionary<Client, Session> sessions = new();
        private static int nextToken;

        private static void ClearTradeNetwork() => sessions.Clear();

        private static void UpdateTradeConversations()
        {
            customers.Clear();
            if (sessions.Count == 0) return;
            foreach (var entry in sessions.ToArray())
            {
                var s = entry.Value;
                if (Timing.TotalTime - s.LastSeen > 10 || !entry.Key.InGame || entry.Key.Character != s.Actor ||
                    !CanTrade(s.Ship, s.Captain, s.Actor)) sessions.Remove(entry.Key);
            }
            foreach (var group in sessions.Values.GroupBy(s => s.Captain))
            {
                var captain = (Character)Entity.FindEntityByID(group.Key);
                var closest = group.OrderBy(s => Microsoft.Xna.Framework.Vector2.DistanceSquared(
                    captain.WorldPosition, s.Actor.WorldPosition)).ThenBy(s => s.Actor.ID).First();
                AttendCustomer(group.Key, closest.Actor);
            }
        }

        private static void InstallTradeNetwork()
        {
            LuaCsSetup.Instance.Networking.Receive(Presence, (IReadMessage msg, Client sender) =>
            {
                if (!enabled || sender == null || !sessions.TryGetValue(sender, out var session) ||
                    msg.ReadString() != RelayCampaign.Map?.Seed || session.Captain != msg.ReadUInt16() ||
                    session.RequestId != msg.ReadInt32()) return;
                if (msg.ReadBoolean()) session.LastSeen = Timing.TotalTime;
                else
                {
                    sessions.Remove(sender);
                    UpdateTradeConversations();
                }
            });
            LuaCsSetup.Instance.Networking.Receive(TradeRequest, (IReadMessage msg, Client sender) =>
            {
                if (!enabled || sender?.InGame != true || sender.Character is not Character actor ||
                    msg.LengthBytes > 32_768 || RelayCampaign.Map is not Map map || msg.ReadString() != map.Seed) return;
                var ship = FleetCampaign.Find(msg.ReadString());
                ushort captain = msg.ReadUInt16();
                int requestId = msg.ReadInt32();
                var source = (FleetTradeSource)msg.ReadByte();
                if (!Enum.IsDefined(typeof(FleetTradeSource), source) || !CanTrade(ship, captain, actor)) return;
                int token = msg.ReadInt32();
                string result = "";
                if (token != 0)
                {
                    if (!sessions.TryGetValue(sender, out var session) || session.Token != token ||
                        session.Ship != ship || session.Actor != actor || session.Captain != captain || session.Source != source) return;
                    sessions.Remove(sender);
                    var delivery = (FleetDelivery)msg.ReadByte();
                    bool stationFunds = msg.ReadBoolean();
                    int count = msg.ReadByte();
                    if (count < 1 || count > FleetTradeSettlement.MaxLines) return;
                    var order = new List<FleetTradeLine>(count);
                    for (int i = 0; i < count; i++)
                        order.Add(new FleetTradeLine(msg.ReadString().ToIdentifier(), msg.ReadUInt16(), msg.ReadInt32(), msg.ReadInt32()));
                    result = FleetTradeSettlement.Execute(ship, actor, sender, source, delivery, stationFunds, order);
                    if (result == "done" && source == FleetTradeSource.Fleet && delivery != FleetDelivery.Submarine)
                    {
                        var transferred = order.Where(line => line.EntityId != 0).ToArray();
                        // Vanilla includes ownership flags in spawn data. Already-spawned items
                        // move through inventory events, which do not carry the updated flags.
                        if (transferred.Length > 0)
                            foreach (var client in GameMain.Server.ConnectedClients.Where(c => c.InGame))
                            {
                                var update = LuaCsSetup.Instance.Networking.Start(Transfer);
                                update.WriteString(map.Seed);
                                update.WriteString(Level.Loaded.LevelData.Seed);
                                update.WriteByte((byte)transferred.Length);
                                foreach (var line in transferred)
                                {
                                    update.WriteUInt16(line.EntityId);
                                    update.WriteIdentifier(line.Item);
                                }
                                LuaCsSetup.Instance.Networking.Send(update, client.Connection);
                            }
                    }
                }
                FleetWrecks.Unpack(ship);
                bool canStation = FleetTradeSettlement.CanUseOutpost(actor, sender);
                if (!canStation && source == FleetTradeSource.Outpost) source = FleetTradeSource.Character;
                var offers = FleetTradeSettlement.GetOffers(ship, actor, sender, source);
                int funds = GameMain.GameSession.Campaign.GetWallet(sender).Balance;
                int stationBalance = canStation ? FleetTradeSettlement.StationFunds(actor, sender) : 0;
                if (++nextToken == 0) ++nextToken;
                sessions[sender] = new Session(ship, actor, captain, source, nextToken, requestId);
                AttendCustomer(captain, actor);
                int pages = Math.Max(1, (offers.Count + RowsPerPacket - 1) / RowsPerPacket);
                for (int page = 0; page < pages; page++)
                {
                    var answer = LuaCsSetup.Instance.Networking.Start(TradeReply);
                    answer.WriteString(map.Seed);
                    answer.WriteString(ship.Id);
                    answer.WriteUInt16(captain);
                    answer.WriteInt32(requestId);
                    answer.WriteInt32(nextToken);
                    answer.WriteByte((byte)source);
                    answer.WriteBoolean(canStation);
                    answer.WriteInt32(funds);
                    answer.WriteInt32(stationBalance);
                    answer.WriteInt32(ship.Wallet);
                    answer.WriteString(result);
                    answer.WriteInt32(page);
                    answer.WriteInt32(pages);
                    int end = Math.Min((page + 1) * RowsPerPacket, offers.Count);
                    answer.WriteByte((byte)(end - page * RowsPerPacket));
                    for (int i = page * RowsPerPacket; i < end; i++)
                    {
                        var offer = offers[i];
                        answer.WriteString(offer.Item.Value);
                        answer.WriteUInt16(offer.EntityId);
                        answer.WriteInt32(offer.Quantity);
                        answer.WriteInt32(offer.Stock);
                        answer.WriteInt32(offer.PortBasePrice);
                        answer.WriteInt32(offer.UnitsPerOrder);
                    }
                    LuaCsSetup.Instance.Networking.Send(answer, sender.Connection);
                }
            });
        }
#else
        private static string openId;
        private static ushort openCaptain;
        private static int requestId, quoteToken;
        private static FleetTradeSource currentSource;
        private static List<FleetTradeOffer>[] pages;
        private static double queryRetry;
        private static double nextPresence;
        private static void ClearTradeNetwork() => pages = null;

        private static void InstallTradeNetwork()
        {
            LuaCsSetup.Instance.Networking.Receive(Transfer, (IReadMessage msg) =>
            {
                if (!enabled || RelayCampaign.Map is not Map map || msg.ReadString() != map.Seed ||
                    msg.ReadString() != Level.Loaded?.LevelData.Seed) return;
                int count = msg.ReadByte();
                if (count > FleetTradeSettlement.MaxLines) return;
                for (int i = 0; i < count; i++)
                {
                    var entity = Entity.FindEntityByID(msg.ReadUInt16());
                    var identifier = msg.ReadIdentifier();
                    if (entity is Item item && item.Prefab.Identifier == identifier)
                        FleetTradeDelivery.ClearOwnership(item);
                }
            });
            LuaCsSetup.Instance.Networking.Receive(TradeReply, (IReadMessage msg) =>
            {
                if (!enabled || msg.ReadString() != RelayCampaign.Map?.Seed) return;
                string id = msg.ReadString();
                if (id != openId || msg.ReadUInt16() != openCaptain || msg.ReadInt32() != requestId ||
                    FleetCampaign.Find(id) is not FleetRecord ship || !CanTrade(ship, openCaptain, Character.Controlled)) return;
                int token = msg.ReadInt32();
                var source = (FleetTradeSource)msg.ReadByte();
                bool canStation = msg.ReadBoolean();
                int funds = msg.ReadInt32(), stationBalance = msg.ReadInt32(), fleetBalance = msg.ReadInt32();
                string feedback = msg.ReadString();
                int page = msg.ReadInt32(), total = msg.ReadInt32(), count = msg.ReadByte();
                if (total < 1 || total > 8192 || page < 0 || page >= total || count > RowsPerPacket) return;
                pages ??= new List<FleetTradeOffer>[total];
                if (pages.Length != total || pages[page] != null) return;
                var rows = new List<FleetTradeOffer>(count);
                for (int i = 0; i < count; i++)
                    rows.Add(new FleetTradeOffer(msg.ReadString().ToIdentifier(), msg.ReadUInt16(), msg.ReadInt32(), msg.ReadInt32(), msg.ReadInt32(), msg.ReadInt32()));
                pages[page] = rows;
                if (pages.Any(part => part == null)) return;
                quoteToken = token;
                queryRetry = 0;
                ship.Wallet = fleetBalance;
                currentSource = source;
                Present(ship, pages.SelectMany(part => part).ToList(), canStation, funds, stationBalance, feedback);
                pages = null;
            });
        }

        private static void CloseShop()
        {
            customers.Clear();
            if (openId != null && GameMain.Client != null) SendPresence(false);
            openId = null;
            openCaptain = 0;
            quoteToken = 0;
            queryRetry = 0;
            pages = null;
            FleetTradeWindow.Close();
        }

        private static void SendPresence(bool stillOpen)
        {
            if (RelayCampaign.Map is not Map map) return;
            var msg = LuaCsSetup.Instance.Networking.Start(Presence);
            msg.WriteString(map.Seed);
            msg.WriteUInt16(openCaptain);
            msg.WriteInt32(requestId);
            msg.WriteBoolean(stillOpen);
            LuaCsSetup.Instance.Networking.Send(msg);
        }

        private static void UpdateShop()
        {
            if (openId == null) return;
            var ship = FleetCampaign.Find(openId);
            if (!CanTrade(ship, openCaptain, Character.Controlled)) CloseShop();
            else if (GameMain.Client == null) AttendCustomer(openCaptain, Character.Controlled);
            else if (queryRetry > 0 && Timing.TotalTime >= queryRetry) RequestPage(ship, currentSource);
            else if (Timing.TotalTime >= nextPresence)
            {
                nextPresence = Timing.TotalTime + 3;
                SendPresence(true);
            }
        }

        private static void OpenShop(FleetRecord ship)
        {
            CloseShop();
            openId = ship.Id;
            openCaptain = ship.CaptainEntity;
            if (GameMain.Client == null) AttendCustomer(openCaptain, Character.Controlled);
            nextPresence = Timing.TotalTime + 3;
            RequestPage(ship, FleetTradeSource.Fleet);
        }

        private static void RequestPage(FleetRecord ship, FleetTradeSource source)
        {
            var actor = Character.Controlled;
            if (!CanTrade(ship, openCaptain, actor)) { CloseShop(); return; }
            currentSource = source;
            if (GameMain.Client == null)
            {
                FleetWrecks.Unpack(ship);
                RefreshLocal(ship, "");
                return;
            }
            SendRequest(ship, null, FleetDelivery.Submarine, false);
            queryRetry = Timing.TotalTime + 6;
        }

        private static void RefreshLocal(FleetRecord ship, string feedback)
        {
            var actor = Character.Controlled;
            bool canStation = FleetTradeSettlement.CanUseOutpost(actor, null);
            if (!canStation && currentSource == FleetTradeSource.Outpost) currentSource = FleetTradeSource.Character;
            Present(ship, FleetTradeSettlement.GetOffers(ship, actor, null, currentSource), canStation,
                GameMain.GameSession.Campaign.GetWallet(null).Balance,
                canStation ? FleetTradeSettlement.StationFunds(actor, null) : 0, feedback);
        }

        private static void Show(FleetRecord ship, string feedback) => RefreshLocal(ship, feedback);

        private static void Present(FleetRecord ship, IReadOnlyList<FleetTradeOffer> offers,
            bool canStation, int funds, int stationBalance, string feedback)
        {
            FleetTradeWindow.Show(ship, currentSource, offers, canStation, funds, stationBalance, feedback,
                source => RequestPage(FleetCampaign.Find(openId), source), (delivery, stationFunds, order) =>
                {
                    var live = FleetCampaign.Find(openId);
                    if (!CanTrade(live, openCaptain, Character.Controlled)) { CloseShop(); return; }
                    if (order == null || order.Count < 1 || order.Count > FleetTradeSettlement.MaxLines) return;
                    if (GameMain.Client != null)
                    {
                        if (quoteToken != 0) SendRequest(live, order, delivery, stationFunds);
                        return;
                    }
                    var result = FleetTradeSettlement.Execute(live, Character.Controlled, null, currentSource, delivery, stationFunds, order);
                    RefreshLocal(live, result);
                }, CloseShop);
        }

        private static void SendRequest(FleetRecord ship, IReadOnlyList<FleetTradeLine> order, FleetDelivery delivery, bool stationFunds)
        {
            var msg = LuaCsSetup.Instance.Networking.Start(TradeRequest);
            msg.WriteString(RelayCampaign.Map.Seed);
            msg.WriteString(ship.Id);
            msg.WriteUInt16(openCaptain);
            msg.WriteInt32(++requestId);
            msg.WriteByte((byte)currentSource);
            msg.WriteInt32(order == null ? 0 : quoteToken);
            if (order != null)
            {
                msg.WriteByte((byte)delivery);
                msg.WriteBoolean(stationFunds);
                msg.WriteByte((byte)order.Count);
                foreach (var line in order)
                {
                    msg.WriteString(line.Item.Value);
                    msg.WriteUInt16(line.EntityId);
                    msg.WriteInt32(line.Quantity);
                    msg.WriteInt32(line.Total);
                }
            }
            pages = null;
            quoteToken = 0;
            queryRetry = 0;
            LuaCsSetup.Instance.Networking.Send(msg);
        }
#endif
    }
}
