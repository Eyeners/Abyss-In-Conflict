using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reflection;
using Barotrauma;
using HarmonyLib;

namespace AIC.Components
{
    internal static partial class FleetMarkets
    {
        // Snapshot only for one trade decision or signed quote. Several routes may cross the same port.
        internal sealed class PortPrices
        {
            private static readonly MethodInfo Active = AccessTools.Method(Manager, "GetActiveResourceStatusIndicators");
            private static readonly Type Indicator = AccessTools.TypeByName("HomeAndHarbor.ResourceStatusIndicator");
            private static readonly FieldInfo Modifiers = AccessTools.Field(Indicator, "PriceMultipliers");
            private static readonly Type Modifier = Modifiers.FieldType.GetGenericArguments()[0];
            private static readonly PropertyInfo Tags = AccessTools.Property(Modifier, "ItemTags");
            private static readonly PropertyInfo Factor = AccessTools.Property(Modifier, "Multiplier");
            private readonly List<(ImmutableArray<Identifier> Tags, float Factor)> effects = new();
            private readonly Dictionary<ItemPrefab, (int Buy, int Sell, bool Shortage)> quotes = new();
            private readonly Location port;
            private readonly Location.StoreInfo store;
            private readonly Identifier[] priceLists = Array.Empty<Identifier>();

            internal PortPrices(Location port)
            {
                this.port = port;
                if (port == null || !port.HasOutpost()) return;
                // Prefer the main merchant over a clinic, faction quartermaster or secondary trader.
                var primary = ("merchant" + port.Type.Identifier.Value).ToIdentifier();
                var general = "merchantoutpost".ToIdentifier();
                var ids = port.Stores is { Count: > 0 } ? port.Stores.Keys.AsEnumerable() : port.StoreIdentifiers;
                int Rank(Identifier id)
                {
                    var aliases = Location.StoreInfo.ParseStoreIdentifiers(id);
                    if (aliases.Contains(primary)) return 0;
                    if (aliases.Contains(general) || id.Value.StartsWith("merchantoutpost", StringComparison.OrdinalIgnoreCase)) return 1;
                    return 2;
                }
                var storeId = ids.OrderBy(Rank).ThenBy(id => id.Value, StringComparer.Ordinal).DefaultIfEmpty(primary).First();
                priceLists = Location.StoreInfo.ParseStoreIdentifiers(storeId);
                port.Stores?.TryGetValue(storeId, out store);
                if (GetStation.Invoke(null, new object[] { port }) is not object station ||
                    Resources.GetValue(station) is not object manager) return;
                foreach (var indicator in (IEnumerable)Active.Invoke(manager, null))
                    foreach (var entry in (IEnumerable)Modifiers.GetValue(indicator))
                        effects.Add(((ImmutableArray<Identifier>)Tags.GetValue(entry), (float)Factor.GetValue(entry)));
            }

            private (int Buy, int Sell, bool Shortage) Quote(ItemPrefab item)
            {
                if (quotes.TryGetValue(item, out var quote)) return quote;
                var info = store != null ? item.GetPriceInfo(store) : priceLists.Select(id => item.StorePrices?.GetValueOrDefault(id))
                    .FirstOrDefault(p => p != null) ?? item.DefaultPrice;
                double standard = info?.Price ?? 0;
                bool shortage = false;
                foreach (var effect in effects)
                    if (item.Tags.Overlaps(effect.Tags))
                    {
                        standard *= effect.Factor;
                        shortage |= effect.Factor > 1f;
                    }

                double ask = standard, bid = standard;
                if (store?.DailySpecials.Contains(item) == true) ask *= port.DailySpecialPriceModifier;
                if (store?.RequestedGoods.Contains(item) == true)
                {
                    ask *= port.RequestGoodBuyPriceModifier;
                    bid *= port.RequestGoodSellPriceModifier;
                    shortage = true;
                }
                // A discounted item can be sold back to this captain, at most at its current ask.
                quote = (RoundedPrice(ask), RoundedPrice(Math.Min(ask, bid)), shortage);
                quotes.Add(item, quote);
                return quote;
            }

            internal int BasePrice(ItemPrefab item, bool customerBuys) =>
                customerBuys ? Quote(item).Buy : Quote(item).Sell;

            internal bool InDemand(ItemPrefab item) => Quote(item).Shortage;
        }

        private static int RoundedPrice(double value) => value > 0
            ? (int)Math.Clamp(Math.Round(value), 1, int.MaxValue) : 0;

        internal static int Price(int basePrice, int stock, bool customerBuys)
        {
            double marginalStock = customerBuys ? stock : (double)stock + 1;
            double scarcity = Math.Clamp(1.60 - .12 * marginalStock, .55, 1.60);
            return RoundedPrice(basePrice * scarcity * (customerBuys ? 1.04 : .90));
        }
    }
}
