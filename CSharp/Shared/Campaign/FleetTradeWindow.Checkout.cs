#if CLIENT
using System.Collections.Generic;
using System.Linq;
using Barotrauma;

namespace AIC.Components
{
    internal sealed partial class FleetTradeWindow
    {
        private GUIMessageBox checkout;

        private void ConfirmCheckout(IReadOnlyList<FleetTradeLine> lines)
        {
            if (current != this || waiting || dialog.Closed || lines.Count == 0 || checkout is { Closed: false }) return;
            var order = lines.ToArray();
            bool buying = Buying;
            bool immediate = buying && CampaignMode.AllowImmediateItemDelivery();
            var options = new List<(LocalizedString Label, FleetDelivery? Delivery)>();
            LocalizedString header, message;
            if (buying)
            {
                bool warehouse = canStation && (order.All(FleetTradeDelivery.WarehouseCommodity) ||
                    FleetTradeDelivery.OutpostWarehouse(Level.Loaded?.StartOutpost) != null);
                header = TextManager.Get("newsupplies");
                message = warehouse || !immediate
                    ? TextManager.Get("aic.fleet.shop.deliverychoice") : TextManager.Get("suppliespurchased.deliverymethod");
                if (immediate)
                    options.Add((TextManager.Get("suppliespurchased.deliverymethod.deliverimmediately"), FleetDelivery.Immediate));
                options.Add((TextManager.Get("suppliespurchased.deliverymethod.delivertosub"), FleetDelivery.Submarine));
                if (warehouse)
                    options.Add((TextManager.Get("aic.fleet.shop.delivertooutpost"), FleetDelivery.Outpost));
            }
            else
            {
                header = TextManager.Get("FireWarningHeader");
                message = TextManager.Get("CampaignStore.SellWarningText");
                options.Add((TextManager.Get("yes"), FleetDelivery.Submarine));
                options.Add((TextManager.Get("no"), null));
            }

            var prompt = checkout = new GUIMessageBox(header, message, options.Select(o => o.Label).ToArray());
            for (int i = 0; i < options.Count; i++)
            {
                FleetDelivery? delivery = options[i].Delivery;
                var button = prompt.Buttons[i];
                if (!buying && delivery.HasValue) button.ClickSound = GUISoundType.ConfirmTransaction;
                button.OnClicked = (_, _) =>
                {
                    if (checkout != prompt || current != this || dialog.Closed || prompt.Closed || waiting) return false;
                    CancelCheckout();
                    if (delivery.HasValue) SendOrder(delivery.Value, order);
                    return true;
                };
            }
        }

        private bool CancelVisibleCheckout()
        {
            if (checkout == null || GUIMessageBox.VisibleBox != checkout) return false;
            CancelCheckout();
            return true;
        }

        private void CancelCheckout()
        {
            var prompt = checkout;
            checkout = null;
            if (prompt is { Closed: false }) prompt.Close();
        }
    }
}
#endif
