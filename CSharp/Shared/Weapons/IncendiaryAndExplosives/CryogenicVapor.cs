using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace AIC.Components
{
    internal sealed class CryogenicVapor : ItemComponent
    {
        private static readonly Identifier Freeze = "aic_limb_freeze".ToIdentifier();

        [Serialize(200f, IsPropertySaveable.No)] public float Radius { get; set; }
        [Serialize(0.5f, IsPropertySaveable.No)] public float Interval { get; set; }
        [Serialize(40f, IsPropertySaveable.No)] public float Strength { get; set; }
        private float elapsed;

        public CryogenicVapor(Item item, ContentXElement element) : base(item, element) => IsActive = true;

        public override void OnItemLoaded()
        {
            base.OnItemLoaded();
            if (Item.body == null) return;
            Item.body.CollisionCategories = Physics.CollisionItem;
            Item.body.CollidesWith = Physics.CollisionWall | Physics.CollisionLevel;
        }

        public override void Update(float deltaTime, Camera cam)
        {
            if (GameMain.NetworkMember?.IsClient == true || Item.Removed || Item.Condition <= 0
                || Item.ParentInventory != null || Interval <= 0 || Radius <= 0 || Strength <= 0) return;

            elapsed += deltaTime;
            if (elapsed < Interval) return;
            elapsed -= Interval;
            if (!AfflictionPrefab.Prefabs.TryGet(Freeze, out var prefab)) return;

            var center = Item.WorldPosition;
            foreach (var character in Character.CharacterList)
            {
                if (character.Removed || !character.Enabled || character.CharacterHealth == null
                    || Vector2.DistanceSquared(character.WorldPosition, center) >= Radius * Radius) continue;
                ApplyFreeze(character.CharacterHealth, prefab, Strength);
            }
        }

        private static void ApplyFreeze(CharacterHealth health, AfflictionPrefab prefab, float strength)
        {
            // A null limb applies a full dose to each health slot once. Upper arm,
            // forearm and hand share a slot. The engine scales doses by 100 / MaxVitality.
            var dose = prefab.Instantiate(strength * (health.MaxVitality / 100f));
            health.ApplyAffliction(null, dose, recalculateVitality: false);
            health.RecalculateVitality();
        }
    }
}
