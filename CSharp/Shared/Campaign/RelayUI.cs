#if CLIENT
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    internal sealed partial class RelayUI
    {
        private const int RelayTab = 1001;
        private static readonly ConditionalWeakTable<object, RelayUI> Pages = new();
        private static MethodInfo createTab;
        private readonly GUIFrame frame;
        private readonly Location home;
        private LocationConnection route;
        private string template;
        private string first, second;
        private string feedback;
        private RelayRecord shownRecord;
        private bool shownActive;
        private RelayUpgrade shownUpgrade;

        private RelayUI(GUIFrame frame, Location home)
        {
            this.frame = frame;
            this.home = home;
        }

        internal static void Install(Harmony harmony)
        {
            var management = AccessTools.TypeByName("HomeAndHarbor.OutpostManagementUI");
            if (management == null) return;
            // Use the DLC's tab factory so navigation, facility locks and resize use the same code as Research.
            createTab = management.GetNestedTypes(BindingFlags.NonPublic)
                .SelectMany(t => t.GetMethods(AccessTools.allDeclared))
                .First(m => m.Name.StartsWith("<CreateUI>g__CreateTab|", StringComparison.Ordinal));
            harmony.Patch(createTab, postfix: new HarmonyMethod(typeof(RelayUI), nameof(AfterCreateTab)));
            harmony.Patch(AccessTools.Method(management, "SelectTab"),
                postfix: new HarmonyMethod(typeof(RelayUI), nameof(AfterSelectTab)));
        }

        private static void AfterCreateTab(object __instance, object __0)
        {
            if (__0.ToString() != "Research") return;
            var owner = AccessTools.Field(__instance.GetType(), "<>4__this").GetValue(__instance);
            var location = (Location)AccessTools.Field(__instance.GetType(), "location").GetValue(__instance);
            var tabs = (IDictionary)AccessTools.Field(owner.GetType(), "tabs").GetValue(owner);
            object relay = Enum.ToObject(__0.GetType(), RelayTab);
            if (location == null || tabs.Contains(relay)) return;
            createTab.Invoke(__instance, new[] { relay, "aic.relay.tab" });
            var tab = tabs[relay];
            var root = (GUIFrame)AccessTools.Property(tab.GetType(), "Frame").GetValue(tab);
            Pages.Remove(owner);
            Pages.Add(owner, new RelayUI(root, location));
        }

        private static void AfterSelectTab(object __instance, object __0)
        {
            if (Convert.ToInt32(__0) != RelayTab || !Pages.TryGetValue(__instance, out var page)) return;
            RelayNetwork.Refresh();
            page.Redraw();
        }

        private static LocalizedString T(string key) => TextManager.Get("aic.relay." + key);
        internal static string StationName(string id)
        {
            if (string.IsNullOrEmpty(id)) return T("beacon").Value;
            int split = id.IndexOf('_');
            return split >= 0 && split + 1 < id.Length ? id.Substring(split + 1) : id;
        }
        private static RectTransform Box(GUIComponent parent, float x, float y, float width, float height)
            => new RectTransform(new Vector2(width, height), parent.RectTransform) { RelativeOffset = new Vector2(x, y) };

        private static GUITextBlock Label(GUIComponent parent, string text, float x, float y, float w, float h)
            => new GUITextBlock(Box(parent, x, y, w, h), text, font: GUIStyle.SmallFont, wrap: true)
            { CanBeFocused = false };

        private void Redraw()
        {
            frame.ClearChildren();
            var layout = RelayCampaign.Templates.ToList();
            if (layout.All(t => t.Name != template)) template = layout.FirstOrDefault()?.Name;
            if (!home.Connections.Contains(route))
                route = home.Connections.FirstOrDefault(c => RelayCampaign.Find(c)?.Home == home.LocationIndex)
                    ?? home.Connections.FirstOrDefault(c => RelayCampaign.CanBuild(home, c)) ?? home.Connections.FirstOrDefault();
            shownRecord = route == null ? null : RelayCampaign.Find(route);
            shownActive = shownRecord?.Active == true;
            shownUpgrade = shownRecord?.Upgrade ?? RelayUpgrade.Basic;
            feedback = RelayNetwork.Feedback;

            if (shownActive)
            {
                DrawUpgradeCatalog(shownRecord);
            }
            else
            {
                upgradeRoute = null;
                upgradeList = null;
                DrawCatalog(layout);
            }
            var chart = new GUIFrame(Box(frame, .24f, 0, .43f, 1));
            Label(chart, home.DisplayName.Value, .04f, .01f, .92f, .08f);
            DrawChart(new GUIFrame(Box(chart, .02f, .1f, .96f, .76f), style: null));
            var destinations = new GUIDropDown(Box(chart, .05f, .885f, .9f, .075f), T("choose"));
            foreach (var connection in home.Connections)
            {
                var record = RelayCampaign.Find(connection);
                string name = connection.OtherLocation(home).DisplayName.Value;
                if (record != null) name += " 路 " + StationName(record.Template) + " 路 " + T(record.Active ? "active" : "building").Value;
                destinations.AddItem(name, connection);
            }
            if (route != null) destinations.SelectItem(route);
            destinations.OnSelected = (_, item) =>
            {
                if (item is LocationConnection connection && route != connection)
                {
                    route = connection;
                    Redraw();
                }
                return true;
            };
            DrawOrders(new GUIFrame(Box(frame, .675f, 0, .325f, 1)));

            // Poll only while this tab is visible, to pick up server acknowledgement and construction completion.
            float timer = 0;
            new GUICustomComponent(Box(frame, 0, 0, 0, 0), onUpdate: (dt, _) =>
            {
                if ((timer -= dt) > 0) return;
                timer = .75f;
                var record = route == null ? null : RelayCampaign.Find(route);
                if (!ReferenceEquals(record, shownRecord) || (record?.Active == true) != shownActive ||
                    (record?.Upgrade ?? RelayUpgrade.Basic) != shownUpgrade ||
                    feedback != RelayNetwork.Feedback) Redraw();
            }) { CanBeFocused = false };
        }


        private void Picker(GUIComponent parent, float y, string caption, IEnumerable<string> options,
            string value, Action<string> change)
        {
            Label(parent, T(caption).Value, .05f, y, .9f, .045f);
            var picker = new GUIDropDown(Box(parent, .05f, y + .048f, .9f, .062f), T("choose"));
            foreach (var item in options) picker.AddItem(item, item);
            if (!string.IsNullOrEmpty(value)) picker.SelectItem(value);
            picker.OnSelected = (_, item) => { change(item as string); return true; };
        }

        private void DrawOrders(GUIFrame panel)
        {
            if (shownRecord != null)
            {
                DrawStation(panel, shownRecord);
                return;
            }
            var title = Label(panel, StationName(shownRecord?.Template ?? template), .05f, .012f, .71f, .06f);
            title.Font = GUIStyle.SubHeadingFont;
            title.AutoScaleHorizontal = true;
            RightLabel(panel, TextManager.Get("modulecategory.basic").Value, .77f, .012f, .18f, .06f);
            if (shownRecord != null)
            {
                var station = shownRecord;
                Label(panel, T(station.Active ? "active" : "building").Value, .05f, .10f, .9f, .07f).Font = GUIStyle.SubHeadingFont;
                Label(panel, route.OtherLocation(home).DisplayName.Value, .05f, .19f, .90f, .055f);
                Label(panel, station.Crew1 + " 路 " + station.Crew2, .05f, .26f, .9f, .11f);
                if (station.Active)
                {
                    Label(panel, T("benefit").Value, .05f, .40f, .9f, .07f).AutoScaleHorizontal = true;
                    Label(panel, T("upgrades").Value, .05f, .53f, .9f, .06f);
                    Label(panel, T("noupgrades").Value, .05f, .60f, .9f, .09f);
                }
                else Label(panel, T("oneshift").Value, .05f, .40f, .9f, .07f);
                return;
            }
            var heading = new GUIFrame(Box(panel, .045f, .09f, .91f, .052f), style: null)
                { Color = Color.DarkSlateGray * .65f, CanBeFocused = false };
            Label(heading, TextManager.Get("outpostbuilderui.modulerequirements").Value, .025f, 0, .95f, 1);
            void Row(float y, string caption, string value)
            {
                Label(panel, caption, .065f, y, .43f, .045f).AutoScaleHorizontal = true;
                RightLabel(panel, value, .50f, y, .435f, .045f);
            }
            Row(.15f, TextManager.Get("outpostbuilderui.timetobuild").Value, T("oneshift").Value);
            Row(.195f, T("buildcost").Value, T("marks").Value.Replace("[amount]", RelayDispatch.ConstructionCost.ToString("N0")));
            Row(.24f, TextManager.Get("research").Value, T("none").Value);
            DrawCostStrip(Box(panel, .045f, .298f, .91f, .085f));
            Label(panel, T("benefit").Value, .045f, .395f, .91f, .055f).AutoScaleHorizontal = true;
            if (route == null) { Label(panel, T("noroute").Value, .05f, .46f, .9f, .08f); return; }
            if (!RelayCampaign.CanBuild(home, route))
            {
                Label(panel, T("unavailable").Value, .05f, .46f, .9f, .1f);
                return;
            }
            var crewOptions = RelayDispatch.Crew(home).ToList();
            if (!crewOptions.Contains(first)) first = null;
            if (!crewOptions.Contains(second)) second = null;
            var build = new GUIButton(Box(panel, .05f, .72f, .9f, .075f), T("dispatch"));
            Picker(panel, .46f, "crew1", crewOptions, first, s => { first = s; build.Enabled = Ready(); });
            Picker(panel, .58f, "crew2", crewOptions, second, s => { second = s; build.Enabled = Ready(); });
            build.OnClicked = (_, _) =>
            {
                if (!Ready()) return false;
                RelayNetwork.Build(home.LocationIndex, route.OtherLocation(home).LocationIndex, template, first, second);
                return true;
            };
            bool Ready() => template != null && first != null && second != null && first != second;
            build.Enabled = Ready();
            Label(panel, !string.IsNullOrEmpty(feedback) ? feedback :
                crewOptions.Count < 2 ? T("nocrew").Value : "", .05f, .81f, .9f, .15f);
        }

        private static void RightLabel(GUIComponent parent, string text, float x, float y, float w, float h)
        {
            var label = Label(parent, text, x, y, w, h);
            label.TextAlignment = Alignment.CenterRight;
            label.AutoScaleHorizontal = true;
        }

        private static void DrawCostStrip(RectTransform rect)
        {
            rect.MaxSize = new Point(int.MaxValue, GUI.IntScale(50));
            var strip = new GUIFrame(rect, style: "InnerFrameDark") { CanBeFocused = false };
            var row = new GUIFrame(new RectTransform(new Vector2(.94f, .86f), strip.RectTransform, Anchor.CenterLeft,
                maxSize: new Point(GUI.IntScale(190), GUI.IntScale(32)))
                { AbsoluteOffset = new Point(GUI.IntScale(4), 0) }, style: null) { CanBeFocused = false };

            var material = ItemPrefab.Prefabs.Find(p => p.Identifier == "constructionmaterials".ToIdentifier());
            AddCost(0, T("material"), RelayDispatch.MaterialCost, item: material);
            AddCost(1, TextManager.Get("outpostbuilderuitooltip.food"), RelayDispatch.FoodCost, style: "FoodIcon");
            AddCost(2, TextManager.Get("outpostbuilderuitooltip.reactorfuel"), RelayDispatch.FuelCost, style: "NuclearFuelIcon");

            void AddCost(int column, LocalizedString name, int amount, ItemPrefab item = null, string style = null)
            {
                var cell = new GUIFrame(Box(row, column / 3f, 0, 1f / 3, 1), style: null) { ToolTip = name };
                var iconRect = Box(cell, 0, 0, .54f, 1);
                if (style != null)
                    new GUIImage(iconRect, style, GUIImage.ScalingMode.ScaleToFitSmallestExtent) { CanBeFocused = false };
                else if ((item?.InventoryIcon ?? item?.Sprite) is Sprite sprite)
                {
                    new GUIImage(iconRect, sprite, scaleToFit: true)
                    {
                        CanBeFocused = false, Color = item.InventoryIcon != null ? item.InventoryIconColor : item.SpriteColor
                    };
                }
                new GUITextBlock(Box(cell, .55f, 0, .45f, 1), "×" + amount, font: GUIStyle.SmallFont)
                    { CanBeFocused = false, Padding = Vector4.Zero, AutoScaleHorizontal = true };
            }
        }
    }
}
#endif

