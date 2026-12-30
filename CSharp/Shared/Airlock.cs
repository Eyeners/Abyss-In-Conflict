using System;
using Barotrauma;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace Barotrauma.Items.Components
{
    public sealed class Airlock : ItemComponent
    {
        private enum Phase { Gather, Seal, Spray, Exit, ReturnEntry, ReturnExit }
        private Phase phase;
        private bool room, rightBeam, leftBeam, returnRequested, returnEntered;
        private bool? rightOpen, leftOpen, lastRight, lastLeft, lastSpray;
        private float scanTimer, elapsed, clearTime, rightClosedTime, leftClosedTime;

        [Serialize(3f, IsPropertySaveable.Yes), Editable]
        public float SprayDuration { get; set; }
        [Serialize(2.5f, IsPropertySaveable.Yes), Editable]
        public float GroupWait { get; set; }
        [Serialize(0.6f, IsPropertySaveable.Yes), Editable]
        public float DoorTravelTime { get; set; }

        public Airlock(Item item, ContentXElement element) : base(item, element)
        {
            IsActive = true;
        }

        public override void ReceiveSignal(Signal signal, Connection connection)
        {
            bool on = signal.value != "0";
            switch (connection.Name)
            {
                case "right_feedback": rightOpen = on; break;
                case "left_feedback": leftOpen = on; break;
                case "request_exit": if (on && phase == Phase.Gather) returnRequested = true; break;
            }
        }

        public override void Update(float deltaTime, Camera cam)
        {
            if (GameMain.NetworkMember?.IsClient == true) { return; }
            scanTimer -= deltaTime;
            if (scanTimer <= 0f)
            {
                Scan();
                scanTimer += 0.1f;
                if (scanTimer < 0f) { scanTimer = 0f; }
            }
            Advance(deltaTime);
        }

        private void Scan()
        {
            // Same world-space rectangles as the three original detectors, relative to the box.
            Vector2 origin = item.WorldPosition;
            int y = (int)(origin.Y - 232);
            Rectangle chamber = new Rectangle((int)(origin.X - 176), y, 400, 240);
            Rectangle right = new Rectangle((int)(origin.X + 200), y, 124, 240);
            Rectangle left = new Rectangle((int)(origin.X - 221), y, 74, 240);
            room = rightBeam = leftBeam = false;
            foreach (Character person in Character.CharacterList)
            {
                Vector2 relative = person.WorldPosition - origin;
                if (person.Submarine != item.Submarine || relative.X < -684 || relative.X > 762 || Math.Abs(relative.Y + 112) > 500 ||
                    person.IsDead || person.IsPet || person.AnimController == null ||
                    (!person.IsHuman && !CharacterParams.CompareGroup(person.Group, CharacterPrefab.HumanGroup))) { continue; }
                foreach (Limb limb in person.AnimController.Limbs)
                {
                    if (limb.IsSevered || limb.body == null) { continue; }
                    float radius = ConvertUnits.ToDisplayUnits(limb.body.GetMaxExtent());
                    Vector2 p = limb.WorldPosition;
                    room |= !room && MathUtils.CircleIntersectsRectangle(p, radius, chamber);
                    rightBeam |= !rightBeam && MathUtils.CircleIntersectsRectangle(p, radius, right);
                    leftBeam |= !leftBeam && MathUtils.CircleIntersectsRectangle(p, radius, left);
                    if (room && rightBeam && leftBeam) { return; }
                }
            }
        }

        private void Enter(Phase next)
        {
            phase = next;
            elapsed = clearTime = 0f;
        }

        private void Advance(float dt)
        {
            elapsed += dt;
            rightClosedTime = rightOpen == false ? rightClosedTime + dt : 0f;
            leftClosedTime = leftOpen == false ? leftClosedTime + dt : 0f;
            bool rightShut = rightOpen == false && rightClosedTime >= DoorTravelTime;
            bool leftShut = leftOpen == false && leftClosedTime >= DoorTravelTime;
            switch (phase)
            {
                case Phase.Gather:
                    clearTime = room && !rightBeam ? clearTime + dt : 0f;
                    if (clearTime > 0 && clearTime >= GroupWait) { Enter(Phase.Seal); }
                    else if (returnRequested && !room && !rightBeam)
                    {
                        returnEntered = false;
                        Enter(Phase.ReturnEntry);
                    }
                    returnRequested = false;
                    break;
                case Phase.Seal:
                    if (!room || rightBeam) { Enter(Phase.Gather); }
                    else if (rightShut && leftShut) { Enter(Phase.Spray); }
                    break;
                case Phase.Spray:
                    if (!rightShut || !leftShut) { Enter(Phase.Seal); }
                    else if (elapsed + 0.00001f >= SprayDuration) { Enter(Phase.Exit); }
                    break;
                case Phase.Exit:
                    clearTime = room || leftBeam ? 0f : clearTime + dt;
                    if (clearTime >= 0.4f) { Enter(Phase.Gather); }
                    break;
                case Phase.ReturnEntry:
                    returnEntered |= room;
                    clearTime = room && !leftBeam ? clearTime + dt : 0f;
                    if (clearTime >= 0.48f) { Enter(Phase.ReturnExit); }
                    else if (!room && !leftBeam && (returnEntered || elapsed >= 9f)) { Enter(Phase.Gather); }
                    break;
                case Phase.ReturnExit:
                    clearTime = room || rightBeam ? 0f : clearTime + dt;
                    if (clearTime >= 0.4f) { Enter(Phase.Gather); }
                    break;
            }
            SendChanged("spray_state", phase == Phase.Spray, ref lastSpray);
            SendChanged("right_state", leftShut && (phase == Phase.Gather || phase == Phase.ReturnExit), ref lastRight);
            SendChanged("left_state", rightShut && (phase == Phase.Exit || phase == Phase.ReturnEntry), ref lastLeft);
        }

        private void SendChanged(string pin, bool on, ref bool? previous)
        {
            if (previous == on) { return; }
            previous = on;
            item.SendSignal(on ? "1" : "0", pin);
        }
    }
}
