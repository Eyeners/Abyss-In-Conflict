using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Items.Components;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    public sealed partial class CautiousInvestigation
    {
        private sealed class SoundLook
        {
            internal Point Point;
            internal double Until, LookUntil;
        }
        private static readonly Dictionary<Character, SoundLook> soundLooks = new();
        private static bool CanHear(Character actor) => actor != null && !actor.Removed && !actor.IsDead
            && !actor.IsIncapacitated && actor.Stun <= 0 && actor.IsAIControlled
            && !BerserkAI.IsBerserk(actor) && actor.CharacterHealth.GetAfflictionStrengthByIdentifier("aic_panic".ToIdentifier()) <= 0;
        internal static bool SoundCautious(Character actor) => actor?.AIController is EnemyAIController ai
            && !actor.Removed && !actor.IsDead && soundLooks.TryGetValue(actor, out var look)
            && Timing.TotalTime < look.Until && !ai.IsInAggressiveState;
        internal static void HearSound(Character actor, Vector2 point, Submarine sub)
        {
            if (!Authority || !CanHear(actor) || SmokeRetaliation.Active(actor)) return;
            if (actor.AIController is HumanAIController ai)
            {
                if (LastSeenSearch.Alerted(actor) || Fighting(ai)) return;
                if (!states.TryGetValue(ai, out var state)) states[ai] = state = new State { AI = ai };
                state.HeardPoint = new Point(point, sub);
                state.SoundLookUntil = Timing.TotalTime + 1.5;
                state.Until = Math.Max(state.Until, Timing.TotalTime + 12);
                Start(state);
            }
            else if (actor.AIController is EnemyAIController enemy && !enemy.IsInAggressiveState)
            {
                if (!soundLooks.TryGetValue(actor, out var look)) soundLooks[actor] = look = new SoundLook();
                look.Point = new Point(point, sub); look.LookUntil = Timing.TotalTime + 1.5;
                look.Until = Timing.TotalTime + 12;
            }
        }
        private static void SoundPosture(EnemyAIController __instance)
        {
            var actor = __instance.Character;
            if (!Authority || !SoundCautious(actor) || !CanHear(actor) || SmokeRetaliation.Active(actor)) return;
            var look = soundLooks[actor];
            if (Timing.TotalTime >= look.LookUntil) return;
            Vector2 point = look.Point.WorldPosition;
            actor.CursorPosition = point - (actor.Submarine?.Position ?? Vector2.Zero);
            actor.AnimController.TargetDir = point.X < actor.WorldPosition.X ? Direction.Left : Direction.Right;
            __instance.SteeringManager.Reset(); actor.AnimController.TargetMovement = Vector2.Zero;
            actor.ClearInput(InputType.Left); actor.ClearInput(InputType.Right); actor.ClearInput(InputType.Shoot);
            if (actor.CanAim) actor.SetInput(InputType.Aim, false, true);
        }

        private sealed class DoorContext
        {
            internal Door Door;
            internal Character User;
            internal DoorContext Parent;
        }
        private sealed class DoorTime { internal double Next; }
        private static DoorContext doorContext;
        private static ConditionalWeakTable<Door, DoorTime> doorTimes = new();
        private static void DoorUse(Door __instance, Character user, out DoorContext __state)
        {
            __state = doorContext;
            doorContext = new DoorContext { Door = __instance, User = user, Parent = doorContext };
        }
        private static void DoorSignal(Door __instance, Signal signal, out DoorContext __state)
            => DoorUse(__instance, signal.sender, out __state);
        private static void DoorUseEnd(DoorContext __state) => doorContext = __state;
        private static void DoorBefore(Door __instance, out bool __state) => __state = __instance.IsOpen;
        private static void DoorAfter(Door __instance, bool __state)
        {
            if (!Authority || __state == __instance.IsOpen || __instance.IsBroken) return;
            Character user = null;
            for (var scope = doorContext; scope != null; scope = scope.Parent)
                if (scope.Door == __instance) { user = scope.User; break; }
            if (user == null || user.Removed || user.IsDead || !OpticalCamouflageAI.Hidden(user)) return;
            var time = doorTimes.GetValue(__instance, _ => new());
            if (Timing.TotalTime < time.Next) return;
            time.Next = Timing.TotalTime + 0.3;
            var door = __instance.Item;
            foreach (var observer in Character.CharacterList)
            {
                if (observer == user || !CanHear(observer) || (observer.AIController is EnemyAIController
                    ? observer.IsFriendly(user) : HumanAIController.IsFriendly(observer, user))) continue;
                bool facing = OpticalCamouflageAI.Facing(observer, door.WorldPosition);
                float range = facing ? 600 : 300;
                float hearing = observer.AIController is HumanAIController human ? human.Hearing
                    : observer.AIController is EnemyAIController monster ? monster.Hearing : 0;
                if (hearing <= 0) continue;
                range *= hearing;
                float distance = OpticalCamouflageAI.SoundDistance(observer, door.WorldPosition, door.CurrentHull, range);
                if (distance > range) continue;
                float amount = (facing ? 0.35f : 0.2f) * MathHelper.Lerp(1, 0.5f, Math.Clamp(distance / range, 0, 1));
                OpticalCamouflageAI.DoorSound(observer, user, amount);
                HearSound(observer, door.WorldPosition, door.Submarine);
            }
        }
        private void PatchSounds()
        {
            harmony.Patch(AccessTools.Method(typeof(Door), "ToggleState"), prefix: new HarmonyMethod(GetType(), nameof(DoorUse)),
                finalizer: new HarmonyMethod(GetType(), nameof(DoorUseEnd)));
            harmony.Patch(AccessTools.Method(typeof(Door), "ReceiveSignal"), prefix: new HarmonyMethod(GetType(), nameof(DoorSignal)),
                finalizer: new HarmonyMethod(GetType(), nameof(DoorUseEnd)));
            harmony.Patch(AccessTools.Method(typeof(Door), "SetState"), prefix: new HarmonyMethod(GetType(), nameof(DoorBefore)),
                postfix: new HarmonyMethod(GetType(), nameof(DoorAfter)));
            harmony.Patch(AccessTools.Method(typeof(EnemyAIController), "Update", new[] { typeof(float) }),
                postfix: new HarmonyMethod(GetType(), nameof(SoundPosture)));
        }
    }
}
