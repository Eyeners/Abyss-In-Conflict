using System;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.LuaCs;
using HarmonyLib;

namespace AIC.Components
{
    // Real teams, item ownership and stolen-item flags are deliberately unchanged.
    public sealed class AnonymousIdentity : IAssemblyPlugin
    {
        internal const string Anonymous = "aic_anonymous_id", Hacked = "aic_hacked_id";
        private Harmony harmony;
        internal static Item Card(Character c) => c?.Inventory?.GetItemInLimbSlot(InvSlotType.Card);
        internal static bool IsAnonymous(Item item) => item?.Prefab.Identifier == Anonymous || item?.Prefab.Identifier == Hacked;
        internal static bool AnonymousMask(Character c) => c?.HideFace == true && IsAnonymous(Card(c))
            && GameMain.NetworkMember?.ServerSettings?.AllowDisguises != false;
        internal static bool StationCover(Character c)
        {
            if (c?.HideFace != true || IsAnonymous(Card(c))
                || GameMain.NetworkMember?.ServerSettings?.AllowDisguises == false) return false;
            var id = Card(c)?.GetComponent<IdCard>();
            var sub = c.Submarine;
            return id != null && Card(c).Condition > 0 && sub?.Info?.IsOutpost == true
                && !string.IsNullOrWhiteSpace(id.OwnerName) && id.OwnerName != "???"
                && id.TeamID == CharacterTeamType.FriendlyNPC
                && (id.SubmarineSpecificID == 0 || id.SubmarineSpecificID == sub.SubmarineSpecificIDTag);
        }
        internal static bool DeferredIdentity(Character c) => AnonymousMask(c) || StationCover(c);
        private static void DisplayName(CharacterInfo __instance, ref string __result)
        {
            // Respect the vanilla server's disguise switch. An unmasked face stays named.
            if (AnonymousMask(__instance.Character) && GameMain.NetworkMember?.ServerSettings?.AllowDisguises != false)
            {
                __result = "???";
                __instance.IsDisguised = true;
                __instance.IsDisguisedAsAnother = false;
            }
        }
        internal static bool IsAccessTag(Identifier id) => id == "idcard" || id == "id_card"
            || id.Value.StartsWith("id_", StringComparison.OrdinalIgnoreCase);
        private static void Match(RelatedItem __instance, Item item, ref bool __result)
        {
            if (__result || item?.Prefab.Identifier != Hacked || item.Condition <= 0
                || (__instance.Type != RelatedItem.RelationType.Picked && __instance.Type != RelatedItem.RelationType.Equipped)
                || !__instance.Identifiers.Any(IsAccessTag)
                || __instance.ExcludedIdentifiers.Any(id => id == item.Prefab.Identifier || item.HasTag(id))) return;
            if (__instance.CharacterInventorySlotType != InvSlotType.None
                && item.ParentInventory?.Owner is Character owner
                && !owner.HasEquippedItem(item, __instance.CharacterInventorySlotType)) return;
            __result = true;
        }
        private static void Access(IdCard idCard, ref bool __result)
        {
            // Only after the required ID tag matched. No remote door signal or universal Use bypass.
            if (idCard?.Item?.Prefab.Identifier == Hacked && idCard.Item.Condition > 0) __result = true;
        }
        private static bool InitializeCard(IdCard __instance) => !IsAnonymous(__instance.Item);
        public void Initialize()
        {
            harmony = new Harmony("aic.anonymous.identity");
            try
            {
                harmony.Patch(AccessTools.PropertyGetter(typeof(CharacterInfo), "DisplayName"), postfix: new HarmonyMethod(GetType(), nameof(DisplayName)));
                harmony.Patch(AccessTools.Method(typeof(RelatedItem), "MatchesItem", new[] { typeof(Item) }), postfix: new HarmonyMethod(GetType(), nameof(Match)));
                harmony.Patch(AccessTools.Method(typeof(ItemComponent), "CheckIdCardAccess"), postfix: new HarmonyMethod(GetType(), nameof(Access)));
                harmony.Patch(AccessTools.Method(typeof(IdCard), "Initialize"), prefix: new HarmonyMethod(GetType(), nameof(InitializeCard)));
            }
            catch (Exception e) { harmony.UnpatchSelf(); LuaCsLogger.LogError("[AIC AnonymousIdentity] " + e); }
        }
        public void Dispose() => harmony?.UnpatchSelf();
        public void PreInitPatching() { }
        public void OnLoadCompleted() { }
    }
}
