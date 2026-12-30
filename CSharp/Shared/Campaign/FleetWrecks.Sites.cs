using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using HarmonyLib;

namespace AIC.Components
{
    internal static partial class FleetWrecks
    {
        private sealed class Site
        {
            internal FleetWreck Record;
            internal Submarine Hull;
            internal readonly List<Item> Spawned = new();
            internal readonly Dictionary<string,int> Reserved = new();
        }
        private sealed record Drop(ItemPrefab Prefab, float Weight, int Price);
        private sealed record TemplateContainers(HashSet<Identifier> Tags, int Count);
        private static readonly List<Site> sites = new();
        private static readonly HashSet<Submarine> registeredLosses = new();
        private static readonly Dictionary<(string, float), List<Drop>> drops = new();
        private static readonly Dictionary<string, TemplateContainers> templates = new();
        private static WreckFile[] files;
        private static Level siteLevel;
        private delegate Submarine SpawnWreck(Level level, string name, ContentFile file, SubmarineType type,
            LevelData.ThalamusSpawn thalamus, bool inMiddle);
        private static readonly SpawnWreck SpawnHull = AccessTools.Method(typeof(Level), "SpawnSubOnPath").CreateDelegate<SpawnWreck>();
        private static readonly Func<Mission,Submarine,bool> Incapacitated = AccessTools.Method(typeof(Mission),
            "IsSubmarineIncapacitated").CreateDelegate<Func<Mission,Submarine,bool>>();
        private static bool IsAtSite(FleetWreck w) => sites.Any(s => s.Record == w && !s.Hull.Removed);
        internal static Submarine SiteHull(string id) => sites.Find(s => s.Record.Id == id && !s.Hull.Removed)?.Hull;
        private static IEnumerable<WreckFile> Files => files ??= ContentPackageManager.EnabledPackages.All
            .SelectMany(p => p.GetFiles<WreckFile>()).OrderBy(f => f.UintIdentifier).ToArray();
        private static string FileName(BaseSubFile file) => Path.GetFileNameWithoutExtension(file.Path.Value);
        private static string ModelKey(string text)
        {
            string name = Path.GetFileName(text ?? "").ToLowerInvariant();
            if (name.EndsWith(".sub", StringComparison.Ordinal)) name = name[..^4];
            name = name.Replace("wrecked","").Replace("wreck","").Replace("_npc","").Replace("npc_","");
            if (name.EndsWith("pirate", StringComparison.Ordinal)) name = name[..^6];
            return string.Concat(name.Where(char.IsLetterOrDigit));
        }
        private static WreckFile MatchingWreck(string model, BaseSubFile original)
        {
            string key = ModelKey(model);
            return key.Length == 0 ? null : Files.FirstOrDefault(f => ModelKey(FileName(f)) == key &&
                (original == null || f.ContentPackage == original.ContentPackage));
        }
        private static string SelectTemplate(WreckFile matching)
        {
            var file = matching ?? Files.FirstOrDefault(f => FileName(f).Equals("Dugong_Wrecked", StringComparison.OrdinalIgnoreCase))
                ?? Files.FirstOrDefault();
            return file == null ? "" : FileName(file);
        }

        private static TemplateContainers Containers(string name)
        {
            if (templates.TryGetValue(name, out var cached)) return cached;
            var tags = new HashSet<Identifier>();
            int count = 0;
            var file = Files.FirstOrDefault(f => FileName(f) == name);
            var doc = file == null ? null : SubmarineInfo.OpenFile(file.Path.Value);
            foreach (var item in doc?.Root?.Elements("Item") ?? Enumerable.Empty<XElement>())
            {
                if (item.Element("ItemContainer") == null || item.GetAttributeBool("noninteractable", false)) continue;
                IEnumerable<Identifier> all = item.GetAttributeIdentifierArray("tags", Array.Empty<Identifier>());
                if (ItemPrefab.Prefabs.TryGet(item.GetAttributeIdentifier("identifier", Identifier.Empty), out var prefab))
                    all = all.Concat(prefab.Tags);
                var relevant = all.Where(tag => tag.Value.StartsWith("wreck", StringComparison.Ordinal)).ToArray();
                if (relevant.Length == 0) continue;
                count++;
                tags.UnionWith(relevant);
            }
            return templates[name] = new TemplateContainers(tags, count);
        }

        private static List<Drop> Pool(FleetWreck w)
        {
            var level = RelayCampaign.Map?.Connections.FirstOrDefault(c => c.LevelData?.Seed == w.Route)?.LevelData;
            float difficulty = level?.Difficulty ?? 0f;
            if (drops.TryGetValue((w.Template, difficulty), out var pool)) return pool;
            var tags = Containers(w.Template).Tags;
            pool = new List<Drop>();
            foreach (var prefab in ItemPrefab.Prefabs.OrderBy(p => p.UintIdentifier))
            {
                float weight = 0f;
                foreach (var rule in prefab.PreferredContainers)
                {
                    if (rule.SpawnProbability <= 0 || rule.NotCampaign || difficulty < rule.MinLevelDifficulty ||
                        difficulty > rule.MaxLevelDifficulty || !(rule.Primary.Overlaps(tags) || rule.Secondary.Overlaps(tags))) continue;
                    weight += rule.SpawnProbability * Math.Max(1, Math.Max(rule.Amount, (rule.MinAmount + rule.MaxAmount) * .5f));
                }
                if (weight > 0) pool.Add(new Drop(prefab, weight, UnitCost(prefab.Identifier.Value)));
            }
            return drops[(w.Template, difficulty)] = pool;
        }

        private static int Draw(FleetWreck w, int budget, int limit, IDictionary<string,int> target)
        {
            if (budget <= 0 || limit <= 0 || w.Points <= 0) return 0;
            var pool = Pool(w);
            int spent = 0;
            while (limit-- > 0)
            {
                int available = Math.Min(w.Points, budget - spent);
                double total = pool.Where(p => p.Price <= available).Sum(p => (double)p.Weight);
                if (total <= 0) break;
                var random = new Random(unchecked(ToolBox.StringToInt(w.Id) + w.Draws++ * 3571));
                double selection = random.NextDouble() * total;
                var chosen = pool.First(p => p.Price <= available && (selection -= p.Weight) <= 0);
                string id = chosen.Prefab.Identifier.Value;
                target.TryGetValue(id, out int amount);
                target[id] = amount + 1;
                spent += chosen.Price;
                w.Points -= chosen.Price;
            }
            return spent;
        }

        internal static void Install(Harmony harmony)
        {
            Dispose();
            // Generate calls CreateBeaconStation after vanilla wrecks even on lanes without a beacon.
            // Give the station first choice of the remaining safe waypoints.
            harmony.Patch(AccessTools.Method(typeof(Level), "CreateBeaconStation"),
                postfix: new HarmonyMethod(typeof(FleetWrecks), nameof(PlaceWrecks)));
            harmony.Patch(AccessTools.Method(typeof(GameSession), nameof(GameSession.StartRound), new[]{typeof(LevelData),typeof(bool)}),
                postfix: new HarmonyMethod(typeof(FleetWrecks), nameof(FillWrecks)));
            harmony.Patch(AccessTools.Method(typeof(GameSession), nameof(GameSession.EndRound)),
                prefix: new HarmonyMethod(typeof(FleetWrecks), nameof(Leave)));
            harmony.Patch(AccessTools.Method(typeof(GameSession), nameof(GameSession.EndMissions)),
                prefix: new HarmonyMethod(typeof(FleetWrecks), nameof(RecordLosses)));
            InstallGathering(harmony);
        }

        internal static void Dispose()
        {
            sites.Clear();
            registeredLosses.Clear();
            drops.Clear();
            templates.Clear();
            files = null;
            siteLevel = null;
        }

        private static void PlaceWrecks(Level __instance)
        {
            siteLevel = __instance;
            sites.Clear();
            registeredLosses.Clear();
            var map = RelayCampaign.Map;
            if (map == null || __instance.Type != LevelData.LevelType.LocationConnection) return;
            var beacon = __instance.BeaconStation;
            // SpawnSubOnPath tests distance against Level.Wrecks, not BeaconStation.
            // Reserve its location only while the native placement routine is looking for sites.
            var wrecks = __instance.Wrecks;
            if (wrecks == null) return;
            bool reserve = beacon != null && !wrecks.Contains(beacon);
            if (reserve) wrecks.Add(beacon);
            try { PlaceSites(__instance, map); }
            finally { if (reserve) wrecks.Remove(beacon); }
        }

        private static void PlaceSites(Level level, Map map)
        {
            foreach (var w in Records(map).Where(w => w.Route == level.LevelData.Seed)
                         .OrderBy(w => w.Id, StringComparer.Ordinal))
            {
                // Older sites recorded only a wreck template. Keep their established hull and loot.
                BaseSubFile file = null;
                if (w.HullModelKey != null && FleetModels.FileFor(w.Model, w.HullModelKey) is BaseSubFile original)
                    file = MatchingWreck(w.Model, original) ?? original;
                file ??= Files.FirstOrDefault(f => FileName(f).Equals(w.Template, StringComparison.OrdinalIgnoreCase));
                if (file == null) continue;
                var hull = SpawnHull(level, FileName(file), file, SubmarineType.Wreck, LevelData.ThalamusSpawn.Disabled, false);
                if (hull == null)
                {
                    // No Site means FillWrecks will not consume or roll the stored loot.
                    DebugConsole.AddWarning($"[AIC] No safe site for {w.Id}. Wreck retained for a later visit.");
                    continue;
                }
                hull.SetCrushDepth(hull.RealWorldDepth + 1000f);
                hull.Info.InitialSuppliesSpawned = true;
                foreach (var item in hull.GetItems(false))
                    foreach (var container in item.GetComponents<ItemContainer>())
                    {
                        container.AutoFill = false;
                        container.SpawnWithId = "";
                    }
                sites.Add(new Site { Record = w, Hull = hull });
            }
        }

        private static void FillWrecks()
        {
            if (Client || Entity.Spawner == null || siteLevel != Level.Loaded) return;
            foreach (var site in sites)
            {
                var w = site.Record;
                var items = site.Hull.GetItems(false);
                var cabinets = items.Where(i => i.OwnInventory != null && !i.NonInteractable &&
                    i.GetTags().Any(tag => Containers(w.Template).Tags.Contains(tag))).OrderBy(i => i.ID).ToArray();
                // Authored portable loot and supplies must not respawn on every visit.
                foreach (var item in items.Where(i => i.GetComponent<Pickable>() is { IsAttached: false } &&
                    i.GetComponent<Wire>() == null && !i.NonInteractable))
                    Entity.Spawner.AddItemToRemoveQueue(item);
                Draw(w, w.Points, int.MaxValue, w.Cargo);
                foreach (var pair in w.Cargo.ToArray())
                {
                    if (!ItemPrefab.Prefabs.TryGet(pair.Key.ToIdentifier(), out var prefab)) continue;
                    var preferred = cabinets.Where(c => prefab.PreferredContainers.Any(p =>
                        c.HasIdentifierOrTags(p.Primary) || c.HasIdentifierOrTags(p.Secondary))).ToArray();
                    var floor = site.Hull.GetHulls(false).FirstOrDefault()?.Position ?? Microsoft.Xna.Framework.Vector2.Zero;
                    for (int i = 0; i < pair.Value; i++)
                    {
                        site.Reserved[pair.Key] = site.Reserved.GetValueOrDefault(pair.Key) + 1;
                        void Spawned(Item item)
                        {
                            if (item == null) return;
                            item.AllowStealing = true;
                            site.Spawned.Add(item);
                            var cabinet = preferred.FirstOrDefault(c => c.OwnInventory.HowManyCanBePut(prefab) > 0) ??
                                cabinets.FirstOrDefault(c => c.OwnInventory.HowManyCanBePut(prefab) > 0);
                            cabinet?.OwnInventory.TryPutItem(item, null);
                        }
                        Entity.Spawner.AddItemToSpawnQueue(prefab, floor, site.Hull, onSpawned: Spawned);
                    }
                }
            }
        }

        private static void CaptureLoot()
        {
            if (Level.Loaded != siteLevel || siteLevel == null || Client) return;
            foreach (var site in sites)
            {
                if (site.Hull.Removed) continue;
                foreach (var group in site.Spawned.GroupBy(i => i.Prefab.Identifier.Value))
                {
                    int missing = group.Count(i => !AvailableAtSite(i, site));
                    // Include queued and unspawnable units. Repeated saves never subtract the same item twice.
                    int left = site.Reserved[group.Key] - missing;
                    if (left <= 0) site.Record.Cargo.Remove(group.Key);
                    else site.Record.Cargo[group.Key] = left;
                }
            }
        }

        private static bool AvailableAtSite(Item i, Site site) => !i.Removed && Entity.Spawner?.IsInRemoveQueue(i) != true &&
            i.Condition > 0f && i.Submarine == site.Hull && i.GetRootInventoryOwner() is not Character;

        // If the player is aboard, recover only the same physical stock they could still pick up.
        private static void LiftAtSite(FleetRecord ship, Site site, int budget, int slots)
        {
            if (Entity.Spawner == null) return;
            foreach (var item in site.Spawned)
            {
                if (slots <= 0 || budget < 2) break;
                if (!AvailableAtSite(item, site) || item.OwnInventory?.AllItems.Any() == true) continue;
                string id = item.Prefab.Identifier.Value;
                int cost = UnitCost(id);
                if (cost > budget) continue;
                Entity.Spawner.AddItemToRemoveQueue(item);
                ship.Cargo[id] = ship.Cargo.GetValueOrDefault(id) + 1;
                budget -= cost;
                slots--;
            }
            CaptureLoot();
        }

        private static void Leave()
        {
            if (Client) return;
            CaptureLoot();
            sites.Clear();
        }

        private static void RecordLosses(GameSession __instance)
        {
            if (Client || __instance.Campaign?.Map is not Map map || Level.Loaded?.Type != LevelData.LevelType.LocationConnection) return;
            var route = map.Connections.FirstOrDefault(c => c.LevelData == Level.Loaded.LevelData);
            if (route == null) return;
            foreach (var mission in __instance.Missions.OfType<SubmarineEncounterMission>())
            {
                var sub = mission.MissionSub;
                if (sub == null || sub.Removed) continue;
                var dryHulls = sub.GetHulls(false).Where(h => !h.IsWetRoom).ToArray();
                bool flooded = dryHulls.Length > 0 && dryHulls.Sum(h => h.WaterVolume) > dryHulls.Sum(h => h.Volume) * .80f;
                if (!FleetEncounter.Abandoned(mission) && !sub.AtDamageDepth && (!flooded || !Incapacitated(mission, sub))) continue;
                if (!registeredLosses.Add(sub)) continue;
                if (FleetEncounter.Lost(mission)) continue;
                string id = route.LevelData.Seed + "-" + map.WorldStepCount + "-" + sub.ID;
                var cargo = sub.GetItems(false).Where(i => i.ParentInventory != null && !i.Removed && i.Condition > 0f &&
                        i.GetComponent<Pickable>() != null && i.Prefab.CanBeSold && i.GetRootInventoryOwner() is not Character)
                    .GroupBy(i => i.Prefab.Identifier.Value).ToDictionary(g => g.Key, g => g.Count());
                Lose(route, id, sub.Info.DisplayName.Value, sub.Info.Name, cargo);
            }
        }
    }
}
