using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    public sealed class MedicalBackpackAI : IAssemblyPlugin
    {
        private Harmony harmony;
        private static readonly Dictionary<Character, double> nextUse = new();
        private static readonly Dictionary<Character, double> lastTrigger = new();
        private static bool NeedsHelp(Character c) => c.CharacterHealth.Vitality < c.CharacterHealth.MaxVitality * .5f
            || Character.CharacterList.Any(a => a != c && !a.Removed && !a.IsDead && a.TeamID == c.TeamID
                && a.Submarine == c.Submarine && a.CurrentHull == c.CurrentHull
                && a.CharacterHealth.Vitality < a.CharacterHealth.MaxVitality * .5f
                && Vector2.DistanceSquared(a.WorldPosition, c.WorldPosition) < 420 * 420);
        private static void UpdateAll()
        {
            if (GameMain.NetworkMember?.IsClient == true) return;
            double now = Timing.TotalTime;
            foreach (var c in Character.CharacterList.ToArray())
            {
                if (!c.IsAIControlled || c.Removed || c.IsDead || c.Inventory == null) continue;
                var pack = c.Inventory.AllItems.FirstOrDefault(i => i.Prefab.Identifier == "aic_multifunction_medical_backpack_test".ToIdentifier()
                    && i.Condition > 0 && c.Inventory.IsInLimbSlot(i, InvSlotType.Bag));
                var light = pack?.GetComponent<LightComponent>();
                if (light == null || now < (nextUse.TryGetValue(c, out var n) ? n : 0) || light.IsOn || !NeedsHelp(c)) continue;
                if (lastTrigger.TryGetValue(c, out var last) && now - last < 3) continue;
                light.IsOn = true; lastTrigger[c] = now; nextUse[c] = now + 3;
            }
        }
        public void Initialize() { harmony = new Harmony("aic.medical.backpack.ai"); harmony.Patch(AccessTools.Method(typeof(Character), "UpdateAll"), prefix: new HarmonyMethod(typeof(MedicalBackpackAI), nameof(UpdateAll))); }
        public void PreInitPatching() { }
        public void OnLoadCompleted() { }
        public void Dispose() { harmony?.UnpatchSelf(); nextUse.Clear(); lastTrigger.Clear(); }
    }
}
