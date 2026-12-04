using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using AIT.Riding;
using AIT.Riding.Editor;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using Object = UnityEngine.Object;

[InitializeOnLoad]
public static class NavigationDistrictHazardCheck
{
    const string Key = "AIT.HazardPlayCheck";
    const string Report = "Personal/NavigationDistrict/hazard-play-check.txt";
    static readonly FieldInfo Focus = typeof(RideTestSession).GetField("focus", BindingFlags.Instance | BindingFlags.NonPublic);
    static readonly List<string> results = new();
    static readonly List<(string name, string data)> events = new();
    static readonly (string id, float kph, float lead, bool response)[] cases =
    {
        ("HZ-S1", 18, 1.6f, true), ("HZ-S1", 31, 1.6f, false),
        ("HZ-S2", 18, 1.1f, false), ("HZ-J1", 18, 1.15f, true),
        ("HZ-W1", 30, 1.1f, true), ("HZ-E1", 30, 1.1f, true),
        ("HZ-E1", 33, 2f, true), ("HZ-N1", 22, 1.1f, true), ("HZ-M1", 24, 1.1f, true),
        ("HZ-N3", 20, 1.1f, true), ("HZ-K1", 21, 1.1f, true)
    };
    static RideTestSession ride;
    static RideHazardEvents hazards;
    static RideHazardSite site;
    static Gamepad pad;
    static float brake, steering, throttle, caseAt, onsetAt, slowGap;
    static double started;
    static int step = -1;
    static bool ready, staged, startedCase, captured, forceContactChecked, haveInputProfile;
    static int seen;
    static int normalAttempt;
    static readonly float[] normalDepartureDelays = { 4, 7, 2 };

    static NavigationDistrictHazardCheck()
    {
        EditorApplication.playModeStateChanged += state =>
        {
            if (state != PlayModeStateChange.EnteredPlayMode || !SessionState.GetBool(Key, false)) return;
            started = EditorApplication.timeSinceStartup;
            EditorApplication.update += Tick;
        };
    }

    public static void Run()
    {
        EditorSceneManager.OpenScene(RideScenes.NavigationDistrictPath);
        SessionState.SetBool(Key, true);
        FirstRideLaunch.PlayCurrentScene(RideDisplayMode.Desktop);
    }

    static void Tick()
    {
        try
        {
            Require(EditorApplication.timeSinceStartup - started < 95, $"Timeout at case {step}, {ride?.Status}");
            if (!ready)
            {
                ride = Object.FindFirstObjectByType<RideTestSession>();
                if (!ride || !ride.SetupUI) return;
                hazards = ride.Hazards;
                Require(hazards && hazards.Available && hazards.sites.Select(value => value.kind).Distinct().Count() == 4,
                    "The scene is missing its obstacle scenarios");
                Require(!ride.Settings.hazardEventsEnabled, "Hazards must start disabled");
                Require(hazards.sites.Any(value => value.indicate && value.actor.turnLamps.Length >= 2),
                    "The signalled cut-in is missing its amber turn lamps");
                foreach (var camera in Object.FindObjectsByType<Camera>(FindObjectsSortMode.None)) camera.enabled = false;
                foreach (var vehicle in hazards.traffic.vehicles) vehicle.gameObject.SetActive(false);
                foreach (var actor in hazards.traffic.pedestrians) actor.gameObject.SetActive(false);
                pad = InputSystem.AddDevice<Gamepad>("ObstacleCheckPad");
                pad.MakeCurrent();
                InputSystem.onBeforeUpdate += Feed;
                ride.SessionEvent += Record;
                ride.Settings.inputSource = RideInputSource.Gamepad;
                ride.Settings.inputTimeoutSeconds = 2;
                ride.Settings.mirrorsEnabled = false;
                ride.Settings.coastingDeceleration = 0;
                ride.Settings.quadraticDrag = 0;
                Time.timeScale = 2;
                ready = true;
            }
            Focus.SetValue(ride, true);
            if (!haveInputProfile)
            {
                var legacy = RideSettingsProfiles.FromJson("{\"profileVersion\":1}");
                Require(!legacy.hazardEventsEnabled && Mathf.Abs(legacy.hazardLeadSeconds - 1.1f) < .001f,
                    "An older profile does not pick up hazard defaults");
                Object.Destroy(legacy);
                haveInputProfile = true;
            }

            if (step == cases.Length) { CheckBackgroundActor(1); return; }
            if (step == cases.Length + 1) { CheckBackgroundActor(4); return; }
            if (step == cases.Length + 2) { CheckNormalRide(); return; }
            var scenario = step < 0 ? cases[0] : cases[step];
            if (!staged)
            {
                ride.ResetToStage(0);
                site = hazards.sites.Single(value => value.id == scenario.id);
                if (site.roadsideGroup != 0) site = SelectedMember(site.roadsideGroup);
                ride.Settings.maximumSpeedKph = scenario.kph;
                ride.Settings.hazardLeadSeconds = scenario.lead;
                if (step == 0)
                {
                    ride.SetupUI.Buttons.Single(button => button.name == "Settings").onClick.Invoke();
                    ride.SetupUI.Buttons.Single(button => button.name == "HazardEvents").onClick.Invoke();
                    Require(ride.Settings.hazardEventsEnabled, "The in-game settings switch did not enable hazards");
                }
                float far = site.rollDistance > 0 ? (scenario.lead > 1.5f ? 48 : 34) :
                    scenario.kph / 3.6f * (scenario.lead + 1.05f) + 1;
                if (site.acceleration > 0) far += Vector3.Distance(site.path[0], site.conflict);
                if (site.walkAlong != 0) far += 3;
                ride.Model.Reset(site.conflict - site.approach * far, Quaternion.LookRotation(site.approach).eulerAngles.y);
                brake = steering = 0;
                staged = true;
            }
            if (!startedCase)
            {
                if (!ride.TryStart()) return;
                events.Clear();
                startedCase = true;
                caseAt = Time.time;
                onsetAt = -1;
                captured = false;
                ride.Model.speed = scenario.kph / 3.6f;
                return;
            }
            if (step < 0)
            {
                Require(hazards.sites.All(value => !value.actor.gameObject.activeSelf), "A disabled obstacle is visible");
                Require(events.Count == 0, "A disabled event emitted telemetry");
                if (Time.time - caseAt > 3.2f)
                {
                    results.Add("The rider passed the site with the switch off and no actors or events activated.");
                    Next();
                }
                return;
            }
            var onset = events.FirstOrDefault(value => value.name == "hazard_onset");
            if (onset.name == null)
            {
                Require(ride.Running && Time.time - caseAt < 9,
                    $"{site.id} did not trigger at {scenario.kph:F0} km/h. Rider at {ride.Model.position:F2}, actor at {site.actor.transform.position:F2}, {ride.Status}");
                return;
            }
            if (onsetAt < 0)
            {
                onsetAt = Time.time;
                float lead = Number(onset.data, "projected_lead_s");
                float target = Number(onset.data, "target_lead_s");
                float window = site.acceleration > 0 || site.walkAlong != 0 ? .38f : .14f;
                Require(lead <= target + .006f && lead >= target - window - .006f, "Onset outside its lead window: " + onset.data);
                if (site.walkAlong != 0) Require(Number(onset.data, "walked_m") >= .65f, "Pedestrian crossed from a static pose");
                Require(Mathf.Abs(Number(onset.data, "speed_kph") - scenario.kph) < .1f, "Onset did not use actual riding speed");
                Require(Mathf.Abs(Number(onset.data, "cap_kph") - scenario.kph) < .1f, "Cap not recorded");
                if (step == 0) slowGap = Number(onset.data, "gap_m");
                if (step == 1) Require(Number(onset.data, "gap_m") > slowGap * 1.55f, "Higher speed did not produce earlier spatial onset");
                if (site.rollDistance > 0)
                    Require(Number(onset.data, "closing_mps") < scenario.kph / 3.6f - 1 &&
                        Vector3.Distance(site.actor.transform.position, site.path[0]) > 1.6f,
                        "The cut-in car was not already rolling before changing lanes");
                results.Add(onset.data);
            }
            if (scenario.response && Time.time - onsetAt > .23f)
            {
                brake = 1;
                steering = Time.time - onsetAt < .36f ? -.72f : 0;
            }
            var entry = events.FirstOrDefault(value => value.name == "hazard_lane_entry");
            if (!captured && entry.name != null)
            {
                if (step == 2 || step == 4)
                {
                    Vector3 eye = ride.Model.position + Vector3.up * 1.45f - site.approach * 1.1f;
                    UrbanVehiclePreviewBuilder.Capture(step == 2 ? "../NavigationDistrict/hazard-pedestrian.png" :
                        "../NavigationDistrict/hazard-cut-in.png", eye, site.actor.transform.position + Vector3.up * .8f, 57);
                }
                captured = true;
            }
            var end = events.FirstOrDefault(value => value.name == "hazard_end");
            if (end.name == null)
            {
                Require(Time.time - onsetAt < 10, "The hazard did not resolve: " + site.id);
                return;
            }
            float entryLimit = site.walkAlong != 0 || site.leadAdjustment > .5f ? 2.7f : 1.35f;
            Require(entry.name != null && Number(entry.data, "elapsed_s") <= entryLimit, "The obstacle did not enter the lane promptly: " + site.id);
            Require(events.Count(value => value.name == "hazard_onset") == 1, "Overlapping events");
            if (scenario.response)
            {
                foreach (var kind in new[] { "hazard_brake", "hazard_steer" })
                {
                    var response = events.Single(value => value.name == kind);
                    float elapsed = Number(response.data, "elapsed_s");
                    Require(elapsed > .15f && elapsed < .52f, "Reaction latency was not recorded from onset");
                }
            }
            if (end.data.Contains("outcome=contact")) forceContactChecked = true;
            Require(end.data.Contains("outcome=contact") || end.data.Contains("outcome=cleared"), "Unexpected obstacle outcome: " + end.data);
            if (site.rollDistance > 0)
                Require(Number(end.data, "elapsed_s") > scenario.lead * .8f, "The cut-in's rear gap did not preserve the lead time");
            results.Add(entry.data);
            results.Add(end.data);
            Next();
        }
        catch (Exception error) { Finish(error); }
    }

    static RideHazardSite SelectedMember(int group, bool conflict = true)
    {
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
        var states = (Array)typeof(RideHazardEvents).GetField("states", instance).GetValue(hazards);
        var selected = new List<RideHazardSite>();
        int count = 0;
        foreach (var state in states)
        {
            var type = state.GetType();
            var candidate = (RideHazardSite)type.GetField("site").GetValue(state);
            if (candidate.roadsideGroup != group) continue;
            count++;
            if ((bool)type.GetField("selected").GetValue(state) == conflict) selected.Add(candidate);
        }
        Require(count == 2 && selected.Count == 1, "A roadside pair must include a normal actor and a conflict candidate");
        return selected.Single();
    }

    static void CheckBackgroundActor(int group)
    {
        const float kph = 19;
        if (!staged)
        {
            ride.ResetToStage(0);
            site = SelectedMember(group, conflict: false);
            ride.Settings.maximumSpeedKph = kph;
            ride.Model.Reset(site.conflict - site.approach * 15, Quaternion.LookRotation(site.approach).eulerAngles.y);
            brake = steering = throttle = 0;
            staged = true;
        }
        if (!startedCase)
        {
            if (!ride.TryStart()) return;
            events.Clear();
            startedCase = true;
            caseAt = Time.time;
            ride.Model.speed = kph / 3.6f;
            return;
        }
        Require(ride.Running, "A background actor blocked its riding lane: " + site.id);
        if (Time.time - caseAt < 3.6f) return;
        Require(events.All(entry => entry.name != "hazard_onset" || !entry.data.Contains("site=" + site.id + ";")),
            "A background actor became a hazard: " + site.id);
        var travel = site.actor.transform.position - site.path[0];
        Require(site.walkAlong != 0 ? travel.magnitude > 2 && Vector3.Cross(travel, site.approach).magnitude < .1f
            : travel.sqrMagnitude < .0001f, "Background movement did not stay by the curb: " + site.id);
        results.Add($"{site.id} remained ordinary roadside activity ({travel.magnitude:F1} m of movement).");
        Next();
    }

    static void CheckNormalRide()
    {
        if (!staged)
        {
            foreach (var vehicle in hazards.traffic.vehicles) vehicle.gameObject.SetActive(true);
            foreach (var person in hazards.traffic.pedestrians) person.gameObject.SetActive(true);
            ride.ResetToStage(0);
            ride.Settings.maximumSpeedKph = 34;
            ride.Settings.hazardLeadSeconds = 1.1f;
            brake = steering = throttle = 0;
            staged = true;
        }
        if (!startedCase)
        {
            if (!ride.TryStart()) return;
            events.Clear();
            startedCase = true;
            caseAt = Time.time;
            return;
        }
        var onset = events.FirstOrDefault(value => value.name == "hazard_onset");
        if (onset.name == null)
        {
            float elapsed = Time.time - caseAt;
            if (!ride.Running || elapsed > 16)
            {
                var west = hazards.sites.Single(value => value.id == "HZ-W1");
                results.Add($"Full-traffic arrival blocked after a {normalDepartureDelays[normalAttempt]:F0} s departure delay. " +
                    $"Rider {ride.Model.position:F2}, cut-in car {west.actor.transform.position:F2}, {ride.Status}.");
                Require(++normalAttempt < normalDepartureDelays.Length, "No clear western approach with the full fleet enabled");
                ride.Pause("Obstacle validation");
                staged = startedCase = false;
                return;
            }
            throttle = elapsed >= normalDepartureDelays[normalAttempt] ? 1 : 0;
            return;
        }
        Require(onset.data.Contains("site=HZ-W1"), "Unexpected hazard on the normal western approach");
        results.Add($"The western cut-in fired from the normal start with the full NPC fleet after a {normalDepartureDelays[normalAttempt]:F0} s departure delay.");
        results.Add(onset.data);
        ride.Pause("Obstacle validation");
        VerifyAndFinish();
    }

    static float Number(string data, string key) =>
        float.Parse(data.Split(';').Single(field => field.StartsWith(key + "=", StringComparison.Ordinal))[(key.Length + 1)..],
            CultureInfo.InvariantCulture);

    static void Next()
    {
        ride.Pause("Obstacle validation");
        staged = startedCase = false;
        step++;
    }

    static void VerifyAndFinish()
    {
        Require(forceContactChecked, "No obstacle collision was recorded by a no-response ride");
        Require(seen == cases.Length + 1, "Unexpected number of obstacles fired");
        using var stream = File.Open(Path.Combine(ride.telemetry.OutputDirectory, "events.csv"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        var contents = reader.ReadToEnd();
        foreach (var name in new[] { "hazard_onset", "hazard_lane_entry", "hazard_brake", "hazard_steer", "hazard_end" })
            Require(contents.Contains(name), "Missing telemetry row: " + name);
        results.Add("Two speed caps used the same target time and different onset distances. The disabled switch, both cut-ins, all four kinds, reaction timing and contact telemetry passed.");
        Finish(null);
    }

    static void Record(string name, string detail)
    {
        if (!name.StartsWith("hazard_", StringComparison.Ordinal)) return;
        events.Add((name, detail));
        if (name == "hazard_onset") seen++;
    }

    static void Feed() => InputSystem.QueueStateEvent(pad, new GamepadState
    { leftTrigger = brake, rightTrigger = throttle, leftStick = new Vector2(steering, 0) });

    static void Require(bool ok, string reason) { if (!ok) throw new InvalidOperationException(reason); }

    static void Finish(Exception error)
    {
        EditorApplication.update -= Tick;
        SessionState.SetBool(Key, false);
        InputSystem.onBeforeUpdate -= Feed;
        if (ride) ride.SessionEvent -= Record;
        if (pad != null && pad.added) InputSystem.RemoveDevice(pad);
        File.WriteAllLines(Report, new[] { error == null ? "PASS" : "FAIL", error?.ToString() ?? "" }.Concat(results).Concat(
            error == null ? Array.Empty<string>() : events.Select(entry => entry.name + " " + entry.data)));
        if (error != null) Debug.LogException(error);
        EditorApplication.Exit(error == null ? 0 : 1);
    }
}
