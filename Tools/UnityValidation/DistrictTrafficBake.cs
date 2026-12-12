using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AIT.Riding;
using AIT.Riding.Authoring;
using UnityEditor;
using UnityEngine;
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
        public float metres;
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

    internal static RideNavigationGraph Build(Transform parent, RideTestSession session, DistrictGeometry geometry,
        DistrictSignalLayout[] signals, DistrictSignalLayout[] priority, CityRoadNetwork network,
        IReadOnlyList<DistrictPlacedObstacle> obstacles, DistrictWalkMap walkMap, out Dictionary<string, List<string>> parking)
    {
        var scooter = DistrictRideBake.Template<CityTrafficVehicle>("Scooter");
        var sedan = DistrictRideBake.Template<CityTrafficVehicle>("Sedan");
        var suv = DistrictRideBake.Template<CityTrafficVehicle>("SUV");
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
        foreach (var turn in connections)
            turn.metres = turn.from.stepLength + turn.points.Skip(1).Select((point, i) => Vector3.Distance(turn.points[i], point)).Sum();
        foreach (var group in connections.Where(turn => turn.signal).GroupBy(turn => turn.signal))
            foreach (var turn in group)
                turn.conflicts = group.Where(other => other != turn && StreamsConflict(turn, other)).Select(other => other.Id).ToArray();
        var navigation = BuildNavigation(lanes.Where(lane => lane.bike).ToArray(), geometry, authored, network);
        if (connections.Length == 0) return navigation;
        var random = new System.Random(Seed);
        var placed = new List<CityTrafficVehicle>();
        var occupied = new Dictionary<string, int>();
        var laneFlow = new Dictionary<Lane, float>();
        var directionFlow = new Dictionary<(string road, bool forward), float>();
        var signalFlow = new Dictionary<DistrictSignalController, float>();
        var outer = FindOuterRoads(geometry.roads);
        var arrivals = connections.ToLookup(turn => turn.to);
        var yieldControllers = new Dictionary<string, CityJunction>();
        var graphNodeCounts = geometry.roads.SelectMany(road => new[] { road.street.start, road.street.end })
            .GroupBy(id => id).ToDictionary(group => group.Key, group => group.Count());
        PrepareWaitingSpace(lanes, connections, bikeBody, carBody, NeedsYield);
        AssignYieldMovements(connections.Where(turn => !turn.signal && NeedsYield(turn)), bikeBody, carBody);
        var opening = OpeningTraffic();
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
            bool openingTrip = i < opening.Length;
            int preferredIndex = i - opening.Length;
            bool car = openingTrip ? i == 0 : preferredIndex >= preferred.Length && i % 3 == 1;
            bool outerTrip = i % 5 < 2;
            var model = car ? (i % 2 == 0 ? sedan : suv) : scooter;
            var body = new Body(model);
            float targetLength = (outerTrip ? 465 : 340) + (float)random.NextDouble() * 235;
            var costs = connections.ToDictionary(turn => turn, turn =>
            {
                var lane = turn.from;
                float load = laneFlow.GetValueOrDefault(lane);
                float scale = IsOuter(lane) ? (outerTrip ? .84f : .98f) :
                    lane.Count > 1 ? .91f : lane.road.street.Shared ? 1.30f : 1;
                float conflict = turn.signal ? 6 + signalFlow.GetValueOrDefault(turn.signal) * 2.5f : 0;
                float bend = turn.indicator == 0 ? 0 : turn.indicator < 0 ? 17 : 10;
                return turn.metres * scale + conflict + bend + load * 4.5f + (float)random.NextDouble() * 5;
            });
            var anchors = connections.Where(turn => car ? turn.car : turn.bike)
                .OrderBy(turn => directionFlow.GetValueOrDefault(Direction(turn.from)) * .85f +
                    laneFlow.GetValueOrDefault(turn.from) * .2f + occupied.GetValueOrDefault(turn.from.Id) * .65f +
                    (turn.indicator == 0 ? 0 : .9f) + random.NextDouble() * 1.35 -
                    (outerTrip && IsOuter(turn.from) ? 5.6 : turn.from.Count > 1 ? 3.0 : IsOuter(turn.from) ? 1.8 : 0) -
                    Mathf.Min(2.4f, turn.from.stepLength * .044f))
                .ToList();
            if (openingTrip) anchors.Insert(0, opening[i]);
            else if (preferredIndex < preferred.Length) anchors.Insert(0, preferred[preferredIndex]);
            foreach (var anchor in anchors.Take(80))
            {
                var loop = FindLoop(anchor, car, body, NeedsYield, arrivals, costs, targetLength);
                if (loop == null ||
                    !BuildPath(loop, body, NeedsYield, out var points, out var turns, out var spawnStations)) continue;
                var candidates = spawnStations.OrderBy(station => station.score + random.NextDouble() * 2 +
                    occupied.GetValueOrDefault(station.lane.Id) * 1.8f -
                    (station.lane == anchor.from ? 1.5f : 0) - (outerTrip && IsOuter(station.lane) ? 1.2f : 0)).ToArray();
                if (candidates.Length == 0) continue;
                var room = candidates.Where(station => starts.All(p => Vector3.Distance(p, station.point) > (car ? 8 : 6)));
                var spawn = room.FirstOrDefault();
                if (openingTrip && anchor == opening[i])
                {
                    float desired = i == 0 ? 13 : 43;
                    var rig = session.vehicleRoot;
                    var ahead = room.Select(station =>
                    {
                        var offset = station.point - rig.position;
                        return (station, along: Vector3.Dot(rig.forward, offset), side: Mathf.Abs(Vector3.Dot(rig.right, offset)));
                    }).Where(option => option.along is > 8 and < 65 && option.side < 1.6f)
                        .OrderBy(option => Mathf.Abs(option.along - desired) + option.side * 2).FirstOrDefault();
                    if (ahead.station.lane != null) spawn = ahead.station;
                }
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
                float tripsPerMinute = 60 / (actor.Length / 7 + 7 * loop.Count(edge => edge.signal));
                foreach (var edge in loop)
                {
                    var direction = Direction(edge.from);
                    laneFlow[edge.from] = laneFlow.GetValueOrDefault(edge.from) + tripsPerMinute;
                    directionFlow[direction] = directionFlow.GetValueOrDefault(direction) + tripsPerMinute;
                    if (edge.signal) signalFlow[edge.signal] = signalFlow.GetValueOrDefault(edge.signal) + tripsPerMinute;
                }
                occupied.TryGetValue(spawn.lane.Id, out int count);
                occupied[spawn.lane.Id] = count + 1;
                routes.Add($"{actor.Length:F1} m · {string.Join(", ", loop.Select(turn => turn.from.Id))} · signals " +
                    string.Join(", ", loop.Where(turn => turn.signal).Select(turn => turn.node + "/" + turn.movement)));
                break;
            }
        }
        if (flow) flow.vehicles = placed.ToArray();
        AssignDrivers(driving, session.vehicleRoot);
        if (flow) BuildCurbMerges(flow, sedan, scooter, lanes, obstacles, parking, lamps, appearances, navigation, walkMap);
        File.WriteAllLines("Personal/DistrictAuthoring/vehicle-traffic-build.txt",
            new[] { $"{placed.Count} vehicles, {lanes.Count} directed lanes, {connections.Length} usable turn connections." }
                .Concat(outer.OrderBy(id => id, StringComparer.Ordinal).Select(id =>
                    $"Outer road {id}: {directionFlow.GetValueOrDefault((id, true)):F2} forward, {directionFlow.GetValueOrDefault((id, false)):F2} reverse estimated visits/min"))
                .Concat(signalFlow.OrderByDescending(value => value.Value).Take(10).Select(value =>
                    $"Signal {value.Key.junctionId}: {value.Value:F2} estimated visits/min"))
                .Concat(placed.Select((vehicle, i) => $"{vehicle.name} · {routes[i]}")));

        return navigation;

        bool NeedsYield(Turn turn) => turn.priorityStop || authored.ContainsKey(turn.node) ||
            graphNodeCounts.TryGetValue(turn.node, out int arms) && arms > 2;

        bool IsOuter(Lane lane) => !lane.road.street.Shared && outer.Contains(lane.road.street.id);
        (string road, bool forward) Direction(Lane lane) => (lane.road.street.id, lane.forward);

        Turn[] OpeningTraffic()
        {
            var rig = session.vehicleRoot;
            var lane = lanes.Where(candidate => candidate.Count > 1 && candidate.car &&
                Vector3.Dot(candidate.departure, rig.forward) > .96f)
                .Select(candidate => (candidate, distance: candidate.points.Min(point => (point - rig.position).sqrMagnitude)))
                .OrderBy(option => option.distance).FirstOrDefault();
            if (lane.candidate == null || lane.distance > 2.6f * 2.6f) return Array.Empty<Turn>();
            var straight = lane.candidate.next.Where(turn => turn.indicator == 0 && turn.car &&
                Vector3.Dot(turn.to.departure, rig.forward) > .96f).OrderByDescending(turn => turn.to.stepLength).FirstOrDefault();
            // Start two ordinary trips on the same boulevard at different gaps.
            return straight == null ? Array.Empty<Turn>() : new[] { straight, straight };
        }
    }

    static void BuildCurbMerges(DistrictTrafficFlow flow, CityTrafficVehicle sedan, CityTrafficVehicle scooter, List<Lane> lanes,
        IReadOnlyList<DistrictPlacedObstacle> obstacles, Dictionary<string, List<string>> parking, DistrictTrafficLamps lamps,
        DistrictScooterVariants appearances, RideNavigationGraph navigation, DistrictWalkMap walkMap)
    {
        var options = new List<(RideCurbMergeSite site, CityTrafficVehicle prefab, CityTrafficVehicle donor, float progress, DistrictPlacedObstacle parked)>();
        var carRoutes = flow.vehicles.Where(vehicle => vehicle.wheelbase > 2).ToArray();
        var outer = lanes.Where(lane => lane.bike && lane.number == lane.Count).ToArray();
        const float SceneryClearance = .45f;
        var sceneryNotes = new List<string>();
        var clearance = new Dictionary<string, string>();
        int examined = 0, nearMark = 0, raisedSidewalk = 0, insideScenery = 0, blockedLane = 0, blockedAtRest = 0, linked = 0, obstructed = 0;
        var blockedSites = new Dictionary<string, HashSet<string>>();
        var approachRoom = new Dictionary<string, float>();
        var scannedScooter = new HashSet<Lane>();
        var carBodies = carRoutes.Select(actor => (actor.pathPoints, body: new Body(actor))).ToArray();
        Physics.SyncTransforms();
        var trials = navigation.ExperimentRoutes(point => flow.session.roadNetwork.IsDrivable(point, .35f) &&
            !Physics.CheckSphere(point + Vector3.up * .65f, .4f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore))
            .Where(route => route.plan != null).Select(route => route.plan).ToArray();
        foreach (var parked in obstacles.Where(item => item.placement.model == "ParkedSedan" && !parking.ContainsKey(item.placement.id)))
        {
            var placement = parked.placement;
            var point = World(placement.point);
            var forward = Quaternion.Euler(0, placement.yaw, 0) * Vector3.forward;
            foreach (var lane in outer.Where(lane => lane.car).OrderBy(lane => lane.points.Min(sample => (sample - point).sqrMagnitude)))
            {
                int nearest = 1;
                for (int i = 2; i < lane.points.Length - 1; i++)
                    if ((lane.points[i] - point).sqrMagnitude < (lane.points[nearest] - point).sqrMagnitude) nearest = i;
                if (TryAdd(lane, nearest, point, forward, placement.id, parked, sedan)) break;
            }
        }

        foreach (var lane in outer.Where(lane => lane.car)) Scan(lane, sedan);
        var selected = options.Where(option => option.parked != null && trials.Any(plan =>
        {
            float at = plan.FindDirectedStation(option.site.conflict, option.site.approach, 2.1f);
            return at >= 23 && at < plan.Length - 20;
        })).ToList();
        foreach (var lane in outer)
        {
            if (new[] { 1, 2, 3 }.Any(part =>
            {
                int sample = Mathf.Clamp(lane.points.Length * part / 4, 1, lane.points.Length - 1);
                var forward = (lane.points[sample] - lane.points[sample - 1]).normalized;
                return trials.Any(plan => plan.FindDirectedStation(lane.points[sample], forward, 2.6f) >= 0);
            }))
            {
                Scan(lane, scooter);
                scannedScooter.Add(lane);
            }
        }

        // The rolling trial can visit the whole district. Keep a sparse set of
        // proven merge paths on long approaches outside the former trial routes.
        foreach (var lane in outer)
            if (!scannedScooter.Contains(lane) && Vector3.Distance(lane.points[0], lane.points[^1]) >= 47)
                Scan(lane, scooter);
        foreach (var candidate in options.Where(option => option.parked == null)
                     .OrderByDescending(option => approachRoom[option.site.id]))
        {
            // The rolling trial can reach any road, so every proven merge path is kept as a
            // site; the runtime scheduler chooses among them. Only near-duplicates are dropped.
            if (selected.Count >= 80) break;
            if (selected.Any(other => other.site.road == candidate.site.road &&
                    Vector3.Dot(other.site.approach, candidate.site.approach) > .85f &&
                    (other.site.path[0] - candidate.site.path[0]).sqrMagnitude < 20 * 20 ||
                (other.site.path[0] - candidate.site.path[0]).sqrMagnitude < 12 * 12)) continue;
            selected.Add(candidate);
        }
        foreach (var plan in trials)
        {
            var along = options
                .Select(option => (option, at: plan.FindDirectedStation(option.site.conflict, option.site.approach, 2.1f)))
                .Where(item => item.at >= 24 && item.at < plan.Length - 24).ToList();
            var filled = selected.Select(option => plan.FindDirectedStation(option.site.conflict, option.site.approach, 2.1f))
                .Where(station => station >= 24).ToList();
            foreach (float fraction in new[] { .10f, .23f, .36f, .50f, .64f, .77f, .90f })
            {
                float target = plan.Length * fraction;
                if (filled.Any(station => Mathf.Abs(station - target) < 37)) continue;
                var choice = along.Where(candidate => Mathf.Abs(candidate.at - target) < 85 &&
                        filled.All(station => Mathf.Abs(station - candidate.at) >= 37) &&
                        selected.All(other => (other.site.path[0] - candidate.option.site.path[0]).sqrMagnitude > 9 * 9))
                    .OrderBy(candidate => Mathf.Abs(candidate.at - target) + (candidate.option.prefab == sedan ? 0 : 30)).FirstOrDefault();
                if (choice.option.site == null) continue;
                selected.Add(choice.option);
                filled.Add(choice.at);
            }
            foreach (var candidate in along.OrderByDescending(item => filled.Count == 0 ?
                         plan.Length : filled.Min(station => Mathf.Abs(station - item.at))))
            {
                if (filled.Count >= 5) break;
                if (filled.Any(station => Mathf.Abs(station - candidate.at) < 32) ||
                    selected.Any(other => (other.site.path[0] - candidate.option.site.path[0]).sqrMagnitude <= 9 * 9)) continue;
                selected.Add(candidate.option);
                filled.Add(candidate.at);
            }
        }

        void Scan(Lane lane, CityTrafficVehicle prefab)
        {
            float previous = 0;
            for (int i = 2; i < lane.points.Length - 2; i++)
            {
                var centre = lane.points[i];
                float fromStart = Vector3.Distance(centre, lane.points[0]);
                if (fromStart < 6 || previous > 0 && fromStart - previous < 13) continue;
                if (Vector3.Distance(centre, lane.points[^1]) < 13.5f) break;
                float roadStation = Mathf.Lerp(lane.startStation, lane.stopStation, i / (float)(lane.points.Length - 1));
                var section = lane.road.curve.AtDistance(roadStation);
                var forward = (lane.points[i + 1] - lane.points[i - 1]).normalized;
                float edge = lane.road.street.Shared ? section.width * .28f : lane.road.street.LaneWidth(section.width) * .5f + .75f;
                foreach (float shoulder in new[] { -.45f, -.20f, .06f, .38f, .68f, .98f, 1.28f })
                {
                    bool car = prefab == sedan;
                    var point = centre + CityRoadNetwork.Right(forward) * Mathf.Max(car ? 1.91f : 1.52f, edge + shoulder);
                    if (!TryAdd(lane, i, point, forward, $"{(car ? "CM" : "SM")}-{lane.Id}-{i}", null, prefab)) continue;
                    previous = fromStart;
                    break;
                }
            }
        }

        var actors = new List<CityTrafficVehicle>();
        foreach (var (site, prefab, donor, progress, parked) in selected)
        {
            var actor = Object.Instantiate(prefab, flow.transform);
            bool isScooter = prefab == scooter;
            actor.name = site.id + (isScooter ? " · 路側機車" : " · 路側轎車");
            actor.session = flow.session;
            actor.districtFlow = flow;
            actor.curbMerge = site;
            actor.pathPoints = donor.pathPoints;
            actor.turns = donor.turns;
            actor.pathYaw = donor.pathYaw;
            actor.pathCurvature = donor.pathCurvature;
            actor.initialProgress = progress;
            actor.cruiseKph = donor.cruiseKph;
            actor.followingTime = donor.followingTime;
            actor.acceleration = donor.acceleration;
            actor.braking = donor.braking;
            actor.driverSeed = Seed + 701 * (actors.Count + 1);
            string model = "Sedan";
            if (isScooter) model = DistrictScooterVariants.Names[appearances.Apply(actor, actors.Count)];
            else ApplyCarPaint(actor, actors.Count);
            lamps.Install(actor, model, isScooter);
            actor.Initialise();
            actors.Add(actor);
            if (parked != null)
            {
                parked.movingParking = true;
                Object.DestroyImmediate(parked.visual);
            }
        }
        flow.curbVehicles = actors.ToArray();
        File.WriteAllLines("Personal/DistrictAuthoring/curb-merge-sites.txt",
            new[] {
                $"{actors.Count} sites from {options.Count} candidates across the district.",
                $"Examined {examined}, near markings {nearMark}, raised sidewalks {raisedSidewalk}, authored cars too close to scenery {insideScenery}, lane conflicts {blockedLane}, parked footprint obstructions {blockedAtRest}, connected paths {linked}, obstructed paths {obstructed}."
            }
            .Concat(trials.Select((plan, index) => $"Route {(char)('A' + index)} · " + string.Join(", ", selected.Select(option =>
                (option.site.id, at: plan.FindDirectedStation(option.site.conflict, option.site.approach, 2.1f)))
                .Where(site => site.at >= 0).OrderBy(site => site.at).Select(site => $"{site.id} at {site.at:F0}m"))))
            .Concat(options.Select(option => FormattableString.Invariant(
                $"{(selected.Contains(option) ? "selected" : "spare")} · {option.site.id} · {option.site.road} · {option.site.path[0].x:F1},{option.site.path[0].z:F1} · continuation {option.donor.name}{(clearance.TryGetValue(option.site.id, out var near) ? " · " + near : "")}")))
            .Concat(blockedSites.OrderByDescending(pair => pair.Value.Count)
                .Select(pair => $"Obstacle {pair.Key} blocked {pair.Value.Count} distinct curb stations."))
            .Concat(sceneryNotes));

        void NoteBlocker(string obstacle, string station)
        {
            if (!blockedSites.TryGetValue(obstacle, out var positions)) blockedSites[obstacle] = positions = new();
            positions.Add(station);
        }

        bool TryAdd(Lane lane, int nearest, Vector3 point, Vector3 forward, string id, DistrictPlacedObstacle parked, CityTrafficVehicle prefab)
        {
            bool car = prefab == sedan;
            var body = new Body(prefab);
            var centre = lane.points[nearest];
            var heading = (lane.points[nearest + 1] - lane.points[nearest - 1]).normalized;
            var right = CityRoadNetwork.Right(heading);
            float side = Vector3.Dot(point - centre, right);
            if (side < (car ? 1.8f : 1.42f) || side > 5.8f || (centre - point).sqrMagnitude > 40 || Vector3.Dot(forward, heading) < .91f ||
                Vector3.Distance(centre, lane.points[0]) < 5.5f || Vector3.Distance(centre, lane.points[^1]) < 13.5f) return false;
            examined++;
            float roadStation = Mathf.Lerp(lane.startStation, lane.stopStation, nearest / (float)(lane.points.Length - 1));
            if (lane.road.street.surfaceMarks.Any(mark => (mark.kind is DistrictMarkKind.Crosswalk or DistrictMarkKind.StopLine) &&
                (mark.station - roadStation) * (lane.forward ? 1 : -1) is > -7 and < 16)) { nearMark++; return false; }
            bool hasSidewalk = DistrictRoadside.Sections(lane.road.street, lane.forward, Mathf.Max(0, roadStation - 8), roadStation + 15)
                .Any(span => span.style.kind == DistrictRoadsideKind.Sidewalk);
            if (hasSidewalk && !flow.session.roadNetwork.IsDrivable(point + right * (body.halfWidth + .13f), .12f))
            { raisedSidewalk++; return false; }
            var parkedEnvelope = new Envelope(point + forward * prefab.rearAxleZ, forward, body, .09f);
            var area = new Rect(new Vector2(point.x, point.z) - Vector2.one * 22, Vector2.one * 44);
            var nearby = obstacles.Where(item => item != parked && item.bounds.Overlaps(area))
                .Select(item => (id: item.placement.id, envelope: new Envelope(item))).ToArray();
            // Building footprints exclude facade details (steps, awnings, pilasters), so a
            // parked body needs clear air around the footprint, not merely no overlap.
            var parkedSweep = new Envelope(point + forward * prefab.rearAxleZ, forward, body, SceneryClearance);
            foreach (var (obstacle, footprint) in nearby)
            {
                if (!parkedSweep.Intersects(footprint)) continue;
                if (parked != null) insideScenery++; else blockedAtRest++;
                NoteBlocker(obstacle, id);
                if (parked != null) sceneryNotes.Add($"authored {id} dropped: within {SceneryClearance:F2} m of {obstacle}");
                return false;
            }
            // Record how close the parked body comes to scenery, so a site that sits
            // tight against a wall can be found from the report.
            {
                var grown = new Envelope(point + forward * prefab.rearAxleZ, forward, body, SceneryClearance + .3f);
                var tight = nearby.FirstOrDefault(item => grown.Intersects(item.envelope));
                if (tight.id != null) clearance[id] = $"within {SceneryClearance + .3f:F2} m of {tight.id}";
            }
            foreach (var (path, carBody) in carBodies)
                for (int i = 1; i < path.Length; i++)
                {
                    if ((path[i] - point).sqrMagnitude > 8 * 8) continue;
                    var direction = (path[Mathf.Min(i + 1, path.Length - 1)] - path[i - 1]).normalized;
                    if (direction.sqrMagnitude < .5f || !parkedEnvelope.Intersects(new Envelope(path[i], direction, carBody, .08f))) continue;
                    blockedLane++;
                    return false;
                }
            for (int i = nearest + 1; i < lane.points.Length - 1; i++)
            {
                float ahead = Vector3.Dot(lane.points[i] - point, heading);
                if (ahead < Mathf.Max(car ? 7.5f : 6.15f, side * 2.4f)) continue;
                if (ahead > 14.5f || Vector3.Distance(lane.points[i], lane.points[^1]) < 6.5f) break;
                foreach (var donor in car ? carRoutes : flow.vehicles)
                {
                    if (!FindContinuation(donor, lane.points[i], heading, out float station)) continue;
                    linked++;
                    donor.Sample(station, out var axle, out float yaw, out _);
                    var exit = Quaternion.Euler(0, yaw, 0) * Vector3.forward;
                    var destination = axle - exit * prefab.rearAxleZ;
                    var path = MergePath(point, forward, destination, exit);
                    string blocker = MergePathBlocker(path, nearby, body, prefab.rearAxleZ);
                    if (blocker != null) { obstructed++; NoteBlocker(blocker, id); continue; }
                    float distance = 0;
                    for (int j = 1; j < path.Length; j++)
                    {
                        distance += Vector3.Distance(path[j], path[j - 1]);
                        if (Vector3.Dot(path[j] - centre, right) > body.halfWidth + .55f) continue;
                        if (distance < 1) break;
                        var box = prefab.GetComponent<BoxCollider>();
                        if (!DistrictWalkBake.HasWalkPastParking(walkMap, point, Quaternion.LookRotation(forward), new Bounds(box.center, box.size))) return false;
                        var conflict = centre + heading * Vector3.Dot(path[j] - centre, heading);
                        approachRoom[id] = Mathf.Min(Vector3.Distance(conflict, lane.points[0]),
                            Vector3.Distance(conflict, lane.points[^1]));
                        options.Add((new RideCurbMergeSite { id = id, road = lane.road.street.id,
                            parkedYaw = Quaternion.LookRotation(forward).eulerAngles.y,
                            approach = heading, conflict = conflict, laneEntry = distance, path = path }, prefab, donor, station, parked));
                        return true;
                    }
                }
            }
            return false;
        }
    }


    static bool FindContinuation(CityTrafficVehicle vehicle, Vector3 point, Vector3 heading, out float station)
    {
        station = 0;
        const float tolerance = .95f;
        float best = tolerance * tolerance, distance = 0;
        var path = vehicle.pathPoints;
        for (int i = 1; i < path.Length; i++)
        {
            Vector3 segment = path[i] - path[i - 1];
            float length = segment.magnitude;
            if (length > .001f && Vector3.Dot(segment / length, heading) > .96f)
            {
                float along = Mathf.Clamp(Vector3.Dot(point - path[i - 1], segment / length), 0, length);
                float error = (point - path[i - 1] - segment * (along / length)).sqrMagnitude;
                if (error < best) { best = error; station = distance + along; }
            }
            distance += length;
        }
        return best < tolerance * tolerance;
    }

    static Vector3[] MergePath(Vector3 from, Vector3 facing, Vector3 to, Vector3 exit)
    {
        float lead = Vector3.Distance(from, to) / 3;
        var path = new Vector3[41];
        for (int i = 0; i < path.Length; i++)
        {
            float t = i / (float)(path.Length - 1), u = 1 - t;
            path[i] = u * u * u * from + 3 * u * u * t * (from + facing * lead) +
                3 * u * t * t * (to - exit * lead) + t * t * t * to;
        }
        return path;
    }

    static string MergePathBlocker(Vector3[] path, (string id, Envelope envelope)[] nearby, Body body, float rearAxleZ)
    {
        for (int i = 0; i < path.Length; i++)
        {
            var forward = (path[Mathf.Min(i + 1, path.Length - 1)] - path[Mathf.Max(0, i - 1)]).normalized;
            var vehicle = new Envelope(path[i] + forward * rearAxleZ, forward, body, .12f);
            foreach (var (id, obstacle) in nearby)
                if (vehicle.Intersects(obstacle)) return id;
        }
        return null;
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

    static HashSet<string> FindOuterRoads(IReadOnlyList<DistrictGeometry.Road> roads)
    {
        // Walk the outside face of the authored network. Spurs occur twice on that face
        // and cannot contribute to a continuous route along the boundary.
        var sides = roads.SelectMany(road => new[]
        {
            (from: road.street.start, road.street.id, section: road.curve.Sections[0], sign: 1),
            (from: road.street.end, road.street.id, section: road.curve.Sections[^1], sign: -1)
        }).ToArray();
        var next = new int[sides.Length];
        foreach (var junction in Enumerable.Range(0, sides.Length).GroupBy(index => sides[index].from))
        {
            var around = junction.OrderBy(index => Mathf.Atan2(sides[index].section.forward.y * sides[index].sign,
                sides[index].section.forward.x * sides[index].sign)).ToArray();
            for (int i = 0; i < around.Length; i++)
                next[around[i] ^ 1] = around[(i + around.Length - 1) % around.Length];
        }
        var visited = new bool[sides.Length];
        var outline = new List<string>();
        double largest = 0;
        for (int i = 0; i < sides.Length; i++)
        {
            if (visited[i]) continue;
            var face = new List<string>();
            double area = 0;
            for (int edge = i; !visited[edge]; edge = next[edge])
            {
                visited[edge] = true;
                face.Add(sides[edge].id);
                var a = sides[edge].section.point;
                var b = sides[edge ^ 1].section.point;
                area += (double)a.x * b.y - (double)a.y * b.x;
            }
            if (Math.Abs(area) <= largest) continue;
            largest = Math.Abs(area);
            outline = face;
        }
        return outline.GroupBy(id => id).Where(group => group.Count() == 1).Select(group => group.Key).ToHashSet();
    }

    static List<Turn> FindLoop(Turn first, bool car, Body body, Func<Turn, bool> needsYield,
        ILookup<Lane, Turn> arrivals, Dictionary<Turn, float> costs, float targetLength)
    {
        bool Usable(Turn turn) => (car ? turn.car : turn.bike) &&
            (!(turn.signal || needsYield(turn)) || turn.from.stepLength >
                body.nose + turn.from.holdBack + Mathf.Max(.04f, body.tail - .95f) + .24f);

        if (!Usable(first)) return null;
        var outgoing = Search(first.to, first.from, reverse: false);
        var incoming = Search(first.from, first.to, reverse: true);
        var viaLanes = outgoing.Keys.Where(incoming.ContainsKey).Select(lane =>
        {
            float length = first.metres + outgoing[lane].metres + incoming[lane].metres;
            float cost = outgoing[lane].cost + incoming[lane].cost;
            return (lane, length, score: Mathf.Abs(length - targetLength) + .25f * (cost - length));
        }).Where(candidate => candidate.length >= 105).OrderBy(candidate => candidate.score);
        foreach (var candidate in viaLanes)
        {
            var outbound = new List<Turn>();
            for (var lane = candidate.lane; lane != first.to; lane = outgoing[lane].edge.from)
                outbound.Add(outgoing[lane].edge);
            outbound.Reverse();
            outbound.Insert(0, first);
            for (var lane = candidate.lane; lane != first.from; lane = incoming[lane].edge.to)
                outbound.Add(incoming[lane].edge);
            if (outbound.Count >= 4 && outbound.Select(turn => turn.from).Distinct().Count() == outbound.Count) return outbound;
        }
        return null;

        Dictionary<Lane, (float cost, float metres, Turn edge)> Search(Lane start, Lane stop, bool reverse)
        {
            var paths = new Dictionary<Lane, (float cost, float metres, Turn edge)> { [start] = (0, 0, null) };
            var open = new SortedSet<(float cost, int order, Lane lane)> { (0, 0, start) };
            int order = 0;
            while (open.Count > 0)
            {
                var current = open.Min;
                open.Remove(current);
                var path = paths[current.lane];
                if (current.lane == stop || current.cost > path.cost) continue;
                foreach (var turn in reverse ? arrivals[current.lane] : current.lane.next)
                {
                    if (!Usable(turn)) continue;
                    var next = reverse ? turn.from : turn.to;
                    float cost = path.cost + costs[turn];
                    if (paths.TryGetValue(next, out var existing) && cost >= existing.cost) continue;
                    paths[next] = (cost, path.metres + turn.metres, turn);
                    open.Add((cost, ++order, next));
                }
            }
            return paths;
        }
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
