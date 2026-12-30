using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Networking;

namespace AIC.Components
{
    internal static partial class FleetWarehouse
    {
        private const string OverviewRequest = "aic.warehouse.overview.request.2";
        private const string OverviewReply = "aic.warehouse.overview.reply.2";

        private static readonly IReadOnlyDictionary<Identifier, int> emptyOverview = new Dictionary<Identifier, int>();

#if SERVER
        private static readonly Dictionary<Client, double> lastOverview = new();

        internal static IReadOnlyDictionary<Identifier, int> OverviewStock(Location port,
            out IReadOnlyDictionary<Identifier, int> uncredited)
        {
            uncredited = emptyOverview;
            if (!enabled || port == null || !Level.IsLoadedOutpost || port != Level.Loaded?.StartLocation)
                return emptyOverview;
            uncredited = FleetCrates.UncreditedStoredStock(port);
            return FleetCrates.WarehouseStock(port);
        }

        private static void ResetOverview() => lastOverview.Clear();

        private static void InstallOverviewNetwork() =>
            LuaCsSetup.Instance.Networking.Receive(OverviewRequest, (IReadMessage msg, Client sender) =>
            {
                var level = Level.Loaded;
                if (!enabled || sender?.InGame != true || msg.LengthBytes > 1024 || !Level.IsLoadedOutpost ||
                    level?.StartOutpost == null || level.StartLocation != RelayCampaign.Map?.CurrentLocation ||
                    msg.ReadString() != level.LevelData.Seed || msg.ReadInt32() != level.StartLocation.LocationIndex ||
                    !FleetMarkets.IsOwnedPort(level.StartLocation)) return;
                int request = msg.ReadInt32();
                if (lastOverview.TryGetValue(sender, out double last) && Timing.TotalTime - last < 1) return;
                lastOverview[sender] = Timing.TotalTime;
                var stock = FleetCrates.WarehouseStock(level.StartLocation);
                SendRows(sender, OverviewReply, stock, answer =>
                {
                    answer.WriteString(level.LevelData.Seed);
                    answer.WriteInt32(level.StartLocation.LocationIndex);
                    answer.WriteInt32(request);
                }, FleetCrates.UncreditedStoredStock(level.StartLocation));
            });
#else
        private static IReadOnlyDictionary<Identifier, int> latestOverview = emptyOverview;
        private static IReadOnlyDictionary<Identifier, int> latestUncredited = emptyOverview;
        private static Dictionary<Identifier, int> incomingUncredited;
        private static Location overviewPort;
        private static Level overviewLevel;
        private static double nextOverview;
        private static int overviewRequestId;
        private static Dictionary<Identifier, int>[] overviewPages;

        private static void ResetOverview()
        {
            overviewPort = null;
            overviewLevel = null;
            overviewPages = null;
            latestOverview = emptyOverview;
            latestUncredited = emptyOverview;
            incomingUncredited = null;
            nextOverview = 0;
            overviewRequestId++;
        }

        // Vanilla replicates category totals only. Request the item breakdown while this panel is open.
        internal static IReadOnlyDictionary<Identifier, int> OverviewStock(Location port, out IReadOnlyDictionary<Identifier,int> uncredited)
        {
            uncredited = emptyOverview;
            if (!enabled || port == null || !Level.IsLoadedOutpost || port != Level.Loaded?.StartLocation) return emptyOverview;
            if (GameMain.Client == null)
            {
                uncredited = FleetCrates.UncreditedStoredStock(port);
                return FleetCrates.WarehouseStock(port);
            }
            if (overviewLevel != Level.Loaded || overviewPort != port)
            {
                ResetOverview();
                overviewLevel = Level.Loaded;
                overviewPort = port;
            }
            if (Timing.TotalTime >= nextOverview)
            {
                nextOverview = Timing.TotalTime + 5;
                overviewPages = null;
                incomingUncredited = new();
                var msg = LuaCsSetup.Instance.Networking.Start(OverviewRequest);
                msg.WriteString(overviewLevel.LevelData.Seed);
                msg.WriteInt32(port.LocationIndex);
                msg.WriteInt32(++overviewRequestId);
                LuaCsSetup.Instance.Networking.Send(msg);
            }
            uncredited = latestUncredited;
            return latestOverview;
        }

        private static void InstallOverviewNetwork() =>
            LuaCsSetup.Instance.Networking.Receive(OverviewReply, (IReadMessage msg) =>
            {
                if (!enabled || overviewLevel == null || overviewLevel != Level.Loaded || overviewPort == null ||
                    msg.ReadString() != overviewLevel.LevelData.Seed || msg.ReadInt32() != overviewPort.LocationIndex ||
                    msg.ReadInt32() != overviewRequestId || incomingUncredited == null ||
                    !ReadRows(msg, ref overviewPages, out var stock, incomingUncredited)) return;
                bool changed = !SameCounts(latestOverview, stock) || !SameCounts(latestUncredited, incomingUncredited);
                latestOverview = stock;
                latestUncredited = incomingUncredited;
                incomingUncredited = null;
                if (changed) FleetWarehouseOverview.Refresh(overviewPort);
            });

        private static bool SameCounts(IReadOnlyDictionary<Identifier,int> previous, Dictionary<Identifier,int> current) =>
            previous.Count == current.Count && current.All(row =>
                previous.TryGetValue(row.Key, out int value) && value == row.Value);

        private static void InvalidateOverview(Location port)
        {
            if (port != overviewPort || overviewLevel != Level.Loaded) return;
            overviewRequestId++;
            overviewPages = null;
            incomingUncredited = null;
            nextOverview = 0;
            FleetWarehouseOverview.Refresh(port);
        }
#endif
    }
}
