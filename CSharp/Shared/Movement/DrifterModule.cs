using System;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;

namespace AIC.Components
{
    // The resource belongs to the removable module, not to its current backpack.
    internal sealed class DrifterModule : ItemComponent, IServerSerializable
    {
        [Serialize(60f, IsPropertySaveable.Yes)] public float Charge { get; set; } = 60;
        [Serialize(false, IsPropertySaveable.Yes)] public bool Exhausted { get; set; }
        [Serialize(0f, IsPropertySaveable.Yes)] public float RecoveryDelay { get; set; }
        internal ChrononStasis Field;
        private float syncTimer;
        internal bool Ready => !Exhausted && Charge > 0 && Item.Condition > 0 && !Item.Removed;
        public DrifterModule(Item item, ContentXElement element) : base(item, element) { IsActive = true; }
        internal void Stop()
        {
            Field = null;
            RecoveryDelay = Exhausted ? 0 : 1;
            Sync();
        }
        // Split out the clock so a frame crossing the recovery delay only restores its remainder.
        internal void Tick(float dt, bool active)
        {
            Charge = Math.Clamp(Charge, 0, 60);
            if (active)
            {
                Charge = Math.Max(0, Charge - 2 * dt);
                RecoveryDelay = 1;
                if (Charge <= 0) { Exhausted = true; RecoveryDelay = 0; }
            }
            else
            {
                float recovery = Math.Max(0, dt - RecoveryDelay);
                RecoveryDelay = Math.Max(0, RecoveryDelay - dt);
                Charge = Math.Min(60, Charge + recovery * (Exhausted ? 1.5f : 1));
                if (Charge >= 60) Exhausted = false;
            }
        }
        public override void Update(float dt, Camera cam)
        {
            if (GameMain.NetworkMember?.IsClient == true) return;
            bool active = Field?.ZeroActive == true;
            if (active && Field.ZeroModule != this) { Field.StopZero(); active = false; }
            Tick(dt, active);
            if (active && (Exhausted || Item.Condition <= 0)) Field?.StopZero();
            syncTimer -= dt;
            if (syncTimer <= 0 && (active || Charge < 60 || Charge != lastCharge))
            { syncTimer = 0.5f; lastCharge = Charge; Sync(); }
        }
        private float lastCharge = -1;
        public override void UpdateBroken(float dt, Camera cam) => Update(dt, cam);
        protected override void RemoveComponentSpecific()
        { Field?.StopZero(); base.RemoveComponentSpecific(); }
        private void Sync()
        {
#if SERVER
            Item.CreateServerEvent(this);
#endif
        }
#if SERVER
        public void ServerEventWrite(IWriteMessage msg, Client client, NetEntityEvent.IData extraData = null)
        { msg.WriteSingle(Charge); msg.WriteBoolean(Exhausted); msg.WriteSingle(RecoveryDelay); }
#endif
#if CLIENT
        public void ClientEventRead(IReadMessage msg, float sendingTime)
        { Charge = msg.ReadSingle(); Exhausted = msg.ReadBoolean(); RecoveryDelay = msg.ReadSingle(); }
#endif
    }
}
