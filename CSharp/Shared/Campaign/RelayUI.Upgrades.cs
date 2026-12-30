#if CLIENT
using System;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    internal sealed partial class RelayUI
    {
        private GUIListBox upgradeList;
        private LocationConnection upgradeRoute;
        private RelayUpgrade selectedUpgrade;
        private bool requestedUpgrade;

        private static LocalizedString UpgradeText(RelayUpgrade type, bool description = false)
            => T("upgrade." + type.ToString().ToLowerInvariant() + (description ? ".description" : ""));

        private static string Benefits(RelayUpgrade type) => T(type == RelayUpgrade.Armed ? "benefit.armed" : "benefit").Value
            .Replace("[speed]", RelayUpgrades.Speed(type).ToString())
            .Replace("[toll]", RelayUpgrades.Toll(type).ToString("N0"));

        private static void Divider(GUIComponent parent, float y)
        {
            var rect = Box(parent, .035f, y, .93f, .002f);
            rect.MinSize = new Point(0, Math.Max(1, GUI.IntScale(1)));
            new GUIFrame(rect, style: "HorizontalLine") { CanBeFocused = false };
        }

        private static GUITextBlock Heading(GUIComponent panel, string text, float y, float height)
        {
            var heading = Label(panel, text, .045f, y, .91f, height);
            heading.Font = GUIStyle.SubHeadingFont;
            heading.AutoScaleHorizontal = true;
            return heading;
        }

        private static string ResidentName(string name)
        {
            if (string.IsNullOrEmpty(name)) return "";
            // Crew selection keys include the entity ID to distinguish residents with the same name.
            int suffix = name.LastIndexOf(" (#", StringComparison.Ordinal);
            return suffix >= 0 && name.EndsWith(")", StringComparison.Ordinal) &&
                ushort.TryParse(name.Substring(suffix + 3, name.Length - suffix - 4), out _)
                ? name.Substring(0, suffix) : name;
        }

        private void DrawStation(GUIFrame panel, RelayRecord station)
        {
            string name = T("stationtitle").Value.Replace("[home]", home.DisplayName.Value)
                .Replace("[neighbor]", route.OtherLocation(home).DisplayName.Value);
            Heading(panel, name, .018f, .065f).ToolTip = name;
            string type = T("layouttype").Value.Replace("[layout]", StationName(station.Template).ToUpperInvariant());
            Label(panel, type + " 路 " + UpgradeText(station.Upgrade).Value, .045f, .089f, .91f, .046f)
                .AutoScaleHorizontal = true;
            Divider(panel, .149f);

            Heading(panel, T(station.Active ? "active" : "building").Value, .161f, .055f);
            Label(panel, station.Active ? Benefits(station.Upgrade) : T("oneshift").Value,
                .045f, .224f, .91f, .050f).AutoScaleHorizontal = true;
            bool hasModule = station.Active && station.Upgrade != RelayUpgrade.Basic;
            if (hasModule)
                Label(panel, UpgradeText(station.Upgrade, description: true).Value, .045f, .281f, .91f, .09f)
                    .AutoScaleVertical = true;
            float bottom = hasModule ? .387f : .292f;
            Divider(panel, bottom);
            Heading(panel, T("garrison").Value, bottom + .015f, .055f);
            var roster = new GUIFrame(Box(panel, .045f, bottom + .083f, .91f, .126f), style: "InnerFrameDark");
            Label(roster, ResidentName(station.Crew1), .03f, 0, .94f, .48f).AutoScaleHorizontal = true;
            Divider(roster, .50f);
            Label(roster, ResidentName(station.Crew2), .03f, .52f, .94f, .48f).AutoScaleHorizontal = true;
        }

        private void DrawUpgradeCatalog(RelayRecord station)
        {
            bool sameRoute = upgradeRoute == route;
            float scroll = sameRoute ? upgradeList?.BarScroll ?? 0f : 0f;
            if (!sameRoute)
            {
                selectedUpgrade = station.Upgrade == RelayUpgrade.Basic ? RelayUpgrade.Fishery : station.Upgrade;
                requestedUpgrade = false;
            }
            upgradeRoute = route;
            var panel = new GUIFrame(Box(frame, 0, 0, .235f, 1), style: "UpgradeUIFrame");
            var inner = new GUIFrame(Box(panel, .025f, .012f, .95f, .976f), style: "InnerFrameDark");
            Heading(inner, T("upgrades").Value, .013f, .055f);
            Divider(inner, .075f);
            var list = new GUIListBox(Box(inner, .018f, .086f, .964f, .575f), style: "GUIListBoxNoBorder")
                { Spacing = GUI.IntScale(5) };
            upgradeList = list;
            string price = T("marks").Value.Replace("[amount]", RelayUpgrades.Cost.ToString("N0"));
            foreach (RelayUpgrade type in Enum.GetValues(typeof(RelayUpgrade)))
            {
                if (type == RelayUpgrade.Basic) continue;
                string title = UpgradeText(type).Value;
                var card = CatalogCard(list, type, title);
                // Leave the left image area free for the module's future sprite.
                var caption = Label(card, title, .46f, .09f, .51f, .24f);
                caption.Font = GUIStyle.SubHeadingFont;
                caption.AutoScaleHorizontal = true;
                var cost = Label(card, T("buildcost").Value, .46f, .39f, .51f, .14f);
                cost.TextColor = GUIStyle.Orange;
                Label(card, price, .46f, .55f, .51f, .15f).AutoScaleHorizontal = true;
                if (type == station.Upgrade)
                    Label(card, T("installed").Value, .46f, .76f, .51f, .15f);
            }
            list.Select(selectedUpgrade, GUIListBox.Force.Yes, GUIListBox.AutoScroll.Disabled);
            list.RecalculateChildren();
            list.UpdateScrollBarSize();
            list.BarScroll = scroll;
            Divider(inner, .670f);
            var details = new GUIFrame(Box(inner, .028f, .677f, .944f, .315f), style: null);
            void ShowDetails()
            {
                details.ClearChildren();
                var choice = selectedUpgrade;
                Heading(details, UpgradeText(choice).Value, .005f, .14f);
                Label(details, UpgradeText(choice, description: true).Value, .045f, .16f, .91f, .26f)
                    .AutoScaleVertical = true;
                Label(details, Benefits(choice), .045f, .44f, .91f, .12f).AutoScaleHorizontal = true;
                bool installed = station.Upgrade == choice;
                string text = installed ? T("installed").Value :
                    T(station.Upgrade == RelayUpgrade.Basic ? "buildupgrade" : "replaceupgrade").Value
                        .Replace("[module]", UpgradeText(station.Upgrade).Value).Replace("[cost]", price);
                var build = new GUIButton(Box(details, .04f, .60f, .92f, .19f), text);
                build.TextBlock.AutoScaleHorizontal = true;
                build.Enabled = !installed && home.LocationIndex == station.Home;
                build.OnClicked = (_, _) =>
                {
                    requestedUpgrade = true;
                    build.Enabled = false;
                    RelayNetwork.Upgrade(station.Home, station.Other, choice);
                    Redraw();
                    return true;
                };
                if (requestedUpgrade && !string.IsNullOrEmpty(feedback))
                    Label(details, feedback, .045f, .81f, .91f, .17f).AutoScaleHorizontal = true;
                else if (station.Home != home.LocationIndex)
                    Label(details, T("upgradeathome").Value, .045f, .81f, .91f, .17f);
            }
            list.OnSelected = (_, data) =>
            {
                if (data is not RelayUpgrade type) return false;
                selectedUpgrade = type;
                requestedUpgrade = false;
                ShowDetails();
                return true;
            };
            ShowDetails();
        }
    }
}
#endif

