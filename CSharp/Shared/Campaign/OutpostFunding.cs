using System;
using System.Linq;
using System.Reflection;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Networking;
using HarmonyLib;

namespace AIC.Components
{
    public sealed class OutpostFunding : IAssemblyPlugin
    {
        private static readonly int[] Contributions = { 100, 1000, 5000 };
        private static readonly Identifier Wealth = "wealth".ToIdentifier();
        private static MethodInfo getData, tryGetResource;
        private static PropertyInfo resourceManager, amount, maxAmount, readOnly;
        private Harmony harmony;

        public void Initialize() { }
        public void PreInitPatching() { }
        public void OnLoadCompleted()
        {
            Type station = AccessTools.TypeByName("HomeAndHarbor.PersistentOutpostData");
            if (station == null || harmony != null) return;
            Type manager = AccessTools.TypeByName("HomeAndHarbor.ResourceManager");
            Type resource = AccessTools.TypeByName("HomeAndHarbor.Resource");
            getData = AccessTools.Method(station, "GetPersistentOutpostData", new[] { typeof(Location) });
            tryGetResource = AccessTools.Method(manager, "TryGetResource");
            resourceManager = AccessTools.Property(station, "ResourceManager");
            amount = AccessTools.Property(resource, "Amount");
            maxAmount = AccessTools.Property(resource, "MaxAmount");
            readOnly = AccessTools.Property(resource, "IsReadonly");
            harmony = new Harmony("aic.outpost.funding");
            harmony.Patch(AccessTools.Constructor(typeof(ConversationAction), new[] { typeof(ScriptedEvent), typeof(ContentXElement) }),
                postfix: new HarmonyMethod(typeof(OutpostFunding), nameof(AddFundingOption)));
        }

        public void Dispose() => harmony?.UnpatchSelf();

        private static XElement Conversation(string key) => new XElement("ConversationAction",
            new XAttribute("text", key), new XAttribute("speakertag", "outpostmanager"),
            new XAttribute("targettag", "triggerer_player"), new XAttribute("eventsprite", "instructor"),
            new XAttribute("waitforinteraction", false), new XAttribute("InterruptedGotoLabel", "beginning"));

        private static void AddFundingOption(ConversationAction __instance, ScriptedEvent __0, ContentXElement __1)
        {
            if (__0?.Prefab.Identifier != "outpostmanagerconversation".ToIdentifier() ||
                __1.GetAttributeString("text", "") != "outpostmanagermenu.greeting") return;
            ContentXElement Wrap(XElement element) => new ContentXElement(__1.ContentPackage, element);
            ConversationAction.OptionActionGroup Option(string key, bool end = false) => new ConversationAction.OptionActionGroup(
                __0, Wrap(new XElement("Option", new XAttribute("text", key), new XAttribute("endconversation", end))));
            var menu = Option("aic.funding.menu");
            var prompt = new ConversationAction(__0, Wrap(Conversation("aic.funding.prompt")));
            foreach (int marks in Contributions)
            {
                var choice = Option("aic.funding.amount" + marks);
                var result = new XElement("Contribution",
                    new XElement("Success", Conversation("aic.funding.success")),
                    new XElement("Failure", Conversation("aic.funding.failure")));
                choice.Actions.Add(new Contribution(__0, Wrap(result), marks));
                prompt.Options.Add(choice);
            }
            prompt.Options.Add(Option("outpostmanagermenu.goodbye", true));
            menu.Actions.Add(prompt);
            __instance.Options.Insert(Math.Min(1, __instance.Options.Count), menu);
        }

        private sealed class Contribution : BinaryOptionAction
        {
            private readonly int marks;
            internal Contribution(ScriptedEvent parent, ContentXElement config, int marks) : base(parent, config)
            {
                this.marks = marks;
            }

            protected override bool? DetermineSuccess()
            {
                if (GameMain.NetworkMember?.IsClient == true || !Level.IsLoadedOutpost) return false;
                var campaign = GameMain.GameSession?.Campaign;
                var location = campaign?.Map?.CurrentLocation;
                if (location == null || location != Level.Loaded.StartLocation) return false;
                var actor = ParentEvent.GetTargets("triggerer_player".ToIdentifier()).OfType<Character>().FirstOrDefault();
                if (actor == null || actor.Removed || actor.IsDead) return false;
                Client payer = null;
#if SERVER
                payer = GameMain.Server?.ConnectedClients.FirstOrDefault(c => c.Character == actor);
                if (payer == null) return false;
#else
                if (actor != Character.Controlled) return false;
#endif
                var data = getData.Invoke(null, new object[] { location });
                var manager = data == null ? null : resourceManager.GetValue(data);
                object[] args = { Wealth, null };
                if (manager == null || !(bool)tryGetResource.Invoke(manager, args)) return false;
                var wealth = args[1];
                if ((bool)readOnly.GetValue(wealth) ||
                    (float)maxAmount.GetValue(wealth) - (float)amount.GetValue(wealth) < marks / (float)FleetMarkets.MarksPerWealth) return false;
                // TryPurchase invokes the DLC's local spending hook, including wealth gain, logging and replication.
                return campaign.TryPurchase(payer, marks);
            }
        }
    }
}
