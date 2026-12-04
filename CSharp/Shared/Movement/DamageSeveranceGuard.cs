using Barotrauma;
using HarmonyLib;

namespace AIC.Components
{
    public sealed class DamageSeveranceGuard : IAssemblyPlugin
    {
        private Harmony harmony;

        public void Initialize()
        {
            harmony = new Harmony("aic.damage.severance");
            harmony.Patch(AccessTools.Method(typeof(Character), "TrySeverLimbJoints"),
                prefix: new HarmonyMethod(typeof(DamageSeveranceGuard), nameof(BeforeSeverance)));
        }

        public void PreInitPatching() { }
        public void OnLoadCompleted() { }
        public void Dispose() => harmony?.UnpatchSelf();

        private static bool BeforeSeverance(bool causedByDamage, float damage, ref bool __result)
        {
            // Explicit amputations use a sentinel damage value and bypass damage thresholds.
            if (!causedByDamage || damage > 0f) return true;
            __result = false;
            return false;
        }
    }
}
