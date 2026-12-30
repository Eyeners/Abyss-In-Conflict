#if CLIENT
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.LuaCs;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;

namespace AIC.Components
{
    // Client presentation/input only. Actions retain their original component's
    // server validation, resource accounting and network event implementation.
    public sealed class SkillWheel : IAssemblyPlugin
    {
        internal sealed class Entry
        {
            internal Item Item;
            internal string Id, Label;
            internal Func<string> DynamicLabel;
            internal string DisplayLabel => DynamicLabel?.Invoke() ?? Label;
            internal Sprite Icon;
            internal Action Activate;
            internal Func<bool> Selected;
            internal readonly List<Entry> Children = new();
            internal bool Active;
        }
        private static readonly List<Entry> entries = new();
        private static readonly FieldInfo interfaceElements = AccessTools.Field(typeof(CustomInterface), "uiElements");
        private static readonly Dictionary<ItemComponent, List<(GUIComponent Control, bool Visible, bool IgnoreLayout)>> hiddenInterfaces = new();
        private static string ControlLabel(GUIComponent control) => control is GUITickBox tick ? tick.Text.Value
            : control is GUIButton button ? button.Text.Value : null;
        private static void RestoreInterface(ItemComponent __instance)
        {
            if (!hiddenInterfaces.Remove(__instance, out var saved)) return;
            foreach (var entry in saved)
            { entry.Control.Visible = entry.Visible; entry.Control.IgnoreLayoutGroups = entry.IgnoreLayout; }
        }
        private static void HideWheelControls(CustomInterface __instance, Character character)
        {
            var item = __instance.Item;
            if (Screen.Selected is not GameScreen || character != Character.Controlled || character?.Inventory == null
                || item.Removed || item.Prefab.ContentPackage?.Name != "Abyss In Conflict" || !__instance.DrawHudWhenEquipped
                || !slots.Any(slot => character.Inventory.GetItemInLimbSlot(slot) == item)
                || interfaceElements.GetValue(__instance) is not List<GUIComponent> controls) return;
            List<(GUIComponent Control, bool Visible, bool IgnoreLayout)> saved = null;
            void Hide(GUIComponent control)
            {
                if (control == null || !control.Visible) return;
                (saved ??= new()).Add((control, control.Visible, control.IgnoreLayoutGroups));
                control.Visible = false; control.IgnoreLayoutGroups = true;
            }
            foreach (var control in controls)
                if (!string.IsNullOrWhiteSpace(ControlLabel(control))) Hide(control);
            // Keep text/numeric controls that the wheel does not implement.
            if (saved != null && !controls.Any(c => c.Visible)) Hide(__instance.GuiFrame);
            if (saved != null) hiddenInterfaces[__instance] = saved;
        }
        private static readonly InvSlotType[] slots = {
            InvSlotType.OuterClothes, InvSlotType.InnerClothes, InvSlotType.Head, InvSlotType.Bag,
            InvSlotType.Headset, InvSlotType.Card, InvSlotType.RightHand, InvSlotType.LeftHand,
            InvSlotType.RightHandProsthetic, InvSlotType.LeftHandProsthetic,
            InvSlotType.RightLegProsthetic, InvSlotType.LeftLegProsthetic
        };
        private static readonly string bindingFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Barotrauma", "AIC", "skill-wheel-q.txt");
        private static string binding = "";
        private sealed class CharacterBinding { internal string Value; }
        private static ConditionalWeakTable<Character, CharacterBinding> characterBindings = new();
        private static void ChangeOwner(Character next)
        {
            if (owner != null) characterBindings.GetValue(owner, _ => new CharacterBinding()).Value = binding;
            owner = next;
            if (owner != null && characterBindings.TryGetValue(owner, out var saved)) binding = saved.Value;
        }
        private static Character owner;
        private static Entry expanded, hovered;
        private static bool rawInput, qLatch, cancelY, mouseLatch;
        private static float yTime, hoverTime;
        private static double nextRefresh;
        private static Vector2 centre;
        private static Texture2D mainSlice, childSlice;
        private static int mainCount, childCount;
        private static float childArc;
        private Harmony harmony;
        internal static bool Open { get; private set; }
        internal static bool InputBlocked => Open || PlayerInput.KeyDown(Keys.Y) || qLatch || !Usable();
        private static bool Usable() => Character.Controlled is Character c && !c.Removed && !c.IsDead
            && !c.IsIncapacitated && c.AllowInput && GameMain.WindowActive && Screen.Selected is GameScreen
            && GUI.KeyboardDispatcher.Subscriber == null && !GUI.InputBlockingMenuOpen;
        private static string Key(Item item, string action) => item.Prefab.Identifier.Value + ":" + action;
        private static bool Equipped(Item item) => item != null && !item.Removed && owner?.Inventory != null
            && slots.Any(slot => owner.Inventory.GetItemInLimbSlot(slot) == item);
        private static Entry BoundEntry => entries.FirstOrDefault(e => e.Active && e.Id == binding && Equipped(e.Item));
        internal static bool QDown(Item item, string action) => !InputBlocked && Equipped(item)
            && binding == Key(item, action) && BoundEntry?.Item == item && PlayerInput.KeyDown(Keys.Q);
        private static Sprite ItemIcon(Item item) => item.Prefab.InventoryIcon ?? item.Sprite;
        private static void AddActive(Item item, string action, string label, Action activate = null)
            => entries.Add(new Entry { Item = item, Id = Key(item, action), Label = label,
                Icon = ItemIcon(item), Active = true, Activate = activate });

        private static void Rebuild()
        {
            foreach (var ui in hiddenInterfaces.Keys.Where(ui => ui.Item.Removed).ToArray()) RestoreInterface(ui);
            entries.Clear();
            if (owner?.Inventory == null) return;
            var seen = new HashSet<Item>();
            foreach (var slot in slots)
            {
                var item = owner.Inventory.GetItemInLimbSlot(slot);
                if (item == null || item.Removed || !seen.Add(item)
                    || item.Prefab.ContentPackage?.Name != "Abyss In Conflict") continue;
                bool weapon = item.GetComponent<RangedWeapon>() != null || item.Components.Any(c => c.GetType().Name == "MeleeWeapon")
                    || item.HasTag("weapon".ToIdentifier());
                CharacterInventory.LimbSlotIcons.TryGetValue(slot, out var slotIcon);
                var parent = new Entry { Item = item, Id = Key(item, "equipment"), Label = item.Name,
                    Icon = weapon ? ItemIcon(item) : slotIcon ?? ItemIcon(item) };
                if (item.GetComponent<MagneticOrbWeapon>() is MagneticOrbWeapon magneticOrb)
                {
                    parent.Children.Add(new Entry { Item = item, Id = Key(item, "orb-limit"), Label = "限位模式",
                        Selected = () => magneticOrb.IsFiringMode(0), Activate = () => magneticOrb.SelectFiringMode(0) });
                    parent.Children.Add(new Entry { Item = item, Id = Key(item, "orb-pointing"), Label = "指向模式",
                        Selected = () => magneticOrb.IsFiringMode(1), Activate = () => magneticOrb.SelectFiringMode(1) });
                    parent.Children.Add(new Entry { Item = item, Id = Key(item, "orb-ball"), Label = "球状闪电",
                        Selected = () => magneticOrb.IsAmmoMode(0), Activate = () => magneticOrb.SelectAmmoMode(0) });
                    parent.Children.Add(new Entry { Item = item, Id = Key(item, "orb-grid"), Label = "电网模式",
                        Selected = () => magneticOrb.IsAmmoMode(1), Activate = () => magneticOrb.SelectAmmoMode(1) });
                }
                if (item.GetComponent<RecallBackpack>() != null) AddActive(item, "recall", "召回 / 短途跳跃");
                if (item.GetComponent<VortexShieldPack>() != null) AddActive(item, "vortexshield", "涡旋护盾 · 按住收束 / 松开发射");
                if (item.GetComponent<ChrononStasis>() is ChrononStasis chronon)
                {
                    if (binding == Key(item, "timeshield")) chronon.SelectSkill(0);
                    else if (binding == Key(item, "stasis")) chronon.SelectSkill(1);
                    else if (binding == Key(item, "timezero")) chronon.SelectSkill(2);
                    AddActive(item, "timeshield", "时间护盾");
                    AddActive(item, "stasis", "时间凝滞");
                    if (chronon.ZeroModule is DrifterModule module)
                    {
                        AddActive(item, "timezero", $"零状态（Time Zero）\n{module.Charge:0.0}/60"
                            + (module.Exhausted ? " · 耗尽恢复中" : chronon.ZeroActive ? " · 开启" : ""));
                        entries[entries.Count - 1].Icon = ItemIcon(module.Item);
                        entries[entries.Count - 1].DynamicLabel = () => $"零状态（Time Zero）\n{module.Charge:0.0}/60"
                            + (module.Exhausted ? " · 耗尽恢复中" : chronon.ZeroActive ? " · 开启" : "");
                    }
                }
                if (item.GetComponent<MagneticChainPack>() != null) AddActive(item, "chain", "磁链抓取 / 释放");
                if (item.GetComponent<SpacePropulsionBackpack>() != null) AddActive(item, "brake", "推进包制动");
                int componentIndex = 0;
                foreach (var ui in item.GetComponents<CustomInterface>())
                {
                    int ci = componentIndex++;
                    if (!ui.DrawHudWhenEquipped || interfaceElements.GetValue(ui) is not List<GUIComponent> controls) continue;
                    var definitions = item.Prefab.ConfigElement.Elements()
                        .Where(e => e.Name.LocalName.Equals("CustomInterface", StringComparison.OrdinalIgnoreCase))
                        .ElementAtOrDefault(ci)?.Elements().Where(e => new[] { "button", "tickbox", "textbox", "integerinput", "numberinput" }
                            .Contains(e.Name.LocalName.ToLowerInvariant())).ToArray();
                    for (int i = 0; i < controls.Count; i++)
                    {
                        var control = controls[i];
                        string label = ControlLabel(control);
                        if (string.IsNullOrWhiteSpace(label)) continue;
                        string actionId = definitions != null && i < definitions.Length
                            ? definitions[i].GetAttributeString("aicwheelaction", "") : "";
                        bool active = !string.IsNullOrWhiteSpace(actionId);
                        var definition = definitions != null && i < definitions.Length ? definitions[i] : null;
                        string selectedProperty = definition?.GetAttributeString("wheelselectedproperty", "") ?? "";
                        string selectedValue = definition?.GetAttributeString("wheelselectedvalue", "") ?? "";
                        Func<bool> selected = null;
                        if (control is GUITickBox tickBox)
                            selected = () => tickBox.Selected;
                        else if (selectedProperty.Length > 0)
                        {
                            var propertyId = selectedProperty.ToIdentifier();
                            foreach (var entity in item.AllPropertyObjects)
                            {
                                if (!entity.SerializableProperties.TryGetValue(propertyId, out var property)) continue;
                                selected = () => string.Equals(property.GetValue(entity)?.ToString(), selectedValue,
                                    StringComparison.OrdinalIgnoreCase);
                                break;
                            }
                        }
                        string id = active ? actionId : "interface:" + ci + ":" + i;
                        Action invoke = () => {
                            if (!Equipped(item) || item.Condition <= 0 || !control.Enabled) return;
                            if (control is GUITickBox box) box.Selected = active || !box.Selected;
                            else if (control is GUIButton b) b.OnClicked?.Invoke(b, b.UserData);
                        };
                        if (active) AddActive(item, id, label, invoke);
                        else parent.Children.Add(new Entry { Item = item, Id = Key(item, id), Label = label,
                            Activate = invoke, Selected = selected });
                    }
                }
                if (parent.Children.Count > 0) entries.Add(parent);
            }
        }
        private static void Close()
        {
            Open = false; expanded = hovered = null; hoverTime = 0;
        }
        private static void SaveBinding()
        {
            try { Directory.CreateDirectory(Path.GetDirectoryName(bindingFile)); File.WriteAllText(bindingFile, binding); }
            catch (Exception e) { DebugConsole.NewMessage("AIC 技能快捷键保存失败：" + e.Message, Color.Orange); }
        }
        private static void Update(double deltaTime)
        {
            rawInput = true;
            try { UpdateInput((float)deltaTime); }
            finally { rawInput = false; }
        }
        private static void UpdateInput(float dt)
        {
            bool y = PlayerInput.KeyDown(Keys.Y), q = PlayerInput.KeyDown(Keys.Q);
            if (!Open && !PlayerInput.PrimaryMouseButtonHeld() && !PlayerInput.SecondaryMouseButtonHeld()
                && !PlayerInput.PrimaryMouseButtonClicked() && !PlayerInput.SecondaryMouseButtonClicked()) mouseLatch = false;
            if (!q) qLatch = false;
            if (!y) { yTime = 0; cancelY = false; }
            if (owner != Character.Controlled)
            { Close(); ChangeOwner(Character.Controlled); entries.Clear(); nextRefresh = 0; qLatch = q; yTime = 0; }
            if (!Usable()) { Close(); yTime = 0; qLatch |= q; return; }
            if (!Open && Timing.TotalTime >= nextRefresh)
            { Rebuild(); nextRefresh = Timing.TotalTime + 0.5; }
            if (y && !cancelY)
            {
                yTime += dt;
                // Do not turn the Q used for binding into a release after closing.
                qLatch |= q;
                if (!Open && yTime >= 0.25f)
                {
                    Rebuild(); Open = true;
                    centre = new Vector2(GameMain.GraphicsWidth * 0.5f, GameMain.GraphicsHeight * 0.5f);
                }
            }
            if (Open && (!y || PlayerInput.KeyHit(Keys.Escape)))
            { Close(); cancelY = y; qLatch |= q; return; }
            if (Open)
            {
                mouseLatch = true;
                if (entries.Any(e => !Equipped(e.Item))) { Close(); cancelY = y; return; }
                var offset = (PlayerInput.MousePosition - centre) / Scale;
                float radius = offset.Length();
                Entry next = null;
                if (radius >= 70 && radius <= 170 && entries.Count > 0)
                    next = entries[Sector(offset, entries.Count)];
                else if (radius >= 180 && radius <= 265 && expanded != null)
                {
                    int index = ChildSector(offset, entries.Count, entries.IndexOf(expanded), expanded.Children.Count);
                    if (index >= 0) next = expanded.Children[index];
                }
                if (next != hovered) { hovered = next; hoverTime = 0; }
                else hoverTime += dt;
                if (next?.Children.Count > 0 && hoverTime >= 0.25f) expanded = next;
                else if (next != null && entries.Contains(next) && next != expanded) expanded = null;
                if (radius < 60) expanded = null;
                if (PlayerInput.PrimaryMouseButtonClicked() && next != null)
                {
                    if (next.Active && Equipped(next.Item))
                    {
                        binding = next.Id;
                        characterBindings.GetValue(owner, _ => new CharacterBinding()).Value = binding;
                        if (next.Item.GetComponent<ChrononStasis>() is ChrononStasis chronon)
                        {
                            if (binding == Key(next.Item, "timeshield")) chronon.SelectSkill(0);
                            else if (binding == Key(next.Item, "stasis")) chronon.SelectSkill(1);
                            else if (binding == Key(next.Item, "timezero")) chronon.SelectSkill(2);
                        }
                        SaveBinding();
                        qLatch |= q;
                    }
                    else if (next.Children.Count > 0) expanded = next;
                    else next.Activate?.Invoke();
                }
                return;
            }
            if (!InputBlocked && PlayerInput.KeyHit(Keys.Q))
                BoundEntry?.Activate?.Invoke();
        }
        internal static int Sector(Vector2 offset, int count)
        {
            float angle = MathF.Atan2(offset.Y, offset.X) + MathHelper.PiOver2 + MathHelper.Pi / count;
            angle = (angle % MathHelper.TwoPi + MathHelper.TwoPi) % MathHelper.TwoPi;
            return Math.Min(count - 1, (int)(angle / MathHelper.TwoPi * count));
        }
        internal static float ChildArc(int parents, int children)
            => Math.Min(MathHelper.TwoPi / children, Math.Max(MathHelper.TwoPi / parents / children, MathHelper.PiOver4));
        internal static int ChildSector(Vector2 offset, int parents, int parent, int children)
        {
            float arc = ChildArc(parents, children), span = arc * children;
            float delta = MathHelper.WrapAngle(MathF.Atan2(offset.Y, offset.X) + MathHelper.PiOver2 - MathHelper.TwoPi * parent / parents);
            if (delta < -span * 0.5f || delta > span * 0.5f) return -1;
            return Math.Min(children - 1, (int)((delta + span * 0.5f) / arc));
        }
        private static float Scale => Math.Min(1.25f, Math.Min(GameMain.GraphicsWidth / 900f, GameMain.GraphicsHeight / 650f));
        private static Texture2D Slice(float arc, int inner, int outer)
        {
            int size = outer * 2 + 4;
            var pixels = new Color[size * size];
            float half = arc * 0.5f - 0.015f;
            for (int y = 0; y < size; y++) for (int x = 0; x < size; x++)
            {
                float dx = x + 0.5f - size / 2f, dy = y + 0.5f - size / 2f;
                float r = MathF.Sqrt(dx * dx + dy * dy);
                float angle = MathF.Abs(MathF.Atan2(dx, -dy));
                float edge = Math.Min(Math.Min(r - inner, outer - r), (half - angle) * r);
                pixels[y * size + x] = Color.White * MathHelper.Clamp(edge, 0, 1);
            }
            var texture = new Texture2D(GameMain.Instance.GraphicsDevice, size, size);
            texture.SetData(pixels); return texture;
        }
        private static void Ring(SpriteBatch batch, List<Entry> ring, bool child)
        {
            if (ring.Count == 0) return;
            float arc = child ? ChildArc(entries.Count, ring.Count) : MathHelper.TwoPi / ring.Count;
            if (child ? childSlice == null || childCount != ring.Count || childArc != arc : mainSlice == null || mainCount != ring.Count)
            {
                if (child) { childSlice?.Dispose(); childSlice = Slice(arc, 180, 265); childCount = ring.Count; childArc = arc; }
                else { mainSlice?.Dispose(); mainSlice = Slice(arc, 70, 170); mainCount = ring.Count; }
            }
            var texture = child ? childSlice : mainSlice;
            for (int i = 0; i < ring.Count; i++)
            {
                var entry = ring[i]; bool hover = entry == hovered;
                bool enabled = entry.Active ? entry.Id == binding : entry.Selected?.Invoke() == true;
                float angle = child ? MathHelper.TwoPi * entries.IndexOf(expanded) / entries.Count + (i - (ring.Count - 1) * 0.5f) * arc
                    : MathHelper.TwoPi * i / ring.Count;
                Color color = enabled ? new Color(235, 240, 245, hover ? 200 : 155)
                    : hover ? new Color(130, 180, 190, 220)
                    : entry == expanded ? new Color(70, 115, 130, 210) : new Color(22, 30, 35, 180);
                float sectorScale = Scale * (enabled ? 1.025f : 1);
                batch.Draw(texture, centre, null, color, angle, new Vector2(texture.Width / 2f), sectorScale, SpriteEffects.None, 0);
                var point = centre + new Vector2(MathF.Sin(angle), -MathF.Cos(angle)) * (child ? 220 : 120) * sectorScale;
                if (entry.Icon != null)
                {
                    float iconSize = (hover || enabled ? 43 : 38) * Scale;
                    entry.Icon.Draw(batch, point, entry.Item.Condition > 0 ? Color.White : Color.Gray,
                        entry.Icon.size / 2, 0, iconSize / Math.Max(entry.Icon.size.X, entry.Icon.size.Y));
                }
                else Label(batch, Short(entry.DisplayLabel, 9), point, hover || enabled ? Color.White : Color.LightGray);
                if (entry.Children.Count > 0) Label(batch, "›", point + new Vector2(24, 20) * Scale, Color.LightGray);
            }
        }
        private static string Short(string text, int max) => text.Length <= max ? text : text.Substring(0, max) + "…";
        private static void Label(SpriteBatch batch, string text, Vector2 position, Color color)
        {
            var font = GUIStyle.SmallFont;
            GUI.DrawString(batch, position - font.MeasureString(text) * 0.5f, text, color, font: font);
        }
        private static void Draw(SpriteBatch __2)
        {
            if (!Open || !Usable()) return;
            __2.Begin();
            try
            {
                Ring(__2, entries, false);
                if (expanded != null) Ring(__2, expanded.Children, true);
                Label(__2, "技能 / 装备", centre - new Vector2(0, 10), Color.White);
                Label(__2, "松开 Y 关闭", centre + new Vector2(0, 15), Color.LightGray);
                Label(__2, hovered?.DisplayLabel ?? (entries.Count == 0 ? "没有可用的装备技能或配置" : "点击选择快捷技能，关闭轮盘后按 Q 释放"),
                    centre + new Vector2(0, 290 * Scale), Color.White);
            }
            finally { __2.End(); }
        }
        private static bool MouseInput(ref bool __result)
        { if ((!Open && !mouseLatch) || rawInput) return true; __result = false; return false; }
        private static bool CharacterInput(Character __instance, InputType inputType, ref bool __result)
        {
            if ((!Open && !mouseLatch) || __instance != Character.Controlled || inputType != InputType.Shoot && inputType != InputType.Aim
                && inputType != InputType.Use && inputType != InputType.Attack && inputType != InputType.Grab) return true;
            __result = false; return false;
        }
        private static bool MappedInput(InputType inputType, ref bool __result)
        {
            if (rawInput) return true;
            bool block = (Open || mouseLatch) && (inputType == InputType.Shoot || inputType == InputType.Aim || inputType == InputType.Select
                || inputType == InputType.Use || inputType == InputType.Attack || inputType == InputType.Grab || inputType == InputType.ToggleInventory);
            // Only reserve the physical Q, not an unrelated rebound inventory key.
            block |= inputType == InputType.ToggleInventory && Usable() && PlayerInput.KeyDown(Keys.Q)
                && BoundEntry != null;
            if (!block) return true; __result = false; return false;
        }
        public void Initialize()
        {
            if (harmony != null) return;
            try { if (File.Exists(bindingFile)) binding = File.ReadAllText(bindingFile).Trim(); }
            catch (Exception e) { DebugConsole.NewMessage("AIC 技能快捷键读取失败：" + e.Message, Color.Orange); }
            harmony = new Harmony("aic.skill.wheel");
            harmony.Patch(AccessTools.Method(typeof(CustomInterface), "UpdateHUDComponentSpecific"),
                prefix: new HarmonyMethod(typeof(SkillWheel), nameof(RestoreInterface)),
                postfix: new HarmonyMethod(typeof(SkillWheel), nameof(HideWheelControls)));
            harmony.Patch(AccessTools.Method(typeof(PlayerInput), "Update", new[] { typeof(double) }), postfix: new HarmonyMethod(typeof(SkillWheel), nameof(Update)));
            harmony.Patch(AccessTools.Method(typeof(GameScreen), "Draw"), postfix: new HarmonyMethod(typeof(SkillWheel), nameof(Draw)));
            foreach (string method in new[] { "IsKeyDown", "IsKeyHit" })
                harmony.Patch(AccessTools.Method(typeof(Character), method, new[] { typeof(InputType) }), prefix: new HarmonyMethod(typeof(SkillWheel), nameof(CharacterInput)));
            foreach (string method in new[] { "KeyDown", "KeyHit" })
                harmony.Patch(AccessTools.Method(typeof(PlayerInput), method, new[] { typeof(InputType) }), prefix: new HarmonyMethod(typeof(SkillWheel), nameof(MappedInput)));
            foreach (string method in new[] { "PrimaryMouseButtonClicked", "PrimaryMouseButtonDown", "PrimaryMouseButtonHeld", "SecondaryMouseButtonClicked", "SecondaryMouseButtonDown", "SecondaryMouseButtonHeld" })
                harmony.Patch(AccessTools.Method(typeof(PlayerInput), method), prefix: new HarmonyMethod(typeof(SkillWheel), nameof(MouseInput)));
        }
        public void PreInitPatching() { }
        public void OnLoadCompleted() { }
        public void Dispose()
        {
            foreach (var ui in hiddenInterfaces.Keys.ToArray()) RestoreInterface(ui);
            harmony?.UnpatchSelf(); harmony = null; Close(); entries.Clear(); owner = null;
            mainSlice?.Dispose(); childSlice?.Dispose(); mainSlice = childSlice = null;
            yTime = 0; qLatch = cancelY = rawInput = mouseLatch = false; nextRefresh = 0;
        }
    }
}
#endif
