using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Barotrauma;

namespace AIC.Components
{
    internal static class FleetModels
    {
        internal sealed record BuildModel(string Key, string Model, string Name, SubmarineClass Class, int Tier, int Capacity, int BasePrice);

        private sealed record Hull(BaseSubFile File, SubmarineInfo Info, SubmarineClass Class)
        {
            internal string Model => Path.GetFileNameWithoutExtension(File.Path.Value);
        }

        private static IEnumerable<BaseSubFile> Files() => ContentPackageManager.EnabledPackages.All
            .SelectMany(package => package.GetFiles<BaseSubFile>())
            .Where(file => file is SubmarineFile or NonPlayerSubmarineFile);

        // The manifest path is shared across installations. Full filesystem paths are local to each peer.
        private static string Key(BaseSubFile file)
        {
            var package = file.ContentPackage;
            string owner = package.UgcId.TryUnwrap(out var id) ? id.StringRepresentation : package.Name;
            return owner + "|" + file.Path.RawValue.Replace('\\', '/');
        }

        internal static BaseSubFile FileFor(string model, string modelKey)
        {
            if (!string.IsNullOrEmpty(modelKey))
                return Files().FirstOrDefault(f => StringComparer.OrdinalIgnoreCase.Equals(Key(f), modelKey));
            // Pre-existing fleets stored just a vanilla NPC filename.
            return Files().Where(f => StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileNameWithoutExtension(f.Path.Value), model))
                .OrderByDescending(f => f.ContentPackage == ContentPackageManager.VanillaCorePackage).FirstOrDefault();
        }

        internal static SubmarineInfo Resolve(string model, string modelKey)
        {
            var file = FileFor(model, modelKey);
            return file == null ? null : SubmarineInfo.SavedSubmarines.FirstOrDefault(info => file.Path == info.FilePath);
        }

        internal static SubmarineInfo Resolve(FleetRecord ship) => Resolve(ship.Model, ship.ModelKey);

        internal static string KeyForPath(string path) => Files().FirstOrDefault(f => f.Path == path) is BaseSubFile f ? Key(f) : "";

        internal static FleetRecord PirateHull(Map map, Location home)
        {
            var choices = Files().OfType<NonPlayerSubmarineFile>().Select(file => (File: file,
                Info: SubmarineInfo.SavedSubmarines.FirstOrDefault(i => file.Path == i.FilePath)))
                .Where(h => h.Info?.IsAIControlled == true && !h.Info.IsFileCorrupted && h.Info.RequiredContentPackagesInstalled &&
                    (Path.GetFileNameWithoutExtension(h.File.Path.Value).EndsWith("pirate", StringComparison.OrdinalIgnoreCase) ||
                     h.Info.SubmarineElement.GetAttributeIdentifierArray("missiontags", Array.Empty<Identifier>()).Contains("pirate".ToIdentifier())) &&
                    FleetArmament.Slots(h.Info).Any(s => s.Armed))
                .OrderBy(h => Key(h.File), StringComparer.Ordinal).ToList();
            if (choices.Count == 0) return null;
            var random = new Random(ToolBox.StringToInt(map.Seed + "/pirate/" + home.LocationIndex));
            var local = choices.Where(h => AvailableTier(home, SubmarineClass.Attack, h.Info.Tier)).ToList();
            if (local.Count > 0) choices = local;
            var chosen = choices[random.Next(choices.Count)];
            return new FleetRecord
            {
                Id = "pirate-patrol-" + home.LocationIndex, Name = chosen.Info.Name, Captain = "",
                Model = Path.GetFileNameWithoutExtension(chosen.File.Path.Value), ModelKey = Key(chosen.File),
                HomePort = home.LocationIndex, Port = home.LocationIndex, Capacity = Math.Max(0, chosen.Info.CargoCapacity)
            };
        }

        internal static SubmarineClass ClassFor(FleetRecord ship)
        {
            var hull = Resolve(ship);
            if (hull == null) return SubmarineClass.Undefined;
            if (hull.SubmarineClass != SubmarineClass.Undefined || !hull.IsAIControlled ||
                !ship.Model.EndsWith("_NPC", StringComparison.OrdinalIgnoreCase)) return hull.SubmarineClass;
            var file = FileFor(ship.Model, ship.ModelKey);
            var design = Files().OfType<SubmarineFile>().FirstOrDefault(f => f.ContentPackage == file?.ContentPackage &&
                string.Equals(Path.GetFileNameWithoutExtension(f.Path.Value), ship.Model[..^4], StringComparison.OrdinalIgnoreCase));
            return design == null ? SubmarineClass.Undefined :
                SubmarineInfo.SavedSubmarines.FirstOrDefault(i => design.Path == i.FilePath)?.SubmarineClass ?? SubmarineClass.Undefined;
        }

        private static List<(BaseSubFile File, SubmarineInfo Info)> Registered()
        {
            var byPath = SubmarineInfo.SavedSubmarines.Where(s => !s.IsFileCorrupted && !string.IsNullOrEmpty(s.FilePath))
                .ToLookup(s => Path.GetFullPath(s.FilePath), StringComparer.OrdinalIgnoreCase);
            return Files().Select(f => (File: f, Info: byPath[Path.GetFullPath(f.Path.Value)].FirstOrDefault()))
                .Where(p => p.Info != null && p.Info.RequiredContentPackagesInstalled &&
                    !p.Info.HasTag(SubmarineTag.Shuttle) && !p.Info.HasTag(SubmarineTag.HideInMenus))
                .ToList();
        }

        private static bool AvailableTier(Location port, SubmarineClass hullClass, int tier)
        {
            if (port?.Type == null || tier < 1) return false;
            Identifier portType = port.Type.SubmarineTierLocationType.IsEmpty ? port.Type.Identifier : port.Type.SubmarineTierLocationType;
            return tier <= (port.Biome?.HighestSubmarineTierAvailable(hullClass, portType) ?? 1);
        }

        internal static IReadOnlyList<BuildModel> Buildable(Location port) => Registered()
            .Where(p => p.File is SubmarineFile && p.Info.IsCampaignCompatible && p.Info.CargoCapacity > 0 &&
                p.Info.Price > 0 && AvailableTier(port, p.Info.SubmarineClass, p.Info.Tier))
            .Select(p => new BuildModel(Key(p.File), Path.GetFileNameWithoutExtension(p.File.Path.Value),
                p.Info.DisplayName.Value, p.Info.SubmarineClass, p.Info.Tier, p.Info.CargoCapacity, p.Info.Price))
            .OrderBy(m => m.Tier).ThenBy(m => m.BasePrice).ThenBy(m => m.Key, StringComparer.Ordinal).ToList();

        private static List<Hull> Candidates()
        {
            var registered = Registered();
            var hulls = new List<Hull>();
            foreach (var (file, info) in registered)
            {
                if (!info.IsCampaignCompatible || info.CargoCapacity < 1) continue;
                // AI variants often lack a class. Use the matching campaign design's class and the
                // actual AI layout for the encounter. Registration in the same package avoids name collisions.
                string npcName = Path.GetFileNameWithoutExtension(file.Path.Value) + "_NPC";
                var npc = registered.FirstOrDefault(p => p.Info.IsAIControlled && p.File.ContentPackage == file.ContentPackage &&
                    p.Info.Tier == info.Tier && p.Info.CargoCapacity > 0 &&
                    StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileNameWithoutExtension(p.File.Path.Value), npcName));
                hulls.Add(npc.Info == null ? new Hull(file, info, info.SubmarineClass) : new Hull(npc.File, npc.Info, info.SubmarineClass));
            }
            // A standalone AI design can declare its intended campaign class directly in the sub file.
            foreach (var (file, info) in registered)
                if (info.IsAIControlled && info.SubmarineClass != SubmarineClass.Undefined && info.CargoCapacity > 0 &&
                    info.AISubmarineInfo?.Commonness > 0 && !hulls.Any(h => h.File == file))
                    hulls.Add(new Hull(file, info, info.SubmarineClass));
            return hulls.OrderBy(h => Key(h.File), StringComparer.OrdinalIgnoreCase).ToList();
        }

        internal static bool Assign(FleetRecord ship, Location port, Random random)
        {
            if (port?.Type == null) return false;
            var eligible = Candidates().Where(h => AvailableTier(port, h.Class, h.Info.Tier)).ToList();
            if (eligible.Count == 0) return false;
            bool roleFirst = random.Next(100) < 85;
            bool Preferred(Hull hull) => ship.Merchant ? hull.Class == SubmarineClass.Transport :
                hull.Class is SubmarineClass.Scout or SubmarineClass.Attack;
            var pool = eligible.Where(h => Preferred(h) == roleFirst).ToList();
            if (pool.Count == 0) pool = eligible;
            int top = pool.Max(h => h.Info.Tier);
            if (pool.Any(h => h.Info.Tier < top))
            {
                bool topTier = random.Next(4) != 0;
                pool = pool.Where(h => (h.Info.Tier == top) == topTier).ToList();
            }
            var selected = pool[random.Next(pool.Count)];
            ship.Model = selected.Model;
            ship.ModelKey = Key(selected.File);
            ship.Capacity = selected.Info.CargoCapacity;
            return true;
        }
    }
}
