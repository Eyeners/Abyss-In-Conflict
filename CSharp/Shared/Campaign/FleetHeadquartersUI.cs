#if CLIENT
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;

namespace AIC.Components
{
    internal sealed partial class FleetHeadquartersUI
    {
        private const string InstalledWeaponSelection = "\u0001installed";
        private static readonly ConditionalWeakTable<GUIDropDown, object> fittedDropDowns = new();
        private static readonly ConditionalWeakTable<ItemPrefab, Sprite> upgradeIcons = new();
        private enum Section { Command, Construction, Configuration, Contracts }
        private Section section;
        private static FleetHeadquartersUI window;
        private readonly Location port;
        private readonly GUIFrame frame;
        private readonly GUIMessageBox dialog;
        private GUIFrame fleetPanel, ordersPanel, content;
        private GUIListBox fleetList;
        private string selection, hireId;
        private int term = 4;
        private bool showingRefit;
        private int selectedMount = -1;
        private string selectedWeapon;
        private FleetUpgrade selectedUpgradeCategory = FleetUpgrade.Structure;
        private bool upgradeProjectMenuOpen;
        private bool weaponCatalogOpen;
        private bool weaponCatalogOutsideClickPending;
        private bool upgradeProjectOutsideClickPending;
        private GUIFrame weaponCatalogFrame;
        private GUIFrame upgradeProjectMenuFrame;
        private GUIFrame upgradeCategoryPanel;
        private Point weaponCatalogOpeningPosition;
        private bool hasWeaponCatalogOpeningPosition;
        private float weaponCatalogScroll;
        private bool dirty = true;
        private float refreshTimer;
        private string observedFeedback;
        private double feedbackVisibleUntil;
        private IReadOnlyList<LocationConnection> route = Array.Empty<LocationConnection>();
        private GUITextBlock fundsLine;

        private FleetHeadquartersUI(Location port, GUIFrame frame, GUIMessageBox dialog = null)
        {
            this.port = port;
            this.frame = frame;
            this.dialog = dialog;
        }

        internal static void Install(Harmony harmony)
        {
            InstallMap(harmony);
            harmony.Patch(AccessTools.Method(typeof(GUIDropDown), "OnClicked"),
                postfix: new HarmonyMethod(typeof(FleetHeadquartersUI), nameof(FitOpenedDropDown)));
            harmony.Patch(AccessTools.Method(typeof(GUI), nameof(GUI.TogglePauseMenu), Type.EmptyTypes),
                prefix: new HarmonyMethod(typeof(FleetHeadquartersUI), nameof(Escape)));
        }

        private static void FitOpenedDropDown(GUIDropDown __instance)
        {
            if (__instance.Dropped && fittedDropDowns.TryGetValue(__instance, out _)) FitDropDown(__instance);
        }

        private static bool Escape()
        {
            if (window?.dialog.Closed != false || GUIMessageBox.VisibleBox != window.dialog ||
                GUI.PauseMenuOpen || !PlayerInput.KeyHit(Keys.Escape)) return true;
            if (window.weaponCatalogOpen)
            {
                window.weaponCatalogOpen = false;
                window.weaponCatalogOutsideClickPending = false;
                window.weaponCatalogFrame?.Parent?.RemoveChild(window.weaponCatalogFrame);
                window.weaponCatalogFrame = null;
                window.selectedMount = -1;
                window.selectedWeapon = null;
                window.weaponCatalogScroll = 0;
                window.dirty = true;
            }
            else if (window.upgradeProjectMenuOpen)
            {
                window.upgradeProjectMenuOpen = false;
                window.upgradeProjectOutsideClickPending = false;
                window.upgradeProjectMenuFrame?.Parent?.RemoveChild(window.upgradeProjectMenuFrame);
                window.upgradeProjectMenuFrame = null;
            }
            else if (window.commandMenu != null) window.CloseMenu(); else Close();
            return false;
        }

        internal static void Open(Location port)
        {
            if (!FleetHeadquarters.Accessible(port)) return;
            if (window?.dialog.Closed == false && window.port == port) return;
            Close();
            var box = new GUIMessageBox("", "", Array.Empty<LocalizedString>(), relativeSize: Vector2.One, hideCloseButton: true);
            box.InnerFrame.Visible = false;
            var panel = new GUIFrame(new RectTransform(new Vector2(.97f, .92f), box.RectTransform, Anchor.Center), style: "UpgradeUIFrame");
            window = new FleetHeadquartersUI(port, panel, box);
            FleetNetwork.Refresh();
            RelayNetwork.Refresh();
            window.Show();
        }

        internal static void Close()
        {
            window?.CloseMenu();
            window?.dialog.Close();
            window = null;
        }

        internal static void Refresh()
        {
            if (window == null) return;
            window.observedFeedback = FleetHeadquarters.Feedback;
            window.feedbackVisibleUntil = string.IsNullOrEmpty(window.observedFeedback)
                ? 0 : Timing.TotalTime + 5.0;
            if (window.statusLine != null) window.statusLine.Text = window.observedFeedback;
            window.dirty = true;
        }

        private static LocalizedString T(string key) => TextManager.Get("aic.fleet.hq." + key);
        private static RectTransform Box(GUIComponent parent, float x, float y, float w, float h) =>
            new RectTransform(new Vector2(w, h), parent.RectTransform) { RelativeOffset = new Vector2(x, y) };
        private static GUITextBlock Label(GUIComponent p, LocalizedString s, float x, float y, float w, float h, bool heading = false)
            => new GUITextBlock(Box(p, x,y,w,h), s, font: heading ? GUIStyle.SubHeadingFont : GUIStyle.SmallFont, wrap:true)
            { Padding = Vector4.Zero, CanBeFocused = false, AutoScaleHorizontal = true };
        private static GUIDropDown DropDown(RectTransform rect, LocalizedString label, int itemCount)
        {
            var dropdown = new GUIDropDown(rect, label, elementCount: Math.Clamp(itemCount, 2, 10));
            fittedDropDowns.Add(dropdown, new object());
            return dropdown;
        }

        private static void FitDropDown(GUIDropDown dropdown)
        {
            var list = dropdown.ListBox;
            var rows = list.Content.Children;
            int count = rows.Count();
            if (count == 0) return;

            Rectangle canvas = GUI.Canvas.Rect;
            Rectangle button = dropdown.Button.Rect;
            int margin = GUI.IntScale(12f);
            float scaleY = Math.Max(.01f, list.RectTransform.Scale.Y);
            int desiredHeight = (int)MathF.Ceiling((list.Content.Rect.Height + list.Padding.Y + list.Padding.W) * scaleY);
            int desiredWidth = dropdown.Button.Rect.Width;
            foreach (GUIComponent child in rows)
            {
                if (child is not GUITextBlock text) continue;
                int padding = (int)MathF.Ceiling(text.Padding.X + text.Padding.Z);
                desiredWidth = Math.Max(desiredWidth, (int)MathF.Ceiling(text.TextSize.X) + padding + GUI.IntScale(18f));
                text.AutoScaleHorizontal = true;
                text.OverflowClip = true;
            }

            int maxWidth = Math.Max(1, canvas.Width - margin * 2);
            desiredWidth = Math.Min(desiredWidth, maxWidth);
            int below = Math.Max(0, canvas.Bottom - margin - button.Bottom);
            int above = Math.Max(0, button.Top - canvas.Top - margin);
            bool openAbove = desiredHeight > below && above > below;
            int availableHeight = Math.Max(1, openAbove ? above : below);
            int height = Math.Min(desiredHeight, availableHeight);

            var transform = list.RectTransform;
            transform.SetPosition(openAbove ? Anchor.TopLeft : Anchor.BottomLeft,
                openAbove ? Pivot.BottomLeft : Pivot.TopLeft);
            float scaleX = Math.Max(.01f, transform.Scale.X);
            transform.Resize(new Point(Math.Max(1, (int)MathF.Round(desiredWidth / scaleX)),
                Math.Max(1, (int)MathF.Round(height / scaleY))));
            list.UpdateDimensions();

            foreach (GUIComponent child in rows)
            {
                var row = child.RectTransform;
                float rowScaleX = Math.Max(.01f, row.Scale.X);
                float rowScaleY = Math.Max(.01f, row.Scale.Y);
                row.IsFixedSize = true;
                int rowWidth = Math.Max(1, (int)MathF.Round(list.Content.Rect.Width / rowScaleX));
                int fixedRowHeight = Math.Max(1, child.Rect.Height > 0
                    ? (int)MathF.Round(child.Rect.Height / rowScaleY)
                    : (int)MathF.Round(dropdown.Button.Rect.Height / rowScaleY));
                row.MinSize = new Point(0, fixedRowHeight);
                row.MaxSize = new Point(int.MaxValue, fixedRowHeight);
                row.Resize(new Point(rowWidth, fixedRowHeight));
            }
            list.UpdateScrollBarSize();

            Rectangle bounds = list.Rect;
            int offsetX = Math.Clamp(bounds.Left, canvas.Left + margin, canvas.Right - margin - bounds.Width) - bounds.Left;
            int offsetY = Math.Clamp(bounds.Top, canvas.Top + margin, canvas.Bottom - margin - bounds.Height) - bounds.Top;
            if (offsetX != 0 || offsetY != 0)
            {
                transform.Translate(new Point(offsetX, offsetY));
            }
        }

        private static GUIButton Button(GUIComponent p, LocalizedString s, float x, float y, float w, float h, Action onClick)
        {
            var button = new GUIButton(Box(p,x,y,w,h), s);
            button.OnClicked = (_,_) => { onClick(); return true; };
            button.TextBlock.AutoScaleHorizontal = true;
            return button;
        }

        private void Show()
        {
            CloseMenu();
            frame.ClearChildren();
            fundsLine = null;
            Label(frame, port.DisplayName + "  · " + T("title"), .018f,.012f,.55f,.05f,true);
            fundsLine = Label(frame, FundsSummary(), .57f,.012f,.30f,.05f);
            Button(frame, TextManager.Get("close"), .89f,.012f,.092f,.05f,Close);
            foreach (var tab in Enum.GetValues<Section>())
            {
                var button = new GUIButton(Box(frame,.015f+(int)tab*.166f,.079f,.164f,.048f),
                    T("section." + tab.ToString().ToLowerInvariant()), style:"GUITabButton");
                button.Selected = tab == section;
                button.TextBlock.AutoScaleHorizontal = true;
                button.OnClicked = (_,_) => { if(tab!=section) GoTo(tab); return true; };
            }
            content = new GUIFrame(Box(frame,.012f,.139f,.976f,.80f),style:null);
            statusLine = Label(frame,FleetHeadquarters.Feedback,.02f,.946f,.96f,.044f);
            new GUICustomComponent(Box(frame,0,0,0,0),onUpdate:(dt,_)=>UpdatePanels(dt)) { CanBeFocused=false };
            if (section == Section.Command)
            {
                fleetPanel = new GUIFrame(Box(content,0,0,.20f,1),style:"UpgradeUIFrame");
                var middle = new GUIFrame(Box(content,.204f,0,.57f,1),style:"UpgradeUIFrame");
                ordersPanel = new GUIFrame(Box(content,.778f,0,.222f,1),style:"UpgradeUIFrame");
                chart = new GUICustomComponent(Box(middle,.012f,.012f,.976f,.976f), DrawMap, UpdateMap) { CanBeFocused = true };
                if (!cameraInitialized) { centerOffset = -port.MapPosition; cameraInitialized = true; }
            }
            else
            {
                bool refitting = section == Section.Configuration && showingRefit;
                float leftWidth = refitting ? .22f : .34f;
                fleetPanel = new GUIFrame(Box(content,0,0,leftWidth,1),style:refitting ? null : "UpgradeUIFrame");
                ordersPanel = new GUIFrame(Box(content,leftWidth + .006f,0,.994f - leftWidth,1),style:"UpgradeUIFrame");
            }
            RedrawPanels();
        }

        private GUITextBlock statusLine;
        private LocalizedString FundsSummary()
        {
            int playerFunds = GameMain.GameSession?.Campaign?.Wallet?.Balance ?? 0;
            int stationFunds = FleetMarkets.PortWealthMarks(port, false);
            return T("playerfunds") + " " + Marks(playerFunds) + "   ·   " +
                T("stationfunds") + " " + Marks(stationFunds);
        }

        private void RefreshFundsSummary()
        {
            if (fundsLine != null) fundsLine.Text = FundsSummary();
        }

        private void GoTo(Section tab)
        {
            section = tab;
            fleetList = null;
            upgradeProjectMenuOpen = false;
            upgradeProjectOutsideClickPending = false;
            weaponCatalogOpen = false;
            weaponCatalogOutsideClickPending = false;
            selectedMount = -1;
            selectedWeapon = null;
            weaponCatalogScroll = 0;
            Show();
        }

        private bool Mine(FleetRecord s) => s != null && (s.PlayerOwned || FleetCommandContracts.BelongsTo(s,port));
        private FleetRecord Selected => selection == null ? null : FleetCampaign.Find(selection);
        private void Choose(FleetRecord ship)
        {
            if (ship != null && !Mine(ship)) return;
            if (ship?.Id != selection)
            {
                selectedMount = -1;
                selectedWeapon = null;
                weaponCatalogOpen = false;
            }
            selection = ship?.Id;
            CloseMenu();
            RedrawPanels();
        }

        private void RedrawPanels()
        {
            dirty = false;
            var selected = Selected;
            if (selected == null || !Mine(selected)) { selection = null; selected = null; CloseMenu(); }
            statusLine.Text = feedbackVisibleUntil > Timing.TotalTime ? FleetHeadquarters.Feedback : "";
            bool trading = selected is { PlayerOwned: true, Merchant: true };
            SetChartRoute(section == Section.Command && !trading &&
                selected is { Mode: FleetMode.Command, Order: not FleetOrder.None } ? selected : null);
            float scroll = fleetList?.BarScroll ?? 0;
            fleetPanel.ClearChildren();
            ordersPanel.ClearChildren();
            weaponCatalogFrame?.Parent?.RemoveChild(weaponCatalogFrame);
            weaponCatalogFrame = null;
            upgradeProjectMenuFrame?.Parent?.RemoveChild(upgradeProjectMenuFrame);
            upgradeProjectMenuFrame = null;
            if (section == Section.Construction) { Construction(scroll); return; }
            if (section == Section.Contracts) { Contracts(scroll); return; }
            if (section == Section.Configuration && showingRefit)
            {
                if (selected == null)
                {
                    Label(fleetPanel,T("upgrades"),.06f,.025f,.87f,.055f,true);
                    Label(ordersPanel,T("selectship"),.06f,.04f,.88f,.09f);
                    Button(ordersPanel,T("operations"),.06f,.82f,.88f,.065f,() => { showingRefit = false; Show(); });
                    return;
                }
                Refit(selected);
                return;
            }
            Label(fleetPanel,T("fleets"),.06f,.025f,.87f,.055f,true);
            fleetList = new GUIListBox(Box(fleetPanel,.035f,.09f,.93f,.83f),style:"GUIListBoxNoBorder");
            foreach (var ship in FleetCampaign.Ships.Where(Mine).OrderBy(s => s.Name))
            {
                var row = new GUIFrame(new RectTransform(new Vector2(1f,0f), fleetList.Content.RectTransform,
                    minSize:new Point(0,GUI.IntScale(64)), maxSize:new Point(int.MaxValue,GUI.IntScale(64))),style:"ListBoxElement")
                    { UserData = ship.Id };
                if (FleetMap.ShipIcon is Sprite icon)
                    new GUIImage(Box(row,.02f,.22f,.13f,.54f),icon,scaleToFit:true)
                    { Color = FleetMap.ShipColor(ship), CanBeFocused = false };
                Label(row,FleetMap.FleetName(ship),.18f,.06f,.79f,.43f);
                Label(row,FleetMap.ModelName(ship.Model),.18f,.53f,.79f,.36f);
            }
            if (selection != null) fleetList.Select(selection, GUIListBox.Force.Yes, GUIListBox.AutoScroll.Disabled);
            fleetList.BarScroll = scroll;
            fleetList.OnSelected = (_,data) =>
            {
                if (data is string id) Choose(id == selection ? null : FleetCampaign.Find(id));
                return true;
            };
            if (selected == null) { Label(ordersPanel,T("selectship"),.06f,.025f,.88f,.09f); return; }
            if (section == Section.Configuration) { ShipDetails(selected); return; }
            CommandDetails(selected, trading);
        }

        private void CommandDetails(FleetRecord ship, bool trading)
        {
            var accent = new Color(143, 204, 184);
            void Detail(LocalizedString caption, LocalizedString value, float y)
            {
                Label(ordersPanel, caption, .06f, y, .31f, .052f).TextColor = accent;
                var field = Label(ordersPanel, value, .38f, y, .56f, .052f);
                field.TextAlignment = Alignment.CenterRight;
                field.Wrap = false;
                field.AutoScaleHorizontal = true;
            }
            Label(ordersPanel, FleetMap.FleetName(ship), .06f,.026f,.88f,.055f,true);
            Label(ordersPanel, FleetMap.ModelName(ship.Model), .06f,.083f,.88f,.042f).TextColor = accent;
            DrawCatalogDivider(ordersPanel,.06f,.145f,.88f);

            // Use plain location names here: the mission tooltip contains rich-text control codes.
            var here = RelayCampaign.At(ship.Port >= 0 ? ship.Port : ship.From);
            var next = RelayCampaign.At(ship.To);
            string Name(Location site) => FleetCampaign.VisibleOnMap(site) ? site.DisplayName.Value : "—";
            Label(ordersPanel, ship.Label, .06f,.16f,.88f,.052f,true).AutoScaleVertical = true;
            Label(ordersPanel, ship.Port >= 0 ? Name(here) : Name(here) + "  →  " + Name(next),
                .06f,.217f,.88f,.053f).AutoScaleVertical = true;
            if (ship.Port < 0 && ship.Duration > 0)
                new GUIProgressBar(Box(ordersPanel,.06f,.281f,.88f,.022f),
                    Math.Clamp(1f - ship.Remaining/(float)ship.Duration,0f,1f),accent) { CanBeFocused = false };
            if (ship.Remaining > 0)
                Label(ordersPanel,TextManager.GetWithVariable("aic.fleet.statusshifts","[count]",ship.Remaining.ToString()),
                    .06f,.309f,.88f,.043f);
            DrawCatalogDivider(ordersPanel,.06f,.37f,.88f);
            if (!trading)
            {
                Detail(T("mode"), T("mode." + ship.Mode), .385f);
                Detail(T("command.order"), T("order." + ship.Order), .446f);
                string target = ship.Order switch
                {
                    FleetOrder.Follow or FleetOrder.Assist => FleetCampaign.Find(ship.OrderShip)?.Name,
                    FleetOrder.Intercept => raidTarget == null ? null : raidTarget.Name.Value + NativeFleetDamage.Contact(raidTarget),
                    FleetOrder.PatrolRelay or FleetOrder.RepairBeacon => TextManager.Get("aic.relay.beacon").Value,
                    FleetOrder.None => null,
                    _ => Name(RelayCampaign.At(ship.OrderLocation))
                };
                if (!string.IsNullOrEmpty(target)) Detail(T("command.target"), target, .507f);
            }
            else
            {
                var region = RelayCampaign.Map.Locations.FirstOrDefault(l =>
                    l.Biome?.Identifier.Value == ship.TradeBiome)?.Biome;
                Detail(T("biome"), region?.DisplayName ?? "—", .385f);
                Label(ordersPanel,T("cargousage").Value.Replace("[used]",ship.Occupied.ToString())
                    .Replace("[capacity]",ship.Capacity.ToString()),.06f,.446f,.88f,.052f);
            }
            Detail(T("funds"), Marks(ship.Wallet), .568f);
            DrawCatalogDivider(ordersPanel,.06f,.642f,.88f);
            Label(ordersPanel, Readiness(ship), .06f,.651f,.88f,.055f).AutoScaleVertical = true;
            string report = ContractReport(ship);
            if (ship.BattleRounds > 0 && ship.Dispatch == null)
                report = BattleReport(ship) + (report.Length > 0 ? "\n" + report : "");
            if (report.Length > 0)
                Label(ordersPanel, report, .06f, .707f, .88f, .084f).AutoScaleVertical = true;
            if (!trading && (ship.Order != FleetOrder.None || ship.Dispatch != null))
                Button(ordersPanel,T("cancelorder"),.06f,.802f,.88f,.063f,
                    () => Send("order",ship.Id,FleetOrder.None.ToString()));
            Button(ordersPanel,T("section.configuration"),.06f,.884f,.88f,.068f,()=>GoTo(Section.Configuration));
        }

        internal static string BattleReport(FleetRecord ship)
        {
            string report = T("battlereport").Value.Replace("[rounds]", ship.BattleRounds.ToString())
                .Replace("[outcome]", T("battle." + ship.BattleOutcome).Value);
            if (ship.BattleSalvage.Count == 0) return report;
            var crates = ship.BattleSalvage.Select(pair =>
                (ItemPrefab.Prefabs.TryGet(pair.Key.ToIdentifier(), out var item) ? item.Name.Value : pair.Key) + " ×" + pair.Value);
            return report + "\n" + T("battle.salvage").Value.Replace("[items]", string.Join(" · ", crates));
        }

        private static string Readiness(FleetRecord ship) => T("readiness").Value
            .Replace("[strength]", FleetCommandContracts.Strength(ship).ToString())
            .Replace("[condition]", ship.Condition.ToString())
            .Replace("[crew]", FleetPersonnel.Survivors(ship).Count().ToString());

        private static LocalizedString Marks(int n) =>
            TextManager.GetWithVariable("aic.relay.marks","[amount]",n.ToString("N0"));

        private void ShipDetails(FleetRecord ship)
        {
            Label(ordersPanel,FleetMap.FleetName(ship),.06f,.025f,.58f,.06f,true);
            Button(ordersPanel,T(showingRefit ? "operations" : "armament"),.66f,.028f,.29f,.055f,() =>
            {
                showingRefit = !showingRefit;
                if (!showingRefit)
                {
                    weaponCatalogOpen = false;
                    selectedMount = -1;
                    selectedWeapon = null;
                }
                Show();
            });
            if (showingRefit) { Refit(ship); return; }
            string position = RelayCampaign.At(ship.Port >= 0 ? ship.Port : ship.To)?.DisplayName.Value ?? "";
            var hull = FleetModels.Resolve(ship);
            LocalizedString design = FleetMap.ModelName(ship.Model);
            if (hull != null) design += "  · " + HullClass(FleetModels.ClassFor(ship),hull.Tier);
            Label(ordersPanel,design,.06f,.092f,.88f,.052f);
            Label(ordersPanel,position + "  · " + ship.Label,.06f,.15f,.88f,.045f);
            bool hired = FleetCommandContracts.Hired(ship);
            if (hired)
            {
                Label(ordersPanel,T("contract").Value.Replace("[n]",ship.ContractShifts.ToString()),.06f,.20f,.42f,.045f);
                Button(ordersPanel,T("renew"),.51f,.20f,.43f,.045f,
                    () => Send("renew", ship.Id, location: 4)).Enabled = ship.ContractHome == port.LocationIndex && RelayCampaign.Owns(port);
            }
            else
            {
                Label(ordersPanel,T("cargousage").Value.Replace("[used]",ship.Occupied.ToString())
                    .Replace("[capacity]",ship.Capacity.ToString()),.51f,.20f,.43f,.045f);
            }
            if (ship.PlayerOwned && ship.Merchant)
            {
                Label(ordersPanel,T("biome"),.06f,.264f,.88f,.045f);
                var biomes = RelayCampaign.Map.Locations.Where(l =>
                    FleetCampaign.VisibleOnMap(l) && FleetCampaign.SafePort(l) && l.Biome is { IsEndBiome:false })
                    .Select(l=>l.Biome).Distinct().ToList();
                var regions = DropDown(Box(ordersPanel,.05f,.315f,.90f,.058f),T("biome"),biomes.Count);
                foreach (var biome in biomes)
                    regions.AddItem(biome.DisplayName,biome.Identifier.Value);
                if (!string.IsNullOrEmpty(ship.TradeBiome)) regions.SelectItem(ship.TradeBiome);
                regions.OnSelected = (_, data) => { if(data is string id && id!=ship.TradeBiome) Send("biome",ship.Id,id); return true; };
                Label(ordersPanel, T("merchantreserve"), .06f,.40f,.88f,.10f);
            }
            else
            {
                Label(ordersPanel,T("mode"),.06f,.264f,.88f,.045f);
                var availableModes = Enum.GetValues<FleetMode>().Where(mode =>
                    mode != FleetMode.Explore || ship.PlayerOwned && !ship.Merchant).ToList();
                var modes = DropDown(Box(ordersPanel,.05f,.315f,.90f,.058f), T("mode"), availableModes.Count);
                foreach (var mode in availableModes)
                    modes.AddItem(T("mode." + mode.ToString().ToLowerInvariant()),mode);
                modes.SelectItem(ship.Mode);
                modes.OnSelected = (_,data) => { if(data is FleetMode m && m != ship.Mode) Send("mode",ship.Id,m.ToString()); return true; };
                Label(ordersPanel,T("order." + ship.Order.ToString().ToLowerInvariant()),.06f,.545f,.88f,.047f);
                if (ship.Order != FleetOrder.None)
                    Button(ordersPanel,T("cancelorder"),.05f,.606f,.90f,.051f,() => Send("order",ship.Id,FleetOrder.None.ToString()));
            }
            Label(ordersPanel,T("funds") + "  " + Marks(ship.Wallet),.06f,.70f,.88f,.047f);
            bool atPort = ship.PlayerOwned && ship.Port == port.LocationIndex;
            Button(ordersPanel,T("fund"),.05f,.77f,.435f,.056f,()=>Send("fund",ship.Id)).Enabled = atPort;
            Button(ordersPanel,T("withdraw"),.515f,.77f,.435f,.056f,()=>Send("withdraw",ship.Id)).Enabled = atPort && ship.Wallet>=1000;
            Label(ordersPanel, Readiness(ship), .06f, .875f, .88f, .06f);
        }

        private void Send(string action,string fleet="",string value="",int location=-1,int other=-1,string target="")
        {
            CloseMenu();
            FleetHeadquarters.Send(port,action,fleet,value,location,other,target);
            dirty = true;
        }
    }
}
#endif
