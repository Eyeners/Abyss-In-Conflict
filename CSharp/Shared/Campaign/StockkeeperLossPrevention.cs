using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Barotrauma;
using HarmonyLib;

namespace AIC.Components
{
    internal static class StockkeeperLossPrevention
    {
        private static readonly Type Generation = AccessTools.TypeByName("HomeAndHarbor.PassiveGenerationParams");
        private static readonly Type Manager = AccessTools.TypeByName("HomeAndHarbor.ResourceManager");
        private static readonly Type Station = AccessTools.TypeByName("HomeAndHarbor.PersistentOutpostData");
        private static readonly FieldInfo Probability = AccessTools.Field(Generation, "Probability");
        private static readonly FieldInfo LogTag = AccessTools.Field(Generation, "LogTextTag");
        private static readonly FieldInfo GenerationManager = AccessTools.Field(Generation, "manager");
        private static readonly FieldInfo StationData = AccessTools.Field(Manager, "OutpostData");
        private static readonly PropertyInfo PlayerOwned = AccessTools.Property(Station, "IsPlayerOwned");
        private static readonly FieldInfo Location = AccessTools.Field(Station, "Location");
        private static readonly FieldInfo Entities = AccessTools.Field(Station, "OutpostEntitiesElement");
        // The DLC replaces this XML when it saves the physical outpost. Assignment is checked live each shift.
        private static readonly ConditionalWeakTable<XElement, int[]> savedDesks = new();

        internal static void Install(Harmony harmony) =>
            harmony.Patch(AccessTools.Method(AccessTools.TypeByName("HomeAndHarbor.Resource"), "ProcessResourceGeneration"),
                transpiler: new HarmonyMethod(typeof(StockkeeperLossPrevention), nameof(AdjustChance)));

        private static IEnumerable<CodeInstruction> AdjustChance(IEnumerable<CodeInstruction> code)
        {
            // Replace only the probability read at the native roll, retaining its RNG, requirements and logs.
            foreach (var instruction in code)
            {
                if (instruction.LoadsField(Probability))
                {
                    yield return new CodeInstruction(OpCodes.Dup).MoveLabelsFrom(instruction);
                    yield return instruction;
                    yield return CodeInstruction.Call(typeof(StockkeeperLossPrevention), nameof(StaffedChance));
                }
                else yield return instruction;
            }
        }

        private static float StaffedChance(object generation, float probability)
        {
            if ((Identifier)LogTag.GetValue(generation) != "economylog.corruption" || GameMain.NetworkMember?.IsClient == true)
                return probability;
            var data = StationData.GetValue(GenerationManager.GetValue(generation));
            if (data == null || !(bool)PlayerOwned.GetValue(data)) return probability;

            var level = Level.Loaded;
            bool staffed = Level.IsLoadedOutpost && level.StartOutpost != null && Location.GetValue(data) == level.StartLocation
                ? StockkeeperStation.FindStaffed(level.StartOutpost) != null
                : Entities.GetValue(data) is XElement saved && savedDesks.GetValue(saved, ReadDeskIds)
                    .Any(id => StockkeeperStation.HasAvailableAssignee(data, id));
            return staffed ? probability * .2f : probability;
        }

        private static int[] ReadDeskIds(XElement outpost) => outpost.Elements("Item")
            .Where(item => item.GetAttributeIdentifier("identifier", Identifier.Empty) == StockkeeperStation.WorkstationId)
            .Select(item => item.GetChildElement("WorkstationComponent")?.GetAttributeInt("GeneratorId", 0) ?? 0)
            .Where(id => id > 0).ToArray();
    }
}
