#if CLIENT
using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Networking;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    internal sealed partial class FleetWarehouseUI
    {
        private sealed record DepositRow(ushort ItemId, ItemPrefab Goods, string Name, int Pieces, bool IsCrate,
            int Quality, float ConditionPercent, string Container);

        private FleetWarehouse.Source source = FleetWarehouse.Source.Character;
        private readonly Dictionary<FleetWarehouse.Source, GUIButton> sourceTabs = new();
        private GUIListBox sourceList;
        private GUINumberInput depositQuantity;
        private GUIButton deposit;
        private DepositRow depositSelection;
        private List<DepositRow> visibleRows;
        private double nextSourceCheck;

        private void BuildDepositPanel()
        {
            var panel = new GUIFrame(Box(frame, .61f, .125f, .365f, .76f), style: "InnerFrame");
            bool canMoveCargo = GameMain.Client == null || CampaignMode.AllowedToManageCampaign(ClientPermissions.SellSubItems);
            if (!canMoveCargo) source = FleetWarehouse.Source.Character;
            sourceTabs.Clear();
            AddTab(FleetWarehouse.Source.Character, "character", 0);
            AddTab(FleetWarehouse.Source.Submarine, "submarine", 1);
            AddTab(FleetWarehouse.Source.Outpost, "stationstock", 2);
            sourceTabs[FleetWarehouse.Source.Outpost].ToolTip = T("stationstocktip");
            sourceList = new GUIListBox(Box(panel, .028f, .105f, .944f, .75f));
            Label(panel, T("depositquantity"), .028f, .875f, .29f, .09f, Alignment.CenterRight);
            depositQuantity = new GUINumberInput(Box(panel, .335f, .875f, .28f, .09f), NumberType.Int)
                { MinValueInt = 1, MaxValueInt = 1, IntValue = 1 };
            deposit = new GUIButton(Box(panel, .64f, .875f, .33f, .09f), T("deposit"))
            {
                OnClicked = (_, _) =>
                {
                    if (waiting || plan != null || depositSelection == null) return false;
                    waiting = true;
                    withdraw.Enabled = deposit.Enabled = false;
                    FleetWarehouse.SubmitDeposit(managerId, source, depositSelection.ItemId, depositQuantity.IntValue);
                    return true;
                }
            };
            sourceList.OnSelected = (_, data) =>
            {
                if (data is not DepositRow entry) return false;
                SelectDeposit(entry);
                return true;
            };
            visibleRows = null;
            UpdateSourceList();
            new GUICustomComponent(new RectTransform(Vector2.Zero, panel.RectTransform), onUpdate: (_, _) =>
            {
                if (!waiting && plan == null && Timing.TotalTime >= nextSourceCheck) UpdateSourceList();
            }) { CanBeFocused = false };

            void AddTab(FleetWarehouse.Source tab, string label, int index)
            {
                var button = new GUIButton(Box(panel, .028f + index * .315f, .025f, .315f, .064f),
                    T(label), style: "GUITabButton") { Selected = source == tab, Enabled = tab == FleetWarehouse.Source.Character || canMoveCargo };
                button.TextBlock.AutoScaleHorizontal = true;
                sourceTabs.Add(tab, button);
                button.OnClicked = (_, _) =>
                {
                    if (waiting || source == tab) return false;
                    source = tab;
                    foreach (var pair in sourceTabs) pair.Value.Selected = pair.Key == source;
                    depositSelection = null;
                    visibleRows = null;
                    sourceList.BarScroll = 0f;
                    UpdateSourceList();
                    return true;
                };
            }
        }

        private static List<DepositRow> SourceRows(Character actor, FleetWarehouse.Source source)
        {
            var rows = new List<DepositRow>();
            if (actor == null) return rows;
            var loose = new List<Item>();
            foreach (var item in FleetWarehouse.SourceItems(actor, source))
            {
                if (FleetCrates.TryRead(item, out var goods, out int count))
                {
                    string name = TextManager.GetWithVariable("aic.warehouse.cratename", "[item]", goods.Name).Value;
                    rows.Add(new DepositRow(item.ID, goods, name, count, true, 0, 100f, (item.ParentInventory?.Owner as Item)?.Name));
                }
                else loose.Add(item);
            }
            // Only items in the same physical stack can be moved in one request.
            foreach (var stack in loose.GroupBy(item => (item.Prefab, item.Name, item.Quality, item.Condition)))
            {
                var item = stack.OrderBy(i => i.ID).First();
                var containers = stack.Select(i => (i.ParentInventory?.Owner as Item)?.Name)
                    .Distinct(StringComparer.CurrentCultureIgnoreCase).ToArray();
                rows.Add(new DepositRow(item.ID, item.Prefab, item.Name, stack.Count(), false,
                    item.Quality, item.ConditionPercentage,
                    containers.Length == 1 && !string.IsNullOrWhiteSpace(containers[0]) ? containers[0] : null));
            }
            return rows.OrderBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(entry => entry.ItemId).ToList();
        }

        private void UpdateSourceList()
        {
            nextSourceCheck = Timing.TotalTime + (source == FleetWarehouse.Source.Character ? .75 : 2);
            var rows = SourceRows(Character.Controlled, source);
            if (visibleRows != null && rows.SequenceEqual(visibleRows)) return;
            visibleRows = rows;
            float scroll = sourceList.BarScroll;
            ushort previous = depositSelection?.ItemId ?? 0;
            int requested = depositQuantity.IntValue;
            SelectDeposit(null);
            sourceList.Content.ClearChildren();
            foreach (var entry in rows)
            {
                var row = Row(sourceList, entry.Goods);
                row.UserData = entry;
                string info = entry.IsCrate ? T("packed").Value : TextManager.GetWithVariables("aic.warehouse.itemstate",
                    ("[quality]", entry.Quality.ToString()), ("[condition]", entry.ConditionPercent.ToString("0.#"))).Value;
                if (!string.IsNullOrEmpty(entry.Container)) info += " 路 " + entry.Container;
                Label(row, entry.Name, .12f, 0, .66f, .54f);
                Label(row, info, .12f, .54f, .78f, .44f);
                Label(row, $"×{entry.Pieces}", .78f, 0, .19f, .54f, Alignment.CenterRight);
                row.ToolTip = entry.Name + "\n" + info;
            }
            if (rows.Count == 0) Empty(sourceList, "noitems");
            else if (rows.Find(entry => entry.ItemId == previous) is { } selection)
            {
                sourceList.Select(selection);
                depositQuantity.IntValue = Math.Min(requested, depositQuantity.MaxValueInt.Value);
            }
            sourceList.BarScroll = scroll;
        }

        private void SelectDeposit(DepositRow entry)
        {
            depositSelection = entry;
            int maximum = entry == null || entry.IsCrate ? 1 : Math.Min(entry.Pieces, FleetCrates.ManifestCapacity(entry.Goods));
            depositQuantity.MaxValueInt = maximum;
            depositQuantity.IntValue = maximum;
            depositQuantity.Enabled = maximum > 1;
            deposit.Enabled = entry != null && !waiting;
        }
    }
}
#endif
