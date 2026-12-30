#if CLIENT
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using Barotrauma;
using HarmonyLib;

namespace AIC.Components
{
    internal static class FleetCrateSecurity
    {
        private static MethodInfo contribution;

        internal static void Install(Harmony harmony)
        {
            var page = AccessTools.TypeByName("HomeAndHarbor.OutpostResourcesUI");
            contribution = AccessTools.Method(page, "GetResourceContributionText",
                new[] { typeof(ItemPrefab), typeof(int), typeof(bool) });
            harmony.Patch(contribution, transpiler: new HarmonyMethod(typeof(FleetCrateSecurity), nameof(UseStockUnits)));
        }

        internal static string Contribution(object page, ItemPrefab goods, int pieces, bool depleted = false) =>
            (string)contribution.Invoke(page, new object[] { goods, pieces, depleted });

        // Vanilla divides the displayed physical count by ItemRatio. Boxed goods have ten pieces
        // per vanilla item. Keep the native resource matching, depleted flag, labels and formatting.
        private static IEnumerable<CodeInstruction> UseStockUnits(IEnumerable<CodeInstruction> instructions)
        {
            var getRatio = AccessTools.PropertyGetter(AccessTools.TypeByName("HomeAndHarbor.Resources.ItemResource"), "ItemRatio");
            var physicalRatio = AccessTools.Method(typeof(FleetCrates), nameof(FleetCrates.PhysicalRatio));
            var format = AccessTools.Method(contribution.DeclaringType, "FormatAmount");
            var stockFormat = AccessTools.Method(typeof(FleetCrateSecurity), nameof(FormatContribution));
            var code = new List<CodeInstruction>(instructions);
            for (int i = 0; i < code.Count; i++)
            {
                var instruction = code[i];
                if (instruction.Calls(getRatio) && i + 1 < code.Count && code[i + 1].opcode == OpCodes.Div)
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_1).MoveLabelsFrom(instruction);
                    yield return new CodeInstruction(OpCodes.Call, physicalRatio);
                }
                else if (instruction.Calls(format))
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_1).MoveLabelsFrom(instruction);
                    yield return new CodeInstruction(OpCodes.Call, stockFormat);
                }
                else yield return instruction;
            }
        }

        private static string FormatContribution(float value, ItemPrefab goods) =>
            FleetCrates.PackSize(goods) > 1
                ? value.ToString("0.###", CultureInfo.CurrentCulture)
                : ((float)System.Math.Round(value, 1)).ToString(CultureInfo.CurrentCulture);
    }
}
#endif
