using System;
using System.Collections.Generic;
using Barotrauma;
using Barotrauma.Items.Components;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    /// <summary>
    /// Prevents world decals such as blood and vomit stains from being placed
    /// in the Hull that contains this item. Particles and damage effects remain.
    /// </summary>
    internal sealed class HullCleanZone : ItemComponent
    {
        [Serialize(true, IsPropertySaveable.Yes)]
        public bool Enabled { get; set; } = true;

        private static readonly List<HullCleanZone> Zones = new List<HullCleanZone>();
        private static Harmony harmony;

        public HullCleanZone(Item item, ContentXElement element) : base(item, element)
        {
            Zones.Add(this);
            EnsurePatched();
        }

        protected override void RemoveComponentSpecific()
        {
            base.RemoveComponentSpecific();
            Zones.Remove(this);
            if (Zones.Count == 0 && harmony != null)
            {
                harmony.UnpatchSelf();
                harmony = null;
            }
        }

        public override void ReceiveSignal(Signal signal, Connection connection)
        {
            if (connection == null || signal == null) return;
            bool on = !string.IsNullOrWhiteSpace(signal.value)
                && signal.value != "0" && signal.value != "false";
            if (connection.Name == "toggle" && on) Enabled = !Enabled;
            else if (connection.Name == "set" || connection.Name == "set_state") Enabled = on;
        }

        private static void EnsurePatched()
        {
            if (harmony != null) return;
            try
            {
                // The numeric-ID overload forwards here as well.
                var addDecal = AccessTools.Method(typeof(Hull), nameof(Hull.AddDecal),
                    new[] { typeof(Identifier), typeof(Vector2), typeof(float), typeof(bool), typeof(bool), typeof(int?) });
                if (addDecal == null) throw new MissingMethodException(typeof(Hull).FullName, nameof(Hull.AddDecal));

                var patch = new Harmony("aic.hullcleanzone");
                patch.Patch(addDecal, prefix: new HarmonyMethod(typeof(HullCleanZone), nameof(AddDecalPrefix)));
                harmony = patch;
            }
            catch (Exception e)
            {
                LuaCsLogger.LogError("[AIC HullCleanZone] patch failed: " + e.Message);
            }
        }

        private static bool AddDecalPrefix(Hull __instance, bool __3, ref Decal __result)
        {
            // The game also uses the network-event flag when loading saved decals.
            if (__3) return true;
            foreach (HullCleanZone zone in Zones)
            {
                if (zone.Enabled && !zone.Item.Removed && zone.Item.CurrentHull == __instance)
                {
                    __result = null;
                    return false;
                }
            }
            return true;
        }
    }
}
