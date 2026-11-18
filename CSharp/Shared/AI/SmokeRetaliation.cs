using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.LuaCs;
using FarseerPhysics;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    // Blind attacks use a hit-direction snapshot, never a live enemy position.
    public sealed class SmokeRetaliation : IAssemblyPlugin
    {
        private sealed class State
        {
            internal Character Actor;
            internal Vector2 Incoming, Direction;
            internal double Until, NextAim, ReadyAt;
            internal BlindObjective Objective;
            internal Limb Limb;
        }
        private sealed class BlindObjective : AIObjective
        {
            private readonly State state;
            private AIObjectiveGetItem equip;
            private double nextEquip;
            public override Identifier Identifier { get; set; } = "aic_smoke_blind_response".ToIdentifier();
            public override bool AllowAutomaticItemUnequipping => false;
            protected override bool ConcurrentObjectives => true;
            protected override bool AllowInFriendlySubs => true;
            protected override bool AllowInAnySub => true;
            protected override bool AllowOutsideSubmarine => true;
            internal BlindObjective(State state, AIObjectiveManager manager) : base(state.Actor, manager, 1f, default)
            { this.state = state; AbandonWhenCannotCompleteSubObjectives = false; }
            protected override float GetPriority() => Active(character) ? AIObjectiveManager.MaxObjectivePriority : 0;
            protected override bool CheckObjectiveState() => !Active(character);
            protected override void Act(float deltaTime)
            {
                if (!Active(character)) return;
                if (Weapon(character) == null && Timing.TotalTime >= nextEquip && !character.BothHandsDisabled)
                {
                    nextEquip = Timing.TotalTime + 1;
                    var item = character.Inventory?.AllItems.FirstOrDefault(IsWeapon);
                    if (item != null) TryAddSubObjective(ref equip, () => new AIObjectiveGetItem(character, item, objectiveManager, equip: true)
                    { SpeakIfFails = false, AllowStealing = false });
                }
                ActBlind(state, deltaTime);
            }
        }
        private static readonly Dictionary<Character, State> states = new();
        private sealed class HitDirection
        {
            internal Character Victim;
            internal Vector2 Direction;
            internal HitDirection Parent;
        }
        private static HitDirection hitDirection;
        private Harmony harmony;
        private static bool Authority => GameMain.NetworkMember?.IsClient != true;
        internal static bool Active(Character actor) => actor != null && !actor.Removed && !actor.IsDead
            && states.TryGetValue(actor, out var state) && Timing.TotalTime < state.Until
            && SmokeObscurant.Contains(actor.WorldPosition) && !BerserkAI.IsBerserk(actor)
            && actor.CharacterHealth.GetAfflictionStrengthByIdentifier("aic_panic".ToIdentifier()) <= 0;
        private static bool IsWeapon(Item item) => item != null && !item.Removed && item.Condition > 0
            && (item.GetComponent<RangedWeapon>() != null || item.GetComponent<MeleeWeapon>() != null);
        private static Item Weapon(Character actor) => actor.HeldItems.FirstOrDefault(IsWeapon);
        private static void BeforeHit(Character __instance, Vector2 impulseDirection, out HitDirection __state)
        {
            __state = hitDirection;
            if (!Authority || !SmokeObscurant.HasClouds || !SmokeObscurant.Contains(__instance.WorldPosition)) return;
            // Projectile impulse points into the victim; reverse it to remember the incoming side.
            hitDirection = new HitDirection { Victim = __instance, Direction = -impulseDirection, Parent = hitDirection };
        }
        private static void HitEnd(HitDirection __state) => hitDirection = __state;
        private static void Attacked(AIController __instance, Character attacker, AttackResult attackResult, bool __runOriginal)
        {
            var actor = __instance.Character;
            // Respect InvisibleKiller's deferred/cancelled OnAttacked notification.
            if (!__runOriginal || !Authority || !actor.IsAIControlled || actor.Removed || actor.IsDead
                || actor == attacker || !SmokeObscurant.Contains(actor.WorldPosition)
                || (attackResult.Damage <= 0 && attackResult.Afflictions?.Any(a => a.Strength > 0 && !a.Prefab.IsBuff) != true)) return;
            if (!states.TryGetValue(actor, out var state)) states[actor] = state = new State { Actor = actor };
            Vector2 direction = attacker == null ? new Vector2(actor.AnimController.Dir, 0) : attacker.WorldPosition - actor.WorldPosition;
            for (var hit = hitDirection; hit != null; hit = hit.Parent)
                if (hit.Victim == actor && hit.Direction.LengthSquared() > 0.001f)
                { direction = hit.Direction; break; }
            if (direction.LengthSquared() < 1) direction = Vector2.UnitX;
            state.Incoming = state.Direction = Vector2.Normalize(direction);
            state.Until = Timing.TotalTime + 4;
            state.NextAim = Timing.TotalTime + 0.8;
            state.ReadyAt = Timing.TotalTime + 0.15;
            if (__instance is HumanAIController human && state.Objective == null)
            {
                state.Objective = new BlindObjective(state, human.ObjectiveManager);
                human.ObjectiveManager.AddObjective(state.Objective); human.SortTimer = 0;
            }
        }
        private static void Aim(State state)
        {
            var actor = state.Actor;
            if (Timing.TotalTime >= state.NextAim)
            {
                state.NextAim = Timing.TotalTime + Rand.Range(0.4f, 0.8f);
                float angle = Rand.Value() < 0.7f
                    ? (float)Math.Atan2(state.Incoming.Y, state.Incoming.X) + Rand.Range(-0.65f, 0.65f)
                    : Rand.Range(-MathHelper.Pi, MathHelper.Pi);
                state.Direction = new Vector2((float)Math.Cos(angle), (float)Math.Sin(angle));
            }
            actor.CursorPosition = actor.WorldPosition + state.Direction * 800 - (actor.Submarine?.Position ?? Vector2.Zero);
            actor.AnimController.TargetDir = state.Direction.X < 0 ? Direction.Left : Direction.Right;
            actor.AIController.SteeringManager.Reset(); actor.AnimController.TargetMovement = Vector2.Zero;
            actor.ClearInput(InputType.Left); actor.ClearInput(InputType.Right); actor.ClearInput(InputType.Run);
            if (actor.CanAim) actor.SetInput(InputType.Aim, false, true);
        }
        private static void ActBlind(State state, float dt)
        {
            var actor = state.Actor;
            Aim(state); actor.ClearInput(InputType.Shoot);
            if (actor.Stun > 0 || actor.IsIncapacitated || Timing.TotalTime < state.ReadyAt) return;
            Item weapon = Weapon(actor);
            if (weapon != null)
            {
                float range = weapon.GetComponent<MeleeWeapon>()?.Range ?? 800;
                if (actor.BothHandsDisabled || !actor.CanAim || AllyInLine(actor, state.Direction, range)) return;
                actor.SetInput(InputType.Shoot, false, true);
                weapon.Use(dt, actor); // Native reload, charge, swing collision and damage remain authoritative.
            }
            else if (actor.AIController is EnemyAIController) InnateAttack(state, dt);
        }
        private static bool AllyInLine(Character actor, Vector2 direction, float range)
        {
            foreach (var other in Character.CharacterList)
            {
                if (other == actor || other.Removed || other.IsDead || !HumanAIController.IsFriendly(actor, other)) continue;
                Vector2 offset = other.WorldPosition - actor.WorldPosition;
                float along = Vector2.Dot(offset, direction);
                if (along > 0 && along < range && (offset - direction * along).LengthSquared() < 45 * 45) return true;
            }
            return false;
        }
        private static void InnateAttack(State state, float dt)
        {
            var actor = state.Actor;
            var limb = state.Limb;
            if (limb == null || limb.IsSevered || limb.Disabled || limb.attack == null || !limb.attack.IsRunning)
                state.Limb = limb = actor.AnimController.Limbs.FirstOrDefault(l => !l.IsSevered && !l.Disabled
                    && l.attack != null && l.attack.CoolDownTimer <= 0 && l.attack.IsValidTarget(AttackTarget.Character));
            if (limb == null || limb.attack.CoolDownTimer > 0) return;
            float reach = Math.Max(50, limb.attack.Range);
            Character contact = null;
            float nearest = reach * reach;
            foreach (var other in Character.CharacterList)
            {
                if (other == actor || other.Removed || other.IsDead || actor.IsFriendly(other)) continue;
                Vector2 offset = other.WorldPosition - limb.WorldPosition;
                float squared = offset.LengthSquared();
                if (squared > nearest || squared < 1 || Vector2.Dot(Vector2.Normalize(offset), state.Direction) < 0.75f) continue;
                // This is a short-range attack-sector query, not reacquisition of the attacker.
                // Use a point so smoke does not cancel blind contact, while walls still block it.
                var point = new AimPoint(other.WorldPosition, other.Submarine);
                if (!actor.CanSeeTarget(point, checkFacing: false)) continue;
                contact = other; nearest = squared;
            }
            Vector2 aim = contact?.WorldPosition ?? limb.WorldPosition + state.Direction * reach;
            Vector2 sim = ConvertUnits.ToSimUnits(aim - (actor.Submarine?.Position ?? Vector2.Zero));
            limb.UpdateAttack(dt, sim, contact, out _);
            if (!limb.attack.IsRunning) limb.attack.CoolDownTimer = limb.attack.CoolDown;
        }
        private sealed class AimPoint : ISpatialEntity
        {
            public Vector2 Position { get; }
            public Submarine Submarine { get; }
            public Vector2 WorldPosition => Position + (Submarine?.Position ?? Vector2.Zero);
            public Vector2 SimPosition => ConvertUnits.ToSimUnits(Position);
            internal AimPoint(Vector2 world, Submarine sub) { Submarine = sub; Position = world - (sub?.Position ?? Vector2.Zero); }
        }
        private static bool AttackNormally(EnemyAIController __instance) => !Authority || !Active(__instance.Character);
        private static bool CombatAct(AIObjectiveCombat __instance) => !Authority || !Active(__instance.character);
        private static void CombatPriority(AIObjectiveCombat __instance, ref float __result)
        { if (Authority && Active(__instance.character)) __result = 0; }
        private static void Posture(HumanAIController __instance)
        { if (Authority && Active(__instance.Character)) Aim(states[__instance.Character]); }
        private static void MonsterUpdate(EnemyAIController __instance, float deltaTime)
        { if (Authority && Active(__instance.Character)) ActBlind(states[__instance.Character], deltaTime); }
        private static void Update()
        {
            if (!Authority || states.Count == 0) return;
            foreach (var pair in states.ToArray())
            {
                if (Active(pair.Key)) continue;
                if (pair.Value.Objective != null && pair.Key.AIController is HumanAIController human)
                {
                    pair.Value.Objective.Abandon = true;
                    human.ObjectiveManager.Objectives.Remove(pair.Value.Objective); human.SortTimer = 0;
                }
                pair.Key.ClearInput(InputType.Shoot); pair.Key.ClearInput(InputType.Aim);
                states.Remove(pair.Key);
            }
        }
        public void Initialize()
        {
            harmony = new Harmony("aic.smoke.retaliation");
            try
            {
                harmony.Patch(AccessTools.Method(typeof(Character), "ApplyAttack"), prefix: new HarmonyMethod(GetType(), nameof(BeforeHit)),
                    finalizer: new HarmonyMethod(GetType(), nameof(HitEnd)));
                foreach (var type in new[] { typeof(HumanAIController), typeof(EnemyAIController) })
                    harmony.Patch(AccessTools.Method(type, "OnAttacked"), postfix: new HarmonyMethod(GetType(), nameof(Attacked)));
                harmony.Patch(AccessTools.Method(typeof(HumanAIController), "Update", new[] { typeof(float) }), postfix: new HarmonyMethod(GetType(), nameof(Posture)));
                harmony.Patch(AccessTools.Method(typeof(EnemyAIController), "Update", new[] { typeof(float) }), postfix: new HarmonyMethod(GetType(), nameof(MonsterUpdate)));
                harmony.Patch(AccessTools.Method(typeof(EnemyAIController), "UpdateAttack"), prefix: new HarmonyMethod(GetType(), nameof(AttackNormally)));
                harmony.Patch(AccessTools.Method(typeof(AIObjectiveCombat), "Act"), prefix: new HarmonyMethod(GetType(), nameof(CombatAct)));
                harmony.Patch(AccessTools.Method(typeof(AIObjectiveCombat), "GetPriority"), postfix: new HarmonyMethod(GetType(), nameof(CombatPriority)));
                harmony.Patch(AccessTools.Method(typeof(GameScreen), "Update"), postfix: new HarmonyMethod(GetType(), nameof(Update)));
                harmony.Patch(AccessTools.Method(typeof(GameSession), "EndRound"), postfix: new HarmonyMethod(GetType(), nameof(Clear)));
            }
            catch (Exception e) { harmony.UnpatchSelf(); LuaCsLogger.LogError("[AIC SmokeRetaliation] " + e); }
        }
        private static void Clear()
        {
            foreach (var pair in states)
                if (pair.Value.Objective != null && pair.Key.AIController is HumanAIController human)
                { pair.Value.Objective.Abandon = true; human.ObjectiveManager.Objectives.Remove(pair.Value.Objective); human.SortTimer = 0; }
            states.Clear();
            hitDirection = null;
        }
        public void Dispose() { harmony?.UnpatchSelf(); Clear(); }
        public void PreInitPatching() { }
        public void OnLoadCompleted() { }
    }
}
