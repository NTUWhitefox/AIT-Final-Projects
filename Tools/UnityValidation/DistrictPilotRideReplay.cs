using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Collections;
using System.Globalization;
using AIT.Riding;
using AIT.Riding.Authoring;
using AIT.Riding.Editor;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

[InitializeOnLoad]
public static class DistrictPilotRideReplay
{
    const string Key = "AIT.DistrictPilotRideReplay";
    const string Report = "Personal/DistrictAuthoring/pilot-integrated-replay.txt";
    const BindingFlags B = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    static double deadline;
    static readonly string[] Tracked = { "study_pilot_start", "study_rider_dynamics", "hazard_schedule", "lead_opportunity_reserved", "hazard_lead_staged", "hazard_staged_lead_release", "hazard_onset", "hazard_practice_onset", "blind_spot_contact", "hazard_lead_release", "hazard_end", "contact", "hazard_search_summary", "hazard_turn_lead_summary", "feed_trace", "lead_trace", "traffic_stall", "study_pilot_end", "navigation_replan", "navigation_leg", "navigation_leg_arrived" };
    static readonly string[] CurbTracked = { "curb_candidate", "curb_indicator", "curb_departure_start", "curb_departure_normalized", "curb_candidate_cancelled",
        "curb_departure_interrupted", "curb_returned_to_parking", "curb_pedestrian_wait", "curb_merge_wait", "curb_merge_joined", "curb_summary", "curb_search_summary", "hazard_lane_entry", "hazard_brake" };
    static readonly string[] MixedTracked = { "mixed_hazard_schedule", "corner_departure", "corner_cancelled", "corner_close_pass", "corner_walker_continued", "corner_summary" };
    static readonly float[] PassingOffsets = { .7f, -.7f, 1.35f, -1.35f, 2f, -2f };
    static DistrictPilotRideReplay()
    {
        EditorApplication.playModeStateChanged += state =>
        {
            if (state != PlayModeStateChange.EnteredPlayMode || !SessionState.GetBool(Key, false)) return;
            EditorApplication.update += Tick;
            deadline = EditorApplication.timeSinceStartup + 30;
        };
    }

    public static void Run()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Report));
        File.WriteAllText(Report, "");
        EditorSceneManager.OpenScene(RideScenes.DistrictRidePath);
        SessionState.SetBool(Key, true);
        FirstRideLaunch.PlayCurrentScene(RideDisplayMode.Desktop);
    }

    static void Log(string line) => File.AppendAllText(Report, line + "\n");
    static void Geometry(RideTestSession ride, DistrictTrafficFlow traffic, string name, string detail)
    {
        if (name is not ("corner_departure" or "corner_cancelled" or "corner_close_pass" or "hazard_onset" or
            "hazard_end" or "curb_departure_start" or "curb_candidate_cancelled")) return;
        var rider = ride.Model.position;
        var forward = Quaternion.Euler(0, ride.Model.yaw, 0) * Vector3.forward;
        string Field(string key) => detail.Split(';').FirstOrDefault(part => part.StartsWith(key + "="))?.Substring(key.Length + 1);
        string Offset(Vector3 point)
        {
            var delta = Vector3.ProjectOnPlane(point - rider, Vector3.up);
            return $"dist={delta.magnitude:F2} ahead={Vector3.Dot(delta, forward):F2} side={Vector3.Dot(delta, Vector3.Cross(Vector3.up, forward)):F2}";
        }

        string line = $"   @ rider x={rider.x:F2} z={rider.z:F2} mps={ride.Model.speed:F2} brake={ride.CurrentInput.brake:F2}";
        switch (Field("kind"))
        {
            case "PedestrianCrossing":
                if (traffic.cornerPedestrian) line += $" | ped {Offset(traffic.cornerPedestrian.transform.position)}";
                break;
            case "CurbMerge":
                var site = Field("site");
                var curb = traffic.curbVehicles.FirstOrDefault(car => car.curbMerge.id == site);
                if (curb) line += $" | car {Offset(curb.transform.position)} mps={curb.Speed:F2}";
                break;
            case "LeadBrake":
                var actor = Field("actor");
                var lead = traffic.vehicles.FirstOrDefault(car => car.name == actor);
                if (lead) line += $" | lead {Offset(lead.transform.position)} mps={lead.Speed:F2}";
                break;
        }
        Log(line);
    }

    static bool QualifiedMixedOnset(RideTestSession ride, DistrictTrafficFlow traffic, string detail)
    {
        float Read(string key) => float.Parse(detail.Split(';').Single(field => field.StartsWith(key + "="))
            .Substring(key.Length + 1), CultureInfo.InvariantCulture);
        if (detail.Contains("kind=BlindSpot"))
            return detail.Contains("evidence=alongside") && Read("gap_m") <= 3.85f &&
                Read("mirror_visible_s") >= 2 && Read("approach_s") >= 2.5f;
        if (!detail.Contains("calibrated=True")) return false;
        if (detail.Contains("kind=PedestrianCrossing"))
        {
            if (!traffic.cornerPedestrian) return false;
            float distance = Vector3.Distance(ride.Model.position, traffic.cornerPedestrian.transform.position);
            return distance is >= 7.99f and <= 20.01f;
        }
        if (detail.Contains("kind=CurbMerge")) return Read("predicted_contact_s") >= 1.6f;
        if (!detail.Contains("kind=LeadBrake")) return false;
        float gap = Read("gap_m");
        // Ambient leads (existing traffic) count the same as fed-in ones since 12/12.
        return ride.Model.speed >= 5 && Read("lead_mps") >= 4 &&
            gap + .02f >= Read("hard_min_m") && gap - .02f <= Read("light_max_m");
    }

    static object Call(object obj, string name, params object[] args) => obj.GetType().GetMethod(name, B).Invoke(obj, args);
    static object Get(object obj, string name) => obj.GetType().GetProperty(name, B).GetValue(obj);
    static void Set(object obj, string name, object value) => obj.GetType().GetProperty(name, B).SetValue(obj, value);

    static (int origin, int destination, RideNavigationPlan plan, string id)[] LegacyRoutes(
        RideTestSession ride, DistrictTrafficFlow traffic, bool includeD)
    {
        Func<Vector3, bool> clear = point => (bool)Call(ride, "NavigationOriginClear", point);
        var graph = ride.Navigation.graph;
        var routes = graph.ExperimentRoutes(clear);
        if (!includeD) return routes;
        var assembly = typeof(RideTestSession).Assembly;
        var curb = assembly.GetType("AIT.Riding.RidePilotCurbMerge").GetMethod("SiteCount", B);
        var pedestrian = assembly.GetType("AIT.Riding.RidePilotCornerCrossing").GetMethod("RouteSiteCount", B);
        var lead = assembly.GetType("AIT.Riding.RideTurnLeadSpawner").GetMethod("HasStudySite", B);
        bool Suitable(RideNavigationPlan plan) =>
            (int)curb.Invoke(null, new object[] { traffic, plan }) >= 4 &&
            (int)pedestrian.Invoke(null, new object[] { traffic, plan, false }) >= 4 &&
            plan.Decisions.Where(turn => turn.turn != 0)
                .Count(turn => (bool)lead.Invoke(null, new object[] { plan, turn, traffic.vehicles, 28f })) >= 2;
        return routes.Append(((int, int, RideNavigationPlan, string))
            Call(graph, "MixedExperimentRoute", clear, (Func<RideNavigationPlan, bool>)Suitable)).ToArray();
    }

    static void SelectLegacy(RideNavigationTrial nav, (int origin, int destination, RideNavigationPlan plan, string id) route)
        => Call(nav, "SelectPilotRoute", route.id, route.plan, route.origin, route.destination);

    static Func<float, Vector3> RoutePoints(RideNavigationPlan plan)
    {
        var line = Get(plan, "Line");
        return (Func<float, Vector3>)Delegate.CreateDelegate(typeof(Func<float, Vector3>), line, line.GetType().GetMethod("At", B));
    }

    static void Tick()
    {
        var ride = Object.FindFirstObjectByType<RideTestSession>();
        if ((!ride || !ride.Display.Ready) && EditorApplication.timeSinceStartup < deadline) return;
        EditorApplication.update -= Tick;
        try
        {
            Replay(ride);
            EditorApplication.Exit(0);
        }
        catch (Exception ex) { Log(ex.ToString()); Debug.LogException(ex); EditorApplication.Exit(1); }
    }

    static void Replay(RideTestSession ride)
    {
        string[] arguments = Environment.GetCommandLineArgs();
        int recorded = Array.IndexOf(arguments, "-pilotRecordedRide");
        if (recorded >= 0) { ReplayRecordedRide(ride, arguments[recorded + 1]); return; }
        if (arguments.Contains("-pilotCornerTrafficCheck")) { CheckCornerTraffic(ride); return; }
        if (arguments.Contains("-pilotBlindSpotCheck")) { CheckBlindSpot(ride); return; }
        if (arguments.Contains("-pilotNavigationReverseCheck")) { CheckNavigationReverse(ride); return; }
        if (arguments.Contains("-pilotCurbPedestrianCheck"))
        {
            ProbeCurbPedestrian(ride, Get(ride, "Pilot"), Object.FindFirstObjectByType<DistrictTrafficFlow>(),
                Object.FindFirstObjectByType<DistrictPedestrianFlow>());
            return;
        }
        bool irregular = arguments.Contains("-pilotIrregularRider");
        float replayOffset = arguments.Contains("-pilotRightOffset") ? .80f : -.80f;
        float dt = arguments.Contains("-pilotProjectTimestep") ? Time.fixedDeltaTime : 1f / 30;
        int steps = Mathf.RoundToInt(300 / dt);
        Log($"Fixed timestep {dt:F4} s.");
        Time.fixedDeltaTime = dt;
        var pilot = Get(ride, "Pilot");
        var navigation = ride.Navigation;
        var traffic = Object.FindFirstObjectByType<DistrictTrafficFlow>();
        var pedestrians = Object.FindFirstObjectByType<DistrictPedestrianFlow>();
        var signals = Object.FindObjectsByType<DistrictSignalController>(FindObjectsSortMode.None);
        var vehicleTick = typeof(CityTrafficVehicle).GetMethod("FixedUpdate", B);
        var pilotTick = pilot.GetType().GetMethod("Step", B);
        var navTick = typeof(RideNavigationTrial).GetMethod("FixedUpdate", B);
        var walkTick = typeof(DistrictPedestrianFlow).GetMethod("FixedUpdate", B);
        var args = new object[] { dt, 0f };
        bool curb = arguments.Contains("-pilotCurbMerge");
        bool mixed = arguments.Contains("-pilotMixed");
        bool blind = arguments.Contains("-pilotBlindSpot");
        bool rolling = arguments.Contains("-pilotRolling");
        int trafficArgument = Array.IndexOf(arguments, "-pilotTraffic");
        if (trafficArgument >= 0) ride.Settings.backgroundTrafficPercent = int.Parse(arguments[trafficArgument + 1]);
        var fleet = curb || mixed ? traffic.vehicles.Concat(traffic.curbVehicles).ToArray() : traffic.vehicles;
        var normal = new System.Collections.Generic.HashSet<string>();
        var continued = new System.Collections.Generic.HashSet<string>();
        var handoffs = new System.Collections.Generic.Dictionary<CityTrafficVehicle, (float station, int instance)>();
        double onset = -100;
        bool crossingInProgress = false;
        int presented = 0, calibrated = 0;
        var history = new System.Collections.Generic.List<(string kind, double time, float station)>();
        int invalidMixedOnsets = 0;
        float station = 0, legBase = 0;
        ride.SessionEvent += (name, detail) =>
        {
            if ((blind || mixed) && name.StartsWith("blind_spot_", StringComparison.Ordinal))
            {
                Log($"route station {station:F1} m · {name} {detail}");
                if (name == "blind_spot_onset")
                {
                    presented++;
                    if (mixed)
                    {
                        history.Add(("BlindSpot", (double)Get(pilot, "ActiveSeconds"), legBase + station));
                        if (!QualifiedMixedOnset(ride, traffic, detail)) invalidMixedOnsets++;
                    }
                }
            }
            if (Tracked.Contains(name) || (curb || mixed) && CurbTracked.Contains(name) || mixed && MixedTracked.Contains(name)) Log(name + " " + detail);
            if (mixed) Geometry(ride, traffic, name, detail);
            if ((curb || mixed) && (name == "curb_departure_start" || name == "curb_departure_normalized" || name == "curb_merge_joined"))
            {
                string site = detail.Split(';').Single(field => field.StartsWith("site=")).Substring(5);
                if (name == "curb_departure_normalized" || name == "curb_departure_start" && detail.Contains("mode=Normal")) normal.Add(site);
                if (name == "curb_merge_joined")
                {
                    var actor = traffic.curbVehicles.Single(vehicle => vehicle.curbMerge.id == site);
                    handoffs[actor] = (actor.Progress, actor.GetInstanceID());
                }
            }
            if (name == "hazard_onset")
            {
                onset = (double)Get(pilot, "ActiveSeconds");
                presented++;
                if (mixed)
                {
                    string kind = detail.Split(';').Single(field => field.StartsWith("kind=")).Substring(5);
                    if (!QualifiedMixedOnset(ride, traffic, detail)) invalidMixedOnsets++;
                    history.Add((kind, onset, legBase + station));
                    crossingInProgress = kind == "PedestrianCrossing";
                }
                if (detail.Contains("calibrated=True")) calibrated++;
            }
            if (name == "hazard_end") crossingInProgress = false;
        };

        Call(pilot, blind ? "ToggleBlindSpot" : mixed ? "ToggleMixed" : curb ? "ToggleCurbMerge" : "ToggleLeadBrake");
        var timer = System.Diagnostics.Stopwatch.StartNew();
        int sets = 0;
        int preparationRuns = curb || mixed || blind || rolling ? 1 : 15;
        int routeCount = rolling ? 1 : mixed ? 4 : 3;
        int seedArg = Array.IndexOf(arguments, "-pilotRouteSeed");
        int firstSeed = seedArg < 0 ? 19731 : int.Parse(arguments[seedArg + 1]);
        for (int i = 0; i < preparationRuns; i++)
        {
            Call(pilot, "PrepareRun", true);
            if (rolling)
            {
                Call(navigation, "OpenRolling", firstSeed);
                if (navigation.Selected != null) sets++;
            }
            else if (LegacyRoutes(ride, traffic, mixed).All(slot => slot.plan != null)) sets++;
            Call(pilot, "Close", "next_fixture");
            Call(navigation, "Cancel");
        }
        Log($"Preparation: {sets}/{preparationRuns} sets have all {routeCount} routes, {timer.Elapsed.TotalMilliseconds / preparationRuns:F0} ms mean.");
        int complete = 0, routesWithTwoCalibratedEvents = 0, routesWithBothDepartures = 0, mixedSpread = 0, mixedCoverage = 0;

        int caseArgument = Array.IndexOf(arguments, "-pilotReplayCase");
        int[] cases = caseArgument < 0 ? Enumerable.Range(0, routeCount).ToArray() :
            new[] { int.Parse(arguments[caseArgument + 1]) - 1 };
        int repeatArgument = Array.IndexOf(arguments, "-pilotReplayRepeat");
        int repeats = repeatArgument < 0 ? 1 : int.Parse(arguments[repeatArgument + 1]);
        var runs = Enumerable.Range(1, repeats).SelectMany(repeat => cases.Select(route => (repeat, route))).ToArray();
        foreach (var (repeat, routeIndex) in runs)
        {
            Set(ride, "Running", false);
            Call(pilot, "PrepareRun", true);
            if (rolling) Call(navigation, "OpenRolling", firstSeed + repeat - 1);
            else
            {
                Call(navigation, "OpenPlanner");
                SelectLegacy(navigation, LegacyRoutes(ride, traffic, mixed)[routeIndex]);
            }
            if (navigation.Selected == null) throw new InvalidOperationException("Missing route");
            Call(navigation, "BeginSelected");
            Set(ride, "Running", true);
            Call(navigation, "RideStarted");
            Call(pilot, "Started");
            var plan = navigation.Selected;
            if (rolling && !(bool)Call(navigation.graph, "IsSimple", plan))
                throw new InvalidOperationException("The opening leg repeated a road or junction.");
            var pointAt = RoutePoints(plan);
            var turns = plan.Decisions.Where(d => d.turn != 0).ToArray();
            Log($"ROUTE #{routeIndex + 1} pass {repeat} {plan.Length:F1} m, {turns.Length} turns, stations [{string.Join(", ", turns.Select(t => t.distance.ToString("F0")))}]");
            if (mixed)
            {
                Log("Route roads · " + string.Join(", ", plan.Decisions.Select(decision => decision.exits[decision.expectedExit].road)));
                Log("Route curb positions · " + string.Join(", ", traffic.curbVehicles.Select(vehicle => (vehicle.curbMerge.id,
                    station: plan.FindDirectedStation(vehicle.curbMerge.conflict, vehicle.curbMerge.approach, 2.1f)))
                    .Where(site => site.station >= 0).OrderBy(site => site.station).Select(site => $"{site.id} at {site.station:F0}m")));
            }
            station = legBase = 0;
            float lastBlue = 0;
            int visitedLegs = 1;
            history.Clear();
            onset = -100;
            crossingInProgress = false;
            int firstPresented = presented;
            int firstCalibrated = calibrated;
            normal.Clear();
            continued.Clear();
            handoffs.Clear();
            int blockedSteps = 0;
            bool yielding = false;
            float lateral = 0, targetLateral = 0, bypassEnd = 0;
            float offCentreMetres = 0;
            var redStops = new System.Collections.Generic.HashSet<string>();
            var stopGates = irregular ? signals.SelectMany(signal => signal.approaches.Where(approach =>
                (approach.stopEnd - approach.stopStart).sqrMagnitude > 1).Select(approach =>
                (signal, approach, gate: new RideNavigationExit
                {
                    position = (approach.stopStart + approach.stopEnd) * .5f,
                    halfWidth = Vector3.Distance(approach.stopStart, approach.stopEnd) * .5f,
                    direction = CityRoadNetwork.Right((approach.stopEnd - approach.stopStart).normalized)
                }))).ToArray() : null;
            double waitingSince = double.PositiveInfinity;
            Collider lastBlocker = null;
            Collider waitingFor = null;
            double stoppedAgainst = double.PositiveInfinity;
            float backingTo = -1;
            var backedAway = new System.Collections.Generic.HashSet<Collider>();
            for (int i = 0; i < steps && ride.Running &&
                (rolling || station < plan.Length + 1.5f && plan == navigation.Selected); i++)
            {
                double elapsed = i * dt;
                if ((curb || mixed) && i % (steps / 10) == 0) Log($"Route progress · {elapsed:F0} s · {station:F0} m");
                Vector3 midpoint = pointAt(station);
                var ahead = pointAt(station + 5) - pointAt(station + 2);
                var behind = midpoint - pointAt(station - 3);
                float target = Vector3.Angle(ahead, behind) > 24 ? 3.75f : Vector3.Angle(ahead, behind) > 12 ? 4.5f : 7.6f;
                Vector3 heading = (pointAt(station + .65f) - pointAt(station - .4f)).normalized;
                if (station >= plan.Length)
                {
                    heading = (plan.Path[^1] - plan.Path[^2]).normalized;
                    midpoint += heading * (station - plan.Length);
                }
                if (heading.sqrMagnitude < .1f) heading = ride.vehicleRoot.forward;
                midpoint += Vector3.Cross(Vector3.up, heading) * lateral;
                var rotation = Quaternion.LookRotation(heading);
                ride.Model.position = midpoint;
                ride.Model.yaw = rotation.eulerAngles.y;
                ride.vehicleRoot.SetPositionAndRotation(midpoint, rotation);
                if (rolling && Get(navigation, "GuidanceLine") != null)
                {
                    float blue = (float)Call(navigation, "GuidanceProgress", midpoint);
                    if (blue + .01f < lastBlue || blue > plan.Length + .01f)
                        throw new InvalidOperationException("The displayed route progress went backwards or passed the destination.");
                    lastBlue = blue;
                }
                foreach (var signal in signals) signal.Advance(dt);
                foreach (var car in fleet) if (car && car.isActiveAndEnabled) vehicleTick.Invoke(car, null);
                foreach (var (actor, handoff) in handoffs)
                {
                    if (!actor || actor.GetInstanceID() != handoff.instance || Mathf.Abs(actor.Progress - handoff.station) < .5f ||
                        (actor.transform.position - actor.curbMerge.path[^1]).sqrMagnitude < .25f || !continued.Add(actor.curbMerge.id)) continue;
                    Log($"Same actor continued after merge · {actor.curbMerge.id} · instance {handoff.instance}");
                }
                if (pedestrians) walkTick.Invoke(pedestrians, null);
                Physics.SyncTransforms();
                if (backingTo >= 0)
                {
                    float nextStation = Mathf.Max(backingTo, station - .85f * dt);
                    Vector3 targetPoint = ShiftedPoint(pointAt, nextStation, lateral);
                    var reverse = targetPoint - midpoint;
                    if (ride.roadNetwork.IsDrivable(targetPoint, .31f) && !Physics.SphereCast(midpoint + Vector3.up * .65f,
                        .30f, reverse.normalized, out _, reverse.magnitude + .02f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore))
                    {
                        station = nextStation;
                        ride.Model.speed = -.85f;
                    }
                    else backingTo = station;
                    if (station <= backingTo + .001f)
                    {
                        backingTo = -1;
                        ride.Model.speed = 0;
                    }
                    Set(ride, "CurrentInput", new RideInputFrame { reverse = 1 });
                    args[1] = 0f;
                    pilotTick.Invoke(pilot, args);
                    navTick.Invoke(navigation, null);
                    continue;
                }
                var stoppedCar = lastBlocker ? lastBlocker.GetComponentInParent<CityTrafficVehicle>() : null;
                if (mixed && lastBlocker && elapsed - stoppedAgainst > (stoppedCar ? 8 : 3) && station > 4 &&
                    (!stoppedCar || stoppedCar.Speed < .25f) && backedAway.Add(lastBlocker))
                {
                    backingTo = station - 3.1f;
                    bypassEnd = -1;
                    stoppedAgainst = double.PositiveInfinity;
                    Log($"Replay reversing to create clearance from {lastBlocker.name} at {station:F1} m");
                }
                double afterOnset = elapsed - onset;
                if (station >= bypassEnd)
                {
                    targetLateral = 0;
                    if (irregular && station % 89 is > 28 and < 45 && Vector3.Angle(ahead, behind) < 12 &&
                        ride.roadNetwork.IsDrivable(ShiftedPoint(pointAt, station + 2, replayOffset), .35f))
                        targetLateral = replayOffset;
                }
                if (afterOnset is < 0 or > 2.3f)
                {
                    if (FindObstacle(pointAt, station, midpoint, lateral, out var hit, out float distance))
                    {
                        float followingGap = curb || mixed ? 5f : 3.2f;
                        yielding = distance < followingGap || yielding && distance < followingGap + .8f;
                        var car = hit.collider.GetComponentInParent<CityTrafficVehicle>();
                        var walker = hit.collider.GetComponentInParent<CityPedestrian>();
                        float leadSpeed = car ? Mathf.Max(0, Vector3.Dot(car.transform.forward, heading) * car.Speed) : 0;
                        if (car && car.Speed < .25f && distance < 6)
                        {
                            if (waitingFor != hit.collider) { waitingFor = hit.collider; waitingSince = elapsed; }
                        }
                        else waitingFor = null;
                        if (!walker && station >= bypassEnd && distance <= 7 &&
                            (!car || waitingFor == hit.collider && elapsed - waitingSince > 6) &&
                            TryPass(ride, pointAt, station, lateral, distance, out float passingLateral))
                        {
                            targetLateral = passingLateral;
                            bypassEnd = station + distance + 6;
                            target = Mathf.Min(target, 2.8f);
                            Log($"Replay bypass {hit.collider.name} at {station:F1} m, offset {passingLateral:F2} m");
                        }
                        else if (station >= bypassEnd)
                            target = Mathf.Min(target, yielding ? leadSpeed : leadSpeed + Mathf.Max(.4f, (distance - followingGap) * .68f));
                        else target = Mathf.Min(target, 2.8f);
                    }
                    else { yielding = false; waitingFor = null; }
                }
                var speed = ride.Model.speed;
                var input = new RideInputFrame
                {
                    throttle = Mathf.Clamp01(.19f + (target - speed) * .7f),
                    brake = afterOnset >= .70 && (afterOnset <= 1.85 || crossingInProgress) ? 1 :
                        speed > target + .2f ? Mathf.Clamp01((speed - target) * .19f) : 0
                };
                Set(ride, "CurrentInput", input);
                ride.Model.Step(input, ride.Settings, ride.StageSpeedCapKph, dt);
                ride.Model.position = midpoint;
                ride.Model.yaw = rotation.eulerAngles.y;
                float advance = ride.Model.speed * dt;
                if (advance > 0)
                {
                    float nextLateral = Mathf.MoveTowards(lateral, targetLateral, .65f * advance);
                    float nextStation = station + advance;
                    Vector3 next = ShiftedPoint(pointAt, nextStation, nextLateral);
                    if (nextStation > plan.Length) next += heading * (nextStation - plan.Length);
                    Vector3 movement = next - midpoint;
                    if (movement.sqrMagnitude > .000001f && Physics.SphereCast(midpoint + Vector3.up * .65f,
                        .3f, movement.normalized, out var obstacle, movement.magnitude + .03f,
                        Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore))
                    {
                        float fraction = Mathf.Clamp01((obstacle.distance - .03f) / movement.magnitude);
                        advance *= fraction;
                        lateral = Mathf.Lerp(lateral, nextLateral, fraction);
                        ride.Model.speed = advance / dt;
                        blockedSteps++;
                        if (lastBlocker != obstacle.collider)
                        {
                            Log($"Replay blocked by {obstacle.collider.name} at {station:F1} m · rider {midpoint} · obstacle {obstacle.collider.transform.position}");
                            lastBlocker = obstacle.collider;
                            stoppedAgainst = elapsed;
                        }
                    }
                    else lateral = nextLateral;
                    if (irregular && advance > 0)
                    {
                        if (Mathf.Abs(lateral) > .45f) offCentreMetres += advance;
                        var reached = midpoint + movement.normalized * advance;
                        foreach (var (signal, approach, gate) in stopGates)
                        {
                            if ((midpoint - gate.position).sqrMagnitude > 4 ||
                                signal.ReadSignal(approach.id) != PreviewSignalColour.Red) continue;
                            if (gate.Crossed(midpoint, reached) || gate.Crossed(reached, midpoint))
                                redStops.Add(approach.id);
                        }
                    }
                    if (advance > .025f) lastBlocker = null;
                }
                args[1] = advance;
                pilotTick.Invoke(pilot, args);
                navTick.Invoke(navigation, null);
                station += advance;
                if (rolling && navigation.Selected != plan)
                {
                    legBase += station;
                    plan = navigation.Selected;
                    if (!(bool)Call(navigation.graph, "IsSimple", plan))
                        throw new InvalidOperationException("Rolling guidance repeated a road or junction.");
                    pointAt = RoutePoints(plan);
                    station = (float)Call(navigation, "RouteProgress", ride.Model.position);
                    var direction = (pointAt(station + .5f) - pointAt(station - .5f)).normalized;
                    lateral = Vector3.Dot(ride.Model.position - pointAt(station), CityRoadNetwork.Right(direction));
                    targetLateral = 0;
                    bypassEnd = backingTo = -1;
                    lastBlue = 0;
                    visitedLegs++;
                }
            }
            int hazards = presented - firstPresented;
            int calibratedHazards = calibrated - firstCalibrated;
            if (rolling ? navigation.Result == "導航試跑已達時間上限" && visitedLegs >= 3 :
                navigation.Result == "已抵達終點" && (int)Get(navigation, "TurnsTaken") == turns.Length ||
                mixed && navigation.Result == "導航試跑已達時間上限" && station >= plan.Length * .75f)
                complete++;
            if (calibratedHazards >= 2) routesWithTwoCalibratedEvents++;
            Log($"Completed distance {legBase + station:F1} m, active {(double)Get(pilot, "ActiveSeconds"):F1} s, legs {visitedLegs}, events {hazards}, calibrated {calibratedHazards}, blocked steps {blockedSteps}, running {ride.Running}, result {navigation.Result}");
            if (irregular)
            {
                Log($"Irregular riding: {redStops.Count} red stop lines crossed, {offCentreMetres:F0} m away from lane centre.");
                if (redStops.Count == 0 || offCentreMetres < 20)
                    throw new InvalidOperationException("Replay did not exercise enough off-centre riding or cross a red stop line.");
            }
            if (mixed)
            {
                int before = history.Count(item => rolling ? item.time < 150 : item.station * 2 < plan.Length);
                int after = history.Count - before;
                if (rolling ? Math.Abs(before - after) <= 2 && history.Any(item => item.time >= 240) : before > 0 && after > 0)
                    mixedSpread++;
                Log($"Mixed route {routeIndex + 1}: {before} before midpoint, {after} after midpoint. " +
                    string.Join(", ", history.Select(item => $"{item.kind} at {item.time:F1}s/{item.station:F0}m")));
                int mergeEvents = history.Count(item => item.kind == "CurbMerge");
                int leadEvents = history.Count(item => item.kind == "LeadBrake");
                int cornerEvents = history.Count(item => item.kind == "PedestrianCrossing");
                int blindEvents = history.Count(item => item.kind == "BlindSpot");
                if (history.Count is >= 6 and <= 7 && mergeEvents >= 1 && leadEvents >= 1 && cornerEvents >= 1 && blindEvents >= 1)
                    mixedCoverage++;
                Log($"Mixed coverage route {routeIndex + 1}: curb {mergeEvents}, lead {leadEvents}, crossings {cornerEvents}, side {blindEvents}.");
                for (int index = 1; index < history.Count; index++)
                    if (history[index].kind != "CurbMerge" && history[index].time - history[index - 1].time < 5.95)
                        throw new InvalidOperationException("Two mixed events were presented before the shared cooldown had expired.");
            }
            if (curb)
            {
                int normalContinued = continued.Count(normal.Contains);
                int abruptContinued = continued.Count - normalContinued;
                if (calibratedHazards > 0 && normalContinued > 0 && abruptContinued > 0) routesWithBothDepartures++;
                Log($"Curb departures continued · normal {normalContinued} · abrupt {abruptContinued}");
            }
            Set(ride, "Running", false);
            Call(pilot, "Close", "replay_finished");
            Call(navigation, "Cancel");
        }
        if (blind)
        {
            Log($"Blind spot navigation replay: completed {complete}/{runs.Length}, presented {presented}.");
            return;
        }
        if (mixed)
        {
            if (sets != preparationRuns || complete != runs.Length || mixedSpread != runs.Length ||
                mixedCoverage != runs.Length || invalidMixedOnsets != 0)
                throw new InvalidOperationException($"Mixed replay completed {complete}/{runs.Length} routes, spread across both halves on {mixedSpread}, " +
                    $"with full event coverage on {mixedCoverage}/{runs.Length}. {presented} events, {invalidMixedOnsets} invalid onsets.");
            Log($"PASS: {complete} route trials, {presented} qualified events across all four kinds and both route halves.");
            return;
        }
        if (curb)
        {
            ProbeCurbPedestrian(ride, pilot, traffic, pedestrians);
            if (sets != preparationRuns || complete != runs.Length || routesWithBothDepartures != runs.Length)
                throw new InvalidOperationException($"Curb replay: complete routes {complete}/{runs.Length}, calibrated events {calibrated}, routes with both departures {routesWithBothDepartures}/{runs.Length}");
            Log($"PASS: {complete} route(s) completed. {calibrated}/{presented} events calibrated. Normal and abrupt departures both joined traffic on each run.");
            return;
        }
        if (sets != 15 || complete != runs.Length || routesWithTwoCalibratedEvents != runs.Length)
            throw new InvalidOperationException($"Preparation {sets}/15, complete routes {complete}/{runs.Length}, runs with at least two calibrated events {routesWithTwoCalibratedEvents}/{runs.Length}, calibrated events {calibrated}");
        Log($"PASS: {complete} trial routes completed, counted their turns and each presented at least two calibrated events. {calibrated}/{presented} total events calibrated.");
    }

    static void ReplayRecordedRide(RideTestSession ride, string directory)
    {
        static double Number(string value) => double.Parse(value, CultureInfo.InvariantCulture);
        static System.Collections.Generic.IEnumerable<string> ReadRecording(string path)
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line) yield return line;
        }
        static string Field(string fields, string key) => fields.Trim('"').Split(';')
            .Single(field => field.StartsWith(key + "=")).Substring(key.Length + 1);
        var events = ReadRecording(Path.Combine(directory, "events.csv")).Skip(1)
            .Select(row => row.Split(new[] { ',' }, 3))
            .Where(row => row.Length == 3)
            .Select(row => (time: Number(row[0]), name: row[1].Trim('"'), fields: row[2])).ToArray();
        var recordedSettings = JsonUtility.FromJson<RecordingSettings>(File.ReadAllText(Path.Combine(directory, "session.json")));
        var frames = ReadRecording(Path.Combine(directory, "telemetry.csv")).Skip(1)
            .Select(row => row.Split(',')).Where(row => row.Length == 32 && row[3] == "1")
            .Select(row => (time: Number(row[0]), pose: new Vector3((float)Number(row[12]), 0, (float)Number(row[14])),
                speed: (float)Number(row[4]), acceleration: (float)Number(row[5]),
                yaw: (float)Number(row[15]), yawRate: (float)Number(row[10]),
                head: new Vector3((float)Number(row[18]), (float)Number(row[19]), (float)Number(row[20])),
                view: new Quaternion((float)Number(row[21]), (float)Number(row[22]), (float)Number(row[23]), (float)Number(row[24])),
                input: new RideInputFrame { steering = (float)Number(row[6]), throttle = (float)Number(row[7]),
                    brake = (float)Number(row[8]), reverse = (float)Number(row[31]) }))
            .ToArray();
        var pilot = Get(ride, "Pilot");
        var flow = Object.FindFirstObjectByType<DistrictTrafficFlow>();
        var walkers = Object.FindFirstObjectByType<DistrictPedestrianFlow>();
        var signals = Object.FindObjectsByType<DistrictSignalController>(FindObjectsSortMode.None);
        var fleet = flow.vehicles.Concat(flow.curbVehicles).ToArray();
        var moveCar = typeof(CityTrafficVehicle).GetMethod("FixedUpdate", B);
        var moveWalker = typeof(DistrictPedestrianFlow).GetMethod("FixedUpdate", B);
        var stepPilot = pilot.GetType().GetMethod("Step", B);
        float dt = Environment.GetCommandLineArgs().Contains("-pilotFastReplay") ? 1f / 30 : Time.fixedDeltaTime;
        Time.fixedDeltaTime = dt;
        bool blind = Environment.GetCommandLineArgs().Contains("-pilotBlindSpot");
        Call(pilot, blind ? "ToggleBlindSpot" : "ToggleMixed");
        int presented = 0;
        ride.SessionEvent += (name, detail) =>
        {
            if (name == "hazard_onset" || name == "blind_spot_onset") presented++;
            if (blind && name.StartsWith("blind_spot_", StringComparison.Ordinal)) Log(name + " " + detail);
            if (Tracked.Contains(name) || CurbTracked.Contains(name) || MixedTracked.Contains(name)) Log(name + " " + detail);
            Geometry(ride, flow, name, detail);
        };
        string scenario = blind ? "blind_spot_pilot" : "mixed_hazards";
        var starts = events.Where(item => item.name == "study_pilot_start" &&
            item.fields.Contains($"scenario={scenario};")).ToArray();
        if (starts.Length == 0) throw new InvalidOperationException($"No recording was found for {scenario} in {directory}.");
        foreach (var start in starts)
        {
            string run = Field(start.fields, "run");
            string mode = Field(start.fields, "mode");
            string routeId = Field(start.fields, "route");
            bool guided = mode != "timed_free";
            var end = events.SingleOrDefault(item => item.name == "study_pilot_end" && Field(item.fields, "run") == run);
            if (end.fields == null)
            {
                Log($"Recorded run {run} skipped because its finish record is missing.");
                continue;
            }
            double seconds = Number(Field(end.fields, "active_s"));
            if (seconds < 10) continue;
            var trace = frames.Where(frame => frame.time >= start.time && frame.time <= end.time).ToArray();
            if (trace.Length < 2) throw new InvalidOperationException($"Run {run} has no recorded riding frames.");
            var snapshot = events.LastOrDefault(item => item.name == "settings_snapshot" && item.time <= start.time);
            string settingsJson = snapshot.fields != null
                ? JsonUtility.FromJson<RecordingSettings>(snapshot.fields.Trim('"').Replace("\"\"", "\"")).settingsJson
                : recordedSettings.settingsJson;
            if (!string.IsNullOrEmpty(settingsJson)) JsonUtility.FromJsonOverwrite(settingsJson, ride.Settings);
            Call(pilot, "PrepareRun", guided);
            int route = -1;
            if (mode == "rolling_phone")
                Call(ride.Navigation, "OpenRolling", int.Parse(routeId.Substring("rolling-".Length),
                    NumberStyles.HexNumber, CultureInfo.InvariantCulture));
            else if (guided)
            {
                Call(ride.Navigation, "OpenPlanner");
                var options = LegacyRoutes(ride, flow, routeId.EndsWith("-D", StringComparison.Ordinal));
                float planned = (float)Number(Field(start.fields, "planned_m"));
                route = Array.FindIndex(options, option => option.plan != null &&
                    (option.id == routeId || Mathf.Abs(option.plan.Length - planned) < .1f));
                if (route < 0) throw new InvalidOperationException($"Recorded route {routeId} ({planned:F1} m) is unavailable.");
                SelectLegacy(ride.Navigation, options[route]);
            }
            int caseArgument = Array.IndexOf(Environment.GetCommandLineArgs(), "-pilotReplayCase");
            if (caseArgument >= 0 && route + 1 != int.Parse(Environment.GetCommandLineArgs()[caseArgument + 1]))
            {
                Call(pilot, "Close", "recorded_replay_skipped");
                continue;
            }
            if (guided) Call(ride.Navigation, "BeginSelected");
            Set(ride, "Running", true);
            Call(ride.Navigation, "RideStarted");
            Call(pilot, "Started");
            Log($"Recorded run {run} {routeId}, {trace.Length} frames, {seconds:F1} active s, original {Field(end.fields, "hazards_presented")} events.");
            var tracker = typeof(RideTestSession).GetField("contacts", B).GetValue(ride);
            var previous = trace[0].pose;
            int frameIndex = 0, before = presented;
            var args = new object[] { dt, 0f };
            for (double t = 0; t < seconds; t += dt)
            {
                double at = trace[0].time + (trace[^1].time - trace[0].time) * t / seconds;
                while (frameIndex + 2 < trace.Length && trace[frameIndex + 1].time < at) frameIndex++;
                var sample = trace[frameIndex];
                var after = trace[frameIndex + 1];
                float fraction = Mathf.Clamp01((float)((at - sample.time) / Math.Max(.00001, after.time - sample.time)));
                var model = ride.Model;
                model.position = Vector3.Lerp(sample.pose, after.pose, fraction);
                model.yaw = Mathf.LerpAngle(sample.yaw, after.yaw, fraction);
                model.yawRate = Mathf.Lerp(sample.yawRate, after.yawRate, fraction);
                model.speed = Mathf.Lerp(sample.speed, after.speed, fraction);
                model.acceleration = Mathf.Lerp(sample.acceleration, after.acceleration, fraction);
                Set(ride, "CurrentInput", sample.input);
                ride.vehicleRoot.SetPositionAndRotation(model.position, Quaternion.Euler(0, model.yaw, 0));
                ride.headCamera.transform.SetPositionAndRotation(
                    ride.vehicleRoot.TransformPoint(Vector3.Lerp(sample.head, after.head, fraction)),
                    ride.vehicleRoot.rotation * Quaternion.Slerp(sample.view, after.view, fraction));
                foreach (var signal in signals) signal.Advance(dt);
                foreach (var car in fleet) if (car && car.isActiveAndEnabled) moveCar.Invoke(car, null);
                moveWalker.Invoke(walkers, null);
                Physics.SyncTransforms();
                Call(tracker, "ReleaseSeparated", model.position, dt);
                var contact = new object[] { previous, model.position, null };
                Call(tracker, "StopAtObstacle", contact);
                if (contact[2] is Collider hit) Call(ride, "RegisterContact", hit);
                args[1] = Vector3.Distance(previous, model.position);
                stepPilot.Invoke(pilot, args);
                Call(ride.Navigation, "FixedUpdate");
                previous = model.position;
            }
            Log($"Recorded run {run} replay presented {presented - before}.");
            Set(ride, "Running", false);
            Call(pilot, "Close", "recorded_replay_end");
        }
    }

    [Serializable]
    class RecordingSettings
    {
        public string settingsJson;
    }

    static void CheckBlindSpot(RideTestSession ride)
    {
        var pilot = Get(ride, "Pilot");
        var traffic = Object.FindFirstObjectByType<DistrictTrafficFlow>();
        var graph = ride.Navigation.graph;
        var signals = Object.FindObjectsByType<DistrictSignalController>(FindObjectsSortMode.None);
        Call(pilot, "ToggleBlindSpot");
        int encounters = 0, contacts = 0;
        ride.SessionEvent += (name, detail) =>
        {
            if (name.StartsWith("blind_spot_", StringComparison.Ordinal)) Log(name + " " + detail);
            if (name == "blind_spot_onset")
            {
                encounters++;
                if (!QualifiedMixedOnset(ride, traffic, detail))
                    throw new InvalidOperationException("A side pass was counted without the required mirror exposure.");
            }
            if (name == "blind_spot_contact")
            {
                contacts++;
                string speed = detail.Split(';').Single(field => field.StartsWith("speed_mps=")).Substring(10);
                if (float.Parse(speed, CultureInfo.InvariantCulture) > 6)
                    throw new InvalidOperationException("A side pass hit the rider without slowing down.");
            }
        };

        foreach (int side in new[] { -1, 1 })
        foreach (bool moveAcross in new[] { false, true })
        {
            Call(pilot, "Prepare", false);
            Set(ride, "Running", true);
            Call(pilot, "Started");
            var blind = pilot.GetType().GetField("blindSpot", B).GetValue(pilot);
            var (origin, heading, width) = FindBlindSpotLane(ride, blind, traffic, graph, side);
            int priorEncounters = encounters, priorContacts = contacts;
            float dt = Time.fixedDeltaTime;
            var bike = (CityTrafficVehicle)blind.GetType().GetField("scooter", B).GetValue(blind);
            var otherVehicles = traffic.vehicles.Concat(traffic.curbVehicles)
                .Where(vehicle => vehicle && vehicle != bike && vehicle.isActiveAndEnabled).ToArray();
            foreach (var other in otherVehicles) other.gameObject.SetActive(false);
            float nextDiagnostic = 1;
            for (float t = dt; t < 7.1f; t += dt)
            {
                Set(pilot, "ActiveSeconds", 11d + t);
                var before = ride.Model.position;
                var sideways = heading * Vector3.right * (side * width *
                    (moveAcross ? Mathf.SmoothStep(0, 1, Mathf.Clamp01((t - 2.6f) / 1.35f)) : 0));
                ride.Model.position = origin + heading * Vector3.forward * (5 * t) + sideways;
                ride.Model.yaw = heading.eulerAngles.y;
                ride.Model.speed = 5;
                Physics.SyncTransforms();
                Call(ride, "ResolveContacts", before, 5f, dt);
                ride.vehicleRoot.SetPositionAndRotation(ride.Model.position, heading);
                foreach (var signal in signals) signal.Advance(dt);
                Call(bike, "FixedUpdate");
                Physics.SyncTransforms();
                Call(blind, "Advance", 11d + t);
                if (t >= nextDiagnostic)
                {
                    var relative = Quaternion.Inverse(heading) * (bike.transform.position - ride.Model.position);
                    Log($"t={t:F1}, bike={bike.Speed:F2} m/s, offset={relative.x:F1},{relative.z:F1}");
                    nextDiagnostic++;
                }
                if (!(bool)Get(blind, "HasTarget")) break;
            }
            foreach (var other in otherVehicles) other.gameObject.SetActive(true);
            if (!moveAcross && (encounters != priorEncounters + 1 || contacts != priorContacts) ||
                encounters > priorEncounters + 1 || contacts > priorContacts + 1)
                throw new InvalidOperationException($"Side {side}, cross={moveAcross}: encounters {encounters - priorEncounters}, contacts {contacts - priorContacts}.");
            Log($"Verified side {side}, cross={moveAcross}, physical encounters={encounters - priorEncounters}, contacts={contacts - priorContacts}.");
            Set(ride, "Running", false);
            Call(pilot, "Close", "fixture_complete");
        }
    }

    static (Vector3 origin, Quaternion heading, float width) FindBlindSpotLane(RideTestSession ride,
        object blind, DistrictTrafficFlow traffic, RideNavigationGraph graph, int side)
    {
        var pending = new object[] { 11d, null };
        foreach (var lane in graph.lanes)
        {
            for (int i = 1; i < lane.path.Length - 1; i++)
            {
                var point = lane.path[i];
                if ((lane.path[^1] - point).sqrMagnitude < 30 * 30) continue;
                var forward = Vector3.ProjectOnPlane(lane.path[i + 1] - lane.path[i - 1], Vector3.up).normalized;
                if (forward.sqrMagnitude < .9f) continue;
                var heading = Quaternion.LookRotation(forward);
                ride.Model.position = point;
                ride.Model.yaw = heading.eulerAngles.y;
                ride.Model.yawRate = side * .18f;
                ride.Model.speed = 5;
                ride.vehicleRoot.SetPositionAndRotation(point, heading);
                Physics.SyncTransforms();
                blind.GetType().GetField("steeringSide", B).SetValue(blind, side);
                if (!(bool)Call(blind, "Predict", pending)) continue;
                var intent = pending[1];
                if (intent.GetType().GetField("kind", B).GetValue(intent).ToString() != "LaneChange") continue;
                var exit = intent.GetType().GetField("exit", B).GetValue(intent);
                float station = (float)Call(exit, "Nearest", point, 0f, float.PositiveInfinity, float.PositiveInfinity);
                var adjacent = (Vector3)Call(exit, "At", station);
                float width = Vector3.Dot(adjacent - point, heading * Vector3.right) * side;
                if (!(bool)Call(blind, "TryPrepare", intent, 11d)) continue;
                var bike = (CityTrafficVehicle)blind.GetType().GetField("scooter", B).GetValue(blind);
                if ((bool)Call(traffic, "StudyOvertakeClear", bike, bike.Progress, 24f) &&
                    (bool)Call(bike, "StudyCanApproach", bike.Progress, 24f)) return (point, heading, width);
                Call(blind, "Finish", 11d, "fixture_corridor_blocked");
                Call(bike, "ResetRoute");
                Physics.SyncTransforms();
            }
        }
        throw new InvalidOperationException($"No usable passing lane on side {side}.");
    }

    static void CheckNavigationReverse(RideTestSession ride)
    {
        var pilot = Get(ride, "Pilot");
        var navigation = ride.Navigation;
        Call(pilot, "PrepareRun", true);
        Call(navigation, "OpenPlanner");
        SelectLegacy(navigation, LegacyRoutes(ride, null, false)[2]);
        Call(navigation, "BeginSelected");
        Set(ride, "Running", true);
        var decision = navigation.Selected.Decisions[0];
        var wrong = decision.exits.Where((_, index) => index != decision.expectedExit).First();
        void Place(float distance, float speed, bool reverse)
        {
            ride.Model.position = wrong.position + wrong.direction * distance;
            ride.Model.yaw = Quaternion.LookRotation(wrong.direction * (reverse ? -1 : 1)).eulerAngles.y;
            ride.Model.speed = speed;
            Set(ride, "CurrentInput", new RideInputFrame { reverse = reverse ? 1 : 0 });
            Call(navigation, "FixedUpdate");
        }
        Place(-.7f, 0, true);
        Call(navigation, "RideStarted");
        Place(.2f, -.9f, true);
        Place(1.15f, -.9f, true);
        if ((int)Get(navigation, "WrongTurns") != 0 || (int)Get(navigation, "Replans") != 0)
            throw new InvalidOperationException("Backing through a side exit counted as a wrong turn.");
        Place(-.7f, 0, true);
        Place(.2f, 2, false);
        Place(.65f, 2, false);
        if ((int)Get(navigation, "WrongTurns") != 0)
            throw new InvalidOperationException("Clipping the side exit counted before the rider entered the street.");
        Place(1.2f, 2, false);
        Place(2f, 2, false);
        if ((int)Get(navigation, "WrongTurns") != 1 || (int)Get(navigation, "Replans") != 1)
            throw new InvalidOperationException("A committed forward wrong turn did not count and replan once.");
        Log($"PASS: backing across {decision.junction} scored zero; briefly clipping the exit scored zero; taking the wrong street scored one and replanned once.");
    }

    static void CheckCornerTraffic(RideTestSession ride)
    {
        var flow = Object.FindFirstObjectByType<DistrictTrafficFlow>();
        var actor = flow.cornerPedestrian;
        var fleet = flow.vehicles.Concat(flow.curbVehicles).ToArray();
        foreach (var car in fleet) car.gameObject.SetActive(false);
        foreach (var walker in flow.walking.walkers) walker.body.gameObject.SetActive(false);
        var type = typeof(RideTestSession).Assembly.GetType("AIT.Riding.RidePilotCornerCrossing");
        var lineType = typeof(RideTestSession).Assembly.GetType("AIT.Riding.NavigationLine");
        var corridor = Activator.CreateInstance(type, B, null, new object[] { ride, flow }, null);
        ride.Model.yaw = 0;
        if (!(bool)Call(corridor, "InForwardCorridor", Vector3.zero, new Vector3(2, 0, 13)) ||
            (bool)Call(corridor, "InForwardCorridor", Vector3.zero, new Vector3(13, 0, 3)) ||
            (bool)Call(corridor, "InForwardCorridor", Vector3.zero, new Vector3(0, 0, 24)))
            throw new InvalidOperationException("The pedestrian visibility check admitted a distant or perpendicular street.");
        Log("PASS: a forward pedestrian qualified for the visibility check; distant and perpendicular ones did not.");
        var options = from site in flow.cornerCrossings
                      where Vector3.Distance(site.path[0], site.conflict) > 10.9f
                      from vehicle in flow.vehicles
                      where vehicle.wheelbase > 2
                      select (site, vehicle);
        bool checkedGate = false;
        foreach (var (site, vehicle) in options)
        {
            var args = new object[] { site.conflict, site.approach, 0f };
            if (!(bool)Call(vehicle, "FindStudyProgress", args)) continue;
            float pinch = (float)args[2];
            float crossingEnd = Vector3.Distance(site.path[0], site.path[1]) + Vector3.Distance(site.path[1], site.path[2]);
            var line = Activator.CreateInstance(lineType, new object[] { site.path });
            var step = (Func<float, Vector3>)Delegate.CreateDelegate(typeof(Func<float, Vector3>), line, lineType.GetMethod("At", B));
            vehicle.gameObject.SetActive(true);
            Call(vehicle, "StageForStudy", Mathf.Repeat(pinch - 14, vehicle.Length), 0f);
            Call(vehicle, "ClearStudyCruise");
            Physics.SyncTransforms();
            var box = vehicle.GetComponent<BoxCollider>();
            bool oldWindowClear = Enumerable.Range(0, 22).All(i =>
            {
                var point = step(i * .2f * 2.55f) + Vector3.up * .5f;
                return (box.ClosestPoint(point) - point).sqrMagnitude > .63f * .63f;
            });
            if (!oldWindowClear || (bool)Call(flow, "CornerTrafficClear", line, 2.55f, crossingEnd, 0f))
            {
                vehicle.gameObject.SetActive(false);
                continue;
            }
            if (!checkedGate)
            {
                Log($"PASS: {site.id} reaches the conflict after {Vector3.Distance(site.path[0], site.conflict) / 2.55f:F1} s. " +
                    $"The stationary 4.2 s check would admit it; restart forecast for {vehicle.name} declined entry.");
                checkedGate = true;
            }

            // Place that vehicle's nose across the pedestrian's remaining route after a crossing has begun.
            Call(vehicle, "StageForStudy", Mathf.Max(0, pinch - 1.3f), 0f);
            float at = Mathf.Max(1, Vector3.Distance(site.path[0], site.conflict) - 1.65f);
            Vector3 position = step(at);
            var heading = (step(at + .2f) - position).normalized;
            ride.Model.position = site.conflict - site.approach * 8;
            ride.vehicleRoot.SetPositionAndRotation(ride.Model.position, Quaternion.LookRotation(site.approach));
            actor.gameObject.SetActive(true);
            actor.Place(position, Quaternion.LookRotation(heading), 0);
            var crossing = Activator.CreateInstance(type, B, null, new object[] { ride, flow }, null);
            void Assign(string field, object value) => type.GetField(field, B).SetValue(crossing, value);
            Assign("site", site);
            Assign("path", line);
            Assign("crossingEnd", crossingEnd);
            Assign("station", at);
            Assign("speed", 2.55f);
            Assign("targetSpeed", 2.55f);
            Assign("onset", 0d);
            Assign("blockedAt", -1d);
            bool recovered = false;
            void Measure(string name, string detail) { if (name == "corner_refuge_reached") recovered = true; }
            ride.SessionEvent += Measure;
            try
            {
                for (int i = 1; i <= 410 && (bool)Get(crossing, "Busy"); i++)
                    Call(crossing, "Step", i * (double)Time.fixedDeltaTime, false);
                if (recovered && actor.gameObject.activeSelf && (bool)Call(flow, "CornerRefugeClear", actor.transform.position) &&
                    (actor.transform.position - position).sqrMagnitude > .25f && (float)Call(flow, "FreeDistance", vehicle) > 2.5f)
                {
                    if (!flow.walking.walkers.Any(walker => walker.body == actor.transform)) continue;
                    var refuge = actor.transform.position;
                    Set(ride, "Running", true);
                    for (int i = 0; i < Mathf.CeilToInt(1.5f / Time.fixedDeltaTime); i++) Call(flow.walking, "FixedUpdate");
                    Set(ride, "Running", false);
                    float moved = Vector3.Distance(refuge, actor.transform.position);
                    if (moved < .65f) throw new InvalidOperationException($"Pedestrian stood still after reaching refuge at {site.id}.");
                    Log($"PASS: {site.id} cleared the lane of the stationary {vehicle.name}; same pedestrian walked another {moved:F2} m.");
                    return;
                }
            }
            finally
            {
                ride.SessionEvent -= Measure;
                actor.gameObject.SetActive(false);
                vehicle.gameObject.SetActive(false);
            }
        }
        throw new InvalidOperationException($"Crossing traffic fixture failed. Entry gate observed: {checkedGate}.");
    }

    static void ProbeCurbPedestrian(RideTestSession ride, object pilot, DistrictTrafficFlow traffic, DistrictPedestrianFlow pedestrians)
    {
        Set(ride, "Running", false);
        if (!(bool)Get(pilot, "CurbMergeEnabled")) Call(pilot, "ToggleCurbMerge");
        Call(pilot, "Prepare", false);
        Set(ride, "Running", true);
        Call(pilot, "Started");
        var scenario = Get(pilot, "CurbMerge");
        var choices = (IEnumerable)scenario.GetType().GetField("candidates", B).GetValue(scenario);
        var walker = pedestrians.walkers.First(item => item.body && item.body.gameObject.activeInHierarchy).body;
        var original = walker.position;
        string yielded = null;
        void Listen(string kind, string details)
        {
            if (kind == "curb_pedestrian_wait") yielded = details;
        }
        ride.SessionEvent += Listen;
        try
        {
            foreach (var choice in choices)
            {
                var type = choice.GetType();
                if (type.GetField("Mode", B).GetValue(choice).ToString() != "Abrupt") continue;
                var actor = (CityTrafficVehicle)type.GetField("Vehicle", B).GetValue(choice);
                var site = actor.curbMerge;
                if (!(bool)Call(traffic, "HazardPedestriansClear", site.path, Vector3.zero, 1.12f, 4.6f)) continue;
                for (float gap = 4; gap <= 34; gap += .25f)
                {
                    ride.Model.position = site.conflict - site.approach * gap;
                    ride.Model.yaw = Quaternion.LookRotation(site.approach).eulerAngles.y;
                    ride.Model.speed = 7.6f;
                    Set(ride, "CurrentInput", new RideInputFrame());
                    float contact = (float)Call(scenario, "Forecast", choice, false);
                    if (contact is < 1.05f or > 3.05f || (float)Call(scenario, "Forecast", choice, true) >= 0) continue;
                    walker.position = site.path[site.path.Length / 2];
                    Call(pilot, "Step", Time.fixedDeltaTime, 0f);
                    if (yielded == null || !yielded.Contains($"site={site.id};") || actor.Speed > 0 ||
                        (actor.transform.position - site.path[0]).sqrMagnitude > .0001f)
                        throw new InvalidOperationException("The curb car moved or failed to report the pedestrian blocking its merge.");
                    Log($"PASS: pedestrian placed across the prepared merge at {site.road}, {contact:F2} s predicted contact, car stayed parked.");
                    return;
                }
            }
            throw new InvalidOperationException("No prepared curb merge could be used for the pedestrian probe.");
        }
        finally
        {
            walker.position = original;
            ride.SessionEvent -= Listen;
            Set(ride, "Running", false);
            Call(pilot, "Close", "pedestrian_probe_finished");
        }
    }

    static Vector3 ShiftedPoint(Func<float, Vector3> pointAt, float station, float offset)
    {
        var direction = (pointAt(station + .65f) - pointAt(station - .4f)).normalized;
        return pointAt(station) + Vector3.Cross(Vector3.up, direction) * offset;
    }

    static bool FindObstacle(Func<float, Vector3> pointAt, float station, Vector3 midpoint, float lateral,
        out RaycastHit hit, out float distance)
    {
        Vector3 previous = midpoint;
        distance = 0;
        for (int look = 2; look <= 8; look += 2)
        {
            Vector3 next = ShiftedPoint(pointAt, station + look, lateral);
            Vector3 segment = next - previous;
            float length = segment.magnitude;
            if (length > .005f && Physics.SphereCast(previous + Vector3.up * .65f, .34f, segment / length, out hit,
                length, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore))
            {
                distance += hit.distance;
                return true;
            }
            distance += length;
            previous = next;
        }
        hit = default;
        return false;
    }

    static bool TryPass(RideTestSession ride, Func<float, Vector3> pointAt, float station, float lateral,
        float obstacleDistance, out float chosen)
    {
        float ramp = Mathf.Clamp(obstacleDistance - 1.1f, 1, 3.5f);
        foreach (float candidate in PassingOffsets)
        {
            if (Mathf.Abs(candidate - lateral) > .65f * ramp) continue;
            bool clear = true;
            for (float distance = .5f; distance <= obstacleDistance + 6; distance += .5f)
            {
                float next = station + distance;
                Vector3 side = Vector3.Cross(Vector3.up, (pointAt(next + .5f) - pointAt(next - .5f)).normalized);
                Vector3 point = pointAt(next) + side * Mathf.Lerp(lateral, candidate, distance / ramp);
                if (ride.roadNetwork.IsDrivable(point, .3f) && !Physics.CheckSphere(point + Vector3.up * .65f, .33f,
                    Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore)) continue;
                clear = false;
                break;
            }
            if (clear) { chosen = candidate; return true; }
        }
        chosen = lateral;
        return false;
    }
}

