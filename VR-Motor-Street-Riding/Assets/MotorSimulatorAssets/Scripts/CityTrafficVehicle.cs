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
        [SerializeReference, HideInInspector] public RideCurbMergeSite curbMerge;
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
        float studyBrakeSpeed = float.PositiveInfinity;
        float studyCruiseSpeed = float.PositiveInfinity;
        float studyBrakeRate;
        float studyPassStart, studyPassOffset, studyPassTargetOffset, studyPassHold, studyClearedJunctionUntil;
        const float StudyPassTransition = 6f;
        internal bool StudyOvertaking { get; private set; }
        internal bool HasStudyCruise => !float.IsPositiveInfinity(studyCruiseSpeed);
        CityTrafficVehicle[] fleet;
        CityJunction reserved;
        DistrictSignalController reservedSignal;
        CityTrafficTurn reservedTurn;
        float reservedStop;
        float trafficRoom;
        internal float TravelRoom => trafficRoom;
        internal float StallStreetSpeed { get { var turn = NextTurn(Progress, out _, out _); return turn?.streetSpeed ?? -1; } }
        int fixedUpdates, drives;
        internal string StallStudyState => FormattableString.Invariant($"cruise={(HasStudyCruise ? studyCruiseSpeed.ToString("F1") : "-")},brake={(float.IsPositiveInfinity(studyBrakeSpeed) ? "-" : studyBrakeSpeed.ToString("F1"))},curb={curbMerge != null},overtaking={StudyOvertaking},pass={studyPassOffset:F1},fu={fixedUpdates},drv={drives},prog={Progress:F1},active={isActiveAndEnabled}");
        internal float PastStopLine => reservedTurn == null ? float.NaN : Progress - reservedStop;
        internal string StallBlocker => districtFlow ? districtFlow.LastBlocker : "-";
        internal bool AdvancingThrough(CityTrafficTurn turn)
        {
            if (reservedTurn == null || Progress <= reservedStop + .55f || Speed <= 1.1f) return false;
            return turn.signal
                ? reservedSignal == turn.signal && reservedTurn.signalStream == turn.signalStream
                : reserved == turn.junction && turn.movementId != 0 && reservedTurn.movementId == turn.movementId;
        }

        internal bool CanFollowThroughSignal(CityTrafficTurn turn)
        {
            if (!AdvancingThrough(turn)) return false;
            // On a bend, leave the crossing to the leader until it reaches the exit.
            return turn.permitsFollowingInJunction || releaseAt - Progress <= 1 &&
                HasRoomToClearExit(releaseAt - Progress);
        }

        internal bool HasRoomToClearExit(float distance) => Speed > 1.25f && trafficRoom >= distance + .5f;

        internal bool HasClearedConflict(CityTrafficVehicle entering, CityTrafficTurn turn, CityTrafficTurn clearingTurn)
        {
            return districtFlow && entering.districtFlow == districtFlow && reservedTurn == clearingTurn &&
                Progress > reservedStop + .05f && districtFlow.ConflictCleared(entering, turn, this, clearingTurn,
                    Progress - reservedStop + clearingTurn.stop);
        }

        internal bool CanClearSignalConflict(CityTrafficVehicle entering, CityTrafficTurn turn)
        {
            return districtFlow && entering.districtFlow == districtFlow && reservedTurn != null &&
                reservedSignal && reservedSignal == turn.signal && Progress > reservedStop + .05f &&
                districtFlow.ClearsBeforeArrival(entering, turn, this, reservedTurn, Progress - reservedStop + reservedTurn.stop, trafficRoom);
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
        void OnEnable() { if (session) session.SessionEvent += OnSessionEvent; NoteMoved(); }
        void OnDisable()
        {
            NoteMoved();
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
            ClearStudyBrake();
            ClearStudyCruise();
            studyPassOffset = 0;
            StudyOvertaking = false;
            studyClearedJunctionUntil = 0;
            trafficRoom = 0;
            Progress = initialProgress; Speed = SteeringDegrees = 0;
            if (steeringAssembly) steeringAssembly.localRotation = Quaternion.identity;
            if (leaningVisual) leaningVisual.localRotation = Quaternion.identity;
            if (curbMerge != null)
            {
                curbMerge.Reset();
                transform.SetPositionAndRotation(curbMerge.path[0], Quaternion.Euler(0, curbMerge.parkedYaw, 0));
                NoteMoved();
                previousPosition = transform.position;
                previousRotation = transform.rotation;
                if (motionVisual) motionVisual.SetLocalPositionAndRotation(Vector3.zero, Quaternion.identity);
            }
            else if (distances != null) SetPose(Progress);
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
            SampleRoute(progress, out rearAxle, out yaw, out curvature);
            if (studyPassOffset == 0) return;
            float offset = StudyPassingOffset(progress);
            if (Mathf.Abs(offset) < .001f) return;
            var forward = Quaternion.Euler(0, yaw, 0) * Vector3.forward;
            rearAxle += CityRoadNetwork.Right(forward) * offset;
            float slope = (StudyPassingOffset(progress + .25f) - StudyPassingOffset(progress - .25f)) / .5f;
            yaw += Mathf.Atan(slope) * Mathf.Rad2Deg;
        }

        void SampleRoute(float progress, out Vector3 rearAxle, out float yaw, out float curvature)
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
            NoteMoved();
        }

        // Keeps the traffic flow's per-step obstacle snapshot in step with this body.
        void NoteMoved() { if (districtFlow) districtFlow.VehicleMoved(this); }
        // Whether the junction the vehicle passes just before `progress` has traffic signals.
        internal bool StudySignalledAt(float progress) => NextTurn(progress, out _, out _)?.junction?.signalControlled == true;

        CityTrafficTurn NextTurn(float progress, out float lap, out int index)
        {
            float currentLap = Mathf.Floor(progress / Length) * Length;
            for (index = 0; index < turns.Length; index++)
            {
                var turn = turns[index];
                if (currentLap + (districtFlow ? turn.clear : turn.end + 2) >= progress) { lap = currentLap; return turn; }
            }
            index = 0;
            lap = currentLap + Length; return turns[0];
        }

        internal bool ClearStraightAhead()
            => CanBrakeFrom(Progress, Speed);

        internal bool CanBrakeFrom(float progress, float speed)
        {
            if (turns is not { Length: > 0 } || Length <= 0) return false;
            var turn = NextTurn(progress, out float lap, out _);
            float lookAhead = Mathf.Max(6, speed * 1.25f + 1);
            if (lap + turn.start - progress < lookAhead ||
                turn.signal && turn.signal.ReadSignal(turn.signalApproach) != PreviewSignalColour.Green &&
                lap + turn.stop - progress < lookAhead) return false;
            Sample(progress, out _, out float currentYaw, out float currentCurve);
            Sample(progress + lookAhead, out _, out float yaw, out float curve);
            return Mathf.Abs(Mathf.DeltaAngle(currentYaw, yaw)) < 11 &&
                Mathf.Abs(currentCurve) < .034f && Mathf.Abs(curve) < .034f;
        }

        internal bool CanStage => isActiveAndEnabled && !reserved && !reservedSignal && distances != null &&
            (curbMerge == null || curbMerge.Joined) && !StudyPassActive;
        // A fleet car parked out of play by the background-traffic setting: it can be brought in
        // for an event, which is how a car is "made" where the live traffic has none to offer.
        internal bool CanStageParked => !gameObject.activeSelf && !reserved && !reservedSignal && distances != null && curbMerge == null;

        internal bool StudyCanApproach(float progress, float travel)
        {
            if (turns is not { Length: > 0 }) return true;
            var turn = NextTurn(progress, out float lap, out _);
            float stop = lap + turn.stop;
            // A staged actor has no junction reservation. Starting beyond the
            // stop line leaves the regular traffic controller unable to enter.
            if ((turn.signal || turn.junction) && progress > stop + .05f)
            {
                if (progress < lap + turn.end + .60f) return false;
                turn = NextTurn(lap + turn.clear + .01f, out lap, out _);
                stop = lap + turn.stop;
            }
            return !turn.signal || stop > progress + travel ||
                turn.signal.ReadSignal(turn.signalApproach) == PreviewSignalColour.Green;
        }

        internal bool StudyPassActive => studyPassOffset != 0 &&
            Progress < studyPassStart + studyPassHold + StudyPassTransition;

        float StudyPassingOffset(float progress)
        {
            float station = progress - studyPassStart;
            // Blend onto the passing line over the approach, so an actor fed in from
            // upstream follows its own lane until the encounter road.
            float entry = station < 0 ? Mathf.Clamp01(1 + station / StudyPassTransition) : 1;
            float exit = (studyPassHold + StudyPassTransition - station) / StudyPassTransition;
            return studyPassOffset * Mathf.SmoothStep(0, 1, entry) * Mathf.SmoothStep(0, 1, Mathf.Clamp01(exit));
        }

        internal void SetStudyPass(float start, float offset, float hold)
        {
            studyPassStart = start;
            studyPassOffset = studyPassTargetOffset = Mathf.Abs(offset) < .06f ? 0 : offset;
            studyPassHold = hold;
        }

        internal float StudyPassOffset => studyPassTargetOffset;

        // Widen or narrow the passing line gradually while the pass is under way.
        internal void AdjustStudyPass(float offset)
        {
            if (studyPassOffset == 0) return;
            studyPassTargetOffset = Mathf.Abs(offset) < .06f ? 0 : offset;
        }

        internal bool StudyPassFitsRoad(CityRoadNetwork road, float? offset = null)
        {
            if (!road || turns is not { Length: > 0 }) return false;
            float keep = studyPassOffset;
            if (offset.HasValue) studyPassOffset = offset.Value;
            try { return StudyPassFits(road); }
            finally { studyPassOffset = keep; }
        }

        bool StudyPassFits(CityRoadNetwork road)
        {
            if (studyPassOffset == 0) return true;
            SampleRoute(studyPassStart, out _, out float initialYaw, out _);
            float length = studyPassHold + 2 * StudyPassTransition;
            int samples = Mathf.CeilToInt(length / .75f);
            for (int i = 0; i <= samples; i++)
            {
                float along = length * i / samples - StudyPassTransition;
                Sample(studyPassStart + along, out var axle, out float yaw, out _);
                var rotation = Quaternion.Euler(0, yaw, 0);
                if ((along >= 0 && along <= studyPassHold && Mathf.Abs(Mathf.DeltaAngle(initialYaw, yaw)) > 34) ||
                    !road.IsDrivable(axle, .48f) || !road.IsDrivable(axle + rotation * Vector3.forward * wheelbase, .48f))
                    return false;
            }
            return true;
        }

        internal void CancelUnstartedStudyPass() => studyPassOffset = 0;

        internal float StudyNextStop(float progress)
        {
            if (Length <= 0 || turns is not { Length: > 0 }) return -1;
            progress = Mathf.Repeat(progress, Length);
            float best = float.PositiveInfinity;
            for (int lap = 0; lap <= 1; lap++)
                foreach (var turn in turns)
                {
                    float stop = lap * Length + turn.stop;
                    if ((turn.signal || turn.junction) && stop >= progress - .1f) best = Mathf.Min(best, stop - progress);
                }
            return float.IsInfinity(best) ? -1 : best;
        }

        // Alley yield crossings sit 4-25 m after most junction exits, so only a signal cuts the
        // straight a study lead is given; it passes yield lines with its ordinary give-way logic.
        internal float StudyRoadLength(float progress, NavigationLine route, float routeStart, float length)
        {
            if (Length <= 0 || turns is not { Length: > 0 }) return 0;
            progress = Mathf.Repeat(progress, Length);
            for (int lap = 0; lap <= Mathf.CeilToInt((progress + length) / Length); lap++)
                foreach (var turn in turns)
                {
                    float stop = lap * Length + turn.stop;
                    if (turn.signal && stop >= progress - .1f && stop <= progress + length + .5f)
                        length = Mathf.Max(0, stop - progress - .5f);
                }
            float clear = 0;
            for (float offset = 0; ; offset += 2)
            {
                float distance = Mathf.Min(length, offset);
                Sample(progress + distance, out var point, out var yaw, out _);
                float station = routeStart + distance;
                var from = route.At(station - .5f);
                var heading = (route.At(station + .5f) - from).normalized;
                // Scooters keep right of the lane centre the rider follows; 2 m still counts as the same road.
                if ((point - route.At(station)).sqrMagnitude > 2f * 2f ||
                    Vector3.Dot(Quaternion.Euler(0, yaw, 0) * Vector3.forward, heading) < .965f)
                    return clear;
                if (distance >= length) return length;
                clear = distance;
            }
        }

        internal bool FindStudyProgress(Vector3 position, Vector3 forward, out float progress)
            => FindStudyProgress(position, forward, .7f, 4, out progress);

        internal bool FindOvertakingProgress(Vector3 position, Vector3 forward, out float progress)
            => FindStudyProgress(position, forward, 2.1f, 14, out progress);

        // `found` rather than comparing `best` with the recomputed product: the runtime may evaluate
        // `tolerance * tolerance` at higher precision than the stored float, and then an empty
        // search compared as a hit at progress 0.
        bool FindStudyProgress(Vector3 position, Vector3 forward, float tolerance, float sampleRadiusSquared, out float progress)
        {
            progress = 0;
            float best = tolerance * tolerance;
            bool found = false;
            for (int i = 1; i < pathPoints.Length; i++)
            {
                var start = pathPoints[i - 1];
                if ((start - position).sqrMagnitude > sampleRadiusSquared) continue;
                var segment = pathPoints[i] - start;
                if (segment.sqrMagnitude < .0001f || Vector3.Dot(segment.normalized, forward) < .97f) continue;
                float t = Mathf.Clamp01(Vector3.Dot(position - start, segment) / segment.sqrMagnitude);
                float error = (start + segment * t - position).sqrMagnitude;
                if (error >= best) continue;
                progress = Mathf.Lerp(distances[i - 1], distances[i], t);
                best = error;
                found = true;
            }
            return found;
        }

        internal void StageForStudy(float progress, float speed)
        {
            ClearStudyBrake();
            studyCruiseSpeed = speed;
            studyClearedJunctionUntil = 0;
            Progress = progress;
            Speed = speed;
            trafficRoom = 0;
            SetPose(progress);
            Lamps(false, 0);
        }

        // A run-in that starts behind a junction the rider has already crossed follows the
        // rider through it the way a following scooter does, instead of stopping at the line.
        // Every signal or junction whose stop line lies between here and `progress` is cleared
        // through to its exit, so the actor is never caught past a line it did not reserve.
        internal void StudyClearJunctionsUntil(float progress)
        {
            if (turns is not { Length: > 0 } || Length <= 0) return;
            float cleared = studyClearedJunctionUntil;
            for (float lap = Mathf.Floor(Progress / Length) * Length; lap <= progress; lap += Length)
                foreach (var turn in turns)
                {
                    if (!turn.signal && !turn.junction) continue;
                    float stop = lap + turn.stop;
                    if (stop >= Progress - .5f && stop <= progress) cleared = Mathf.Max(cleared, lap + turn.clear + .01f);
                }
            studyClearedJunctionUntil = cleared;
        }

        internal void ClearStudyCruise() => studyCruiseSpeed = float.PositiveInfinity;
        internal void SetStudyCruise(float speed) => studyCruiseSpeed = speed;
        internal void HoldStudyCruise() => studyCruiseSpeed = Speed;
        internal void PaceStudyOvertake(float speed)
        {
            if (!StudyOvertaking && turns is { Length: > 0 })
            {
                var completed = NextTurn(Progress, out float lap, out _);
                if (Progress >= lap + completed.end + .60f)
                    studyClearedJunctionUntil = lap + completed.clear + .01f;
            }
            StudyOvertaking = true;
            SetStudyCruise(speed);
        }

        internal void EndStudyOvertake()
        {
            StudyOvertaking = false;
            ClearStudyCruise();
            // An abandoned pass must not leave the scooter parked on the passing line: a stopped
            // overtaker facing oncoming traffic there blocks the road both ways until the pass range
            // is driven out, which a stopped scooter never does. Pull back onto its own lane instead.
            studyPassTargetOffset = 0;
        }

        internal void ApplyStudyBrake(float targetSpeed)
        {
            studyBrakeSpeed = targetSpeed;
            studyBrakeRate = 0;
        }

        internal void ClearStudyBrake() => studyBrakeSpeed = float.PositiveInfinity;
        internal static float RampStudyBrake(float rate, float dt) => Mathf.MoveTowards(rate, 5, 12 * dt);
        static readonly Unity.Profiling.ProfilerMarker SnapshotMarker = new("Traffic.BuildSnapshot"),
            LimitMarker = new("Traffic.TravelLimit"), DriveMarker = new("Traffic.Drive");

        void FixedUpdate()
        {
            fixedUpdates++;
            if (distances == null || curbMerge != null && !curbMerge.Joined) return;
            previousPosition = transform.position;
            previousRotation = transform.rotation;
            if (session && !session.Running) return;
            if (districtFlow) using (SnapshotMarker.Auto()) districtFlow.BeginVehicleStep();
            if ((reserved || reservedSignal) && Progress > releaseAt) ReleaseReservation();
            if (studyPassOffset != 0 && studyPassOffset != studyPassTargetOffset)
                studyPassOffset = Mathf.MoveTowards(studyPassOffset, studyPassTargetOffset, 1.8f * Time.fixedDeltaTime);
            var turn = NextTurn(Mathf.Max(Progress, studyClearedJunctionUntil), out float lap, out int index);
            float usable;
            using (LimitMarker.Auto()) usable = districtFlow ? DistrictTravelLimit(turn, lap) : PreviewTravelLimit(turn, lap);
            trafficRoom = usable;
            using (DriveMarker.Auto()) Drive(turn, lap, index, usable);
            NoteStall(turn, lap, usable);
            drives++;
            if (studyPassOffset != 0 && !StudyPassActive) studyPassOffset = 0;
        }

        float stalledSeconds, nextStallReport = 6;
        string signalDecision = "-";
        // A vehicle held at a standstill for 6 s reports what holds it, every 6 s, so a car that sits
        // at a green light or an empty yield line can be traced to the check that stops it.
        void NoteStall(CityTrafficTurn turn, float lap, float usable)
        {
            if (!districtFlow || !session || Speed > .15f || usable > 1.5f) { stalledSeconds = 0; nextStallReport = 6; return; }
            stalledSeconds += Time.fixedDeltaTime;
            if (stalledSeconds < nextStallReport) return;
            nextStallReport += 6;
            float free = districtFlow.FreeDistance(this);
            string blocker = districtFlow.LastBlocker;
            float stop = lap + turn.stop - Progress;
            string kind = turn.signal ? "signal" : turn.junction && Progress <= lap + turn.clear ? "yield" : "none";
            string colour = turn.signal ? turn.signal.ReadSignal(turn.signalApproach).ToString() : "-";
            // Waiting at a red light or queued behind the rider is ordinary; only the rest is logged.
            if (colour == "Red" || colour == "Amber") { stalledSeconds = 0; nextStallReport = 6; return; }
            if (blocker == "rider") return;
            bool holds = turn.signal ? reservedSignal == turn.signal && reservedTurn == turn : reserved == turn.junction && reservedTurn == turn;
            bool passage = kind != "none" && districtFlow.PassageClear(this, lap + turn.clear, turn);
            string entry = turn.signal ? turn.signal.TrafficEntryAllowed(turn, this, false, false).ToString() : "-";
            string passBlocker = districtFlow.LastBlocker;
            string other = "-";
            // Describe the vehicle in the way: the one directly ahead, else the one holding the passage.
            string lookFor = blocker != "none" ? blocker : passBlocker;
            if (fleet != null) foreach (var car in fleet)
                if (car && car.name == lookFor)
                {
                    var rel = car.transform.position - transform.position;
                    other = FormattableString.Invariant($"yaw={car.transform.eulerAngles.y:F0},ahead={Vector3.Dot(rel, transform.forward):F2},side={Vector3.Dot(rel, transform.right):F2},v={car.Speed:F1},x={car.transform.position.x:F1},z={car.transform.position.z:F1},stop={car.StudyNextStop(car.Progress) - car.Progress:F1},{car.StallStudyState}");
                    break;
                }
            session.Emit("traffic_stall", FormattableString.Invariant(
                $"actor={name};stalled_s={stalledSeconds:F0};x_m={transform.position.x:F1};z_m={transform.position.z:F1};usable_m={usable:F2};free_m={free:F2};blocker={blocker};stop_m={stop:F1};kind={kind};colour={colour};holds={holds};passage={passage};passage_blocker={passBlocker};entry={entry};entry_why={(turn.signal ? turn.signal.EntryDenialReason(turn, this) : "-")};yaw={transform.eulerAngles.y:F0};other={other};decision={signalDecision};yield_why={(kind == "yield" ? (turn.junction.BlockingVehicle(this, turn, turn.phaseA) is { } blockingCar ? blockingCar.name + "," + blockingCar.StallStudyState : turn.junction.PedestrianClearance ? "pedestrians" : "none") : "-")};self={StallStudyState};study={HasStudyCruise}"));
        }

        internal void MoveFromParking(Vector3 point, Quaternion rotation, float speed, int indicator)
        {
            previousPosition = transform.position;
            previousRotation = transform.rotation;
            Vector3 displacement = point - previousPosition;
            float travelled = displacement.magnitude * (Vector3.Dot(displacement, rotation * Vector3.forward) < 0 ? -1 : 1);
            float curve = Mathf.Abs(travelled) > .001f
                ? Mathf.DeltaAngle(previousRotation.eulerAngles.y, rotation.eulerAngles.y) * Mathf.Deg2Rad / travelled : 0;
            bool brakingNow = speed < Speed - .01f;
            Speed = speed;
            transform.SetPositionAndRotation(point, rotation);
            NoteMoved();
            AnimateWheels(travelled, curve);
            Lamps(brakingNow, indicator);
        }

        internal void JoinFromParking(float speed)
        {
            Speed = speed;
            Progress = initialProgress;
            MoveTo(Progress);
            Lamps(false, 0);
        }

        internal void ParkingIndicator(bool indicate) => Lamps(false, indicate ? -1 : 0);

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
            if (holds && ahead < -.005f) { signalDecision = "past_line"; return usable; }
            var colour = turn.signal.ReadSignal(turn.signalApproach);
            float amberLeft = colour == PreviewSignalColour.Amber ? turn.signal.AmberRemaining(turn.signalApproach) : 0;
            bool continueOnYellow = ContinuesOnYellow(ahead, Speed, amberLeft, yellowCommitSeconds);
            bool mayEnter = colour == PreviewSignalColour.Green || continueOnYellow;
            // Plan the yield from a normal braking distance. Acquire a reservation only near the line.
            float approachDistance = Speed * Speed / (2 * braking) + Speed * followingTime + 2.5f;
            if (mayEnter && ahead > approachDistance) { signalDecision = "far"; return usable; }
            float room = Mathf.Max(0, ahead);
            bool reserve = ahead <= Mathf.Max(.55f, Speed * .18f);
            bool roomOk = usable > room + .12f, passageOk = roomOk && districtFlow.PassageClear(this, lap + turn.clear, turn);
            bool entryOk = passageOk && turn.signal.TrafficEntryAllowed(turn, this, continueOnYellow, reserve);
            signalDecision = FormattableString.Invariant($"enter={mayEnter},room={roomOk},passage={passageOk},entry={entryOk},reserve={reserve},usable={usable:F2}");
            if (mayEnter && entryOk)
            {
                if (!reserve) return usable;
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

        // Time this vehicle needs to cover `travel` metres from `progress` at `pace`, slowing for
        // the bends on its route the way its driver does and regaining speed at its acceleration.
        internal float StudyTravelSeconds(float progress, float travel, float pace)
        {
            const float step = 2.5f;
            float seconds = 0, speed = pace, gain = Mathf.Max(.8f, acceleration);
            for (float d = 0; d < travel; d += step)
            {
                float allowed = Mathf.Max(1.5f, StudyOvertakePaceLimit(progress + d, pace));
                float length = Mathf.Min(step, travel - d);
                speed = allowed < speed ? allowed : Mathf.Min(allowed, Mathf.Sqrt(speed * speed + 2 * gain * length));
                seconds += length / speed;
            }
            return seconds;
        }

        internal float StudyOvertakePaceLimit(float progress, float requestedSpeed)
        {
            if (turns is not { Length: > 0 }) return requestedSpeed;
            var turn = NextTurn(progress, out float lap, out _);
            return PaceForBends(turn, lap, progress, requestedSpeed);
        }

        float PaceForBends(CityTrafficTurn turn, float lap, float progress, float target)
        {
            // An overtaker on a study pass corners the way a hurried scooter does.
            float cornerScale = StudyOvertaking ? 1.35f : 1, lateral = StudyOvertaking ? 3.2f : 1.8f;
            if (turn.cornerSpeed > 0 && progress < lap + turn.end)
                target = Mathf.Min(target, Mathf.Sqrt(turn.cornerSpeed * cornerScale * turn.cornerSpeed * cornerScale + 2 * braking * Mathf.Max(0, lap + turn.start - progress)));
            for (float d = 0; d <= 22; d += 1)
            {
                Sample(progress + d, out _, out _, out float c);
                if (Mathf.Abs(c) > .001f) target = Mathf.Min(target, Mathf.Sqrt(lateral / Mathf.Abs(c) + 2 * braking * d));
            }
            return target;
        }

        void Drive(CityTrafficTurn turn, float lap, int turnIndex, float usable)
        {
            float target = HasStudyCruise ? studyCruiseSpeed : cruiseKph / 3.6f;
            if (turn.streetSpeed > 0 && !StudyOvertaking) target = Mathf.Min(target, turn.streetSpeed);
            target = PaceForBends(turn, lap, Progress, target);
            float brakingRoom = Mathf.Max(0, usable - .05f);
            float reaction = braking * followingTime;
            target = Mathf.Min(target, Mathf.Sqrt(reaction * reaction + 2 * braking * brakingRoom) - reaction);
            float deceleration = braking;
            if (studyBrakeSpeed < target)
            {
                target = studyBrakeSpeed;
                studyBrakeRate = RampStudyBrake(studyBrakeRate, Time.fixedDeltaTime);
                deceleration = studyBrakeRate;
            }
            float previousSpeed = Speed;
            Speed = Mathf.MoveTowards(Speed, target, (target < Speed ? deceleration : acceleration) * Time.fixedDeltaTime);
            float step = Mathf.Min(Speed * Time.fixedDeltaTime, usable);
            if (districtFlow) Speed = Mathf.Min(Speed, step / Time.fixedDeltaTime);
            Progress += step; MoveTo(Progress);
            Sample(Progress + .7f, out _, out _, out float curve);
            AnimateWheels(step, curve);
            float lead = driverSeed == 0 ? 22 : Mathf.Clamp(Speed * indicatorLead, 5, 21);
            int indicator = lap + turn.start - Progress < lead && Progress < lap + turn.end + 1 &&
                UsesIndicator(indicatorUse, driverSeed, turnIndex, Mathf.RoundToInt(lap / Length)) ? turn.direction : 0;
            Lamps(Speed < previousSpeed - .001f || Speed < .05f, indicator);
        }

        void AnimateWheels(float step, float curve)
        {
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
