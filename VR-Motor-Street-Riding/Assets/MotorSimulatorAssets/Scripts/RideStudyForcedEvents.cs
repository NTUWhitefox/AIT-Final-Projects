using System;
using System.Collections.Generic;
using UnityEngine;

namespace AIT.Riding
{
    // Fallback for the practice ride's rear-side warning stage: a scooter that overtakes the
    // rider close on one side. It is NOT a traffic vehicle: a visual copy of one, moved by hand
    // in the rider's own frame (along the rider's recent track, then straight on past them),
    // so it never depends on lanes, junctions, spawn gaps or the rider's route. The rear-side
    // detector sees it like any vehicle (RideParkedVehicle body), so the real warning fires.
    // If the warning did not fire (rider stopped, zone settings), it quietly tries again.
    // Nothing here is used in the formal conditions.
    internal sealed class RideStudyForcedEvents
    {
        enum Phase { Idle, Waiting, Closing, Ahead, Cooldown }
        const float StartGap = 14, Lateral = 1.7f, ClosingSpeed = 4, MinPace = 5, GoneAhead = 25;
        const float StartSpeed = 2.5f, StartHold = 1, RetrySeconds = 8, AheadGiveUp = 10;
        const float TrailSpacing = .25f, TrailKeep = 60;

        struct Sample { public Vector3 position; public float yaw, distance; }

        readonly RideTestSession ride;
        readonly DistrictTrafficFlow traffic;
        readonly List<Sample> trail = new();
        GameObject holder;
        Transform ghost;
        Transform[] wheels = Array.Empty<Transform>();
        Quaternion[] wheelRest = Array.Empty<Quaternion>();
        float wheelRadius = .2f, wheelAngle;
        Phase phase = Phase.Idle;
        float timer, fastSince = -1, behind, ahead;
        Vector3 aheadOrigin, aheadDirection;
        int side = 1, cuesAtStart, attempts;

        internal string Status { get; private set; } = "";
        internal bool Presented { get; private set; }
        internal bool Active => phase != Phase.Idle;

        internal RideStudyForcedEvents(RideTestSession ride, DistrictTrafficFlow traffic)
        {
            this.ride = ride;
            this.traffic = traffic;
            EnsureGhost(); // made early so the warning sensor has registered it before it is ever shown
        }

        internal void BeginOvertake()
        {
            Cancel("restart");
            if (!EnsureGhost()) { Status = "這個場景沒有機車模型可用。"; return; }
            phase = Phase.Waiting;
            Presented = false;
            attempts = 0;
            fastSince = -1;
            side = -side; // alternate sides between runs
            Status = "";
            ride.Emit("study_forced_begin", "kind=Overtake");
        }

        internal void Cancel(string reason)
        {
            if (Active) ride.Emit("study_forced_cancel", $"phase={phase};reason={reason}");
            Hide();
            phase = Phase.Idle;
        }

        internal void Step(float dt)
        {
            var rider = ride.Model;
            Track(rider);
            if (!Active) return;
            timer += dt;
            switch (phase)
            {
                case Phase.Waiting:
                {
                    if (rider.speed < StartSpeed) { fastSince = -1; Status = "備援機車等受試者騎到 9 km/h 以上"; return; }
                    if (fastSince < 0) fastSince = Time.time;
                    if (Time.time - fastSince < StartHold) return;
                    int chosen = PickSide(rider);
                    if (chosen == 0) { Status = "備援機車等路兩側有空間"; return; }
                    side = chosen;
                    behind = StartGap;
                    cuesAtStart = BlindCues;
                    attempts++;
                    timer = 0;
                    wheelAngle = 0;
                    Show();
                    Place(rider, 0);
                    phase = Phase.Closing;
                    ride.Emit("study_forced_overtake_go", FormattableString.Invariant($"attempt={attempts};side={side};rider_mps={rider.speed:F2}"));
                    return;
                }
                case Phase.Closing:
                {
                    float pace = Pace(rider.speed);
                    behind -= (pace - Mathf.Max(0, rider.speed)) * dt;
                    if (behind <= 0)
                    {
                        aheadOrigin = rider.position;
                        aheadDirection = rider.Forward;
                        ahead = 0;
                        phase = Phase.Ahead;
                        timer = 0;
                        ride.Emit("study_forced_overtake_pass", FormattableString.Invariant($"side={side};rider_mps={rider.speed:F2}"));
                    }
                    if (!Place(rider, pace * dt)) { Retry("blocked"); return; }
                    Status = $"備援機車從{SideName}後方接近，還有 {Mathf.Max(0, behind):0} m";
                    return;
                }
                case Phase.Ahead:
                {
                    float pace = Pace(rider.speed);
                    ahead += pace * dt;
                    var point = aheadOrigin + aheadDirection * ahead + CityRoadNetwork.Right(aheadDirection) * (Lateral * side);
                    bool clear = !ride.roadNetwork || ride.roadNetwork.IsDrivable(point, .48f);
                    if (ahead >= GoneAhead || timer > AheadGiveUp || (!clear && ahead > 4))
                    {
                        Finish();
                        return;
                    }
                    if (!clear) { Retry("blocked"); return; }
                    Move(point, Quaternion.LookRotation(aheadDirection), pace * dt);
                    Status = "備援機車超車中";
                    return;
                }
                case Phase.Cooldown:
                    Status = $"剛才沒觸發側後警示，{Mathf.Max(0, RetrySeconds - timer):0} 秒後再試";
                    if (timer >= RetrySeconds) { phase = Phase.Waiting; fastSince = -1; }
                    return;
            }
        }

        // ---- Outcome ----
        void Finish()
        {
            Hide();
            Presented = BlindCues > cuesAtStart;
            ride.Emit("study_forced_overtake_done", FormattableString.Invariant($"attempt={attempts};side={side};cue={(Presented ? 1 : 0)}"));
            if (Presented) { phase = Phase.Idle; Status = "側後警示已觸發"; }
            else { phase = Phase.Cooldown; timer = 0; side = -side; }
        }

        void Retry(string reason)
        {
            Hide();
            ride.Emit("study_forced_overtake_retry", $"attempt={attempts};reason={reason}");
            phase = Phase.Cooldown;
            timer = RetrySeconds - 3; // a short pause, then again
            side = -side;
        }

        int BlindCues => ride.Haptics ? ride.Haptics.Sent(RideHapticCue.BlindSpotLeft) + ride.Haptics.Sent(RideHapticCue.BlindSpotRight) : 0;
        string SideName => side > 0 ? "右" : "左";
        static float Pace(float riderSpeed) => Mathf.Max(MinPace, riderSpeed + ClosingSpeed);

        // ---- Where the scooter goes: the rider's own track, offset to one side ----
        void Track(PlanarScooterModel rider)
        {
            if (trail.Count > 0)
            {
                var last = trail[^1];
                float step = Vector3.Distance(rider.position, last.position);
                if (step < TrailSpacing) return;
                if (step > 8) trail.Clear(); // teleport or reset
                else
                {
                    trail.Add(new Sample { position = rider.position, yaw = rider.yaw, distance = last.distance + step });
                    while (trail.Count > 2 && trail[^1].distance - trail[0].distance > TrailKeep) trail.RemoveAt(0);
                    return;
                }
            }
            trail.Add(new Sample { position = rider.position, yaw = rider.yaw, distance = 0 });
        }

        // Point `metres` back along the rider's track; straight behind when the track is too short.
        void TrailPoint(PlanarScooterModel rider, float metres, out Vector3 point, out float yaw)
        {
            if (metres <= 0 || trail.Count == 0) { point = rider.position + rider.Forward * -metres; yaw = rider.yaw; return; }
            float head = Vector3.Distance(rider.position, trail[^1].position), target = trail[^1].distance + head - metres;
            if (target >= trail[^1].distance)
            {
                // Between the newest sample and the rider.
                var end = trail[^1];
                float u = head > 0 ? Mathf.Clamp01((target - end.distance) / head) : 1;
                point = Vector3.Lerp(end.position, rider.position, u);
                yaw = Mathf.LerpAngle(end.yaw, rider.yaw, u);
                return;
            }
            if (target <= trail[0].distance)
            {
                var first = trail[0];
                point = first.position + Quaternion.Euler(0, first.yaw, 0) * Vector3.forward * (target - first.distance);
                yaw = first.yaw;
                return;
            }
            for (int i = trail.Count - 1; i > 0; i--)
            {
                var a = trail[i - 1];
                var b = trail[i];
                if (target < a.distance) continue;
                float t = b.distance > a.distance ? Mathf.InverseLerp(a.distance, b.distance, target) : 1;
                point = Vector3.Lerp(a.position, b.position, t);
                yaw = Mathf.LerpAngle(a.yaw, b.yaw, t);
                return;
            }
            point = trail[0].position;
            yaw = trail[0].yaw;
        }

        int PickSide(PlanarScooterModel rider)
        {
            var road = ride.roadNetwork;
            if (!road) return side;
            TrailPoint(rider, StartGap, out var back, out float backYaw);
            var backRight = CityRoadNetwork.Right(Quaternion.Euler(0, backYaw, 0) * Vector3.forward);
            var right = CityRoadNetwork.Right(rider.Forward);
            foreach (int candidate in new[] { side, -side })
                if (road.IsDrivable(rider.position + right * (Lateral * candidate), .48f) &&
                    road.IsDrivable(back + backRight * (Lateral * candidate), .48f))
                    return candidate;
            return 0;
        }

        bool Place(PlanarScooterModel rider, float travelled)
        {
            TrailPoint(rider, behind, out var centre, out float yaw);
            var forward = Quaternion.Euler(0, yaw, 0) * Vector3.forward;
            var right = CityRoadNetwork.Right(forward);
            var point = centre + right * (Lateral * side);
            if (ride.roadNetwork && !ride.roadNetwork.IsDrivable(point, .48f))
            {
                // Squeezed out on this side (parked car, kerb): swap sides while still well behind.
                if (behind < 3 || !ride.roadNetwork.IsDrivable(centre - right * (Lateral * side), .48f)) return false;
                side = -side;
                point = centre + right * (Lateral * side);
            }
            Move(point, Quaternion.Euler(0, yaw, 0), travelled);
            return true;
        }

        void Move(Vector3 point, Quaternion rotation, float travelled)
        {
            if (!ghost) return;
            ghost.SetPositionAndRotation(point, rotation);
            if (wheelRadius > .01f) wheelAngle = Mathf.Repeat(wheelAngle + travelled / wheelRadius * Mathf.Rad2Deg, 360);
            for (int i = 0; i < wheels.Length; i++)
                if (wheels[i]) wheels[i].localRotation = wheelRest[i] * Quaternion.Euler(wheelAngle, 0, 0);
        }

        // ---- The visual: a copy of a pool scooter with its traffic brain removed ----
        bool EnsureGhost()
        {
            if (ghost) return true;
            if (!traffic || traffic.vehicles == null) return false;
            CityTrafficVehicle source = null;
            foreach (var bike in traffic.vehicles)
                if (bike && bike.wheelbase < 1.9f && bike.GetComponent<BoxCollider>()) { source = bike; break; }
            if (!source) return false;
            holder = new GameObject("Study pass-by scooter");
            holder.transform.SetParent(traffic.transform, false);
            holder.SetActive(false); // the copy never wakes up as a traffic vehicle
            var copy = UnityEngine.Object.Instantiate(source.gameObject, holder.transform);
            copy.name = source.name + " (study pass-by)";
            copy.transform.SetLocalPositionAndRotation(Vector3.zero, Quaternion.identity);
            var brain = copy.GetComponent<CityTrafficVehicle>();
            wheels = brain.wheels ?? Array.Empty<Transform>();
            wheelRadius = brain.wheelRadius;
            wheelRest = new Quaternion[wheels.Length];
            for (int i = 0; i < wheels.Length; i++) wheelRest[i] = wheels[i] ? wheels[i].localRotation : Quaternion.identity;
            foreach (var script in copy.GetComponentsInChildren<MonoBehaviour>(true)) UnityEngine.Object.Destroy(script);
            foreach (var rigid in copy.GetComponentsInChildren<Rigidbody>(true)) UnityEngine.Object.Destroy(rigid);
            copy.AddComponent<RideParkedVehicle>(); // counted and sensed like any other vehicle
            copy.SetActive(true);
            ghost = copy.transform;
            return true;
        }

        void Show() { if (holder) holder.SetActive(true); }
        void Hide() { if (holder) holder.SetActive(false); }
    }
}
