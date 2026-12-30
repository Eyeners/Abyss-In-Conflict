using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;

namespace AIC.Components
{
    internal enum FleetSystem { Structure, Electrical, Mechanical, Propulsion }

    internal sealed class FleetDamage
    {
        internal static readonly FleetSystem[] Systems = Enum.GetValues<FleetSystem>();
        internal const int MaxHealth = 100;
        private readonly int[] tenths = { 1000, 1000, 1000, 1000 };
        internal bool PendingFire;

        internal int Health(FleetSystem system) => (int)MathF.Round(PreciseHealth(system));
        internal float PreciseHealth(FleetSystem system) => tenths[(int)system] * .1f;
        internal void SetHealth(FleetSystem system, float value)
        {
            if (!float.IsFinite(value)) return;
            tenths[(int)system] = (int)MathF.Round(Math.Clamp(value, 0, MaxHealth) * 10);
            if (system == FleetSystem.Electrical && this[system] < 2) PendingFire = false;
        }

        internal int this[FleetSystem system]
        {
            get => tenths[(int)system] switch { <= 200 => 3, <= 550 => 2, <= 820 => 1, _ => 0 };
            set => SetHealth(system, value switch { <= 0 => 100, 1 => 70, 2 => 42, _ => 0 });
        }
        internal int Worst => Systems.Max(s => this[s]);
        internal int Condition => tenths.Sum() switch { 0 => 0, 4000 => 100, int total => Math.Clamp((int)Math.Round(total / 40d), 1, 99) };
        internal bool Immobilized => this[FleetSystem.Propulsion] == 3 ||
            (this[FleetSystem.Structure] == 3 && this[FleetSystem.Mechanical] >= 2);
        internal float WeaponFactor => Math.Max(.08f, 1f -
            .12f * this[FleetSystem.Electrical] - .10f * this[FleetSystem.Mechanical] -
            .07f * this[FleetSystem.Propulsion] - .035f * this[FleetSystem.Structure]);
        internal float RiskMultiplier => 1f + .25f * Systems.Count(s => this[s] >= 2);
        internal float PassageMultiplier => this[FleetSystem.Propulsion] >= 2 ? 1.75f :
            (this[FleetSystem.Mechanical] >= 2 || this[FleetSystem.Electrical] >= 2 ? 1.25f : 1f);

        // Each incident distributes its damage over the vessel. Exposed systems are still occasionally hit twice.
        internal int Hit(int steps, Random rng)
        {
            if (steps <= 0) return 0;
            int severity = 0;
            if (Worst >= 2) steps++;
            int electrical = this[FleetSystem.Electrical];
            // A short circuit during a fresh incident can spread the damage to a second compartment.
            if (electrical >= 2 && rng.NextDouble() < (electrical == 3 ? .40 : .20))
            {
                steps++;
                PendingFire = true;
            }
            for (int i = 0; i < steps; i++)
            {
                int Weight(int grade) => grade switch { 0 => 18, 1 => 5, 2 => 1, _ => 0 };
                int total = Systems.Sum(s => Weight(this[s]));
                if (total == 0) break;
                int roll = rng.Next(total);
                foreach (var system in Systems)
                {
                    roll -= Weight(this[system]);
                    if (roll >= 0) continue;
                    this[system]++;
                    severity = Math.Max(severity, this[system]);
                    break;
                }
            }
            return severity;
        }

        internal XElement Save() => new XElement("damage", Systems.Select(s => new XAttribute(s.ToString(), this[s])),
            Systems.Select(s => new XAttribute("hp" + s, tenths[(int)s] / 10m)),
            PendingFire ? new XAttribute("fire", true) : null);

        internal static FleetDamage Read(XElement data, int legacyCondition = 100)
        {
            var damage = new FleetDamage();
            if (data != null)
            {
                foreach (var system in Systems)
                {
                    if (float.TryParse((string)data.Attribute("hp" + system), NumberStyles.Float, CultureInfo.InvariantCulture,
                        out float hp) && float.IsFinite(hp)) damage.SetHealth(system, hp);
                    else if (int.TryParse((string)data.Attribute(system.ToString()), out int grade)) damage[system] = grade;
                }
                damage.PendingFire = damage[FleetSystem.Electrical] >= 2 && (bool?)data.Attribute("fire") == true;
                return damage;
            }
            int steps = (int)Math.Round((100 - Math.Clamp(legacyCondition, 0, 100)) * .12);
            for (int i = 0; i < steps; i++) damage[Systems[i % Systems.Length]]++;
            return damage;
        }

        internal bool FieldRepair(FleetRecord owner)
        {
            foreach (var system in Systems)
            {
                if (this[system] != 1) continue;
                // The mechanic and engineer are crew slots one and two. Either can assist with power or hull work.
                int repairCrew = system switch { FleetSystem.Electrical => 4, FleetSystem.Mechanical => 2, _ => 6 };
                if ((owner.CrewLossMask & repairCrew) == repairCrew) continue;
                string material = system switch
                {
                    FleetSystem.Structure => owner.Cargo.ContainsKey("steel") || owner.RetailStock.ContainsKey("steel")
                        ? "steel" : "weldingfueltank",
                    FleetSystem.Electrical => "copper",
                    FleetSystem.Mechanical => "rubber",
                    _ => "steel"
                };
                var stores = owner.Cargo.ContainsKey(material) ? owner.Cargo : owner.RetailStock;
                if (!stores.TryGetValue(material, out int amount) || amount < 1) continue;
                if (amount == 1) stores.Remove(material);
                else stores[material] = amount - 1;
                this[system] = 0;
                return true;
            }
            return false;
        }

        internal bool AssistRepair(FleetRecord supplier)
        {
            foreach (var system in Systems.OrderByDescending(s => this[s]))
            {
                int severity = this[system];
                if (severity == 0) continue;
                string material = system switch
                {
                    FleetSystem.Structure => supplier.Cargo.ContainsKey("steel") || supplier.RetailStock.ContainsKey("steel")
                        ? "steel" : "weldingfueltank",
                    FleetSystem.Electrical => "copper",
                    FleetSystem.Mechanical => "rubber",
                    _ => "steel"
                };
                var stores = supplier.Cargo.ContainsKey(material) ? supplier.Cargo : supplier.RetailStock;
                if (!stores.TryGetValue(material, out int amount) || amount < 1) continue;
                if (amount == 1) stores.Remove(material);
                else stores[material] = amount - 1;
                this[system] = severity - 1;
                return true;
            }
            return false;
        }

        internal bool CanAssistRepair(FleetRecord supplier) => supplier != null && Systems.Any(system =>
        {
            if (this[system] == 0) return false;
            string material = system switch
            {
                FleetSystem.Structure => "steel",
                FleetSystem.Electrical => "copper",
                FleetSystem.Mechanical => "rubber",
                _ => "steel"
            };
            return HasMaterial(supplier.Cargo, material) || HasMaterial(supplier.RetailStock, material) ||
                system == FleetSystem.Structure && (HasMaterial(supplier.Cargo, "weldingfueltank") ||
                    HasMaterial(supplier.RetailStock, "weldingfueltank"));
        });

        private static bool HasMaterial(Dictionary<string, int> stores, string item) =>
            stores.TryGetValue(item, out int amount) && amount > 0;
    }
}
