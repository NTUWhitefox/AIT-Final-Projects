using System;
using System.Collections.Generic;
using UnityEngine;

namespace AIT.Riding
{
    // Decides when to ask RideHaptics for a cue. Deliberately independent of the
    // study event system: like an on-board sensor it only reads the poses of road
    // users in the scene (traffic, parked vehicles, pedestrians, and any other actor
    // with a body) and estimates their motion from successive positions.
    //   Front   : a MOVING road user (>= FrontMinTargetSpeed) whose predicted time to contact
    //             < hapticFrontTtcSeconds, on two scans in a row. The rider's path is the current
    //             heading with the smoothed turn rate fading out (TurnFadeSeconds), cut where it
    //             leaves the carriageway. Not warned about: parked/stopped vehicles, standing
    //             pedestrians, pedestrians still off the carriageway at contact (sidewalk),
    //             oncoming vehicles outside the rider's line (own lane); walls are never targets.
    //             Before 2026-12-13 the path held the instantaneous turn rate for the whole
    //             horizon, so short steering taps swept it across oncoming lanes and sidewalks.
    //   Turn    : from hapticTurnCueMetres before the next route turn, repeated every
    //             TurnRepeatSeconds until that turn is taken (or the route is replanned).
    //   Rear-side: a vehicle overtaking the rider (same direction, closing >= BlindMinClosing)
    //             enters the configured zone beside / just behind the rider.
    // Runs after traffic (order 50) so poses are this step's; every third fixed step (30 Hz).
    [DefaultExecutionOrder(50)]
    public sealed class RideHapticTriggers : MonoBehaviour
    {
        const int StepsPerScan = 3;
        const float RescanSeconds = 5, SimStep = .05f;
        const float RiderRadius = .35f, Clearance = .15f, PedestrianRadius = .3f;
        const float MinRiderSpeed = 1, FrontCooldown = 1.5f, FrontRearmMargin = .5f, FrontRearmHold = 1;
        const float BlindMinRiderSpeed = 2, BlindMinVehicleSpeed = 1.5f, BlindSameDirection = .7f, BlindCooldown = 2.5f, BlindRearmHold = .5f;
        const float BlindMinClosing = 1;        // m/s faster than the rider along its heading
        const float FrontMinTargetSpeed = .5f;  // m/s; slower targets count as stationary
        const float YawRateSmoothing = .3f;     // s, low-pass of the rider's turn rate
        const float TurnFadeSeconds = .6f;      // s, how fast the predicted turn straightens out
        const float MaxPathYawRate = .8f;       // rad/s, cap on the predicted turn rate
        const int PathRoadCheckSteps = 4;       // carriageway check every 0.2 s of path
        const int FrontConfirmScans = 2;
        const float OncomingCos = .5f;          // heading within 60° of opposite
        const float OncomingCorridor = .6f;     // m of lateral clearance that keeps it in its own lane
        const float TurnRepeatSeconds = 1.2f, TurnGiveUpMetres = -15;

        sealed class Target
        {
            public Transform root;
            public BoxCollider box;
            public float radius;
            public bool vehicle;
            public string label;
            public bool tracked;
            public Vector2 centre, velocity;
            public float yaw, gap;
            public bool frontWarned;
            public int frontHits;
            public float frontClearSince = -1;
            public int blindSide;
            public float blindOutsideSince = -1;
        }

        // Read-outs for the telemetry (updated every scan while the ride runs).
        internal float FrontTtc { get; private set; } = float.PositiveInfinity;   // filtered, up to the horizon + margin
        internal string FrontTarget { get; private set; } = "";
        internal float LeadGap { get; private set; } = float.PositiveInfinity;    // body gap to the vehicle ahead in the rider's line
        internal float LeadSpeed { get; private set; }                            // its speed along the rider's heading
        internal float NearestVehicle { get; private set; } = float.PositiveInfinity;
        internal float NearestPedestrian { get; private set; } = float.PositiveInfinity;

        // Estimated ground velocity of the road user a collider belongs to (zero if not tracked).
        internal Vector2 VelocityOf(Component part)
        {
            if (!part) return Vector2.zero;
            foreach (var pair in targets)
                if (pair.Key && pair.Value.tracked && (part.transform == pair.Key || part.transform.IsChildOf(pair.Key))) return pair.Value.velocity;
            return Vector2.zero;
        }

        // Tracked road users near a point, for the per-ride actor log.
        internal void ForEachNear(Vector2 point, float radius, Action<string, bool, Vector2, Vector2, float, float> visit)
        {
            foreach (var target in targets.Values)
                if (target.tracked && (target.centre - point).sqrMagnitude <= radius * radius)
                    visit(target.label, target.vehicle, target.centre, target.velocity, target.yaw, target.gap);
        }

        RideTestSession session;
        readonly Dictionary<Transform, Target> targets = new();
        readonly List<Transform> stale = new();
        readonly List<Target> threatened = new();
        int step;
        float lastScan = -1, nextDiscover, lastFrontCue = float.NegativeInfinity;
        readonly float[] lastBlindCue = { float.NegativeInfinity, float.NegativeInfinity };
        RideNavigationDecision lastTurn;
        float lastTurnCue = float.NegativeInfinity;
        int turnRepeats;
        float smoothYawRate;
        Vector2[] pathPosition = Array.Empty<Vector2>(), pathHeading = Array.Empty<Vector2>();
        int pathSteps;

        public void Configure(RideTestSession owner) => session = owner;

        void FixedUpdate()
        {
            if (!session) return;
            if (!session.Running)
            {
                // Velocities restart from fresh positions after a pause.
                if (lastScan >= 0) foreach (var target in targets.Values) target.tracked = false;
                lastScan = -1;
                return;
            }
            if (++step % StepsPerScan != 0) return;
            float now = Time.fixedTime;
            if (now >= nextDiscover) { Discover(); nextDiscover = now + RescanSeconds; }
            float dt = lastScan < 0 ? 0 : now - lastScan;
            lastScan = now;
            Turn();
            Scan(now, dt);
        }

        // ---- Turn: fixed distance before the next route turn ----
        void Turn()
        {
            var navigation = session.Navigation;
            if (!navigation || !navigation.TryGetNextTurn(session.Model.position, out var decision, out float metres)) { lastTurn = null; return; }
            // The decision only changes once the rider has taken the turn (or a wrong exit
            // replanned the route), so the cue keeps repeating until then.
            if (metres > session.Settings.hapticTurnCueMetres || metres < TurnGiveUpMetres) return;
            var cue = decision.turn < 0 ? RideHapticCue.TurnLeft : RideHapticCue.TurnRight;
            float now = Time.fixedTime;
            bool first = decision != lastTurn;
            if (!first)
            {
                // Repeats only when they would actually play: not while another cue is running,
                // and not as a stream of "disabled" log lines in conditions without turn cues.
                if (now - lastTurnCue < TurnRepeatSeconds || session.Haptics.Busy || !session.Haptics.Enabled(cue)) return;
                turnRepeats++;
            }
            else turnRepeats = 0;
            lastTurn = decision;
            lastTurnCue = now;
            string status = session.Haptics.Cue(cue, FormattableString.Invariant(
                $"nav_turn;junction={decision.junction};metres={metres:F1};set_m={session.Settings.hapticTurnCueMetres:F0};repeat={turnRepeats}"));
            if (status != "disabled") decision.NoteCue(metres, status); // read back when the junction is scored
        }

        // ---- Front and rear-side, from the poses of road users ----
        void Scan(float now, float dt)
        {
            var model = session.Model;
            var settings = session.Settings;
            var rider = Flat(model.position);
            float yaw = model.yaw * Mathf.Deg2Rad;
            var forward = new Vector2(Mathf.Sin(yaw), Mathf.Cos(yaw));
            var right = new Vector2(forward.y, -forward.x);
            float speed = Mathf.Max(0, model.speed);
            float horizon = settings.hapticFrontTtcSeconds;

            // One predicted rider path per scan, shared by every target.
            smoothYawRate = dt > 0 ? Mathf.Lerp(smoothYawRate, model.yawRate, 1 - Mathf.Exp(-dt / YawRateSmoothing)) : model.yawRate;
            BuildPath(rider, yaw, speed, Mathf.Clamp(smoothYawRate, -MaxPathYawRate, MaxPathYawRate), horizon + FrontRearmMargin);

            Target nearest = null;
            float nearestTtc = float.PositiveInfinity, monitorTtc = float.PositiveInfinity;
            string monitorTarget = "";
            float leadGap = float.PositiveInfinity, leadSpeed = 0, vehicleGap = float.PositiveInfinity, pedestrianGap = float.PositiveInfinity;
            threatened.Clear();
            foreach (var target in targets.Values)
            {
                if (!target.root || !target.root.gameObject.activeInHierarchy) { target.tracked = false; target.frontHits = 0; continue; }
                Pose(target, out var centre, out var axisForward, out var axisRight, out var half);
                var velocity = target.tracked && dt > 0 ? (centre - target.centre) / dt : Vector2.zero;
                if (velocity.sqrMagnitude > 40 * 40) velocity = Vector2.zero; // teleport / respawn
                target.velocity = target.tracked ? Vector2.Lerp(target.velocity, velocity, .5f) : Vector2.zero;
                target.centre = centre;
                target.tracked = true;
                target.yaw = target.box ? Mathf.Atan2(axisForward.x, axisForward.y) * Mathf.Rad2Deg : 0;

                // Surroundings for the log: body gap, and the vehicle directly ahead in the rider's line.
                float gap = BodyGap(target, rider, centre, axisForward, axisRight, half);
                target.gap = gap;
                if (target.vehicle) vehicleGap = Mathf.Min(vehicleGap, gap);
                else pedestrianGap = Mathf.Min(pedestrianGap, gap);
                if (target.vehicle)
                {
                    var offset = centre - rider;
                    float lon = Vector2.Dot(offset, forward);
                    float lateralGap = Mathf.Abs(Vector2.Dot(offset, right)) - Extent(target, axisForward, axisRight, half, right);
                    if (lon > 0 && lateralGap < RiderRadius && gap < leadGap) { leadGap = gap; leadSpeed = Vector2.Dot(target.velocity, forward); }
                }

                // Front: the rider along the predicted path, the target along its current motion.
                float ttc = float.PositiveInfinity;
                float reach = (speed + target.velocity.magnitude) * horizon + 8;
                if (speed >= MinRiderSpeed && target.velocity.magnitude >= FrontMinTargetSpeed && (centre - rider).sqrMagnitude <= reach * reach &&
                    !OncomingInOwnLane(target, rider, forward, right, centre, axisForward, axisRight, half))
                    ttc = TimeToContact(target, centre, axisForward, axisRight, half);
                if (ttc < monitorTtc) { monitorTtc = ttc; monitorTarget = target.label; }
                if (ttc < horizon)
                {
                    target.frontClearSince = -1;
                    // Seen on two scans in a row: one noisy velocity estimate is not a threat.
                    if (++target.frontHits >= FrontConfirmScans)
                    {
                        if (!target.frontWarned) threatened.Add(target);
                        if (ttc < nearestTtc) { nearestTtc = ttc; nearest = target; }
                    }
                }
                else
                {
                    target.frontHits = 0;
                    if (ttc >= horizon + FrontRearmMargin || float.IsPositiveInfinity(ttc))
                    {
                        if (target.frontClearSince < 0) target.frontClearSince = now;
                        else if (now - target.frontClearSince >= FrontRearmHold) target.frontWarned = false;
                    }
                }

                BlindSpot(target, now, rider, forward, right, speed, centre, axisForward, axisRight, half, settings);
            }
            FrontTtc = monitorTtc;
            FrontTarget = monitorTarget;
            LeadGap = leadGap;
            LeadSpeed = leadSpeed;
            NearestVehicle = vehicleGap;
            NearestPedestrian = pedestrianGap;

            if (threatened.Count > 0 && now - lastFrontCue >= FrontCooldown && nearest != null)
            {
                // One warning covers everything already on a collision course.
                foreach (var target in threatened) target.frontWarned = true;
                nearest.frontWarned = true;
                lastFrontCue = now;
                var offset = nearest.centre - rider;
                float heading = nearest.velocity.sqrMagnitude > .01f ? Vector2.SignedAngle(nearest.velocity, forward) : 0;
                session.Haptics.Cue(RideHapticCue.FrontObstacle, FormattableString.Invariant(
                    $"ttc;target={nearest.label};kind={(nearest.vehicle ? "vehicle" : "pedestrian")};ttc_s={nearestTtc:F2};set_s={horizon:F2};centre_m={offset.magnitude:F1};gap_m={nearest.gap:F1};lon_m={Vector2.Dot(offset, forward):F1};lat_m={Vector2.Dot(offset, right):F1};rider_mps={speed:F2};target_mps={nearest.velocity.magnitude:F2};target_heading_deg={heading:F0};yaw_rate={model.yawRate:F2};path_yaw_rate={smoothYawRate:F2};path_s={pathSteps * SimStep:F2};count={threatened.Count}"));
            }
        }

        // An oncoming vehicle beside the rider's line passes in its own lane; only one already in
        // the rider's line (head-on) is a front threat. A swerve into it is caught once it is.
        static bool OncomingInOwnLane(Target target, Vector2 rider, Vector2 forward, Vector2 right,
            Vector2 centre, Vector2 axisForward, Vector2 axisRight, Vector2 half)
        {
            if (!target.vehicle) return false;
            float speed = target.velocity.magnitude;
            if (speed < FrontMinTargetSpeed || Vector2.Dot(target.velocity / speed, forward) > -OncomingCos) return false;
            float lateralGap = Mathf.Abs(Vector2.Dot(centre - rider, right)) - Extent(target, axisForward, axisRight, half, right);
            return lateralGap > OncomingCorridor;
        }

        static float Extent(Target target, Vector2 axisForward, Vector2 axisRight, Vector2 half, Vector2 direction) => target.box
            ? half.x * Mathf.Abs(Vector2.Dot(axisRight, direction)) + half.y * Mathf.Abs(Vector2.Dot(axisForward, direction))
            : target.radius;

        static float BodyGap(Target target, Vector2 point, Vector2 centre, Vector2 axisForward, Vector2 axisRight, Vector2 half)
        {
            if (!target.box) return Mathf.Max(0, (point - centre).magnitude - target.radius);
            var offset = point - centre;
            float x = Mathf.Max(0, Mathf.Abs(Vector2.Dot(offset, axisRight)) - half.x);
            float z = Mathf.Max(0, Mathf.Abs(Vector2.Dot(offset, axisForward)) - half.y);
            return Mathf.Sqrt(x * x + z * z);
        }

        // Where the rider is heading: current heading, with the smoothed turn rate fading out
        // (a quick correction on the bars is not a turn held for the whole horizon), and cut
        // where the path leaves the carriageway: the kerb comes first, nothing beyond it counts.
        void BuildPath(Vector2 rider, float yaw, float speed, float yawRate, float limit)
        {
            int count = Mathf.CeilToInt(limit / SimStep) + 1;
            if (pathPosition.Length < count) { pathPosition = new Vector2[count]; pathHeading = new Vector2[count]; }
            var road = session.roadNetwork;
            var position = rider;
            pathSteps = 0;
            for (int k = 0; k < count; k++)
            {
                float time = k * SimStep;
                if (road && k > 0 && k % PathRoadCheckSteps == 0 && !road.IsDrivable(new Vector3(position.x, 0, position.y))) break;
                var heading = new Vector2(Mathf.Sin(yaw), Mathf.Cos(yaw));
                pathPosition[k] = position;
                pathHeading[k] = heading;
                pathSteps = k + 1;
                position += heading * (speed * SimStep);
                yaw += yawRate * Mathf.Exp(-time / TurnFadeSeconds) * SimStep;
            }
        }

        // First time on the predicted path at which the rider touches the target (box or circle
        // moving at constant velocity); +∞ if none, if they already touch, if the contact is not in
        // front of the rider, or if a pedestrian would still be off the carriageway at that moment.
        float TimeToContact(Target target, Vector2 centre, Vector2 axisForward, Vector2 axisRight, Vector2 half)
        {
            const float reach = RiderRadius + Clearance;
            for (int k = 0; k < pathSteps; k++)
            {
                float time = k * SimStep;
                var position = pathPosition[k];
                var other = centre + target.velocity * time;
                if (BodyGap(target, position, other, axisForward, axisRight, half) > reach) continue;
                if (time <= 0 || Vector2.Dot(other - position, pathHeading[k]) <= 0) return float.PositiveInfinity;
                if (!target.vehicle && session.roadNetwork && !session.roadNetwork.IsDrivable(new Vector3(other.x, 0, other.y)))
                    return float.PositiveInfinity;
                return time;
            }
            return float.PositiveInfinity;
        }

        void BlindSpot(Target target, float now, Vector2 rider, Vector2 forward, Vector2 right, float speed,
            Vector2 centre, Vector2 axisForward, Vector2 axisRight, Vector2 half, RideTestSettings s)
        {
            int side = 0;
            float targetSpeed = target.velocity.magnitude;
            float lon = 0, lat = 0;
            if (target.vehicle && speed >= BlindMinRiderSpeed && targetSpeed >= BlindMinVehicleSpeed &&
                Vector2.Dot(target.velocity / targetSpeed, forward) >= BlindSameDirection &&
                Vector2.Dot(target.velocity, forward) - speed >= BlindMinClosing)
            {
                // Nearest point of the vehicle body to the rider, in the rider's frame.
                var offset = rider - centre;
                var nearest = centre + axisRight * Mathf.Clamp(Vector2.Dot(offset, axisRight), -half.x, half.x) +
                    axisForward * Mathf.Clamp(Vector2.Dot(offset, axisForward), -half.y, half.y);
                var relative = nearest - rider;
                lon = Vector2.Dot(relative, forward);
                lat = Vector2.Dot(relative, right);
                if (lon >= -s.hapticBlindSpotBehindMetres && lon <= s.hapticBlindSpotAheadMetres &&
                    Mathf.Abs(lat) >= s.hapticBlindSpotInnerMetres && Mathf.Abs(lat) <= s.hapticBlindSpotOuterMetres)
                    side = lat > 0 ? 1 : -1;
            }
            if (side != 0)
            {
                target.blindOutsideSince = -1;
                if (target.blindSide == side) return;
                target.blindSide = side; // entry; a cooldown merges vehicles arriving together
                int slot = side > 0 ? 1 : 0;
                if (now - lastBlindCue[slot] < BlindCooldown) return;
                lastBlindCue[slot] = now;
                session.Haptics.Cue(side > 0 ? RideHapticCue.BlindSpotRight : RideHapticCue.BlindSpotLeft, FormattableString.Invariant(
                    $"rear_zone;target={target.label};lon_m={lon:F1};lat_m={lat:F1};rider_mps={speed:F2};target_mps={targetSpeed:F2}"));
            }
            else if (target.blindSide != 0)
            {
                if (target.blindOutsideSince < 0) target.blindOutsideSince = now;
                else if (now - target.blindOutsideSince >= BlindRearmHold) target.blindSide = 0;
            }
        }

        static void Pose(Target target, out Vector2 centre, out Vector2 axisForward, out Vector2 axisRight, out Vector2 half)
        {
            if (target.box)
            {
                var frame = target.box.transform;
                centre = Flat(frame.TransformPoint(target.box.center));
                axisForward = Flat(frame.forward).normalized;
                axisRight = Flat(frame.right).normalized;
                var scale = frame.lossyScale;
                half = new Vector2(target.box.size.x * Mathf.Abs(scale.x), target.box.size.z * Mathf.Abs(scale.z)) * .5f;
            }
            else
            {
                centre = Flat(target.root.position);
                axisForward = Vector2.up; axisRight = Vector2.right; half = Vector2.zero;
            }
        }

        void Discover()
        {
            foreach (var vehicle in FindObjectsByType<CityTrafficVehicle>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                Add(vehicle.transform, vehicle.GetComponent<BoxCollider>(), 0, true, vehicle.name);
            foreach (var parked in FindObjectsByType<RideParkedVehicle>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                Add(parked.transform, parked.GetComponentInChildren<BoxCollider>(true), 0, true, parked.name);
            foreach (var person in FindObjectsByType<CityPedestrian>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                Add(person.transform, null, PedestrianRadius, false, person.name);
            foreach (var actor in FindObjectsByType<RideHazardActor>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                Add(actor.transform, actor.body as BoxCollider, actor.body is CapsuleCollider capsule ? capsule.radius : PedestrianRadius,
                    actor.body is BoxCollider, actor.name);
            foreach (var flow in FindObjectsByType<DistrictPedestrianFlow>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                foreach (var walker in flow.walkers)
                    if (walker.body) Add(walker.body, null, PedestrianRadius, false, walker.body.name);

            stale.Clear();
            foreach (var key in targets.Keys) if (!key) stale.Add(key);
            foreach (var key in stale) targets.Remove(key);
        }

        void Add(Transform root, BoxCollider box, float radius, bool vehicle, string label)
        {
            if (!root || targets.ContainsKey(root)) return;
            // A vehicle without a box collider is treated as a 1 m circle.
            if (!box && radius <= 0) radius = vehicle ? 1 : PedestrianRadius;
            targets.Add(root, new Target { root = root, box = box, radius = box ? 0 : radius, vehicle = vehicle, label = label });
        }

        static Vector2 Flat(Vector3 value) => new(value.x, value.z);
    }
}
