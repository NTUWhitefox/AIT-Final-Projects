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
using Object = UnityEngine.Object;

public sealed partial class NavigationDistrictBuilder
{
    internal static TrafficDensity MeasureTrafficDensity()
    {
        var layout = ReadLayout(out var nodes);
        var segments = new List<TrafficDensity.Segment>();
        foreach (var street in layout.streets)
        {
            int tier = street.lanesPerDirection == 2 ? 0 : street.width >= 6 ? 1 : 2;
            var sections = street.sections.Prepend(street.Sample(0)).Append(street.Sample(1)).ToArray();
            for (int i = 1; i < sections.Length; i++)
            {
                var a = sections[i - 1];
                var b = sections[i];
                if (Vector3.Distance(a.centre, b.centre) < .001f) continue;
                segments.Add(new TrafficDensity.Segment(a.centre, b.centre, (a.halfWidth + b.halfWidth) * .5f, street.sidewalk, tier));
            }
        }
        return new TrafficDensity(segments.ToArray(), nodes["far"].Centre.x, nodes["east-junction"].Centre.x);
    }

    internal sealed class TrafficDensity
    {
        internal readonly struct Segment
        {
            public readonly Vector3 a, b;
            public readonly float length, halfWidth, sidewalk;
            public readonly int tier;
            public Segment(Vector3 a, Vector3 b, float halfWidth, float sidewalk, int tier)
            {
                this.a = a; this.b = b;
                length = Vector3.Distance(a, b);
                this.halfWidth = halfWidth; this.sidewalk = sidewalk; this.tier = tier;
            }
        }

        readonly Segment[] segments;
        readonly float west, east;
        readonly float[] metres;
        readonly List<int[]> vehicles = new(), walkers = new();

        public TrafficDensity(Segment[] segments, float west, float east)
        {
            this.segments = segments;
            this.west = west;
            this.east = east;
            metres = Enumerable.Range(0, 3).Select(tier => segments.Where(segment => segment.tier == tier).Sum(segment => segment.length)).ToArray();
        }

        public void Sample(DistrictTrafficFlow flow)
        {
            vehicles.Add(Count(flow.vehicles.Where(actor => actor.isActiveAndEnabled).Select(actor => actor.transform.position), walking: false));
            walkers.Add(Count(flow.pedestrians.Where(actor => actor.isActiveAndEnabled).Select(actor => actor.transform.position), walking: true));
        }

        int[] Count(IEnumerable<Vector3> positions, bool walking)
        {
            var bins = new int[6]; // Three road classes, then the three arterial sectors.
            foreach (var position in positions)
            {
                Vector3 point = new Vector3(position.x, 0, position.z);
                float best = float.PositiveInfinity;
                int tier = -1;
                foreach (var segment in segments)
                {
                    var direction = segment.b - segment.a;
                    float t = Mathf.Clamp01(Vector3.Dot(point - segment.a, direction) / (segment.length * segment.length));
                    float distance = (point - (segment.a + t * direction)).sqrMagnitude;
                    float reach = segment.halfWidth + (walking ? segment.sidewalk : 0) + .6f;
                    if (distance > reach * reach || distance >= best) continue;
                    tier = segment.tier;
                    best = distance;
                }
                if (tier < 0) continue;
                bins[tier]++;
                if (tier == 0) bins[point.x < west ? 3 : point.x < east ? 4 : 5]++;
            }
            return bins;
        }

        public IEnumerable<string> Describe()
        {
            if (vehicles.Count == 0) yield break;
            yield return $"Traffic density ({vehicles.Count} observations spaced 5 simulated seconds apart)";
            foreach (var (name, observations) in new[] { ("Vehicles", vehicles), ("Pedestrians", walkers) })
            {
                var mean = Enumerable.Range(0, 6).Select(bin => observations.Average(sample => sample[bin])).ToArray();
                string Values(IEnumerable<double> values, string format) => string.Join(" / ", values.Select(value => value.ToString(format)));
                yield return $"{name} per 100 m, arterial / collector / alley: {Values(mean.Take(3).Select((count, tier) => count * 100 / metres[tier]), "F2" )}.";
                yield return $"{name} on arterial, mean west / middle / east: {Values(mean.Skip(3), "F1")}; minimum " +
                    string.Join(" / ", Enumerable.Range(3, 3).Select(bin => observations.Min(sample => sample[bin]))) + "; empty samples " +
                    string.Join(" / ", Enumerable.Range(3, 3).Select(bin => observations.Count(sample => sample[bin] == 0))) + ".";
            }
        }

        public bool HasGradedDensity()
        {
            foreach (var observations in new[] { vehicles, walkers })
            {
                var densities = Enumerable.Range(0, 3).Select(tier => observations.Average(sample => sample[tier]) / metres[tier]).ToArray();
                if (!(densities[0] >= 2 * densities[1] && densities[1] > densities[2])) return false;
                for (int sector = 3; sector < 6; sector++)
                    if (observations.Count(sample => sample[sector] == 0) > observations.Count * .05) return false;
            }
            return true;
        }
    }
}

[InitializeOnLoad]
public static class NavigationDistrictTrafficCheck
{
    const string Active = "AIT.DistrictTraffic.PlayCheck";
    const string Report = "Personal/NavigationDistrict/traffic-play-check.txt";
    static readonly FieldInfo Focus = typeof(RideTestSession).GetField("focus", BindingFlags.Instance | BindingFlags.NonPublic);
    static readonly BindingFlags InstancePrivate = BindingFlags.Instance | BindingFlags.NonPublic;
    static readonly MethodInfo BlockingVehicle = typeof(CityJunction).GetMethod("BlockingVehicle", InstancePrivate);
    static readonly List<string> results = new();
    static NavigationDistrictBuilder.TrafficDensity density;
    static float nextDensitySample;
    static DistrictTrafficFlow flow;
    static RideTestSession session;
    static Gamepad pad;
    static CityTrafficVehicle scooter;
    static Collider[] bodies;
    static Vector3 playerHold;
    static float began, previousFixed, scooterStart;
    static double started;
    static bool startedDriving, yielded, passed, sawCrossing, tookArterial;
    static bool redStop;
    static readonly HashSet<CityPedestrian> walking = new();
    static readonly HashSet<CityPedestrian> walkedAwayFromCrossing = new();
    static readonly Dictionary<CityPedestrian, float> finishedCrossingAt = new();
    static readonly HashSet<CityPedestrian> currentlyCrossing = new();
    static readonly Dictionary<CityTrafficVehicle, float> greenWaitSince = new();
    static readonly HashSet<CityTrafficVehicle> reportedWait = new();
    static float[] midTrialProgress;
    static float[] midTrialPedestrianDistance;
    static float[] travelledBeforePause;
    static double pauseCheckUntil;

    static NavigationDistrictTrafficCheck()
    {
        EditorApplication.playModeStateChanged += state =>
        {
            if (state != PlayModeStateChange.EnteredPlayMode || !SessionState.GetBool(Active, false)) return;
            started = EditorApplication.timeSinceStartup;
            EditorApplication.update += Tick;
        };
    }

    public static void Run()
    {
        EditorSceneManager.OpenScene(RideScenes.NavigationDistrictPath);
        SessionState.SetBool(Active, true);
        FirstRideLaunch.PlayCurrentScene(RideDisplayMode.Desktop);
    }

    static void Tick()
    {
        try
        {
            Require(EditorApplication.timeSinceStartup - started < 205,
                $"Timed out at {Time.time - began:F1} simulated seconds: {session?.Status}");
            if (!flow)
            {
                flow = Object.FindFirstObjectByType<DistrictTrafficFlow>();
                Require(flow && flow.vehicles.Length >= 20 && flow.pedestrians.Count(actor => actor.useSidewalkRoute) >= 15,
                    "Missing vehicles or sidewalk pedestrians");
                session = flow.session;
                if (!session || session.SetupUI == null) { flow = null; return; }
                density = NavigationDistrictBuilder.MeasureTrafficDensity();
                foreach (var camera in Object.FindObjectsByType<Camera>(FindObjectsSortMode.None)) camera.enabled = false;
                bodies = flow.vehicles.Select(vehicle => (Collider)vehicle.GetComponent<BoxCollider>())
                    .Concat(flow.pedestrians.Select(actor => (Collider)actor.GetComponent<CapsuleCollider>())).ToArray();
                Require(bodies.All(body => body && body.enabled), "An actor is missing its collision bounds");
                Require(flow.pedestrians.All(actor => actor.animationPlayer && actor.walkClip && actor.idleClip),
                    "A pedestrian is missing its imported animations");
                foreach (var actor in flow.pedestrians)
                {
                    var route = actor.walkLoop;
                    Require(route is { Length: > 8 } && Vector3.Distance(route[0].position, route[^1].position) < .01f,
                        actor.name + " does not have a continuous walking loop");
                    float length = route.Zip(route.Skip(1), (a, b) => Vector3.Distance(a.position, b.position)).Sum();
                    Require(length > 120, actor.name + " still has a short walk");
                    for (int i = 1; i < route.Length; i++)
                    {
                        var previous = route[i - 1].position;
                        var point = route[i].position;
                        var next = route[i == route.Length - 1 ? 1 : i + 1].position;
                        Require(Vector3.Dot((point - previous).normalized, (next - point).normalized) > -.92f,
                            $"{actor.name} doubles back at {point}");
                    }
                }
                pad = InputSystem.AddDevice<Gamepad>("DistrictTrafficCheckPad");
                InputSystem.onBeforeUpdate += Feed;
                pad.MakeCurrent();
                session.Settings.inputSource = RideInputSource.Gamepad;
                // Synchronous screenshots can stall input delivery in the batch editor.
                session.Settings.inputTimeoutSeconds = 2;
                session.Settings.mirrorsEnabled = false;
                ValidateArterialMovements();
            }
            Focus.SetValue(session, true);
            if (!startedDriving)
            {
                if (!session.TryStart()) return;
                began = Time.time;
                ValidateOpeningView();
                Time.timeScale = 8;
                startedDriving = true;
                scooter = flow.vehicles[3];
                scooterStart = scooter.Progress;
                scooter.Sample(scooter.Progress + 8, out playerHold, out float yaw, out _);
                session.Model.Reset(playerHold, yaw);
                return;
            }
            if (travelledBeforePause != null)
            {
                if (EditorApplication.timeSinceStartup < pauseCheckUntil) return;
                Require(travelledBeforePause.SequenceEqual(flow.vehicles.Select(vehicle => vehicle.Progress)), "Traffic moved while paused");
                Require(flow.pedestrians.All(actor => actor.animationPlayer.Cast<AnimationState>().All(state => state.speed == 0)),
                    "Pedestrian animations continued during pause");
                results.Add("Pause froze all vehicles and walking animations.");
                Finish(null);
                return;
            }
            if (Time.fixedTime == previousFixed) return;
            previousFixed = Time.fixedTime;
            Require(session.Running, "Traffic paused the ride: " + session.Status);
            ValidateNoContacts();
            if (Time.time - began >= nextDensitySample)
            {
                density.Sample(flow);
                nextDensitySample += 5;
            }
            ObserveGreenWaits();
            foreach (var actor in flow.pedestrians)
            {
                bool walkingNow = actor.animationPlayer.IsPlaying(actor.walkClip.name);
                if (actor.useSidewalkRoute && walkingNow && Vector3.Distance(actor.transform.position, actor.sidewalkStart) > 1)
                    walking.Add(actor);
                if (!actor.useAuthoredCrossing) continue;
                if (actor.Crossing && currentlyCrossing.Add(actor) && finishedCrossingAt.TryGetValue(actor, out float finished))
                    Require(actor.WalkedDistance - finished > 120, actor.name + " returned to the crosswalk before walking the block");
                if (!actor.Crossing && currentlyCrossing.Remove(actor)) finishedCrossingAt[actor] = actor.WalkedDistance;
                if (!actor.Crossing && actor.CrossingsCompleted > 0 && walkingNow &&
                    Vector3.Distance(actor.transform.position, actor.crossingStart) > 2 &&
                    Vector3.Distance(actor.transform.position, actor.crossingEnd) > 2)
                    walkedAwayFromCrossing.Add(actor);
            }
            if (!redStop)
                redStop = flow.vehicles.Any(vehicle => vehicle.Speed < .12f && vehicle.turns.Any(turn =>
                    turn.junction && turn.junction.signalControlled &&
                    turn.junction.ReadSignal(turn.phaseA) == PreviewSignalColour.Red &&
                    Mathf.Abs(turn.stop - Mathf.Repeat(vehicle.Progress, vehicle.Length)) < .16f));

            if (!yielded && Time.time - began > 4 && scooter.Speed < .15f && scooter.Progress - scooterStart > 2)
            {
                Require(Vector3.Distance(scooter.transform.position, playerHold) > 1.6f,
                    "Scooter did not leave a stopping gap ahead of the rider");
                Vector3 parked = session.course.stages[0].spawnPosition + Vector3.back * 4.9f;
                Require(session.roadNetwork.IsDrivable(parked, .4f), "Rider observation point is off asphalt");
                session.Model.Reset(parked, 90);
                yielded = true;
                results.Add("A scooter slowed and stopped behind a stationary rider, then had the lane released.");
            }
            var first = flow.vehicles[4];
            var second = flow.vehicles[5];
            if (!passed && Vector3.Distance(first.transform.position, second.transform.position) < 2.6f &&
                Vector3.Dot(first.transform.forward, second.transform.forward) < -.75f && first.Speed > .6f && second.Speed > .6f)
            {
                passed = true;
                results.Add("Two opposing scooters passed while moving in the northern alley circuit.");
                Capture("traffic-narrow", first.transform.position - first.transform.forward * 6 + Vector3.up * 1.5f,
                    (first.transform.position + second.transform.position) / 2 + Vector3.up * 1.05f, 67);
            }
            if (!sawCrossing && flow.pedestrians[4].Crossing && flow.pedestrians[4].animationPlayer.IsPlaying("Walk") &&
                session.roadNetwork.IsDrivable(flow.pedestrians[4].transform.position, .65f))
            {
                var actor = flow.pedestrians[4];
                Vector3 direction = (actor.crossingEnd - actor.crossingStart).normalized;
                Vector3 towardJunction = Vector3.Cross(Vector3.up, direction);
                Vector3 point = (actor.crossingStart + actor.crossingEnd) / 2;
                Capture("traffic-school-crossing", point - towardJunction * 10 + Vector3.up * 1.44f,
                    point + Vector3.up * 1.25f, 64);
                sawCrossing = true;
            }
            if (!tookArterial && Time.time - began > 7)
            {
                var stage = session.course.stages[0];
                var direction = Quaternion.Euler(0, stage.spawnYaw, 0) * Vector3.forward;
                Vector3 eye = stage.spawnPosition + direction * 13 + Vector3.up * 1.55f;
                Capture("traffic-sidewalk", eye, eye + direction * 40, 62);
                tookArterial = true;
            }
            if (midTrialProgress == null && Time.time - began > 170)
            {
                midTrialProgress = flow.vehicles.Select(vehicle => vehicle.Progress).ToArray();
                midTrialPedestrianDistance = flow.pedestrians.Select(actor => actor.WalkedDistance).ToArray();
            }
            if (Time.time - began < 280) return;
            results.AddRange(density.Describe());
            Require(density.HasGradedDensity(), "Road class density or arterial continuity did not meet the trial target");
            Require(yielded && scooter.Progress > scooterStart + 100, "Scooter did not yield to the rider and resume");
            Require(passed, $"The opposing scooters never met while moving. {Describe(first)}; {Describe(second)}");
            Require(redStop, "No vehicle was observed stopped at a red light");
            Require(walking.Count == flow.pedestrians.Count(actor => actor.useSidewalkRoute),
                "Sidewalk walkers missing motion: " + string.Join(", ",
                    flow.pedestrians.Where(actor => actor.useSidewalkRoute && !walking.Contains(actor)).Select(actor => actor.name)));
            Require(sawCrossing && flow.pedestrians.Where(actor => actor.useAuthoredCrossing).All(actor => actor.CrossingsCompleted > 0),
                "A crossing pedestrian did not finish a protected crossing");
            Require(walkedAwayFromCrossing.Count == flow.pedestrians.Count(actor => actor.useAuthoredCrossing),
                "A crossing pedestrian did not walk down the roadside after reaching the curb");
            Require(flow.pedestrians.Count(actor => actor.WalkLoopsCompleted > 0) >= 5,
                "Too few pedestrians completed a circuit");
            for (int i = 0; i < flow.pedestrians.Length; i++)
            {
                var actor = flow.pedestrians[i];
                float recent = actor.WalkedDistance - midTrialPedestrianDistance[i];
                Require(actor.WalkedDistance > 160 && recent > 55,
                    $"{actor.name} stopped progressing at {actor.transform.position:F2} (total {actor.WalkedDistance:F1} m, recent {recent:F1} m)");
                results.Add($"{actor.name}: walked {actor.WalkedDistance:F1} m, completed {actor.WalkLoopsCompleted} whole loops.");
            }
            for (int i = 0; i < flow.vehicles.Length; i++)
            {
                var vehicle = flow.vehicles[i];
                float moved = vehicle.Progress - vehicle.initialProgress;
                float recent = vehicle.Progress - midTrialProgress[i];
                if (moved <= 108 || recent <= 15)
                    throw new InvalidOperationException($"{vehicle.name} travelled {moved:F1} m, {recent:F1} m since mid-trial. {Describe(vehicle)}");
                results.Add($"{vehicle.name} drove {moved:F1} m without contact ({recent:F1} m since mid-trial).");
            }
            results.Add("Vehicles stopped before the line on red. All sidewalk pedestrians walked with their animation playing.");
            results.Add("All three crossing pedestrians used all-red protection and continued around a block after crossing.");
            travelledBeforePause = flow.vehicles.Select(vehicle => vehicle.Progress).ToArray();
            session.Pause("Traffic check pause");
            pauseCheckUntil = EditorApplication.timeSinceStartup + .6;
        }
        catch (Exception error) { Finish(error); }
    }

    static void ValidateOpeningView()
    {
        var stage = session.course.stages[0];
        Vector3 eye = stage.spawnPosition + Vector3.up * 1.55f;
        var forward = Quaternion.Euler(0, stage.spawnYaw, 0) * Vector3.forward;
        var vehicles = flow.vehicles.Where(vehicle => InView(vehicle.transform, 110, 1)).ToArray();
        var pedestrians = flow.pedestrians.Where(actor => actor.useSidewalkRoute && InView(actor.transform, 65, 1.3f)).ToArray();
        string detail = $"Opening view: {vehicles.Length} vehicles ({string.Join(", ", vehicles.Select(vehicle => vehicle.name))}) " +
            $"and {pedestrians.Length} sidewalk pedestrians.";
        results.Add(detail);
        Capture("traffic-arterial", eye, eye + forward * 40, 58);
        Require(vehicles.Length >= 3 && pedestrians.Length >= 2, detail);

        bool InView(Transform actor, float range, float height)
        {
            var point = actor.position + Vector3.up * height;
            var delta = point - eye;
            return delta.sqrMagnitude <= range * range && Vector3.Angle(delta, forward) < 36 &&
                (!Physics.Linecast(eye, point, out var hit, ~0, QueryTriggerInteraction.Ignore) || hit.transform == actor);
        }
    }

    static string Describe(CityTrafficVehicle vehicle)
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        object[] args = { 0f };
        var turn = (CityTrafficTurn)typeof(CityTrafficVehicle).GetMethod("NextTurn", flags).Invoke(vehicle, args);
        float lap = (float)args[0];
        float distance = (float)typeof(DistrictTrafficFlow).GetMethod("FreeDistance", flags).Invoke(flow, new object[] {vehicle});
        bool exit = (bool)typeof(DistrictTrafficFlow).GetMethod("ExitClear", flags)
            .Invoke(flow, new object[] {vehicle, lap + turn.end, lap + turn.clear});
        var blockedBy = new List<string>();
        if (!exit)
        {
            var obstacles = (System.Collections.IList)typeof(DistrictTrafficFlow).GetField("obstacles", flags).GetValue(flow);
            var saved = obstacles.Cast<object>().ToArray();
            var names = flow.vehicles.Where(other => other != vehicle).Select(other => other.name)
                .Concat(flow.pedestrians.Select(actor => actor.name)).Append("rider").ToArray();
            for (int i = 0; i < saved.Length; i++)
            {
                obstacles.Clear();
                obstacles.Add(saved[i]);
                if (!(bool)typeof(DistrictTrafficFlow).GetMethod("ExitClear", flags)
                    .Invoke(flow, new object[] {vehicle, lap + turn.end, lap + turn.clear}))
                    blockedBy.Add(names[i]);
            }
            obstacles.Clear();
            foreach (var obstacle in saved) obstacles.Add(obstacle);
        }
        var blocker = turn.junction ? BlockingVehicle.Invoke(turn.junction, new object[] { vehicle, turn, turn.phaseA }) as CityTrafficVehicle : null;
        string signal = turn.junction ? turn.junction.ReadSignal(turn.phaseA).ToString() : "uncontrolled";
        return $"{vehicle.name} at {vehicle.transform.position:F2}, {vehicle.Progress:F2} m, {vehicle.Speed:F1} m/s; " +
            $"stop {lap + turn.stop:F2}, clear {lap + turn.clear:F2}, room {distance:F2}, available exit {exit}, " +
            $"{turn.junction?.name} {signal} conflict with {blocker?.name}, exit blocked by {string.Join(", ", blockedBy)}";
    }

    static void ValidateArterialMovements()
    {
        var turnEntries = flow.vehicles.SelectMany(vehicle => vehicle.turns.Select(turn => (vehicle, turn))).ToArray();
        var arterial = turnEntries.Where(entry => entry.turn.approachLane != 0).ToArray();
        Require(arterial.Any(entry => entry.turn.direction == -1) && arterial.Any(entry => entry.turn.direction == 1),
            "The district must exercise both arterial turn directions");
        Require(arterial.All(entry => entry.turn.direction == 0 ||
            entry.turn.approachLane == (entry.turn.direction < 0 ? 1 : 2)), "A turning vehicle approaches in the wrong lane");
        var arrows = flow.transform.parent.Find("Arterial lane arrows");
        Require(arrows && arrows.GetComponent<MeshFilter>().sharedMesh.vertexCount > 0, "Missing arterial lane arrows");
        var leftOrRight = arterial.First(entry => entry.vehicle.name == "Sedan leaving the western entrance" &&
            entry.turn.junction && entry.turn.junction.name == "near signals");
        leftOrRight.vehicle.Sample(leftOrRight.turn.start - 18, out var from, out float yaw, out _);
        var direction = Quaternion.Euler(0, yaw, 0) * Vector3.forward;
        Capture("traffic-turn-lanes", from + Vector3.up * 3.6f - CityRoadNetwork.Right(direction) * 1.45f,
            from + direction * 17, 56);

        const string junctionName = "south-inner-east-top signals";
        var blue = arterial.Single(entry => entry.vehicle.name == "Sedan across the central avenue" && entry.turn.junction.name == junctionName);
        var white = arterial.Single(entry => entry.vehicle.name == "SUV on the school rear street" && entry.turn.junction.name == junctionName);
        Require(blue.turn.phaseA == white.turn.phaseA, "The two arterial through movements should share a signal phase");
        var reserve = typeof(CityJunction).GetMethod("TryReserve", InstancePrivate, null,
            new[] { typeof(CityTrafficVehicle), typeof(CityTrafficTurn), typeof(bool) }, null);
        var elapsed = typeof(CityJunction).GetField("elapsed", InstancePrivate);
        var junction = blue.turn.junction;
        object previous = elapsed.GetValue(junction);
        elapsed.SetValue(junction, (blue.turn.phaseA ? 4f : 27f) - junction.phaseOffsetSeconds);
        try
        {
            Require(Reserve(white) && Reserve(blue), "The blue sedan is still blocked by a non-conflicting movement on green");
            Require(!(bool)reserve.Invoke(junction, new object[] { flow.vehicles[0], blue.turn, false }),
                "A conflicting vehicle received a reservation");
            Require(!junction.TryBeginPedestrian(), "Pedestrian clearance overlapped moving vehicles");
            results.Add("The blue sedan and the opposing SUV can use the same green concurrently. Conflicting movements still wait.");
        }
        finally
        {
            junction.Release(blue.vehicle);
            junction.Release(white.vehicle);
            elapsed.SetValue(junction, previous);
        }

        bool Reserve((CityTrafficVehicle vehicle, CityTrafficTurn turn) entry) =>
            (bool)reserve.Invoke(junction, new object[] { entry.vehicle, entry.turn, false });
    }

    static void ObserveGreenWaits()
    {
        foreach (var vehicle in flow.vehicles)
        {
            float position = Mathf.Repeat(vehicle.Progress, vehicle.Length);
            bool waiting = vehicle.Speed < .2f && vehicle.turns.Any(turn =>
                turn.junction && turn.junction.signalControlled && Mathf.Abs(turn.stop - position) < .3f &&
                turn.junction.ReadSignal(turn.phaseA) == PreviewSignalColour.Green);
            if (!waiting)
            {
                greenWaitSince.Remove(vehicle);
                continue;
            }
            if (greenWaitSince.TryAdd(vehicle, Time.time) || Time.time - greenWaitSince[vehicle] < .8f) continue;
            if (reportedWait.Add(vehicle)) results.Add("Green hold: " + Describe(vehicle));
        }
    }

    static void ValidateNoContacts()
    {
        for (int i = 0; i < bodies.Length; i++)
            for (int j = i + 1; j < bodies.Length; j++)
            {
                var a = bodies[i];
                var b = bodies[j];
                if ((a.transform.position - b.transform.position).sqrMagnitude > 36) continue;
                bool overlap = Physics.ComputePenetration(a, a.transform.position, a.transform.rotation,
                    b, b.transform.position, b.transform.rotation, out _, out float depth);
                Require(!overlap || depth <= .015f, $"{a.name} and {b.name} overlapped by {depth:F3} m");
            }
        foreach (var actor in flow.pedestrians.Where(actor => actor.Crossing))
            Require(actor.ActiveCrossing && actor.ActiveCrossing.PedestrianClearance, "Crossing started without reserving the road");
    }

    static void Capture(string name, Vector3 from, Vector3 to, float fov)
    {
        if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Null)
            UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/" + name + ".png", from, to, fov);
    }

    static void Feed() => InputSystem.QueueStateEvent(pad, new GamepadState());
    static void Require(bool ok, string reason)
    { if (!ok) throw new InvalidOperationException(reason); }

    static void Finish(Exception error)
    {
        EditorApplication.update -= Tick;
        SessionState.SetBool(Active, false);
        InputSystem.onBeforeUpdate -= Feed;
        if (pad != null && pad.added) InputSystem.RemoveDevice(pad);
        if (error != null && startedDriving)
        {
            if (Time.time - began < 280) results.AddRange(density.Describe());
            results.AddRange(flow.vehicles.Select(vehicle =>
                $"{vehicle.name}: travelled {vehicle.Progress - vehicle.initialProgress:F1} m"));
            results.AddRange(flow.pedestrians.Where(actor => actor.useAuthoredCrossing).Select(actor =>
                $"{actor.name}: completed {actor.CrossingsCompleted} crossings"));
            results.AddRange(flow.pedestrians.Select(actor =>
                $"{actor.name}: {actor.WalkedDistance:F1} m, {actor.WalkLoopsCompleted} loops, at {actor.transform.position:F2}"));
        }
        File.WriteAllLines(Report, new[] { error == null ? "PASS" : "FAIL", error?.ToString() ?? "" }.Concat(results));
        if (error != null) Debug.LogException(error);
        EditorApplication.Exit(error == null ? 0 : 1);
    }
}
