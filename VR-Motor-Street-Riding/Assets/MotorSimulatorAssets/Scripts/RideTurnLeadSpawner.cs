using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace AIT.Riding
{
    // Feeds a remote NPC into the rider's surroundings so a same-direction lead
    // exists when the road allows a braking encounter. The actor is always moved
    // to a point hidden from the rider's position (buildings, not head direction)
    // and then drives in on its own baked route: beyond the upcoming turn, or out
    // of a side street ahead of the rider.
    internal sealed class RideTurnLeadSpawner
    {
        internal const float StraightRoadMetres = 40;
        const float MaximumStudyRoadMetres = 65;
        const float FeedStraightMetres = 22;
        const float DartPace = 4.2f, DartLeadSeconds = 2.2f;
        static readonly float[] ExitStations = { 2f, 3.5f, 6.5f, 9.5f, 12.5f, 15.5f };
        static readonly float[] FeedGaps = { 9, 11, 13 };
        static readonly float[] UpstreamSteps = { 8, 11, 14, 18, 22, 27, 33, 40 }, DartUpstreamSteps = { 5, 6.5f, 8, 10, 12.5f, 15, 18, 22, 27, 33, 40 };
        readonly struct Site
        {
            internal readonly CityTrafficVehicle Vehicle;
            internal readonly Vector3 Position, Heading;
            internal readonly float Progress, End, Offset;

            internal Site(CityTrafficVehicle vehicle, Vector3 position, Vector3 heading, float progress, float length, float offset)
                => (Vehicle, Position, Heading, Progress, End, Offset) = (vehicle, position, heading, progress, progress + length, offset);
        }
        readonly RideTestSession ride;
        readonly DistrictTrafficFlow traffic;
        readonly System.Random random;
        readonly RideMirror[] mirrors;
        readonly RidePilotCurbMerge curb;
        readonly HashSet<CityTrafficVehicle> staged = new();
        readonly Dictionary<RideNavigationDecision, Site[]> sites = new();
        readonly Dictionary<RideNavigationDecision, double> feedTried = new();
        readonly Dictionary<string, int> feedMisses = new();
        int feedTraces;
        RideNavigationPlan plan;
        NavigationLine approachLine;
        RideNavigationDecision upcoming;
        CityTrafficVehicle actor;
        double stagedAt, cruiseAt, nextCheck, currentTime;
        bool allowBrake, placedThisTurn, rollingIn, dart, dartHeld;
        float dartStation, dartUpstream;
        int turnsConsidered, hiddenSites, blockedSites, unmatchedSites, firstSite, feeds;
        float corridorEnd, approachStart, cruise, preferredGap;
        // The rider's recent cruising speed, decaying slowly: a rider who has just turned or
        // pulled away from a light is expected to get back to it, not to stay at this speed.
        float riderCruise;
        string approachName;

        internal RideTurnLeadSpawner(RideTestSession ride, DistrictTrafficFlow traffic, System.Random random, RidePilotCurbMerge curb = null)
        {
            this.ride = ride;
            this.traffic = traffic;
            this.random = random;
            this.curb = curb;
            mirrors = ride.GetComponentsInChildren<RideMirror>(true);
        }

        internal string Status => actor ? allowBrake ? "觀察前方安排的車" : "前方有一般前車" : "等待可安排前車的路段";
        internal int PlacedCount => staged.Count;
        internal bool HasCandidate => actor && CanBrake(actor);
        internal CityTrafficVehicle Actor => actor;
        internal string Summary => $"turns_considered={turnsConsidered};staged={PlacedCount};side_street_feeds={feeds};visible_or_near_sites={hiddenSites};occupied_sites={blockedSites};unavailable_sites={unmatchedSites}" +
            string.Concat(feedMisses.Select(pair => $";{pair.Key}={pair.Value}"));

        void FeedMiss(string reason) => feedMisses[reason] = feedMisses.GetValueOrDefault(reason) + 1;
        static float SampleDistance(CityTrafficVehicle car, float progress, Vector3 point)
        {
            car.Sample(progress, out var axle, out _, out _);
            return Vector3.Distance(axle, point);
        }

        // Seconds the rider needs to cover `metres`, pulling away at the configured
        // acceleration up to their recent cruising speed instead of holding the current one.
        float RiderArrival(float metres)
        {
            float now = ride.Model.speed;
            float cap = ride.Settings.maximumSpeedKph / 3.6f;
            float target = Mathf.Clamp(riderCruise, Mathf.Max(now, 4.5f), cap);
            float acceleration = Mathf.Max(.5f, ride.Settings.acceleration);
            float pullAway = (target - now) / acceleration;
            float pullAwayMetres = (now + target) * .5f * pullAway;
            if (metres <= pullAwayMetres)
                return (-now + Mathf.Sqrt(now * now + 2 * acceleration * metres)) / acceleration;
            return pullAway + (metres - pullAwayMetres) / target;
        }

        internal void Step(double elapsed, bool mayPlace, bool needEvents)
        {
            float step = Mathf.Max(0, (float)(elapsed - currentTime));
            riderCruise = Mathf.Max(ride.Model.speed, riderCruise - .2f * step);
            currentTime = elapsed;
            var navigation = ride.Navigation;
            if (actor)
            {
                if (plan != navigation.Selected) ReleasePace("replanned");
                else if (corridorEnd - actor.Progress < EventRunout(actor)) ReleasePace("clear_road_used");
                else if (elapsed - stagedAt >= (allowBrake ? dart ? 30 : 20 : 5)) ReleasePace("encounter_expired");
                else if (rollingIn && (NearExit(navigation.Selected) || elapsed >= cruiseAt))
                {
                    actor.SetStudyCruise(cruise);
                    rollingIn = false;
                }
                else if (dart)
                {
                    // A held dart goes when the rider, at this moment's speed, will be just able to
                    // stop short of the junction as the car shows at its mouth. No timing guess.
                    if (dartHeld)
                    {
                        float v = ride.Model.speed;
                        float riderGap = dartStation - navigation.RouteProgress(ride.Model.position);
                        float stop = v * PlanarScooterModel.StudyReactionSeconds + v * v / (2 * Mathf.Max(.5f, ride.Settings.brakingDeceleration)) + 3f;
                        float show = Mathf.Max(.5f, (dartUpstream - 3) / DartPace + .7f);
                        if (riderGap < 4 || riderGap < v * show + stop - 3) ReleasePace(FormattableString.Invariant($"dart_rider_too_fast;gap_m={riderGap:F1};rider_mps={v:F2}"));
                        else if (v >= 2.5f && riderGap <= v * show + stop + 2)
                        {
                            dartHeld = false;
                            actor.SetStudyCruise(DartPace);
                            ride.Emit("hazard_dart_go", FormattableString.Invariant($"junction={approachName};actor={actor.name};gap_m={riderGap:F1};stop_m={stop:F1};rider_mps={v:F2};show_s={show:F2}"));
                        }
                    }
                    else actor.SetStudyCruise(DartPace);
                }
                else if (allowBrake && !rollingIn)
                {
                    // Pace the lead to the rider. A rider coming out of the corner well behind the
                    // lead could only close at 1.35 m/s and ran out of straight; the lead now holds
                    // back while the gap is long and resumes once the rider is near the brake window.
                    // Only while the rider is actually closing: a rider who has settled behind
                    // the lead would otherwise slow with it and the pair would crawl together.
                    float riderSpeed = ride.Model.speed;
                    float gap = riderSpeed > actor.Speed + .8f ? ApproachGap() : float.NaN;
                    float holdBack = float.IsNaN(gap) ? 0 : Mathf.Clamp((gap - preferredGap - 2) * .4f, 0, 3);
                    actor.SetStudyCruise(Mathf.Max(holdBack > 0 ? 3f : 4.5f, riderSpeed - 1.35f - holdBack));
                }
            }
            if (!mayPlace || actor || elapsed < nextCheck) return;
            nextCheck = elapsed + .13;
            if (!navigation.TryGetUpcomingTurn(ride.Model.position, out var turn, out float metres) || metres > 27)
            {
                TryFeedFromSideStreet(navigation, elapsed, needEvents);
                return;
            }
            if (turn != upcoming)
            {
                if (plan != navigation.Selected) sites.Clear();
                plan = navigation.Selected;
                upcoming = turn;
                turnsConsidered++;
                allowBrake = needEvents || random.NextDouble() < .65;
                placedThisTurn = false;
                cruise = Mathf.Max(4.5f, ride.Model.speed - 1.35f);
                preferredGap = (curb == null ? 12 : 8.5f) + (float)random.NextDouble() * 2;
                if (!sites.TryGetValue(turn, out var prepared))
                {
                    float minimum = curb == null ? StraightRoadMetres : MixedStraightMinimum;
                    prepared = FindSites(plan, turn, traffic.StudyLeadsAt, minimum).ToArray();
                    sites.Add(turn, prepared);
                    if (prepared.Length == 0) unmatchedSites++;
                }
                firstSite = prepared.Length == 0 ? 0 : random.Next(prepared.Length);
            }
            if (placedThisTurn || ride.Model.speed < 1.6f)
            {
                TryFeedFromSideStreet(navigation, elapsed, needEvents);
                return;
            }

            var choices = sites[turn];
            float turnTime = Mathf.Max(0, metres + turn.outgoingStart - turn.distance) / Mathf.Max(3.8f, ride.Model.speed * .9f);
            float rollIn = Mathf.Clamp(turnTime - (curb == null ? 1.4f : .85f), 0, 4.5f);
            float initialSpeed = rollIn <= .2f ? cruise : curb == null ? 1.6f : 2.45f;
            float leadTravel = initialSpeed * rollIn + cruise * (turnTime - rollIn);
            Site chosen = default;
            float best = float.PositiveInfinity;
            for (int i = 0; i < choices.Length; i++)
            {
                var site = choices[(firstSite + i) % choices.Length];
                var candidate = site.Vehicle;
                float expectedGap = site.Offset + leadTravel;
                float score = Mathf.Abs(expectedGap - preferredGap);
                float runoutSeconds = curb == null ? RidePilotLeadBrake.ObservationTime + 1.5f : 2.25f;
                if (expectedGap > (curb == null ? 17 : 13.5f) || score >= best ||
                    site.End - site.Progress < leadTravel + cruise * runoutSeconds) continue;
                if (curb?.Reserves(plan, turn.outgoingStart + site.Offset - 2,
                    turn.outgoingStart + site.Offset + leadTravel + cruise * runoutSeconds) == true) continue;
                if (!candidate.CanStage || staged.Contains(candidate) ||
                    (candidate.transform.position - ride.Model.position).sqrMagnitude < 32 * 32) continue;
                if ((site.Position - ride.Model.position).sqrMagnitude < 12 * 12 || !Hidden(candidate, site.Position, site.Heading) ||
                    !Hidden(candidate, candidate.transform.position, candidate.transform.forward))
                {
                    hiddenSites++;
                    continue;
                }
                if (!traffic.StudySpawnClear(candidate, site.Progress, initialSpeed)) { blockedSites++; continue; }

                chosen = site;
                best = score;
            }
            if (!chosen.Vehicle)
            {
                TryFeedFromSideStreet(navigation, elapsed, needEvents);
                return;
            }
            actor = chosen.Vehicle;
            actor.StageForStudy(chosen.Progress, initialSpeed);
            Physics.SyncTransforms();
            corridorEnd = chosen.End;
            approachLine = plan.Line;
            approachStart = turn.outgoingStart;
            approachName = turn.junction;
            staged.Add(actor);
            stagedAt = elapsed;
            rollingIn = rollIn > .2f || curb != null;
            dart = false;
            dartHeld = false;
            cruiseAt = elapsed + rollIn;
            placedThisTurn = true;
            Emit(turn.junction, "beyond_turn", actor, chosen.Position, elapsed,
                FormattableString.Invariant($"exit={turn.exits[turn.expectedExit].road};straight_m={chosen.End - chosen.Progress + chosen.Offset:F1};clear_ahead_m={chosen.End - chosen.Progress:F1};pace_mps={cruise:F2};roll_in_s={rollIn:F2};predicted_exit_m={chosen.Offset + leadTravel:F1}"));
        }

        // A lead that is not yet on the rider's road: an NPC whose own route enters the
        // road at a junction ahead, placed back in the side street where the rider cannot
        // see it, timed to come out a short gap ahead of the rider.
        void TryFeedFromSideStreet(RideNavigationTrial navigation, double elapsed, bool needEvents)
        {
            var rider = ride.Model;
            var route = navigation.EventPlan;
            if (!needEvents || route == null || rider.speed < 4.5f || Mathf.Abs(rider.yawRate) > .25f || ride.CurrentInput.brake > .18f) return;
            var line = route.Line;
            float from = navigation.RouteProgress(rider.position);
            if (from < 1 || (line.At(from) - rider.position).sqrMagnitude > 2.4f * 2.4f) return;
            float pace = Mathf.Max(4.5f, rider.speed - 1.35f);
            foreach (var decision in route.Decisions)
            {
                float ahead = decision.outgoingStart - from;
                if (decision.turn != 0 || ahead < 10 || ahead > 75) continue;
                if (feedTried.TryGetValue(decision, out double tried) && elapsed - tried < 2.5) continue;
                feedTried[decision] = elapsed;
                FeedMiss("feed_junctions");
                float station = decision.outgoingStart + 2.5f;
                // A dart is timed on the rider keeping pace: no turn of the rider's own between
                // here and the junction, nor within 18 m beyond it, where any rider slows down.
                bool straightRun = true;
                foreach (var other in route.Decisions)
                    if (other != decision && other.turn != 0 && other.distance > from - 2 && other.distance < decision.outgoingStart + 18) straightRun = false;
                if (station + 8 > line.Length || curb?.Reserves(route, station - 4, station + FeedStraightMetres) == true)
                {
                    FeedMiss("feed_road_short_or_reserved");
                    continue;
                }
                var point = line.At(station);
                var forward = (line.At(station + 1) - point).normalized;
                float riderArrival = RiderArrival(station - from);
                int candidates = 0;
                foreach (var car in traffic.StudyLeadsAt(point))
                {
                    if (!car || staged.Contains(car) || !(car.CanStage || car.CanStageParked) ||
                        car.gameObject.activeSelf && (car.transform.position - rider.position).sqrMagnitude < 30 * 30 ||
                        !car.FindStudyProgress(point, forward, out float progress)) continue;
                    candidates++;
                    if (car.gameObject.activeSelf && !Hidden(car, car.transform.position, car.transform.forward)) { FeedMiss("feed_car_in_view"); continue; }
                    float clear = car.StudyRoadLength(progress, line, station, Mathf.Min(MaximumStudyRoadMetres, line.Length - station));
                    // A dart: the car comes out of the side street right in front of the rider,
                    // about 2.4 s ahead at the rider's speed, slowly, as out of an alley. It needs no
                    // straight beyond the junction, so short blocks get an event too; on longer
                    // blocks it is drawn one time in three.
                    bool dartHere = straightRun && clear >= 4 && riderArrival <= 11f && !car.StudySignalledAt(progress - 10) && (clear < FeedStraightMetres || random.Next(3) == 0);
                    if (clear < FeedStraightMetres && !dartHere)
                    {
                        FeedMiss("feed_clear_short"); FeedMiss(clear < 6 ? "feed_clear_lt6" : clear < 12 ? "feed_clear_6_12" : "feed_clear_12_22");
                        if (feedTraces++ < 12)
                        {
                            car.Sample(progress + Mathf.Max(0, clear) + 2, out var axleAt, out float yawAt, out _);
                            var lineHeading = (line.At(station + clear + 3) - line.At(station + clear + 1)).normalized;
                            ride.Emit("feed_trace", FormattableString.Invariant($"junction={decision.junction};car={car.name};clear_m={clear:F1};next_stop_m={car.StudyNextStop(progress):F1};offset_m={Vector3.Distance(axleAt, line.At(station + clear + 2)):F2};heading_dot={Vector3.Dot(Quaternion.Euler(0, yawAt, 0) * Vector3.forward, lineHeading):F3};line_left_m={line.Length - station:F0};point_vs_line_m={Vector3.Distance(point, line.At(station)):F2};point_vs_sample_m={SampleDistance(car, progress, point):F2};progress_m={progress:F1};car_len_m={car.Length:F0}"));
                        }
                        continue;
                    }
                    // A short straight leaves little road for the rider to close onto the lead, so the
                    // gap is drawn from the small end there.
                    float gap = dartHere ? 1.5f : FeedGaps[random.Next(clear >= 40 ? FeedGaps.Length : clear >= 30 ? 2 : 1)];
                    float feedPace = dartHere ? DartPace : pace;
                    float arrivalTarget = dartHere ? riderArrival - DartLeadSeconds : riderArrival;
                    float earliest = dartHere ? -.6f : clear >= 40 ? -1.6f : -.9f;
                    float latest = dartHere ? .5f : .35f;
                    // The car should be `gap` metres past the junction exit when the rider gets there.
                    // Its approach is timed with the corner it has to take, not at its cruise pace.
                    float bestError = float.PositiveInfinity;
                    float chosenUpstream = -1;
                    int timed = 0;
                    Vector3 chosenPoint = default;
                    foreach (float upstream in dartHere ? DartUpstreamSteps : UpstreamSteps)
                    {
                        float start = progress - upstream;
                        // A dart is not timed: it is held in the side street and released on the rider's distance,
                        // so the nearest hidden pose at least 8 m up the street is taken.
                        if (dartHere && upstream < 8) continue;
                        float late = dartHere ? 0 : car.StudyTravelSeconds(start, upstream + gap, feedPace) - arrivalTarget;
                        float error = dartHere ? upstream : Mathf.Abs(late);
                        // Coming out early only widens the gap; a long straight leaves room to close it.
                        if (error >= bestError || !dartHere && (late < earliest || late > latest)) continue;
                        timed++;
                        car.Sample(start, out var axle, out float yaw, out _);
                        var heading = Quaternion.Euler(0, yaw, 0) * Vector3.forward;
                        var pose = axle - heading * car.rearAxleZ;
                        // Still in the side street: off the rider's road, hidden from the rider, and a clean start.
                        float near = line.Nearest(pose, Mathf.Max(0, from - 10), station + 5);
                        if ((line.At(near) - pose).sqrMagnitude < 5.5f * 5.5f) { if (dartHere) FeedMiss("dart_near_line"); continue; }
                        if (!Hidden(car, pose, heading)) { if (dartHere) FeedMiss("dart_visible"); continue; }
                        if (!car.StudyCanApproach(start, upstream + 4)) { if (dartHere) FeedMiss("dart_approach"); continue; }
                        if (!traffic.StudySpawnClear(car, start, feedPace)) { if (dartHere) FeedMiss("dart_spawn"); continue; }
                        bestError = error;
                        chosenUpstream = upstream;
                        chosenPoint = pose;
                    }
                    if (chosenUpstream < 0) { FeedMiss(timed == 0 ? dartHere ? "dart_no_timing" : "feed_no_timing" : "feed_no_hidden_start"); continue; }
                    actor = car;
                    plan = route;
                    approachLine = line;
                    approachStart = station - 3;
                    approachName = decision.junction;
                    corridorEnd = progress + clear;
                    allowBrake = true;
                    rollingIn = false;
                    dart = dartHere;
                    dartHeld = dartHere;
                    dartStation = station;
                    dartUpstream = chosenUpstream;
                    cruise = feedPace;
                    stagedAt = elapsed;
                    staged.Add(car);
                    feeds++;
                    if (!car.gameObject.activeSelf) { car.gameObject.SetActive(true); Physics.SyncTransforms(); }
                    car.StageForStudy(progress - chosenUpstream, dartHere ? 0 : feedPace);
                    Physics.SyncTransforms();
                    Emit(decision.junction, dartHere ? "side_street_dart" : "side_street_feed", car, chosenPoint, elapsed,
                        FormattableString.Invariant($"clear_ahead_m={clear:F1};pace_mps={feedPace:F2};gap_m={gap:F1};upstream_m={chosenUpstream:F1};rider_arrival_s={riderArrival:F2}"));
                    return;
                }
                if (candidates == 0) FeedMiss("feed_no_car_route");
            }
        }

        void Emit(string junction, string source, CityTrafficVehicle car, Vector3 point, double elapsed, string extra)
        {
            var rider = ride.Model;
            var offset = point - rider.position;
            float bearing = Vector3.SignedAngle(rider.Forward, offset, Vector3.up);
            float headYaw = ride.headCamera
                ? Vector3.SignedAngle(rider.Forward, Vector3.ProjectOnPlane(ride.headCamera.transform.forward, Vector3.up), Vector3.up) : 0;
            ride.Emit("hazard_lead_staged", FormattableString.Invariant(
                $"junction={junction};source={source};actor={car.name};brake_candidate={allowBrake};active_s={elapsed:F3};{extra};distance_m={offset.magnitude:F1};bearing_deg={bearing:F0};head_yaw_deg={headYaw:F0};hidden_check=geometry;x_m={point.x:F2};z_m={point.z:F2}"));
        }

        internal static bool HasStudySite(RideNavigationPlan plan, RideNavigationDecision turn, CityTrafficVehicle[] vehicles,
            float minimum = StraightRoadMetres)
        {
            using var matches = FindSites(plan, turn, _ => vehicles, minimum).GetEnumerator();
            return matches.MoveNext();
        }

        internal const float MixedStraightMinimum = 14;

        internal static bool HasMixedStudySite(RideNavigationPlan plan, DistrictTrafficFlow traffic)
        {
            foreach (var turn in plan.Decisions)
                if (turn.turn != 0 && FindSites(plan, turn, traffic.StudyLeadsAt, MixedStraightMinimum).Any()) return true;
            return false;
        }

        static IEnumerable<Site> FindSites(RideNavigationPlan plan, RideNavigationDecision turn,
            Func<Vector3, IEnumerable<CityTrafficVehicle>> findVehicles,
            float minimum = StraightRoadMetres)
        {
            var line = plan.Line;
            float start = turn.outgoingStart;
            float maximum = Mathf.Min(line.Length - start, MaximumStudyRoadMetres);
            if (maximum < minimum) yield break;
            Vector3 forward = (line.At(start + 2) - line.At(start)).normalized;
            for (float distance = 2; distance <= maximum; distance += 2)
            {
                Vector3 heading = (line.At(start + distance) - line.At(start + distance - 2)).normalized;
                if (Vector3.Dot(forward, heading) < .97f) maximum = distance - 2;
            }
            if (maximum < minimum) yield break;
            foreach (float offset in ExitStations)
            {
                float station = start + offset;
                Vector3 point = line.At(station);
                Vector3 heading = (line.At(station + 1) - point).normalized;
                foreach (var candidate in findVehicles(point))
                {
                    if (!candidate || !candidate.FindStudyProgress(point, heading, out float progress)) continue;
                    float length = candidate.StudyRoadLength(progress - offset, line, start, maximum);
                    if (length >= minimum) yield return new Site(candidate, point, heading, progress, length - offset, offset);
                }
            }
        }

        internal bool CanBrake(CityTrafficVehicle vehicle) => actor == vehicle && allowBrake &&
            plan == ride.Navigation.Selected && currentTime - stagedAt >= 1.2 &&
            corridorEnd - vehicle.Progress >= EventRunout(vehicle);

        internal bool WasStaged(CityTrafficVehicle vehicle) => staged.Contains(vehicle);
        internal bool IsDart(CityTrafficVehicle vehicle) => dart && actor == vehicle;

        // Metres from the rider to the lead's tail along the approach, NaN when the rider is
        // not yet on it (still in the turn or on another road).
        float ApproachGap()
        {
            var rider = ride.Model.position;
            float start = Mathf.Max(0, approachStart);
            float end = Mathf.Min(approachLine.Length, start + MaximumStudyRoadMetres);
            float station = approachLine.Nearest(rider, start, end);
            if (station < start + .25f || (approachLine.At(station) - rider).sqrMagnitude > 2.6f * 2.6f) return float.NaN;
            var box = actor.GetComponent<BoxCollider>();
            var tail = box ? box.transform.TransformPoint(box.center - Vector3.forward * (box.size.z * .5f))
                : actor.transform.position + actor.transform.forward * actor.rearAxleZ;
            float ahead = approachLine.Nearest(tail, station, end);
            return ahead - station;
        }

        internal bool RiderSharesApproach(Vector3 rider, Vector3 rear)
        {
            float start = Mathf.Max(0, approachStart);
            float end = Mathf.Min(approachLine.Length, start + MaximumStudyRoadMetres);
            float station = approachLine.Nearest(rider, start, end);
            float ahead = approachLine.Nearest(rear, station, end);
            return station >= start + .25f && ahead > station &&
                (approachLine.At(station) - rider).sqrMagnitude < 2.1f * 2.1f &&
                (approachLine.At(ahead) - rear).sqrMagnitude < 2.1f * 2.1f;
        }

        bool NearExit(RideNavigationPlan current)
        {
            float start = Mathf.Max(0, upcoming.outgoingStart - 18);
            float end = Mathf.Min(current.Length, upcoming.outgoingStart + 3);
            return current.Line.Nearest(ride.Model.position, start, end) >= upcoming.outgoingStart - 6;
        }

        float EventRunout(CityTrafficVehicle vehicle) => dart && vehicle == actor ? 3 : curb == null
            ? Mathf.Max(12, vehicle.Speed * RidePilotLeadBrake.ObservationTime + 1)
            : Mathf.Max(8, vehicle.Speed * 1.45f + 2);

        internal void ReleasePace(string reason)
        {
            if (actor)
            {
                actor.ClearStudyCruise();
                ride.Emit("hazard_staged_lead_release", FormattableString.Invariant(
                    $"junction={approachName};actor={actor.name};reason={reason};clear_ahead_m={corridorEnd - actor.Progress:F1};lead_mps={actor.Speed:F2}"));
            }
            actor = null;
        }

        bool Hidden(CityTrafficVehicle vehicle, Vector3 point, Vector3 heading)
        {
            var box = vehicle.GetComponent<BoxCollider>();
            float halfWidth = box ? box.size.x * .5f : .5f, halfLength = box ? box.size.z * .5f : 1.2f;
            return RideStudyVisibility.Hidden(ride, traffic.walking ? traffic.walking.map : null, mirrors, point, heading, halfWidth, halfLength);
        }
    }
}
