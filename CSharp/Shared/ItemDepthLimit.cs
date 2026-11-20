#if CLIENT
using System;
using Barotrauma;
using HarmonyLib;

namespace AIC.Components
{
    /// <summary>
    /// 原版 MapEntity.set_SpriteDepth 对 Item 会额外把深度夹到 0.9
    /// （MapEntity.cs: _spriteOverrideDepth = Math.Min(..., 0.9f)），
    /// 导致编辑器里给物品（比如树）调深度时最大只能到 0.9。
    /// 这里绕过那一行，物品也能用满 0.001 ~ 0.999 的深度范围。
    /// </summary>
    public sealed class ItemDepthLimit : IAssemblyPlugin
    {
        private Harmony harmony;

        public void Initialize()
        {
            harmony = new Harmony("aic.itemdepth");
            try
            {
                harmony.Patch(
                    AccessTools.Method(typeof(MapEntity), "set_SpriteDepth", new[] { typeof(float) }),
                    prefix: new HarmonyMethod(typeof(ItemDepthLimit), nameof(SetSpriteDepthPrefix)));
            }
            catch (Exception e)
            {
                harmony.UnpatchSelf();
                LuaCsLogger.LogError("[AIC ItemDepthLimit] patch failed: " + e.Message);
            }
        }

        public void Dispose() => harmony?.UnpatchSelf();
        public void PreInitPatching() { }
        public void OnLoadCompleted() { }

        private static bool SetSpriteDepthPrefix(MapEntity __instance, float value)
        {
            if (__instance is not Item) { return true; }
            if (float.IsNaN(value)) { return false; }

            AccessTools.FieldRefAccess<MapEntity, float>("_spriteOverrideDepth")(__instance) =
                Math.Clamp(value, 0.001f, 0.999999f);
            AccessTools.FieldRefAccess<MapEntity, bool>("<SpriteDepthOverrideIsSet>k__BackingField")(__instance) = true;
            return false;
        }
    }
}
#endif
