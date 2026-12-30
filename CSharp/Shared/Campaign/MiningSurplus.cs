using System.Linq;
using System.Xml.Linq;
using Barotrauma;
using HarmonyLib;

namespace AIC.Components
{
    internal static class MiningSurplus
    {
        internal static void Install(Harmony harmony)
        {
            var type = AccessTools.TypeByName("HomeAndHarbor.ResourceStatusIndicator");
            var constructor = type == null ? null : AccessTools.Constructor(type, new[] { typeof(ContentXElement), typeof(string) });
            if (constructor != null)
                harmony.Patch(constructor, prefix: new HarmonyMethod(typeof(MiningSurplus), nameof(FixRequirement)));
        }

        // Both new stations and loaded saves build their indicators from the active resource prefab.
        private static void FixRequirement([HarmonyArgument(0)] ref ContentXElement element, [HarmonyArgument(1)] string resourceName)
        {
            if (resourceName != "goods_mining" || element.GetAttributeIdentifier("identifier", Identifier.Empty) != "surplusmining" ||
                element.ContentPackage == null || !element.ContentPackage.SteamDlcAppId.TryUnwrap(out var app) || app.Value != 3714450)
                return;

            var definition = new XElement(element.Element);
            var typo = definition.Elements("Conditional").FirstOrDefault(c =>
                (string)c.Attribute("resource") == "goods_research" && (string)c.Attribute("condition") == "gt 45");
            if (typo == null) return;
            typo.SetAttributeValue("resource", "goods_mining");
            element = new ContentXElement(element.ContentPackage, definition);
        }
    }
}
