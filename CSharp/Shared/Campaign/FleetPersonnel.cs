using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Barotrauma;
using HarmonyLib;

namespace AIC.Components
{
    internal static class FleetPersonnel
    {
        private static readonly string[] roles = { "freelancecaptain", "freelancemechanic", "freelanceengineer", "freelancesecurityrecruit" };
        private static readonly FieldInfo config = AccessTools.Field(typeof(Mission),"characterConfig");
        private sealed record Posting(FleetRecord Ship, int Slot);
        private static ConditionalWeakTable<Character,Posting> crew = new();

        internal static void Install(Harmony harmony) =>
            harmony.Patch(AccessTools.Method(typeof(Character),nameof(Character.Kill)),
                postfix: new HarmonyMethod(typeof(FleetPersonnel),nameof(OnDeath)));

        internal static void Dispose() => crew = new();

        internal static IEnumerable<string> Survivors(FleetRecord ship) =>
            roles.Where((role, slot) => (ship.CrewLossMask & (1 << slot)) == 0);

        internal static void Configure(SubmarineEncounterMission mission, FleetRecord ship)
        {
            if (ship.CrewLossMask == 0 || config.GetValue(mission) is not ContentXElement original) return;
            var copy = new XElement(original.Element);
            var living = Survivors(ship).ToHashSet();
            bool leader = true;
            foreach (var child in copy.Elements().ToArray())
            {
                if (!living.Contains((string)child.Attribute("identifier"))) { child.Remove(); continue; }
                child.SetAttributeValue("iscommander",leader);
                leader = false;
            }
            config.SetValue(mission,new ContentXElement(original.ContentPackage,copy));
        }

        internal static void Track(FleetRecord ship, Character actor)
        {
            if (GameMain.NetworkMember?.IsClient == true || actor?.HumanPrefab == null) return;
            int slot = System.Array.IndexOf(roles,actor.HumanPrefab.Identifier.Value);
            if (slot >= 0) crew.GetValue(actor, _ => new Posting(ship,slot));
        }

        private static void OnDeath(Character __instance)
        {
            if (!__instance.IsDead || !crew.TryGetValue(__instance,out var posting)) return;
            int bit = 1 << posting.Slot;
            if ((posting.Ship.CrewLossMask & bit) != 0) return;
            posting.Ship.CrewLossMask |= bit;
            if (posting.Ship.CaptainEntity == __instance.ID) posting.Ship.CaptainEntity = 0;
            FleetCampaign.Changed();
        }
    }
}
