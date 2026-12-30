using System;
using System.Linq;
using System.Collections.Generic;
using Barotrauma;

namespace AIC.Components
{
    internal static partial class FleetMarkets
    {
        internal static float GarrisonSecurity(Location port)
        {
            var data = GetStation?.Invoke(null, new object[] { port });
            if (data == null || Resources.GetValue(data) is not object manager) return 0;
            object[] args = { "security".ToIdentifier(), null };
            return (bool)TryResource.Invoke(manager, args) && args[1] is object security
                ? (float)Amount.GetValue(security) : 0f;
        }
    }

    internal static partial class NativeFleetDamage
    {
        private static readonly Identifier pirateRaid = "pirateattackplayeroutpost".ToIdentifier();
        private static readonly HashSet<Identifier> portRaids = new()
        {
            "coalitionattackplayeroutpost".ToIdentifier(), "separatistsattackplayeroutpost".ToIdentifier()
        };
        private static readonly HashSet<Identifier> portTakeovers = new()
        {
            "coalitiontakeoverplayeroutpost".ToIdentifier(), "separatiststakeoverplayeroutpost".ToIdentifier(),
            "descendantstakeoverplayeroutpost".ToIdentifier()
        };

        private static bool SecurityHolds(Location port, int threshold)
        {
            float security = FleetMarkets.GarrisonSecurity(port);
            return security >= threshold || security > 0 && Rand.Value(Rand.RandSync.Unsynced) < security / threshold;
        }

        // A live pirate mission normally fails immediately on departure, before any map timeout.
        // DetermineCompleted has already flagged a destroyed outpost. Never overturn that result.
        private static void CheckPirateDeparture(SubmarineEncounterMission __instance,
            CampaignMode.TransitionType __0, bool __result)
        {
            if (Client || __0 != CampaignMode.TransitionType.LeaveLocation || __result || __instance.Failed ||
                __instance.Completed || __instance.Prefab.Type != defense || !__instance.Prefab.Tags.Contains(pirateRaid) ||
                __instance.Locations is not { Length: > 0 } || __instance.Locations[0] is not Location port ||
                RelayCampaign.Map is not Map map || !FleetMarkets.IsOwnedPort(port) ||
                Find(map, __instance, true) is not Leg leg || leg.PirateDefenseChecked) return;
            leg.PirateDefenseChecked = true;
            leg.PiratesRepelled = SecurityHolds(port, 40);
        }

        // Run after vanilla has cleaned up its encounter. A station victory prevents losses
        // but must not run the player's mission reward actions in Mission.End.
        private static void FinishPirateDeparture(SubmarineEncounterMission __instance, ref bool ___failed)
        {
            if (Client || !___failed || __instance.ForceFailure || __instance.Prefab.Type != defense ||
                RelayCampaign.Map is not Map map || Find(map, __instance, false) is not { PiratesRepelled: true }) return;
            ___failed = false;
            FleetCampaign.MarkRaidRepelled(map, __instance);
        }

        // Called only at native world commit, immediately before the last timer increment.
        // Successful guards already consumed the travel mission. Never fight that leg twice.
        internal static bool ResolveRemoteDefense(Map map, SubmarineEncounterMission raid)
        {
            if (raid.Prefab.Type != defense || raid.Prefab.TimeLimitWorldSteps <= 0 ||
                raid.WorldStepsSinceUnlocked + 1 != raid.Prefab.TimeLimitWorldSteps ||
                raid.Locations is not { Length: > 0 } || raid.Locations[0] is not Location port ||
                map.CurrentLocation == port || !FleetMarkets.IsOwnedPort(port) ||
                Find(map, raid, true) is not Leg leg || InScene(raid, leg)) return false;

            var tags = raid.Prefab.Tags;
            bool pirate = tags.Contains(pirateRaid);
            int threshold = pirate ? 40 : tags.Overlaps(portRaids) ? 70 : tags.Overlaps(portTakeovers) ? 50 : 0;
            if (threshold == 0 || (pirate && leg.PirateDefenseChecked) || !SecurityHolds(port, threshold)) return false;
            FleetCampaign.MarkRaidRepelled(map, raid);
            return true;
        }
    }

    internal static partial class FleetCampaign
    {
        private static IEnumerable<FleetRecord> PortGuards(Location port) => Ships.Where(s =>
            (s.PlayerOwned || FleetCommandContracts.Hired(s)) && s.Mode == FleetMode.Command &&
            s.Order == FleetOrder.Guard && s.OrderLocation == port.LocationIndex && s.Port == port.LocationIndex &&
            !s.Damage.Immobilized && s.CrewLossMask != 15);

        internal static (int support, float committedSecurity, bool repelled) InterceptRaid(Location port, LocationConnection approach,
            Mission raid, FleetCombat.Vessel attacker)
        {
            if (port == null) return default;
            int opposition = FleetCommandContracts.RaidStrength(raid, approach, attacker.Damage);
            var guard = PortGuards(port).Where(s => s.PlayerOwned || 2 * FleetCommandContracts.Strength(s) >= opposition)
                .OrderBy(s => s.Id, StringComparer.Ordinal).ToArray();
            if (guard.Length == 0) return default;
            int strength = guard.Sum(FleetCommandContracts.Strength);
            if (strength == 0) return default;

            float security = FleetMarkets.GarrisonSecurity(port);
            float committed = Math.Clamp(security * .25f, 0f, Math.Min(10f, strength * .5f));
            bool repelled = FightRaid(approach, attacker, guard, committed);
            return (strength, committed, repelled);
        }

        private static FleetCombat.Vessel Combatant(FleetRecord ship) => FleetCombat.FromShip(ship,
            FleetArmament.Slots(ship).Where(s => s.Armed).Select(s => s.Weapon));

        internal static bool FightRaid(LocationConnection route, FleetCombat.Vessel attacker, FleetRecord[] ships, float support,
            System.Collections.Generic.ISet<string> escaped = null)
        {
            var defenders = ships.Select(Combatant).ToArray();
            var rng = new Random(Rand.Int(int.MaxValue, Rand.RandSync.Unsynced));
            var battle = FleetCombat.Resolve(new[] { attacker }, defenders, rng, support);
            bool sunk = battle.Rounds > 0 && attacker.Destroyed;
            for (int i = 0; i < defenders.Length; i++)
            {
                var ship = ships[i];
                if (defenders[i].Withdrew) escaped?.Add(ship.Id);
                ship.CrewLossMask = defenders[i].CrewLossMask;
                ship.BattleSalvage.Clear();
                ship.BattleRounds = battle.Rounds;
                ship.BattleStep = Ensure(RelayCampaign.Map).LastStep;
                ship.BattleOutcome = defenders[i].Disabled ? "disabled" : defenders[i].Withdrew ? "withdrew" :
                    sunk ? "sunk" : battle.AttackRepelled ? "repelled" : "engaged";
                if (ship.Port < 0) ship.LegRiskSettled = true;
                if (defenders[i].Destroyed) Lost(ship,route);
                else RefreshDistress(ship);
            }
            if (sunk) RecoverHull(attacker.Tier, ships, defenders, rng);
            return battle.AttackRepelled;
        }

        // Roll once per wreck, not once for every ship in the patrol.
        private static void RecoverHull(int tier, FleetRecord[] ships, FleetCombat.Vessel[] defenders, Random rng)
        {
            var available = ships.Where((ship, i) => !ship.Merchant && defenders[i].Present && !defenders[i].Disabled &&
                ship.Occupied < ship.Capacity).ToList();
            if (available.Count == 0) return;

            void LoadCrate(string id)
            {
                if (available.Count == 0 || !ItemPrefab.Prefabs.TryGet(id.ToIdentifier(), out var item)) return;
                int size = FleetCrates.PackSize(item);
                if (size <= 1) return;
                var ship = available[rng.Next(available.Count)];
                ship.BoxedCargo[id] = ship.BoxedCargo.GetValueOrDefault(id) + size;
                ship.BattleSalvage[id] = ship.BattleSalvage.GetValueOrDefault(id) + 1;
                if (ship.Occupied >= ship.Capacity) available.Remove(ship);
            }

            // Prefer the alloy if only one slot is left.
            if (tier >= 3 && rng.NextDouble() < .30) LoadCrate("physicorium");
            else if (tier == 2 && rng.NextDouble() < .40) LoadCrate("titaniumaluminiumalloy");
            int steel = rng.NextDouble() < .70 ? rng.Next(1, 3) : 0;
            for (int i = 0; i < steel; i++) LoadCrate("steel");
        }

        internal static void MarkRaidRepelled(Map map, Mission raid)
        {
            raid.Completed = true;
#if CLIENT
            map.RemoveMissionIcon(raid);
#endif
            MarkMapChanged();
        }
    }
}
