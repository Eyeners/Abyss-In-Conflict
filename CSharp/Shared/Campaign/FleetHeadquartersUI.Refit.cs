#if CLIENT
using System;
using System.Linq;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    internal sealed partial class FleetHeadquartersUI
    {
        private static LocalizedString WeaponName(string id) =>
            ItemPrefab.Prefabs.TryGet(id.ToIdentifier(), out var prefab) ? prefab.Name : id;

        private static void DrawCatalogDivider(GUIComponent parent, float x, float y, float width)
        {
            new GUICustomComponent(Box(parent, x, y, width, .0025f), (batch, component) =>
                GUI.DrawRectangle(batch, component.Rect, new Color(73, 105, 98, 220), true))
            { CanBeFocused = false };
        }

        private static void PlainText(GUIComponent parent, LocalizedString text, float x, float y,
            float width, float height, GUIFont font, Color color, Alignment alignment = Alignment.CenterLeft,
            bool wrap = false)
        {
            new GUICustomComponent(Box(parent, x, y, width, height), (batch, component) =>
            {
                string value = text.Value;
                Rectangle rect = component.Rect;
                if (wrap) value = font.WrapText(value, rect.Width);
                Vector2 measured = font.MeasureString(value);
                float textX = alignment == Alignment.CenterRight ? rect.Right - measured.X : rect.Left;
                float lineHeight = font.MeasureString("M").Y;
                float textY = wrap ? rect.Top : rect.Top + (rect.Height - lineHeight) * .5f;
                GUI.DrawString(batch, new Vector2(textX, textY), value, color, font: font);
            }) { CanBeFocused = false };
        }

        private static Sprite UpgradeSprite(ItemPrefab prefab)
        {
            if (prefab?.ConfigElement.GetChildElement("UpgradePreviewSprite") == null) return null;
            return upgradeIcons.GetValue(prefab, item => new Sprite(item.ConfigElement.GetChildElement("UpgradePreviewSprite")));
        }

        private static LocalizedString FiringTip(string weapon, FleetRecord ship, bool armed = true)
        {
            if (!armed) return T("fire.empty");
            var volley = FleetCombat.Profile(weapon, 1, 0);
            int loading = 0;
            var shots = new int[4];
            for (int round = 0; round < shots.Length; round++)
            {
                var profile = FleetCombat.Profile(weapon, round + 1, 0);
                shots[round] = FleetCombat.Shots(weapon, profile.Shots, round + 1,
                    ship.Damage[FleetSystem.Mechanical], ref loading, ship.MechanicalUpgrade);
            }

            double chance = weapon == FleetCombat.Cutter ? 1 : Math.Clamp(volley.Chance + .04 * ship.StabilizedMountUpgrade, .05, .99);
            double output = FleetCombat.PreviewEfficiency(ship);
            string damage = string.Join(" + ", Enumerable.Repeat(
                Math.Round(volley.Damage * output, 1).ToString("0.#"), volley.Segments));
            string summary = T("fire.profile").Value.Replace("[shots]", string.Join(" / ", shots))
                .Replace("[chance]", (chance * 100).ToString("0.#")).Replace("[damage]", damage);
            LocalizedString detail = weapon switch
            {
                "coilgun" or "doublecoilgun" => T("fire.smooth"),
                "chaingun" => T("fire.burst"),
                "flakcannon" => T("fire.fragments"),
                "railgun" => T("fire.rail"),
                FleetCombat.Cutter => T("fire.cutter").Value.Replace("[hull]", (2 * volley.Damage * output).ToString("0.#")),
                "pulselaser" => T("fire.laser").Value.Replace("[levels]", string.Join(" / ",
                    Enumerable.Range(0, 4).Select(grade => (FleetCombat.Profile(weapon, 1, grade).Damage * output).ToString("0.#"))))
                    .Replace("[risk]", FleetCombat.PulseCasualtyPercent.ToString()),
                _ => T("fire.fallback")
            };
            return summary + "\n" + detail;
        }

        private void Refit(FleetRecord ship)
        {
            fleetPanel.ClearChildren();
            ordersPanel.ClearChildren();
            weaponCatalogFrame?.Parent?.RemoveChild(weaponCatalogFrame);
            weaponCatalogFrame = null;
            upgradeProjectMenuFrame?.Parent?.RemoveChild(upgradeProjectMenuFrame);
            upgradeProjectMenuFrame = null;
            Label(fleetPanel, T("upgrades"), .05f, .025f, .90f, .06f, true);
            Label(ordersPanel, FleetMap.FleetName(ship), .035f, .025f, .68f, .06f, true);
            Button(ordersPanel, T("operations"), .76f, .025f, .20f, .055f, () =>
            {
                showingRefit = false;
                upgradeProjectMenuOpen = false;
                upgradeProjectOutsideClickPending = false;
                weaponCatalogOpen = false;
                weaponCatalogOutsideClickPending = false;
                selectedMount = -1;
                selectedWeapon = null;
                weaponCatalogScroll = 0;
                Show();
            });

            DrawHullAndSystems(ship);
            UpgradeChoices(ship);
            if (weaponCatalogOpen && selectedMount >= 0) DrawWeaponCatalog(ship);
        }

        private void UpgradeChoices(FleetRecord ship)
        {
            FleetUpgrade[] categories =
            {
                FleetUpgrade.Structure, FleetUpgrade.Electrical,
                FleetUpgrade.Propulsion, FleetUpgrade.Mechanical
            };
            const float rowHeight = .116f, spacing = .128f;
            upgradeCategoryPanel = new GUIFrame(Box(fleetPanel,0f,.106f,1f,
                spacing*(categories.Length-1)+rowHeight), style:null) { CanBeFocused = false };
            var indicators = GUIStyle.GetComponentStyle("UpgradeIndicator")?.ChildStyles;
            GUIButton active = null;
            for (int i = 0; i < categories.Length; i++)
            {
                var category = categories[i];
                // Keep the caption and indicators outside the button's inherited selection state.
                var card = new GUIFrame(Box(fleetPanel,0f,.106f+i*spacing,1f,rowHeight),style:"UpgradeUIFrame");
                var row = new GUIButton(Box(card,0,0,1,1),style:null);
                bool selected = upgradeProjectMenuOpen && category == selectedUpgradeCategory;
                new GUICustomComponent(Box(card,0,0,1,1), (batch, area) =>
                {
                    if (selected || GUI.IsMouseOn(row))
                        GUIStyle.UIGlow.Draw(batch, area.Rect, Color.White * (selected ? .82f : .32f),
                            Microsoft.Xna.Framework.Graphics.SpriteEffects.None);
                }) { CanBeFocused = false };
                Label(card,T("upgrade.category." + FleetUpgrades.CategoryKey(category)),.075f,.15f,.85f,.55f,true);
                var projects = FleetUpgrades.Projects(category);
                for (int j = 0; j < projects.Length; j++)
                {
                    int level = FleetUpgrades.Level(ship,projects[j]);
                    string state = level == 0 ? "Off" : level >= FleetUpgrades.MaxLevel ? "On" : "Dim";
                    var dot = new GUIImage(Box(card,.955f-(projects.Length-j)*.054f,.706f,.048f,.185f),
                        "UpgradeIndicator",true) { CanBeFocused = false };
                    if (indicators != null && indicators.TryGetValue(("UpgradeIndicator"+state).ToIdentifier(), out var style))
                    {
                        dot.ApplyStyle(style);
                        // UpgradeIndicatorOff has a sprite but no color of its own.
                        dot.Color = dot.HoverColor = dot.SelectedColor = Color.White;
                    }
                }
                if (selected) active = row;
                row.OnClicked = (_,_) =>
                {
                    upgradeProjectOutsideClickPending = false;
                    upgradeProjectMenuOpen = !upgradeProjectMenuOpen || selectedUpgradeCategory != category;
                    selectedUpgradeCategory = category;
                    weaponCatalogOpen = weaponCatalogOutsideClickPending = false;
                    selectedMount = -1;
                    RedrawPanels();
                    return true;
                };
            }
            if (active != null) DrawUpgradeProjects(ship,active);
        }

        private static Sprite ProjectIcon(FleetUpgradeProject project)
        {
            string id = project switch
            {
                FleetUpgradeProject.ReinforcedHull => "increasewallhealth",
                FleetUpgradeProject.CompartmentalizedBulkheads => "decreasedeteriorationspeed",
                FleetUpgradeProject.AuxiliaryReactor => "increasereactoroutput",
                FleetUpgradeProject.CircuitBreakers => "increaseovervoltageresistance",
                FleetUpgradeProject.ManeuveringThrusters => "increaseenginemaxforce",
                FleetUpgradeProject.EmergencyThrusters => "increasesupercapacitorrechargespeed",
                FleetUpgradeProject.RapidCycling => "increasefabricationspeed",
                FleetUpgradeProject.StabilizedMounts => "turretincreaserotationlowskill",
                _ => ""
            };
            return UpgradePrefab.Find(id.ToIdentifier())?.Sprite;
        }

        private void DrawUpgradeProjects(FleetRecord ship, GUIButton selectedCategoryButton)
        {
            Rectangle canvas = GUI.Canvas.Rect;
            Rectangle row = selectedCategoryButton.Rect;
            Rectangle parent = dialog.RectTransform.Rect;
            int margin = GUI.IntScale(8);
            int x = row.Right + margin;
            int width = Math.Min(GUI.IntScale(620), Math.Max(1,canvas.Right-x-margin));
            var projects = FleetUpgrades.Projects(selectedUpgradeCategory);
            int rowHeight = Math.Max(GUI.IntScale(175), (int)(GUIStyle.SmallFont.MeasureString("Mg").Y * 9.5f));
            int height = Math.Min(canvas.Height - margin*2, rowHeight*projects.Length + GUI.IntScale(64));
            int y = Math.Clamp(row.Top,canvas.Top+margin,canvas.Bottom-margin-height);
            var transform = new RectTransform(new Point(width,height),dialog.RectTransform,Anchor.TopLeft,Pivot.TopLeft)
            {
                IsFixedSize = true, ScreenSpaceOffset = new Point(x-parent.Left,y-parent.Top)
            };
            upgradeProjectMenuFrame = new GUIFrame(transform,style:"UpgradeUIFrame");
            var list = new GUIListBox(Box(upgradeProjectMenuFrame,.035f,.048f,.93f,.904f))
            { Spacing = GUI.IntScale(2), AutoHideScrollBar = true };
            bool docked = ship.PlayerOwned && ship.Port == port.LocationIndex;
            foreach (var project in projects)
            {
                string key = "upgrade.project." + FleetUpgrades.ProjectKey(project);
                int level = FleetUpgrades.Level(ship,project);
                bool maxed = level >= FleetUpgrades.MaxLevel;
                int price = FleetUpgrades.Price(project,level);
                var card = new GUIFrame(new RectTransform(new Vector2(1f,0f),list.Content.RectTransform,
                    minSize:new Point(0,rowHeight),maxSize:new Point(int.MaxValue,rowHeight)),style:"ListBoxElement")
                    { UserData = project, ToolTip = docked ? "" : T("refitport") };
                if (ProjectIcon(project) is Sprite sprite)
                    new GUIImage(Box(card,.025f,.125f,.13f,.42f),sprite,scaleToFit:true) { CanBeFocused=false };
                Label(card,T(key),.19f,.02f,.785f,.18f,true);
                Label(card,T(key+".description"),.19f,.20f,.785f,.215f).AutoScaleVertical = true;
                var effect = Label(card,T(key+".effect"),.19f,.415f,.785f,.20f);
                effect.AutoScaleVertical = true;
                effect.TextColor = new Color(144,202,185);
                var levelText = Label(card,$"{level} / {FleetUpgrades.MaxLevel}",.02f,.628f,.145f,.16f);
                levelText.TextAlignment = Alignment.Center;
                new GUIProgressBar(Box(card,.19f,.66f,.77f,.085f),level/(float)FleetUpgrades.MaxLevel,GUIStyle.Orange)
                    { CanBeFocused = false };
                var cost = Label(card,maxed ? T("upgrade.maxlevel") : Marks(price),.18f,.765f,.605f,.19f);
                cost.TextAlignment = Alignment.CenterRight;
                cost.TextColor = maxed ? new Color(144,202,185) : GUIStyle.Orange;
                var buy = new GUIButton(Box(card,.805f,.719f,.16f,.268f),"",style:"UpgradeBuyButton")
                {
                    Enabled = docked && !maxed,
                    ToolTip = maxed ? T("upgrade.maxlevel") : !docked ? T("refitport") : T("upgrade.install")
                };
                buy.OnClicked = (_,_) =>
                {
                    if (!docked || maxed) return false;
                    upgradeProjectOutsideClickPending = false;
                    Send("upgrade",ship.Id,project.ToString(),other:price);
                    return true;
                };
            }
            list.RecalculateChildren();
            list.UpdateScrollBarSize();
        }

        private void DrawWeaponCatalog(FleetRecord ship)
        {
            var slot = FleetArmament.Slots(ship).FirstOrDefault(candidate => candidate.Id == selectedMount);
            if (slot == null) { weaponCatalogOpen = false; return; }
            var options = FleetArmament.Options(ship, slot.Id, port);
            if (selectedWeapon != InstalledWeaponSelection && !options.Any(option => option.Weapon == selectedWeapon))
                selectedWeapon = InstalledWeaponSelection;
            var selected = options.FirstOrDefault(option => option.Weapon == selectedWeapon);
            float listScroll = weaponCatalogScroll;

            Rectangle canvas = GUI.Canvas.Rect;
            var parent = dialog.RectTransform;
            Rectangle parentBounds = parent.Rect;
            Rectangle mapBounds = ordersPanel.Rect;
            const float hullX = .08f, hullY = .27f, hullWidth = .84f, hullHeight = .47f;
            float relativeX = hullX + hullWidth * (.10f + slot.X * .80f);
            float relativeY = hullY + hullHeight * (.22f + slot.Y * .56f);
            int anchorX = (int)(mapBounds.Left + mapBounds.Width * relativeX);
            int anchorY = (int)(mapBounds.Top + mapBounds.Height * relativeY);
            int margin = GUI.IntScale(10f);
            int width = Math.Min(GUI.IntScale(470f), Math.Max(1, canvas.Width - margin * 2));
            int height = Math.Min(GUI.IntScale(630f), Math.Max(1, canvas.Height - margin * 2));
            int x = anchorX + GUI.IntScale(24f);
            int y = anchorY - GUI.IntScale(35f);
            if (x + width > canvas.Right - margin) x = anchorX - width - GUI.IntScale(24f);
            int insetX = Math.Min(margin, Math.Max(0, (canvas.Width - width) / 2));
            int insetY = Math.Min(margin, Math.Max(0, (canvas.Height - height) / 2));
            x = Math.Clamp(x, canvas.Left + insetX, canvas.Right - insetX - width);
            y = Math.Clamp(y, canvas.Top + insetY, canvas.Bottom - insetY - height);
            var popupTransform = new RectTransform(new Point(width, height), parent, Anchor.TopLeft, Pivot.TopLeft)
            {
                IsFixedSize = true,
                ScreenSpaceOffset = new Point(x - parentBounds.Left, y - parentBounds.Top)
            };
            weaponCatalogFrame = new GUIFrame(popupTransform, style: "UpgradeUIFrame");
            var inner = new GUIFrame(Box(weaponCatalogFrame, .018f, .018f, .964f, .964f), style: "InnerFrameDark");
            PlainText(inner,
                T("catalog.title") + "  |  #" + slot.Id + "  |  " + WeaponName(slot.Weapon),
                .035f, .018f, .80f, .065f, GUIStyle.SubHeadingFont,
                new Color(228, 217, 167), wrap: true);
            Button(inner, TextManager.Get("close"), .86f, .018f, .105f, .06f, () =>
            {
                weaponCatalogOutsideClickPending = false;
                weaponCatalogOpen = false;
                selectedMount = -1;
                selectedWeapon = null;
                weaponCatalogScroll = 0;
                RedrawPanels();
            });

            var weaponList = new GUIListBox(Box(inner, .025f, .095f, .95f, .86f), style: "GUIListBoxNoBorder")
                { Spacing = GUI.IntScale(4) };
            AddWeaponCard(weaponList, slot.Weapon, 0, true, InstalledWeaponSelection, ship, slot.Armed,
                selectedWeapon == InstalledWeaponSelection, slot, selected, ship.PlayerOwned && ship.Port == port.LocationIndex);
            foreach (var option in options)
                AddWeaponCard(weaponList, option.Weapon, option.Price, false, option.Weapon, ship, true,
                    selectedWeapon == option.Weapon, slot, selected, ship.PlayerOwned && ship.Port == port.LocationIndex);
            weaponList.RecalculateChildren();
            weaponList.UpdateScrollBarSize();
            weaponList.BarScroll = listScroll;
            if (selected != null) weaponList.Select(selectedWeapon, GUIListBox.Force.Yes, GUIListBox.AutoScroll.Disabled);
            else weaponList.Select(InstalledWeaponSelection, GUIListBox.Force.Yes, GUIListBox.AutoScroll.Disabled);
            weaponList.OnSelected = (_, data) =>
            {
                if (data is string weapon && weapon != selectedWeapon)
                {
                    weaponCatalogOutsideClickPending = false;
                    weaponCatalogScroll = weaponList.BarScroll;
                    selectedWeapon = weapon;
                    weaponCatalogOpen = true;
                    RedrawPanels();
                }
                return true;
            };
            if (selected == null && !slot.Swappable)
                PlainText(inner, T("mount.fixed"), .045f, .96f, .91f, .03f,
                    GUIStyle.SmallFont, new Color(228, 217, 167));
        }

        private void AddWeaponCard(GUIListBox list, string weapon, int price, bool installed,
            string selection, FleetRecord ship, bool armed, bool expanded, FleetArmament.Slot slot,
            FleetArmament.Option selectedOption, bool docked)
        {
            // The entire row is a single button so hover/press highlight covers the whole block.
            // All child elements have CanBeFocused=false so they cannot intercept clicks.
            int rowH = GUI.IntScale(expanded ? (installed ? 250 : 330) : 150);
            var row = new GUIButton(new RectTransform(new Vector2(1f, 0f), list.Content.RectTransform,
                minSize: new Point(0, rowH), maxSize: new Point(int.MaxValue, rowH)),
                "", style: "ListBoxElement")
            {
                UserData = selection,
                Selected = expanded,
                GlowOnSelect = false,
                SelectedColor = new Color(101, 135, 121, 150),
                CanBeFocused = true
            };
            row.TextBlock.Visible = false;
            row.OnClicked = (_, _) => true; // selection driven by OnSelected on the list

            // Place the weapon icon at the upper left of the entry.
            ItemPrefab prefab = null;
            if (ItemPrefab.Prefabs.TryGet(weapon.ToIdentifier(), out prefab) &&
                UpgradeSprite(prefab) is Sprite icon)
                new GUIImage(Box(row, .025f, .045f, .13f, .22f), icon, scaleToFit: true)
                { Color = GUIStyle.Green, CanBeFocused = false };

            // Keep the name and price on the top row.
            PlainText(row,
                WeaponName(weapon),
                .19f, .035f, .47f, .095f, GUIStyle.SubHeadingFont,
                new Color(228, 217, 167));

            // Show the item price or installed state.
            PlainText(row,
                installed ? T("installed") : Marks(price),
                .69f, .035f, .27f, .095f, GUIStyle.SmallFont,
                installed ? GUIStyle.Green : GUIStyle.Orange, Alignment.CenterRight);

            bool showSimulation = expanded;

            // Show the item description for each weapon.
            if (prefab != null)
                PlainText(row,
                    prefab.Description,
                    .19f, .15f, .77f, expanded ? .25f : .73f, GUIStyle.SmallFont,
                    new Color(228, 217, 167), wrap: true);

            // Expand the selected entry with combat simulation details.
            if (!showSimulation)
            {
                DrawCatalogDivider(row, .025f, .965f, .95f);
                return;
            }

            DrawCatalogDivider(row, .19f, .44f, .77f);
            PlainText(row,
                FiringTip(weapon, ship, armed),
                .19f, .48f, .77f, .22f, GUIStyle.SmallFont,
                new Color(228, 217, 167), wrap: true);
            DrawCatalogDivider(row, .19f, .73f, .77f);

            // Offer installation for the selected replacement.
            if (!installed && selectedOption != null && selectedOption.Weapon == weapon)
            {
                int before = FleetCombat.PreviewStrength(ship);
                int after  = FleetCombat.PreviewStrength(ship, slot.Id, weapon);
                string cmp = T("refitstrength").Value
                    .Replace("[before]", before.ToString())
                    .Replace("[after]",  after.ToString());
                PlainText(row, cmp, .19f, .75f, .76f, .07f,
                    GUIStyle.SmallFont, new Color(200, 200, 160));

                var install = new GUIButton(Box(row, .19f, .84f, .77f, .12f),
                    T("install"),
                    style: "GUITabButton")
                {
                    CanBeFocused = true,
                    Enabled = docked
                };
                install.TextBlock.Font = GUIStyle.SmallFont;
                install.TextBlock.AutoScaleHorizontal = true;
                install.OnClicked = (_, _) =>
                {
                    weaponCatalogOutsideClickPending = false;
                    weaponCatalogOpen = false;
                    weaponCatalogScroll = 0;
                    Send("refit", ship.Id, weapon, slot.Id, other: price, target: slot.Weapon);
                    return true;
                };
            }
            if (!installed) DrawCatalogDivider(row, .025f, .965f, .95f);
        }
        private void DrawHullAndSystems(FleetRecord ship)
        {
            void SystemStatus(FleetSystem system, float x, float y)
            {
                float health = ship.Damage.PreciseHealth(system);
                Label(ordersPanel, TextManager.Get("aic.fleet.damage." + system) + "   " + health.ToString("0.#") + "/" + FleetDamage.MaxHealth,
                    x, y, .44f, .045f);
                var color = ship.Damage[system] switch
                {
                    1 => new Color(244, 223, 152), 2 => new Color(224, 167, 35),
                    3 => new Color(246, 76, 66), _ => new Color(130, 195, 176)
                };
                new GUICustomComponent(Box(ordersPanel, x, y + .05f, .44f, .014f), (batch, bar) =>
                {
                    var rect = bar.Rect;
                    GUI.DrawRectangle(batch, rect, new Color(36, 52, 50), true);
                    rect.Width = (int)Math.Round(rect.Width * health / FleetDamage.MaxHealth);
                    if (rect.Width > 0) GUI.DrawRectangle(batch, rect, color, true);
                }) { CanBeFocused = false };
            }

            SystemStatus(FleetSystem.Structure, .04f, .12f);
            SystemStatus(FleetSystem.Electrical, .52f, .12f);
            SystemStatus(FleetSystem.Mechanical, .04f, .82f);
            SystemStatus(FleetSystem.Propulsion, .52f, .82f);

            const float hullX = .08f, hullY = .27f, hullWidth = .84f, hullHeight = .47f;
            new GUICustomComponent(Box(ordersPanel, hullX, hullY, hullWidth, hullHeight), (batch, component) =>
            {
                var rect = component.Rect;
                Vector2 Point(float x, float y) => new(rect.Left + rect.Width * x, rect.Top + rect.Height * y);
                var outline = new[]
                {
                    Point(.03f,.50f), Point(.09f,.31f), Point(.23f,.22f), Point(.77f,.22f),
                    Point(.91f,.32f), Point(.98f,.50f), Point(.91f,.68f), Point(.77f,.78f),
                    Point(.23f,.78f), Point(.09f,.69f), Point(.03f,.50f)
                };
                var hullColor = new Color(85, 163, 151, 235);
                for (int i = 1; i < outline.Length; i++) GUI.DrawLine(batch, outline[i - 1], outline[i], hullColor, width: 3);
                GUI.DrawLine(batch, Point(.15f,.50f), Point(.85f,.50f), new Color(52, 112, 109, 220), width: 1);
                foreach (float x in new[] { .24f, .39f, .53f, .67f, .79f })
                {
                    GUI.DrawLine(batch, Point(x,.28f), Point(x,.48f), new Color(52, 112, 109, 190), width: 1);
                    GUI.DrawLine(batch, Point(x,.52f), Point(x,.75f), new Color(52, 112, 109, 190), width: 1);
                }
                Vector2 equipment = Point(.42f,.44f);
                GUI.DrawRectangle(batch, new Rectangle((int)equipment.X, (int)equipment.Y,
                    (int)(rect.Width * .17f), (int)(rect.Height * .12f)), new Color(52, 112, 109, 180), isFilled: false);
            }) { CanBeFocused = false };

            var slots = FleetArmament.Slots(ship);

            foreach (var slot in slots)
            {
                float x = hullX + hullWidth * (.10f + slot.X * .80f);
                float y = hullY + hullHeight * (.22f + slot.Y * .56f);
                string hardpointId = slot.Group == "largeturret" ? "largeturrethardpoint" : "turrethardpoint";
                Sprite markerIcon = null;
                if (ItemPrefab.Prefabs.TryGet(slot.Weapon.ToIdentifier(), out var installedWeapon))
                    markerIcon = UpgradeSprite(installedWeapon);
                if (markerIcon == null && ItemPrefab.Prefabs.TryGet(hardpointId.ToIdentifier(), out var hardpoint))
                    markerIcon = UpgradeSprite(hardpoint);
                if (markerIcon != null)
                    new GUIImage(Box(ordersPanel, x - .027f, y - .032f, .054f, .064f), markerIcon, scaleToFit: true)
                    { Color = selectedMount == slot.Id ? new Color(255, 214, 72) : GUIStyle.Green, CanBeFocused = false };
                var hit = new GUIButton(Box(ordersPanel, x - .025f, y - .045f, .050f, .090f), style: null)
                {
                    ToolTip = "#" + slot.Id + "  |  " + WeaponName(slot.Weapon)
                };
                hit.OnClicked = (_, _) =>
                {
                    upgradeProjectMenuOpen = upgradeProjectOutsideClickPending = false;
                    selectedMount = slot.Id;
                    selectedWeapon = InstalledWeaponSelection;
                    weaponCatalogScroll = 0;
                    weaponCatalogOpeningPosition = PlayerInput.MousePosition.ToPoint();
                    hasWeaponCatalogOpeningPosition = true;
                    weaponCatalogOutsideClickPending = false;
                    weaponCatalogOpen = true;
                    RedrawPanels();
                    return true;
                };
            }

            if (slots.Count == 0)
                Label(ordersPanel, T("nomounts"), .31f, .485f, .38f, .055f);

        }
    }
}
#endif








