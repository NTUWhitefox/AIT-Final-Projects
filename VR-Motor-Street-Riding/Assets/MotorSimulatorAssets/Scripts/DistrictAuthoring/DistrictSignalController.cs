using System;
using System.Collections.Generic;
using UnityEngine;

namespace AIT.Riding.Authoring
{
    public sealed class DistrictSignalController : MonoBehaviour
    {
        const float MaximumClearanceExtension = 2;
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
            public readonly CityTrafficTurn trafficTurn;

            public Reservation(Movement movement, UnityEngine.Object vehicle, CityTrafficTurn trafficTurn = null)
            {
                this.movement = movement;
                this.vehicle = vehicle;
                this.trafficTurn = trafficTurn;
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
        readonly Dictionary<string, int> activeCrosswalks = new();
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
            activeCrosswalks.Clear();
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
                // A queue can outlast the clearance interval. Keep protecting occupied
                // movements when the cycle resumes, so downstream streets can drain.
                if (step % 3 == 2 && HasOccupancy()) duration += MaximumClearanceExtension;
                float remaining = Mathf.Max(0, duration - elapsed);
                if (seconds < remaining)
                {
                    elapsed += seconds;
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

        // The walk signal is green while the crossed approach is red and another phase shows green.
        // A pedestrian who has stepped out finishes the crossing; vehicles yield to them.
        public bool PedestrianWindow(string approachId)
        {
            if (phases.Count == 0 || step % 3 != 0 ||
                !TryGetApproach(approachId, out var approach) || approach.group == DistrictSignalGroup.Unassigned)
                return false;
            return ReadSignal(approach.group) == PreviewSignalColour.Red;
        }

        internal void BeginCrossing(string approachId)
        {
            activeCrosswalks.TryGetValue(approachId, out int count);
            activeCrosswalks[approachId] = count + 1;
        }

        internal void EndCrossing(string approachId)
        {
            if (!activeCrosswalks.TryGetValue(approachId, out int count)) return;
            if (count > 1) activeCrosswalks[approachId] = count - 1;
            else activeCrosswalks.Remove(approachId);
        }

        PreviewSignalColour ReadSignal(DistrictSignalGroup group)
        {
            var active = phases.Count == 0 ? DistrictSignalGroup.A : phases[step / 3].group;
            if (group != active) return PreviewSignalColour.Red;
            return (step % 3) switch { 0 => PreviewSignalColour.Green, 1 => PreviewSignalColour.Amber, _ => PreviewSignalColour.Red };
        }

        // The first traffic integration can reserve the whole junction until it has movement-level conflict data.
        public bool TryEnter(string approachId, UnityEngine.Object vehicle, bool allowAmber = false)
            => CheckApproachEntry(approachId, vehicle, allowAmber, reserve: true);

        bool CheckApproachEntry(string approachId, UnityEngine.Object vehicle, bool allowAmber, bool reserve)
        {
            if (!vehicle || movements.Length != 0 || activeCrosswalks.Count != 0) return false;
            if (occupant) return occupant == vehicle;
            reservations.RemoveAll(reservation => !reservation.vehicle);
            if (reservations.Count != 0) return false;
            if (!TryGetApproach(approachId, out var approach) || string.IsNullOrEmpty(approach.stopId) ||
                !PermitsEntry(approach.group, allowAmber)) return false;
            if (reserve) occupant = vehicle;
            return true;
        }

        public bool TryGetMovement(string id, out Movement movement)
        {
            movement = Array.Find(movements, value => value.id == id);
            return movement != null;
        }

        public bool TryEnterMovement(string movementId, UnityEngine.Object vehicle, bool allowAmber = false)
            => CheckMovementEntry(movementId, vehicle, allowAmber, reserve: true);

        bool CheckMovementEntry(string movementId, UnityEngine.Object vehicle, bool allowAmber, bool reserve)
        {
            if (!vehicle || occupant || !TryGetMovement(movementId, out var movement)) return false;
            reservations.RemoveAll(reservation => !reservation.vehicle);
            foreach (var reservation in reservations)
                if (reservation.vehicle == vehicle) return reservation.movement == movement;
            if (CrossingBlocks(movement.entry, movement.exit)) return false;
            if (!TryGetApproach(movement.entry, out var approach) || string.IsNullOrEmpty(approach.stopId) ||
                !PermitsEntry(approach.group, allowAmber)) return false;
            foreach (var reservation in reservations)
                if (reservation.movement == null || reservation.movement == movement ||
                    Array.IndexOf(movement.conflicts, reservation.movement.id) >= 0) return false;
            if (reserve) reservations.Add(new Reservation(movement, vehicle));
            return true;
        }

        internal bool TrafficEntryAllowed(CityTrafficTurn turn, CityTrafficVehicle vehicle, bool allowAmber, bool reserve)
        {
            if (string.IsNullOrEmpty(turn.signalStream))
                return string.IsNullOrEmpty(turn.signalMovement)
                    ? CheckApproachEntry(turn.signalApproach, vehicle, allowAmber, reserve)
                    : CheckMovementEntry(turn.signalMovement, vehicle, allowAmber, reserve);
            if (!vehicle || occupant || !TryGetApproach(turn.signalApproach, out var approach) ||
                string.IsNullOrEmpty(approach.stopId) || !PermitsEntry(approach.group, allowAmber)) return false;
            Movement movement = null;
            if (movements.Length > 0 && (!TryGetMovement(turn.signalMovement, out movement) || movement.entry != approach.id))
                return false;
            reservations.RemoveAll(reservation => !reservation.vehicle);
            foreach (var reservation in reservations)
            {
                if (reservation.vehicle == vehicle) return reservation.trafficTurn == turn;
                if (reservation.trafficTurn == null) return false;
                if (reservation.trafficTurn.signalStream == turn.signalStream)
                {
                    if (reservation.vehicle is not CityTrafficVehicle leader ||
                        !leader.CanFollowThroughSignal(turn)) return false;
                    continue;
                }
                bool conflicts = Array.IndexOf(turn.signalConflicts, reservation.trafficTurn.signalStream) >= 0 ||
                    movement != null && reservation.movement != null &&
                    Array.IndexOf(movement.conflicts, reservation.movement.id) >= 0;
                if (conflicts && (reservation.vehicle is not CityTrafficVehicle clearing ||
                    !clearing.CanClearSignalConflict(vehicle, turn))) return false;
            }
            if (CrossingBlocks(turn.signalApproach, turn.signalExit ?? movement?.exit)) return false;
            if (reserve) reservations.Add(new Reservation(movement, vehicle, turn));
            return true;
        }

        // Why TrafficEntryAllowed says no, for the stall diagnostic. Mirrors its checks in order.
        internal string EntryDenialReason(CityTrafficTurn turn, CityTrafficVehicle vehicle)
        {
            if (string.IsNullOrEmpty(turn.signalStream)) return "legacy";
            if (occupant) return "occupant:" + occupant.name;
            if (!TryGetApproach(turn.signalApproach, out var approach)) return "no_approach";
            if (string.IsNullOrEmpty(approach.stopId)) return "no_stop";
            if (!PermitsEntry(approach.group, false)) return "not_green";
            Movement movement = null;
            if (movements.Length > 0 && (!TryGetMovement(turn.signalMovement, out movement) || movement.entry != approach.id)) return "movement";
            foreach (var reservation in reservations)
            {
                if (!reservation.vehicle) continue;
                if (reservation.vehicle == vehicle) return reservation.trafficTurn == turn ? "own_ok" : "own_other_turn";
                if (reservation.trafficTurn == null) return "untyped_reservation:" + reservation.vehicle.name;
                if (reservation.trafficTurn.signalStream == turn.signalStream)
                {
                    if (reservation.vehicle is not CityTrafficVehicle leader) return "stream_holder_not_vehicle:" + reservation.vehicle.name;
                    if (!leader.CanFollowThroughSignal(turn)) return "leader_not_following:" + leader.name;
                    continue;
                }
                bool conflicts = Array.IndexOf(turn.signalConflicts, reservation.trafficTurn.signalStream) >= 0 ||
                    movement != null && reservation.movement != null && Array.IndexOf(movement.conflicts, reservation.movement.id) >= 0;
                if (conflicts && (reservation.vehicle is not CityTrafficVehicle clearing || !clearing.CanClearSignalConflict(vehicle, turn)))
                    return reservation.vehicle is CityTrafficVehicle holder
                        ? FormattableString.Invariant($"conflict:{holder.name}@{holder.PastStopLine:F1}m,v={holder.Speed:F1},room={holder.TravelRoom:F1},bend={holder.StudyOvertakePaceLimit(holder.Progress, 20):F1},street={holder.StallStreetSpeed:F1},{holder.StallStudyState}")
                        : "conflict:" + reservation.vehicle.name;
            }
            if (CrossingBlocks(turn.signalApproach, turn.signalExit ?? movement?.exit)) return "crosswalk";
            return "allowed";
        }

        bool PermitsEntry(DistrictSignalGroup group, bool allowAmber)
        {
            var colour = ReadSignal(group);
            return colour == PreviewSignalColour.Green || allowAmber && colour == PreviewSignalColour.Amber;
        }

        bool CrossingBlocks(string entry, string exit) => activeCrosswalks.Count > 0 &&
            (activeCrosswalks.ContainsKey(entry) || string.IsNullOrEmpty(exit) || activeCrosswalks.ContainsKey(exit));

        bool HasOccupancy()
        {
            reservations.RemoveAll(reservation => !reservation.vehicle);
            return occupant || reservations.Count > 0 || activeCrosswalks.Count > 0;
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
