using System;
using System.Collections.Generic;
using System.Globalization;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;

namespace AIC.Components
{
    internal static partial class FleetWarehouse
    {
        private const string CraftingRequest = "aic.warehouse.fabricator.query.1";
        private const string CraftingReply = "aic.warehouse.fabricator.stock.1";
#if SERVER
        private static readonly Dictionary<Client,double> craftingQueries = new();
        private static void ResetCraftingNetwork() => craftingQueries.Clear();

        private static void InstallCraftingNetwork() =>
            LuaCsSetup.Instance.Networking.Receive(CraftingRequest, (IReadMessage msg, Client sender) =>
            {
                if (!enabled || sender?.InGame != true || msg.LengthBytes > 1024 ||
                    Entity.FindEntityByID(msg.ReadUInt16()) is not Item machine || machine.GetComponent<Fabricator>() is not { } fab ||
                    !MayUseMaterials(fab, sender.Character) ||
                    Level.Loaded.LevelData.Seed != msg.ReadString()) return;
                int serial = msg.ReadInt32();
                if (craftingQueries.TryGetValue(sender, out double last) && Timing.TotalTime - last < 1) return;
                craftingQueries[sender] = Timing.TotalTime;
                var port = Level.Loaded.StartLocation;
                var rows = new Dictionary<Identifier,int>();
                // Recipes only inspect prefab and condition. Keep per-item save XML on the server.
                nativeRefresh.Invoke(fab, null);
                var nearby = (Dictionary<Identifier,List<Item>>)ingredientsField.GetValue(fab);
                foreach (var lots in ReadIngredientStock(port, sender.Character, nearby, includeStationBoxes:true).Values)
                    foreach (var lot in lots)
                    {
                        var key = (lot.Goods.Identifier.Value + "/" +
                            BitConverter.SingleToInt32Bits(lot.Condition).ToString("x8", CultureInfo.InvariantCulture)).ToIdentifier();
                        rows[key] = rows.GetValueOrDefault(key) + lot.Count;
                    }
                SendRows(sender, CraftingReply, rows, answer =>
                {
                    answer.WriteUInt16(fab.Item.ID);
                    answer.WriteString(Level.Loaded.LevelData.Seed);
                    answer.WriteInt32(serial);
                });
            });
#else
        private static int craftingSerial;
        private static Dictionary<Identifier,int>[] craftingPages;
        private static void ResetCraftingNetwork() { craftingPages = null; craftingSerial++; }

        private static void RequestCraftingStock(Fabricator fab)
        {
            // Reuse the snapshot across nearby fabricators at the same port.
            nextCraftingStock = Timing.TotalTime + 3;
            craftingPages = null;
            var msg = LuaCsSetup.Instance.Networking.Start(CraftingRequest);
            msg.WriteUInt16(fab.Item.ID);
            msg.WriteString(Level.Loaded.LevelData.Seed);
            msg.WriteInt32(++craftingSerial);
            LuaCsSetup.Instance.Networking.Send(msg);
        }

        private static void InstallCraftingNetwork() =>
            LuaCsSetup.Instance.Networking.Receive(CraftingReply, (IReadMessage msg) =>
            {
                if (!enabled || craftingLevel == null || craftingLevel != Level.Loaded ||
                    msg.ReadUInt16() != stockMachine?.Item.ID || !MayUseMaterials(stockMachine, Character.Controlled) ||
                    msg.ReadString() != craftingLevel.LevelData.Seed || msg.ReadInt32() != craftingSerial ||
                    !ReadRows(msg, ref craftingPages, out var rows)) return;
                craftingSerial++;
                var stock = new Dictionary<Identifier,List<IngredientLot>>();
                foreach (var (key, count) in rows)
                {
                    string text = key.Value;
                    int sep = text.LastIndexOf('/');
                    if (count <= 0 || sep < 1 || !int.TryParse(text.AsSpan(sep + 1), NumberStyles.HexNumber,
                        CultureInfo.InvariantCulture, out int bits)) continue;
                    var id = text.Substring(0, sep).ToIdentifier();
                    if (!ItemPrefab.Prefabs.TryGet(id, out var goods)) continue;
                    if (!stock.TryGetValue(id, out var lots)) stock.Add(id, lots = new());
                    lots.Add(new IngredientLot(goods, BitConverter.Int32BitsToSingle(bits), count, null));
                }
                craftingStock = stock;
                craftingRecipes.Clear();
            });
#endif
    }
}
