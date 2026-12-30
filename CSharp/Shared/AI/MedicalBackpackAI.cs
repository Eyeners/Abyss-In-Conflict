using System;
using System.Collections.Generic;
using Barotrauma;
using Barotrauma.Items.Components;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    public sealed class MedicalBackpackAI : IAssemblyPlugin
    {
        private readonly struct Candidate
        {
            internal readonly Character Character;
            internal readonly LightComponent Light;

            internal Candidate(Character character, LightComponent light)
            {
                Character = character;
                Light = light;
            }
        }

        private static readonly Identifier MedicalBackpackId = "aic_multifunction_medical_backpack_test".ToIdentifier();
        private Harmony harmony;
        private static readonly Dictionary<Character, double> nextUse = new();
        private static readonly Dictionary<Character, double> lastTrigger = new();
        private static readonly List<Character> characters = new();
        private static readonly List<Candidate> candidates = new();
        private static readonly Dictionary<(CharacterTeamType Team, Submarine Submarine, Hull Hull, int X, int Y), List<Character>> woundedCells = new();
        private static readonly List<List<Character>> woundedCellLists = new();
        private static int woundedCellCount;
        private static bool updating;
        private static double nextScan;
        private const float HelpRange = 420f;
        private const float HelpCellSize = HelpRange;

        private static Item FindMedicalBackpack(Character character)
        {
            foreach (Item item in character.Inventory.AllItems)
            {
                if (item.Prefab.Identifier == MedicalBackpackId && item.Condition > 0
                    && character.Inventory.IsInLimbSlot(item, InvSlotType.Bag))
                    return item;
            }
            return null;
        }

        private static bool NeedsHelp(Character character)
        {
            if (character.CharacterHealth.Vitality < character.CharacterHealth.MaxVitality * .5f) return true;
            int cellX = (int)MathF.Floor(character.WorldPosition.X / HelpCellSize);
            int cellY = (int)MathF.Floor(character.WorldPosition.Y / HelpCellSize);
            float rangeSquared = HelpRange * HelpRange;
            for (int x = cellX - 1; x <= cellX + 1; x++)
            for (int y = cellY - 1; y <= cellY + 1; y++)
            {
                var key = (character.TeamID, character.Submarine, character.CurrentHull, x, y);
                if (!woundedCells.TryGetValue(key, out List<Character> nearby)) continue;
                foreach (Character other in nearby)
                {
                    if (other == character || other.Removed || other.IsDead
                        || other.CharacterHealth.Vitality >= other.CharacterHealth.MaxVitality * .5f) continue;
                    if (Vector2.DistanceSquared(other.WorldPosition, character.WorldPosition) < rangeSquared) return true;
                }
            }
            return false;
        }

        private static void RefreshWoundedCells()
        {
            for (int i = 0; i < woundedCellCount; i++) woundedCellLists[i].Clear();
            woundedCells.Clear();
            woundedCellCount = 0;
            foreach (Character character in characters)
            {
                if (character.Removed || character.IsDead
                    || character.CharacterHealth.Vitality >= character.CharacterHealth.MaxVitality * .5f) continue;
                int cellX = (int)MathF.Floor(character.WorldPosition.X / HelpCellSize);
                int cellY = (int)MathF.Floor(character.WorldPosition.Y / HelpCellSize);
                var key = (character.TeamID, character.Submarine, character.CurrentHull, cellX, cellY);
                if (!woundedCells.TryGetValue(key, out List<Character> cell))
                {
                    if (woundedCellCount == woundedCellLists.Count) woundedCellLists.Add(new List<Character>());
                    cell = woundedCellLists[woundedCellCount++];
                    woundedCells.Add(key, cell);
                }
                cell.Add(character);
            }
        }

        private static void UpdateAll()
        {
            if (GameMain.NetworkMember?.IsClient == true || updating) return;
            double now = Timing.TotalTime;
            if (now < nextScan) return;
            nextScan = now + 0.2;
            updating = true;
            try
            {
                characters.Clear();
                candidates.Clear();
                characters.AddRange(Character.CharacterList);

                foreach (Character character in characters)
                {
                    if (!character.IsAIControlled || character.Removed || character.IsDead || character.Inventory == null
                        || now < (nextUse.TryGetValue(character, out double next) ? next : 0)) continue;
                    Item pack = FindMedicalBackpack(character);
                    LightComponent light = pack?.GetComponent<LightComponent>();
                    if (light == null || light.IsOn) continue;
                    candidates.Add(new Candidate(character, light));
                }

                if (candidates.Count == 0) return;
                RefreshWoundedCells();

                foreach (Candidate candidate in candidates)
                {
                    Character character = candidate.Character;
                    if (!NeedsHelp(character)) continue;
                    if (lastTrigger.TryGetValue(character, out double last) && now - last < 3) continue;
                    candidate.Light.IsOn = true;
                    lastTrigger[character] = now;
                    nextUse[character] = now + 3;
                }
            }
            finally
            {
                characters.Clear();
                candidates.Clear();
                updating = false;
            }
        }
        public void Initialize()
        {
            harmony = new Harmony("aic.medical.backpack.ai");
            harmony.Patch(AccessTools.Method(typeof(Character), "UpdateAll"), prefix: new HarmonyMethod(typeof(MedicalBackpackAI), nameof(UpdateAll)));
            harmony.Patch(AccessTools.Method(typeof(Character), "Remove"), postfix: new HarmonyMethod(typeof(MedicalBackpackAI), nameof(RemoveCharacter)));
        }

        private static void RemoveCharacter(Character __instance)
        {
            nextUse.Remove(__instance);
            lastTrigger.Remove(__instance);
        }

        public void PreInitPatching() { }
        public void OnLoadCompleted() { }
        public void Dispose()
        {
            harmony?.UnpatchSelf();
            nextUse.Clear(); lastTrigger.Clear(); characters.Clear(); candidates.Clear(); woundedCells.Clear();
            woundedCellLists.Clear(); woundedCellCount = 0; updating = false; nextScan = 0;
        }
    }
}
