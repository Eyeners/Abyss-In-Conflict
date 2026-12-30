#if CLIENT
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Emit;
using Barotrauma;
using HarmonyLib;

namespace AIC.Components
{
    internal static class GdfTechnologyUnlocks
    {
        internal static void Install(Harmony harmony)
        {
            var ui = AccessTools.TypeByName("HomeAndHarbor.TechnologyUI");
            if (ui != null)
                harmony.Patch(AccessTools.Method(ui, "CreatePrefabFrame"),
                    transpiler: new HarmonyMethod(typeof(GdfTechnologyUnlocks), nameof(ShowModuleUnlocks)));
        }

        private static ImmutableArray<LocalizedString> ForDisplay(Prefab technology, ImmutableArray<LocalizedString> existing)
        {
            if (technology.Identifier != "outpostessentials") return existing;
            LocalizedString Module(string id) => TextManager.GetWithVariable("technologyunlock.moduleswithlayout",
                "[layout]", TextManager.Get("submarine.name." + id));
            return existing.Add(Module("aic_gdf_fleetcommand")).Add(Module("aic_gdf_marinemanagement"));
        }

        // The DLC reads the same array for the card, its overflow test, and the expanded tooltip.
        private static IEnumerable<CodeInstruction> ShowModuleUnlocks(IEnumerable<CodeInstruction> instructions,
            MethodBase original, ILGenerator generator)
        {
            var field = AccessTools.Field(original.GetParameters()[0].ParameterType, "UnlockTexts");
            var display = generator.DeclareLocal(field.FieldType);
            yield return new CodeInstruction(OpCodes.Ldarg_0);
            yield return new CodeInstruction(OpCodes.Ldarg_0);
            yield return new CodeInstruction(OpCodes.Ldfld, field);
            yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(GdfTechnologyUnlocks), nameof(ForDisplay)));
            yield return new CodeInstruction(OpCodes.Stloc, display);
            foreach (var instruction in instructions)
            {
                if (Equals(instruction.operand, field) &&
                    (instruction.opcode == OpCodes.Ldfld || instruction.opcode == OpCodes.Ldflda))
                {
                    yield return new CodeInstruction(OpCodes.Pop).MoveLabelsFrom(instruction).MoveBlocksFrom(instruction);
                    yield return new CodeInstruction(instruction.opcode == OpCodes.Ldflda ? OpCodes.Ldloca : OpCodes.Ldloc, display);
                }
                else yield return instruction;
            }
        }
    }
}
#endif
