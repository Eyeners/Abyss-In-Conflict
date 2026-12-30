using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Barotrauma;
using HarmonyLib;

namespace AIC.Components
{
    internal sealed class RelayRecord
    {
        internal int Home, Other;
        internal bool Active;
        internal bool ReadyToReload;
        internal int ActiveFromStep;
        internal RelayUpgrade Upgrade;
        internal Dictionary<int, RelayUpgrade> PriorUpgrades = new();
        internal RelayUpgrade UpgradeAtStep(int step) => PriorUpgrades.TryGetValue(step, out var past) ? past : Upgrade;
        internal float RemainingSeconds = RelayCampaign.ShiftSeconds;
        internal string Faction, Template, Crew1, Crew2, CrewData;

        internal XElement Serialize(bool includeCrew)
        {
            var xml = new XElement("aicCurrentRelay", new XAttribute("home", Home), new XAttribute("other", Other),
                new XAttribute("active", Active), new XAttribute("faction", Faction), new XAttribute("template", Template),
                new XAttribute("first", Crew1), new XAttribute("second", Crew2));
            if (!Active) xml.SetAttributeValue("remainingseconds", RemainingSeconds);
            xml.SetAttributeValue("upgrade", Upgrade);
            if (!includeCrew)
                foreach (var entry in PriorUpgrades)
                    xml.Add(new XElement("prior", new XAttribute("step", entry.Key), new XAttribute("upgrade", entry.Value)));
            if (!includeCrew) xml.SetAttributeValue("activefromstep", ActiveFromStep);
            if (!includeCrew && ReadyToReload) xml.SetAttributeValue("readytoreload", true);
            if (includeCrew && !string.IsNullOrEmpty(CrewData)) xml.Add(new XElement("crew", CrewData));
            return xml;
        }

        internal static RelayRecord Read(XElement xml) => new RelayRecord {
            Home = (int)xml.Attribute("home"), Other = (int)xml.Attribute("other"), Active = (bool)xml.Attribute("active"),
            Faction = (string)xml.Attribute("faction"), Template = (string)xml.Attribute("template"),
            Crew1 = (string)xml.Attribute("first"), Crew2 = (string)xml.Attribute("second"),
            ActiveFromStep = (int?)xml.Attribute("activefromstep") ?? 0,
            ReadyToReload = (bool?)xml.Attribute("readytoreload") ?? false,
            Upgrade = ReadUpgrade(xml),
            PriorUpgrades = xml.Elements("prior").ToDictionary(e => (int)e.Attribute("step"), ReadUpgrade),
            RemainingSeconds = Math.Clamp((float?)xml.Attribute("remainingseconds") ?? RelayCampaign.ShiftSeconds, 0, RelayCampaign.ShiftSeconds),
            CrewData = (string)xml.Element("crew")
        };
        private static RelayUpgrade ReadUpgrade(XElement element) =>
            Enum.TryParse((string)element.Attribute("upgrade"), out RelayUpgrade value) && Enum.IsDefined(typeof(RelayUpgrade), value)
                ? value : RelayUpgrade.Basic;
    }

    public sealed partial class RelayCampaign : IAssemblyPlugin
    {
        private Harmony harmony;
        private static ConditionalWeakTable<LevelData, RelayRecord> stations = new();
        private static MethodInfo ownedLocations;
        internal static Map Map => GameMain.GameSession?.Campaign?.Map;
        internal static IEnumerable<RelayRecord> Records => Map?.Connections.Select(Find).Where(r => r != null)
            ?? Enumerable.Empty<RelayRecord>();
        internal static IEnumerable<SubmarineInfo> Templates
        {
            get
            {
                var files = ContentPackageManager.VanillaCorePackage.GetFiles<BeaconStationFile>().ToArray();
                return SubmarineInfo.SavedSubmarines.Where(s => s.IsBeacon && files.Any(f => f.Path == s.FilePath))
                    .OrderBy(s => s.Name, StringComparer.Ordinal);
            }
        }

        public void Initialize() { }
        public void PreInitPatching() { }
        public void OnLoadCompleted()
        {
            var dataType = AccessTools.TypeByName("HomeAndHarbor.PersistentOutpostData");
            if (dataType == null || harmony != null) return;
            ownedLocations = AccessTools.Method(dataType, "GetOwnedLocations");
            harmony = new Harmony("aic.campaign.currentrelay");
            void After(MethodBase method, string hook) => harmony.Patch(method, postfix: new HarmonyMethod(typeof(RelayCampaign), hook));
            After(AccessTools.Method(typeof(LevelData), "Save"), nameof(AfterSave));
            After(AccessTools.Method(typeof(Map), "LoadState"), nameof(AfterMapLoad));
            After(AccessTools.Method(typeof(Map), "ProgressWorld", new[] {typeof(CampaignMode), typeof(Location),
                typeof(IReadOnlyCollection<Mission>)}), nameof(AfterWorldStep));
            RelayDispatch.Install(harmony);
            After(AccessTools.Method(AccessTools.TypeByName("HomeAndHarbor.OutpostBuilder"),
                "HasOutpostModulesReadyToBuildOrRemove"), nameof(IncludeCompletedRelays));
            harmony.Patch(AccessTools.Method(typeof(GameSession), nameof(GameSession.StartRound), new[] { typeof(LevelData), typeof(bool) }),
                prefix: new HarmonyMethod(typeof(RelayCampaign), nameof(ClearReloadFlags)));
            After(AccessTools.Method(typeof(GameSession), nameof(GameSession.StartRound), new[] { typeof(LevelData), typeof(bool) }), nameof(StartConstructionClock));
            After(AccessTools.Method(typeof(GameSession), nameof(GameSession.Update), new[] { typeof(float) }), nameof(UpdateConstructionClock));
            NativeFleetDamage.Install(harmony);
            RelayTraffic.Install(harmony);
            RelayWildlife.Install(harmony);
#if CLIENT
            RelaySurvey.Install(harmony);
            RelayMap.Install(harmony);
            RelayUI.Install(harmony);
#endif
            RelayNetwork.Install();
            FleetCampaign.Install(harmony);
            RestoreAlreadyLoadedMap();
            if (GameMain.GameSession?.IsRunning == true) FleetCampaign.StartRound(GameMain.GameSession);
        }

        public void Dispose()
        {
            FleetCampaign.Dispose();
            harmony?.UnpatchSelf();
            harmony = null;
            RelayNetwork.Disable();
#if CLIENT
            RelayThumbnails.Dispose();
#endif
            stations = new();
            pending.Clear();
            clockMap = null;
        }

        internal static RelayRecord Get(LevelData data) => data != null && stations.TryGetValue(data, out var r) ? r : null;
        internal static RelayRecord Find(LocationConnection c) => Get(c?.LevelData);
        internal static void UpdateCrew(RelayRecord record, string data) => record.CrewData = data;
        internal static Location At(int index) => Map != null && index >= 0 && index < Map.Locations.Count ? Map.Locations[index] : null;
        internal static bool Owns(Location location) => location != null && ownedLocations?.Invoke(null, null) is IEnumerable<Location> owned && owned.Contains(location);
        internal static bool CanBuild(Location home, LocationConnection c)
            => home != null && c != null && home.Connections.Contains(c) && c.LevelData != null && !c.Locked
                && !c.LevelData.HasBeaconStation && !c.LevelData.HasHuntingGrounds && Find(c) == null
                && ((IEnumerable<Location>)ownedLocations?.Invoke(null, null))?.Contains(home) == true;

        internal static string Build(int homeIndex, int otherIndex, string template, string first, string second)
        {
            var home = At(homeIndex);
            var other = At(otherIndex);
            var c = other == null ? null : home?.GetConnection(other);
            if (GameMain.NetworkMember?.IsClient == true || home == null || Map.CurrentLocation != home || c == null || !CanBuild(home, c))
                return TextManager.Get("aic.relay.unavailable").Value;
            if (!Templates.Any(s => s.Name == template)) return "所选的中继站布局已不可用，请重新选择。";
            var r = new RelayRecord { Home = homeIndex, Other = otherIndex, Template = template, Crew1 = first, Crew2 = second,
                Faction = home.Faction?.Prefab.Identifier.Value ?? "player" };
            if (!RelayDispatch.TryDispatch(home, first, second, out var crewData, out var error)) return error;
            r.CrewData = crewData;
            stations.Add(c.LevelData, r);
            float now = GameMain.GameSession.RoundDuration;
            r.RemainingSeconds = ShiftSeconds - now % ShiftSeconds;
            ScheduleConstruction(Map, c.LevelData, r, now);
            RelayNetwork.Changed();
            return "施工队已派出，下一个工作班次开始时完成驻扎。";
        }

        private static void AfterWorldStep(Map __instance)
        {
            if (GameMain.NetworkMember?.IsClient == true) return;
            bool changed = false;
            foreach (var c in __instance.Connections)
            {
                var r = Find(c);
                if (r == null || r.Active || __instance.WorldStepCount < r.ActiveFromStep) continue;
                r.Active = true;
                r.ReadyToReload = true;
                Activate(c.LevelData, r);
                changed = true;
            }
            if (changed) RelayNetwork.Changed();
        }

        private static void IncludeCompletedRelays(ref bool __result)
        {
            if (__result || !Level.IsLoadedOutpost || Level.Loaded.StartLocation is not Location port || Map?.CurrentLocation != port) return;
            foreach (var connection in port.Connections)
            {
                var station = Find(connection);
                if (station?.ReadyToReload != true || station.Home != port.LocationIndex) continue;
                __result = true;
                return;
            }
        }

        private static void ClearReloadFlags(GameSession __instance)
        {
            if (__instance.Campaign?.Map is not Map map) return;
            foreach (var connection in map.Connections)
            {
                var station = Find(connection);
                if (station != null) station.ReadyToReload = false;
            }
        }

        private static void Activate(LevelData data, RelayRecord r)
        {
            if (!r.Active) return;
            data.HasBeaconStation = true;
            data.IsBeaconActive = true;
            data.ForceBeaconStation = Templates.FirstOrDefault(s => s.Name == r.Template);
        }

        private static void AfterSave(LevelData __instance, XElement parentElement)
        {
            var r = Get(__instance);
            if (r == null) return;
            if (Level.Loaded?.LevelData == __instance) RelayDispatch.CaptureGarrison();
            parentElement.Elements("Level").Last().Add(r.Serialize(true));
        }

        private static void AfterMapLoad(Map __instance, XElement element)
        {
            if ((string)element.Attribute("seed") != __instance.Seed) return;
            FleetCampaign.Load(__instance, element.Element("aicFleets"));
            foreach (var connection in element.Elements("connection"))
            {
                int i = (int?)connection.Attribute("i") ?? -1;
                if ((uint)i >= __instance.Connections.Count) continue;
                var level = connection.Element("Level");
                var data = __instance.Connections[i].LevelData;
                if (level == null || data == null || (string)level.Attribute("seed") != data.Seed) continue;
                var saved = level.Element("aicCurrentRelay");
                if (saved == null && Get(data) == null) continue;

                // LoadState also restores a previous save into an existing multiplayer map.
                // In that case the LevelData constructor never runs.
                stations.Remove(data);
                data.HasBeaconStation = level.GetAttributeBool("hasbeaconstation", false);
                data.IsBeaconActive = level.GetAttributeBool("isbeaconactive", false);
                data.ForceBeaconStation = null;
                if (saved != null)
                {
                    var record = RelayRecord.Read(saved);
                    stations.Add(data, record);
                    Activate(data, record);
                }
                clockMap = null;
            }
        }

        private delegate bool ReadArchiveEntry(System.IO.BinaryReader reader, out string name, out byte[] bytes);

        // LuaCs may finish loading the plugin after the campaign has already loaded its map.
        private static void RestoreAlreadyLoadedMap()
        {
            var session = GameMain.GameSession;
            if (GameMain.NetworkMember?.IsClient == true || session?.Campaign?.Map is not Map map) return;
            string path = session.DataPath.LoadPath;
            if (string.IsNullOrEmpty(path) || !Barotrauma.IO.File.Exists(path)) return;
            try
            {
                var readEntry = AccessTools.MethodDelegate<ReadArchiveEntry>(AccessTools.Method(typeof(SaveUtil), "DecompressFile"));
                using var stream = SaveUtil.DecompressFileToStream(path);
                using var reader = new System.IO.BinaryReader(stream);
                while (readEntry(reader, out string name, out byte[] bytes))
                {
                    if (name != "gamesession.xml") continue;
                    using var xml = new System.IO.MemoryStream(bytes, writable: false);
                    var saved = XDocument.Load(xml).Root?.Elements().Elements("map").FirstOrDefault();
                    if (saved != null) AfterMapLoad(map, saved);
                    break;
                }
            }
            catch (Exception ex)
            {
                DebugConsole.ThrowError("[AIC] Failed to restore relay campaign map state.", ex);
            }
        }

        internal static void ApplyReplica(RelayRecord record)
        {
            var other = At(record.Other);
            var data = other == null ? null : At(record.Home)?.GetConnection(other)?.LevelData;
            if (data == null) return;
            stations.Remove(data);
            stations.Add(data, record);
            Activate(data, record);
        }
    }
}

