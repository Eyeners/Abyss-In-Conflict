using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;

namespace AIC.Components
{
    internal static partial class FleetCampaign
    {
        private static bool PiratePort(Location port) => RaiderSite(port) && port.HasOutpost() && !RelayCampaign.Owns(port);

        private static void TryPirateEncounter(Map map, LocationConnection route, FleetRecord carrier, FleetRecord escort)
        {
            if (GameMain.NetworkMember?.IsClient == true || carrier.LegRiskSettled || escort?.LegRiskSettled == true || Level.Loaded?.LevelData == route.LevelData ||
                FleetEncounter.WasPresent(carrier, route) || (escort != null && FleetEncounter.WasPresent(escort, route))) return;
            var registry = Ensure(map);
            foreach (var home in route.Locations.Where(PiratePort).OrderBy(l => l.LocationIndex))
            {
                if (!registry.PiratePatrols.TryGetValue(home.LocationIndex, out var pirate))
                {
                    pirate = FleetModels.PirateHull(map, home);
                    if (pirate == null) continue;
                    pirate.Remaining = 0;
                    registry.PiratePatrols.Add(home.LocationIndex, pirate);
                }
                // Remaining is the earliest campaign shift this harbour patrol can strike again.
                if (pirate.CrewLossMask == 15 || pirate.Damage.Condition == 0 || registry.LastStep < pirate.Remaining) continue;
                if (Rand.Value(Rand.RandSync.Unsynced) >= .35f) continue;
                var weapons = FleetArmament.Slots(pirate).Where(s => s.Armed).Select(s => s.Weapon).ToArray();
                if (weapons.Length == 0) continue;
                var attacker = new FleetCombat.Vessel(pirate.Damage, weapons, pirate.CrewLossMask)
                    { Tier = FleetModels.Resolve(pirate)?.Tier ?? 1 };
                if (attacker.Disabled) continue;
                var convoy = escort == null ? new[] { carrier } : new[] { carrier, escort };
                var escaped = new HashSet<string>();
                bool repelled = FightRaid(route, attacker, convoy, 0, escaped);
                pirate.CrewLossMask = attacker.CrewLossMask;
                pirate.Remaining = registry.LastStep + 4;
                if (attacker.Destroyed) SinkPirate(route, pirate);
                else if (!repelled && !attacker.Withdrew && !attacker.Disabled && !escaped.Contains(carrier.Id) &&
                    registry.Ships.Contains(carrier)) TakeFreight(pirate, carrier);
                Changed();
                return;
            }
        }

        private static void SinkPirate(LocationConnection route, FleetRecord pirate)
        {
            FleetWrecks.Lose(route, pirate.Id, pirate.Name, pirate.Model, pirate.BoxedCargo,
                pirate.BulkCargo.Sum(lot => FleetMarkets.BulkWreckValue(lot)), pirate.ModelKey);
            pirate.BoxedCargo.Clear();
            pirate.BulkCargo.Clear();
        }

        // One boarding transfers at most one existing freight slot, with the original manifest.
        private static void TakeFreight(FleetRecord pirate, FleetRecord victim)
        {
            if (pirate.Occupied >= pirate.Capacity) return;
            if (victim.BulkCargo.Count > 0)
            {
                var lot = victim.BulkCargo[^1];
                victim.BulkCargo.RemoveAt(victim.BulkCargo.Count - 1);
                pirate.BulkCargo.Add(lot);
                return;
            }
            foreach (var entry in victim.BoxedCargo.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                int size = ItemPrefab.Prefabs.TryGet(entry.Key.ToIdentifier(), out var item) ? FleetCrates.PackSize(item) : 0;
                if (size <= 0 || entry.Value <= 0) continue;
                int taken = Math.Min(size, entry.Value);
                if (taken == entry.Value) victim.BoxedCargo.Remove(entry.Key);
                else victim.BoxedCargo[entry.Key] -= taken;
                pirate.BoxedCargo[entry.Key] = pirate.BoxedCargo.GetValueOrDefault(entry.Key) + taken;
                return;
            }
        }
    }
}
