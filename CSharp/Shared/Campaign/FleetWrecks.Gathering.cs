using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Barotrauma;
using HarmonyLib;

namespace AIC.Components
{
    internal static partial class FleetWrecks
    {
        private static readonly Identifier DiverStation = "divergathererworkstation".ToIdentifier();
        [ThreadStatic] private static Location gatheringPort;
        private static FieldInfo stationLocation;

        private static void InstallGathering(Harmony harmony)
        {
            var station = AccessTools.TypeByName("HomeAndHarbor.PersistentOutpostData");
            var generator = AccessTools.TypeByName("HomeAndHarbor.ResourceGenerator");
            var resource = AccessTools.TypeByName("HomeAndHarbor.Resources.ItemResource");
            stationLocation = AccessTools.Field(station, "Location");
            HarmonyMethod Hook(string method) => new HarmonyMethod(typeof(FleetWrecks), method);
            harmony.Patch(AccessTools.Method(generator, "Tick"), prefix: Hook(nameof(BeginGathering)),
                finalizer: Hook(nameof(EndGathering)));
            harmony.Patch(AccessTools.Method(resource, "Modify", new[] { typeof(Identifier), typeof(float) }),
                prefix: Hook(nameof(GatherFromWreck)));
        }

        private static void BeginGathering(object __0, Identifier ___DiminishingReturnIdentifier, out Location __state)
        {
            __state = gatheringPort;
            gatheringPort = !Client && ___DiminishingReturnIdentifier == DiverStation &&
                stationLocation.GetValue(__0) is Location port && RelayCampaign.Owns(port) ? port : null;
        }

        private static void EndGathering(Location __state) => gatheringPort = __state;

        private static bool GatherFromWreck(float __1)
        {
            if (gatheringPort == null || __1 <= 0f || Rand.Value(Rand.RandSync.Unsynced) >= .5f * Math.Min(1f, __1)) return true;
            foreach (var route in gatheringPort.Connections)
            {
                foreach (var wreck in OnRoute(route))
                {
                    if (IsAtSite(wreck)) continue;
                    // Only deduct an item after an actual station warehouse accepts it.
                    foreach (var id in wreck.Cargo.Keys.ToArray())
                    {
                        if (!Deposit(id)) continue;
                        Remove(wreck.Cargo, id, 1);
                        return false;
                    }
                    var found = new Dictionary<string,int>();
                    if (Draw(wreck, 35, 1, found) == 0) continue;
                    var recovered = found.Keys.First();
                    if (Deposit(recovered)) return false;
                    wreck.Cargo[recovered] = wreck.Cargo.GetValueOrDefault(recovered) + 1;
                }
            }
            return true;
        }

        private static bool Deposit(string id) => ItemPrefab.Prefabs.TryGet(id.ToIdentifier(), out var item) &&
            FleetMarkets.TryDepositSalvage(gatheringPort, item);
    }
}
