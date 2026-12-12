using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using AIT.Riding;
using AIT.Riding.Authoring;
using AIT.Riding.Editor;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using Object = UnityEngine.Object;

[InitializeOnLoad]
public static class RideExperimentPilotCheck
{
    const string SessionKey = "AIT.ExperimentPilotCheck";
    const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
    static readonly List<(string name, string detail)> Events = new();
    static readonly List<string> Notes = new();
    static RideTestSession session;
    static Gamepad pad;
    static object pilot;
    static double timeout, pauseUntil, pausedSeconds, onsetTime;
    static Vector3 start;
    static float throttle, brake, minLeadSpeed;
    static CityTrafficVehicle lead;
    static CityTrafficVehicle firstLead;
    static Vector3 leadStart;
    static int phase;

    static RideExperimentPilotCheck()
    {
        EditorApplication.playModeStateChanged += state =>
        {
            if (state != PlayModeStateChange.EnteredPlayMode || !SessionState.GetBool(SessionKey, false)) return;
            timeout = EditorApplication.timeSinceStartup + 45;
            EditorApplication.update += Tick;
        };
    }

    public static void Run()
    {
        EditorSceneManager.OpenScene(RideScenes.DistrictRidePath);
        SessionState.SetBool(SessionKey, true);
        FirstRideLaunch.PlayCurrentScene(RideDisplayMode.Desktop);
    }

    static void Tick()
    {
        try
        {
            Require(EditorApplication.timeSinceStartup < timeout, $"Timed out at phase {phase}: {session?.Status}");
            if (!session)
            {
                session = Object.FindFirstObjectByType<RideTestSession>();
                if (!session || !session.SetupUI) { session = null; return; }
                pilot = typeof(RideTestSession).GetProperty("Pilot", Hidden).GetValue(session);
                session.SessionEvent += (name, detail) => Events.Add((name, detail));
                pad = InputSystem.AddDevice<Gamepad>("Experiment pilot check");
                pad.MakeCurrent();
                InputSystem.onBeforeUpdate += Feed;
                session.Settings.inputSource = RideInputSource.Gamepad;
                session.Settings.inputTimeoutSeconds = 2;
                session.Settings.phoneInFreeRide = true;
                session.Settings.mirrorsEnabled = false;
                foreach (var camera in Object.FindObjectsByType<Camera>(FindObjectsSortMode.None)) camera.enabled = false;
            }
            typeof(RideTestSession).GetField("focus", Hidden).SetValue(session, true);
            switch (phase)
            {
                case 0:
                    if (!session.Display.Ready || !session.CurrentInput.connected) return;
                    Click("ExperimentPilot");
                    Require(LimitSeconds == 300, "Default duration is not five minutes");
                    Click("PilotTimeDown");
                    Require(LimitSeconds == 270, "Duration decrease did not remove 30 seconds");
                    Click("PilotTimeUp");
                    Require(LimitSeconds == 300, "Duration increase did not add 30 seconds");
                    CheckKeyboardBrakes();
                    Click("PilotTimed");
                    start = session.Model.position;
                    Click("Start");
                    break;
                case 1:
                    if (!session.Running || ActiveSeconds < .18) return;
                    Require(!session.CanUseDistrictMap && !session.Navigation.ShowingFreeMap, "Free pilot exposes navigation");
                    throttle = .45f;
                    if (Vector3.Distance(start, session.Model.position) < .8f) return;
                    throttle = 0;
                    session.Pause("verification pause");
                    pausedSeconds = ActiveSeconds;
                    pauseUntil = EditorApplication.timeSinceStartup + 1;
                    break;
                case 2:
                    if (EditorApplication.timeSinceStartup < pauseUntil) return;
                    Require(!session.Running && ActiveSeconds == pausedSeconds, "Paused time entered the active clock");
                    Click("Start");
                    break;
                case 3:
                    if (!session.Running || ActiveSeconds <= pausedSeconds) return;
                    ReachLimit();
                    Require(!session.Running && !session.TryStart(), "Finished pilot could still ride");
                    Require(Count("study_pilot_start") == 1 && Count("study_pilot_end") == 1, "Resume logged an extra pilot");
                    Require(HasOutcome("duration_complete"), "Missing timed completion");
                    Click("PilotEnd");
                    SelectRollingRoute();
                    break;
                case 4:
                    if (!session.Running || ActiveSeconds < .18) return;
                    Require(session.Navigation.ShowingGuidance && !session.CanUseDistrictMap, "Timed phone guidance is unavailable");
                    CheckWrongTurn();
                    session.Pause("verification abort");
                    Click("PilotEnd");
                    Require(HasOutcome("operator_end"), "Missing route abort");
                    SelectRollingRoute();
                    break;
                case 5:
                    if (!session.Running) return;
                    ReachLimit();
                    Require(!session.Running && Count("study_pilot_start") == 3 && Count("study_pilot_end") == 3 &&
                        HasOutcome("time_limit"), "Timed navigation did not finish the pilot");
                    Click("PilotEnd");
                    SelectRollingRoute();
                    break;
                case 6:
                    if (!session.Running) return;
                    var firstLeg = session.Navigation.Selected;
                    CrossRouteGates();
                    Require(session.Navigation.Selected != firstLeg && session.Running && Count("navigation_leg_arrived") == 1,
                        "Arriving at the first destination did not select a next leg during the same run");
                    ReachLimit();
                    Require(!session.Running && Count("study_pilot_start") == 4 && Count("study_pilot_end") == 4 &&
                        HasOutcome("time_limit"), "Changing destination disrupted the timed pilot");
                    if (System.Environment.GetCommandLineArgs().Contains("-pilotNavigationOnly"))
                    {
                        Notes.Add("Reaching a destination selected a new leg without pausing or restarting the timed ride.");
                        Finish("PASS\n" + string.Join("\n", Notes));
                        return;
                    }
                    CheckGreenConflictRelease();
                    CheckGreenPassage();
                    Click("PilotEnd");
                    Click("PilotLeadBrake");
                    Require(GameObject.Find("Pilot event debug") == null, "Debug UI appeared before enabling it");
                    Click("PilotDebug");
                    Click("PilotTimed");
                    Click("Start");
                    break;
                case 7:
                    if (!session.Running || ActiveSeconds < .22) return;
                    StageLeadBrake();
                    firstLead = lead;
                    CheckRiderClearance();
                    Advance(13);
                    Require(Count("hazard_onset") == 1, "A valid same-lane lead could not be staged");
                    onsetTime = ActiveSeconds;
                    minLeadSpeed = lead.Speed;
                    break;
                case 8:
                    minLeadSpeed = Mathf.Min(minLeadSpeed, lead.Speed);
                    if (lead.Speed > 5.2f) return;
                    Require(Count("hazard_onset") == 1 && Vector3.Distance(leadStart, lead.transform.position) > .8f,
                        "The lead car failed to brake smoothly while continuing in lane");
                    Require((bool)typeof(CityTrafficVehicle).GetField("previousBrake", Hidden).GetValue(lead),
                        "The existing brake lamps did not activate");
                    Require(DebugCanvas.enabled && TargetCanvas.enabled &&
                        DebugCanvas.GetComponentInChildren<UnityEngine.UI.Text>().text.Contains(firstLead.name),
                        "Debug display failed to identify and mark the staged vehicle");
                    if (ActiveSeconds - onsetTime < .7) return;
                    Notes.Add($"Lead slowed from 6.5 to {lead.Speed:F2} m/s while moving along its existing route.");
                    brake = 1;
                    break;
                case 9:
                    Require(session.Running, "A heavy brake at the selected gap still contacted the lead");
                    minLeadSpeed = Mathf.Min(minLeadSpeed, lead.Speed);
                    if (session.Model.speed > .02f) return;
                    Require(HasHazardEvent("hazard_brake", 1, "input=1.00"), "The heavy brake was not recorded");
                    string release = Events.Single(e => e.name == "hazard_lead_release" &&
                        e.detail.Contains("run=5;") && e.detail.Contains("event=1;")).detail;
                    float releaseSpeed = ReadField(release, "lead_mps");
                    float releaseTime = ReadField(release, "since_onset_s");
                    Require(releaseTime <= 1.13f && minLeadSpeed > 2.1f && lead.Speed > releaseSpeed + .35f,
                        "The lead held the brakes, stopped rolling, or did not accelerate after releasing");
                    Notes.Add($"Lead released at {releaseTime:F2} s while still rolling at {releaseSpeed:F2} m/s, then accelerated to {lead.Speed:F2} m/s.");
                    Notes.Add("With a 0.7 s response delay, a heavy brake brought the rider to a stop without contact.");
                    brake = 0;
                    break;
                case 10:
                    if (session.CurrentInput.brake > .15f) return;
                    Advance(4.6f);
                    Require(HasHazardEvent("hazard_end", 1, "outcome=complete"), "First event did not finish normally");
                    StageLeadBrake(firstLead);
                    Advance(.3f);
                    Require(Count("hazard_onset") == 1, "A new event interrupted the cooldown");
                    StageLeadBrake();
                    Require(lead == firstLead, "Repeat-actor fixture did not place the first vehicle");
                    Advance(36);
                    Require(Count("hazard_onset") == 1, "The same actor was reused in a run");
                    StageLeadBrake(firstLead, riderOffset: 1.08f);
                    Advance(.3f);
                    Require(HasHazardEvent("hazard_onset", 2, "actor=" + lead.name), "A different second actor did not trigger");
                    break;
                case 11:
                    if (!TargetCanvas.enabled || !TargetCanvas.GetComponentInChildren<UnityEngine.UI.Text>().text.Contains("#2")) return;
                    session.Pause("lead-brake verification");
                    Require(Count("hazard_end") == 2 && HasHazardEvent("hazard_end", 2, "outcome=paused"),
                        "Pause failed to retire the braking event");
                    Click("PilotDebug");
                    Require(Count("hazard_debug_display") == 1, "Disabling the debug display during a run was not recorded");
                    Click("PilotEnd");
                    Click("PilotTimed");
                    Click("Start");
                    break;
                case 12:
                    if (!session.Running) return;
                    Require(!DebugCanvas.enabled && !TargetCanvas.enabled, "Debug graphics leaked into a run with debug disabled");
                    ReachLimit();
                    Require(Count("hazard_onset") == 2 && Events.Any(e => e.name == "hazard_not_presented" &&
                        e.detail.Contains("run=6;") && e.detail.Contains("reason=no_eligible_lead")),
                        "A trial without an eligible vehicle did not record non-presentation");
                    Require(Events.Any(e => e.name == "hazard_search_summary" && e.detail.Contains("Triggered=2")),
                        "The trial did not emit its search diagnostics");
                    Click("PilotEnd");
                    Click("PilotTimed");
                    Click("Start");
                    break;
                case 13:
                    if (!session.Running || ActiveSeconds < .22) return;
                    StageLeadBrake();
                    Advance(13);
                    Require(Count("hazard_onset") == 3, "The light-braking control could not start");
                    onsetTime = ActiveSeconds;
                    break;
                case 14:
                    Require(session.Running, "The rider hit the lead before the light-brake response window");
                    if (ActiveSeconds - onsetTime < .7) return;
                    brake = .32f;
                    break;
                case 15:
                    if (session.Running && ActiveSeconds - onsetTime < 4.5) return;
                    Require(HasHazardEvent("hazard_brake", 1, "run=7;") &&
                        HasHazardEvent("hazard_end", 1, "outcome=contact"),
                        "The same gap was avoidable with light braking");
                    Notes.Add("At the same selected gap and response delay, light braking led to contact.");
                    brake = 0;
                    Click("PilotEnd");
                    Click("Back");
                    Require(session.CanUseDistrictMap && session.Settings.phoneInFreeRide, "Leaving pilot changed normal ride settings");
                    var lines = Notes.Concat(Events.Where(e => e.name.StartsWith("study_pilot_") || e.name.StartsWith("hazard_"))
                        .Select(e => e.name + " " + e.detail));
                    Finish("PASS\n" + string.Join("\n", lines));
                    return;
            }
            phase++;
        }
        catch (Exception error)
        {
            Finish("FAIL\n" + error);
        }
    }

    static void SelectRollingRoute()
    {
        Click("PilotRoute");
        Require(session.Navigation.CanLaunch && session.Navigation.Mode == RideNavigationMode.Phone,
            "Timed phone route failed to plan");
        var plan = session.Navigation.Selected;
        Require(plan.Length is >= 95 and <= 340 && plan.Decisions.Any(decision => decision.turn != 0) &&
            plan.Path.All(point => session.roadNetwork.IsDrivable(point, .04f)), "Invalid first leg");
        Notes.Add($"First leg: {plan.Length:F0} m, {plan.Decisions.Count(decision => decision.turn != 0)} turns.");
        Click("NavigationStart");
    }

    static double ActiveSeconds => (double)pilot.GetType().GetProperty("ActiveSeconds", Hidden).GetValue(pilot);
    static int LimitSeconds => (int)pilot.GetType().GetProperty("LimitSeconds", Hidden).GetValue(pilot);
    static Canvas DebugCanvas => GameObject.Find("Pilot event debug").GetComponent<Canvas>();
    static Canvas TargetCanvas => session.vehicleRoot.Find("Pilot event target").GetComponent<Canvas>();
    static void ReachLimit() => Advance(LimitSeconds + .05f - (float)ActiveSeconds);
    static void Advance(float seconds) => pilot.GetType().GetMethod("Step", Hidden).Invoke(pilot, new object[] { seconds, 0f });

    static void StageLeadBrake(CityTrafficVehicle excluded = null, float riderOffset = 0)
    {
        var flow = Object.FindFirstObjectByType<DistrictTrafficFlow>();
        var type = typeof(CityTrafficVehicle);
        object hazard = pilot.GetType().GetProperty("LeadBrake", Hidden).GetValue(pilot);
        var window = hazard.GetType().GetMethod("BrakeWindow", Hidden);
        session.Model.speed = 6.5f;
        foreach (var vehicle in flow.vehicles)
        {
            if (vehicle == excluded || vehicle.GetComponent<BoxCollider>().size.x < 1.2f) continue;
            var collider = vehicle.GetComponent<BoxCollider>();
            for (float s = 12; s < vehicle.Length - 20; s += 3)
            {
                vehicle.Sample(s, out var axle, out float yaw, out _);
                var heading = Quaternion.Euler(0, yaw, 0);
                var point = axle - heading * Vector3.forward * vehicle.rearAxleZ;
                type.GetProperty("Progress").GetSetMethod(true).Invoke(vehicle, new object[] { s });
                type.GetProperty("Speed").GetSetMethod(true).Invoke(vehicle, new object[] { 6.5f });
                vehicle.SetPose(s);
                if (!(bool)type.GetMethod("ClearStraightAhead", Hidden).Invoke(vehicle, null)) continue;
                var (min, max) = ((float, float))window.Invoke(hazard, new object[] { vehicle });
                if (min >= max) continue;
                float gap = (min + max) * .5f;
                var rider = point + heading * (collider.center - Vector3.forward * (collider.size.z * .5f + gap + .33f) +
                    Vector3.right * riderOffset);
                if (!Enumerable.Range(0, 18).All(metre =>
                    session.roadNetwork.IsDrivable(rider + heading * Vector3.forward * metre, .45f))) continue;
                // Keep the real authored lane and car. Isolate the two road users for the deterministic fixture.
                foreach (var other in flow.vehicles) other.gameObject.SetActive(other == vehicle);
                foreach (var walker in flow.walking.walkers) walker.body.gameObject.SetActive(false);
                session.Model.Reset(rider, yaw);
                session.Model.speed = 6.5f;
                session.vehicleRoot.SetPositionAndRotation(rider, heading);
                Physics.SyncTransforms();
                lead = vehicle;
                leadStart = lead.transform.position;
                return;
            }
        }
        throw new InvalidOperationException("No straight real road for the lead-brake fixture");
    }

    static void CheckKeyboardBrakes()
    {
        var keyboard = InputSystem.AddDevice<Keyboard>("Brake mapping check");
        var probe = new GameObject("Brake mapping check").AddComponent<RideInput>();
        probe.settings = ScriptableObject.CreateInstance<RideTestSettings>();
        probe.settings.inputSource = RideInputSource.Keyboard;
        try
        {
            keyboard.MakeCurrent();
            probe.SignedSpeed = 6.5f;
            InputState.Change(keyboard, new KeyboardState(Key.S));
            var light = probe.ReadInput();
            Require(light.brake is > .3f and < .4f && light.reverse == 0, "S does not select light forward braking");
            InputState.Change(keyboard, new KeyboardState(Key.S, Key.Space));
            var heavy = probe.ReadInput();
            Require(heavy.brake == 1 && !heavy.stopHeld && heavy.reverse == 0, "Space did not select a physical heavy brake");
            probe.SignedSpeed = 0;
            InputState.Change(keyboard, new KeyboardState(Key.S));
            var reverse = probe.ReadInput();
            Require(reverse.brake == 0 && reverse.reverse == 1, "S did not engage reverse after stopping");
            Notes.Add("Keyboard light brake, full brake without pause, and reverse after stopping all passed.");
        }
        finally
        {
            InputSystem.RemoveDevice(keyboard);
            Object.Destroy(probe.settings);
            Object.Destroy(probe.gameObject);
        }
    }

    static void CheckRiderClearance()
    {
        var flow = Object.FindFirstObjectByType<DistrictTrafficFlow>();
        var free = typeof(DistrictTrafficFlow).GetMethod("FreeDistance", Hidden);
        var before = session.Model.position;
        var box = lead.GetComponent<BoxCollider>();
        try
        {
            var edge = Vector3.forward * (box.size.z * .5f + .75f);
            session.Model.position = box.transform.TransformPoint(box.center + edge);
            Require((float)free.Invoke(flow, new object[] { lead }) <= .01f,
                "A close rider ahead did not stop the car");
            session.Model.position = box.transform.TransformPoint(box.center - edge);
            Require((float)free.Invoke(flow, new object[] { lead }) > 1,
                "A close rider behind prevented the car from moving away");
        }
        finally
        {
            session.Model.position = before;
        }
    }

    static void CheckGreenConflictRelease()
    {
        var flow = Object.FindFirstObjectByType<DistrictTrafficFlow>();
        var vehicleType = typeof(CityTrafficVehicle);
        var limitMethod = vehicleType.GetMethod("DistrictTravelLimit", Hidden);
        var clearanceMethod = typeof(DistrictTrafficFlow).GetMethod("ConflictCleared", Hidden);
        var controllers = flow.vehicles.SelectMany(car => car.turns
            .Where(turn => turn.signal && !string.IsNullOrEmpty(turn.signalStream))
            .Select(turn => (car, turn))).GroupBy(item => item.turn.signal);
        var changed = flow.vehicles.Where(car => car.gameObject.activeSelf).ToArray();
        var walkers = flow.walking.walkers.Where(walker => walker.body.gameObject.activeSelf).ToArray();
        foreach (var walker in walkers) walker.body.gameObject.SetActive(false);
        var oldRider = session.Model.position;
        var oldYaw = session.Model.yaw;
        session.Model.Reset(Vector3.one * 10000, 0);
        try
        {
            foreach (var group in controllers)
            {
                var signal = group.Key;
                var green = group.Where(item => signal.TryGetApproach(item.turn.signalApproach, out var approach) &&
                    approach.group == DistrictSignalGroup.A).ToArray();
                foreach (var (clearing, turning) in green.Where(item => item.turn.direction != 0))
                foreach (var (entering, straight) in green.Where(item => item.car != clearing && item.turn.direction == 0 &&
                    item.turn.signalApproach != turning.signalApproach &&
                    Array.IndexOf(item.turn.signalConflicts, turning.signalStream) >= 0))
                {
                    float before = turning.stop + .35f;
                    float after = turning.clear - .15f;
                    if (Cleared(before) || !Cleared(after)) continue;
                    while (after - .3f > before && Cleared(after - .3f)) after -= .3f;
                    foreach (var car in flow.vehicles) car.gameObject.SetActive(car == clearing);
                    float originalOffset = signal.offset;
                    signal.offset = 0;
                    signal.ResetCycle();
                    signal.offset = originalOffset;
                    Place(clearing, turning.stop);
                    if (Limit(clearing, turning) <= .1f) continue;
                    entering.gameObject.SetActive(true);
                    Place(clearing, before, speed: 0);
                    if (straight.stop < 6) continue;
                    Place(entering, straight.stop - 6, 7);
                    Require(Limit(entering, straight) <= 6.01f,
                        "Green conflict was ignored until the last few metres");
                    Place(entering, straight.stop);
                    if (Limit(entering, straight) > .01f) continue;
                    Place(clearing, after);
                    if (Limit(entering, straight) <= .1f) continue;
                    Require(clearing.Progress < turning.clear && signal.ReadSignal(straight.signalApproach) == PreviewSignalColour.Green,
                        "The follower was released only after the full junction or on a different phase");
                    signal.Advance(signal.phaseA.Green + signal.phaseA.Amber + signal.phaseA.Clearance + .5f);
                    Require(signal.ReadSignal(straight.signalApproach) == PreviewSignalColour.Red &&
                        signal.approaches.All(approach => signal.ReadSignal(approach.id) == PreviewSignalColour.Red),
                        "Early conflict release also released signal phase clearance");
                    signal.Advance(2);
                    Require(signal.approaches.Any(approach => approach.group == DistrictSignalGroup.B &&
                        signal.ReadSignal(approach.id) == PreviewSignalColour.Green),
                        "An unfinished movement prevented the signal from switching phases");
                    Notes.Add($"Green at {signal.junctionId}: straight path yielded while the turn still conflicted, then proceeded with " +
                        $"{turning.clear - clearing.Progress:F2} m left in the turning vehicle's reservation.");
                    return;

                    bool Cleared(float station) => (bool)clearanceMethod.Invoke(flow, new object[] { entering, straight, clearing, turning, station });
                }
            }
            throw new InvalidOperationException("No authored green-light turning conflict could be verified before full clearance");
        }
        finally
        {
            foreach (var car in flow.vehicles) car.gameObject.SetActive(Array.IndexOf(changed, car) >= 0);
            foreach (var walker in walkers) walker.body.gameObject.SetActive(true);
            session.Model.Reset(oldRider, oldYaw);
        }

        float Limit(CityTrafficVehicle car, CityTrafficTurn turn) => (float)limitMethod.Invoke(car, new object[] { turn, 0f });

        void Place(CityTrafficVehicle car, float station, float speed = 4) => PlaceTraffic(car, station, speed);
    }

    static void CheckGreenPassage()
    {
        var flow = Object.FindFirstObjectByType<DistrictTrafficFlow>();
        var vehicleType = typeof(CityTrafficVehicle);
        var limitMethod = vehicleType.GetMethod("DistrictTravelLimit", Hidden);
        var clearanceMethod = typeof(DistrictTrafficFlow).GetMethod("PassageClear", Hidden);
        var distanceMethod = typeof(DistrictTrafficFlow).GetMethod("FreeDistance", Hidden);
        var changed = flow.vehicles.Where(car => car.gameObject.activeSelf).ToArray();
        var walkers = flow.walking.walkers.Where(walker => walker.body.gameObject.activeSelf).ToArray();
        var oldRider = session.Model.position;
        var oldYaw = session.Model.yaw;
        foreach (var walker in walkers) walker.body.gameObject.SetActive(false);
        session.Model.Reset(Vector3.one * 10000, 0);
        int obstructedPlacements = 0;
        try
        {
            foreach (var car in flow.vehicles)
            foreach (var turn in car.turns.Where(t => t.signal && t.direction == 0 && t.stop > 8 &&
                t.signal.TryGetApproach(t.signalApproach, out var arm) && arm.group == DistrictSignalGroup.A))
            {
                foreach (var actor in flow.vehicles) actor.gameObject.SetActive(actor == car);
                vehicleType.GetMethod("ReleaseReservation", Hidden).Invoke(car, null);
                float offset = turn.signal.offset;
                turn.signal.offset = 0;
                turn.signal.ResetCycle();
                turn.signal.offset = offset;
                PlaceTraffic(car, turn.stop - 6, 7);
                Require(Limit() > 6.1f && !(DistrictSignalController)vehicleType.GetField("reservedSignal", Hidden).GetValue(car),
                    "Unobstructed traffic stopped on green or reserved from too far away");

                PlaceTraffic(car, turn.stop, 4);
                var leader = flow.vehicles.First(actor => actor != car);
                leader.gameObject.SetActive(true);
                for (float extra = 1; extra <= 3.5f; extra += .25f)
                {
                    car.Sample(turn.end + extra, out var axle, out float yaw, out _);
                    var rotation = Quaternion.Euler(0, yaw, 0);
                    leader.transform.SetPositionAndRotation(axle - rotation * Vector3.forward * leader.rearAxleZ, rotation);
                    SetSpeed(leader, 0);
                    if (Passage()) continue;
                    obstructedPlacements++;
                    Require(Limit() <= .01f, "The car entered behind a stationary vehicle blocking the exit");
                    SetSpeed(leader, 4);
                    var trafficRoom = vehicleType.GetField("trafficRoom", Hidden);
                    trafficRoom.SetValue(leader, 0f);
                    if (Passage()) continue;
                    Require(Limit() <= .01f, "The car entered behind traffic with no space to clear the exit");
                    trafficRoom.SetValue(leader, 10f);
                    if (!Passage()) continue;

                    var walker = walkers[0];
                    var walkerPosition = walker.body.position;
                    car.Sample(turn.stop + 2, out var crossing, out _, out _);
                    walker.body.position = crossing;
                    walker.body.gameObject.SetActive(true);
                    Require(Limit() <= .01f, "The car entered with a pedestrian in its path");
                    walker.body.gameObject.SetActive(false);
                    walker.body.position = walkerPosition;
                    Require(Limit() > .1f, "The car stopped on green for a moving leader in the outgoing lane");
                    Notes.Add($"Green at {turn.signal.junctionId}: clear approach flowed without an early reservation, and the car followed the moving exit traffic after yielding to a blocked exit and a pedestrian.");
                    return;
                }

                float Limit() => (float)limitMethod.Invoke(car, new object[] { turn, 0f });
                bool Passage()
                {
                    distanceMethod.Invoke(flow, new object[] { car });
                    return (bool)clearanceMethod.Invoke(flow, new object[] { car, turn.clear, turn });
                }
            }
            throw new InvalidOperationException($"No authored intersection allowed a moving leader among {obstructedPlacements} blocked exit placements");
        }
        finally
        {
            foreach (var car in flow.vehicles) car.gameObject.SetActive(Array.IndexOf(changed, car) >= 0);
            foreach (var walker in walkers) walker.body.gameObject.SetActive(true);
            session.Model.Reset(oldRider, oldYaw);
        }
    }

    static void PlaceTraffic(CityTrafficVehicle car, float station, float speed)
    {
        typeof(CityTrafficVehicle).GetProperty("Progress").GetSetMethod(true).Invoke(car, new object[] { station });
        SetSpeed(car, speed);
        car.SetPose(station);
    }

    static void SetSpeed(CityTrafficVehicle car, float speed) =>
        typeof(CityTrafficVehicle).GetProperty("Speed").GetSetMethod(true).Invoke(car, new object[] { speed });

    static bool HasOutcome(string outcome) =>
        Events.Any(e => e.name == "study_pilot_end" && e.detail.Contains("result=" + outcome));
    static bool HasHazardEvent(string name, int index, string field) =>
        Events.Any(e => e.name == name && e.detail.Contains($"event={index};") && e.detail.Contains(field));
    static float ReadField(string detail, string field) => float.Parse(
        detail.Split(';').Single(entry => entry.StartsWith(field + "=", StringComparison.Ordinal)).Substring(field.Length + 1),
        CultureInfo.InvariantCulture);
    static int Count(string name) => Events.Count(e => e.name == name);

    static void CheckWrongTurn()
    {
        var navigation = session.Navigation;
        var old = navigation.Selected;
        var type = typeof(RideNavigationTrial);
        var replan = typeof(RideNavigationGraph).GetMethod("Replan", Hidden);
        foreach (var decision in old.Decisions)
        {
            for (int i = 0; i < decision.exits.Length; i++)
            {
                if (i == decision.expectedExit) continue;
                var wrong = decision.exits[i];
                var point = wrong.position + wrong.direction;
                var alternative = (RideNavigationPlan)replan.Invoke(navigation.graph, new object[] { decision, i, point, wrong.direction, old, -1 });
                if (alternative == null) continue;
                int turns = (int)type.GetProperty("TurnsTaken", Hidden).GetValue(navigation);
                int wrongTurns = (int)type.GetProperty("WrongTurns", Hidden).GetValue(navigation);
                CrossGate(wrong);
                session.Model.Reset(point, Quaternion.LookRotation(wrong.direction).eulerAngles.y);
                type.GetMethod("FixedUpdate", Hidden).Invoke(navigation, null);
                var destination = typeof(RideNavigationPlan).GetProperty("Destination", Hidden);
                Require(navigation.Selected != old && session.Running && navigation.ShowingGuidance &&
                    (Vector3)destination.GetValue(navigation.Selected) == (Vector3)destination.GetValue(old),
                    "The phone did not replace the route to its original destination after the wrong exit");
                Require(Events.Any(e => e.name == "navigation_replan" &&
                    e.detail.Contains($"wrong_turns={wrongTurns + 1}, total_turns={turns + 1}")),
                    "The wrong turn count did not survive the replan");
                Notes.Add($"A wrong exit replanned from the taken road ({navigation.Selected.Length:F0} m remaining) and retained the destination.");
                return;
            }
            CrossGate(decision.exits[decision.expectedExit]);
        }
        throw new InvalidOperationException("No recoverable wrong exit on the generated route fixture");
    }

    static void CrossGate(RideNavigationExit gate)
    {
        var type = typeof(RideNavigationTrial);
        type.GetField("previousPosition", Hidden).SetValue(session.Navigation, gate.position - gate.direction * .08f);
        session.Model.Reset(gate.position + gate.direction * .08f, Quaternion.LookRotation(gate.direction).eulerAngles.y);
        type.GetMethod("FixedUpdate", Hidden).Invoke(session.Navigation, null);
    }

    static void CrossRouteGates()
    {
        var navigation = session.Navigation;
        foreach (var decision in navigation.Selected.Decisions)
            CrossGate(decision.exits[decision.expectedExit]);
        CrossGate((RideNavigationExit)typeof(RideNavigationTrial).GetField("finishGate", Hidden).GetValue(navigation));
    }

    static void Click(string id)
    {
        var button = session.SetupUI.Buttons.Single(b => b.name == id);
        Require(button.interactable, "Unavailable button: " + id);
        button.onClick.Invoke();
    }

    static void Feed()
    {
        if (pad != null && pad.added)
            InputSystem.QueueStateEvent(pad, new GamepadState { rightTrigger = throttle, leftTrigger = brake });
    }

    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    static void Finish(string result)
    {
        const string output = "Personal/DistrictAuthoring/experiment-pilot-check.txt";
        Directory.CreateDirectory(Path.GetDirectoryName(output));
        File.WriteAllText(output, result);
        EditorApplication.Exit(result.StartsWith("PASS") ? 0 : 1);
    }
}
