using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using HarmonyLib;
#if CLIENT
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
#endif

namespace AIC.Components
{
    internal static partial class FleetCrates
    {
        internal const int BoxSize = 10;
        // The game caps character inventory stacks at 63. Old manifests stay readable
        // if a content package lowers a commodity's stack size between visits.
        internal const int MaxManifestSize = BoxSize * 63;
        internal static readonly Identifier BoxId = "aicfreightcrate".ToIdentifier();
        internal static ItemPrefab Prefab => ItemPrefab.Prefabs.TryGet(BoxId, out var value) ? value : null;
        private static readonly HashSet<Identifier> cargo = new();
        private static readonly Dictionary<Identifier,int> ammoCapacities = new();
        private static readonly HashSet<Identifier> workshopProducts = new();
        private static readonly HashSet<Identifier> fuel = new();
        private static readonly string[] categories = { "basicfood", "luxuryfood", "rawfish", "rawplant",
            "goods_essentials_raw", "goods_essentials", "goods_toolsequipment", "goods_research", "goods_mining",
            "security_weaponammo", "security_weapons" };
        private static readonly Type Items = AccessTools.TypeByName("HomeAndHarbor.Resources.ItemResource");
        private static readonly Type Resources = AccessTools.TypeByName("HomeAndHarbor.ResourcePrefab");
        private static readonly MethodInfo Match = AccessTools.Method(Items, "ResolveItemPrefab");
        private static readonly PropertyInfo Ratio = AccessTools.Property(Items, "ItemRatio");
        private static bool catalogReady;

        private static void ReadCatalog()
        {
            var find = AccessTools.Method(Resources, "FindPrefab");
            var element = AccessTools.Field(Resources, "OriginalElement");
            foreach (string category in categories.Concat(new[] { "basicfuel", "advancedfuel", "superfuel" }))
            {
                object prefab = find.Invoke(null, new object[] { category.ToIdentifier() });
                if (prefab == null) continue;
                XElement xml = (ContentXElement)element.GetValue(prefab);
                foreach (var entry in xml.Elements().Where(e => e.Name.LocalName.Equals("Allow", StringComparison.OrdinalIgnoreCase) ||
                    e.Name.LocalName.Equals("GeneratedItem", StringComparison.OrdinalIgnoreCase)))
                {
                    Identifier id = ((string)entry.Attribute("item") ?? "").ToIdentifier();
                    Identifier exclude = ((string)entry.Attribute("excludeditem") ?? "").ToIdentifier();
                    if (id.IsEmpty) continue;
                    foreach (ItemPrefab item in (IEnumerable<ItemPrefab>)Match.Invoke(null, new object[] { id, exclude }))
                    {
                        (category is "basicfuel" or "advancedfuel" or "superfuel" ? fuel : cargo).Add(item.Identifier);
                        if (category == "security_weaponammo" && !ammoCapacities.ContainsKey(item.Identifier))
                            ammoCapacities[item.Identifier] = AmmoPackSize(item);
                    }
                }
            }
            foreach (ItemPrefab plant in ItemPrefab.Prefabs.Where(p => p.Tags.Contains("seed".ToIdentifier())))
                foreach (var production in plant.ConfigElement.Descendants().Where(e => e.Name.LocalName == "ProducedItem"))
                {
                    var product = production.GetAttributeIdentifier("identifier", Identifier.Empty);
                    if (!product.IsEmpty) cargo.Add(product);
                }
            // Workstations can declare products by tag, including in another mod. The DLC
            // writes the resolved prefab to its resource ledger when the shift completes.
            var outputs = from prefab in ItemPrefab.Prefabs
                          from component in prefab.ConfigElement.Elements()
                          from generator in component.Elements()
                          where generator.Name.ToIdentifier() == "ResourceGenerator"
                          from recipe in generator.Elements()
                          from product in recipe.Elements()
                          where product.Name.ToIdentifier() == "ItemResourceItem" || product.Name.ToIdentifier() == "ProducedItem"
                          select product.GetAttributeIdentifier("item", Identifier.Empty);
            foreach (Identifier id in outputs.Where(id => !id.IsEmpty).Distinct())
                foreach (ItemPrefab product in (IEnumerable<ItemPrefab>)Match.Invoke(null, new object[] { id, Identifier.Empty }))
                    if (product.Identifier != "constructionmaterials" && !fuel.Contains(product.Identifier) && cargo.Add(product.Identifier))
                        workshopProducts.Add(product.Identifier);
            catalogReady = cargo.Count > 0;
        }

        private static int AmmoPackSize(ItemPrefab item)
        {
            if (!item.Tags.Contains("handheldammo".ToIdentifier()) || item.ConfigElement.GetChildElement("Projectile") == null ||
                item.ConfigElement.GetChildElement("ItemContainer") != null) return BoxSize;
            int stack = item.MaxStackSizeCharacterInventory > 0 ? item.MaxStackSizeCharacterInventory : item.MaxStackSize;
            return BoxSize * Math.Clamp(stack, 1, 63);
        }

        internal static int PackSize(ItemPrefab item)
        {
            if (item == null) return 0;
            if (item.Identifier == "constructionmaterials") return 1;
            if (!catalogReady) ReadCatalog();
            if (fuel.Contains(item.Identifier)) return 0;
            return cargo.Contains(item.Identifier) ? ammoCapacities.GetValueOrDefault(item.Identifier, BoxSize) : 0;
        }

        internal static int ManifestCapacity(ItemPrefab item) => Math.Max(BoxSize, PackSize(item));
        internal static ItemPrefab PrefabFor(ItemPrefab goods) => PackSize(goods) > 1 ? Prefab : null;
        // Each loose piece supplies a tenth of its vanilla value, independently of box capacity.
        internal static float PhysicalRatio(object resource, ItemPrefab goods) =>
            (float)Ratio.GetValue(resource) * (PackSize(goods) > 1 ? BoxSize : 1);

        internal static void Configure(Item box, ItemPrefab goods, int count, bool privateFreight = true)
        {
            if (count < 1 || count > PackSize(goods) || PrefabFor(goods) == null) throw new ArgumentOutOfRangeException(nameof(count));
            box.GetComponent<AICFreightManifest>().Set(goods, count);
            if (privateFreight) MarkWithdrawn(box);
        }

        internal static bool TryRead(Item box, out ItemPrefab goods, out int count)
        {
            goods = null;
            var manifest = box?.GetComponent<AICFreightManifest>();
            count = manifest?.Quantity ?? 0;
            return count is > 0 and <= MaxManifestSize && ItemPrefab.Prefabs.TryGet(manifest.Commodity.ToIdentifier(), out goods)
                && goods != Prefab;
        }

        // ItemTaken sets StolenDuringRound after ordinary pickups as well. Keep the native
        // restrictions on goods from another station, including while docked at one's own.
        internal static bool HasProtectedFreightOrigin(Item item) =>
            item.SpawnedInNonPlayerOutpostOrSubmarine && !item.AllowStealing &&
            !IsOwnedStationOrigin(item);

        private static bool IsOwnedStationOrigin(Item item) =>
            Level.IsLoadedTeam1Outpost && !string.IsNullOrEmpty(item.OriginalLocationSeed) &&
            item.OriginalLocationSeed == Level.Loaded?.LevelData?.Seed;

        internal static void InheritFreightOrigin(Item item, Item source)
        {
            item.AllowStealing = source.AllowStealing;
            item.SpawnedInNonPlayerOutpostOrSubmarine = source.SpawnedInNonPlayerOutpostOrSubmarine;
            item.OriginalLocationSeed = source.OriginalLocationSeed;
            item.AllowSellingIfSpawnedInCurrentOutpost = source.AllowSellingIfSpawnedInCurrentOutpost;
            item.StolenDuringRound = HasProtectedFreightOrigin(source) && source.StolenDuringRound;
        }

        internal static void UnpackFreightOrigin(Item piece, Item box)
        {
            if (IsOwnedStationOrigin(box)) FleetTradeDelivery.ClearOwnership(piece);
            else InheritFreightOrigin(piece, box);
        }
    }

    public sealed class AICFreightManifest : ItemComponent, IServerSerializable, IClientSerializable
#if CLIENT
        , IDrawableComponent
#endif
    {
        private enum UnpackAction : byte { One, Stack, All }
        private const string ManifestTagPrefix = "aic_manifest_";
        // A manifest contains at most 630 pieces. Keep the old 16-bit take-one packet valid.
        private const int QuantityBits = 10;
        private const int QuantityMask = (1 << QuantityBits) - 1;
        private double nextUse;
        internal readonly List<XElement> StoredPieces = new();
        [Serialize("", IsPropertySaveable.Yes)] public string Commodity { get; set; }
        [Serialize(0, IsPropertySaveable.Yes)] public int Quantity { get; set; }

        public AICFreightManifest(Item item, ContentXElement element) : base(item, element)
        {
#if CLIENT
            Drawable = true;
            CreateGUI();
#endif
        }
        public override void OnItemLoaded()
        {
            base.OnItemLoaded();
            RecoverManifest();
            Label();
        }

        private void RecoverManifest()
        {
            // A base-game save can retain the item tags while its mod component is unavailable.
            if (Item.Prefab.Identifier != FleetCrates.BoxId || !string.IsNullOrEmpty(Commodity) ||
                Quantity != 0 || StoredPieces.Count != 0 ||
                !TryReadTag(Item.Tags, out string commodity, out int count) || count == 0 ||
                !ItemPrefab.Prefabs.TryGet(commodity.ToIdentifier(), out var goods) || goods.Identifier == FleetCrates.BoxId) return;
            Commodity = goods.Identifier.Value;
            Quantity = count;
        }

        private static bool TryReadTag(string tags, out string commodity, out int quantity)
        {
            commodity = null;
            quantity = 0;
            string manifest = null;
            foreach (string tag in tags.Split(','))
            {
                if (!tag.StartsWith(ManifestTagPrefix, StringComparison.Ordinal)) continue;
                if (manifest != null) return false;
                manifest = tag;
            }
            if (manifest == null) return false;

            int separator = manifest.IndexOf('_', ManifestTagPrefix.Length);
            if (separator < 0 || separator == manifest.Length - 1 ||
                !int.TryParse(manifest.AsSpan(ManifestTagPrefix.Length, separator - ManifestTagPrefix.Length), out int count) ||
                count is < 0 or > FleetCrates.MaxManifestSize) return false;
            commodity = manifest.Substring(separator + 1);
            quantity = count;
            return true;
        }

        public override XElement Save(XElement parent)
        {
            var element = base.Save(parent);
            if (StoredPieces.Count > 0) element.Add(new XElement("AICStoredItems", StoredPieces.Select(x => new XElement(x))));
            return element;
        }

        public override void Load(ContentXElement element, bool usePrefabValues, IdRemap idRemap, bool isItemSwap)
        {
            base.Load(element, usePrefabValues, idRemap, isItemSwap);
            StoredPieces.Clear();
            if ((XElement)element is { } xml)
                StoredPieces.AddRange(xml.Elements("AICStoredItems").Elements().Select(x => new XElement(x)));
        }

        private void Label()
        {
            if (Quantity > 0 && ItemPrefab.Prefabs.TryGet(Commodity.ToIdentifier(), out var goods))
                Item.OverrideName = LocalizedString.Join(" ", Item.Prefab.Name, goods.Name, $"×{Quantity}");
        }

        internal void Set(ItemPrefab goods, int count)
        {
            Commodity = goods.Identifier.Value;
            Quantity = count;
            if (count == 0) StoredPieces.Clear();
            // The base game includes additional item tags in late-join entity spawn packets.
            Item.Tags = string.Join(",", Item.Tags.Split(',').Where(t => !t.StartsWith(ManifestTagPrefix, StringComparison.Ordinal))
                .Append(ManifestTagPrefix + count + "_" + Commodity));
            Label();
#if SERVER
            Item.CreateServerEvent(this);
#endif
        }

        public override bool Use(float deltaTime, Character character = null) => Unpack(character, UnpackAction.One);

        private bool Unpack(Character character, UnpackAction action)
        {
            if (GameMain.NetworkMember?.IsClient == true || Timing.TotalTime < nextUse || character?.Inventory == null || character.Removed ||
                !character.CanInteract || !character.HasEquippedItem(Item, InvSlotType.LeftHand | InvSlotType.RightHand) ||
                Entity.Spawner == null || Item.IsInRemoveQueue || !FleetCrates.TryRead(Item, out var goods, out int count)) return false;
            int requested = action switch
            {
                UnpackAction.One => 1,
                UnpackAction.Stack => Math.Min(count, goods.GetMaxStackSize(character.Inventory)),
                UnpackAction.All => count,
                _ => 0
            };
            if (requested <= 0) return false;
            nextUse = Timing.TotalTime + .4;
            int delivered = 0;
            Item pending = null;
            try
            {
                while (delivered < requested)
                {
                    var state = delivered < StoredPieces.Count ? StoredPieces[delivered] : null;
                    pending = FleetCrates.RestorePiece(goods, state, character.Position, character.Submarine);
                    if (pending == null) break;
                    FleetCrates.MarkWithdrawn(pending);
                    FleetCrates.UnpackFreightOrigin(pending, Item);
                    // The last piece can use the hand slots previously occupied by its crate.
                    if (delivered + 1 == count) Item.Drop(character);
                    character.Inventory.TryPutItem(pending, pending.Illegitimate ? character : null, pending.AllowedSlots, createNetworkEvent:false);
                    delivered++;
                    var piece = pending;
                    pending = null;
#if SERVER
                    Entity.Spawner.CreateNetworkEvent(new EntitySpawner.SpawnEntity(piece));
                    piece.FlushPendingLoadedPropertyEvents(createNetworkEvent:true);
#endif
                }
            }
            catch (Exception ex)
            {
                pending?.Remove();
                DebugConsole.AddWarning($"AIC freight crate could not finish unpacking {goods.Identifier}: {ex.Message}");
            }
            if (delivered == 0) return false;
            StoredPieces.RemoveRange(0, Math.Min(delivered, StoredPieces.Count));
            Set(goods, count - delivered);
            if (delivered == count) Entity.Spawner.AddEntityToRemoveQueue(Item);
            return true;
        }
#if SERVER
        public void ServerEventRead(IReadMessage msg, Client client)
        {
            ushort request = msg.ReadUInt16();
            if ((request & QuantityMask) == Quantity)
                Unpack(client?.Character, (UnpackAction)(request >> QuantityBits));
        }

        public void ServerEventWrite(IWriteMessage msg, Client client, NetEntityEvent.IData extraData = null)
        { msg.WriteString(Commodity ?? ""); msg.WriteUInt16((ushort)Math.Clamp(Quantity, 0, FleetCrates.MaxManifestSize)); }
#endif
#if CLIENT
        private sealed record UnpackRequest(UnpackAction Action, ushort DisplayedCount) : ItemComponent.IEventData;

        protected override void CreateGUI()
        {
            if (GuiFrame == null) return;
            GuiFrame.ClearChildren();
            var buttons = new GUILayoutGroup(new RectTransform(new Vector2(.9f, .9f), GuiFrame.RectTransform, Anchor.Center))
                { RelativeSpacing = .035f };
            AddButton(UnpackAction.One, "aic.freightcrate.takeone");
            AddButton(UnpackAction.Stack, "aic.freightcrate.takestack");
            AddButton(UnpackAction.All, "aic.freightcrate.unpackall");

            void AddButton(UnpackAction action, string label)
            {
                var button = new GUIButton(new RectTransform(new Vector2(1f, .31f), buttons.RectTransform), TextManager.Get(label));
                button.TextBlock.AutoScaleHorizontal = true;
                button.OnClicked = (_, _) =>
                {
                    if (Quantity is < 1 or > FleetCrates.MaxManifestSize) return false;
                    if (GameMain.Client == null) return Unpack(Character.Controlled, action);
                    Item.CreateClientEvent(this, new UnpackRequest(action, (ushort)Quantity));
                    return true;
                };
            }
        }

        public void ClientEventWrite(IWriteMessage msg, NetEntityEvent.IData extraData = null) =>
            msg.WriteUInt16(extraData is Item.ComponentStateEventData { ComponentData: UnpackRequest request }
                ? (ushort)(((int)request.Action << QuantityBits) | request.DisplayedCount) : (ushort)0);

        internal static void ReadSpawn(Item __result)
        {
            if (__result?.GetComponent<AICFreightManifest>() is not { } manifest ||
                !TryReadTag(__result.Tags, out string commodity, out int count)) return;
            manifest.Commodity = commodity;
            manifest.Quantity = count;
            manifest.Label();
        }

        public void ClientEventRead(IReadMessage msg, float sendingTime)
        { Commodity = msg.ReadString(); Quantity = Math.Min((int)msg.ReadUInt16(), FleetCrates.MaxManifestSize); Label(); }

        // The world draw component isn't used by the hotbar or by container slots.
        internal static void DrawSlot(SpriteBatch spriteBatch, VisualSlot slot, Item item, bool drawItem)
        {
            if (!drawItem || item?.Prefab?.Identifier != FleetCrates.BoxId ||
                item.GetComponent<AICFreightManifest>() is not { } manifest) return;
            var rect = slot.Rect;
            manifest.DrawGoods(spriteBatch, rect.Center.ToVector2() + slot.DrawOffset,
                Math.Min(rect.Width, rect.Height) * .45f, 0, 0, null);
        }

        public Vector2 DrawSize => Item.Rect.Size.ToVector2();
        public void Draw(SpriteBatch spriteBatch, bool editing, float itemDepth = -1, Color? overrideColor = null)
        {
            Vector2 position = Item.DrawPosition;
            position.Y = -position.Y;
            float depth = (itemDepth >= 0 ? itemDepth : Item.Sprite.Depth) - .00001f;
            DrawGoods(spriteBatch, position, Item.Scale * 62f, -Item.Rotation, Math.Max(0, depth), overrideColor);
        }

        private void DrawGoods(SpriteBatch spriteBatch, Vector2 position, float size, float rotation, float depth, Color? tint)
        {
            if (Quantity <= 0 || !ItemPrefab.Prefabs.TryGet(Commodity.ToIdentifier(), out var goods)) return;
            Sprite icon = goods.InventoryIcon ?? goods.Sprite;
            if (icon?.Texture == null) return;
            var frame = icon.SourceRect;
            if (frame.Width <= 0 || frame.Height <= 0) return;
            Color color = tint ?? (goods.InventoryIcon == null ? goods.SpriteColor : goods.InventoryIconColor);
            spriteBatch.Draw(icon.Texture, position, frame, color, rotation, new Vector2(frame.Width * .5f, frame.Height * .5f),
                size / Math.Max(frame.Width, frame.Height), SpriteEffects.None, depth);
        }
#endif
    }
}
