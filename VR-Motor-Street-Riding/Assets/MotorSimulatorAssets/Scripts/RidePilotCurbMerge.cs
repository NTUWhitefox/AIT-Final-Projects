using System;
using System.Collections.Generic;
using UnityEngine;

namespace AIT.Riding
{
    internal sealed class RidePilotCurbMerge
    {
        enum Departure { Parked, Normal, Abrupt }
        const float ForecastTime = 4.6f;
        const float VisibleShift = .25f;
        const float MinContactTime = 1.2f;
        const float MaxContactTime = 3.15f;
        const float MaxVisibleContactTime = 3.45f;
        static readonly (float acceleration, float cap)[] MixedDepartureProfiles =
            { (2.85f, 5.1f), (3.6f, 4.2f), (2.15f, 3.65f) };

        sealed class Candidate
        {
            internal CityTrafficVehicle Vehicle;
            internal RideCurbMergeSite Site => Vehicle.curbMerge;
            internal Departure Mode;
            internal float RouteMetres;
            internal bool Approached;
            internal string ClosedBy;
            internal bool Indicates, Used, Started, Scored, LaneEntered, BrakeSeen, SteerSeen, Alerted, Returning;
            internal double SignalAt = -1, Onset = -1, BlockedAt = -1;
            internal double RetryAt;
            internal string WaitingFor;
            internal double CheckWalkersAt;
            internal float BrakeAtOnset, SteeringAtOnset;
            internal float AbruptAcceleration = 2.85f, AbruptCap = 5.1f;
        }

        readonly RideTestSession ride;
        readonly DistrictTrafficFlow traffic;
        readonly List<Candidate> candidates = new();
        readonly Dictionary<string, int> missed = new();
        RideNavigationPlan scheduledPlan;
        int abruptLimit = int.MaxValue;
        bool mixedTrial, rollingTrial;
        Candidate active;
        int run, seed, normal, cancelled;
        double nextDeparture;
        string status = "等待候選車位";

        internal RidePilotCurbMerge(RideTestSession ride, DistrictTrafficFlow traffic)
            => (this.ride, this.traffic) = (ride, traffic);

        internal int Presented { get; private set; }
        internal int Calibrated { get; private set; }
        internal int NormalDepartures => normal;
        internal bool Busy => active != null;
        internal bool HasTarget => active != null && active.Onset >= 0 && !active.Scored;
        internal Vector3 TargetPosition => active.Vehicle.transform.position + Vector3.up * 1.95f;
        internal string DebugStatus => $"臨停駛出 · 突發 {Presented} · 正常 {normal} · 取消 {cancelled}\n{status}";

        internal static int SiteCount(DistrictTrafficFlow traffic, RideNavigationPlan plan, bool rolling = false)
        {
            int count = 0;
            foreach (var vehicle in traffic.curbVehicles)
                if (RouteStation(plan, vehicle.curbMerge, rolling) >= 0) count++;
            return count;
        }

        static float RouteStation(RideNavigationPlan plan, RideCurbMergeSite site, bool rolling)
        {
            if (plan == null) return 0;
            float station = plan.FindDirectedStation(site.conflict, site.approach, 2.1f);
            if (station < 12 || station >= plan.Length - 10) return -1;
            // A rolling route turns every 50-60 m: keeping 25 m clear of every turn leaves it
            // without a single site. The departure itself needs the rider aligned on the approach
            // within about 44 m, so only the turn region itself is excluded there.
            float before = rolling ? 12 : 25, after = rolling ? 9 : 25;
            foreach (var decision in plan.Decisions)
                if (decision.turn != 0 && station >= decision.distance - before && station <= decision.outgoingStart + after)
                    return -1;
            return station;
        }

        internal void Start(int runId, RideNavigationPlan plan, bool mixed = false, bool rolling = false)
        {
            run = runId;
            scheduledPlan = plan;
            mixedTrial = mixed;
            rollingTrial = rolling;
            if (mixed) abruptLimit = Mathf.Clamp(Mathf.RoundToInt(ride.Pilot.LimitSeconds / 60f), 1, 2);
            seed = Guid.NewGuid().GetHashCode();
            var random = new System.Random(seed);
            var onRoute = new List<(float station, CityTrafficVehicle vehicle)>();
            foreach (var vehicle in traffic.curbVehicles)
            {
                float station = RouteStation(plan, vehicle.curbMerge, rolling);
                if (station >= 0 || rolling) onRoute.Add((station, vehicle));
            }
            if (plan != null) onRoute.Sort((a, b) => a.station.CompareTo(b.station));
            else
                for (int i = onRoute.Count - 1; i > 0; i--)
                {
                    int j = random.Next(i + 1);
                    (onRoute[i], onRoute[j]) = (onRoute[j], onRoute[i]);
                }
            int normalIndex = rolling ? (onRoute.Count >= 4 ? random.Next(onRoute.Count) : -1) :
                onRoute.Count >= 5 ? random.Next(2) : onRoute.Count >= 3 ? 0 : -1;
            int parkedIndex = rolling ? -1 : onRoute.Count >= 4 ? random.Next(normalIndex + 1, onRoute.Count - 1) :
                onRoute.Count == 3 ? 1 : -1;
            var leadConflicts = new HashSet<int>();
            if (mixed && !rolling && plan != null && onRoute.Count >= 3)
            {
                int fewest = onRoute.Count - 1;
                string leadJunction = null;
                foreach (var turn in plan.Decisions)
                {
                    if (turn.turn == 0) continue;
                    var overlapping = new List<int>();
                    for (int i = 0; i < onRoute.Count; i++)
                        if (onRoute[i].station >= turn.distance - 18 && onRoute[i].station <= turn.outgoingStart + 76)
                            overlapping.Add(i);
                    if (overlapping.Count >= fewest || !RideTurnLeadSpawner.HasStudySite(plan, turn, traffic.vehicles, 28)) continue;
                    fewest = overlapping.Count;
                    leadConflicts.Clear();
                    leadConflicts.UnionWith(overlapping);
                    leadJunction = turn.junction;
                    if (fewest == 0) break;
                }
                if (leadJunction != null)
                    ride.Emit("lead_opportunity_reserved", $"run={run};junction={leadJunction};shared_curb_sites={fewest}");

                // Keep the approaches with more room between turns available for measured departures.
                // Shorter straights can still supply routine parking and visible normal departures.
                var routine = new List<(int index, float room)>();
                for (int i = 0; i < onRoute.Count; i++)
                {
                    float at = onRoute[i].station;
                    float before = 0, after = plan.Length;
                    foreach (var turn in plan.Decisions)
                    {
                        if (turn.turn == 0) continue;
                        if (turn.distance < at) before = turn.distance;
                        else { after = turn.distance; break; }
                    }
                    routine.Add((i, leadConflicts.Contains(i) ? -1 : Mathf.Min(at - before, after - at)));
                }
                routine.Sort((a, b) => a.room.CompareTo(b.room));
                int routineSlots = Math.Max(Math.Max(1, onRoute.Count - 3), leadConflicts.Count);
                int normalSlot = leadConflicts.Count > 0 ? 0 : random.Next(routineSlots);
                normalIndex = routine[normalSlot].index;
                parkedIndex = -1;
                if (routineSlots >= 2)
                {
                    int parkedSlot = random.Next(routineSlots - 1);
                    if (parkedSlot >= normalSlot) parkedSlot++;
                    parkedIndex = routine[parkedSlot].index;
                }
            }
            for (int i = 0; i < onRoute.Count; i++)
            {
                var candidate = new Candidate
                {
                    Vehicle = onRoute[i].vehicle,
                    RouteMetres = onRoute[i].station,
                    Mode = i == normalIndex ? Departure.Normal : i == parkedIndex || leadConflicts.Contains(i)
                        ? Departure.Parked : Departure.Abrupt,
                    Indicates = random.NextDouble() < .7
                };
                candidates.Add(candidate);
                ride.Emit("curb_candidate", Fields(candidate, $"seed={seed};mode={candidate.Mode};indicator={candidate.Indicates}"));
            }
            ride.Emit("hazard_schedule", $"run={run};kind=CurbMerge;seed={seed};sites={candidates.Count}");
        }

        internal bool Reserves(RideNavigationPlan plan, float from, float to)
        {
            if (plan == null || Presented >= abruptLimit) return false;
            FollowPlan(plan);
            foreach (var candidate in candidates)
                if (!candidate.Used && candidate.Mode == Departure.Abrupt && candidate.RouteMetres >= 0 &&
                    candidate.RouteMetres >= from && candidate.RouteMetres <= to) return true;
            return false;
        }

        internal int UnusedSitesOn(RideNavigationPlan plan)
        {
            int count = 0;
            foreach (var candidate in candidates)
                if (!candidate.Started && candidate.Mode == Departure.Abrupt && RouteStation(plan, candidate.Site, rollingTrial) >= 0) count++;
            return count;
        }

        internal void FollowPlan(RideNavigationPlan plan)
        {
            if (scheduledPlan == plan) return;
            scheduledPlan = plan;
            foreach (var candidate in candidates)
            {
                candidate.RouteMetres = rollingTrial && plan == null ? -1 : RouteStation(plan, candidate.Site, rollingTrial);
                if (!rollingTrial || candidate.Started) continue;
                EndSignal(candidate);
                candidate.Approached = candidate.Used = false;
                candidate.ClosedBy = candidate.WaitingFor = null;
                candidate.RetryAt = 0;
            }
        }

        internal void Step(double elapsed, bool allowStart = true, bool allowNormalStart = true, string closed = null)
        {
            var rider = ride.Model;
            var heading = rider.Forward;
            foreach (var candidate in candidates)
            {
                if (candidate.Used || candidate.Mode == Departure.Parked || rollingTrial && candidate.RouteMetres < 0) continue;
                var site = candidate.Site;
                var delta = site.conflict - rider.position;
                float gap = Vector3.Dot(delta, site.approach);
                float farSide = candidate.Mode == Departure.Abrupt ? -2 : -23;
                bool aligned = Mathf.Abs(Vector3.Dot(delta, CityRoadNetwork.Right(site.approach))) <= 3.1f &&
                    Vector3.Dot(heading, site.approach) >= .84f;
                if (candidate.Approached && gap < farSide && (aligned || gap > farSide - 6))
                {
                    Cancel(candidate, Missed(candidate), elapsed);
                    continue;
                }
                if (gap > 44 || gap < farSide || !aligned)
                {
                    EndSignal(candidate);
                    continue;
                }
                candidate.Approached = true;
                string blocked = active != null ? "curb_busy" :
                    candidate.Mode == Departure.Abrupt ? (allowStart ? null : closed ?? "budget") :
                    !allowNormalStart ? "reserved" : elapsed < nextDeparture ? "cooldown" : null;
                if (blocked != null)
                {
                    candidate.ClosedBy = blocked;
                    EndSignal(candidate);
                    continue;
                }
                candidate.ClosedBy = null;
                if (rider.speed < 2) { candidate.WaitingFor = "rider_slow"; continue; }
                status = $"{site.id} · {site.road} · 等待可駛出時機";
                if (candidate.Indicates && candidate.SignalAt < 0 && gap > 1 &&
                    gap / rider.speed <= (candidate.Mode == Departure.Abrupt ? 3.6f : 6f))
                {
                    candidate.SignalAt = elapsed;
                    ride.Emit("curb_indicator", Fields(candidate, FormattableString.Invariant($"active_s={elapsed:F3}")));
                }
                if (candidate.SignalAt >= 0) candidate.Vehicle.ParkingIndicator(true);
                if (elapsed < candidate.RetryAt) continue;

                if (candidate.Mode == Departure.Normal)
                {
                    if (gap is >= -5 and <= 7 || gap > 7 && (gap > 37 || Forecast(candidate, false) >= 0)) continue;
                }
                else
                {
                    if (ride.CurrentInput.brake > .45f) { candidate.WaitingFor = "rider_already_braking"; continue; }
                    if (!SelectDeparture(candidate)) continue;
                }
                if (!traffic.HazardPedestriansClear(site.path, Vector3.zero, 1.12f, ForecastTime))
                {
                    if (candidate.WaitingFor != "pedestrian")
                        ride.Emit("curb_pedestrian_wait", Fields(candidate, FormattableString.Invariant($"active_s={elapsed:F3};gap_m={gap:F2}")));
                    candidate.WaitingFor = "pedestrian";
                    candidate.RetryAt = elapsed + .20;
                    status = $"{site.id} · 讓行人先通過";
                    continue;
                }
                if (!traffic.CurbMergeTrafficClear(candidate.Vehicle, Acceleration(candidate), SpeedCap(candidate)))
                {
                    status = $"{site.id} · 等候車流空檔";
                    candidate.WaitingFor = "background_traffic";
                    candidate.RetryAt = elapsed + .18;
                    continue;
                }

                active = candidate;
                candidate.Started = candidate.Used = true;
                candidate.CheckWalkersAt = elapsed + .18;
                ride.Emit("curb_departure_start", Fields(candidate,
                    FormattableString.Invariant($"mode={candidate.Mode};active_s={elapsed:F3};gap_m={gap:F2};indicator={candidate.Indicates};acceleration_mps2={Acceleration(candidate):F2};speed_cap_mps={SpeedCap(candidate):F2}")));
            }
            if (active != null) Advance(elapsed);
        }

        bool SelectDeparture(Candidate candidate)
        {
            candidate.WaitingFor = "no_conflict_window";
            int count = mixedTrial ? MixedDepartureProfiles.Length : 1;
            for (int i = 0; i < count; i++)
            {
                (candidate.AbruptAcceleration, candidate.AbruptCap) = MixedDepartureProfiles[i];
                float contact = Forecast(candidate, false);
                if (contact < MinContactTime || contact > MaxContactTime) continue;
                if (Forecast(candidate, true) < 0) return true;
                candidate.WaitingFor = "no_braking_room";
            }
            return false;
        }

        float Forecast(Candidate candidate, bool heavy)
        {
            var site = candidate.Site;
            var vehicle = candidate.Vehicle;
            var rider = ride.Model;
            float station = site.Station, speed = vehicle.Speed;
            float riderSpeed = rider.speed, riderTravel = 0;
            float acceleration = Acceleration(candidate), cap = SpeedCap(candidate);
            site.Pose(station, out var initial, out var initialHeading);
            bool alreadyVisible = IsVisibleMotion(candidate, initial, initialHeading);
            float visibleAt = alreadyVisible ? 0 : float.PositiveInfinity;
            // The rider first has a cue when the car starts moving across the road.
            float reaction = PlanarScooterModel.StudyReactionSeconds + (alreadyVisible ? 0 : .12f);
            const float dt = .05f;
            for (float seconds = dt; seconds <= ForecastTime; seconds += dt)
            {
                speed = Mathf.MoveTowards(speed, cap, acceleration * dt);
                station += speed * dt;
                site.Pose(station, out var point, out var heading);
                if (station > site.Length) point += heading * Vector3.forward * (station - site.Length);
                if (float.IsPositiveInfinity(visibleAt) && IsVisibleMotion(candidate, point, heading)) visibleAt = seconds;
                if (heavy && seconds > visibleAt + reaction)
                    riderSpeed = PlanarScooterModel.BrakeSpeed(riderSpeed, 1, ride.Settings, dt);
                else if (seconds <= 1.1f)
                {
                    if (ride.CurrentInput.brake > .02f)
                        riderSpeed = PlanarScooterModel.BrakeSpeed(riderSpeed, ride.CurrentInput.brake, ride.Settings, dt);
                    else if (ride.CurrentInput.throttle > .02f)
                        riderSpeed = PlanarScooterModel.ForwardSpeed(riderSpeed, ride.CurrentInput.throttle, ride.Settings,
                            ride.StageSpeedCapKph, dt);
                }
                riderTravel += riderSpeed * dt;
                if (traffic.CurbMergeConflict(vehicle, point, heading, rider.ProjectHazardTravel(riderTravel, site.approach),
                    site.approach, heavy)) return Mathf.Max(0, seconds - visibleAt);
            }
            return -1;
        }

        void Advance(double elapsed)
        {
            var candidate = active;
            var vehicle = candidate.Vehicle;
            var site = candidate.Site;
            float dt = Time.fixedDeltaTime;
            if (candidate.Returning)
            {
                float reverse = Mathf.MoveTowards(vehicle.Speed, .8f, 1.5f * dt);
                float previous = Mathf.Max(0, site.Station - reverse * dt);
                site.Pose(previous, out var returnPoint, out var returnRotation);
                if (!traffic.CurbMergeClear(vehicle, returnPoint, returnRotation, allowRider: false))
                {
                    vehicle.MoveFromParking(vehicle.transform.position, vehicle.transform.rotation, 0, 0);
                    return;
                }
                site.Station = previous;
                vehicle.MoveFromParking(returnPoint, returnRotation, previous > 0 ? reverse : 0, 0);
                if (previous > 0) return;
                ride.Emit("curb_returned_to_parking", Fields(candidate, FormattableString.Invariant($"active_s={elapsed:F3}")));
                active = null;
                nextDeparture = elapsed + .8;
                return;
            }
            float speed = Mathf.MoveTowards(vehicle.Speed, SpeedCap(candidate), Acceleration(candidate) * dt);
            float station = Mathf.Min(site.Length, site.Station + speed * dt);
            site.Pose(station, out var point, out var rotation);
            bool abrupt = candidate.Mode == Departure.Abrupt;
            if (!candidate.LaneEntered && elapsed >= candidate.CheckWalkersAt)
            {
                candidate.CheckWalkersAt = elapsed + .20;
                site.Pose(Mathf.Min(site.Length, site.Station + 2.5f), out var ahead, out _);
                if (!traffic.HazardPedestriansClear(new[] { vehicle.transform.position, ahead }, Vector3.zero, .92f, 1.15f))
                {
                    ReturnToCurb(candidate, "pedestrian", elapsed);
                    return;
                }
            }
            if (!traffic.CurbMergeClear(vehicle, point, rotation, allowRider: abrupt))
            {
                vehicle.MoveFromParking(vehicle.transform.position, vehicle.transform.rotation, 0, candidate.Indicates ? -1 : 0);
                if (candidate.BlockedAt < 0) candidate.BlockedAt = elapsed;
                if (!candidate.Alerted && elapsed - candidate.BlockedAt >= .25)
                {
                    candidate.Alerted = true;
                    if (!candidate.LaneEntered)
                    {
                        ReturnToCurb(candidate, "background_interrupted", elapsed);
                        return;
                    }
                    if (abrupt) Interrupt(candidate, "background_interrupted", elapsed);
                    ride.Emit("curb_merge_wait", Fields(candidate, FormattableString.Invariant($"active_s={elapsed:F3};station_m={site.Station:F2}")));
                }
                return;
            }
            candidate.BlockedAt = -1;
            site.Station = station;
            vehicle.MoveFromParking(point, rotation, speed, candidate.Indicates ? -1 : 0);
            if (abrupt && candidate.Onset < 0 && IsVisibleMotion(candidate, point, rotation))
            {
                float contact = Forecast(candidate, false);
                if (contact < MinContactTime || contact > MaxVisibleContactTime || Forecast(candidate, true) >= 0 || ride.CurrentInput.brake > .45f)
                {
                    ReturnToCurb(candidate, FormattableString.Invariant(
                        $"braking_window_changed;predicted_contact_s={contact:F2};rider_mps={ride.Model.speed:F2};brake={ride.CurrentInput.brake:F2}"), elapsed);
                    return;
                }
                else
                {
                    candidate.Onset = elapsed;
                    candidate.BrakeAtOnset = ride.CurrentInput.brake;
                    candidate.SteeringAtOnset = ride.CurrentInput.steering;
                    Presented++;
                    Calibrated++;
                    status = $"{site.id} · 突發駛出 · 預計衝突 {contact:F1} 秒";
                    ride.Emit("hazard_onset", Fields(candidate, FormattableString.Invariant(
                        $"event={Presented};active_s={elapsed:F3};calibrated=True;predicted_contact_s={contact:F2};rider_mps={ride.Model.speed:F2};brake_at_onset={candidate.BrakeAtOnset:F2};{PlanarScooterModel.StudyBrakeParameters(ride.Settings)}")));
                }
            }
            if (!candidate.LaneEntered && station >= site.laneEntry)
            {
                candidate.LaneEntered = true;
                ride.Emit("hazard_lane_entry", Fields(candidate, FormattableString.Invariant($"active_s={elapsed:F3};mode={candidate.Mode}")));
            }
            if (candidate.Onset >= 0 && !candidate.Scored)
            {
                if (!candidate.BrakeSeen && ride.CurrentInput.brake > Mathf.Max(.15f, candidate.BrakeAtOnset + .05f))
                {
                    candidate.BrakeSeen = true;
                    ride.Emit("hazard_brake", Fields(candidate, FormattableString.Invariant($"response_s={elapsed - candidate.Onset:F3};input={ride.CurrentInput.brake:F2}")));
                }
                if (!candidate.SteerSeen && Mathf.Abs(ride.CurrentInput.steering - candidate.SteeringAtOnset) > .2f)
                {
                    candidate.SteerSeen = true;
                    ride.Emit("hazard_steer", Fields(candidate, FormattableString.Invariant($"response_s={elapsed - candidate.Onset:F3}")));
                }
            }
            if (abrupt && traffic.CurbMergeRiderOverlap(vehicle, point, rotation, ride.Model.position))
            {
                ride.RegisterContact(vehicle.GetComponent<BoxCollider>());
                return;
            }
            if (station < site.Length) return;
            site.Joined = true;
            vehicle.JoinFromParking(speed);
            if (candidate.Onset < 0 && candidate.Mode == Departure.Normal) normal++;
            FinishMeasurement(candidate, "merged", elapsed);
            ride.Emit("curb_merge_joined", Fields(candidate, FormattableString.Invariant($"active_s={elapsed:F3};mps={speed:F2};station_m={vehicle.Progress:F2}")));
            status = $"{site.id} · 已匯入車流";
            active = null;
            nextDeparture = elapsed + 5;
        }

        internal bool Owns(Component actor) => active != null && active.Vehicle && actor == active.Vehicle;

        internal void Contact(CityTrafficVehicle vehicle, double elapsed)
        {
            if (active != null && vehicle && active.Vehicle == vehicle) Interrupt(active, "contact", elapsed);
        }

        internal void Interrupted(double elapsed)
        {
            if (active != null && active.Mode == Departure.Abrupt) Interrupt(active, "paused", elapsed);
        }

        internal void Finish(double elapsed)
        {
            if (active != null) FinishMeasurement(active, "trial_ended", elapsed);
            foreach (var candidate in candidates)
            {
                if (!candidate.Used && candidate.Mode != Departure.Parked)
                    Cancel(candidate, candidate.Approached ? Missed(candidate) : "not_reached", elapsed);
                else EndSignal(candidate);
            }
            ride.Emit("curb_summary", $"run={run};normal={normal};cancelled={cancelled};presented={Presented};calibrated={Calibrated}");
            ride.Emit("curb_search_summary", $"run={run};{string.Join(";", missed)}");
        }

        static string Missed(Candidate candidate) => candidate.ClosedBy == null
            ? candidate.WaitingFor ?? "rider_passed" : $"scheduler_closed;closed_by={candidate.ClosedBy}";

        void Cancel(Candidate candidate, string reason, double elapsed)
        {
            cancelled++;
            string category = reason.Split(';')[0];
            missed[category] = missed.GetValueOrDefault(category) + 1;
            candidate.Used = true;
            EndSignal(candidate);
            string label = reason switch
            {
                "pedestrian" => "有行人",
                "background_traffic" => "匯入空間被占用",
                "background_interrupted" => "駛出路徑被占用",
                "braking_window_changed" => "反應空間改變，讓騎士先過",
                "rider_already_braking" => "騎士已減速",
                "rider_passed" => "騎士已通過",
                _ => "未遇到"
            };
            status = $"{candidate.Site.id} · 本次取消 · {label}";
            ride.Emit("curb_candidate_cancelled", Fields(candidate,
                FormattableString.Invariant($"mode={candidate.Mode};reason={reason};active_s={elapsed:F3}")));
        }

        static void EndSignal(Candidate candidate)
        {
            if (candidate.SignalAt < 0) return;
            if (!candidate.Site.Joined) candidate.Vehicle.ParkingIndicator(false);
            candidate.SignalAt = -1;
        }

        void Interrupt(Candidate candidate, string outcome, double elapsed)
        {
            FinishMeasurement(candidate, outcome, elapsed);
            if (candidate.Onset < 0) ride.Emit("curb_departure_interrupted", Fields(candidate, $"reason={outcome}"));
            candidate.Mode = Departure.Normal;
        }

        void ReturnToCurb(Candidate candidate, string reason, double elapsed)
        {
            FinishMeasurement(candidate, "yielded_for_clearance", elapsed);
            Cancel(candidate, reason, elapsed);
            candidate.Returning = true;
            var car = candidate.Vehicle;
            car.MoveFromParking(car.transform.position, car.transform.rotation, 0, 0);
        }

        void FinishMeasurement(Candidate candidate, string outcome, double elapsed)
        {
            if (candidate.Onset < 0 || candidate.Scored) return;
            candidate.Scored = true;
            ride.Emit("hazard_end", Fields(candidate, FormattableString.Invariant(
                $"event={Presented};active_s={elapsed:F3};outcome={outcome};brake={candidate.BrakeSeen};steer={candidate.SteerSeen};entered_lane={candidate.LaneEntered}")));
        }

        static float Acceleration(Candidate item) => item.Mode == Departure.Abrupt ? item.AbruptAcceleration : 1.65f;
        static float SpeedCap(Candidate item) => item.Mode == Departure.Abrupt ? item.AbruptCap : 4.1f;
        static bool IsVisibleMotion(Candidate candidate, Vector3 point, Quaternion rotation)
        {
            var site = candidate.Site;
            var side = CityRoadNetwork.Right(site.approach);
            float translation = Vector3.Dot(point - site.path[0], side);
            var parkedForward = Quaternion.Euler(0, site.parkedYaw, 0) * Vector3.forward;
            float swing = Vector3.Dot(rotation * Vector3.forward - parkedForward, side) * candidate.Vehicle.wheelbase * .65f;
            return Mathf.Abs(translation) + Mathf.Abs(swing) >= VisibleShift;
        }
        string Fields(Candidate candidate, string detail)
            => $"run={run};kind=CurbMerge;site={candidate.Site.id};road={candidate.Site.road};actor={candidate.Vehicle.name};{detail}";
    }
}
