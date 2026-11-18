using System;
using Barotrauma;
using Barotrauma.Items.Components;
#if CLIENT
using Barotrauma.Lights;
using Microsoft.Xna.Framework;
#endif

namespace AIC.Components
{
    /// <summary>
    /// 区域环境光：放置后把所在潜艇的所有 Hull 环境光设为指定颜色。
    ///
    /// 引擎的 LightManager.RenderLightMap 会把每个 Hull 的 AmbientLight 按 hull 矩形
    /// 画进光照贴图，所以这是整块区域均匀、无衰减、无阴影的光照，适合开阔场景。
    ///
    /// 参数（写在物品 XML 的 &lt;HullAmbientZone&gt; 上）：
    ///   r/g/b/a            0~255，a 同时是强度
    ///   disableshadowcasting  是否把同一潜艇内所有灯的 castshadows 关掉
    ///
    /// 注意：光照是客户端渲染，组件逻辑用 #if CLIENT 包住；换关/读档后 hull 会重建，
    /// 所以这里按固定间隔重复应用一次，保证重建后仍然生效。
    /// </summary>
    internal sealed class HullAmbientZone : ItemComponent
    {
        [Serialize(235, IsPropertySaveable.Yes)] public int R { get; set; } = 235;
        [Serialize(240, IsPropertySaveable.Yes)] public int G { get; set; } = 240;
        [Serialize(255, IsPropertySaveable.Yes)] public int B { get; set; } = 255;
        [Serialize(255, IsPropertySaveable.Yes)] public int A { get; set; } = 255;

        /// <summary>把同一潜艇里所有灯的阴影关掉（物品灯 + 结构灯）。</summary>
        [Serialize(false, IsPropertySaveable.Yes)] public bool DisableShadowCasting { get; set; }

#if CLIENT
        private double nextApply;
#endif

        public HullAmbientZone(Item item, ContentXElement element) : base(item, element)
        {
            IsActive = true;
        }

        public override void OnItemLoaded()
        {
            base.OnItemLoaded();
            Apply();
        }

        public override void Update(float deltaTime, Camera cam)
        {
            Apply();
        }

        private void Apply()
        {
#if CLIENT
            if (Timing.TotalTime < nextApply) { return; }
            nextApply = Timing.TotalTime + 1.5;

            Submarine sub = Item?.Submarine;
            if (sub == null) { return; }

            Color color = new Color(
                (byte)Math.Clamp(R, 0, 255),
                (byte)Math.Clamp(G, 0, 255),
                (byte)Math.Clamp(B, 0, 255),
                (byte)Math.Clamp(A, 0, 255));

            foreach (Hull hull in Hull.HullList)
            {
                if (hull == null || hull.Submarine != sub) { continue; }
                hull.AmbientLight = color;
            }

            if (!DisableShadowCasting) { return; }

            foreach (Item other in Item.ItemList)
            {
                if (other == null || other.Submarine != sub) { continue; }
                LightComponent light = other.GetComponent<LightComponent>();
                if (light == null) { continue; }
                light.CastShadows = false;
            }

            foreach (MapEntity entity in MapEntity.MapEntityList)
            {
                if (entity is not Structure structure || structure.Submarine != sub) { continue; }
                foreach (LightSource source in structure.Lights)
                {
                    source.CastShadows = false;
                }
            }
#endif
        }
    }
}
