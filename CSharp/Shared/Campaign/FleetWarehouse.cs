using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Networking;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    internal static partial class FleetWarehouse
    {
        internal enum Source : byte { Character, Submarine, Outpost }
        private enum Operation : byte { Transfer, Preview, Organize, Deposit }

        private sealed record Session(Character Actor, Character Manager, Level Level)
        {
            internal int Token;
            internal string ReviewedPlan;
            internal bool Accessible => Level == Barotrauma.Level.Loaded && Barotrauma.Level.IsLoadedOutpost &&
                Level.StartLocation == RelayCampaign.Map?.CurrentLocation && Level.StartOutpost != null &&
                !Actor.Removed && !Actor.IsIncapacitated && Actor.CanInteract && !Manager.Removed && !Manager.IsIncapacitated &&
                Actor.CurrentHull?.Submarine == Level.StartOutpost && Manager.CurrentHull?.Submarine == Level.StartOutpost &&
                Vector2.DistanceSquared(Actor.WorldPosition, Manager.WorldPosition) <= 300f * 300f;
        }

        private static int nextToken;
        private static bool enabled;
#if SERVER
        private static readonly Dictionary<Client, Session> sessions = new();
#else
        private static Session singlePlayer;
#endif

        internal static void Install(Harmony harmony)
        {
            enabled = true;
            InstallNetwork();
            harmony.Patch(AccessTools.Method(typeof(GameSession), nameof(GameSession.EndRound)),
                prefix: new HarmonyMethod(typeof(FleetWarehouse), nameof(EndRound)));
        }

        // Only the manager's authoritative conversation action can open a session.
        internal static void Request(Character actor, Character manager)
        {
            if (!enabled || GameMain.NetworkMember?.IsClient == true || actor == null || manager == null ||
                Level.Loaded == null) return;
            var session = new Session(actor, manager, Level.Loaded);
            if (!session.Accessible) return;
            Client player = null;
#if SERVER
            player = GameMain.Server?.ConnectedClients.FirstOrDefault(c => c.InGame && c.Character == actor);
            if (player == null) return;
            foreach (var departed in sessions.Keys.Where(c => !GameMain.Server.ConnectedClients.Contains(c)).ToArray())
                sessions.Remove(departed);
            sessions[player] = session;
#else
            if (actor != Character.Controlled) return;
            singlePlayer = session;
#endif
            Reply(session, player, "", opening: true);
        }

        private static void Transfer(Session session, Client player, Identifier id, int amount, ushort boxId,
            Operation operation = Operation.Transfer, Source source = Source.Character)
        {
            bool access = session.Accessible && FleetTradeSettlement.CanUseOutpost(session.Actor, player);
            string result = "";
            string reviewedPlan = session.ReviewedPlan;
            session.ReviewedPlan = null;
            if (!session.Accessible || (!access && (operation != Operation.Transfer || boxId != 0 || !id.IsEmpty || amount != 0)))
                result = "aic.warehouse.denied";
            else if (operation == Operation.Preview)
            {
                var deltas = FleetCrates.PreviewLegacyProvisions(session.Level.StartLocation, out var token);
                if (deltas.Count > 0 && !string.IsNullOrEmpty(token))
                {
                    session.ReviewedPlan = token;
                    Reply(session, player, "", opening: false, plan: deltas);
                    return;
                }
                result = "aic.warehouse.planchanged";
            }
            else if (operation == Operation.Organize)
                result = !string.IsNullOrEmpty(reviewedPlan) && FleetCrates.ApplyLegacyProvisions(session.Level.StartLocation, reviewedPlan)
                    ? "aic.warehouse.organized" : "aic.warehouse.planchanged";
            else if (operation == Operation.Deposit || boxId != 0)
                result = Deposit(session, boxId, operation == Operation.Deposit ? amount : 1, source, player);
            else if (!id.IsEmpty || amount != 0)
                result = Withdraw(session, id, amount);
            Reply(session, player, result, opening: false);
        }

        private static string Withdraw(Session session, Identifier id, int amount)
        {
            if (Entity.Spawner == null || amount is < 1 or > FleetCrates.MaxManifestSize ||
                !ItemPrefab.Prefabs.TryGet(id, out var goods) || FleetCrates.Prefab is not ItemPrefab crate ||
                goods == crate || amount > FleetCrates.ManifestCapacity(goods))
                return "aic.warehouse.changed";
            var actor = session.Actor;
            var inv = actor.Inventory;
            if (inv == null || inv.GetItemInLimbSlot(InvSlotType.LeftHand) != null ||
                inv.GetItemInLimbSlot(InvSlotType.RightHand) != null) return "aic.warehouse.hands";
            var requested = new Dictionary<Identifier, int> { [id] = amount };
            var states = FleetCrates.SavedPieces(session.Level.StartLocation, id).Take(amount).ToList();
            string failure = "aic.warehouse.changed";
            bool issued = FleetCrates.TakeWarehousePieces(session.Level.StartLocation, requested, states, () =>
            {
                var box = new Item(crate, actor.Position, actor.Submarine);
                FleetTradeDelivery.ClearOwnership(box);
                FleetCrates.MarkWithdrawn(box);
                // This is a delivery. Passing the recipient as the picker calls ItemTaken.
                if (!inv.TryPutItem(box, null, box.AllowedSlots, createNetworkEvent: false))
                {
                    box.Remove();
                    failure = "aic.warehouse.hands";
                    return false;
                }
#if SERVER
                // The spawn packet includes the final parent inventory. Publish it before its manifest event.
                Entity.Spawner.CreateNetworkEvent(new EntitySpawner.SpawnEntity(box));
                box.FlushPendingLoadedPropertyEvents(createNetworkEvent: true);
#endif
                var manifest = box.GetComponent<AICFreightManifest>();
                manifest.StoredPieces.AddRange(states);
                manifest.Set(goods, amount);
                return true;
            });
            return issued ? "aic.warehouse.withdrawn" : failure;
        }

        private static void Reply(Session session, Client player, string result, bool opening, Dictionary<Identifier,int> plan = null)
        {
            var stock = plan ?? (session.Accessible ? FleetCrates.WarehouseStock(session.Level.StartLocation) : new Dictionary<Identifier, int>());
            bool canManage = session.Accessible && FleetTradeSettlement.CanUseOutpost(session.Actor, player);
            bool canOrganize = canManage && (plan != null || FleetCrates.PreviewLegacyProvisions(session.Level.StartLocation, out _).Count > 0);
            if (++nextToken == 0) ++nextToken;
            session.Token = nextToken;
#if SERVER
            SendSnapshot(session, player, stock, canManage, result, opening, canOrganize, plan != null);
#else
            if (plan != null) FleetWarehouseUI.ShowPlan(session.Manager.ID, plan);
            else
            {
                FleetWarehouseUI.Show(session.Manager.ID, stock, canManage, result, canOrganize);
                FleetWarehouseOverview.Refresh(session.Level.StartLocation);
            }
#endif
        }

        private static void EndRound()
        {
            ResetOverview();
#if SERVER
            sessions.Clear();
#else
            FleetWarehouseUI.Close();
            Close();
            latestToken = 0;
#endif
        }

        internal static void Dispose()
        {
            enabled = false;
            EndRound();
        }
    }
}
