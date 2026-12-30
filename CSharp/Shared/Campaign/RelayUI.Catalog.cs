#if CLIENT
using System;
using System.Collections.Generic;
using Barotrauma;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace AIC.Components
{
    internal sealed partial class RelayUI
    {
        private GUIListBox catalogList;
        private string catalogFilter = "";
        private bool catalogExpanded = true;

        private void DrawCatalog(IReadOnlyList<SubmarineInfo> templates)
        {
            float previousScroll = catalogList?.BarScroll ?? 0f;
            var panel = new GUIFrame(Box(frame, 0, 0, .235f, 1), style: "UpgradeUIFrame");
            var inner = new GUIFrame(Box(panel, .025f, .012f, .95f, .976f), style: "InnerFrameDark");

            var filterLabel = Label(inner, TextManager.Get("serverlog.filter").Value, .035f, .012f, .31f, .043f);
            filterLabel.AutoScaleHorizontal = true;
            var search = new GUITextBox(Box(inner, .35f, .012f, .615f, .043f), catalogFilter,
                createClearButton: true, createPenIcon: true) { OverflowClip = true };
            // Vanilla beacon templates are all available from the start.
            new GUITickBox(Box(inner, .035f, .065f, .93f, .043f), TextManager.Get("outpostbuilderui.showresearched"),
                font: GUIStyle.SmallFont) { Enabled = false, ToolTip = T("alllayoutsavailable") };

            var category = new GUIButton(Box(inner, .035f, .12f, .93f, .065f), style: null);
            var categoryName = Label(category, TextManager.Get("modulecategory.basic").Value, 0, 0, .62f, 1);
            categoryName.Font = GUIStyle.SubHeadingFont;
            var count = Label(category, "", .64f, 0, .22f, 1);
            count.TextAlignment = Alignment.CenterRight;
            var arrow = new GUIImage(Box(category, .9f, .27f, .08f, .46f), "GUIButtonVerticalArrowFreeScale", true)
                { CanBeFocused = false };
            Divider(inner, .185f);

            var list = new GUIListBox(Box(inner, .018f, .195f, .964f, .79f), style: "GUIListBoxNoBorder")
                { Spacing = GUI.IntScale(5) };
            catalogList = list;
            SubmarineInfo selected = null;
            foreach (var info in templates)
            {
                AddCatalogCard(list, info);
                if (info.Name == template) selected = info;
            }

            void ApplyFilter(float scroll)
            {
                int matches = 0;
                string query = catalogFilter.Trim();
                foreach (var card in list.Content.Children)
                {
                    if (!(card.UserData is SubmarineInfo info)) continue;
                    bool match = StationName(info.Name).IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
                    if (match) matches++;
                    card.Visible = match && catalogExpanded;
                }
                count.Text = matches.ToString();
                arrow.SpriteEffects = catalogExpanded ? SpriteEffects.None : SpriteEffects.FlipVertically;
                list.RecalculateChildren();
                list.UpdateScrollBarSize();
                list.BarScroll = scroll;
            }

            if (selected != null) list.Select(selected, GUIListBox.Force.Yes, GUIListBox.AutoScroll.Disabled);
            ApplyFilter(previousScroll);
            search.OnTextChanged += (_, text) =>
            {
                catalogFilter = text;
                ApplyFilter(0f);
                return true;
            };
            category.OnClicked = (_, _) =>
            {
                catalogExpanded = !catalogExpanded;
                ApplyFilter(0f);
                return true;
            };
            list.OnSelected = (_, data) =>
            {
                if (!(data is SubmarineInfo info)) return false;
                if (template == info.Name) return true;
                template = info.Name;
                Redraw();
                return true;
            };
        }

        private static GUIFrame CatalogCard(GUIListBox list, object entry, string name)
        {
            int height = GUI.IntScale(200);
            var rect = new RectTransform(Vector2.One, list.Content.RectTransform,
                minSize: new Point(0, height), maxSize: new Point(int.MaxValue, height));
            return new GUIFrame(rect, style: "UpgradeUIFrame")
            {
                UserData = entry, ToolTip = name, GlowOnSelect = true,
                Color = new Color(255, 255, 255, 150), HoverColor = new Color(255, 255, 255, 220),
                SelectedColor = new Color(101, 135, 121, 150)
            };
        }

        private static void AddCatalogCard(GUIListBox list, SubmarineInfo info)
        {
            string name = StationName(info.Name);
            var card = CatalogCard(list, info, name);
            RelayThumbnails.Add(Box(card, .045f, .13f, .37f, .66f), info);
            new GUIButton(Box(card, .33f, .775f, .08f, .15f), style: "ExpandButton")
            {
                ToolTip = TextManager.Get("previewsubmarine"),
                OnClicked = (_, _) => { SubmarinePreview.Create(info, false); return true; }
            };
            var title = Label(card, name, .46f, .055f, .51f, .20f);
            title.Font = GUIStyle.SubHeadingFont;
            title.AutoScaleHorizontal = true;
            var requires = Label(card, TextManager.Get("outpostbuilderui.modulerequirements").Value,
                .46f, .28f, .51f, .12f);
            requires.TextColor = GUIStyle.Orange;
            Label(card, T("oneshift").Value, .46f, .415f, .51f, .13f).AutoScaleHorizontal = true;
            string price = T("marks").Value.Replace("[amount]", RelayDispatch.ConstructionCost.ToString("N0"));
            Label(card, price, .46f, .565f, .51f, .13f).AutoScaleHorizontal = true;
            DrawCostStrip(Box(card, .46f, .735f, .51f, .19f));
        }
    }
}
#endif

