using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    internal static partial class FleetCampaign
    {
        private static readonly (string Name, string Captain)[] fleetNames =
        {
            ("Little Auk", "Mika Ranta"), ("Wayfarer", "Ada Voss"),
            ("Halcyon", "Iona Kivi"), ("Long Wake", "Lev Marek"),
            ("Shearwater", "Nina Holm"), ("Salt Road", "Oskar Vale"),
            ("Dovekie", "Liv Nordin"), ("Far Sound", "Sami Pell"),
            ("Petrel", "Kira Solberg"), ("North Star", "Mara Lin"),
            ("Cormorant", "Emil Varga"), ("High Tide", "Aya Dahl")
        };

        private static void SeedVisitedRegion(Map map, Registry state)
        {
            if (map.StartLocation?.Biome is not { IsEndBiome: false } origin) return;
            if (!state.SeededRegions.Contains(origin.Identifier))
                SeedRegion(map, state, map.StartLocation, initial: true);
            var current = map.CurrentLocation;
            if (current?.Biome is { IsEndBiome: false } biome && biome.Identifier != origin.Identifier &&
                !state.SeededRegions.Contains(biome.Identifier))
                SeedRegion(map, state, current, initial: false);
        }

        private static void SeedRegion(Map map, Registry state, Location anchor, bool initial)
        {
            var region = anchor.Biome.Identifier;
            var ports = map.Locations.Where(p => p.Biome?.Identifier == region && SafePort(p))
                .OrderBy(p => Vector2.DistanceSquared(anchor.MapPosition, p.MapPosition)).ToList();
            if (ports.Count == 0) return;
            var arrivals = new List<FleetRecord>();
            int completedPairs = state.SeededRegions.Count(id => id != map.StartLocation.Biome.Identifier);
            int shipCount = initial ? 4 : 2;
            for (int slot = 0; slot < shipCount; slot++)
            {
                bool merchant = slot % 2 == 1;
                int nameIndex = initial ? slot : 4 + 2 * completedPairs + slot;
                var names = fleetNames[nameIndex % fleetNames.Length];
                string name = nameIndex < fleetNames.Length ? names.Name : $"{names.Name} {1 + nameIndex / fleetNames.Length}";
                var ship = new FleetRecord
                {
                    Id = initial ? "independent-" + slot : $"independent-region-{region.Value}-{slot}",
                    Name = name, Captain = names.Captain, Merchant = merchant, Wallet = merchant ? 22000 : 7500,
                    Activity = merchant ? FleetActivity.Trading : FleetActivity.Signing,
                    Remaining = slot < 2 ? 1 : 2, Duration = slot < 2 ? 1 : 2
                };

                // Start the first carrier beside a captain available for escort. If its port has no
                // eligible hulls, try the other local ports before committing any part of the group.
                int firstPort = slot < 2 ? 0 : slot;
                for (int attempt = 0; attempt < ports.Count; attempt++)
                {
                    var port = ports[(firstPort + attempt) % ports.Count];
                    int index = map.Locations.IndexOf(port);
                    var random = new Random(ToolBox.StringToInt($"{map.Seed}:{ship.Id}:{index}"));
                    if (!FleetModels.Assign(ship, port, random)) continue;
                    ship.Port = ship.From = index;
                    arrivals.Add(ship);
                    break;
                }
                if (arrivals.Count != slot + 1) return;
            }

            state.Ships.AddRange(arrivals);
            state.SeededRegions.Add(region);
            foreach (var ship in arrivals)
            {
                FleetMarkets.EnsureInitialCargo(ship);
                FleetMarkets.Provision(ship, map.Locations[ship.Port], newFleet: true);
            }
            foreach (var ship in arrivals.Where(s => !s.Merchant))
                FleetMarkets.ProvisionVisitors(ship, map.Locations[ship.Port]);
            Changed();
        }
    }
}
