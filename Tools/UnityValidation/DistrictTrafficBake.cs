using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AIT.Riding;
using AIT.Riding.Authoring;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

internal static class DistrictTrafficBake
{
    const int Seed = 47291;
    const int FleetSize = 66;
    static readonly (string name, string hex)[] CarPaints =
    {
        ("Pearl white", "#E2DFD5"), ("Graphite", "#33383E"), ("Silver", "#A5ADB2"), ("Deep blue", "#405975"),
        ("Burgundy", "#89484E"), ("Grey green", "#667768"), ("Champagne", "#B19D84"), ("Cloud grey", "#747B82")
    };

    sealed class Lane
    {
        public DistrictGeometry.Road road;
        public bool forward;
        public int number;
        public string from, to, entry, exit;
        public float stopStation, stepLength, startStation;
        public float holdBack;
        public Vector3[] points;
        public Vector3 departure, arrival;
        public bool bike, car;
        public readonly List<Turn> next = new();
        public string Id => road.street.id + (forward ? "+" : "-") + number;
        public int Count => road.street.Shared ? 1 : road.street.LaneCount / 2;
    }

    sealed class Turn
    {
        public Lane from, to;
        public string node, movement;
        public DistrictSignalController signal;
        public bool priorityStop;
        public Vector3[] points;
        public int indicator;
        public bool bike, car;
        public string Id => from.Id + ">" + to.Id;
        public string[] conflicts = Array.Empty<string>();
        public int yieldMovement;
        public int[] yieldConflicts = Array.Empty<int>();
    }

    readonly struct Body
    {
        public readonly float halfWidth, nose, tail, lateral;
        public Body(CityTrafficVehicle vehicle)
        {
            var box = vehicle.GetComponent<BoxCollider>();
            halfWidth = box.size.x * .5f;
            float center = box.center.z - vehicle.rearAxleZ;
            nose = center + box.size.z * .5f;
            tail = box.size.z * .5f - center;
            lateral = box.center.x;
        }
    }

    readonly struct Driver
    {
        public readonly string name;
        public readonly float speed, amber, indicator, lead, gap, acceleration;
        public Driver(string name, float speed, float amber, float indicator, float lead, float gap, float acceleration)
        {
            this.name = name;
            this.speed = speed;
            this.amber = amber;
            this.indicator = indicator;
            this.lead = lead;
            this.gap = gap;
            this.acceleration = acceleration;
        }
    }

    static readonly Driver[] Drivers =
    {
        new("Cautious", .79f, 0, 1, 2.7f, .82f, 1.25f),
        new("Steady", .94f, .39f, .94f, 2.1f, .58f, 1.52f),
        new("Brisk", 1.12f, 1.45f, .86f, 1.6f, .43f, 2.0f),
        new("Inconsistent signals", 1.01f, .65f, .32f, 1.35f, .53f, 1.68f),
        new("Late signals", .91f, .28f, .77f, .95f, .65f, 1.48f)
    };
    static readonly Driver SlowDriver = new("Slow", .54f, 0, .98f, 2.65f, .76f, .95f);
    static readonly Driver QuickDriver = new("Quick start", 1.25f, 1.65f, .63f, 1.12f, .38f, 2.75f);

    internal static RideNavigationGraph Build(Transform parent, Scene templates, RideTestSession session, DistrictGeometry geometry,
        DistrictSignalLayout[] signals, DistrictSignalLayout[] priority, CityRoadNetwork network,
        IReadOnlyList<DistrictPlacedObstacle> obstacles, out Dictionary<string, List<string>> parking)
    {
        var models = templates.GetRootGameObjects().SelectMany(root => root.GetComponentsInChildren<CityTrafficVehicle>())
            .ToDictionary(model => model.name);
        var scooter = models["Scooter with rider"];
        var sedan = models["Sedan"];
        var suv = models["SUV"];
        var bikeBody = new Body(scooter);
        var carBody = new Body(suv);
        var pavement = new Pavement(network.authoredRoadAreas, obstacles);
        var controls = parent.GetComponentsInChildren<DistrictSignalController>().ToDictionary(item => item.junctionId);
        var authored = signals.Concat(priority).ToDictionary(layout => layout.Id);
        var ports = authored.Values.SelectMany(layout => layout.approaches.Select(arm => (arm, layout)))
            .ToDictionary(value => value.arm.Id);
        var internalRoads = authored.Values.SelectMany(layout => layout.internalRoads).Select(road => road.street.id).ToHashSet();
        var lanes = new List<Lane>();
        var parkingLimits = new List<string>();
        parking = new Dictionary<string, List<string>>();
        foreach (var road in geometry.roads.Where(road => !internalRoads.Contains(road.street.id)))
        {
            int count = road.street.Shared ? 1 : road.street.LaneCount / 2;
            foreach (bool forward in new[] { true, false })
                for (int i = 1; i <= count; i++)
                {
                    var lane = MakeLane(road, forward, i, ports);
                    if (lane == null) continue;
                    bool admitsCar = !road.street.Shared || road.sections.Min(section => section.width) >= 4.75f;
                    var restrictions = pavement.ParkedOn(lane.points, admitsCar ? carBody : bikeBody);
                    if (admitsCar && Fits(lane.points, carBody, pavement, parked: false))
                        lane.car = FitAroundParking(lane, carBody, pavement);
                    if (Fits(lane.points, bikeBody, pavement, parked: false))
                        lane.bike = lane.car ? Fits(lane.points, bikeBody, pavement) :
                            FitAroundParking(lane, bikeBody, pavement);
                    if (restrictions.Length > 0)
                    {
                        string status = $"{lane.Id} · 機車 {(lane.bike ? "可通行" : "封閉")} · 汽車 {(lane.car ? "可通行" : "封閉")}";
                        parkingLimits.Add($"{status} · {string.Join(", ", restrictions)}");
                        foreach (var id in restrictions)
                        {
                            if (!parking.TryGetValue(id, out var entries)) parking.Add(id, entries = new());
                            entries.Add(status);
                        }
                    }
                    if (lane.bike || lane.car) lanes.Add(lane);
                }
        }
        File.WriteAllLines("Personal/DistrictAuthoring/parking-lane-clearance.txt", parkingLimits);
        var exits = lanes.ToLookup(lane => lane.from);
        foreach (var lane in lanes)
        {
            authored.TryGetValue(lane.to, out var layout);
            controls.TryGetValue(lane.to, out var control);
            if (control && (!control.TryGetApproach(lane.entry, out var arm) || string.IsNullOrEmpty(arm.stopId))) continue;
            foreach (var next in exits[lane.to])
            {
                if (lane.road == next.road || !(lane.bike && next.bike || lane.car && next.car)) continue;
                var turn = MakeTurn(lane, next, layout, control, pavement, bikeBody, carBody);
                if (turn != null) lane.next.Add(turn);
            }
        }
        var connections = lanes.SelectMany(lane => lane.next).ToArray();
        foreach (var group in connections.Where(turn => turn.signal).GroupBy(turn => turn.signal))
            foreach (var turn in group)
                turn.conflicts = group.Where(other => other != turn && StreamsConflict(turn, other)).Select(other => other.Id).ToArray();
        var navigation = BuildNavigation(lanes.Where(lane => lane.bike).ToArray(), geometry, authored, network);
        if (connections.Length == 0) return navigation;
        var random = new System.Random(Seed);
        var placed = new List<CityTrafficVehicle>();
        var occupied = new Dictionary<string, int>();
        var tripsOnLane = new Dictionary<string, int>();
        var yieldControllers = new Dictionary<string, CityJunction>();
        var graphNodeCounts = geometry.roads.SelectMany(road => new[] { road.street.start, road.street.end })
            .GroupBy(id => id).ToDictionary(group => group.Key, group => group.Count());
        PrepareWaitingSpace(lanes, connections, bikeBody, carBody, NeedsYield);
        AssignYieldMovements(connections.Where(turn => !turn.signal && NeedsYield(turn)), bikeBody, carBody);
        var preferred = connections.Where(turn => turn.node == "N89" &&
            turn.movement is "R141-R160" or "R140-R160")
            .Concat(connections.Where(turn => turn.signal && turn.node is "N84" or "N66" && turn.indicator != 0)
                .GroupBy(turn => turn.node).SelectMany(group => group.Take(2))).ToArray();
        var driving = new List<(CityTrafficVehicle vehicle, Lane lane, bool car)>();
        var routes = new List<string>();
        DistrictTrafficFlow flow = null;
        DistrictTrafficLamps lamps = null;
        var starts = new List<Vector3> { session.vehicleRoot.position };
        var appearances = new DistrictScooterVariants();
        int scootersPlaced = 0, sedansPlaced = 0, suvsPlaced = 0;
        for (int i = 0; i < FleetSize; i++)
        {
            bool car = i >= preferred.Length && i % 3 == 1;
            var model = car ? (i % 2 == 0 ? sedan : suv) : scooter;
            var body = new Body(model);
            var anchors = connections.Where(turn => car ? turn.car : turn.bike)
                .OrderBy(turn => (occupied.TryGetValue(turn.from.Id, out int trips) ? trips : 0) * .44 +
                    random.NextDouble() - (turn.from.road.street.LaneCount >= 4 ? (i < FleetSize * .65f ? .70 : .24) :
                        turn.from.road.street.Shared ? 0 : .19))
                .ToList();
            if (i < preferred.Length) anchors.Insert(0, preferred[i]);
            foreach (var anchor in anchors.Take(80))
            {
                var loop = FindLoop(anchor, car, body, NeedsYield, random);
                if (loop == null || loop.Any(edge => tripsOnLane.GetValueOrDefault(edge.from.Id) >=
                    (edge.from.Count > 1 ? 14 : edge.from.road.street.Shared ? 6 : 9)) ||
                    !BuildPath(loop, body, NeedsYield, out var points, out var turns, out var spawnStations)) continue;
                var candidates = spawnStations.OrderBy(station => station.score + random.NextDouble() * 2 +
                    (occupied.TryGetValue(station.lane.Id, out int vehiclesOnLane) ? vehiclesOnLane * 1.8f : 0)).ToArray();
                if (candidates.Length == 0) continue;
                var spawn = candidates.FirstOrDefault(station => starts.All(p => Vector3.Distance(p, station.point) > (car ? 8 : 6)));
                if (spawn.lane == null) continue;

                if (!flow)
                {
                    var root = new GameObject("District vehicle traffic");
                    root.transform.SetParent(parent, false);
                    flow = root.AddComponent<DistrictTrafficFlow>();
                    flow.session = session;
                    flow.pedestrians = Array.Empty<CityPedestrian>();
                    lamps = new DistrictTrafficLamps();
                }
                var actor = Object.Instantiate(model, flow.transform);
                string modelName = model.name;
                if (car)
                    ApplyCarPaint(actor, model == sedan ? sedansPlaced++ : suvsPlaced++ + 3);
                else
                    modelName = DistrictScooterVariants.Names[appearances.Apply(actor, scootersPlaced++)];
                actor.name = $"{modelName} {placed.Count + 1:00}";
                actor.session = session;
                actor.districtFlow = flow;
                actor.driverSeed = Seed + i * 631;
                actor.braking = 3.45f;
                foreach (var data in turns.Select((turn, index) => (turn, edge: loop[index])))
                {
                    if (!data.turn.signal && !NeedsYield(data.edge)) data.turn.direction = 0;
                    if (data.turn.signal || !NeedsYield(data.edge)) continue;
                    if (!yieldControllers.TryGetValue(data.edge.node, out var yield))
                    {
                        yield = new GameObject(data.edge.node + " · Yield control").AddComponent<CityJunction>();
                        yield.transform.SetParent(flow.transform, false);
                        yield.session = session;
                        yieldControllers.Add(data.edge.node, yield);
                    }
                    data.turn.junction = yield;
                }
                actor.pathPoints = points;
                actor.turns = turns;
                actor.initialProgress = spawn.station;
                BakeHeading(actor);
                lamps.Install(actor, modelName, !car);
                actor.Initialise();
                starts.Add(actor.transform.position);
                placed.Add(actor);
                driving.Add((actor, spawn.lane, car));
                foreach (var edge in loop) tripsOnLane[edge.from.Id] = tripsOnLane.GetValueOrDefault(edge.from.Id) + 1;
                occupied.TryGetValue(spawn.lane.Id, out int count);
                occupied[spawn.lane.Id] = count + 1;
                routes.Add($"{actor.Length:F1} m · {string.Join(", ", loop.Select(turn => turn.from.Id))} · signals " +
                    string.Join(", ", loop.Where(turn => turn.signal).Select(turn => turn.node + "/" + turn.movement)));
                break;
            }
        }
        if (flow) flow.vehicles = placed.ToArray();
        AssignDrivers(driving, session.vehicleRoot);
        File.WriteAllLines("Personal/DistrictAuthoring/vehicle-traffic-build.txt",
            new[] { $"{placed.Count} vehicles, {lanes.Count} directed lanes, {connections.Length} usable turn connections." }
                .Concat(placed.Select((vehicle, i) => $"{vehicle.name} · {routes[i]}")));

        return navigation;

        bool NeedsYield(Turn turn) => turn.priorityStop || authored.ContainsKey(turn.node) ||
            graphNodeCounts.TryGetValue(turn.node, out int arms) && arms > 2;
    }

    static bool FitAroundParking(Lane lane, Body body, Pavement pavement)
    {
        var original = lane.points;
        var blocked = Enumerable.Range(0, original.Length)
            .Where(i => pavement.ParkedAt(original, i, body).Any()).ToArray();
        if (blocked.Length == 0) return true;
        var offsets = new float[original.Length];
        for (int i = 0; i < offsets.Length; i++)
        {
            float fromStart = lane.stepLength * i / (offsets.Length - 1);
            float edge = Mathf.Min(fromStart, lane.stepLength - fromStart);
            float distance = blocked.Min(index => Mathf.Abs(index - i)) * lane.stepLength / (offsets.Length - 1);
            var section = lane.road.curve.AtDistance(Mathf.Lerp(lane.startStation, lane.stopStation, i / (float)(offsets.Length - 1)));
            float half = lane.road.street.Shared ? section.width * .22f : lane.road.street.LaneWidth(section.width) * .5f;
            offsets[i] = Mathf.Max(0, half - body.halfWidth - Mathf.Abs(body.lateral) - .13f) *
                Mathf.SmoothStep(0, 1, Mathf.Clamp01((edge - .65f) / 4f)) *
                Mathf.SmoothStep(0, 1, Mathf.Clamp01(1 - distance / 6f));
        }
        foreach (float factor in new[] { -.5f, .5f, -.75f, .75f, -1, 1 })
        {
            var path = new Vector3[original.Length];
            for (int i = 0; i < path.Length; i++)
            {
                var heading = (original[Mathf.Min(i + 1, path.Length - 1)] - original[Mathf.Max(0, i - 1)]).normalized;
                path[i] = original[i] + CityRoadNetwork.Right(heading) * (factor * offsets[i]);
            }
            if (!Fits(path, body, pavement)) continue;
            lane.points = path;
            return true;
        }
        return false;
    }

    static void ApplyCarPaint(CityTrafficVehicle actor, int index)
    {
        var (name, hex) = CarPaints[index % CarPaints.Length];
        var shell = actor.GetComponentsInChildren<MeshRenderer>().Single(renderer => renderer.name == "Coachwork");
        var materials = shell.sharedMaterials;
        int slot = Array.FindIndex(materials, material => material && (material.name is "Indigo sedan" or "Cream SUV"));
        if (slot < 0) throw new InvalidOperationException($"Missing coachwork paint on {actor.name}.");
        string assetName = "Traffic Paint " + name;
        string path = $"Assets/MotorSimulatorAssets/DistrictRideGenerated/{assetName}.mat";
        var paint = AssetDatabase.LoadAssetAtPath<Material>(path);
        ColorUtility.TryParseHtmlString(hex, out var color);
        if (!paint)
        {
            paint = new Material(materials[slot]) { name = assetName, color = color };
            AssetDatabase.CreateAsset(paint, path);
        }
        else if (paint.color != color)
        {
            paint.color = color;
            EditorUtility.SetDirty(paint);
        }
        materials[slot] = paint;
        shell.sharedMaterials = materials;
    }

    static void AssignDrivers(List<(CityTrafficVehicle vehicle, Lane lane, bool car)> driving, Transform start)
    {
        int countPerStyle = Mathf.RoundToInt(driving.Count * .135f);
        var random = new System.Random(Seed + 71);
        var shuffled = driving.OrderBy(_ => random.Next()).Select(entry => entry.vehicle).ToArray();
        // Place one of each in view of the opening ride when the spawn faces a boulevard.
        var ahead = driving.Where(entry => entry.lane.Count > 1 &&
            Vector3.Dot(entry.vehicle.transform.forward, start.forward) > .93f)
            .Select(entry => (entry.vehicle, entry.lane,
                along: Vector3.Dot(entry.vehicle.transform.position - start.position, start.forward),
                side: Mathf.Abs(Vector3.Dot(entry.vehicle.transform.position - start.position, start.right))))
            .Where(entry => entry.along is > 9 and < 90 && entry.side < 9)
            .OrderBy(entry => entry.along).ToArray();
        var slowStart = ahead.FirstOrDefault(entry => entry.lane.number == entry.lane.Count).vehicle;
        var quickStart = ahead.FirstOrDefault(entry => entry.lane.number == 1).vehicle;
        var slow = Select(slowStart, shuffled.Where(vehicle => vehicle != quickStart));
        var quick = Select(quickStart, shuffled.Where(vehicle => !slow.Contains(vehicle)));
        foreach (var (vehicle, _, car) in driving)
        {
            int index = (vehicle.driverSeed - Seed) / 631;
            var driver = slow.Contains(vehicle) ? SlowDriver : quick.Contains(vehicle) ? QuickDriver : Drivers[index % Drivers.Length];
            vehicle.name += " · " + driver.name;
            vehicle.cruiseKph = (car ? 43 : 39) * driver.speed;
            vehicle.yellowCommitSeconds = driver.amber;
            vehicle.indicatorUse = driver.indicator;
            vehicle.indicatorLead = driver.lead;
            vehicle.followingTime = driver.gap;
            vehicle.acceleration = driver.acceleration * (car ? 1 : 1.15f);
            foreach (var turn in vehicle.turns) turn.streetSpeed *= driver.speed;
        }

        HashSet<CityTrafficVehicle> Select(CityTrafficVehicle opening, IEnumerable<CityTrafficVehicle> candidates)
            => (opening ? candidates.Prepend(opening).Distinct() : candidates).Take(countPerStyle).ToHashSet();
    }

    static Lane MakeLane(DistrictGeometry.Road road, bool forward, int number,
        Dictionary<string, (DistrictSignalLayout.Approach arm, DistrictSignalLayout layout)> ports)
    {
        string atFrom = road.street.ApproachId(forward);
        string atTo = road.street.ApproachId(!forward);
        bool mappedFrom = ports.TryGetValue(atFrom, out var origin);
        bool mappedTo = ports.TryGetValue(atTo, out var destination);
        float mouthFrom = (forward ? road.sections[0] : road.sections[^1]).distance;
        float mouthTo = (forward ? road.sections[^1] : road.sections[0]).distance;
        int sign = forward ? 1 : -1;
        float available = Mathf.Abs(mouthTo - mouthFrom);
        if (available < 1.5f) return null;
        float start = mouthFrom + sign * Mathf.Min(1.65f, available * .35f);
        var stop = mappedTo ? destination.arm.Find(destination.arm.StopLineId, DistrictMarkKind.StopLine) : null;
        float finish = stop?.station ?? mouthTo - sign * Mathf.Min(1.5f, available * .32f);
        if ((finish - start) * sign < .22f) return null;
        int intervals = Mathf.Max(2, Mathf.CeilToInt(Mathf.Abs(finish - start) / .68f));
        var points = new Vector3[intervals + 1];
        for (int i = 0; i <= intervals; i++)
        {
            var at = road.curve.AtDistance(Mathf.Lerp(start, finish, i / (float)intervals));
            float offset = road.street.Shared ? at.width * .22f : road.street.LaneWidth(at.width) * (number - .5f);
            points[i] = World(at.At(sign * offset));
        }
        return new Lane
        {
            road = road, forward = forward, number = number, from = mappedFrom ? origin.layout.Id : (forward ? road.street.start : road.street.end),
            to = mappedTo ? destination.layout.Id : (forward ? road.street.end : road.street.start),
            entry = atTo, exit = atFrom, stopStation = finish, startStation = start,
            stepLength = Mathf.Abs(finish - start), departure = World(road.curve.AtDistance(start).forward * sign),
            arrival = World(road.curve.AtDistance(finish).forward * sign), points = points
        };
    }

    static RideNavigationGraph BuildNavigation(Lane[] lanes, DistrictGeometry geometry,
        Dictionary<string, DistrictSignalLayout> authored, CityRoadNetwork network)
    {
        var laneIndices = lanes.Select((lane, index) => (lane, index)).ToDictionary(entry => entry.lane, entry => entry.index);
        var junctions = lanes.SelectMany(lane => new[] { lane.from, lane.to }).Distinct().ToArray();
        var junctionIndices = junctions.Select((id, index) => (id, index)).ToDictionary(entry => entry.id, entry => entry.index);
        var exits = lanes.ToLookup(lane => lane.from);
        var exitIndices = new Dictionary<(string node, DistrictGeometry.Road road), int>();
        var graph = new RideNavigationGraph
        {
            junctions = junctions.Select(id =>
            {
                var gates = exits[id].GroupBy(lane => lane.road).Select(group => group.First()).ToArray();
                var points = gates.Select((lane, index) =>
                {
                    exitIndices.Add((id, lane.road), index);
                    var section = lane.road.curve.AtDistance(lane.startStation);
                    return new RideNavigationExit { road = lane.road.street.id, position = World(section.point),
                        direction = lane.departure, halfWidth = section.width / 2 + .12f };
                }).ToArray();
                var footprint = geometry.junctions.FirstOrDefault(junction => junction.id == id)?.boundary;
                Vector3 centre = authored.TryGetValue(id, out var layout) ? World(layout.node.point) :
                    footprint?.Length > 0 ? World(footprint.Aggregate(Vector2.zero, (sum, point) => sum + point) / footprint.Length) :
                    points.Length > 0 ? points[0].position : Vector3.zero;
                return new RideNavigationGraph.Junction { name = id, position = centre, exits = points };
            }).ToArray(),
            lanes = lanes.Select(lane => new RideNavigationGraph.Lane
            {
                junction = junctionIndices[lane.to], path = lane.points,
                turns = lane.next.Where(turn => turn.bike && laneIndices.ContainsKey(turn.to))
                    .Select(turn => new RideNavigationGraph.Turn { lane = laneIndices[turn.to],
                        exit = exitIndices[(lane.to, turn.to.road)], direction = turn.indicator, path = turn.points }).ToArray()
            }).ToArray(),
            stops = Array.Empty<RideNavigationGraph.Stop>()
        };
        if (lanes.Length < 2) return graph;

        var forward = graph.lanes.Select(lane => lane.turns.Select(turn => turn.lane).ToArray()).ToArray();
        var backEdges = forward.SelectMany((values, from) => values.Select(to => (from, to))).ToLookup(edge => edge.to);
        var reverse = Enumerable.Range(0, lanes.Length).Select(index => backEdges[index].Select(edge => edge.from).ToArray()).ToArray();
        var remaining = new HashSet<int>(Enumerable.Range(0, lanes.Length));
        var largest = new HashSet<int>();
        while (remaining.Count > 0)
        {
            int first = remaining.Min();
            var both = Reachable(first, forward);
            both.IntersectWith(Reachable(first, reverse));
            remaining.ExceptWith(both);
            if (both.Count > largest.Count) largest = both;
        }
        var eligible = largest.Count > 2 ? largest : Enumerable.Range(0, lanes.Length).ToHashSet();
        var candidates = eligible.OrderBy(index => index).GroupBy(index => lanes[index].road)
            .Select(group =>
            {
                var choices = group.ToArray();
                int index = choices.OrderByDescending(i => lanes[i].stepLength).ThenByDescending(i => lanes[i].number).First();
                var path = lanes[index].points;
                return new RideNavigationGraph.Stop { forwardLane = index, candidateLanes = choices, position = path[path.Length / 2] };
            }).Where(stop => network.IsDrivable(stop.position, .68f)).ToList();
        var chosen = new List<RideNavigationGraph.Stop>();
        if (candidates.Count > 0)
        {
            var centre = candidates.Aggregate(Vector3.zero, (sum, stop) => sum + stop.position) / candidates.Count;
            while (chosen.Count < 18 && candidates.Count > 0)
            {
                var next = chosen.Count == 0 ? candidates.OrderBy(stop => (stop.position - centre).sqrMagnitude).First() :
                    candidates.OrderByDescending(stop => chosen.Min(pin => (pin.position - stop.position).sqrMagnitude)).First();
                if (chosen.Count >= 2 && chosen.Min(stop => (stop.position - next.position).sqrMagnitude) < 34 * 34) break;
                chosen.Add(next);
                candidates.Remove(next);
            }
        }
        graph.stops = chosen.ToArray();
        return graph;

        static HashSet<int> Reachable(int first, int[][] edges)
        {
            var seen = new HashSet<int> { first };
            var queued = new Queue<int>();
            queued.Enqueue(first);
            while (queued.Count > 0)
                foreach (int index in edges[queued.Dequeue()])
                    if (seen.Add(index)) queued.Enqueue(index);
            return seen;
        }
    }

    static Turn MakeTurn(Lane from, Lane to, DistrictSignalLayout layout, DistrictSignalController controller,
        Pavement pavement, Body bike, Body car)
    {
        var specified = layout?.movements.FirstOrDefault(move => move.entry.Id == from.entry && move.exit.Id == to.exit &&
            move.definition.entryLane == from.number && move.definition.exitLane == to.number);
        if (layout != null && layout.movements.Count > 0 && specified == null) return null;
        float angle = Vector3.SignedAngle(from.arrival, to.departure, Vector3.up);
        int indicator = Mathf.Abs(angle) < 28 ? 0 : angle > 0 ? 1 : -1;
        if (specified == null && (Mathf.Abs(angle) > 151 ||
            (from.Count > 1 && (indicator < 0 ? from.number != 1 : indicator > 0 && from.number != from.Count)) ||
            (from.Count == to.Count && from.Count > 1 && indicator == 0 && from.number != to.number) ||
            (to.Count > 1 && indicator != 0 && to.number != (indicator < 0 ? 1 : to.Count)) ||
            !Allows(from, indicator))) return null;

        var start = from.points[^1];
        var finish = to.points[0];
        if (specified != null)
        {
            var points = specified.path.Select(World).ToArray();
            if (Vector3.Distance(start, points[0]) > .12f || Vector3.Distance(finish, points[^1]) > .12f) return null;
            return Materialize(points);
        }
        Turn best = null;
        foreach (float handle in new[] { .36f, .49f, .62f, .27f, .78f })
        {
            float span = Mathf.Max(.6f, Vector3.Distance(start, finish));
            var a = start + from.arrival * span * handle;
            var b = finish - to.departure * span * handle;
            int count = Mathf.Clamp(Mathf.CeilToInt(span / .42f), 5, 110);
            var path = new Vector3[count + 1];
            for (int i = 0; i <= count; i++)
            {
                float t = i / (float)count, u = 1 - t;
                path[i] = u*u*u*start + 3*u*u*t*a + 3*u*t*t*b + t*t*t*finish;
            }
            var turn = Materialize(path);
            if (turn?.car == true || turn?.bike == true && !(from.car && to.car)) return turn;
            best ??= turn;
        }
        return best;

        Turn Materialize(Vector3[] path)
        {
            bool fitsBike = from.bike && to.bike && Fits(path, bike, pavement);
            bool fitsCar = from.car && to.car && Fits(path, car, pavement);
            if (!fitsBike && !fitsCar) return null;
            return new Turn { from = from, to = to, node = from.to, signal = controller, movement = specified?.definition.id,
                priorityStop = layout?.approaches.First(arm => arm.Id == from.entry).priorityStop != null,
                points = path, indicator = indicator, bike = fitsBike, car = fitsCar };
        }
    }

    static bool Allows(Lane lane, int turn)
    {
        var arrows = lane.road.street.surfaceMarks.Where(mark => mark.forward == lane.forward && mark.lane == lane.number &&
            Mathf.Abs(mark.station - lane.stopStation) <= 26 &&
            mark.kind is >= DistrictMarkKind.Straight and <= DistrictMarkKind.StraightRight).ToArray();
        return arrows.Length == 0 || arrows.Any(mark => turn switch
        {
            -1 => mark.kind is DistrictMarkKind.Left or DistrictMarkKind.StraightLeft,
            1 => mark.kind is DistrictMarkKind.Right or DistrictMarkKind.StraightRight,
            _ => mark.kind is DistrictMarkKind.Straight or DistrictMarkKind.StraightLeft or DistrictMarkKind.StraightRight
        });
    }

    static List<Turn> FindLoop(Turn first, bool car, Body body, Func<Turn, bool> needsYield, System.Random random)
    {
        bool Usable(Turn turn) => (car ? turn.car : turn.bike) &&
            (!(turn.signal || needsYield(turn)) || turn.from.stepLength >
                body.nose + turn.from.holdBack + Mathf.Max(.04f, body.tail - .95f) + .24f);

        if (!Usable(first)) return null;
        var visited = new Dictionary<Lane, Turn> { [first.to] = null };
        var queue = new Queue<Lane>();
        queue.Enqueue(first.to);
        while (queue.Count > 0)
        {
            var edge = queue.Dequeue();
            foreach (var turn in edge.next.Where(Usable)
                .OrderBy(_ => random.NextDouble()))
            {
                if (!visited.TryAdd(turn.to, turn)) continue;
                if (turn.to == first.from)
                {
                    var loop = new List<Turn>();
                    for (var current = turn; current != null; current = visited[current.from]) loop.Add(current);
                    loop.Reverse();
                    loop.Insert(0, first);
                    float metres = loop.Sum(value => value.from.stepLength + Vector3.Distance(value.points[0], value.points[^1]));
                    return loop.Count >= 4 && metres >= 105 ? loop : null;
                }
                queue.Enqueue(turn.to);
            }
        }
        return null;
    }

    static bool BuildPath(List<Turn> loop, Body body, Func<Turn, bool> needsYield, out Vector3[] points, out CityTrafficTurn[] turns,
        out List<(float station, Vector3 point, Lane lane, float score)> spawn)
    {
        points = null;
        turns = new CityTrafficTurn[loop.Count];
        spawn = new();
        var samples = new List<Vector3>();
        float distance = 0;
        for (int i = 0; i < loop.Count; i++)
        {
            var edge = loop[i];
            var lane = edge.from;
            float previousEnd = distance;
            Append(lane.points);
            float line = distance;
            Append(edge.points);
            float end = distance;
            var turn = turns[i] = new CityTrafficTurn
            {
                signal = edge.signal, signalApproach = lane.entry, signalExit = edge.signal ? edge.to.exit : null, signalMovement = edge.movement,
                signalStream = edge.signal ? edge.Id : null, signalConflicts = edge.conflicts,
                movementId = edge.yieldMovement, conflictingMovements = edge.yieldConflicts,
                permitsFollowingInJunction = (edge.signal || edge.yieldMovement != 0) && edge.indicator == 0 &&
                    Vector3.Dot(lane.arrival, edge.to.departure) > .92f,
                approachYaw = Quaternion.LookRotation(lane.arrival).eulerAngles.y,
                direction = edge.indicator, approachLane = lane.road.street.Shared ? 0 : lane.number,
                stop = line - Mathf.Max(0, body.nose) - .19f - lane.holdBack, start = line, end = end,
                clear = end + Mathf.Max(.04f, body.tail - .95f),
                streetSpeed = lane.road.street.Shared ? 5.6f : lane.road.street.LaneCount >= 4 ? 11.6f : 8.2f,
                cornerSpeed = edge.indicator == 0 ? 0 : 4.5f
            };
            if (i > 0 && turn.stop <= turns[i - 1].clear + .02f && (edge.signal || needsYield(edge))) return false;
            float length = line - previousEnd;
            for (float s = 1.7f; s < length - body.nose - lane.holdBack - .65f; s += 3.3f)
            {
                float t = s / length * (lane.points.Length - 1);
                int index = Mathf.Min(lane.points.Length - 2, (int)t);
                var point = Vector3.Lerp(lane.points[index], lane.points[index + 1], t - index);
                spawn.Add((previousEnd + s, point, lane, (i == 0 ? -2.2f : 0) + (lane.road.street.LaneCount >= 4 ? -1.0f : 0)));
            }
        }
        if (turns[0].stop + distance <= turns[^1].clear + .02f && (loop[0].signal || needsYield(loop[0]))) return false;
        points = samples.ToArray();
        return points.Length > 8;

        void Append(IEnumerable<Vector3> locations)
        {
            foreach (var p in locations)
            {
                float gap = samples.Count == 0 ? 0 : Vector3.Distance(samples[^1], p);
                if (samples.Count > 0 && gap < .002f) continue;
                distance += gap;
                samples.Add(p);
            }
        }
    }

    static bool StreamsConflict(Turn a, Turn b)
    {
        if (a.from == b.from || a.to == b.to) return true;
        // Reserve an envelope around each sampled turn. The live sweep still checks actual vehicle dimensions.
        float spacing = a.car && b.car ? 2.65f : a.car || b.car ? 2.10f : 1.34f;
        return a.points.Any(p => b.points.Any(q => (p - q).sqrMagnitude < spacing * spacing));
    }

    static void AssignYieldMovements(IEnumerable<Turn> turns, Body bike, Body car)
    {
        foreach (var group in turns.Where(turn => turn.bike || turn.car).GroupBy(turn => turn.node))
        {
            var paths = group.Select(turn => (turn, sweep: Sweep(turn.points, turn.car ? car : bike))).ToArray();
            for (int i = 0; i < paths.Length; i++) paths[i].turn.yieldMovement = i + 1;
            foreach (var path in paths)
                path.turn.yieldConflicts = paths.Where(other => other.turn != path.turn &&
                    (other.turn.from == path.turn.from || other.turn.to == path.turn.to ||
                        path.sweep.Any(a => other.sweep.Any(b => a.Intersects(b)))))
                    .Select(other => other.turn.yieldMovement).ToArray();
        }
    }

    static void PrepareWaitingSpace(List<Lane> lanes, Turn[] connections, Body bike, Body car, Func<Turn, bool> needsYield)
    {
        var crossings = connections.Where(turn => turn.signal || needsYield(turn)).ToLookup(turn => turn.node);
        foreach (var lane in lanes)
        {
            if (!lane.next.Any(turn => turn.signal || needsYield(turn))) continue;
            var paths = crossings[lane.to].Where(turn => turn.from != lane)
                .Select(turn => (turn, bike: turn.bike ? Sweep(turn.points, bike) : Array.Empty<Envelope>(),
                    car: turn.car ? Sweep(turn.points, car) : Array.Empty<Envelope>())).ToArray();
            if (paths.Length == 0) continue;
            var waitingBody = lane.car ? car : bike;
            float maximum = Mathf.Clamp(lane.stepLength - waitingBody.nose - .80f, 0, 3.6f);
            int checks = Mathf.CeilToInt(maximum / .30f);
            for (int i = 0; i <= checks; i++)
            {
                lane.holdBack = Mathf.Min(maximum, i * .30f);
                var waiting = WaitAt(lane, waitingBody, lane.holdBack);
                if (!paths.Any(path => Touches(path.bike, waiting) || Touches(path.car, waiting))) break;
                if (i != checks) continue;
                foreach (var path in paths)
                {
                    if (Touches(path.bike, waiting)) path.turn.bike = false;
                    if (Touches(path.car, waiting)) path.turn.car = false;
                }
            }
        }

        static bool Touches(Envelope[] samples, Envelope waiting) => samples.Any(sample => sample.Intersects(waiting));

        static Envelope WaitAt(Lane lane, Body body, float offset)
        {
            float remaining = body.nose + .16f + offset;
            var points = lane.points;
            for (int i = points.Length - 1; i > 0; i--)
            {
                var segment = points[i] - points[i - 1];
                float length = segment.magnitude;
                if (remaining <= length)
                    return new Envelope(points[i] - segment.normalized * remaining, segment.normalized, body, .105f);
                remaining -= length;
            }
            return new Envelope(points[0], lane.departure, body, .105f);
        }
    }

    static Envelope[] Sweep(Vector3[] points, Body body)
    {
        var swept = new Envelope[points.Length];
        for (int i = 0; i < points.Length; i++)
            swept[i] = new Envelope(points[i],
                (points[Mathf.Min(points.Length - 1, i + 1)] - points[Mathf.Max(0, i - 1)]).normalized, body, .145f);
        return swept;
    }

    readonly struct Envelope
    {
        readonly Vector3 centre, right, forward;
        readonly float width, length;
        public Envelope(Vector3 axle, Vector3 heading, Body body, float margin)
        {
            forward = heading;
            right = CityRoadNetwork.Right(heading);
            centre = axle + right * body.lateral + forward * (body.nose - body.tail) / 2;
            width = body.halfWidth + margin;
            length = (body.nose + body.tail) / 2 + margin;
        }

        public Envelope(DistrictPlacedObstacle parked)
        {
            var rotation = Quaternion.Euler(0, parked.placement.yaw, 0);
            right = rotation * Vector3.right;
            forward = rotation * Vector3.forward;
            var bounds = parked.localBounds;
            var local = bounds.center;
            centre = World(parked.placement.point) + rotation * new Vector3(local.x, 0, local.z);
            width = bounds.extents.x;
            length = bounds.extents.z;
        }

        public bool Intersects(Envelope other)
        {
            Vector3 gap = centre - other.centre;
            return gap.sqrMagnitude < 64 && !Separated(right, gap, other) && !Separated(forward, gap, other) &&
                !Separated(other.right, gap, other) && !Separated(other.forward, gap, other);
        }

        bool Separated(Vector3 axis, Vector3 gap, Envelope other) =>
            Mathf.Abs(Vector3.Dot(gap, axis)) > Radius(axis) + other.Radius(axis);

        float Radius(Vector3 axis) => width * Mathf.Abs(Vector3.Dot(axis, right)) +
            length * Mathf.Abs(Vector3.Dot(axis, forward));
    }

    static void BakeHeading(CityTrafficVehicle vehicle)
    {
        var p = vehicle.pathPoints;
        vehicle.pathYaw = new float[p.Length];
        vehicle.pathCurvature = new float[p.Length];
        for (int i = 0; i + 1 < p.Length; i++)
        {
            var a = p[i] - p[(i + p.Length - 2) % (p.Length - 1)];
            var b = p[i + 1] - p[i];
            var tangent = (a.normalized + b.normalized).normalized;
            if (tangent.sqrMagnitude < .001f) tangent = b.normalized;
            vehicle.pathYaw[i] = Quaternion.LookRotation(tangent).eulerAngles.y;
            vehicle.pathCurvature[i] = Vector3.SignedAngle(a, b, Vector3.up) * Mathf.Deg2Rad / Mathf.Max(.15f, (a.magnitude + b.magnitude) * .5f);
        }
        vehicle.pathYaw[^1] = vehicle.pathYaw[0];
        vehicle.pathCurvature[^1] = vehicle.pathCurvature[0];
    }

    static bool Fits(Vector3[] points, Body body, Pavement pavement, bool parked = true)
    {
        for (int i = 0; i < points.Length; i++)
        {
            var a = points[Mathf.Max(0, i - 1)];
            var b = points[Mathf.Min(points.Length - 1, i + 1)];
            var along = (b - a).normalized;
            var side = CityRoadNetwork.Right(along);
            if (along.sqrMagnitude < .5f) continue;
            var axle = points[i] + side * body.lateral;
            foreach (float z in new[] { -Mathf.Max(0, body.tail), 0, body.nose })
                if (!pavement.Contains(axle + along * z + side * (body.halfWidth + .035f)) ||
                    !pavement.Contains(axle + along * z - side * (body.halfWidth + .035f)))
                    return false;
            if (parked && pavement.ParkedAt(points, i, body).Any()) return false;
        }
        return true;
    }

    static Vector3 World(Vector2 value) => DistrictGeometry.World(value);

    sealed class Pavement
    {
        readonly Dictionary<Vector2Int, List<CityRoadArea>> cells = new();
        readonly Dictionary<Vector2Int, List<(string id, Envelope box)>> parked = new();
        const float Size = 8;
        static Vector2Int Cell(float x, float z) => new(Mathf.FloorToInt(x / Size), Mathf.FloorToInt(z / Size));

        public Pavement(IEnumerable<CityRoadArea> areas, IReadOnlyList<DistrictPlacedObstacle> obstacles)
        {
            foreach (var area in areas)
            {
                var low = Cell(area.bounds.xMin, area.bounds.yMin);
                var high = Cell(area.bounds.xMax, area.bounds.yMax);
                for (int x = low.x; x <= high.x; x++)
                    for (int z = low.y; z <= high.y; z++)
                    {
                        var cell = new Vector2Int(x, z);
                        if (!cells.TryGetValue(cell, out var polygons)) cells[cell] = polygons = new();
                        polygons.Add(area);
                    }
            }
            foreach (var obstacle in obstacles.Where(item => item.parked))
            {
                var entry = (obstacle.placement.id, new Envelope(obstacle));
                var area = obstacle.bounds;
                var low = Cell(area.xMin - 5, area.yMin - 5);
                var high = Cell(area.xMax + 5, area.yMax + 5);
                for (int x = low.x; x <= high.x; x++)
                    for (int z = low.y; z <= high.y; z++)
                    {
                        var cell = new Vector2Int(x, z);
                        if (!parked.TryGetValue(cell, out var values)) parked.Add(cell, values = new());
                        values.Add(entry);
                    }
            }
        }

        public string[] ParkedOn(Vector3[] points, Body body) => points.SelectMany((_, i) => ParkedAt(points, i, body)).Distinct().ToArray();

        public IEnumerable<string> ParkedAt(Vector3[] points, int i, Body body)
        {
            Vector3 point = points[i];
            if (!parked.TryGetValue(Cell(point.x, point.z), out var entries)) yield break;
            var along = (points[Mathf.Min(points.Length - 1, i + 1)] - points[Mathf.Max(0, i - 1)]).normalized;
            var moving = new Envelope(point, along, body, .13f);
            var after = points[Mathf.Min(i + 1, points.Length - 1)];
            var segment = after - point;
            var midpoint = segment.sqrMagnitude > .000001f
                ? new Envelope(point + segment * .5f, segment.normalized, body, .13f) : moving;
            foreach (var entry in entries)
                if (moving.Intersects(entry.box) || midpoint.Intersects(entry.box)) yield return entry.id;
        }

        public bool Contains(Vector3 p)
        {
            if (!cells.TryGetValue(Cell(p.x, p.z), out var candidates)) return false;
            foreach (var area in candidates)
            {
                var polygon = area.boundary;
                if (p.x < area.bounds.xMin || p.x > area.bounds.xMax || p.z < area.bounds.yMin || p.z > area.bounds.yMax) continue;
                bool inside = false;
                for (int i = 0, j = polygon.Length - 1; i < polygon.Length; j = i++)
                {
                    var a = polygon[i]; var b = polygon[j];
                    if ((a.z > p.z) != (b.z > p.z) && p.x < a.x + (b.x - a.x) * (p.z - a.z) / (b.z - a.z))
                        inside = !inside;
                }
                if (inside) return true;
            }
            return false;
        }
    }
}
