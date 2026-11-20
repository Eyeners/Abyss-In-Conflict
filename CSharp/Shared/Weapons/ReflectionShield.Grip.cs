using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics.Dynamics;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    internal sealed partial class ReflectionShield
    {
        private static bool changingGrip;
        private static readonly InvSlotType BothHands = InvSlotType.LeftHand | InvSlotType.RightHand;
        internal bool SingleHand => Holder is Character c
            && (c.Inventory.IsInLimbSlot(Item, InvSlotType.LeftHand) != c.Inventory.IsInLimbSlot(Item, InvSlotType.RightHand));
        internal static ReflectionShield Equipped(Character c) => c?.HeldItems
            .Select(i => i.GetComponent<ReflectionShield>()).FirstOrDefault(s => s != null && s.Item.Condition > 0);
        internal static bool GripAuthority => GameMain.NetworkMember?.IsClient != true;
        private static bool CanChange(Character c) => GripAuthority
#if CLIENT
            || c == Character.Controlled
#endif
            ;

        internal bool SetGrip(Character c, InvSlotType slots)
        {
            if (!CanChange(c) || changingGrip || c?.Inventory == null || Item.ParentInventory != c.Inventory) return false;
            var inv = c.Inventory;
            bool left = inv.IsInLimbSlot(Item, InvSlotType.LeftHand), right = inv.IsInLimbSlot(Item, InvSlotType.RightHand);
            if (left == slots.HasFlag(InvSlotType.LeftHand) && right == slots.HasFlag(InvSlotType.RightHand)) return true;
            foreach (var hand in new[] { InvSlotType.LeftHand, InvSlotType.RightHand })
                if (slots.HasFlag(hand))
                {
                    if (inv.GetItemInLimbSlot(hand) is Item other && other != Item) return false;
                    var limb = c.AnimController.GetLimb(hand == InvSlotType.LeftHand ? LimbType.LeftHand : LimbType.RightHand);
                    if (limb == null || limb.IsSevered) return false;
                }
            changingGrip = true;
            try
            {
                inv.RemoveItem(Item);
                if (inv.TryPutItem(Item, c, new[] { slots })) return true;
                inv.TryPutItem(Item, c, new[] { left && right ? BothHands : left ? InvSlotType.LeftHand : InvSlotType.RightHand, InvSlotType.Any });
                return false;
            }
            finally { changingGrip = false; }
        }

        // Native inventory insertion can now use the freed hand without stowing the shield.
        private static void BeforeInsert(CharacterInventory __instance, Item item, IEnumerable<InvSlotType> allowedSlots)
        {
            if (changingGrip || item == null || allowedSlots == null
                || __instance.Owner is not Character c || !CanChange(c)) return;
            var shield = Equipped(c);
            if (shield == null || shield.Item == item) return;
            var options = allowedSlots.ToArray();
            bool left = options.Contains(InvSlotType.LeftHand), right = options.Contains(InvSlotType.RightHand);
            if (!left && !right) return;
            // Keep the shield in its current hand when possible; otherwise free the requested hand.
            var keep = right ? InvSlotType.LeftHand : InvSlotType.RightHand;
            shield.SetGrip(c, keep);
        }
        private static bool BeforeFreeHands(CharacterInventory __instance, Item itemToEquip)
        {
            if (__instance.Owner is not Character c || !CanChange(c) || itemToEquip == null
                || itemToEquip == Equipped(c)?.Item) return true;
            BeforeInsert(__instance, itemToEquip, itemToEquip.AllowedSlots);
            // Once there is an appropriate free hand, native clearing must not stow the remaining shield.
            if (Equipped(c) == null) return true;
            return !new[] { InvSlotType.LeftHand, InvSlotType.RightHand }.Any(hand =>
                itemToEquip.AllowedSlots.Contains(hand) && __instance.GetItemInLimbSlot(hand) == null);
        }
#if CLIENT
        private double lastQuickUse = double.NegativeInfinity;
        private static readonly System.Reflection.MethodInfo QuickAction = AccessTools.Method(typeof(CharacterInventory), "GetQuickUseAction");
        private static bool BeforeQuickUse(CharacterInventory __instance, Item item, bool allowEquip,
            bool allowInventorySwap, bool allowApplyTreatment, object[] __args)
        {
            if (!allowEquip || changingGrip || __instance.Owner is not Character c || c != Character.Controlled
                || item == null) return true;
            if (item.GetComponent<ReflectionShield>() is ReflectionShield selected && item.ParentInventory == __instance)
            {
                // Double-click processing can revisit an item after its slot changed in this update.
                Inventory.DraggingItems.Clear();
                if (Timing.TotalTime - selected.lastQuickUse < 0.2) return false;
                selected.lastQuickUse = Timing.TotalTime;
                if (selected.Holder == c)
                {
                    if (__instance.GetItemInLimbSlot(InvSlotType.Bag) == null)
                        __instance.TryPutItem(item, c, new[] { InvSlotType.Bag });
                    else __instance.TryPutItem(item, c, new[] { InvSlotType.Any });
                }
                else
                {
                    bool leftFree = __instance.GetItemInLimbSlot(InvSlotType.LeftHand) == null;
                    bool rightFree = __instance.GetItemInLimbSlot(InvSlotType.RightHand) == null;
                    if (!leftFree && !rightFree)
                    {
                        foreach (var held in c.HeldItems.ToArray())
                            if (held != item && __instance.TryPutItem(held, c, new[] { InvSlotType.Any })) break;
                        leftFree = __instance.GetItemInLimbSlot(InvSlotType.LeftHand) == null;
                        rightFree = __instance.GetItemInLimbSlot(InvSlotType.RightHand) == null;
                    }
                    if (leftFree || rightFree)
                        selected.SetGrip(c, leftFree && rightFree ? BothHands : leftFree ? InvSlotType.LeftHand : InvSlotType.RightHand);
                }
                return false;
            }
            if (c.HasEquippedItem(item)) return true;
            var action = __args[4] ?? QuickAction.Invoke(__instance, new object[] { item, allowEquip, allowInventorySwap, allowApplyTreatment });
            if (action?.ToString() == "Equip") BeforeInsert(__instance, item, item.AllowedSlots);
            return true;
        }
#endif
        private static void BeforeInsertAt(CharacterInventory __instance, Item item, int index)
        {
            if (index < 0 || index >= __instance.SlotTypes.Length || item == null) return;
            var slot = __instance.SlotTypes[index];
            if ((slot == InvSlotType.LeftHand || slot == InvSlotType.RightHand) && item.AllowedSlots.Contains(slot))
                BeforeInsert(__instance, item, new[] { slot });
        }

        private static double nextShieldLog;

        private static void LogShield(string message)
        {
            try
            {
                System.IO.File.AppendAllText(
                    System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "aic_shield_dbg.log"),
                    DateTime.Now.ToString("HH:mm:ss") + "  " + message + Environment.NewLine);
            }
            catch { }
        }

        public override void Update(float deltaTime, Camera cam)
        {
            var c = Holder;
            if (Timing.TotalTime >= nextShieldLog)
            {
                nextShieldLog = Timing.TotalTime + 2.0;
                var inv = Item?.ParentInventory as CharacterInventory;
                LogShield("item=" + (Item?.Prefab != null ? Item.Prefab.Identifier.Value : "?") + " id=" + (Item?.ID ?? -1)
                    + " holder=" + (c?.Name ?? "null")
                    + " owner=" + (inv?.Owner?.GetType().Name ?? "null")
                    + " pusher=" + (Holdable?.Pusher != null)
                    + " body=" + (Item?.body != null) + "/" + (Item?.body?.Enabled.ToString() ?? "-")
                    + " L=" + (inv?.IsInLimbSlot(Item, InvSlotType.LeftHand).ToString() ?? "-")
                    + " R=" + (inv?.IsInLimbSlot(Item, InvSlotType.RightHand).ToString() ?? "-")
                    + " Any=" + (inv?.IsInLimbSlot(Item, InvSlotType.Any).ToString() ?? "-"));
            }
            if (Item.body != null)
            {
                // 不依赖 Holder：NPC 持盾时 Holder 可能为空；把所有角色的碰撞类别都从盾体排除，
                // 只让 Holdable.Pusher 负责阻挡（好友穿透交给 Pusher 的碰撞处理）。
                foreach (Character other in Character.CharacterList)
                {
                    var collider = other?.AnimController?.Collider;
                    if (collider == null) continue;
                    Item.body.FarseerBody.CollidesWith &= ~collider.FarseerBody.CollisionCategories;
                }
            }
            if (c != null && PushEnemyLimbs)
            {
                PhysicsBody pushBody = Holdable?.Pusher ?? ShieldBody;
                if (pushBody != null) PushLimbsSafe(pushBody, this, c);
            }
            if (c == null || !GripAuthority || c.IsIncapacitated || c.Stun > 0 || c.IsRagdolled) return;
            if (AllowTwoHandGrip && !c.HeldItems.Any(i => i != Item)) SetGrip(c, BothHands);
        }
        private static void LockSingleHand(HumanoidAnimController __instance)
        {
            var c = __instance.Character;
            if (Equipped(c)?.AllowTwoHandGrip != true) return;
            if (Equipped(c)?.SingleHand != true || c.IsIncapacitated || c.Stun > 0
                || c.IsRagdolled || c.IsForceRagdolled) return;
            // Up is the land jump input; retain horizontal movement and physical impulses.
            if (!c.InWater && !c.IsClimbing) c.ClearInput(InputType.Up);
        }
        private static void GripSpeed(AnimController __instance, ref float __result)
        {
            // XML applies .8 shield speed; halving it makes single-hand speed .4.
            if (Equipped(__instance.Character)?.SingleHand == true) __result *= 0.5f;
            ShieldFormation.PatrolSpeed(__instance.Character, ref __result);
        }
        internal static void PatchGrip(Harmony harmony)
        {
            harmony.Patch(AccessTools.Method(typeof(AnimController), "GetCurrentSpeed"),
                postfix: new HarmonyMethod(typeof(ReflectionShield), nameof(GripSpeed)) { priority = Priority.Last });
            harmony.Patch(AccessTools.Method(typeof(CharacterInventory), "AttemptToFreeHandsFor"),
                prefix: new HarmonyMethod(typeof(ReflectionShield), nameof(BeforeFreeHands)));
#if CLIENT
            harmony.Patch(AccessTools.Method(typeof(CharacterInventory), "QuickUseItem"),
                prefix: new HarmonyMethod(typeof(ReflectionShield), nameof(BeforeQuickUse)));
#endif
            harmony.Patch(AccessTools.Method(typeof(CharacterInventory), "TryPutItem", new[] {
                typeof(Item), typeof(Character), typeof(IEnumerable<InvSlotType>), typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(bool) }),
                prefix: new HarmonyMethod(typeof(ReflectionShield), nameof(BeforeInsert)));
            harmony.Patch(AccessTools.GetDeclaredMethods(typeof(CharacterInventory)).Single(m => m.Name == "TryPutItem"
                && m.GetParameters().Length > 1 && m.GetParameters()[1].ParameterType == typeof(int)),
                prefix: new HarmonyMethod(typeof(ReflectionShield), nameof(BeforeInsertAt)));
            harmony.Patch(AccessTools.Method(typeof(HumanoidAnimController), "UpdateAnim", new[] { typeof(float) }),
                prefix: new HarmonyMethod(typeof(ReflectionShield), nameof(LockSingleHand)) { priority = Priority.Last });
        }
    }
}
