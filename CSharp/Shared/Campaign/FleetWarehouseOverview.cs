#if CLIENT
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    internal static class FleetWarehouseOverview
    {
        private static MethodInfo categoryFor, rowFor, setCount, isDepleted;
        private static FieldInfo stationLocation, updateTimer;
        private static readonly Type ItemResource = AccessTools.TypeByName("HomeAndHarbor.Resources.ItemResource");
        private static readonly Type FacilityResource = AccessTools.TypeByName("HomeAndHarbor.Resources.FacilityResource");
        private static readonly Type ResourceType = AccessTools.TypeByName("HomeAndHarbor.Resource");
        private static readonly Type ResourceManagerType = AccessTools.TypeByName("HomeAndHarbor.ResourceManager");
        private static readonly Type OutpostDataType = AccessTools.TypeByName("HomeAndHarbor.PersistentOutpostData");
        private static readonly Type ResourcePageType = AccessTools.TypeByName("HomeAndHarbor.OutpostResourcesUI");
        private static readonly PropertyInfo resourceManager = AccessTools.Property(OutpostDataType, "ResourceManager");
        private static readonly PropertyInfo resources = AccessTools.Property(ResourceManagerType, "Resources");
        private static readonly FieldInfo resourcePrefab = AccessTools.Field(ResourceType, "Prefab");
        private static readonly FieldInfo outpostData = AccessTools.Field(ResourcePageType, "outpostData");
        private static readonly MethodInfo belongsIn = AccessTools.Method(ItemResource, "BelongsIn", new[] { typeof(ItemPrefab) });
        private static readonly MethodInfo validResourceItem = AccessTools.Method(ItemResource, "IsValidResourceItem");
        private static readonly MethodInfo matchesFacilityItem = AccessTools.Method(FacilityResource, "MatchesItemPrefab", new[] { typeof(ItemPrefab) });
        private static readonly ConditionalWeakTable<Location, WeakReference<object>> pages = new();
        private sealed class FacilityResourceCache
        {
            internal object[] Resources;
            internal object WorkstationGoodsResource;
            internal readonly ConditionalWeakTable<ItemPrefab, FacilityItemMatch> ItemMatches = new();
        }
        private sealed class FacilityItemMatch { internal bool IsFacility; }
        private static readonly ConditionalWeakTable<object, FacilityResourceCache> facilityResourcesByManager = new();

        internal static void Install(Harmony harmony)
        {
            var page = ResourcePageType;
            categoryFor = AccessTools.Method(page, "GetApplicableResourceForItem");
            rowFor = AccessTools.GetDeclaredMethods(page).Single(m =>
                m.Name.StartsWith("<UpdateUI>g__GetListBox|", StringComparison.Ordinal));
            setCount = AccessTools.Method(page, "SetItemsText");
            isDepleted = AccessTools.Method(page, "IsDepletedResourceItem");
            stationLocation = AccessTools.Field(AccessTools.TypeByName("HomeAndHarbor.PersistentOutpostData"), "Location");
            updateTimer = AccessTools.Field(page, "uiUpdateTimer");
            harmony.Patch(categoryFor, postfix: new HarmonyMethod(typeof(FleetWarehouseOverview), nameof(FilterOutpostFixtureItem)));
            harmony.Patch(AccessTools.Method(page, "UpdateUI"),
                prefix: new HarmonyMethod(typeof(FleetWarehouseOverview), nameof(BeforeUpdate)),
                postfix: new HarmonyMethod(typeof(FleetWarehouseOverview), nameof(AfterUpdate)));
        }

        internal static void Refresh(Location port)
        {
            if (port != null && pages.TryGetValue(port, out var reference) && reference.TryGetTarget(out var page))
                updateTimer.SetValue(page, 0f);
        }

        // The native page rebuilds its storage rows on opening and then every ten seconds.
        private static void BeforeUpdate(in float __0, float ___uiUpdateTimer, out bool __state) =>
            __state = ___uiUpdateTimer <= __0;

        private static void AfterUpdate(object __instance, object ___outpostData, Submarine ___outpost,
            GUIListBox ___itemList, bool __state)
        {
            if (!__state || ___outpost == null || ___itemList == null ||
                stationLocation.GetValue(___outpostData) is not Location port) return;
            pages.AddOrUpdate(port, new WeakReference<object>(__instance));
            object manager = resourceManager?.GetValue(___outpostData);
            var itemResources = manager == null || resources?.GetValue(manager) is not IEnumerable allResources || ItemResource == null
                ? Array.Empty<object>()
                : allResources.Cast<object>().Where(resource => ItemResource.IsInstanceOfType(resource) &&
                    !IsCatchAllWorkstationResource(resource)).ToArray();

            var totals = new Dictionary<ItemPrefab, (long Pieces, long Credited)>();
            var crate = FleetCrates.Prefab;
            var stock = FleetWarehouse.OverviewStock(port, out var uncredited);
            foreach (var (id, count) in stock)
                if (count > 0 && ItemPrefab.Prefabs.TryGet(id, out var goods))
                    totals[goods] = (count, Math.Max(0, count - uncredited.GetValueOrDefault(id)));
            // The virtual balance already excludes physical shelf stock. Vanilla's storage grid
            // skips our hidden crate prefab, so put its manifest in the same SKU row exactly once.
            foreach (var box in ___outpost.GetItems(false))
            {
                if (box.Prefab != crate || box.Removed || box.IsHidden || !box.IsPlayerTeamInteractable ||
                    Entity.Spawner?.IsInRemoveQueue(box) == true || box.GetRootInventoryOwner() is not Item root ||
                    root == box || root.Submarine != ___outpost || !FleetCrates.TryRead(box, out var goods, out int count)) continue;
                var previous = totals.GetValueOrDefault(goods);
                bool privateCrate = box.HasTag("aic_privatefreight".ToIdentifier());
                totals[goods] = (previous.Pieces + count, previous.Credited + (privateCrate ? 0 : count));
            }
            var updated = new HashSet<object>();
            AddLooseOutpostItems(__instance, ___outpost, itemResources, updated);
            foreach (var pair in totals.OrderBy(p => p.Key.Name.Value, StringComparer.CurrentCultureIgnoreCase))
            {
                object category = categoryFor.Invoke(__instance, new object[] { pair.Key });
                if (category == null || IsCatchAllWorkstationResource(category)) continue;
                var row = (GUIListBox)rowFor.Invoke(__instance, new[] { category });
                DrawCrate(__instance, row, pair.Key, pair.Value.Pieces, pair.Value.Credited);
                row.ForceLayoutRecalculation();
                updated.Add(category);
            }
            var rows = ___itemList.Content.Children.OfType<GUIListBox>().ToArray();
            foreach (var header in ___itemList.Content.Children.OfType<GUIButton>().Where(b => updated.Contains(b.UserData)))
            {
                int entries = rows.Where(r => r.UserData == header.UserData).Sum(r => r.Content.CountChildren);
                header.Enabled = true;
                setCount.Invoke(null, new object[] { header, entries });
            }
            ___itemList.RecalculateChildren();
        }

        private static void FilterOutpostFixtureItem(object __instance, ItemPrefab __0, ref object __result)
        {
            if (__0 == null) return;

            bool isFixture = IsFacilityItem(__instance, __0) ||
                (__0.Category & (MapEntityCategory.Structure | MapEntityCategory.Machine | MapEntityCategory.Decorative)) != 0 ||
                __0.Tags.Contains("workstation".ToIdentifier());
            if (!isFixture) return;
            if (__result != null && !IsCatchAllWorkstationResource(__result)) return;

            FacilityResourceCache cache = GetFacilityResourceCache(__instance);
            if (cache?.WorkstationGoodsResource is object hiddenCategory)
                __result = hiddenCategory;
        }

        private static bool IsFacilityItem(object page, ItemPrefab item)
        {
            if (matchesFacilityItem == null || FacilityResource == null) return false;
            FacilityResourceCache cache = GetFacilityResourceCache(page);
            if (cache == null) return false;
            return cache.ItemMatches.GetValue(item, prefab => new FacilityItemMatch
            {
                IsFacility = cache.Resources.Any(resource => (bool)matchesFacilityItem.Invoke(resource, new object[] { prefab }))
            }).IsFacility;
        }

        private static FacilityResourceCache GetFacilityResourceCache(object page)
        {
            if (outpostData?.GetValue(page) is not object data ||
                resourceManager?.GetValue(data) is not object manager ||
                resources?.GetValue(manager) is not IEnumerable allResources) return null;

            return facilityResourcesByManager.GetValue(manager, _ =>
            {
                object[] resourceList = allResources.Cast<object>().ToArray();
                return new FacilityResourceCache
                {
                    Resources = FacilityResource == null ? Array.Empty<object>() :
                        resourceList.Where(FacilityResource.IsInstanceOfType).ToArray(),
                    WorkstationGoodsResource = resourceList.FirstOrDefault(IsCatchAllWorkstationResource)
                };
            });
        }

        private static void AddLooseOutpostItems(object page, Submarine outpost, object[] itemResources,
            HashSet<object> updatedCategories)
        {
            var counts = new Dictionary<(ItemPrefab Goods, bool Depleted), int>();
            foreach (var item in outpost.GetItems(false))
            {
                object owner = item.GetRootInventoryOwner();
                if (item.Removed || item.IsHidden || item.NonInteractable || !item.IsPlayerTeamInteractable ||
                    item.Prefab.HideInMenus || owner is Item root && root != item || owner is Character ||
                    item.Prefab == FleetCrates.Prefab || Entity.Spawner?.IsInRemoveQueue(item) == true) continue;
                object category = categoryFor.Invoke(page, new object[] { item.Prefab });
                if (category == null || IsCatchAllWorkstationResource(category)) continue;
                if (belongsIn == null || validResourceItem == null || !itemResources.Any(resource =>
                    (bool)belongsIn.Invoke(resource, new object[] { item.Prefab }) &&
                    (bool)validResourceItem.Invoke(resource, new object[] { item }))) continue;
                bool depleted = (bool)isDepleted.Invoke(page, new object[] { item });
                var key = (item.Prefab, depleted);
                counts[key] = counts.GetValueOrDefault(key) + 1;
            }
            foreach (var ((goods, depleted), count) in counts)
            {
                object category = categoryFor.Invoke(page, new object[] { goods });
                if (category == null || IsCatchAllWorkstationResource(category)) continue;
                var row = (GUIListBox)rowFor.Invoke(page, new[] { category });
                var tooltip = goods.GetTooltip(Character.Controlled);
                if (depleted)
                    tooltip = tooltip.Replace(goods.Name, TextManager.GetWithVariable("displayname.emptyitem", "[itemname]", goods.Name));
                string contributionText = FleetCrateSecurity.Contribution(page, goods, count, depleted);
                if (!string.IsNullOrEmpty(contributionText)) tooltip += (LocalizedString)("\n\n" + contributionText);
                var cell = new GUIFrame(new RectTransform(new Vector2(.1f, 1f), row.Content.RectTransform), style: null)
                    { ToolTip = RichString.Rich(tooltip) };
                DrawIcon(cell, goods, .9f);
                if (depleted && cell.GetChild<GUIImage>() is { } image) image.Color *= .5f;
                new GUITextBlock(new RectTransform(Vector2.One, cell.RectTransform, Anchor.BottomRight),
                    TextManager.GetWithVariable("campaignstore.quantity", "[amount]", count.ToString()),
                    textAlignment: Alignment.BottomRight)
                {
                    Shadow = true, Padding = Vector4.Zero, CanBeFocused = false, AutoScaleHorizontal = true
                };
                updatedCategories.Add(category);
            }
        }

        private static bool IsCatchAllWorkstationResource(object resource) =>
            resourcePrefab?.GetValue(resource) is Prefab prefab && prefab.Identifier == "workstation_goods";

        private static string CrateQuantity(long pieces, int capacity) =>
            (pieces / (decimal)capacity).ToString("0.####", CultureInfo.CurrentCulture);

        private static void DrawCrate(object page, GUIListBox row, ItemPrefab goods, long pieces, long credited)
        {
            var name = TextManager.GetWithVariable("aic.warehouse.cratename", "[item]", goods.Name);
            int capacity = FleetCrates.ManifestCapacity(goods);
            var amount = TextManager.GetWithVariable("campaignstore.quantity", "[amount]", CrateQuantity(pieces, capacity));
            LocalizedString tooltip = LocalizedString.Join(" ", name, amount);
            if (capacity > FleetCrates.BoxSize)
                tooltip += (LocalizedString)("\\n" + TextManager.Get("aic.warehouse.pieces").Value + " " + pieces.ToString("N0"));
            string contribution = credited > 0 ? FleetCrateSecurity.Contribution(page, goods, (int)Math.Min(int.MaxValue, credited)) : null;
            if (!string.IsNullOrEmpty(contribution)) tooltip += (LocalizedString)("\\n\\n" + contribution);
            var cell = new GUIFrame(new RectTransform(new Vector2(.1f, 1f), row.Content.RectTransform), style: null)
                { ToolTip = RichString.Rich(tooltip) };
            DrawIcon(cell, FleetCrates.Prefab, .9f);
            DrawIcon(cell, goods, .34f);
            new GUITextBlock(new RectTransform(Vector2.One, cell.RectTransform, Anchor.BottomRight), amount,
                textAlignment: Alignment.BottomRight)
            {
                Shadow = true, Padding = Vector4.Zero, CanBeFocused = false, AutoScaleHorizontal = true
            };
        }

        private static void DrawIcon(GUIComponent parent, ItemPrefab prefab, float size)
        {
            if ((prefab?.InventoryIcon ?? prefab?.Sprite) is not Sprite sprite) return;
            var color = prefab.InventoryIcon != null ? prefab.InventoryIconColor : prefab.SpriteColor;
            new GUIImage(new RectTransform(new Vector2(size), parent.RectTransform, Anchor.Center,
                scaleBasis: ScaleBasis.BothWidth), sprite, scaleToFit: true)
            {
                Color = color, SelectedColor = color, HoverColor = color, CanBeFocused = false
            };
        }
    }
}
#endif
