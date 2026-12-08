using System;
using System.Collections.Generic;
using UnityEngine;

namespace AIT.Riding.Authoring
{
    public sealed class DistrictSignalController : MonoBehaviour
    {
        [Serializable]
        public sealed class Approach
        {
            public string id, street, stopId, queueId, crosswalkId;
            public bool forward;
            public int lanes;
            public Vector3 stopStart, stopEnd;
            public DistrictSignalGroup group;
            public Renderer[] lamps;
        }

        [Serializable]
        public sealed class Movement
        {
            public string id, entry, exit;
            public int entryLane, exitLane;
            public float width;
            public Vector3[] path;
            public string[] conflicts = Array.Empty<string>();
        }

        readonly struct Reservation
        {
            public readonly Movement movement;
            public readonly UnityEngine.Object vehicle;

            public Reservation(Movement movement, UnityEngine.Object vehicle)
            {
                this.movement = movement;
                this.vehicle = vehicle;
            }
        }

        public string junctionId;
        public RideTestSession session;
        public DistrictSignalTiming phaseA, phaseB, phaseC, phaseD;
        public float offset;
        public Approach[] approaches = Array.Empty<Approach>();
        public Movement[] movements = Array.Empty<Movement>();
        readonly List<(DistrictSignalGroup group, DistrictSignalTiming timing)> phases = new(4);
        int step;
        float elapsed;
        UnityEngine.Object occupant;
        readonly List<Reservation> reservations = new();
        MaterialPropertyBlock lampProperties;
        int shownStep = -1;

        void OnEnable()
        {
            if (session) session.SessionEvent += SessionEvent;
            ResetCycle();
        }

        void OnDisable()
        {
            if (session) session.SessionEvent -= SessionEvent;
        }

        void SessionEvent(string name, string detail)
        {
            if (name == "stage_reset") ResetCycle();
        }

        void Update()
        {
            if (session && session.Running) Advance(Time.deltaTime);
        }

        public void ResetCycle()
        {
            occupant = null;
            reservations.Clear();
            step = 0;
            elapsed = 0;
            shownStep = -1;
            phases.Clear();
            phases.Add((DistrictSignalGroup.A, phaseA));
            phases.Add((DistrictSignalGroup.B, phaseB));
            if (Array.Exists(approaches, approach => approach.group == DistrictSignalGroup.C))
                phases.Add((DistrictSignalGroup.C, phaseC));
            if (Array.Exists(approaches, approach => approach.group == DistrictSignalGroup.D))
                phases.Add((DistrictSignalGroup.D, phaseD));
            float cycle = 0;
            foreach (var phase in phases) cycle += phase.timing.Duration;
            Advance(Mathf.Repeat(offset, cycle));
        }

        public void Advance(float seconds)
        {
            if (phases.Count == 0) ResetCycle();
            while (seconds > 0)
            {
                var timing = phases[step / 3].timing;
                float duration = (step % 3) switch { 0 => timing.Green, 1 => timing.Amber, _ => timing.Clearance };
                float remaining = duration - elapsed;
                if (seconds < remaining)
                {
                    elapsed += seconds;
                    break;
                }
                if (step % 3 == 2 && HasOccupancy())
                {
                    elapsed = duration;
                    break;
                }
                seconds -= remaining;
                step = (step + 1) % (phases.Count * 3);
                elapsed = 0;
            }
            if (shownStep != step) ApplyLamps();
        }

        public bool TryGetApproach(string id, out Approach approach)
        {
            approach = Array.Find(approaches, value => value.id == id);
            return approach != null;
        }

        public PreviewSignalColour ReadSignal(string approachId) => TryGetApproach(approachId, out var approach)
            ? ReadSignal(approach.group) : PreviewSignalColour.Red;

        public float AmberRemaining(string approachId) => ReadSignal(approachId) == PreviewSignalColour.Amber
            ? Mathf.Max(0, phases[step / 3].timing.Amber - elapsed) : 0;

        PreviewSignalColour ReadSignal(DistrictSignalGroup group)
        {
            var active = phases.Count == 0 ? DistrictSignalGroup.A : phases[step / 3].group;
            if (group != active) return PreviewSignalColour.Red;
            return (step % 3) switch { 0 => PreviewSignalColour.Green, 1 => PreviewSignalColour.Amber, _ => PreviewSignalColour.Red };
        }

        // The first traffic integration can reserve the whole junction until it has movement-level conflict data.
        public bool TryEnter(string approachId, UnityEngine.Object vehicle, bool allowAmber = false)
        {
            if (!vehicle || movements.Length != 0) return false;
            if (occupant) return occupant == vehicle;
            if (!TryGetApproach(approachId, out var approach) || string.IsNullOrEmpty(approach.stopId) ||
                !PermitsEntry(approach.group, allowAmber)) return false;
            occupant = vehicle;
            return true;
        }

        public bool TryGetMovement(string id, out Movement movement)
        {
            movement = Array.Find(movements, value => value.id == id);
            return movement != null;
        }

        public bool TryEnterMovement(string movementId, UnityEngine.Object vehicle, bool allowAmber = false)
        {
            if (!vehicle || occupant || !TryGetMovement(movementId, out var movement)) return false;
            reservations.RemoveAll(reservation => !reservation.vehicle);
            foreach (var reservation in reservations)
                if (reservation.vehicle == vehicle) return reservation.movement == movement;
            if (!TryGetApproach(movement.entry, out var approach) || string.IsNullOrEmpty(approach.stopId) ||
                !PermitsEntry(approach.group, allowAmber)) return false;
            foreach (var reservation in reservations)
                if (reservation.movement == movement || Array.IndexOf(movement.conflicts, reservation.movement.id) >= 0) return false;
            reservations.Add(new Reservation(movement, vehicle));
            return true;
        }

        bool PermitsEntry(DistrictSignalGroup group, bool allowAmber)
        {
            var colour = ReadSignal(group);
            return colour == PreviewSignalColour.Green || allowAmber && colour == PreviewSignalColour.Amber;
        }

        bool HasOccupancy()
        {
            reservations.RemoveAll(reservation => !reservation.vehicle);
            return occupant || reservations.Count > 0;
        }

        public void Leave(UnityEngine.Object vehicle)
        {
            if (occupant == vehicle) occupant = null;
            reservations.RemoveAll(reservation => reservation.vehicle == vehicle);
        }

        public void ApplyLamps()
        {
            lampProperties ??= new MaterialPropertyBlock();
            foreach (var approach in approaches)
            {
                lampProperties.SetFloat("_Phase", (int)ReadSignal(approach.group));
                foreach (var lamp in approach.lamps)
                    if (lamp) lamp.SetPropertyBlock(lampProperties);
            }
            shownStep = step;
        }
    }
}
