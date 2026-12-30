using System;
using System.Linq;
using System.Xml.Linq;
using Barotrauma;
using HarmonyLib;

namespace AIC.Components
{
    internal static class FleetWarehouseDialog
    {
        internal static void Install(Harmony harmony)
        {
            harmony.Patch(AccessTools.Constructor(typeof(ConversationAction), new[] { typeof(ScriptedEvent), typeof(ContentXElement) }),
                postfix: new HarmonyMethod(typeof(FleetWarehouseDialog), nameof(AddOption)));
#if CLIENT
            FleetWarehouseUI.Install(harmony);
#endif
        }

        private static void AddOption(ConversationAction __instance, ScriptedEvent __0, ContentXElement __1)
        {
            if (__0?.Prefab.Identifier != "outpostmanagerconversation".ToIdentifier() ||
                __1.GetAttributeString("text", "") != "outpostmanagermenu.greeting") return;
            var config = new ContentXElement(__1.ContentPackage, new XElement("Option",
                new XAttribute("text", "aic.warehouse.open"), new XAttribute("endconversation", true)));
            var option = new ConversationAction.OptionActionGroup(__0, config);
            option.Actions.Add(new OpenWarehouse(__0, config, __instance));
            __instance.Options.Insert(Math.Min(2, __instance.Options.Count), option);
        }

        private sealed class OpenWarehouse : EventAction
        {
            private readonly ConversationAction greeting;
            private bool finished;

            internal OpenWarehouse(ScriptedEvent parent, ContentXElement config, ConversationAction greeting) : base(parent, config)
            {
                this.greeting = greeting;
            }

            public override bool IsFinished(ref string goToLabel) => finished;
            public override void Reset(bool shouldEndConversations = true) => finished = false;

            public override void Update(float deltaTime)
            {
                if (finished) return;
                finished = true;
                if (GameMain.NetworkMember?.IsClient == true) return;
                var actor = ParentEvent.GetTargets("triggerer_player".ToIdentifier()).OfType<Character>().FirstOrDefault();
                var manager = greeting.Speaker ?? ParentEvent.GetTargets(greeting.SpeakerTag).OfType<Character>().FirstOrDefault();
                if (actor != null && manager != null) FleetWarehouse.Request(actor, manager);
            }
        }
    }
}
