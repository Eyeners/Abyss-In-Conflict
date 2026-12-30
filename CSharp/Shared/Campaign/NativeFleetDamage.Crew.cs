using System;
using System.Linq;
using System.Reflection;
using System.Xml.Linq;
using Barotrauma;
using HarmonyLib;

namespace AIC.Components
{
    internal static partial class NativeFleetDamage
    {
        private static readonly FieldInfo crewRows = AccessTools.Field(typeof(Mission), "characterConfig");
        private static readonly FieldInfo crewTypes = AccessTools.Field(typeof(SubmarineEncounterMission), "characterTypeConfig");
        private sealed record CrewTemplate(ContentXElement Rows, ContentXElement Types);
        private static readonly string[] billets = { "captain", "mechanic", "engineer", "security" };

        private static string Role(XElement row) => (string)row.Attribute("typeidentifier") ??
            (string)row.Attribute("identifier") ?? "";

        private static int CountLimit(XElement row, string field)
        {
            int low = (int?)row.Attribute("minamount") ?? 0;
            int high = (int?)row.Attribute("maxamount") ?? 0;
            return low == 0 && high == 0 ? 1 : Math.Max(0, field == "minamount" ? low : high);
        }

        // Four abstract crew slots refer to individuals. A lost security slot removes one guard
        // even when the mission's native difficulty scaling adds several more guards.
        private static void ReduceRoster(XElement rows, XElement types, int losses)
        {
            foreach (var (role, slot) in billets.Select((name, index) => (name, index)))
            {
                if ((losses & (1 << slot)) == 0) continue;
                var remaining = rows.Elements().ToArray();
                if (losses != 15 && remaining.Sum(r => CountLimit(r, "minamount")) <= 1) break;
                var row = remaining.FirstOrDefault(r => Role(r).Contains(role, StringComparison.OrdinalIgnoreCase)) ??
                    remaining.OrderByDescending(r => CountLimit(r, "minamount")).FirstOrDefault();
                if (row == null) break;
                int low = Math.Max(0, CountLimit(row, "minamount") - 1);
                int high = Math.Max(0, CountLimit(row, "maxamount") - 1);
                if (Math.Max(low, high) == 0) row.Remove();
                else
                {
                    row.SetAttributeValue("minamount", low);
                    row.SetAttributeValue("maxamount", high);
                }
            }
            if (losses == 15) { rows.RemoveNodes(); return; }

            XElement[] Variants(XElement row)
            {
                var id = (string)row.Attribute("typeidentifier");
                return string.IsNullOrEmpty(id) ? new[] { row } :
                    types?.Elements().FirstOrDefault(g => (string)g.Attribute("typeidentifier") == id)?.Elements().ToArray()
                    ?? Array.Empty<XElement>();
            }
            bool Commander(XElement variant) => (bool?)variant.Attribute("iscommander") == true;
            var groups = rows.Elements().Where(r => CountLimit(r, "minamount") > 0)
                .Select(Variants).Where(group => group.Length > 0).ToArray();
            if (groups.Any(g => g.All(Commander))) return;
            if (groups.FirstOrDefault() is XElement[] replacement)
                foreach (var variant in replacement) variant.SetAttributeValue("iscommander", true);
        }

        private static void BeforeCrew(SubmarineEncounterMission __instance, out CrewTemplate __state)
        {
            __state = null;
            if (Client || Find(RelayCampaign.Map, __instance, false) is not { CrewLossMask: > 0 } leg ||
                crewRows.GetValue(__instance) is not ContentXElement rows) return;
            var types = (ContentXElement)crewTypes.GetValue(__instance);
            var copy = new XElement(rows.Element);
            var typeCopy = types == null ? null : new XElement(types.Element);
            ReduceRoster(copy, typeCopy, leg.CrewLossMask);
            __state = new CrewTemplate(rows, types);
            crewRows.SetValue(__instance, new ContentXElement(rows.ContentPackage, copy));
            if (types != null) crewTypes.SetValue(__instance, new ContentXElement(types.ContentPackage, typeCopy));
        }

        private static void AfterCrew(SubmarineEncounterMission __instance, CrewTemplate __state)
        {
            if (__state == null) return;
            crewRows.SetValue(__instance, __state.Rows);
            crewTypes.SetValue(__instance, __state.Types);
        }
    }
}
