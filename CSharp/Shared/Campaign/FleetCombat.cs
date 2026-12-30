using System;
using System.Collections.Generic;
using System.Linq;

namespace AIC.Components
{
    internal static class FleetCombat
    {
        internal static int CountLosses(int mask) =>
            (mask & 1) + ((mask >> 1) & 1) + ((mask >> 2) & 1) + ((mask >> 3) & 1);

        internal sealed class Vessel
        {
            internal readonly FleetDamage Damage;
            internal readonly string[] Guns;
            internal readonly bool Cautious;
            internal int Tier = 1;
            internal readonly int HullUpgrade, EngineUpgrade, ReactorUpgrade, MechanicalUpgrade;
            internal readonly int BulkheadUpgrade, CircuitBreakerUpgrade, EmergencyThrusterUpgrade, StabilizedMountUpgrade;
            internal int CrewLossMask;
            internal bool Withdrew;
            internal bool Destroyed => Damage.Condition == 0 || CrewLossMask == 15;
            internal bool Disabled => Damage.Immobilized;
            internal bool Present => !Destroyed && !Withdrew;
            internal int Survivors => 4 - CountLosses(CrewLossMask);

            internal Vessel(FleetDamage damage, IEnumerable<string> guns, int crewLossMask = 0, bool cautious = false,
                int hullUpgrade = 0, int engineUpgrade = 0, int reactorUpgrade = 0, int mechanicalUpgrade = 0,
                int bulkheadUpgrade = 0, int circuitBreakerUpgrade = 0, int emergencyThrusterUpgrade = 0,
                int stabilizedMountUpgrade = 0)
            {
                Damage = damage;
                Guns = guns.Where(g => !string.IsNullOrWhiteSpace(g)).ToArray();
                CrewLossMask = crewLossMask & 15;
                Cautious = cautious;
                HullUpgrade = Math.Clamp(hullUpgrade, 0, FleetUpgrades.MaxLevel);
                EngineUpgrade = Math.Clamp(engineUpgrade, 0, FleetUpgrades.MaxLevel);
                ReactorUpgrade = Math.Clamp(reactorUpgrade, 0, FleetUpgrades.MaxLevel);
                MechanicalUpgrade = Math.Clamp(mechanicalUpgrade, 0, FleetUpgrades.MaxLevel);
                BulkheadUpgrade = Math.Clamp(bulkheadUpgrade, 0, FleetUpgrades.MaxLevel);
                CircuitBreakerUpgrade = Math.Clamp(circuitBreakerUpgrade, 0, FleetUpgrades.MaxLevel);
                EmergencyThrusterUpgrade = Math.Clamp(emergencyThrusterUpgrade, 0, FleetUpgrades.MaxLevel);
                StabilizedMountUpgrade = Math.Clamp(stabilizedMountUpgrade, 0, FleetUpgrades.MaxLevel);
            }
        }

        internal readonly record struct Result(int Rounds, bool AttackRepelled);
        internal readonly record struct Volley(int Shots, double Chance, int Segments, int Damage);
        internal const string Cutter = "cuttinglaserturret";
        internal const int PulseCasualtyPercent = 15;
        private readonly record struct Impact(Vessel Target, FleetSystem Aim, float Damage, bool Smooth = false,
            bool HullOnly = false, bool Cutting = false, bool Pulse = false);

        internal static Volley Profile(string weapon, int round, int hullGrade) => weapon switch
        {
            "doublecoilgun" => new(2, .60, 1, 20),
            Cutter => new(1, 1, 1, 20),
            "pulselaser" => new(1, 1, 1, 6 + 4 * hullGrade),
            "flakcannon" => new(1, .60, 4, 5),
            "chaingun" => new(round == 1 ? 3 : 6, .40, 1, 8),
            "railgun" => new(1, .65, 2, 15),
            // Unrecognized armed turrets use the single coilgun's smooth fire profile.
            _ => new(1, .60, 1, 20)
        };

        private static float Efficiency(Vessel ship) => Efficiency(ship.Survivors, ship.Damage, ship.ReactorUpgrade);

        private static float Efficiency(int survivors, FleetDamage damage, int reactorUpgrade) => survivors * .25f *
            (damage[FleetSystem.Electrical] switch { 0 => 1f, 1 => .9f, 2 => .75f, _ => .5f }) *
            (1f + .08f * reactorUpgrade);

        internal static float PreviewEfficiency(FleetRecord ship)
        {
            int survivors = 4 - CountLosses(ship.CrewLossMask);
            return Efficiency(survivors, ship.Damage, ship.ReactorUpgrade);
        }

        internal static int Shots(string gun, int nominal, int round, int mechanical, ref int loading, int mechanicalUpgrade = 0)
        {
            if (gun == Cutter) return 1;
            int rate = Math.Clamp(mechanical switch { 0 => 100, 1 => 85, 2 => 65, _ => 40 } +
                12 * Math.Clamp(mechanicalUpgrade, 0, FleetUpgrades.MaxLevel), 25, 100);
            if (gun == "railgun")
            {
                loading = round == 1 ? 200 : loading + rate;
                if (loading < 200) return 0;
                loading -= 200;
                return 1;
            }
            loading += nominal * rate;
            int shots = loading / 100;
            loading %= 100;
            return shots;
        }

        private static double HitChance(double chance, Vessel target)
        {
            double lostEvasion = target.Disabled ? .5 : target.Damage[FleetSystem.Propulsion] switch
            { 0 => 0, 1 => .12, 2 => .30, _ => .50 };
            double damagedHullChance = chance + (1 - chance) * lostEvasion;
            return Math.Clamp(damagedHullChance - .08 * target.EngineUpgrade, .05, .99);
        }

        private static double EscapeChance(Vessel ship)
        {
            if (ship.Disabled) return 0;
            double chance = (ship.Cautious || ship.Guns.Length == 0 ? .8 : .45) *
                (ship.Damage[FleetSystem.Propulsion] switch { 0 => 1d, 1 => .8, _ => .45 });
            return Math.Clamp(chance + .06 * ship.EngineUpgrade + .08 * ship.EmergencyThrusterUpgrade, 0, .98);
        }

        private static double AimChance(double chance, Vessel ship) =>
            Math.Clamp(chance + .04 * ship.StabilizedMountUpgrade, .05, .99);

        internal static int PreviewStrength(FleetRecord ship, int slotId = -1, string weapon = null)
        {
            if (ship == null) return 0;
            var slots = FleetArmament.Slots(ship, slotId, weapon);
            return Firepower(FromShip(ship, slots.Where(s => s.Armed).Select(s => s.Weapon)));
        }

        internal static Vessel FromShip(FleetRecord ship, IEnumerable<string> guns) =>
            new Vessel(ship.Damage, guns, ship.CrewLossMask, ship.Merchant,
                hullUpgrade: ship.HullUpgrade, engineUpgrade: ship.EngineUpgrade, reactorUpgrade: ship.ReactorUpgrade,
                mechanicalUpgrade: ship.MechanicalUpgrade, bulkheadUpgrade: ship.BulkheadUpgrade,
                circuitBreakerUpgrade: ship.CircuitBreakerUpgrade, emergencyThrusterUpgrade: ship.EmergencyThrusterUpgrade,
                stabilizedMountUpgrade: ship.StabilizedMountUpgrade);

        internal static int Firepower(Vessel ship)
        {
            double total = 0;
            foreach (var gun in ship.Guns)
            {
                int loading = 0;
                for (int round = 1; round <= 4; round++)
                {
                    var p = Profile(gun, round, 0);
                    int shots = Shots(gun, p.Shots, round, ship.Damage[FleetSystem.Mechanical], ref loading, ship.MechanicalUpgrade);
                    // Firepower is rated against an intact hull.
                    total += shots * (gun == Cutter ? 2 : AimChance(p.Chance, ship)) * p.Segments * p.Damage;
                }
            }
            return (int)Math.Round(total * .25 * Efficiency(ship));
        }

        // Both sides commit their fire using the crew, weapons and targets present at round start.
        internal static Result Resolve(IReadOnlyList<Vessel> attackers, IReadOnlyList<Vessel> defenders,
            Random rng, float defenseSupport = 0)
        {
            int rounds = 0;
            int support = (int)MathF.Round(Math.Clamp(defenseSupport, 0, 10));
            var targets = new Dictionary<Vessel, Vessel>();
            var reload = attackers.Concat(defenders).ToDictionary(s => s, s => new int[s.Guns.Length]);
            for (int round = 1; round <= 4; round++)
            {
                var attack = attackers.Where(s => s.Present).ToArray();
                var defend = defenders.Where(s => s.Present).ToArray();
                if (attack.Length == 0 || defend.Length == 0) break;
                var hits = new List<Impact>();
                Fire(attack, defend, round, rng, hits, targets, reload, intercept: false);
                Fire(defend, attack, round, rng, hits, targets, reload, intercept: true);
                if (support > 0 && round == 1)
                    hits.Add(new Impact(attack[rng.Next(attack.Length)], FleetSystem.Propulsion, support));

                var previous = hits.Select(h => h.Target).Distinct().ToDictionary(s => s,
                    s => FleetDamage.Systems.Select(system => s.Damage[system]).ToArray());
                foreach (var hit in hits) Strike(hit, rng);
                foreach (var entry in previous)
                    EndRound(entry.Key, entry.Value, rng, hits.Count(h => h.Pulse && h.Target == entry.Key));
                foreach (var side in new[] { attack, defend })
                    foreach (var vessel in side.Where(s => s.Present && !s.Disabled))
                        if (vessel.Guns.Length == 0 || (vessel.Cautious ? vessel.Damage.Worst >= 2 :
                            vessel.Damage.Condition < 50 || vessel.Survivors == 1))
                            vessel.Withdrew = rng.NextDouble() < EscapeChance(vessel);
                rounds = round;
            }
            return new Result(rounds, !attackers.Any(s => s.Present && !s.Disabled && s.Guns.Length > 0));
        }

        private static void Fire(Vessel[] side, Vessel[] targets, int round, Random rng, List<Impact> hits,
            Dictionary<Vessel, Vessel> locks, Dictionary<Vessel, int[]> reload, bool intercept)
        {
            for (int i = 0; i < side.Length; i++)
            {
                var ship = side[i];
                if (!locks.TryGetValue(ship, out var target) || !target.Present)
                    locks[ship] = target = targets.OrderBy(s => s.Damage.Condition).First();
                var aim = intercept || target.Cautious ? FleetSystem.Propulsion :
                    i % 2 == 0 ? FleetSystem.Electrical : FleetSystem.Mechanical;
                float output = Efficiency(ship);
                for (int mount = 0; mount < ship.Guns.Length; mount++)
                {
                    var gun = ship.Guns[mount];
                    var p = Profile(gun, round, target.Damage[FleetSystem.Structure]);
                    int shots = Shots(gun, p.Shots, round, ship.Damage[FleetSystem.Mechanical], ref reload[ship][mount], ship.MechanicalUpgrade);
                    if (shots == 0) continue;
                    float harm = p.Damage * output;
                    if (gun == Cutter)
                    {
                        hits.Add(new Impact(target, aim, harm, Cutting: true));
                        continue;
                    }
                    double chance = AimChance(HitChance(p.Chance, target), ship);
                    if (gun is not ("pulselaser" or "flakcannon" or "chaingun" or "railgun"))
                    {
                        hits.Add(new Impact(target, aim, harm * shots * (float)chance, Smooth: true));
                        continue;
                    }
                    for (int shot = 0; shot < shots; shot++)
                    {
                        if (chance < 1 && rng.NextDouble() >= chance) continue;
                        for (int part = 0; part < p.Segments; part++)
                            hits.Add(new Impact(target, aim, harm, HullOnly: gun == "railgun" && part == 0, Pulse: gun == "pulselaser"));
                    }
                }
            }
        }

        private static void Strike(Impact hit, Random rng)
        {
            var ship = hit.Target.Damage;
            int hull = ship[FleetSystem.Structure];
            int cover = hull switch { 0 => 85, 1 => 65, 2 => 40, _ => 0 };
            float shell = hit.Cutting ? hit.Damage * 2 : hit.HullOnly ? hit.Damage : hit.Smooth ? hit.Damage * cover * .01f :
                rng.Next(100) < cover ? hit.Damage : 0;
            // Armor cannot absorb more than its remaining durability.
            shell = Math.Min(shell, ship.PreciseHealth(FleetSystem.Structure));
            shell = MathF.Round(shell * 10) * .1f;
            ship.SetHealth(FleetSystem.Structure, ship.PreciseHealth(FleetSystem.Structure) - shell);
            if (hit.HullOnly) return;
            // Each point of the cutter's base damage spends two points of hull.
            // Only the unused part can continue into internal systems, at normal strength.
            float internalDamage = hit.Damage - (hit.Cutting ? shell * .5f : shell);
            if (internalDamage > .049f)
            {
                var intact = FleetDamage.Systems.Where(s => s != FleetSystem.Structure && ship.PreciseHealth(s) > 0).ToArray();
                var system = intact.Length == 0 ? FleetSystem.Structure :
                    ship.PreciseHealth(hit.Aim) > 0 && (hit.Smooth || rng.NextDouble() < .65) ? hit.Aim : intact[rng.Next(intact.Length)];
                var target = hit.Target;
                float protectedDamage = internalDamage * (1f - .08f * target.BulkheadUpgrade);
                if (system == FleetSystem.Electrical)
                    protectedDamage *= 1f - .12f * target.CircuitBreakerUpgrade;
                ship.SetHealth(system, ship.PreciseHealth(system) - protectedDamage);
            }
        }

        private static void EndRound(Vessel ship, int[] previous, Random rng, int pulseHits)
        {
            int severity = FleetDamage.Systems.Where(s => ship.Damage[s] > previous[(int)s])
                .Select(s => ship.Damage[s]).DefaultIfEmpty().Max();
            double casualty = severity switch { 3 => .60, 2 => .18, _ => 0 };
            // Combine independent chances into a single loss roll, capped at one slot per round.
            if (pulseHits > 0) casualty = 1 - (1 - casualty) * Math.Pow(1 - PulseCasualtyPercent / 100d, pulseHits);
            if (ship.Survivors > 0 && rng.NextDouble() < casualty)
            {
                var alive = Enumerable.Range(0, 4).Where(slot => (ship.CrewLossMask & (1 << slot)) == 0).ToArray();
                ship.CrewLossMask |= 1 << alive[rng.Next(alive.Length)];
            }
            int electrical = ship.Damage[FleetSystem.Electrical];
            if (electrical >= 2 && electrical > previous[(int)FleetSystem.Electrical] &&
                rng.NextDouble() < (electrical == 3 ? .40 : .20))
            {
                ship.Damage.PendingFire = true;
                ship.Damage.SetHealth(FleetSystem.Electrical, ship.Damage.PreciseHealth(FleetSystem.Electrical) - 5);
            }
        }
    }
}
