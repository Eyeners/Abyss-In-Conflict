using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    internal static partial class FleetCrates
    {
        private sealed class StoredGoods
        {
            internal object SaveOwner;
            internal object[] SecurityResources;
            internal readonly Dictionary<Identifier,List<XElement>> Items = new();

            internal void Add(XElement state)
            {
                var id = state.GetAttributeIdentifier("identifier", Identifier.Empty);
                if (!Items.TryGetValue(id, out var list)) Items.Add(id, list = new());
                list.Add(state);
            }
        }

        private static readonly ConditionalWeakTable<object, StoredGoods> stockByManager = new(), stockByResource = new();
        private static readonly ConditionalWeakTable<object, XElement> loadedItemsByResource = new();
        private static readonly ConditionalWeakTable<ItemPrefab, XElement> factoryStates = new();

        // Capture an already-created prefab instance, before Item.Load applies its saved state.
        // This preserves mod component data and avoids spawning a comparison item at deposit time.
        private static void RememberFactoryItem(Item __instance)
        {
            if (GameMain.NetworkMember?.IsClient == true || factoryStates.TryGetValue(__instance.Prefab, out _)) return;
            var prefab = __instance.Prefab;
            if ((prefab.Category & (MapEntityCategory.Material | MapEntityCategory.Medical | MapEntityCategory.Misc)) == 0 ||
                (prefab.Category & (MapEntityCategory.Weapon | MapEntityCategory.Equipment | MapEntityCategory.Machine)) != 0 ||
                __instance.OwnInventory != null) return;
            // Third-party components may have custom save hooks or random state even on the first spawn.
            if (__instance.Components.Any(c => c.GetType().Assembly != typeof(Item).Assembly)) return;
            try { factoryStates.Add(prefab, ComparableState(__instance.Save(new XElement("factory")))); }
            catch (Exception) { /* Unsupported snapshots stay individually stored. */ }
        }

        private static XElement ComparableState(XElement saved)
        {
            var xml = new XElement(saved);
            // Position, facing, ownership and the private crate marker change in ordinary transport.
            foreach (var attr in new[] { "ID","rect","rotation","flippedx","flippedy","allowstealing",
                "spawnedinnonplayeroutpostorsubmarine","originallocationseed","allowsellingifspawnedincurrentoutpost" })
                xml.GetAttribute(attr)?.Remove();
            if (xml.GetAttribute("tags") is XAttribute tags)
                tags.Value = string.Join(",", tags.Value.Split(',').Where(t => t != External.Value).OrderBy(t => t, StringComparer.Ordinal));
            foreach (var component in xml.Elements("Holdable")) component.GetAttribute("attached")?.Remove();
            return xml;
        }

        internal static bool IsStandardCommodity(Item item, XElement snapshot) =>
            item.Quality == 0 && item.IsFullCondition && item.OverrideName == null &&
            PackSize(item.Prefab) > 1 && factoryStates.TryGetValue(item.Prefab, out var reference) &&
            XElement.DeepEquals(reference, ComparableState(snapshot));

        private static StoredGoods BindStoredPieces(object manager, List<object> resources, XElement saved)
        {
            if (stockByManager.TryGetValue(manager, out var ready)) return ready;
            var store = new StoredGoods();
            store.SecurityResources = resources.Where(IsStoredSecurityResource).ToArray();
            store.SaveOwner = resources.FirstOrDefault(r => ((Prefab)ResourcePrefab.GetValue(r)).Identifier == "workstation_goods")
                ?? resources.FirstOrDefault();
            if (store.SaveOwner == null) return null;
            foreach (var resource in resources) stockByResource.AddOrUpdate(resource, store);
            var entries = saved == null
                ? resources.SelectMany(r => loadedItemsByResource.TryGetValue(r, out var block)
                    ? block.Elements() : Enumerable.Empty<XElement>())
                : saved.Elements().Elements("AICStoredItems").Elements();
            foreach (var state in entries)
                if (!state.GetAttributeIdentifier("identifier", Identifier.Empty).IsEmpty) store.Add(new XElement(state));
            foreach (var r in resources) loadedItemsByResource.Remove(r);
            stockByManager.Add(manager, store);
            return store;
        }

        private static void WriteStoredPieces(object resource, XElement saved)
        {
            if (stockByResource.TryGetValue(resource, out var store) && ReferenceEquals(resource, store.SaveOwner) && store.Items.Count > 0)
                saved.Add(new XElement("AICStoredItems", store.Items.Values.SelectMany(list => list).Select(state => new XElement(state))));
        }

        private static StoredGoods StoreFor(Location port)
        {
            var station = port == null ? null : FindStation.Invoke(null, new object[] { port });
            var manager = station == null ? null : ResourceManager.GetValue(station);
            if (manager == null) return null;
            if (stockByManager.TryGetValue(manager, out var store)) return store;
            // Plugin activation can also occur after the DLC has constructed the campaign.
            var resources = ((IEnumerable)AllResources.GetValue(manager)).Cast<object>().Where(Items.IsInstanceOfType).ToList();
            return BindStoredPieces(manager, resources, null);
        }

        internal static IReadOnlyList<XElement> SavedPieces(Location port, Identifier id) =>
            StoreFor(port)?.Items.TryGetValue(id, out var list) == true ? list : Array.Empty<XElement>();

        private static bool IsStoredSecurityResource(object resource)
        {
            var id = ((Prefab)ResourcePrefab.GetValue(resource)).Identifier;
            return id == "security_weapons" || id == "security_weaponammo";
        }

        private static bool CreditsStoredItem(object resource, Identifier id) =>
            Packed(id) && (Ledger(resource).ContainsKey(id) ||
                (bool)Belongs.Invoke(resource, new object[] { ItemPrefab.Prefabs[id] }));

        internal static Dictionary<Identifier,int> UncreditedStoredStock(Location port)
        {
            var store = StoreFor(port);
            return store == null ? new() : store.Items.Where(pair =>
                !store.SecurityResources.Any(resource => CreditsStoredItem(resource, pair.Key)))
                .ToDictionary(pair => pair.Key, pair => pair.Value.Count);
        }

        internal static float SavedConditionPercentage(XElement state) => state?.GetAttributeFloat("conditionpercentage", 100f) ?? 100f;

        internal static Dictionary<Identifier,int> WarehouseStock(Location port)
        {
            var stock = FungibleWarehouseStock(port);
            if (StoreFor(port) is { } store)
                foreach (var (id, list) in store.Items)
                    stock[id] = stock.GetValueOrDefault(id) + list.Count;
            return stock;
        }

        internal static bool ReturnCommissionMaterials(Location port, Identifier id, int fungible,
            IReadOnlyCollection<XElement> savedStates)
        {
            if (GameMain.NetworkMember?.IsClient == true || id.IsEmpty || fungible < 0 || savedStates == null ||
                StoreFor(port) is not { } store || savedStates.Any(state =>
                    state.GetAttributeIdentifier("identifier", Identifier.Empty) != id)) return false;

            var copies = savedStates.Select(state => new XElement(state)).ToArray();
            void StoreSavedStates()
            {
                foreach (var state in copies) store.Add(state);
            }

            if (fungible == 0)
            {
                StoreSavedStates();
                if (copies.Length > 0) RefreshStoredResources(port);
                return true;
            }

            bool stored = ChangeWarehouseStock(port, new Dictionary<Identifier, int> { [id] = fungible }, () =>
            {
                StoreSavedStates();
                return true;
            });
            if (stored && copies.Length > 0) RefreshStoredResources(port);
            return stored;
        }

        internal static bool TakeWarehousePieces(Location port, IReadOnlyDictionary<Identifier,int> requested,
            IReadOnlyCollection<XElement> saved, Func<bool> beforeCommit)
        {
            if (GameMain.NetworkMember?.IsClient == true || requested == null || saved == null ||
                saved.Distinct().Count() != saved.Count || StoreFor(port) is not { } store) return false;
            var ordinary = requested.ToDictionary(p => p.Key, p => p.Value);
            if (ordinary.Values.Any(value => value < 1)) return false;
            foreach (var state in saved)
            {
                var id = state.GetAttributeIdentifier("identifier", Identifier.Empty);
                if (!store.Items.TryGetValue(id, out var list) || !list.Contains(state) || ordinary.GetValueOrDefault(id) <= 0) return false;
                ordinary[id]--;
            }
            bool Consume()
            {
                if (beforeCommit != null && !beforeCommit()) return false;
                foreach (var state in saved)
                {
                    var id = state.GetAttributeIdentifier("identifier", Identifier.Empty);
                    var list = store.Items[id];
                    list.Remove(state);
                    if (list.Count == 0) store.Items.Remove(id);
                }
                return true;
            }
            var delta = ordinary.Where(p => p.Value > 0).ToDictionary(p => p.Key, p => -p.Value);
            if (!ChangeWarehouseStock(port, delta, Consume)) return false;
            if (saved.Count > 0) RefreshStoredResources(port);
            return true;
        }

        internal static string StoreWarehousePieces(Location port, ItemPrefab goods, int total,
            IReadOnlyList<XElement> states, Func<bool> release, IReadOnlyList<Item> physicalItems, bool fromShelf)
        {
            if (GameMain.NetworkMember?.IsClient == true || StoreFor(port) is not { } store)
                return "aic.warehouse.storeunavailable";
            if (total < 1 ||
                states.Count > total || states.Any(x => x.GetAttributeIdentifier("identifier", Identifier.Empty) != goods.Identifier))
                return "aic.warehouse.packfailed";
            int generic = total - states.Count;
            if (!catalogReady) ReadCatalog();
            bool storedFuel = fuel.Contains(goods.Identifier);
            if (storedFuel && generic != 0) return "aic.warehouse.packfailed";
            var delta = new Dictionary<Identifier,int>();
            if (generic > 0) delta[goods.Identifier] = generic;
            bool checkedSource = false;
            bool Commit()
            {
                checkedSource = true;
                if (!release()) return false;
                foreach (var state in states) store.Add(state);
                if (storedFuel)
                    foreach (var item in physicalItems)
                        if (item.Prefab == goods) depositedRods.AddOrUpdate(item, item);
                return true;
            }
            var previous = movingShelfGoods;
            try
            {
                // Take a baseline, then release the selected shelf reservation before
                // checking capacity. Moving a credited item fits even at the resource cap.
                if (fromShelf)
                {
                    StationResources(port, out _);
                    movingShelfGoods = physicalItems.ToHashSet();
                }
                if (!ChangeWarehouseStock(port, delta, Commit))
                    return checkedSource ? "aic.warehouse.sourcemoved" : "aic.warehouse.resourcefull";
                if (storedFuel && Level.IsLoadedOutpost && Level.Loaded.StartLocation == port && Level.Loaded.StartOutpost is { } outpost)
                    foreach (var resource in StationResources(port, out _))
                        if (IsReactorFuelResource(resource) && (bool)Belongs.Invoke(resource, new object[] { goods }))
                            SyncLoadedFuel.Invoke(resource, new object[] { outpost });
            }
            finally
            {
                movingShelfGoods = previous;
                RefreshStoredResources(port);
            }
            return "aic.warehouse.deposited";
        }

        private static void RefreshStoredResources(Location port)
        {
            StationResources(port, out var station);
#if SERVER
            if (station != null && GameMain.Server != null)
                AccessTools.Method(StationData, "ServerWriteResources").Invoke(station, new object[] { false });
#endif
        }

        internal static Item RestorePiece(ItemPrefab goods, XElement state, Vector2 localPosition, Submarine sub)
        {
            if (state == null) return new Item(goods, localPosition, sub);
            if (state.GetAttributeIdentifier("identifier", Identifier.Empty) != goods.Identifier) return null;
            var xml = new XElement(state);
            var rect = xml.GetAttributeRect("rect", Rectangle.Empty);
            xml.SetAttributeValue("rect", FormattableString.Invariant($"{(int)localPosition.X - rect.Width / 2},{(int)localPosition.Y + rect.Height / 2},{rect.Width},{rect.Height}"));
            var piece = Item.Load(new ContentXElement(goods.ContentPackage, xml), sub, IdRemap.DiscardId, deferPropertyEvents:true);
            if (piece != null && (string)xml.Attribute("aicstoredname") is string label) piece.OverrideName = label;
            return piece;
        }
    }
}
