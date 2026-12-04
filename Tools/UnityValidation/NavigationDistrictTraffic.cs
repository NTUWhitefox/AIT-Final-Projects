using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AIT.Riding;
using AIT.Riding.Editor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

public sealed partial class NavigationDistrictBuilder
{
    static readonly string[] northCircuit = { "near", "far", "school-back-west", "first-right", "near-north", "near-inlet" };
    static readonly string[] rearSchool = { "school-back-mid", "school-side-south", "east-cut-north", "school-back-east",
        "east-junction", "south-inner-east-top", "east-cut-south", "south-inner-mid-top", "west-cut-south",
        "south-inner-west-top", "far", "school-back-west", "west-cut-north" };
    static readonly string[] westCircuit = { "west", "near", "near-inlet", "west-alley-turn", "west-inlet" };
    static readonly string[] northAlleys = { "west-alley-south", "north-link-south", "east-alley-south",
        "east-alley-north", "north-link-north", "west-alley-north" };
    static readonly string[] opposingNorthAlleys = { "north-link-south", "west-alley-south", "west-alley-north",
        "north-link-north", "east-alley-north", "east-alley-south" };
    static readonly string[] aroundSchool = { "east-link-south", "school-corner", "school-back-east", "east-cut-north",
        "school-side-south", "school-side-bend", "school-side-north", "east-block", "east-alley-south",
        "east-alley-north", "east-entry", "east-bend", "east-branch-south" };
    static readonly string[] westArterial = { "west", "near", "south-west-upper", "south-park-east", "south-park-west" };
    static readonly string[] southwest = { "market-west", "south-slope-south", "west-south", "south-slope-west",
        "south-slope-turn", "south-slope-north", "south-far", "slope-cross-east", "market-new-west" };
    static readonly string[] southwestCars = { "market-west", "south-slope-south", "west-south", "south-slope-west",
        "west-gate", "south-park-west", "west", "near", "far", "south-main-west", "south-offset-west",
        "south-far", "slope-cross-east", "market-new-west" };
    static readonly string[] southeast = { "east-gate", "river-slope-east", "river-slope-lower", "river-bend",
        "south-short-bottom", "market-east", "market-river-west", "market-north", "mid-lane", "south-inner-east-bottom",
        "river-cross-north", "south-mid", "river-alley-top", "east-estate-bottom" };
    static readonly string[] eastArterial = { "east-junction", "east", "east-estate-east", "east-estate-main",
        "east-estate-bend", "east-estate-top" };
    static readonly string[] marketAlleys = { "market-new-west", "market-west", "market-new-south", "workshop-end" };
    static readonly string[] eastAlleys = { "east-estate-bottom", "river-alley-top", "river-alley-bend",
        "river-main-east", "south-short-east" };
    static readonly string[] centralArterial = { "west", "near", "far", "south-inner-west-top", "west-cut-south",
        "south-inner-mid-top", "east-cut-south", "south-inner-east-top", "east-junction", "school-back-east",
        "east-cut-north", "school-side-south", "school-back-mid", "west-cut-north", "school-back-west",
        "near-inlet", "west-alley-turn", "west-inlet" };
    static readonly string[] eastCollector = { "east-junction", "east", "east-estate-east", "east-gate",
        "east-estate-bottom", "river-alley-top", "south-mid", "south-offset-east", "south-main-east", "east-estate-top" };
    static readonly string[] eastThrough = { "east-junction", "east", "east-estate-east", "east-gate",
        "east-estate-bottom", "east-estate-main", "east-estate-east", "east", "east-junction", "south-inner-east-top",
        "east-cut-south", "east-cut-north", "school-back-east" };

    public static void RunTrafficRefresh()
    {
        var scene = EditorSceneManager.OpenScene(RideScenes.NavigationDistrictPath);
        var layout = ReadLayout(out var nodes);
        var runtime = scene.GetRootGameObjects().SelectMany(root => root.GetComponentsInChildren<CityRoadRuntime>()).Single();
        BuildDistrictTraffic(scene, runtime, layout, nodes);
        EditorSceneManager.SaveScene(scene);
        UnityEditor.AssetDatabase.SaveAssets();
    }

    static void BuildDistrictTraffic(Scene scene, CityRoadRuntime runtime, Layout layout, Dictionary<string, Node> nodes)
    {
        var old = runtime.transform.Find("District traffic");
        if (old) Object.DestroyImmediate(old.gameObject);
        BuildArterialLaneArrows(runtime.transform, layout);
        var root = new GameObject("District traffic");
        root.transform.SetParent(runtime.transform, false);
        var flow = root.AddComponent<DistrictTrafficFlow>();
        flow.session = runtime.session;
        var controllers = layout.junctions.Where(node => node.Signalized)
            .Select((node, index) => (node, junction: runtime.junctions[index]))
            .ToDictionary(pair => pair.node.id, pair => pair.junction);
        CityJunction Control(Node node)
        {
            if (controllers.TryGetValue(node.id, out var existing)) return existing;
            var obj = new GameObject(node.id + " yield");
            obj.transform.SetParent(root.transform, false);
            var junction = obj.AddComponent<CityJunction>();
            junction.session = flow.session;
            controllers.Add(node.id, junction);
            return junction;
        }
        var source = EditorSceneManager.OpenScene(RideScenes.KoboTrafficPath, OpenSceneMode.Additive);
        var vehicleAssets = source.GetRootGameObjects().SelectMany(obj => obj.GetComponentsInChildren<CityTrafficVehicle>())
            .ToDictionary(vehicle => vehicle.name);
        var people = source.GetRootGameObjects().SelectMany(obj => obj.GetComponentsInChildren<CityPedestrian>())
            .Where(actor => actor.useSidewalkRoute).OrderBy(actor => actor.name).ToArray();
        Component Clone(Component model, string name)
        {
            var copy = Object.Instantiate(model.gameObject);
            SceneManager.MoveGameObjectToScene(copy, scene);
            copy.name = name;
            copy.transform.SetParent(root.transform, false);
            return copy.GetComponent(model.GetType());
        }
        var report = new List<string>();
        var placedVehicles = new List<CityTrafficVehicle>();
        void Vehicle(string name, string model, string[] circuit, float cruising, float start, bool outsideLane = false)
        {
            var vehicle = (CityTrafficVehicle)Clone(vehicleAssets[model], name);
            vehicle.session = flow.session;
            vehicle.districtFlow = flow;
            vehicle.cruiseKph = cruising;
            var arms = circuit.Select((id, i) => nodes[id].arms.Single(arm => arm.Other.id == circuit[(i + 1) % circuit.Length])).ToArray();
            BakeVehicleLoop(vehicle, arms, runtime.network, Control, start, outsideLane, placedVehicles);
            placedVehicles.Add(vehicle);
            report.Add($"{name}: {vehicle.Length:F1} m loop; minimum street width {arms.Min(arm => arm.street.width):F1} m");
        }
        Vehicle("Sedan on the western streets", "Sedan", northCircuit, 28, .06f);
        Vehicle("Second sedan on the western streets", "Sedan", northCircuit, 24, .24f);
        Vehicle("SUV on the school rear street", "SUV", rearSchool, 24, .10f);
        Vehicle("Scooter on the western connector", "Scooter with rider", westCircuit, 24, .09f);
        Vehicle("Scooter in the northern alleys", "Scooter with rider", northAlleys, 14, .09f);
        Vehicle("Opposing scooter in the northern alleys", "Scooter with rider", opposingNorthAlleys, 13, .09f);
        Vehicle("Scooter around the school", "Scooter with rider", aroundSchool, 19, .08f);
        Vehicle("Sedan leaving the western entrance", "Sedan", westArterial, 29, .12f, outsideLane: true);
        Vehicle("Oncoming SUV at the western entrance", "SUV", westArterial.Reverse().ToArray(), 26, .63f, outsideLane: true);
        Vehicle("Oncoming scooter at the western entrance", "Scooter with rider", westCircuit.Reverse().ToArray(), 23, .60f);
        Vehicle("Scooter across the central avenue", "Scooter with rider", rearSchool, 25, .43f);
        Vehicle("Sedan across the central avenue", "Sedan", rearSchool.Reverse().ToArray(), 26, .36f, outsideLane: true);
        Vehicle("Scooter on the north school frontage", "Scooter with rider", aroundSchool.Reverse().ToArray(), 18, .52f);
        Vehicle("SUV on the southwest streets", "SUV", southwestCars, 23, .03f);
        Vehicle("Scooter on the southwest streets", "Scooter with rider", southwest.Reverse().ToArray(), 20, .49f);
        Vehicle("Sedan on the southeast streets", "Sedan", southeast, 26, .28f);
        Vehicle("SUV on the southeast streets", "SUV", southeast.Reverse().ToArray(), 25, .43f);
        Vehicle("Scooter on the east avenue", "Scooter with rider", eastArterial, 28, .13f);
        Vehicle("Oncoming scooter on the east avenue", "Scooter with rider", eastThrough, 26, .64f);
        Vehicle("Scooter in the market lanes", "Scooter with rider", marketAlleys, 16, .57f);
        Vehicle("Scooter on the east neighbourhood lanes", "Scooter with rider", eastAlleys, 16, .26f);
        Vehicle("Opposing scooter on the east neighbourhood lanes", "Scooter with rider", eastAlleys.Reverse().ToArray(), 17, .45f);

        var westboundPark = westArterial.Reverse().ToArray();
        var westboundSchool = rearSchool.Reverse().ToArray();
        var westboundCentral = centralArterial.Reverse().ToArray();
        var inboundCollector = eastCollector.Reverse().ToArray();
        Vehicle("West avenue eastbound sedan", "Sedan", westArterial, 27, .24f, outsideLane: true);
        Vehicle("West avenue eastbound scooter", "Scooter with rider", westArterial, 24, .48f, outsideLane: true);
        Vehicle("West avenue westbound sedan", "Sedan", westboundPark, 29, .48f, outsideLane: true);
        Vehicle("West avenue westbound scooter", "Scooter with rider", westboundPark, 25, .77f);
        Vehicle("West avenue north connector scooter", "Scooter with rider", westCircuit, 24, .18f);
        Vehicle("West avenue returning scooter", "Scooter with rider", westCircuit.Reverse().ToArray(), 22, .52f);
        Vehicle("Central avenue eastbound scooter A", "Scooter with rider", centralArterial, 27, .06f, outsideLane: true);
        Vehicle("Central avenue eastbound scooter B", "Scooter with rider", centralArterial, 28, .32f);
        Vehicle("Central avenue eastbound scooter C", "Scooter with rider", centralArterial, 25, .54f, outsideLane: true);
        Vehicle("Central avenue westbound scooter A", "Scooter with rider", westboundCentral, 26, .29f);
        Vehicle("Central avenue westbound scooter B", "Scooter with rider", westboundCentral, 28, .67f, outsideLane: true);
        Vehicle("Central avenue westbound scooter C", "Scooter with rider", westboundCentral, 25, .85f);
        Vehicle("Central avenue eastbound sedan", "Sedan", westboundSchool, 27, .49f);
        Vehicle("Central avenue eastbound SUV", "SUV", westboundSchool, 24, .68f, outsideLane: true);
        Vehicle("Central avenue westbound sedan", "Sedan", rearSchool, 26, .52f, outsideLane: true);
        Vehicle("Central avenue westbound SUV", "SUV", rearSchool, 25, .65f);
        Vehicle("East avenue outbound scooter A", "Scooter with rider", eastArterial, 25, .23f, outsideLane: true);
        Vehicle("East avenue outbound scooter B", "Scooter with rider", eastThrough, 27, .12f);
        Vehicle("East avenue inbound scooter A", "Scooter with rider", eastThrough, 25, .57f, outsideLane: true);
        Vehicle("East avenue inbound scooter B", "Scooter with rider", eastThrough.Reverse().ToArray(), 27, .23f);
        Vehicle("East avenue outbound sedan", "Sedan", eastCollector, 26, .10f);
        Vehicle("East avenue inbound sedan", "Sedan", inboundCollector, 25, .83f, outsideLane: true);
        Vehicle("East avenue through scooter A", "Scooter with rider", eastThrough, 26, .27f, outsideLane: true);
        Vehicle("East avenue through scooter B", "Scooter with rider", eastThrough.Reverse().ToArray(), 25, .46f, outsideLane: true);
        Vehicle("East district collector scooter", "Scooter with rider", eastCollector, 23, .54f, outsideLane: true);
        Vehicle("South district collector sedan", "Sedan", southeast, 24, .53f);
        Vehicle("Southwest collector sedan", "Sedan", southwestCars, 25, .18f);
        Vehicle("Southeast collector scooter", "Scooter with rider", southeast.Reverse().ToArray(), 23, .66f);
        flow.vehicles = placedVehicles.ToArray();
        BakeMovementConflicts(flow.vehicles, report);
        Arm From(string from, string to) => nodes[from].arms.Single(arm => arm.Other.id == to);
        CityPedestrian Pedestrian(string name, int appearance)
        {
            var actor = (CityPedestrian)Clone(people[appearance], name);
            actor.actorId = name;
            actor.runtime = runtime;
            actor.districtFlow = flow;
            actor.speed = appearance == 0 ? 1.22f : 1.38f;
            return actor;
        }

        CityPedestrian Walker(string name, Arm arm, int appearance, int side, float begin, bool spreadAcrossLoop = false)
        {
            var actor = Pedestrian(name, appearance);
            actor.useSidewalkRoute = true;
            actor.useAuthoredCrossing = false;
            actor.initialWait = spreadAcrossLoop ? 0 : appearance * .6f;
            if (spreadAcrossLoop) actor.speed = 1.28f;
            SetWalkLoop(actor, WalkLoop(arm, side, begin, spreadAcrossLoop));
            return actor;
        }

        CityPedestrian Cross(string name, Arm arm, int appearance, int side, float startWait)
        {
            var actor = Pedestrian(name, appearance);
            actor.useSidewalkRoute = false;
            actor.useAuthoredCrossing = true;
            actor.initialWait = startWait;
            var junction = Control(arm.atStart ? arm.street.a : arm.street.b);
            actor.node = Array.IndexOf(runtime.junctions, junction);
            if (actor.node < 0) throw new InvalidOperationException("Crossing has no signal controller: " + name);
            SetWalkLoop(actor, WalkWithCrossing(arm, junction, side));
            int crossing = Array.FindIndex(actor.walkLoop, step => step.crossing);
            actor.crossingStart = actor.walkLoop[crossing - 1].position;
            actor.crossingEnd = actor.walkLoop[crossing].position;
            return actor;
        }

        void SetWalkLoop(CityPedestrian actor, CityPedestrianWaypoint[] loop)
        {
            actor.walkLoop = loop;
            actor.sidewalkStart = loop[0].position;
            actor.transform.SetPositionAndRotation(loop[0].position, Quaternion.LookRotation(loop[1].position - loop[0].position));
            float metres = WalkLength(loop.Select(step => step.position).ToArray());
            report.Add($"{actor.name}: {metres:F1} m walk; {loop.Count(step => step.crossing)} crosswalk legs.");
        }

        CityPedestrian AvenueWalker(string name, int appearance, Arm arm, float fraction)
        {
            var actor = Pedestrian(name, appearance);
            actor.initialWait = appearance * .6f;
            var start = arm.atStart ? arm.street.a : arm.street.b;
            SetWalkLoop(actor, AvenueWalkLoop(arm, Control(start), Control(arm.Other), fraction));
            return actor;
        }

        flow.pedestrians = new[]
        {
            Walker("Arterial south sidewalk", From("near", "far"), 0, 1, .26f),
            Walker("Arterial north sidewalk", From("near", "far"), 1, -1, .88f),
            Walker("School frontage pedestrian", From("east-link-south", "school-corner"), 0, 1, .08f),
            Cross("School front crossing", From("east-link-south", "east-branch-south"), 1, 1, 6),
            Cross("School rear crossing", From("east-cut-north", "school-side-south"), 0, -1, 5),
            Cross("Central street crossing", From("near", "west"), 1, -1, 11),
            Walker("Western avenue south sidewalk", From("west", "near"), 0, 1, .34f),
            Walker("Western avenue north sidewalk", From("west", "near"), 1, -1, .15f, spreadAcrossLoop: true),
            Walker("Western avenue near the junction", From("west", "near"), 0, -1, .61f),
            Walker("Central avenue south sidewalk", From("west-cut-south", "south-inner-mid-top"), 1, 1, .2f),
            Walker("Central avenue north sidewalk", From("west-cut-south", "south-inner-mid-top"), 0, -1, .04f, spreadAcrossLoop: true),
            Walker("Eastern avenue south sidewalk", From("east-junction", "east"), 1, 1, .28f),
            Walker("East school approach pedestrian", From("east-junction", "school-back-east"), 0, -1, .24f),
            Walker("East estate pedestrian", From("east", "east-estate-east"), 1, 1, .85f),
            Walker("Northern school pedestrian", From("east-branch-south", "east-link-south"), 0, 1, .5f),
            Walker("Southwest pedestrian", From("south-slope-south", "west-south"), 1, 1, .82f),
            AvenueWalker("Market northwest sidewalk", 0, From("market-west", "market-new-south"), .28f),
            Walker("Market northeast sidewalk", From("market-east", "market-new-south"), 1, 1, .7f),
            AvenueWalker("Southeast pedestrian", 0, From("river-bend", "south-short-bottom"), .39f),
            Walker("Southern residential pedestrian", From("mid-lane", "south-inner-east-bottom"), 1, 1, .75f),
            Walker("North residential alley pedestrian", From("review-west", "review-east"), 1, -1, .53f),
            Walker("School rear alley pedestrian", From("school-back-west", "west-cut-north"), 0, 1, .13f),
            Walker("West avenue south pedestrian A", From("west", "near"), 1, 1, .13f),
            Walker("West avenue south pedestrian B", From("west", "near"), 0, 1, .59f),
            Walker("West avenue south pedestrian C", From("west", "near"), 0, 1, .80f),
            Walker("West avenue north pedestrian A", From("west", "near"), 0, -1, .40f, spreadAcrossLoop: true),
            Walker("West avenue north pedestrian B", From("west", "near"), 1, -1, .65f, spreadAcrossLoop: true),
            Walker("West avenue north pedestrian C", From("west", "near"), 1, -1, .90f, spreadAcrossLoop: true),
            Walker("Central west south pedestrian", From("near", "far"), 0, 1, .73f),
            Walker("Central west north pedestrian", From("near", "far"), 1, -1, .37f),
            Walker("Central west rear crossing block", From("far", "south-inner-west-top"), 1, -1, .41f),
            Walker("North collector pedestrian A", From("second-right", "west-alley-south"), 0, -1, .35f),
            Walker("North collector pedestrian B", From("first-right", "centre-south"), 0, -1, .52f),
            Walker("Central north apartment frontage A", From("west-cut-south", "south-inner-mid-top"), 1, -1, .29f, spreadAcrossLoop: true),
            Walker("North collector pedestrian C", From("centre-south", "south-block"), 0, -1, .64f),
            Walker("Central north apartment frontage B", From("west-cut-south", "south-inner-mid-top"), 1, -1, .54f, spreadAcrossLoop: true),
            Walker("North collector pedestrian D", From("near-north", "first-right"), 1, -1, .48f),
            Walker("Central school block north frontage", From("east-cut-south", "south-inner-east-top"), 0, -1, .34f),
            Walker("Central east south frontage", From("south-inner-east-top", "east-junction"), 0, 1, .47f),
            Walker("Central east north frontage", From("south-inner-east-top", "east-junction"), 1, -1, .68f),
            AvenueWalker("East avenue pedestrian A", 0, From("east-junction", "east"), .18f),
            AvenueWalker("East avenue pedestrian B", 1, From("east-junction", "east"), .40f),
            AvenueWalker("East avenue pedestrian C", 0, From("east-junction", "east"), .71f),
            Walker("East avenue south pedestrian A", From("east-junction", "east"), 1, 1, .12f),
            Walker("Central north apartment frontage C", From("west-cut-south", "south-inner-mid-top"), 0, -1, .79f, spreadAcrossLoop: true),
            Walker("East avenue south pedestrian C", From("east-junction", "east"), 1, 1, .83f),
            Walker("South collector pedestrian A", From("south-near", "south-slope-north"), 0, -1, .48f),
            Walker("South collector pedestrian B", From("south-far", "south-offset-west"), 0, -1, .66f),
            Walker("Southwest collector pedestrian", From("west-gate", "south-near"), 1, -1, .26f),
            AvenueWalker("Southeast collector pedestrian A", 0, From("river-bend", "south-short-bottom"), .19f),
            AvenueWalker("Southeast collector pedestrian B", 1, From("river-bend", "south-short-bottom"), .71f),
            Walker("South collector market frontage", From("mid-lane", "market-north"), 1, -1, .53f),
            AvenueWalker("Market collector east sidewalk", 1, From("market-west", "market-new-south"), .73f)
        };
        report.Add($"{flow.vehicles.Length} vehicles; {flow.pedestrians.Count(actor => actor.useSidewalkRoute)} sidewalk walkers; " +
            $"{flow.pedestrians.Count(actor => actor.useAuthoredCrossing)} occasional crossings.");
        EditorSceneManager.CloseScene(source, removeScene: true);
        BuildHazards(flow, layout, nodes);
        File.WriteAllLines(Output + "/traffic-authoring.txt", report);
    }

    static void BakeMovementConflicts(IEnumerable<CityTrafficVehicle> vehicles, List<string> report)
    {
        var movements = vehicles.SelectMany(vehicle => vehicle.turns.Where(turn => turn.junction && turn.junction.signalControlled)
            .Select(turn => (vehicle, turn))).ToArray();
        for (int i = 0; i < movements.Length; i++) movements[i].turn.movementId = i + 1;
        int parallelPairs = 0;
        foreach (var junction in movements.GroupBy(movement => movement.turn.junction))
        {
            var turns = junction.Select(movement => movement.turn).ToArray();
            var sweeps = junction.Select(movement => Sweep(movement.vehicle, movement.turn)).ToArray();
            var conflicts = turns.Select(_ => new List<int>()).ToArray();
            for (int i = 0; i < turns.Length; i++)
                for (int j = i + 1; j < turns.Length; j++)
                {
                    if (turns[i].phaseA != turns[j].phaseA) continue;
                    if (!sweeps[i].Any(a => sweeps[j].Any(b => Overlaps(a, b))))
                    {
                        parallelPairs++;
                        continue;
                    }
                    conflicts[i].Add(turns[j].movementId);
                    conflicts[j].Add(turns[i].movementId);
                }
            for (int i = 0; i < turns.Length; i++) turns[i].conflictingMovements = conflicts[i].ToArray();
        }
        report.Add($"{parallelPairs} pairs of non-conflicting movements on the same green phase.");

        static CityRoadArea[] Sweep(CityTrafficVehicle vehicle, CityTrafficTurn turn)
        {
            var body = vehicle.GetComponent<BoxCollider>();
            int count = Mathf.CeilToInt((turn.clear - turn.stop) / .5f);
            var result = new CityRoadArea[count + 1];
            for (int i = 0; i <= count; i++)
            {
                vehicle.Sample(Mathf.Lerp(turn.stop, turn.clear, (float)i / count), out var rear, out float yaw, out _);
                var rotation = Quaternion.Euler(0, yaw, 0);
                var forward = rotation * Vector3.forward;
                var right = rotation * Vector3.right;
                var centre = rear + rotation * (body.center - Vector3.forward * vehicle.rearAxleZ);
                result[i] = Area(Rectangle(centre, right * (body.size.x * .5f + .18f), forward * (body.size.z * .5f + .18f)));
            }
            return result;
        }
    }

    static void BakeVehicleLoop(CityTrafficVehicle vehicle, Arm[] arms, CityRoadNetwork network,
        Func<Node, CityJunction> control, float spawnFraction, bool outsideLane, List<CityTrafficVehicle> placedVehicles)
    {
        var body = vehicle.GetComponent<BoxCollider>();
        var incoming = arms.Select(arm => arm.Other.arms.Single(other => other.street == arm.street)).ToArray();
        var directions = incoming.Select((arm, i) => ApproachDirection(arm, arms[(i + 1) % arms.Length])).ToArray();
        var approachLanes = arms.Select((arm, i) => ApproachOutsideLane(i)).ToArray();
        var lanes = arms.Select((arm, i) =>
        {
            if (arm.street.lanesPerDirection != 2) return LaneSamples(arm);
            int previous = (i + arms.Length - 1) % arms.Length;
            bool arrivalLane = approachLanes[i];
            if (SignalMarkingSpan(arm) >= LaneChangeStreetLength)
                arrivalLane = directions[previous] == 0 ? approachLanes[previous] : directions[previous] > 0;
            return TrafficLaneSamples(arm, arrivalLane, approachLanes[i]);
        }).ToArray();
        var points = new List<Vector3>();
        var turns = new List<CityTrafficTurn>();
        float s = 0;
        float noseFromAxle = body.center.z + body.size.z * .5f - vehicle.rearAxleZ;
        float tailFromAxle = vehicle.rearAxleZ - (body.center.z - body.size.z * .5f);
        for (int i = 0; i < arms.Length; i++)
        {
            int j = (i + 1) % arms.Length;
            var lane = lanes[i];
            var next = lanes[j];
            var node = arms[i].Other;
            Append(lane);
            float entrance = s;
            var enter = (lane[^1] - lane[^2]).normalized;
            var exit = (next[1] - next[0]).normalized;
            var connector = VehicleConnector(lane[^1], next[0], enter, exit, vehicle, body, network);
            if (connector == null)
                throw new InvalidOperationException($"{vehicle.name} cannot fit the turn at {node.id} from {incoming[i].Other.id} to {arms[j].Other.id}.");
            Append(connector);
            float stopInset = node.Signalized ? 4 * SignalStopScale(incoming[i]) : .85f;
            float departure = node.Signalized ? 2.65f * SignalStopScale(arms[j]) : .55f;
            turns.Add(new CityTrafficTurn
            {
                junction = node.arms.Count > 2 ? control(node) : null,
                start = entrance, stop = entrance - stopInset - noseFromAxle - .22f,
                end = s, clear = s + departure + Mathf.Max(0, tailFromAxle) + .22f,
                approachYaw = Quaternion.LookRotation(enter).eulerAngles.y,
                phaseA = node.Signalized && node.phaseA.Contains(incoming[i].Other.id),
                direction = directions[i],
                approachLane = arms[i].street.lanesPerDirection == 2 ? (approachLanes[i] ? 2 : 1) : 0
            });
        }
        vehicle.pathPoints = points.ToArray();
        vehicle.pathYaw = new float[points.Count];
        vehicle.pathCurvature = new float[points.Count];
        for (int i = 0; i < points.Count - 1; i++)
        {
            var before = points[(i + points.Count - 2) % (points.Count - 1)];
            var after = points[i + 1];
            var tangent = (points[i] - before).normalized + (after - points[i]).normalized;
            vehicle.pathYaw[i] = Quaternion.LookRotation(tangent).eulerAngles.y;
            vehicle.pathCurvature[i] = Vector3.SignedAngle(points[i] - before, after - points[i], Vector3.up) *
                Mathf.Deg2Rad / Mathf.Max(.15f, (Vector3.Distance(before, points[i]) + Vector3.Distance(after, points[i])) * .5f);
        }
        vehicle.pathYaw[^1] = vehicle.pathYaw[0];
        vehicle.pathCurvature[^1] = vehicle.pathCurvature[0];
        vehicle.turns = turns.ToArray();
        float desired = s * spawnFraction;
        var candidates = new List<float>();
        for (int i = 0; i < turns.Count; i++)
        {
            float low = i == 0 ? 0 : turns[i - 1].clear + .6f;
            float high = turns[i].stop - .6f;
            if (high <= low) continue;
            candidates.Add(Mathf.Clamp(desired, low, high));
            for (float station = low; station <= high; station += 1.5f) candidates.Add(station);
        }
        if (candidates.Count == 0) throw new InvalidOperationException("No traffic spawn on " + vehicle.name);
        vehicle.Initialise();
        foreach (float station in candidates.OrderBy(station => Mathf.Abs(station - desired)))
        {
            vehicle.SetPose(station);
            if (placedVehicles.Any(other => SpawnCrowded(vehicle, body, other))) continue;
            vehicle.initialProgress = station;
            break;
        }
        if (placedVehicles.Any(other => SpawnCrowded(vehicle, body, other)))
            throw new InvalidOperationException("No clear traffic spawn on " + vehicle.name);
        for (int i = 0; i < arms.Length; i++)
        {
            if (turns[i].approachLane == 0) continue;
            var port = incoming[i].Port;
            vehicle.Sample(turns[i].stop, out var rearAxle, out _, out _);
            float offset = Vector3.Dot(rearAxle - port.centre, -port.right);
            if (Mathf.Abs(offset - ArterialLaneOffset(approachLanes[i])) > .1f)
                throw new InvalidOperationException($"{vehicle.name} has not reached its turn lane at {arms[i].Other.id}.");
        }

        bool ApproachOutsideLane(int index)
        {
            for (int step = 0; step < arms.Length; step++)
            {
                if (directions[index] != 0) return directions[index] > 0;
                index = (index + 1) % arms.Length;
                if (arms[index].street.lanesPerDirection != 2 || SignalMarkingSpan(arms[index]) >= LaneChangeStreetLength) break;
            }
            return outsideLane;
        }

        void Append(IEnumerable<Vector3> samples)
        {
            foreach (var p in samples)
            {
                float metres = points.Count > 0 ? Vector3.Distance(points[^1], p) : 0;
                if (points.Count > 0 && metres < .002f) continue;
                s += metres;
                points.Add(p);
            }
        }
    }

    static bool SpawnCrowded(CityTrafficVehicle vehicle, BoxCollider body, CityTrafficVehicle other)
    {
        var pose = vehicle.transform;
        var otherPose = other.transform;
        var delta = otherPose.position - pose.position;
        if (delta.sqrMagnitude >= 36) return false;
        if (Vector3.Dot(pose.forward, otherPose.forward) > .9f &&
            Mathf.Abs(Vector3.Dot(delta, pose.right)) < 1.7f) return true;
        return Physics.ComputePenetration(body, pose.position, pose.rotation, other.GetComponent<BoxCollider>(),
            otherPose.position, otherPose.rotation, out _, out _);
    }

    const float LaneChangeStreetLength = 34;

    static int ApproachDirection(Arm approach, Arm departure)
    {
        float angle = Vector3.SignedAngle(-approach.Port.forward, departure.Port.forward, Vector3.up);
        return Mathf.Abs(angle) < 38 ? 0 : angle < 0 ? -1 : 1;
    }

    static Vector3[] TrafficLaneSamples(Arm arm, bool arrivalOutside, bool approachOutside)
    {
        var lane = LaneSamples(arm, approachOutside);
        if (arrivalOutside == approachOutside) return lane;
        if (arm.street.curved) throw new InvalidOperationException("An arterial lane change requires a straight street section.");
        var right = arm.Port.right;
        float span = SignalMarkingSpan(arm);
        float offset = ArterialLaneOffset(arrivalOutside) - ArterialLaneOffset(approachOutside);
        float changeStart = 6;
        float changeEnd = span - 13;
        int samples = Mathf.CeilToInt((changeEnd - changeStart) / .55f);
        var points = new List<Vector3> { lane[0] + right * offset };
        for (int i = 0; i <= samples; i++)
        {
            float progress = (float)i / samples;
            float station = Mathf.Lerp(changeStart, changeEnd, progress);
            points.Add(Vector3.Lerp(lane[0], lane[^1], station / span) + right * Mathf.SmoothStep(offset, 0, progress));
        }
        points.Add(lane[^1]);
        return points.ToArray();
    }

    static void BuildArterialLaneArrows(Transform parent, Layout layout)
    {
        const string name = "Arterial lane arrows";
        var previous = parent.Find(name);
        if (previous) Object.DestroyImmediate(previous.gameObject);
        var markings = new GridRoadGeometry.Map(new Vector3(-1024, 0, -1024), 1, 2048);
        foreach (var node in layout.junctions.Where(node => node.Signalized))
            foreach (var arm in node.arms.Where(arm => arm.street.lanesPerDirection == 2))
            {
                var directions = node.arms.Where(departure => departure != arm)
                    .Select(departure => ApproachDirection(arm, departure)).Distinct().ToArray();
                var port = arm.Port;
                float span = SignalMarkingSpan(arm);
                float advance = Mathf.Min(10.6f, span - 2.2f);
                const float paintY = GridRoadGeometry.PaintY + .001f;
                var divider = port.At(-3.25f, paintY);
                markings.Stroke("White", divider + port.forward * (4 * SignalStopScale(arm) + .12f),
                    divider + port.forward * Mathf.Min(13, span - .8f), .14f);
                for (int lane = 0; lane < 2; lane++)
                {
                    bool outside = lane == 1;
                    var options = directions.Where(direction => direction == 0 || (direction > 0) == outside).ToArray();
                    if (options.Length == 0) continue;
                    var centre = port.At(-ArterialLaneOffset(outside), paintY) + port.forward * advance;
                    PaintArterialArrow(markings, centre, -port.right, -port.forward, options);
                }
            }
        SignalPart(parent, name, SaveSurface("ArterialLaneArrows", markings.cells[0]["White"]), Material("White"));
    }

    static void PaintArterialArrow(GridRoadGeometry.Map markings, Vector3 centre, Vector3 right, Vector3 forward, int[] directions)
    {
        Vector3 PaintPoint(Vector3 point) => centre + point.x * right + point.z * forward;
        bool straight = directions.Contains(0);
        markings.Stroke("White", centre - forward * 1.75f, centre + forward * (straight ? .93f : -1.29f), .25f);
        if (straight)
            markings.Polygon("White", centre + forward * 1.86f,
                centre + forward * .83f + right * .50f, centre + forward * .83f - right * .50f);
        foreach (int turn in directions.Where(direction => direction != 0))
        {
            var curve = new[] { new Vector3(0, 0, -1.43f), new Vector3(0, 0, -.60f),
                new Vector3(.38f * turn, 0, -.08f), new Vector3(.83f * turn, 0, .27f) };
            var ribbon = Enumerable.Range(0, 9).Select(i => Bezier(curve, i / 8f)).ToArray();
            var left = new Vector3[ribbon.Length];
            var rightEdge = new Vector3[ribbon.Length];
            for (int i = 0; i < ribbon.Length; i++)
            {
                var direction = ribbon[Mathf.Min(i + 1, ribbon.Length - 1)] - ribbon[Mathf.Max(i - 1, 0)];
                var section = CityRoadNetwork.Right(direction.normalized) * .14f;
                left[i] = PaintPoint(ribbon[i] - section);
                rightEdge[i] = PaintPoint(ribbon[i] + section);
            }
            markings.Polygon("White", left.Concat(rightEdge.Reverse()).ToArray());
            var heading = (curve[^1] - curve[^2]).normalized;
            var half = CityRoadNetwork.Right(heading) * .40f;
            var headBase = curve[^1] - heading * .06f;
            markings.Polygon("White", PaintPoint(headBase + heading * .69f),
                PaintPoint(headBase + half), PaintPoint(headBase - half));
        }
    }

    static float SignalStopScale(Arm arm)
    {
        var other = arm.Other;
        return Mathf.Min(1, SignalMarkingSpan(arm) / (other.Signalized ? 8.7f : 4.35f));
    }

    static Vector3[] VehicleConnector(Vector3 from, Vector3 to, Vector3 enter, Vector3 exit,
        CityTrafficVehicle vehicle, BoxCollider body, CityRoadNetwork network)
    {
        float span = Vector3.Distance(from, to);
        var ratios = new[] { .48f, .54f, .60f, .67f, .75f, .39f, .31f };
        foreach (float ratio in ratios)
        {
            var symmetric = Fit(ratio, ratio);
            if (symmetric != null) return symmetric;
        }
        // A skewed junction can require different clearance on the two legs.
        var wider = new[] { .67f, .85f, 1f, 1.2f, 1.4f, .48f, .31f };
        foreach (float entry in wider)
            foreach (float departure in wider)
            {
                var asymmetric = Fit(entry, departure);
                if (asymmetric != null) return asymmetric;
            }
        return null;

        Vector3[] Fit(float entry, float departure)
        {
            var shape = new[] { from, from + enter * (span * entry), to - exit * (span * departure), to };
            int count = Mathf.Max(16, Mathf.CeilToInt((Vector3.Distance(shape[0], shape[1]) +
                Vector3.Distance(shape[1], shape[2]) + Vector3.Distance(shape[2], shape[3])) / .27f));
            var points = Enumerable.Range(0, count + 1).Select(i => Bezier(shape, (float)i / count)).ToArray();
            bool clear = true;
            for (int i = 0; i <= count && clear; i++)
            {
                var tangent = i == 0 ? enter : i == count ? exit : (points[i + 1] - points[i - 1]).normalized;
                var centre = points[i] + tangent * (body.center.z - vehicle.rearAxleZ);
                var side = CityRoadNetwork.Right(tangent);
                for (int along = -1; along <= 1 && clear; along++)
                    for (int lateral = -1; lateral <= 1 && clear; lateral++)
                        clear = network.IsDrivable(centre + tangent * (along * body.size.z * .5f) +
                            side * (body.center.x + lateral * body.size.x * .5f), .04f);
            }
            return clear ? points : null;
        }
    }
}
