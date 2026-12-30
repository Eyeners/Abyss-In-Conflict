using System;
using System.Xml.Linq;
using Barotrauma;

namespace AIC.Components
{
    internal enum StationService { Patrol, Beacon, Freight }

    // The server quotes one specific service. Only the opaque id goes back in an order.
    // Unclaimed quotes live on the board and accepted quotes travel with their ship.
    internal sealed record StationOffer(string Id, StationService Service, int Issuer, int Other,
        string Sponsor, string Partner, int Fee, int Price, string Category, string Item, int Pieces)
    {
        internal int TravelBudget { get; init; }
        internal bool CargoEscrowed { get; init; }
        internal bool FundsEscrowed { get; init; }
        internal int Payment => Fee + Price;
        internal int Start => Service == StationService.Freight ? Other : Issuer;
        internal int End => Service == StationService.Beacon ? Other : Issuer;
        internal int WorkShifts => Service == StationService.Freight ? 0 : 2;
        internal string Title => TextManager.Get("aic.fleet.hq.jobs." + Service).Value;
        internal static string FactionOf(Location site) => site?.Faction?.Prefab.Identifier.Value ?? "";

        internal static StationOffer Quote(StationService service, Location issuer, Location other, int fee,
            int price = 0, string category = "", string item = "", int pieces = 0) =>
            new(Guid.NewGuid().ToString("N"), service, issuer.LocationIndex, other?.LocationIndex ?? -1,
                FactionOf(issuer), FactionOf(other), fee, price, category, item, pieces);

        internal XElement Save()
        {
            var e = new XElement("offer", new XAttribute("id", Id), new XAttribute("service", Service),
                new XAttribute("issuer", Issuer), new XAttribute("sponsor", Sponsor), new XAttribute("fee", Fee));
            if (Other >= 0)
            {
                e.SetAttributeValue("other", Other);
                e.SetAttributeValue("partner", Partner);
            }
            if (Service == StationService.Freight)
            {
                e.SetAttributeValue("price", Price);
                e.SetAttributeValue("category", Category);
                e.SetAttributeValue("item", Item);
                e.SetAttributeValue("pieces", Pieces);
            }
            if (TravelBudget > 0) e.SetAttributeValue("travelbudget", TravelBudget);
            if (CargoEscrowed) e.SetAttributeValue("cargoescrowed", true);
            if (FundsEscrowed) e.SetAttributeValue("fundsescrowed", true);
            return e;
        }

        internal static StationOffer Read(XElement e)
        {
            if (e == null || !Guid.TryParseExact((string)e.Attribute("id"), "N", out var id) ||
                !Enum.TryParse((string)e.Attribute("service"), out StationService service) ||
                !Enum.IsDefined(typeof(StationService), service) ||
                !int.TryParse((string)e.Attribute("issuer"), out int issuer) || issuer < 0 ||
                !int.TryParse((string)e.Attribute("fee"), out int fee) || fee <= 0) return null;
            if (!int.TryParse((string)e.Attribute("other"), out int other)) other = -1;
            if (service == StationService.Patrol ? other != -1 : other < 0 || issuer == other) return null;
            int price = 0, pieces = 0;
            int travelBudget = Math.Max(0, (int?)e.Attribute("travelbudget") ?? 0);
            bool cargoEscrowed = (bool?)e.Attribute("cargoescrowed") == true;
            bool fundsEscrowed = (bool?)e.Attribute("fundsescrowed") == true;
            string category = (string)e.Attribute("category") ?? "", item = (string)e.Attribute("item") ?? "";
            if (service == StationService.Freight &&
                (!int.TryParse((string)e.Attribute("price"), out price) || price <= 0 || price > int.MaxValue - fee ||
                 !int.TryParse((string)e.Attribute("pieces"), out pieces) || pieces <= 0 ||
                 string.IsNullOrWhiteSpace(category) || string.IsNullOrWhiteSpace(item))) return null;
            if ((long)travelBudget > (long)fee + price) return null;
            return new StationOffer(id.ToString("N"), service, issuer, other, (string)e.Attribute("sponsor") ?? "",
                (string)e.Attribute("partner") ?? "", fee, price, category, item, pieces)
                { TravelBudget = travelBudget, CargoEscrowed = cargoEscrowed, FundsEscrowed = fundsEscrowed };
        }
    }
}
