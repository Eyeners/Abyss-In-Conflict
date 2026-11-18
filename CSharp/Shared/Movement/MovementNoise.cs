using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using Barotrauma;
using Barotrauma.LuaCs;
using HarmonyLib;

namespace AIC.Components
{
    public sealed class MovementNoise : IAssemblyPlugin
    {
        private static readonly Identifier Talent = "aic_silent_shadow".ToIdentifier();
        private Harmony harmony;

        private static float Noise(Character c)
        {
            float original = c.Noise;
            if (!MovementState.Conscious(c) || c.AnimController is not HumanoidAnimController a
                || HoverBike.Riding(c) || HoverJetpack.Flying(c)) return original;

            int posture = ActiveCrawl.Level(c);
            float range;
            if (c.HasTalent(Talent))
            {
                // Ladders (including fast downward slides), ledge pull-ups and
                // under-platform traversal do not satisfy the grounded predicate.
                if (c.IsClimbing || MovementState.SelectingLadder(c) || HumanJumpClimb.ClimbingOrMantling(c)) return 0;
                if (!MovementState.OnLand(c)) return original;
                // Airborne movement uses the running cap even without Shift.
                // Ignore lingering crouch/crawl inputs until the jump has landed.
                if (!a.OnGround || HumanJumpClimb.Controlling(c)) range = 300;
                else if (posture > 0 || a.Crouching) return 0;
                else range = (c.CanRun && (c.IsKeyDown(InputType.Run) || c.ForceRun)) ? 300 : 100;
            }
            else if (posture > 0 && MovementState.OnLand(c) && a.OnGround) range = posture == 2 ? 100 : 200;
            else return original;

            // Replace only the movement term's Noise getter. Native speech/voice,
            // sound-range stats, smoothing and weapon AI targets remain intact.
            float motion = (float)Math.Sqrt(c.Mass / 10f) * a.Collider.LinearVelocity.Length() * 2;
            return motion > 0 ? Math.Min(original, range / motion) : original;
        }

        private static IEnumerable<CodeInstruction> MovementTerm(IEnumerable<CodeInstruction> instructions)
        {
            var getter = AccessTools.PropertyGetter(typeof(Character), nameof(Character.Noise));
            var replacement = AccessTools.Method(typeof(MovementNoise), nameof(Noise));
            foreach (var instruction in instructions)
            {
                if (instruction.Calls(getter))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = replacement;
                }
                yield return instruction;
            }
        }

        public void Initialize()
        {
            harmony = new Harmony("aic.movement.noise");
            harmony.Patch(AccessTools.Method(typeof(Character), "UpdateSoundRange"),
                transpiler: new HarmonyMethod(typeof(MovementNoise), nameof(MovementTerm)));
        }
        public void Dispose() => harmony?.UnpatchSelf();
        public void PreInitPatching() { }
        public void OnLoadCompleted() { }
    }
}
