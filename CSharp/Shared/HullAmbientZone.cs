using System;
using Barotrauma;
using Barotrauma.Items.Components;
#if CLIENT
using System.Collections.Generic;
using System.Xml.Linq;
using Barotrauma.Lights;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
#endif

namespace AIC.Components
{
    /// <summary>
    /// 区域环境光 + 补光。
    ///
    /// 两种光照方式，可单独开关：
    ///   1. hull 环境光（usehullambient）：把所在潜艇所有 Hull 的 AmbientLight 设为指定颜色。
    ///      引擎会把 hull 矩形画成一块平光，适合做背景/远景的均匀底光；但它只作用于背景光照缓冲，
    ///      角色和手里的东西是另一套光照路径，单靠它会让手持物变黑。
    ///   2. 真实补光（usefilllights）：以本物品为中心，按间距生成一圈无阴影的点光源，
    ///      这些是真正的 LightSource，角色与手持物都能被正确照亮。
    ///
    /// 参数（写在物品 XML 的 &lt;HullAmbientZone&gt; 上）：
    ///   usehullambient / r / g / b / a     hull 环境光开关与颜色（a 即强度）
    ///   usefilllights                     是否生成真实补光，默认 true
    ///   fillradius                        补光覆盖半径（世界单位），默认 5000
    ///   fillspacing                       补光间距，默认 900
    ///   fillrange                         单盏补光半径，默认 1200
    ///   disableshadowcasting              是否关掉同艇所有灯的阴影
    /// </summary>
    internal sealed class HullAmbientZone : ItemComponent
    {
        [Serialize(235, IsPropertySaveable.Yes)] public int R { get; set; } = 235;
        [Serialize(240, IsPropertySaveable.Yes)] public int G { get; set; } = 240;
        [Serialize(255, IsPropertySaveable.Yes)] public int B { get; set; } = 255;
        [Serialize(255, IsPropertySaveable.Yes)] public int A { get; set; } = 255;

        [Serialize(true, IsPropertySaveable.Yes)] public bool UseHullAmbient { get; set; } = true;
        [Serialize(true, IsPropertySaveable.Yes)] public bool UseFillLights { get; set; } = true;
        [Serialize(5000f, IsPropertySaveable.Yes)] public float FillRadius { get; set; } = 5000f;
        [Serialize(900f, IsPropertySaveable.Yes)] public float FillSpacing { get; set; } = 900f;
        [Serialize(1200f, IsPropertySaveable.Yes)] public float FillRange { get; set; } = 1200f;

        /// <summary>把同一潜艇里所有灯的阴影关掉（物品灯 + 结构灯）。</summary>
        [Serialize(false, IsPropertySaveable.Yes)] public bool DisableShadowCasting { get; set; }

        /// <summary>
        /// 最省的开法：直接改全局环境光 LightManager.AmbientLight（等价于 ambientlight 指令）。
        /// 一次赋值、不增加任何光源体积计算，角色和手持物都会正确变亮；代价是全关卡生效。
        /// </summary>
        [Serialize(false, IsPropertySaveable.Yes)] public bool UseGlobalAmbient { get; set; }

        /// <summary>
        /// 区域平光：用自定义“平顶”光照贴图生成少量大范围补光，叠加后接近一整块均匀亮面。
        /// 只在标记物周围、只算几盏，属于局部光照，从 sub 外面看也正确。
        /// </summary>
        [Serialize(false, IsPropertySaveable.Yes)] public bool UseFlatLight { get; set; }

        [Serialize(4000f, IsPropertySaveable.Yes)] public float FlatLightRadius { get; set; } = 4000f;
        [Serialize(3500f, IsPropertySaveable.Yes)] public float FlatLightSpacing { get; set; } = 3500f;
        [Serialize(4500f, IsPropertySaveable.Yes)] public float FlatLightRange { get; set; } = 4500f;

        /// <summary>
        /// 只给 sub 内的单位补光：每个角色挂一盏跟随的、无阴影的小光源，
        /// 让角色本体和手里拿着的东西走正常光照路径，不再被 hull 平光“漏掉”。
        /// </summary>
        [Serialize(false, IsPropertySaveable.Yes)] public bool UseCharacterLight { get; set; }

        [Serialize(300f, IsPropertySaveable.Yes)] public float CharacterLightRange { get; set; } = 300f;

        /// <summary>跟身光强度 0~255。</summary>
        [Serialize(200, IsPropertySaveable.Yes)] public int CharacterLightIntensity { get; set; } = 200;

        /// <summary>
        /// 直接提高手持物亮度：引擎在渲染光照贴图时会把“角色手里的物品”画成纯黑色剪影
        /// （LightManager.DrawCharacters → Item.Draw(..., Color.Black, ...)），
        /// 所以补光/环境光都提不亮它们。这里把这个剪影颜色换成亮色，
        /// 等于直接告诉光照贴图“这块是亮的”。
        /// </summary>
        [Serialize(true, IsPropertySaveable.Yes)] public bool BrightenHeldItems { get; set; } = true;

        /// <summary>手持物提亮强度 0~255。</summary>
        [Serialize(255, IsPropertySaveable.Yes)] public int HeldItemBrightness { get; set; } = 255;

        /// <summary>最极端：在潜艇内直接关闭光照渲染（等价于 lights 指令），零光照开销，但全艇失去明暗。</summary>
        [Serialize(false, IsPropertySaveable.Yes)] public bool DisableLighting { get; set; }

#if CLIENT
        private double nextApply;
        private readonly List<LightSource> fillLights = new List<LightSource>();
        private readonly List<LightSource> flatLights = new List<LightSource>();
        private Submarine fillSub;
        private LightSourceParams flatParams;
        private bool flatParamsFailed;
        private readonly Dictionary<Character, LightSource> characterLights = new Dictionary<Character, LightSource>();
        private static Harmony harmony;
        private static readonly List<HullAmbientZone> zones = new List<HullAmbientZone>();

        internal static void Log(string message)
        {
            try
            {
                System.IO.File.AppendAllText(
                    System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "aic_hullambient.log"),
                    DateTime.Now.ToString("HH:mm:ss") + "  " + message + Environment.NewLine);
            }
            catch { }
        }
#endif

        public HullAmbientZone(Item item, ContentXElement element) : base(item, element)
        {
            IsActive = true;
#if CLIENT
            zones.Add(this);
            EnsurePatched();
#endif
        }

        public override void OnItemLoaded()
        {
            base.OnItemLoaded();
            Apply();
        }

        public override void Update(float deltaTime, Camera cam)
        {
            Apply();
#if CLIENT
            if (UseCharacterLight && Item != null && !Item.Removed && Item.Submarine != null)
            {
                UpdateCharacterLights(Item.Submarine);
            }
#endif
        }

        private void Apply()
        {
#if CLIENT
            if (Timing.TotalTime < nextApply) { return; }
            nextApply = Timing.TotalTime + 1.5;

            if (Item == null || Item.Removed)
            {
                RemoveFillLights();
                RemoveFlatLights();
                RemoveCharacterLights();
                return;
            }

            Submarine sub = Item.Submarine;
            if (sub == null) { return; }

            Color color = new Color(
                (byte)Math.Clamp(R, 0, 255),
                (byte)Math.Clamp(G, 0, 255),
                (byte)Math.Clamp(B, 0, 255),
                (byte)Math.Clamp(A, 0, 255));

            Log("apply sub=" + (sub.Info?.Name ?? "null") + " itemSub=" + (Item.Submarine?.Info?.Name ?? "null") + " hulls=" + Hull.HullList.Count + " chars=" + Character.CharacterList.Count + " charLights=" + characterLights.Count);
            if (UseHullAmbient)
            {
                foreach (Hull hull in Hull.HullList)
                {
                    if (hull == null || hull.Submarine != sub) { continue; }
                    hull.AmbientLight = color;
                }
            }

            if (fillSub != sub)
            {
                RemoveFillLights();
                RemoveFlatLights();
                fillSub = sub;
            }

            if (UseFillLights && fillLights.Count == 0)
            {
                CreateFillLights(sub, color);
            }
            else if (!UseFillLights)
            {
                RemoveFillLights();
            }

            if (UseFlatLight && flatLights.Count == 0)
            {
                CreateFlatLights(sub, color);
            }
            else if (!UseFlatLight)
            {
                RemoveFlatLights();
            }

            if (!UseCharacterLight && characterLights.Count > 0)
            {
                RemoveCharacterLights();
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

#if CLIENT
        internal Color ZoneColor => new Color(
            (byte)Math.Clamp(R, 0, 255),
            (byte)Math.Clamp(G, 0, 255),
            (byte)Math.Clamp(B, 0, 255),
            (byte)Math.Clamp(A, 0, 255));

        private static void EnsurePatched()
        {
            if (harmony != null) { return; }
            harmony = new Harmony("aic.hullambient.global");
            harmony.Patch(
                AccessTools.Method(typeof(Level), nameof(Level.DrawBack),
                    new[] { typeof(GraphicsDevice), typeof(SpriteBatch), typeof(Camera) }),
                postfix: new HarmonyMethod(typeof(HullAmbientZone), nameof(LevelDrawBackPostfix)));

            // 手持物在光照贴图里是被画成纯黑剪影的，替换掉它才能让手持物亮起来
            harmony.Patch(
                AccessTools.Method(typeof(Item), nameof(Item.Draw),
                    new[] { typeof(SpriteBatch), typeof(bool), typeof(bool), typeof(Color?), typeof(float?), typeof(float?) }),
                prefix: new HarmonyMethod(typeof(HullAmbientZone), nameof(ItemDrawPrefix)));
        }

        /// <summary>只拦截光照贴图那一趟（back=true 且 overrideColor 是纯黑）的手持物剪影绘制。</summary>
        private static void ItemDrawPrefix(Item __instance, bool back, ref Color? overrideColor)
        {
            if (!back || !overrideColor.HasValue || overrideColor.Value != Color.Black) { return; }
            if (__instance?.ParentInventory?.Owner is not Character character) { return; }

            Submarine sub = character.Submarine;
            if (sub == null) { return; }

            foreach (HullAmbientZone zone in zones)
            {
                if (zone?.Item == null || zone.Item.Removed || !zone.BrightenHeldItems) { continue; }
                if (zone.Item.Submarine != sub) { continue; }

                int brightness = Math.Clamp(zone.HeldItemBrightness, 0, 255);
                if (brightness <= 0) { continue; }
                Color color = zone.ZoneColor;
                overrideColor = new Color(
                    (byte)Math.Clamp(color.R * brightness / 255, 0, 255),
                    (byte)Math.Clamp(color.G * brightness / 255, 0, 255),
                    (byte)Math.Clamp(color.B * brightness / 255, 0, 255),
                    (byte)255);
                return;
            }
        }

        /// <summary>
        /// 在 Level.DrawBack 之后（它每帧会用关卡参数覆盖 AmbientLight）补上本区域的设置：
        /// 这样全局环境光/关闭光照只影响玩家所在的潜艇，不用生成任何真实光源。
        /// </summary>
        private static void LevelDrawBackPostfix()
        {
            if (zones.Count == 0) { return; }

            bool anyDisableLighting = false;
            for (int i = zones.Count - 1; i >= 0; i--)
            {
                HullAmbientZone zone = zones[i];
                if (zone?.Item == null || zone.Item.Removed) { zones.RemoveAt(i); continue; }
                if (zone.DisableLighting) { anyDisableLighting = true; }
            }
            if (zones.Count == 0) { return; }

            Submarine sub = Character.Controlled?.Submarine;
            if (sub == null) { return; }

            Color? ambient = null;
            bool disableLighting = false;
            foreach (HullAmbientZone zone in zones)
            {
                if (zone.Item?.Submarine != sub) { continue; }
                if (zone.UseGlobalAmbient) { ambient = zone.ZoneColor; }
                if (zone.DisableLighting) { disableLighting = true; }
            }

            if (ambient.HasValue) { GameMain.LightManager.AmbientLight = ambient.Value; }
            if (anyDisableLighting) { GameMain.LightManager.LightingEnabled = !disableLighting; }
        }

        private void CreateFillLights(Submarine sub, Color color)
        {
            float radius = MathF.Max(200f, FillRadius);
            float spacing = MathF.Max(200f, FillSpacing);
            float range = MathF.Max(200f, FillRange);
            Vector2 center = Item.WorldPosition;
            Color lightColor = new Color(color.R, color.G, color.B, (byte)255);

            int steps = Math.Max(1, (int)MathF.Ceiling(radius * 2f / spacing));
            if (steps > 16) { steps = 16; }

            for (int x = 0; x <= steps; x++)
            {
                for (int y = 0; y <= steps; y++)
                {
                    if (fillLights.Count >= 64) { return; }
                    float px = center.X - radius + x * spacing;
                    float py = center.Y - radius + y * spacing;
                    var light = new LightSource(new Vector2(px, py), range, lightColor, sub, true)
                    {
                        CastShadows = false
                    };
                    fillLights.Add(light);
                }
            }
        }

        private void CreateFlatLights(Submarine sub, Color color)
        {
            float radius = MathF.Max(500f, FlatLightRadius);
            float spacing = MathF.Max(500f, FlatLightSpacing);
            float range = MathF.Max(500f, FlatLightRange);
            Vector2 center = Item.WorldPosition;
            Color lightColor = new Color(color.R, color.G, color.B, (byte)255);

            int steps = Math.Max(1, (int)MathF.Ceiling(radius * 2f / spacing));
            if (steps > 12) { steps = 12; }

            LightSourceParams parameters = BuildFlatParams();
            for (int x = 0; x <= steps; x++)
            {
                for (int y = 0; y <= steps; y++)
                {
                    if (flatLights.Count >= 24) { return; }
                    Vector2 position = new Vector2(center.X - radius + x * spacing, center.Y - radius + y * spacing);
                    LightSource light = parameters != null
                        ? new LightSource(parameters)
                        : new LightSource(position, range, lightColor, sub, false);
                    light.Position = position;
                    light.Range = range;
                    light.Color = lightColor;
                    light.CastShadows = false;
                    light.ParentSub = sub;
                    GameMain.LightManager.AddLight(light);
                    flatLights.Add(light);
                }
            }
            Log("flat lights created: " + flatLights.Count + " customParams=" + (parameters != null));
        }

        private LightSourceParams BuildFlatParams()
        {
            if (flatParams != null || flatParamsFailed) { return flatParams; }
            try
            {
                ContentPackage package = Item?.Prefab?.ConfigElement?.ContentPackage;
                if (package == null)
                {
                    flatParamsFailed = true;
                    Log("flat light params failed: no content package on prefab");
                    return null;
                }
                XElement element = XElement.Parse(
                    "<LightSourceParams><lighttexture texture=\"Map/flatlight.png\" origin=\"0.5,0.5\" size=\"1,1\" /></LightSourceParams>");
                flatParams = new LightSourceParams(new ContentXElement(package, element));
                Log("flat light params ok");
            }
            catch (Exception e)
            {
                flatParamsFailed = true;
                Log("flat light params failed: " + e.Message);
            }
            return flatParams;
        }

        private void RemoveFlatLights()
        {
            if (flatLights.Count == 0) { return; }
            LightManager manager = GameMain.LightManager;
            foreach (LightSource light in flatLights)
            {
                if (light == null) { continue; }
                manager?.RemoveLight(light);
            }
            flatLights.Clear();
        }

        /// <summary>每个角色身后挂一盏跟随的小光源，让角色和手持物进入正常光照路径。</summary>
        private void UpdateCharacterLights(Submarine sub)
        {
            Color color = ZoneColor;
            float intensity = Math.Clamp(CharacterLightIntensity, 0, 255) / 255f;
            Color lightColor = new Color(
                (byte)Math.Clamp((int)(color.R * intensity), 0, 255),
                (byte)Math.Clamp((int)(color.G * intensity), 0, 255),
                (byte)Math.Clamp((int)(color.B * intensity), 0, 255),
                (byte)255);

            LightManager manager = GameMain.LightManager;

            // 先清理离开 sub / 已移除的角色
            List<Character> stale = null;
            foreach (KeyValuePair<Character, LightSource> pair in characterLights)
            {
                Character character = pair.Key;
                if (character == null || character.Removed || character.Submarine != sub)
                {
                    (stale ??= new List<Character>()).Add(character);
                    continue;
                }
                pair.Value.Position = character.WorldPosition;
                pair.Value.Range = MathF.Max(50f, CharacterLightRange);
                pair.Value.Color = lightColor;
            }
            if (stale != null)
            {
                foreach (Character character in stale)
                {
                    if (character != null && characterLights.TryGetValue(character, out LightSource light))
                    {
                        manager?.RemoveLight(light);
                        characterLights.Remove(character);
                    }
                }
            }

            // 再给 sub 内的角色补灯
            foreach (Character character in Character.CharacterList)
            {
                if (character == null || character.Removed || character.Submarine != sub) { continue; }
                if (characterLights.ContainsKey(character)) { continue; }
                var light = new LightSource(character.WorldPosition, MathF.Max(50f, CharacterLightRange), lightColor, sub, true)
                {
                    CastShadows = false
                };
                characterLights[character] = light;
                Log("char light+ " + character.Name + " pos=" + character.WorldPosition + " range=" + light.Range + " sub=" + (character.Submarine?.Info?.Name ?? "null"));
            }
        }

        private void RemoveCharacterLights()
        {
            if (characterLights.Count == 0) { return; }
            LightManager manager = GameMain.LightManager;
            foreach (LightSource light in characterLights.Values)
            {
                if (light == null) { continue; }
                manager?.RemoveLight(light);
            }
            characterLights.Clear();
        }

        private void RemoveFillLights()
        {
            if (fillLights.Count == 0) { return; }
            LightManager manager = GameMain.LightManager;
            foreach (LightSource light in fillLights)
            {
                if (light == null) { continue; }
                manager?.RemoveLight(light);
            }
            fillLights.Clear();
            fillSub = null;
        }
#endif
    }
}
