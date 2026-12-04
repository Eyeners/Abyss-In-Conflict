using System;
using System.Collections.Generic;
using System.Reflection;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.LuaCs;
using FarseerPhysics;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    public sealed class BurnExtinguishing : IAssemblyPlugin
    {
        private static readonly Identifier BurnTag = "aic_extinguishable_burn".ToIdentifier();
        private static readonly HashSet<Item> burns = new HashSet<Item>();
        private const float SprayRadius = 100f;
        private const float SurfaceTolerance = 10f;
        private Harmony harmony;

        public void Initialize()
        {
            harmony = new Harmony("aic.burn.extinguishing");
            try
            {
                burns.Clear();
                foreach (var constructor in typeof(Item).GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                    harmony.Patch(constructor, postfix: new HarmonyMethod(typeof(BurnExtinguishing), nameof(Register)));
                harmony.Patch(AccessTools.Method(typeof(Item), nameof(Item.Remove), Type.EmptyTypes),
                    prefix: new HarmonyMethod(typeof(BurnExtinguishing), nameof(Unregister)));
                var repair = AccessTools.Method(typeof(RepairTool), "Repair");
                if (repair == null) throw new MissingMethodException("RepairTool.Repair");
                harmony.Patch(repair, postfix: new HarmonyMethod(typeof(BurnExtinguishing), nameof(Repaired)));
                foreach (var item in Item.ItemList) Register(item);
            }
            catch (Exception error)
            {
                harmony.UnpatchSelf();
                burns.Clear();
                LuaCsLogger.LogError("[AIC BurnExtinguishing] " + error);
            }
        }

        public void PreInitPatching() { }
        public void OnLoadCompleted() { }
        public void Dispose() { harmony?.UnpatchSelf(); burns.Clear(); }

        private static void Register(Item __instance)
        {
            if (GameMain.NetworkMember?.IsClient != true && !__instance.Removed && __instance.HasTag(BurnTag))
                burns.Add(__instance);
        }

        private static void Unregister(Item __instance) => burns.Remove(__instance);

        private static void Repaired(RepairTool __instance, Vector2 rayStart, Vector2 rayEnd, float deltaTime,
            float ___lastPickedFraction, bool __runOriginal)
        {
            // Current vanilla saves the final clipped ray on the tool itself for both
            // RepairMultiple and single-body sprays. The global Submarine value can
            // already belong to a later raycast when Repair returns.
            if (__runOriginal) Extinguish(__instance, rayStart, rayEnd, deltaTime, ___lastPickedFraction);
        }

        private static void Extinguish(RepairTool tool, Vector2 rayStart, Vector2 rayEnd, float deltaTime, float endFraction)
        {
            if (GameMain.NetworkMember?.IsClient == true || Entity.Spawner == null
                || !(tool.ExtinguishAmount > 0) || !(deltaTime > 0) || !float.IsFinite(deltaTime)
                || tool.Item.Removed || tool.Item.CurrentHull == null || !float.IsFinite(endFraction)
                || burns.Count == 0) return;
            var sub = tool.Item.CurrentHull.Submarine;
            Vector2 offset = sub?.Position ?? Vector2.Zero;
            Vector2 start = ConvertUnits.ToDisplayUnits(rayStart) + offset;
            Vector2 end = ConvertUnits.ToDisplayUnits(Vector2.Lerp(rayStart, rayEnd, MathHelper.Clamp(endFraction, 0, 1))) + offset;
            // Use the same spatial broad phase as incendiary explosions. The returned
            // list is independent of the registry, so removal callbacks are safe.
            // The broad phase covers the complete spray segment. The exact closest
            // point and wall checks below still decide whether a burn is hit.
            Vector2 segment = end - start;
            Vector2 queryCenter = (start + end) * 0.5f;
            float queryRange = segment.Length() * 0.5f + SprayRadius;
            var snapshot = BurnItemSpatialIndex.BurnCandidates(queryCenter, sub, queryRange);
            try
            {
                foreach (var burn in snapshot)
                {
                    if (burn.Removed || burn.Condition <= 0 || burn.ParentInventory != null
                        || burn.Submarine != sub || !burn.HasTag(BurnTag)) continue;
                    Vector2 target = burn.WorldPosition;
                    if (!TryGetSprayPoint(start, end, target, out Vector2 closest)) continue;
                    var hull = Hull.FindHull(closest, tool.Item.CurrentHull, useWorldCoordinates: true);
                    // A droplet embedded in a wall may have no CurrentHull; visibility still protects the far side.
                    if (hull == null) continue;

                    if (!tool.RepairThroughWalls && Vector2.DistanceSquared(target, closest) > SurfaceTolerance * SurfaceTolerance)
                    {
                        var obstruction = Submarine.CheckVisibility(
                            ConvertUnits.ToSimUnits(closest - offset), ConvertUnits.ToSimUnits(target - offset),
                            ignoreLevel: sub != null, ignoreSubs: true,
                            blocksVisibilityPredicate: fixture => fixture.Body.UserData is Entity entity
                                ? entity != burn && entity.Submarine == sub : sub == null);
                        // Attached droplets can sit a few pixels inside the surface they hit.
                        if (obstruction != null && Vector2.DistanceSquared(
                            ConvertUnits.ToDisplayUnits(Submarine.LastPickedPosition) + offset, target)
                            > SurfaceTolerance * SurfaceTolerance) continue;
                    }

                    burn.Condition = Math.Max(0, burn.Condition - tool.ExtinguishAmount * deltaTime);
                    if (burn.Condition <= 0) Entity.Spawner.AddItemToRemoveQueue(burn);
                }
            }
            finally { BurnItemSpatialIndex.ReturnCandidates(snapshot); }
        }

        private static bool TryGetSprayPoint(Vector2 start, Vector2 end, Vector2 target, out Vector2 closest)
        {
            Vector2 direction = end - start;
            float lengthSquared = direction.LengthSquared();
            float along = lengthSquared > 0.0001f ? Vector2.Dot(target - start, direction) / lengthSquared : 0;
            closest = start + direction * MathHelper.Clamp(along, 0, 1);
            // Only a small surface allowance beyond the endpoint, never a full spray radius behind walls.
            if (along < 0 || (along > 1 && Vector2.DistanceSquared(target, end) > SurfaceTolerance * SurfaceTolerance)) return false;
            return Vector2.DistanceSquared(target, closest) <= SprayRadius * SprayRadius;
        }
    }
}
