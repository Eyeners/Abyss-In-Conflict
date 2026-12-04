using System;
using Barotrauma;
using Barotrauma.Items.Components;

namespace AIC.Components
{
    internal static class OutpostOverpressure
    {
        private static readonly Identifier Overpressure = "aic_overpressure".ToIdentifier();
        private static readonly Identifier Stabilizer = "pressurestabilized".ToIdentifier();
        private static readonly Identifier PressureProperty = "pressureprotection".ToIdentifier();

        internal static void Apply(Character victim, Character attacker, float dose)
        {
            if (GameMain.NetworkMember?.IsClient == true || victim == null || victim.Removed || victim.IsDead ||
                victim.GodMode || !float.IsFinite(dose) || dose <= 0f) return;
            var health = victim.CharacterHealth;
            if (health == null || health.Unkillable || !AfflictionPrefab.Prefabs.TryGet(Overpressure, out var prefab)) return;

            float depth = Math.Max(WornDepth(victim), victim.IsHusk || !victim.NeedsAir ? 2000f : 0f);
            if (health.GetAfflictionStrengthByIdentifier(Stabilizer) > 0f) depth += 1000f;
            float received = dose * Math.Clamp(1f - depth / 10000f, 0f, 1f);
            if (received <= 0f) return;

            // The wave supplies points on a 100-point meter. Native insertion normalizes by 100 / MaxVitality.
            // Defer vitality recalculation until the lethal threshold has been checked.
            var affliction = prefab.Instantiate(received * (health.MaxVitality / 100f), attacker);
            health.AddLimbAffliction(null, null, affliction, allowStacking: true, recalculateVitality: false);
            if (health.GetAfflictionStrengthByIdentifier(Overpressure) >= 90f)
                victim.Implode();
            else
                health.RecalculateVitality();
        }

        private static float WornDepth(Character character)
        {
            if (character.Inventory == null) return 0f;
            float depth = 0f;
            var targets = new ISerializableEntity[] { character };
            foreach (var item in character.Inventory.AllItems)
            {
                if (item.Removed || item.Condition <= 0f || !character.HasEquippedItem(item)
                    || item.GetComponent<Wearable>()?.IsActive != true) continue;
                foreach (var effect in item.GetStatusEffectsOfType(ActionType.OnWearing))
                {
                    if (effect.Disabled || !effect.HasTargetType(StatusEffect.TargetType.Character)) continue;
                    foreach (var (property, value) in effect.PropertyEffects)
                    {
                        if (property != PressureProperty || !effect.HasRequiredItems(item)
                            || !effect.HasRequiredConditions(targets)) continue;
                        float rating = value switch { float f => f, int i => i, _ => 0f };
                        depth = Math.Max(depth, rating);
                    }
                }
            }
            return depth;
        }
    }
}
