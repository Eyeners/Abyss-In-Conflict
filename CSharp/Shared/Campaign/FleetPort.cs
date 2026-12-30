using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Networking;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    internal static partial class FleetPort
    {
        private static readonly Dictionary<string,List<Character>> visitors = new();
        private static readonly Dictionary<string,Character> captains = new();
        private const string Request = "aic.fleet.captain.request.v2", Reply = "aic.fleet.captain.result.v2";
        private static Level level;
        private static float timer;
        private static bool enabled;
        private static LocalizedString T(string key) => TextManager.Get("aic.fleet.shop." + key);

        internal static void Install(Harmony harmony)
        {
            enabled = true;
            harmony.Patch(AccessTools.Method(typeof(Map), nameof(Map.ProgressWorld),new[]{typeof(CampaignMode),typeof(Location),typeof(IReadOnlyCollection<Mission>)}),
                prefix: new HarmonyMethod(typeof(FleetMarkets),nameof(FleetMarkets.BeforeWorldStep)));
            harmony.Patch(AccessTools.Method(typeof(GameSession), nameof(GameSession.Update), new[]{typeof(float)}),
                postfix: new HarmonyMethod(typeof(FleetPort),nameof(Update)));
#if SERVER
            LuaCsSetup.Instance.Networking.Receive(Request,(IReadMessage msg, Client sender) =>
            {
                if (!enabled || sender?.InGame != true || sender.Character == null || msg.LengthBytes > 512 ||
                    msg.ReadString() != RelayCampaign.Map?.Seed) return;
                var ship = FleetCampaign.Find(msg.ReadString());
                ushort entity = msg.ReadUInt16();
                bool buy = msg.ReadBoolean();
                var id = msg.ReadString().ToIdentifier();
                int price = msg.ReadInt32();
                ushort sold = msg.ReadUInt16();
                if (!CanTrade(ship,entity,sender.Character)) return;
                FleetWrecks.Unpack(ship);
                string result = id.IsEmpty ? "" : Trade(ship,entity,sender.Character,sender,buy,id,price,sold);
                var answer = LuaCsSetup.Instance.Networking.Start(Reply);
                answer.WriteString(RelayCampaign.Map.Seed);
                answer.WriteString(ship.Id);
                answer.WriteString(result);
                answer.WriteInt32(ship.Wallet);
                answer.WriteUInt16((ushort)ship.Cargo.Count);
                foreach (var lot in ship.Cargo)
                {
                    answer.WriteString(lot.Key);
                    answer.WriteInt32(lot.Value);
                }
                LuaCsSetup.Instance.Networking.Send(answer,sender.Connection);
            });
#else
            LuaCsSetup.Instance.Networking.Receive(Reply,(IReadMessage msg) =>
            {
                if (!enabled || msg.ReadString() != RelayCampaign.Map?.Seed) return;
                string ship = msg.ReadString(), result = msg.ReadString();
                if (openId != ship || FleetCampaign.Find(ship) is not FleetRecord record) return;
                record.Wallet = msg.ReadInt32();
                int count = msg.ReadUInt16();
                record.Cargo.Clear();
                for (int i = 0; i < count; i++) record.Cargo[msg.ReadString()] = msg.ReadInt32();
                Show(record,result);
            });
#endif
        }

        internal static void Dispose()
        {
            enabled = false;
            foreach (var group in visitors.Values) RemoveVisitors(group);
            foreach (var captain in captains.Values)
                if (captain != null && !captain.Removed) captain.SetCustomInteract(null,"");
            visitors.Clear();
            captains.Clear();
            level = null;
#if CLIENT
            CloseShop();
#endif
        }

        private static void Update(GameSession __instance, float __0)
        {
            if (!enabled || !__instance.IsRunning || (__instance.Campaign?.Map == null) || (timer -= __0) > 0f) return;
            timer = .5f;
            if (level != Level.Loaded)
            {
                visitors.Clear();
                foreach (var stale in captains.Where(entry=>entry.Value.Removed ||
                    FleetCampaign.Find(entry.Key)?.CaptainEntity != entry.Value.ID).Select(entry=>entry.Key).ToArray()) captains.Remove(stale);
                if (GameMain.NetworkMember?.IsClient != true)
                {
                    foreach (var record in FleetCampaign.Ships.Where(s=>s.CaptainEntity!=0 && !captains.ContainsKey(s.Id)))
                    {
                        record.CaptainEntity = 0;
                        FleetCampaign.Changed();
                    }
                }
                level = Level.Loaded;
#if CLIENT
                CloseShop();
#endif
            }
            if (level == null) return;
#if CLIENT
            if (openId != null && (FleetCampaign.Find(openId) is not FleetRecord open ||
                !CanTrade(open,open.CaptainEntity,Character.Controlled))) CloseShop();
            if (GameMain.Client != null)
            {
                foreach (var record in FleetCampaign.Ships)
                {
                    Character actor = record.CaptainEntity == 0 ? null : Entity.FindEntityByID(record.CaptainEntity) as Character;
                    if (captains.TryGetValue(record.Id,out var last) && last != actor)
                    {
                        if (!last.Removed) last.SetCustomInteract(null,"");
                        captains.Remove(record.Id);
                    }
                    if (actor != null && !captains.ContainsKey(record.Id)) Bind(record.Id,actor);
                }
                return;
            }
#endif
            if (!Level.IsLoadedOutpost || level.StartOutpost == null || Entity.Spawner == null) return;
            var present = FleetCampaign.Ships.Where(r => r.Port == level.StartLocation?.LocationIndex).ToList();
            foreach (var id in visitors.Keys.Where(id=>present.All(s=>s.Id != id)).ToArray())
            {
                RemoveVisitors(visitors[id]);
                visitors.Remove(id);
                captains.Remove(id);
                var ship = FleetCampaign.Find(id);
                if (ship != null) ship.CaptainEntity = 0;
                FleetCampaign.Changed();
            }
            foreach (var ship in present)
            {
                if (visitors.ContainsKey(ship.Id)) continue;
                var point = WayPoint.GetRandom(SpawnType.Human,null,level.StartOutpost);
                if (point?.CurrentHull == null) continue;
                var group = new List<Character>();
                visitors.Add(ship.Id,group);
                var shoreCrew = FleetPersonnel.Survivors(ship).Take(2).ToArray();
                foreach (var role in shoreCrew)
                {
                    var human = NPCSet.Get("freelancecrewnpcs".ToIdentifier(),role.ToIdentifier());
                    if (human == null) continue;
                    var info = human.CreateCharacterInfo(Rand.RandSync.Unsynced);
                    info.TeamID = CharacterTeamType.FriendlyNPC;
                    if (role == "freelancecaptain") info.Rename(ship.Captain);
                    var person = Character.Create(info.SpeciesName,point.WorldPosition,ToolBox.RandomSeed(8),info,spawnInitialItems:false);
                    person.HumanPrefab = human;
                    human.InitializeCharacter(person,point);
                    human.GiveItems(person,level.StartOutpost,point);
                    group.Add(person);
                    FleetPersonnel.Track(ship,person);
                    if (role == shoreCrew[0]) RegisterCaptain(ship,person);
                }
            }
        }

        private static void RemoveVisitors(List<Character> group)
        {
            if (GameMain.NetworkMember?.IsClient == true || Entity.Spawner == null) return;
            foreach (var person in group)
            {
                if (person.Removed || person.IsDead) continue;
                foreach (var item in person.Inventory.AllItems.ToArray()) Entity.Spawner.AddItemToRemoveQueue(item);
                Entity.Spawner.AddEntityToRemoveQueue(person);
            }
        }

        internal static void RegisterCaptain(FleetRecord ship, Character captain)
        {
            if (ship == null || captain == null || GameMain.NetworkMember?.IsClient == true) return;
            Bind(ship.Id,captain);
            ship.CaptainEntity = captain.ID;
            FleetCampaign.Changed();
        }

        private static void Bind(string id, Character captain)
        {
            captains[id] = captain;
            captain.SetCustomInteract((npc,buyer) =>
            {
#if CLIENT
                if (buyer == Character.Controlled && FleetCampaign.Find(id) is FleetRecord ship &&
                    CanTrade(ship, npc.ID, buyer)) OpenShop(ship);
#endif
            },T("interact"));
        }

        private static bool CanTrade(FleetRecord ship, ushort entity, Character buyer) =>
            ship != null && ship.CaptainEntity == entity && captains.TryGetValue(ship.Id,out var captain) &&
            !captain.Removed && captain.ID == entity && !captain.IsIncapacitated && buyer != null && buyer.CanInteract &&
            !buyer.IsIncapacitated && Vector2.DistanceSquared(buyer.WorldPosition,captain.WorldPosition) <= 200f * 200f &&
            buyer.CanInteractWith(captain);

        private static bool Saleable(Item item) => item != null && !item.Removed && !item.StolenDuringRound &&
            (!item.SpawnedInCurrentOutpost || item.AllowSellingIfSpawnedInCurrentOutpost) &&
            item.ConditionPercentage >= 99.99f && item.Quality == 0 && item.OwnInventory == null &&
            item.Prefab.CanBeSold && Entity.Spawner?.IsInRemoveQueue(item) != true &&
            item.GetComponent<Barotrauma.Items.Components.IdCard>() == null;

        private static string Trade(FleetRecord ship, ushort entity, Character actor, Client player, bool buy,
            Identifier item, int quote, ushort instance)
        {
            if (!CanTrade(ship,entity,actor) || Entity.Spawner == null ||
                !ItemPrefab.Prefabs.TryGet(item,out var prefab)) return "unavailable";
            int stock = ship.Cargo.GetValueOrDefault(item.Value);
            int basePrice = new FleetMarkets.PortPrices(Level.Loaded?.StartLocation).BasePrice(prefab, buy);
            int price = FleetMarkets.Price(basePrice, stock, buy);
            if (price <= 0 || price != quote) return "changed";
            var wallet = GameMain.GameSession.Campaign.GetWallet(player);
            if (buy)
            {
                if (stock < 1 || ship.Wallet > int.MaxValue-price) return "changed";
                if (!wallet.TryDeduct(price)) return "funds";
                if (stock == 1) ship.Cargo.Remove(item.Value); else ship.Cargo[item.Value] = stock-1;
                ship.Wallet += price;
                Entity.Spawner.AddItemToSpawnQueue(prefab,actor.Inventory,spawnIfInventoryFull:true);
            }
            else
            {
                if (ship.Wallet < price || ship.Occupied >= ship.Capacity ||
                    wallet.Balance > FleetMarkets.WalletLimit - price) return "full";
                var offered = Entity.FindEntityByID(instance) as Item;
                if (!Saleable(offered) || offered.Prefab != prefab || offered.ParentInventory != actor.Inventory) return "changed";
                Entity.Spawner.AddItemToRemoveQueue(offered);
                ship.Cargo[item.Value] = stock+1;
                ship.Wallet -= price;
                wallet.Give(price);
            }
            FleetCampaign.Changed();
            return "done";
        }
    }
}
