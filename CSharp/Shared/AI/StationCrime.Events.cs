using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using Barotrauma;
using Barotrauma.Items.Components;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    public sealed partial class StationCrime
    {
        private enum Event { Theft, Corpse, Attack, Inspection, Damage }
        private sealed class Scope
        {
            internal Scope Previous;
            internal Character Actor;
            internal Character Witness;
            internal Case File;
            internal Event Kind;
        }
        private static Scope context;
        private const string EvidencePrefix = "aic_crime_evidence_";
        private static readonly Dictionary<Character, Character> dragging = new();
        private static readonly List<Character> observerSnapshot = new();
        private static Scope Enter(Character actor, Event kind, bool create = true)
        {
            var scope = new Scope { Previous = context, Actor = actor, Kind = kind,
                File = create ? Open(actor) : Find(actor) };
            context = scope; return scope;
        }
        private static Exception Leave(Exception __exception, Scope __state)
        {
            if (__state != null) context = __state.Previous;
            return __exception;
        }
        private static string EvidenceToken(Item item)
        {
            var tag = item.GetTags().FirstOrDefault(t => t.Value.StartsWith(EvidencePrefix, StringComparison.Ordinal));
            if (!tag.IsEmpty) return tag.Value;
            string token = EvidencePrefix + Guid.NewGuid().ToString("N");
            // A saved evidence key only; it never changes Illegitimate/AllowStealing/ownership.
            item.AddTag(token); return token;
        }
        private static void Theft(Item item, Character thief, out Scope __state)
        {
            __state = null;
            if (!Authority || item == null || thief == null || item.GetComponent<LevelResource>() != null
                || (thief.IsBot && item.HasTag(AIObjectiveGetItem.AllowedItemsToTake))) return;
            EnsureLoaded();
            if (!Special(thief) || thief.Submarine?.Info?.IsOutpost != true
                || (!item.Illegitimate && item.OwnInventory?.FindItem(i => i.Illegitimate, recursive: true) == null)) return;
            if (item.HasTag(Tags.Handcuffs) && thief.HasEquippedItem(item)) return;
            var hulls = thief.Submarine.GetHulls(alsoFromConnectedSubs: true);
            if ((item.HasTag(Tags.FireExtinguisher) && hulls.Any(h => h.FireSources.Any()))
                || (item.HasTag(Tags.DivingGear) && hulls.Any(h => h.ConnectedGaps.Any(g =>
                    AIObjectiveFixLeaks.IsValidTarget(g, thief, allowInAnySub: true))))) return;
            __state = Enter(thief, Event.Theft);
            var file = __state.File;
            string token = EvidenceToken(item);
            var evidence = file.Evidence.FirstOrDefault(e => e.Token == token);
            if (evidence == null)
            {
                evidence = new Evidence { Token = token,
                    Cost = Math.Clamp(item.Prefab.GetMinPrice().GetValueOrDefault() * 0.0025f, 0.025f, 1f) };
                file.Evidence.Add(evidence);
                Save();
            }
            if (Timing.TotalTime >= evidence.NextClue)
            { evidence.NextClue = Timing.TotalTime + 0.25; Clue(thief, 0.35f); }
        }
        private static string ExistingEvidenceToken(Item item)
        {
            if (item == null) return null;
            var tag = item.GetTags().FirstOrDefault(t => t.Value.StartsWith(EvidencePrefix, StringComparison.Ordinal));
            return tag.IsEmpty ? null : tag.Value;
        }
        private static bool HasTrackedEvidence(Item item)
        {
            // Stolen containers can have the evidence tag on the outer item while native
            // round-end accounting checks the contained item separately.
            for (var current = item; current != null;)
            {
                if (ExistingEvidenceToken(current) != null) return true;
                var root = current.RootContainer;
                if (root == null || ReferenceEquals(root, current)) return false;
                current = root;
            }
            return false;
        }
        private static bool TheftPenalty(Item item, ref float __result)
        {
            if (!Authority || item == null) return true;
            if (context?.File is not Case file)
            {
                // CampaignMode.End -> Location.RegisterTakenItems calls this outside ItemTaken,
                // with no AIC theft scope. Suppress vanilla's end-of-round loss only when AIC
                // already recorded evidence; stealth cases must be decided by ChargeEvidence.
                if (!HasTrackedEvidence(item)) return true;
                __result = 0; return false;
            }
            if (!HasTrackedEvidence(item)) return true;
            string token = ExistingEvidenceToken(item) ?? ExistingEvidenceToken(item.RootContainer);
            var evidence = file.Evidence.FirstOrDefault(e => e.Token == token);
            if (evidence == null) return true;
            if (evidence.Charged) { __result = 0; return false; }
            evidence.Charged = true; Save(); return true;
        }
        private static void ChargeEvidence(Case file, Character actor)
        {
            if (!file.Evidence.Any(e => !e.Charged) || file.Location != Location
                || campaign?.CurrentLocation?.Reputation is not Reputation rep) return;
            var scope = Enter(actor, Event.Theft, create: false);
            try
            {
                foreach (var e in file.Evidence.Where(e => !e.Charged))
                {
                    e.Charged = true;
                    rep.AddReputation(-e.Cost);
                }
            }
            finally { context = scope.Previous; }
            Save();
        }
        private static void Attack(Character npc, Character attacker, AttackResult attackResult, out Scope __state)
        {
            __state = null;
            if (!Authority || npc == null || npc.IsDead || npc.IsInstigator || npc.TeamID != CharacterTeamType.FriendlyNPC
                || attacker == null || attackResult.Damage <= 0) return;
            EnsureLoaded();
            if (!Special(attacker)) return;
            __state = Enter(attacker, Event.Attack);
            __state.Witness = npc;
            if (OpticalCamouflageAI.VisibleForTracking(npc, attacker)) See(__state.File, attacker, npc);
        }
        private static void Respond(HumanAIController __instance, Character attacker, AttackResult attackResult, out Scope __state)
        {
            __state = null;
            if (!Authority || __instance.Character.TeamID != CharacterTeamType.FriendlyNPC || attacker == null
                || attackResult.TotalDamageWithKarmaPenalty <= 0.01f
                || (Level.Loaded?.Type != LevelData.LevelType.Outpost && __instance.Character.Submarine?.Info?.IsOutpost != true)) return;
            EnsureLoaded();
            // Native RespondToAttack sets IsCriminal and creates combat BEFORE OutpostNPCAttacked.
            if (Special(attacker))
            { __state = Enter(attacker, Event.Attack); __state.Witness = __instance.Character; }
        }
        private static void Damage(Character attacker, out Scope __state)
        {
            __state = null;
            if (!Authority || attacker == null) return;
            EnsureLoaded();
            if (Special(attacker)) __state = Enter(attacker, Event.Damage);
        }
        private static void Plant(Character offender, out Scope __state) => Damage(offender, out __state);
        private static void CorpseCheck(out Scope __state)
        {
            __state = null;
            if (!Authority) return;
            // Target is selected by native code while looping over dragged bodies.
            __state = new Scope { Previous = context, Kind = Event.Corpse };
            context = __state;
        }
        internal static bool CrimeVisible(Character observer, Character actor)
        {
            if (!Authority || context == null || !StationObserver(observer)) return true;
            if (context.Kind != Event.Theft && context.Kind != Event.Corpse) return true;
            if (context.Kind == Event.Theft && context.Actor != actor) return true;
            if (context.Kind == Event.Corpse)
            {
                if (!Special(actor)) return true;
                context.Actor = actor; context.File = Open(actor);
            }
            var file = context.File;
            if (file == null) return true;
            See(file, actor, observer);
            // The native vision result has already passed the concealment awareness gate.
            if (!file.Wanted && AnonymousIdentity.StationCover(actor)) return false;
            return true;
        }
        private static bool CameraVisible(Character target, ISpatialEntity seeingEntity, bool seeThroughWindows, bool checkFacing)
        {
            // Cameras have no AIC per-NPC awareness meter. They cannot identify an invisible body.
            if (Authority && context?.Kind == Event.Theft && context.Actor == target
                && seeingEntity is Item camera && camera.HasTag(Tags.Camera)
                && (OpticalCamouflageAI.Hidden(target) || AnonymousIdentity.StationCover(target))) return false;
            return ISpatialEntity.IsCharacterVisible(target, seeingEntity, seeThroughWindows, checkFacing);
        }
        private static IEnumerable<CodeInstruction> TheftCameras(IEnumerable<CodeInstruction> instructions)
        {
            var native = AccessTools.Method(typeof(ISpatialEntity), "IsCharacterVisible");
            var replacement = AccessTools.Method(typeof(StationCrime), nameof(CameraVisible));
            int count = 0;
            foreach (var instruction in instructions)
            {
                if (instruction.Calls(native)) { instruction.opcode = OpCodes.Call; instruction.operand = replacement; count++; }
                yield return instruction;
            }
            if (count != 1) throw new InvalidOperationException("AIC theft camera call changed: " + count);
        }
        private static bool Combat(HumanAIController __instance, Character target)
        {
            if (!Authority || !StationObserver(__instance.Character) || target?.IsOnPlayerTeam != true) return true;
            var file = Find(target);
            if (OpticalCamouflageAI.Hidden(target) && !OpticalCamouflageAI.Known(__instance.Character, target)
                && !OpticalCamouflageAI.VisibleForTracking(__instance.Character, target))
            {
                // Native attack broadcasts also treat a visible HULL as a visible attacker.
                // Investigate the reported victim/crime point, not an invisible actor's live position.
                var witness = context?.Witness;
                if (witness != null)
                    CautiousInvestigation.HearSound(__instance.Character, witness.WorldPosition, witness.Submarine);
                else if (context?.Kind == Event.Theft && file?.Observed == true)
                    CautiousInvestigation.HearSound(__instance.Character, target.WorldPosition, target.Submarine);
                return false;
            }
            if (file == null) return true;
            if (context?.Actor == target && (context.Kind == Event.Theft || context.Kind == Event.Corpse)
                && !file.Wanted && AnonymousIdentity.StationCover(target)) return false;
            // Once pursuit has lost sight, a radio/old objective must not restore live coordinates.
            if (file.Escaped && !OpticalCamouflageAI.VisibleForTracking(__instance.Character, target)) return false;
            if (file.Escaped && !file.Confirmed && Changed(file, target)) return false;
            return true;
        }
        private static void CombatAdded(HumanAIController __instance, Character target, AIObjectiveCombat.CombatMode mode, bool __runOriginal)
        {
            if (!Authority || !__runOriginal || !StationObserver(__instance.Character) || target == null
                || mode == AIObjectiveCombat.CombatMode.None) return;
            var file = Find(target);
            if (file == null) return;
            // Native delayed combat is not in Objectives yet, but the accepted alert already exists.
            if (!file.Wanted) { file.Wanted = true; Save(); }
        }
        private static void InspectScope(AIObjectiveCheckStolenItems __instance, out Scope __state)
        {
            __state = null;
            if (Authority && StationObserver(__instance.character) && Find(__instance.Target) != null)
                __state = Enter(__instance.Target, Event.Inspection, create: false);
        }
        private static void Inspected(AIObjectiveCheckStolenItems __instance, float ___inspectTimer)
        {
            if (!Authority || ___inspectTimer > 0 || !StationObserver(__instance.character)
                || __instance.character.SelectedCharacter != __instance.Target
                || Vector2.DistanceSquared(__instance.character.WorldPosition, __instance.Target.WorldPosition) > 140 * 140
                || !OpticalCamouflageAI.Unobstructed(__instance.character, __instance.Target)) return;
            var file = Find(__instance.Target);
            if (file == null) return;
            Confirm(file);
            if (file.Observed) ChargeEvidence(file, __instance.Target);
        }
        private static void Arrested(AIObjectiveCombat __instance)
        {
            if (!Authority || !StationObserver(__instance.character) || !__instance.character.IsSecurity
                || __instance.Enemy?.IsKnockedDownOrRagdolled != true || !__instance.character.HasBothHands
                || !__instance.character.CanInteractWith(__instance.Enemy)) return;
            var file = Find(__instance.Enemy);
            if (file != null) { Confirm(file); ChargeEvidence(file, __instance.Enemy); }
        }
        private static bool CheckAct(AIObjectiveCheckStolenItems __instance)
        {
            if (!Authority || !StationObserver(__instance.character)
                || (Find(__instance.Target) == null && !OpticalCamouflageAI.Hidden(__instance.Target))) return true;
            if (OpticalCamouflageAI.VisibleForTracking(__instance.character, __instance.Target)) return true;
            // A search uses a last-seen point; a pat-down must not navigate to an unseen actor.
            __instance.Abandon = true; return false;
        }
        private static void Clue(Character actor, float amount)
        {
            if (!OpticalCamouflageAI.Hidden(actor)) return;
            foreach (var witness in Character.CharacterList)
                if (StationObserver(witness) && witness.Submarine == actor.Submarine
                    && Vector2.DistanceSquared(witness.WorldPosition, actor.WorldPosition) <= 600 * 600
                    && OpticalCamouflageAI.RawVisible(witness, actor))
                    OpticalCamouflageAI.CrimeClue(witness, actor, amount);
        }
        private static void Think()
        {
            if (!Authority || Timing.TotalTime < nextThink) return;
            nextThink = Timing.TotalTime + 0.2;
            EnsureLoaded();
            observerSnapshot.Clear();
            foreach (var character in Character.CharacterList)
                if (StationObserver(character)) observerSnapshot.Add(character);
            foreach (var actor in Character.CharacterList)
            {
                if (!actor.IsOnPlayerTeam || actor.Removed || actor.IsDead || actor.Info == null) continue;
                var body = actor.SelectedCharacter;
                if (body?.IsDead == true && actor.Submarine?.Info?.IsOutpost == true && Special(actor))
                {
                    if (!dragging.TryGetValue(actor, out var previous) || previous != body)
                    {
                        dragging[actor] = body;
                        Open(actor); Clue(actor, 0.35f);
                    }
                    if (actor.AnimController.Collider.LinearVelocity.LengthSquared() > 0.04f) Clue(actor, 0.12f);
                }
                else dragging.Remove(actor);
                var file = Find(actor);
                if (file == null) continue;
                bool seen = false, pursuit = false;
                foreach (var observer in observerSnapshot)
                {
                    pursuit |= LastSeenSearch.Pursuing(observer, actor);
                    if (Vector2.DistanceSquared(observer.WorldPosition, actor.WorldPosition) > 1000 * 1000
                        || !OpticalCamouflageAI.VisibleForTracking(observer, actor)) continue;
                    // After escape, changed anonymous clothes cannot be linked through the entity ID.
                    if (file.Escaped && !file.Confirmed && Changed(file, actor)) continue;
                    seen = true; See(file, actor, observer);
                    if (!file.Wanted && !AnonymousIdentity.StationCover(actor)
                        && (file.Evidence.Count > 0 || body?.IsDead == true))
                    { file.Wanted = true; Save(); }
                    if (observer.AIController is not HumanAIController ai || !observer.IsSecurity) continue;
                    if (actor.IsHandcuffed || actor.IsIncapacitated) continue;
                    if (file.Wanted)
                    {
                        if (SpaceBackpackAI.ActiveCombat(observer)?.Enemy != actor && !LastSeenSearch.SearchingFor(observer, actor))
                            ai.AddCombatObjective(AIObjectiveCombat.CombatMode.Arrest, actor);
                    }
                    else if (Timing.TotalTime >= file.CheckAfter && !ai.ObjectiveManager.Objectives
                        .OfType<AIObjectiveCheckStolenItems>().Any(o => o.Target == actor && !o.Abandon && !o.IsCompleted))
                    {
                        file.CheckAfter = Timing.TotalTime + 15;
                        ai.ObjectiveManager.AddObjective(new AIObjectiveCheckStolenItems(observer, actor, ai.ObjectiveManager));
                    }
                }
                if (file.Observed && !AnonymousIdentity.StationCover(actor)) ChargeEvidence(file, actor);
                if (!seen && !pursuit && Timing.TotalTime - file.LastSeen >= EscapeDelay)
                {
                    if (!file.Escaped) { file.Escaped = true; Save(); }
                    if (!file.Confirmed && Changed(file, actor))
                    {
                        file.Closed = true; file.Debts.Clear();
                        // Restore only the flag acquired during this unconfirmed case.
                        if (!file.WasCriminal) actor.IsCriminal = false;
                        if (!file.WasOffensive) actor.IsActingOffensively = false;
                        Save();
                    }
                }
                if (file.Confirmed && file.Debts.Count > 0) Confirm(file);
            }
            foreach (var actor in dragging.Keys.Where(c => c.Removed || c.IsDead).ToArray()) dragging.Remove(actor);
            cases.RemoveAll(f => f.Closed);
        }
        private void PatchEvents()
        {
            void ScopePatch(Type type, string method, string prefix)
                => harmony.Patch(AccessTools.Method(type, method), prefix: new HarmonyMethod(GetType(), prefix),
                    finalizer: new HarmonyMethod(GetType(), nameof(Leave)));
            ScopePatch(typeof(HumanAIController), "ItemTaken", nameof(Theft));
            ScopePatch(typeof(HumanAIController), "CheckForDraggedCorpses", nameof(CorpseCheck));
            ScopePatch(typeof(CampaignMode), "OutpostNPCAttacked", nameof(Attack));
            ScopePatch(typeof(HumanAIController), "RespondToAttack", nameof(Respond));
            ScopePatch(typeof(HumanAIController), "StructureDamaged", nameof(Damage));
            ScopePatch(typeof(HumanAIController), "PlantUprooted", nameof(Plant));
            ScopePatch(typeof(AIObjectiveCheckStolenItems), "Act", nameof(InspectScope));
            harmony.Patch(AccessTools.Method(typeof(AIObjectiveCheckStolenItems), "Act"), prefix: new HarmonyMethod(GetType(), nameof(CheckAct)));
            harmony.Patch(AccessTools.Method(typeof(AIObjectiveCheckStolenItems), "Inspect"), prefix: new HarmonyMethod(GetType(), nameof(Inspected)));
            harmony.Patch(AccessTools.Method(typeof(AIObjectiveCombat), "OnArrestTargetReached"), postfix: new HarmonyMethod(GetType(), nameof(Arrested)));
            harmony.Patch(AccessTools.Method(typeof(HumanAIController), "ApplyStealingReputationLoss"), prefix: new HarmonyMethod(GetType(), nameof(TheftPenalty)));
            harmony.Patch(AccessTools.Method(typeof(HumanAIController), "AddCombatObjective"), prefix: new HarmonyMethod(GetType(), nameof(Combat)),
                postfix: new HarmonyMethod(GetType(), nameof(CombatAdded)));
            harmony.Patch(AccessTools.Method(typeof(HumanAIController), "ItemTaken"), transpiler: new HarmonyMethod(GetType(), nameof(TheftCameras)));
        }
    }
}
