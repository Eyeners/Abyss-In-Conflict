using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Items.Components;

namespace AIC.Components
{
    partial class AICCloneChamber
    {
        private bool recycling;
        private sealed class FrameRecord { internal string Substrate, Pollution; }
        private static readonly ConditionalWeakTable<Character, FrameRecord> RecoveredFrames = new();
        private void RememberFrame(Character character)
        {
            if (character == null) return;
            RecoveredFrames.Remove(character);
            RecoveredFrames.Add(character, new FrameRecord { Substrate = CloneSubstrateId, Pollution = ClonePollution });
        }
        private ushort recycleOccupantId;
        private Character RecycleTarget => Seat?.User is Character occupant
            && (IsRecoverable(occupant) || (!Authority && occupant.ID == recycleOccupantId)) ? occupant : null;

        private static bool IsRecoverable(Character target)
        {
            if (target == null || target.Removed || target.IsPlayer || Bodies.ContainsKey(target)) return false;
            if (Clones.TryGetValue(target, out var chamber)) return !chamber.Connected;
            if (RecoveredFrames.TryGetValue(target, out _)) return true;
            return target.SpeciesName == "aic_exsequent_frame_hlf01";
        }

        internal void TryInsertFrame(Character user)
        {
            if (!Authority || !IsDeployed || Item.Condition <= 0 || Connected || recycling
                || user == null || user.IsIncapacitated || !user.CanInteractWith(Item)
                || IsMaintenanceInteraction(user) || Seat == null || Seat.User != null) return;
            var target = user.SelectedCharacter;
            if (!IsRecoverable(target) || target.TeamID != user.TeamID) return;
            user.DeselectCharacter();
            Seat.User = target;
            Seat.IsActive = true;
            target.SelectedItem = Item;
            user.SelectedItem = Item;
            Sync();
#if SERVER
            Item.CreateServerEvent(Seat);
#endif
        }

        private bool CanRecycle(Character user) => !recycling && IsDeployed && Item.Condition > 0
            && !Connected && RecycleTarget != null && user != null && !user.Removed && !user.IsDead
            && !user.IsIncapacitated && user.TeamID == RecycleTarget.TeamID
            && user.IsAnySelectedItem(Item) && user.CanInteractWith(Item)
            && Item.GetComponent<ItemContainer>()?.Inventory.GetItemAt(0) == null;

        private void Recycle(Character user)
        {
            if (!Authority || !CanRecycle(user) || Entity.Spawner == null) return;
            var target = RecycleTarget;
            Clones.TryGetValue(target, out var source);
            RecoveredFrames.TryGetValue(target, out var record);
            string id = source?.CloneSubstrateId ?? record?.Substrate;
            string pollution = source?.ClonePollution ?? record?.Pollution;
            if (string.IsNullOrEmpty(id))
                id = target.SpeciesName == "aic_exsequent_frame_hlf01" ? "aic_exsequent_frame_hlf01_substrate"
                    : source?.baseVitality > 100 ? "aic_clone_substrate_enhanced" : "aic_clone_substrate_standard";
            var prefab = ItemPrefab.Find(null, id.ToIdentifier());
            if (prefab == null) return;
            recycling = true;
            Entity.Spawner.AddItemToSpawnQueue(prefab, Item.WorldPosition, onSpawned: material =>
            {
                recycling = false;
                if (material == null || material.Removed) return;
                var inventory = Item.GetComponent<ItemContainer>()?.Inventory;
                if (Item.Removed || !CanRecycle(user) || RecycleTarget != target || inventory == null
                    || !inventory.TryPutItem(material, 0, allowSwapping: false, allowCombine: false, user: user))
                {
                    Entity.Spawner.AddItemToRemoveQueue(material);
                    return;
                }
                // Return equipment intact; removing the frame must not delete its inventory.
                material.GetComponent<AICCloneSubstrate>()?.Recover(pollution, target.IsDead);
                RecycleEquipment(target, user);
                Seat.Select(target);
                if (source != null)
                {
                    source.StoredClone = "";
                    source.CloneSubstrateId = "";
                    source.ClonePollution = "";
                    source.CloneOwnerKey = "";
                    Clones.Remove(target);
                    if (source.Original != null) Bodies.Remove(source.Original);
                    source.Clone = null;
                    source.Original = null;
                    source.Sync();
                }
                Entity.Spawner.AddEntityToRemoveQueue(target);
                RecoveredFrames.Remove(target);
            });
        }

        private void RecycleEquipment(Character target, Character user)
        {
            var inventory = target?.Inventory;
            if (inventory == null) return;
            var items = new List<Item>();
            for (int i = 0; i < inventory.Capacity; i++)
            {
                var item = inventory.GetItemAt(i);
                if (item != null && !items.Contains(item)) items.Add(item);
            }
            foreach (var equipment in items)
            {
                if (equipment == null || equipment.Removed) continue;
                // Only the identity card occupying the dedicated Card slot is destroyed.
                // ID cards in bags or on the ground may be keys for other mods/doors.
                bool cardSlot = inventory.IsInLimbSlot(equipment, InvSlotType.Card);
                inventory.RemoveItem(equipment);
                if (cardSlot && IsIdCard(equipment))
                {
                    Entity.Spawner?.AddItemToRemoveQueue(equipment);
                    continue;
                }
                if (!TryStoreInLinkedContainer(equipment, user))
                    equipment.Drop(target);
            }
        }

        private static bool IsIdCard(Item item)
            => item?.Prefab != null
               && (string.Equals(item.Prefab.Identifier.Value, "idcard", StringComparison.OrdinalIgnoreCase)
                   || item.HasTag("idcard".ToIdentifier()));

        private bool TryStoreInLinkedContainer(Item equipment, Character user)
        {
            foreach (var container in LinkedContainers())
            {
                var inventory = container?.Inventory;
                if (inventory == null) continue;
                if (inventory.TryPutItem(equipment, 0, allowSwapping: false, allowCombine: true, user: user))
                    return true;
            }
            return false;
        }

        // Cabinets are attached through the editor's item-link system, matching how
        // the vanilla deconstructor looks up its linked output containers.
        private IEnumerable<ItemContainer> LinkedContainers()
        {
            var seen = new HashSet<Item>();
            foreach (var entity in Item.linkedTo)
            {
                if (entity is not Item linked || linked == Item || !seen.Add(linked)) continue;
                var container = linked.GetComponent<ItemContainer>();
                if (container?.Inventory != null) yield return container;
            }
        }
    }
}
