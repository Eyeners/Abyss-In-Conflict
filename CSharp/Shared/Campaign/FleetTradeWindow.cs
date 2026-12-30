#if CLIENT
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;

namespace AIC.Components
{
    internal sealed partial class FleetTradeWindow
    {
        private static FleetTradeWindow current;
        private readonly GUIMessageBox dialog;
        private readonly GUIFrame shopRoot;
        private readonly Action closeSession;
        private FleetRecord ship;
        private Store store;
        private GUIButton outpostTab, wholesaleTab;
        private GUIDropDown walletChoice;
        private GUITextBlock walletValue, notice;
        private Action<FleetTradeSource> getOffers;
        private Action<FleetDelivery, bool, IReadOnlyList<FleetTradeLine>> placeOrder;
        private IReadOnlyList<FleetTradeOffer> latestOffers;
        private FleetTradeSource source, requested;
        private bool canStation, stationFunds, waiting;
        private int wallet, outpostWallet, fleetWallet;
        private Point resolution;
        private float scale;

        private static string T(string key) => TextManager.Get("aic.fleet.shop." + key).Value;
        private static string Money(long amount) => amount is >= int.MinValue and <= int.MaxValue
            ? TextManager.FormatCurrency((int)amount).Value
            : TextManager.Get("aic.relay.marks").Value.Replace("[amount]", amount.ToString("N0"));
        private bool Buying => FleetTradeSettlement.Buying(source);
        private GUIButton confirm => store.confirmButton;
        private GUIListBox ProductList => Buying ? store.storeBuyList :
            source == FleetTradeSource.Character ? store.storeSellList : store.storeSellFromSubList;
        private GUIListBox CrateList => Buying ? store.shoppingCrateBuyList :
            source == FleetTradeSource.Character ? store.shoppingCrateSellList : store.shoppingCrateSellFromSubList;

        private FleetTradeWindow(FleetRecord vessel, Action close)
        {
            ship = vessel;
            closeSession = close;
            dialog = new GUIMessageBox("", "", new[] { TextManager.Get("close") }, relativeSize: Vector2.One);
            dialog.InnerFrame.Visible = false;
            dialog.RectTransform.RelativeSize = Vector2.One;
            shopRoot = new GUIFrame(new RectTransform(Vector2.One, dialog.RectTransform, Anchor.Center), "", Color.Black * .9f);
            BuildNativeStore();
            new GUICustomComponent(new RectTransform(Vector2.Zero, dialog.RectTransform), onUpdate: (_, _) =>
            {
                if (latestOffers == null || (resolution == GUI.Canvas.Rect.Size && scale == GUI.Scale)) return;
                string filter = store.searchBox.Text;
                var sorting = store.tabSortingMethods.ToArray();
                var category = store.selectedItemCategory;
                CancelCheckout();
                BuildNativeStore();
                foreach (var entry in sorting) store.tabSortingMethods[entry.Key] = entry.Value;
                store.selectedItemCategory = category;
                store.searchBox.Text = filter;
                Display("");
            }) { CanBeFocused = false };
        }

        // Store's public constructor also replaces the campaign merchant's named map and CargoManager listeners.
        // Build this view against its own tab and newly allocated UI collections. Only the campaign model is shared.
        private void BuildNativeStore()
        {
            store?.searchBox?.Deselect();
            shopRoot.ClearChildren();
            resolution = GUI.Canvas.Rect.Size;
            scale = GUI.Scale;
            var vanilla = GameMain.GameSession.Campaign.CampaignUI;
            var merchantUI = (CampaignUI)AccessTools.Method(typeof(object), "MemberwiseClone").Invoke(vanilla, null);
            merchantUI.tabs = (GUIFrame[])vanilla.tabs.Clone();
            merchantUI.tabs[(int)CampaignMode.InteractionType.Store] = shopRoot;
            store = (Store)RuntimeHelpers.GetUninitializedObject(typeof(Store));
            SetStoreField("campaignUI", merchantUI);
            SetStoreField("parentComponent", shopRoot);
            foreach (var field in typeof(Store).GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
            {
                var type = field.FieldType;
                if (type.IsGenericType && (type.GetGenericTypeDefinition() == typeof(List<>) ||
                    type.GetGenericTypeDefinition() == typeof(Dictionary<,>)))
                    field.SetValue(store, Activator.CreateInstance(type));
            }
            store.UpdatePermissions();
            store.CreateUI();

            var tabBar = store.storeTabButtons[0].Parent;
            outpostTab = new GUIButton(new RectTransform(new Vector2(.25f, 1f), tabBar.RectTransform),
                T("outpostgoods"), style: "GUITabButton");
            outpostTab.OnClicked = (_, _) => ChangeSource(FleetTradeSource.Outpost);
            wholesaleTab = new GUIButton(new RectTransform(new Vector2(.2f, 1f), tabBar.RectTransform),
                T("wholesale"), style: "GUITabButton");
            wholesaleTab.OnClicked = (_, _) => ChangeSource(FleetTradeSource.Wholesale);
            foreach (var button in store.storeTabButtons)
            {
                var tab = (Store.StoreTab)button.UserData;
                var destination = tab == Store.StoreTab.Buy ? FleetTradeSource.Fleet :
                    tab == Store.StoreTab.Sell ? FleetTradeSource.Character : FleetTradeSource.Submarine;
                button.OnClicked = (_, _) => ChangeSource(destination);
            }
            store.reputationEffectBlock.TextGetter = null;
            store.reputationEffectBlock.Text = "0%";
            BuildWalletSelector();

            // Native store leaves the top HUD strip clear above both columns.
            var toolbar = new GUIFrame(new RectTransform(new Vector2(.95f, .045f), shopRoot.RectTransform, Anchor.TopCenter),
                style: null);
            notice = new GUITextBlock(new RectTransform(new Vector2(.63f, 1f), toolbar.RectTransform), "",
                font: GUIStyle.SmallFont) { AutoScaleHorizontal = true, CanBeFocused = false };
            var refresh = new GUIButton(new RectTransform(new Vector2(.17f, 1f), toolbar.RectTransform, Anchor.TopRight)
                { RelativeOffset = new Vector2(.18f, 0) }, T("refresh"));
            refresh.TextBlock.AutoScaleHorizontal = true;
            refresh.OnClicked = (_, _) => { Request(requested); return true; };
            new GUIButton(new RectTransform(new Vector2(.17f, 1f), toolbar.RectTransform, Anchor.TopRight), TextManager.Get("close"))
                { OnClicked = (_, _) => { closeSession(); return true; } };
        }

        private void SetStoreField(string name, object value) => AccessTools.Field(typeof(Store), name).SetValue(store, value);

        private void BuildWalletSelector()
        {
            // Both multiplayer and singleplayer call CampaignUI.AddBalanceElement underneath the crate heading.
            // In singleplayer that API creates the row but its nullable return value is empty.
            var balances = store.playerBalanceElement?.ParentComponent;
            for (var ancestor = store.shoppingCrateBuyList.Parent; balances == null && ancestor != null; ancestor = ancestor.Parent)
            {
                balances = ancestor.Children.OfType<GUILayoutGroup>().FirstOrDefault(row =>
                    row.Children.OfType<GUILayoutGroup>().Any(group => group.Children.OfType<GUITextBlock>()
                        .Any(text => text.TextGetter?.Method.DeclaringType == typeof(CampaignUI))));
                if (ancestor == shopRoot) break;
            }
            var account = balances?.Children.OfType<GUILayoutGroup>().FirstOrDefault(group =>
                group.Children.OfType<GUITextBlock>().Any(text => text.TextGetter != null));
            if (account != null)
            {
                account.IgnoreLayoutGroups = true;
                account.RectTransform.Anchor = Anchor.CenterRight;
                account.RectTransform.Pivot = Pivot.CenterRight;
                account.RectTransform.RelativeOffset = Vector2.Zero;
                account.RectTransform.AbsoluteOffset = Point.Zero;
                account.RectTransform.RelativeSize = new Vector2(.51f, 1f);
                walletValue = account.Children.OfType<GUITextBlock>().First(text => text.TextGetter != null);
                walletValue.TextGetter = null;
                foreach (var sibling in balances.Children) sibling.Visible = sibling == account;
                var heading = account.Children.OfType<GUITextBlock>().FirstOrDefault(text => text != walletValue);
                if (heading != null) heading.Text = TextManager.Get("campaignstore.balance");
            }
            else
            {
                balances ??= new GUILayoutGroup(new RectTransform(new Vector2(.35f, .06f),
                    shopRoot.RectTransform, Anchor.TopCenter) { RelativeOffset = new Vector2(0, .055f) }, isHorizontal: true);
                balances.ClearChildren();
                walletValue = new GUITextBlock(new RectTransform(new Vector2(.51f, 1f), balances.RectTransform, Anchor.CenterRight),
                    "", textAlignment: Alignment.CenterRight) { IgnoreLayoutGroups = true, AutoScaleHorizontal = true };
            }
            walletChoice = new GUIDropDown(new RectTransform(new Vector2(.47f, 1f), balances.RectTransform, Anchor.CenterLeft),
                elementCount: 2) { IgnoreLayoutGroups = true };
            walletChoice.AddItem(T("wallet"), false);
            walletChoice.AddItem(T("stationwealth"), true);
            walletChoice.OnSelected = (_, data) =>
            {
                if (waiting || !canStation || data is not bool station) return false;
                if (stationFunds == station) return true;
                stationFunds = station;
                RefreshWallet();
                UpdateCatalogTotals();
                return true;
            };
        }

        internal static void Install(Harmony harmony) =>
            harmony.Patch(AccessTools.Method(typeof(GUI), nameof(GUI.TogglePauseMenu), Type.EmptyTypes),
                prefix: new HarmonyMethod(typeof(FleetTradeWindow), nameof(CloseOnEscape)));

        private static bool CloseOnEscape()
        {
            if (current == null || GUI.PauseMenuOpen || !PlayerInput.KeyHit(Keys.Escape)) return true;
            if (current.CancelVisibleCheckout()) return false;
            if (GUIMessageBox.VisibleBox != current.dialog) return true;
            current.closeSession();
            return false;
        }

        internal static void Show(FleetRecord ship, FleetTradeSource source, IReadOnlyList<FleetTradeOffer> offers,
            bool canStation, int funds, int stationFunds, string feedback, Action<FleetTradeSource> changeSource,
            Action<FleetDelivery, bool, IReadOnlyList<FleetTradeLine>> submit, Action close)
        {
            if (current?.ship.Id != ship.Id || current.dialog.Closed)
            {
                Close();
                current = new FleetTradeWindow(ship, close);
            }
            current.Bind(ship, source, offers, canStation, funds, stationFunds, feedback, changeSource, submit);
        }

        internal static void Close()
        {
            if (current == null) return;
            current.CancelCheckout();
            current.store?.searchBox?.Deselect();
            current.dialog.Close();
            current = null;
        }

        private void Bind(FleetRecord vessel, FleetTradeSource newSource, IReadOnlyList<FleetTradeOffer> offers,
            bool stationAllowed, int funds, int stationBalance, string feedback, Action<FleetTradeSource> changeSource,
            Action<FleetDelivery, bool, IReadOnlyList<FleetTradeLine>> submit)
        {
            CancelCheckout();
            ship = vessel;
            requested = source = newSource;
            canStation = stationAllowed;
            wallet = funds;
            outpostWallet = stationBalance;
            fleetWallet = vessel.Wallet;
            getOffers = changeSource;
            placeOrder = submit;
            latestOffers = offers;
            waiting = false;
            if (!canStation)
            {
                stationFunds = false;
                ClearSelection(FleetTradeSource.Outpost);
            }
            if (feedback == "done") ClearSelection(source);
            Display(feedback);
        }

        private void Display(string feedback)
        {
            var active = Buying ? Store.StoreTab.Buy : source == FleetTradeSource.Character ? Store.StoreTab.Sell : Store.StoreTab.SellSub;
            store.activeTab = active;
            outpostTab.Visible = canStation;
            outpostTab.Selected = source == FleetTradeSource.Outpost;
            wholesaleTab.Visible = ship.Merchant;
            wholesaleTab.Selected = source == FleetTradeSource.Wholesale;
            float tabWidth = 1f / (store.storeTabButtons.Count + (canStation ? 1 : 0) + (ship.Merchant ? 1 : 0));
            foreach (var button in store.storeTabButtons.Append(outpostTab).Append(wholesaleTab))
            {
                button.RectTransform.RelativeSize = new Vector2(tabWidth, 1f);
                button.TextBlock.AutoScaleHorizontal = true;
            }
            foreach (var button in store.storeTabButtons)
            {
                button.Selected = !outpostTab.Selected && !wholesaleTab.Selected && (Store.StoreTab)button.UserData == active;
            }
            foreach (var list in store.tabLists.Values) list.Visible = list == ProductList;
            foreach (var list in new[] { store.shoppingCrateBuyList, store.shoppingCrateSellList, store.shoppingCrateSellFromSubList })
                list.Visible = list == CrateList;
            string title = T(ship.Merchant ? "merchantcaptain" : "freecaptain");
            store.storeNameBlock.Text = title;
            var captain = (Entity.FindEntityByID(ship.CaptainEntity) as Character)?.Name ?? ship.Captain;
            store.storeNameBlock.ToolTip = captain + " · " + ship.Name;
            store.relevantBalanceName.Text = TextManager.Get(Buying ? "campaignstore.balance" : "campaignstore.storebalance");
            var relevant = store.relevantBalanceName.Parent.Children.OfType<GUITextBlock>().FirstOrDefault(b => b != store.relevantBalanceName);
            if (relevant != null) relevant.TextGetter = () => Money(Buying ? (stationFunds ? outpostWallet : wallet) : fleetWallet);
            walletChoice.Visible = canStation;
            walletChoice.Enabled = !waiting;
            walletChoice.SelectItem(stationFunds);
            RefreshWallet();
            BindCatalog(latestOffers);
            UpdateCatalogTotals();
            ShowNotice(waiting ? T("waiting") : string.IsNullOrEmpty(feedback) ? "" : T(feedback));
        }

        private bool ChangeSource(FleetTradeSource target)
        {
            if (waiting || target == source || (target == FleetTradeSource.Outpost && !canStation)) return false;
            Request(target);
            return true;
        }

        private void Request(FleetTradeSource target)
        {
            CancelCheckout();
            requested = target;
            waiting = true;
            confirm.Enabled = walletChoice.Enabled = false;
            ShowNotice(T("waiting"));
            getOffers(target);
        }

        private void RefreshWallet() => walletValue.Text = Money(stationFunds ? outpostWallet : wallet);

        private void ShowNotice(string text) => notice.Text = text;

        private void SendOrder(FleetDelivery delivery, IReadOnlyList<FleetTradeLine> lines)
        {
            if (waiting || lines.Count == 0) return;
            waiting = true;
            confirm.Enabled = walletChoice.Enabled = false;
            ShowNotice(T("waiting"));
            placeOrder(delivery, stationFunds, lines);
        }
    }
}
#endif
