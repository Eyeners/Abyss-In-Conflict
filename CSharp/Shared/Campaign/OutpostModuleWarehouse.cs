using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Barotrauma;
using Barotrauma.Networking;
using HarmonyLib;

namespace AIC.Components
{
    internal static class OutpostModuleWarehouse
    {
        private static readonly Type Builder = AccessTools.TypeByName("HomeAndHarbor.OutpostBuilder");
        private static readonly PropertyInfo ResourceCosts = AccessTools.Property(
            AccessTools.TypeByName("HomeAndHarbor.PurchasableOutpostModulePrefab"), "ResourceCosts");

        internal static void Install(Harmony harmony)
        {
            if (Builder == null || ResourceCosts == null) return;
            harmony.Patch(AccessTools.Method(Builder, "HasRequiredResources"),
                prefix: new HarmonyMethod(typeof(OutpostModuleWarehouse), nameof(HasRequiredResources)));
            harmony.Patch(AccessTools.Method(Builder, "TryTakeResources"),
                prefix: new HarmonyMethod(typeof(OutpostModuleWarehouse), nameof(TryTakeResources)));
        }

        private static bool TryAccess(Client client, out Character actor, out Location port)
        {
            actor = client?.Character ?? Character.Controlled;
            port = Level.Loaded?.StartLocation;
            var station = Level.Loaded?.StartOutpost;
            if (actor == null || station == null || port == null || !Level.IsLoadedOutpost ||
                GameMain.GameSession?.Campaign?.Map?.CurrentLocation != port || !FleetMarkets.IsOwnedPort(port) ||
                !FleetTradeSettlement.CanUseOutpost(actor, client) ||
                !FleetWarehouse.AtWarehouseDock(actor.CurrentHull?.Submarine ?? actor.Submarine, station))
            {
                actor = null;
                port = null;
                return false;
            }
            return true;
        }

        private static DeviceCatalogMaterials Plan(object module, Character actor, Location port)
        {
            var physical = CargoManager.FindAllItemsOnPlayerAndAllowedSubs(actor);
            return DeviceCatalogMaterials.From(physical, FleetWarehouse.OverviewStock(port, out _));
        }

        private static bool HasRequiredResources(object __0, Client __1, ref bool __result)
        {
            if (!TryAccess(__1, out var actor, out var port)) return true;
            var costs = (IEnumerable<UpgradeResourceCost>)ResourceCosts.GetValue(__0);
            __result = Plan(__0, actor, port).CanSupply(costs);
            return false;
        }

        private static bool TryTakeResources(object __0, ref IReadOnlyList<ItemPrefab> __1, Client __2, ref bool __result)
        {
            if (!TryAccess(__2, out var actor, out var port)) return true;
            var costs = ((IEnumerable<UpgradeResourceCost>)ResourceCosts.GetValue(__0)).ToArray();
            var materials = Plan(__0, actor, port);
            if (!materials.TryPlan(costs, out var physical, out var stored))
            {
                __1 = new List<ItemPrefab>();
                __result = false;
                return false;
            }
            if (stored.Count == 0) return true;

            var stock = FleetCrates.WarehouseStock(port);
            var saved = new List<System.Xml.Linq.XElement>();
            foreach (var (id, amount) in stored)
            {
                var pieces = FleetCrates.SavedPieces(port, id);
                int ordinary = stock.GetValueOrDefault(id) - pieces.Count;
                if (amount > ordinary) saved.AddRange(pieces.Take(amount - ordinary));
            }

            var taken = physical.Select(item => item.Prefab).ToList();
            foreach (var (id, amount) in stored) taken.AddRange(Enumerable.Repeat(ItemPrefab.Prefabs[id], amount));
            bool RemovePhysical()
            {
                if (physical.Any(item => item.Removed || item.IsInRemoveQueue)) return false;
                foreach (var item in physical) Entity.Spawner.AddItemToRemoveQueue(item);
                if (physical.Count > 0 && GameMain.IsMultiplayer) actor.Inventory.CreateNetworkEvent();
                return true;
            }

            __result = FleetCrates.TakeWarehousePieces(port, stored, saved, RemovePhysical);
            __1 = __result ? taken : new List<ItemPrefab>();
            return false;
        }
    }
}
