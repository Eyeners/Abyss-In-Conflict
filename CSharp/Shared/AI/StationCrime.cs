using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.LuaCs;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    public sealed partial class StationCrime : IAssemblyPlugin
    {
        private const double EscapeDelay = 10, InvestigationDelay = 3;
        private const string MetadataKey = "aic.stationcrimes.v1", IdentityAttribute = "aiccrimeidentity";
        private sealed class Identity { internal string Key = Guid.NewGuid().ToString("N"); }
        private static ConditionalWeakTable<CharacterInfo, Identity> identities = new();
        private sealed class Debt
        {
            internal string Reputation, Round;
            internal float Amount, Floor;
        }
        private sealed class Case
        {
            internal string Person, Location, Head, Suit;
            internal bool Confirmed, Wanted, Observed, Escaped, Closed, WasCriminal, WasOffensive;
            internal double LastSeen, CheckAfter;
            internal readonly List<Debt> Debts = new();
            internal readonly List<Evidence> Evidence = new();
        }
        private sealed class Evidence
        {
            internal string Token;
            internal float Cost;
            internal bool Charged;
            internal double NextClue;
        }
        private static readonly List<Case> cases = new();
        private static CampaignMode campaign;
        private static string round = Guid.NewGuid().ToString("N");
        private static double nextThink;
        private Harmony harmony;
        private static bool Authority => GameMain.NetworkMember?.IsClient != true;
        private static string Person(Character c) => c?.Info == null ? null : identities.GetValue(c.Info, _ => new Identity()).Key;
        private static string Location => GameMain.GameSession?.Campaign?.CurrentLocation?.Reputation?.Identifier.Value
            ?? "noncampaign";
        private static string Outfit(Character c, InvSlotType slot) => c?.Inventory?.GetItemInLimbSlot(slot)?.Prefab.Identifier.Value ?? "";
        private static string Suit(Character c) => c?.Inventory?.GetItemInLimbSlot(InvSlotType.OuterClothes) != null
            ? Outfit(c, InvSlotType.OuterClothes) : Outfit(c, InvSlotType.InnerClothes);
        internal static bool ChangedAppearance(string oldHead, string oldSuit, string head, string suit)
            => (oldHead.Length > 0 || oldSuit.Length > 0)
                && (oldHead.Length == 0 || oldHead != head) && (oldSuit.Length == 0 || oldSuit != suit);
        private static bool Changed(Case file, Character c) => ChangedAppearance(file.Head, file.Suit,
            Outfit(c, InvSlotType.Head), Suit(c));
        internal static bool StationObserver(Character c) => c?.AIController is HumanAIController
            && c.TeamID == CharacterTeamType.FriendlyNPC
            && (c.Submarine?.Info?.IsOutpost == true || Level.Loaded?.Type == LevelData.LevelType.Outpost)
            && !c.IsDead && !c.IsIncapacitated && !c.IsEscorted;
        internal static bool StationPursuit(Character observer, Character target) => StationObserver(observer)
            && target?.IsOnPlayerTeam == true && (Find(target)?.Wanted == true
                || SpaceBackpackAI.ActiveCombat(observer)?.Enemy == target);
        internal static bool HasIncident(Character observer, Character target) => StationObserver(observer) && Find(target) != null;
        private static Case Find(Character c)
        {
            if (c?.Info == null || !identities.TryGetValue(c.Info, out var identity)) return null;
            return cases.LastOrDefault(f => !f.Closed && f.Person == identity.Key && f.Location == Location);
        }
        private static Case Open(Character c)
        {
            EnsureLoaded();
            var existing = Find(c);
            if (existing != null) return existing;
            var file = new Case { Person = Person(c), Location = Location, Head = Outfit(c, InvSlotType.Head),
                Suit = Suit(c), WasCriminal = c.IsCriminal, WasOffensive = c.IsActingOffensively, LastSeen = Timing.TotalTime,
                CheckAfter = Timing.TotalTime + InvestigationDelay };
            cases.Add(file);
            Save();
            return file;
        }
        private static bool Special(Character c) => c?.IsOnPlayerTeam == true && c.Info != null
            && (AnonymousIdentity.DeferredIdentity(c) || OpticalCamouflageAI.Hidden(c) || Find(c) != null);
        private static void See(Case file, Character c, Character observer)
        {
            file.Observed = true; file.LastSeen = Timing.TotalTime; file.Escaped = false;
            if ((!c.HideFace || GameMain.NetworkMember?.ServerSettings?.AllowDisguises == false)
                && !OpticalCamouflageAI.Hidden(c)) Confirm(file);
        }
        private static void Confirm(Case file)
        {
            if (file.Closed || (file.Confirmed && file.Debts.Count == 0)) return;
            file.Confirmed = true;
            foreach (var debt in file.Debts.ToArray())
            {
                var rep = ReputationFor(debt.Reputation);
                if (rep == null) continue;
                // Amount is the already capped/multiplied native delta, not a fresh crime.
                float amount = debt.Round == round ? Math.Min(0, Math.Max(debt.Amount, debt.Floor - rep.Value)) : debt.Amount;
                rep.SetReputation(rep.Value + amount);
                file.Debts.Remove(debt);
            }
            Save();
        }
        private static Reputation ReputationFor(string identifier)
        {
            if (campaign == null) return null;
            var rep = campaign.Factions.Select(f => f.Reputation).FirstOrDefault(r => r?.Identifier == identifier);
            return rep ?? campaign.Map?.Locations.Select(l => l.Reputation).FirstOrDefault(r => r?.Identifier == identifier);
        }
        internal static float DeferredDelta(float value, float roundStart, float change, float multiplier, float cap, float min, float max)
        {
            bool Over(float v, float delta) => Math.Abs(v - roundStart) > cap && Math.Sign(v - roundStart) == Math.Sign(delta);
            if (Over(value, change)) return 0;
            float result = value + change * multiplier;
            if (Over(result, result - value)) result = roundStart + cap * Math.Sign(change);
            return Math.Clamp(result, min, max) - value;
        }
        private static bool ReputationChange(Reputation __instance, float reputationChange, float maxReputationChangePerRound)
        {
            var file = context?.File;
            if (!Authority || file == null || file.Closed || file.Confirmed || reputationChange >= 0) return true;
            float reserved = cases.Where(f => !f.Closed && !f.Confirmed).SelectMany(f => f.Debts)
                .Where(d => d.Reputation == __instance.Identifier.Value && d.Round == round).Sum(d => d.Amount);
            float delta = DeferredDelta(__instance.Value + reserved, __instance.ReputationAtRoundStart,
                reputationChange, __instance.GetReputationChangeMultiplier(reputationChange), maxReputationChangePerRound,
                __instance.MinReputation, __instance.MaxReputation);
            if (delta < 0)
            {
                float floor = Math.Max(__instance.MinReputation, __instance.ReputationAtRoundStart - maxReputationChangePerRound);
                var debt = file.Debts.FirstOrDefault(d => d.Reputation == __instance.Identifier.Value && d.Round == round && d.Floor == floor);
                if (debt == null) file.Debts.Add(new Debt { Reputation = __instance.Identifier.Value, Amount = delta, Round = round, Floor = floor });
                else debt.Amount += delta;
                Save();
            }
            return false;
        }
        private static void EnsureLoaded()
        {
            var current = GameMain.GameSession?.Campaign;
            if (ReferenceEquals(campaign, current)) return;
            cases.Clear(); campaign = current;
            string data = campaign?.CampaignMetadata.GetString(MetadataKey.ToIdentifier(), "");
            if (string.IsNullOrEmpty(data)) return;
            try
            {
                var root = XElement.Parse(data);
                round = (string)root.Attribute("round") ?? Guid.NewGuid().ToString("N");
                foreach (var e in root.Elements("case"))
                {
                    var file = new Case { Person = (string)e.Attribute("person"), Location = (string)e.Attribute("location"),
                        Head = (string)e.Attribute("head") ?? "", Suit = (string)e.Attribute("suit") ?? "",
                        Confirmed = (bool?)e.Attribute("confirmed") ?? false, Wanted = (bool?)e.Attribute("wanted") ?? false,
                        Observed = (bool?)e.Attribute("observed") ?? false, WasCriminal = (bool?)e.Attribute("criminal") ?? false,
                        WasOffensive = (bool?)e.Attribute("offensive") ?? false,
                        Escaped = (bool?)e.Attribute("escaped") ?? false, LastSeen = Timing.TotalTime,
                        CheckAfter = Timing.TotalTime + InvestigationDelay };
                    foreach (var debt in e.Elements("debt"))
                        file.Debts.Add(new Debt { Reputation = (string)debt.Attribute("reputation"), Amount = (float)debt.Attribute("amount"),
                            Floor = (float?)debt.Attribute("floor") ?? -100, Round = (string)debt.Attribute("round") ?? round });
                    foreach (var evidence in e.Elements("evidence"))
                        file.Evidence.Add(new Evidence { Token = (string)evidence.Attribute("token"), Cost = (float)evidence.Attribute("cost"),
                            Charged = (bool?)evidence.Attribute("charged") ?? false });
                    cases.Add(file);
                }
            }
            catch (Exception e) { LuaCsLogger.LogError("[AIC StationCrime] Invalid saved cases: " + e); }
        }
        private static void Save()
        {
            if (!Authority || campaign == null) return;
            var root = new XElement("cases", new XAttribute("version", 1), new XAttribute("round", round));
            foreach (var f in cases.Where(f => !f.Closed))
                root.Add(new XElement("case", new XAttribute("person", f.Person), new XAttribute("location", f.Location),
                    new XAttribute("head", f.Head), new XAttribute("suit", f.Suit), new XAttribute("confirmed", f.Confirmed),
                    new XAttribute("wanted", f.Wanted), new XAttribute("observed", f.Observed),
                    new XAttribute("criminal", f.WasCriminal), new XAttribute("escaped", f.Escaped),
                    new XAttribute("offensive", f.WasOffensive),
                    f.Debts.Select(d => new XElement("debt", new XAttribute("reputation", d.Reputation), new XAttribute("amount", d.Amount),
                        new XAttribute("round", d.Round), new XAttribute("floor", d.Floor))),
                    f.Evidence.Select(e => new XElement("evidence", new XAttribute("token", e.Token), new XAttribute("cost", e.Cost),
                        new XAttribute("charged", e.Charged)))));
            campaign.CampaignMetadata.SetValue(MetadataKey.ToIdentifier(), root.ToString(SaveOptions.DisableFormatting));
        }
        private static void SaveIdentity(CharacterInfo __instance, XElement __result)
        {
            if (identities.TryGetValue(__instance, out var id)) __result?.SetAttributeValue(IdentityAttribute, id.Key);
        }
        private static void LoadIdentity(CharacterInfo __instance, ContentXElement infoElement)
        {
            string key = infoElement.GetAttributeString(IdentityAttribute, "");
            if (Guid.TryParseExact(key, "N", out _)) identities.GetValue(__instance, _ => new Identity()).Key = key;
        }
        public void Initialize()
        {
            harmony = new Harmony("aic.station.crime");
            try
            {
                PatchEvents();
                harmony.Patch(AccessTools.Method(typeof(Reputation), "AddReputation"), prefix: new HarmonyMethod(GetType(), nameof(ReputationChange)));
                harmony.Patch(AccessTools.Method(typeof(CharacterInfo), "Save"), postfix: new HarmonyMethod(GetType(), nameof(SaveIdentity)));
                var ctor = AccessTools.GetDeclaredConstructors(typeof(CharacterInfo)).Single(c => c.GetParameters().FirstOrDefault()?.ParameterType == typeof(ContentXElement));
                harmony.Patch(ctor, postfix: new HarmonyMethod(GetType(), nameof(LoadIdentity)));
                harmony.Patch(AccessTools.Method(typeof(GameScreen), "Update"), postfix: new HarmonyMethod(GetType(), nameof(Think)));
                harmony.Patch(AccessTools.Method(typeof(GameSession), "EndRound"), prefix: new HarmonyMethod(GetType(), nameof(EndRound)));
            }
            catch (Exception e) { harmony.UnpatchSelf(); LuaCsLogger.LogError("[AIC StationCrime] " + e); }
        }
        private static void EndRound()
        {
            // Finalize this round's native caps against any penalties already charged normally.
            var balances = new Dictionary<string, float>();
            foreach (var debt in cases.Where(f => !f.Closed).SelectMany(f => f.Debts).Where(d => d.Round == round))
            {
                var rep = ReputationFor(debt.Reputation);
                if (rep == null) continue;
                if (!balances.TryGetValue(debt.Reputation, out float value)) value = rep.Value;
                debt.Amount = Math.Min(0, Math.Max(debt.Amount, debt.Floor - value));
                balances[debt.Reputation] = value + debt.Amount;
            }
            round = Guid.NewGuid().ToString("N");
            Save(); dragging.Clear(); observerSnapshot.Clear(); context = null; nextThink = 0;
            if (campaign == null) cases.Clear();
        }
        public void Dispose() { Save(); harmony?.UnpatchSelf(); cases.Clear(); dragging.Clear(); observerSnapshot.Clear(); context = null; campaign = null; }
        public void PreInitPatching() { }
        public void OnLoadCompleted() { }
    }
}
