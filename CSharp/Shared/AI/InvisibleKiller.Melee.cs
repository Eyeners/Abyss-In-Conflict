using System;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics.Dynamics;
using HarmonyLib;

namespace AIC.Components
{
    public sealed partial class InvisibleKiller
    {
        private sealed class MeleeScope
        {
            internal Shot Strike, PreviousFiring;
            internal Character Victim;
            internal bool Dead, Down, Stunned, Eligible;
            internal MeleeScope Parent;
        }
        private static ConditionalWeakTable<Item, Shot> swings = new();
        private static MeleeScope impacting;

        private void PatchMelee()
        {
            harmony.Patch(AccessTools.Method(typeof(MeleeWeapon), "Use", new[] { typeof(float), typeof(Character) }),
                prefix: new HarmonyMethod(GetType(), nameof(BeforeMeleeUse)), postfix: new HarmonyMethod(GetType(), nameof(AfterMeleeUse)),
                finalizer: new HarmonyMethod(GetType(), nameof(EndUse)));
            harmony.Patch(AccessTools.Method(typeof(MeleeWeapon), "HandleImpact"),
                prefix: new HarmonyMethod(GetType(), nameof(BeforeMeleeImpact)), finalizer: new HarmonyMethod(GetType(), nameof(EndMeleeImpact)));
        }
        private static void BeforeMeleeUse(MeleeWeapon __instance, Character character, out Shot __state)
        {
            __state = null;
            if (!Authority || character == null || __instance.Hitting || __instance.reloadTimer > 0
                || (__instance.Item.RequireAimToUse && !character.IsKeyDown(InputType.Aim))) return;
            __state = Capture(__instance.Item, character);
            if (__state == null) return;
            __state.Melee = true;
            firing = __state;
        }
        private static void AfterMeleeUse(MeleeWeapon __instance, Shot __state, bool __result)
        {
            if (__state == null) return;
            // Native MeleeWeapon.Use returns false even after starting a swing.
            // The actual transition into Hitting, not that return value, commits the attack.
            bool started = __result || (__instance.Hitting && __instance.User == __state.User);
            if (!started) return;
            if (swings.TryGetValue(__instance.Item, out var previous) && !previous.Finished) Finish(previous, previous.Success);
            swings.Remove(__instance.Item); swings.Add(__instance.Item, __state);
            __state.Fired = true;
            CompleteFire(__state);
        }
        private static void BeforeMeleeImpact(MeleeWeapon __instance, Fixture targetFixture, out MeleeScope __state)
        {
            __state = null;
            var user = __instance.User;
            if (!Authority || user == null || user.Removed) return;
            bool hasSwing = swings.TryGetValue(__instance.Item, out var strike);
            // Queued contacts belong to the existing swing, even after it was settled.
            // Only Use can start a new tracked swing for this user. A late contact must
            // not manufacture a second attack against the corpse and reveal the killer.
            if (hasSwing && strike.User == user && strike.Finished) return;
            if (!hasSwing || strike.User != user)
            {
                // Also cover a native collision window started directly by another component.
                if (!__instance.Hitting || (strike = Capture(__instance.Item, user)) == null) return;
                strike.Melee = true; strike.Fired = true;
                swings.Remove(__instance.Item); swings.Add(__instance.Item, strike);
                CompleteFire(strike);
            }
            object body = targetFixture?.Body?.UserData;
            var victim = (body as Limb)?.character ?? body as Character;
            var scope = new MeleeScope { Strike = strike, PreviousFiring = firing, Parent = impacting, Victim = victim };
            if (victim != null)
            {
                scope.Dead = victim.IsDead; scope.Down = Down(victim); scope.Stunned = victim.Stun > 0;
                scope.Eligible = !scope.Dead && victim != user && strike.Hidden && strike.Talent
                    && !HumanAIController.IsFriendly(user, victim)
                    && (strike.Smoke || !OpticalCamouflageAI.Known(victim, user));
            }
            __state = impacting = scope;
            firing = strike;
        }

        private static bool HiddenFromVictim(Shot strike, Character victim)
        {
            // Freeze eligibility before native impact callbacks can change AI memory.
            // Damage, deferred notices and the takedown must use the same decision.
            for (var scope = impacting; scope != null; scope = scope.Parent)
                if (scope.Strike == strike && scope.Victim == victim) return scope.Eligible;
            return strike.Hidden && (strike.Smoke || !OpticalCamouflageAI.Known(victim, strike.User));
        }
        private static void EndMeleeImpact(MeleeScope __state, Exception __exception)
        {
            if (__state == null) return;
            try
            {
                var strike = __state.Strike;
                if (__exception != null) { Finish(strike, false); return; }
                var victim = __state.Victim;
                if (victim != null)
                {
                    strike.Hit = true; strike.HitAt = Timing.TotalTime;
                    bool takedown = (!__state.Dead && victim.IsDead) || (!__state.Down && Down(victim))
                        || (!__state.Stunned && victim.Stun > 0);
                    if (__state.Eligible && takedown)
                    { strike.Success = true; ApplyPanic(victim, strike.User);
                        if (!__state.Dead && victim.IsDead) WitnessKill(strike, victim); }
                }
                // HandleImpact may emit another AI pulse through its OnImpact/OnUse effects.
                if (strike.Hidden && strike.Talent && !strike.Finished) Mute(strike);
            }
            finally { firing = __state.PreviousFiring; impacting = __state.Parent; }
        }
    }
}
