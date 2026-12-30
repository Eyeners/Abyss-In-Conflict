#if CLIENT
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Barotrauma;
using Barotrauma.Items.Components;
using HarmonyLib;

namespace AIC.Components
{
    internal static partial class FleetWarehouse
    {
        // DrawInputOverLay asks whether a matching item exists outside the input slots.
        // Extend that one lookup. Vanilla draws the icon, quantity, and linked-cabinet hint.
        private static IEnumerable<CodeInstruction> IncludeLinkedMaterialHint(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            for (int i = 0; i < code.Count; i++)
            {
                yield return code[i];
                if (i < 3 || code[i].operand is not MethodInfo method || method.DeclaringType != typeof(Enumerable) ||
                    method.Name != nameof(Enumerable.Any) || !method.IsGenericMethod ||
                    method.GetGenericArguments()[0] != typeof(KeyValuePair<Identifier,List<Item>>) ||
                    code[i-2].opcode != OpCodes.Ldftn || code[i-2].operand is not MethodInfo predicate) continue;
                var requirement = AccessTools.GetDeclaredFields(predicate.DeclaringType)
                    .Single(field => field.FieldType == typeof(FabricationRecipe.RequiredItem));
                yield return CodeInstruction.LoadArgument(0);
                yield return new CodeInstruction(code[i-3].opcode, code[i-3].operand);
                yield return new CodeInstruction(OpCodes.Ldfld, requirement);
                yield return CodeInstruction.Call(typeof(FleetWarehouse), nameof(HasLinkedMaterial));
            }
        }

        private static bool HasLinkedMaterial(bool found, Fabricator machine, FabricationRecipe.RequiredItem need) =>
            found || (stockMachine == machine && stockActor == Character.Controlled && craftingLevel == Level.Loaded &&
                !machine.IsActive && need.ItemPrefabs.Any(prefab => craftingStock.TryGetValue(prefab.Identifier, out var lots) &&
                    lots.Any(lot => lot.Count > 0 && need.IsConditionSuitable(lot.Condition))));
    }
}
#endif

