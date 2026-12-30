using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using HarmonyLib;

namespace AIC.Components
{
    internal static class FleetDamageScene
    {
        private sealed class Vessel
        {
            internal readonly Submarine Hull;
            internal readonly FleetDamage Damage;
            internal readonly Action Changed;
            internal readonly List<Item>[] Devices = { new(), new(), new(), new() };
            internal readonly List<(Structure Wall, int Index)> Sections = new();
            internal readonly List<(Turret Mount, float Reload)> Guns = new();
            internal readonly int[] Last = new int[4];
            internal readonly int[] Applied = { 100, 100, 100, 100 };
            internal string Contact;
            internal readonly HashSet<FleetSystem> PendingRepairs = new();

            internal Vessel(Submarine sub, FleetDamage damage, Action changed)
            {
                Hull = sub;
                Damage = damage;
                Changed = changed;
                foreach (var item in sub.GetItems(false).OrderBy(i => i.ID))
                {
                    if (item.GetComponent<Turret>() is Turret turret) Guns.Add((turret, turret.Reload));
                    if (item.Indestructible || item.InvulnerableToDamage || item.MaxCondition <= 0 ||
                        item.ParentInventory != null || Classify(item) is not FleetSystem system) continue;
                    Devices[(int)system].Add(item);
                }
                foreach (var wall in Structure.WallList.Where(w => w.Submarine == sub && w.HasBody &&
                    !w.IsPlatform && !w.Indestructible && w.MaxHealth > 0).OrderBy(w => w.ID))
                    for (int i = 0; i < wall.SectionCount; i++) Sections.Add((wall, i));
            }

            private static FleetSystem? Classify(Item item)
            {
                if (item.GetComponent<Engine>() != null || item.GetComponent<Reactor>() != null) return FleetSystem.Propulsion;
                if (item.GetComponent<Door>() != null) return FleetSystem.Structure;
                if (item.GetComponent<Pump>() != null) return FleetSystem.Mechanical;
                var repair = item.GetComponent<Repairable>();
                if (repair == null) return null;
                if (item.GetComponent<PowerTransfer>() != null || item.GetComponent<PowerContainer>() != null ||
                    repair.RequiredSkills.Any(s => s.Identifier == "electrical")) return FleetSystem.Electrical;
                if (repair.RequiredSkills.Any(s => s.Identifier == "mechanical")) return FleetSystem.Mechanical;
                return null;
            }

            internal void Project()
            {
                foreach (var system in FleetDamage.Systems)
                {
                    int index = (int)system, health = Damage.Health(system);
                    if (health != Applied[index])
                    {
                        float remaining = health * .01f;
                        bool repairing = health > Applied[index];
                        var devices = Devices[index].Where(i => !i.Removed).OrderBy(i => i.ConditionPercentage);
                        foreach (var item in (system == FleetSystem.Propulsion ? (IEnumerable<Item>)devices : devices.Take(2)).ToArray())
                            item.Condition = repairing ? Math.Max(item.Condition, item.MaxCondition * remaining) :
                                Math.Min(item.Condition, item.MaxCondition * remaining);
                        if (system == FleetSystem.Structure)
                        {
                            foreach (var (wall, section) in Sections.Where(s => !s.Wall.Removed)
                                .OrderByDescending(s => s.Wall.SectionDamage(s.Index) / s.Wall.MaxHealth).Take(2))
                            {
                                float target = wall.MaxHealth * (1f - remaining);
                                wall.SetDamage(section, repairing ? Math.Min(wall.SectionDamage(section), target) :
                                    Math.Max(wall.SectionDamage(section), target), createExplosionEffect: false);
                            }
                        }
                    }
                    Applied[index] = health;
                    Last[index] = Observe(system);
                }
                AdjustGuns();
                if (Damage.PendingFire)
                {
                    var source = Devices[(int)FleetSystem.Electrical].FirstOrDefault(item => !item.Removed &&
                        item.CurrentHull is { WaterPercentage: < 50, FireCount: 0 });
                    Damage.PendingFire = false;
                    if (source != null) new FireSource(source.WorldPosition,source.CurrentHull);
                    Changed?.Invoke();
                }
            }

            private int Observe(FleetSystem system)
            {
                var devices = Devices[(int)system];
                if (system == FleetSystem.Propulsion)
                {
                    // One working engine and a working reactor are sufficient to restore propulsion.
                    float engine = 0, reactor = 0;
                    bool hasEngine = false, hasReactor = false;
                    foreach (var item in devices)
                    {
                        float health = item.Removed ? 0f : item.ConditionPercentage * .01f;
                        if (item.GetComponent<Engine>() != null) { hasEngine = true; engine = Math.Max(engine, health); }
                        else { hasReactor = true; reactor = Math.Max(reactor, health); }
                    }
                    return Percent(Math.Min(hasEngine ? engine : 1f, hasReactor ? reactor : 1f));
                }
                float first = 0, second = 0;
                int count = 0;
                void Include(float wear)
                {
                    count++;
                    if (wear >= first) { second = first; first = wear; }
                    else if (wear > second) second = wear;
                }
                foreach (var item in devices) Include(item.Removed ? 1f : 1f - item.ConditionPercentage * .01f);
                if (system == FleetSystem.Structure)
                    foreach (var section in Sections) Include(section.Wall.Removed ? 1f :
                        section.Wall.SectionDamage(section.Index) / section.Wall.MaxHealth);
                return Percent(1f - (count > 1 ? (first + second) * .5f : first));
            }

            internal void Capture()
            {
                bool changed = false;
                foreach (var system in FleetDamage.Systems)
                {
                    int i = (int)system, now = Observe(system);
                    if (now == Last[i]) continue;
                    int previous = Damage.Health(system);
                    if (now > Last[i] && now >= 99 && PendingRepairs.Remove(system))
                        DebugConsole.NewMessage($"[AIC] {Contact} {system}: restored to {now}% in scene.");
                    Damage.SetHealth(system, previous + now - Last[i]);
                    Last[i] = now;
                    Applied[i] = Damage.Health(system);
                    changed |= previous != Applied[i];
                }
                if (!changed) return;
                AdjustGuns();
                Changed?.Invoke();
            }

            private void AdjustGuns()
            {
                foreach (var (mount, reload) in Guns)
                    if (!mount.Item.Removed) mount.Reload = reload / Damage.WeaponFactor;
            }
        }

        private static readonly Dictionary<SubmarineEncounterMission,Vessel> vessels = new();
        private static double nextSample;
        private static int Percent(float fraction) => Math.Clamp((int)MathF.Round(fraction * 100f), 0, 100);

        internal static void Install(Harmony harmony)
        {
            void Patch(Type type, string method, Type[] args, string handler, bool before = false)
            {
                var hook = new HarmonyMethod(typeof(FleetDamageScene),handler);
                var target = AccessTools.Method(type,method,args);
                harmony.Patch(target, prefix: before ? hook : null, postfix: before ? null : hook);
            }
            Patch(typeof(GameSession),nameof(GameSession.Update),new[]{typeof(float)},nameof(Update));
            Patch(typeof(Map),nameof(Map.Save),new[]{typeof(System.Xml.Linq.XElement)},nameof(Capture),true);
            Patch(typeof(GameSession),nameof(GameSession.EndMissions),null,nameof(Capture),true);
            Patch(typeof(SubmarineEncounterMission),"EndMissionSpecific",null,nameof(Finish),true);
        }

        internal static void Attach(SubmarineEncounterMission mission, FleetDamage damage, Action changed)
        {
            if (GameMain.NetworkMember?.IsClient == true || mission?.MissionSub is not Submarine sub || sub.Removed || damage == null) return;
            if (!vessels.TryGetValue(mission, out var vessel) || vessel.Hull != sub || vessel.Damage != damage)
                vessels[mission] = vessel = new Vessel(sub,damage,changed);
            vessel.Project();
        }

        internal static void ReportContact(SubmarineEncounterMission mission, string code)
        {
            if (!vessels.TryGetValue(mission, out var vessel)) return;
            vessel.Contact = vessel.Hull.Info.Name + code;
            var summary = new List<string>();
            foreach (var system in FleetDamage.Systems)
            {
                int hp = vessel.Damage.Health(system);
                if (hp >= 100) continue;
                int observed = vessel.Last[(int)system];
                if (observed < 99) vessel.PendingRepairs.Add(system);
                var devices = vessel.Devices[(int)system].Where(i => !i.Removed && i.ConditionPercentage < 99.5f)
                    .OrderBy(i => i.ConditionPercentage).Take(2).Select(i => $"{i.Prefab.Identifier} {i.ConditionPercentage:0}%");
                string items = string.Join(", ", devices);
                summary.Add($"{system} {hp}% -> {observed}%" + (items.Length == 0 ? "" : $" ({items})"));
            }
            DebugConsole.NewMessage($"[AIC] {vessel.Contact} spawn: " +
                (summary.Count > 0 ? string.Join(" / ", summary) : "no recorded damage"));
        }

        private static void Update()
        {
            if (vessels.Count == 0 || Timing.TotalTime < nextSample) return;
            nextSample = Timing.TotalTime + 2.0;
            Capture();
        }

        private static void Capture()
        {
            foreach (var pair in vessels.ToArray())
            {
                if (pair.Value.Hull.Removed) vessels.Remove(pair.Key);
                else pair.Value.Capture();
            }
        }

        private static void Finish(SubmarineEncounterMission __instance)
        {
            if (vessels.Remove(__instance, out var vessel) && !vessel.Hull.Removed) vessel.Capture();
        }

        internal static void Dispose()
        {
            foreach (var vessel in vessels.Values)
                foreach (var (mount, reload) in vessel.Guns)
                    if (!mount.Item.Removed) mount.Reload = reload;
            vessels.Clear();
            nextSample = 0;
        }
    }
}
