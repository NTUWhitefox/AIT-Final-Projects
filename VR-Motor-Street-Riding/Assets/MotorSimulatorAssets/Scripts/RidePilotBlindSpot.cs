using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace AIT.Riding
{
    internal sealed class RidePilotBlindSpot
    {
        enum Maneuver { Turn, LaneChange }
        readonly struct Intent
        {
            internal readonly int side;
            internal readonly Maneuver kind;
            internal readonly NavigationLine entry, exit;
            internal readonly float station, atExit;
            internal readonly bool guided, provisional;

            internal Intent(int side, Maneuver kind, NavigationLine entry, float station, NavigationLine exit, float atExit,
                bool guided, bool provisional = false)
                => (this.side, this.kind, this.entry, this.station, this.exit, this.atExit, this.guided, this.provisional) =
                   (side, kind, entry, station, exit, atExit, guided, provisional);
        }

        readonly RideTestSession ride;
        readonly DistrictTrafficFlow traffic;
        readonly RideMirror[] mirrors;
        readonly System.Random random;
        readonly Dictionary<string, int> misses = new();
        CityTrafficVehicle scooter;
        RideMirror mirror;
        Intent intent;
        Vector3 start, heading;
        double nextScan, nextOpportunity, steeringSince, lastSteeringAt, preparedAt, onset = -1, glanceSince = -1, stoppedSince = -1;
        double lastVisibilitySample, mirrorVisibleSeconds, firstMirrorAt, mirrorSecondsAtOnset;
        bool mirrorWasVisible;
        int steeringSide, presented, encounters;
        bool looked, entered, mirrorExposed, contact;
        float closingPace, nearestGap, joinProgress, baseShift, dueSeconds, startProgress, runInMetres;
        bool joined;
        double lastAdjustAt, nextTrace;
        string waitingStatus = "等待可行的轉向或換道";

        internal RidePilotBlindSpot(RideTestSession ride, DistrictTrafficFlow traffic)
        {
            this.ride = ride;
            this.traffic = traffic;
            mirrors = ride.GetComponentsInChildren<RideMirror>(true);
            int seed = Guid.NewGuid().GetHashCode();
            random = new System.Random(seed);
            nextOpportunity = 3;
            ride.Emit("blind_spot_schedule", $"seed={seed}");
        }

        internal bool HasTarget => scooter;
        internal int Presented => presented;
        internal Vector3 TargetPosition => scooter.transform.position + Vector3.up * 1.7f;
        internal string SideLabel => intent.side < 0 ? "左側後方" : "右側後方";
        internal string Status => scooter
            ? $"{SideLabel} · {(onset >= 0 ? "機車已並行" : "機車追近中")} · {nearestGap:F1} m"
            : waitingStatus;

        internal static bool HasPassingApproach(RideNavigationPlan plan, CityRoadNetwork road)
        {
            foreach (var turn in plan.Decisions)
            {
                if (turn.turn == 0 || turn.distance < 35) continue;
                var line = plan.Line;
                var heading = (line.At(turn.distance - 12) - line.At(turn.distance - 30)).normalized;
                var offset = CityRoadNetwork.Right(heading) * (turn.turn * 1.6f);
                bool clear = true;
                for (int before = 33; before >= 9; before -= 4)
                {
                    float at = turn.distance - before;
                    var tangent = (line.At(at + 1) - line.At(at)).normalized;
                    if (Vector3.Dot(heading, tangent) > .91f && road.IsDrivable(line.At(at) + offset, .48f)) continue;
                    clear = false;
                    break;
                }
                if (clear) return true;
            }
            return false;
        }

        internal void Step(double elapsed, bool allowStart = true)
        {
            var rider = ride.Model;
            int side = Mathf.Abs(ride.CurrentInput.steering) >= .24f
                ? (ride.CurrentInput.steering < 0 ? -1 : 1) : 0;
            if (side != 0) lastSteeringAt = elapsed;
            if (side != steeringSide && (side != 0 || elapsed - lastSteeringAt > .3))
            {
                steeringSide = side;
                steeringSince = elapsed;
            }
            if (scooter)
            {
                Advance(elapsed);
                return;
            }
            if (!allowStart || elapsed < nextOpportunity || elapsed < nextScan || rider.speed < 2.8f) return;
            nextScan = elapsed + .22;
            if (Predict(elapsed, out var prediction))
            {
                waitingStatus = (prediction.side < 0 ? "左側" : "右側") + " · 尋找可超車的機車";
                TryPrepare(prediction, elapsed);
                return;
            }
            // In free riding, a nearby side exit or a parallel lane can justify
            // preparing an ordinary pass before a maneuver is detectable.
            nextScan = elapsed + .55;
            var graph = ride.Navigation ? ride.Navigation.graph : null;
            int from = graph?.lanes == null ? -1 : FindLane(graph, rider.position, rider.Forward, 1.5f);
            if (from >= 0 && steeringSide == 0)
            {
                int first = random.Next(2) == 0 ? -1 : 1;
                if ((ProvisionalIntent(graph, from, first, out prediction) && TryPrepare(prediction, elapsed)) ||
                    (ProvisionalIntent(graph, from, -first, out prediction) && TryPrepare(prediction, elapsed))) return;
            }
            Miss("no_intent");
            waitingStatus = "等待可行的轉向或換道";
        }

        bool Predict(double elapsed, out Intent prediction)
        {
            prediction = default;
            var rider = ride.Model;
            var navigation = ride.Navigation;
            bool steeringConfirmed = steeringSide != 0 && elapsed - steeringSince >= .16 && rider.yawRate * steeringSide >= .09f;
            if (navigation && navigation.TryGetUpcomingTurn(rider.position, out var turn, out float metres) &&
                metres <= 58 && metres / Mathf.Max(rider.speed, 2.8f) is >= 2.6f and <= 7.6f &&
                (!steeringConfirmed || steeringSide == turn.turn))
            {
                var line = navigation.Selected.Line;
                float routeStation = navigation.RouteProgress(rider.position);
                if ((line.At(routeStation) - rider.position).sqrMagnitude < 2.4f * 2.4f &&
                    Vector3.Dot((line.At(routeStation + 1) - line.At(routeStation - 1)).normalized, rider.Forward) > .80f)
                {
                    prediction = new Intent(turn.turn, Maneuver.Turn, line, routeStation, null, turn.distance, true);
                    return true;
                }
            }

            // Keyboard taps alone are weak evidence. Require actual lateral motion in the same direction.
            if (!steeringConfirmed || !navigation || navigation.graph?.lanes == null) return false;
            var graph = navigation.graph;
            int from = FindLane(graph, rider.position, rider.Forward, 2.2f);
            if (from < 0) return false;
            var lane = graph.GetLaneLine(from);
            float station = lane.Nearest(rider.position);
            Vector3 forward = (lane.At(station + 1) - lane.At(station - 1)).normalized;
            if (forward.sqrMagnitude < .5f) return false;
            float remaining = lane.Length - station;
            if (remaining is >= 2 and <= 17 && TryTurn(graph, from, station, steeringSide, false, out prediction))
                return true;
            return TryLaneChange(graph, from, steeringSide, false, out prediction);
        }

        bool ProvisionalIntent(RideNavigationGraph graph, int from, int side, out Intent prediction)
        {
            var rider = ride.Model;
            var lane = graph.GetLaneLine(from);
            float station = lane.Nearest(rider.position);
            float distance = lane.Length - station;
            if (distance is >= 7 and <= 24 && distance / rider.speed <= 4.4f)
            {
                var centre = lane.At(station);
                var along = (lane.At(station + 1) - lane.At(station - 1)).normalized;
                float edging = Vector3.Dot(rider.position - centre, CityRoadNetwork.Right(along)) * side;
                var exits = graph.lanes[from].turns;
                if ((edging >= .30f || exits is { Length: > 1 } && !exits.Any(exit => exit.direction == 0)) &&
                    TryTurn(graph, from, station, side, true, out prediction)) return true;
            }
            return TryLaneChange(graph, from, side, true, out prediction);
        }

        static bool TryTurn(RideNavigationGraph graph, int from, float station, int side, bool provisional, out Intent prediction)
        {
            if (graph.lanes[from].turns is { } exits)
            {
                foreach (var turnChoice in exits)
                {
                    if (turnChoice.direction != side || turnChoice.path is not { Length: > 1 }) continue;
                    prediction = new Intent(side, Maneuver.Turn, graph.GetLaneLine(from), station,
                        new NavigationLine(turnChoice.path), 0, false, provisional);
                    return true;
                }
            }
            prediction = default;
            return false;
        }

        bool TryLaneChange(RideNavigationGraph graph, int from, int side, bool provisional, out Intent prediction)
        {
            prediction = default;
            var rider = ride.Model;
            var lane = graph.GetLaneLine(from);
            float station = lane.Nearest(rider.position);
            float distanceNeeded = rider.speed * (provisional ? 4 : 2.3f);
            if (lane.Length - station < distanceNeeded) return false;
            Vector3 forward = (lane.At(station + 1) - lane.At(station - 1)).normalized;
            var adjacentPoint = lane.At(station) + CityRoadNetwork.Right(forward) * (side * 2.8f);
            int adjacent = FindLane(graph, adjacentPoint, forward, 1.3f, from);
            if (adjacent < 0 || graph.lanes[adjacent].junction != graph.lanes[from].junction) return false;
            var adjacentLane = graph.GetLaneLine(adjacent);
            float otherStation = adjacentLane.Nearest(rider.position);
            var gap = adjacentLane.At(otherStation) - rider.position;
            float lateral = Vector3.Dot(gap, CityRoadNetwork.Right(rider.Forward)) * side;
            if (lateral is < .8f or > 4f) return false;
            prediction = new Intent(side, Maneuver.LaneChange, lane, station, adjacentLane, otherStation, false, provisional);
            return true;
        }

        static int FindLane(RideNavigationGraph graph, Vector3 position, Vector3 forward, float radius, int exclude = -1)
        {
            int choice = -1;
            float best = radius * radius;
            for (int i = 0; i < graph.lanes.Length; i++)
            {
                if (i == exclude) continue;
                var path = graph.lanes[i].path;
                if (path is not { Length: > 1 } || (path[0] - position).sqrMagnitude > 180 * 180) continue;
                var line = graph.GetLaneLine(i);
                float station = line.Nearest(position);
                float gap = (line.At(station) - position).sqrMagnitude;
                if (gap > best || Vector3.Dot((line.At(station + 1) - line.At(station - 1)).normalized, forward) < .85f) continue;
                best = gap;
                choice = i;
            }
            return choice;
        }

        const float MinimumRearGap = 9f;
        const float MinimumMirrorSeconds = 1.3f;
        const float MinimumApproachSeconds = 1.2f;
        static readonly float[] RearGaps = { 10f, 12f, 14f };
        // Wider lines first: a rider preparing to turn drifts toward that side.
        static readonly float[] PassingOffsets = { 2.25f, 2.8f, 1.7f, 1.35f, 1.12f };
        // How far back along the scooter's own route it may start, so that it is hidden
        // (behind the last corner, or in a side street) and rides into the mirror.
        static readonly float[] UpstreamSteps = { 0, 5, 9, 14, 19, 25, 32, 40, 48 };
        const float LatestApproachSeconds = 7f;
        const float MaximumPace = 16f;
        const float MaximumClosing = 8f;

        bool TryPrepare(Intent prediction, double elapsed)
        {
            var rider = ride.Model;
            if (!ride.Settings.mirrorsEnabled) { Miss("mirrors_disabled"); return false; }
            Vector3 right = CityRoadNetwork.Right(rider.Forward);
            var sideMirror = mirrors.FirstOrDefault(option => option && option.mirrorCamera && option.screen &&
                Vector3.Dot(option.screen.bounds.center - rider.position, right) * prediction.side > .05f);
            if (!sideMirror) return false;

            // An overtaker already on the road does not need to be moved.
            foreach (var bike in traffic.vehicles)
            {
                if (!Eligible(bike)) continue;
                var offset = bike.transform.position - rider.position;
                float gap = -Vector3.Dot(offset, rider.Forward);
                float lateral = Vector3.Dot(offset, right) * prediction.side;
                if (gap is < MinimumRearGap or > 16 || lateral is < 1.1f or > 3.6f ||
                    Vector3.Dot(bike.transform.forward, rider.Forward) < .92f ||
                    !Intercept(prediction, bike, bike.Progress, gap, out float pace, out float runup) ||
                    Mathf.Abs(pace - bike.Speed) > 2.5f ||
                    !traffic.StudyOvertakeClear(bike, bike.Progress, 4)) continue;
                Prepare(bike, sideMirror, prediction, elapsed, pace, false, 0, runup / pace);
                return true;
            }

            // Feed a scooter in: it joins the passing line behind the rider, starting from a
            // point on its own route that the rider cannot see from where they are (nor in a
            // mirror), and rides into the mirror before the pass.
            foreach (float gap in RearGaps)
            foreach (float sideOffset in PassingOffsets)
            {
                var spot = rider.position - rider.Forward * gap + right * (sideOffset * prediction.side);
                if (!ride.roadNetwork.IsDrivable(spot, .48f))
                {
                    Miss("rear_placement");
                    continue;
                }

                foreach (var bike in traffic.vehicles)
                {
                    if (!Eligible(bike) || (bike.transform.position - rider.position).sqrMagnitude < 28 * 28 ||
                        !bike.FindOvertakingProgress(spot, rider.Forward, out float progress) ||
                        !HiddenPose(bike, bike.transform.position, bike.transform.forward)) continue;
                    bike.Sample(progress, out var axle, out float yaw, out _);
                    var forward = Quaternion.Euler(0, yaw, 0) * Vector3.forward;
                    var origin = axle - forward * bike.rearAxleZ;
                    float shift = Vector3.Dot(spot - origin, CityRoadNetwork.Right(forward));
                    if (Mathf.Abs(shift) > 1.9f) continue;
                    // Hold a road-fixed passing line through the encounter, then blend back into the
                    // original route. The passing line never follows the player's lateral motion.
                    float hold = gap + (prediction.provisional ? 18 : 14);
                    bike.SetStudyPass(progress, shift, hold);
                    bike.Sample(progress, out axle, out yaw, out _);
                    var joinPoint = axle - Quaternion.Euler(0, yaw, 0) * Vector3.forward * bike.rearAxleZ;
                    float joinGap = Vector3.Dot(rider.position - joinPoint, rider.Forward);
                    if (joinGap < MinimumRearGap) { bike.CancelUnstartedStudyPass(); continue; }
                    bool placed = false;
                    foreach (float upstream in UpstreamSteps)
                    {
                        float start = progress - upstream;
                        bike.Sample(start, out axle, out yaw, out _);
                        var heading = Quaternion.Euler(0, yaw, 0) * Vector3.forward;
                        var placement = axle - heading * bike.rearAxleZ;
                        if (!HiddenPose(bike, placement, heading)) { Miss("rear_placement"); continue; }
                        if (!Intercept(prediction, bike, start, joinGap + upstream, out float pace, out float runup))
                        {
                            Miss("intercept_geometry");
                            continue;
                        }
                        // It must come out of hiding early enough to sit in the mirror before the pass.
                        if (upstream > runup - (MinimumMirrorSeconds + .4f) * pace) { Miss("mirror_time"); continue; }
                        // The line is held well past the arrival point: the pass itself happens there.
                        bike.SetStudyPass(progress, shift, Mathf.Max(hold, runup - upstream + 16));
                        if (!bike.StudyPassFitsRoad(ride.roadNetwork)) { Miss("passing_path_edge"); continue; }
                        if (!traffic.StudyOvertakeClear(bike, start, runup + 6)) { Miss("passing_path_occupied"); continue; }
                        bike.StageForStudy(start, pace);
                        Physics.SyncTransforms();
                        Prepare(bike, sideMirror, prediction, elapsed, pace, true, upstream, runup / pace);
                        placed = true;
                        break;
                    }
                    if (placed) return true;
                    bike.CancelUnstartedStudyPass();
                }
            }
            Miss("no_passing_corridor");
            return false;
        }

        // Time the actor needs to cover `travel` metres from `progress` at `pace`, slowing
        // for the bends on its route the way its driver does.
        static float TravelSeconds(CityTrafficVehicle bike, float progress, float travel, float pace)
            => bike.StudyTravelSeconds(progress, travel, pace);

        bool HiddenPose(CityTrafficVehicle bike, Vector3 point, Vector3 heading)
        {
            var box = bike.GetComponent<BoxCollider>();
            float halfWidth = box ? box.size.x * .5f : .4f, halfLength = box ? box.size.z * .5f : .95f;
            return RideStudyVisibility.Hidden(ride, traffic.walking ? traffic.walking.map : null, mirrors, point, heading, halfWidth, halfLength);
        }

        static bool Eligible(CityTrafficVehicle bike) => bike && bike.wheelbase < 1.9f && bike.CanStage && !bike.HasStudyCruise;

        void Prepare(CityTrafficVehicle bike, RideMirror sideMirror, Intent prediction, double elapsed, float pace, bool placed, float upstream, float plannedSeconds)
        {
            scooter = bike;
            mirror = sideMirror;
            intent = prediction;
            start = ride.Model.position;
            heading = ride.Model.Forward;
            preparedAt = elapsed;
            onset = glanceSince = stoppedSince = -1;
            firstMirrorAt = -1;
            mirrorVisibleSeconds = mirrorSecondsAtOnset = 0;
            lastVisibilitySample = elapsed;
            mirrorWasVisible = false;
            entered = looked = mirrorExposed = contact = false;
            nearestGap = Vector3.Distance(start, scooter.transform.position);
            closingPace = Mathf.Clamp(pace - ride.Model.speed, 1.2f, MaximumClosing);
            dueSeconds = plannedSeconds;
            joinProgress = bike.Progress + upstream;
            startProgress = bike.Progress;
            runInMetres = upstream;
            joined = upstream <= .01f;
            baseShift = bike.StudyPassOffset;
            lastAdjustAt = elapsed;
            bike.PaceStudyOvertake(pace);
            // The rider is already past any junction between the start and the join point.
            if (placed && upstream > .01f) bike.StudyClearJunctionsUntil(joinProgress + 2);
            encounters++;
            var offset = bike.transform.position - start;
            float headYaw = ride.headCamera
                ? Vector3.SignedAngle(heading, Vector3.ProjectOnPlane(ride.headCamera.transform.forward, Vector3.up), Vector3.up) : 0;
            ride.Emit("blind_spot_approach", Fields(elapsed) +
                FormattableString.Invariant($";placed={placed};provisional={prediction.provisional};gap_m={nearestGap:F2};rear_m={Vector3.Dot(start - bike.transform.position, heading):F2};upstream_m={upstream:F1};bearing_deg={Vector3.SignedAngle(heading, offset, Vector3.up):F0};head_yaw_deg={headYaw:F0};hidden_check={(placed ? "geometry" : "ambient")};speed_mps={bike.Speed:F2};pace_mps={pace:F2}"));
        }

        bool Intercept(Intent prediction, CityTrafficVehicle bike, float progress, float rearGap, out float pace, out float runup)
        {
            pace = runup = 0;
            var rider = ride.Model;
            Vector3 offset = rider.position - prediction.entry.At(prediction.station);
            Vector3 side = CityRoadNetwork.Right(rider.Forward) * prediction.side;
            // Use the point where the rider crosses the passing line to time the pass.
            // Candidate speeds are tried before the actor moves and are bounded independently of its normal driver style.
            float speed = rider.speed;
            const int timeChoices = 13;
            int first = random.Next(timeChoices);
            float latest = prediction.guided
                ? Mathf.Min(LatestApproachSeconds, (prediction.atExit - prediction.station - 1.5f) / speed)
                : LatestApproachSeconds;
            // The last check that failed, counted once per call so the summary says
            // which part of the geometry rules the pass out on this route.
            string why = "ig_turn_too_close";
            if (latest < MinimumApproachSeconds) { Miss(why); return false; }
            for (int choice = 0; choice < timeChoices; choice++)
            {
                float t = Mathf.Lerp(MinimumApproachSeconds, latest, ((first + choice) % timeChoices) / (timeChoices - 1f));
                // A rider takes the inside of a turn about two seconds before the junction, onto
                // the passing line; the pass must be done before that, so the actor arrives early.
                float arrive = t - (prediction.kind == Maneuver.Turn ? .8f : 0);
                if (arrive < .9f) { why = "ig_arrive_early"; continue; }
                // Riders commonly take the inside of a turn before the lane-centre
                // navigation line bends. Time the approach slightly earlier for turns.
                var player = PlayerAt(prediction, speed, offset, arrive + (prediction.kind == Maneuver.Turn ? .24f : 0));
                bool turning = Vector3.Dot(player - rider.position, side) >= .85f;
                Vector3 after = turning || prediction.kind != Maneuver.Turn ? player :
                    PlayerAt(prediction, speed, offset, arrive + 1.25f);
                bool beforeTurn = !turning && prediction.kind == Maneuver.Turn &&
                    (Vector3.Dot(after - player, side) >= 1.25f ||
                     Vector3.Dot(PlayerAt(prediction, speed, offset, t + .24f) - rider.position, side) >= .85f);
                if (!turning && !beforeTurn) { why = "ig_rider_not_turning"; continue; }
                float matchedPace = (rearGap + Vector3.Dot(player - rider.position, rider.Forward)) / arrive;
                for (int refinement = -1; refinement <= 1; refinement++)
                {
                    float candidatePace = matchedPace + refinement * .5f;
                    if (candidatePace < speed + 1.15f || candidatePace > Mathf.Min(MaximumPace, speed + MaximumClosing)) { why = "ig_pace_range"; continue; }
                    float travel = candidatePace * arrive;
                    bike.Sample(progress + travel, out var axle, out float yaw, out _);
                    var rotation = Quaternion.Euler(0, yaw, 0);
                    var point = axle - rotation * Vector3.forward * bike.rearAxleZ;
                    if (Vector3.Dot(rotation * Vector3.forward, rider.Forward) < .85f ||
                        Mathf.Abs(Vector3.Dot(player - point, rotation * Vector3.forward)) > 1.15f) { why = "ig_meeting_point"; continue; }
                    if (!bike.StudyCanApproach(progress, travel)) { why = "ig_route_blocked"; continue; }
                    if (beforeTurn)
                    {
                        float passingSide = Vector3.Dot(point - player, side);
                        if (passingSide < 1.05f || passingSide > 3.1f ||
                            Vector3.Dot(after - point, side) < -.45f) { why = "ig_turn_side"; continue; }
                    }
                    else if (Mathf.Abs(Vector3.Dot(player - point, rotation * Vector3.right)) > .87f) { why = "ig_lateral"; continue; }
                    // Reject a pass whose normal curve braking would make the
                    // actor arrive materially later than the planned conflict.
                    // A run-in that starts in a side street includes a corner the actor slows
                    // for; the delay is integrated along the path rather than guessed.
                    if (TravelSeconds(bike, progress, travel, candidatePace) - arrive > 2.6f) { why = "ig_bends_too_slow"; continue; }
                    // The pass needs speed at the pass point: a route that bends sharply there is no use.
                    if (bike.StudyOvertakePaceLimit(progress + travel, candidatePace) < candidatePace - 2.5f) { why = "ig_bend_at_pass"; continue; }
                    pace = candidatePace;
                    runup = travel;
                    return true;
                }
            }

            // The steering cue is uncertain, especially for a rider who brakes
            // before the junction. A clear same-direction passing lane can still
            // supply an approach; actual visibility and clearance decide presentation.
            float latestApproach = latest - (prediction.kind == Maneuver.Turn ? 2.5f : 0);
            if (latestApproach < 1.6f) { Miss(why); return false; }
            float approachTime = Mathf.Lerp(Mathf.Min(2.9f, latestApproach), latestApproach, first / (timeChoices - 1f));
            float approachPace = speed + rearGap / approachTime;
            if (approachPace > MaximumPace || approachPace - speed > MaximumClosing) { Miss(why + "+ap_pace"); return false; }
            float approachRunup = approachPace * approachTime;
            if (!bike.StudyCanApproach(progress, approachRunup)) { Miss(why + "+ap_route"); return false; }
            float approachStation = progress + Mathf.Min(approachRunup, rearGap + 3);
            bike.Sample(approachStation, out var axleAtApproach, out var yawAtApproach, out _);
            var headingAtApproach = Quaternion.Euler(0, yawAtApproach, 0) * Vector3.forward;
            var bikeAtApproach = axleAtApproach - headingAtApproach * bike.rearAxleZ;
            float lateral = Vector3.Dot(bikeAtApproach - rider.position, side);
            if (Vector3.Dot(headingAtApproach, rider.Forward) < .85f || lateral is < .95f or > 3.6f ||
                TravelSeconds(bike, progress, approachRunup, approachPace) - approachTime > 2.6f) { Miss(why + "+ap_lateral"); return false; }
            pace = approachPace;
            runup = approachRunup;
            return true;
        }

        static Vector3 PlayerAt(Intent prediction, float speed, Vector3 offset, float time)
        {
            float travel = speed * time;
            float station = prediction.station + travel;
            var along = prediction.entry.At(station);
            if (prediction.guided) return along + offset * Mathf.Clamp01(1 - time / 2.2f);
            if (prediction.kind == Maneuver.Turn)
                return station <= prediction.entry.Length ? along + offset : prediction.exit.At(station - prediction.entry.Length);
            float delay = prediction.provisional ? 2 : 0;
            return Vector3.Lerp(along + offset, prediction.exit.At(prediction.atExit + travel),
                Mathf.SmoothStep(0, 1, Mathf.Clamp01((time - delay) / 1.35f)));
        }

        void Advance(double elapsed)
        {
            var rider = ride.Model;
            var relative = scooter.transform.position - rider.position;
            float ahead = Vector3.Dot(relative, heading);
            float side = Vector3.Dot(relative, CityRoadNetwork.Right(heading)) * intent.side;
            nearestGap = Vector3.Distance(rider.position, scooter.transform.position);

            bool visible = CanSee(mirror.mirrorCamera, scooter.transform.position + Vector3.up, scooter.transform);
            if (visible && firstMirrorAt < 0) firstMirrorAt = elapsed;
            if (visible && mirrorWasVisible) mirrorVisibleSeconds += elapsed - lastVisibilitySample;
            lastVisibilitySample = elapsed;
            mirrorWasVisible = visible;
            mirrorExposed |= visible;
            if (!looked && visible && LookingAt(mirror))
            {
                if (glanceSince < 0) glanceSince = elapsed;
                if (elapsed - glanceSince >= .12)
                {
                    looked = true;
                    ride.Emit("blind_spot_mirror_check", Fields(elapsed) + ";method=head_yaw_8deg_120ms");
                }
            }
            else glanceSince = -1;

            // Count an encounter only when the actual bike reaches the alongside band.
            // The forecast is used to position the bike, never to count it.
            // The pass is counted when the actual bike reaches the alongside band. Whether the
            // mirror showed it long enough is recorded, never used to hold the bike back.
            bool ready = mirrorVisibleSeconds >= MinimumMirrorSeconds && elapsed - preparedAt >= MinimumApproachSeconds;
            if (onset < 0 && Mathf.Abs(ahead) <= 1.7f && side is >= .15f and <= 3.4f && scooter.Speed >= 1.2f)
                Present(elapsed, ready ? "alongside" : "alongside_short_mirror");
            entered |= onset >= 0 && Mathf.Abs(ahead) <= 2.2f && Mathf.Abs(side) <= .95f &&
                Vector3.Dot(rider.position - start, CityRoadNetwork.Right(heading)) * intent.side >= .65f;

            // A stop in the side street or at its junction is ordinary traffic; only a stop on
            // the encounter road ends the attempt. Behind a rider sitting on the passing line
            // there is nothing to wait for.
            if (onset < 0 && scooter.Speed < .8f && (joined || elapsed - preparedAt > 4.5))
            {
                if (stoppedSince < 0) stoppedSince = elapsed;
                if (elapsed - stoppedSince > .85)
                {
                    Finish(elapsed, joined && ahead < 0 && side < .9f ? "rider_on_passing_line" : "overtaker_stopped");
                    return;
                }
            }
            else stoppedSince = -1;

            // Geometry relative to the rider only means something once the bike has reached
            // the encounter road; before that it is still coming out of a side street or corner.
            joined |= Mathf.Repeat(scooter.Progress - startProgress, Mathf.Max(1, scooter.Length)) >= runInMetres - 3;
            if (elapsed - preparedAt > Mathf.Max(11.5f, dueSeconds + 4) || joined && (ahead > 4.3f || side < -3) || nearestGap > 70 ||
                nearestGap > 35 && elapsed - preparedAt > 6)
            {
                string result = contact ? "contact" : onset < 0 ? "did_not_reach_rider" :
                    entered ? "entered_occupied_side" : ahead > 4.3f ? "let_pass" : "separated_without_contact";
                Finish(elapsed, result);
                return;
            }

            var relativeToBike = rider.position - scooter.transform.position;
            float riderAhead = Vector3.Dot(relativeToBike, scooter.transform.forward);
            float riderAlong = Mathf.Max(0, Vector3.Dot(rider.Forward, scooter.transform.forward) * rider.speed);
            // A run-in that lost time at a corner closes harder to keep the planned pass time.
            float closing = closingPace;
            if (onset < 0 && ahead < -2.5f)
            {
                // Aim to be alongside before the rider commits to the turn, not as they do.
                float remaining = Mathf.Max(1.2f, dueSeconds - .5f - (float)(elapsed - preparedAt));
                closing = Mathf.Clamp((-ahead - 2) / remaining, closingPace, MaximumClosing);
            }
            float target = Mathf.Min(MaximumPace, riderAlong + closing);

            // A rider drifting onto the passing line makes a real overtaker swing wider,
            // within the road. The line is widened gradually, never snapped.
            if (onset < 0 && joined && ahead < -1.2f && side < 1.15f && elapsed - lastAdjustAt >= .4)
            {
                lastAdjustAt = elapsed;
                float wanted = scooter.StudyPassOffset + (1.15f - side) * intent.side;
                if (Mathf.Abs(wanted - baseShift) <= 2.3f && scooter.StudyPassFitsRoad(ride.roadNetwork, wanted))
                    scooter.AdjustStudyPass(wanted);
            }

            // Assess the physical passing corridor using the rider's current motion,
            // including a turn that occurs sooner than the navigation hint predicted.
            for (float t = .20f; t <= 1.21f; t += .20f)
            {
                float travel = Mathf.Max(scooter.Speed, target) * t;
                scooter.Sample(scooter.Progress + travel, out var axle, out float yaw, out _);
                var forward = Quaternion.Euler(0, yaw, 0) * Vector3.forward;
                var player = rider.ProjectTravel(Mathf.Max(0, rider.speed) * t);
                var gap = player - (axle - forward * scooter.rearAxleZ);
                if (Mathf.Abs(Vector3.Dot(gap, forward)) > 1.9f ||
                    Mathf.Abs(Vector3.Dot(gap, CityRoadNetwork.Right(forward))) > .91f) continue;
                float room = Mathf.Max(0, riderAhead - 2.3f);
                target = Mathf.Min(target, 5.8f, Mathf.Sqrt(riderAlong * riderAlong + 2 * scooter.braking * room));
                if (room < .5f) target = 0;
                break;
            }
            // The rider has crossed every junction between the scooter and themselves; the
            // run-in follows through them rather than stopping at a line the rider just passed.
            if (onset < 0 && ahead < -2) scooter.StudyClearJunctionsUntil(scooter.Progress - ahead + 30);
            scooter.PaceStudyOvertake(Mathf.Max(0, target));
            if (elapsed >= nextTrace)
            {
                nextTrace = elapsed + .4;
                ride.Emit("blind_spot_trace", FormattableString.Invariant(
                    $"active_s={elapsed:F2};ahead_m={ahead:F2};side_m={side:F2};speed_mps={scooter.Speed:F2};target_mps={target:F2};offset_m={scooter.StudyPassOffset:F2};joined={joined};free_m={traffic.FreeDistance(scooter):F1};rider_mps={rider.speed:F2};rider_yaw_rate={rider.yawRate:F2};mirror_s={mirrorVisibleSeconds:F2};room_m={scooter.TravelRoom:F1};bend_limit_mps={scooter.StudyOvertakePaceLimit(scooter.Progress, 20):F2}"));
            }
        }

        void Present(double elapsed, string method)
        {
            if (onset >= 0) return;
            onset = elapsed;
            mirrorSecondsAtOnset = mirrorVisibleSeconds;
            presented++;
            ride.Emit("blind_spot_onset", Fields(elapsed) +
                FormattableString.Invariant($";evidence={method};gap_m={nearestGap:F2};mirror_exposed={mirrorExposed};mirror_visible_s={mirrorVisibleSeconds:F3};first_mirror_s={firstMirrorAt:F3};approach_s={elapsed - preparedAt:F3};speed_mps={scooter.Speed:F2};rider_mps={ride.Model.speed:F2};x_m={scooter.transform.position.x:F2};z_m={scooter.transform.position.z:F2}"));
        }

        static bool CanSee(Camera camera, Vector3 point, Transform target)
        {
            if (!camera) return false;
            var viewport = camera.WorldToViewportPoint(point);
            if (viewport.z < .1f || viewport.x is < .03f or > .97f || viewport.y is < .03f or > .97f) return false;
            var offset = point - camera.transform.position;
            return !Physics.Raycast(camera.transform.position, offset.normalized, out var hit, offset.magnitude,
                Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore) ||
                target && hit.transform.IsChildOf(target);
        }

        bool LookingAt(RideMirror option)
        {
            var eye = ride.headCamera.transform;
            var forward = ride.Model.Forward;
            float mirrorSide = Vector3.Dot(option.screen.bounds.center - eye.position, CityRoadNetwork.Right(forward));
            float yaw = Vector3.SignedAngle(forward, Vector3.ProjectOnPlane(eye.forward, Vector3.up), Vector3.up);
            return yaw * Mathf.Sign(mirrorSide) >= 8f;
        }

        internal bool Owns(Component actor) => scooter && actor == scooter;

        internal void Contact(CityTrafficVehicle vehicle, double elapsed)
        {
            if (!scooter || vehicle != scooter || contact) return;
            contact = true;
            ride.Emit("blind_spot_contact", Fields(elapsed) + FormattableString.Invariant(
                $";presented={onset >= 0};mirror_visible_s={mirrorVisibleSeconds:F3};speed_mps={scooter.Speed:F2};rider_mps={ride.Model.speed:F2}"));
            Finish(elapsed, "contact");
        }

        internal void Finish(double elapsed, string reason)
        {
            if (!scooter) return;
            bool presentedTarget = onset >= 0;
            var relative = scooter.transform.position - ride.Model.position;
            ride.Emit(presentedTarget ? "blind_spot_end" : "blind_spot_not_presented", Fields(elapsed) +
                $";outcome={reason};mirror_exposed={mirrorExposed};mirror_check={looked};mirror_check_method=head_yaw_proxy;entered_side={entered}" +
                FormattableString.Invariant($";mirror_visible_s={(presentedTarget ? mirrorSecondsAtOnset : mirrorVisibleSeconds):F3};ahead_m={Vector3.Dot(relative, heading):F2};side_m={Vector3.Dot(relative, CityRoadNetwork.Right(heading)) * intent.side:F2};speed_mps={scooter.Speed:F2}"));
            if (!presentedTarget) Miss(reason);
            scooter.EndStudyOvertake();
            scooter = null;
            waitingStatus = presentedTarget ? "等待下一個機會" : "尋找下一個可用位置";
            nextOpportunity = elapsed + (presentedTarget ? 7 + random.NextDouble() * 4 : 1);
        }

        internal void LogSummary() => ride.Emit("blind_spot_summary",
            $"prepared={encounters};presented={presented};{string.Join(";", misses.Select(pair => $"{pair.Key}={pair.Value}"))}");

        void Miss(string reason) => misses[reason] = misses.GetValueOrDefault(reason) + 1;

        string Fields(double elapsed) => FormattableString.Invariant(
            $"kind=BlindSpot;side={(intent.side < 0 ? "left" : "right")};maneuver={intent.kind};source={(intent.guided ? "navigation" : "behavior")};actor={scooter.name};active_s={elapsed:F3}");
    }
}
