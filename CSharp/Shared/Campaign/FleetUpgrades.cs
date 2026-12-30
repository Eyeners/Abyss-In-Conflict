using System;
using Barotrauma;
using Barotrauma.Networking;

namespace AIC.Components
{
    internal enum FleetUpgrade { Structure, Electrical, Propulsion, Mechanical }

    internal enum FleetUpgradeProject
    {
        ReinforcedHull,
        CompartmentalizedBulkheads,
        AuxiliaryReactor,
        CircuitBreakers,
        ManeuveringThrusters,
        EmergencyThrusters,
        RapidCycling,
        StabilizedMounts
    }

    internal static class FleetUpgrades
    {
        internal const int MaxLevel = 3;

        internal static FleetUpgradeProject[] Projects(FleetUpgrade category) => category switch
        {
            FleetUpgrade.Structure => new[]
            {
                FleetUpgradeProject.ReinforcedHull,
                FleetUpgradeProject.CompartmentalizedBulkheads
            },
            FleetUpgrade.Electrical => new[]
            {
                FleetUpgradeProject.AuxiliaryReactor,
                FleetUpgradeProject.CircuitBreakers
            },
            FleetUpgrade.Propulsion => new[]
            {
                FleetUpgradeProject.ManeuveringThrusters,
                FleetUpgradeProject.EmergencyThrusters
            },
            FleetUpgrade.Mechanical => new[]
            {
                FleetUpgradeProject.RapidCycling,
                FleetUpgradeProject.StabilizedMounts
            },
            _ => Array.Empty<FleetUpgradeProject>()
        };

        internal static FleetUpgrade Category(FleetUpgradeProject project) => project switch
        {
            FleetUpgradeProject.ReinforcedHull or FleetUpgradeProject.CompartmentalizedBulkheads => FleetUpgrade.Structure,
            FleetUpgradeProject.AuxiliaryReactor or FleetUpgradeProject.CircuitBreakers => FleetUpgrade.Electrical,
            FleetUpgradeProject.ManeuveringThrusters or FleetUpgradeProject.EmergencyThrusters => FleetUpgrade.Propulsion,
            FleetUpgradeProject.RapidCycling or FleetUpgradeProject.StabilizedMounts => FleetUpgrade.Mechanical,
            _ => FleetUpgrade.Structure
        };

        internal static string CategoryKey(FleetUpgrade category) => category switch
        {
            FleetUpgrade.Structure => "structure",
            FleetUpgrade.Electrical => "electrical",
            FleetUpgrade.Propulsion => "propulsion",
            FleetUpgrade.Mechanical => "mechanical",
            _ => "structure"
        };

        internal static FleetUpgradeProject PrimaryProject(FleetUpgrade category) => category switch
        {
            FleetUpgrade.Structure => FleetUpgradeProject.ReinforcedHull,
            FleetUpgrade.Electrical => FleetUpgradeProject.AuxiliaryReactor,
            FleetUpgrade.Propulsion => FleetUpgradeProject.ManeuveringThrusters,
            FleetUpgrade.Mechanical => FleetUpgradeProject.RapidCycling,
            _ => FleetUpgradeProject.ReinforcedHull
        };

        internal static int Level(FleetRecord ship, FleetUpgradeProject project) => project switch
        {
            FleetUpgradeProject.ReinforcedHull => ship.HullUpgrade,
            FleetUpgradeProject.CompartmentalizedBulkheads => ship.BulkheadUpgrade,
            FleetUpgradeProject.AuxiliaryReactor => ship.ReactorUpgrade,
            FleetUpgradeProject.CircuitBreakers => ship.CircuitBreakerUpgrade,
            FleetUpgradeProject.ManeuveringThrusters => ship.EngineUpgrade,
            FleetUpgradeProject.EmergencyThrusters => ship.EmergencyThrusterUpgrade,
            FleetUpgradeProject.RapidCycling => ship.MechanicalUpgrade,
            FleetUpgradeProject.StabilizedMounts => ship.StabilizedMountUpgrade,
            _ => 0
        };

        internal static int InstalledProjects(FleetRecord ship, FleetUpgrade category)
        {
            int count = 0;
            foreach (var project in Projects(category))
                if (Level(ship, project) > 0) count++;
            return count;
        }

        internal static string ProjectKey(FleetUpgradeProject project) => project switch
        {
            FleetUpgradeProject.ReinforcedHull => "reinforcedhull",
            FleetUpgradeProject.CompartmentalizedBulkheads => "bulkheads",
            FleetUpgradeProject.AuxiliaryReactor => "auxiliaryreactor",
            FleetUpgradeProject.CircuitBreakers => "circuitbreakers",
            FleetUpgradeProject.ManeuveringThrusters => "maneuveringthrusters",
            FleetUpgradeProject.EmergencyThrusters => "emergencythrusters",
            FleetUpgradeProject.RapidCycling => "rapidcycling",
            FleetUpgradeProject.StabilizedMounts => "stabilizedmounts",
            _ => "reinforcedhull"
        };

        internal static int Price(FleetUpgradeProject project, int currentLevel)
        {
            int basePrice = project switch
            {
                FleetUpgradeProject.ReinforcedHull => 3500,
                FleetUpgradeProject.CompartmentalizedBulkheads => 3000,
                FleetUpgradeProject.AuxiliaryReactor => 4000,
                FleetUpgradeProject.CircuitBreakers => 2750,
                FleetUpgradeProject.ManeuveringThrusters => 3000,
                FleetUpgradeProject.EmergencyThrusters => 2750,
                FleetUpgradeProject.RapidCycling => 3250,
                FleetUpgradeProject.StabilizedMounts => 3000,
                _ => 0
            };
            return basePrice * (currentLevel + 1);
        }

        internal static string Purchase(Location port, FleetRecord ship, FleetUpgradeProject project, int quotedPrice, Client payer)
        {
            if (GameMain.NetworkMember?.IsClient == true || ship == null || !ship.PlayerOwned ||
                !FleetHeadquarters.Accessible(port)) return "denied";
            if (ship.Port != port.LocationIndex) return "dock";
            int current = Level(ship, project);
            if (current >= MaxLevel || !Enum.IsDefined(typeof(FleetUpgradeProject), project)) return "refused";
            int price = Price(project, current);
            if (price != quotedPrice) return "upgradepricechanged";
            if (!FleetHeadquarters.Pay(port, price, payer)) return "funds";
            switch (project)
            {
                case FleetUpgradeProject.ReinforcedHull: ship.HullUpgrade++; break;
                case FleetUpgradeProject.CompartmentalizedBulkheads: ship.BulkheadUpgrade++; break;
                case FleetUpgradeProject.AuxiliaryReactor: ship.ReactorUpgrade++; break;
                case FleetUpgradeProject.CircuitBreakers: ship.CircuitBreakerUpgrade++; break;
                case FleetUpgradeProject.ManeuveringThrusters: ship.EngineUpgrade++; break;
                case FleetUpgradeProject.EmergencyThrusters: ship.EmergencyThrusterUpgrade++; break;
                case FleetUpgradeProject.RapidCycling: ship.MechanicalUpgrade++; break;
                case FleetUpgradeProject.StabilizedMounts: ship.StabilizedMountUpgrade++; break;
                default: return "refused";
            }
            FleetCampaign.Changed();
            return "upgraded";
        }
    }
}
