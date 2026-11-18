using System;
using Barotrauma;
using Barotrauma.Items.Components;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    internal static partial class TacticalCoverAI
    {
        [ThreadStatic] private static AIObjectiveCombat aimContext;
        private static readonly AccessTools.FieldRef<AIObjectiveCombat, bool> aimBlocked =
            AccessTools.FieldRefAccess<AIObjectiveCombat, bool>("isAimBlocked");
        private static readonly AccessTools.FieldRef<AIObjective, Character> combatActor =
            AccessTools.FieldRefAccess<AIObjective, Character>("character");
        private static void BeginAim(AIObjectiveCombat __instance, out AIObjectiveCombat __state)
        { __state = aimContext; aimContext = __instance; }
        private static readonly AccessTools.FieldRef<AIObjectiveCombat, bool> allowCrouch =
            AccessTools.FieldRefAccess<AIObjectiveCombat, bool>("allowCrouching");
        private static readonly AccessTools.FieldRef<AIObjectiveCombat, float> standTimer =
            AccessTools.FieldRefAccess<AIObjectiveCombat, float>("standUpTimer");
        private static void EndAim(AIObjectiveCombat __state)
        {
            var combat = aimContext;
            aimContext = __state;
            if (combat == null) return;
            var actor = combatActor(combat);
            if (actor != null && ShieldFormation.HoldAfterAim(actor))
            { allowCrouch(combat) = true; standTimer(combat) = 0; return; }
            if (actor != null && states.TryGetValue(actor, out var state) && state.Holding && !state.Waiting
                && !state.AmmoRetreat && !state.Evacuating && Eligible(state) && Arrived(state))
            {
                // Native friendly-fire refusal requests five seconds standing up.
                // Keep refusing the shot, but preserve the occupied cover posture.
                allowCrouch(combat) = true; standTimer(combat) = 0;
                Hold(actor);
            }
        }
        private static bool DeadAngle(State state)
        {
            if (Timing.TotalTime < state.NextSightCheck) return false;
            state.NextSightCheck = Timing.TotalTime + 0.5;
            var actor = state.Actor;
            if (actor.Submarine != state.Enemy.Submarine) { state.ObstructedSince = -1; return false; }
            Vector2 target;
            if (actor.CanSeeTarget(state.Enemy)) target = state.Enemy.WorldPosition;
            else if (!LastSeenSearch.TryLastSeen(actor, state.Enemy, out target))
            { state.ObstructedSince = -1; return false; }
            var origin = actor.AnimController.GetLimb(LimbType.Head)?.WorldPosition ?? actor.WorldPosition;
            var offset = actor.Submarine?.Position ?? Vector2.Zero;
            // Terrain only: friends and either side's sandbag volumes cannot
            // turn a temporary blocked shot into an instruction to leave cover.
            bool blocked = Submarine.PickBody(FarseerPhysics.ConvertUnits.ToSimUnits(origin - offset),
                FarseerPhysics.ConvertUnits.ToSimUnits(target - offset),
                collisionCategory: Physics.CollisionWall | Physics.CollisionLevel | Physics.CollisionPlatform,
                customPredicate: f => f.Body.UserData is Structure s ? s.Submarine == actor.Submarine
                    : f.Body.UserData is Item i ? i.Submarine == actor.Submarine && i.GetComponent<Door>() != null
                    : actor.Submarine == null, allowInsideFixture: true) != null;
            if (!blocked) { state.ObstructedSince = -1; return false; }
            if (state.ObstructedSince < 0) state.ObstructedSince = Timing.TotalTime;
            return Timing.TotalTime - state.ObstructedSince >= 4;
        }
        private static bool CombatMove(AIObjectiveCombat __instance)
        {
            var actor = combatActor(__instance);
            if (!states.TryGetValue(actor, out var state) || !state.Holding || state.Evacuating
                || state.AmmoRetreat || !Eligible(state) || !Arrived(state)) return true;
            // Keep combat's aiming/firing/reload update, but don't let its distance
            // pursuit/backoff compete with the occupied firing position.
            Hold(actor, standing: state.Waiting);
            return false;
        }
        private static void MuzzleRay(ref Vector2 rayStart)
        {
            var combat = aimContext;
            var weapon = combat?.Weapon;
            if (weapon?.GetComponent<RangedWeapon>() is not RangedWeapon ranged
                || Vector2.DistanceSquared(rayStart, weapon.SimPosition) > 0.000001f) return;
            // Native Attack casts this ray only when ready to check friendly fire.
            // Clear the previous result here, not during aim/reload frames.
            aimBlocked(combat) = false;
            rayStart += ranged.TransformedBarrelPos;
            // No friendly-body filtering: allies ahead of the muzzle still block fire.
        }
        private static void PatchAim(Harmony harmony)
        {
            harmony.Patch(AccessTools.Method(typeof(AIObjectiveCombat), "Move"),
                prefix: new HarmonyMethod(typeof(TacticalCoverAI), nameof(CombatMove)));
            harmony.Patch(AccessTools.Method(typeof(AIObjectiveCombat), "Attack"),
                prefix: new HarmonyMethod(typeof(TacticalCoverAI), nameof(BeginAim)),
                finalizer: new HarmonyMethod(typeof(TacticalCoverAI), nameof(EndAim)));
            harmony.Patch(AccessTools.Method(typeof(Submarine), "PickBodies"),
                prefix: new HarmonyMethod(typeof(TacticalCoverAI), nameof(MuzzleRay)));
        }
    }
}
