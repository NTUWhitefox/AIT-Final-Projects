using System;
using System.Collections.Generic;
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
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.UI;
using Object = UnityEngine.Object;

[InitializeOnLoad]
public static class NavigationPilotPlayCheck
{
    const string Key = "AIT.NavigationPilot.PlayCheck";
    const string Output = "Personal/NavigationDistrict";
    static readonly FieldInfo Focus = typeof(RideTestSession).GetField("focus", BindingFlags.Instance | BindingFlags.NonPublic);
    static readonly List<(string kind, string detail)> Events = new List<(string, string)>();
    static RideTestSession session;
    static Gamepad gamepad;
    static int step, gate;
    static bool brake;
    static double started;
    static Vector3 start;
    static RideNavigationPlan plan;
    static string profile;

    static NavigationPilotPlayCheck()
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
        var traffic = Object.FindFirstObjectByType<DistrictTrafficFlow>();
        if (traffic) traffic.gameObject.SetActive(false);
        SessionState.SetBool(Key, true);
        FirstRideLaunch.PlayCurrentScene(RideDisplayMode.Desktop);
    }

    static void Tick()
    {
        try
        {
            Require(EditorApplication.timeSinceStartup - started < 90, $"Timed out at step {step}, gate {gate}: {session?.Status}");
            if (!session)
            {
                session = Object.FindFirstObjectByType<RideTestSession>();
                if (!session || session.SetupUI == null) return;
                Require(session.Navigation, "Missing navigation pilot");
                session.SessionEvent += Record;
                gamepad = InputSystem.AddDevice<Gamepad>("NavigationPilotCheckPad");
                gamepad.MakeCurrent();
                InputSystem.onBeforeUpdate += Feed;
                session.Settings.inputSource = RideInputSource.Gamepad;
                session.Settings.mirrorsEnabled = false;
            }
            Focus.SetValue(session, true);
            var trial = session.Navigation;
            var cockpit = session.GetComponent<RidePresentation>();
            switch (step)
            {
                case 0:
                    Require(session.SetupUI.Buttons.Select(b => b.name).SequenceEqual(new[] { "Start", "NavigationTest", "FixedRouteTest", "Settings" }),
                        "Unexpected landing page actions");
                    int stops = trial.graph.stops.Length;
                    for (int origin = 0; origin < stops; origin++)
                        for (int end = 0; end < stops; end++)
                            if (end != origin)
                                Require(trial.graph.Plan(origin, end) != null, $"No connected route {origin + 1} to {end + 1}");
                    Click("Settings");
                    Require(!session.SetupUI.Buttons.Any(b => b.name == "Start"), "Riding action leaked into settings");
                    var scroll = session.SetupUI.GetComponentInChildren<ScrollRect>();
                    Require(scroll && scroll.content.Find("HeadingUp") && scroll.content.Find("SpeedLimitPlus"),
                        "Navigation and riding controls did not share one scroll view");
                    Canvas.ForceUpdateCanvases();
                    Require(!Button("HeadingUp").image.canvasRenderer.cull, "Navigation switches are outside the initial viewport");
                    Click("ScrollDown");
                    Require(scroll.verticalNormalizedPosition < .95f, "Settings did not scroll down");
                    Click("ScrollUp");
                    Click("FreeRidePhone");
                    Click("HeadingUp");
                    Click("NavigationMount");
                    scroll.verticalNormalizedPosition = 0;
                    Canvas.ForceUpdateCanvases();
                    Require(!Button("NewProfile").image.canvasRenderer.cull, "Profile controls are outside the final viewport");
                    string[] before = RideSettingsProfiles.Names();
                    Click("NewProfile");
                    profile = RideSettingsProfiles.Names().Except(before).Single();
                    var saved = RideSettingsProfiles.Load(profile);
                    Require(saved.phoneInFreeRide && saved.navigationHeadingUp && saved.navigationPhoneSide == RidePhoneSide.Right,
                        "Navigation settings did not save with the riding profile");
                    Object.Destroy(saved);
                    Click("Back");
                    Click("Start");
                    break;
                case 1:
                    if (!session.Running || !trial.rightPhone.Find("Display").gameObject.activeInHierarchy) return;
                    Require(trial.ShowingFreeMap && !trial.ShowingGuidance &&
                        trial.rightPhone.GetComponentsInChildren<Text>().Any(label => label.text == "目前位置"),
                        "Free riding did not show the current position only");
                    session.Model.yaw = 93;
                    break;
                case 2:
                    var mapAngle = trial.rightPhone.GetComponentInChildren<RawImage>().rectTransform.localEulerAngles.z;
                    if (Mathf.Abs(Mathf.DeltaAngle(mapAngle, session.Model.yaw)) > .1f) return;
                    session.Pause("Opening navigation planner");
                    start = session.Model.position;
                    Click("NavigationTest");
                    Canvas.ForceUpdateCanvases();
                    for (int number = 10; number <= trial.graph.stops.Length; number++)
                    {
                        var label = Button($"RoutePin{number}").GetComponentInChildren<Text>();
                        Require(label.text == number.ToString() && label.preferredWidth <= label.rectTransform.rect.width &&
                            label.cachedTextGenerator.vertexCount >= 8, $"Map pin {number} is clipped");
                    }
                    Require(!Button("NavigationStart").interactable, "Start was enabled before choosing points");
                    Click("RoutePin9");
                    Click("RoutePin9");
                    Require(!Button("NavigationStart").interactable, "Same-point route can be started");
                    Click("RoutePin8");
                    Click("NavigationMemory");
                    VerifyPreview(trial);
                    plan = trial.Selected;
                    Require(plan.Decisions.Length > 0 && Vector3.Distance(start, plan.Path[0]) > 1,
                        "The test route needs a decision and a different starting point");
                    Click("NavigationStart");
                    break;
                case 3:
                    if (!session.Running || !trial.rightPhone.gameObject.activeSelf ||
                        trial.rightPhone.Find("Display").gameObject.activeSelf) return;
                    Require(Vector3.Distance(plan.Path[0], session.Model.position) < .02f, "Start did not teleport to the selected lane");
                    Require(!trial.ShowingGuidance && trial.rightPhone.gameObject.activeSelf &&
                        !trial.rightPhone.Find("Display").gameObject.activeSelf, "Preview-only trial exposed live guidance");
                    Require(trial.leftPhone.parent == cockpit.handlebars && trial.rightPhone.parent == cockpit.handlebars,
                        "Phone mounts do not follow steering");
                    if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Null) Capture("navigation-memory-cockpit.png", 14);
                    var first = plan.Decisions[0];
                    CrossGate(first.exits.First(exit => exit != first.exits[first.expectedExit]));
                    break;
                case 4:
                    Require(!session.Running && Events.Any(e => e.kind == "navigation_decision" && e.detail.Contains("correct=False")) &&
                        Events.Any(e => e.kind == "navigation_end" && e.detail.Contains("wrong_exit")), "Wrong exit was not recorded");
                    start = session.Model.position;
                    Click("NavigationTest");
                    Click("NavigationPhone");
                    Click("RoutePin9");
                    Click("RoutePin8");
                    VerifyPreview(trial);
                    Require(trial.Selected.Path.SequenceEqual(plan.Path), "The rider conditions received different routes");
                    Click("NavigationStart");
                    break;
                case 5:
                    if (!session.Running || !trial.rightPhone.Find("Display").gameObject.activeInHierarchy) return;
                    Require(trial.ShowingGuidance && !trial.leftPhone.gameObject.activeSelf, "Phone is on the wrong side");
                    Require(trial.rightPhone.GetComponentsInChildren<Text>().Any(label => label.text.Contains(" m")),
                        "Phone did not show the turn or remaining distance");
                    Require(cockpit.leftBrakeLever.parent == cockpit.handlebars && cockpit.rightBrakeLever.parent == cockpit.handlebars,
                        "Brake levers do not follow steering");
                    if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Null)
                    {
                        Capture("navigation-phone-cockpit.png", 15);
                        Capture("navigation-phone-detail.png", 24, 14, 62);
                    }
                    brake = true;
                    break;
                case 6:
                    if (session.CurrentInput.brake < .5f) return;
                    if (Quaternion.Angle(cockpit.leftBrakeLever.localRotation, Quaternion.identity) < 8 ||
                        Quaternion.Angle(cockpit.rightBrakeLever.localRotation, Quaternion.identity) < 8) return;
                    brake = false;
                    break;
                case 7:
                    if (gate < plan.Decisions.Length)
                    {
                        var decision = plan.Decisions[gate++];
                        CrossGate(decision.exits[decision.expectedExit]);
                        return;
                    }
                    CrossGate(new RideNavigationExit { position = plan.Path[^1],
                        direction = (plan.Path[^1] - plan.Path[^2]).normalized });
                    break;
                case 8:
                    if (trial.rightPhone.Find("Display").gameObject.activeSelf) return;
                    Require(!session.Running && Events.Count(e => e.kind == "navigation_decision" && e.detail.Contains("correct=True")) == plan.Decisions.Length,
                        "Not all route decisions were recorded");
                    Require(Events.Any(e => e.kind == "navigation_end" && e.detail.Contains("arrived")), "Arrival was not recorded");
                    Require(!trial.rightPhone.Find("Display").gameObject.activeSelf, "Phone stayed lit after the test ended");
                    Click("Back");
                    session.districtMap.Open();
                    Require(session.districtMap.IsOpen, "Free-ride map was not restored");
                    session.SetupUI.Open();
                    start = session.Model.position;
                    Click("FixedRouteTest");
                    Require(trial.IsFixedRoute && trial.CanLaunch && Vector3.Distance(start, session.Model.position) < .001f,
                        "Fixed route planning failed or moved the rider before launch");
                    plan = trial.Selected;
                    Require(plan.Length is > 2300 and < 2700 && plan.Decisions.Length > 20, "Fixed route is incomplete");
                    session.Settings.hazardEventsEnabled = false;
                    Click("NavigationStart");
                    break;
                case 9:
                    if (!session.Running || !trial.ShowingGuidance) return;
                    Require(Vector3.Distance(plan.Path[0], session.Model.position) < .02f, "Fixed route did not use its own spawn");
                    Require(session.Hazards.sites.All(site => !site.actor.gameObject.activeSelf), "Fixed route forced hazards on");
                    var choice = plan.Decisions[0];
                    var wrong = choice.exits.First(exit => exit != choice.exits[choice.expectedExit]);
                    CrossGate(wrong);
                    Require(session.Running && trial.ShowingGuidance && Events.Any(e => e.kind == "navigation_decision" &&
                        e.detail.Contains("route=district-loop-v1") && e.detail.Contains("correct=False")),
                        "Wrong exit stopped the fixed route or went unrecorded");
                    CrossGate(new RideNavigationExit { position = wrong.position, direction = -wrong.direction });
                    CrossGate(choice.exits[choice.expectedExit]);
                    Require(Events.Last(e => e.kind == "navigation_decision").detail.Contains("correct=True"), "Rejoining the fixed route failed");
                    session.Pause("Fixed route pause check");
                    Click("Start");
                    break;
                case 10:
                    if (!session.Running) return;
                    Require(trial.IsFixedRoute && trial.Selected == plan && trial.ShowingGuidance, "Resume lost fixed-route guidance");
                    session.Pause("Fixed route restart check");
                    Click("FixedRouteRestart");
                    Require(trial.CanLaunch && trial.Selected == plan, "Restart changed the designated route");
                    session.Settings.hazardEventsEnabled = true;
                    Click("NavigationStart");
                    break;
                case 11:
                    if (!session.Running || !trial.ShowingGuidance) return;
                    Require(session.Hazards.sites.All(site => site.actor.gameObject.activeSelf), "Fixed route did not honor the hazards switch");
                    CheckRoadsideSchedule(plan);
                    int reached = Events.Count(e => e.kind == "navigation_decision");
                    FollowFixedRoute(plan);
                    Require(!session.Running && trial.Result == "已抵達終點", "Fixed route did not reach its finish gate");
                    Require(Events.Count(e => e.kind == "navigation_decision") - reached == plan.Decisions.Length,
                        "Fixed route did not record each decision in sequence");
                    Require(Events.Any(e => e.kind == "navigation_end" && e.detail.Contains("route=district-loop-v1") &&
                        e.detail.Contains("result=arrived")), "Fixed-route arrival was not recorded");
                    Debug.Log($"Fixed route verified: {plan.Length:F0} m, {plan.Decisions.Length} decisions.");
                    Click("Back");
                    Require(!trial.Engaged, "Leaving fixed route did not restore free ride");
                    Complete(null);
                    return;
            }
            step++;
        }
        catch (Exception error) { Complete(error); }
    }

    static void VerifyPreview(RideNavigationTrial trial)
    {
        Require(trial.Planning && trial.CanLaunch && Button("NavigationStart").interactable, "Selected route was not immediately ready");
        Require(session.SetupUI.MenuCanvas.GetComponentsInChildren<RideNavigationMap>().Length == 1, "Route map missing from planner");
        Require(Vector3.Distance(start, session.Model.position) < .001f && !session.TryStart(),
            "Planning moved the rider or started riding");
        session.districtMap.Open();
        Require(!session.districtMap.IsOpen, "Free-ride map opened while planning a route");
    }

    static void CrossGate(RideNavigationExit exit)
    {
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
        var trial = session.Navigation;
        typeof(RideNavigationTrial).GetField("previousPosition", instance)
            .SetValue(trial, exit.position - exit.direction * .75f);
        session.Model.position = exit.position + exit.direction * .75f;
        typeof(RideNavigationTrial).GetMethod("FixedUpdate", instance).Invoke(trial, null);
    }

    static void FollowFixedRoute(RideNavigationPlan route)
    {
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
        var tick = typeof(RideNavigationTrial).GetMethod("FixedUpdate", instance);
        for (int i = 1; i < route.Path.Length && session.Running; i++)
        {
            var from = route.Path[i - 1];
            var to = route.Path[i];
            int steps = Mathf.Max(1, Mathf.CeilToInt(Vector3.Distance(from, to)));
            for (int j = 1; j <= steps && session.Running; j++)
            {
                session.Model.position = Vector3.Lerp(from, to, (float)j / steps);
                Require(session.roadNetwork.IsDrivable(session.Model.position, .25f), $"Route leaves pavement at {session.Model.position:F2}");
                tick.Invoke(session.Navigation, null);
            }
        }
        // The arrival gate requires crossing beyond the final sample.
        if (session.Running)
        {
            session.Model.position = route.Path[^1] + (route.Path[^1] - route.Path[^2]).normalized * .75f;
            tick.Invoke(session.Navigation, null);
        }
    }

    static void CheckRoadsideSchedule(RideNavigationPlan route)
    {
        var schedule = Events.Last(e => e.kind == "hazard_schedule").detail.Split(';');
        var selected = schedule.Single(value => value.StartsWith("sites=", StringComparison.Ordinal))[6..].Split('|');
        var roadside = session.Hazards.sites.Where(site => site.roadsideGroup > 0).ToArray();
        int late = 0;
        foreach (var group in roadside.GroupBy(site => site.roadsideGroup))
            Require(group.Count() == 2 && group.Count(site => selected.Contains(site.id)) == 1,
                "A roadside group did not schedule exactly one conflict candidate");
        foreach (var site in roadside)
        {
            float walked = 0, nearestOnRoute = float.PositiveInfinity, distance = 0;
            for (int i = 1; i < route.Path.Length; i++)
            {
                var from = route.Path[i - 1];
                var leg = route.Path[i] - from;
                float length = leg.magnitude;
                float projection = Mathf.Clamp(Vector3.Dot(site.conflict - from, leg.normalized), 0, length);
                float separation = Vector3.Distance(site.conflict, from + leg.normalized * projection);
                if (Vector3.Dot(leg.normalized, site.approach) > .88f && separation < nearestOnRoute)
                {
                    nearestOnRoute = separation;
                    distance = walked + projection;
                }
                walked += length;
            }
            Require(nearestOnRoute < site.halfLane - .15f, "Fixed route misses the approach lane at " + site.id);
            if (distance > route.Length * .5f && selected.Contains(site.id)) late++;
        }
        Require(late >= 4, "The fixed route scheduled too few roadside candidates after its midpoint");
        Debug.Log($"Fixed-route roadside schedule verified: {roadside.Length} placements, {late} selected after halfway.");
    }

    static Button Button(string name) => session.SetupUI.Buttons.Single(button => button.name == name);
    static void Click(string name) => Button(name).onClick.Invoke();
    static void Feed() => InputSystem.QueueStateEvent(gamepad, new GamepadState { leftTrigger = brake ? 1 : 0 });
    static void Record(string kind, string detail) => Events.Add((kind, detail));

    static void Capture(string name, float pitch, float yaw = 0, float fieldOfView = 78)
    {
        var camera = session.headCamera;
        var rotation = camera.transform.localRotation;
        float oldFov = camera.fieldOfView;
        var previous = RenderTexture.active;
        var texture = new RenderTexture(1400, 900, 24);
        var image = new Texture2D(texture.width, texture.height, TextureFormat.RGB24, false);
        try
        {
            camera.transform.localRotation = Quaternion.Euler(pitch, yaw, 0);
            camera.fieldOfView = fieldOfView;
            texture.Create();
            RenderPipeline.SubmitRenderRequest(camera, new UniversalRenderPipeline.SingleCameraRequest { destination = texture });
            RenderTexture.active = texture;
            image.ReadPixels(new Rect(0, 0, texture.width, texture.height), 0, 0);
            image.Apply();
            File.WriteAllBytes(Path.Combine(Output, name), image.EncodeToPNG());
        }
        finally
        {
            RenderTexture.active = previous;
            camera.transform.localRotation = rotation;
            camera.fieldOfView = oldFov;
            texture.Release();
            Object.DestroyImmediate(texture);
            Object.DestroyImmediate(image);
        }
    }

    static void Require(bool yes, string reason)
    { if (!yes) throw new InvalidOperationException(reason); }

    static void Complete(Exception error)
    {
        EditorApplication.update -= Tick;
        SessionState.SetBool(Key, false);
        InputSystem.onBeforeUpdate -= Feed;
        if (gamepad != null && gamepad.added) InputSystem.RemoveDevice(gamepad);
        if (session) session.SessionEvent -= Record;
        if (profile != null) RideSettingsProfiles.Delete(profile);
        File.WriteAllText(Path.Combine(Output, "navigation-pilot-check.txt"), error == null
            ? "PASS\n" + string.Join("\n", Events.Where(e => e.kind.StartsWith("navigation_")).Select(e => $"{e.kind} {e.detail}"))
            : $"FAIL\n{error}");
        if (error != null) Debug.LogException(error);
        EditorApplication.Exit(error == null ? 0 : 1);
    }
}
