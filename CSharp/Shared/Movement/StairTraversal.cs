using System;
using System.Collections.Generic;
using System.Reflection;
using Barotrauma;
using Barotrauma.LuaCs;
using FarseerPhysics.Dynamics;
using HarmonyLib;

namespace AIC.Components
{
    // Filter per character; never disable a staircase's shared physics body.
    public sealed class StairTraversal : IAssemblyPlugin
    {
        private Harmony harmony;
        private static readonly Dictionary<MethodBase, FieldInfo> floorOwners = new();
        internal static bool IsStair(Fixture fixture)
            => fixture?.Body.UserData is Structure structure && structure.StairDirection != Direction.None;
        private static bool IgnoreStairs(Ragdoll ragdoll)
        {
            var c = ragdoll.Character;
            if (MagneticChainPack.Equipped(c) != null) return true;
            var walk = MagneticBoots.Get(c)?.WallWalk;
            if (walk?.Active == true || walk?.Drifting == true) return true;
            return HumanJumpClimb.Airborne(c) && ragdoll.Collider.LinearVelocity.Y > 0.1f;
        }
        public void Initialize()
        {
            harmony = new Harmony("aic.stair.traversal");
            try
            {
                // GetFloorY's ignoreStairs argument still records a stair as standing
                // support before ignoring the ray hit. Filter the callback itself.
                foreach (var type in typeof(Ragdoll).GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                foreach (var method in AccessTools.GetDeclaredMethods(type))
                {
                    var args = method.GetParameters();
                    if (!method.Name.Contains("GetFloorY") || method.ReturnType != typeof(float)
                        || args.Length != 4 || args[0].ParameterType != typeof(Fixture)) continue;
                    FieldInfo owner = null;
                    foreach (var field in AccessTools.GetDeclaredFields(type))
                        if (field.FieldType == typeof(Ragdoll)) { owner = field; break; }
                    if (owner == null) continue;
                    floorOwners.Add(method, owner);
                    harmony.Patch(method, prefix: new HarmonyMethod(typeof(StairTraversal), nameof(FloorHit)));
                }
                if (floorOwners.Count != 1) throw new InvalidOperationException("Expected one Ragdoll.GetFloorY ray callback.");
                harmony.Patch(AccessTools.Method(typeof(Ragdoll), nameof(Ragdoll.OnLimbCollision)),
                    prefix: new HarmonyMethod(typeof(StairTraversal), nameof(Collision)));
            }
            catch { Dispose(); throw; }
        }
        private static bool FloorHit(object __instance, MethodBase __originalMethod, Fixture __0, ref float __result)
        {
            if (!IsStair(__0) || !IgnoreStairs((Ragdoll)floorOwners[__originalMethod].GetValue(__instance))) return true;
            __result = -1; return false;
        }
        private static bool Collision(Ragdoll __instance, Fixture __0, Fixture __1, ref bool __result)
        {
            if (!IsStair(__1)) return true;
            bool ignore = IgnoreStairs(__instance);
            // On descent the capsule can land normally, but loose limbs must not
            // snag the stair underside while the airborne pose is still active.
            if (!ignore && !(HumanJumpClimb.Airborne(__instance.Character)
                && __0.Body != __instance.Collider.FarseerBody)) return true;
            if (ignore) __instance.Stairs = null;
            __result = false; return false;
        }
        public void PreInitPatching() { }
        public void OnLoadCompleted() { }
        public void Dispose() { harmony?.UnpatchSelf(); floorOwners.Clear(); }
    }
}
