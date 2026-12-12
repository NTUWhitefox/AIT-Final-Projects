using System;
using System.IO;
using System.Linq;
using System.Reflection;
using AIT.Riding;
using AIT.Riding.Editor;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

[InitializeOnLoad]
public static class DistrictRideContactCheck
{
    const string Key = "AIT.DistrictRideContactCheck";
    const string Report = "Personal/DistrictAuthoring/ride-contact-check.txt";
    const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
    static double deadline;

    static DistrictRideContactCheck()
    {
        EditorApplication.playModeStateChanged += state =>
        {
            if (state != PlayModeStateChange.EnteredPlayMode || !SessionState.GetBool(Key, false)) return;
            deadline = EditorApplication.timeSinceStartup + 20;
            EditorApplication.update += Check;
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

    static void Check()
    {
        var ride = Object.FindFirstObjectByType<RideTestSession>();
        if ((!ride || !ride.Display.Ready) && EditorApplication.timeSinceStartup < deadline) return;
        EditorApplication.update -= Check;
        try
        {
            Exercise(ride);
            EditorApplication.Exit(0);
        }
        catch (Exception error)
        {
            File.AppendAllText(Report, error + "\n");
            Debug.LogException(error);
            EditorApplication.Exit(1);
        }
    }

    static void Exercise(RideTestSession ride)
    {
        Require(ride && ride.Display.Ready, "Desktop ride could not start.");
        var model = ride.Model;
        var road = ride.roadNetwork;
        var sessionType = typeof(RideTestSession);
        var fixedTick = sessionType.GetMethod("FixedUpdate", Flags);
        var resolve = sessionType.GetMethod("ResolveContacts", Flags);
        var register = sessionType.GetMethod("RegisterContact", Flags);
        var inputTime = sessionType.GetField("inputSampleTime", Flags);
        var uiTick = typeof(RideSetupUI).GetMethod("LateUpdate", Flags);
        int reported = 0, paused = 0, scoredCrossingContacts = 0;
        ride.SessionEvent += (name, detail) =>
        {
            if (name == "pause") paused++;
            if (name == "contact") { reported++; File.AppendAllText(Report, detail + "\n"); }
            if (name == "hazard_end" && detail.Contains("kind=PedestrianCrossing") && detail.Contains("outcome=contact")) scoredCrossingContacts++;
        };
        sessionType.GetProperty("Running", Flags).SetValue(ride, true);
        ride.SetupUI.Close();
        var pilot = sessionType.GetProperty("Pilot", Flags).GetValue(ride);
        pilot.GetType().GetMethod("ToggleDebug", Flags).Invoke(pilot, null);
        int ObstacleCount() => (int)sessionType.GetProperty("ObstacleContacts", Flags).GetValue(ride);
        void Tick(RideInputFrame input)
        {
            sessionType.GetProperty("CurrentInput", Flags).SetValue(ride, input);
            inputTime.SetValue(ride, Time.realtimeSinceStartup);
            fixedTick.Invoke(ride, null);
        }
        void Probe(Vector3 target)
        {
            var before = model.position;
            model.position = target;
            resolve.Invoke(ride, new object[] { before, model.speed, Time.fixedDeltaTime });
        }

        var heading = ride.vehicleRoot.forward;
        var open = ride.course.stages[0].centreline.First(point => road.IsDrivable(point, 1.25f) &&
            road.IsDrivable(point - heading * 2.5f, .8f) &&
            !Physics.CheckSphere(point + Vector3.up * .65f, 2.25f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore));
        var fixture = new GameObject("Contact check two-part vehicle");
        fixture.transform.SetPositionAndRotation(open, Quaternion.LookRotation(heading));
        var compound = fixture.AddComponent<Rigidbody>();
        compound.isKinematic = true;
        fixture.AddComponent<RideParkedVehicle>();
        BoxCollider Part(float height)
        {
            var body = new GameObject("Contact check body part").AddComponent<BoxCollider>();
            body.transform.SetParent(fixture.transform, false);
            body.center = new Vector3(0, height, 0);
            body.size = new Vector3(1.6f, .58f, .52f);
            return body;
        }
        Part(.40f);
        var sameVehicle = Part(.97f);
        Physics.SyncTransforms();

        model.Reset(open - heading * 1.4f, Quaternion.LookRotation(heading).eulerAngles.y);
        model.speed = 3;
        for (int i = 0; i < 140; i++) Tick(new RideInputFrame { throttle = 1 });
        register.Invoke(ride, new object[] { sameVehicle });
        Require(ObstacleCount() == 1 && reported == 1 && ride.Running && paused == 0,
            "A sustained collision or a second collider on the same vehicle reported a duplicate or paused the ride.");
        Require(Vector3.Dot(open - model.position, heading) > .53f, "Scooter crossed the obstacle.");
        uiTick.Invoke(ride.SetupUI, null);
        var pulse = (CanvasGroup)typeof(RideSetupUI).GetField("contactPulse", Flags).GetValue(ride.SetupUI);
        var debug = (Text)typeof(RideSetupUI).GetField("pilotDebugText", Flags).GetValue(ride.SetupUI);
        Require(pulse && pulse.alpha > .65f && debug && debug.text.Contains("碰撞 1"), "Collision pulse or debug total was missing.");
        sessionType.GetProperty("LastContactAt", Flags).SetValue(ride, Time.unscaledTime - 1);
        uiTick.Invoke(ride.SetupUI, null);
        Require(!pulse.gameObject.activeSelf, "Collision pulse did not expire.");

        for (int i = 0; i < 105; i++) Tick(new RideInputFrame { reverse = 1 });
        Require(Vector3.Dot(open - model.position, heading) >= 1.12f, "Scooter could not reverse away from an obstacle.");
        for (int i = 0; i < 200; i++) Tick(new RideInputFrame { throttle = 1 });
        Require(ObstacleCount() == 2 && reported == 2 && ride.Running && paused == 0,
            "A fresh collision after genuine separation was not counted.");
        Object.DestroyImmediate(fixture);

        var edges = road.roadBarrierEndpoints;
        Vector3 inside = default, outside = default;
        for (int i = 0; i + 1 < edges.Length; i += 2)
        {
            var edge = edges[i + 1] - edges[i];
            if (edge.sqrMagnitude < 1.3f * 1.3f) continue;
            var mid = (edges[i] + edges[i + 1]) * .5f;
            var normal = CityRoadNetwork.Right(edge.normalized);
            if (!road.IsDrivable(mid + normal * .75f, .55f)) normal = -normal;
            if (!road.IsDrivable(mid + normal * .75f, .55f) || road.IsDrivable(mid - normal * .6f, .30f) ||
                Physics.CheckSphere(mid + Vector3.up * .65f, 1.3f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore)) continue;
            inside = mid + normal * .75f;
            outside = mid - normal * .6f;
            break;
        }
        Require((inside - outside).sqrMagnitude > 1, "No clear authored road edge was found for the fixture.");
        model.Reset(inside, Quaternion.LookRotation(outside - inside).eulerAngles.y);
        var wall = road.StopAtBarrier(inside, outside, .3f);
        model.speed = 2.5f;
        Probe(outside);
        for (int i = 0; i < 30; i++) Probe(model.position);
        float retreat = Vector3.Dot(model.position - wall, (inside - outside).normalized);
        Require(road.IsDrivable(model.position, .3f) && retreat is > .10f and < .24f && ride.Running,
            $"Authored road edge did not give a bounded inward recovery ({retreat:F3} m). ");
        for (int i = 0; i < 120; i++) Probe(model.position + (outside - inside).normalized * .08f);
        Require(reported == 2, "Holding against a road edge counted as a collision.");
        Probe(inside);
        for (int i = 0; i < 30; i++) Probe(model.position);
        Probe(outside);
        Require(ObstacleCount() == 2 && reported == 2 && paused == 0,
            "Returning to a road edge counted as a collision.");

        var fromEdge = model.position;
        var inward = (inside - outside).normalized;
        var tangent = CityRoadNetwork.Right(inward);
        var glancing = (tangent - inward * .28f).normalized;
        model.Reset(fromEdge, Quaternion.LookRotation(glancing).eulerAngles.y);
        model.speed = 1.55f;
        float steering = Mathf.Sign(Vector3.SignedAngle(glancing, inward, Vector3.up));
        for (int i = 0; i < 95; i++)
        {
            Tick(new RideInputFrame { throttle = .32f, steering = steering });
            Require(road.IsDrivable(model.position, .30f), "Glancing recovery crossed the authored road edge.");
        }
        Require(Vector3.Dot(model.position - fromEdge, tangent) > .65f && ride.Running,
            "The scooter could not steer away from a glancing road-edge contact.");

        var traffic = Object.FindFirstObjectByType<DistrictTrafficFlow>();
        var actor = traffic.cornerPedestrian;
        var crossingType = sessionType.Assembly.GetType("AIT.Riding.RidePilotCornerCrossing");
        var crossing = Activator.CreateInstance(crossingType, Flags, null, new object[] { ride, traffic }, null);
        crossingType.GetField("site", Flags).SetValue(crossing, traffic.cornerCrossings[0]);
        pilot.GetType().GetField("crossing", Flags).SetValue(pilot, crossing);
        actor.transform.position = open;
        actor.gameObject.SetActive(true);
        Physics.SyncTransforms();
        model.Reset(open - heading * 1.4f, Quaternion.LookRotation(heading).eulerAngles.y);
        model.speed = 3;
        for (int i = 0; i < 140; i++) Tick(new RideInputFrame { throttle = 1 });
        register.Invoke(ride, new object[] { actor.body });
        Require(ObstacleCount() == 3 && reported == 3 && scoredCrossingContacts == 1 &&
            ride.Running && paused == 0, "Sweep and scripted pedestrian contact did not share one count and result.");
        File.AppendAllText(Report, $"PASS: vehicle and pedestrian contacts deduplicated. Road-edge retreat {retreat:F3} m; glancing steering and no edge score verified. No collision pause.\n");
    }

    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
