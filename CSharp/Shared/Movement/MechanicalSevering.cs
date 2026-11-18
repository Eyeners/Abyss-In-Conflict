using System.Linq;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    public sealed class MechanicalSevering : IAssemblyPlugin
    {
        private Harmony harmony;
        private static ConditionalWeakTable<Character, HashSet<LimbJoint>> handled = new();
        internal static void RememberRestoredJoint(Character character, LimbJoint joint)
            => handled.GetOrCreateValue(character).Add(joint);
        private static ConditionalWeakTable<Character, List<Drop>> pending = new();
        private sealed class Drop
        {
            internal Limb[] Parts;
            internal ItemPrefab Prefab;
            internal Limb Anchor;
            internal float Delay = 0.4f;
            internal Character Owner;
            internal LimbJoint Joint;
        }
        public void Initialize()
        {
            harmony = new Harmony("aic.veles.severing");
            harmony.Patch(AccessTools.Method(typeof(Ragdoll), "SeverLimbJoint"),
                prefix: new HarmonyMethod(typeof(MechanicalSevering), nameof(Before)),
                postfix: new HarmonyMethod(typeof(MechanicalSevering), nameof(After)));
            harmony.Patch(AccessTools.Method(typeof(Character), "Update", new[] { typeof(float), typeof(Camera) }),
                postfix: new HarmonyMethod(typeof(MechanicalSevering), nameof(RecoverDrop)));
        }
        public void PreInitPatching() { }
        public void OnLoadCompleted() { }
        public void Dispose() { harmony?.UnpatchSelf(); handled = new(); pending = new(); }
        private static void Before(Ragdoll __instance, LimbJoint limbJoint, bool disableSeverEffects,
            out Drop __state)
        {
            __state = null;
            if (GameMain.NetworkMember?.IsClient == true || Entity.Spawner == null
                || __instance.Character.SpeciesName != "aic_exsequent_frame_hlf01".ToIdentifier()
                || limbJoint.IsSevered || !limbJoint.CanBeSevered) return;
            if (disableSeverEffects)
            {
                handled.GetOrCreateValue(__instance.Character).Add(limbJoint);
                return; // Restoring a saved amputation must not manufacture another limb.
            }
            __state = MakeDrop(__instance, limbJoint);
        }
        private static Drop MakeDrop(Ragdoll __instance, LimbJoint limbJoint)
        {
            if (handled.GetOrCreateValue(__instance.Character).Contains(limbJoint)) return null;
            var limb = limbJoint.LimbB;
            bool arm = limb.type == LimbType.LeftForearm || limb.type == LimbType.RightForearm;
            bool leg = limb.type == LimbType.LeftLeg || limb.type == LimbType.RightLeg;
            if (!arm && !leg) return null;
            // An installed prosthesis is already dropped by the native severing path.
            if (limb.WearingItems.Any(w => w.WearableComponent?.ProstheticForLimbs.Contains(limb) == true))
            {
                handled.GetOrCreateValue(__instance.Character).Add(limbJoint);
                return null;
            }
            var id = ("aic_veles_prosthetic_" + (arm ? "arm" : "leg")).ToIdentifier();
            var prefab = ItemPrefab.Prefabs.Find(p => p.Identifier == id);
            if (prefab == null) return null;
            return new Drop { Owner = __instance.Character, Joint = limbJoint, Prefab = prefab, Anchor = limb,
                Parts = __instance.GetConnectedLimbsFurtherFromMainLimb(limb).Append(limb).Distinct().ToArray() };
        }
        private static void After(bool __result, Drop __state)
        {
            if (!__result || __state == null) return;
            if (!handled.GetOrCreateValue(__state.Owner).Add(__state.Joint)) return;
            pending.GetOrCreateValue(__state.Owner).Add(__state);
        }
        private static void RecoverDrop(Character __instance, float deltaTime)
        {
            if (GameMain.NetworkMember?.IsClient == true || Entity.Spawner == null || __instance.Removed
                || __instance.SpeciesName != "aic_exsequent_frame_hlf01".ToIdentifier()) return;
            // Some severing paths set joint state directly rather than calling SeverLimbJoint.
            // Observe the actual four cut joints; a waist cut never produces extra leg items.
            foreach (var joint in __instance.AnimController.LimbJoints)
                if (joint.IsSevered && !handled.GetOrCreateValue(__instance).Contains(joint))
                    After(true, MakeDrop(__instance.AnimController, joint));
            if (!pending.TryGetValue(__instance, out var drops)) return;
            for (int i = drops.Count - 1; i >= 0; i--)
            {
                var drop = drops[i];
                if ((drop.Delay -= deltaTime) > 0) continue;
                drops.RemoveAt(i);
                if (drop.Anchor.Removed) continue;
                // Sample world position after the detached ragdoll has moved, not at impact.
                Entity.Spawner.AddItemToSpawnQueue(drop.Prefab, drop.Anchor.WorldPosition, onSpawned: item =>
                {
                    if (item.body != null) item.body.LinearVelocity = Vector2.Zero;
                    foreach (var limb in drop.Parts)
                        if (!limb.Removed && limb.IsSevered) limb.SkipSeveredFadeOutTimer();
                });
            }
        }
    }
}
