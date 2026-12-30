#if CLIENT
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    internal static class RelayMap
    {
        internal static Color ColorFor(RelayRecord relay)
            => GameMain.GameSession?.Campaign?.Factions.FirstOrDefault(f => f.Prefab.Identifier == relay.Faction.ToIdentifier())
                ?.Prefab.IconColor ?? Color.LightBlue;

        internal static void Install(Harmony harmony)
        {
            harmony.Patch(AccessTools.Method(typeof(GameSession), nameof(GameSession.StartRound), new[] {typeof(LevelData), typeof(bool)}),
                postfix: new HarmonyMethod(typeof(RelayNetwork), nameof(RelayNetwork.Refresh)));
            harmony.Patch(AccessTools.Method(typeof(CampaignUI), nameof(CampaignUI.SelectTab)),
                postfix: new HarmonyMethod(typeof(RelayMap), nameof(OnSelectTab)));
            harmony.Patch(AccessTools.Method(typeof(Map), "DrawConnection"),
                transpiler: new HarmonyMethod(typeof(RelayMap), nameof(ReadMapBeaconState)));
            var draw = AccessTools.GetDeclaredMethods(typeof(Map)).Single(m => m.Name.StartsWith("<DrawConnection>g__DrawIcon|"));
            harmony.Patch(draw, transpiler: new HarmonyMethod(typeof(RelayMap), nameof(TintIcon)));
        }

        private static void OnSelectTab(CampaignMode.InteractionType tab)
        {
            if (tab == CampaignMode.InteractionType.Map) RelayNetwork.Refresh();
        }

        // Count and draw the same native icon, even if vanilla refreshed the route flags after the relay snapshot.
        private static IEnumerable<CodeInstruction> ReadMapBeaconState(IEnumerable<CodeInstruction> instructions)
        {
            var hasBeacon = AccessTools.Field(typeof(LevelData), nameof(LevelData.HasBeaconStation));
            var isActive = AccessTools.Field(typeof(LevelData), nameof(LevelData.IsBeaconActive));
            var hasMapBeacon = AccessTools.Method(typeof(RelayMap), nameof(HasMapBeacon));
            var isMapBeaconActive = AccessTools.Method(typeof(RelayMap), nameof(IsMapBeaconActive));
            foreach (var instruction in instructions)
            {
                if (instruction.LoadsField(hasBeacon) || instruction.LoadsField(isActive))
                {
                    instruction.operand = Equals(instruction.operand, hasBeacon) ? hasMapBeacon : isMapBeaconActive;
                    instruction.opcode = OpCodes.Call;
                }
                yield return instruction;
            }
        }

        private static bool HasMapBeacon(LevelData level) => level.HasBeaconStation || RelayCampaign.Get(level)?.Active == true;
        private static bool IsMapBeaconActive(LevelData level) => level.IsBeaconActive || RelayCampaign.Get(level)?.Active == true;

        // Keep the map's own positions, hover test, scale and visibility. Substitute only the beacon tint.
        private static IEnumerable<CodeInstruction> TintIcon(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var args = original.GetParameters();
            var captured = args.Last();
            var connection = AccessTools.Field(captured.ParameterType.GetElementType(), "connection");
            int offset = original.IsStatic ? 0 : 1;
            foreach (var instruction in instructions)
            {
                yield return instruction;
                if (instruction.opcode != OpCodes.Ldfld || instruction.operand is not FieldInfo field ||
                    field.DeclaringType != typeof(GUIComponentStyle) || (field.Name != "Color" && field.Name != "HoverColor")) continue;
                yield return new CodeInstruction(OpCodes.Ldarg, (short)offset);
                yield return new CodeInstruction(OpCodes.Ldarg, (short)(captured.Position + offset));
                yield return new CodeInstruction(OpCodes.Ldfld, connection);
                yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(RelayMap), nameof(Tint)));
            }
        }

        private static Color Tint(Color original, string style, LocationConnection connection)
        {
            if (style != "BeaconStationActive" && style != "BeaconStationInactive") return original;
            var record = RelayCampaign.Find(connection);
            return record?.Active == true ? ColorFor(record) : original;
        }
    }
}
#endif
