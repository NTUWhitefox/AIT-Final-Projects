using System;
using System.Collections.Generic;
using System.Linq;
using AIT.Riding.Authoring;
using UnityEngine;

namespace AIT.Riding
{
    internal sealed class RidePilotLeadBrake
    {
        enum SearchResult { RiderSlow, RiderBraking, NoAlignedLead, Gap, LeadSpeed, Junction, TrafficAhead, Occluded, Triggered }
        static readonly SearchResult[] SearchResults = (SearchResult[])Enum.GetValues(typeof(SearchResult));
        const float MaximumLeadBrakeTime = 1.12f;
        const float MinimumLeadRollingSpeed = 2.2f;
        internal const float ObservationTime = 4.5f;
        const float LightContactHorizon = 3.1f;
        const float RehearsalAfterSeconds = 75;
        const float RiderNose = RideTestSession.VehicleCollisionRadius + RideTestSession.ContactLookAhead;

        readonly RideTestSession ride;
        readonly DistrictTrafficFlow traffic;
        readonly HashSet<CityTrafficVehicle> usedVehicles = new();
        readonly int[] searches = new int[SearchResults.Length];
        readonly (Vector2 a, Vector2 b)[] stopLines;
        SearchResult lastSearch = SearchResult.NoAlignedLead;
        CityTrafficVehicle lead;
        BoxCollider body;
        bool active, leadBraking, finished, inBrakeWindow;
        bool mixedTrial, practice, practiced;
        int run, seed, duration, presented;
        System.Random random;
        RideTurnLeadSpawner turnLead;
        double eligibleFrom, nextCheck, began, brakeAt;
        float closest, initialGap, minHardGap, maxLightGap, peakBrake, leadTarget, brakeAtOnset;
        string actor, outcomeLabel;

        internal RidePilotLeadBrake(RideTestSession ride, DistrictTrafficFlow traffic)
        {
            (this.ride, this.traffic) = (ride, traffic);
            stopLines = UnityEngine.Object.FindObjectsByType<DistrictSignalController>(FindObjectsSortMode.None)
                .SelectMany(signal => signal.approaches)
                .Where(approach => (approach.stopStart - approach.stopEnd).sqrMagnitude > .1f)
                .Select(approach => (Flat(approach.stopStart), Flat(approach.stopEnd))).ToArray();
        }

        internal int Presented => presented;
        internal bool Busy => active;
        internal int Calibrated { get; private set; }
        internal bool HasTarget => active && lead && body;
        internal Vector3 TargetPosition => body.bounds.center + Vector3.up * (body.bounds.extents.y + .55f);
        internal string DebugStatus(double elapsed)
        {
            string activeStatus = leadBraking ? "前車急煞中" : "前車已鬆煞";
            string status = active ? activeStatus : finished ? "本趟結束" : elapsed >= duration - ObservationTime
                ? "接近時間上限" : elapsed < eligibleFrom ? "等待下一個時機" : lastSearch switch
                {
                    SearchResult.RiderSlow => "騎士速度低",
                    SearchResult.RiderBraking => "騎士正在煞車",
                    SearchResult.Gap => "車距不在重煞區間",
                    SearchResult.LeadSpeed => "前車速度不符",
                    SearchResult.Junction => "前車接近路口或彎道",
                    SearchResult.TrafficAhead => "前車正在跟車或受阻",
                    SearchResult.Occluded => "前車被遮住",
                    _ => turnLead?.Status ?? "找不到同向前車"
                };
            string staged = turnLead == null ? "" : $" · 已安排 {turnLead.PlacedCount} 台";
            string header = $"前車急煞 · 已觸發 {Presented} 次{staged} · {status}";
            if (Presented == 0) return header;
            string brake = brakeAt >= 0 ? $"{brakeAt:F2} 秒開始煞車 · 力度 {peakBrake:P0}" : "未記錄煞車";
            string window = inBrakeWindow ? $"重煞區間 {minHardGap:F1}–{maxLightGap:F1} m" : "試跑事件 · 未達重煞條件";
            return $"{header}\n#{Presented} {actor} · {initialGap:F1} m\n{window}\n{brake}{outcomeLabel}";
        }

        internal void Start(int runId, int durationSeconds, bool mixed = false, RidePilotCurbMerge curb = null)
        {
            run = runId;
            duration = durationSeconds;
            mixedTrial = mixed;
            seed = Guid.NewGuid().GetHashCode();
            random = new System.Random(seed);
            if (ride.Navigation && (mixed || ride.Navigation.PhoneGuidanceActive))
                turnLead = new RideTurnLeadSpawner(ride, traffic, random, curb);
            Schedule(1 + random.NextDouble() * 1.5);
        }

        void Schedule(double openAt)
        {
            eligibleFrom = nextCheck = openAt;
            if (openAt >= duration - ObservationTime) return;
            ride.Emit("hazard_schedule", FormattableString.Invariant(
                $"run={run};kind=LeadBrake;event={Presented + 1};seed={seed};eligible_from_s={openAt:F2}"));
        }

        internal void Step(double elapsed, bool allowStart = true, bool allowTraffic = false)
        {
            turnLead?.Step(elapsed, allowStart && !finished && !active && elapsed >= eligibleFrom - 2 && elapsed < duration - ObservationTime,
                needEvents: Calibrated < 2);
            if (!active)
            {
                if (!allowStart || finished || elapsed < nextCheck || elapsed >= duration - ObservationTime) return;
                nextCheck = elapsed + (turnLead != null && turnLead.HasCandidate ? Time.fixedDeltaTime * .9 : .08);
                lastSearch = TryStart(elapsed, allowTraffic);
                searches[(int)lastSearch]++;
                TraceLead(elapsed);
                return;
            }

            if (!lead || !lead.isActiveAndEnabled)
            {
                End(elapsed, "actor_unavailable");
                return;
            }
            var forward = lead.transform.forward;
            float gap = RearGap(body, forward);
            if (Mathf.Abs(Vector3.Dot(body.transform.position - ride.Model.position, CityRoadNetwork.Right(forward))) < ApproachWidth(body))
                closest = Mathf.Min(closest, gap);
            float brake = ride.CurrentInput.brake;
            peakBrake = Mathf.Max(peakBrake, brake);
            if (brakeAt < 0 && brake > Mathf.Max(.15f, brakeAtOnset + .05f))
            {
                brakeAt = elapsed - began;
                ride.Emit("hazard_brake", FormattableString.Invariant($"{Fields(elapsed)};input={brake:F2}"));
            }
            if (leadBraking && ShouldRelease(elapsed - began, lead.Speed, leadTarget))
            {
                leadBraking = false;
                lead.ClearStudyBrake();
                ride.Emit("hazard_lead_release", FormattableString.Invariant($"{Fields(elapsed)};lead_mps={lead.Speed:F2}"));
            }
            if (elapsed - began >= ObservationTime) End(elapsed, "complete");
        }

        double nextLeadTrace;
        // While a staged lead is ahead, log how the rider sits behind it twice a second, so a ride
        // that never triggers shows whether the rider was off the corridor, too far or too fast.
        void TraceLead(double elapsed)
        {
            var lead = turnLead?.Actor;
            if (!lead || !turnLead.HasCandidate || elapsed < nextLeadTrace) return;
            nextLeadTrace = elapsed + .5;
            var box = lead.GetComponent<BoxCollider>();
            if (!box) return;
            var forward = lead.transform.forward;
            float gap = RearGap(box, forward);
            if (gap > 45 || gap < -10) return;
            float lateral = Vector3.Dot(box.transform.position - ride.Model.position, CityRoadNetwork.Right(forward));
            ride.Emit("lead_trace", FormattableString.Invariant(
                $"actor={lead.name};result={lastSearch};gap_m={gap:F1};lateral_m={lateral:F2};corridor_m={ApproachWidth(box) + .2f:F2};rider_mps={ride.Model.speed:F1};lead_mps={lead.Speed:F1};heading_dot={Vector3.Dot(Quaternion.Euler(0, ride.Model.yaw, 0) * Vector3.forward, forward):F2};brake={ride.CurrentInput.brake:F2}"));
        }

        SearchResult TryStart(double elapsed, bool allowTraffic)
        {
            float riderSpeed = ride.Model.speed;
            bool prepared = turnLead != null;
            bool mayRehearse = prepared && !turnLead.HasCandidate && Presented == 0 && !practiced &&
                elapsed >= RehearsalAfterSeconds && (!mixedTrial || allowTraffic);
            // A rider in traffic cruises around 5 m/s and spends much of a ride below it; the
            // brake calibration scales with speed, so a slower following rider still gets an event.
            float minimumSpeed = mixedTrial ? 3.6f : prepared ? 2.85f : 3.5f;
            bool startingBrake = ride.CurrentInput.brake > (prepared ? PlanarScooterModel.StudyLightBrake + .01f : .15f);
            if (riderSpeed < (mayRehearse ? 1.4f : minimumSpeed)) return SearchResult.RiderSlow;
            if (startingBrake && !mayRehearse) return SearchResult.RiderBraking;
            var forward = Quaternion.Euler(0, ride.Model.yaw, 0) * Vector3.forward;
            var rider = ride.Model.position;
            float farthest = Mathf.Min(32, riderSpeed * 3);
            float scanRadiusSquared = (farthest + 10) * (farthest + 10);
            float score = float.PositiveInfinity;
            float chosenGap = 0, chosenHardGap = 0, chosenLightGap = 0, chosenTarget = 0;
            bool chosenInWindow = false, chosenStaged = false;
            var result = SearchResult.NoAlignedLead;
            CityTrafficVehicle candidate = null;
            BoxCollider candidateBody = null;
            foreach (var vehicle in traffic.vehicles)
            {
                if (!vehicle || !vehicle.isActiveAndEnabled || usedVehicles.Contains(vehicle)) continue;
                // A fed-in lead and an ordinary one already on the road qualify alike:
                // the local geometry and speeds below decide, not where the car came from.
                bool staged = prepared && turnLead.CanBrake(vehicle);
                if (prepared && !staged && !mayRehearse && vehicle.HasStudyCruise) continue;
                var offset = vehicle.transform.position - rider;
                if (offset.sqrMagnitude > scanRadiusSquared) continue;
                var heading = vehicle.transform.forward;
                if (Vector3.Dot(heading, forward) < (prepared ? .93f : .966f)) continue;
                var box = vehicle.GetComponent<BoxCollider>();
                if (!box) continue;
                var rear = box.transform.TransformPoint(box.center - Vector3.forward * (box.size.z * .5f));
                var separation = rear - rider;
                float gap = Vector3.Dot(separation, heading) - RiderNose;
                var laneSide = CityRoadNetwork.Right(heading);
                // Use the lead's corridor and a short look ahead. Extending the instantaneous
                // steering angle all the way to a distant car rejects ordinary lane corrections.
                float halfWidth = ApproachWidth(box) + (prepared ? .2f : 0);
                if (gap <= 0 || gap > farthest + 8 || Mathf.Abs(Vector3.Dot(separation, laneSide)) > halfWidth ||
                    Mathf.Abs(Vector3.Dot(separation - forward * Mathf.Min(4, gap), laneSide)) > halfWidth + .2f) continue;
                bool dart = staged && turnLead.IsDart(vehicle);
                float leadMinimumSpeed = staged ? dart ? 1.5f : 4f : prepared ? Mathf.Max(4.5f, riderSpeed - 1.5f) : 3.2f;
                if (vehicle.Speed < (mayRehearse && !mixedTrial ? 1.45f : leadMinimumSpeed))
                {
                    result = Later(result, SearchResult.LeadSpeed);
                    continue;
                }
                float target = prepared ? .90f : RollingSpeed(vehicle.Speed);
                var (hardGap, lightGap) = SimulateBrakeWindow(vehicle, target);
                if (mixedTrial && !dart && gap / Mathf.Max(.1f, riderSpeed - vehicle.Speed) < 1.2f) continue;
                if (SeparatedByStopLine(rider, rear) || staged && !turnLead.RiderSharesApproach(rider, rear))
                {
                    result = Later(result, SearchResult.Junction);
                    continue;
                }
                var between = rear - rider;
                if (Physics.SphereCast(rider + Vector3.up * .65f, .24f, between.normalized, out _,
                    Mathf.Max(0, between.magnitude - .55f), Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore))
                {
                    result = Later(result, SearchResult.TrafficAhead);
                    continue;
                }
                bool mayCalibrate = !startingBrake && riderSpeed >= minimumSpeed && vehicle.Speed >= leadMinimumSpeed;
                // Ordinary traffic must be followed at a plausible headway before it may brake;
                // a fed-in lead is placed at its gap on purpose.
                bool plausibleHeadway = staged || gap >= Mathf.Max(5.5f, riderSpeed * .9f);
                bool inWindow = mayCalibrate && plausibleHeadway && gap >= hardGap && gap <= Mathf.Min(farthest, lightGap);
                // A dart is the hazard the moment it is in the rider's lane: it brakes to its
                // crawl at once, whatever the gap, and the rider's response is what is measured.
                if (dart && !startingBrake && gap <= Mathf.Max(lightGap, riderSpeed * 2.8f)) inWindow = true;
                // Give the rider one practice exposure if safe following has prevented a measured conflict.
                bool rehearsal = mayRehearse && gap <= Mathf.Clamp(riderSpeed * 2.35f, 7, 13);
                if (!inWindow && rehearsal)
                {
                    target = RehearsalRollingSpeed(vehicle.Speed);
                    (hardGap, lightGap) = SimulateBrakeWindow(vehicle, target);
                    rehearsal = gap >= hardGap;
                }
                if (!inWindow && !rehearsal)
                {
                    if (staged && gap < 1.8f) turnLead.ReleasePace("rider_too_close");
                    result = Later(result, SearchResult.Gap);
                    continue;
                }
                float candidateScore = Mathf.Abs(gap - (hardGap + lightGap) * .5f);
                if (candidate && (chosenInWindow && !inWindow || chosenInWindow == inWindow && candidateScore >= score)) continue;
                // Practice can include braking while approaching a junction. Active junction
                // movements are left to the normal traffic controller.
                if (!dart && (inWindow ? !vehicle.ClearStraightAhead() : !vehicle.CanStage))
                {
                    result = Later(result, SearchResult.Junction);
                    continue;
                }
                if (!dart && traffic.FreeDistance(vehicle) < Mathf.Clamp(vehicle.Speed * 1.05f, inWindow ? 4.5f : 2.5f, 8))
                {
                    result = Later(result, SearchResult.TrafficAhead);
                    continue;
                }
                var from = ride.headCamera.transform.position;
                var direction = rear + box.transform.TransformVector(new Vector3(0, box.size.y * .30f, .12f)) - from;
                if (!Physics.Raycast(from, direction.normalized, out var hit, direction.magnitude + .08f,
                    Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore) || hit.collider != box)
                {
                    result = Later(result, SearchResult.Occluded);
                    continue;
                }
                candidate = vehicle;
                candidateBody = box;
                score = candidateScore;
                chosenGap = gap;
                chosenHardGap = hardGap;
                chosenLightGap = lightGap;
                chosenTarget = target;
                chosenInWindow = inWindow;
                chosenStaged = staged;
            }
            if (!candidate) return result;
            lead = candidate;
            body = candidateBody;
            actor = lead.name;
            began = elapsed;
            closest = initialGap = chosenGap;
            minHardGap = chosenHardGap;
            maxLightGap = chosenLightGap;
            brakeAt = -1;
            peakBrake = brakeAtOnset = ride.CurrentInput.brake;
            outcomeLabel = "";
            active = true;
            leadBraking = true;
            usedVehicles.Add(lead);
            inBrakeWindow = chosenInWindow;
            practice = mixedTrial && !chosenInWindow;
            if (practice) practiced = true;
            else presented++;
            if (inBrakeWindow) Calibrated++;
            leadTarget = chosenTarget;
            if (chosenStaged) lead.HoldStudyCruise();
            lead.ApplyStudyBrake(leadTarget);
            var pose = lead.transform.position;
            ride.Emit(practice ? "hazard_practice_onset" : "hazard_onset", FormattableString.Invariant(
                $"{Fields(elapsed)};calibrated={inBrakeWindow};calibrated_count={Calibrated};staged={chosenStaged};source={(chosenStaged ? "feeder" : "ambient")};brake_at_onset={brakeAtOnset:F2};rider_mps={ride.Model.speed:F2};lead_mps={lead.Speed:F2};rolling_target_mps={leadTarget:F2};gap_m={chosenGap:F2};hard_min_m={minHardGap:F2};light_max_m={maxLightGap:F2};{PlanarScooterModel.StudyBrakeParameters(ride.Settings)};x_m={pose.x:F2};z_m={pose.z:F2}"));
            return SearchResult.Triggered;
        }

        static Vector2 Flat(Vector3 p) => new(p.x, p.z);

        bool SeparatedByStopLine(Vector3 rider, Vector3 rear)
        {
            var start = Flat(rider);
            var road = Flat(rear) - start;
            foreach (var (a, b) in stopLines)
            {
                var edge = b - a;
                float cross = Cross(road, edge);
                if (Mathf.Abs(cross) < .0001f) continue;
                float along = Cross(a - start, edge) / cross;
                float across = Cross(a - start, road) / cross;
                float margin = .45f / edge.magnitude;
                if (along is >= 0 and <= 1 && across >= -margin && across <= 1 + margin) return true;
            }
            return false;

            static float Cross(Vector2 a, Vector2 b) => a.x * b.y - a.y * b.x;
        }

        internal (float hardGap, float lightGap) BrakeWindow(CityTrafficVehicle vehicle)
            => SimulateBrakeWindow(vehicle, RollingSpeed(vehicle.Speed));

        (float hardGap, float lightGap) SimulateBrakeWindow(CityTrafficVehicle vehicle, float target)
        {
            float leadSpeed = vehicle.Speed, hardSpeed = ride.Model.speed, lightSpeed = hardSpeed;
            float leadBrakeRate = 0, hardDistance = 0, lightDistance = 0, leadDistance = 0;
            float hardClosure = 0, lightClosure = 0;
            bool braking = true;
            float dt = Time.fixedDeltaTime;
            int steps = Mathf.CeilToInt(ObservationTime / dt);
            for (int i = 0; i < steps; i++)
            {
                float time = i * dt;
                if (braking && ShouldRelease(time, leadSpeed, target)) braking = false;
                if (braking)
                {
                    leadBrakeRate = CityTrafficVehicle.RampStudyBrake(leadBrakeRate, dt);
                    leadSpeed = Mathf.MoveTowards(leadSpeed, target, leadBrakeRate * dt);
                }
                else leadSpeed = Mathf.MoveTowards(leadSpeed, vehicle.Speed, vehicle.acceleration * dt);

                if (time < PlanarScooterModel.StudyReactionSeconds)
                {
                    hardSpeed = ride.CurrentInput.brake > .02f && turnLead != null
                        ? PlanarScooterModel.BrakeSpeed(hardSpeed, ride.CurrentInput.brake, ride.Settings, dt)
                        : PlanarScooterModel.ForwardSpeed(hardSpeed, ride.CurrentInput.throttle, ride.Settings, ride.StageSpeedCapKph, dt);
                    lightSpeed = hardSpeed;
                }
                else
                {
                    hardSpeed = PlanarScooterModel.BrakeSpeed(hardSpeed, 1, ride.Settings, dt);
                    lightSpeed = PlanarScooterModel.BrakeSpeed(lightSpeed, PlanarScooterModel.StudyLightBrake, ride.Settings, dt);
                }
                leadDistance += leadSpeed * dt;
                hardDistance += hardSpeed * dt;
                lightDistance += lightSpeed * dt;
                hardClosure = Mathf.Max(hardClosure, hardDistance - leadDistance);
                // A distant encounter that only becomes a contact much later feels like following.
                // A rider following at an ordinary two-second headway sat just outside the
                // 3.45 s horizon on every approach; the mixed trial accepts a slightly later contact.
                if (time < (turnLead != null ? 4.4f : LightContactHorizon))
                    lightClosure = Mathf.Max(lightClosure, lightDistance - leadDistance);
            }
            return turnLead == null ? (Mathf.Max(2.2f, hardClosure + .45f), lightClosure - .45f)
                : (Mathf.Max(1.8f, hardClosure + (mixedTrial ? 3.5f : .3f)), lightClosure - .2f);
        }

        float RollingSpeed(float startingSpeed) => Mathf.Max(turnLead == null ? MinimumLeadRollingSpeed : 1.5f, startingSpeed * .4f);
        static float RehearsalRollingSpeed(float startingSpeed) => Mathf.Max(.7f, startingSpeed * .4f);
        // In the mixed trial a lead that brakes to a crawl stays there for a moment instead of
        // pulling away the instant it gets there: a rider at an ordinary headway then still has
        // to brake, which widens the gap window the event can start from.
        bool ShouldRelease(double elapsed, float speed, float target)
        {
            bool crawl = target <= .90f;
            if (elapsed >= (crawl ? mixedTrial ? 3.2f : 2.15f : MaximumLeadBrakeTime)) return true;
            return speed <= target + .001f && !(crawl && mixedTrial && elapsed < 2.5);
        }

        static SearchResult Later(SearchResult a, SearchResult b) => a >= b ? a : b;
        static float ApproachWidth(BoxCollider box) => Mathf.Min(1.65f, box.size.x * .5f + .49f);

        float RearGap(BoxCollider box, Vector3 forward)
        {
            var rear = box.transform.TransformPoint(box.center - Vector3.forward * (box.size.z * .5f));
            return Vector3.Dot(rear - ride.Model.position, forward) - RiderNose;
        }

        internal bool Owns(Component actor) => active && lead && actor == lead;

        internal void Contact(CityTrafficVehicle vehicle, double elapsed)
        {
            if (active && vehicle && vehicle == lead) End(elapsed, "contact");
        }

        internal void End(double elapsed, string outcome)
        {
            if (!active) return;
            if (lead) lead.ClearStudyBrake();
            turnLead?.ReleasePace("event_ended");
            ride.Emit(practice ? "hazard_practice_end" : "hazard_end", FormattableString.Invariant(
                $"{Fields(elapsed)};outcome={outcome};min_aligned_gap_m={closest:F2};brake={brakeAt >= 0};peak_brake={peakBrake:F2}"));
            active = false;
            leadBraking = false;
            outcomeLabel = outcome switch
            {
                "contact" => " · 發生接觸",
                "paused" => " · 暫停中斷",
                "complete" => " · 事件結束",
                "actor_unavailable" => " · 車輛已離場",
                _ => " · 本趟結束"
            };
            if (!finished)
                Schedule(elapsed + (turnLead == null ? 18 + random.NextDouble() * 17 :
                    inBrakeWindow ? 5 + random.NextDouble() * 4 : 6 + random.NextDouble() * 6));
        }

        internal void FinishTrial(double elapsed)
        {
            finished = true;
            turnLead?.ReleasePace("trial_ended");
            bool pending = !active && eligibleFrom < duration - ObservationTime;
            End(elapsed, "trial_ended");
            if (Presented == 0 || (pending && elapsed >= eligibleFrom))
                ride.Emit("hazard_not_presented",
                    $"run={run};kind=LeadBrake;event={Presented + 1};reason={(elapsed < eligibleFrom ? "eligibility_window_not_reached" : "no_eligible_lead")}");
            if (turnLead != null) ride.Emit("hazard_turn_lead_summary", $"run={run};{turnLead.Summary}");
            string totals = string.Join(";", Array.ConvertAll(SearchResults,
                reason => $"{reason}={searches[(int)reason]}"));
            ride.Emit("hazard_search_summary", $"run={run};kind=LeadBrake;{totals}");
        }

        string Fields(double elapsed) => FormattableString.Invariant(
            $"run={run};kind=LeadBrake;event={Presented};actor={actor};active_s={elapsed:F3};since_onset_s={elapsed - began:F3}");
    }
}
