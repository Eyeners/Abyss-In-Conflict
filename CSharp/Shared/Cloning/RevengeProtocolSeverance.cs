using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Barotrauma;
using HarmonyLib;

namespace AIC.Components
{
    /// <summary>Copies amputated limb joints when Revenge Protocol turns a wearer into its machine unit.</summary>
    public sealed class RevengeProtocolSeverance : IAssemblyPlugin
    {
        private static readonly Identifier Protocol = "aic_revenge_protocol".ToIdentifier();
        private static readonly Identifier Unit = "human_aic_revenge_protocol".ToIdentifier();
        private static ConditionalWeakTable<Character, List<LimbType>> pending = new();
        private Harmony harmony;

        public void Initialize()
        {
            harmony = new Harmony("aic.revenge.severance");
            harmony.Patch(AccessTools.Method(typeof(Character), "TurnIntoHusk"),
                prefix: new HarmonyMethod(typeof(RevengeProtocolSeverance), nameof(Before)),
                postfix: new HarmonyMethod(typeof(RevengeProtocolSeverance), nameof(After)));
        }
        public void PreInitPatching() { }
        public void OnLoadCompleted() { }
        public void Dispose() { harmony?.UnpatchSelf(); pending = new(); }

        private static void Before(Character __instance)
        {
            if (__instance == null || __instance.CharacterHealth == null
                || __instance.CharacterHealth.GetAfflictionStrengthByIdentifier(Protocol) <= 0.01f) return;
            var severed = __instance.AnimController?.Limbs
                .Where(l => l != null && l.IsSevered)
                .Select(l => l.type).Distinct().ToList();
            pending.Remove(__instance);
            if (severed?.Count > 0) pending.Add(__instance, severed);
        }

        private static void After(Character __instance)
        {
            if (__instance == null || __instance.SpeciesName != Unit || !pending.TryGetValue(__instance, out var types)) return;
            pending.Remove(__instance);
            foreach (var type in types)
            {
                var limb = __instance.AnimController?.GetLimb(type);
                if (limb == null || limb.IsSevered) continue;
                var joint = limb.GetConnectedJoints(false).FirstOrDefault(j => j.CanBeSevered && !j.IsSevered);
                if (joint != null) __instance.AnimController.SeverLimbJoint(joint, true, true, false);
            }
        }
    }
}
