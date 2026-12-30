using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;

namespace AIC.Components
{
    internal static partial class FleetMarkets
    {
        private static readonly string[][] startingCommodities =
        {
            new[] { "proteinbar", "banana", "energydrink" },
            new[] { "antibleeding1", "antibloodloss1", "ethanol" },
            new[] { "weldingfueltank", "oxygentank" },
            new[] { "chalcopyrite", "hematite", "cassiterite" },
            new[] { "wrench", "screwdriver" },
            new[] { "fiberplant", "aquaticpoppy", "yeastshroom" }
        };

        internal static bool EnsureInitialCargo(FleetRecord ship)
        {
            if (GameMain.NetworkMember?.IsClient == true || ship == null || !ship.Merchant || ship.InitialCargoIssued) return false;
            int target = Math.Clamp(ship.Capacity / 4, 1, startingCommodities.Length);
            int free = ship.Capacity - ship.Occupied;
            int wanted = Math.Min(free, target - ship.BoxedCargo.Values.Sum(n => 1 + (n - 1) / FleetRecord.CrateSize) - ship.BulkCargo.Count);
            if (wanted > 0)
            {
                // Each fleet arrives carrying its own shipment. Packing it never charges the port it enters.
                var random = new Random(ToolBox.StringToInt(ship.Id + ":" + ship.Model + ":initialcargo"));
                var groups = startingCommodities.OrderBy(_ => random.Next()).ToArray();
                int issued = 0;
                foreach (var group in groups)
                {
                    var id = group.OrderBy(_ => random.Next()).FirstOrDefault(key =>
                        ItemPrefab.Prefabs.TryGet(key.ToIdentifier(), out var item) && item.CanBeSold &&
                        item.DefaultPrice?.Price > 0 && FleetCrates.PackSize(item) == FleetRecord.CrateSize);
                    if (id == null) continue;
                    ship.BoxedCargo[id] = ship.BoxedCargo.GetValueOrDefault(id) + FleetRecord.CrateSize;
                    if (++issued == wanted) break;
                }
                if (issued == 0) return false;
            }
            ship.InitialCargoIssued = true;
            return true;
        }
    }
}
