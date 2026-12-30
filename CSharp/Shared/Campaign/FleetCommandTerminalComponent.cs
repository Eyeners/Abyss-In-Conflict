namespace Barotrauma.Items.Components
{
    public sealed class FleetCommandTerminalComponent : ItemComponent
    {
        public FleetCommandTerminalComponent(Item item, ContentXElement element) : base(item, element) { }

        public override bool Select(Character character)
        {
#if CLIENT
            var port = AIC.Components.RelayCampaign.Map?.CurrentLocation;
            if (character == Character.Controlled && Item.Submarine == Level.Loaded?.StartOutpost &&
                AIC.Components.FleetHeadquarters.Accessible(port))
                AIC.Components.FleetHeadquartersUI.Open(port);
#endif
            return false;
        }
    }
}
