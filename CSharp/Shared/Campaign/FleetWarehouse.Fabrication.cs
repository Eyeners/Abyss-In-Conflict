using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using HarmonyLib;

namespace AIC.Components
{
    internal static partial class FleetWarehouse
    {
        private sealed record IngredientLot(ItemPrefab Goods, float Condition, int Count, XElement State, Item Box = null);
        private static Dictionary<Identifier,List<IngredientLot>> craftingStock = new();
        private static Level craftingLevel;
        private static double nextCraftingStock;
        private static Fabricator stockMachine;
        private static Character stockActor;
        private static Fabricator preparing;
        private static Fabricator physicalCheck;
        private static List<IngredientLot> prepared;
        private static readonly MethodInfo nativeCanFabricate = AccessTools.Method(typeof(Fabricator), "CanBeFabricated");
        private static readonly MethodInfo nativeRefresh = AccessTools.Method(typeof(Fabricator), "RefreshAvailableIngredients");
        private static readonly FieldInfo ingredientsField = AccessTools.Field(typeof(Fabricator), "availableIngredients");
        private static readonly Dictionary<FabricationRecipe,bool> craftingRecipes = new();
        private static Fabricator previewMachine;
        private static Character previewActor;
        private static double previewUntil;

        private static void InstallFabrication(Harmony harmony)
        {
            harmony.Patch(nativeCanFabricate,
                transpiler: new HarmonyMethod(typeof(FleetWarehouse), nameof(IncludeWarehouseIngredients)));
            harmony.Patch(AccessTools.Method(typeof(Fabricator), "StartFabricating"),
                prefix: new HarmonyMethod(typeof(FleetWarehouse), nameof(FetchIngredients)));
            harmony.Patch(AccessTools.Method(typeof(Fabricator), "MoveIngredientsToInputContainer"),
                prefix: new HarmonyMethod(typeof(FleetWarehouse), nameof(RefreshStationForPickup)));
            harmony.Patch(AccessTools.Method(typeof(Fabricator), "CancelFabricating"),
                prefix: new HarmonyMethod(typeof(FleetWarehouse), nameof(RememberBatchOperator)),
                postfix: new HarmonyMethod(typeof(FleetWarehouse), nameof(RefreshNextBatch)));
            harmony.Patch(nativeRefresh, postfix: new HarmonyMethod(typeof(FleetWarehouse), nameof(RefreshMaterials)));
#if CLIENT
            harmony.Patch(AccessTools.Method(typeof(Fabricator), "DrawInputOverLay"),
                transpiler: new HarmonyMethod(typeof(FleetWarehouse), nameof(IncludeLinkedMaterialHint)));
#endif
            InstallCraftingNetwork();
        }

        private static void ResetFabrication()
        {
            craftingStock.Clear();
            craftingLevel = null;
            stockMachine = null;
            stockActor = null;
            craftingRecipes.Clear();
            previewMachine = null;
            previewActor = null;
            nextCraftingStock = 0;
            ResetCraftingNetwork();
        }

        // Only extend vanilla's final ingredient predicate. Its blueprint, money,
        // traitor and campaign-limit checks all run before this call.
        private static IEnumerable<CodeInstruction> IncludeWarehouseIngredients(IEnumerable<CodeInstruction> instructions)
        {
            int matches = 0;
            foreach (var instruction in instructions)
            {
                yield return instruction;
                if (instruction.operand is not MethodInfo method || method.DeclaringType != typeof(Enumerable) ||
                    method.Name != nameof(Enumerable.All) || !method.IsGenericMethod ||
                    method.GetGenericArguments()[0] != typeof(FabricationRecipe.RequiredItem)) continue;
                matches++;
                for (int i = 0; i < 4; i++) yield return CodeInstruction.LoadArgument(i);
                yield return CodeInstruction.Call(typeof(FleetWarehouse), nameof(HasIngredients));
            }
            if (matches != 1) throw new InvalidOperationException("Missing unique fabricator ingredient predicate.");
        }

        private static bool MayUseMaterials(Fabricator fab, Character actor)
        {
            if (actor == null || actor.Removed || actor.IsIncapacitated || !actor.CanInteract || actor.TeamID != CharacterTeamType.Team1 ||
                !Level.IsLoadedOutpost || Level.Loaded?.StartOutpost is not { } station ||
                !AtWarehouseDock(fab.Item.CurrentHull?.Submarine ?? fab.Item.Submarine, station) ||
                !AtWarehouseDock(actor.CurrentHull?.Submarine, station) ||
                !Operating(actor, fab.Item)) return false;
            var port = Level.Loaded.StartLocation;
            return port == GameMain.GameSession?.Campaign?.Map?.CurrentLocation && FleetMarkets.IsOwnedPort(port);
        }

        private static bool AtWarehouseDock(Submarine sub, Submarine station) => sub != null && station != null &&
            (sub == station || sub.Info is { IsPlayer: true } && sub.TeamID == CharacterTeamType.Team1 && sub.IsConnectedTo(station));

        private static bool Operating(Character actor, Item machine)
        {
            bool ShowsMachine(Item selected) => selected == machine || selected != null &&
                machine.DisplaySideBySideWhenLinked && selected.linkedTo.Contains(machine) && selected.Prefab.IsLinkAllowed(machine.Prefab);
            return (ShowsMachine(actor.SelectedItem) || ShowsMachine(actor.SelectedSecondaryItem)) && actor.CanInteractWith(machine);
        }

        // The native refresh already includes the input, linked cabinets and the operator.
        // Add other accessible station items to the very dictionary vanilla sorts and moves.
        private static void AddStationMaterials(Character actor, Dictionary<Identifier,List<Item>> nearby)
        {
            // Fabricate enqueues consumed entities, then checks the next unit in the same tick.
            foreach (var list in nearby.Values)
                list.RemoveAll(piece => piece.Removed || Entity.Spawner?.IsInRemoveQueue(piece) == true);
            var known = nearby.Values.SelectMany(items => items).ToHashSet();
            foreach (var piece in SourceItems(actor, Source.Outpost))
            {
                if (!known.Add(piece)) continue;
                if (!nearby.TryGetValue(piece.Prefab.Identifier, out var items)) nearby.Add(piece.Prefab.Identifier, items = new());
                items.Add(piece);
            }
        }

        private static void RefreshStationForPickup(Fabricator __instance, Character ___user, Dictionary<Identifier,List<Item>> ___availableIngredients)
        {
            if (MayUseMaterials(__instance, ___user)) AddStationMaterials(___user, ___availableIngredients);
        }

        private static void RememberBatchOperator(int ___amountRemaining, Character ___user, out Character __state) =>
            __state = ___amountRemaining > 1 ? ___user : null;

        private static void RefreshNextBatch(Fabricator __instance, Character __state, ref Character ___user)
        {
            if (__state == null || !MayUseMaterials(__instance, __state)) return;
            ___user = __state;
            try { nativeRefresh.Invoke(__instance, null); }
            finally { ___user = null; }
        }

        private static Dictionary<Identifier,List<IngredientLot>> ReadIngredientStock(Location port,
            Character actor, Dictionary<Identifier,List<Item>> nearby, bool includeStationBoxes = false)
        {
            var stock = new Dictionary<Identifier,List<IngredientLot>>();
            foreach (var (id, total) in FleetCrates.WarehouseStock(port))
            {
                if (!ItemPrefab.Prefabs.TryGet(id, out var prefab)) continue;
                var saved = FleetCrates.SavedPieces(port, id);
                var lots = new List<IngredientLot>();
                if (total > saved.Count) lots.Add(new IngredientLot(prefab, 100f, total - saved.Count, null));
                foreach (var state in saved)
                    lots.Add(new IngredientLot(prefab, FleetCrates.SavedConditionPercentage(state), 1, state));
                stock.Add(id, lots);
            }
            // Station cargo, carried boxes, and crates in the native input or linked cabinets
            // expose their manifest separately. WarehouseStock already excludes shelf cargo.
            var boxes = new HashSet<Item>();
            if (FleetCrates.Prefab is not { } crate) return stock;
            if (nearby?.TryGetValue(crate.Identifier, out var linked) == true) boxes.UnionWith(linked);
            if (includeStationBoxes) boxes.UnionWith(SourceItems(actor, Source.Outpost).Where(i => i.Prefab == crate));
            if (actor.Inventory != null) boxes.UnionWith(actor.Inventory.FindAllItems(i => i.Prefab == FleetCrates.Prefab, recursive:true));
            foreach (var box in boxes)
            {
                if (!UsableBox(box, actor) || !FleetCrates.TryRead(box, out var goods, out int count)) continue;
                if (!stock.TryGetValue(goods.Identifier, out var lots)) stock.Add(goods.Identifier, lots = new());
                var saved = box.GetComponent<AICFreightManifest>().StoredPieces;
                if (saved.Count > count) continue;
                if (count > saved.Count) lots.Add(new IngredientLot(goods, 100f, count - saved.Count, null, box));
                foreach (var state in saved)
                    lots.Add(new IngredientLot(goods, FleetCrates.SavedConditionPercentage(state), 1, state, box));
            }
            return stock;
        }

        private static bool UsableBox(Item box, Character actor)
        {
            if (box == null || box.Removed || box.Condition <= 0 || box.IsHidden || FleetCrates.HasProtectedFreightOrigin(box) ||
                Entity.Spawner?.IsInRemoveQueue(box) == true || !box.HasAccess(actor) ||
                box.GetRootInventoryOwner() is Character owner && owner != actor) return false;
            for (var child = box; child.Container != null; child = child.Container)
                if (child.ParentInventory.Locked || child.ParentInventory is ItemInventory inv &&
                    (!inv.Container.DrawInventory || !inv.Container.HasRequiredItems(actor, false))) return false;
            return true;
        }

        private static void RefreshMaterials(Fabricator __instance, Character ___user, Dictionary<Identifier,List<Item>> ___availableIngredients)
        {
#if CLIENT
            ___user ??= Character.Controlled;
#endif
            if (!__instance.IsActive && MayUseMaterials(__instance, ___user))
            {
                AddStationMaterials(___user, ___availableIngredients);
                if (preparing != __instance) UpdateMaterialStock(__instance, ___user, ___availableIngredients, false);
            }
        }

        private static void UpdateMaterialStock(Fabricator fab, Character actor, Dictionary<Identifier,List<Item>> nearby, bool force)
        {
            if (craftingLevel != Level.Loaded)
            {
                ResetFabrication();
                craftingLevel = Level.Loaded;
            }
            if (stockMachine == fab && stockActor == actor && !force && Timing.TotalTime < nextCraftingStock) return;
            if (stockMachine != fab || stockActor != actor) craftingStock = new();
            stockMachine = fab;
            stockActor = actor;
            nextCraftingStock = Timing.TotalTime + 1;
            craftingRecipes.Clear();
#if CLIENT
            if (GameMain.Client != null) { RequestCraftingStock(fab); return; }
#endif
            craftingStock = ReadIngredientStock(craftingLevel.StartLocation, actor, nearby);
        }

        private static bool HasIngredients(bool vanilla, Fabricator fab, FabricationRecipe recipe,
            IReadOnlyDictionary<Identifier,List<Item>> nearby, Character actor)
        {
            if (vanilla || physicalCheck == fab || (fab.IsActive && preparing != fab) || !MayUseMaterials(fab, actor)) return vanilla;
            UpdateMaterialStock(fab, actor, nearby as Dictionary<Identifier,List<Item>>, preparing == fab);
            if (craftingStock.Count == 0) return false;
            if (preparing != fab)
            {
                if (previewMachine != fab || previewActor != actor || Timing.TotalTime >= previewUntil)
                {
                    craftingRecipes.Clear();
                    previewMachine = fab;
                    previewActor = actor;
                    previewUntil = Timing.TotalTime + .25;
                }
                if (craftingRecipes.TryGetValue(recipe, out var known)) return known;
            }
            var plan = PlanIngredients(recipe, nearby, craftingStock);
            if (preparing == fab) prepared = plan;
            else craftingRecipes[recipe] = plan != null;
            return plan != null;
        }

        private static List<IngredientLot> PlanIngredients(FabricationRecipe recipe,
            IReadOnlyDictionary<Identifier,List<Item>> nearby, Dictionary<Identifier,List<IngredientLot>> stock)
        {
            var used = new HashSet<Item>();
            var taken = new Dictionary<IngredientLot,int>();
            var plan = new List<IngredientLot>();
            var requirements = recipe.RequiredItems.OrderBy(r => r.ItemPrefabs.Count())
                .ThenBy(r => r.MaxCondition - r.MinCondition).ThenByDescending(r => r.Amount).ToArray();
            var flexibility = requirements.SelectMany(r => r.ItemPrefabs).GroupBy(p => p).ToDictionary(g => g.Key, g => g.Count());
            foreach (var need in requirements)
            {
                int remaining = need.Amount;
                // Prefer a material that fewer recipe lines can use (e.g. two overlapping mod tags).
                var choices = need.ItemPrefabs.OrderBy(p => flexibility[p]).ToArray();
                foreach (var prefab in choices)
                {
                    if (!nearby.TryGetValue(prefab.Identifier, out var items)) continue;
                    foreach (var item in items)
                    {
                        if (remaining == 0) break;
                        if (!item.Removed && Entity.Spawner?.IsInRemoveQueue(item) != true &&
                            need.IsConditionSuitable(item.ConditionPercentage) && used.Add(item)) remaining--;
                    }
                }
                foreach (var prefab in choices)
                {
                    if (remaining == 0) break;
                    if (!stock.TryGetValue(prefab.Identifier, out var lots)) continue;
                    foreach (var lot in lots)
                    {
                        if (!need.IsConditionSuitable(lot.Condition)) continue;
                        int prior = taken.GetValueOrDefault(lot);
                        int quantity = Math.Min(remaining, lot.Count - prior);
                        taken[lot] = prior + quantity;
                        if (quantity > 0) plan.Add(lot with { Count = quantity });
                        remaining -= quantity;
                        if (remaining == 0) break;
                    }
                }
                if (remaining > 0) return null;
            }
            return plan;
        }

        private static bool FetchIngredients(Fabricator __instance, FabricationRecipe __0, Character __1,
            ref Character ___user, Dictionary<Identifier,List<Item>> ___availableIngredients)
        {
            if (GameMain.NetworkMember?.IsClient == true || !MayUseMaterials(__instance, __1)) return true;
            if (Entity.Spawner == null || __0 == null ||
                !__instance.OutputContainer.Inventory.CanProbablyBePut(__0.TargetItem, __0.OutCondition * __0.TargetItem.Health)) return false;
            // Finish stock and placement checks before vanilla changes IsActive, locks the
            // containers, or moves even one real ingredient. Its refresh uses its user field.
            var previousUser = ___user;
            ___user = __1;
            preparing = __instance;
            try
            {
                nativeRefresh.Invoke(__instance, null);
                if (__instance.IsActive) AddStationMaterials(__1, ___availableIngredients);
                object[] nativeArgs = { __0, ___availableIngredients, __1 };
                if (!(bool)nativeCanFabricate.Invoke(__instance, nativeArgs)) return false;
                if (prepared == null || prepared.Count == 0) return true;
                var plan = prepared;
                var virtualGoods = plan.Where(p => p.Box == null).ToArray();
                var requested = virtualGoods.GroupBy(p => p.Goods.Identifier).ToDictionary(g => g.Key, g => g.Sum(p => p.Count));
                var saved = virtualGoods.Where(p => p.State != null).Select(p => p.State).ToArray();
                var boxes = plan.Where(p => p.Box != null).GroupBy(p => p.Box).ToArray();
                var spawned = new List<Item>();
                var input = __instance.InputContainer.Inventory;
                bool Stage()
                {
                    foreach (var group in boxes)
                    {
                        if (!UsableBox(group.Key, __1) || !FleetCrates.TryRead(group.Key, out var goods, out int count) ||
                            goods != group.First().Goods || count < group.Sum(lot => lot.Count)) return false;
                        var states = group.Key.GetComponent<AICFreightManifest>().StoredPieces;
                        if (group.Any(lot => lot.State != null && !states.Contains(lot.State)) ||
                            count - states.Count < group.Where(lot => lot.State == null).Sum(lot => lot.Count)) return false;
                    }
                    bool placed = false;
                    try
                    {
                        foreach (var lot in plan)
                        {
                            for (int n = 0; n < lot.Count; n++)
                            {
                                var piece = FleetCrates.RestorePiece(lot.Goods, lot.State, __instance.Item.Position, __instance.Item.Submarine);
                                if (piece == null) return false;
                                spawned.Add(piece);
                                FleetCrates.MarkWithdrawn(piece);
                                FleetTradeDelivery.ClearOwnership(piece);
                                if (!input.TryPutItem(piece, null, createNetworkEvent: false)) return false;
                            }
                        }
                        nativeRefresh.Invoke(__instance, null);
                        if (__instance.IsActive) AddStationMaterials(__1, ___availableIngredients);
                        physicalCheck = __instance;
                        placed = (bool)nativeCanFabricate.Invoke(__instance, nativeArgs);
                        return placed;
                    }
                    finally
                    {
                        if (!placed)
                        {
                            foreach (var piece in spawned) piece.Remove();
                            nativeRefresh.Invoke(__instance, null);
                        }
                    }
                }
                if (requested.Count > 0 ? !FleetCrates.TakeWarehousePieces(Level.Loaded.StartLocation, requested, saved, Stage) : !Stage()) return false;
                foreach (var group in boxes)
                {
                    var manifest = group.Key.GetComponent<AICFreightManifest>();
                    foreach (var lot in group.Where(lot => lot.State != null)) manifest.StoredPieces.Remove(lot.State);
                    manifest.Set(group.First().Goods, manifest.Quantity - group.Sum(lot => lot.Count));
                    if (manifest.Quantity == 0) Entity.Spawner.AddEntityToRemoveQueue(group.Key);
                }
#if SERVER
                foreach (var piece in spawned)
                {
                    Entity.Spawner.CreateNetworkEvent(new EntitySpawner.SpawnEntity(piece));
                    piece.FlushPendingLoadedPropertyEvents(createNetworkEvent: true);
                }
#endif
                nextCraftingStock = 0;
                return true;
            }
            finally { ___user = previousUser; physicalCheck = null; preparing = null; prepared = null; }
        }
    }
}

