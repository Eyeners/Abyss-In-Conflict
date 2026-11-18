using System.Collections.Generic;
using Barotrauma;

namespace AIC.Components
{
    // Gradual visual recognition is independent of the effect that conceals a character.
    // Future posture/talent sources can register here without adding a second detection system.
    internal interface IConcealmentSource
    {
        bool Concealed { get; }
        float RecognitionTime { get; }
        float CloseRecognitionTime { get; }
        void Ranges(Character observer, out float outer, out float inner);
        void Reveal(float seconds);
    }

    internal static class Concealment
    {
        private static readonly Dictionary<Character, IConcealmentSource> sources = new();
        internal static IEnumerable<KeyValuePair<Character, IConcealmentSource>> Sources => sources;
        internal static bool Registered(Character character) => sources.ContainsKey(character);
        internal static void Register(Character character, IConcealmentSource source) => sources[character] = source;
        internal static void Unregister(Character character, IConcealmentSource source)
        {
            if (character != null && sources.TryGetValue(character, out var current) && current == source)
                sources.Remove(character);
        }
        internal static IConcealmentSource Source(Character character)
            => character != null && !character.Removed && !character.IsDead && sources.TryGetValue(character, out var source)
                ? (source.Concealed ? source : TacticalCoverSystem.Source(character) ?? source) : TacticalCoverSystem.Source(character);
        internal static void Reveal(Character character, float seconds)
        {
            if (character == null) return;
            sources.TryGetValue(character, out var registered);
            registered?.Reveal(seconds);
            var cover = TacticalCoverSystem.Source(character);
            if (cover != registered) cover?.Reveal(seconds);
        }
        internal static void Clear() => sources.Clear();
    }
}
