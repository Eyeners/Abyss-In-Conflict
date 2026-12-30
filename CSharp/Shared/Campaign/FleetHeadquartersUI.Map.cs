#if CLIENT
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace AIC.Components
{
    internal sealed partial class FleetHeadquartersUI
    {
        private readonly record struct MapTarget(Vector2 Point, float Radius, int Port = -1, int Other = -1,
            string Ship = null, string Wreck = null, SubmarineEncounterMission NativeFleet = null);
        private static readonly MethodInfo cloneMap = AccessTools.Method(typeof(object), "MemberwiseClone");
        private static readonly AccessTools.FieldRef<Map,float> mapZoom = AccessTools.FieldRefAccess<Map,float>("zoom");
        private static readonly AccessTools.FieldRef<Map,Vector2> indicator =
            AccessTools.FieldRefAccess<Map,Vector2>("currLocationIndicatorPos");
        private static readonly AccessTools.FieldRef<Map,Location> selectedPort =
            AccessTools.FieldRefAccess<Map,Location>("<SelectedLocation>k__BackingField");
        private static readonly AccessTools.FieldRef<Map,Location> hoveredPort =
            AccessTools.FieldRefAccess<Map,Location>("<HighlightedLocation>k__BackingField");
        private static FleetHeadquartersUI drawing;
        internal static bool DrawingMap => drawing != null;
        private Map chartMap, source;
        private GUICustomComponent chart;
        private GUIFrame commandMenu;
        private readonly List<MapTarget> targets = new();
        private Vector2 centerOffset, pressedAt;
        private float zoom = 1f;
        private bool cameraInitialized, dragging, pressed;

        private static void InstallMap(Harmony harmony)
        {
            harmony.Patch(AccessTools.Method(typeof(Map), "ClampDrawOffset"),
                prefix: new HarmonyMethod(typeof(FleetHeadquartersUI), nameof(ClampChartDrawOffset)));
            harmony.Patch(AccessTools.Method(typeof(Map),"DrawConnection"),prefix:
                new HarmonyMethod(typeof(FleetHeadquartersUI),nameof(ColorOrderRoute)),transpiler:
                new HarmonyMethod(typeof(FleetHeadquartersUI),nameof(FilterTooltipDestination)));
            harmony.Patch(AccessTools.Method(typeof(Map), "DrawDecorativeHUD"), transpiler:
                new HarmonyMethod(typeof(FleetHeadquartersUI), nameof(ReplaceChartGlobe)));
            harmony.Patch(AccessTools.Method(typeof(Map), "Draw"), prefix:
                new HarmonyMethod(typeof(FleetHeadquartersUI), nameof(PrepareChartInput)));
        }

        private static void PrepareChartInput(Map __instance)
        {
            if (drawing?.chartMap != __instance) return;
            var mouse = PlayerInput.MousePosition;
            if (drawing.chart.Rect.Contains(mouse) && GUI.MouseOn is GUIComponent hovered &&
                !hovered.Rect.Contains(mouse)) GUI.MouseOn = drawing.chart;
        }

        private static bool ClampChartDrawOffset(Map __instance, Vector2 drawOffset, ref Vector2 __result)
        {
            if (drawing?.chartMap != __instance) return true;
            // Offset is the negative map-space camera center. Let any point reach the center,
            // even when the panel is taller than the map at the current scale.
            __result = new Vector2(MathHelper.Clamp(drawOffset.X, -__instance.Width, 0f),
                MathHelper.Clamp(drawOffset.Y, -__instance.Height, 0f));
            return false;
        }

        private static IEnumerable<CodeInstruction> ReplaceChartGlobe(IEnumerable<CodeInstruction> instructions)
        {
            var draw = AccessTools.Method(typeof(SpriteSheet), nameof(SpriteSheet.Draw), new[]
            {
                typeof(ISpriteBatch), typeof(int), typeof(Vector2), typeof(Color), typeof(Vector2),
                typeof(float), typeof(Vector2), typeof(SpriteEffects), typeof(float?)
            });
            var replacement = AccessTools.Method(typeof(FleetHeadquartersUI), nameof(DrawChartGlobe));
            foreach (var instruction in instructions)
            {
                if (instruction.Calls(draw))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = replacement;
                }
                yield return instruction;
            }
        }

        private static void DrawChartGlobe(SpriteSheet sheet, ISpriteBatch batch, int frame, Vector2 position,
            Color color, Vector2 origin, float rotation, Vector2 scale, SpriteEffects effects, float? depth)
        {
            if (drawing == null) sheet.Draw(batch, frame, position, color, origin, rotation, scale, effects, depth);
        }

        private static IEnumerable<CodeInstruction> FilterTooltipDestination(IEnumerable<CodeInstruction> instructions)
        {
            var getter = AccessTools.PropertyGetter(typeof(Mission),nameof(Mission.Destination));
            var visible = AccessTools.Method(typeof(FleetHeadquartersUI),nameof(TooltipDestination));
            foreach (var instruction in instructions)
            {
                if (instruction.Calls(getter))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = visible;
                }
                yield return instruction;
            }
        }

        private static Location TooltipDestination(Mission mission)
        {
            var destination = mission.Destination;
            return DrawingMap && mission is SubmarineEncounterMission && !FleetCampaign.VisibleOnMap(destination) ? null : destination;
        }

        internal static Map CampaignMapFor(Map map) => drawing?.chartMap == map ? drawing.source : map;

        private LocationConnection terminalLane;
        private Location approach;
        private SubmarineEncounterMission raidTarget;
        private string targetId;
        private FleetOrder chartOrder;

        private void SetChartRoute(FleetRecord ship)
        {
            route = Array.Empty<LocationConnection>();
            terminalLane = null;
            raidTarget = null;
            chartOrder = ship?.Order ?? FleetOrder.None;
            targetId = ship?.OrderShip;
            if (ship == null) return;
            var path = FleetCampaign.OrderRoute(ship);
            if (ship.Dispatch?.Service == StationService.Beacon) chartOrder = FleetOrder.RepairBeacon;
            switch (chartOrder)
            {
                case FleetOrder.Intercept:
                    raidTarget = NativeFleetDamage.TargetRaid(RelayCampaign.Map, targetId);
                    if (raidTarget != null)
                        terminalLane = raidTarget.Locations[0].GetConnection(raidTarget.Locations[1]);
                    break;
                case FleetOrder.Follow:
                case FleetOrder.Assist:
                    if (FleetCampaign.Find(targetId) is { Port: < 0 } other)
                        terminalLane = RelayCampaign.At(other.From)?.GetConnection(RelayCampaign.At(other.To));
                    break;
                case FleetOrder.Salvage when string.IsNullOrEmpty(targetId): break; // Returning to port.
                case FleetOrder.Salvage:
                case FleetOrder.PatrolRelay:
                case FleetOrder.RepairBeacon:
                    terminalLane = RelayCampaign.At(ship.OrderLocation)?.GetConnection(RelayCampaign.At(ship.OrderOther));
                    break;
            }
            if (terminalLane == null) { route = path; return; }

            // Stop at the first entry into the target lane, even if the simulation
            // plans to cross it and head back. Only preceding legs get full tint.
            // An in-transit ship finishes its current leg before following the displayed route.
            // OrderRoute starts at To, so use that endpoint when checking route continuity.
            approach = RelayCampaign.At(ship.Port >= 0 ? ship.Port : ship.To);
            var full = new List<LocationConnection>();
            foreach (var lane in path)
            {
                if (lane == terminalLane || lane == null || approach == null) break;
                full.Add(lane);
                approach = lane.OtherLocation(approach);
            }
            route = full;
            if (approach != terminalLane.Locations[0] && approach != terminalLane.Locations[1]) terminalLane = null;
        }

        // Use the actual animated marker position, including icon spacing and camera offset.
        internal static void DrawLastLeg(SpriteBatch batch, LocationConnection lane, Rectangle view,
            Vector2 offset, float scale, Vector2 marker, string id = null, Mission mission = null)
        {
            var ui = drawing;
            if (ui == null || lane != ui.terminalLane) return;
            if (mission != null ? mission != ui.raidTarget :
                id != null ? id != ui.targetId :
                ui.chartOrder is not (FleetOrder.PatrolRelay or FleetOrder.RepairBeacon)) return;
            void Stroke(Vector2 a, Vector2 b)
            {
                float length = Vector2.Distance(a,b);
                if (length < 1f) return;
                var dir = (b-a)/length;
                float gap = Math.Max(4f, 8f * scale);
                for (float d = 0; d < length; d += gap)
                    GUI.DrawLine(batch, a + dir*d, a + dir*Math.Min(d + gap*.75f, length),
                        GUIStyle.Orange, width: Math.Max(1, (int)MathF.Round(2f*scale)));
            }
            if (FleetMap.SailingMarker(ui.Selected, lane, view, offset, scale) is Vector2 own)
            {
                // Both markers are already on this lane. Do not lead back to either port.
                float distance = Vector2.Distance(own, marker);
                if (distance > 18f * scale)
                {
                    var unit = (marker - own) * (scale / distance);
                    Stroke(own + unit*11f, marker - unit*7f);
                }
                return;
            }
            var segments = lane.CrackSegments;
            if (segments.Count == 0) return;
            var center = view.Center.ToVector2();
            Vector2 Screen(Vector2 p) => center + (offset + p) * scale;
            bool reverse = Vector2.DistanceSquared(segments[0][0], ui.approach.MapPosition) >
                Vector2.DistanceSquared(segments[^1][1], ui.approach.MapPosition);
            int trim = segments.Count > 2 ? 1 : 0;
            int count = segments.Count - trim * 2;
            Vector2 PointAt(int i)
            {
                int index = i == count ? i - 1 : i;
                var pair = segments[reverse ? segments.Count - 1 - trim - index : trim + index];
                return Screen(pair[(i == count) != reverse ? 1 : 0]);
            }
            float best = float.MaxValue;
            int stop = 0;
            Vector2 foot = default;
            for (int i = 0; i < count; i++)
            {
                var point = ProjectToSegment(PointAt(i), PointAt(i+1), marker);
                float distance = Vector2.DistanceSquared(point, marker);
                if (distance < best) { best = distance; stop = i; foot = point; }
            }
            for (int i = 0; i < stop; i++) Stroke(PointAt(i), PointAt(i+1));
            Stroke(PointAt(stop), foot);
            float separation = MathF.Sqrt(best);
            if (separation > 7f * scale)
                Stroke(foot, marker + (foot-marker)*(7f*scale/separation));
        }

        private static Vector2 ProjectToSegment(Vector2 a, Vector2 b, Vector2 marker)
        {
            var delta = b - a;
            float lengthSquared = delta.LengthSquared();
            if (lengthSquared < .001f) return a;
            return a + delta * Math.Clamp(Vector2.Dot(marker - a, delta) / lengthSquared, 0f, 1f);
        }

        internal static void DrawCurrentLeg(SpriteBatch batch, LocationConnection lane, Rectangle view,
            Vector2 offset, float scale)
        {
            var ui = drawing;
            var ship = ui?.Selected;
            if (ship == null || ship.Port >= 0 ||
                RelayCampaign.At(ship.From)?.GetConnection(RelayCampaign.At(ship.To)) != lane || lane == ui.terminalLane ||
                FleetMap.SailingMarker(ship, lane, view, offset, scale) is not Vector2 marker) return;

            var segments = lane.CrackSegments;
            int trim = segments.Count > 2 ? 1 : 0;
            int count = segments.Count - trim * 2;
            if (count <= 0) return;

            var from = RelayCampaign.At(ship.From);
            if (from == null) return;
            bool reverse = Vector2.DistanceSquared(segments[0][0], from.MapPosition) >
                Vector2.DistanceSquared(segments[^1][1], from.MapPosition);
            Vector2 center = view.Center.ToVector2();
            Vector2 PointAt(int i)
            {
                int index = i == count ? i - 1 : i;
                var pair = segments[reverse ? segments.Count - 1 - trim - index : trim + index];
                bool useEnd = (i == count) != reverse;
                return center + (offset + pair[useEnd ? 1 : 0]) * scale;
            }
            void Stroke(Vector2 a, Vector2 b)
            {
                float length = Vector2.Distance(a, b);
                if (length < 1f) return;
                var direction = (b - a) / length;
                float gap = Math.Max(4f, 8f * scale);
                for (float distance = 0f; distance < length; distance += gap)
                    GUI.DrawLine(batch, a + direction * distance,
                        a + direction * Math.Min(distance + gap * .75f, length),
                        GUIStyle.Orange, width: Math.Max(1, (int)MathF.Round(2f * scale)));
            }

            float best = float.MaxValue;
            int stop = 0;
            Vector2 foot = default;
            for (int i = 0; i < count; i++)
            {
                Vector2 point = ProjectToSegment(PointAt(i), PointAt(i + 1), marker);
                float distance = Vector2.DistanceSquared(point, marker);
                if (distance < best) { best = distance; stop = i; foot = point; }
            }

            float separation = MathF.Sqrt(best);
            if (separation > 7f * scale)
            {
                var direction = (foot - marker) / separation;
                Stroke(marker + direction * Math.Max(0f, separation - 7f * scale), foot);
            }
            Stroke(foot, PointAt(stop + 1));
            for (int i = stop + 1; i < count; i++) Stroke(PointAt(i), PointAt(i + 1));
        }

        private static void ColorOrderRoute(LocationConnection connection, ref Color? overrideColor)
        {
            if (drawing != null && drawing.route.Contains(connection))
                overrideColor = GUIStyle.Orange;
        }

        private void DrawMap(SpriteBatch batch, GUICustomComponent component)
        {
            var campaign = GameMain.GameSession?.Campaign;
            if (campaign?.Map == null) return;
            // Native Update also picks player destinations and advances mission markers. Give this
            // read-only viewer its own camera while sharing live locations, routes and fog tiles.
            if (source != campaign.Map)
            {
                source = campaign.Map;
                chartMap = (Map)cloneMap.Invoke(source,null);
                selectedPort(chartMap) = null;
                hoveredPort(chartMap) = null;
            }
            if (campaign.GetCurrentDisplayLocation() is Location display) indicator(chartMap) = display.MapPosition;
            mapZoom(chartMap) = zoom * GUI.Scale;
            chartMap.DrawOffset = centerOffset;
            targets.Clear();
            drawing = this;
            try
            {
                chartMap.Draw(campaign,batch,component);
                centerOffset = chartMap.DrawOffset;
            }
            finally { drawing = null; }
        }

        internal static void DrawnPort(Location port, Vector2 position, float scale)
        {
            if (drawing == null || !drawing.chart.Rect.Contains(position)) return;
            drawing.targets.Add(new MapTarget(position,Math.Max(9,17*scale),port.LocationIndex));
        }

        internal static void DrawnBeacon(SpriteBatch batch, LocationConnection lane, Rectangle area, Vector2 offset, float scale)
        {
            if (drawing == null || lane.LevelData == null ||
                !(lane.LevelData.HasBeaconStation || RelayCampaign.Find(lane)?.Active == true)) return;
            var segments = lane.CrackSegments;
            if (segments.Count == 0) return;
            int inset = segments.Count > 2 ? 1 : 0;
            Vector2 start = segments[inset][0], end = segments[segments.Count-1-inset][1];
            Vector2 direction = end-start;
            if (direction.LengthSquared() < .0001f) return;
            direction.Normalize();
            Vector2 icon = area.Center.ToVector2() + (offset + (start+end)*.5f)*scale
                - direction*((int)(28f*scale)*(lane.IconCount-1)*.5f);
            DrawLastLeg(batch, lane, area, offset, scale, icon);
            if (area.Contains(icon))
                drawing.targets.Add(new MapTarget(icon,Math.Max(8,14*scale),lane.Locations[0].LocationIndex,lane.Locations[1].LocationIndex));
        }

        internal static void DrawnWreck(FleetWreck wreck, Vector2 position, float scale, LocationConnection route)
        {
            if (drawing == null || route == null || !drawing.chart.Rect.Contains(position)) return;
            drawing.targets.Add(new MapTarget(position,Math.Max(8,12*scale),route.Locations[0].LocationIndex,
                route.Locations[1].LocationIndex,Wreck:wreck.Id));
        }

        internal static void DrawnShip(SpriteBatch batch, FleetRecord ship, Vector2 position, float scale)
        {
            if (drawing == null || !drawing.chart.Rect.Contains(position)) return;
            drawing.targets.Add(new MapTarget(position,Math.Max(8,11*scale),Ship:ship.Id));
            if (drawing.selection != ship.Id) return;
            var ring = drawing.source.GenerationParams.SelectedLocationIndicator;
            ring?.Draw(batch,position,GUIStyle.Orange,0f,30f*scale/ring.size.X);
        }

        internal static void DrawnNativeFleet(SubmarineEncounterMission mission, Vector2 point, float scale)
        {
            // Called only for mission icons in a connection drawn by the native map, inside its viewport.
            if (drawing == null || mission.Completed || mission.Failed || mission.Expired ||
                mission.Locations.Length < 2 || mission.Locations[1] == null) return;
            var sprite = mission.Prefab.MapIcon ?? drawing.source.GenerationParams.MissionIcon;
            if (sprite == null) return;
            float radius = Math.Max(GUI.IntScale(12f), sprite.SourceRect.Width*mission.Prefab.MapIconScale*scale);
            // Intercept orders identify this mission by its destination endpoint. Registering both
            // endpoints at the same animated icon position made Nearest() always choose [0] on a tie.
            drawing.targets.Add(new MapTarget(point, radius, mission.Locations[1].LocationIndex, NativeFleet: mission));
        }

        private MapTarget? Nearest(Vector2 mouse, bool issuingOrder)
        {
            MapTarget? best = null;
            float distance = float.PositiveInfinity;
            foreach (var target in targets)
            {
                if (issuingOrder && target.Ship == selection) continue;
                float d = Vector2.DistanceSquared(target.Point,mouse);
                if (d > target.Radius*target.Radius) continue;
                if (d >= distance) continue;
                best = target;
                distance = d;
            }
            return best;
        }

        private void UpdatePanels(float dt)
        {
            string feedback = FleetHeadquarters.Feedback;
            if (feedback != observedFeedback)
            {
                observedFeedback = feedback;
                feedbackVisibleUntil = string.IsNullOrEmpty(feedback) ? 0 : Timing.TotalTime + 5.0;
                if (statusLine != null) statusLine.Text = feedback;
            }
            else if (feedbackVisibleUntil > 0 && Timing.TotalTime >= feedbackVisibleUntil)
            {
                feedbackVisibleUntil = 0;
                if (statusLine != null) statusLine.Text = "";
            }

            if (weaponCatalogOutsideClickPending)
            {
                weaponCatalogOutsideClickPending = false;
                weaponCatalogOpen = false;
                weaponCatalogFrame?.Parent?.RemoveChild(weaponCatalogFrame);
                weaponCatalogFrame = null;
            }
            if (upgradeProjectOutsideClickPending)
            {
                upgradeProjectOutsideClickPending = false;
                upgradeProjectMenuOpen = false;
                upgradeProjectMenuFrame?.Parent?.RemoveChild(upgradeProjectMenuFrame);
                upgradeProjectMenuFrame = null;
            }
            if (PlayerInput.PrimaryMouseButtonClicked())
            {
                Point mouse = PlayerInput.MousePosition.ToPoint();
                if (weaponCatalogOpen && weaponCatalogFrame != null && !weaponCatalogFrame.Rect.Contains(mouse))
                {
                    if (hasWeaponCatalogOpeningPosition && mouse == weaponCatalogOpeningPosition)
                        hasWeaponCatalogOpeningPosition = false;
                    else weaponCatalogOutsideClickPending = true;
                }
                if (upgradeProjectMenuOpen && upgradeProjectMenuFrame != null &&
                    !upgradeProjectMenuFrame.Rect.Contains(mouse) &&
                    (upgradeCategoryPanel == null || !upgradeCategoryPanel.Rect.Contains(mouse)))
                {
                    upgradeProjectOutsideClickPending = true;
                }
            }
            if (dirty || (refreshTimer-=dt) <= 0f)
            {
                refreshTimer = .75f;
                RefreshFundsSummary();
                if (!FleetHeadquarters.Accessible(port))
                {
                    if (window == this) Close();
                    return;
                }
                string state = StateKey();
                if (dirty || state != previousState)
                {
                    previousState = state;
                    RedrawPanels();
                    if (boardPort != null) OpenStationBoard(Selected, boardPort, postingList?.BarScroll ?? 0);
                }
            }
        }

        private void UpdateMap(float dt, GUICustomComponent component)
        {
            if (RelayCampaign.Map == null) return;
            if (commandMenu != null)
            {
                // Context menus are children of the modal window. Recover if a refresh detached one.
                if (dialog == null || dialog.Closed || commandMenu.RectTransform.Parent != dialog.RectTransform)
                    CloseMenu();
                else if (commandMenu.Rect.Contains(PlayerInput.MousePosition))
                {
                    pressed = dragging = false;
                    return;
                }
                else if (PlayerInput.PrimaryMouseButtonClicked() || PlayerInput.SecondaryMouseButtonClicked())
                    CloseMenu();
                else
                {
                    pressed = dragging = false;
                    return;
                }
            }
            if (component.Rect.Contains(PlayerInput.MousePosition) &&
                PlayerInput.SecondaryMouseButtonClicked() &&
                Selected is FleetRecord rightClickShip &&
                Nearest(PlayerInput.MousePosition, true) is MapTarget rightClickTarget)
            {
                OpenCommands(rightClickShip, rightClickTarget);
                pressed = dragging = false;
                return;
            }
            if (!component.Rect.Contains(PlayerInput.MousePosition) || GUI.MouseOn != component && !pressed)
            { pressed = dragging = false; return; }
            float newZoom = Math.Clamp(zoom+PlayerInput.ScrollWheelSpeed/500f,
                Math.Min(.65f, RelayCampaign.Map.GenerationParams.MinZoom),
                Math.Max(2.5f, RelayCampaign.Map.GenerationParams.MaxZoom));
            if (newZoom != zoom)
            {
                var mouseOffset = PlayerInput.MousePosition - component.Rect.Center.ToVector2();
                centerOffset += mouseOffset*(1f/newZoom-1f/zoom)/GUI.Scale;
                zoom = newZoom;
            }
            if (PlayerInput.PrimaryMouseButtonDown()) { pressed = true; dragging = false; pressedAt = PlayerInput.MousePosition; }
            if (pressed && PlayerInput.PrimaryMouseButtonHeld() && Vector2.DistanceSquared(pressedAt,PlayerInput.MousePosition)>16)
                dragging = true;
            if (dragging || PlayerInput.MidButtonHeld()) centerOffset += PlayerInput.MouseSpeed / (zoom*GUI.Scale);
            if (PlayerInput.PrimaryMouseButtonClicked())
            {
                if (!dragging)
                {
                    var hit = Nearest(PlayerInput.MousePosition, false);
                    if (hit?.Ship is string shipId && FleetCampaign.Find(shipId) is FleetRecord clickedShip && Mine(clickedShip))
                    {
                        Choose(shipId == selection ? null : clickedShip);
                    }
                    else if (hit is MapTarget clickedTarget && Selected is FleetRecord selectedShip)
                        OpenCommands(selectedShip,clickedTarget);
                    else if (hit == null && selection != null)
                        Choose(null);
                }
                pressed = dragging = false;
            }
            if (!PlayerInput.PrimaryMouseButtonHeld()) pressed = dragging = false;
            component.ToolTip = "";
        }

        private string previousState;
        private string StateKey()
        {
            var active = Selected;
            var pending = FleetCampaign.CommissionPending(port);
            string chase = "";
            if (section == Section.Command && active?.Order == FleetOrder.Intercept)
                chase = $"{RelayCampaign.Map?.WorldStepCount}:{active.OrderLocation}:{active.OrderOther}:{active.OrderShip}";
            if (section == Section.Command && active?.Order is FleetOrder.Follow or FleetOrder.Assist &&
                FleetCampaign.Find(active.OrderShip) is FleetRecord partner)
                chase = $"{partner.Port}:{partner.From}:{partner.To}";
            string refit = "";
            if (section == Section.Configuration && showingRefit && active != null)
                refit = string.Join(",", FleetDamage.Systems.Select(s => active.Damage.PreciseHealth(s))) + "/" +
                    string.Join(",", active.Armament.Select(p => $"{p.Key}={p.Value}")) + "/" +
                    string.Join(",", Enum.GetValues<FleetUpgradeProject>().Select(p => FleetUpgrades.Level(active,p)));
            string contracts = section == Section.Contracts
                ? string.Join("|", FleetCommandContracts.Candidates(port).Select(s =>
                    $"{s.Id}:{s.Port}:{s.From}:{s.To}:{s.Activity}:{s.Remaining}:{s.ContractShifts}:{FleetCommandContracts.Strength(s)}:{s.Wallet}"))
                : "";
            // Another captain can claim a job in the same shift. Also notice a
            // fresh snapshot arriving just after the client pressed Refresh.
            string board = "";
            if (boardPort != null)
            {
                int index = boardPort.LocationIndex;
                board = FleetCampaign.QuoteRemaining + "/" +
                    string.Join(",", FleetCampaign.OpenPostings(boardPort).Select(o => o.Id)) + "/" +
                    string.Join(",", FleetCampaign.Ships.Where(s => s.Dispatch?.Issuer == index ||
                        s.Order == FleetOrder.Work && s.OrderLocation == index ||
                        s.Job == FleetJob.Nest && s.JobStart == index)
                        .Select(s => $"{s.Id}.{s.Dispatch?.Id}.{s.OrderShip}.{s.WorkMission}.{s.Target}"));
            }
            // Keep open dropdowns and scroll position stable across idle frames.
            return string.Join("|",FleetCampaign.Ships.Where(Mine).Select(s=>s.Id)) + ":" +
                string.Join("|",FleetCommandContracts.Candidates(port).Select(s=>s.Id)) +
                $":{pending?.Id}:{pending?.Remaining}:{active?.Port}:{active?.From}:{active?.To}:{active?.OrderLocation}:{active?.OrderOther}:{active?.OrderShip}:{active?.Activity}:{active?.Job}:{active?.Duration}:{active?.Mode}:{active?.Order}:{active?.Remaining}:"+
                $"{active?.Wallet}:{active?.Occupied}:{active?.Condition}:{active?.Damage.WeaponFactor}:{active?.CrewLossMask}:"+
                $"{active?.TradeBiome}:{active?.ContractShifts}:{active?.BattleRounds}:{active?.BattleOutcome}:{active?.BattleStep}:{active?.WorkMission}:{chase}:{refit}:{contracts}:{FleetHeadquarters.Feedback}:" +
                $"{active?.Dispatch?.Id}:{active?.DispatchTime}:{active?.DispatchResult}:{board}";
        }

        private static string TargetName(MapTarget target)
        {
            if (target.Ship != null) return FleetCampaign.Find(target.Ship) is FleetRecord ship ? FleetMap.Status(ship) : "";
            var location = RelayCampaign.At(target.Port);
            if (target.NativeFleet != null) return target.NativeFleet.Name.Value;
            if (target.Wreck != null && FleetWrecks.Active(RelayCampaign.Map).FirstOrDefault(w => w.Id == target.Wreck) is FleetWreck wreck)
                return (wreck.Name + " " + FleetMap.ModelName(wreck.Model)).TrimEnd() + "\n" +
                    TextManager.GetWithVariable("aic.fleet.wreckvalue", "[value]", wreck.Value.ToString()).Value;
            if (target.Other < 0) return location?.DisplayName.Value ?? "";
            var other = RelayCampaign.At(target.Other);
            return location?.DisplayName.Value + " → " + other?.DisplayName.Value + " · " + TextManager.Get("aic.relay.beacon").Value;
        }

        private void CloseMenu()
        {
            boardPort = null;
            postingList = null;
            if (commandMenu != null)
            {
                GUI.RemoveFromUpdateList(commandMenu, alsoChildren: true);
                commandMenu.RectTransform.Parent = null;
            }
            commandMenu = null;
        }

        private void OpenTargetMenu(FleetRecord ship, MapTarget target,
            FleetOrder[] candidates, string shipId)
        {
            Rectangle canvas = GUI.Canvas.Rect;
            int margin = GUI.IntScale(8f);
            int width = Math.Min(GUI.IntScale(250f), Math.Max(1, canvas.Width - margin * 2));
            int availableHeight = Math.Max(1, canvas.Height - margin * 2);
            int titleHeight = Math.Min(GUI.IntScale(30f), availableHeight);
            int rowHeight = Math.Min(GUI.IntScale(34f),
                Math.Max(1, (availableHeight - titleHeight) / Math.Max(1, candidates.Length)));
            var options = candidates.Select(order => (order, caption: T(order == FleetOrder.Work ? "jobs.board" : "order." + order))).ToList();

            int height = Math.Min(availableHeight, titleHeight + rowHeight * options.Count);
            Point mouse = PlayerInput.MousePosition.ToPoint();
            int x = Math.Clamp(mouse.X + width <= canvas.Right - margin ? mouse.X : mouse.X - width,
                canvas.Left + margin, canvas.Right - margin - width);
            int y = Math.Clamp(mouse.Y + height <= canvas.Bottom - margin ? mouse.Y : mouse.Y - height,
                canvas.Top + margin, canvas.Bottom - margin - height);
            var menuParent = dialog.RectTransform;
            Rectangle parentBounds = menuParent.Rect;
            var transform = new RectTransform(new Point(width, height), menuParent,
                Anchor.TopLeft, Pivot.TopLeft)
            { IsFixedSize = true };
            transform.ScreenSpaceOffset = new Point(x - parentBounds.Left, y - parentBounds.Top);
            commandMenu = new GUIFrame(transform, style: "UpgradeUIFrame") { CanBeFocused = false };

            var title = new GUITextBlock(new RectTransform(new Vector2(1f, (float)titleHeight / height),
                commandMenu.RectTransform), TargetName(target).Split('\n')[0], font: GUIStyle.SmallFont)
            { CanBeFocused = false, AutoScaleHorizontal = true, OverflowClip = true };
            int index = 0;
            foreach (var option in options)
            {
                var button = new GUIButton(new RectTransform(new Vector2(1f, (float)rowHeight / height),
                    commandMenu.RectTransform)
                    { RelativeOffset = new Vector2(0f, (float)(titleHeight + index * rowHeight) / height) },
                    option.caption, style: "GUITabButton")
                {
                    // Keep commands selectable. The authoritative server revalidates each order
                    // and returns a refusal reason if this fleet cannot perform it.
                    Enabled = true,
                    CanBeFocused = true
                };
                button.TextBlock.AutoScaleHorizontal = true;
                button.TextBlock.OverflowClip = true;
                FleetOrder order = option.order;
                if (order == FleetOrder.Work)
                {
                    button.ToolTip = T("jobs.open");
                    button.OnClicked = (_, _) =>
                    {
                        OpenStationBoard(Selected, RelayCampaign.At(target.Port));
                        return true;
                    };
                    index++;
                    continue;
                }
                // Preview only. The client can be one campaign update behind the host.
                string reason = FleetCampaign.OrderError(ship, order, target.Port, target.Other, shipId ?? "");
                if (reason != null)
                {
                    button.ToolTip = TextManager.Get("aic.hq.result." + reason);
                    button.TextBlock.TextColor = GUIStyle.Orange;
                }
                button.OnClicked = (_, _) =>
                {
                    Send("order", ship.Id, order.ToString(), target.Port, target.Other, shipId ?? "");
                    return true;
                };
                index++;
            }
        }

        private void OpenCommands(FleetRecord ship, MapTarget target)
        {
            if (ship.PlayerOwned && ship.Merchant) return;
            var destination = RelayCampaign.At(target.Port);
            var native = target.NativeFleet;
            if (native != null && (native.Completed || native.Failed || native.Expired)) return;
            FleetOrder[] candidates;
            string shipId = target.Ship;
            if (native != null)
            {
                if (!NativeFleetDamage.EligibleTarget(native))
                {
                    FleetHeadquarters.Report("nativefleet");
                    return;
                }
                shipId = NativeFleetDamage.TargetId(native);
                candidates = new[] { FleetOrder.Intercept };
            }
            else if (target.Wreck != null)
            {
                candidates = new[] { FleetOrder.Salvage };
                shipId = target.Wreck;
            }
            else if (target.Ship != null)
            {
                var partner = FleetCampaign.Find(shipId);
                bool damaged = partner?.Damage.Worst > 0 || partner?.Activity == FleetActivity.Distress;
                candidates = damaged ? new[] { FleetOrder.Follow, FleetOrder.Assist } : new[] { FleetOrder.Follow };
            }
            else if (target.Other >= 0)
            {
                var route = destination?.GetConnection(RelayCampaign.At(target.Other));
                var relay = RelayCampaign.Find(route);
                candidates = relay?.Active == true
                    ? new[] { FleetOrder.PatrolRelay }
                    : new[] { FleetOrder.RepairBeacon };
            }
            else candidates = ship.Damage.Worst > 0
                ? new[] { FleetOrder.Move, FleetOrder.RepairPort, FleetOrder.Guard, FleetOrder.Work }
                : new[] { FleetOrder.Move, FleetOrder.Guard, FleetOrder.Work };
            // Show the target's commands even when execution will need to explain a rejection.
            OpenTargetMenu(ship, target, candidates, shipId);
        }
    }
}
#endif
