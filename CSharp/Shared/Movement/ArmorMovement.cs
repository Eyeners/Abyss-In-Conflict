using System;
using Barotrauma;
using Barotrauma.Items.Components;

namespace AIC.Components
{
    public sealed class ArmorJump : ItemComponent
    {
        [Serialize(1f, IsPropertySaveable.No)] public float HeightMultiplier { get; set; }
        [Serialize(1f, IsPropertySaveable.No)] public float WalkSpeedMultiplier { get; set; }
        [Serialize(1f, IsPropertySaveable.No)] public float RunSpeedMultiplier { get; set; }
        public ArmorJump(Item item, ContentXElement element) : base(item, element) { }
        internal static T Equipped<T>(Character c) where T : ItemComponent
        {
            if (c?.Inventory == null) return null;
            foreach (var slot in new[] { InvSlotType.OuterClothes, InvSlotType.InnerClothes })
            {
                var item = c.Inventory.GetItemInLimbSlot(slot);
                if (item != null && !item.Removed && item.Condition > 0
                    && item.GetComponent<T>() is T component) return component;
            }
            return null;
        }
        internal static float Multiplier(float value) => float.IsFinite(value) ? Math.Max(0, value) : 1;
    }

    public sealed class LandingProtection : ItemComponent
    {
        [Serialize(true, IsPropertySaveable.No)] public bool ImmuneToLandingStun { get; set; }
        // Zero means every downward floor impact. Positive values are m/s.
        [Serialize(0f, IsPropertySaveable.No)] public float SpeedThreshold { get; set; }
        [Serialize(true, IsPropertySaveable.No)] public bool BracePose { get; set; }
        [Serialize(3f, IsPropertySaveable.No)] public float PoseSpeedThreshold { get; set; }
        [Serialize(0.3f, IsPropertySaveable.No)] public float PoseDuration { get; set; }
        public LandingProtection(Item item, ContentXElement element) : base(item, element) { }
    }
}
