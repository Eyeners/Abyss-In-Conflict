#if CLIENT
using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;

namespace AIC.Components
{
    internal sealed partial class FleetWarehouseUI
    {
        private static FleetWarehouseUI current;
        private readonly ushort managerId;
        private readonly GUIMessageBox dialog;
        private readonly GUIFrame frame;
        private GUIButton withdraw;
        private GUINumberInput quantity;
        private Identifier selected;
        private readonly HashSet<string> expandedNames = new(StringComparer.CurrentCultureIgnoreCase);
        private Dictionary<Identifier, int> stock;
        private bool waiting, requestingPlan;
        private GUIFrame plan;

        internal static void Install(Harmony harmony)
        {
            harmony.Patch(AccessTools.Method(typeof(GUI), nameof(GUI.TogglePauseMenu), Type.EmptyTypes),
                prefix: new HarmonyMethod(typeof(FleetWarehouseUI), nameof(Escape)));
            harmony.Patch(AccessTools.Method(typeof(GUIMessageBox), nameof(GUIMessageBox.Close), Type.EmptyTypes),
                postfix: new HarmonyMethod(typeof(FleetWarehouseUI), nameof(DialogClosed)));
        }

        private static bool Escape()
        {
            if (current == null || GUI.PauseMenuOpen || GUIMessageBox.VisibleBox != current.dialog || !PlayerInput.KeyHit(Keys.Escape)) return true;
            if (current.plan != null && !current.waiting)
            {
                current.ClosePlan();
                return false;
            }
            Close();
            return false;
        }

        private static void DialogClosed(GUIMessageBox __instance)
        {
            if (current?.dialog != __instance) return;
            current = null;
            FleetWarehouse.Close();
        }

        internal static void Close() => current?.dialog.Close();

        private FleetWarehouseUI(ushort managerId)
        {
            this.managerId = managerId;
            dialog = new GUIMessageBox("", "", Array.Empty<LocalizedString>(), relativeSize: Vector2.One, hideCloseButton: true);
            dialog.InnerFrame.Visible = false;
            frame = new GUIFrame(new RectTransform(new Vector2(.85f, .78f), dialog.RectTransform, Anchor.Center));
        }

        internal static void Show(ushort managerId, Dictionary<Identifier, int> stock, bool canManage,
            string resultKey, bool canOrganize = false)
        {
            if (current == null || current.managerId != managerId || current.dialog.Closed)
            {
                var previous = current;
                current = new FleetWarehouseUI(managerId);
                previous?.dialog.Close();
            }
            current.Display(stock, canManage, resultKey, canOrganize);
        }

        internal static void ShowPlan(ushort managerId, Dictionary<Identifier, int> deltas)
        {
            if (current == null || current.managerId != managerId || !current.requestingPlan || current.dialog.Closed) return;
            current.requestingPlan = false;
            current.waiting = false;
            if (deltas == null || !deltas.Values.Any(change => change != 0))
                Show(managerId, current.stock, true, "aic.warehouse.planchanged");
            else
                current.DisplayPlan(deltas);
        }

        private static LocalizedString T(string key) => TextManager.Get("aic.warehouse." + key);
        private static RectTransform Box(GUIComponent parent, float x, float y, float w, float h) =>
            new RectTransform(new Vector2(w, h), parent.RectTransform) { RelativeOffset = new Vector2(x, y) };

        private static GUITextBlock Label(GUIComponent parent, LocalizedString text, float x, float y, float w, float h,
            Alignment align = Alignment.CenterLeft) =>
            new GUITextBlock(Box(parent, x, y, w, h), text, font: GUIStyle.SmallFont, textAlignment: align)
            { Padding = Vector4.Zero, CanBeFocused = false, AutoScaleHorizontal = true };

        private void Display(Dictionary<Identifier, int> available, bool canManage, string resultKey, bool canOrganize)
        {
            ClosePlan();
            int lastQuantity = quantity?.IntValue ?? 1;
            Identifier lastSelection = selected;
            quantity?.TextBox.Deselect();
            depositQuantity?.TextBox.Deselect();
            frame.ClearChildren();
            stock = available;
            selected = Identifier.Empty;
            quantity = null;
            withdraw = null;
            waiting = false;
            requestingPlan = false;

            new GUITextBlock(Box(frame, .035f, .02f, canManage && canOrganize ? .415f : .64f, .08f), T("title"), font: GUIStyle.LargeFont)
                { CanBeFocused = false, AutoScaleHorizontal = true };
            if (canManage && canOrganize)
            {
                var organize = new GUIButton(Box(frame, .46f, .035f, .215f, .055f), T("organize"));
                organize.TextBlock.AutoScaleHorizontal = true;
                organize.OnClicked = (_, _) =>
                {
                    if (waiting) return false;
                    requestingPlan = waiting = true;
                    FleetWarehouse.RequestPlan(managerId);
                    return true;
                };
            }
            new GUIButton(Box(frame, .70f, .035f, .12f, .055f), TextManager.Get("workshopitemrefreshfilelist"))
                { OnClicked = (_, _) => Submit(default, 0, 0) };
            new GUIButton(Box(frame, .84f, .035f, .12f, .055f), TextManager.Get("close"))
                { OnClicked = (_, _) => { Close(); return true; } };

            var stores = new GUIFrame(Box(frame, .025f, .125f, canManage ? .57f : .95f, .76f), style: "InnerFrame");
            StockColumns(stores, T("goods"), T("pieces"), T("full"), T("remainder"), 0, .1f);
            var list = new GUIListBox(Box(stores, .018f, .10f, .964f, canManage ? .755f : .87f));
            if (canManage)
            {
                quantity = new GUINumberInput(Box(stores, .435f, .875f, .205f, .09f), NumberType.Int)
                    { MinValueInt = 1, MaxValueInt = 1, IntValue = 1 };
                Label(stores, T("quantity"), .04f, .875f, .37f, .09f, Alignment.CenterRight);
                withdraw = new GUIButton(Box(stores, .665f, .875f, .305f, .09f), T("withdraw"))
                    { Enabled = false, OnClicked = (_, _) => Submit(selected, quantity.IntValue, 0) };
                list.OnSelected = (_, data) =>
                {
                    if (data is not ItemPrefab goods || !stock.TryGetValue(goods.Identifier, out int count)) return false;
                    selected = goods.Identifier;
                    quantity.MaxValueInt = Math.Min(FleetCrates.ManifestCapacity(goods), count);
                    quantity.IntValue = selected == lastSelection ? Math.Min(lastQuantity, quantity.MaxValueInt.Value) : quantity.MaxValueInt.Value;
                    withdraw.Enabled = !waiting;
                    return true;
                };
            }
            var goodsList = available.Where(pair => pair.Value > 0)
                .Select(pair => ItemPrefab.Prefabs.TryGet(pair.Key, out var goods) ? goods : null)
                .Where(goods => goods != null).OrderBy(goods => goods.Name.Value, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(goods => goods.Identifier.Value, StringComparer.Ordinal).ToList();
            foreach (var group in goodsList.GroupBy(goods => goods.Name.Value, StringComparer.CurrentCultureIgnoreCase))
                AddStockRows(list, group);
            if (goodsList.Count == 0) Empty(list, "empty");
            else if (canManage)
            {
                var visibleGoods = list.Content.Children.Where(row => row.Visible).Select(row => row.UserData).OfType<ItemPrefab>();
                var initial = visibleGoods.FirstOrDefault(goods => goods.Identifier == lastSelection) ?? visibleGoods.FirstOrDefault();
                if (initial != null) list.Select(initial);
            }

            if (canManage) BuildDepositPanel();
            if (!string.IsNullOrEmpty(resultKey)) Label(frame, TextManager.Get(resultKey), .04f, .90f, .92f, .065f);
        }

        private void AddStockRows(GUIListBox list, IGrouping<string, ItemPrefab> group)
        {
            var variants = group.ToArray();
            bool grouped = variants.Length > 1;
            bool expanded = expandedNames.Contains(group.Key);
            var header = grouped ? Row(list, variants[0]) : null;
            var rows = new List<GUIFrame>(variants.Length);
            long total = 0, full = 0, remainder = 0;
            foreach (var goods in variants)
            {
                int count = stock[goods.Identifier];
                int capacity = FleetCrates.ManifestCapacity(goods);
                var row = Row(list, goods);
                row.Visible = !grouped || expanded;
                var name = grouped ? TextManager.GetWithVariable("aic.warehouse.variant", "[number]", (rows.Count + 1).ToString()) : goods.Name;
                StockColumns(row, name,
                    count.ToString("N0"), (count / capacity).ToString("N0"), (count % capacity).ToString("N0"), 0, 1);
                if (grouped) row.ToolTip = LocalizedString.Join("\\n", goods.GetTooltip(Character.Controlled), goods.Identifier.Value);
                rows.Add(row);
                total += count;
                full += count / capacity;
                remainder += count % capacity;
            }
            if (!grouped) return;
            header.UserData = null;
            var toggle = new GUIButton(new RectTransform(Vector2.One, header.RectTransform), style: null);
            StockColumns(toggle, variants[0].Name, total.ToString("N0"), full.ToString("N0"), remainder.ToString("N0"), 0, 1);
            var arrow = new GUIImage(Box(toggle, .51f, .34f, .035f, .32f), "GUIButtonVerticalArrowFreeScale", true)
                { CanBeFocused = false, SpriteEffects = expanded ? SpriteEffects.None : SpriteEffects.FlipVertically };
            toggle.OnClicked = (_, _) =>
            {
                if (waiting) return false;
                expanded = !expanded;
                if (expanded) expandedNames.Add(group.Key);
                else expandedNames.Remove(group.Key);
                foreach (var row in rows) row.Visible = expanded;
                arrow.SpriteEffects = expanded ? SpriteEffects.None : SpriteEffects.FlipVertically;
                list.RecalculateChildren();
                list.UpdateScrollBarSize();
                if (!expanded && variants.Any(goods => goods.Identifier == selected))
                {
                    list.Deselect();
                    selected = Identifier.Empty;
                    if (withdraw != null) withdraw.Enabled = false;
                }
                return true;
            };
        }

        private void DisplayPlan(Dictionary<Identifier, int> deltas)
        {
            quantity?.TextBox.Deselect();
            depositQuantity?.TextBox.Deselect();
            frame.Visible = false;
            plan = new GUIFrame(new RectTransform(new Vector2(.65f, .76f), dialog.RectTransform, Anchor.Center));
            new GUITextBlock(Box(plan, .045f, .025f, .91f, .075f), T("organize"), font: GUIStyle.LargeFont)
                { AutoScaleHorizontal = true, CanBeFocused = false };
            new GUITextBlock(Box(plan, .045f, .11f, .91f, .16f), T("planwarning"), wrap: true)
                { Padding = Vector4.Zero, AutoScaleVertical = true, CanBeFocused = false };
            Label(plan, T("goods"), .06f, .28f, .54f, .06f);
            Label(plan, T("planchanges"), .64f, .28f, .29f, .06f, Alignment.CenterRight);
            var list = new GUIListBox(Box(plan, .045f, .345f, .91f, .47f));
            foreach (var change in deltas.Where(p => p.Value != 0)
                         .Select(p => (Goods: ItemPrefab.Prefabs.TryGet(p.Key, out var goods) ? goods : null, Id: p.Key, Delta: p.Value))
                         .OrderBy(p => p.Delta > 0).ThenBy(p => p.Goods?.Name.Value ?? p.Id.Value, StringComparer.CurrentCultureIgnoreCase))
            {
                var row = Row(list, change.Goods);
                Label(row, change.Goods?.Name ?? (LocalizedString)change.Id.Value, .125f, 0, .56f, 1);
                var deltaText = Label(row, change.Delta.ToString("+#,0;-#,0;0"), .69f, 0, .26f, 1, Alignment.CenterRight);
                deltaText.TextColor = change.Delta < 0 ? GUIStyle.Red : GUIStyle.Green;
            }
            var cancel = new GUIButton(Box(plan, .44f, .855f, .23f, .085f), TextManager.Get("cancel"));
            var confirm = new GUIButton(Box(plan, .69f, .855f, .265f, .085f), T("confirmplan"));
            cancel.TextBlock.AutoScaleHorizontal = confirm.TextBlock.AutoScaleHorizontal = true;
            cancel.OnClicked = (_, _) => { ClosePlan(); return true; };
            confirm.OnClicked = (_, _) =>
            {
                if (waiting) return false;
                waiting = true;
                cancel.Enabled = confirm.Enabled = false;
                FleetWarehouse.ConfirmPlan(managerId);
                return true;
            };
        }

        private void ClosePlan()
        {
            if (plan == null) return;
            plan.RectTransform.Parent = null;
            plan = null;
            frame.Visible = true;
        }

        private static void StockColumns(GUIComponent row, LocalizedString goods, LocalizedString pieces,
            LocalizedString full, LocalizedString remainder, float y, float height)
        {
            Label(row, goods, .115f, y, .42f, height);
            Label(row, pieces, .55f, y, .145f, height, Alignment.CenterRight);
            Label(row, full, .71f, y, .125f, height, Alignment.CenterRight);
            Label(row, remainder, .85f, y, .12f, height, Alignment.CenterRight);
        }

        private static GUIFrame Row(GUIListBox list, ItemPrefab goods)
        {
            var row = new GUIFrame(new RectTransform(new Point(list.Content.Rect.Width, GUI.IntScale(44)),
                list.Content.RectTransform), style: "ListBoxElement") { UserData = goods };
            if ((goods?.InventoryIcon ?? goods?.Sprite) is Sprite sprite)
                new GUIImage(Box(row, .012f, .085f, .092f, .83f), sprite, scaleToFit: true)
                { CanBeFocused = false, Color = goods.InventoryIcon != null ? goods.InventoryIconColor : goods.SpriteColor };
            return row;
        }

        private static void Empty(GUIListBox list, string key) =>
            new GUITextBlock(new RectTransform(new Point(list.Content.Rect.Width, GUI.IntScale(44)), list.Content.RectTransform),
                T(key), font: GUIStyle.SmallFont, textAlignment: Alignment.Center) { CanBeFocused = false, AutoScaleHorizontal = true };

        private bool Submit(Identifier goods, int amount, ushort boxId)
        {
            if (waiting || plan != null) return false;
            waiting = true;
            if (withdraw != null) withdraw.Enabled = false;
            FleetWarehouse.Submit(managerId, goods, amount, boxId);
            return true;
        }
    }
}
#endif
