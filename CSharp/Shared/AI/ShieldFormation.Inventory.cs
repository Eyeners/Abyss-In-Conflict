using System;
using Barotrauma;
using HarmonyLib;

namespace AIC.Components
{
    internal static partial class ShieldFormation
    {
        [ThreadStatic] private static Character equipmentActor;
        [ThreadStatic] private static bool storingShield;
        private static void BeginEquipmentCleanup(HumanAIController __instance, out Character __state)
        { __state = equipmentActor; equipmentActor = __instance.Character; }
        private static void BeginCombatEquipment(AIObjectiveCombat __instance, out Character __state)
        { __state = equipmentActor; equipmentActor = CombatActor(__instance); }
        private static void EndEquipmentCleanup(Character __state) => equipmentActor = __state;
        private static bool PreserveAutomaticShieldDrop(Item __instance, Character dropper)
        {
            var c = equipmentActor;
            if (storingShield || c == null || dropper != c || !ReflectionShield.GripAuthority
                || !c.IsAIControlled || c.IsDead || c.IsIncapacitated || c.Stun > 0 || c.IsRagdolled
                || __instance.Condition <= 0 || __instance.GetComponent<ReflectionShield>() == null
                || (__instance.ParentInventory != c.Inventory && __instance.GetComponent<ReflectionShield>().Holder != c)) return true;
            if (KeepsShield(c, __instance)) return false;
            storingShield = true;
            try
            {
                // Try storage without displacing another item. Failure keeps ownership
                // and leaves the shield held; never discard it to finish automatic cleanup.
                c.Inventory.TryPutItem(__instance, c, new[] { InvSlotType.Bag, InvSlotType.Any });
            }
            finally { storingShield = false; }
            return false;
        }
        private static void PatchEquipmentRetention(Harmony h)
        {
            h.Patch(AccessTools.Method(typeof(HumanAIController), "UnequipUnnecessaryItems"),
                prefix: new HarmonyMethod(typeof(ShieldFormation), nameof(BeginEquipmentCleanup)),
                finalizer: new HarmonyMethod(typeof(ShieldFormation), nameof(EndEquipmentCleanup)));
            h.Patch(AccessTools.Method(typeof(AIObjectiveCombat), "Equip"),
                prefix: new HarmonyMethod(typeof(ShieldFormation), nameof(BeginCombatEquipment)) { priority = Priority.First },
                finalizer: new HarmonyMethod(typeof(ShieldFormation), nameof(EndEquipmentCleanup)));
            h.Patch(AccessTools.Method(typeof(Item), "Drop", new[] { typeof(Character), typeof(bool), typeof(bool), typeof(bool) }),
                prefix: new HarmonyMethod(typeof(ShieldFormation), nameof(PreserveAutomaticShieldDrop)));
        }
    }
}
