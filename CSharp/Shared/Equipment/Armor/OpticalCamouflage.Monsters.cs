using System;
using System.Linq;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    public sealed partial class OpticalCamouflageAI
    {
        // EnemyAI targets both characters and inventory items (weapons, lights, etc.).
        // Dropped items remain ordinary targets; a carried item's cue belongs to its owner.
        private static Character PerceptionCharacter(AITarget target)
            => target?.Entity is Character c ? c
                : target?.Entity is Item item ? item.GetRootInventoryOwner() as Character : null;

        internal static float MonsterSightRange(EnemyAIController ai, Character target)
        {
            float range = (target.AiTarget?.SightRange ?? 0) * ai.Sight;
            float maximum = ai.AIParams.MaxPerceptionDistance;
            return maximum >= 0 ? Math.Min(range, maximum) : range;
        }

        // Match native CanPerceive's sound range and hull attenuation. Optical camouflage
        // does not turn hearing off, but hearing now fills recognition instead of skipping it.
        // 1 = heard, 2 = close sound (the inner half of the effective hearing radius).
        private static int MonsterHearing(EnemyAIController ai, AITarget target,
            bool checkVisibility = true, float dist = -1, float distSquared = -1)
        {
            if (target?.Entity == null || target.ShouldBeIgnored() || target.Type == AITarget.TargetType.HumanOnly
                || target.SoundRange <= 0 || ai.Hearing <= 0) return 0;
            var observer = ai.Character;
            var sub = observer.Submarine;
            var targetSub = target.Entity.Submarine;
            checkVisibility &= (observer.IsPet && (sub != null || targetSub != null))
                || (sub != null && (targetSub == null || (targetSub == sub && !targetSub.Info.IsPlayer)));
            Hull hull = target.Entity is Character c ? c.CurrentHull : (target.Entity as Item)?.CurrentHull;
            float range = target.SoundRange * ai.Hearing;
            if (checkVisibility && !ai.VisibleHulls.Contains(hull)) range *= 0.5f;
            float maximum = ai.AIParams.MaxPerceptionDistance;
            if (maximum >= 0) range = Math.Min(range, maximum);
            float distanceSquared = dist > 0 ? dist * dist : distSquared >= 0 ? distSquared
                : Vector2.DistanceSquared(observer.WorldPosition, target.WorldPosition);
            if (range <= 0 || distanceSquared > range * range) return 0;
            return distanceSquared <= range * range * 0.25f ? 2 : 1;
        }

        private static void Perception(EnemyAIController __instance, AITarget target,
            float dist, float distSquared, bool checkVisibility, ref bool __result)
        {
            if (!__result || rawVision || PerceptionCharacter(target) is not Character c) return;
            if (SmokeObscurant.Blocks(__instance.Character, c)) { __result = false; return; }
            if (__instance.Character.AnimController is HumanoidAnimController && !Hidden(c)
                && !Recognized(__instance.Character, c) && !RawVisible(__instance.Character, c)
                && MonsterHearing(__instance, target, checkVisibility, dist, distSquared) == 0)
            { __result = false; return; }
            __result = Discover(__instance.Character, c, target,
                MonsterHearing(__instance, target, checkVisibility, dist, distSquared));
        }

        // EnemyAI also caches its own visibility result. Gate that cached result as well,
        // including when the selected entity is an item carried by the concealed character.
        private static void MonsterVision(EnemyAIController __instance, ISpatialEntity target, ref bool __result)
        {
            if (!__result || rawVision) return;
            var c = target as Character ?? (target as Item)?.GetRootInventoryOwner() as Character;
            if (c == null) return;
            if (SmokeObscurant.Blocks(__instance.Character, c)) { __result = false; return; }
            if (__instance.Character.AnimController is HumanoidAnimController && !Hidden(c)
                && !AcquireVisible(__instance.Character, c)) { __result = false; return; }
            __result = Discover(__instance.Character, c);
        }
    }
}
