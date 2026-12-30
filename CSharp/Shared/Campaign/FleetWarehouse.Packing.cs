using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;

namespace AIC.Components
{
    internal static partial class FleetWarehouse
    {
        internal readonly record struct DepositKind(ItemPrefab Goods, string CustomName, int Quality, float Condition, int PiecesPerCrate)
        {
            internal int BatchLimit => FleetCrates.MaxManifestSize / Math.Max(1, PiecesPerCrate);
        }

        internal static DepositKind GetDepositKind(Item item) =>
            FleetCrates.TryRead(item, out var goods, out int pieces)
                ? new DepositKind(goods, null, 0, 0f, pieces)
                : new DepositKind(item.Prefab, item.OverrideName?.Value, item.Quality, item.Condition, 0);

        internal static IEnumerable<Item> SourceItems(Character actor, Source source)
        {
            if (actor?.Inventory == null || Level.Loaded?.StartOutpost == null || Entity.Spawner == null)
                return Enumerable.Empty<Item>();
            IEnumerable<Item> candidates;
            var station = Level.Loaded.StartOutpost;
            switch (source)
            {
                case Source.Character:
                    candidates = actor.Inventory.AllItems.Concat(actor.Inventory.AllItems
                        .SelectMany(item => item.ContainedItemsRecursive));
                    break;
                case Source.Submarine:
                case Source.Outpost:
                    bool outpost = source == Source.Outpost;
                    var sub = outpost ? station : Submarine.MainSub;
                    if (sub == null || (!outpost && !sub.IsConnectedTo(station))) return Enumerable.Empty<Item>();
                    // Submarine.GetItems checks the individual entity. Stored items can still have a
                    // different submarine reference from the locker that actually contains them.
                    candidates = Item.ItemList.Where(item =>
                    {
                        var owner = item.GetRootInventoryOwner();
                        if (outpost)
                            return item.CurrentHull?.Submarine == station ||
                                owner is Item rootItem && rootItem.CurrentHull?.Submarine == station;
                        if (owner is not Item root) return false;
                        return root.Submarine == sub || (root.Submarine is { } vessel && vessel.Info.IsPlayer &&
                            vessel.TeamID == sub.TeamID && sub.IsConnectedTo(vessel));
                    });
                    break;
                default:
                    return Enumerable.Empty<Item>();
            }
            var sold = GameMain.GameSession?.Campaign?.CargoManager?.SoldItems.Values
                .SelectMany(entities => entities).Select(entity => entity.ID).ToHashSet();
            return candidates.Distinct().Where(item => Eligible(item, actor) && sold?.Contains(item.ID) != true);
        }

        private static bool Eligible(Item item, Character actor)
        {
            if (item == null || item.Removed || item.IsHidden || !item.HasAccess(actor) ||
                item.IsStuckInHandSlot || Entity.Spawner.IsInRemoveQueue(item) || item.ContainedItems.Any() ||
                item.linkedTo.Any() || item.GetComponent<Pickable>() is not { IsAttached:false } ||
                item.GetComponent<IdCard>() != null || item.GetComponent<Wire>()?.Connections.Any(c => c != null) == true)
                return false;
            if (item.ParentInventory == actor.Inventory && actor.HasEquippedItem(item) && !actor.HeldItems.Contains(item) &&
                item.GetComponent<RangedWeapon>() == null) return false;
            if (item.Prefab.Identifier == "constructionmaterials") return false;
            if (item.Prefab == FleetCrates.Prefab && !FleetCrates.TryRead(item, out _, out _)) return false;
            for (var child = item; child.Container is { } owner; child = owner)
            {
                var storage = (child.ParentInventory as ItemInventory)?.Container;
                if (owner.Removed || owner.IsHidden || owner.HasTag(Tags.DontSellItems) || owner.HasTag(Tags.DisallowCargo) ||
                    Entity.Spawner.IsInRemoveQueue(owner) || storage == null || storage.Inventory.Locked ||
                    !storage.DrawInventory || !storage.HasRequiredItems(actor, false)) return false;
                // A weapon, tool or machine's installed parts stay with its owner.
                if (owner.GetComponent<RangedWeapon>() != null || owner.GetComponent<Fabricator>() != null ||
                    owner.GetComponent<Powered>() != null || owner.GetComponent<RepairTool>() != null) return false;
            }
            return true;
        }

        private static string Deposit(Session session, ushort entityId, int amount, Source source, Client player)
        {
            if (amount < 1 || amount > FleetCrates.MaxManifestSize || Entity.FindEntityByID(entityId) is not Item target)
                return "aic.warehouse.sourcemoved";
#if SERVER
            if (source != Source.Character && !CampaignMode.AllowedToManageCampaign(player, ClientPermissions.SellSubItems))
                return "aic.warehouse.denied";
#endif
            var kind = GetDepositKind(target);
            if (amount > kind.BatchLimit) return "aic.warehouse.sourcemoved";
            var items = SelectDepositItems(SourceItems(session.Actor, source), target, kind, amount);
            if (items == null) return "aic.warehouse.sourcemoved";
            return PackItems(session.Level.StartLocation, kind, items, fromShelf: source == Source.Outpost);
        }

        internal static string PackItems(Location port, DepositKind kind, List<Item> items, bool fromShelf, bool detach = false)
        {
            ItemPrefab goods = kind.Goods;
            var states = new List<XElement>();
            int count = items.Count;
            if (kind.PiecesPerCrate > 0)
            {
                count *= kind.PiecesPerCrate;
                foreach (var item in items) states.AddRange(item.GetComponent<AICFreightManifest>().StoredPieces);
            }
            else
            {
                try
                {
                    foreach (var item in items)
                    {
                        var snapshot = item.Save(new XElement("package"));
                        if (item.OverrideName != null) snapshot.SetAttributeValue("aicstoredname", item.OverrideName.Value);
                        if (!FleetCrates.IsStandardCommodity(item, snapshot)) states.Add(snapshot);
                    }
                }
                catch (Exception ex)
                {
                    DebugConsole.AddWarning($"AIC warehouse could not pack {goods.Identifier}: {ex.Message}");
                    return "aic.warehouse.packfailed";
                }
            }
            return FleetCrates.StoreWarehousePieces(port, goods, count, states, () =>
            {
                if (items.Any(i => i.Removed || Entity.Spawner.IsInRemoveQueue(i))) return false;
                foreach (var item in items)
                {
                    if (detach) item.ParentInventory?.RemoveItem(item);
                    item.GetComponent<AICFreightManifest>()?.Set(goods, 0);
                    Entity.Spawner.AddEntityToRemoveQueue(item);
                }
                return true;
            }, items, fromShelf);
        }

        private static List<Item> SelectDepositItems(IEnumerable<Item> available, Item target, DepositKind kind, int amount)
        {
            var matches = available.Where(item => GetDepositKind(item) == kind)
                .OrderByDescending(item => item == target).ThenBy(item => item.ID).Take(amount).ToList();
            return matches.Count == amount && matches[0] == target ? matches : null;
        }
    }
}
