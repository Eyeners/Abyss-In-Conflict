using System;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.LuaCs;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    public sealed class MechanicalLanding : IAssemblyPlugin
    {
        private sealed class LandingState
        {
            internal float Remaining;
        }
        private struct ImpactState
        {
            internal bool Landing;
            internal float PreviousImpact;
            internal float PoseDuration;
        }
        private struct PoseState
        {
            internal bool Changed;
            internal bool Crouching;
        }
        private static ConditionalWeakTable<Ragdoll, LandingState> landings = new();
        private Harmony harmony;

        public void Initialize()
        {
            harmony = new Harmony("aic.mechanical.landing");
            try
            {
                harmony.Patch(AccessTools.Method(typeof(Ragdoll), "ApplyImpact"),
                    prefix: new HarmonyMethod(typeof(MechanicalLanding), nameof(BeforeImpact)),
                    finalizer: new HarmonyMethod(typeof(MechanicalLanding), nameof(AfterImpact)));
                harmony.Patch(AccessTools.Method(typeof(HumanoidAnimController), "UpdateAnim"),
                    prefix: new HarmonyMethod(typeof(MechanicalLanding), nameof(BeforeAnimation)),
                    finalizer: new HarmonyMethod(typeof(MechanicalLanding), nameof(AfterAnimation)));
            }
            catch (Exception error)
            {
                harmony.UnpatchSelf();
                LuaCsLogger.LogError("[AIC MechanicalLanding] " + error);
            }
        }
        public void PreInitPatching() { }
        public void OnLoadCompleted() { }
        public void Dispose() { harmony?.UnpatchSelf(); landings = new(); }

        private static bool CanBrace(Character c) => c != null
            && !ActiveCrawl.UpperBodyOnly(c)
            && !c.Removed && !c.IsDead && !c.IsIncapacitated && !c.IsRagdolled
            && c.Stun <= 0 && !c.InWater && !c.IsClimbing;

        private static void BeforeImpact(Ragdoll __instance, Vector2 worldNormal, Vector2 velocity,
            out ImpactState __state)
        {
            __state = default;
            var c = __instance.Character;
            if (c == null || c.Removed || c.IsDead || c.InWater
                || worldNormal.Y < 0.5f || velocity.Y >= 0) return;
            var protection = ArmorJump.Equipped<LandingProtection>(c);
            var innate = CharacterPrefab.FindBySpeciesName(c.SpeciesName)?.ConfigElement
                .GetChildElement("landingprotection");
            if (protection == null && innate == null) return;
            float speed = -velocity.Y;
            bool immune = protection?.ImmuneToLandingStun ?? innate.GetAttributeBool("immunetolandingstun", true);
            float threshold = protection?.SpeedThreshold ?? innate.GetAttributeFloat("speedthreshold", 0);
            bool pose = protection?.BracePose ?? innate.GetAttributeBool("bracepose", true);
            float poseThreshold = protection?.PoseSpeedThreshold ?? innate.GetAttributeFloat("posespeedthreshold", 3);
            float duration = protection?.PoseDuration ?? innate.GetAttributeFloat("poseduration", 0.3f);
            __state.Landing = immune && speed >= Math.Max(0, threshold);
            __state.PoseDuration = pose && CanBrace(c) && speed >= Math.Max(0, poseThreshold)
                ? Math.Max(0, duration) : 0;
            __state.PreviousImpact = __instance.strongestImpact;
        }
        private static void AfterImpact(Ragdoll __instance, ImpactState __state)
        {
            // Keep damage and OnImpact effects. Remove only this floor contact's
            // contribution to the direct stun applied by HumanoidAnimController.
            if (__state.Landing) __instance.strongestImpact = __state.PreviousImpact;
            if (__state.PoseDuration > 0)
                landings.GetOrCreateValue(__instance).Remaining = __state.PoseDuration;
        }
        private static void BeforeAnimation(HumanoidAnimController __instance, float deltaTime,
            out PoseState __state)
        {
            __state = default;
            if (!landings.TryGetValue(__instance, out var landing)) return;
            if (!CanBrace(__instance.Character))
            {
                landings.Remove(__instance);
                return;
            }
            if (landing.Remaining <= 0)
            {
                landings.Remove(__instance);
                return;
            }
            landing.Remaining -= deltaTime;
            if (!__instance.OnGround) return;
            __state.Changed = true;
            __state.Crouching = __instance.Crouching;
            __instance.Crouching = true;
        }
        private static void AfterAnimation(HumanoidAnimController __instance, PoseState __state)
        {
            if (__state.Changed) __instance.Crouching = __state.Crouching;
        }
    }
}
