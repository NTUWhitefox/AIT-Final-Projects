using System;
using System.Collections.Generic;
using UnityEngine;

namespace AIT.Riding
{
    public sealed class CityJunction : MonoBehaviour
    {
        public RideTestSession session;
        public bool signalControlled;
        [Range(0, 46)] public float phaseOffsetSeconds;
        public PreviewTrafficSignal northSouthSignal, eastWestSignal;
        readonly List<(CityTrafficVehicle vehicle, CityTrafficTurn turn, bool phaseA)> reservations = new();
        float elapsed;
        int pedestrianUsers;
        void OnEnable() { if (session) session.SessionEvent += OnSessionEvent; ApplySignals(); }
        void OnDisable() { if (session) session.SessionEvent -= OnSessionEvent; }
        void OnSessionEvent(string name, string detail)
        { if (name == "stage_reset") { reservations.Clear(); elapsed = 0; pedestrianUsers = 0; ApplySignals(); } }
        void Update()
        { if (session && session.Running) { if (pedestrianUsers == 0) elapsed += Time.deltaTime; ApplySignals(); } }
        PreviewSignalColour Phase(bool northSouth)
        {
            float t = Mathf.Repeat(elapsed + phaseOffsetSeconds, 46);
            if (northSouth) return t < 18 ? PreviewSignalColour.Green : t < 21 ? PreviewSignalColour.Amber : PreviewSignalColour.Red;
            return t >= 23 && t < 41 ? PreviewSignalColour.Green : t >= 41 && t < 44 ? PreviewSignalColour.Amber : PreviewSignalColour.Red;
        }
        public bool TryReserve(CityTrafficVehicle car, float approachYaw, bool committed)
            => TryReserve(car, null, Mathf.Abs(Mathf.Cos(approachYaw * Mathf.Deg2Rad)) > .5f, committed);
        internal bool TryReserve(CityTrafficVehicle car, CityTrafficTurn turn, bool committed)
            => TryReserve(car, turn, turn.phaseA, committed);
        bool TryReserve(CityTrafficVehicle car, CityTrafficTurn turn, bool phaseA, bool committed)
        {
            if (pedestrianUsers > 0 && !committed) return false;
            if (BlockingVehicle(car, turn, phaseA)) return false;
            if (signalControlled && Phase(phaseA) != PreviewSignalColour.Green && !committed)
            { Release(car); return false; }
            foreach (var entry in reservations)
                if (entry.vehicle == car) return true;
            reservations.Add((car, turn, phaseA));
            return true;
        }

        internal CityTrafficVehicle BlockingVehicle(CityTrafficVehicle car, CityTrafficTurn turn, bool phaseA)
        {
            foreach (var entry in reservations)
            {
                if (!entry.vehicle || entry.vehicle == car) continue;
                if ((signalControlled && entry.phaseA != phaseA) || turn == null || entry.turn == null ||
                    turn.movementId == 0 || entry.turn.movementId == 0 || turn.conflictingMovements == null)
                    return entry.vehicle;
                if (turn.movementId == entry.turn.movementId
                    ? !turn.permitsFollowingInJunction || !entry.vehicle.AdvancingThrough(turn)
                    : Array.IndexOf(turn.conflictingMovements, entry.turn.movementId) >= 0 &&
                        !entry.vehicle.HasClearedConflict(car, turn, entry.turn))
                    return entry.vehicle;
            }
            return null;
        }

        public void Release(CityTrafficVehicle car)
        {
            for (int i = 0; i < reservations.Count; i++)
                if (reservations[i].vehicle == car)
                {
                    reservations.RemoveAt(i);
                    return;
                }
        }
        public bool TryBeginPedestrian()
        {
            if (reservations.Count > 0 || !signalControlled || Phase(true) != PreviewSignalColour.Red || Phase(false) != PreviewSignalColour.Red) return false;
            pedestrianUsers++; return true;
        }
        public void EndPedestrian() { pedestrianUsers = Mathf.Max(0, pedestrianUsers - 1); }
        public bool PedestrianClearance => pedestrianUsers > 0;
        void ApplySignals()
        {
            if (!signalControlled) return;
            Set(northSouthSignal, ReadSignal(true));
            Set(eastWestSignal, ReadSignal(false));
        }
        public PreviewSignalColour ReadSignal(bool northSouth)
        {
            if (!signalControlled) return PreviewSignalColour.Green;
            if (pedestrianUsers > 0) return PreviewSignalColour.Red;
            foreach (var entry in reservations)
                if (entry.phaseA != northSouth) return PreviewSignalColour.Red;
            return Phase(northSouth);
        }
        static void Set(PreviewTrafficSignal signal, PreviewSignalColour colour)
        { if (signal && signal.colour != colour) { signal.colour = colour; signal.Apply(); } }
    }
}
