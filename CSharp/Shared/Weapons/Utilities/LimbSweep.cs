using System;
using System.Collections.Generic;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.LuaCs;
using FarseerPhysics.Dynamics;
using HarmonyLib;

namespace AIC.Components
{
    public sealed class LimbSweep : ItemComponent
    {
        internal readonly int MaxHitLimbs;
        internal readonly HashSet<Limb> Contacts = new();
        internal Character FirstTarget;
        internal int Resolved;

        public LimbSweep(Item item, ContentXElement element) : base(item, element)
        {
            MaxHitLimbs = Math.Max(0, element.GetAttributeInt("maxhitlimbs", 0));
        }

        internal void ResetSwing()
        {
            Contacts.Clear();
            FirstTarget = null;
            Resolved = 0;
        }
    }

    public sealed class LimbSweepPlugin : IAssemblyPlugin
    {
        private readonly Harmony harmony = new("aic.melee.limbsweep");

        public void Initialize()
        {
            var weapon = typeof(MeleeWeapon);
            try
            {
                harmony.Patch(AccessTools.Method(weapon, "Use"),
                    prefix: Patch(nameof(BeforeUse)), postfix: Patch(nameof(AfterUse)));
                harmony.Patch(AccessTools.Method(weapon, "OnCollision"),
                    prefix: Patch(nameof(BeforeContact)), postfix: Patch(nameof(AfterContact)));
                harmony.Patch(AccessTools.Method(weapon, "HandleImpact"), postfix: Patch(nameof(AfterImpact)));
            }
            catch
            {
                harmony.UnpatchSelf();
                throw;
            }
        }

        private static HarmonyMethod Patch(string name) => new(typeof(LimbSweepPlugin), name);
        public void PreInitPatching() { }
        public void OnLoadCompleted() { }
        public void Dispose() => harmony.UnpatchSelf();

        private static void BeforeUse(MeleeWeapon __instance, out bool __state) => __state = __instance.Hitting;

        private static void AfterUse(MeleeWeapon __instance, bool __state)
        {
            if (!__state && __instance.Hitting) __instance.Item.GetComponent<LimbSweep>()?.ResetSwing();
        }

        private static bool BeforeContact(MeleeWeapon __instance, Fixture f2, out LimbSweep __state, ref bool __result)
        {
            __state = null;
            var sweep = __instance.Item.GetComponent<LimbSweep>();
            if (sweep == null) return true;
            __result = false;
            if (f2.Body.UserData is Character) return false;
            if (f2.Body.UserData is not Limb limb) return true;
            if (!__instance.Hitting || __instance.User == null || __instance.User.Removed ||
                sweep.Contacts.Contains(limb) || (!__instance.AllowHitMultiple &&
                sweep.FirstTarget != null && sweep.FirstTarget != limb.character)) return false;
            __state = sweep;
            return true;
        }

        private static void AfterContact(MeleeWeapon __instance, Fixture f2, LimbSweep __state, ref bool __result)
        {
            if (__state == null || !__result) return;
            var limb = (Limb)f2.Body.UserData;
            // Vanilla already checked obstruction and friendly fire and queued this fixture.
            // Keep structure/item entries, but allow the next limb of this character through.
            __instance.hitTargets.Remove(limb.character);
            __state.FirstTarget ??= limb.character;
            __state.Contacts.Add(limb);
            __result = false; // Don't let the contact solver stop the blade at the first limb.
        }

        private static void AfterImpact(MeleeWeapon __instance, Fixture targetFixture)
        {
            if (targetFixture.Body.UserData is not Limb || !__instance.Hitting) return;
            var sweep = __instance.Item.GetComponent<LimbSweep>();
            if (sweep != null && sweep.MaxHitLimbs > 0 && ++sweep.Resolved >= sweep.MaxHitLimbs)
                __instance.EndHit(); // Outside the physics callback; clears pending hits and keeps reloadTimer.
        }
    }
}
