#if CLIENT
using System;
using System.Linq;
using System.Reflection;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace AIC.Components
{
    internal sealed partial class RelayUI
    {
        private static readonly FieldInfo TilesField = AccessTools.Field(typeof(Map), "mapTiles");
        private static readonly FieldInfo DiscoveredField = AccessTools.Field(typeof(Map), "tileDiscovered");

        private void DrawChart(GUIFrame chart)
        {
            var map = RelayCampaign.Map;
            if (map == null) return;
            var settings = map.GenerationParams;
            var routes = home.Connections.ToArray();
            var origin = home.MapPosition;
            // Fit the generated cracks too: their intermediate points can extend beyond both endpoints.
            Vector2 span = new Vector2(32f);
            foreach (var connection in routes)
            {
                Include(connection.OtherLocation(home).MapPosition);
                foreach (var segment in connection.CrackSegments)
                    foreach (var p in segment) Include(p);
            }
            void Include(Vector2 point)
            {
                span.X = Math.Max(span.X, Math.Abs(point.X - origin.X));
                span.Y = Math.Max(span.Y, Math.Abs(point.Y - origin.Y));
            }
            var rect = chart.Rect;
            float scale = Math.Min(Math.Max(1f, rect.Width) * .38f / span.X, Math.Max(1f, rect.Height) * .38f / span.Y);
            Vector2 Relative(Vector2 point) => new Vector2(.5f) + (point - origin) * scale /
                new Vector2(Math.Max(1, rect.Width), Math.Max(1, rect.Height));

            var tiles = (Sprite[,])TilesField?.GetValue(map);
            var discovered = (bool[,])DiscoveredField?.GetValue(map);
            bool? BeaconState(LocationConnection connection)
            {
                var record = RelayCampaign.Find(connection);
                if (record != null) return record.Active || connection.LevelData.IsBeaconActive;
                return connection.LevelData?.HasBeaconStation == true ? connection.LevelData.IsBeaconActive : null;
            }
            var beaconStates = routes.Select(BeaconState).ToArray();
            float nextBeaconCheck = 0f;
            new GUICustomComponent(new RectTransform(Vector2.One, chart.RectTransform), (batch, c) =>
            {
                var area = c.Rect;
                if (rect.Size != chart.Rect.Size || rect.Width < 1 || rect.Height < 1) return;
                var center = area.Center.ToVector2();
                DrawTerrain(batch, area, origin, scale, settings, tiles, discovered);
                Vector2 Project(Vector2 p) => center + (p - origin) * scale;
                foreach (var connection in routes)
                {
                    var sprite = connection.Passed ? settings.PassedConnectionSprite : settings.ConnectionSprite;
                    var color = connection == route ? settings.HighlightedConnectionColor :
                        connection.Passed ? settings.ConnectionColor : settings.UnvisitedConnectionColor;
                    var width = Math.Clamp((int)(settings.LocationConnectionWidth * scale), 2, 6);
                    void Line(Vector2 a, Vector2 b)
                    {
                        if (sprite != null) GUI.DrawLine(batch, sprite, Project(a), Project(b), color, width: width);
                        else GUI.DrawLine(batch, Project(a), Project(b), color, width: width);
                    }
                    if (connection.CrackSegments.Count == 0) Line(origin, connection.OtherLocation(home).MapPosition);
                    foreach (var segment in connection.CrackSegments) Line(segment[0], segment[1]);
                }
            }, onUpdate: (deltaTime, _) =>
            {
                if (chart.Rect.Size != rect.Size && chart.Rect.Width > 0 && chart.Rect.Height > 0)
                {
                    Redraw();
                    return;
                }
                if ((nextBeaconCheck -= deltaTime) > 0f) return;
                nextBeaconCheck = .75f;
                for (int i = 0; i < routes.Length; i++)
                {
                    if (BeaconState(routes[i]) == beaconStates[i]) continue;
                    Redraw();
                    return;
                }
            }) { CanBeFocused = false };

            float marker = Math.Clamp(Math.Min(rect.Width, rect.Height) * .095f, 16, 40);
            void Mark(Vector2 point, Sprite sprite, Color color, LocalizedString title, LocationConnection target,
                float size, Sprite ring = null)
            {
                if (sprite == null) return;
                Vector2 p = Relative(point);
                float w = size / Math.Max(rect.Width, 1), h = size / Math.Max(rect.Height, 1);
                var button = new GUIButton(Box(chart, p.X - w / 2, p.Y - h / 2, w, h), style: null)
                { ToolTip = title, OnClicked = (_, _) =>
                    {
                        if (target != null && target != route) { route = target; Redraw(); }
                        return true;
                    }
                };
                if (ring != null)
                    new GUIImage(Box(button, -.22f, -.22f, 1.44f, 1.44f), ring, scaleToFit: true)
                    { Color = settings.IndicatorColor, CanBeFocused = false };
                new GUIImage(new RectTransform(Vector2.One, button.RectTransform), sprite, scaleToFit: true)
                { Color = color, CanBeFocused = false };
            }
            for (int i = 0; i < routes.Length; i++)
            {
                var connection = routes[i];
                var next = connection.OtherLocation(home);
                var type = next.GetLocationTypeToDisplay();
                Mark(next.MapPosition, type.Sprite, type.SpriteColor, next.DisplayName, connection, marker,
                    connection == route ? settings.SelectedLocationIndicator : null);
                if (beaconStates[i] is not bool active) continue;
                var record = RelayCampaign.Find(connection);
                var center = (origin + next.MapPosition) * .5f;
                if (connection.CrackSegments.Count > 0)
                {
                    var segment = connection.CrackSegments[connection.CrackSegments.Count / 2];
                    center = (segment[0] + segment[1]) * .5f;
                }
                var style = GUIStyle.GetComponentStyle(active ? "BeaconStationActive" : "BeaconStationInactive");
                Mark(center, style.GetDefaultSprite(), record?.Active == true ? RelayMap.ColorFor(record) : style.Color,
                    record == null ? T("beacon") : StationName(record.Template), connection, marker * .85f);
            }
            var homeType = home.GetLocationTypeToDisplay();
            Mark(origin, homeType.Sprite, homeType.SpriteColor, home.DisplayName, null, marker, settings.CurrentLocationIndicator);
        }

        private static void DrawTerrain(SpriteBatch batch, Rectangle area, Vector2 origin, float scale,
            MapGenerationParams settings, Sprite[,] tiles, bool[,] discovered)
        {
            GUI.DrawRectangle(batch, area, new Color(10, 23, 30), isFilled: true);
            if (tiles == null || tiles.Length == 0 || tiles[0, 0] == null || area.Width <= 0 || area.Height <= 0) return;
            var tile = tiles[0, 0].size * settings.MapTileScale;
            if (tile.X <= 0 || tile.Y <= 0) return;
            var worldMin = origin - area.Size.ToVector2() * .5f / scale;
            var worldMax = worldMin + area.Size.ToVector2() / scale;
            for (int x = (int)Math.Floor(worldMin.X / tile.X); x < Math.Ceiling(worldMax.X / tile.X); x++)
            for (int y = (int)Math.Floor(worldMin.Y / tile.Y); y < Math.Ceiling(worldMax.Y / tile.Y); y++)
            {
                int column = Math.Abs(x) % tiles.GetLength(0), row = Math.Abs(y) % tiles.GetLength(1);
                var sprite = tiles[column, row];
                if (sprite?.Texture == null) continue;
                var tileMin = new Vector2(x, y) * tile;
                var min = Vector2.Max(tileMin, worldMin);
                var max = Vector2.Min(tileMin + tile, worldMax);
                Rectangle Clip(Vector2 a, Vector2 b)
                {
                    var lo = new Point((int)Math.Round(a.X), (int)Math.Round(a.Y));
                    var hi = new Point((int)Math.Round(b.X), (int)Math.Round(b.Y));
                    return new Rectangle(lo, hi - lo);
                }
                var destination = Clip(area.Location.ToVector2() + (min - worldMin) * scale,
                    area.Location.ToVector2() + (max - worldMin) * scale);
                if (destination.Width <= 0 || destination.Height <= 0) continue;
                var src = sprite.SourceRect;
                var source = Clip(src.Location.ToVector2() + (min - tileMin) / tile * src.Size.ToVector2(),
                    src.Location.ToVector2() + (max - tileMin) / tile * src.Size.ToVector2());
                if (source.Width <= 0 || source.Height <= 0) continue;
                var color = settings.MapTileColor;
                if (discovered != null && (x != column || y != row || !discovered[column,row])) color *= .5f;
                batch.Draw(sprite.Texture, destination, source, color);
            }
        }
    }
}
#endif
