using System;
using System.Linq;
using System.Reflection;
using Barotrauma;
using Barotrauma.Items.Components;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    internal static partial class FleetCrates
    {
        private static readonly Identifier StationHarvest = "aic_stationharvest".ToIdentifier();

        private static void InstallHarvest(Harmony harmony)
        {
            // This is Growable's local spawn function, shared by fruit and seeds.
            var spawn = typeof(Growable).GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
                .Single(m => m.Name.Contains("g__SpawnItem|") && m.GetParameters().Length == 4);
            harmony.Patch(spawn, prefix:new HarmonyMethod(typeof(FleetCrates), nameof(Harvest)));
        }

        private static bool Harvest(Item __0, ProducedItem __1, Vector2 __2, Planter __3)
        {
            if (__0.Submarine?.Info?.IsOutpost != true || Entity.Spawner == null ||
                ReferenceEquals(AccessTools.Field(typeof(Growable), "ProducedSeed").GetValue(__0.GetComponent<Growable>()), __1))
                return true;
            var goods = __1.Prefab;
            if (PrefabFor(goods) == null) return true;
            // Keep effects authored for a live crop (e.g. mutating its condition) on that original item.
            if (__1.StatusEffects.Count > 0 ||
                goods.ConfigElement.Descendants().Any(x => x.Name.LocalName == "StatusEffect" &&
                    string.Equals(x.GetAttributeString("type", ""), "OnProduceSpawned", StringComparison.OrdinalIgnoreCase))) return true;
            var cost = __1.FertilizerConsumedPerFruiting;
            if (cost > 0) __3.Fertilizer -= cost;
            var level = Level.Loaded;
            bool stationHarvest = Level.IsLoadedOutpost && level.StartOutpost == __0.Submarine &&
                FleetMarkets.IsOwnedPort(level.StartLocation);
            Entity.Spawner.AddItemToSpawnQueue(Prefab, __2, onSpawned: box =>
            {
                Configure(box, goods, BoxSize, privateFreight: !stationHarvest);
                if (stationHarvest)
                {
                    box.AddTag(StationHarvest);
                    FleetTradeDelivery.ClearOwnership(box);
                }
                else InheritFreightOrigin(box, __0);
            });
            return false;
        }
    }
}
