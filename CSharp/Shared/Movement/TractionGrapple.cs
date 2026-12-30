using System;
using System.Collections.Generic;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using System.Linq;
using FarseerPhysics;
using Microsoft.Xna.Framework;
#if CLIENT
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
#endif

namespace AIC.Components
{
    class GrappleForceControl : ItemComponent, IClientSerializable, IServerSerializable
    {
        [Serialize(1f, IsPropertySaveable.No)]
        public float GravityMultiplier { get; set; }
        [Serialize(true, IsPropertySaveable.Yes)]
        public bool WinchMode { get; set; }
        public GrappleForceControl(Item item, ContentXElement element) : base(item, element)
        {
#if CLIENT
            IsActive = true;
#endif
        }

        private bool IsHeldBy(Character character) => character != null && !character.Removed
            && !character.IsDead && character.HeldItems.Contains(Item)
            && !LimbCryostasis.IsGripFrozen(character, Item);

#if CLIENT
        public override void Update(float deltaTime, Camera cam) => ReadWheel(deltaTime);

        // Condition is zero throughout recharge; controls must continue while the gun is 'broken'.
        public override void UpdateBroken(float deltaTime, Camera cam) => Update(deltaTime, cam);

        private int? previousWheel;
        private int wheelRemainder;
        private bool dirty;
        private float sendTimer;
        private void ReadWheel(float deltaTime)
        {
            int wheel = Mouse.GetState().ScrollWheelValue;
            int difference = previousWheel.HasValue ? wheel - previousWheel.Value : 0;
            previousWheel = wheel;
            var user = Character.Controlled;
            if (!IsHeldBy(user)) { wheelRemainder = 0; dirty = false; return; }
            if (user.IsKeyDown(InputType.Aim) && GUI.KeyboardDispatcher.Subscriber == null && !GUI.InputBlockingMenuOpen)
            {
                wheelRemainder += difference;
                int steps = wheelRemainder / 120;
                if (steps != 0)
                {
                    wheelRemainder -= steps * 120;
                    GravityMultiplier = MathHelper.Clamp(GravityMultiplier + steps * 0.25f, 0.25f, 3f);
                    dirty = true;
                }
            }
            else wheelRemainder = 0;
            sendTimer -= deltaTime;
            if (dirty && sendTimer <= 0)
            {
                if (GameMain.NetworkMember?.IsClient == true) Item.CreateClientEvent(this);
                dirty = false;
                sendTimer = 0.1f;
            }
        }
        public override void DrawHUD(SpriteBatch spriteBatch, Character character)
        {
            if (character != Character.Controlled || !IsHeldBy(character)) return;
            GUI.DrawString(spriteBatch, new Vector2(40, 180),
                WinchMode ? $"收放速度 {GravityMultiplier:0.00} 倍 · W 收绳 / S 放绳 · A/D 摆荡或跳离墙面"
                    : $"钩锁拉力 {GravityMultiplier:0.00} × 重力 · 持续牵引", Color.Cyan);
        }
        public void ClientEventWrite(IWriteMessage msg, NetEntityEvent.IData extraData = null)
            => msg.WriteByte((byte)MathHelper.Clamp((int)Math.Round(GravityMultiplier * 4), 1, 12));
        public void ClientEventRead(IReadMessage msg, float sendingTime)
        {
            int step = msg.ReadByte();
            if (step >= 1 && step <= 12 && !dirty) GravityMultiplier = step * 0.25f;
        }
#endif
#if SERVER
        public void ServerEventRead(IReadMessage msg, Client client)
        {
            int step = msg.ReadByte();
            if (step < 1 || step > 12 || !IsHeldBy(client?.Character)) return;
            GravityMultiplier = step * 0.25f;
            Item.CreateServerEvent(this);
        }
        public void ServerEventWrite(IWriteMessage msg, Client client, NetEntityEvent.IData extraData = null)
            => msg.WriteByte((byte)MathHelper.Clamp((int)Math.Round(GravityMultiplier * 4), 1, 12));
#endif
    }
    // Dedicated hook component: no mode or launch-time patch required.
    partial class GrapplePullAssist : ItemComponent
    {
        private static readonly Identifier ReleaseId = "aic_ground_adhesion_release".ToIdentifier();
        private static readonly Dictionary<Character, GrapplePullAssist> attached = new();
        private float paidOutLength = -1;
        private Character wearer;
        private Submarine wearerSpace;
        private Vector2 previousAnchor;
        private bool anchorReady, wasWinch;
        private SwingPump swingPump;
        private readonly GrappleWinchConstraint winchConstraint = new();
        internal static GrapplePullAssist For(Character c) => c != null && attached.TryGetValue(c, out var hook)
            && !hook.Item.Removed ? hook : null;
        internal static bool Attached(Character c) => For(c) != null;
        internal static void ClearAll()
        {
            foreach (var hook in attached.Values.ToArray()) hook.Release();
            attached.Clear();
        }
        internal void Release()
        {
            if (wearer != null && attached.TryGetValue(wearer, out var current) && current == this) attached.Remove(wearer);
            winchConstraint.Release();
            ReleasePose(); wearer = null; anchorReady = false; paidOutLength = -1; swingPump = default;
        }
        protected override void RemoveComponentSpecific() { Release(); base.RemoveComponentSpecific(); }
        public GrapplePullAssist(Item item, ContentXElement element) : base(item, element) { IsActive = true; }
        public override void Update(float deltaTime, Camera cam)
        {
            var rope = Item.GetComponent<Rope>();
            var projectile = Item.GetComponent<Projectile>();
            if (rope == null || projectile == null || Item.Removed || Item.ParentInventory != null) { Release(); return; }
            // Native Rope does not pull a standing character toward a static structure in every branch.
            // Keep its attachment/snap behavior, but own the force so it cannot be applied twice.
            rope.SourcePullForce = 0;
            var user = projectile.User ?? projectile.Attacker;
            if (rope.Snapped || !rope.IsActive || !projectile.IsStuckToTarget
                || user == null || !MovementState.Conscious(user) || !user.AllowInput || user.IsClimbing
                || user.AnimController is not HumanoidAnimController
                || !user.IsKeyDown(InputType.Aim)
                || projectile.Launcher?.ParentInventory?.Owner != user
                || !user.HeldItems.Contains(projectile.Launcher)
                || LimbCryostasis.IsGripFrozen(user, projectile.Launcher))
            { Release(); return; }
            var collider = user.AnimController.Collider;
            if (collider == null || !collider.Enabled) { Release(); return; }
            // Convert both ends to world display space; the two entities may be in different submarines.
            Vector2 center = ConvertUnits.ToDisplayUnits(collider.SimPosition) + (user.Submarine?.Position ?? Vector2.Zero);
            Vector2 anchor = Item.WorldPosition;
            Vector2 difference = anchor - center;
            float distance = difference.Length();
            if (!float.IsFinite(distance) || distance < 1 || distance > rope.MaxLength) { Release(); return; }
            if (wearer != user || wearerSpace != user.Submarine)
            {
                Release(); wearer = user; wearerSpace = user.Submarine;
                if (attached.TryGetValue(user, out var previous) && previous != this) previous.Release();
                attached[user] = this;
            }
            float dt = MathHelper.Clamp(deltaTime, 0.001f, 0.05f);
            Vector2 anchorVelocity = anchorReady ? ConvertUnits.ToSimUnits(anchor - previousAnchor) / dt : Vector2.Zero;
            previousAnchor = anchor; anchorReady = true;
            if (anchorVelocity.LengthSquared() > 40000) { Release(); return; } // Teleport: never turn it into an impulse.
            Vector2 carrier = user.Submarine?.Velocity ?? Vector2.Zero;
            var control = projectile.Launcher.GetComponent<GrappleForceControl>();
            bool winch = control?.WinchMode == true;
            float multiplier = MathHelper.Clamp(control?.GravityMultiplier ?? 1f, 0.25f, 3f);
            if (paidOutLength < 0 || winch != wasWinch) paidOutLength = MathHelper.Clamp(distance, 80, Math.Max(80, rope.MaxLength));
            wasWinch = winch;
            int reel = (user.IsKeyDown(InputType.Down) ? 1 : 0) - (user.IsKeyDown(InputType.Up) ? 1 : 0);
            float previousLength = paidOutLength;
            if (winch) paidOutLength = MathHelper.Clamp(paidOutLength + reel * 200f * multiplier * dt, 80, Math.Max(80, rope.MaxLength));
            float lengthRate = ConvertUnits.ToSimUnits(paidOutLength - previousLength) / dt;
            // MaxLength is the native break distance, not a winch setting. Keep
            // it unchanged: shortening it would immediately snap a taut rope.
            Vector2 direction = difference / distance;
            bool taut = !winch || distance >= paidOutLength - 4;
            UpdateWall(user, direction, taut, dt);
            if (MagneticBoots.Get(user)?.WallWalk.Active == true)
            { winchConstraint.Release(); paidOutLength = Math.Max(paidOutLength, distance); return; }
            if (!winch || WallAttached || !SurfaceMotion.Simulate(user)) winchConstraint.Release();
            center = ConvertUnits.ToDisplayUnits(collider.SimPosition) + (user.Submarine?.Position ?? Vector2.Zero);
            difference = anchor - center; distance = difference.Length();
            if (distance < 1) return;
            direction = difference / distance;
            if (SurfaceMotion.Simulate(user))
            {
                var a = (HumanoidAnimController)user.AnimController;
                if (WallAttached)
                {
                    MoveOnWall(a, direction, lengthRate, dt, winch ? 0 : multiplier);
                    // Re-arm swinging only after the player releases the jump-off key.
                    swingPump.Reset((int)SurfaceMotion.Input(user).X);
                }
                else if (winch)
                {
                    Vector2 velocity = collider.LinearVelocity + carrier - anchorVelocity;
                    winchConstraint.Update(GameMain.World, collider.FarseerBody,
                        ConvertUnits.ToSimUnits(anchor - (user.Submarine?.Position ?? Vector2.Zero)),
                        anchorVelocity - carrier, ConvertUnits.ToSimUnits(paidOutLength));
                    if (taut && !a.OnGround)
                    {
                        int input = (int)SurfaceMotion.Input(user).X;
                        Vector2 tangent = Vector2.UnitX - direction * direction.X;
                        if (tangent.LengthSquared() > 0.01f)
                        {
                            tangent.Normalize();
                            float along = Vector2.Dot(velocity, tangent);
                            float drive = swingPump.Update(input, dt);
                            // Limit input energy below an overhead swing. Natural external momentum is not teleported away.
                            drive = SwingAcceleration(drive, along, -direction,
                                ConvertUnits.ToSimUnits(distance), GameMain.World.Gravity.Length());
                            SurfaceMotion.Bodies(a, b => b.ApplyForce(tangent * (drive * b.Mass)));
                        }
                    }
                    else swingPump.Reset((int)SurfaceMotion.Input(user).X);
                }
                else if (distance > 80)
                    SurfaceMotion.Bodies(a, b => b.ApplyForce(direction * (Math.Max(GameMain.World.Gravity.Length(), 9.82f) * multiplier * b.Mass)));
            }
            if (GameMain.NetworkMember?.IsClient == true) return;
            var health = user.CharacterHealth;
            var existing = health.GetAffliction(ReleaseId);
            if (existing != null) existing.Strength = Math.Max(existing.Strength, 0.3f);
            else if (AfflictionPrefab.Prefabs.TryGet(ReleaseId, out var prefab))
                health.ApplyAffliction(null, prefab.Instantiate(0.3f));
        }

        // Hidden Deep's on-rope state starts a finite rockForceTimer on a left/right change.
        // Use a small, finite kick here too: holding one direction cannot keep injecting energy.
        internal struct SwingPump
        {
            private int previous;
            private float remaining;
            internal void Reset(int input) { previous = input; remaining = 0; }
            internal float Update(int input, float dt)
            {
                if (input != previous) remaining = input == 0 ? 0 : 65f / 60f;
                previous = input;
                float strength = Math.Min(1, remaining / 0.2f);
                remaining = Math.Max(0, remaining - dt);
                return input * strength * 0.9f;
            }
        }
        internal static float SwingAcceleration(float drive, float speed, Vector2 outward, float length, float gravity)
        {
            if (drive * speed > 0 && gravity > 0.1f)
            {
                float maximumEnergy = gravity * Math.Max(length, 0.1f) * (1 - (float)Math.Cos(MathHelper.ToRadians(70)));
                float energy = 0.5f * speed * speed + gravity * length * Math.Max(0, 1 + outward.Y);
                drive *= MathHelper.Clamp((maximumEnergy - energy) / Math.Max(0.5f, maximumEnergy * 0.15f), 0, 1);
            }
            return drive - speed * 0.035f;
        }
    }
}
