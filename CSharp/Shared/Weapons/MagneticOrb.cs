using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using FarseerPhysics;
using HarmonyLib;
using Microsoft.Xna.Framework;
#if CLIENT
using Microsoft.Xna.Framework.Graphics;
using Barotrauma.Particles;
#endif

namespace AIC.Components
{
    internal sealed class MagneticOrbWeapon : BatteryHitscanWeapon
#if CLIENT
        , IClientSerializable
#endif
#if SERVER
        , IServerSerializable
#endif
    {
        [Serialize(0, IsPropertySaveable.No)] public int FiringMode { get; set; }
        [Serialize(0, IsPropertySaveable.No)] public int AmmoMode { get; set; }
        [Serialize(2400f, IsPropertySaveable.No)] public float PointingSpeed { get; set; }
        [Serialize("aic_magnetic_orb_grid_round", IsPropertySaveable.No)] public string GridProjectileIdentifier { get; set; }

        private readonly struct ModeState : ItemComponent.IEventData
        {
            internal readonly byte FiringMode;
            internal readonly byte AmmoMode;
            internal ModeState(int firingMode, int ammoMode)
            {
                FiringMode = (byte)Math.Clamp(firingMode, 0, 1);
                AmmoMode = (byte)Math.Clamp(ammoMode, 0, 1);
            }
        }

        private byte requestKind;
        private byte requestValue;

        public MagneticOrbWeapon(Item item, ContentXElement element) : base(item, element)
        {
            FiringMode = Math.Clamp(FiringMode, 0, 1);
            AmmoMode = Math.Clamp(AmmoMode, 0, 1);
        }

        internal bool IsFiringMode(int mode) => FiringMode == mode;
        internal bool IsAmmoMode(int mode) => AmmoMode == mode;

        protected override string SelectProjectileIdentifier(string projectileIdentifier) =>
            AmmoMode == 1 && !string.IsNullOrWhiteSpace(GridProjectileIdentifier)
                ? GridProjectileIdentifier : projectileIdentifier;

        internal void SelectFiringMode(int mode) => SelectMode(0, mode);
        internal void SelectAmmoMode(int mode) => SelectMode(1, mode);

        private void SelectMode(byte kind, int value)
        {
            value = Math.Clamp(value, 0, 1);
            int current = kind == 0 ? FiringMode : AmmoMode;
            if (current == value) return;
            if (kind == 0) FiringMode = value;
            else AmmoMode = value;
#if CLIENT
            if (GameMain.NetworkMember?.IsClient == true)
            {
                requestKind = kind;
                requestValue = (byte)value;
                Item.CreateClientEvent(this);
            }
#endif
#if SERVER
            if (GameMain.NetworkMember?.IsServer == true)
            {
                Item.CreateServerEvent(this, new ModeState(FiringMode, AmmoMode));
            }
#endif
        }

        protected override void OnProjectileLaunched(Projectile projectile, Character character,
            Vector2 targetWorld, float damageMultiplier)
        {
            projectile.Item.GetComponent<MagneticOrbRound>()?.Launch(character, targetWorld, damageMultiplier,
                Math.Clamp(FiringMode, 0, 1), Math.Clamp(AmmoMode, 0, 1), PointingSpeed);
        }

#if CLIENT
        public void ClientEventWrite(IWriteMessage msg, NetEntityEvent.IData extraData = null)
        { msg.WriteByte(requestKind); msg.WriteByte(requestValue); }

        public void ClientEventRead(IReadMessage msg, float sendingTime)
        {
            bool modeUpdate = msg.ReadBoolean();
            if (!modeUpdate) base.ClientEventRead(msg, sendingTime);
            FiringMode = Math.Clamp(msg.ReadByte(), (byte)0, (byte)1);
            AmmoMode = Math.Clamp(msg.ReadByte(), (byte)0, (byte)1);
        }
#endif

#if SERVER
        public void ServerEventRead(IReadMessage msg, Client client)
        {
            byte kind = msg.ReadByte();
            byte value = msg.ReadByte();
            Character user = client?.Character;
            if (kind > 1 || value > 1 || user == null || user.Removed
                || Item.ParentInventory?.Owner != user || user.Inventory == null) return;
            if (kind == 0) FiringMode = value;
            else AmmoMode = value;
            Item.CreateServerEvent(this, new ModeState(FiringMode, AmmoMode));
        }

        public void ServerEventWrite(IWriteMessage msg, Client client, NetEntityEvent.IData extraData = null)
        {
            ModeState? modeState = extraData is Item.ComponentStateEventData state
                && state.ComponentData is ModeState requested ? requested : null;
            msg.WriteBoolean(modeState.HasValue);
            if (modeState is not ModeState mode) base.ServerEventWrite(msg, client, extraData);
            msg.WriteByte(modeState?.FiringMode ?? (byte)Math.Clamp(FiringMode, 0, 1));
            msg.WriteByte(modeState?.AmmoMode ?? (byte)Math.Clamp(AmmoMode, 0, 1));
        }
#endif
    }

    internal sealed class MagneticOrbRound : ItemComponent, IServerSerializable
    {
        private static readonly Identifier InterceptableProjectileTag = "aic_interceptable_projectile".ToIdentifier();
        private static readonly Identifier EmpShotFilterTag = "aic_emp_shot_filter".ToIdentifier();

        [Serialize(6500f, IsPropertySaveable.No)] public float MaxRange { get; set; }
        [Serialize(2.4f, IsPropertySaveable.No)] public float FlightDuration { get; set; }
        [Serialize(5.5f, IsPropertySaveable.No)] public float Lifetime { get; set; }
        [Serialize(0.32f, IsPropertySaveable.No)] public float ArcCooldown { get; set; }
        [Serialize(450f, IsPropertySaveable.No)] public float ArcRange { get; set; }
        [Serialize(2, IsPropertySaveable.No)] public int BranchCount { get; set; }
        [Serialize(0.7f, IsPropertySaveable.No)] public float ArcDamageMultiplier { get; set; }
        [Serialize(2.6f, IsPropertySaveable.No)] public float ArcWidth { get; set; }
        [Serialize("aic_magnetic_orb_glow", IsPropertySaveable.No)] public string GlowParticle { get; set; }
        [Serialize(240f, IsPropertySaveable.No)] public float BurstRange { get; set; }
        [Serialize(0.075f, IsPropertySaveable.No)] public float FlickerInterval { get; set; }
        [Serialize(18f, IsPropertySaveable.No)] public float GridLifetime { get; set; }
        [Serialize(3000f, IsPropertySaveable.No)] public float GridLinkRange { get; set; }
        [Serialize(4f, IsPropertySaveable.No)] public float GridDamageTolerance { get; set; }
        [Serialize(0.35f, IsPropertySaveable.No)] public float GridDamageMultiplier { get; set; }
        [Serialize(0.8f, IsPropertySaveable.No)] public float GridDamageCooldown { get; set; }
        [Serialize(4, IsPropertySaveable.No)] public int AnimationColumns { get; set; }
        [Serialize(4, IsPropertySaveable.No)] public int AnimationRows { get; set; }
        [Serialize(0.8f, IsPropertySaveable.No)] public float AnimationDuration { get; set; }

        private readonly Attack arcAttack;
        private readonly List<ArcTarget> arcCandidates = new();
        private readonly List<GridLink> gridLinks = new();
        private readonly List<Item> gridItemCandidates = new();
        private static readonly HashSet<MagneticOrbRound> gridNodes = new();
        private static readonly Dictionary<GridDamageKey, double> gridLastDamageTime = new();
        private static readonly Dictionary<GridItemDamageKey, double> gridItemLastDamageTime = new();
        private static double nextGridDamageCleanup;
#if CLIENT
        private sealed class ArcVisual
        {
            internal readonly Vector2[] Points;
            internal readonly double EndTime;
            internal readonly float Duration;
            internal readonly float Width;
            internal ArcVisual(Vector2[] points, double endTime, float duration, float width)
            { Points = points; EndTime = endTime; Duration = duration; Width = width; }
        }
        private static readonly List<ArcVisual> activeArcs = new();
        private static Harmony arcHarmony;
        private static int arcVisualSequence;
#endif
        private Character attacker;
        private CharacterTeamType attackerTeam;
        private Vector2 origin;
        private Vector2 destination;
        private Vector2 direction;
        private float flightTime;
        private float effectiveLifetime;
        private float initialSpeed;
        private float destinationDistance;
        private Vector2 lastSimPosition;
        private float age;
        private float nextArc;
        private float nextFlicker;
        private float damageMultiplier = 1f;
        private bool initialized;
        private bool detonateOnArrival;
        private bool flightComplete;
        private bool detonated;
        private bool burstVisualPlayed;
        private bool gridRegistered;
        private bool gridExpired;
        private int dischargeSequence;
        private int firingMode;
        private int ammoMode;

        private static bool Authority => GameMain.NetworkMember?.IsClient != true;

        public MagneticOrbRound(Item item, ContentXElement element) : base(item, element)
        {
            IsActive = true;
            var attackElement = element.GetChildElement("ArcAttack");
            if (attackElement != null)
                arcAttack = new Attack(attackElement, item.Prefab.Identifier.ToString(), item);
#if CLIENT
            EnsureArcDrawingPatch();
#endif
        }

        internal void Launch(Character shooter, Vector2 targetWorld, float shotDamageMultiplier,
            int shotFiringMode, int shotAmmoMode, float pointingSpeed)
        {
            if (!Authority || Item.Removed || Item.body == null || shooter == null) { return; }
            if (!float.IsFinite(targetWorld.X) || !float.IsFinite(targetWorld.Y)) { return; }

            attacker = shooter;
            attackerTeam = shooter.TeamID;
            firingMode = Math.Clamp(shotFiringMode, 0, 1);
            ammoMode = Math.Clamp(shotAmmoMode, 0, 1);
            effectiveLifetime = CurrentLifetime;
            Submarine launchSubmarine = Item.Submarine;
            origin = Item.SimPosition;
            Vector2 submarineOffset = launchSubmarine?.Position ?? Vector2.Zero;
            destination = ConvertUnits.ToSimUnits(targetWorld - submarineOffset);
            Vector2 delta = destination - origin;
            float distance = delta.Length();
            float maxRange = Math.Max(0f, ConvertUnits.ToSimUnits(Math.Max(0f, MaxRange)));
            if (maxRange > 0f && distance > maxRange && distance > 0.001f)
            {
                delta *= maxRange / distance;
                distance = maxRange;
                destination = origin + delta;
            }
            direction = distance > 0.001f ? delta / distance :
                new Vector2(MathF.Cos(Item.body.Rotation), MathF.Sin(Item.body.Rotation));

            if (firingMode == 0)
            {
                flightTime = Math.Clamp(FlightDuration, 0.05f, effectiveLifetime);
                initialSpeed = distance > 0.001f ? distance / flightTime : 0f;
                detonateOnArrival = true;
            }
            else
            {
                flightTime = effectiveLifetime;
                initialSpeed = Math.Max(0f, ConvertUnits.ToSimUnits(Math.Max(0f, pointingSpeed)));
                detonateOnArrival = false;
                destination = maxRange > 0f ? origin + direction * maxRange :
                    origin + direction * initialSpeed * effectiveLifetime;
            }
            destinationDistance = Math.Max(0f, Vector2.Dot(destination - origin, direction));
            lastSimPosition = origin;
            flightComplete = false;
            damageMultiplier = float.IsFinite(shotDamageMultiplier) ? Math.Max(0f, shotDamageMultiplier) : 1f;
            age = 0f;
            nextArc = Math.Max(0.05f, ArcCooldown);
            nextFlicker = 0f;
            initialized = true;
            if (IsGridMode) RegisterGridNode();

            // Projectile.Shoot has already performed the native launch setup.
            // Replace only its initial velocity and let Barotrauma/Farseer handle
            // subsequent movement, gravity settings, collisions, and sticking.
            Item.body.LinearVelocity = direction * initialSpeed;

#if SERVER
            Item.CreateServerEvent(this);
#endif
        }

        private bool IsGridMode => ammoMode == 1
            || Item.Prefab.Identifier == "aic_magnetic_orb_grid_round".ToIdentifier();
        private float CurrentLifetime => Math.Max(0.1f, IsGridMode ? GridLifetime : Lifetime);

        private void RegisterGridNode()
        {
            if (gridRegistered || !IsGridMode) return;
            gridRegistered = true;
            gridNodes.Add(this);
        }

        public override void Update(float deltaTime, Camera cam)
        {
            if (Item.Removed) { gridNodes.Remove(this); return; }
            if (!initialized || Item.body == null || gridExpired) { return; }
            // The projectile prefab is authoritative for grid rounds. Mode state can
            // arrive after the projectile's initial client event, so register lazily too.
            if (IsGridMode) RegisterGridNode();
            float dt = Math.Max(0f, deltaTime);
            if (detonated) return;
            age += dt;
#if CLIENT
            UpdateAnimation();
            nextFlicker -= dt;
            if (nextFlicker <= 0f)
            {
                nextFlicker = Math.Max(0.025f, FlickerInterval);
                EmitOrbFlicker();
            }
#endif
            if (Authority)
            {
                float maxRange = Math.Max(0f, ConvertUnits.ToSimUnits(Math.Max(0f, MaxRange)));
                bool reachedMaxRange = maxRange > 0f
                    && Vector2.DistanceSquared(origin, Item.SimPosition) >= maxRange * maxRange;
                bool reachedDestination = !flightComplete && HasReachedDestination();
                lastSimPosition = Item.SimPosition;
                if (reachedDestination || reachedMaxRange)
                {
                    CompleteFlight();
                    if (!IsGridMode)
                    {
                        BeginDetonation();
                        return;
                    }
                }
                if (!IsGridMode && age >= CurrentLifetime)
                {
                    BeginDetonation();
                    return;
                }
                if (IsGridMode && age >= CurrentLifetime)
                {
                    EndGridNode();
                    return;
                }
                nextArc -= dt;
                if (nextArc <= 0f)
                {
                    nextArc = Math.Max(0.05f, ArcCooldown);
                    if (IsGridMode) DischargeGridLinks(applyDamage: true);
                    else Discharge(applyDamage: true);
                }
            }
#if CLIENT
            else
            {
                if (age < CurrentLifetime)
                {
                    nextArc -= dt;
                    if (nextArc <= 0f)
                    {
                        nextArc = Math.Max(0.05f, ArcCooldown);
                        if (IsGridMode) DischargeGridLinks(applyDamage: false);
                        else Discharge(applyDamage: false);
                    }
                }
            }
#endif
        }

        public override void UpdateBroken(float deltaTime, Camera cam) => Update(deltaTime, cam);

        private bool HasReachedDestination()
        {
            if (destinationDistance <= 0.001f) return true;
            Vector2 current = Item.SimPosition;
            float tolerance = ConvertUnits.ToSimUnits(6f);
            float toleranceSquared = tolerance * tolerance;
            if (Vector2.DistanceSquared(current, destination) <= toleranceSquared) return true;
            return DistanceSquaredToSegment(destination, lastSimPosition, current) <= toleranceSquared;
        }

        private void CompleteFlight()
        {
            if (flightComplete) return;
            flightComplete = true;
            if (Item.body != null) Item.body.LinearVelocity = Vector2.Zero;
        }

        private void EndGridNode()
        {
            if (gridExpired) return;
            gridExpired = true;
            gridNodes.Remove(this);
            if (Authority) Entity.Spawner?.AddItemToRemoveQueue(Item);
        }

        private void BeginDetonation()
        {
            if (!Authority || detonated || Item.Removed) { return; }
            detonated = true;
            Item.GetComponent<Projectile>()?.ApplyStatusEffects(ActionType.OnImpact, 1f, attacker);
#if SERVER
            Item.CreateServerEvent(this);
#endif
        }

        private readonly struct ArcTarget
        {
            internal readonly Character Character;
            internal readonly Limb Limb;
            internal readonly Item Item;
            internal ArcTarget(Character character, Limb limb) { Character = character; Limb = limb; Item = null; }
            internal ArcTarget(Item item) { Character = null; Limb = null; Item = item; }
        }

        private readonly struct GridLink
        {
            internal readonly MagneticOrbRound Other;
            internal readonly Vector2 Start;
            internal readonly Vector2 End;
            internal GridLink(MagneticOrbRound other, Vector2 start, Vector2 end)
            { Other = other; Start = start; End = end; }
        }

        private readonly struct GridDamageKey : IEquatable<GridDamageKey>
        {
            internal readonly ushort FirstOrbId;
            internal readonly ushort SecondOrbId;
            internal readonly Character Character;

            internal GridDamageKey(ushort firstOrbId, ushort secondOrbId, Character character)
            {
                FirstOrbId = Math.Min(firstOrbId, secondOrbId);
                SecondOrbId = Math.Max(firstOrbId, secondOrbId);
                Character = character;
            }

            public bool Equals(GridDamageKey other) => FirstOrbId == other.FirstOrbId
                && SecondOrbId == other.SecondOrbId && ReferenceEquals(Character, other.Character);

            public override bool Equals(object obj) => obj is GridDamageKey other && Equals(other);

            public override int GetHashCode()
            {
                unchecked
                {
                    int hash = FirstOrbId;
                    hash = (hash * 397) ^ SecondOrbId;
                    hash = (hash * 397) ^ (Character == null ? 0 : RuntimeHelpers.GetHashCode(Character));
                    return hash;
                }
            }
        }

        private readonly struct GridItemDamageKey : IEquatable<GridItemDamageKey>
        {
            internal readonly ushort FirstOrbId;
            internal readonly ushort SecondOrbId;
            internal readonly Item Target;

            internal GridItemDamageKey(ushort firstOrbId, ushort secondOrbId, Item target)
            {
                FirstOrbId = Math.Min(firstOrbId, secondOrbId);
                SecondOrbId = Math.Max(firstOrbId, secondOrbId);
                Target = target;
            }

            public bool Equals(GridItemDamageKey other) => FirstOrbId == other.FirstOrbId
                && SecondOrbId == other.SecondOrbId && ReferenceEquals(Target, other.Target);

            public override bool Equals(object obj) => obj is GridItemDamageKey other && Equals(other);

            public override int GetHashCode()
            {
                unchecked
                {
                    int hash = FirstOrbId;
                    hash = (hash * 397) ^ SecondOrbId;
                    hash = (hash * 397) ^ (Target == null ? 0 : RuntimeHelpers.GetHashCode(Target));
                    return hash;
                }
            }
        }

        private void Discharge(bool applyDamage)
        {
            arcCandidates.Clear();
            Vector2 sourceWorld = Item.WorldPosition;
            Vector2 sourceSim = Item.SimPosition;
            Submarine sourceSub = Item.Submarine;
            float rangeSquared = Math.Max(0f, ArcRange) * Math.Max(0f, ArcRange);
            foreach (Character candidate in Character.CharacterList)
            {
                if (candidate == null || candidate.Removed || !candidate.Enabled || candidate.IsDead
                    || candidate.AnimController == null || IsFriendly(candidate)) continue;
                Limb nearest = null;
                float nearestDistanceSquared = rangeSquared;
                foreach (Limb limb in candidate.AnimController.Limbs)
                {
                    if (limb == null || limb.Removed || limb.IsSevered || limb.body?.Enabled != true) continue;
                    float distanceSquared = Vector2.DistanceSquared(sourceWorld, limb.WorldPosition);
                    if (distanceSquared > nearestDistanceSquared
                        || !Visible(sourceWorld, sourceSim, sourceSub, limb)) continue;
                    nearest = limb;
                    nearestDistanceSquared = distanceSquared;
                }
                if (nearest != null) arcCandidates.Add(new ArcTarget(candidate, nearest));
            }
            foreach (Item candidate in Item.ItemList)
            {
                if (!IsElectricalTargetItem(candidate)) continue;
                float distanceSquared = Vector2.DistanceSquared(sourceWorld, candidate.WorldPosition);
                if (distanceSquared > rangeSquared
                    || !Visible(sourceWorld, sourceSim, sourceSub, candidate)) continue;
                arcCandidates.Add(new ArcTarget(candidate));
            }

            int seed = unchecked((Item.ID * 397) ^ ++dischargeSequence);
            var random = new Random(seed);
            int branches = Math.Clamp(BranchCount, 0, 2);
            for (int i = 0; i < branches && arcCandidates.Count > 0; i++)
            {
                int index = random.Next(arcCandidates.Count);
                ArcTarget target = arcCandidates[index];
                arcCandidates.RemoveAt(index);
                ApplyArc(sourceWorld, target, applyDamage);
            }
        }

        private bool IsFriendly(Character candidate)
        {
            if (candidate == attacker) return true;
            if (attackerTeam != CharacterTeamType.None && candidate.TeamID == attackerTeam) return true;
            return attacker != null && !attacker.Removed
                && (attacker.IsFriendly(candidate) || candidate.IsFriendly(attacker));
        }

        private bool Visible(Vector2 sourceWorld, Vector2 sourceSim, Submarine sourceSub, Limb targetLimb)
        {
            return Visible(sourceWorld, sourceSim, sourceSub, targetLimb.WorldPosition,
                targetLimb.SimPosition, targetLimb.Submarine);
        }

        private bool Visible(Vector2 sourceWorld, Vector2 sourceSim, Submarine sourceSub, Item targetItem)
        {
            return Visible(sourceWorld, sourceSim, sourceSub, targetItem.WorldPosition,
                targetItem.SimPosition, targetItem.Submarine);
        }

        private static bool Visible(Vector2 sourceWorld, Vector2 sourceSim, Submarine sourceSub,
            Vector2 targetWorld, Vector2 targetSim, Submarine targetSub)
        {
            Vector2 delta = ConvertUnits.ToSimUnits(targetWorld - sourceWorld);
            Vector2 start = sourceSim;
            static bool Clear(Vector2 a, Vector2 b) =>
                Submarine.CheckVisibility(a, b, false, false, true, true, true) == null;
            if (sourceSub == targetSub || targetSub == null)
                return Clear(start, start + delta);
            if (sourceSub == null)
                return Clear(targetSim - delta, targetSim);
            return Clear(start, start + delta)
                && Clear(targetSim - delta, targetSim);
        }

        private void ApplyArc(Vector2 sourceWorld, ArcTarget target, bool applyDamage)
        {
            if (target.Item != null)
            {
                if (target.Item.Removed || target.Item.Condition <= 0) return;
                Vector2 targetWorld = target.Item.WorldPosition;
#if CLIENT
                DrawArc(sourceWorld, targetWorld);
#endif
                if (applyDamage && arcAttack != null)
                {
                    float multiplier = Math.Max(0f, ArcDamageMultiplier) * damageMultiplier;
                    if (multiplier > 0f)
                        arcAttack.DoDamage(attacker, target.Item, targetWorld, multiplier, playSound: true);
                }
                return;
            }
#if CLIENT
            DrawArc(sourceWorld, target.Limb.WorldPosition);
#endif
            if (applyDamage && arcAttack != null && !target.Character.IsDead)
            {
                float multiplier = Math.Max(0f, ArcDamageMultiplier) * damageMultiplier;
                arcAttack.DoDamageToLimb(attacker, target.Limb, target.Limb.WorldPosition,
                    multiplier, playSound: true);
            }
        }

        private void DischargeGridLinks(bool applyDamage)
        {
            gridNodes.RemoveWhere(node => node == null || node.Item == null || node.Item.Removed || node.gridExpired);
            Vector2 start = Item.WorldPosition;
            float rangeSquared = Math.Max(0f, GridLinkRange) * Math.Max(0f, GridLinkRange);
            gridLinks.Clear();
            foreach (MagneticOrbRound other in gridNodes)
            {
                if (other == this || other.Item.ID <= Item.ID) continue;
                Vector2 end = other.Item.WorldPosition;
                if (Vector2.DistanceSquared(start, end) > rangeSquared) continue;
                if (!HasClearGridPath(other, start, end)) continue;
                gridLinks.Add(new GridLink(other, start, end));
            }
            if (gridLinks.Count == 0) return;

            if (applyDamage)
            {
                gridItemCandidates.Clear();
                foreach (Item candidate in Item.ItemList)
                {
                    if (!IsElectricalTargetItem(candidate)) continue;
                    float radius = ItemTargetRadius(candidate);
                    float reach = Math.Max(0f, GridLinkRange) + radius;
                    if (Vector2.DistanceSquared(start, candidate.WorldPosition) <= reach * reach)
                        gridItemCandidates.Add(candidate);
                }
            }

            foreach (GridLink link in gridLinks)
            {
#if CLIENT
                DrawArc(link.Start, link.End);
#endif
                if (applyDamage) DamageAlongGridLink(link.Other, link.Start, link.End);
            }
        }

        private static bool IsElectricalTargetItem(Item candidate)
        {
            return candidate != null && !candidate.Removed && candidate.Condition > 0
                && candidate.ParentInventory == null && candidate.body?.Enabled == true
                && (candidate.HasTag(InterceptableProjectileTag) || candidate.HasTag(EmpShotFilterTag));
        }

        private static float ItemTargetRadius(Item item)
            => item?.body == null ? 0f : ConvertUnits.ToDisplayUnits(Math.Max(0f, item.body.GetMaxExtent()));

        private bool HasClearGridPath(MagneticOrbRound other, Vector2 startWorld, Vector2 endWorld)
        {
            Vector2 delta = endWorld - startWorld;
            float length = delta.Length();
            if (length <= 2f) return true;

            // Nodes may be stuck against the wall they hit. Start the obstruction
            // ray beyond each orb's collision radius so its supporting wall does not
            // hide every link, while leaving the middle of the path tested for cover.
            float startInset = Math.Min(ItemTargetRadius(Item) + 2f, length * 0.4f);
            float endInset = Math.Min(ItemTargetRadius(other.Item) + 2f, length * 0.4f);
            startInset = Math.Max(Math.Min(6f, length * 0.4f), startInset);
            endInset = Math.Max(Math.Min(6f, length * 0.4f), endInset);
            Vector2 rayDirection = delta / length;
            startWorld += rayDirection * startInset;
            endWorld -= rayDirection * endInset;

            bool ClearInSpace(Submarine raySub)
            {
                Vector2 offset = raySub?.Position ?? Vector2.Zero;
                Vector2 start = ConvertUnits.ToSimUnits(startWorld - offset);
                Vector2 end = ConvertUnits.ToSimUnits(endWorld - offset);
                return Submarine.PickBody(start, end,
                    collisionCategory: Physics.CollisionWall | Physics.CollisionRepairableWall
                        | Physics.CollisionLevel | Physics.CollisionPlatform
                        | Physics.CollisionItemBlocking | Physics.CollisionItem,
                    customPredicate: fixture => BlocksGridLink(fixture, raySub),
                    allowInsideFixture: true) == null;
            }

            Submarine firstSub = Item.Submarine;
            Submarine secondSub = other.Item.Submarine;
            if (!ClearInSpace(firstSub)) return false;
            if (!ReferenceEquals(firstSub, secondSub) && !ClearInSpace(secondSub)) return false;
            return firstSub == null || secondSub == null || ClearInSpace(null);
        }

        private static bool BlocksGridLink(FarseerPhysics.Dynamics.Fixture fixture, Submarine raySub)
        {
            if (fixture == null || fixture.IsSensor || fixture.Body?.Enabled != true) return false;
            object userData = fixture.Body.UserData;
            if (userData is Structure structure)
                return !structure.Removed && structure.Submarine == raySub;
            if (userData is Item item)
                return !item.Removed && item.ParentInventory == null && item.Submarine == raySub
                    && item.GetComponent<Door>() != null;
            // PickBody's category mask already limits the ray to physical blockers.
            // Unknown world fixtures (including level bounds) are not reliable
            // evidence of an obstruction here; treating every such fixture as a
            // blocker made outdoor grid nodes fail to link even in open space.
            return false;
        }

        private void DamageAlongGridLink(MagneticOrbRound other, Vector2 start, Vector2 end)
        {
            if (arcAttack == null) return;
            float multiplier = Math.Max(0f, GridDamageMultiplier) * damageMultiplier;
            if (multiplier <= 0f) return;
            float tolerance = Math.Max(0f, GridDamageTolerance);
            double now = Timing.TotalTime;
            if (now >= nextGridDamageCleanup)
            {
                var stale = new List<GridDamageKey>();
                foreach (var entry in gridLastDamageTime)
                    if (entry.Key.Character == null || entry.Key.Character.Removed || now - entry.Value > 10.0)
                        stale.Add(entry.Key);
                foreach (GridDamageKey key in stale) gridLastDamageTime.Remove(key);
                var staleItems = new List<GridItemDamageKey>();
                foreach (var entry in gridItemLastDamageTime)
                    if (entry.Key.Target == null || entry.Key.Target.Removed || now - entry.Value > 10.0)
                        staleItems.Add(entry.Key);
                foreach (GridItemDamageKey key in staleItems) gridItemLastDamageTime.Remove(key);
                nextGridDamageCleanup = now + 5.0;
            }
            double cooldown = Math.Max(0.05f, GridDamageCooldown);
            foreach (Character candidate in Character.CharacterList)
            {
                if (candidate == null || candidate.Removed || !candidate.Enabled || candidate.IsDead
                    || candidate.AnimController == null) continue;
                var damageKey = new GridDamageKey(Item.ID, other.Item.ID, candidate);
                if (gridLastDamageTime.TryGetValue(damageKey, out double lastHit) && now - lastHit < cooldown) continue;
                Limb nearest = null;
                float nearestDistanceSquared = float.PositiveInfinity;
                foreach (Limb limb in candidate.AnimController.Limbs)
                {
                    if (limb == null || limb.Removed || limb.IsSevered || limb.body?.Enabled != true) continue;
                    float distanceSquared = DistanceSquaredToSegment(limb.WorldPosition, start, end);
                    float bodyRadius = ConvertUnits.ToDisplayUnits(Math.Max(0f, limb.body.Radius));
                    float hitRadius = bodyRadius + tolerance;
                    if (distanceSquared > hitRadius * hitRadius || distanceSquared >= nearestDistanceSquared) continue;
                    nearest = limb;
                    nearestDistanceSquared = distanceSquared;
                }
                if (nearest != null)
                {
                    gridLastDamageTime[damageKey] = now;
                    arcAttack.DoDamageToLimb(attacker, nearest, nearest.WorldPosition, multiplier, playSound: true);
                }
            }

            foreach (Item candidate in gridItemCandidates)
            {
                if (!IsElectricalTargetItem(candidate)) continue;
                var damageKey = new GridItemDamageKey(Item.ID, other.Item.ID, candidate);
                if (gridItemLastDamageTime.TryGetValue(damageKey, out double lastHit)
                    && now - lastHit < cooldown) continue;
                float radius = ItemTargetRadius(candidate) + tolerance;
                float distanceSquared = DistanceSquaredToSegment(candidate.WorldPosition, start, end);
                if (distanceSquared > radius * radius) continue;
                gridItemLastDamageTime[damageKey] = now;
                arcAttack.DoDamage(attacker, candidate, candidate.WorldPosition, multiplier, playSound: true);
            }
        }

        private static float DistanceSquaredToSegment(Vector2 point, Vector2 start, Vector2 end)
        {
            Vector2 segment = end - start;
            float lengthSquared = segment.LengthSquared();
            float amount = lengthSquared <= 0.000001f ? 0f
                : Math.Clamp(Vector2.Dot(point - start, segment) / lengthSquared, 0f, 1f);
            Vector2 nearest = start + segment * amount;
            return Vector2.DistanceSquared(point, nearest);
        }

#if CLIENT
        private static void EnsureArcDrawingPatch()
        {
            if (arcHarmony != null) return;
            try
            {
                arcHarmony = new Harmony("aic.magneticorb.arcdrawing");
                arcHarmony.Patch(AccessTools.Method(typeof(GameScreen), "DrawMap",
                        new[] { typeof(GraphicsDevice), typeof(SpriteBatch), typeof(double) }),
                    postfix: new HarmonyMethod(typeof(MagneticOrbRound), nameof(DrawMapPostfix)));
            }
            catch (Exception e)
            {
                LuaCsLogger.LogError("[AIC MagneticOrb] arc drawing patch failed: " + e.Message);
                arcHarmony = null;
            }
        }

        private static void DrawMapPostfix(SpriteBatch spriteBatch)
        {
            Camera camera = Screen.Selected?.Cam;
            if (spriteBatch == null || activeArcs.Count == 0 || camera == null) return;
            double now = Timing.TotalTime;
            for (int i = activeArcs.Count - 1; i >= 0; i--)
                if (activeArcs[i].EndTime <= now) activeArcs.RemoveAt(i);
            if (activeArcs.Count == 0) return;

            bool batchOpen = false;
            try
            {
                spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.Additive, SamplerState.LinearClamp,
                    DepthStencilState.None, RasterizerState.CullNone, null, camera.Transform);
                batchOpen = true;
                foreach (ArcVisual arc in activeArcs)
                {
                    float fade = MathHelper.Clamp((float)((arc.EndTime - now) / arc.Duration), 0f, 1f);
                    for (int i = 1; i < arc.Points.Length; i++)
                    {
                        Vector2 from = MathUtils.FlipY(arc.Points[i - 1]);
                        Vector2 to = MathUtils.FlipY(arc.Points[i]);
                        Vector2 segment = to - from;
                        float segmentLength = segment.Length();
                        if (segmentLength <= 0.001f) continue;
                        // A one-pixel overlap hides raster gaps at the joins without
                        // piling up the wide glow into visible knots.
                        Vector2 extension = segment / segmentLength * GUI.Scale;
                        if (i > 1) from -= extension;
                        if (i < arc.Points.Length - 1) to += extension;
                        GUI.DrawLine(spriteBatch, from, to, new Color(25, 105, 255, 230) * (fade * 0.4f),
                            width: 7.5f * GUI.Scale);
                        GUI.DrawLine(spriteBatch, from, to, new Color(85, 195, 255, 255) * fade,
                            width: Math.Max(1f, arc.Width) * GUI.Scale);
                        GUI.DrawLine(spriteBatch, from, to, new Color(220, 250, 255, 245) * (fade * 0.88f),
                            width: 1.1f * GUI.Scale);
                    }
                }
            }
            catch (Exception e)
            {
                LuaCsLogger.LogError("[AIC MagneticOrb] arc drawing failed: " + e.Message);
            }
            finally
            {
                if (batchOpen) { try { spriteBatch.End(); } catch { } }
            }
        }

        private void UpdateAnimation()
        {
            Sprite sprite = Item.Sprite;
            if (sprite == null) { return; }
            Rectangle source = sprite.SourceRect;
            int frameWidth = source.Width;
            int frameHeight = source.Height;
            int columns = Math.Max(1, AnimationColumns);
            int rows = Math.Max(1, AnimationRows);
            int frameCount = columns * rows;
            if (frameWidth <= 0 || frameHeight <= 0 || frameCount <= 1) { return; }
            float duration = Math.Max(0.05f, AnimationDuration);
            int frame = (int)(Math.Max(0f, age) / duration * frameCount) % frameCount;
            sprite.SourceRect = new Rectangle((frame % columns) * frameWidth,
                (frame / columns) * frameHeight, frameWidth, frameHeight);
        }

        private void DrawArc(Vector2 start, Vector2 end)
        {
            Vector2 delta = end - start;
            float length = delta.Length();
            if (length < 1f) { return; }
            const int segmentCount = 8;
            float amplitude = Math.Clamp(length * 0.07f, 18f, 90f);
            Vector2 normal = new Vector2(-delta.Y, delta.X) / length;
            var points = new Vector2[segmentCount + 1];
            points[0] = start;
            points[segmentCount] = end;
            int seed = unchecked((Item.ID * 397) ^ (++arcVisualSequence * 7919) ^ dischargeSequence);
            var random = new Random(seed);
            for (int i = 1; i < segmentCount; i++)
            {
                float along = i / (float)segmentCount;
                float taper = Math.Min(along, 1f - along) * 2f;
                float offset = ((float)random.NextDouble() * 2f - 1f) * amplitude * taper;
                points[i] = start + delta * along + normal * offset;
            }
            const float duration = 0.13f;
            activeArcs.Add(new ArcVisual(points, Timing.TotalTime + duration, duration, Math.Max(1f, ArcWidth)));
            if (activeArcs.Count > 64) activeArcs.RemoveAt(0);
        }

        private void EmitOrbFlicker()
        {
            var prefab = ParticleManager.FindPrefab(GlowParticle);
            if (prefab == null) { return; }
            Vector2 centre = Item.WorldPosition;
            float radius = Math.Max(20f, Item.Scale * 430f);
            for (int i = 0; i < 3; i++)
            {
                float angle = Rand.Range(0f, MathHelper.TwoPi);
                float distance = Rand.Range(radius * 0.45f, radius);
                Vector2 position = centre + new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * distance;
                GameMain.ParticleManager?.CreateParticle(prefab, position, Vector2.Zero, angle,
                    Hull.FindHull(position), drawOrder: ParticleDrawOrder.Foreground);
            }
        }

        private void PlayBurstVisual(Vector2 burstWorld)
        {
            if (burstVisualPlayed) { return; }
            burstVisualPlayed = true;
            DrawBurstArcs(burstWorld);
        }

        private void DrawBurstArcs(Vector2 burstWorld)
        {
            Vector2 sourceSim = Item.SimPosition;
            Submarine sourceSub = Item.Submarine;
            float range = Math.Max(0f, BurstRange);
            float rangeSquared = range * range;
            foreach (Character candidate in Character.CharacterList)
            {
                if (candidate == null || candidate == attacker || candidate.Removed || !candidate.Enabled
                    || candidate.IsDead || candidate.AnimController == null) { continue; }
                Limb nearest = null;
                float nearestDistanceSquared = rangeSquared;
                foreach (Limb limb in candidate.AnimController.Limbs)
                {
                    if (limb == null || limb.Removed || limb.IsSevered || limb.body?.Enabled != true) { continue; }
                    float distanceSquared = Vector2.DistanceSquared(burstWorld, limb.WorldPosition);
                    if (distanceSquared > nearestDistanceSquared) { continue; }
                    if (!Visible(burstWorld, sourceSim, sourceSub, limb)) { continue; }
                    nearest = limb;
                    nearestDistanceSquared = distanceSquared;
                }
                if (nearest != null) DrawArc(burstWorld, nearest.WorldPosition);
            }
        }
#endif

#if CLIENT
        public void ClientEventRead(IReadMessage msg, float sendingTime)
        {
            bool isDetonation = msg.ReadBoolean();
            if (isDetonation)
            {
                Vector2 burstWorld = new Vector2(msg.ReadSingle(), msg.ReadSingle());
                if (!detonated)
                {
                    detonated = true;
                    PlayBurstVisual(burstWorld);
                }
                return;
            }
            firingMode = Math.Clamp(msg.ReadByte(), (byte)0, (byte)1);
            ammoMode = Math.Clamp(msg.ReadByte(), (byte)0, (byte)1);
            effectiveLifetime = CurrentLifetime;
            detonateOnArrival = msg.ReadBoolean();
            ushort attackerId = msg.ReadUInt16();
            attackerTeam = (CharacterTeamType)msg.ReadByte();
            attacker = Entity.FindEntityByID(attackerId) as Character;
            origin = new Vector2(msg.ReadSingle(), msg.ReadSingle());
            destination = new Vector2(msg.ReadSingle(), msg.ReadSingle());
            flightTime = Math.Clamp(msg.ReadSingle(), 0.05f, effectiveLifetime);
            initialSpeed = Math.Max(0f, msg.ReadSingle());
            age = Math.Max(0f, msg.ReadSingle());
            nextArc = Math.Max(0.01f, msg.ReadSingle());
            damageMultiplier = Math.Max(0f, msg.ReadSingle());
            Vector2 delta = destination - origin;
            float distance = delta.Length();
            direction = distance > 0.001f ? delta / distance : Vector2.Zero;
            initialized = true;
            if (IsGridMode) RegisterGridNode();
            IsActive = true;
        }
#endif

#if SERVER
        public void ServerEventWrite(IWriteMessage msg, Client client, NetEntityEvent.IData extraData = null)
        {
            msg.WriteBoolean(detonated);
            if (detonated)
            {
                msg.WriteSingle(Item.WorldPosition.X);
                msg.WriteSingle(Item.WorldPosition.Y);
                return;
            }
            msg.WriteByte((byte)Math.Clamp(firingMode, 0, 1));
            msg.WriteByte((byte)Math.Clamp(ammoMode, 0, 1));
            msg.WriteBoolean(detonateOnArrival);
            msg.WriteUInt16(attacker?.ID ?? (ushort)0);
            msg.WriteByte((byte)attackerTeam);
            msg.WriteSingle(origin.X);
            msg.WriteSingle(origin.Y);
            msg.WriteSingle(destination.X);
            msg.WriteSingle(destination.Y);
            msg.WriteSingle(flightTime);
            msg.WriteSingle(initialSpeed);
            msg.WriteSingle(age);
            msg.WriteSingle(nextArc);
            msg.WriteSingle(damageMultiplier);
        }
#endif
    }
}
