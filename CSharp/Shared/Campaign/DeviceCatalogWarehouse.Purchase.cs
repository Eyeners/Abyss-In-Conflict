using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Networking;
using HarmonyLib;

namespace AIC.Components
{
    internal static partial class DeviceCatalogWarehouse
    {
        private static void InstallPurchase(Harmony harmony, Type entryType) =>
            harmony.Patch(AccessTools.Method(entryType, "Purchase", new[] { typeof(Character), typeof(Client) }),
                transpiler: new HarmonyMethod(typeof(DeviceCatalogWarehouse), nameof(RoutePurchase)));

        // Keep the DLC's blueprint creation, including overridden blueprints and its network event.
        // Outside an accessible player warehouse the original purchase runs from its first instruction.
        private static IEnumerable<CodeInstruction> RoutePurchase(IEnumerable<CodeInstruction> instructions,
            ILGenerator generator, MethodBase __originalMethod)
        {
            var code = instructions.ToList();
            var payment = AccessTools.Method(typeof(CampaignMode), nameof(CampaignMode.TryPurchase), new[] { typeof(Client), typeof(int) });
            int pay = code.FindIndex(c => c.Calls(payment));
            if (pay < 0 || pay + 1 >= code.Count || code[pay + 1].operand is not System.Reflection.Emit.Label success ||
                (code[pay + 1].opcode != OpCodes.Brtrue && code[pay + 1].opcode != OpCodes.Brtrue_S))
                throw new InvalidOperationException("Could not locate the catalog's successful purchase branch.");
            var entry = __originalMethod.DeclaringType;
            var native = generator.DefineLabel();
            var warehouse = generator.DefineLabel();
            code[0].labels.Add(native);

            yield return CodeInstruction.LoadArgument(0);
            yield return CodeInstruction.LoadArgument(1);
            yield return CodeInstruction.LoadArgument(2);
            yield return CodeInstruction.Call(typeof(DeviceCatalogWarehouse), nameof(CatalogPort));
            yield return new CodeInstruction(OpCodes.Dup);
            yield return new CodeInstruction(OpCodes.Brtrue, warehouse);
            yield return new CodeInstruction(OpCodes.Pop);
            yield return new CodeInstruction(OpCodes.Br, native);

            yield return CodeInstruction.LoadArgument(1).WithLabels(warehouse);
            yield return CodeInstruction.LoadArgument(2);
            yield return CodeInstruction.LoadArgument(0);
            yield return CodeInstruction.LoadField(entry, "cost");
            yield return CodeInstruction.LoadArgument(0);
            yield return CodeInstruction.LoadField(entry, "resourceCosts");
            yield return CodeInstruction.LoadArgument(0);
            yield return CodeInstruction.Call(entry, "IsResearched");
            yield return CodeInstruction.Call(typeof(DeviceCatalogWarehouse), nameof(TryPay));
            yield return new CodeInstruction(OpCodes.Brtrue, success);
            yield return new CodeInstruction(OpCodes.Ret);
            foreach (var instruction in code) yield return instruction;
        }

        private static bool TryPay(Location port, Character actor, Client client, int price,
            IEnumerable<UpgradeResourceCost> costs, bool researched)
        {
            // The multiplayer button already sent its native request. Only the server issues the blueprint.
            if (GameMain.NetworkMember?.IsClient == true || !researched || actor?.Inventory == null ||
                Entity.Spawner == null || GameMain.GameSession?.Campaign is not { } campaign || !campaign.CanAfford(price, client))
                return false;
            if (!costs.Any(c => c.Amount > 0)) return campaign.TryPurchase(client, price);

            var stock = FleetCrates.WarehouseStock(port);
            var materials = DeviceCatalogMaterials.From(CargoManager.FindAllItemsOnPlayerAndAllowedSubs(actor), stock);
            if (!materials.TryPlan(costs, out var physical, out var stored)) return false;

            bool PayAndRemove()
            {
                if (physical.Any(item => item.Removed || item.IsInRemoveQueue) || !campaign.TryPurchase(client, price)) return false;
                foreach (var item in physical) Entity.Spawner.AddItemToRemoveQueue(item);
                if (physical.Count > 0 && GameMain.IsMultiplayer) actor.Inventory.CreateNetworkEvent();
                return true;
            }

            if (stored.Count == 0)
            {
                if (!PayAndRemove()) return false;
            }
            else
            {
                // Spend ordinary pieces first, retaining individual saved equipment for as long as possible.
                var states = new List<XElement>();
                foreach (var (id, amount) in stored)
                {
                    var saved = FleetCrates.SavedPieces(port, id);
                    int ordinary = stock[id] - saved.Count;
                    if (amount > ordinary) states.AddRange(saved.Take(amount - ordinary));
                }
                if (!FleetCrates.TakeWarehousePieces(port, stored, states, PayAndRemove)) return false;
            }
            InvalidateStock(port);
            return true;
        }
    }
}
