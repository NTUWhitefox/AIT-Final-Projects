// Offline Play check using a synthetic gamepad. No Windows input or user editor interaction.
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Collections.Generic;
using AIT.Riding;
using AIT.Riding.Editor;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.UI;
using Object = UnityEngine.Object;

[InitializeOnLoad]
public static class NavigationDistrictPlayCheck
{
    const string Active = "AIT.NavigationDistrict.PlayCheck";
    const string Output = "Personal/NavigationDistrict";
    static readonly FieldInfo Focus = typeof(RideTestSession).GetField("focus", BindingFlags.NonPublic | BindingFlags.Instance);
    static readonly List<string> results = new List<string>();
    static RideTestSession session;
    static CityRoadRuntime signals;
    static CitySignalView[] signalViews;
    static int[] seenSignalColours;
    static readonly MaterialPropertyBlock LampProperties = new MaterialPropertyBlock();
    static Gamepad pad;
    static Keyboard mapKeyboard;
    static int mapPhase;
    static Layout layout;
    static Route current;
    static int routeIndex, segment;
    static bool driving, startRequested;
    enum BarrierPhase { None, Approach, Slide, Reverse }
    static BarrierPhase barrierPhase;
    static Vector3 contactPoint, reversePoint;
    static bool headOn;
    static double barrierDeadline, slideCheckTime;
    static double begun, restart;
    static float distance, maximumError;

    [Serializable] sealed class Layout
    {
        public Route[] routes;
        public SignalNode[] junctions;
        public Street[] streets;
        public string[] schoolSignalJunctions;
        public Vector3[] curbCornerChecks, parkingClearChecks, parkingResumeChecks;
    }
    [Serializable] sealed class SignalNode { public string id; public string[] phaseA; }
    [Serializable] sealed class Street { public string from, to; public float width, endWidth; }
    [Serializable] sealed class Route { public string id; public Vector3[] samples; }

    static NavigationDistrictPlayCheck()
    {
        EditorApplication.playModeStateChanged += state =>
        {
            if (state != PlayModeStateChange.EnteredPlayMode || !SessionState.GetBool(Active, false)) return;
            begun = EditorApplication.timeSinceStartup;
            EditorApplication.update += Tick;
        };
    }

    public static void Run()
    {
        EditorSceneManager.OpenScene(RideScenes.NavigationDistrictPath);
        // This check drives the geometry routes without a driver responding to traffic.
        var traffic = Object.FindFirstObjectByType<DistrictTrafficFlow>();
        if (traffic) traffic.gameObject.SetActive(false);
        // Simulate having the district open before the generated map was imported.
        Object.FindFirstObjectByType<RideTestSession>().districtMap = null;
        SessionState.SetBool(Active, true);
        FirstRideLaunch.PlayCurrentScene(RideDisplayMode.Desktop);
    }

    static void Tick()
    {
        try
        {
            double now = EditorApplication.timeSinceStartup;
            if (now - begun > 300)
                throw new TimeoutException($"Route {current?.id}, segment {segment}: {session?.Status} at {session?.Model.position}");
            if (!session)
            {
                session = Object.FindFirstObjectByType<RideTestSession>();
                if (!session) return;
                layout = JsonUtility.FromJson<Layout>(File.ReadAllText(Output + "/paths.json"));
                VerifyAsphaltMesh();
                signals = Object.FindFirstObjectByType<CityRoadRuntime>();
                signalViews = Object.FindObjectsByType<CitySignalView>(FindObjectsSortMode.None);
                VerifySignalCoverage();
                seenSignalColours = new int[signalViews.Length];
                GraphicsSettingsForBatch();
                pad = InputSystem.AddDevice<Gamepad>("NavigationCheckPad");
                InputSystem.EnableDevice(pad);
                InputSystem.onBeforeUpdate += Feed;
                session.Settings.inputSource = RideInputSource.Gamepad;
                session.Settings.mirrorsEnabled = false;
                restart = now + .6;
            }
            Focus.SetValue(session, true);
            if (mapPhase < 8)
            {
                CheckDistrictMap(now);
                return;
            }
            if (session.Running) ObserveSignals();
            if (barrierPhase != BarrierPhase.None)
            {
                CheckBarrier(now);
                return;
            }
            if (!driving)
            {
                if (!session.Display.Ready || now < restart) return;
                current = layout.routes[routeIndex];
                segment = 0;
                distance = maximumError = 0;
                if (!startRequested)
                {
                    if (IsLocalRoute(current))
                        session.Model.Reset(current.samples[0], Quaternion.LookRotation(current.samples[1] - current.samples[0]).eulerAngles.y);
                    session.SetupUI.Buttons.Single(button => button.name == "Start").onClick.Invoke();
                    startRequested = true;
                }
                if (!session.Running)
                {
                    Require(now - restart < 3, "Cannot start: " + session.Status);
                    return;
                }
                startRequested = false;
                if (routeIndex == 0)
                {
                    float eye = session.headCamera.transform.position.y - session.vehicleRoot.position.y;
                    Require(Mathf.Abs(eye - 1.38f) < .015f && (session.vehicleRoot.lossyScale - Vector3.one).sqrMagnitude < .0001f,
                        $"Desktop eye datum or rider root scale changed: {eye:F2} m");
                    results.Add($"Desktop eye measured {eye:F2} m above the road with a 1:1 rider rig.");
                }
                Time.timeScale = 7;
                driving = true;
                return;
            }
            Require(session.Running, $"{current.id} paused at segment {segment}, {session.Model.position} ({session.Status})");
            if (segment < current.samples.Length - 3 ||
                Vector3.Distance(session.Model.position, current.samples[current.samples.Length - 1]) > 2) return;
            float expected = current.samples.Zip(current.samples.Skip(1), Vector3.Distance).Sum();
            float tolerance = IsLocalRoute(current) ? 1.05f : 2.5f;
            Require(distance > expected * .95f && maximumError < tolerance,
                $"{current.id} out of tolerance: {distance:F1} m, error {maximumError:F2} m");
            results.Add($"{current.id}: rode {distance:F1} m using Desktop Gamepad input; maximum lane-path deviation {maximumError:F2} m.");
            if (++routeIndex == layout.routes.Length)
            {
                Require(seenSignalColours.All(mask => mask == 7), "A signal face did not follow all three colours");
                results.Add($"All {signals.junctions.Length} junctions cycled red, amber and green in both groups without simultaneous opposing greens.");
                BeginBarrierCheck(now);
                return;
            }
            driving = false;
            session.Pause("Route complete");
            Time.timeScale = 1;
            session.ResetToStage(0);
            restart = now + .6;
        }
        catch (Exception error) { Finish(error); }
    }

    static void CheckDistrictMap(double now)
    {
        var map = session.districtMap;
        Require(map && map.mapTexture && map.laneSegmentEndpoints.Length > 0, "Missing baked map");
        switch (mapPhase)
        {
            case 0:
                mapKeyboard = InputSystem.AddDevice<Keyboard>("DistrictMapCheckKeyboard");
                InputSystem.QueueStateEvent(mapKeyboard, new KeyboardState(Key.M));
                break;
            case 1:
                if (!map.IsOpen) return;
                Require(!session.SetupUI.IsOpen, "M did not replace the paused ride menu with the map");
                InputSystem.QueueStateEvent(mapKeyboard, new KeyboardState());
                break;
            case 2:
                InputSystem.QueueStateEvent(mapKeyboard, new KeyboardState(Key.M));
                break;
            case 3:
                if (map.IsOpen) return;
                Require(session.SetupUI.IsOpen, "Closing the map did not restore the ride menu");
                InputSystem.QueueStateEvent(mapKeyboard, new KeyboardState());
                restart = now + .35;
                break;
            case 4:
                if (now < restart || !session.TryStart()) return;
                InputSystem.QueueStateEvent(mapKeyboard, new KeyboardState(Key.M));
                break;
            case 5:
                if (!map.IsOpen) return;
                Require(!session.Running && !session.SetupUI.IsOpen && !session.TryStart(),
                    "Map should block riding and the setup menu");
                InputSystem.QueueStateEvent(mapKeyboard, new KeyboardState());
                Canvas.ForceUpdateCanvases();
                var mapImage = map.GetComponentInChildren<RawImage>().rectTransform;
                var before = session.Model.position;
                Vector3 empty = new Vector3(map.worldBounds.xMax - 5, 0, map.worldBounds.yMax - 5);
                Require(!session.roadNetwork.IsDrivable(empty), "Off-road click fixture is on asphalt");
                ClickMap(mapImage, map.worldBounds, empty);
                Require(map.IsOpen && session.Model.position == before, "Off-road click moved the rider");
                Vector3 road = before + Vector3.right * 65;
                ClickMap(mapImage, map.worldBounds, road);
                Require(!map.IsOpen && map.ParkedLook && !session.Running && !session.SetupUI.IsOpen &&
                    session.Model.speed == 0 && Vector3.Distance(session.Model.position, road) < 4 &&
                    session.roadNetwork.IsDrivable(session.Model.position, .65f), "Road click did not land in a parked car lane");
                break;
            case 6:
                InputSystem.QueueStateEvent(mapKeyboard, new KeyboardState(Key.M));
                break;
            case 7:
                if (!map.IsOpen) return;
                Require(map.teleportPoints.Length == 18 &&
                    map.GetComponentsInChildren<Button>().Count(button => button.name.StartsWith("Teleport ")) == map.teleportPoints.Length,
                    "Expected eighteen numbered map markers");
                for (int i = 0; i < map.teleportPoints.Length; i++)
                {
                    var point = map.teleportPoints[i];
                    map.Open();
                    string number = (i + 1).ToString();
                    var pin = map.GetComponentsInChildren<Button>().Single(button => button.name == "Teleport " + number);
                    Require(pin.GetComponentInChildren<Text>().text == number, "Marker label must contain only its number");
                    pin.onClick.Invoke();
                    float cameraYaw = session.headCamera.transform.rotation.eulerAngles.y;
                    Require(!map.IsOpen && map.ParkedLook && !session.Running &&
                        Vector3.Distance(session.vehicleRoot.position, point.position) < .02f &&
                        Mathf.Abs(Mathf.DeltaAngle(cameraYaw, point.yaw)) < .1f,
                        $"Teleport marker {number} did not place and face the rider correctly");
                }
                session.SetupUI.Open();
                Require(!map.ParkedLook && session.SetupUI.IsOpen, "Ride menu did not leave parked observation");
                InputSystem.RemoveDevice(mapKeyboard);
                session.ResetToStage(0);
                results.Add("Desktop launch reloaded the district with its map. M opened the map from the paused ride menu and closed it again.");
                results.Add($"Desktop M paused riding and opened the map. Off-road clicks were ignored. All {map.teleportPoints.Length} numbered markers placed the rider at zero speed facing their arrow.");
                restart = now + .35;
                break;
        }
        mapPhase++;
    }

    static void ClickMap(RectTransform map, Rect bounds, Vector3 world)
    {
        var local = new Vector2(Mathf.Lerp(map.rect.xMin, map.rect.xMax, Mathf.InverseLerp(bounds.xMin, bounds.xMax, world.x)),
            Mathf.Lerp(map.rect.yMin, map.rect.yMax, Mathf.InverseLerp(bounds.yMin, bounds.yMax, world.z)));
        var click = new PointerEventData(EventSystem.current)
        {
            button = PointerEventData.InputButton.Left,
            position = RectTransformUtility.WorldToScreenPoint(null, map.TransformPoint(local))
        };
        var hits = new List<RaycastResult>();
        EventSystem.current.RaycastAll(click, hits);
        Require(hits.Count > 0 && hits[0].gameObject == map.gameObject, "Map did not receive the pointer");
        ExecuteEvents.Execute(map.gameObject, click, ExecuteEvents.pointerClickHandler);
    }

    static void VerifySignalCoverage()
    {
        Require(signals && session.roadNetwork.eventSites.Length == 6, "Missing signal runtime or event sites");
        var byName = signals.junctions.ToDictionary(junction => junction.name);
        int expectedHeads = 0;
        foreach (var node in layout.junctions)
        {
            var arms = layout.streets.Where(street => street.from == node.id || street.to == node.id).ToArray();
            bool covered = node.phaseA is { Length: > 0 };
            if (arms.Length >= 3 && arms.Any(arm => (arm.from == node.id || arm.endWidth == 0 ? arm.width : arm.endWidth) >= 7) ||
                layout.schoolSignalJunctions.Contains(node.id))
                Require(covered, $"Missing signal coverage at {node.id}");
            if (!covered) continue;

            Require(byName.TryGetValue(node.id + " signals", out var junction), $"Missing signal controller at {node.id}");
            foreach (var arm in arms)
            {
                string from = arm.from == node.id ? arm.to : arm.from;
                var near = junction.transform.Find("Signal near " + from)?.GetComponent<CitySignalView>();
                var far = junction.transform.Find("Signal far " + from)?.GetComponent<CitySignalView>();
                Require(near && far && near.node == far.node && signals.junctions[near.node] == junction &&
                    near.northSouth == far.northSouth && near.northSouth == node.phaseA.Contains(from),
                    $"Missing or incorrectly paired signal heads at {node.id} from {from}");
                expectedHeads += 2;
            }
        }
        Require(byName.Count == layout.junctions.Count(node => node.phaseA is { Length: > 0 }) &&
            signalViews.Length == expectedHeads, "Unexpected signal controllers or heads");
        foreach (var view in signalViews)
        {
            var bounds = view.lamps.GetComponent<MeshFilter>().sharedMesh.bounds.size;
            Require(bounds.x > bounds.y * 3 && Vector3.Dot(view.transform.up, Vector3.up) > .99f,
                $"Vehicle signal is not horizontal at {view.transform.parent.name}: {view.name}");
        }
        results.Add($"Verified coverage for {byName.Count} junctions, including {layout.schoolSignalJunctions.Length} school approaches and {expectedHeads} near/far faces.");
    }

    static void ObserveSignals()
    {
        foreach (var junction in signals.junctions)
            Require(junction.ReadSignal(true) == PreviewSignalColour.Red ||
                junction.ReadSignal(false) == PreviewSignalColour.Red, "Conflicting signal phases");
        for (int i = 0; i < signalViews.Length; i++)
        {
            var view = signalViews[i];
            view.lamps.GetPropertyBlock(LampProperties);
            int phase = Mathf.RoundToInt(LampProperties.GetFloat("_Phase"));
            Require(phase >= 0 && phase <= 2, "Invalid rendered signal colour");
            if (phase == (int)signals.junctions[view.node].ReadSignal(view.northSouth))
                seenSignalColours[i] |= 1 << phase;
        }
    }

    static void GraphicsSettingsForBatch()
    {
        UnityEngine.Rendering.GraphicsSettings.defaultRenderPipeline = null;
        QualitySettings.renderPipeline = null;
        Application.runInBackground = true;
        InputSystem.settings.backgroundBehavior = InputSettings.BackgroundBehavior.IgnoreFocus;
        InputSystem.settings.updateMode = InputSettings.UpdateMode.ProcessEventsInDynamicUpdate;
        InputSystem.settings.editorInputBehaviorInPlayMode = InputSettings.EditorInputBehaviorInPlayMode.AllDeviceInputAlwaysGoesToGameView;
        foreach (var camera in Object.FindObjectsByType<Camera>(FindObjectsSortMode.None)) camera.enabled = false;
        foreach (var mouse in InputSystem.devices.OfType<Mouse>().ToArray()) InputSystem.RemoveDevice(mouse);
    }

    static void Feed()
    {
        if (!pad.added || InputState.currentUpdateType != InputUpdateType.Dynamic) return;
        if (!driving || !session.Running)
        {
            InputSystem.QueueStateEvent(pad, new GamepadState());
            return;
        }
        if (barrierPhase != BarrierPhase.None)
        {
            var state = barrierPhase == BarrierPhase.Reverse ? new GamepadState().WithButton(GamepadButton.East) :
                new GamepadState { rightTrigger = .7f };
            InputSystem.QueueStateEvent(pad, state);
            return;
        }
        var points = current.samples;
        var model = session.Model;
        var (nearest, error) = NearestPoint(points, model.position);
        maximumError = Mathf.Max(maximumError, error);
        distance += Mathf.Max(0, model.speed) * Time.deltaTime;
        float lookahead = Mathf.Clamp(model.speed * .7f, 3.1f, 4.5f);
        Vector3 target = Advance(points, nearest, segment, lookahead);
        Vector3 future = Advance(points, nearest, segment, 15);
        Vector3 forward = Quaternion.Euler(0, model.yaw, 0) * Vector3.forward;
        float lookaheadAngle = Vector3.SignedAngle(forward, target - model.position, Vector3.up);
        float previewAngle = Vector3.Angle(target - model.position, future - model.position);
        float steering = Mathf.Clamp(lookaheadAngle / 23, -1, 1);
        // Compensate for device and simulator dead zones in the synthetic test.
        if (Mathf.Abs(steering) > .004f) steering = Mathf.Sign(steering) * (.22f + .78f * Mathf.Abs(steering));
        bool narrow = IsLocalRoute(current);
        float speed = Mathf.Lerp(narrow ? 5f : 7f, narrow ? 1.8f : 2.6f, Mathf.Clamp01(previewAngle / 23));
        float difference = speed - model.speed;
        InputSystem.QueueStateEvent(pad, new GamepadState
        {
            leftStick = Vector2.right * steering,
            rightTrigger = Mathf.Clamp01(.18f + difference * .72f),
            leftTrigger = Mathf.Clamp01(-difference * .8f - .1f)
        });
    }

    static void BeginBarrierCheck(double now)
    {
        Require(session.roadNetwork.HasRoadBarriers, "No invisible road barriers after opening the scene");
        session.SessionEvent += ObserveBarrier;
        StartBarrierApproach(now);
    }

    static void StartBarrierApproach(double now)
    {
        Vector3 start = layout.routes[0].samples[0] + new Vector3(29, 0, -2.5f);
        session.Model.Reset(start, headOn ? 180 : 135);
        barrierPhase = BarrierPhase.Approach;
        barrierDeadline = now + 8;
        Time.timeScale = 2;
    }

    static void ObserveBarrier(string name, string detail)
    {
        if (barrierPhase != BarrierPhase.Approach || name != "contact" || detail != "City road barrier") return;
        contactPoint = session.Model.position;
        barrierPhase = BarrierPhase.Slide;
        slideCheckTime = EditorApplication.timeSinceStartup + .4;
        barrierDeadline = EditorApplication.timeSinceStartup + 5;
    }

    static void CheckBarrier(double now)
    {
        Require(now < barrierDeadline, "Barrier maneuver timed out: " + barrierPhase);
        Require(session.Running && !session.SetupUI.IsOpen, "Road edge paused or opened the ride menu");
        Vector3 position = session.Model.position;
        Require(session.roadNetwork.IsDrivable(position, .3f), "Rider crossed the invisible barrier");
        if (barrierPhase == BarrierPhase.Slide && (headOn ? now >= slideCheckTime : position.x > contactPoint.x + 1))
        {
            Require(Mathf.Abs(position.z - contactPoint.z) < .1f, "Rider did not follow the road edge");
            if (headOn)
                Require(Vector3.Distance(position, contactPoint) < .08f && Mathf.Abs(session.Model.speed) < .15f,
                    "Head-on contact did not stop the scooter");
            reversePoint = position;
            barrierPhase = BarrierPhase.Reverse;
            barrierDeadline = now + 5;
        }
        if (barrierPhase != BarrierPhase.Reverse || position.z < reversePoint.z + .35f || session.Model.speed >= 0) return;
        if (!headOn)
        {
            results.Add("Slid along an invisible road edge and reversed away with the ride still active.");
            headOn = true;
            StartBarrierApproach(now);
            return;
        }
        results.Add("A head-on contact stopped at the same boundary and reversed without opening the menu.");
        Finish(null);
    }

    static (Vector3 point, float error) NearestPoint(Vector3[] points, Vector3 position)
    {
        float best = float.PositiveInfinity;
        Vector3 nearest = points[segment];
        int selected = segment;
        for (int i = segment; i < Mathf.Min(segment + 12, points.Length - 1); i++)
        {
            var line = points[i + 1] - points[i];
            float t = Mathf.Clamp01(Vector3.Dot(position - points[i], line) / line.sqrMagnitude);
            var point = points[i] + line * t;
            float error = (point - position).sqrMagnitude;
            if (error >= best) continue;
            best = error;
            nearest = point;
            selected = i;
        }
        segment = selected;
        return (nearest, Mathf.Sqrt(best));
    }

    static void VerifyAsphaltMesh()
    {
        GameObject asphalt = GameObject.Find("Navigation district/Asphalt");
        Require(asphalt, "Missing saved road mesh");
        var collider = asphalt.AddComponent<MeshCollider>();
        collider.sharedMesh = asphalt.GetComponent<MeshFilter>().sharedMesh;
        Physics.SyncTransforms();
        foreach (var route in layout.routes)
        for (int i = 1; i < route.samples.Length; i++)
        {
            Vector3 a = route.samples[i - 1], b = route.samples[i];
            int steps = Mathf.Max(1, Mathf.CeilToInt(Vector3.Distance(a, b) / 2));
            for (int j = 0; j <= steps; j++)
            {
                var p = Vector3.Lerp(a, b, (float)j / steps);
                Require(collider.Raycast(new Ray(p + Vector3.up * 2, Vector3.down), out _, 3),
                    $"The saved asphalt mesh misses route {route.id} at {p}");
            }
        }
        var alleyStart = new Vector3(207 - 340, 0, 82 - 75);
        var alleyEnd = new Vector3(213 - 340, 0, 137 - 75);
        var alleySide = CityRoadNetwork.Right((alleyEnd - alleyStart).normalized);
        var drain = (alleyStart + alleyEnd) / 2 + alleySide * 4.21f;
        Require(collider.Raycast(new Ray(drain + Vector3.up, Vector3.down), out _, 2) &&
            session.roadNetwork.IsDrivable(drain) && !session.roadNetwork.IsDrivable(drain + alleySide * .28f),
            "The paved alley edge and the playable road boundary do not agree");
        Require(GameObject.Find("Navigation district/AlleyRed") && GameObject.Find("Navigation district/AlleyDrain") &&
            GameObject.Find("Navigation district/DrainGrate") && GameObject.Find("Navigation district/DoorConcrete") &&
            GameObject.Find("Navigation district/ResidentialCourt"),
            "The residential red line, side drain, or parcel paving was not baked");
        Require(GameObject.Find("Navigation district/ParkingWhite") && GameObject.Find("Navigation district/PlanterClay") &&
            GameObject.Find("Navigation district/PlantShoots"), "Missing the northern street details");
        VerifyAlleyMouth(collider, new Vector2(215.75f, 159.75f), new Vector2(326.25f, 168.5f));
        VerifyAlleyMouth(collider, new Vector2(219.6f, 191.6f), new Vector2(332.625f, 194.75f));
        VerifyResidentialMarkings(collider);
        Object.Destroy(collider);
        results.Add($"All {layout.routes.Length} paths align with the saved asphalt mesh after reopening the scene.");
        results.Add("The residential pilot has a continuous asphalt edge, a covered side drain and a red no-stopping line.");
        results.Add("Both eastern alley mouths retain continuous asphalt and clearance at the joint; the apron ends no longer protrude.");

        GameObject pavement = GameObject.Find("Navigation district/Pavement");
        Require(pavement, "Missing the arterial sidewalk");
        var sidewalk = pavement.AddComponent<MeshCollider>();
        sidewalk.sharedMesh = pavement.GetComponent<MeshFilter>().sharedMesh;
        Physics.SyncTransforms();
        var arterial = layout.routes[0].samples[0] + new Vector3(0, 2, -7);
        var alley = new Vector3(213.4f - 340, 2, 54 - 75);
        Require(sidewalk.Raycast(new Ray(arterial, Vector3.down), out _, 3), "Arterial sidewalk was removed");
        Require(!sidewalk.Raycast(new Ray(alley, Vector3.down), out _, 3), "Residential alley still has a raised sidewalk");
        Object.Destroy(sidewalk);
        results.Add("Arterial sidewalk remains and the alley beside the paired right turns has a flat edge.");
    }

    static void VerifyResidentialMarkings(MeshCollider asphalt)
    {
        var red = GameObject.Find("Navigation district/AlleyRed").AddComponent<MeshCollider>();
        red.sharedMesh = red.GetComponent<MeshFilter>().sharedMesh;
        Physics.SyncTransforms();
        bool Hits(MeshCollider mesh, Vector3 point)
            => mesh.Raycast(new Ray(point + Vector3.up, Vector3.down), out _, 2);
        Require(layout.curbCornerChecks.Length > 100 && layout.parkingClearChecks.Length == 19 &&
            layout.parkingResumeChecks.Length == 6, "Residential marking checks are missing");
        foreach (var point in layout.curbCornerChecks)
            Require(Hits(red, point) && Hits(asphalt, point), $"Residential red edge leaves the asphalt or breaks at {point}");
        foreach (var point in layout.parkingClearChecks)
            Require(!Hits(red, point), $"The red edge runs through a scooter bay at {point}");
        foreach (var point in layout.parkingResumeChecks)
            Require(Hits(red, point), $"The red edge does not resume beside a scooter bay at {point}");
        Object.Destroy(red);
        results.Add($"Checked {layout.curbCornerChecks.Length} samples along red corners. All 19 scooter bays are clear of red paint and the line resumes beyond each group.");
    }

    static void VerifyAlleyMouth(MeshCollider asphalt, Vector2 west, Vector2 east)
    {
        var forward = new Vector3(east.x - west.x, 0, east.y - west.y).normalized;
        var edge = CityRoadNetwork.Right(forward);
        var portal = new Vector3(east.x - 340, 0, east.y - 75) - forward * 4.5f;
        foreach (var side in new[] { -1f, 1f })
        {
            foreach (var station in new[] { -.22f, .22f })
            {
                var road = portal + forward * station + edge * (side * 1.60f);
                Require(session.roadNetwork.IsDrivable(road) &&
                    asphalt.Raycast(new Ray(road + Vector3.up, Vector3.down), out _, 2),
                    "The alley street and junction do not meet at the full width");
            }
            var corner = portal - forward * .25f + edge * (side * 2.50f);
            Require(!asphalt.Raycast(new Ray(corner + Vector3.up, Vector3.down), out _, 2),
                "The alley frontage apron sticks out at the mouth");
        }
    }

    static Vector3 Advance(Vector3[] points, Vector3 start, int segmentIndex, float distance)
    {
        for (int i = segmentIndex + 1; i < points.Length; i++)
        {
            var end = points[i];
            float length = Vector3.Distance(start, end);
            if (length > distance) return Vector3.Lerp(start, end, distance / length);
            distance -= length;
            start = end;
        }
        return points[points.Length - 1];
    }

    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    static bool IsLocalRoute(Route route) => route.id is "north-alleys" or "east-choices" or "review-connector" or
        "school-frontage" or "north-review" or "block-lanes" or "south-district" or "south-shortcuts";

    static void Finish(Exception error)
    {
        SessionState.SetBool(Active, false);
        EditorApplication.update -= Tick;
        InputSystem.onBeforeUpdate -= Feed;
        if (session) session.SessionEvent -= ObserveBarrier;
        Time.timeScale = 1;
        if (pad != null && pad.added) InputSystem.RemoveDevice(pad);
        if (mapKeyboard != null && mapKeyboard.added) InputSystem.RemoveDevice(mapKeyboard);
        File.WriteAllText(Output + "/play-check.txt", error == null ? "PASS\n" + string.Join("\n", results) + "\n" : "FAIL " + error);
        if (error != null) Debug.LogException(error);
        EditorApplication.Exit(error == null ? 0 : 1);
    }
}
