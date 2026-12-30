#if CLIENT
using System;
using System.Collections.Generic;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace AIC.Components
{
    // Current draw-space pose, shared by thermal masks and camouflage overlays.
    // No changes to limb Alpha, bodies or equipment are needed to capture it.
    internal static class CharacterSpriteParts
    {
        internal readonly record struct Part(Texture2D Texture, Rectangle Source, Vector2 Position,
            Vector2 Origin, float Rotation, float Scale, SpriteEffects Flip, float Depth);

        internal static void Collect(Character target, List<Part> parts, bool refreshPosition = true)
        {
            parts.Clear();
            foreach (var limb in target.AnimController.Limbs)
            {
                if (limb.Removed || limb.IsSevered || limb.body?.Enabled != true) continue;
                if (refreshPosition) limb.body.UpdateDrawPosition();
                Sprite sprite = limb.ActiveSprite;
                if (sprite?.Texture == null) continue;
                var flip = limb.Dir < 0 ? SpriteEffects.FlipHorizontally : SpriteEffects.None;
                if (limb.Params.MirrorHorizontally) flip ^= SpriteEffects.FlipHorizontally;
                if (limb.Params.MirrorVertically) flip ^= SpriteEffects.FlipVertically;
                Vector2 pos = new(limb.body.DrawPosition.X, -limb.body.DrawPosition.Y);
                WearableSprite cover = null;
                bool hide = limb.Hide;
                foreach (var w in limb.ActiveWearingItems)
                { hide |= w.HideLimb; if (cover == null && w.HideOtherWearables) cover = w; }
                foreach (var w in limb.OtherWearables) hide |= w.HideLimb;
                if (!hide)
                    Add(sprite, pos, sprite.Origin, -limb.body.DrawRotation, limb.Scale * limb.TextureScale, flip);
                if (cover == null && !hide)
                    foreach (var w in limb.OtherWearables)
                        if (!limb.wearableTypesToHide.Contains(w.Type)) Wear(w);
                foreach (var w in limb.ActiveWearingItems)
                {
                    if (cover != null && w != cover && w.CanBeHiddenByOtherWearables) continue;
                    bool hidden = false;
                    foreach (var other in limb.ActiveWearingItems)
                    {
                        if (other == w || other.WearableComponent == null) continue;
                        foreach (var id in w.CanBeHiddenByItem)
                            if (other.WearableComponent.Item.Prefab.Identifier == id || other.WearableComponent.Item.HasTag(id)) hidden = true;
                    }
                    if (!hidden) Wear(w);
                }
                void Wear(WearableSprite w)
                {
                    if (w.Sprite?.Texture == null) return;
                    var parameters = limb.CalculateDrawParameters(w, 0, Color.White, 1);
                    Add(w.Sprite, pos, parameters.Origin, parameters.Rotation, parameters.Scale, flip);
                }
            }
            void Add(Sprite sprite, Vector2 position, Vector2 origin, float rotation, float scale, SpriteEffects flip)
            {
                if (!MathUtils.IsValid(position) || !float.IsFinite(rotation) || !float.IsFinite(scale) || scale <= 0) return;
                parts.Add(new Part(sprite.Texture, sprite.SourceRect, position, origin, rotation, scale, flip, sprite.Depth));
            }
        }
    }
}
#endif
