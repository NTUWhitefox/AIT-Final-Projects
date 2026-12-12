using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace AIT.Riding
{
    // Traffic follows baked paths. The swept footprint is checked against the
    // current poses of road users before the next movement step is accepted.
    public sealed class DistrictTrafficFlow : MonoBehaviour
    {
        public RideTestSession session;
        public CityTrafficVehicle[] vehicles;
        public CityTrafficVehicle[] curbVehicles = Array.Empty<CityTrafficVehicle>();
        public RideHazardSite[] cornerCrossings = Array.Empty<RideHazardSite>();
        public RideHazardActor cornerPedestrian;
        public CityPedestrian[] pedestrians;
        public DistrictPedestrianFlow walking;
        public RideHazardEvents hazards;

        readonly Dictionary<CityTrafficVehicle, BoxCollider> bodies = new();
        Dictionary<Vector2Int, List<(Vector2 start, Vector2 end, float clearance)>> vehicleCorridors;
        CityTrafficVehicle[] allVehicles;
        readonly List<float> openingGaps = new();
        readonly List<Footprint> obstacles = new();
        // What the last ClearDistance sweep ran into, for the stall diagnostic.
        internal string LastBlocker { get; private set; } = "none";
        readonly List<Footprint> nearby = new();
        readonly Dictionary<(CityTrafficTurn entering, CityTrafficTurn clearing), (float entry, float exit)> conflictStations = new();
        readonly Dictionary<CityTrafficTurn, (float station, Footprint box)[]> reservationPaths = new();

        void Awake()
        {
            allVehicles = new CityTrafficVehicle[vehicles.Length + curbVehicles.Length];
            vehicles.CopyTo(allVehicles, 0);
            curbVehicles.CopyTo(allVehicles, vehicles.Length);
            foreach (var vehicle in allVehicles) bodies.Add(vehicle, vehicle.GetComponent<BoxCollider>());
        }

        static readonly Unity.Profiling.ProfilerMarker CollectMarker = new("Traffic.CollectObstacles"),
            SweepMarker = new("Traffic.ClearDistance");

        // Keeps `percent` of the background fleet in play. The choice is a fixed permutation, so a
        // given percentage always parks the same vehicles and rides stay comparable. Curb vehicles
        // are event props and always stay.
        internal void ApplyBackgroundTraffic(int percent)
        {
            var order = Enumerable.Range(0, vehicles.Length).ToArray();
            var random = new System.Random(20261212);
            for (int i = order.Length - 1; i > 0; i--)
            {
                int j = random.Next(i + 1);
                (order[i], order[j]) = (order[j], order[i]);
            }
            int keep = Mathf.RoundToInt(vehicles.Length * Mathf.Clamp(percent, 30, 100) / 100f);
            for (int rank = 0; rank < order.Length; rank++)
            {
                var vehicle = vehicles[order[rank]];
                if (vehicle && vehicle.gameObject.activeSelf != rank < keep) vehicle.gameObject.SetActive(rank < keep);
            }
        }

        internal float FreeDistance(CityTrafficVehicle vehicle)
        {
            // An overtaker on a study pass line keeps its own corridor watch on the rider
            // (RidePilotBlindSpot.Advance); here the rider would only make it queue behind.
            CollectObstacles(vehicle, null, includeRider: !vehicle.StudyOvertaking);
            float horizon = Mathf.Max(7, vehicle.Speed * vehicle.Speed / (2 * vehicle.braking) +
                vehicle.Speed * vehicle.followingTime + 4);
            float room = ClearDistance(vehicle, vehicle.Progress, horizon, out var walker);
            if (walking && walker != null && room < 1.35f && vehicle.Speed < .45f)
                walking.NoteStoppedVehicle(walker, vehicle);
            return room;
        }

        internal bool StudyOvertakeClear(CityTrafficVehicle vehicle, float progress, float distance)
        {
            CollectObstacles(vehicle, null, includeRider: false);
            return ClearDistance(vehicle, progress, distance, out _) >= distance - .001f;
        }

        // FindStudyProgress only considers baked segments that begin within 2 m.
        // Index those segments once so navigation can test destinations without
        // scanning every NPC's full circuit at each waypoint.
        Dictionary<Vector2Int, List<CityTrafficVehicle>> studyLeadCells;
        internal IEnumerable<CityTrafficVehicle> StudyLeadsAt(Vector3 point)
        {
            const float cellSize = 8;
            if (studyLeadCells == null)
            {
                studyLeadCells = new();
                foreach (var vehicle in vehicles)
                {
                    if (!vehicle || vehicle.pathPoints == null) continue;
                    foreach (var p in vehicle.pathPoints)
                        for (int x = Cell(p.x - 2); x <= Cell(p.x + 2); x++)
                        for (int z = Cell(p.z - 2); z <= Cell(p.z + 2); z++)
                        {
                            var cell = new Vector2Int(x, z);
                            if (!studyLeadCells.TryGetValue(cell, out var candidates))
                                studyLeadCells.Add(cell, candidates = new());
                            if (candidates.Count == 0 || candidates[^1] != vehicle) candidates.Add(vehicle);
                        }
                }
            }
            return studyLeadCells.TryGetValue(new Vector2Int(Cell(point.x), Cell(point.z)), out var matches)
                ? matches : System.Array.Empty<CityTrafficVehicle>();

            static int Cell(float coordinate) => Mathf.FloorToInt(coordinate / cellSize);
        }

        internal bool StudySpawnClear(CityTrafficVehicle vehicle, float progress, float speed)
        {
            CollectObstacles(vehicle, null);
            float rollout = speed * .8f + 1;
            return ClearDistance(vehicle, progress, rollout, out _) >= rollout - .001f;
        }

        internal bool ConflictCleared(CityTrafficVehicle entering, CityTrafficTurn enteringTurn,
            CityTrafficVehicle clearing, CityTrafficTurn clearingTurn, float clearingStation)
            => clearingStation > ConflictStations(entering, enteringTurn, clearing, clearingTurn).exit;

        internal bool ClearsBeforeArrival(CityTrafficVehicle entering, CityTrafficTurn enteringTurn,
            CityTrafficVehicle clearing, CityTrafficTurn clearingTurn, float clearingStation, float clearRoadAhead)
        {
            var (entry, exit) = ConflictStations(entering, enteringTurn, clearing, clearingTurn);
            if (clearingStation > exit) return true;
            float distanceToClear = exit - clearingStation + .5f;
            if (clearing.Speed < 3 || clearRoadAhead < distanceToClear + .75f) return false;

            float station = Mathf.Repeat(entering.Progress, entering.Length);
            if (station > enteringTurn.clear) station -= entering.Length;
            float distanceToEntry = entry - station;
            if (distanceToEntry <= 2) return false;
            float arrivalSpeed = Mathf.Sqrt(entering.Speed * entering.Speed + 2 * entering.acceleration * distanceToEntry);
            float firstArrival = 2 * distanceToEntry / (entering.Speed + arrivalSpeed);
            // Allow for the crossing actor slowing down and leave a gap between the two swept paths.
            float clearSpeed = clearing.Speed * .78f;
            if (clearingTurn.cornerSpeed > 0) clearSpeed = Mathf.Min(clearSpeed, clearingTurn.cornerSpeed);
            return distanceToClear / clearSpeed + .45f < firstArrival;
        }

        (float entry, float exit) ConflictStations(CityTrafficVehicle entering, CityTrafficTurn enteringTurn,
            CityTrafficVehicle clearing, CityTrafficTurn clearingTurn)
        {
            var key = (enteringTurn, clearingTurn);
            bool cache = !entering.StudyPassActive && !clearing.StudyPassActive;
            if (cache && conflictStations.TryGetValue(key, out var stations)) return stations;
            var entryPath = ReservationPath(entering, enteringTurn);
            var exitPath = ReservationPath(clearing, clearingTurn);
            stations = (float.PositiveInfinity, float.NegativeInfinity);
            foreach (var entry in entryPath)
                for (int i = exitPath.Length - 1; i >= 0; i--)
                    if (entry.box.Overlaps(exitPath[i].box))
                    {
                        stations.entry = Mathf.Min(stations.entry, entry.station);
                        stations.exit = Mathf.Max(stations.exit, exitPath[i].station);
                        break;
                    }
            if (cache) conflictStations.Add(key, stations);
            return stations;
        }

        (float station, Footprint box)[] ReservationPath(CityTrafficVehicle car, CityTrafficTurn turn)
        {
            bool cache = !car.StudyPassActive;
            if (cache && reservationPaths.TryGetValue(turn, out var path)) return path;
            int steps = Mathf.Max(1, Mathf.CeilToInt((turn.clear - turn.stop) / .5f));
            path = new (float, Footprint)[steps + 1];
            for (int i = 0; i <= steps; i++)
            {
                float station = Mathf.Lerp(turn.stop, turn.clear, (float)i / steps);
                // Padding covers interpolation between the sampled poses and the normal sweep margin.
                path[i] = (station, SampleFootprint(car, bodies[car], station, .36f));
            }
            if (cache) reservationPaths.Add(turn, path);
            return path;
        }

        internal bool ExitClear(CityTrafficVehicle vehicle, float junctionExit, float rearClear)
        {
            // Called immediately after the same vehicle's approach sweep.
            float distance = Mathf.Max(0, rearClear - junctionExit) + .45f;
            return ClearDistance(vehicle, junctionExit, distance, out _) >= distance - .001f;
        }

        internal bool PassageClear(CityTrafficVehicle vehicle, float clear, CityTrafficTurn turn = null)
        {
            float distance = Mathf.Max(.45f, clear - vehicle.Progress + .45f);
            bool signalized = turn != null && turn.signal && !string.IsNullOrEmpty(turn.signalStream);
            Footprint? outbound = signalized
                ? SampleFootprint(vehicle, bodies[vehicle], clear - (turn.clear - turn.end), 0)
                : null;
            if (outbound is Footprint exit)
            {
                var receiving = SampleFootprint(vehicle, bodies[vehicle], clear + .45f, .13f);
                foreach (var obstacle in obstacles)
                    if (obstacle.vehicle && exit.Follows(obstacle) && receiving.Overlaps(obstacle) &&
                        !obstacle.vehicle.HasRoomToClearExit(receiving.ForwardClearance(obstacle)))
                        return false;
            }
            var following = signalized || turn?.permitsFollowingInJunction == true ? turn : null;
            return ClearDistance(vehicle, vehicle.Progress, distance, out _, following, outbound) >= distance - .001f;
        }

        float ClearDistance(CityTrafficVehicle vehicle, float start, float length, out DistrictPedestrianFlow.Walker blocker,
            CityTrafficTurn following = null, Footprint? outbound = null)
        {
            using var marker = SweepMarker.Auto();
            blocker = null;
            LastBlocker = "none";
            if (obstacles.Count == 0) return length;
            var body = bodies[vehicle];
            vehicle.Sample(start, out var origin, out _, out _);
            // Path distance bounds the sweep's reach even on a bend.
            float radius = length + new Vector2(body.center.x, body.center.z - vehicle.rearAxleZ).magnitude +
                new Vector2(body.size.x * .5f + .13f, body.size.z * .5f + .13f).magnitude;
            nearby.Clear();
            foreach (var obstacle in obstacles)
            {
                if (!obstacle.Within(origin, radius)) continue;
                if (obstacle.vehicle)
                {
                    if (following != null && obstacle.vehicle.AdvancingThrough(following)) continue;
                    if (outbound.HasValue && obstacle.vehicle.CanClearSignalConflict(vehicle, following)) continue;
                    // Traffic already moving in the outbound lane sets a following gap.
                    // The regular sweep checks that gap even after the car commits.
                    if (outbound is Footprint exit && obstacle.vehicle.Speed > 1.25f && exit.Follows(obstacle)) continue;
                }
                nearby.Add(obstacle);
            }
            if (nearby.Count == 0) return length;

            const float spacing = .4f;
            int samples = Mathf.CeilToInt(length / spacing);
            // The margin keeps a car from closing in on a person (the rider or a pedestrian). Once someone is
            // already inside it without touching the car, each step may go ahead while the car's body stays off
            // them and either the overlap does not deepen or the body also keeps off their footprint.
            // Once clear of the margin, later intersections still block.
            openingGaps.Clear();
            for (int k = 0; k < nearby.Count; k++) openingGaps.Add(float.NaN);
            for (int i = 0; i <= samples; i++)
            {
                float distance = Mathf.Min(length, i * spacing);
                var moving = SampleFootprint(vehicle, body, start + distance, .13f);
                bool blocked = false;
                for (int k = 0; k < nearby.Count; k++)
                {
                    var obstacle = nearby[k];
                    bool overlaps = moving.Overlaps(obstacle);
                    if (obstacle.rider || obstacle.walker != null)
                    {
                        if (i == 0 || !float.IsNaN(openingGaps[k]))
                        {
                            var car = SampleFootprint(vehicle, body, start + distance, 0);
                            float gap = moving.Gap(obstacle);
                            bool passing = overlaps && !TouchesPerson(car, obstacle) && (i == 0
                                ? start == vehicle.Progress
                                : gap >= openingGaps[k] - .0001f || !car.Overlaps(obstacle));
                            openingGaps[k] = passing ? gap : float.NaN;
                        }
                        if (!float.IsNaN(openingGaps[k])) continue;
                    }
                    else if (obstacle.vehicle && (i == 0 || !float.IsNaN(openingGaps[k])))
                    {
                        // Two vehicles already inside each other's margin (a scooter that merged back onto
                        // a slowed lead, or a car nosed up to the one ahead) would otherwise block each
                        // other for good. The one that moves apart may go while the gap does not shrink.
                        var car = SampleFootprint(vehicle, body, start + distance, 0);
                        float gap = car.Gap(obstacle);
                        bool entangled = i == 0 ? start == vehicle.Progress && overlaps : gap >= openingGaps[k] - .0001f;
                        openingGaps[k] = entangled ? gap : float.NaN;
                        if (entangled) continue;
                    }
                    if (!overlaps) continue;
                    blocked = true;
                    if (LastBlocker == "none") LastBlocker = obstacle.rider ? "rider" : obstacle.walker != null ? "walker" : obstacle.vehicle ? obstacle.vehicle.name : "other";
                    blocker ??= obstacle.walker;
                    if (blocker != null) break;
                }
                if (blocked) return Mathf.Max(0, distance - spacing);
            }
            return length;
        }

        internal bool PedestrianPathClear(CityPedestrian actor, Vector3 from, Vector3 to)
        {
            CollectObstacles(null, actor);
            int samples = Mathf.Max(1, Mathf.CeilToInt(Vector3.Distance(from, to) / .4f));
            for (int i = 0; i <= samples; i++)
                if (Blocked(PedestrianBox(Vector3.Lerp(from, to, (float)i / samples)), obstacles)) return false;
            return true;
        }

        // Heading along the nearest face of a stopped vehicle beside the walker, leaning slightly away from it,
        // toward the side that still makes progress to the walker's goal.
        internal bool AlongStoppedVehicle(Vector3 position, Vector3 desired, out Vector3 heading)
        {
            heading = default;
            float best = .35f;
            var person = PedestrianBox(position);
            foreach (var vehicle in allVehicles)
            {
                if (!vehicle.isActiveAndEnabled || vehicle.Speed >= .45f ||
                    (vehicle.transform.position - position).sqrMagnitude > 8 * 8) continue;
                var pose = vehicle.transform;
                var body = bodies[vehicle];
                float gap = VehicleBox(body, pose.position, pose.rotation, 0).Gap(person);
                if (gap >= best) continue;
                var local = Quaternion.Inverse(pose.rotation) * (position - (pose.position + pose.rotation * body.center));
                bool alongSide = Mathf.Abs(local.x) - body.size.x * .5f > Mathf.Abs(local.z) - body.size.z * .5f;
                var normal = Vector3.ProjectOnPlane(alongSide ? pose.right * Mathf.Sign(local.x) : pose.forward * Mathf.Sign(local.z), Vector3.up).normalized;
                var tangent = Vector3.ProjectOnPlane(alongSide ? pose.forward : pose.right, Vector3.up).normalized;
                if (Vector3.Dot(tangent, desired) < 0) tangent = -tangent;
                heading = (tangent * .966f + normal * .259f).normalized;
                best = gap;
            }
            return best < .35f;
        }

        internal bool WalkerStepClear(Vector3 from, Vector3 next, Vector3 lookAhead)
        {
            const float anticipation = .42f;
            var origin = PedestrianBox(from);
            var foot = PedestrianBox(next);
            var projected = PedestrianBox(lookAhead);
            foreach (var vehicle in allVehicles)
            {
                if (!vehicle.isActiveAndEnabled || (vehicle.transform.position - from).sqrMagnitude > 12 * 12) continue;
                var pose = vehicle.transform;
                var body = bodies[vehicle];
                bool near = foot.Overlaps(VehicleBox(body, pose.position, pose.rotation, .05f));
                Forecast(vehicle, anticipation, out var forecast, out var rotation);
                bool risk = projected.Overlaps(VehicleBox(body, forecast, rotation, .08f));
                if (!near && !risk) continue;
                if (vehicle.Speed >= .45f) return false;
                var actual = VehicleBox(body, pose.position, pose.rotation, 0);
                float before = actual.Gap(origin), after = actual.Gap(foot);
                // Inside the buffer, a step may open the gap or walk along a stopped vehicle, never closer to it.
                if (after < before - .00001f || after < 0 && before >= 0 ||
                    risk && actual.Gap(projected) < after - .002f) return false;
            }
            var rider = session.Model;
            var heading = Quaternion.Euler(0, rider.yaw, 0);
            var riderBox = RiderBox();
            if (foot.Overlaps(riderBox) || projected.Overlaps(new Footprint(
                rider.position + heading * Vector3.forward * (rider.speed * anticipation), heading, new Vector2(.39f, .99f))))
            {
                if (rider.speed >= .45f) return false;
                // Beside a stopped rider, as beside a stopped vehicle: open the gap or walk along, never closer.
                float before = riderBox.Gap(origin), after = riderBox.Gap(foot);
                if (after < before - .00001f || after < 0 && before >= 0) return false;
            }
            if (cornerPedestrian && cornerPedestrian.isActiveAndEnabled &&
                foot.Overlaps(HazardBox(cornerPedestrian, cornerPedestrian.transform.position, cornerPedestrian.transform.rotation))) return false;
            return !hazards || !hazards.Available || HazardActorsClear();

            bool HazardActorsClear()
            {
                foreach (var site in hazards.sites)
                    if (site.actor.isActiveAndEnabled &&
                        foot.Overlaps(HazardBox(site.actor, site.actor.transform.position, site.actor.transform.rotation))) return false;
                return true;
            }
        }

        internal bool ClearsStoppedVehicle(Vector3 point, CityTrafficVehicle vehicle)
        {
            if (!vehicle || !vehicle.isActiveAndEnabled) return true;
            var walker = PedestrianBox(point);
            var body = bodies[vehicle];
            if (vehicle.curbMerge != null && !vehicle.curbMerge.Joined)
                return !walker.Overlaps(VehicleBox(body, vehicle.transform.position, vehicle.transform.rotation, .22f));
            for (float d = 0; d <= 3.2f; d += .4f)
            {
                vehicle.Sample(vehicle.Progress + d, out var axle, out float yaw, out _);
                var rotation = Quaternion.Euler(0, yaw, 0);
                if (walker.Overlaps(VehicleBox(body, axle - rotation * Vector3.forward * vehicle.rearAxleZ, rotation, .22f)))
                    return false;
            }
            return true;
        }

        internal bool HazardPedestriansClear(Vector3[] path, Vector3 offset, float padding, float seconds)
            => !walking || walking.ClearOfPedestrians(path, offset, padding, seconds);

        internal bool HazardStepClear(RideHazardActor actor, Vector3 point, Quaternion heading)
        {
            CollectObstacles(null, null, actor, includeRider: false);
            return !Blocked(HazardBox(actor, point, heading), obstacles);
        }

        internal bool HazardEntryClear(RideHazardActor actor, Vector3[] path, Vector3 offset, float distance, Vector3 player, Vector3 conflict)
        {
            CollectObstacles(null, null, actor, includeRider: false);
            var direction = (conflict - player).normalized;
            var heading = Quaternion.LookRotation(direction);
            float lead = Vector3.Distance(player, conflict);
            for (float station = 0; station <= lead; station += .75f)
                if (Blocked(new Footprint(player + direction * station, heading, new Vector2(.44f, .88f)), obstacles))
                    return false;
            for (int i = 1; i < path.Length && distance > 0; i++)
            {
                Vector3 delta = path[i] - path[i - 1];
                float travel = Mathf.Min(distance, delta.magnitude);
                int samples = Mathf.Max(1, Mathf.CeilToInt(travel / .32f));
                heading = Quaternion.LookRotation(Vector3.ProjectOnPlane(delta, Vector3.up).normalized);
                for (int step = 0; step <= samples; step++)
                    if (Blocked(HazardBox(actor, path[i - 1] + offset + delta.normalized * (travel * step / samples), heading), obstacles))
                        return false;
                distance -= travel;
            }
            return true;
        }

        internal bool HazardTouchesRider(RideHazardActor actor) =>
            HazardBox(actor, actor.transform.position, actor.transform.rotation).Overlaps(RiderBox());

        internal bool CornerTrafficClear(NavigationLine path, float speed, float crossingEnd, float start = 0)
        {
            float endTime = CrossingTime(path.Length);
            foreach (var vehicle in allVehicles)
            {
                if (!vehicle || !vehicle.isActiveAndEnabled) continue;
                var body = bodies[vehicle];
                var pose = vehicle.transform;
                var parking = vehicle.curbMerge;
                bool parked = parking != null && !parking.Joined && vehicle.Speed < .02f;
                float cap = Mathf.Max(vehicle.Speed, vehicle.cruiseKph / 3.6f);
                float reach = parked ? 0 : TravelDistance(vehicle.Speed, vehicle.acceleration, cap, endTime + .38f);
                float padding = body.size.magnitude + Mathf.Abs(vehicle.rearAxleZ) + 1;
                if ((path.At(path.Nearest(pose.position, start)) - pose.position).sqrMagnitude > (reach + padding) * (reach + padding)) continue;

                int samples = Mathf.Max(1, Mathf.CeilToInt((path.Length - start) / .44f));
                for (int i = 0; i <= samples; i++)
                {
                    float at = Mathf.Lerp(start, path.Length, (float)i / samples);
                    var point = path.At(at);
                    var person = PedestrianBox(point);
                    float time = CrossingTime(at);
                    if (parked || parking != null && !parking.Joined)
                    {
                        if (parked && person.Overlaps(VehicleBox(body, pose.position, pose.rotation, .34f))) return false;
                        if (parked) continue;
                        Forecast(vehicle, time, out var future, out var direction);
                        if (person.Overlaps(VehicleBox(body, future, direction, .55f))) return false;
                        continue;
                    }
                    // Give stopped cars room to restart, and moving cars room to brake or accelerate.
                    // Test their swept path during the interval the pedestrian can reach this point.
                    float earliest = Mathf.Max(0, time - .38f);
                    float brake = Mathf.Max(2, vehicle.braking);
                    float brakingTime = Mathf.Min(earliest, vehicle.Speed / brake);
                    float first = (vehicle.Speed - .5f * brake * brakingTime) * brakingTime;
                    float last = TravelDistance(vehicle.Speed, vehicle.acceleration, cap, time + .38f);
                    if ((pose.position - point).sqrMagnitude > (last + padding) * (last + padding)) continue;
                    int poses = Mathf.Max(1, Mathf.CeilToInt((last - first) / .48f));
                    for (int j = 0; j <= poses; j++)
                    {
                        float station = vehicle.Progress + Mathf.Lerp(first, last, (float)j / poses);
                        if (person.Overlaps(SampleFootprint(vehicle, body, station, .34f))) return false;
                    }
                }
            }
            return true;

            float CrossingTime(float at) => (Mathf.Min(at, crossingEnd) - Mathf.Min(start, crossingEnd)) / speed +
                (Mathf.Max(0, at - crossingEnd) - Mathf.Max(0, start - crossingEnd)) / 1.35f;

            static float TravelDistance(float speed, float acceleration, float cap, float time)
            {
                float ramp = Mathf.Min(time, (cap - speed) / Mathf.Max(.01f, acceleration));
                return speed * ramp + .5f * acceleration * ramp * ramp + cap * (time - ramp);
            }
        }

        internal bool CornerRefugeClear(Vector3 point)
        {
            // A landing must clear both traffic directions and turning paths, even when empty.
            vehicleCorridors ??= BuildVehicleCorridors();
            if (!vehicleCorridors.TryGetValue(CorridorCell(point.x, point.z), out var segments)) return true;
            Vector2 centre = new(point.x, point.z);
            foreach (var (start, end, clearance) in segments)
            {
                var edge = end - start;
                float t = Mathf.Clamp01(Vector2.Dot(centre - start, edge) / Mathf.Max(.00001f, edge.sqrMagnitude));
                if ((centre - start - edge * t).sqrMagnitude < clearance * clearance) return false;
            }
            return true;
        }

        Dictionary<Vector2Int, List<(Vector2, Vector2, float)>> BuildVehicleCorridors()
        {
            var index = new Dictionary<Vector2Int, List<(Vector2, Vector2, float)>>();
            foreach (var vehicle in allVehicles)
            {
                float clearance = bodies[vehicle].size.x * .5f + PedestrianRadius + .26f;
                var path = vehicle.pathPoints;
                for (int i = 1; i < path.Length; i++)
                {
                    Vector2 a = new(path[i - 1].x, path[i - 1].z), b = new(path[i].x, path[i].z);
                    var lo = CorridorCell(Mathf.Min(a.x, b.x) - clearance, Mathf.Min(a.y, b.y) - clearance);
                    var hi = CorridorCell(Mathf.Max(a.x, b.x) + clearance, Mathf.Max(a.y, b.y) + clearance);
                    for (int x = lo.x; x <= hi.x; x++)
                        for (int z = lo.y; z <= hi.y; z++)
                        {
                            var cell = new Vector2Int(x, z);
                            if (!index.TryGetValue(cell, out var segments)) index[cell] = segments = new();
                            segments.Add((a, b, clearance));
                        }
                }
            }
            return index;
        }

        static Vector2Int CorridorCell(float x, float z) => new(Mathf.FloorToInt(x / 5), Mathf.FloorToInt(z / 5));

        internal bool CornerStepClear(RideHazardActor actor, Vector3 from, Vector3 to, bool recovering)
        {
            CollectObstacles(null, null, actor, includeRider: recovering);
            return CanStep(from, to);
        }

        internal Vector3[] CornerEscape(RideHazardActor actor, Vector3 from, Func<Vector3, bool> refuge)
        {
            CollectObstacles(null, null, actor);
            var map = walking.map;
            var start = map.Cell(from);
            return map.Refuge(from, point =>
            {
                if (map.Cell(point) == start) point = from;
                return (point - from).sqrMagnitude < 64 && refuge(point) && !Blocked(PedestrianBox(point), obstacles);
            }, CanStep, 2600);
        }

        bool CanStep(Vector3 from, Vector3 to)
        {
            var before = PedestrianBox(from);
            var after = PedestrianBox(to);
            foreach (var obstacle in obstacles)
                if (after.Overlaps(obstacle) && (!before.Overlaps(obstacle) || after.Gap(obstacle) <= before.Gap(obstacle) + .0001f))
                    return false;
            return true;
        }

        internal bool CurbMergeClear(CityTrafficVehicle vehicle, Vector3 point, Quaternion rotation, bool allowRider)
        {
            CollectObstacles(vehicle, null, includeRider: !allowRider);
            return !Blocked(VehicleBox(bodies[vehicle], point, rotation, .02f), obstacles);
        }

        internal bool CurbMergeTrafficClear(CityTrafficVehicle vehicle, float acceleration, float speedCap)
        {
            var site = vehicle.curbMerge;
            var model = bodies[vehicle];
            float station = site.Station, speed = vehicle.Speed;
            // Match the first seconds of the maneuver against approaching and following traffic.
            for (int i = 1; i <= 24 && station < site.Length; i++)
            {
                const float step = .2f;
                speed = Mathf.MoveTowards(speed, speedCap, acceleration * step);
                station = Mathf.Min(site.Length, station + speed * step);
                site.Pose(station, out var point, out var heading);
                var projected = VehicleBox(model, point, heading, .13f);
                foreach (var other in allVehicles)
                {
                    if (other == vehicle || !other.isActiveAndEnabled ||
                        (other.transform.position - point).sqrMagnitude > 45 * 45) continue;
                    Forecast(other, i * step, out var future, out var direction);
                    if (projected.Overlaps(VehicleBox(bodies[other], future, direction, .15f))) return false;
                }
            }
            return true;
        }

        static void Forecast(CityTrafficVehicle vehicle, float seconds, out Vector3 point, out Quaternion rotation)
        {
            if (vehicle.curbMerge is RideCurbMergeSite site && !site.Joined)
            {
                if (vehicle.Speed > .02f) site.Pose(site.Station + vehicle.Speed * seconds, out point, out rotation);
                else (point, rotation) = (vehicle.transform.position, vehicle.transform.rotation);
                return;
            }
            vehicle.Sample(vehicle.Progress + vehicle.Speed * seconds, out var axle, out float yaw, out _);
            rotation = Quaternion.Euler(0, yaw, 0);
            point = axle - rotation * Vector3.forward * vehicle.rearAxleZ;
        }

        internal bool CurbMergeRiderOverlap(CityTrafficVehicle vehicle, Vector3 vehiclePoint, Quaternion rotation,
            Vector3 rider, bool useClearance = false)
            => VehicleBox(bodies[vehicle], vehiclePoint, rotation, useClearance ? .13f : 0)
                .DistanceTo(new Vector2(rider.x, rider.z)) < RideTestSession.VehicleCollisionRadius;

        internal bool CurbMergeConflict(CityTrafficVehicle vehicle, Vector3 vehiclePoint, Quaternion rotation,
            Vector3 rider, Vector3 approach, bool heavy)
        {
            var corridor = new Footprint(rider, Quaternion.LookRotation(approach),
                new Vector2(heavy ? .54f : .69f, .99f), rider: true);
            return VehicleBox(bodies[vehicle], vehiclePoint, rotation, heavy ? .10f : 0).Overlaps(corridor);
        }

        // Whether the vehicle body touches a person: a pedestrian's body, or the rider's contact sphere.
        static bool TouchesPerson(Footprint vehicle, Footprint person) =>
            vehicle.DistanceTo(person.Centre) < (person.rider ? RideTestSession.VehicleCollisionRadius : PedestrianRadius);

        Footprint RiderBox()
        {
            var player = session.Model;
            return new Footprint(player.position, Quaternion.Euler(0, player.yaw, 0), new Vector2(.39f, .99f), rider: true);
        }

        // ---- Per-step obstacle snapshot ----
        // Every vehicle queries the obstacle list each fixed step; rebuilding it read
        // ~100 transforms per query (O(N²) engine calls, ~20 ms/frame in the 12/12
        // profile). In FixedUpdate the rider (-50), hazards (-25) and pedestrian flow
        // (-10) all move before the vehicles (0), so during the vehicle phase only
        // vehicles move. The snapshot is built by the first vehicle of each step and
        // each vehicle refreshes its own entry when it moves, so queries see exactly
        // what a fresh rebuild would.
        Footprint[] snapshotVehicles;
        bool[] snapshotLive;
        Dictionary<CityTrafficVehicle, int> vehicleSlots;
        readonly List<Footprint> snapshotPeople = new();
        readonly List<Footprint> snapshotLate = new();
        Footprint snapshotRider;
        double snapshotStep = -1;

        bool SnapshotValid => Time.inFixedTimeStep && snapshotStep == Time.fixedTimeAsDouble;

        internal void BeginVehicleStep()
        {
            if (!Time.inFixedTimeStep || SnapshotValid) return;
            if (vehicleSlots == null)
            {
                vehicleSlots = new Dictionary<CityTrafficVehicle, int>(allVehicles.Length);
                for (int i = 0; i < allVehicles.Length; i++) vehicleSlots[allVehicles[i]] = i;
                snapshotVehicles = new Footprint[allVehicles.Length];
                snapshotLive = new bool[allVehicles.Length];
            }
            for (int i = 0; i < allVehicles.Length; i++) StoreVehicle(i);
            snapshotPeople.Clear();
            snapshotLate.Clear();
            foreach (var actor in pedestrians)
                if (actor.isActiveAndEnabled) snapshotPeople.Add(PedestrianBox(actor.transform.position));
            if (walking)
                foreach (var walker in walking.walkers)
                    if (walker.body && walker.body.gameObject.activeInHierarchy) snapshotPeople.Add(PedestrianBox(walker.body.position, walker));
            if (hazards && hazards.Available)
                foreach (var site in hazards.sites)
                    if (site.actor.isActiveAndEnabled)
                        snapshotPeople.Add(HazardBox(site.actor, site.actor.transform.position, site.actor.transform.rotation));
            snapshotRider = RiderBox();
            if (cornerPedestrian && cornerPedestrian.isActiveAndEnabled)
                snapshotLate.Add(HazardBox(cornerPedestrian, cornerPedestrian.transform.position, cornerPedestrian.transform.rotation));
            snapshotStep = Time.fixedTimeAsDouble;
        }

        internal void VehicleMoved(CityTrafficVehicle vehicle)
        {
            if (SnapshotValid && vehicleSlots.TryGetValue(vehicle, out int slot)) StoreVehicle(slot);
        }

        void StoreVehicle(int slot)
        {
            var vehicle = allVehicles[slot];
            snapshotLive[slot] = vehicle && vehicle.isActiveAndEnabled;
            if (!snapshotLive[slot]) return;
            var pose = vehicle.transform;
            snapshotVehicles[slot] = VehicleBox(bodies[vehicle], pose.position, pose.rotation, 0, vehicle);
        }

        void CollectObstacles(CityTrafficVehicle exceptVehicle, CityPedestrian exceptActor,
            RideHazardActor exceptHazard = null, bool includeRider = true)
        {
            using var marker = CollectMarker.Auto();
            obstacles.Clear();
            if (exceptActor == null && exceptHazard == null && SnapshotValid)
            {
                // Same entries, in the same order, as the rebuild below.
                for (int i = 0; i < snapshotVehicles.Length; i++)
                    if (snapshotLive[i] && allVehicles[i] != exceptVehicle) obstacles.Add(snapshotVehicles[i]);
                obstacles.AddRange(snapshotPeople);
                if (includeRider) obstacles.Add(snapshotRider);
                obstacles.AddRange(snapshotLate);
                return;
            }
            foreach (var vehicle in allVehicles)
            {
                if (vehicle == exceptVehicle || !vehicle.isActiveAndEnabled) continue;
                var pose = vehicle.transform;
                obstacles.Add(VehicleBox(bodies[vehicle], pose.position, pose.rotation, 0, vehicle));
            }
            foreach (var actor in pedestrians)
                if (actor != exceptActor && actor.isActiveAndEnabled) obstacles.Add(PedestrianBox(actor.transform.position));
            if (walking)
                foreach (var walker in walking.walkers)
                    if (walker.body && walker.body.gameObject.activeInHierarchy) obstacles.Add(PedestrianBox(walker.body.position, walker));
            if (hazards && hazards.Available)
                foreach (var site in hazards.sites)
                {
                    var actor = site.actor;
                    if (actor == exceptHazard || !actor.isActiveAndEnabled) continue;
                    var pose = actor.transform;
                    obstacles.Add(HazardBox(actor, pose.position, pose.rotation));
                }
            if (includeRider) obstacles.Add(RiderBox());
            if (cornerPedestrian && cornerPedestrian != exceptHazard && cornerPedestrian.isActiveAndEnabled)
                obstacles.Add(HazardBox(cornerPedestrian, cornerPedestrian.transform.position, cornerPedestrian.transform.rotation));
        }

        static Footprint HazardBox(RideHazardActor actor, Vector3 position, Quaternion rotation) =>
            actor.body is BoxCollider box ? VehicleBox(box, position, rotation, 0)
                : PedestrianBox(position);

        static Footprint VehicleBox(BoxCollider body, Vector3 position, Quaternion rotation, float margin, CityTrafficVehicle vehicle = null) =>
            new(position + rotation * body.center, rotation, new Vector2(body.size.x * .5f + margin, body.size.z * .5f + margin), vehicle);

        static Footprint SampleFootprint(CityTrafficVehicle vehicle, BoxCollider body, float station, float margin)
        {
            vehicle.Sample(station, out var axle, out float yaw, out _);
            var rotation = Quaternion.Euler(0, yaw, 0);
            return VehicleBox(body, axle - rotation * Vector3.forward * vehicle.rearAxleZ, rotation, margin);
        }

        const float PedestrianRadius = .26f;

        static Footprint PedestrianBox(Vector3 position, DistrictPedestrianFlow.Walker walker = null) =>
            new(position, Quaternion.identity, new Vector2(PedestrianRadius, PedestrianRadius), walker: walker);

        static bool Blocked(Footprint candidate, List<Footprint> obstacles)
        {
            foreach (var other in obstacles)
                if (candidate.Overlaps(other)) return true;
            return false;
        }

        readonly struct Footprint
        {
            public readonly CityTrafficVehicle vehicle;
            public readonly DistrictPedestrianFlow.Walker walker;
            public readonly bool rider;
            readonly Vector2 centre, right, forward, half;
            readonly float radius;

            public Footprint(Vector3 centre, Quaternion direction, Vector2 half, CityTrafficVehicle vehicle = null,
                DistrictPedestrianFlow.Walker walker = null, bool rider = false)
            {
                this.vehicle = vehicle;
                this.walker = walker;
                this.rider = rider;
                this.centre = Flat(centre);
                right = Flat(direction * Vector3.right);
                forward = Flat(direction * Vector3.forward);
                this.half = half;
                radius = half.magnitude;
            }

            public Vector2 Centre => centre;

            // Distance from a point to this box; zero inside it.
            public float DistanceTo(Vector2 point)
            {
                var delta = point - centre;
                float x = Mathf.Max(0, Mathf.Abs(Vector2.Dot(delta, right)) - half.x);
                float y = Mathf.Max(0, Mathf.Abs(Vector2.Dot(delta, forward)) - half.y);
                return Mathf.Sqrt(x * x + y * y);
            }

            public float Gap(Footprint other)
            {
                var delta = other.centre - centre;
                return Mathf.Max(Mathf.Max(Gap(right, delta, other), Gap(forward, delta, other)),
                    Mathf.Max(Gap(other.right, delta, other), Gap(other.forward, delta, other)));
            }

            public bool Follows(Footprint other)
            {
                var delta = other.centre - centre;
                return Vector2.Dot(forward, other.forward) > .95f && Vector2.Dot(delta, forward) >= 0 &&
                    Mathf.Abs(Vector2.Dot(delta, right)) < Mathf.Max(half.x, other.half.x) + .24f;
            }

            public float ForwardClearance(Footprint other)
                => Mathf.Max(0, half.y + other.Extent(forward) - Vector2.Dot(other.centre - centre, forward));

            float Gap(Vector2 axis, Vector2 delta, Footprint other) =>
                Mathf.Abs(Vector2.Dot(delta, axis)) - Extent(axis) - other.Extent(axis);

            public bool Within(Vector3 point, float reach)
            {
                reach += radius;
                return (Flat(point) - centre).sqrMagnitude <= reach * reach;
            }

            public bool Overlaps(Footprint other)
            {
                var delta = other.centre - centre;
                float reach = radius + other.radius;
                return delta.sqrMagnitude <= reach * reach &&
                    !Separated(right, delta, other) && !Separated(forward, delta, other) &&
                    !Separated(other.right, delta, other) && !Separated(other.forward, delta, other);
            }

            bool Separated(Vector2 axis, Vector2 delta, Footprint other) =>
                Mathf.Abs(Vector2.Dot(delta, axis)) > Extent(axis) + other.Extent(axis);

            float Extent(Vector2 axis) => Mathf.Abs(Vector2.Dot(right, axis)) * half.x +
                Mathf.Abs(Vector2.Dot(forward, axis)) * half.y;

            static Vector2 Flat(Vector3 p) => new(p.x, p.z);
        }
    }
}
