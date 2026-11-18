using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.LuaCs;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    // Keep each shot or melee swing, its damage and deferred alarms attached to one attack.
    public sealed partial class InvisibleKiller : IAssemblyPlugin
    {
        private static readonly Identifier Talent = "aic_invisible_killer".ToIdentifier();
        private sealed class Notice
        {
            internal AIController AI;
            internal Character Attacker;
            internal AttackResult Result;
        }
        private sealed class Shot
        {
            internal Item Weapon;
            internal Character User;
            internal bool Melee;
            internal bool Talent, Hidden, Smoke, Fired, Success, Hit, Finished, Processed, Revealed;
            internal float Sound, Sight;
            internal double Born, HitAt;
            internal Shot Parent;
            internal int Queued;
            internal readonly HashSet<Character> WitnessedDeaths = new();
            internal readonly List<Notice> Notices = new();
            internal readonly List<Projectile> Projectiles = new();
        }
        private sealed class Hit
        {
            internal Shot Shot;
            internal Character Victim;
            internal Attack Attack;
            internal float Multiplier;
            internal bool Down, Dead, Stunned, Boosted;
            internal Hit Parent;
        }
        private static ConditionalWeakTable<Projectile, Shot> projectiles = new();
        private static readonly List<Shot> pending = new();
        private static Shot firing;
        private static Hit hitting;
        private static bool replaying;
        private Harmony harmony;
        private static bool Authority => GameMain.NetworkMember?.IsClient != true;
        private static bool Down(Character c) => c.IsIncapacitated || c.CharacterHealth.Vitality <= 0;
        private static void BeforeUse(RangedWeapon __instance, Character character, out Shot __state)
        {
            __state = null;
            if (!Authority || character == null) return;
            if (firing?.Weapon == __instance.Item && firing.User == character) return;
            __state = Capture(__instance.Item, character);
            if (__state != null) firing = __state;
        }
        private static Shot Capture(Item weapon, Character character)
        {
            var source = Concealment.Source(character);
            bool talent = character.HasTalent(Talent);
            bool smoke = talent && SmokeObscurant.Contains(character.WorldPosition);
            if (source == null && !smoke) return null;
            return new Shot { Weapon = weapon, User = character,
                Hidden = source?.Concealed == true || smoke, Smoke = smoke, Talent = talent, Born = Timing.TotalTime,
                Sound = weapon.AiTarget?.SoundRange ?? 0,
                Sight = weapon.AiTarget?.SightRange ?? 0, Parent = firing };
        }
        private static void AfterUse(Shot __state, bool __result)
        {
            if (__state == null) return;
            __state.Fired |= __result;
            CompleteFire(__state);
        }
        private static void RevealShot(Shot shot)
        {
            if (shot.Revealed || (shot.Hidden && shot.Talent)) return;
            shot.Revealed = true;
            Concealment.Reveal(shot.User, 1.2f);
        }
        private static void CompleteFire(Shot shot)
        {
            if (!shot.Fired || shot.Processed) return;
            shot.Processed = true;
            if (shot.Hidden && shot.Talent)
            {
                // A hitscan can resolve inside Use; a physical projectile resolves later.
                if (!shot.Finished && !pending.Contains(shot)) pending.Add(shot);
                Mute(shot);
            }
            else RevealShot(shot);
        }
        private static void BeforeShoot(Projectile __instance, Character user, out Shot __state)
        {
            __state = null;
            if (!Authority || user == null) return;
            if (projectiles.TryGetValue(__instance, out var queued) && !queued.Finished && queued.User == user && firing != queued)
            { queued.Parent = firing; firing = __state = queued; }
            if (firing == null || firing.User != user)
            {
                // Also cover real shots invoked without the usual RangedWeapon.Use wrapper.
                Item weapon = null;
                foreach (var held in user.HeldItems)
                    if (held == __instance.Launcher || (__instance.Launcher == null && held.GetComponent<RangedWeapon>() != null))
                    { weapon = held; break; }
                if (weapon == null) return;
                __state = Capture(weapon, user);
                if (__state == null) return;
                firing = __state;
            }
            firing.Fired = true;
            // Do not depend on inflicted health damage or on the ammunition type.
            RevealShot(firing);
        }
        private static void EndShoot(Shot __state, Exception __exception)
        {
            if (__state == null) return;
            try
            {
                if (__exception == null) CompleteFire(__state); else Finish(__state, false);
            }
            finally { firing = __state.Parent; }
        }
        private static void EndUse(Shot __state, Exception __exception)
        {
            if (__state == null) return;
            firing = __state.Parent;
            if (__exception != null) Finish(__state, false);
        }
        private static void Launch(Projectile __instance, Character user)
        {
            projectiles.Remove(__instance);
            if (!Authority || firing == null || user != firing.User) return;
            firing.Fired = true;
            projectiles.Add(__instance, firing);
            firing.Projectiles.Add(__instance);
        }
        private static Shot Source(Attack attack)
        {
            if (firing != null && (attack?.SourceItem == firing.Weapon
                || (firing.Melee && attack == firing.Weapon.GetComponent<MeleeWeapon>()?.Attack))) return firing;
            var projectile = attack?.SourceItem?.GetComponent<Projectile>();
            if (projectile != null && projectiles.TryGetValue(projectile, out var shot)) return shot;
            var melee = attack?.SourceItem?.GetComponent<MeleeWeapon>();
            return melee != null && swings.TryGetValue(melee.Item, out var swing) && !swing.Finished && melee.User == swing.User ? swing : null;
        }
        internal static Action<Projectile> DeferProjectile(Projectile source = null)
        {
            Shot shot = firing;
            if (source != null && projectiles.TryGetValue(source, out var inherited)) shot = inherited;
            if (shot == null || shot.Finished) return null;
            shot.Queued++;
            bool consumed = false;
            return projectile =>
            {
                if (consumed) return;
                consumed = true; shot.Queued--;
                if (projectile == null || shot.Finished) return;
                projectiles.Remove(projectile); projectiles.Add(projectile, shot);
            };
        }
        internal static float BaseShotMultiplier(Attack attack)
        {
            for (var hit = hitting; hit != null; hit = hit.Parent)
                if (hit.Attack == attack && hit.Boosted) return hit.Multiplier;
            return attack?.DamageMultiplier ?? 1;
        }
        private static void BeforeHit(Character __instance, Character attacker, Attack attack, out Hit __state)
        {
            __state = null;
            if (!Authority) return;
            var shot = Source(attack);
            if (shot == null || attacker != shot.User || __instance.IsDead || __instance == attacker) return;
            var hit = new Hit { Shot = shot, Victim = __instance, Attack = attack, Multiplier = attack.DamageMultiplier,
                Dead = __instance.IsDead, Down = Down(__instance), Stunned = __instance.Stun > 0, Parent = hitting };
            __state = hitting = hit;
            bool enemy = !HumanAIController.IsFriendly(attacker, __instance);
            // Smoke physically obscures the shot even from an enemy who remembers the shooter.
            // Optical/posture concealment still requires that this enemy has not identified them.
            bool hidden = HiddenFromVictim(shot, __instance);
            if (shot.Talent && hidden && enemy)
            {
                bool alreadyScaled = false;
                for (var parent = hit.Parent; parent != null; parent = parent.Parent)
                    if (parent.Attack == attack && parent.Boosted) { alreadyScaled = true; break; }
                if (!alreadyScaled) { attack.DamageMultiplier = hit.Multiplier * 2; hit.Boosted = true; }
            }
        }
        private static void AfterHit(Hit __state, Exception __exception)
        {
            if (__state == null) return;
            if (__state.Boosted) __state.Attack.DamageMultiplier = __state.Multiplier;
            hitting = __state.Parent;
            var shot = __state.Shot;
            shot.Hit = true; shot.HitAt = Timing.TotalTime;
            if (__exception != null) { Finish(shot, false); return; }
            var victim = __state.Victim;
            bool takedown = (!__state.Dead && victim.IsDead) || (!__state.Down && Down(victim))
                || (!__state.Stunned && victim.Stun > 0);
            if (!__state.Boosted || !takedown) return;
            shot.Success = true;
            if (!__state.Dead && victim.IsDead) WitnessKill(shot, victim);
            // A melee contact can apply more effects after ApplyAttack returns; finish its result at the contact boundary.
            if (!shot.Melee) ApplyPanic(victim, shot.User);
        }
        private static bool Attacked(HumanAIController __instance, Character attacker, AttackResult attackResult)
            => DeferNotice(__instance, attacker, attackResult);
        private static bool EnemyAttacked(EnemyAIController __instance, Character attacker, AttackResult attackResult)
            => DeferNotice(__instance, attacker, attackResult);
        private static bool DeferNotice(AIController ai, Character attacker, AttackResult attackResult)
        {
            if (replaying) return true;
            for (var hit = hitting; hit != null; hit = hit.Parent)
            {
                if (!hit.Boosted || hit.Shot.Finished || !hit.Shot.Hidden || !hit.Shot.Talent
                    || hit.Victim != ai.Character || hit.Shot.User != attacker) continue;
                hit.Shot.Notices.Add(new Notice { AI = ai, Attacker = attacker, Result = attackResult });
                return false;
            }
            // Melee OnImpact status effects execute outside the inner Character.ApplyAttack call.
            if (impacting?.Eligible == true && !impacting.Strike.Finished && impacting.Victim == ai.Character
                && impacting.Strike.User == attacker)
            {
                impacting.Strike.Notices.Add(new Notice { AI = ai, Attacker = attacker, Result = attackResult });
                return false;
            }
            return true;
        }
        private static void Mute(Shot shot)
        {
            if (shot.Weapon.Removed || shot.Weapon.AiTarget == null) return;
            shot.Weapon.AiTarget.SoundRange = shot.Sound;
            shot.Weapon.AiTarget.SightRange = shot.Sight;
        }
        private static void Finish(Shot shot, bool quiet)
        {
            if (shot.Finished) return;
            shot.Finished = true;
            if (quiet) Mute(shot);
            if (!quiet)
            {
                if (!shot.Weapon.Removed && shot.Weapon.AiTarget is AITarget target)
                {
                    target.SoundRange = Math.Max(target.SoundRange, target.MaxSoundRange);
                    target.SightRange = Math.Max(target.SightRange, target.MaxSightRange);
                }
                Concealment.Reveal(shot.User, 1.2f);
                bool old = replaying; replaying = true;
                try
                {
                    foreach (var notice in shot.Notices)
                        if (!notice.AI.Character.Removed) notice.AI.OnAttacked(notice.Attacker, notice.Result);
                }
                finally { replaying = old; }
            }
            shot.Notices.Clear();
        }
        private static void Update()
        {
            if (!Authority) return;
            for (int i = pending.Count - 1; i >= 0; i--)
            {
                var shot = pending[i];
                bool flying = false;
                foreach (var projectile in shot.Projectiles)
                    if (!projectile.Item.Removed && projectile.IsActive && projectile.lastTarget == null)
                    { flying = true; break; }
                bool ready = shot.Queued == 0 && (shot.Melee
                    ? shot.Weapon.GetComponent<MeleeWeapon>()?.Hitting != true && Timing.TotalTime - shot.Born >= 0.05 && (!shot.Hit || Timing.TotalTime - shot.HitAt >= 0.05)
                    : (shot.Hit && Timing.TotalTime - shot.HitAt >= 0.05) || (!flying && Timing.TotalTime - shot.Born >= 0.05));
                // Give pellets / same-frame hits time to finish before deciding the whole discharge.
                // A swing stays pending until its collision window closes, including multi-target contacts.
                if (!shot.Finished && (ready || Timing.TotalTime - shot.Born >= 30)) Finish(shot, shot.Success);
                if (shot.Finished || shot.User.Removed || shot.Weapon.Removed) pending.RemoveAt(i);
            }
        }
        private static void ApplyPanic(Character victim, Character attacker)
        {
            if (!AfflictionPrefab.Prefabs.TryGet("aic_panic".ToIdentifier(), out var prefab)) return;
            foreach (var target in Character.CharacterList)
            {
                if (target == victim || target == attacker || target.Removed || !target.Enabled || target.IsDead
                    || !target.IsHuman || target.IsIncapacitated || BrutalSlaughter.Fearless(target)
                    || HumanAIController.IsFriendly(attacker, target)
                    || Vector2.DistanceSquared(victim.WorldPosition, target.WorldPosition) > 100 * 100) continue;
                var existing = target.CharacterHealth.GetAffliction(prefab.Identifier);
                if (existing != null && existing.Strength >= 0.5f) continue;
                var affliction = prefab.Instantiate(0.5f); affliction.Source = attacker;
                target.CharacterHealth.ApplyAffliction(null, affliction);
            }
        }
        private static void WitnessKill(Shot shot, Character victim)
        {
            if (!shot.WitnessedDeaths.Add(victim)) return;
            foreach (var observer in Character.CharacterList)
            {
                if (observer == victim || observer == shot.User || observer.Removed || observer.IsDead || !observer.Enabled
                    || observer.IsIncapacitated || observer.AIController == null || observer.Submarine != victim.Submarine
                    || HumanAIController.IsFriendly(shot.User, observer) || !OpticalCamouflageAI.RawVisible(observer, victim)) continue;
                OpticalCamouflageAI.KillClue(observer, shot.User, victim.WorldPosition, victim.Submarine);
                CautiousInvestigation.ContinueAlert(observer);
            }
        }
        public void Initialize()
        {
            harmony = new Harmony("aic.invisible.killer");
            try
            {
                harmony.Patch(AccessTools.Method(typeof(RangedWeapon), "Use", new[] { typeof(float), typeof(Character) }),
                    prefix: new HarmonyMethod(GetType(), nameof(BeforeUse)), postfix: new HarmonyMethod(GetType(), nameof(AfterUse)),
                    finalizer: new HarmonyMethod(GetType(), nameof(EndUse)));
                PatchMelee();
                harmony.Patch(AccessTools.Method(typeof(BatteryHitscanWeapon), "Use", new[] { typeof(float), typeof(Character) }),
                    prefix: new HarmonyMethod(GetType(), nameof(BeforeUse)), postfix: new HarmonyMethod(GetType(), nameof(AfterUse)),
                    finalizer: new HarmonyMethod(GetType(), nameof(EndUse)));
                harmony.Patch(AccessTools.Method(typeof(Projectile), "Launch"), prefix: new HarmonyMethod(GetType(), nameof(Launch)));
                harmony.Patch(AccessTools.Method(typeof(Projectile), "Shoot"), prefix: new HarmonyMethod(GetType(), nameof(BeforeShoot)),
                    finalizer: new HarmonyMethod(GetType(), nameof(EndShoot)));
                harmony.Patch(AccessTools.Method(typeof(Character), "ApplyAttack"), prefix: new HarmonyMethod(GetType(), nameof(BeforeHit)),
                    finalizer: new HarmonyMethod(GetType(), nameof(AfterHit)));
                harmony.Patch(AccessTools.Method(typeof(HumanAIController), "OnAttacked"), prefix: new HarmonyMethod(GetType(), nameof(Attacked)));
                harmony.Patch(AccessTools.Method(typeof(EnemyAIController), "OnAttacked"), prefix: new HarmonyMethod(GetType(), nameof(EnemyAttacked)));
                harmony.Patch(AccessTools.Method(typeof(GameScreen), "Update"), postfix: new HarmonyMethod(GetType(), nameof(Update)));
                harmony.Patch(AccessTools.Method(typeof(GameSession), "EndRound"), postfix: new HarmonyMethod(GetType(), nameof(Clear)));
            }
            catch (Exception e) { harmony.UnpatchSelf(); LuaCsLogger.LogError("[AIC InvisibleKiller] " + e); }
        }
        private static void Clear()
        { projectiles = new(); swings = new(); pending.Clear(); firing = null; hitting = null; impacting = null; }
        public void Dispose() { harmony?.UnpatchSelf(); Clear(); }
        public void PreInitPatching() { }
        public void OnLoadCompleted() { }
    }
}
