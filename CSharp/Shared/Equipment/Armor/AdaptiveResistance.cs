using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.LuaCs;
using HarmonyLib;

namespace AIC.Components
{
    // The same configuration can be attached to a Talent or a worn Item.
    internal sealed class AdaptiveResistanceSettings
    {
        internal readonly float Conversion, Maximum, DecayPerSecond;
        internal readonly HashSet<Identifier> Types;
        internal AdaptiveResistanceSettings(ContentXElement element)
        {
            Conversion = Read(element, "conversion", 0.8f, 100f);
            Maximum = Read(element, "maxresistance", 0.5f, 1f);
            DecayPerSecond = Read(element, "decaypersecond", 0.01f, 1f);
            Types = new(element.GetAttributeIdentifierArray("afflictiontypes",
                new[] { "damage".ToIdentifier(), "burn".ToIdentifier() }));
        }
        private static float Read(ContentXElement element, string name, float fallback, float maximum)
        {
            float value = element.GetAttributeFloat(name, fallback);
            return float.IsFinite(value) ? Math.Clamp(value, 0f, maximum) : fallback;
        }
        internal bool Accepts(AfflictionPrefab prefab) => !prefab.IsBuff && Types.Contains(prefab.AfflictionType)
            && prefab.Effects.Any(e => e.MinVitalityDecrease > 0f || e.MaxVitalityDecrease > 0f);
    }

    public sealed class AdaptiveResistance : ItemComponent
    {
        internal readonly AdaptiveResistanceSettings Settings;
        public AdaptiveResistance(Item item, ContentXElement element) : base(item, element)
        {
            Settings = new(element);
            IsActive = false; // No per-frame inventory scan or equipment mutation.
        }
    }

    public sealed class AdaptiveResistanceSystem : IAssemblyPlugin
    {
        private sealed class TalentSettings
        {
            internal readonly AdaptiveResistanceSettings[] Values;
            internal TalentSettings(TalentPrefab prefab) => Values = prefab.ConfigElement.Elements()
                .Where(e => e.Name.ToString().Equals("AdaptiveResistance", StringComparison.OrdinalIgnoreCase))
                .Select(e => new AdaptiveResistanceSettings(e)).ToArray();
        }
        private sealed class Entry
        {
            internal float Value, Decay;
            internal double Updated;
            internal void Advance(double now)
            {
                Value = Math.Max(0f, Value - (float)Math.Max(0d, now - Updated) * Decay);
                Updated = now;
            }
        }
        private sealed class State
        {
            internal readonly Dictionary<Identifier, Entry> Entries = new();
            internal readonly Dictionary<Identifier, float> Pending = new();
            internal int Depth;
        }
        private sealed class Hit
        {
            internal AfflictionPrefab Prefab;
            internal object LimbHealth;
            internal float Before, UndoNormalization;
            internal AdaptiveResistanceSettings Settings;
            internal State State;
        }
        private static ConditionalWeakTable<Character, State> states = new();
        private static ConditionalWeakTable<TalentPrefab, TalentSettings> talents = new();
        private static readonly System.Reflection.FieldInfo AfflictionGroups =
            AccessTools.Field(typeof(CharacterHealth), "afflictions");
        private Harmony harmony;
        private static bool Authority => GameMain.NetworkMember?.IsClient != true;

        // Duplicate providers do not multiply gains. Select one coherent configuration.
        private static AdaptiveResistanceSettings Settings(Character character, AfflictionPrefab prefab)
        {
            AdaptiveResistanceSettings best = null;
            void Consider(AdaptiveResistanceSettings candidate)
            {
                if (candidate.Maximum <= 0f || candidate.Conversion <= 0f || !candidate.Accepts(prefab)) return;
                if (best == null || candidate.Maximum > best.Maximum
                    || candidate.Maximum == best.Maximum && candidate.Conversion > best.Conversion)
                    best = candidate;
            }
            foreach (var talent in character.CharacterTalents)
                foreach (var config in talents.GetValue(talent.Prefab, p => new TalentSettings(p)).Values)
                    Consider(config);
            if (character.Inventory is CharacterInventory inventory)
            {
                const InvSlotType excluded = InvSlotType.Any | InvSlotType.LeftHand | InvSlotType.RightHand;
                for (int i = 0; i < inventory.SlotTypes.Length; i++)
                {
                    if ((inventory.SlotTypes[i] & ~excluded) == 0) continue;
                    var item = inventory.GetItemAt(i);
                    if (item == null || item.Removed || item.Condition <= 0f) continue;
                    foreach (var component in item.GetComponents<AdaptiveResistance>()) Consider(component.Settings);
                }
            }
            return best;
        }

        private static float Strength(CharacterHealth health, object group, AfflictionPrefab prefab)
        {
            // Match the native health group, including null (non-limb-specific afflictions).
            var groups = (IDictionary)AfflictionGroups.GetValue(health);
            foreach (var affliction in health.GetAllAfflictions())
                if (affliction.Prefab == prefab && ReferenceEquals(groups[affliction], group)) return affliction.Strength;
            return 0f;
        }
        private static void BeforeAdd(CharacterHealth __instance, object limbHealth, Affliction newAffliction,
            out Hit __state)
        {
            __state = null;
            var character = __instance.Character;
            if (!Authority || character == null || character.Removed || character.IsDead
                || newAffliction == null || !float.IsFinite(newAffliction.Strength) || newAffliction.Strength <= 0f) return;
            var config = Settings(character, newAffliction.Prefab);
            if (config == null) return;
            float undoNormalization = __instance.MaxVitality / 100f;
            if (!float.IsFinite(undoNormalization) || undoNormalization <= 0f) return;
            __state = new Hit { Prefab = newAffliction.Prefab, LimbHealth = limbHealth,
                Before = Strength(__instance, limbHealth, newAffliction.Prefab),
                UndoNormalization = undoNormalization, Settings = config,
                State = states.GetOrCreateValue(character) };
        }
        private static void AfterAdd(CharacterHealth __instance, Hit __state)
        {
            if (__state == null) return;
            float gained = Strength(__instance, __state.LimbHealth, __state.Prefab) - __state.Before;
            if (!float.IsFinite(gained) || gained <= 0f) return;
            var state = __state.State;
            var id = __state.Prefab.Identifier;
            if (!state.Entries.TryGetValue(id, out var entry))
                state.Entries.Add(id, entry = new Entry { Updated = Timing.TotalTimeUnpaused });
            entry.Advance(Timing.TotalTimeUnpaused);
            entry.Decay = __state.Settings.DecayPerSecond;
            // Undo the native 100 / MaxVitality normalization, while retaining actual
            // armor/resistance losses and the stored affliction's remaining capacity.
            // 20 pre-normalization strength * 80% becomes 16 percentage points.
            float gain = gained * __state.UndoNormalization * __state.Settings.Conversion / 100f;
            if (!float.IsFinite(gain) || gain <= 0f) return;
            if (state.Depth > 0)
            {
                state.Pending.TryGetValue(id, out float pending);
                state.Pending[id] = Math.Min(__state.Settings.Maximum, pending + gain);
            }
            else entry.Value = Math.Min(__state.Settings.Maximum, entry.Value + gain);
        }
        private static void BeginBatch(CharacterHealth __instance, out State __state)
        {
            __state = null;
            if (!Authority || __instance.Character == null) return;
            // A batch can begin before the first eligible affliction creates its state.
            __state = states.GetOrCreateValue(__instance.Character);
            __state.Depth++;
        }
        private static Exception EndBatch(CharacterHealth __instance, State __state, Exception __exception)
        {
            if (__state == null || --__state.Depth > 0) return __exception;
            foreach (var pair in __state.Pending)
            {
                if (!AfflictionPrefab.Prefabs.TryGet(pair.Key, out var prefab)) continue;
                var config = Settings(__instance.Character, prefab);
                if (config == null || !__state.Entries.TryGetValue(pair.Key, out var entry)) continue;
                entry.Advance(Timing.TotalTimeUnpaused);
                entry.Value = Math.Min(config.Maximum, entry.Value + pair.Value);
            }
            __state.Pending.Clear();
            return __exception;
        }
        private static void Resistance(CharacterHealth __instance, AfflictionPrefab afflictionPrefab, ref float __result)
        {
            if (!Authority || __instance.Character == null || !states.TryGetValue(__instance.Character, out var state)
                || !state.Entries.TryGetValue(afflictionPrefab.Identifier, out var entry)) return;
            var config = Settings(__instance.Character, afflictionPrefab);
            if (config == null)
            {
                state.Entries.Remove(afflictionPrefab.Identifier);
                state.Pending.Remove(afflictionPrefab.Identifier);
                return;
            }
            entry.Advance(Timing.TotalTimeUnpaused);
            entry.Value = Math.Min(config.Maximum, entry.Value);
            __result = 1f - (1f - __result) * (1f - entry.Value);
        }
        private static void Clear() { states = new(); talents = new(); }
        public void Initialize()
        {
            if (harmony != null) return;
            harmony = new Harmony("aic.adaptive.resistance");
            try
            {
                var group = AccessTools.Inner(typeof(CharacterHealth), "LimbHealth");
                harmony.Patch(AccessTools.Method(typeof(CharacterHealth), "AddLimbAffliction", new[]
                    { group, typeof(Limb), typeof(Affliction), typeof(bool), typeof(bool) }),
                    prefix: new HarmonyMethod(typeof(AdaptiveResistanceSystem), nameof(BeforeAdd)),
                    postfix: new HarmonyMethod(typeof(AdaptiveResistanceSystem), nameof(AfterAdd)));
                harmony.Patch(AccessTools.Method(typeof(CharacterHealth), nameof(CharacterHealth.GetResistance)),
                    postfix: new HarmonyMethod(typeof(AdaptiveResistanceSystem), nameof(Resistance)));
                foreach (string method in new[] { "ApplyDamage", "ApplyAffliction" })
                    harmony.Patch(AccessTools.Method(typeof(CharacterHealth), method),
                        prefix: new HarmonyMethod(typeof(AdaptiveResistanceSystem), nameof(BeginBatch)),
                        finalizer: new HarmonyMethod(typeof(AdaptiveResistanceSystem), nameof(EndBatch)));
                harmony.Patch(AccessTools.Method(typeof(GameSession), "EndRound"),
                    prefix: new HarmonyMethod(typeof(AdaptiveResistanceSystem), nameof(Clear)));
            }
            catch (Exception error)
            {
                harmony.UnpatchSelf(); Clear();
                LuaCsLogger.LogError("[AIC AdaptiveResistance] " + error);
            }
        }
        public void PreInitPatching() { }
        public void OnLoadCompleted() { }
        public void Dispose() { harmony?.UnpatchSelf(); harmony = null; Clear(); }
    }
}
