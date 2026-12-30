using Barotrauma;
using Barotrauma.Items.Components;
#if CLIENT
using System;
using System.Collections.Generic;
using System.Linq;
using FarseerPhysics;
using HarmonyLib;
using Microsoft.Xna.Framework;
#endif

namespace AIC.Components
{
    public sealed class SmartTargeting : ItemComponent
    {
        [Serialize(false, IsPropertySaveable.Yes)]
        public bool TargetingEnabled { get; set; }

        [Serialize("", IsPropertySaveable.No)]
        public string LegacyTag { get; set; }

        public SmartTargeting(Item item, ContentXElement element) : base(item, element) { }

        public override void OnItemLoaded()
        {
            base.OnItemLoaded();
            if (!string.IsNullOrEmpty(LegacyTag) && Item.HasTag(LegacyTag.ToIdentifier()))
            {
                TargetingEnabled = true;
                Item.RemoveTag(LegacyTag.ToIdentifier());
            }
        }
    }

#if CLIENT
    public sealed class SmartTargetingInput : IAssemblyPlugin
    {
        private enum Mode { Off, Head, WeakPoint }
        private sealed class Lock
        {
            public Mode Mode;
            public Limb Limb;
            public double NextScan;
            public double NextVisibilityCheck;
        }

        private static readonly InvSlotType[] Hands = { InvSlotType.RightHand, InvSlotType.LeftHand };
        private static readonly Dictionary<Item, Lock> Locks = new();
        private const float Range = 3000f;
        private static readonly float Cone = MathF.Cos(MathHelper.ToRadians(12f));
        private static Character owner;
        private Harmony harmony;

        private static bool Enabled(Item item) => item is { Removed: false, Condition: > 0 }
            && item.GetComponent<SmartTargeting>()?.TargetingEnabled == true;

        private static bool Enemy(Character user, Character target) => target != user
            && !target.Removed && target.Enabled && !target.IsDead && !target.IsIncapacitated
            && !user.IsOnFriendlyTeam(target);

        private static bool Hittable(Limb limb) => limb is { Removed: false, IsSevered: false, HealthIndex: >= 0 }
            && limb.body?.Enabled == true && !limb.Params.IgnoreCollisions;

        private static float ConeOffset(Vector2 origin, Vector2 direction, Limb limb)
        {
            Vector2 delta = limb.WorldPosition - origin;
            float distance = delta.Length();
            if (distance < 1f || distance > Range || Vector2.Dot(direction, delta) < Cone * distance)
                return float.PositiveInfinity;
            return MathF.Abs(direction.X * delta.Y - direction.Y * delta.X) + distance * 0.02f;
        }

        private static float TargetOffset(Character target, Vector2 origin, Vector2 direction)
        {
            float offset = float.PositiveInfinity;
            foreach (var limb in target.AnimController.Limbs)
                if (Hittable(limb)) offset = MathF.Min(offset, ConeOffset(origin, direction, limb));
            return offset;
        }

        private static bool Visible(Item weapon, Vector2 origin, Limb limb)
        {
            Vector2 delta = ConvertUnits.ToSimUnits(limb.WorldPosition - origin);
            Vector2 start = weapon.SimPosition + ConvertUnits.ToSimUnits(origin - weapon.WorldPosition);
            static bool Clear(Vector2 a, Vector2 b) => Submarine.CheckVisibility(a, b, false, false, true, true, true) == null;
            if (weapon.Submarine == limb.Submarine || limb.Submarine == null) return Clear(start, start + delta);
            if (weapon.Submarine == null) return Clear(limb.SimPosition - delta, limb.SimPosition);
            return Clear(start, start + delta) && Clear(limb.SimPosition - delta, limb.SimPosition);
        }

        private static Limb Scan(RangedWeapon weapon, Character user, Mode mode, Vector2 origin, Vector2 direction)
        {
            float penetration = mode == Mode.WeakPoint
                ? weapon.Penetration + (weapon.FindProjectile(false)?.Attack?.Penetration ?? 0f)
                : 0f;
            Limb result = null;
            float closest = float.PositiveInfinity;
            foreach (var target in Character.CharacterList)
            {
                if (!Enemy(user, target)) continue;
                float offset = TargetOffset(target, origin, direction);
                if (!float.IsFinite(offset) || offset > closest || (offset == closest && result != null
                    && target.ID > result.character.ID)) continue;
                float bestScore = float.NegativeInfinity;
                foreach (var limb in target.AnimController.Limbs)
                {
                    if (!Hittable(limb) || (mode == Mode.Head && limb.type != LimbType.Head)
                        || Vector2.DistanceSquared(origin, limb.WorldPosition) > Range * Range) continue;
                    float score = mode == Mode.Head ? 1f : AICArmorPenetration.ScoreLimb(limb, origin, penetration);
                    if (score <= bestScore || !Visible(weapon.Item, origin, limb)) continue;
                    result = limb;
                    closest = offset;
                    bestScore = score;
                }
            }
            return result;
        }

        private static void UpdateAim(Character __instance, Camera cam)
        {
            var user = __instance;
            if (user != Character.Controlled) return;
            if (owner != user || user.Inventory == null || user.IsDead || !user.CanAim || !user.IsKeyDown(InputType.Aim))
            {
                Locks.Clear();
                owner = user;
                return;
            }

            var right = user.Inventory.GetItemInLimbSlot(Hands[0]);
            var left = user.Inventory.GetItemInLimbSlot(Hands[1]);
            while (true)
            {
                Item staleLock = null;
                foreach (var item in Locks.Keys)
                {
                    if (item == right || item == left) continue;
                    staleLock = item;
                    break;
                }
                if (staleLock == null) break;
                Locks.Remove(staleLock);
            }

            Vector2 cursor = cam.ScreenToWorld(PlayerInput.MousePosition);
            bool helmet = Enabled(user.Inventory.GetItemInLimbSlot(InvSlotType.Head));
            Limb aim = null;
            foreach (var slot in Hands)
            {
                var item = user.Inventory.GetItemInLimbSlot(slot);
                if (item == null || (slot == Hands[1] && item == right)) continue;
                var weapon = item.GetComponent<RangedWeapon>();
                Mode mode = helmet || Enabled(item) ? Mode.WeakPoint
                    : VelesProsthetic.HasWorkingStabilizer(user, requireTargeting: true, heldWeapon: item)
                        ? Mode.Head : Mode.Off;
                if (weapon == null || item.Removed || mode == Mode.Off)
                {
                    Locks.Remove(item);
                    continue;
                }
                Vector2 origin = item.WorldPosition + ConvertUnits.ToDisplayUnits(weapon.TransformedBarrelPos);
                Vector2 direction = cursor - origin;
                if (direction.LengthSquared() < 1f)
                {
                    Locks.Remove(item);
                    continue;
                }
                direction.Normalize();
                if (!Locks.TryGetValue(item, out var state) || state.Mode != mode)
                    Locks[item] = state = new Lock { Mode = mode };
                double now = Timing.TotalTime;
                if (now >= state.NextScan)
                {
                    state.Limb = Scan(weapon, user, mode, origin, direction);
                    state.NextScan = now + 1.0;
                    state.NextVisibilityCheck = now + 0.05;
                }
                var limb = state.Limb;
                if (!Hittable(limb) || !Enemy(user, limb.character)
                    || Vector2.DistanceSquared(origin, limb.WorldPosition) > Range * Range
                    || !float.IsFinite(TargetOffset(limb.character, origin, direction)))
                {
                    state.Limb = null;
                    continue;
                }
                if (now >= state.NextVisibilityCheck)
                {
                    state.NextVisibilityCheck = now + 0.05;
                    if (!Visible(item, origin, limb))
                    {
                        state.Limb = null;
                        continue;
                    }
                }
                aim ??= limb;
            }
            if (aim != null) user.CursorPosition = aim.WorldPosition - (user.Submarine?.Position ?? Vector2.Zero);
        }

        private static void DrawCrosshair(RangedWeapon __instance, Character character, out Vector2? __state)
        {
            __state = null;
            if (character != owner || character != Character.Controlled || !character.IsKeyDown(InputType.Aim)
                || !Locks.TryGetValue(__instance.Item, out var state) || !Hittable(state.Limb)
                || Screen.Selected?.Cam is not Camera camera) return;
            __state = __instance.crosshairPos;
            __instance.crosshairPos = camera.WorldToScreen(state.Limb.WorldPosition);
        }

        private static void RestoreCrosshair(RangedWeapon __instance, Vector2? __state)
        {
            if (__state.HasValue) __instance.crosshairPos = __state.Value;
        }

        private static void Clear()
        {
            Locks.Clear();
            owner = null;
        }

        public void Initialize()
        {
            harmony = new Harmony("aic.smart.targeting");
            harmony.Patch(AccessTools.Method(typeof(Character), "ControlLocalPlayer",
                new[] { typeof(float), typeof(Camera), typeof(bool) }),
                postfix: new HarmonyMethod(typeof(SmartTargetingInput), nameof(UpdateAim)));
            harmony.Patch(AccessTools.Method(typeof(RangedWeapon), "DrawHUD",
                new[] { typeof(Microsoft.Xna.Framework.Graphics.SpriteBatch), typeof(Character) }),
                prefix: new HarmonyMethod(typeof(SmartTargetingInput), nameof(DrawCrosshair)),
                finalizer: new HarmonyMethod(typeof(SmartTargetingInput), nameof(RestoreCrosshair)));
            harmony.Patch(AccessTools.Method(typeof(GameSession), nameof(GameSession.EndRound)),
                postfix: new HarmonyMethod(typeof(SmartTargetingInput), nameof(Clear)));
        }

        public void PreInitPatching() { }
        public void OnLoadCompleted() { }
        public void Dispose()
        {
            harmony?.UnpatchSelf();
            Clear();
        }
    }
#endif
}
