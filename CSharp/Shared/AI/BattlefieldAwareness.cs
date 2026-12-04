#if CLIENT
using System;
using System.Collections.Generic;
using Barotrauma;
using Barotrauma.Items.Components;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace AIC.Components
{
    internal static class BattlefieldAwareness
    {
        internal const string TalentIdentifier = "aic_battlefield_awareness";
        private static readonly Identifier Talent = TalentIdentifier.ToIdentifier();
        private sealed class Mark
        {
            internal Character Owner;
            internal Character Target;
            internal double Until;
        }
        private static readonly List<Mark> marks = new();
        private static readonly List<Mark> expired = new();
        private static Harmony harmony;
        internal const double Duration = 5;
        internal static bool HasMarks(Character viewer)
        {
            RemoveExpired();
            foreach (var mark in marks)
                if (Shared(viewer, mark.Owner)) return true;
            return false;
        }

        internal static void AddThermalTargets(Character viewer, List<Character> result)
        {
            RemoveExpired();
            foreach (var mark in marks)
                if (Shared(viewer, mark.Owner) && mark.Target?.Removed == false
                    && viewer.CanSeeTarget(mark.Target, checkFacing: false) && !result.Contains(mark.Target))
                    result.Add(mark.Target);
        }

        internal static void Observe(Character victim, Character attacker)
        {
            if (victim?.Removed != false || attacker?.Removed != false || victim == attacker
                || !victim.HasTalent(Talent) || attacker.IsDead) return;
            foreach (var mark in marks)
                if (mark.Owner == victim && mark.Target == attacker)
                { mark.Until = Timing.TotalTime + Duration; return; }
            marks.Add(new Mark { Owner = victim, Target = attacker, Until = Timing.TotalTime + Duration });
        }

        private static bool Shared(Character viewer, Character owner)
            => viewer != null && owner != null && (viewer == owner || viewer.IsOnFriendlyTeam(owner));

        private static void ObserveProjectile(Projectile projectile)
        {
            if (projectile == null) return;
            var attacker = projectile.User ?? projectile.Attacker;
            if (attacker == null) return;
            foreach (var body in projectile.Hits)
            {
                var target = body.UserData as Character ?? (body.UserData as Limb)?.character;
                Observe(target, attacker);
            }
        }

        private static void RemoveExpired()
        {
            expired.Clear();
            foreach (var mark in marks)
                if (mark.Owner?.Removed != false || mark.Target?.Removed != false || Timing.TotalTime >= mark.Until)
                    expired.Add(mark);
            foreach (var mark in expired) marks.Remove(mark);
        }

        internal static void DrawArrow(SpriteBatch batch, Camera camera)
        {
            var viewer = Character.Controlled;
            if (viewer == null || camera == null) return;
            RemoveExpired();
            int width = GameMain.GraphicsWidth, height = GameMain.GraphicsHeight;
            Vector2 center = new(width * 0.5f, height * 0.5f);
            foreach (var mark in marks)
            {
                if (!Shared(viewer, mark.Owner) || mark.Target == null || mark.Target.Removed) continue;
                var view = camera.WorldView;
                Vector2 target = mark.Target.WorldPosition;
                Vector2 screen = new((target.X - view.X) / view.Width * width,
                    (view.Y - target.Y) / view.Height * height);
                if (screen.X >= 0 && screen.X <= width && screen.Y >= 0 && screen.Y <= height) continue;
                Vector2 direction = screen - center;
                if (direction.LengthSquared() < 0.001f) continue;
                direction.Normalize();
                float distanceX = Math.Abs((width * 0.5f - 28) / direction.X);
                float distanceY = Math.Abs((height * 0.5f - 28) / direction.Y);
                float distance = Math.Min(float.IsFinite(distanceX) ? distanceX : float.MaxValue,
                    float.IsFinite(distanceY) ? distanceY : float.MaxValue);
                Vector2 tip = center + direction * distance;
                Vector2 side = new(-direction.Y, direction.X);
                GUI.DrawLine(batch, tip, tip - direction * 18 + side * 8, Color.Red, width: 3);
                GUI.DrawLine(batch, tip, tip - direction * 18 - side * 8, Color.Red, width: 3);
            }
        }

        public static void Initialize()
        {
            harmony = new Harmony("aic.battlefield.awareness");
            harmony.Patch(AccessTools.Method(typeof(Projectile), "HandleProjectileCollision"),
                postfix: new HarmonyMethod(typeof(BattlefieldAwareness), nameof(ProjectileImpact)));
            harmony.Patch(AccessTools.Method(typeof(Projectile), "DoHitscan"),
                postfix: new HarmonyMethod(typeof(BattlefieldAwareness), nameof(ProjectileImpact)));
            harmony.Patch(AccessTools.Method(typeof(CharacterHealth), "ApplyDamage",
                new[] { typeof(Limb), typeof(AttackResult), typeof(bool), typeof(bool) }),
                postfix: new HarmonyMethod(typeof(BattlefieldAwareness), nameof(DamageApplied)));
            // Reliable trigger: every limb hit goes through DoDamageToLimb, unlike
            // AttackResult.Afflictions which may not carry a Character source.
            harmony.Patch(AccessTools.Method(typeof(Attack), "DoDamageToLimb"),
                prefix: new HarmonyMethod(typeof(BattlefieldAwareness), nameof(DamageHook)));
            // Indicators must be drawn in the HUD batch (screen space). DrawFront runs
            // inside the camera-transformed world batch, so GUI.DrawLine there is offset.
            // DrawPositionIndicators only runs when no character is controlled; use the
            // controlled character's HUD draw, which runs with the screen-space batch.
            harmony.Patch(AccessTools.Method(typeof(Character), "DrawHUD",
                new[] { typeof(SpriteBatch), typeof(Camera), typeof(bool) }),
                postfix: new HarmonyMethod(typeof(BattlefieldAwareness), nameof(HudDrawn)));
        }
        private static void ProjectileImpact(Projectile __instance) => ObserveProjectile(__instance);
        private static void DamageApplied(Limb __0, AttackResult __1)
        {
            var victim = __0?.character;
            // Most damage events belong to units without this talent. Filter the
            // limb before inspecting afflictions or resolving an attacker.
            if (victim?.HasTalent(Talent) != true || __1.Afflictions == null) return;
            foreach (var affliction in __1.Afflictions)
                if (affliction.Source is Character attacker) Observe(victim, attacker);
        }
        private static void DamageHook(Character attacker, Limb targetLimb)
        {
            if (attacker == null || targetLimb == null) return;
            var victim = targetLimb.character;
            Observe(victim, attacker);
        }

        private static void HudDrawn(Character __instance, SpriteBatch __0)
        {
            if (__0 == null || GUI.DisableHUD) return;
            var viewer = Character.Controlled;
            if (viewer == null || __instance != viewer) return;
            RemoveExpired();
            if (!HasMarks(viewer)) return;
            // If a Foenn power armour HUD is active, its DrawThermalOverlay already
            // renders the outline for the same marks; only draw it ourselves otherwise.
            bool thermalHud = viewer.GetEquippedItem("aic_wardens_gdf_foehn_powerarmor".ToIdentifier(), InvSlotType.OuterClothes)
                ?.GetComponent<StatusHUD>()?.ThermalGoggles == true;
            if (!thermalHud && FoehnThermalOutline.Ready(viewer, false))
                FoehnThermalOutline.Draw(__0);
            DrawArrow(__0, Screen.Selected?.Cam);
        }
        public static void Dispose() { harmony?.UnpatchSelf(); marks.Clear(); }
        public static void PreInitPatching() { }
        public static void OnLoadCompleted() { }
    }

    public sealed class BattlefieldAwarenessPlugin : IAssemblyPlugin
    {
        public void Initialize() => BattlefieldAwareness.Initialize();
        public void Dispose() => BattlefieldAwareness.Dispose();
        public void PreInitPatching() => BattlefieldAwareness.PreInitPatching();
        public void OnLoadCompleted() => BattlefieldAwareness.OnLoadCompleted();
    }
}
#else
namespace AIC.Components
{
    internal static class BattlefieldAwareness
    {
        internal static void Observe(Barotrauma.Character victim, Barotrauma.Character attacker) { }
    }
}
#endif
