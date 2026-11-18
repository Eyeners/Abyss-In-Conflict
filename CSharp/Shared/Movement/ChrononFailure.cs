using System;
using System.Collections.Generic;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.LuaCs;
using Barotrauma.Networking;
using FarseerPhysics.Dynamics;
using HarmonyLib;
using Microsoft.Xna.Framework;
#if CLIENT
using Microsoft.Xna.Framework.Graphics;
#endif

namespace AIC.Components
{
    internal sealed class ChrononFailure : ItemComponent, IServerSerializable
    {
        [Serialize(0.05f, IsPropertySaveable.No)] public float MisfireChance { get; set; }
        [Serialize(false, IsPropertySaveable.Yes)] public bool FailureTriggered { get; set; }
        [Serialize(false, IsPropertySaveable.Yes)] public bool FailureLatched { get; set; }
        private readonly BackpackHitbox hitbox = new();
        internal static readonly HashSet<ChrononFailure> Live = new();
        private Character victim;
        private Submarine anchor;
        private Vector2 origin, direction;
        private float elapsed, previousStun;
        private const float SettleTime = 0.28f;
        private float poseAngle, facing;
        private byte stage;
        private bool misfire;
        private bool Authority => GameMain.NetworkMember?.IsClient != true;
        internal static bool Holding(Character c)
        {
            foreach (var f in Live)
                if (f.victim == c && f.stage == 2 && f.FailureLatched && !f.Item.Removed
                    && c?.Inventory?.GetItemInLimbSlot(InvSlotType.Bag) == f.Item) return true;
            return false;
        }
        internal static bool AnyHolding
        { get { foreach (var f in Live) if (f.stage == 2 && f.FailureLatched) return true; return false; } }
        internal static bool AnyVisible
        { get { foreach (var f in Live) if (f.stage != 0) return true; return false; } }
        public ChrononFailure(Item item, ContentXElement element) : base(item, element)
        { IsActive = true; Live.Add(this); }
        internal void Damaged(float oldCondition)
        {
            if (!Authority || Item.Condition >= oldCondition || FailureLatched
                || Item.ParentInventory?.Owner is not Character user || user.Inventory?.GetItemInLimbSlot(InvSlotType.Bag) != Item) return;
            if (Rand.Range(0f, 1f) < MisfireChance) misfire = true;
        }
        public override void UpdateBroken(float dt, Camera cam) => Update(dt, cam);
        public override void Update(float dt, Camera cam)
        {
            var user = Item.ParentInventory?.Owner as Character;
            bool worn = user != null && !user.Removed && user.Inventory?.GetItemInLimbSlot(InvSlotType.Bag) == Item;
            hitbox.Update(Item, worn ? user : null);
            if (!worn || (victim != null && victim != user))
            { if (stage != 0 || FailureLatched) ClearFailure(); misfire = false; return; }
            if (Authority && !FailureTriggered && Item.ConditionPercentage < 10)
            { Begin(user); misfire = false; }
            else if (Authority && misfire)
            { misfire = false; Item.GetComponent<ChrononStasis>()?.FaultRelease(user); }
            // Restore a saved latched failure without producing another explosion.
            if (FailureLatched && victim == null)
            {
                victim = user; anchor = user.Submarine; origin = user.WorldPosition - (anchor?.Position ?? Vector2.Zero);
                direction = Vector2.UnitX; elapsed = SettleTime; stage = 2;
                if (Authority) { user.SetStun(3); Sync(); }
            }
            if (stage != 1) return;
            if (Authority) BalancePose();
            elapsed = Math.Min(SettleTime, elapsed + dt);
            if (elapsed >= SettleTime)
            { stage = 2; if (Authority) Sync(); }
        }
        private void Begin(Character user)
        {
            FailureTriggered = FailureLatched = true; victim = user; stage = 1; elapsed = 0;
            if (Item.GetComponent<ChrononPack>() is ChrononPack pack && pack.Dashing) pack.Stop();
            Item.GetComponent<ChrononStasis>()?.StopZero();
            anchor = user.Submarine;
            var torso = user.AnimController?.GetLimb(LimbType.Torso);
            Vector2 rear = torso == null ? Vector2.Zero : Vector2.Transform(new Vector2(-28 * user.AnimController.Dir, 0), Matrix.CreateRotationZ(torso.Rotation));
            origin = (torso?.WorldPosition ?? user.WorldPosition) + rear - (anchor?.Position ?? Vector2.Zero);
            var frame = MovementState.Frame(user);
            poseAngle = frame.Angle; facing = user.AnimController.Dir;
            direction = frame.Right * facing;
            previousStun = user.Stun;
            user.SetStun(3);
            var boots = MagneticBoots.Get(user);
            if (boots != null) { boots.WallWalk.Reset(); boots.Release(); }
            var collider = user.AnimController.Collider;
            void Kick(PhysicsBody body)
            {
                if (body == null || body.Removed) return;
                body.LinearVelocity = direction * 1.8f + frame.Up * 0.8f;
                body.AngularVelocity *= 0.15f;
            }
            Kick(collider);
            foreach (var limb in user.AnimController.Limbs)
                if (!limb.Removed && !limb.IsSevered && limb.body != collider)
                    Kick(limb.body);
            var prefab = ItemPrefab.Find(null, "aic_chronon_failure_blast".ToIdentifier());
            if (prefab != null && Entity.Spawner != null)
                Entity.Spawner.AddItemToSpawnQueue(prefab, origin, anchor);
            Sync();
        }
        private void BalancePose()
        {
            if (victim?.AnimController is not HumanoidAnimController a) return;
            var frame = SurfaceFrame.FromAngle(poseAngle);
            float scale = Math.Clamp(a.RagdollParams.JointScale / 0.5f, 0.5f, 2);
            Vector2 hip = a.Collider.SimPosition;
            float lean = poseAngle - facing * 0.38f;
            void Hold(LimbType type, Vector2 target, float angle)
            {
                var limb = a.GetLimb(type);
                if (limb?.body == null || limb.Removed || limb.IsSevered || limb.Disabled) return;
                limb.body.MoveToPos(target, 14);
                limb.body.SmoothRotate(angle, Math.Max(1, limb.Mass) * 35);
            }
            a.Collider.SmoothRotate(poseAngle, Math.Max(1, a.Collider.Mass) * 30);
            Hold(LimbType.Waist, hip, poseAngle - facing * 0.12f);
            Vector2 chest = hip + frame.World(new Vector2(facing * 0.12f, 0.28f) * scale);
            Hold(LimbType.Torso, chest, lean);
            Hold(LimbType.Head, chest + frame.World(new Vector2(facing * 0.12f, 0.33f) * scale), poseAngle - facing * 0.18f);
            var p = a.CurrentSwimParams;
            if (p == null) return;
            for (int i = 0; i < 2; i++)
            {
                var hand = a.GetLimb(i == 0 ? LimbType.LeftHand : LimbType.RightHand);
                if (hand != null && !hand.Removed && !hand.IsSevered && !hand.Disabled)
                    a.HandIK(hand, chest + frame.World(new Vector2(facing * (i == 0 ? 0.48f : 0.34f), i == 0 ? 0.16f : 0.38f) * scale),
                        p.ArmMoveStrength * 1.5f, p.HandMoveStrength * 1.5f);
                var foot = a.GetLimb(i == 0 ? LimbType.LeftFoot : LimbType.RightFoot);
                if (foot != null && !foot.Removed && !foot.IsSevered && !foot.Disabled && SurfaceMotion.HealthyLeg(a, i))
                    a.FootIK(foot, hip + frame.World(new Vector2(facing * (i == 0 ? -0.10f : 0.08f) * scale,
                        -(a.upperLegLength + a.lowerLegLength) * 0.83f)), p.LegTorque, p.FootTorque, p.FootAngleInRadians);
            }
        }
        private void ClearFailure()
        {
            var previous = victim;
            FailureLatched = false; stage = 0; victim = null; elapsed = 0;
            ChrononFreeze.ReleaseFailure(previous);
            if (Authority && previous?.Removed == false)
            {
                previous.SetStun(Math.Max(0, previousStun - SettleTime));
                if (!ChrononStasis.ShouldFreeze(previous) && previous.AnimController != null)
                {
                    var collider = previous.AnimController.Collider;
                    if (collider != null) { collider.LinearVelocity = Vector2.Zero; collider.AngularVelocity = 0; }
                    foreach (var limb in previous.AnimController.Limbs)
                        if (!limb.IsSevered && limb.body != null)
                        { limb.body.LinearVelocity = Vector2.Zero; limb.body.AngularVelocity = 0; }
                }
            }
            if (Authority && !Item.Removed) Sync();
        }
        protected override void RemoveComponentSpecific()
        { ClearFailure(); hitbox.Release(); Live.Remove(this); base.RemoveComponentSpecific(); }
        internal static void ClearAll()
        {
            foreach (var failure in new List<ChrononFailure>(Live))
            { failure.ClearFailure(); failure.hitbox.Release(); }
            Live.Clear();
        }
        private void Sync()
        {
#if SERVER
            Item.CreateServerEvent(this);
#endif
        }
#if SERVER
        public void ServerEventWrite(IWriteMessage msg, Client client, NetEntityEvent.IData extraData = null)
        {
            msg.WriteByte(stage); msg.WriteBoolean(FailureTriggered); msg.WriteBoolean(FailureLatched);
            msg.WriteUInt16(victim?.ID ?? 0); msg.WriteUInt16(anchor?.ID ?? 0);
            msg.WriteSingle(origin.X); msg.WriteSingle(origin.Y); msg.WriteSingle(direction.X); msg.WriteSingle(direction.Y); msg.WriteSingle(elapsed);
            var limbs = victim?.AnimController?.Limbs;
            msg.WriteUInt16((ushort)(stage == 2 && limbs != null ? limbs.Length + 1 : 0));
            if (stage == 2 && limbs != null)
                for (int i = -1; i < limbs.Length; i++)
                {
                    var body = i < 0 ? victim.AnimController.Collider : limbs[i].body;
                    bool valid = body != null && !body.Removed && (i < 0 || !limbs[i].IsSevered);
                    msg.WriteBoolean(valid);
                    if (valid) { msg.WriteSingle(body.SimPosition.X); msg.WriteSingle(body.SimPosition.Y); msg.WriteSingle(body.Rotation); }
                }
        }
#endif
#if CLIENT
        public void ClientEventRead(IReadMessage msg, float sendingTime)
        {
            var previous = victim;
            stage = msg.ReadByte(); FailureTriggered = msg.ReadBoolean(); FailureLatched = msg.ReadBoolean();
            victim = Entity.FindEntityByID(msg.ReadUInt16()) as Character; anchor = Entity.FindEntityByID(msg.ReadUInt16()) as Submarine;
            origin = new Vector2(msg.ReadSingle(), msg.ReadSingle()); direction = new Vector2(msg.ReadSingle(), msg.ReadSingle()); elapsed = msg.ReadSingle();
            int count = msg.ReadUInt16();
            if (stage == 0) ChrononFreeze.ReleaseFailure(previous);
            else ChrononFreeze.ReleaseFailure(victim, force: true);
            for (int i = 0; i < count; i++)
            {
                if (!msg.ReadBoolean()) continue;
                var p = new Vector2(msg.ReadSingle(), msg.ReadSingle()); float rotation = msg.ReadSingle();
                var anim = victim?.AnimController;
                var body = i == 0 ? anim?.Collider : anim != null && i - 1 < anim.Limbs.Length && !anim.Limbs[i - 1].IsSevered ? anim.Limbs[i - 1].body : null;
                if (body?.Removed == false) body.SetTransform(p, rotation, true);
            }
        }
        internal void Draw(SpriteBatch batch, Camera camera)
        {
            if (stage == 0 || victim == null) return;
            float t = Math.Clamp(elapsed / SettleTime, 0, 1);
            Vector2 start = origin + (anchor?.DrawPosition ?? Vector2.Zero);
            float heading = MathF.Atan2(direction.Y, direction.X);
            // Procedural particles use the same stopped clock as the pose. No global particle timer is paused.
            float Noise(int seed)
            {
                uint x = unchecked((uint)(seed + Item.ID * 7919));
                x ^= x >> 16; x *= 0x7feb352d; x ^= x >> 15; x *= 0x846ca68b; x ^= x >> 16;
                return (x & 65535) / 65535f;
            }
            for (int branch = 0; branch < 4; branch++)
            {
                Vector2 previous = start;
                float a = heading + (branch - 1.5f) * 0.55f + (Noise(branch * 61) - 0.5f) * 0.15f;
                Vector2 axis = new Vector2(MathF.Cos(a), MathF.Sin(a)), normal = new Vector2(-axis.Y, axis.X);
                float length = 245 + Noise(branch * 61 + 1) * 100;
                for (int j = 1; j <= 24; j++)
                {
                    float u = j / 24f;
                    int knot = j / 6;
                    float blend = (j % 6) / 6f;
                    float coarse = MathHelper.Lerp(Noise(branch * 61 + 10 + knot), Noise(branch * 61 + 11 + knot), blend) - 0.5f;
                    float jitter = (Noise(branch * 61 + 25 + j) - 0.5f) * 4;
                    Vector2 p = start + axis * (u * length * t) + normal * ((coarse * 55 + jitter) * Math.Min(1, u * 8) * t);
                    Vector2 from = camera.WorldToScreen(previous), to = camera.WorldToScreen(p);
                    Color color = Color.Lerp(new Color(245, 100, 12), new Color(255, 248, 155), u);
                    GUI.DrawLine(batch, from, to, color * 0.17f, width: (1 + u * 5) * camera.Zoom);
                    GUI.DrawLine(batch, from, to, color * 0.9f, width: (0.5f + u * 1.8f) * camera.Zoom);
                    previous = p;
                }
            }
            for (int i = 0; i < 32; i++)
            {
                float a = (i + Noise(500 + i) * 0.8f) * MathHelper.TwoPi / 32;
                Vector2 axis = new Vector2(MathF.Cos(a), MathF.Sin(a));
                Vector2 p = start + axis * ((40 + Noise(600 + i) * 105) * t);
                GUI.DrawLine(batch, camera.WorldToScreen(p - axis * (3 + Noise(700 + i) * 8)), camera.WorldToScreen(p),
                    Color.Lerp(Color.Orange, Color.LightYellow, (i % 5) / 4f), width: 1.5f * camera.Zoom);
            }
        }
#endif
    }

    public sealed class ChrononFailurePlugin : IAssemblyPlugin
    {
        private Harmony harmony;
        public void Initialize()
        {
            harmony = new Harmony("aic.chronon.failure");
            harmony.Patch(AccessTools.Method(typeof(Item), "SetCondition"), prefix: new HarmonyMethod(typeof(ChrononFailurePlugin), nameof(BeforeDamage)),
                postfix: new HarmonyMethod(typeof(ChrononFailurePlugin), nameof(AfterDamage)));
            foreach (string method in new[] { "OnProjectileCollision", "HandleProjectileCollision" })
                harmony.Patch(AccessTools.Method(typeof(Projectile), method), prefix: new HarmonyMethod(typeof(ChrononFailurePlugin), nameof(FilterHit)) { priority = Priority.First });
#if CLIENT
            harmony.Patch(AccessTools.Method(typeof(GameScreen), "Draw"), postfix: new HarmonyMethod(typeof(ChrononFailurePlugin), nameof(Draw)));
#endif
        }
        private static bool BeforeDamage(Item __instance, float value, out float __state)
        {
            __state = __instance.Condition;
            if (value >= __state || GameMain.NetworkMember?.IsClient == true) return true;
            var pack = __instance.GetComponent<ChrononPack>();
            return pack?.Dashing != true || ChrononPack.Equipped(__instance.ParentInventory?.Owner as Character) != pack;
        }
        private static void AfterDamage(Item __instance, float __state) => __instance.GetComponent<ChrononFailure>()?.Damaged(__state);
        private static bool FilterHit(Projectile __instance, Fixture target, ref bool __result)
        {
            var item = target.Body.UserData as Item ?? (target.Body.UserData as ItemComponent)?.Item;
            if (!EvasionCloak.IgnoreBackpack(__instance, item)) return true;
            __result = false; return false;
        }
#if CLIENT
        private static void Draw(GameScreen __instance, SpriteBatch spriteBatch)
        {
            if (!ChrononFailure.AnyVisible) return;
            spriteBatch.Begin();
            try { foreach (var failure in ChrononFailure.Live) failure.Draw(spriteBatch, __instance.Cam); }
            finally { spriteBatch.End(); }
        }
#endif
        public void Dispose() { harmony?.UnpatchSelf(); ChrononFailure.ClearAll(); }
        public void PreInitPatching() { }
        public void OnLoadCompleted() { }
    }
}
