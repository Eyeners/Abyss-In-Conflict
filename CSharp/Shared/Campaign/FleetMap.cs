#if CLIENT
using System;
using System.Collections.Generic;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace AIC.Components
{
    internal static partial class FleetMap
    {
        private static readonly Dictionary<int, List<FleetRecord>> docked = new();
        private static readonly Dictionary<(int, int), List<FleetRecord>> sailing = new();
        private static readonly Dictionary<string, List<FleetWreck>> wrecks = new();
        private static Map indexedMap;
        private static double nextIndex;
        private static Sprite fleetIcon, wreckIcon;

        internal static Sprite ShipIcon => fleetIcon ??=
            MissionPrefab.Prefabs.TryGet("freelancetransportfood1".ToIdentifier(), out var transport) ? transport.MapIcon : null;

        internal static void Install(Harmony harmony)
        {
            FleetHeadquartersUI.Install(harmony);
            FleetTradeWindow.Install(harmony);
            FleetPort.InstallCaptainMarkers(harmony);
            harmony.Patch(AccessTools.Method(typeof(Map), nameof(Map.Draw)),
                prefix: new HarmonyMethod(typeof(FleetMap), nameof(IndexFleets)));
            harmony.Patch(AccessTools.Method(typeof(Map), "DrawConnection"),
                postfix: new HarmonyMethod(typeof(FleetMap), nameof(DrawRoute)));
            harmony.Patch(AccessTools.Method(typeof(Map), "DrawNotificationIcons"),
                postfix: new HarmonyMethod(typeof(FleetMap), nameof(DrawPort)));
        }

        internal static void Dispose()
        {
            FleetHeadquartersUI.Close();
            docked.Clear();
            sailing.Clear();
            wrecks.Clear();
            indexedMap = null;
            fleetIcon = wreckIcon = null;
            gear?.Dispose();
            gear = null;
        }

        private static (int, int) Endpoints(int a, int b) => a < b ? (a, b) : (b, a);

        private static void IndexFleets(Map __instance)
        {
            var map = FleetHeadquartersUI.CampaignMapFor(__instance);
            if (indexedMap == map && Timing.TotalTime < nextIndex) return;
            indexedMap = map;
            nextIndex = Timing.TotalTime + .25;
            docked.Clear();
            sailing.Clear();
            wrecks.Clear();
            foreach (var ship in FleetCampaign.Ships)
            {
                if (ship.Port >= 0) Add(docked, ship.Port, ship);
                else Add(sailing, Endpoints(ship.From, ship.To), ship);
            }
            foreach (var wreck in FleetWrecks.Active(map))
                Add(wrecks, wreck.Route, wreck);
            if (wreckIcon == null && MissionPrefab.Prefabs.TryGet("aic_fleet_dugong".ToIdentifier(), out var encounter))
                wreckIcon = encounter.MapIcon;
        }

        private static void Add<TKey, TValue>(Dictionary<TKey, List<TValue>> groups, TKey key, TValue value)
        {
            if (!groups.TryGetValue(key, out var group)) groups.Add(key, group = new List<TValue>());
            group.Add(value);
        }

        internal static string FleetName(FleetRecord ship) => TextManager.GetWithVariable(
            ship.Merchant ? "aic.fleet.merchantname" : "aic.fleet.freelancename", "[name]", ship.Name).Value;

        internal static string ModelName(string model)
        {
            if (string.IsNullOrEmpty(model)) return "";
            if (model.EndsWith("_NPC", StringComparison.OrdinalIgnoreCase)) model = model[..^4];
            return model.Replace('_', ' ');
        }

        internal static string Status(FleetRecord ship)
        {
            var destination = RelayCampaign.At(ship.Destination);
            var partner = FleetCampaign.EscortPartner(ship);
            string activity = partner != null && !ship.Merchant && ship.Activity != FleetActivity.Distress
                ? TextManager.GetWithVariable("aic.fleet.employer", "[ship]", FleetName(partner)).Value
                : ship.Label;
            if (ship.Job is FleetJob.Procurement or FleetJob.Supply &&
                ship.Activity is FleetActivity.Sailing or FleetActivity.Trading &&
                RelayCampaign.At(ship.JobEnd) is Location buyer && !string.IsNullOrEmpty(ship.Target))
            {
                var goods = TextManager.Get("aic.fleet.commodity." + ship.Target).Fallback(
                    ItemPrefab.Prefabs.TryGet(ship.Target.ToIdentifier(), out var item) ? item.Name :
                    TextManager.Get("resource." + ship.Target).Fallback(ship.Target));
                string key = ship.Job == FleetJob.Procurement ? "aic.fleet.procurement" : "aic.fleet.supplyrun";
                activity = TextManager.GetWithVariables(key, ("[item]", goods.Value),
                    ("[port]", buyer.DisplayName.Value)).Value;
            }
            string text = (FleetName(ship) + " " + ModelName(ship.Model)).TrimEnd() + "\n" + activity;
            if (ship.Merchant && partner != null)
                text += "\n" + TextManager.GetWithVariable("aic.fleet.escortedby", "[ship]", FleetName(partner)).Value;
            if (ship.Order == FleetOrder.Intercept && NativeFleetDamage.TargetRaid(RelayCampaign.Map, ship.OrderShip) is { } raid)
                text += "\n" + TextManager.Get("aic.fleet.hq.command.target").Value + " · " + raid.Name.Value + NativeFleetDamage.Contact(raid);
            else if (ship.Port < 0 && destination != null && !ship.IsBeaconJob)
                text += "\n" + TextManager.GetWithVariable("missiontooltip.destination", "[location]", destination.DisplayName).Value;
            if (ship.Activity != FleetActivity.Distress)
                text += "\n" + TextManager.GetWithVariable("aic.fleet.statusshifts", "[count]", ship.Remaining.ToString()).Value;
            if (ship.BattleRounds > 0)
                text += "\n" + FleetHeadquartersUI.BattleReport(ship);
            return text + DamageText(ship.Damage);
        }

        private static void DrawPort(SpriteBatch spriteBatch, Location location, Vector2 iconPos, float ___zoom,
            ref (Rectangle, RichString, bool)? ___tooltip)
        {
            FleetHeadquartersUI.DrawnPort(location, iconPos, ___zoom);
            if (!docked.TryGetValue(location.LocationIndex, out var group)) return;
            for (int i = 0; i < group.Count; i++)
            {
                var ship = group[i];
                var pos = iconPos + new Vector2(20f + i * 12f, 18f) * ___zoom;
                bool hover = Marker(spriteBatch, pos, ShipIcon, ShipColor(ship), MathF.PI * .5f, ___zoom);
                if (ShipIcon != null) FleetHeadquartersUI.DrawnShip(spriteBatch, ship, pos, ___zoom);
                if (DamageGear(spriteBatch, pos, ___zoom, ship.Damage) || hover)
                    ___tooltip = Tip(pos, Status(ship));
            }
        }

        private static void DrawRoute(SpriteBatch spriteBatch, LocationConnection connection, Rectangle viewArea,
            Vector2 viewOffset, float ___zoom, ref (Rectangle, RichString, bool)? ___tooltip)
        {
            if (connection.LevelData == null) return;
            FleetHeadquartersUI.DrawCurrentLeg(spriteBatch, connection, viewArea, viewOffset, ___zoom);
            FleetHeadquartersUI.DrawnBeacon(spriteBatch, connection, viewArea, viewOffset, ___zoom);
            DrawMissionDamage(spriteBatch, connection, viewArea, viewOffset, ___zoom, ref ___tooltip);
            var a = connection.Locations[0];
            var b = connection.Locations[1];
            wrecks.TryGetValue(connection.LevelData.Seed, out var sites);
            sailing.TryGetValue(Endpoints(a.LocationIndex, b.LocationIndex), out var group);
            if (sites == null && group == null) return;
            Vector2 start = viewArea.Center.ToVector2() + (viewOffset + a.MapPosition) * ___zoom;
            Vector2 end = viewArea.Center.ToVector2() + (viewOffset + b.MapPosition) * ___zoom;
            Vector2 dir = end - start;
            if (dir.LengthSquared() < 1f) return;
            dir.Normalize();
            Vector2 normal = new Vector2(-dir.Y, dir.X);
            float rotation = MathUtils.VectorToAngle(dir) + MathF.PI * .5f;
            int slot = 0;
            if (sites != null)
            {
                foreach (var wreck in sites)
                {
                    Vector2 pos = (start + end) * .5f + normal * -15f * ___zoom + dir * slot++ * 15f * ___zoom;
                    FleetHeadquartersUI.DrawLastLeg(spriteBatch, connection, viewArea, viewOffset, ___zoom, pos, wreck.Id);
                    if (!viewArea.Contains(pos)) continue;
                    bool hover = Marker(spriteBatch, pos, wreckIcon, new Color(237, 161, 110), rotation + .18f, ___zoom);
                    if (wreckIcon != null) FleetHeadquartersUI.DrawnWreck(wreck, pos, ___zoom, connection);
                    if (hover)
                        ___tooltip = Tip(pos, (wreck.Name + " " + ModelName(wreck.Model)).TrimEnd() + "\n" +
                            TextManager.GetWithVariable("aic.fleet.wreckvalue", "[value]", wreck.Value.ToString()).Value);
                }
            }
            if (group == null) return;
            for (int i = 0; i < group.Count; i++)
            {
                var ship = group[i];
                Vector2 pos = SailingPosition(ship, i, connection, viewArea, viewOffset, ___zoom, start, end, normal);
                FleetHeadquartersUI.DrawLastLeg(spriteBatch, connection, viewArea, viewOffset, ___zoom, pos, ship.Id);
                if (!viewArea.Contains(pos)) continue;
                float shipRotation = ship.From == a.LocationIndex ? rotation : rotation + MathF.PI;
                bool hover = Marker(spriteBatch, pos, ShipIcon, ShipColor(ship), shipRotation, ___zoom);
                if (ShipIcon != null) FleetHeadquartersUI.DrawnShip(spriteBatch, ship, pos, ___zoom);
                if (DamageGear(spriteBatch, pos, ___zoom, ship.Damage) || hover)
                    ___tooltip = Tip(pos, Status(ship));
            }
        }

        internal static Color ShipColor(FleetRecord ship) => ship.Merchant ? new Color(226, 198, 118) : new Color(129, 213, 206);
        private static (Rectangle, RichString, bool) Tip(Vector2 pos, string text) =>
            (new Rectangle(pos.ToPoint(), new Point(22)), RichString.Rich((LocalizedString)text), false);

        private static Vector2 SailingPosition(FleetRecord ship, int slot, LocationConnection connection,
            Rectangle viewArea, Vector2 viewOffset, float zoom, Vector2 start, Vector2 end, Vector2 normal)
        {
            float progress = 1f - Math.Clamp(ship.Remaining / (float)Math.Max(1, ship.Duration), 0f, 1f);
            float workProgress = ship.LaneWorkReturning
                ? Math.Clamp((progress - .5f) * 2f, 0f, 1f)
                : ship.LaneWorkAtMidpoint
                    ? Math.Clamp(progress * ship.Duration / Math.Max(1f, ship.LaneWorkHalfDuration), 0f, 1f)
                    : progress;
            bool forward = ship.From == connection.Locations[0].LocationIndex;
            float t;
            if (ship.LaneWorkAtMidpoint && ship.Activity is (FleetActivity.Working or FleetActivity.Holding))
            {
                t = .5f;
            }
            else if ((ship.LaneWorkAtMidpoint || ship.LaneWorkReturning) && ship.Activity == FleetActivity.Sailing)
            {
                float laneProgress = ship.LaneWorkReturning
                    ? forward ? .5f + .5f * workProgress : .5f * (1f - workProgress)
                    : forward ? .5f * workProgress : 1f - .5f * workProgress;
                t = MathHelper.Lerp(.16f, .84f, laneProgress);
            }
            else
            {
                t = MathHelper.Lerp(.16f, .84f, forward ? progress : 1f - progress);
            }
            Vector2 pos = Vector2.Lerp(start, end, t) + normal * (18f + slot * 12f) * zoom;
            if (ship.IsBeaconJob && ship.From == ship.JobStart && ship.To == ship.JobEnd &&
                connection.CrackSegments.Count > 0)
            {
                int inset = connection.CrackSegments.Count > 2 ? 1 : 0;
                Vector2 first = connection.CrackSegments[inset][0];
                Vector2 last = connection.CrackSegments[connection.CrackSegments.Count - 1 - inset][1];
                Vector2 beacon = viewArea.Center.ToVector2() + (viewOffset + (first + last) * .5f) * zoom;
                Vector2 axis = last - first;
                if (axis.LengthSquared() > 0f) axis.Normalize();
                // Vanilla draws the beacon first in its group of route icons.
                beacon -= axis * ((int)(28f * zoom) * (connection.IconCount - 1) * .5f);
                var berth = beacon + new Vector2(-axis.Y, axis.X) * 16f * zoom;
                if (ship.Activity == FleetActivity.Working) pos = berth;
                else if (ship.Activity == FleetActivity.Sailing) pos = Vector2.Lerp(forward ? start : end, berth, workProgress);
            }
            return pos;
        }

        internal static Vector2? SailingMarker(FleetRecord ship, LocationConnection lane, Rectangle view, Vector2 offset, float zoom)
        {
            if (ship == null || ship.Port >= 0) return null;
            var key = Endpoints(lane.Locations[0].LocationIndex, lane.Locations[1].LocationIndex);
            if (Endpoints(ship.From, ship.To) != key || !sailing.TryGetValue(key, out var group)) return null;
            int slot = group.FindIndex(member => member.Id == ship.Id);
            if (slot < 0) return null;
            var start = view.Center.ToVector2() + (offset + lane.Locations[0].MapPosition) * zoom;
            var end = view.Center.ToVector2() + (offset + lane.Locations[1].MapPosition) * zoom;
            var axis = end - start;
            if (axis.LengthSquared() < 1f) return null;
            return SailingPosition(ship, slot, lane, view, offset, zoom, start, end,
                Vector2.Normalize(new Vector2(-axis.Y, axis.X)));
        }

        private static bool Marker(SpriteBatch batch, Vector2 pos, Sprite sprite, Color tint, float rotation, float zoom)
        {
            if (sprite == null) return false;
            float scale = 18f * zoom / sprite.SourceRect.Height;
            bool hover = Vector2.DistanceSquared(pos, PlayerInput.MousePosition) < MathF.Pow(10f * zoom, 2);
            sprite.Draw(batch, pos, hover ? Color.Lerp(tint, Color.White, .5f) : tint, rotation, scale);
            return hover;
        }
    }
}
#endif
