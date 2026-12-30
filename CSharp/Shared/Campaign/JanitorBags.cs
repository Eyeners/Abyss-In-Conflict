using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Networking;
using Barotrauma.Items.Components;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    internal static class JanitorBags
    {
        internal static void Install(Harmony harmony) =>
            harmony.Patch(AccessTools.Constructor(typeof(ConversationAction), new[] { typeof(ScriptedEvent), typeof(ContentXElement) }),
                postfix: new HarmonyMethod(typeof(JanitorBags), nameof(BindCollection)));

        private static void BindCollection(ConversationAction __instance, ScriptedEvent __0, ContentXElement __1)
        {
            if (__0?.Prefab.Identifier != "aicjanitorconversation" || __1.GetAttributeString("text", "") != "aic.janitor.greeting") return;
            var options = __1.Elements().Where(e => e.NameAsIdentifier() == "option").ToList();
            int index = options.FindIndex(e => e.GetAttributeString("text", "") == "aic.janitor.collect");
            if (index >= 0 && index < __instance.Options.Count)
                __instance.Options[index].Actions.Add(new CollectAction(__0, options[index], __instance));
        }

        private sealed class CollectAction : EventAction
        {
            private readonly ConversationAction conversation;
            private bool finished;
            internal CollectAction(ScriptedEvent parent, ContentXElement config, ConversationAction conversation) : base(parent, config)
            {
                this.conversation = conversation;
            }
            public override bool IsFinished(ref string goToLabel) => finished;
            public override void Reset(bool shouldEndConversations = true) => finished = false;
            public override void Update(float deltaTime)
            {
                if (finished) return;
                finished = true;
                if (GameMain.NetworkMember?.IsClient == true || Entity.Spawner == null) return;
                var actor = ParentEvent.GetTargets("triggerer_player".ToIdentifier()).OfType<Character>().FirstOrDefault();
                var janitor = conversation.Speaker ?? ParentEvent.GetTargets(conversation.SpeakerTag).OfType<Character>().FirstOrDefault();
                var station = Level.Loaded?.StartOutpost;
                if (actor == null || janitor == null || actor.IsIncapacitated || !actor.CanInteract || janitor.IsIncapacitated ||
                    actor.CurrentHull?.Submarine != station || janitor.CurrentHull?.Submarine != station ||
                    Vector2.DistanceSquared(actor.WorldPosition, janitor.WorldPosition) > 300f * 300f ||
                    !JanitorStation.IsStaffed(station, janitor)) return;
#if SERVER
                var client = GameMain.Server?.ConnectedClients.FirstOrDefault(c => c.InGame && c.Character == actor);
                if (client == null || !CampaignMode.AllowedToManageCampaign(client, ClientPermissions.SellSubItems))
                {
                    janitor.Speak(TextManager.Get("aic.janitor.denied").Value);
                    return;
                }
#endif
                janitor.Speak(Collect(station, actor).Value);
            }
        }

        internal static void CollectBodies(Submarine station)
        {
            if (station == null || Level.Loaded?.StartOutpost != station || Level.Loaded.StartLocation == null ||
                Entity.Spawner == null || GameMain.GameSession?.Campaign == null || GameMain.NetworkMember?.IsClient == true) return;
            Collect(station, null);
        }

        // Shifts only process bodies. The conversation also authorizes collecting floor bags.
        private static LocalizedString Collect(Submarine station, Character actor)
        {
            var bodies = Character.CharacterList.Where(c => c.IsDead && !c.Removed &&
                c.CurrentHull?.Submarine == station && !Entity.Spawner.IsInRemoveQueue(c)).ToArray();
            if (actor == null && bodies.Length == 0) return null;
            var sold = GameMain.GameSession?.Campaign?.CargoManager?.SoldItems.Values
                .SelectMany(list => list).Select(entry => entry.ID).ToHashSet();
            bool CanCollect(Item item) => !item.Removed && !item.IdFreed && !item.IsInRemoveQueue &&
                !item.IsSalvageMissionItem && sold?.Contains(item.ID) != true &&
                (item.Prefab != FleetCrates.Prefab || FleetCrates.TryRead(item, out _, out _));
            var bags = actor == null ? Array.Empty<Item>() : Item.ItemList.Where(item =>
                item.Prefab.Identifier == "duffelbag" && item.ParentInventory == null &&
                item.CurrentHull?.Submarine == station && CanCollect(item) && item.HasAccess(actor)).ToArray();
            if (bags.Length == 0 && bodies.Length == 0) return TextManager.Get("aic.janitor.empty");

            var contents = new List<(Item Item, int Depth)>();
            var seen = new HashSet<Item>();
            void ReadItem(Item item, int depth, bool fromBag, Item excluded = null)
            {
                if (!seen.Add(item) || !CanCollect(item) || (fromBag && !item.HasAccess(actor))) return;
                if (item != excluded) contents.Add((item, depth));
                foreach (var child in item.ContainedItems) ReadItem(child, depth + 1, fromBag);
            }
            foreach (var bag in bags)
                foreach (var item in bag.ContainedItems) ReadItem(item, 0, true);

            var wornCards = new Dictionary<Character, Item>();
            foreach (var body in bodies)
            {
                var inv = body.Inventory;
                if (inv == null) continue;
                var card = inv.GetItemInLimbSlot(InvSlotType.Card);
                if (card != null && (!CanCollect(card) || (card.GetComponent<IdCard>() == null &&
                    card.Prefab.Identifier != "idcard" && !card.HasTag("idcard".ToIdentifier())))) card = null;
                wornCards[body] = card;
                foreach (var item in inv.AllItems) ReadItem(item, 0, false, card);
            }

            int stored = 0;
            // Vanilla saves container slots as entity IDs. Pack the children before saving
            // their empty container. If any child stays behind, its container stays with it.
            foreach (var depth in contents.GroupBy(e => e.Depth).OrderByDescending(group => group.Key))
            {
                var leaves = depth.Select(e => e.Item).Where(item => !item.ContainedItems.Any());
                foreach (var group in leaves.GroupBy(FleetWarehouse.GetDepositKind))
                {
                    foreach (var batch in group.Chunk(Math.Max(1, group.Key.BatchLimit)))
                    {
                        if (FleetWarehouse.PackItems(Level.Loaded.StartLocation, group.Key, batch.ToList(),
                            fromShelf: true, detach: true) == "aic.warehouse.deposited")
                            stored += batch.Length * Math.Max(1, group.Key.PiecesPerCrate);
                    }
                }
            }
            int removed = 0;
            foreach (var bag in bags.Where(bag => !bag.ContainedItems.Any()))
            {
                Entity.Spawner.AddEntityToRemoveQueue(bag);
                removed++;
            }
            int cleared = 0;
            foreach (var body in bodies)
            {
                // Character.Remove queues all remaining inventory for deletion. Only the
                // equipped ID may be left, and only when its own contents were stored.
                var card = wornCards.GetValueOrDefault(body);
                if (!body.IsDead || body.Removed || body.CurrentHull?.Submarine != station ||
                    Entity.Spawner.IsInRemoveQueue(body) || body.Inventory?.AllItems.Any(i =>
                        i != card || i.ContainedItems.Any()) == true) continue;
                Entity.Spawner.AddEntityToRemoveQueue(body);
                cleared++;
            }
            if (actor == null) return null;
            var report = TextManager.GetWithVariables("aic.janitor.result", ("[bags]", removed.ToString()),
                ("[bodies]", cleared.ToString()), ("[items]", stored.ToString()));
            return removed == bags.Length && cleared == bodies.Length
                ? report : report + " " + TextManager.Get("aic.janitor.retained");
        }
    }
}
