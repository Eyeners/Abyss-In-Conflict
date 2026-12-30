using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Barotrauma;
using HarmonyLib;

namespace AIC.Components
{
    internal static partial class NativeFleetDamage
    {
        private sealed class Leg
        {
            internal FleetDamage Damage;
            internal bool Intercepted;
            internal int GuardSupport;
            internal float CommittedSecurity;
            internal bool Repelled;
            internal string Target, ModelKey, Model;
            internal int CrewLossMask, LastPassageStep = -1;
            // Transient. Only used during the current Map.ProgressWorld iteration.
            internal int LastNativeStep = -1;
            internal bool SpawnSuppressed;
            internal bool PirateDefenseChecked, PiratesRepelled;
        }

        private sealed class State
        {
            internal readonly ConditionalWeakTable<Mission, Leg> Bound = new();
            internal readonly Dictionary<string, Leg> Saved = new();
            internal readonly ConditionalWeakTable<Mission, object> HalfSteps = new();
            internal readonly HashSet<string> SavedHalves = new();
        }

        private static ConditionalWeakTable<Map, State> states = new();
        private static readonly AccessTools.FieldRef<Location, List<Mission>> available =
            AccessTools.FieldRefAccess<Location, List<Mission>>("availableMissions");
        [ThreadStatic] private static Mission settling;
        private static bool Client => GameMain.NetworkMember?.IsClient == true;

        private static readonly HashSet<Identifier> assaults = new()
        {
            "coalitionraid".ToIdentifier(), "separatistsraid".ToIdentifier(),
            "coalitionassaultnpcoutpost".ToIdentifier(), "separatistsassaultnpcoutpost".ToIdentifier()
        };
        private static readonly Identifier travel = "TravelToOutpostAttack".ToIdentifier();
        private static readonly Identifier defense = "OutpostDefenseSubmarine".ToIdentifier();
        private static readonly HashSet<Identifier> campaigns = new()
        {
            "coalitionattackplayeroutpost_travel".ToIdentifier(), "separatistsattackplayeroutpost_travel".ToIdentifier(),
            "coalitiontakeoverplayeroutpost_travel".ToIdentifier(), "separatiststakeoverplayeroutpost_travel".ToIdentifier(),
            "descendantstakeoverplayeroutpost_travel".ToIdentifier()
        };
        private static bool Eligible(Mission m) => m is SubmarineEncounterMission &&
            (m.Prefab.Type == travel || m.Prefab.Type == defense || m.Prefab.Tags.Overlaps(assaults));

        internal static void Install(Harmony harmony)
        {
            states = new();
            settling = null;
            HarmonyMethod Hook(string name) => new HarmonyMethod(typeof(NativeFleetDamage), name);
            harmony.Patch(AccessTools.Method(typeof(SubmarineEncounterMission), "DetermineCompleted"),
                postfix: Hook(nameof(CheckPirateDeparture)));
            harmony.Patch(AccessTools.Method(typeof(SubmarineEncounterMission), "EndMissionSpecific"),
                postfix: Hook(nameof(FinishPirateDeparture)));
            foreach (var method in new[] { "ApplyActionsOnComplete", "ApplyActionsOnFailure" })
                harmony.Patch(AccessTools.Method(typeof(Mission), method), prefix: Hook(nameof(BeginActions)),
                    finalizer: Hook(nameof(EndActions)));
            harmony.Patch(AccessTools.Method(typeof(Location), nameof(Location.AddMission)), postfix: Hook(nameof(Added)));
            harmony.Patch(AccessTools.Method(typeof(SubmarineEncounterMission), "StartMissionSpecific"),
                postfix: Hook(nameof(Spawned)));
            harmony.Patch(AccessTools.Method(typeof(SubmarineEncounterMission), "InitCrew"),
                prefix: Hook(nameof(BeforeCrew)), finalizer: Hook(nameof(AfterCrew)));
            harmony.Patch(AccessTools.Method(typeof(SubmarineEncounterMission),"LoadSubmarineInfo"),
                postfix: Hook(nameof(UseRecordedHull)));
        }

        // Reading Location.AvailableMissions prunes the list. A board preview must not
        // remove a mission that is in the middle of native world-step settlement.
        internal static IEnumerable<Mission> BoardMissions(Location port) => available(port);
        internal static IEnumerable<SubmarineEncounterMission> ActiveTraffic(Location port) =>
            BoardMissions(port).OfType<SubmarineEncounterMission>()
                .Where(m => !m.Completed && !m.Failed && !m.Expired && m.Prefab.TimeLimitWorldSteps > 0 &&
                    m.Locations is { Length: >= 2 } && m.Locations[0] == port && m.Destination != null);

        // Native missions have no serialized entity ID. Save the order of identical offers at each port,
        // as Location.Save/LoadMissions does, and bind the live instance once when it is restored.
        private static string Key(Mission m)
        {
            if (m.Locations is not { Length: >= 2 } ends || ends[0] == null) return "";
            int slot = 0;
            foreach (var other in available(ends[0]))
            {
                if (ReferenceEquals(m, other)) break;
                if (!other.Completed && !other.Failed && !other.Expired &&
                    other.Prefab == m.Prefab && other.Locations[1] == ends[1]) slot++;
            }
            return $"{ends[0].LocationIndex}/{ends[1]?.LocationIndex ?? -1}/{m.Prefab.Identifier}/{slot}";
        }

        // The mission clock is integral. Keep fractional travel per mission, never
        // per world-step parity, so a newly spawned leg always starts at zero.
        internal static float Fraction(Map map, Mission mission)
        {
            if (map == null || !states.TryGetValue(map, out var state)) return 0f;
            if (state.HalfSteps.TryGetValue(mission, out _)) return .5f;
            if (state.SavedHalves.Count == 0 || !state.SavedHalves.Remove(Key(mission))) return 0f;
            state.HalfSteps.Add(mission, new object());
            return .5f;
        }

        internal static void SetFraction(Map map, Mission mission, bool half)
        {
            var state = states.GetOrCreateValue(map);
            if (half) state.HalfSteps.GetOrCreateValue(mission);
            else state.HalfSteps.Remove(mission);
        }

        internal static bool HostileTraffic(Mission mission) =>
            mission is SubmarineEncounterMission raid &&
            (raid.Prefab.Type == travel || raid.Prefab.Tags.Overlaps(campaigns) ||
             GameMain.GameSession?.Campaign?.GetFaction(raid.Faction)?.IsFactionHostile == true);

        private static Leg Find(Map map, Mission m, bool create)
        {
            if (map == null || !Eligible(m)) return null;
            var state = states.GetOrCreateValue(map);
            if (state.Bound.TryGetValue(m, out var leg)) return leg;
            if (state.Saved.Count > 0)
            {
                string key = Key(m);
                if (state.Saved.TryGetValue(key, out leg) && !Client) state.Saved.Remove(key);
            }
            if (leg == null && !create) return null;
            leg ??= new Leg { Damage = new FleetDamage() };
            state.Bound.Add(m, leg);
            return leg;
        }

        internal static FleetDamage Get(Mission m) => Find(RelayCampaign.Map, m, false)?.Damage;

        internal static int CrewLosses(Mission m) =>
            FleetCombat.CountLosses(Find(RelayCampaign.Map, m, false)?.CrewLossMask ?? 0);

        internal static string Contact(Mission mission)
        {
            string id = Find(RelayCampaign.Map, mission, false)?.Target;
            return id is { Length: >= 6 } ? " #" + id[..6].ToUpperInvariant() : "";
        }

        internal static bool AttackingPort(SubmarineEncounterMission raid, Location port) =>
            raid.Destination == port && (raid.Prefab.Tags.Overlaps(assaults) &&
                (port.Faction == null || port.Faction.Prefab.Identifier != raid.Faction) ||
                raid.Prefab.Tags.Overlaps(campaigns) && RelayCampaign.Owns(port));

        internal static int IncomingStrength(Location port)
        {
            int strongest = 0;
            foreach (var route in port.Connections)
            {
                var origin = route.OtherLocation(port);
                foreach (var raid in available(origin))
                {
                    if (raid is not SubmarineEncounterMission encounter || raid.Completed || raid.Failed || raid.Expired ||
                        raid.Locations.Length < 2 || raid.Locations[1] != port || !AttackingPort(encounter, port)) continue;
                    strongest = Math.Max(strongest, FleetCommandContracts.RaidStrength(raid, route, Get(raid)));
                }
            }
            return strongest;
        }

        internal static XElement Save(Map map)
        {
            var xml = new XElement("aicRaidDamage");
            if (map == null) return xml;
            foreach (var location in map.Locations)
                foreach (var m in available(location))
                {
                    if (m.Completed || m.Failed || m.Expired) continue;
                    if (m is SubmarineEncounterMission && Fraction(map, m) > 0)
                        xml.Add(new XElement("halfstep", new XAttribute("key", Key(m))));
                    if (!Eligible(m)) continue;
                    var leg = Find(map, m, !Client && m is SubmarineEncounterMission raid && EligibleTarget(raid));
                    if (leg != null)
                        xml.Add(new XElement("leg", new XAttribute("key", Key(m)),
                            new XAttribute("target", Identity(leg)), new XAttribute("model",leg.Model ?? ""),
                            new XAttribute("modelkey",leg.ModelKey ?? ""), new XAttribute("crewloss",leg.CrewLossMask),
                            new XAttribute("passagestep",leg.LastPassageStep),
                            new XAttribute("hit", leg.Intercepted), new XAttribute("guard", leg.GuardSupport),
                            new XAttribute("committedsecurity", leg.CommittedSecurity),
                            new XAttribute("repelled", leg.Repelled), leg.Damage.Save()));
                }
            return xml;
        }

        internal static void Load(Map map, XElement xml)
        {
            states.Remove(map);
            if (xml == null || !xml.HasElements) return;
            var state = states.GetOrCreateValue(map);
            foreach (var half in xml.Elements("halfstep"))
                if ((string)half.Attribute("key") is string halfKey) state.SavedHalves.Add(halfKey);
            foreach (var leg in xml.Elements("leg"))
                if ((string)leg.Attribute("key") is string key)
                    state.Saved[key] = new Leg { Damage = FleetDamage.Read(leg.Element("damage")),
                        Target = (string)leg.Attribute("target"), Model = (string)leg.Attribute("model"),
                        ModelKey = (string)leg.Attribute("modelkey"), CrewLossMask = leg.GetAttributeInt("crewloss",0) & 15,
                        LastPassageStep = leg.GetAttributeInt("passagestep",-1),
                        Intercepted = leg.GetAttributeBool("hit", false),
                        GuardSupport = Math.Max(0, leg.GetAttributeInt("guard", 0)),
                        CommittedSecurity = Math.Clamp(leg.GetAttributeFloat("committedsecurity", 0f), 0f, 10f),
                        Repelled = leg.GetAttributeBool("repelled", false) };
        }

        internal static void BeginRound(Map map, int fleetStep)
        {
            // Bind saved slots before any identical mission can leave the list. On reload
            // vanilla may reset RoundDuration, invalidating a previous live-step watermark.
            foreach (var port in map.Locations)
            foreach (var raid in available(port).OfType<SubmarineEncounterMission>())
            {
                if (raid.Completed || raid.Failed || raid.Expired) continue;
                Fraction(map, raid);
                if (Find(map, raid, false) is Leg leg)
                    leg.LastPassageStep = Math.Min(leg.LastPassageStep, fleetStep);
            }
            ReconcileOrders(map);
        }

        internal static void LiveStep(Map map, int elapsed)
        {
            if (Client || elapsed <= 0) return;
            foreach (var location in map.Locations)
                foreach (var raid in available(location).OfType<SubmarineEncounterMission>().ToArray())
                {
                    Crossings(map, raid, elapsed);
                    CheckPassage(raid, map, elapsed);
                }
        }

        // Map iterates one port at a time. A successor added to a later port may be visited
        // immediately, before WorldStepCount increments. Do not spend the same shift twice.
        internal static bool BeginNativeStep(Map map, SubmarineEncounterMission raid)
        {
            if (Find(map, raid, true) is not Leg leg) return true;
            if (leg.LastNativeStep == map.WorldStepCount) return false;
            leg.LastNativeStep = map.WorldStepCount;
            return true;
        }

        // At commit RelayTraffic has already added the acceleration to the mission clock.
        internal static void Advance(Mission m) => CheckPassage(m, RelayCampaign.Map, 0);

        // The DLC may list several attacks in GameSession.Missions but spawn only one hull.
        // Keep the physical fight authoritative without shielding the suppressed missions.
        private static bool InScene(SubmarineEncounterMission raid, Leg leg) =>
            raid.MissionSub != null || (!leg.SpawnSuppressed && GameMain.GameSession?.Missions.Contains(raid) == true);

        private static void CheckPassage(Mission m, Map map, int elapsed)
        {
            if (Client || !Eligible(m) || m.Prefab.Type == defense || m.Completed || m.Failed ||
                m.Locations is not { Length: >= 2 } ends || ends[0] == null || ends[1] == null ||
                m.Prefab.TimeLimitWorldSteps <= 0 || map == null) return;
            var approach = ends[0].GetConnection(ends[1]);
            var relay = RelayCampaign.Find(approach);
            int step = map.WorldStepCount + Math.Max(0, elapsed - 1);
            var encounter = (SubmarineEncounterMission)m;
            bool armed = ArmedAgainst(relay, encounter, step);
            bool atTarget = AttackingPort(encounter, ends[1]);
            if (!armed && !atTarget) return;
            float progress = m.WorldStepsSinceUnlocked + Fraction(map, m);
            if (elapsed == 0) progress++;
            else
            {
                for (int i = 0; i < elapsed; i++)
                    progress += RelayTraffic.SpeedAt(relay, map.WorldStepCount + i, m);
            }
            int duration = m.Prefab.TimeLimitWorldSteps;
            bool arrived = atTarget && elapsed == 0 && progress >= duration;
            if (!arrived && (!armed || progress * 2 < duration)) return;
            var leg = Find(map, m, true);
            bool changed = armed && ApplyRelayHit(leg);
            bool resolveDefense = arrived && !InScene(encounter, leg);
            if (resolveDefense && leg.GuardSupport == 0)
            {
                var hull = ResolveHull(encounter, approach, leg);
                if (hull != null)
                {
                    var enemy = Enemy(hull, leg);
                    (leg.GuardSupport, leg.CommittedSecurity, leg.Repelled) =
                        FleetCampaign.InterceptRaid(ends[1], approach, m, enemy);
                    FinishEnemy(approach, encounter, leg, enemy);
                }
                changed |= leg.GuardSupport > 0;
            }
            // A live encounter settles with the player's actual battle. Off-screen, consume the mission
            // at vanilla's world-step commit, so its travel failure cannot unlock another attack.
            if (resolveDefense && leg.Repelled)
                FleetCampaign.MarkRaidRepelled(map, m);
            if (changed)
            {
                ApplyToScene(encounter, leg);
                FleetCampaign.Changed();
            }
        }

        private static bool ArmedAgainst(RelayRecord relay, SubmarineEncounterMission raid, int step) =>
            relay?.Active == true && relay.ActiveFromStep <= step &&
            relay.UpgradeAtStep(step) == RelayUpgrade.Armed && ThreatensRelay(raid, relay);

        private static bool ApplyRelayHit(Leg leg)
        {
            if (leg.Intercepted) return false;
            leg.Intercepted = true;
            leg.Damage.Hit(2, new Random(Rand.Int(int.MaxValue, Rand.RandSync.Unsynced)));
            return true;
        }

        private static bool ThreatensRelay(SubmarineEncounterMission m, RelayRecord relay)
        {
            // Player assaults are explicit hostile orders, even when sent by the port's former owner.
            if (m.Prefab.Type == travel) return true;
            var target = m.Destination;
            var home = RelayCampaign.At(relay.Home);
            return target == home || (target?.Faction != null && target.Faction == home?.Faction) ||
                GameMain.GameSession?.Campaign?.GetFaction(m.Faction)?.IsFactionHostile == true;
        }

        private static void ApplyToScene(SubmarineEncounterMission m, Leg leg)
        {
            if (m.MissionSub != null && !m.MissionSub.Removed)
                FleetDamageScene.Attach(m, leg.Damage, FleetCampaign.Changed);
        }

        private static void Spawned(SubmarineEncounterMission __instance)
        {
            if (Client || !Eligible(__instance) || RelayCampaign.Map is not Map map) return;
            var leg = Find(map, __instance, true);
            Identity(leg);
            // Vanilla can suppress additional physical submarines of the same mission type.
            // Only the instance with a real hull receives its own damage and repair tracking.
            leg.SpawnSuppressed = __instance.MissionSub == null;
            if (leg.SpawnSuppressed)
            {
                if (leg.Damage.Condition < 100)
                    DebugConsole.NewMessage($"[AIC] {__instance.Name.Value}{Contact(__instance)}: no physical hull this round.");
                return;
            }
            ApplyToScene(__instance, leg);
            FleetDamageScene.ReportContact(__instance, Contact(__instance));
        }

        // Vanilla creates a new Mission object for each leg, and unlocks a separately configured
        // mission at player outposts. Transfer only to the successor created by this settlement.
        private static void BeginActions(Mission __instance, out Mission __state)
        {
            __state = settling;
            settling = !Client && Eligible(__instance) ? __instance : null;
        }

        private static void EndActions(Mission __state) => settling = __state;

        private static void Added(Mission __0)
        {
            var source = settling;
            if (source == null || !Eligible(__0) || RelayCampaign.Map is not Map map ||
                Find(map, source, false) is not Leg previous) return;
            bool nextLeg = source.Prefab == __0.Prefab && source.Locations[1] == __0.Locations[0];
            bool atTarget = source.Prefab.Type == travel && __0.Prefab.Type == defense &&
                source.Destination == __0.Locations[0];
            if (!nextLeg && !atTarget) return;
            // A physical mission may hand off at EndMissions without another clock tick.
            // A confirmed successor means the old lane was completed, even on a short round.
            if (!previous.Intercepted && source is SubmarineEncounterMission raid &&
                raid.Locations is { Length: >= 2 } ends && ends[0] != null && ends[1] != null && ends[0] != ends[1] &&
                ArmedAgainst(RelayCampaign.Find(ends[0].GetConnection(ends[1])), raid, map.WorldStepCount))
                ApplyRelayHit(previous);
            var state = states.GetOrCreateValue(map);
            state.Bound.Remove(__0);
            state.Bound.Add(__0, new Leg { Damage = previous.Damage, Target = previous.Target, Model = previous.Model,
                ModelKey = previous.ModelKey, CrewLossMask = previous.CrewLossMask, GuardSupport = atTarget ? previous.GuardSupport : 0,
                LastPassageStep = previous.LastPassageStep, LastNativeStep = previous.LastNativeStep,
                CommittedSecurity = atTarget ? previous.CommittedSecurity : 0f });
            FleetCampaign.Changed();
        }

        internal static float DefenseRatio(float security, float threshold, Mission mission)
        {
            if (mission is SubmarineEncounterMission && mission.Prefab.Tags.Overlaps(assaults) &&
                Find(RelayCampaign.Map, mission, false) is Leg leg)
                return Math.Max(0f, security - leg.CommittedSecurity) / Math.Max(1f, threshold * leg.Damage.WeaponFactor);
            return security / threshold;
        }
    }
}
