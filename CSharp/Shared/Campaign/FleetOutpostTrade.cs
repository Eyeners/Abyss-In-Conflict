using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Barotrauma;
using HarmonyLib;

namespace AIC.Components
{
    internal static partial class FleetOutpostTrade
    {
        private static readonly Type Resource = AccessTools.TypeByName("HomeAndHarbor.Resource");
        private static readonly Type Items = AccessTools.TypeByName("HomeAndHarbor.Resources.ItemResource");
        private static readonly Type Combined = AccessTools.TypeByName("HomeAndHarbor.Resources.CombinedResource");
        private static readonly Type Manager = AccessTools.TypeByName("HomeAndHarbor.ResourceManager");
        private static readonly FieldInfo TriggerTag = AccessTools.Field(AccessTools.TypeByName("HomeAndHarbor.MissionTrigger"), "MissionTag");
        private static readonly MethodInfo GetResource = AccessTools.Method(Manager, "GetResource", new[] { typeof(Identifier) });
        private static readonly FieldInfo Stock = AccessTools.Field(Items, "itemAmountsByIdentifier");
        private static readonly PropertyInfo Children = AccessTools.Property(Combined, "UnderlyingResources");
        private static readonly PropertyInfo ResourceId = AccessTools.Property(Resource, "Identifier");
        private static readonly PropertyInfo Amount = AccessTools.Property(Resource, "Amount");
        private static readonly PropertyInfo Maximum = AccessTools.Property(Resource, "MaxAmount");
        private static readonly MethodInfo Add = AccessTools.Method(Items, "UpdateItemAmount", new[] { typeof(ItemPrefab), typeof(float) });
        private static readonly MethodInfo Belongs = AccessTools.Method(Items, "BelongsIn", new[] { typeof(ItemPrefab) });
        private static readonly ConditionalWeakTable<Mission, Shipment> cargo = new();
        [ThreadStatic] private static Shipment delivery;

        private sealed class Shipment
        {
            internal Identifier Category;
            // Quantities use physical item equivalents, including fractions carried by the DLC economy.
            internal Dictionary<Identifier, double> Goods = new();
            internal readonly List<(Item Entity, Identifier Goods, int Count)> OnBoard = new();
        }

        internal static void Install(Harmony harmony)
        {
            HarmonyMethod Hook(string name) => new HarmonyMethod(typeof(FleetOutpostTrade), name);
            harmony.Patch(AccessTools.Method(AccessTools.TypeByName("HomeAndHarbor.EconomyHooks"), "OnMoneySpentAtLocation"),
                transpiler: Hook(nameof(SpendingRatio)));
            harmony.Patch(AccessTools.Method(Resource, "TryTriggerMission"), prefix: Hook(nameof(BeforeDispatch)), postfix: Hook(nameof(AfterDispatch)));
            harmony.Patch(AccessTools.Method(AccessTools.TypeByName("HomeAndHarbor.ModifyResourceAction"), "Update"),
                prefix: Hook(nameof(BeforeAction)), finalizer: Hook(nameof(AfterAction)));
            harmony.Patch(AccessTools.Method(Manager, "SetResource"), prefix: Hook(nameof(Receive)));
            InstallVoyages(harmony);
        }

        private static IEnumerable<CodeInstruction> SpendingRatio(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var op in instructions)
            {
                if (op.opcode == OpCodes.Ldc_R4 && Equals(op.operand, 100f)) op.operand = (float)FleetMarkets.MarksPerWealth;
                yield return op;
            }
        }

        private static Identifier TradeCategory(Identifier tag)
        {
            string name = tag.Value;
            const string import = "[faction]playerimport", export = "freelancetransport";
            if (name.StartsWith(import, StringComparison.Ordinal)) name = name.Substring(import.Length);
            else if (name.StartsWith(export, StringComparison.Ordinal)) name = name.Substring(export.Length);
            else return Identifier.Empty;
            return name switch
            {
                "food" => "food".ToIdentifier(),
                "ore" => "goods_mining".ToIdentifier(),
                "essentials" => "goods_essentials".ToIdentifier(),
                "weapons" => "goods_military".ToIdentifier(),
                _ => Identifier.Empty
            };
        }

        private static IEnumerable<object> Leaves(object resource)
        {
            if (Items.IsInstanceOfType(resource)) yield return resource;
            else if (Combined.IsInstanceOfType(resource))
                foreach (var child in (IEnumerable)Children.GetValue(resource))
                    foreach (var leaf in Leaves(child)) yield return leaf;
        }

        private static Dictionary<Identifier, double> Stocks(object manager, Identifier category)
        {
            var result = new Dictionary<Identifier, double>();
            foreach (var resource in Leaves(GetResource.Invoke(manager, new object[] { category })))
            {
                foreach (var (id, units) in (Dictionary<Identifier,float>)Stock.GetValue(resource))
                    if (units > 0 && ItemPrefab.Prefabs.TryGet(id, out var item))
                        // DLC mirrors one SKU into every matching resource. Count it once.
                        result.TryAdd(id, units * (double)FleetCrates.PhysicalRatio(resource, item));
            }
            return result;
        }

        private static void BeforeDispatch(object __0, object __1, out Shipment __state)
        {
            __state = null;
            if (GameMain.NetworkMember?.IsClient == true || FleetCrates.Prefab == null) return;
            Identifier category = TradeCategory((Identifier)TriggerTag.GetValue(__0));
            if (!category.IsEmpty) __state = new Shipment { Category = category, Goods = Stocks(__1, category) };
        }

        private static void AfterDispatch(object __1, Mission __result, Shipment __state)
        {
            if (__result == null || __state == null) return;
            var remaining = Stocks(__1, __state.Category);
            __state.Goods = __state.Goods.ToDictionary(p => p.Key, p => p.Value - remaining.GetValueOrDefault(p.Key))
                .Where(p => p.Value > .0001).ToDictionary(p => p.Key, p => p.Value);
            cargo.Add(__result, __state);
        }

        private static void BeforeAction(EventAction __instance, out Shipment __state)
        {
            __state = delivery;
            delivery = __instance.ParentMission is Mission mission && cargo.TryGetValue(mission, out var manifest) ? manifest : null;
        }

        private static void AfterAction(Shipment __state) => delivery = __state;

        private static void Receive(object __instance, Identifier __0, ref float __1)
        {
            if (delivery == null || delivery.Category != __0) return;
            var root = GetResource.Invoke(__instance, new object[] { __0 });
            var leaves = Leaves(root).ToArray();
            foreach (var (id, count) in delivery.Goods)
            {
                if (!ItemPrefab.Prefabs.TryGet(id, out var item)) continue;
                var leaf = leaves.FirstOrDefault(r => ((Dictionary<Identifier,float>)Stock.GetValue(r)).ContainsKey(id))
                        ?? leaves.FirstOrDefault(r => (bool)Belongs.Invoke(r, new object[] { item }));
                if (leaf == null) continue;
                float room = Math.Min((float)Maximum.GetValue(leaf) - (float)Amount.GetValue(leaf),
                    (float)Maximum.GetValue(root) - (float)Amount.GetValue(root));
                float units = Math.Min((float)(count / FleetCrates.PhysicalRatio(leaf, item)), room);
                if (units > 0) Add.Invoke(leaf, new object[] { item, units });
            }
            // Let the original action log, refresh status indicators and send its normal network state.
            __1 = (float)Amount.GetValue(root);
        }
    }
}
