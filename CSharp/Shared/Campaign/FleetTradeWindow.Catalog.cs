#if CLIENT
using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    internal sealed partial class FleetTradeWindow
    {
        private sealed class StockRow
        {
            internal ItemPrefab Prefab;
            internal FleetTradeOffer[] Offers;
            internal int Available, Selected, NextPrice;
            internal GUIComponent Product, Crate;
            internal GUINumberInput Input;
        }

        private readonly Dictionary<ItemPrefab, StockRow> rows = new();
        private readonly Dictionary<FleetTradeSource, Dictionary<Identifier, int>> selections = new();
        private bool updatingQuantity;

        private void ClearSelection(FleetTradeSource page) => selections.Remove(page);

        private void BindCatalog(IReadOnlyList<FleetTradeOffer> offers)
        {
            // The XML overload creates a local store descriptor without generating NPC merchandise.
            store.ActiveStore ??= new Location.StoreInfo(GameMain.GameSession.Campaign.Map.CurrentLocation,
                new XElement("store", new XAttribute("identifier", "aicfleetstore")));
            store.ActiveStore.Balance = fleetWallet;
            var stock = store.activeTab switch
            {
                Store.StoreTab.Buy => store.ActiveStore.Stock,
                Store.StoreTab.Sell => store.itemsToSell,
                _ => store.itemsToSellFromSub
            };
            stock.Clear();
            rows.Clear();
            ProductList.Content.ClearChildren();
            CrateList.Content.ClearChildren();
            store.UpdateOwnedItems();

            if (!selections.TryGetValue(source, out var selected))
                selections.Add(source, selected = new Dictionary<Identifier, int>());
            foreach (var group in offers.Where(o => o.Quantity > 0).GroupBy(o => o.Item))
            {
                if (!ItemPrefab.Prefabs.TryGet(group.Key, out var item)) continue;
                var lot = new StockRow { Prefab = item, Offers = group.OrderBy(o => o.EntityId).ToArray(),
                    Available = group.Sum(o => o.Quantity) };
                lot.Selected = Math.Min(lot.Available, selected.GetValueOrDefault(group.Key));
                rows.Add(item, lot);
                var model = new PurchasedItem(item, lot.Available, 0);
                // The native store uses the full stock to size its input; the shelf shows the remainder.
                stock.Add(new PurchasedItem(item, lot.Available, 0));
                lot.Product = store.CreateItemFrame(model, ProductList, store.activeTab);
                if (item.DefaultPrice?.Price is int regular && regular > 0 && lot.Offers[0].PortBasePrice != regular)
                {
                    int portPrice = lot.Offers[0].PortBasePrice;
                    var marketInfo = TextManager.GetWithVariables("aic.fleet.shop.portquote",
                        ("[price]", Money(portPrice)), ("[percent]", (100d * portPrice / regular).ToString("0.#")));
                    lot.Product.ToolTip = RichString.Rich(lot.Product.ToolTip.NestedStr + "\n\n" + marketInfo);
                }
                var add = (GUIButton)lot.Product.FindChild("addbutton", recursive: true);
                add.OnClicked = (_, _) => SetQuantity(lot, lot.Selected + 1);
                UpdateRow(lot);
            }
            selected.Clear();
            foreach (var lot in rows.Values.Where(r => r.Selected > 0))
                selected.Add(lot.Prefab.Identifier, lot.Selected);

            store.UpdateCategoryButtons();
            // Vanilla's category and search callbacks run FilterStoreItems on these same PurchasedItem rows.
            if (store.selectedItemCategory.HasValue && !rows.Keys.Any(p => p.Category.HasFlag(store.selectedItemCategory.Value)))
                store.selectedItemCategory = null;
            store.FilterStoreItems();
            store.sortingDropDown.OnSelected = (_, value) =>
            {
                if (value is not Store.SortingMethod order) return false;
                SortCatalog(order);
                return true;
            };
            store.sortingDropDown.SelectItem(store.tabSortingMethods[store.activeTab]);
            SortCatalog(store.tabSortingMethods[store.activeTab]);
            store.clearAllButton.OnClicked = (_, _) =>
            {
                if (waiting) return false;
                foreach (var row in rows.Values.Where(r => r.Selected != 0))
                {
                    row.Selected = 0;
                    UpdateRow(row);
                }
                selected.Clear();
                store.FilterStoreItems();
                SortCatalog(store.tabSortingMethods[store.activeTab]);
                UpdateCatalogTotals();
                return true;
            };
            store.confirmButton.Text = TextManager.Get(Buying ? "campaignstore.purchase" : "campaignstoretab.sell");
            store.confirmButton.ClickSound = Buying ? GUISoundType.ConfirmTransaction : GUISoundType.Select;
            store.confirmButton.OnClicked = (_, _) =>
            {
                if (waiting || !store.confirmButton.Enabled) return false;
                ConfirmCheckout(OrderLines());
                return true;
            };
            ProductList.UpdateScrollBarSize();
            CrateList.UpdateScrollBarSize();
        }

        private List<FleetTradeLine> Quote(StockRow lot, int quantity)
        {
            var result = new List<FleetTradeLine>();
            int used = 0;
            foreach (var offer in lot.Offers)
            {
                int take = Math.Min(offer.Quantity, quantity - used);
                if (take <= 0) break;
                int total = FleetTradeSettlement.Quote(offer, source, take, used);
                result.Add(new FleetTradeLine(offer.Item, offer.EntityId, take, total));
                used += take;
            }
            return result;
        }

        private List<FleetTradeLine> OrderLines() => rows.Values.Where(r => r.Selected > 0)
            .SelectMany(r => Quote(r, r.Selected)).ToList();

        private bool SetQuantity(StockRow lot, int value)
        {
            if (updatingQuantity || waiting || !rows.TryGetValue(lot.Prefab, out var live) || live != lot) return false;
            value = Math.Clamp(value, 0, Math.Min(lot.Available, FleetTradeSettlement.MaxUnits));
            int previous = lot.Selected;
            if (previous == value) return true;
            lot.Selected = value;
            if (value > previous && (rows.Values.Sum(r => r.Selected) > FleetTradeSettlement.MaxUnits ||
                OrderLines().Count > FleetTradeSettlement.MaxLines))
            {
                lot.Selected = previous;
                UpdateRow(lot);
                ShowNotice(T("limit"));
                return false;
            }
            if (value == 0) selections[source].Remove(lot.Prefab.Identifier);
            else selections[source][lot.Prefab.Identifier] = value;
            UpdateRow(lot);
            store.FilterStoreItems();
            if (store.tabSortingMethods[store.activeTab] is Store.SortingMethod.PriceAsc or Store.SortingMethod.PriceDesc)
                SortCatalog(store.tabSortingMethods[store.activeTab]);
            UpdateCatalogTotals();
            return true;
        }

        private void UpdateRow(StockRow lot)
        {
            var item = (PurchasedItem)lot.Product.UserData;
            item.Quantity = lot.Available - lot.Selected;
            Store.SetQuantityLabelText(store.activeTab, lot.Product);
            if (source == FleetTradeSource.Outpost)
                ((GUITextBlock)lot.Product.FindChild("quantitylabel", recursive: true)).Text =
                    TextManager.GetWithVariable("aic.fleet.shop.outpoststock", "[amount]", item.Quantity.ToString());
            if (source == FleetTradeSource.Wholesale)
                ((GUITextBlock)lot.Product.FindChild("quantitylabel", recursive: true)).Text =
                    TextManager.GetWithVariables("aic.fleet.shop.cratestock", ("[amount]", item.Quantity.ToString()),
                        ("[size]", lot.Offers[0].UnitsPerOrder.ToString()));
            long total = Quote(lot, lot.Selected).Sum(l => (long)l.Total);
            bool hasNext = lot.Selected < Math.Min(lot.Available, FleetTradeSettlement.MaxUnits);
            lot.NextPrice = hasNext ? (int)(Quote(lot, lot.Selected + 1).Sum(l => (long)l.Total) - total) : 0;
            SetPrice(lot.Product, hasNext ? Money(lot.NextPrice) : string.Empty);
            ((GUIButton)lot.Product.FindChild("addbutton", recursive: true)).Enabled = hasNext;
            if (lot.Selected == 0)
            {
                if (lot.Crate != null) CrateList.Content.RemoveChild(lot.Crate);
                lot.Crate = null;
                lot.Input = null;
                return;
            }
            if (lot.Crate == null)
            {
                lot.Crate = store.CreateItemFrame(new PurchasedItem(lot.Prefab, lot.Selected, 0), CrateList, store.activeTab);
                lot.Crate.ToolTip = lot.Product.ToolTip;
                lot.Input = (GUINumberInput)lot.Crate.FindChild(c => c is GUINumberInput, recursive: true);
                // Replace the native cart mutation before assigning any values which can fire the callback.
                lot.Input.OnValueChanged = field =>
                {
                    if (!store.suppressBuySell) SetQuantity(lot, field.IntValue);
                };
                ((GUIButton)lot.Crate.FindChild("removebutton", recursive: true)).OnClicked = (_, _) => SetQuantity(lot, 0);
            }
            updatingQuantity = true;
            try
            {
                ((PurchasedItem)lot.Crate.UserData).Quantity = lot.Selected;
                lot.Input.MaxValueInt = Math.Min(lot.Available, FleetTradeSettlement.MaxUnits);
                if (lot.Input.IntValue != lot.Selected) lot.Input.IntValue = lot.Selected;
            }
            finally { updatingQuantity = false; }
            SetPrice(lot.Crate, Money(total));
        }

        private static void SetPrice(GUIComponent row, string value)
        {
            var price = (GUITextBlock)row.FindChild("price", recursive: true);
            price.TextGetter = null;
            price.Text = value;
        }

        private void SortCatalog(Store.SortingMethod order)
        {
            store.tabSortingMethods[store.activeTab] = order;
            if (order is Store.SortingMethod.PriceAsc or Store.SortingMethod.PriceDesc)
            {
                // Prices come from the captain's quote. Vanilla's price sorter consults the port's economy.
                ProductList.Content.RectTransform.SortChildren((a, b) =>
                {
                    var x = rows[((PurchasedItem)a.GUIComponent.UserData).ItemPrefab];
                    var y = rows[((PurchasedItem)b.GUIComponent.UserData).ItemPrefab];
                    if ((x.NextPrice == 0) != (y.NextPrice == 0)) return x.NextPrice == 0 ? 1 : -1;
                    int price = x.NextPrice.CompareTo(y.NextPrice);
                    if (price == 0) return x.Prefab.Name.CompareTo(y.Prefab.Name);
                    return order == Store.SortingMethod.PriceDesc ? -price : price;
                });
            }
            else store.SortItems(ProductList, order);
            ProductList.RecalculateChildren();
        }

        private void UpdateCatalogTotals()
        {
            var lines = OrderLines();
            long total = lines.Sum(l => (long)l.Total);
            bool affordable = total <= (Buying ? (stationFunds ? outpostWallet : wallet) : fleetWallet);
            store.shoppingCrateTotal.Text = Money(total);
            store.shoppingCrateTotal.TextColor = affordable ? Color.White : GUIStyle.Red;
            bool valid = total > 0 && total <= int.MaxValue && lines.Count <= FleetTradeSettlement.MaxLines &&
                lines.All(l => l.Total > 0) && lines.Sum(l => l.Quantity) <= FleetTradeSettlement.MaxUnits;
            store.confirmButton.Enabled = !waiting && valid && affordable;
            store.confirmButton.Visible = true;
            store.clearAllButton.Enabled = !waiting && lines.Count > 0;
            CrateList.RecalculateChildren();
            CrateList.UpdateScrollBarSize();
        }
    }
}
#endif
