using System;
using UnityEngine;

namespace AIT.Riding
{
    // Fallback encounter for the practice ride: a scooter that overtakes close on one side,
    // used only when ordinary traffic has not passed the rider for a while during the rear-side
    // warning stage (front warnings come from traffic by themselves). Unlike the study modules
    // it neither waits for a suitable road nor hides its entry, and it retries silently until
    // the pass has happened. Nothing here is used in the formal conditions.
    internal sealed class RideStudyForcedEvents
    {
        enum Kind { None, Overtake }
        enum Phase { Placing, Approach, Passing, Done }
        const float GiveUpSeconds = 45;
        static readonly float[] RearGaps = { 10, 13, 8 };
        static readonly float[] PassHolds = { 70, 55, 45 };

        readonly RideTestSession ride;
        readonly DistrictTrafficFlow traffic;
        Kind kind;
        Phase phase = Phase.Done;
        CityTrafficVehicle actor;
        float timer, nextTry, fastSince = -1;
        int side;

        internal string Status { get; private set; } = "";
        internal bool Presented { get; private set; }
        internal bool Active => kind != Kind.None && phase != Phase.Done;

        internal RideStudyForcedEvents(RideTestSession ride, DistrictTrafficFlow traffic)
        {
            this.ride = ride;
            this.traffic = traffic;
        }

        internal void BeginOvertake() => Begin(Kind.Overtake);

        void Begin(Kind value)
        {
            Cancel("restart");
            kind = value;
            phase = Phase.Placing;
            Presented = false;
            timer = 0;
            nextTry = 0;
            Status = traffic ? "" : "這個場景沒有車流，無法安排。";
            ride.Emit("study_forced_begin", $"kind={kind}");
        }

        internal void Cancel(string reason)
        {
            if (actor) ride.Emit("study_forced_cancel", $"kind={kind};phase={phase};reason={reason}");
            ReleaseActor();
            kind = Kind.None;
            phase = Phase.Done;
        }

        void ReleaseActor()
        {
            if (actor)
            {
                actor.EndStudyOvertake();
            }
            actor = null;
        }

        internal void Step(float dt)
        {
            if (!Active || !traffic) return;
            StepOvertake(dt);
        }

        // ---- Scooter that overtakes close on one side ----
        void StepOvertake(float dt)
        {
            var rider = ride.Model;
            switch (phase)
            {
                case Phase.Placing:
                    if (Time.time < nextTry) return;
                    nextTry = Time.time + .7f;
                    if (TryPlaceOvertaker()) { phase = Phase.Approach; timer = 0; fastSince = -1; }
                    else Status = "等待可放後方機車的路段（受試者照常騎即可）";
                    return;
                case Phase.Approach:
                case Phase.Passing:
                {
                    if (!actor || !actor.isActiveAndEnabled) { actor = null; phase = Phase.Placing; return; }
                    var offset = actor.transform.position - rider.position;
                    float ahead = Vector3.Dot(offset, rider.Forward);
                    float lateral = Vector3.Dot(offset, CityRoadNetwork.Right(rider.Forward));
                    timer += dt;
                    if (phase == Phase.Approach)
                    {
                        if (timer > GiveUpSeconds || ahead > 2) { ReleaseActor(); phase = Phase.Placing; nextTry = Time.time + 1; return; }
                        if (rider.speed < 2.5f)
                        {
                            actor.SetStudyCruise(Mathf.Max(0, rider.speed - .5f));
                            fastSince = -1;
                            Status = $"後方機車在 {Mathf.Max(0, -ahead):0} m，受試者超過 9 km/h 它就超車";
                            return;
                        }
                        if (fastSince < 0) fastSince = Time.time;
                        actor.SetStudyCruise(rider.speed);
                        Status = $"後方機車在 {Mathf.Max(0, -ahead):0} m，看{(side > 0 ? "右" : "左")}後照鏡";
                        if (Time.time - fastSince < 1f) return;
                        actor.PaceStudyOvertake(Pace(rider.speed));
                        phase = Phase.Passing;
                        timer = 0;
                        ride.Emit("study_forced_overtake_go", FormattableString.Invariant($"gap_m={-ahead:F1};rider_mps={rider.speed:F2};side={side}"));
                        return;
                    }
                    actor.SetStudyCruise(Pace(rider.speed));
                    if (Mathf.Abs(ahead) < 2.5f && Mathf.Abs(lateral) < 3.5f && !Presented)
                    {
                        Presented = true;
                        ride.Emit("study_forced_overtake_pass", FormattableString.Invariant($"lateral_m={lateral:F1};rider_mps={rider.speed:F2}"));
                    }
                    Status = Presented ? "機車正在超車" : $"機車從{(side > 0 ? "右" : "左")}後方追上來";
                    if (Presented && ahead > 8)
                    {
                        ReleaseActor();
                        phase = Phase.Done;
                        Status = "超車已出現";
                    }
                    else if (timer > 40 || (!Presented && ahead > 4))
                    {
                        // Blocked or lost its line: quietly set up again behind the rider.
                        ReleaseActor();
                        phase = Phase.Placing;
                        nextTry = Time.time + 1;
                    }
                    return;
                }
            }

            static float Pace(float riderSpeed) => Mathf.Max(5, riderSpeed + 4);
        }

        bool TryPlaceOvertaker()
        {
            var rider = ride.Model;
            var right = CityRoadNetwork.Right(rider.Forward);
            foreach (int trySide in new[] { 1, -1 })
            foreach (float gap in RearGaps)
            {
                var spot = rider.position - rider.Forward * gap + right * (1.7f * trySide);
                if (!ride.roadNetwork.IsDrivable(spot, .48f)) continue;
                foreach (var bike in traffic.vehicles)
                {
                    if (!bike || bike.wheelbase >= 1.9f || !bike.CanStage || bike.HasStudyCruise ||
                        (bike.transform.position - rider.position).sqrMagnitude < 25 * 25 ||
                        !bike.FindOvertakingProgress(spot, rider.Forward, out float progress)) continue;
                    bike.Sample(progress, out var axle, out float yaw, out _);
                    var forward = Quaternion.Euler(0, yaw, 0) * Vector3.forward;
                    var origin = axle - forward * bike.rearAxleZ;
                    float shift = Vector3.Dot(spot - origin, CityRoadNetwork.Right(forward));
                    if (Mathf.Abs(shift) > 1.9f) continue;
                    bool placed = false;
                    foreach (float hold in PassHolds)
                    {
                        bike.SetStudyPass(progress, shift, hold);
                        if (!bike.StudyPassFitsRoad(ride.roadNetwork) || !traffic.StudyOvertakeClear(bike, progress, Mathf.Min(hold, 30)))
                        {
                            bike.CancelUnstartedStudyPass();
                            continue;
                        }
                        placed = true;
                        break;
                    }
                    if (!placed) continue;
                    bike.StageForStudy(progress, Mathf.Max(0, rider.speed));
                    Physics.SyncTransforms();
                    actor = bike;
                    side = trySide;
                    ride.Emit("study_forced_overtaker_placed", FormattableString.Invariant($"vehicle={bike.name};gap_m={gap:F1};side={trySide};shift_m={shift:F2}"));
                    return true;
                }
            }
            return false;
        }
    }
}
