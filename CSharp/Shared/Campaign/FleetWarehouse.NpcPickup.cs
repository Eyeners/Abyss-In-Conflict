using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using HarmonyLib;

namespace AIC.Components
{
    internal static partial class FleetWarehouse
    {
        private sealed class PickupAttempt
        {
            internal double RetryAt;
            internal Item Desk;
            internal ItemPrefab NoRoomFor;
            internal IEnumerator<(ItemPrefab Goods, XElement State)> Candidates;
        }
        private static readonly ConditionalWeakTable<AIObjectiveGetItem, PickupAttempt> attempts = new();
        private sealed class PickupStock
        {
            internal double RefreshAt;
            internal Dictionary<Identifier,int> Counts;
        }
        private static readonly ConditionalWeakTable<Level, PickupStock> pickupStocks = new();
        private static readonly Func<AIObjectiveGetItem, Item, bool> acceptsPickup =
            AccessTools.MethodDelegate<Func<AIObjectiveGetItem, Item, bool>>(AccessTools.Method(typeof(AIObjectiveGetItem), "CheckItem"));
        private static readonly Type rescueType = AccessTools.TypeByName("Barotrauma.AIObjectiveRescue");
        private static readonly FieldInfo treatmentScores = AccessTools.Field(rescueType, "currentTreatmentSuitabilities");

        internal static void InstallNpcPickup(Harmony harmony)
        {
            harmony.Patch(AccessTools.Method(typeof(AIObjectiveGetItem), "Act"),
                prefix: new HarmonyMethod(typeof(FleetWarehouse), nameof(SearchForMissingUnits)),
                finalizer: new HarmonyMethod(typeof(FleetWarehouse), nameof(RestoreInventorySearch)));
            harmony.Patch(AccessTools.Method(typeof(AIObjectiveGetItem), "HandlePotentialItems"),
                prefix: new HarmonyMethod(typeof(FleetWarehouse), nameof(SeekWarehouse)));
            harmony.Patch(AccessTools.Method(rescueType, "GiveTreatment"),
                transpiler: new HarmonyMethod(typeof(FleetWarehouse), nameof(IncludeStockedTreatments)));
        }

        // CheckInventory accepts the first matching item, even if CountItems still requires
        // several. Don't keep selecting the NPC's own first unit while searching for the rest.
        private static void SearchForMissingUnits(AIObjectiveGetItem __instance, ref bool ___checkInventory, out bool __state)
        {
            __state = false;
            if (!___checkInventory || __instance.ItemCount <= 1 || __instance.IdentifiersOrTags == null ||
                !enabled || !Level.IsLoadedOutpost || GameMain.NetworkMember?.IsClient == true ||
                PickupDesk(__instance.character) == null) return;
            int held = __instance.character.Inventory.AllItems.Count(item => acceptsPickup(__instance, item));
            if (held > 0 && held < __instance.ItemCount)
            {
                ___checkInventory = false;
                __state = true;
            }
        }

        private static void RestoreInventorySearch(ref bool ___checkInventory, bool __state)
        {
            if (__state) ___checkInventory = true;
        }

        private static Item PickupDesk(Character actor)
        {
            if (!enabled || GameMain.NetworkMember?.IsClient == true || !Level.IsLoadedOutpost ||
                actor?.AIController is not HumanAIController || actor.IsPlayer || actor.Info == null ||
                actor.IsIncapacitated || actor.IsFriendlyNPCTurnedHostile ||
                !actor.CanInteract || actor.Inventory == null || Entity.Spawner == null ||
                (actor.TeamID != CharacterTeamType.Team1 && actor.TeamID != CharacterTeamType.FriendlyNPC)) return null;
            var station = Level.Loaded.StartOutpost;
            if (!AtWarehouseDock(actor.CurrentHull?.Submarine, station)) return null;
            if (!(actor.TeamID == CharacterTeamType.Team1 && GameMain.GameSession?.CrewManager?.GetCharacterInfos().Contains(actor.Info) == true)
                && !StockkeeperStation.IsResident(station, actor)) return null;
            var desk = StockkeeperStation.FindStaffed(station);
            return desk is { Condition: > 0 } && desk.IsInteractable(actor) ? desk : null;
        }

        // A shared short-lived availability hint. Checkout validates the live ledger and the
        // stored instance again after the walk, so two requests can safely target the last unit.
        private static Dictionary<Identifier,int> PickupCounts()
        {
            var level = Level.Loaded;
            var view = pickupStocks.GetOrCreateValue(level);
            if (view.Counts == null || Timing.TotalTime >= view.RefreshAt)
            {
                view.Counts = FleetCrates.WarehouseStock(level.StartLocation);
                view.RefreshAt = Timing.TotalTime + 1;
            }
            return view.Counts;
        }

        private static bool SeekWarehouse(AIObjectiveGetItem __instance, List<(Item,float)> ___itemCandidates,
            ref Item ___targetItem, ref ISpatialEntity ___moveToTarget)
        {
            var request = __instance;
            if (___itemCandidates.Count > 0 || ___targetItem != null || request.MustBeSpecificItem ||
                request.IdentifiersOrTags == null || GameMain.NetworkMember?.IsClient == true || !Level.IsLoadedOutpost) return true;
            var attempt = attempts.GetOrCreateValue(request);
            if (Timing.TotalTime < attempt.RetryAt) return true;
            attempt.RetryAt = Timing.TotalTime + 5;
            var desk = PickupDesk(request.character);
            if (desk == null || request.ignoredItems.Contains(desk) ||
                request.ignoredContainerIdentifiers?.Any(desk.HasIdentifierOrTag) == true) return true;
            if (attempt.Desk != desk)
            {
                attempt.Candidates = null;
                attempt.Desk = desk;
            }

            var actor = request.character;
            if (!actor.CanInteractWith(desk, checkLinked: false))
            {
                if (!PickupChoices(request, PickupCounts()).Any()) return true;
                attempt.Candidates = null;
                var walk = new AIObjectiveGoTo(desk, actor, request.objectiveManager, getDivingGearIfNeeded: request.AllowToFindDivingGear)
                {
                    IsFindDivingGearSubObjective = request.IsFindDivingGearSubObjective,
                    SpeakIfFails = false,
                    endNodeFilter = AIObjectiveGetItem.CreateEndNodeFilter(desk),
                    AbortCondition = _ => desk.Removed || desk.Condition <= 0
                };
                walk.Completed += () => attempt.RetryAt = 0;
                walk.Abandoned += () => attempt.RetryAt = Timing.TotalTime + 6;
                request.AddSubObjective(walk);
                return false;
            }

            if (attempt.Candidates == null)
            {
                attempt.Candidates = PickupCandidates(request, attempt).GetEnumerator();
                attempt.NoRoomFor = null;
            }
            // Stateful mod items must pass the native instance predicate. Bound materialization
            // per update even if a large warehouse contains hundreds of unsuitable variants.
            for (int i = 0; i < 4; i++)
            {
                if (!attempt.Candidates.MoveNext())
                {
                    attempt.Candidates.Dispose();
                    attempt.Candidates = null;
                    return true;
                }
                var (goods, state) = attempt.Candidates.Current;
                var piece = IssueOne(request, desk, goods, state, out bool noRoom);
                if (noRoom && goods.GetMaxStackSize(actor.Inventory) == 1) attempt.NoRoomFor = goods;
                if (piece == null) continue;
                ___targetItem = piece;
                ___moveToTarget = actor;
                attempts.Remove(request);
                pickupStocks.Remove(Level.Loaded);
                return false;
            }
            attempt.RetryAt = 0;
            return false;
        }

        private static IEnumerable<(ItemPrefab, XElement)> PickupCandidates(AIObjectiveGetItem request, PickupAttempt attempt)
        {
            var stock = PickupCounts();
            var port = Level.Loaded.StartLocation;
            foreach (var goods in PickupChoices(request, stock))
            {
                var saved = FleetCrates.SavedPieces(port, goods.Identifier);
                if (stock[goods.Identifier] > saved.Count) yield return (goods, null);
                foreach (var state in saved.OrderByDescending(FleetCrates.SavedConditionPercentage))
                {
                    if (goods == attempt.NoRoomFor) break;
                    yield return (goods, state);
                }
            }
        }

        private static IEnumerable<ItemPrefab> PickupChoices(AIObjectiveGetItem request, IReadOnlyDictionary<Identifier,int> stock)
        {
            var treatment = rescueType.IsInstanceOfType(request.SourceObjective)
                ? (Dictionary<Identifier,float>)treatmentScores.GetValue(request.SourceObjective) : null;
            return stock.Where(p => p.Value > 0 && ItemPrefab.Prefabs.ContainsKey(p.Key)).Select(p => ItemPrefab.Prefabs[p.Key])
                .Where(p => p.BotPriority > 0 && (request.IdentifiersOrTags.Contains(p.Identifier) ||
                    request.IdentifiersOrTags.Overlaps(p.Tags) || request.AllowVariants && request.IdentifiersOrTags.Contains(p.VariantOf)) &&
                    (request.ignoredIdentifiersOrTags == null || (!request.ignoredIdentifiersOrTags.Contains(p.Identifier) &&
                     !request.ignoredIdentifiersOrTags.Overlaps(p.Tags))))
                .OrderByDescending(p => treatment?.GetValueOrDefault(p.Identifier) ?? p.BotPriority)
                .ThenBy(p => p.Identifier.Value, StringComparer.Ordinal);
        }

        private static Item IssueOne(AIObjectiveGetItem request, Item desk, ItemPrefab goods, XElement state, out bool noRoom)
        {
            var port = Level.Loaded.StartLocation;
            Item piece = null;
            bool committed = false;
            noRoom = false;
            try
            {
                piece = FleetCrates.RestorePiece(goods, state, desk.Position, desk.Submarine);
                if (piece == null || piece.GetComponent<Pickable>() == null) return null;
                FleetTradeDelivery.ClearOwnership(piece);
                FleetCrates.MarkWithdrawn(piece);
                if (!acceptsPickup(request, piece) || request.GetItemPriority?.Invoke(piece) <= 0) return null;
                if (request.EvaluateCombatPriority && (piece.GetComponent<MeleeWeapon>()?.CombatPriority ??
                    piece.GetComponent<RangedWeapon>()?.CombatPriority ?? piece.Components.Sum(AIObjectiveCombat.GetLethalDamage)) <= 0) return null;
                bool refused = false;
                committed = FleetCrates.TakeWarehousePieces(port, new Dictionary<Identifier,int> { [goods.Identifier] = 1 },
                    state == null ? Array.Empty<XElement>() : new[] { state },
                    () =>
                    {
                        refused = !request.character.Inventory.TryPutItem(piece, null, piece.AllowedSlots, createNetworkEvent: false);
                        return !refused;
                    });
                noRoom = refused;
                if (!committed) return null;
#if SERVER
                Entity.Spawner.CreateNetworkEvent(new EntitySpawner.SpawnEntity(piece));
                piece.FlushPendingLoadedPropertyEvents(createNetworkEvent: true);
#endif
                return piece;
            }
            finally
            {
                if (!committed && piece is { Removed: false }) piece.Remove();
            }
        }

        // Vanilla only creates a medicine-fetch objective if at least one candidate drug is
        // already a world entity. Extend that particular test using the prefab resolved just above it.
        private static IEnumerable<CodeInstruction> IncludeStockedTreatments(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            int matches = 0;
            for (int i = 0; i < code.Count; i++)
            {
                yield return code[i];
                if (i < 7 || code[i].operand is not MethodInfo { Name: "None" } method ||
                    !method.IsGenericMethod || method.GetGenericArguments()[0] != typeof(Item) ||
                    !code[i - 4].LoadsField(AccessTools.Field(typeof(Item), "ItemList")) ||
                    code[i - 6].operand is not MethodInfo { Name: "TryGet" } ||
                    code[i - 7].operand is not System.Reflection.Emit.LocalBuilder { LocalType: var type } local || type != typeof(ItemPrefab)) continue;
                matches++;
                yield return CodeInstruction.LoadArgument(0);
                yield return CodeInstruction.LoadLocal(local.LocalIndex);
                yield return CodeInstruction.Call(typeof(FleetWarehouse), nameof(MedicineUnavailable));
            }
            if (matches != 1) throw new InvalidOperationException("Could not locate the native treatment stock check.");
        }

        private static bool MedicineUnavailable(bool missing, AIObjective rescue, ItemPrefab goods) =>
            missing && (PickupDesk(rescue.character) == null || PickupCounts().GetValueOrDefault(goods.Identifier) <= 0);
    }
}
