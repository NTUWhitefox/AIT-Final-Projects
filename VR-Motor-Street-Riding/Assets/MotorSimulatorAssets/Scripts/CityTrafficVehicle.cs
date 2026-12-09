using System;
using AIT.Riding.Authoring;
using UnityEngine;

namespace AIT.Riding
{
    [Serializable] public sealed class CityTrafficTurn
    {
        public CityJunction junction;
        public DistrictSignalController signal;
        public string signalApproach, signalExit, signalMovement;
        public string signalStream;
        public string[] signalConflicts = Array.Empty<string>();
        public bool permitsFollowingInJunction;
        public float start, end, stop, approachYaw;
        public float clear;
        public bool phaseA;
        public int direction; // +1 right, -1 left
        public int approachLane; // 0 undivided, 1 inner, 2 outer
        public int movementId;
        public int[] conflictingMovements;
        public float cornerSpeed;
        public float streetSpeed;
    }

    public sealed class CityTrafficVehicle : MonoBehaviour
    {
        public RideTestSession session;
        public DistrictTrafficFlow districtFlow;
        public Transform[] wheels;
        public Transform steeringAssembly, leaningVisual;
        public Color brakeEmission = Color.white;
        public Vector3[] pathPoints;
        public float[] pathYaw, pathCurvature;
        public CityTrafficTurn[] turns;
        public float initialProgress, cruiseKph = 20, acceleration = 1.5f, braking = 3;
        public float wheelbase = 2.95f, rearAxleZ = -1.45f, wheelRadius = .32f;
        public float yellowCommitSeconds;
        [Range(0, 1)] public float indicatorUse = 1;
        public float indicatorLead = 2.1f;
        public bool hideDarkIndicators;
        public Material litIndicatorMaterial;
        public float followingTime;
        public int driverSeed;
        public float Speed { get; private set; }
        public float Progress { get; private set; }
        public float ReservedApproachYaw { get; private set; }
        public float SteeringDegrees { get; private set; }
        public float Length => distances == null ? 0 : distances[distances.Length - 1];
        float[] distances, wheelRoll, wheelX;
        Quaternion[] wheelRest;
        (MeshRenderer renderer, int side, Material offMaterial)[] lamps;
        bool previousBrake;
        int previousIndicator;
        bool lampsSet;
        CityTrafficVehicle[] fleet;
        CityJunction reserved;
        DistrictSignalController reservedSignal;
        CityTrafficTurn reservedTurn;
        float reservedStop;
        internal bool AdvancingThrough(CityTrafficTurn turn)
        {
            if (reservedTurn == null || Progress <= reservedStop + .55f || Speed <= 1.1f) return false;
            return turn.signal
                ? reservedSignal == turn.signal && reservedTurn.signalStream == turn.signalStream
                : reserved == turn.junction && turn.movementId != 0 && reservedTurn.movementId == turn.movementId;
        }
        float releaseAt;
        MaterialPropertyBlock lampProperties;
        Transform motionVisual;
        Vector3 previousPosition;
        Quaternion previousRotation;

        void Awake()
        {
            if (districtFlow)
            {
                motionVisual = new GameObject("Vehicle visuals").transform;
                motionVisual.SetParent(transform, false);
                // Colliders stay on the simulation pose. Move only the model hierarchy.
                for (int i = transform.childCount - 2; i >= 0; i--)
                {
                    var child = transform.GetChild(i);
                    if (!child.GetComponentInChildren<Collider>(true)) child.SetParent(motionVisual, false);
                }
            }
            Initialise();
        }
        void OnEnable() { if (session) session.SessionEvent += OnSessionEvent; }
        void OnDisable()
        {
            if (session) session.SessionEvent -= OnSessionEvent;
            ReleaseReservation();
            if (motionVisual) motionVisual.SetLocalPositionAndRotation(Vector3.zero, Quaternion.identity);
        }
        void OnSessionEvent(string name, string detail) { if (name == "stage_reset") ResetRoute(); }
        public void Initialise()
        {
            if (pathPoints == null || pathPoints.Length < 2) return;
            distances = new float[pathPoints.Length];
            for (int i = 1; i < distances.Length; i++) distances[i] = distances[i - 1] + Vector3.Distance(pathPoints[i - 1], pathPoints[i]);
            wheelRest = new Quaternion[wheels.Length]; wheelRoll = new float[wheels.Length]; wheelX = new float[wheels.Length];
            for (int i = 0; i < wheels.Length; i++)
            { wheelRest[i] = wheels[i].localRotation; wheelX[i] = transform.InverseTransformPoint(wheels[i].position).x; }
            var renderers = GetComponentsInChildren<MeshRenderer>();
            var lights = new System.Collections.Generic.List<(MeshRenderer, int, Material)>();
            foreach (var renderer in renderers)
            {
                if (renderer.name.Contains("BrakeLight")) lights.Add((renderer, 0, null));
                else if (renderer.name.Contains("TurnSignal"))
                {
                    if (renderer.name.Contains("Left")) lights.Add((renderer, -1, renderer.sharedMaterial));
                    else if (renderer.name.Contains("Right")) lights.Add((renderer, 1, renderer.sharedMaterial));
                }
            }
            lamps = lights.ToArray();
            fleet = FindObjectsByType<CityTrafficVehicle>(FindObjectsSortMode.None);
            lampProperties = new MaterialPropertyBlock(); ResetRoute();
        }
        void ResetRoute()
        {
            ReleaseReservation();
            Progress = initialProgress; Speed = SteeringDegrees = 0;
            if (steeringAssembly) steeringAssembly.localRotation = Quaternion.identity;
            if (leaningVisual) leaningVisual.localRotation = Quaternion.identity;
            if (distances != null) SetPose(Progress);
            lampsSet = false;
            if (lamps != null) Lamps(false, 0);
        }
        void ReleaseReservation()
        {
            if (reserved) reserved.Release(this);
            if (reservedSignal) reservedSignal.Leave(this);
            reserved = null;
            reservedSignal = null;
            reservedTurn = null;
        }
        public void Sample(float progress, out Vector3 rearAxle, out float yaw, out float curvature)
        {
            float s = Mathf.Repeat(progress, Length);
            int index = Array.BinarySearch(distances, s);
            if (index < 0) index = ~index - 1;
            index = Mathf.Clamp(index, 0, distances.Length - 2);
            float t = Mathf.InverseLerp(distances[index], distances[index + 1], s);
            rearAxle = Vector3.Lerp(pathPoints[index], pathPoints[index + 1], t);
            yaw = Mathf.LerpAngle(pathYaw[index], pathYaw[index + 1], t);
            curvature = Mathf.Lerp(pathCurvature[index], pathCurvature[index + 1], t);
        }
        public void SetPose(float progress)
        {
            MoveTo(progress);
            previousPosition = transform.position;
            previousRotation = transform.rotation;
            if (motionVisual) motionVisual.SetLocalPositionAndRotation(Vector3.zero, Quaternion.identity);
        }

        void MoveTo(float progress)
        {
            Sample(progress, out var rear, out float yaw, out _);
            var rotation = Quaternion.Euler(0, yaw, 0);
            transform.SetPositionAndRotation(rear - rotation * Vector3.forward * rearAxleZ, rotation);
        }
        CityTrafficTurn NextTurn(out float lap, out int index)
        {
            float currentLap = Mathf.Floor(Progress / Length) * Length;
            for (index = 0; index < turns.Length; index++)
            {
                var turn = turns[index];
                if (currentLap + (districtFlow ? turn.clear : turn.end + 2) >= Progress) { lap = currentLap; return turn; }
            }
            index = 0;
            lap = currentLap + Length; return turns[0];
        }
        void FixedUpdate()
        {
            if (distances == null) return;
            previousPosition = transform.position;
            previousRotation = transform.rotation;
            if (session && !session.Running) return;
            if ((reserved || reservedSignal) && Progress > releaseAt) ReleaseReservation();
            var turn = NextTurn(out float lap, out int index);
            float usable = districtFlow ? DistrictTravelLimit(turn, lap) : PreviewTravelLimit(turn, lap);
            Drive(turn, lap, index, usable);
        }

        void LateUpdate()
        {
            if (!motionVisual) return;
            if (session && !session.Running)
            {
                previousPosition = transform.position;
                previousRotation = transform.rotation;
            }
            float t = RideTestSession.FixedRenderFraction;
            motionVisual.SetPositionAndRotation(Vector3.Lerp(previousPosition, transform.position, t),
                Quaternion.Slerp(previousRotation, transform.rotation, t));
        }
        float PreviewTravelLimit(CityTrafficTurn turn, float lap)
        {
            float stop = lap + turn.stop;
            float usable = 1000;
            if (lap + turn.start - Progress < Mathf.Max(18, Speed * Speed / (2 * braking) + 9))
            {
                ReservedApproachYaw = turn.approachYaw;
                bool committed = reserved == turn.junction && Progress > stop + .05f;
                if (!turn.junction.TryReserve(this, turn.approachYaw, committed)) usable = Mathf.Max(0, stop - Progress);
                else { reserved = turn.junction; releaseAt = lap + turn.end + 3.5f; }
            }
            return Mathf.Min(usable, ObstacleDistance());
        }
        float DistrictTravelLimit(CityTrafficTurn turn, float lap)
        {
            float usable = districtFlow.FreeDistance(this);
            float stop = lap + turn.stop;
            if (turn.signal) return SignalTravelLimit(turn, lap, stop, usable);
            if (!turn.junction || Progress > lap + turn.clear) return usable;
            float distanceToStop = stop - Progress;
            bool holds = reserved == turn.junction && reservedTurn == turn;
            if (holds && distanceToStop < -.05f) return usable;
            float brakingDistance = Speed * Speed / (2 * braking) + Speed * Time.fixedDeltaTime;
            if (distanceToStop > Mathf.Max(2.4f, brakingDistance + 1)) return usable;
            bool canClear = usable > Mathf.Max(0, distanceToStop) + .35f &&
                (driverSeed != 0 ? districtFlow.PassageClear(this, lap + turn.clear, turn) :
                    districtFlow.ExitClear(this, lap + turn.end, lap + turn.clear));
            if ((!reserved || holds) && canClear && turn.junction.TryReserve(this, turn, false))
            {
                reserved = turn.junction;
                reservedTurn = turn;
                reservedStop = stop;
                releaseAt = lap + turn.clear;
                return usable;
            }
            if (holds) ReleaseReservation();
            return Mathf.Min(usable, Mathf.Max(0, distanceToStop));
        }

        float SignalTravelLimit(CityTrafficTurn turn, float lap, float stop, float usable)
        {
            float ahead = stop - Progress;
            bool holds = reservedSignal == turn.signal && reservedTurn == turn;
            if (holds && ahead < -.035f) return usable;
            var colour = turn.signal.ReadSignal(turn.signalApproach);
            float amberLeft = colour == PreviewSignalColour.Amber ? turn.signal.AmberRemaining(turn.signalApproach) : 0;
            bool continueOnYellow = ContinuesOnYellow(ahead, Speed, amberLeft, yellowCommitSeconds);
            bool mayEnter = colour == PreviewSignalColour.Green || continueOnYellow;
            // Ask near the line, so a queued actor does not hold the intersection while still approaching it.
            if (mayEnter && ahead > Mathf.Max(1.1f, Speed * .55f)) return usable;
            float room = Mathf.Max(0, ahead);
            if (mayEnter && usable > room + .12f && districtFlow.PassageClear(this, lap + turn.clear, turn) &&
                (!string.IsNullOrEmpty(turn.signalStream) ? turn.signal.TryEnterTraffic(turn, this, continueOnYellow) :
                    string.IsNullOrEmpty(turn.signalMovement)
                    ? turn.signal.TryEnter(turn.signalApproach, this, continueOnYellow)
                    : turn.signal.TryEnterMovement(turn.signalMovement, this, continueOnYellow)))
            {
                reservedSignal = turn.signal;
                reservedTurn = turn;
                reservedStop = stop;
                releaseAt = lap + turn.clear;
                return usable;
            }
            if (holds) ReleaseReservation();
            return Mathf.Min(usable, room);
        }

        public static bool ContinuesOnYellow(float distance, float speed, float remaining, float willingness)
        {
            if (speed < 2.4f || remaining <= .25f || willingness <= 0) return false;
            float arrival = Mathf.Max(0, distance) / speed;
            return arrival <= willingness && arrival + .25f < remaining;
        }

        void Drive(CityTrafficTurn turn, float lap, int turnIndex, float usable)
        {
            float target = cruiseKph / 3.6f;
            if (turn.streetSpeed > 0) target = Mathf.Min(target, turn.streetSpeed);
            if (turn.cornerSpeed > 0 && Progress < lap + turn.end)
                target = Mathf.Min(target, Mathf.Sqrt(turn.cornerSpeed * turn.cornerSpeed + 2 * braking * Mathf.Max(0, lap + turn.start - Progress)));
            // Brake before the bend, using a 1.8 m/s² preview lateral envelope.
            for (float d = 0; d <= 22; d += 1)
            {
                Sample(Progress + d, out _, out _, out float c);
                if (Mathf.Abs(c) > .001f) target = Mathf.Min(target, Mathf.Sqrt(1.8f / Mathf.Abs(c) + 2 * braking * d));
            }
            float brakingRoom = Mathf.Max(0, usable - .05f);
            float reaction = braking * followingTime;
            target = Mathf.Min(target, Mathf.Sqrt(reaction * reaction + 2 * braking * brakingRoom) - reaction);
            float previousSpeed = Speed;
            Speed = Mathf.MoveTowards(Speed, target, (target < Speed ? braking : acceleration) * Time.fixedDeltaTime);
            float step = Mathf.Min(Speed * Time.fixedDeltaTime, usable);
            if (districtFlow) Speed = Mathf.Min(Speed, step / Time.fixedDeltaTime);
            Progress += step; MoveTo(Progress);
            Sample(Progress + .7f, out _, out _, out float curve);
            float requestedSteer = Mathf.Atan(wheelbase * curve) * Mathf.Rad2Deg;
            SteeringDegrees = Mathf.MoveTowards(SteeringDegrees, requestedSteer, 75 * Time.fixedDeltaTime);
            if (steeringAssembly)
                steeringAssembly.localRotation = Quaternion.Euler(0, SteeringDegrees, 0);
            if (leaningVisual)
            {
                float bank = -Mathf.Atan2(Speed * Speed * curve, 9.81f) * Mathf.Rad2Deg;
                leaningVisual.localRotation = Quaternion.Euler(0, 0, Mathf.Clamp(bank, -13, 13));
            }
            float steeringCurve = Mathf.Tan(SteeringDegrees * Mathf.Deg2Rad) / wheelbase;
            for (int i = 0; i < wheels.Length; i++)
            {
                bool front = wheels[i].name.Contains("Front");
                float angle = front && !steeringAssembly ? Mathf.Atan(wheelbase * steeringCurve / (1 - steeringCurve * wheelX[i])) * Mathf.Rad2Deg : 0;
                float radiusRatio = Mathf.Sqrt(Mathf.Pow(1 - curve * wheelX[i], 2) + (front ? Mathf.Pow(curve * wheelbase, 2) : 0));
                wheelRoll[i] = Mathf.Repeat(wheelRoll[i] + step * radiusRatio / wheelRadius * Mathf.Rad2Deg, 360);
                wheels[i].localRotation = wheelRest[i] * Quaternion.Euler(0, angle, 0) * Quaternion.Euler(wheelRoll[i], 0, 0);
            }
            float lead = driverSeed == 0 ? 22 : Mathf.Clamp(Speed * indicatorLead, 5, 21);
            int indicator = lap + turn.start - Progress < lead && Progress < lap + turn.end + 1 &&
                UsesIndicator(indicatorUse, driverSeed, turnIndex, Mathf.RoundToInt(lap / Length)) ? turn.direction : 0;
            Lamps(Speed < previousSpeed - .001f || Speed < .05f, indicator);
        }

        public static bool UsesIndicator(float likelihood, int seed, int turn, int lap)
        {
            if (likelihood >= 1) return true;
            if (likelihood <= 0) return false;
            uint value = unchecked((uint)(seed * 73856093 ^ turn * 19349663 ^ lap * 83492791));
            value ^= value >> 16;
            value *= 0x7feb352d;
            value ^= value >> 15;
            return (value & 0xffff) < likelihood * 65536;
        }
        float ObstacleDistance()
        {
            float available = 1000;
            foreach (var car in fleet)
            {
                if (!car || car == this) continue;
                var delta = car.transform.position - transform.position;
                float along = Vector3.Dot(delta, transform.forward);
                if (along > 0 && Mathf.Abs(Vector3.Dot(delta, transform.right)) < 2.2f)
                    available = Mathf.Min(available, Mathf.Max(0, along - 7.5f));
            }
            if (session && session.vehicleRoot)
                for (float d = 0; d <= 22; d += .75f)
                {
                    Sample(Progress + d, out var rear, out float yaw, out _);
                    var q = Quaternion.Euler(0, yaw, 0);
                    var centre = rear - q * Vector3.forward * rearAxleZ;
                    var local = Quaternion.Inverse(q) * (session.vehicleRoot.position - centre);
                    if (Mathf.Abs(local.x) < 1.65f && Mathf.Abs(local.z) < 3.9f)
                    { available = Mathf.Min(available, Mathf.Max(0, d - 1)); break; }
                }
            return available;
        }
        void Lamps(bool brakingNow, int indicator)
        {
            bool blink = Mathf.Repeat(Time.time + driverSeed * .173f, .8f) < .4f;
            int litSide = blink ? indicator : 0;
            if (lampsSet && previousBrake == brakingNow && previousIndicator == litSide) return;
            foreach (var (renderer, side, offMaterial) in lamps)
            {
                bool brake = side == 0;
                bool on = brake ? brakingNow : side == litSide;
                if (!brake && litIndicatorMaterial)
                {
                    var material = on ? litIndicatorMaterial : offMaterial;
                    if (renderer.sharedMaterial != material) renderer.sharedMaterial = material;
                    continue;
                }
                if (!brake && hideDarkIndicators) renderer.enabled = on;
                Color lit = brake ? brakeEmission : driverSeed == 0 ? Color.white : new Color(1f, .43f, .045f);
                lampProperties.Clear(); lampProperties.SetColor("_EmissionColor", on ? lit * 3 : Color.black);
                renderer.SetPropertyBlock(lampProperties);
            }
            lampsSet = true;
            previousBrake = brakingNow;
            previousIndicator = litSide;
        }
    }
}
