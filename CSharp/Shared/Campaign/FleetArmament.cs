using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Networking;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    internal static class FleetArmament
    {
        internal sealed record Slot(int Id, string Weapon, string Group, bool Swappable, bool Armed, float X, float Y);
        internal sealed record Option(string Weapon, int Price);
        private sealed record Mount(int Id, ItemPrefab Original, Identifier Group, bool Swappable, ushort[] Links, float X, float Y);
        private static readonly ConditionalWeakTable<SubmarineInfo, List<Mount>> mounts = new();

        private static bool IsWeapon(ItemPrefab item) => item?.ConfigElement.GetChildElement("Turret") != null;
        private static bool Armed(ItemPrefab item) => !item.Tags.Contains("hardpoint".ToIdentifier()) &&
            item.ConfigElement.GetChildElement("Turret").GetAttributeInt("projectilecount", 1) > 0;

        private static List<Mount> ReadMounts(SubmarineInfo hull)
        {
            var result = new List<Mount>();
            var items = hull.SubmarineElement?.Elements().Where(e => e.NameAsIdentifier() == "item").ToArray() ?? Array.Empty<XElement>();
            var rectangles = items.Select(e => e.GetAttributeRect("rect", Rectangle.Empty)).Where(rect => rect.Width > 0 && rect.Height > 0).ToArray();
            int left = rectangles.Length == 0 ? 0 : rectangles.Min(rect => rect.Left);
            int right = rectangles.Length == 0 ? 1 : rectangles.Max(rect => rect.Right);
            int top = rectangles.Length == 0 ? 0 : rectangles.Min(rect => rect.Top);
            int bottom = rectangles.Length == 0 ? 1 : rectangles.Max(rect => rect.Bottom);
            float width = Math.Max(1, right - left);
            float height = Math.Max(1, bottom - top);
            var loaders = items.Where(e => ItemPrefab.Prefabs.TryGet(e.GetAttributeIdentifier("identifier", Identifier.Empty), out var p) &&
                p.Tags.Contains(Tags.TurretAmmoSource)).Select(e => e.GetAttributeUInt16("ID", 0)).ToHashSet();
            foreach (var element in items)
            {
                int id = element.GetAttributeInt("ID", 0);
                if (id is <= 0 or > ushort.MaxValue || element.GetAttributeBool("isdisabled", false) ||
                    !ItemPrefab.Prefabs.TryGet(element.GetAttributeIdentifier("identifier", Identifier.Empty), out var item) || !IsWeapon(item)) continue;
                var group = item.SwappableItem?.SwapIdentifier ?? Identifier.Empty;
                bool enabled = !group.IsEmpty && !element.GetAttributeBool("hiddeningame", false) &&
                    element.GetAttributeBool("allowswapping", item.ConfigElement.GetAttributeBool("allowswapping", hull.IsAIControlled || item.Tags.Contains(Tags.Turret)));
                var rect = element.GetAttributeRect("rect", Rectangle.Empty);
                result.Add(new Mount(id, item, group, enabled,
                    element.GetAttributeUshortArray("linked", Array.Empty<ushort>()).Where(loaders.Contains).ToArray(),
                    Math.Clamp((rect.Center.X - left) / width, .03f, .97f),
                    Math.Clamp((rect.Center.Y - top) / height, .08f, .92f)));
            }
            return result.OrderBy(m => m.Id).ToList();
        }

        private static bool Fits(Mount mount, ItemPrefab item, SubmarineInfo hull) => mount.Swappable && IsWeapon(item) &&
            item.SwappableItem is { CanBeBought: true } swap && swap.SwapIdentifier == mount.Group &&
            !swap.BlockedSubmarineTypes.Contains(hull.Type);

        private static ItemPrefab Current(FleetRecord ship, Mount mount, SubmarineInfo hull) =>
            ship != null && ship.Armament.TryGetValue(mount.Id, out var saved) && ItemPrefab.Prefabs.TryGet(saved.ToIdentifier(), out var item) &&
            Fits(mount, item, hull) ? item : mount.Original;

        internal static IReadOnlyList<Slot> Slots(FleetRecord ship, int previewSlot = -1, string previewWeapon = null)
            => Describe(ship == null ? null : FleetModels.Resolve(ship), ship, previewSlot, previewWeapon);

        internal static IReadOnlyList<Slot> Slots(SubmarineInfo hull) => Describe(hull, null, -1, null);

        private static IReadOnlyList<Slot> Describe(SubmarineInfo hull, FleetRecord ship, int previewSlot, string previewWeapon)
        {
            if (hull == null) return Array.Empty<Slot>();
            return mounts.GetValue(hull, ReadMounts).Select(m =>
            {
                var item = Current(ship, m, hull);
                if (m.Id == previewSlot && !string.IsNullOrEmpty(previewWeapon) &&
                    ItemPrefab.Prefabs.TryGet(previewWeapon.ToIdentifier(), out var candidate) && Fits(m, candidate, hull)) item = candidate;
                return new Slot(m.Id, item.Identifier.Value, m.Swappable ? m.Group.Value : "", m.Swappable, Armed(item), m.X, m.Y);
            }).ToArray();
        }

        internal static IReadOnlyList<Option> Options(FleetRecord ship, int slotId, Location port)
        {
            var hull = ship == null ? null : FleetModels.Resolve(ship);
            if (hull == null || port == null) return Array.Empty<Option>();
            var layout = mounts.GetValue(hull, ReadMounts);
            var mount = layout.FirstOrDefault(m => m.Id == slotId);
            if (mount?.Swappable != true) return Array.Empty<Option>();
            var current = Current(ship, mount, hull);
            return ItemPrefab.Prefabs.Where(p => p != current && Fits(mount, p, hull) && Armed(p) &&
                p.SwappableItem.IsAvailableForSwapping(mount.Group, location: port) && CanShareLoaders(ship, hull, layout, mount, p))
                .Select(p => new Option(p.Identifier.Value, p.SwappableItem.GetPrice(port))).Where(o => o.Price > 0)
                .OrderBy(o => o.Price).ThenBy(o => o.Weapon, StringComparer.Ordinal).ToArray();
        }

        private static bool CanShareLoaders(FleetRecord ship, SubmarineInfo hull, List<Mount> layout, Mount mount, ItemPrefab weapon)
        {
            var loaders = weapon.SwappableItem.ConnectedItemsToSwap.Where(pair => pair.requiredTag == Tags.TurretAmmoSource).ToArray();
            if (loaders.Length == 0) return true;
            foreach (var other in layout.Where(m => m != mount && m.Links.Intersect(mount.Links).Any()))
            {
                var existing = Current(ship, other, hull).SwappableItem;
                if (existing != null && existing.ConnectedItemsToSwap.Any(p => p.requiredTag == Tags.TurretAmmoSource &&
                    loaders.All(l => l.swapTo != p.swapTo))) return false;
            }
            return true;
        }

        internal static string Refit(Location port, FleetRecord ship, int slotId, string weapon, string expected, int quotedPrice, Client payer)
        {
            if (GameMain.NetworkMember?.IsClient == true || !ship.PlayerOwned || !FleetHeadquarters.Accessible(port)) return "denied";
            if (ship.Port != port.LocationIndex) return "dock";
            var slot = Slots(ship).FirstOrDefault(s => s.Id == slotId);
            if (slot == null || slot.Weapon != expected) return "refused";
            var option = Options(ship, slotId, port).FirstOrDefault(o => o.Weapon == weapon);
            if (option == null) return "refused";
            if (option.Price != quotedPrice) return "refitpricechanged";
            if (!FleetHeadquarters.Pay(port, option.Price, payer)) return "funds";
            ship.Armament[slotId] = option.Weapon;
            FleetCampaign.Changed();
            return "refitted";
        }

        // All peers initially load the same design and original entity IDs. Vanilla then publishes
        // the authority's replacements, including connected loaders, periscopes and rewired panels.
        internal static void EquipEncounter(FleetRecord ship, Submarine sub)
        {
            if (GameMain.NetworkMember?.IsClient == true || ship.Armament.Count == 0 || sub?.Info?.SubmarineElement == null) return;
            var remap = new IdRemap(sub.Info.SubmarineElement, sub.IdOffset);
            foreach (var mount in mounts.GetValue(sub.Info, ReadMounts))
            {
                var replacement = Current(ship, mount, sub.Info);
                if (replacement == mount.Original || Entity.FindEntityByID(remap.GetOffsetId(mount.Id)) is not Item old ||
                    old.Submarine != sub || old.Prefab != mount.Original) continue;
                old.ReplaceWithLinkedItems(replacement, spawnContainedItems: true);
            }
        }
    }
}
