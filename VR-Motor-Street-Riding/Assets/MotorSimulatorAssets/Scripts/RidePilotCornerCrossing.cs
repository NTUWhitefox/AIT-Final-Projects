using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace AIT.Riding
{
    internal sealed class RidePilotCornerCrossing
    {
        enum CrossingForecast { Clear, OutsideApproach, TooLateToBrake, Timing, ClosePass, Calibrated }
        const float ContactRadius = RideTestSession.VehicleCollisionRadius + RideTestSession.ContactLookAhead + .26f;
        const float ClosePassRadius = ContactRadius + .65f;
        readonly RideTestSession ride;
        readonly DistrictTrafficFlow traffic;
        readonly HashSet<int> used = new();
        readonly Dictionary<RideHazardSite, float> straightSites = new();
        RideNavigationPlan selectedPlan;
        RideHazardActor actor;
        readonly RideMirror[] mirrors;
        RideHazardSite site;
        NavigationLine path;
        float station, speed, targetSpeed, crossingEnd, previousBrake, previousSteer;
        double lastScan, onset, blockedAt, paceAt, revealWait, forecastAt, recoveryAt;
        static readonly float[] HiddenPaces = { 0, -.35f, .35f, -.65f, .65f };
        bool measured, brakeSeen, steerSeen, entered, recovering;
        bool rollingRoute;
        // Distance-triggered crossing: the walker stands hidden at the corner and steps out when
        // the rider, at the speed they have right then, is just able to stop short of it.
        bool waiting, reactive;
        float laneEntry;
        double waitSince;
        int withdrawn;
        int run, screened, occluded, matched, occupied, noRefuge, abandoned, escaped, closePasses;
        readonly Dictionary<CrossingForecast, int> launchForecasts = new();

        internal RidePilotCornerCrossing(RideTestSession ride, DistrictTrafficFlow traffic)
        {
            this.ride = ride;
            this.traffic = traffic;
            actor = traffic.cornerPedestrian;
            mirrors = ride.GetComponentsInChildren<RideMirror>(true);
        }

        internal int SiteCount { get; private set; }
        internal int Presented { get; private set; }
        internal int Calibrated { get; private set; }
        internal bool Busy => site != null;
        internal bool HasTarget => Busy && onset >= 0 && !measured;
        internal Vector3 TargetPosition => actor.transform.position + Vector3.up * 1.9f;
        internal string Status { get; private set; } = "尋找遮蔽處及車流空檔";

        internal void Start(int runId, RideNavigationPlan plan, bool rolling = false)
        {
            run = runId;
            rollingRoute = rolling;
            PrepareSites(plan);
        }

        internal static int RouteSiteCount(DistrictTrafficFlow traffic, RideNavigationPlan plan, bool firstOnly = false, bool rolling = false)
        {
            var groups = new HashSet<int>();
            foreach (var site in traffic.cornerCrossings)
            {
                if (groups.Contains(site.roadsideGroup)) continue;
                float at = plan.FindDirectedStation(site.conflict, site.approach, 2.2f);
                if (at < 20 || at > plan.Length - 20 || !StraightApproach(plan, site, at, rolling)) continue;
                if (firstOnly) return 1;
                groups.Add(site.roadsideGroup);
            }
            return groups.Count;
        }

        internal bool HasOpportunityAhead(RideNavigationPlan plan, float station)
        {
            if (plan == null || selectedPlan != plan || Busy) return false;
            foreach (var candidate in straightSites)
                if (candidate.Value >= station - 2 && candidate.Value <= station + 42 &&
                    !used.Contains(candidate.Key.roadsideGroup)) return true;
            return false;
        }

        void PrepareSites(RideNavigationPlan plan)
        {
            selectedPlan = plan;
            straightSites.Clear();
            var groups = new HashSet<int>();
            foreach (var candidate in traffic.cornerCrossings)
            {
                float at = plan?.FindDirectedStation(candidate.conflict, candidate.approach, 2.2f) ?? 0;
                if (at < 0 || plan != null && !StraightApproach(plan, candidate, at, rollingRoute)) continue;
                straightSites.Add(candidate, at);
                groups.Add(candidate.roadsideGroup);
            }
            SiteCount = groups.Count;
        }

        // A site needs the rider heading straight at it. A rolling route turns every 50-60 m,
        // so there it asks for a shorter straight run-up: 2 s at riding speed, not 4.
        static bool StraightApproach(RideNavigationPlan plan, RideHazardSite candidate, float at, bool rolling)
        {
            float before = rolling ? 18 : 25, after = rolling ? 8 : 12;
            foreach (var turn in plan.Decisions)
                if (turn.turn != 0 && turn.distance >= at - before && turn.distance <= at + after) return false;
            var line = plan.Line;
            for (float d = rolling ? -12 : -24; d < (rolling ? 8 : 12); d += 4)
            {
                var tangent = line.At(at + d + 4) - line.At(at + d);
                if (tangent.sqrMagnitude > .1f && Vector3.Dot(tangent.normalized, candidate.approach) < .9848f) return false;
            }
            return true;
        }

        internal void Step(double elapsed, bool allowStart)
        {
            var plan = ride.Navigation && ride.Navigation.PhoneGuidanceActive ? ride.Navigation.Selected : null;
            if (plan != selectedPlan) PrepareSites(plan);
            if (Busy) { Advance(elapsed); return; }
            if (actor.gameObject.activeSelf)
            {
                if ((actor.transform.position - ride.Model.position).sqrMagnitude < 27 * 27) return;
                actor.gameObject.SetActive(false);
            }
            if (!allowStart || elapsed < lastScan + .10 || ride.Model.speed < 3 || ride.CurrentInput.brake > .18f) return;
            lastScan = elapsed;
            // Right after a corner the rider's line and speed are still settling and every forecast
            // made there has been wrong by a metre or more; on a rolling route wait until the
            // rider is 14 m past the turn before a walker may step out.
            if (rollingRoute && selectedPlan != null && ride.Navigation)
            {
                float at = ride.Navigation.RouteProgress(ride.Model.position);
                foreach (var turn in selectedPlan.Decisions)
                    if (turn.turn != 0 && at >= turn.distance - 4 && at <= turn.outgoingStart + 6) return;
            }
            var forward = Quaternion.Euler(0, ride.Model.yaw, 0) * Vector3.forward;
            foreach (var candidate in straightSites.Keys)
            {
                if (used.Contains(candidate.roadsideGroup)) continue;
                var delta = candidate.conflict - ride.Model.position;
                float gap = Vector3.Dot(delta, candidate.approach);
                if (gap < 10 || gap > 55 || Vector3.Dot(forward, candidate.approach) < .85f ||
                    rollingRoute && Mathf.Abs(ride.Model.yawRate) > .15f ||
                    Mathf.Abs(Vector3.Dot(delta, CityRoadNetwork.Right(candidate.approach))) > 2.45f) continue;
                screened++;
                if (!FindWaitingPose(candidate, out float initial, out var actualPath, out float across))
                    continue;
                site = candidate;
                path = actualPath;
                crossingEnd = across;
                used.Add(candidate.roadsideGroup);
                speed = targetSpeed = 0;
                actor.Place(path.At(initial), Facing(initial), 0);
                actor.gameObject.SetActive(true);
                station = initial;
                laneEntry = LaneEntryStation(candidate, path, initial);
                waiting = true;
                reactive = false;
                waitSince = elapsed;
                onset = blockedAt = revealWait = -1;
                paceAt = elapsed + .18;
                forecastAt = elapsed + .23;
                recoveryAt = elapsed;
                measured = brakeSeen = steerSeen = entered = recovering = false;
                Status = $"{site.id} · 轉角後等待";
                ride.Emit("corner_placed", FormattableString.Invariant($"{Fields(elapsed)};gap_m={gap:F1};walk_m={laneEntry - initial:F1}"));
                return;
            }
        }

        // The hidden pose nearest the corner with a clear crossing path and a refuge beyond it.
        bool FindWaitingPose(RideHazardSite candidate, out float initial, out NavigationLine actualPath, out float across)
        {
            initial = across = 0;
            actualPath = null;
            var route = new NavigationLine(candidate.path);
            float approachLength = Vector3.Distance(candidate.path[0], candidate.path[1]);
            int attempts = 0;
            for (float at = Mathf.Max(0, approachLength - 1.5f); at >= -.01f; at -= .55f)
            {
                if (!CanHide(candidate, route.At(at))) continue;
                occluded++;
                if (!FindRefuge(candidate, 2.8f, at, out var refuge, out float crossing, out bool hasRefuge))
                {
                    if (!hasRefuge) { noRefuge++; return false; }
                    occupied++;
                    if (++attempts >= 4) return false;
                    continue;
                }
                var launchPath = new[] { refuge.At(at), refuge.At(at + 2), refuge.At(at + 4) };
                if (!traffic.HazardEntryClear(actor, launchPath, Vector3.zero, 1.7f, ride.Model.position, candidate.conflict))
                {
                    occupied++;
                    if (++attempts >= 4) return false;
                    continue;
                }
                (initial, actualPath, across) = (at, refuge, crossing);
                return true;
            }
            return false;
        }

        // Station along the walker's path where it reaches the edge of the rider's lane.
        static float LaneEntryStation(RideHazardSite candidate, NavigationLine walk, float from)
        {
            var right = CityRoadNetwork.Right(candidate.approach);
            for (float s = from; s <= walk.Length; s += .25f)
                if (Mathf.Abs(Vector3.Dot(walk.At(s) - candidate.conflict, right)) <= candidate.halfLane + .25f) return s;
            return walk.Length;
        }

        // Waiting at the corner: step out when the rider, at this moment's speed, can just stop
        // short of the lane after a 0.7 s reaction, and pace the walk so it is in the lane when
        // an unbraked rider would arrive. No guess about what the rider does next is needed.
        void StepWaiting(double elapsed)
        {
            var rider = ride.Model;
            float v = rider.speed;
            var delta = site.conflict - rider.position;
            float gap = Vector3.Dot(delta, site.approach);
            bool aligned = Vector3.Dot(rider.Forward, site.approach) >= .85f &&
                Mathf.Abs(Vector3.Dot(delta, CityRoadNetwork.Right(site.approach))) <= 2.6f;
            if (gap < 3) { Withdraw(elapsed, "rider_passed"); return; }
            if (!aligned && gap < 16) { Withdraw(elapsed, "rider_off_line"); return; }
            if (elapsed - waitSince > 14) { Withdraw(elapsed, "wait_expired"); return; }
            if (!traffic.CornerStepClear(actor, actor.transform.position, actor.transform.position, false))
            {
                Withdraw(elapsed, "background_interrupted");
                return;
            }
            if (v < 2.5f) return;
            float stop = v * PlanarScooterModel.StudyReactionSeconds +
                v * v / (2 * Mathf.Max(.5f, ride.Settings.brakingDeceleration)) + ContactRadius + 1.0f;
            if (gap > stop + 2.5f) return;
            if (gap < stop - .6f) { Withdraw(elapsed, FormattableString.Invariant($"rider_too_fast;gap_m={gap:F1};stop_m={stop:F1};rider_mps={v:F2}")); return; }
            float walk = Mathf.Max(.5f, laneEntry - station);
            float arrive = gap / v;
            float pace = Mathf.Clamp(walk / Mathf.Max(.4f, arrive - .35f), 1.8f, 3.6f);
            if (!traffic.CornerTrafficClear(path, pace, crossingEnd, station)) { Withdraw(elapsed, "traffic_gap_closed"); return; }
            waiting = false;
            reactive = true;
            speed = targetSpeed = pace;
            Status = $"{site.id} · 行人起步";
            ride.Emit("corner_departure", FormattableString.Invariant($"{Fields(elapsed)};gap_m={gap:F1};stop_m={stop:F1};rider_mps={v:F2};pace_mps={pace:F2};walk_m={walk:F1}"));
        }

        void Withdraw(double elapsed, string reason)
        {
            withdrawn++;
            ride.Emit("corner_cancelled", Fields(elapsed) + $";reason={reason}");
            actor.gameObject.SetActive(false);
            waiting = false;
            site = null;
        }

        bool FindLaunch(RideHazardSite candidate, out float initial, out float pace, out NavigationLine actualPath, out float across)
        {
            initial = pace = across = 0;
            actualPath = null;
            var route = new NavigationLine(candidate.path);
            float approachLength = Vector3.Distance(candidate.path[0], candidate.path[1]);
            int matchedAttempts = 0;
            for (float at = Mathf.Max(0, approachLength - 1.5f); at >= -.01f; at -= .55f)
            {
                if (!CanHide(candidate, route.At(at))) continue;
                occluded++;
                float previousPace = 0;
                foreach (float adjustment in HiddenPaces)
                {
                    float trial = Mathf.Clamp(candidate.speed + adjustment, 2.2f, 3.4f);
                    if (Mathf.Approximately(trial, previousPace)) continue;
                    previousPace = trial;
                    var launchForecast = Forecast(candidate, route, trial, at, true, out _);
                    launchForecasts[launchForecast] = launchForecasts.GetValueOrDefault(launchForecast) + 1;
                    if (launchForecast != CrossingForecast.Calibrated) continue;
                    matched++;
                    if (!FindRefuge(candidate, trial, at, out var refuge, out float crossing, out bool hasRefuge))
                    {
                        if (!hasRefuge) { noRefuge++; return false; }
                        occupied++;
                        if (++matchedAttempts >= 5) return false;
                        continue;
                    }
                    var launchPath = new[] { refuge.At(at), refuge.At(at + 2), refuge.At(at + 4) };
                    if (!traffic.HazardEntryClear(actor, launchPath, Vector3.zero, trial * .6f, ride.Model.position, candidate.conflict))
                    {
                        occupied++;
                        if (++matchedAttempts >= 5) return false;
                        continue;
                    }
                    (initial, pace, actualPath, across) = (at, trial, refuge, crossing);
                    return true;
                }
            }
            return false;
        }

        void Advance(double elapsed)
        {
            if (path == null)
            {
                if (elapsed >= recoveryAt) SeekRefuge(elapsed);
                return;
            }
            if (waiting) { StepWaiting(elapsed); return; }
            bool screened = HiddenByStreet(site, ride.Model.position, actor.transform.position);
            if (!reactive && !recovering && onset < 0 && !measured && screened && elapsed >= paceAt)
            {
                paceAt = elapsed + .16;
                foreach (float adjustment in HiddenPaces)
                {
                    float pace = Mathf.Clamp(speed + adjustment, 2.2f, 3.4f);
                    if (Forecast(site, path, pace, station, true, out _) != CrossingForecast.Calibrated ||
                        !traffic.CornerTrafficClear(path, pace, crossingEnd, station)) continue;
                    targetSpeed = pace;
                    break;
                }
            }
            if (!recovering && onset < 0 && elapsed >= forecastAt)
            {
                forecastAt = elapsed + .24;
                if (!traffic.CornerTrafficClear(path, Mathf.Min(speed, targetSpeed), crossingEnd, station))
                {
                    Abandon(elapsed, "traffic_gap_closed");
                    return;
                }
            }
            speed = Mathf.MoveTowards(speed, !recovering && station >= crossingEnd ? 1.35f : targetSpeed, 1.7f * Time.fixedDeltaTime);
            float next = Mathf.Min(path.Length, station + speed * Time.fixedDeltaTime);
            var point = path.At(next);
            var rotation = Facing(next);
            if (!traffic.CornerStepClear(actor, actor.transform.position, point, recovering))
            {
                actor.Place(actor.transform.position, actor.transform.rotation, 0);
                if (blockedAt < 0) blockedAt = elapsed;
                if (elapsed - blockedAt > .16 && elapsed >= recoveryAt)
                {
                    if (recovering) SeekRefuge(elapsed);
                    else Abandon(elapsed, "background_interrupted");
                }
                return;
            }
            blockedAt = -1;
            bool visible = !HiddenByStreet(site, ride.Model.position, point);
            if (!recovering && visible && onset < 0 && !measured)
            {
                float contact = -1;
                var forecast = reactive ? CrossingForecast.Calibrated :
                    ride.Model.speed < 2.6f || !InForwardCorridor(ride.Model.position, point)
                    ? CrossingForecast.OutsideApproach : Forecast(site, path, speed, next, false, out contact);
                if (reactive) contact = Vector3.Dot(site.conflict - ride.Model.position, site.approach) / Mathf.Max(.5f, ride.Model.speed);
                // A close pass rests on where the rider will be in a second or two; on a rolling route,
                // where speed and line are still settling after a corner, that guess was wrong by
                // enough to make it a contact, so there the walker waits at the kerb instead.
                if (forecast == CrossingForecast.ClosePass && !rollingRoute && contact >= 1.6f && RevealDistance(ride.Model.position, point))
                {
                    closePasses++;
                    measured = true;
                    ride.Emit("corner_close_pass", FormattableString.Invariant($"{Fields(elapsed)};predicted_encounter_s={contact:F2}"));
                }
                else if (forecast != CrossingForecast.Calibrated || !reactive && !RevealDistance(ride.Model.position, point))
                {
                    if (screened && forecast is not CrossingForecast.OutsideApproach)
                    {
                        if (revealWait < 0) revealWait = elapsed;
                        var approaching = Vector3.Dot(site.conflict - ride.Model.position, site.approach) > 3;
                        if (approaching && elapsed - revealWait <= .70)
                        {
                            actor.Place(actor.transform.position, actor.transform.rotation, 0);
                            return;
                        }
                    }
                    Abandon(elapsed, FormattableString.Invariant($"reveal_rejected;forecast={forecast};rider_mps={ride.Model.speed:F2}"));
                    return;
                }
                else
                {
                    actor.Place(point, rotation, next - station);
                    onset = elapsed;
                    previousBrake = ride.CurrentInput.brake;
                    previousSteer = ride.CurrentInput.steering;
                    Presented++;
                    Calibrated++;
                    Status = $"{site.id} · 行人衝出";
                    ride.Emit("hazard_onset", FormattableString.Invariant($"{Fields(elapsed)};event={Presented};calibrated=True;forecast={forecast};predicted_contact_s={contact:F2};rider_mps={ride.Model.speed:F2}"));
                }
            }
            if (onset != elapsed) actor.Place(point, rotation, next - station);
            station = next;
            if (onset >= 0 && !measured)
            {
                if (!entered && (point - site.conflict).sqrMagnitude < 1.0f)
                {
                    entered = true;
                    ride.Emit("hazard_lane_entry", Fields(elapsed));
                }
                if (!brakeSeen && ride.CurrentInput.brake > Mathf.Max(.15f, previousBrake + .05f))
                {
                    brakeSeen = true;
                    ride.Emit("hazard_brake", FormattableString.Invariant($"{Fields(elapsed)};response_s={elapsed - onset:F3}"));
                }
                if (!steerSeen && Mathf.Abs(ride.CurrentInput.steering - previousSteer) > .2f)
                {
                    steerSeen = true;
                    ride.Emit("hazard_steer", FormattableString.Invariant($"{Fields(elapsed)};response_s={elapsed - onset:F3}"));
                }
            }
            if (!recovering && station >= crossingEnd) EndMeasurement(elapsed, "cleared");
            var relative = point - ride.Model.position;
            relative.y = 0;
            if (!recovering && station < crossingEnd && relative.sqrMagnitude < ContactRadius * ContactRadius)
                ride.RegisterContact(actor.body);
            if (station < path.Length) return;
            EndMeasurement(elapsed, "cleared");
            ContinueWalking(elapsed);
        }

        void Abandon(double elapsed, string reason)
        {
            if (onset < 0) ride.Emit("corner_cancelled", Fields(elapsed) + $";reason={reason}");
            else EndMeasurement(elapsed, "background_interrupted");
            Status = $"{site.id} · 行人等待路側空間";
            abandoned++;
            measured = recovering = true;
            SeekRefuge(elapsed);
        }

        void SeekRefuge(double elapsed)
        {
            recoveryAt = elapsed + .32;
            var position = actor.transform.position;
            if (CanHide(site, position))
            {
                actor.gameObject.SetActive(false);
                site = null;
                return;
            }
            var escape = traffic.CornerEscape(actor, position, point => SafeRefuge(site, point));
            if (escape == null)
            {
                actor.Place(position, actor.transform.rotation, 0);
                path = null;
                return;
            }
            if (escape.Length == 1)
            {
                ContinueWalking(elapsed);
                return;
            }
            path = new NavigationLine(escape);
            station = 0;
            targetSpeed = 2.15f;
            blockedAt = -1;
            Status = $"{site.id} · 行人往路側避讓";
            ride.Emit("corner_refuge_detour", Fields(elapsed));
        }

        void ContinueWalking(double elapsed)
        {
            if (elapsed < recoveryAt) return;
            if (traffic.walking.AdoptCrossing(actor))
            {
                if (recovering)
                {
                    escaped++;
                    ride.Emit("corner_refuge_reached", Fields(elapsed));
                }
                ride.Emit("corner_walker_continued", Fields(elapsed));
                var nextActor = UnityEngine.Object.Instantiate(actor, traffic.transform);
                nextActor.name = actor.name;
                nextActor.gameObject.SetActive(false);
                traffic.cornerPedestrian = actor = nextActor;
                site = null;
                return;
            }
            if (CanHide(site, actor.transform.position))
            {
                actor.gameObject.SetActive(false);
                site = null;
                return;
            }
            actor.Place(actor.transform.position, actor.transform.rotation, 0);
            recoveryAt = elapsed + .40;
        }

        bool FindRefuge(RideHazardSite candidate, float pace, float initial, out NavigationLine route, out float across, out bool hasRefuge)
        {
            var geometry = candidate.path;
            var roadExit = geometry[2];
            across = Vector3.Distance(geometry[0], geometry[1]) + Vector3.Distance(geometry[1], roadExit);
            var map = traffic.walking.map;
            var right = CityRoadNetwork.Right(candidate.approach);
            var roadside = right * Mathf.Sign(Vector3.Dot(roadExit - geometry[1], right));
            hasRefuge = false;
            float crossing = across;
            foreach (float metres in new[] { 1.1f, -1.1f, 2.2f, -2.2f, 3.8f, -3.8f })
            {
                var desired = roadExit + candidate.approach * metres + roadside * .48f;
                if (!map.Nearest(desired, .60f, out var destination) || !map.CanWalk(roadExit, destination) || !SafeRefuge(candidate, destination)) continue;
                hasRefuge = true;
                var option = new NavigationLine(new[] { geometry[0], geometry[1], roadExit, destination });
                if (Clear(option)) { route = option; return true; }
            }
            if (SafeRefuge(candidate, roadExit))
            {
                hasRefuge = true;
                var option = new NavigationLine(new[] { geometry[0], geometry[1], roadExit });
                if (Clear(option)) { route = option; return true; }
            }
            route = null;
            return false;

            bool Clear(NavigationLine option) => traffic.CornerTrafficClear(option, pace, crossing, initial) &&
                traffic.HazardPedestriansClear(new[] { option.At(initial), option.At(crossing), option.Points[^1] },
                    Vector3.zero, .60f, 2.8f);
        }

        bool SafeRefuge(RideHazardSite candidate, Vector3 point)
        {
            if (!traffic.CornerRefugeClear(point)) return false;
            if (!ride.roadNetwork.IsDrivable(point)) return true;
            if ((traffic.walking.map.Surface(point) & (DistrictWalkMap.Roadside | DistrictWalkMap.Sidewalk)) == 0) return false;
            return Mathf.Abs(Vector3.Dot(point - candidate.conflict, CityRoadNetwork.Right(candidate.approach))) >= 1.65f;
        }

        bool CanHide(RideHazardSite candidate, Vector3 point)
        {
            if (!HiddenByStreet(candidate, ride.Model.position, point) ||
                ride.headCamera && !HiddenByStreet(candidate, ride.headCamera.transform.position, point)) return false;
            if (ride.Settings.mirrorsEnabled)
                foreach (var mirror in mirrors)
                {
                    if (!mirror || !mirror.isActiveAndEnabled || !mirror.mirrorCamera) continue;
                    var projection = mirror.mirrorCamera.WorldToViewportPoint(point + Vector3.up);
                    if (projection.z > 0 && projection.x is > -.1f and < 1.1f && projection.y is > -.1f and < 1.1f &&
                        !HiddenByStreet(candidate, mirror.mirrorCamera.transform.position, point)) return false;
                }
            return true;
        }

        static bool RevealDistance(Vector3 rider, Vector3 pedestrian) =>
            (pedestrian - rider).sqrMagnitude is >= (8 * 8) and <= (20 * 20);

        CrossingForecast Forecast(RideHazardSite candidate, NavigationLine pathLine, float pace, float start, bool lookForReveal, out float contact)
        {
            float visibleAt = lookForReveal ? -1 : 0;
            // A rider pulling away from a corner is faster by the time they react: the braking
            // forecast uses the speed they will have then. The continuing path keeps the current
            // speed, since a faster assumption there turns a real meeting into a predicted close pass.
            // Any rider may be at full throttle by then, so the configured acceleration is assumed.
            float riderSpeed = ride.Model.speed + Mathf.Max(ride.Model.acceleration, ride.Settings.acceleration) * .9f;
            float hardSpeed = riderSpeed, hardTravel = 0;
            float radius = ContactRadius + .07f;
            float closePass = -1;
            contact = -1;
            var line = lookForReveal ? selectedPlan?.Line : null;
            float routeAt = line == null ? 0 : ride.Navigation.RouteProgress(ride.Model.position);
            var offset = line == null ? Vector3.zero : ride.Model.position - line.At(routeAt);
            Vector3 Predict(float distance)
            {
                var point = line == null ? ride.Model.ProjectHazardTravel(distance, candidate.approach) : line.At(routeAt + distance) + offset;
                point.y = 0;
                return point;
            }
            const float dt = .05f;
            for (int i = 1; i <= (lookForReveal ? 110 : 76); i++)
            {
                float seconds = i * dt;
                var point = pathLine.At(start + pace * seconds);
                point.y = 0;
                var continuing = Predict(ride.Model.speed * seconds);
                if (visibleAt < 0 && !HiddenByStreet(candidate, continuing, point))
                {
                    if (seconds > .95f || !RevealDistance(continuing, point) || !InForwardCorridor(continuing, point))
                        return CrossingForecast.OutsideApproach;
                    visibleAt = seconds;
                }
                float previous = hardSpeed;
                if (visibleAt >= 0 && seconds - dt * .5f > visibleAt + PlanarScooterModel.StudyReactionSeconds + (lookForReveal ? .12f : .025f))
                    hardSpeed = PlanarScooterModel.BrakeSpeed(hardSpeed, 1, ride.Settings, dt);
                hardTravel += (previous + hardSpeed) * .5f * dt;
                var braking = Predict(hardTravel);
                if ((braking - point).sqrMagnitude < radius * radius) return CrossingForecast.TooLateToBrake;
                float separation = (continuing - point).sqrMagnitude;
                if (contact < 0 && separation < ContactRadius * ContactRadius)
                {
                    if (visibleAt < 0) return CrossingForecast.TooLateToBrake;
                    contact = seconds - visibleAt;
                }
                if (closePass < 0 && visibleAt >= 0 && separation < ClosePassRadius * ClosePassRadius)
                    closePass = seconds - visibleAt;
            }
            // The braking path above only checks that the rider and walker are never in the same
            // place at the same time; a hard-braking rider may slip past ahead of the walker, and a
            // rider a little slower or later than assumed then meets the walker in the lane. A
            // calibrated event asks for more: the prompt full brake must stop short of the walker's line.
            if (contact >= 0)
            {
                float react = Mathf.Max(0, visibleAt) + PlanarScooterModel.StudyReactionSeconds + (lookForReveal ? .12f : .025f);
                float pull = Mathf.Max(0, ride.Model.acceleration);
                float speedAtBrake = ride.Model.speed + pull * react;
                float stopTravel = ride.Model.speed * react + .5f * pull * react * react + speedAtBrake * speedAtBrake / (2 * Mathf.Max(.5f, ride.Settings.brakingDeceleration));
                float lineGap = Vector3.Dot(candidate.conflict - ride.Model.position, candidate.approach) - ContactRadius - .4f;
                if (stopTravel > lineGap) return CrossingForecast.TooLateToBrake;
            }
            // A rolling route meets the walker just after a corner, where speed is still changing; it asks for more time.
            if (contact >= 0) return contact >= (rollingRoute ? 1.0f : .9f) && contact <= 2.75f ? CrossingForecast.Calibrated : CrossingForecast.Timing;
            if (closePass is >= .85f and <= 2.75f)
            {
                contact = closePass;
                return CrossingForecast.ClosePass;
            }
            return closePass < 0 ? CrossingForecast.Clear : CrossingForecast.Timing;
        }

        bool InForwardCorridor(Vector3 from, Vector3 target)
        {
            var forward = ride.Model.Forward;
            var offset = target - from;
            float ahead = Vector3.Dot(offset, forward);
            return ahead is >= 1f and <= 22f && Mathf.Abs(Vector3.Dot(offset, CityRoadNetwork.Right(forward))) <=
                Mathf.Min(7, 2 + .35f * ahead);
        }

        static bool HiddenByStreet(RideHazardSite candidate, Vector3 rider, Vector3 pedestrian)
        {
            var direction = pedestrian - rider;
            var edges = candidate.occluderEdges;
            for (int i = 0; i < edges.Length; i += 2)
            {
                var side = edges[i + 1] - edges[i];
                var gap = edges[i] - rider;
                float area = Cross(direction, side);
                if (Mathf.Abs(area) < .00001f) continue;
                float t = Cross(gap, side) / area;
                float u = Cross(gap, direction) / area;
                if (t is > .01f and < .985f && u is >= 0 and <= 1) return true;
            }
            return false;

            static float Cross(Vector3 a, Vector3 b) => a.x * b.z - a.z * b.x;
        }

        Quaternion Facing(float at)
        {
            var direction = path.At(at + .2f) - path.At(at - .2f);
            direction.y = 0;
            return Quaternion.LookRotation(direction);
        }

        internal bool Owns(Component other) => Busy && actor && other == actor;

        internal void Contact(RideHazardActor other, double elapsed)
        {
            if (Busy && other == actor) EndMeasurement(elapsed, "contact");
        }

        internal void Interrupted(double elapsed) => EndMeasurement(elapsed, "paused");

        internal void Finish(double elapsed)
        {
            EndMeasurement(elapsed, "trial_ended");
            ride.Emit("corner_summary", $"run={run};planned={SiteCount};screened={screened};hidden={occluded};timing={matched};occupied={occupied};no_refuge={noRefuge};presented={Presented};calibrated={Calibrated};close_pass={closePasses};abandoned={abandoned};withdrawn={withdrawn};escaped={escaped};launch_forecasts={string.Join(",", launchForecasts.Select(pair => $"{pair.Key}={pair.Value}"))}");
            actor.gameObject.SetActive(false);
            site = null;
        }

        void EndMeasurement(double elapsed, string outcome)
        {
            if (!HasTarget) return;
            measured = true;
            Status = $"{site.id} · 行人事件結束";
            ride.Emit("hazard_end", $"{Fields(elapsed)};event={Presented};outcome={outcome};brake={brakeSeen};steer={steerSeen};entered_lane={entered}");
        }

        string Fields(double elapsed) => FormattableString.Invariant(
            $"run={run};kind=PedestrianCrossing;site={site.id};active_s={elapsed:F3};x_m={site.conflict.x:F2};z_m={site.conflict.z:F2}");
    }
}
