using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using HarmonyLib;

namespace AIC.Components
{
    internal static partial class DeviceCatalogWarehouse
    {
        private static FieldInfo parentCatalog;

        internal static void Install(Harmony harmony)
        {
            var catalog = AccessTools.TypeByName("HomeAndHarbor.ItemCatalog");
            var entry = AccessTools.Inner(catalog, "CatalogItem");
            parentCatalog = AccessTools.Field(entry, "catalog");
            InstallPurchase(harmony, entry);
#if CLIENT
            harmony.Patch(AccessTools.Method(entry, "HasResources"),
                prefix: new HarmonyMethod(typeof(DeviceCatalogWarehouse), nameof(CheckAvailability)));
            harmony.Patch(AccessTools.Method(entry, "UpdateGUI"),
                transpiler: new HarmonyMethod(typeof(DeviceCatalogWarehouse), nameof(IncludeStoredCounts)));
            harmony.Patch(AccessTools.Method(catalog, "ClientEventRead"),
                postfix: new HarmonyMethod(typeof(DeviceCatalogWarehouse), nameof(RefreshAfterCatalogEvent)));
#endif
        }

        private static Location CatalogPort(object entry, Character actor, Client client = null)
        {
            if (actor?.Inventory == null || actor.Removed || actor.IsIncapacitated || !actor.CanInteract ||
                actor.TeamID != CharacterTeamType.Team1 || !Level.IsLoadedOutpost ||
                !FleetWarehouse.AtWarehouseDock(actor.CurrentHull?.Submarine, Level.Loaded.StartOutpost) ||
                parentCatalog.GetValue(entry) is not ItemComponent component || component.Item.Prefab.Identifier != "devicecatalog" ||
                !actor.HeldItems.Contains(component.Item) || !FleetTradeSettlement.CanUseOutpost(actor, client)) return null;
            return Level.Loaded.StartLocation;
        }

        private static void InvalidateStock(Location port)
        {
#if CLIENT
            ClearPreview();
            FleetWarehouse.InvalidateOverview(port);
#endif
        }

#if CLIENT
        // The DLC passes the same physical enumeration to every card and its filters during a HUD refresh.
        private static IEnumerable<Item> previewPhysical;
        private static DeviceCatalogMaterials preview;
        private static Location previewPort;
        private static Character previewActor;

        internal static void ClearPreview()
        {
            previewPhysical = null;
            preview = null;
            previewPort = null;
            previewActor = null;
        }

        private static DeviceCatalogMaterials Preview(Location port, Character actor, IEnumerable<Item> physical)
        {
            physical ??= CargoManager.FindAllItemsOnPlayerAndAllowedSubs(actor);
            if (preview == null || previewPort != port || previewActor != actor || !ReferenceEquals(previewPhysical, physical))
            {
                var stock = FleetWarehouse.OverviewStock(port, out _);
                preview = DeviceCatalogMaterials.From(physical, stock);
                previewPort = port;
                previewActor = actor;
                previewPhysical = physical;
            }
            return preview;
        }

        private static bool CheckAvailability(object __instance, Character __0, Client __1, IEnumerable<Item> __2,
            List<UpgradeResourceCost> ___resourceCosts, int ___cost, ref bool __result)
        {
            var port = CatalogPort(__instance, __0, __1);
            if (port == null) return true;
            __result = (GameMain.GameSession?.Campaign?.CanAfford(___cost, __1) ?? true) &&
                Preview(port, __0, __2).CanSupply(___resourceCosts);
            return false;
        }

        private static IEnumerable<CodeInstruction> IncludeStoredCounts(IEnumerable<CodeInstruction> instructions)
        {
            int replaced = 0;
            foreach (var instruction in instructions)
            {
                if (instruction.operand is MethodInfo count && count.DeclaringType == typeof(Enumerable) &&
                    count.Name == nameof(Enumerable.Count) && count.IsGenericMethod && count.GetGenericArguments()[0] == typeof(Item) &&
                    count.GetParameters().Length == 2)
                {
                    replaced++;
                    yield return CodeInstruction.LoadArgument(0).MoveLabelsFrom(instruction);
                    yield return CodeInstruction.Call(typeof(DeviceCatalogWarehouse), nameof(CountForCard));
                }
                else yield return instruction;
            }
            if (replaced != 1) throw new InvalidOperationException("Could not locate the device catalog's material count.");
        }

        private static int CountForCard(IEnumerable<Item> physical, Func<Item, bool> matches, object entry)
        {
            var actor = Character.Controlled;
            return matches.Target is UpgradeResourceCost cost && CatalogPort(entry, actor) is { } port
                ? Preview(port, actor, physical).Count(cost)
                : physical.Count(matches);
        }

        private static void RefreshAfterCatalogEvent(ItemComponent __instance)
        {
            if (__instance.Item.Prefab.Identifier == "devicecatalog" && Level.IsLoadedOutpost)
                InvalidateStock(Level.Loaded.StartLocation);
        }
#endif
    }
}
