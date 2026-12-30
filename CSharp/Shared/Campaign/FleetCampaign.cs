using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Barotrauma;
using HarmonyLib;

namespace AIC.Components
{
    internal static partial class FleetCampaign
    {
        private sealed class Registry
        {
            internal readonly List<FleetRecord> Ships = new();
            internal readonly List<FleetRecord> Commissions = new();
            internal readonly List<StationOffer> Postings = new();
            internal int QuoteShifts;
            internal readonly Dictionary<int, FleetRecord> PiratePatrols = new();
            internal readonly HashSet<Identifier> SeededRegions = new();
            internal readonly HashSet<int> Surveyed = new();
            internal int LastStep = -1;
            internal readonly Dictionary<int, (int Shift, int Remaining)> BuyingBudgets = new();
            internal readonly Dictionary<(int Port, bool OwnerOnly), long> PendingWealthRefunds = new();
            internal Level RoundLevel;
            internal int RoundBase;
            internal readonly Dictionary<int, HashSet<string>> OnSceneSteps = new();
        }

        private static ConditionalWeakTable<Map, Registry> registries = new();
        private static ConditionalWeakTable<Mission, object> settledStationJobs = new();
        private static bool BeforeStationJobEnd(Mission __instance) =>
            !__instance.Completed || !settledStationJobs.TryGetValue(__instance, out _);
        internal static bool HasState(Map map) => map != null && registries.TryGetValue(map, out _);
        internal static IEnumerable<FleetRecord> Ships => RelayCampaign.Map is Map map && registries.TryGetValue(map, out var r)
            ? r.Ships : Enumerable.Empty<FleetRecord>();
        internal static FleetRecord Find(string id) => Ships.FirstOrDefault(s => s.Id == id);
        internal static void Changed() => FleetNetwork.Dirty();
        internal static int UncommittedSteps(Map map) => registries.TryGetValue(map, out var state)
            ? Math.Max(0, state.LastStep - map.WorldStepCount) : 0;

        internal static void Install(Harmony harmony)
        {
            void After(Type type, string method, Type[] args, string hook) =>
                harmony.Patch(AccessTools.Method(type, method, args), postfix: new HarmonyMethod(typeof(FleetCampaign), hook));
            After(typeof(Map), nameof(Map.Save), new[] { typeof(XElement) }, nameof(AfterSave));
            After(typeof(Map), nameof(Map.ProgressWorld), new[] { typeof(CampaignMode), typeof(Location),
                typeof(IReadOnlyCollection<Mission>) }, nameof(AfterStep));
            After(typeof(GameSession), nameof(GameSession.StartRound), new[] { typeof(LevelData), typeof(bool) }, nameof(StartRound));
            After(typeof(GameSession), nameof(GameSession.Update), new[] { typeof(float) }, nameof(UpdateClock));
            harmony.Patch(AccessTools.Method(typeof(Mission), "End", new[] { typeof(CampaignMode.TransitionType) }),
                prefix: new HarmonyMethod(typeof(FleetCampaign), nameof(BeforeStationJobEnd)));
            FleetCrates.Install(harmony);
            // Leave H&H's security resource calculation intact. It intentionally requires
            // at least one DLC-recognized security worker before counting security resources.
            FleetWarehouse.Install(harmony);
            FleetWarehouseDialog.Install(harmony);
            JanitorStation.Install(harmony);
            StockkeeperStation.Install(harmony);
            StockkeeperLossPrevention.Install(harmony);
            FleetOutpostTrade.Install(harmony);
            MiningSurplus.Install(harmony);
            FleetNetwork.Install(harmony);
            FleetHeadquarters.Install();
            FleetWrecks.Install(harmony);
            FleetEncounter.Install(harmony);
            FleetPort.Install(harmony);
#if CLIENT
            FleetCrateSecurity.Install(harmony);
            FleetWarehouseOverview.Install(harmony);
            FleetMap.Install(harmony);
#endif
        }

        internal static void Dispose()
        {
            FleetHeadquarters.Dispose();
            FleetWarehouse.Dispose();
            FleetNetwork.Dispose();
            FleetPort.Dispose();
            FleetEncounter.Dispose();
            FleetWrecks.Dispose();
#if CLIENT
            FleetMap.Dispose();
#endif
            registries = new();
            settledStationJobs = new();
        }

        internal static bool SafePort(Location location) => location?.Type != null && location.HasOutpost() &&
            !Dangerous(location) && !LairFringe(location) && !location.IsRadiated();

        // Some campaign packs give a monster site a real outpost level. It is
        // still not a civilian market. A fringe node remains navigable.
        internal static bool LairSite(Location site) => site?.Type?.Identifier is Identifier id &&
            (id == "lair" || id == "lairmudraptor" || id == "lairthresher" || id == "huskgroundsde");

        internal static bool LairFringe(Location site) => site?.Type?.Identifier is Identifier id &&
            (id == "outerlair" || id == "outerhusklair");

        // DE's PirateOutpost is already covered by its type. Other mods may
        // use the bandits faction on sites that have no pirate patrol.
        internal static bool RaiderSite(Location site) => site?.Type != null &&
            (site.Type.Identifier.Value.Contains("pirate", StringComparison.OrdinalIgnoreCase) ||
             site.Faction?.Prefab.Identifier == "pirates");

        private static bool Dangerous(Location location)
        {
            string type = location.Type.Identifier.Value;
            return type.Contains("abandoned", StringComparison.OrdinalIgnoreCase) ||
                RaiderSite(location) || LairSite(location);
        }

        private static Registry Ensure(Map map) => registries.GetValue(map, m => new Registry { LastStep = m.WorldStepCount });

        // One purchasing allowance per port and simulated shift, shared by all visiting fleets.
        internal static int BuyingAllowance(Location port, int available, int spent = 0)
        {
            if (RelayCampaign.Map is not Map map || !registries.TryGetValue(map, out var state)) return 0;
            int index = port.LocationIndex;
            int shift = state.LastStep;
            if (!state.BuyingBudgets.TryGetValue(index, out var budget) || budget.Shift != shift)
                budget = (shift, available / 10);
            int remaining = Math.Min(available, budget.Remaining);
            if (spent > 0) state.BuyingBudgets[index] = (shift, Math.Max(0, remaining - spent));
            return remaining;
        }

        internal static void StartRound(GameSession __instance)
        {
            if (__instance?.Campaign?.Map is not Map map) return;
            if (GameMain.NetworkMember?.IsClient == true) FleetNetwork.Refresh();
            else if (Level.Loaded != null) BeginClock(map, Ensure(map), Level.Loaded);
        }

        private static void BeginClock(Map map, Registry state, Level level)
        {
            if (state.RoundLevel == level) return;
            state.RoundLevel = level;
            SeedVisitedRegion(map, state);
            foreach (var ship in state.Ships)
            {
                if (FleetMarkets.EnsureInitialCargo(ship)) Changed();
                if ((uint)ship.Port < map.Locations.Count)
                    FleetMarkets.Provision(ship, map.Locations[ship.Port]);
            }
            state.RoundBase = map.WorldStepCount;
            // Restoring a save resets vanilla RoundDuration. Its already-applied fleet changes are
            // now the starting state. A plugin hot-load in an ongoing round keeps the elapsed part.
            int savedStep = state.LastStep;
            state.LastStep = Math.Clamp(savedStep, state.RoundBase,
                state.RoundBase + CampaignMode.GetElapsedWholeWorldStepsInCurrentRound());
            if (state.LastStep != savedStep)
            {
                foreach (var port in state.BuyingBudgets.Where(kv => kv.Value.Shift == savedStep).Select(kv => kv.Key).ToArray())
                    state.BuyingBudgets[port] = (state.LastStep, state.BuyingBudgets[port].Remaining);
            }
            state.OnSceneSteps.Clear();
            NativeFleetDamage.BeginRound(map, state.LastStep);
            if (state.QuoteShifts == 0) RefreshPostings(map, state);
        }

        private static void UpdateClock(GameSession __instance)
        {
            if (!__instance.IsRunning || GameMain.NetworkMember?.IsClient == true ||
                __instance.Campaign?.Map is not Map map || Level.Loaded is not Level level) return;
            var state = Ensure(map);
            BeginClock(map, state, level);
            if (state.PendingWealthRefunds.Count > 0) ReleaseWealthRefunds(map, state);
            // During a transition Map.ProgressWorld may run multiple times against the old Level.
            if (map.WorldStepCount != state.RoundBase) return;
            int due = state.RoundBase + CampaignMode.GetElapsedWholeWorldStepsInCurrentRound();
            if (due <= state.LastStep) return;
            FleetMarkets.BeforeWorldStep();
            while (state.LastStep < due)
            {
                NativeFleetDamage.LiveStep(map, state.LastStep + 1 - state.RoundBase);
                AdvanceToNextStep(map, state, level.LevelData);
            }
            Changed();
        }

        private static void AdvanceToNextStep(Map map, Registry state, LevelData occupied)
        {
            SeedVisitedRegion(map, state);
            ReleaseWealthRefunds(map, state);
            int step = ++state.LastStep;
            if (--state.QuoteShifts <= 0) RefreshPostings(map, state);
            JanitorStation.CleanShift(Level.Loaded?.StartOutpost);
            FleetWrecks.Step(map);
            if (occupied?.Type != LevelData.LevelType.LocationConnection)
            {
                AdvanceFleetShift(map, state.Ships);
                AdvanceCommissions(map, state);
                return;
            }
            // Defer only the boats whose physical encounter owns the current leg. They settle
            // after EndMissions records damage/repairs, while other fleets keep their live clock.
            var held = new HashSet<string>(StringComparer.Ordinal);
            foreach (var ship in state.Ships)
            {
                var route = Connection(map, ship.From, ship.To);
                if (route?.LevelData != occupied || !FleetEncounter.WasPresent(ship, route)) continue;
                held.Add(ship.Id);
                if (EscortPartner(ship) is FleetRecord partner) held.Add(partner.Id);
            }
            if (held.Count > 0) state.OnSceneSteps[step] = held;
            AdvanceFleetShift(map, held.Count == 0 ? state.Ships : state.Ships.Where(s => !held.Contains(s.Id)).ToList());
            AdvanceCommissions(map, state);
        }

        private static void AfterStep(Map __instance)
        {
            if (GameMain.NetworkMember?.IsClient == true || RelayCampaign.Map != __instance) return;
            bool first = !HasState(__instance);
            var state = Ensure(__instance);
            if (first) state.LastStep--;
            NativeFleetDamage.ReconcileOrders(__instance);
            if (state.OnSceneSteps.Remove(__instance.WorldStepCount, out var held))
                AdvanceFleetShift(__instance, state.Ships.Where(s => held.Contains(s.Id)).ToList());
            else if (state.LastStep >= __instance.WorldStepCount) return;
            while (state.LastStep < __instance.WorldStepCount) AdvanceToNextStep(__instance, state, null);
            Changed();
        }

        internal static XElement Serialize(Map map, bool snapshot)
        {
            if (!registries.TryGetValue(map, out var state)) return null;
            return new XElement("aicFleets", new XAttribute("step", state.LastStep),
                new XElement("survey", state.Surveyed.OrderBy(i => i).Select(i => new XElement("site", new XAttribute("index", i)))),
                new XElement("regions", state.SeededRegions.OrderBy(id => id.Value, StringComparer.Ordinal)
                    .Select(id => new XElement("region", new XAttribute("biome", id)))),
                state.Ships.Select(s => s.Save(snapshot)),
                new XElement("postings", new XAttribute("shifts", state.QuoteShifts),
                    state.Postings.Where(o => !snapshot || PostingVisible(o)).Select(o => o.Save())),
                state.Commissions.Select(s => new XElement("commission", s.Save(snapshot))),
                state.PiratePatrols.OrderBy(p => p.Key).Select(p => new XElement("piratepatrol", p.Value.Save(snapshot))),
                snapshot ? FleetWrecks.Summary(map) : FleetWrecks.Save(map),
                NativeFleetDamage.Save(map), snapshot ? null : state.BuyingBudgets.Where(p => p.Value.Shift == state.LastStep)
                    .Select(p => new XElement("buyingbudget", new XAttribute("port", p.Key),
                        new XAttribute("shift", p.Value.Shift), new XAttribute("remaining", p.Value.Remaining))),
                snapshot ? null : state.PendingWealthRefunds.Where(p => p.Value > 0).Select(p =>
                    new XElement("wealthrefund", new XAttribute("port", p.Key.Port), new XAttribute("amount", p.Value),
                        p.Key.OwnerOnly ? null : new XAttribute("external", true))));
        }

        // A shipyard refund must still wait for a player port. External
        // issuers recover their own escrow even after a change of ownership.
        private static int RefundNow(Location port, long amount, bool ownerOnly)
        {
            if (ownerOnly && !FleetMarkets.IsOwnedPort(port)) return 0;
            int paid = (int)Math.Min(FleetMarkets.StationWealthMarks(port, true), amount);
            return paid > 0 && FleetMarkets.StationWealthMarks(port, true, paid) >= paid ? paid : 0;
        }

        internal static void ReturnStationPayment(Location port, int amount, bool ownerOnly)
        {
            if (amount <= 0 || port == null || RelayCampaign.Map is not Map map) return;
            var state = Ensure(map);
            long deferred = (long)amount - RefundNow(port, amount, ownerOnly);
            var key = (port.LocationIndex, ownerOnly);
            if (deferred > 0)
                state.PendingWealthRefunds[key] = state.PendingWealthRefunds.GetValueOrDefault(key) + deferred;
            Changed();
        }

        private static void ReleaseWealthRefunds(Map map, Registry state)
        {
            foreach (var (key, amount) in state.PendingWealthRefunds.ToArray())
            {
                if ((uint)key.Port >= map.Locations.Count) continue;
                int paid = RefundNow(map.Locations[key.Port], amount, key.OwnerOnly);
                if (paid <= 0) continue;
                long remaining = amount - paid;
                if (remaining > 0) state.PendingWealthRefunds[key] = remaining;
                else state.PendingWealthRefunds.Remove(key);
                Changed();
            }
        }

        private static void AfterSave(Map __instance, XElement element)
        {
            if (GameMain.NetworkMember?.IsClient == true) return;
            var data = Serialize(__instance, false);
            if (data != null) element.Elements("map").Last().Add(data);
        }

        internal static void Load(Map map, XElement data)
        {
            registries.Remove(map);
            FleetWrecks.Load(map, data?.Element("aicWrecks"));
            NativeFleetDamage.Load(map, data?.Element("aicRaidDamage"));
            if (data == null) return;
            var state = new Registry { LastStep = (int?)data.Attribute("step") ?? map.WorldStepCount };
            foreach (var entry in data.Elements("piratepatrol").Elements("ship"))
            {
                var patrol = FleetRecord.Read(entry);
                if ((uint)patrol.HomePort < map.Locations.Count && patrol.Id == "pirate-patrol-" + patrol.HomePort)
                    state.PiratePatrols.TryAdd(patrol.HomePort, patrol);
            }
            foreach (var site in data.Element("survey")?.Elements("site") ?? Enumerable.Empty<XElement>())
                if ((int?)site.Attribute("index") is int index && (uint)index < map.Locations.Count)
                    Reveal(map, state, map.Locations[index]);
            if (data.Element("regions") is XElement regions)
            {
                foreach (var entry in regions.Elements("region"))
                {
                    var id = entry.GetAttributeIdentifier("biome", Identifier.Empty);
                    if (!id.IsEmpty) state.SeededRegions.Add(id);
                }
            }
            else if (map.StartLocation?.Biome is { IsEndBiome: false } origin)
            {
                // Previous saves already issued their initial four ships, including ships since lost.
                state.SeededRegions.Add(origin.Identifier);
            }
            foreach (var entry in data.Elements("buyingbudget"))
                if ((int?)entry.Attribute("port") is int port && (uint)port < map.Locations.Count &&
                    (int?)entry.Attribute("shift") is int shift && (int?)entry.Attribute("remaining") is int remaining && remaining >= 0)
                    state.BuyingBudgets[port] = (shift, remaining);
            foreach (var entry in data.Elements("wealthrefund"))
                if ((int?)entry.Attribute("port") is int port && (uint)port < map.Locations.Count &&
                    long.TryParse((string)entry.Attribute("amount"), out long amount) && amount > 0)
                {
                    var key = (port, (bool?)entry.Attribute("external") != true);
                    state.PendingWealthRefunds[key] = state.PendingWealthRefunds.GetValueOrDefault(key) + amount;
                }
            state.Ships.AddRange(data.Elements("ship").Select(FleetRecord.Read)
                .Where(s => !string.IsNullOrEmpty(s.Id)));
            if (data.Element("postings") is XElement board)
            {
                state.QuoteShifts = Math.Clamp((int?)board.Attribute("shifts") ?? 0, 0, QuoteLifetime);
                foreach (var entry in board.Elements("offer"))
                    if (StationOffer.Read(entry) is StationOffer offer && (uint)offer.Issuer < map.Locations.Count &&
                        (offer.Other < 0 || offer.Other < map.Locations.Count)) state.Postings.Add(offer);
            }
            foreach (var entry in data.Elements("commission").Elements("ship"))
            {
                var ship = FleetRecord.Read(entry);
                if (ship.PlayerOwned && !string.IsNullOrEmpty(ship.Id) && (uint)ship.HomePort < map.Locations.Count &&
                    !state.Ships.Concat(state.Commissions).Any(s => s.Id == ship.Id))
                    state.Commissions.Add(ship);
            }
            registries.Add(map, state);
            if (GameMain.NetworkMember?.IsClient != true) Changed();
        }

        internal static void Lost(FleetRecord ship, LocationConnection originRoute = null)
        {
            var map = RelayCampaign.Map;
            if (GameMain.NetworkMember?.IsClient == true || map == null || !registries.TryGetValue(map, out var state)) return;
            var live = state.Ships.FirstOrDefault(s => s.Id == ship?.Id);
            if (live == null) return;
            var route = originRoute ?? Connection(map, live.From, live.To);
            if (route == null) return;
            FinishDispatch(live, "joblost");
            RefundWorkTravelBudget(live);
            FleetWrecks.Lose(route, live);
            var partner = EscortPartner(live);
            if (partner != null)
            {
                var carrier = live.Job == FleetJob.Escort ? partner : live;
                var escort = carrier == live ? partner : live;
                EndEscort(carrier, escort);
                if (live.Merchant && live.Activity == FleetActivity.Sailing && live.Remaining <= 0)
                    escort.Wait(FleetActivity.Holding, 1);
            }
            state.Ships.Remove(live);
            Changed();
        }

        private static LocationConnection Connection(Map map, int a, int b) =>
            (uint)a < map.Locations.Count && (uint)b < map.Locations.Count && a != b
                ? map.Locations[a].GetConnection(map.Locations[b]) : null;
    }
}
