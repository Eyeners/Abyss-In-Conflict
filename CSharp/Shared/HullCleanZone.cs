using System;
using System.Collections.Generic;
using System.Reflection;
using Barotrauma;
using Barotrauma.Items.Components;
using HarmonyLib;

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
            IsActive = true;
            Zones.Add(this);
            EnsurePatched();
        }

        public override void Update(float deltaTime, Camera cam) { }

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
                harmony = new Harmony("aic.hullcleanzone");
                Type decalType = AccessTools.TypeByName("Barotrauma.Decal");
                if (decalType == null) return;

                foreach (MethodInfo method in decalType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                {
                    if (method.Name != "AddDecal") continue;
                    harmony.Patch(method, prefix: new HarmonyMethod(typeof(HullCleanZone), nameof(AddDecalPrefix)));
                }
            }
            catch (Exception e)
            {
                LuaCsLogger.LogError("[AIC HullCleanZone] patch failed: " + e.Message);
            }
        }

        private static bool AddDecalPrefix(object[] __args)
        {
            for (int i = Zones.Count - 1; i >= 0; i--)
            {
                HullCleanZone zone = Zones[i];
                if (zone?.Item == null || zone.Item.Removed) { Zones.RemoveAt(i); continue; }
                if (!zone.Enabled || zone.Item.CurrentHull == null) continue;

                foreach (object arg in __args)
                {
                    if (arg is Hull hull && hull == zone.Item.CurrentHull) return false;
                }
            }
            return true;
        }
    }
}
