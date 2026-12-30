using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using FarseerPhysics;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    internal static class FleetTradeDelivery
    {
        private static readonly Identifier Store = "aic_fleet_freight".ToIdentifier();
        internal readonly record struct Purchase(PurchasedItem Order, Item Original);

        // Vanilla cargo rows already save their prefab, quantity, destination and buyer. Only an
        // actual item sold by the captain needs its original condition, quality and component data.
        private sealed class PackedItem : PurchasedItem
        {
            internal readonly XElement State;
            internal PackedItem(ItemPrefab prefab, int buyer, XElement state) : base(prefab, 1, buyer) => State = state;
        }

        // Keep the contents in the paid shipment until the crate itself exists, including across saves.
        private sealed class OrderedCrate : PurchasedItem
        {
            internal readonly ItemPrefab Goods;
            internal readonly int Pieces;
            internal OrderedCrate(ItemPrefab box, ItemPrefab goods, int pieces, int buyer) : base(box, 1, buyer)
            {
                Goods = goods;
                Pieces = pieces;
            }
        }

        internal static void Install(Harmony harmony)
        {
            void Patch(string method, string after, string before = null) =>
                harmony.Patch(AccessTools.Method(typeof(CargoManager), method),
                    prefix: before == null ? null : new HarmonyMethod(typeof(FleetTradeDelivery), before),
                    postfix: new HarmonyMethod(typeof(FleetTradeDelivery), after));
            Patch(nameof(CargoManager.SavePurchasedItems), nameof(SavePackedItems));
            Patch(nameof(CargoManager.LoadPurchasedItems), nameof(LoadPackedItems));
            Patch(nameof(CargoManager.CreatePurchasedItems), nameof(CompleteShipments), nameof(CollectShipments));
#if SERVER
            // The vanilla client echoes the store order list when buying. Fleet purchases are
            // already paid and have no corresponding vanilla merchant, so keep this bucket local
            // to the authoritative campaign. Delivery itself uses the standard entity events.
            harmony.Patch(AccessTools.Method(typeof(MultiPlayerCampaign), "WriteItems",
                new[] { typeof(IWriteMessage), typeof(Dictionary<Identifier, List<PurchasedItem>>) }),
                prefix: new HarmonyMethod(typeof(FleetTradeDelivery), nameof(ExcludeFleetStore)));
#endif
        }

#if SERVER
        private static void ExcludeFleetStore(ref Dictionary<Identifier, List<PurchasedItem>> __1)
        {
            if (!__1.ContainsKey(Store)) return;
            __1 = new Dictionary<Identifier, List<PurchasedItem>>(__1);
            __1.Remove(Store);
        }
#endif

        internal static bool CanDeliver(FleetDelivery delivery, Character actor, Client player, Hull destination) =>
            delivery switch
            {
#if SERVER
                FleetDelivery.Immediate => actor.Inventory != null && player != null && CampaignMode.AllowImmediateItemDelivery(player),
#else
                FleetDelivery.Immediate => actor.Inventory != null && CampaignMode.AllowImmediateItemDelivery(),
#endif
                FleetDelivery.Submarine => Submarine.MainSub != null,
                FleetDelivery.Outpost => destination != null && destination.Submarine == Level.Loaded.StartOutpost,
                _ => false
            };

        private static bool StorageRoom(Hull hull) =>
            hull.OutpostModuleTags.Contains("storagemodule".ToIdentifier()) ||
            string.Equals(hull.RoomName, "roomname.storage", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(hull.RoomName, "roomname.cargo", StringComparison.OrdinalIgnoreCase);

        private static bool StorageCabinet(Item item) => item.HasTag("outpoststoragecab".ToIdentifier()) || item.HasTag("storagecab".ToIdentifier());

        private static bool FixedStorage(Item item, Submarine station) =>
            item.Submarine == station && item.CurrentHull?.Submarine == station && item.ParentInventory == null &&
            !item.IsHidden && !item.NonInteractable && !item.NonPlayerTeamInteractable && !item.Removed &&
            !item.HasTag(Tags.DisallowCargo) && !Entity.Spawner.IsInRemoveQueue(item) &&
            item.GetComponent<ItemContainer>() is ItemContainer container && container.IsAccessible();

        internal static bool WarehouseCommodity(FleetTradeLine line) =>
            line.EntityId == 0 && ItemPrefab.Prefabs.TryGet(line.Item, out var goods) && FleetCrates.PackSize(goods) > 1;

        internal static Hull OutpostWarehouse(Submarine station)
        {
            if (station == null) return null;
            // The four vanilla storage modules all expose StorageModule, roomname.storage and
            // outpoststoragecab. Docking modules may instead provide only a dedicated Cargo point.
            var fixtures = Item.ItemList.Where(i => (StorageCabinet(i) || i.HasTag(Tags.CargoContainer)) && FixedStorage(i, station)).ToList();
            return fixtures.FirstOrDefault(StorageCabinet)?.CurrentHull ??
                fixtures.FirstOrDefault(i => StorageRoom(i.CurrentHull))?.CurrentHull ??
                station.GetHulls(false).FirstOrDefault(StorageRoom) ??
                fixtures.FirstOrDefault()?.CurrentHull ??
                WayPoint.WayPointList.FirstOrDefault(p => p.Submarine == station && p.SpawnType == SpawnType.Cargo &&
                    p.CurrentHull?.Submarine == station)?.CurrentHull;
        }

        internal static List<Purchase> Prepare(IReadOnlyList<FleetTradeLine> lines, Character buyer, FleetDelivery delivery,
            FleetTradeSource source = FleetTradeSource.Fleet)
        {
            var purchases = new List<Purchase>(lines.Count);
            int buyerId = buyer.Info?.GetIdentifier() ?? 0;
            foreach (var line in lines)
            {
                if (delivery == FleetDelivery.Outpost && WarehouseCommodity(line)) continue;
                var prefab = ItemPrefab.Prefabs[line.Item];
                if (source == FleetTradeSource.Wholesale)
                {
                    var box = FleetCrates.PrefabFor(prefab);
                    int size = FleetCrates.PackSize(prefab);
                    if (size < 1 || (size > 1 && box == null)) return null;
                    if (size > 1)
                    {
                        for (int i = 0; i < line.Quantity; i++)
                            purchases.Add(new Purchase(new OrderedCrate(box, prefab, size, buyerId), null));
                        continue;
                    }
                }
                var original = line.EntityId == 0 ? null : Entity.FindEntityByID(line.EntityId) as Item;
                if (line.EntityId != 0 && (original == null || original.Removed || original.Prefab != prefab)) return null;
                PurchasedItem order;
                if (original != null && delivery == FleetDelivery.Submarine)
                {
                    // Third-party item components can override Save. Serialize before debiting
                    // either fund or modifying cargo, so a failed snapshot rejects the entire cart.
                    try { order = new PackedItem(prefab, buyerId, original.Save(new XElement("package"))); }
                    catch (Exception ex)
                    {
                        DebugConsole.AddWarning($"AIC could not pack {prefab.Identifier} for fleet delivery: {ex.Message}");
                        return null;
                    }
                }
                else order = new PurchasedItem(prefab, line.Quantity, buyerId) { DeliverImmediately = delivery != FleetDelivery.Submarine };
                purchases.Add(new Purchase(order, original));
            }
            return purchases;
        }

        internal static void Fulfill(CargoManager cargo, List<Purchase> purchases, Character actor, FleetDelivery delivery, Hull destination)
        {
            if (delivery == FleetDelivery.Submarine)
            {
                var pending = cargo.GetPurchasedItems(Store, create: true);
                foreach (var p in purchases)
                {
                    pending.Add(p.Order);
                    if (p.Original != null) Entity.Spawner.AddItemToRemoveQueue(p.Original);
                }
                cargo.OnPurchasedItemsChanged.Invoke(cargo);
                return;
            }
            if (delivery == FleetDelivery.Immediate)
            {
                CargoManager.DeliverItemsToCharacter(purchases.Where(p => p.Original == null && p.Order is not OrderedCrate)
                    .Select(p => p.Order), actor, cargo);
                foreach (var p in purchases.Where(p => p.Original != null || p.Order is OrderedCrate))
                {
                    var item = p.Original ?? new Item(p.Order.ItemPrefab, actor.Position, actor.Submarine);
                    if (p.Original != null) MoveExisting(item, actor.CurrentHull, actor.Submarine, actor.Position);
                    var slots = item.AllowedSlots.Where(s => !CharacterInventory.HealthInterfaceSlots.HasFlag(s)).ToList();
                    if (!actor.Inventory.TryPutItem(item, null, slots))
                        foreach (var bag in actor.Inventory.AllItemsMod)
                            if (bag.OwnInventory?.Container is ItemContainer container && container.DrawInventory &&
                                container.IsAccessible() && bag.OwnInventory.TryPutItem(item, null, item.AllowedSlots)) break;
                    CargoManager.ItemSpawned(item);
                    if (p.Original == null) FinishSpawn(item, p.Order);
                }
                return;
            }
            var containers = CargoContainers(destination);
            bool storageRoom = StorageRoom(destination);
            var cabinets = Item.ItemList.Where(i => i.CurrentHull == destination &&
                    (StorageCabinet(i) || (storageRoom && i.HasTag(Tags.FallbackLocker) && !i.HasTag("securecontainer".ToIdentifier()))) &&
                    FixedStorage(i, destination.Submarine))
                .OrderByDescending(StorageCabinet).Select(i => i.GetComponent<ItemContainer>()).ToList();
            foreach (var p in purchases)
            {
                for (int i = 0; i < p.Order.Quantity; i++)
                {
                    var pos = CargoManager.GetCargoPos(destination, p.Order.ItemPrefab);
                    var item = p.Original ?? new Item(p.Order.ItemPrefab, pos, destination.Submarine);
                    if (p.Original != null) MoveExisting(item, destination, destination.Submarine, pos);
                    Stow(item, p.Order, destination, ref containers, cargo, newlySpawned: p.Original == null, cabinets: cabinets);
                }
            }
        }

        private static void MoveExisting(Item item, Hull hull, Submarine sub, Vector2 position)
        {
            item.Drop(item.GetRootInventoryOwner() as Character);
            ClearOwnership(item);
            if (item.body != null) item.body.Submarine = sub;
            item.SetTransform(ConvertUnits.ToSimUnits(position), 0f, findNewHull: false, forceSubmarine: sub);
            item.CurrentHull = hull;
            item.SetContainedItemPositions();
            item.PositionUpdateInterval = 0f;
        }

        internal static void ClearOwnership(Item item)
        {
            item.AllowStealing = true;
            item.OriginalLocationSeed = null;
            item.SpawnedInNonPlayerOutpostOrSubmarine = false;
            item.StolenDuringRound = false;
        }

        private static List<ItemContainer> CargoContainers(Hull hull) =>
            CargoManager.FindReusableCargoContainers(new[] { hull.Submarine }, new[] { hull })
                .Where(c => c.Item.GetRootInventoryOwner() is not Character && !Entity.Spawner.IsInRemoveQueue(c.Item)).ToList();

        private static void Stow(Item item, PurchasedItem order, Hull hull, ref List<ItemContainer> containers, CargoManager cargo,
            bool newlySpawned, List<ItemContainer> cabinets = null)
        {
            ItemContainer box = null;
            if (cabinets?.Any(c => c.Inventory.TryPutItem(item, null)) != true)
            {
                box = CargoManager.GetOrCreateCargoContainerFor(item.Prefab, hull, ref containers, out _);
                box?.Inventory.TryPutItem(item, null);
            }
            CargoManager.ItemSpawned(order, item, cargo);
            if (newlySpawned) FinishSpawn(item, order);
            (box?.Item ?? item).AssignCampaignInteractionType(CampaignMode.InteractionType.Cargo);
        }

        private static void FinishSpawn(Item item, PurchasedItem order)
        {
#if SERVER
            // Publish the entity before Configure queues its component event for connected clients.
            Entity.Spawner.CreateNetworkEvent(new EntitySpawner.SpawnEntity(item));
            item.FlushPendingLoadedPropertyEvents(createNetworkEvent: true);
#endif
            if (order is OrderedCrate box) FleetCrates.Configure(item, box.Goods, box.Pieces);
        }

        private static void SavePackedItems(CargoManager __instance, XElement parentElement)
        {
            if (__instance.GetPurchasedItems(Store) is not { Count: > 0 } orders || !orders.Any(p => p is PackedItem or OrderedCrate)) return;
            var rows = parentElement.Elements("cargo").Last().Elements("item")
                .Where(e => e.GetAttributeIdentifier("storeid", Identifier.Empty) == Store);
            foreach (var (row, order) in rows.Zip(orders))
                if (order is PackedItem packed) row.Add(new XElement("aicPacked", new XElement(packed.State)));
                else if (order is OrderedCrate box) row.Add(new XElement("aicCrate", new XAttribute("goods", box.Goods.Identifier.Value),
                    new XAttribute("pieces", box.Pieces)));
        }

        private static void LoadPackedItems(CargoManager __instance, XElement element)
        {
            if (element == null || __instance.GetPurchasedItems(Store) is not { Count: > 0 } orders) return;
            var rows = element.Elements("item").Where(e => e.GetAttributeIdentifier("storeid", Identifier.Empty) == Store &&
                ItemPrefab.Prefabs.TryGet(e.GetAttributeIdentifier("id", Identifier.Empty), out _));
            int index = 0;
            foreach (var row in rows)
            {
                if (index >= orders.Count) break;
                var order = orders[index];
                if (row.Element("aicPacked")?.Element("Item") is XElement state && order.Quantity == 1 &&
                    state.GetAttributeIdentifier("identifier", Identifier.Empty) == order.ItemPrefabIdentifier)
                    orders[index] = new PackedItem(order.ItemPrefab, order.BuyerCharacterInfoIdentifier, new XElement(state));
                else if (row.Element("aicCrate") is XElement box && order.Quantity == 1 &&
                    ItemPrefab.Prefabs.TryGet(box.GetAttributeIdentifier("goods", Identifier.Empty), out var goods) &&
                    order.ItemPrefab == FleetCrates.PrefabFor(goods) &&
                    (int?)box.Attribute("pieces") is int pieces && pieces is > 0 and <= FleetCrates.MaxManifestSize)
                {
                    // A content update can lower the stack limit of a shipment already paid for.
                    // Repack that exact number of pieces at the current capacity.
                    int capacity = FleetCrates.PackSize(goods);
                    orders[index] = new OrderedCrate(order.ItemPrefab, goods, Math.Min(pieces, capacity), order.BuyerCharacterInfoIdentifier);
                    for (int left = pieces - capacity; left > 0; left -= capacity)
                        orders.Insert(++index, new OrderedCrate(order.ItemPrefab, goods, Math.Min(left, capacity), order.BuyerCharacterInfoIdentifier));
                }
                index++;
            }
        }

        private static bool CollectShipments(CargoManager __instance, out PurchasedItem[] __state)
        {
            __state = null;
            if (GameMain.NetworkMember?.IsClient == true || __instance.GetPurchasedItems(Store) is not { Count: > 0 } orders) return true;
            // A transition without the main submarine has nowhere to deliver this manifest.
            // Leave the original campaign orders (including other stores) intact for the next start.
            if (Submarine.MainSub == null) return false;
            __state = orders.ToArray();
            // Native delivery handles ordinary fleet goods alongside the rest of the purchase
            // manifest. It constructs pristine prefabs, so deliver the captain's instances separately.
            orders.RemoveAll(p => p is PackedItem or OrderedCrate);
            return true;
        }

        private static void CompleteShipments(CargoManager __instance, PurchasedItem[] __state)
        {
            if (__state == null) return;
            if (FleetTradeSettlement.DeliveryHull(Submarine.MainSub) is Hull hull)
            {
                var containers = CargoContainers(hull);
                foreach (var order in __state.OfType<OrderedCrate>().Where(p => !p.Delivered))
                {
                    var pos = CargoManager.GetCargoPos(hull, order.ItemPrefab);
                    var item = new Item(order.ItemPrefab, pos, hull.Submarine);
                    Stow(item, order, hull, ref containers, __instance, newlySpawned: true);
                    order.Delivered = true;
                }
                foreach (var packed in __state.OfType<PackedItem>().Where(p => !p.Delivered))
                {
                    var pos = CargoManager.GetCargoPos(hull, packed.ItemPrefab);
                    var xml = new XElement(packed.State);
                    var rect = xml.GetAttributeRect("rect", Rectangle.Empty);
                    rect.X = (int)pos.X - rect.Width / 2;
                    rect.Y = (int)pos.Y + rect.Height / 2;
                    xml.SetAttributeValue("rect", FormattableString.Invariant($"{rect.X},{rect.Y},{rect.Width},{rect.Height}"));
                    var item = Item.Load(new ContentXElement(packed.ItemPrefab.ContentPackage, xml),
                        hull.Submarine, IdRemap.DiscardId, deferPropertyEvents: true);
                    if (item == null) continue;
                    ClearOwnership(item);
                    Stow(item, packed, hull, ref containers, __instance, newlySpawned: true);
                    packed.Delivered = true;
                }
            }
            RetainUndelivered(__instance, __state);
        }

        private static void RetainUndelivered(CargoManager cargo, PurchasedItem[] manifest)
        {
            // Vanilla normally clears its manifest, but another round-start hook can skip that
            // step. Identity matters here: independent orders may have the same prefab and buyer.
            cargo.PurchasedItems.TryGetValue(Store, out var pending);
            var present = pending == null ? new HashSet<PurchasedItem>(ReferenceEqualityComparer.Instance) :
                new HashSet<PurchasedItem>(pending, ReferenceEqualityComparer.Instance);
            bool changed = false;
            foreach (var order in manifest)
            {
                if (order.Delivered)
                {
                    if (present.Remove(order))
                    {
                        pending.RemoveAll(p => ReferenceEquals(p, order));
                        changed = true;
                    }
                }
                else if (present.Add(order))
                {
                    pending ??= cargo.GetPurchasedItems(Store, create: true);
                    pending.Add(order);
                    changed = true;
                }
            }
            if (changed) cargo.OnPurchasedItemsChanged.Invoke(cargo);
        }
    }
}
