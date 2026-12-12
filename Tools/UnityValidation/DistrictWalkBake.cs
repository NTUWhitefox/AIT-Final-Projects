using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AIT.Riding;
using AIT.Riding.Authoring;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

internal static class DistrictWalkBake
{
    const int Population = 38;

    internal static void Build(Transform parent, RideTestSession session, DistrictTrafficFlow traffic,
        DistrictGeometry layout, DistrictWalkMap map, IReadOnlyList<DistrictPlacedObstacle> obstacles,
        Dictionary<string, List<string>> parking, long sourceTicks, DistrictSignalLayout[] signals)
    {
        if (traffic)
            foreach (var parkedVehicle in traffic.curbVehicles)
            {
                var box = parkedVehicle.GetComponent<BoxCollider>();
                var bounds = new Bounds(box.center, box.size);
                var point = parkedVehicle.transform.position;
                var rotation = parkedVehicle.transform.rotation;
                float range = bounds.center.magnitude + bounds.extents.magnitude + DistrictWalkMap.Radius;
                var a = map.Cell(point - Vector3.one * range);
                var b = map.Cell(point + Vector3.one * range);
                for (int z = Mathf.Max(0, a.y); z <= Mathf.Min(map.depth - 1, b.y); z++)
                    for (int x = Mathf.Max(0, a.x); x <= Mathf.Min(map.width - 1, b.x); x++)
                        if (InsideParking(map.Point(x, z), point, rotation, bounds)) map.cells[z * map.width + x] = 0;
            }
        ApplyControlledCrossings(map, layout, signals);
        var parked = obstacles.Where(obstacle => obstacle.parked).ToArray();
        map.sourceWriteUtcTicks = sourceTicks;
        map.parkingChecks = parked.Select(car => CheckPlacement(car, map, layout, obstacles, parking)).ToArray();
        var saved = AssetDatabase.LoadAssetAtPath<DistrictWalkMap>(DistrictWalkMap.BakedAsset);
        if (saved)
        {
            EditorUtility.CopySerialized(map, saved);
            EditorUtility.SetDirty(saved);
            Object.DestroyImmediate(map);
            map = saved;
        }
        else AssetDatabase.CreateAsset(map, DistrictWalkMap.BakedAsset);

        var flow = new GameObject("District pedestrians").AddComponent<DistrictPedestrianFlow>();
        flow.transform.SetParent(parent, false);
        flow.session = session;
        flow.traffic = traffic;
        flow.map = map;
        if (traffic) traffic.walking = flow;
        var random = new System.Random(91653);
        var anchors = Anchors(layout, map).OrderBy(_ => random.Next()).ToArray();
        Vector3 rider = session.vehicleRoot.position;
        var riderForward = session.vehicleRoot.forward;
        var riderRight = session.vehicleRoot.right;
        var opening = anchors.Where(anchor => Vector3.Dot(anchor - rider, riderForward) is > 14 and < 105 &&
            Mathf.Abs(Vector3.Dot(anchor - rider, riderRight)) < 12)
            .OrderBy(anchor => (anchor - rider).sqrMagnitude);
        var actors = new List<DistrictPedestrianFlow.Walker>();
        var homeCounts = new Dictionary<Vector2Int, int>();
        var routeCounts = new Dictionary<Vector2Int, int>();
        foreach (var start in opening.Take(3).Concat(anchors))
        {
            if (actors.Count == Population) break;
            var district = Area(start, 38);
            if (homeCounts.GetValueOrDefault(district) >= 2 ||
                actors.Any(actor => (actor.route[0] - start).sqrMagnitude < 14 * 14)) continue;
            var route = Loop(map, start, anchors, random, routeCounts);
            if (route == null) continue;
            homeCounts[district] = homeCounts.GetValueOrDefault(district) + 1;
            foreach (var area in RouteAreas(route))
                routeCounts[area] = routeCounts.GetValueOrDefault(area) + 1;
            var body = new GameObject($"行人 {actors.Count + 1:00}").AddComponent<CapsuleCollider>().transform;
            body.SetParent(flow.transform, false);
            body.SetPositionAndRotation(start, Quaternion.LookRotation(Vector3.ProjectOnPlane(route[1] - start, Vector3.up)));
            var visual = new GameObject("Walking visual").transform;
            visual.SetParent(body, false);
            actors.Add(new DistrictPedestrianFlow.Walker
            {
                body = body, visual = visual,
                speed = 1.02f + .39f * (float)random.NextDouble(), route = route
            });
        }
        flow.walkers = actors.ToArray();
        var appearances = DistrictPedestrianLooks.Apply(flow.walkers);
        if (traffic && flow.walkers.Length > 0) BuildCornerCrossings(flow, traffic, layout, obstacles, signals);
        var summary = new List<string>
        {
            $"Walk surface {map.width} × {map.depth}; {map.cells.Count(cell => cell != 0)} accessible samples at {DistrictWalkMap.CellSize:F2} m.",
            $"{parked.Length} parked placements adopted; {obstacles.Count} solid footprints; {actors.Count} walkers.",
            $"{map.crossings.Select(crossing => crossing.mark).Distinct().Count()} signalized crosswalks, {map.crossings.Length} directed walk links.",
        };
        summary.AddRange(actors.Select(actor => $"{actor.body.name}: {Length(actor.route):F1} m from {actor.route[0]:F2}"));
        summary.AddRange(appearances);
        summary.AddRange(map.parkingChecks.Where(check => check.overlaps.Length > 0)
            .Select(check => $"重疊 {check.id} / {string.Join(", ", check.overlaps)}"));
        File.WriteAllLines("Personal/DistrictAuthoring/pedestrian-build.txt", summary);
    }

    internal static bool HasWalkPastParking(DistrictWalkMap map, Vector3 position, Quaternion rotation, Bounds bounds)
    {
        var forward = rotation * Vector3.forward;
        var right = rotation * Vector3.right;
        var centre = position + rotation * bounds.center;
        centre.y = position.y;
        float along = bounds.extents.z + .90f;
        foreach (float offset in new[] { .63f, -.63f, 1.12f, -1.12f, -1.65f })
        {
            var side = centre + right * (Mathf.Sign(offset) * bounds.extents.x + offset);
            if (!map.Nearest(side - forward * along, .50f, out var a) ||
                !map.Nearest(side + forward * along, .50f, out var b) ||
                InsideParking(a, position, rotation, bounds) || InsideParking(b, position, rotation, bounds)) continue;
            if (map.Route(a, b, 500, point => (point - centre).sqrMagnitude < 25 &&
                !InsideParking(point, position, rotation, bounds), allowCrossings: false) is { Length: > 1 }) return true;
        }
        return false;
    }

    static bool InsideParking(Vector3 point, Vector3 position, Quaternion rotation, Bounds bounds)
    {
        var local = Quaternion.Inverse(rotation) * (point - position) - bounds.center;
        return Mathf.Abs(local.x) < bounds.extents.x + DistrictWalkMap.Radius &&
            Mathf.Abs(local.z) < bounds.extents.z + DistrictWalkMap.Radius;
    }

    static void BuildCornerCrossings(DistrictPedestrianFlow flow, DistrictTrafficFlow traffic,
        DistrictGeometry layout, IReadOnlyList<DistrictPlacedObstacle> obstacles, DistrictSignalLayout[] signals)
    {
        var sites = new List<RideHazardSite>();
        var map = flow.map;
        int corners = 0, refuge = 0, walkable = 0, screened = 0;
        int group = 0;
        var controlled = signals.SelectMany(signal => signal.footprints).Select(footprint => footprint.id).ToHashSet();
        var arms = layout.roads.SelectMany(road => new[] { (node: road.street.start, road, start: true), (node: road.street.end, road, start: false) })
            .ToLookup(arm => arm.node);
        foreach (var junction in arms.Where(group => group.Count() >= 3 && !controlled.Contains(group.Key)))
        {
            foreach (var entry in junction)
            {
                if (entry.road.street.LaneCount > 2) continue;
                var entrySection = entry.road.curve.AtDistance(entry.start ? 0 : entry.road.curve.Length);
                var centre = DistrictGeometry.World(entrySection.point);
                var forward = DistrictGeometry.World(entrySection.forward * (entry.start ? -1 : 1));
                var right = CityRoadNetwork.Right(forward);
                float lane = entry.road.street.Shared ? entrySection.width * .22f : entry.road.street.LaneWidth(entrySection.width) * .5f;
                if (entry.road.street.surfaceMarks.Any(mark => (mark.kind is DistrictMarkKind.Crosswalk or DistrictMarkKind.StopLine) &&
                    Mathf.Abs(mark.station - entrySection.distance) < 10)) continue;
                var area = new Rect(new Vector2(centre.x, centre.z) - Vector2.one * 28, Vector2.one * 56);
                var nearby = obstacles.Where(item => item.bounds.Overlaps(area) && !item.parked).ToArray();
                foreach (var side in junction.Where(arm => arm.road != entry.road))
                {
                    var spurStart = side.road.curve.AtDistance(side.start ? 0 : side.road.curve.Length);
                    var outward = DistrictGeometry.World(spurStart.forward * (side.start ? 1 : -1));
                    float sideOfRoad = Vector3.Dot(outward, right);
                    if (Mathf.Abs(sideOfRoad) < .55f || Mathf.Abs(Vector3.Dot(outward, forward)) > .77f) continue;
                    if (side.road.street.surfaceMarks.Any(mark => mark.kind == DistrictMarkKind.Crosswalk &&
                        Mathf.Abs(mark.station - spurStart.distance) < 10)) continue;
                    corners++;
                    group++;
                    float edge = entrySection.width * .5f;
                    var exitDirection = right * -Mathf.Sign(sideOfRoad);
                    var offsets = new[] { -2f, 1f, 3.8f, 6f };
                    foreach (float offset in offsets)
                    {
                        if (!map.Nearest(centre + exitDirection * (edge + .27f) + forward * offset, 1.40f, out var destination,
                            DistrictWalkMap.Roadside) || Vector3.Dot(destination - centre, exitDirection) < edge - .65f) continue;
                        refuge++;
                        foreach (float depth in new[] { 5f, 7f, 9.2f, 11.5f })
                        {
                            var section = side.road.curve.AtDistance(spurStart.distance + depth * (side.start ? 1 : -1));
                            var start = AtGround(DistrictGeometry.World(section.At(Vector2.Dot(section.Right,
                                new Vector2(forward.x, forward.z)) < 0 ? 1.05f : -1.05f)));
                            if (!map.CanWalk(start, destination)) continue;
                            walkable++;
                            float fraction = (lane - Vector3.Dot(start - centre, right)) / Vector3.Dot(destination - start, right);
                            var hit = AtGround(Vector3.Lerp(start, destination, fraction));
                            if (fraction is <= 0 or >= 1 || Mathf.Abs(Vector3.Dot(hit - centre, forward)) > 6 ||
                                !nearby.Any(item => Hidden(item, hit - forward * 14, start) || Hidden(item, hit - forward * 20, start))) continue;
                            screened++;
                            sites.Add(new RideHazardSite { id = $"{junction.Key}-{entry.road.street.id}-{side.road.street.id}-{depth:F0}-{offset:F0}",
                                kind = RideHazardKind.PedestrianCrossing, approach = forward, conflict = hit, speed = 3.05f,
                                roadsideGroup = group, occluderEdges = Occluders(nearby, start, hit, forward),
                                path = new[] { start, hit, destination } });
                        }
                    }
                }
            }
        }
        foreach (var road in layout.roads)
        {
            if (road.street.LaneCount > 2) continue;
            float last = road.sections[^1].distance - 2.5f;
            for (float station = road.sections[0].distance + 2.5f; station <= last; station += 3f)
            {
                var section = road.curve.AtDistance(station);
                if (section.width is < 4.3f or > 11.5f || road.street.surfaceMarks.Any(mark =>
                    (mark.kind is DistrictMarkKind.Crosswalk or DistrictMarkKind.StopLine) && Mathf.Abs(mark.station - station) < 9)) continue;
                var centre = DistrictGeometry.World(section.point);
                var area = new Rect(new Vector2(centre.x, centre.z) - Vector2.one * 30, Vector2.one * 60);
                var nearby = obstacles.Where(item => item.bounds.Overlaps(area)).ToArray();
                for (int sign = -1; sign <= 1; sign += 2)
                {
                    var forward = DistrictGeometry.World(section.forward * sign);
                    var right = CityRoadNetwork.Right(forward);
                    float lane = road.street.Shared ? section.width * .22f : road.street.LaneWidth(section.width) * .5f;
                    var conflict = centre + right * lane;
                    float edge = section.width * .5f;
                    Vector3 end = AtGround(centre + right * (edge + .48f) + forward * 1.5f);
                    if (map.Surface(end) == 0) continue;
                    foreach (float skew in new[] { -2.5f, -4f, .75f, 2.5f })
                    {
                        Vector3 start = AtGround(centre - right * (edge + 1.15f) + forward * skew);
                        if (!map.CanWalk(start, end) || !nearby.Any(item => !item.parked && Hidden(item, conflict - forward * 13, start))) continue;
                        if (sites.Any(site => site.id.StartsWith(road.street.id + "-") && (site.conflict - conflict).sqrMagnitude < 36 &&
                            Vector3.Dot(site.approach, forward) > .9f)) break;
                        var axis = end - start;
                        float fraction = Vector3.Dot(conflict - start, right) / Vector3.Dot(axis, right);
                        Vector3 hit = AtGround(start + axis * fraction);
                        var destination = AtGround(end + forward * 3.6f);
                        var path = map.CanWalk(end, destination) ? new[] { start, hit, end, destination } : new[] { start, hit, end };
                        sites.Add(new RideHazardSite { id = $"{road.street.id}-{sign}-{station:F0}", kind = RideHazardKind.PedestrianCrossing,
                            approach = forward, conflict = hit, speed = 2.85f, roadsideGroup = ++group,
                            occluderEdges = Occluders(nearby, start, hit, forward), path = path });
                        break;
                    }
                }
            }
        }
        traffic.cornerCrossings = sites.ToArray();
        if (sites.Count > 0)
        {
            var visual = flow.walkers[0];
            var actor = Object.Instantiate(visual.body.gameObject, traffic.transform).AddComponent<RideHazardActor>();
            actor.name = "轉角穿越行人";
            actor.body = actor.GetComponent<CapsuleCollider>();
            actor.animationPlayer = actor.GetComponentInChildren<Animation>();
            actor.idle = visual.idle;
            actor.stride = visual.walk;
            actor.wheels = Array.Empty<Transform>();
            actor.turnLamps = Array.Empty<Renderer>();
            actor.gameObject.SetActive(false);
            traffic.cornerPedestrian = actor;
        }
        File.WriteAllLines("Personal/DistrictAuthoring/corner-crossings.txt", new[] { $"{sites.Count} corner crossing paths.",
            $"Approaches {corners}, refuge checks {refuge}, walkable routes {walkable}, screened {screened}." }
            .Concat(sites.Select(site => $"{site.id} · {site.conflict:F2}")));

        Vector3 AtGround(Vector3 point)
        {
            point.y = DistrictWalkMap.Height(map.Surface(point));
            return point;
        }

        static Vector3[] Occluders(IEnumerable<DistrictPlacedObstacle> items, Vector3 start, Vector3 hit, Vector3 forward)
        {
            var eye = hit - forward * 28;
            var area = Rect.MinMaxRect(Mathf.Min(start.x, eye.x) - 4, Mathf.Min(start.z, eye.z) - 4,
                Mathf.Max(start.x, eye.x) + 4, Mathf.Max(start.z, eye.z) + 4);
            return items.Where(item => item.localBounds.max.y > 1.5f && item.bounds.Overlaps(area))
                .SelectMany(item => item.outline.SelectMany((point, index) => new[] { DistrictGeometry.World(point),
                    DistrictGeometry.World(item.outline[(index + 1) % item.outline.Length]) })).ToArray();
        }

        static bool Hidden(DistrictPlacedObstacle item, Vector3 eye, Vector3 person)
        {
            for (float t = .08f; t < 1; t += .035f)
            {
                var sample = Vector3.Lerp(eye, person, t);
                if (item.Within(new Vector2(sample.x, sample.z), 0)) return true;
            }
            return false;
        }
    }

    internal static void ApplyControlledCrossings(DistrictWalkMap map, DistrictGeometry layout, DistrictSignalLayout[] signals)
    {
        var original = (byte[])map.cells.Clone();
        var marks = new List<(DistrictSignalLayout signal, DistrictSignalLayout.Approach arm, DistrictSurfaceMark mark)>();
        foreach (var signal in signals)
        {
            var corners = layout.corners.Where(corner => signal.footprints.Any(footprint => footprint.id == corner.node)).ToArray();
            foreach (var footprint in signal.footprints)
                Mask(footprint.boundary, point => !corners.Any(corner => NearEdge(point, corner.edge)));
            foreach (var road in signal.internalRoads)
                MaskRoad(road, road.sections[0].distance, road.sections[^1].distance);
            foreach (var arm in signal.approaches)
            {
                var stop = arm.Find(arm.StopLineId, DistrictMarkKind.StopLine);
                var crossing = arm.Find(arm.settings?.crosswalk, DistrictMarkKind.Crosswalk);
                crossing ??= arm.Candidates(DistrictMarkKind.Crosswalk).FirstOrDefault(mark =>
                    arm.FromMouth(mark.station) <= (stop == null ? 5 : arm.FromMouth(stop.station) + .15f));
                float cutoff = Mathf.Max(7, stop == null ? 0 : arm.FromMouth(stop.station) + 3);
                if (crossing != null)
                {
                    cutoff = Mathf.Max(cutoff, arm.FromMouth(crossing.station) + crossing.length * .5f + 3);
                    if (arm.settings != null && arm.settings.group != DistrictSignalGroup.Unassigned)
                        marks.Add((signal, arm, crossing));
                    var paint = DistrictPaintGeometry.Locate(arm.road, crossing);
                    float across = Mathf.Max(.3f, paint.width * .5f - .50f);
                    float depth = crossing.length * .5f + .65f;
                    Mask(new[] { paint.At(-across, -depth), paint.At(across, -depth),
                        paint.At(across, depth), paint.At(-across, depth) });
                }
                float end = arm.Station(Mathf.Min(cutoff, arm.Available));
                MaskRoad(arm.road, Mathf.Min(arm.Mouth.distance, end), Mathf.Max(arm.Mouth.distance, end));
            }
        }

        var links = new List<DistrictWalkMap.Crossing>();
        foreach (var group in marks.GroupBy(mark => mark.mark.id))
        {
            var (signal, arm, mark) = group.OrderBy(item => Mathf.Abs(item.arm.FromMouth(item.mark.station))).First();
            var paint = DistrictPaintGeometry.Locate(arm.road, mark);
            float track = Mathf.Min(.48f, Mathf.Max(.25f, mark.length * .27f));
            Connect(-track, false);
            Connect(track, true);

            void Connect(float along, bool reverse)
            {
                if (!Landing(-1, along, out var left) || !Landing(1, along, out var right) ||
                    Vector3.Distance(left, right) < 2 || map.CanWalk(left, right)) return;
                float distance = Vector3.Distance(left, right);
                int count = Mathf.CeilToInt(distance / .12f);
                for (int i = 0; i <= count; i++)
                {
                    var cell = map.Cell(Vector3.Lerp(left, right, i / (float)count));
                    if (original[cell.y * map.width + cell.x] == 0) return;
                }
                links.Add(new DistrictWalkMap.Crossing { junction = signal.Id, approach = arm.Id, mark = mark.id,
                    entry = reverse ? right : left, exit = reverse ? left : right });
            }

            bool Landing(int side, float along, out Vector3 point)
            {
                point = default;
                float half = paint.width * .5f;
                var ideal = paint.At(side * (half + .43f), along);
                var cell = map.Cell(DistrictGeometry.World(ideal));
                float best = float.PositiveInfinity;
                for (int z = cell.y - 7; z <= cell.y + 7; z++)
                    for (int x = cell.x - 7; x <= cell.x + 7; x++)
                    {
                        if (map.Surface(x, z) == 0) continue;
                        var candidate = map.Point(x, z);
                        var relative = Flat(candidate) - paint.origin;
                        float lateral = side * Vector2.Dot(relative, paint.across);
                        float station = Vector2.Dot(relative, paint.forward);
                        if (lateral < half - .40f || lateral > half + 1.65f ||
                            Mathf.Abs(station - along) > .33f) continue;
                        float score = (Flat(candidate) - ideal).sqrMagnitude + 2 * Mathf.Pow(station - along, 2);
                        if (score >= best) continue;
                        point = candidate;
                        best = score;
                    }
                return float.IsFinite(best);
            }
        }
        map.crossings = links.ToArray();

        void MaskRoad(DistrictGeometry.Road road, float from, float to)
        {
            int segments = Mathf.Max(1, Mathf.CeilToInt((to - from) / .65f));
            for (int i = 0; i < segments; i++)
            {
                var a = road.curve.AtDistance(Mathf.Lerp(from, to, i / (float)segments));
                var b = road.curve.AtDistance(Mathf.Lerp(from, to, (i + 1f) / segments));
                float aw = Mathf.Max(.10f, a.width * .5f - .86f);
                float bw = Mathf.Max(.10f, b.width * .5f - .86f);
                Mask(new[] { a.At(-aw), a.At(aw), b.At(bw), b.At(-bw) });
            }
        }

        void Mask(Vector2[] polygon, Func<Vector2, bool> include = null)
        {
            var lo = map.Cell(DistrictGeometry.World(new Vector2(polygon.Min(p => p.x), polygon.Min(p => p.y))));
            var hi = map.Cell(DistrictGeometry.World(new Vector2(polygon.Max(p => p.x), polygon.Max(p => p.y))));
            for (int z = Mathf.Max(0, lo.y); z <= Mathf.Min(map.depth - 1, hi.y); z++)
                for (int x = Mathf.Max(0, lo.x); x <= Mathf.Min(map.width - 1, hi.x); x++)
                {
                    byte surface = map.Surface(x, z);
                    if (surface == 0 || (surface & DistrictWalkMap.Sidewalk) != 0) continue;
                    var point = Flat(map.Point(x, z));
                    if (Inside(point, polygon) && (include == null || include(point))) map.cells[z * map.width + x] = 0;
                }
        }

        static bool NearEdge(Vector2 p, Vector2[] edge)
        {
            for (int i = 1; i < edge.Length; i++)
            {
                var delta = edge[i] - edge[i - 1];
                var relative = p - edge[i - 1];
                float t = Mathf.Clamp01(Vector2.Dot(relative, delta) / Mathf.Max(.00001f, delta.sqrMagnitude));
                if ((relative - delta * t).sqrMagnitude < .83f * .83f) return true;
            }
            return false;
        }

        static bool Inside(Vector2 point, Vector2[] polygon)
        {
            bool inside = false;
            for (int i = 0, j = polygon.Length - 1; i < polygon.Length; j = i++)
            {
                var a = polygon[j];
                var b = polygon[i];
                if ((a.y > point.y) != (b.y > point.y) &&
                    point.x < a.x + (b.x - a.x) * (point.y - a.y) / (b.y - a.y)) inside = !inside;
            }
            return inside;
        }
    }

    static DistrictWalkMap.ParkingCheck CheckPlacement(DistrictPlacedObstacle car, DistrictWalkMap map, DistrictGeometry layout,
        IReadOnlyList<DistrictPlacedObstacle> obstacles, Dictionary<string, List<string>> parking)
    {
        var check = new DistrictWalkMap.ParkingCheck
        {
            id = car.placement.id,
            overlaps = obstacles.Where(obstacle => obstacle != car && car.Overlaps(obstacle)).Select(obstacle => obstacle.placement.id).ToArray(),
            lanes = parking.TryGetValue(car.placement.id, out var entries) ? entries.ToArray() : Array.Empty<string>(),
            path = Array.Empty<Vector3>(),
            walking = "附近路側未取得一對步行端點。"
        };
        var closest = layout.roads.SelectMany(road => road.sections.Select(section => (road, section,
            distance: (car.placement.point - section.point).sqrMagnitude))).OrderBy(item => item.distance).First();
        if (closest.distance > Mathf.Pow(closest.section.width * .5f + 5, 2)) return check;
        float side = Vector2.Dot(car.placement.point - closest.section.point, closest.section.At(1) - closest.section.point) >= 0 ? 1 : -1;
        var road = closest.road;
        float length = Mathf.Max(car.bounds.width, car.bounds.height) * .5f + 5;
        bool hasBefore = End(-length, out var before), hasAfter = End(length, out var after);
        if (!hasBefore || !hasAfter || Vector3.Distance(before, after) < 3) return check;
        var path = map.Route(before, after, 18000);
        if (path is { Length: > 1 })
        {
            check.path = path;
            check.walking = $"兩側探測點可連通，步行 {path.Zip(path.Skip(1), Vector3.Distance).Sum():F1} m。";
        }
        else check.walking = "兩側探測點在局部搜尋中未找到連接。";
        return check;

        bool End(float offset, out Vector3 point)
        {
            float station = Mathf.Clamp(closest.section.distance + offset, road.sections[0].distance, road.sections[^1].distance);
            var section = road.curve.AtDistance(station);
            var style = DistrictRoadside.At(road.street, side > 0, station);
            bool sidewalk = style.kind == DistrictRoadsideKind.Sidewalk;
            float lateral = section.width * .5f + (sidewalk ? .5f * style.width : -.6f);
            return map.Nearest(DistrictGeometry.World(section.At(side * lateral)), 2.2f, out point,
                sidewalk ? DistrictWalkMap.Sidewalk : DistrictWalkMap.Roadside);
        }
    }

    internal static DistrictWalkMap BakeSurface(List<DistrictPavement.Layer> paving, IReadOnlyList<DistrictPlacedObstacle> obstacles)
    {
        var floors = paving.Where(layer => layer.name is "Asphalt" or "Sidewalk paving" or "Drainage").ToArray();
        var extent = floors.SelectMany(layer => layer.surface.vertices).ToArray();
        float spacing = DistrictWalkMap.CellSize;
        var map = ScriptableObject.CreateInstance<DistrictWalkMap>();
        map.origin = new Vector2(Mathf.Floor(extent.Min(p => p.x) / spacing) * spacing - spacing,
            Mathf.Floor(extent.Min(p => p.z) / spacing) * spacing - spacing);
        map.width = Mathf.CeilToInt((extent.Max(p => p.x) - map.origin.x) / spacing) + 2;
        map.depth = Mathf.CeilToInt((extent.Max(p => p.z) - map.origin.y) / spacing) + 2;
        map.cells = new byte[map.width * map.depth];
        foreach (var floor in floors)
        {
            var mesh = floor.surface;
            byte style = floor.name == "Sidewalk paving" ? DistrictWalkMap.Sidewalk :
                floor.name == "Drainage" ? DistrictWalkMap.Roadside : (byte)0;
            for (int i = 0; i < mesh.triangles.Count; i += 3)
                Raster(mesh.vertices[mesh.triangles[i]], mesh.vertices[mesh.triangles[i + 1]], mesh.vertices[mesh.triangles[i + 2]], style);
        }

        var floorCells = (byte[])map.cells.Clone();
        for (int z = 1; z + 1 < map.depth; z++)
            for (int x = 1; x + 1 < map.width; x++)
            {
                int index = z * map.width + x;
                if (floorCells[index] == 0) continue;
                bool surrounded = true;
                for (int dz = -1; dz <= 1 && surrounded; dz++)
                    for (int dx = -1; dx <= 1; dx++)
                        if (floorCells[index + dz * map.width + dx] == 0) { surrounded = false; break; }
                if (!surrounded) map.cells[index] = 0;
                else if ((floorCells[index] & 192) == 0 && NearRoadEdge(x, z)) map.cells[index] |= DistrictWalkMap.Roadside;
            }

        foreach (var obstacle in obstacles)
        {
            float padding = DistrictWalkMap.Radius;
            var lo = map.Cell(new Vector3(obstacle.bounds.xMin - padding, 0, obstacle.bounds.yMin - padding));
            var hi = map.Cell(new Vector3(obstacle.bounds.xMax + padding, 0, obstacle.bounds.yMax + padding));
            for (int z = Mathf.Max(0, lo.y); z <= Mathf.Min(map.depth - 1, hi.y); z++)
                for (int x = Mathf.Max(0, lo.x); x <= Mathf.Min(map.width - 1, hi.x); x++)
                {
                    if (map.Surface(x, z) == 0) continue;
                    var p = map.Point(x, z);
                    if (obstacle.Within(new Vector2(p.x, p.z), padding)) map.cells[z * map.width + x] = 0;
                }
        }
        return map;

        bool NearRoadEdge(int x, int z)
        {
            for (int j = -4; j <= 4; j += 4)
                for (int i = -4; i <= 4; i += 4)
                {
                    int nx = x + i, nz = z + j;
                    if (nx < 0 || nz < 0 || nx >= map.width || nz >= map.depth ||
                        floorCells[nz * map.width + nx] == 0 || (floorCells[nz * map.width + nx] & 192) != 0) return true;
                }
            return false;
        }

        void Raster(Vector3 a3, Vector3 b3, Vector3 c3, byte style)
        {
            var a = Flat(a3); var b = Flat(b3) - a; var c = Flat(c3) - a;
            float det = Cross(b, c);
            if (Mathf.Abs(det) < .000001f) return;
            var lo = map.Cell(Vector3.Min(a3, Vector3.Min(b3, c3)));
            var hi = map.Cell(Vector3.Max(a3, Vector3.Max(b3, c3)));
            for (int z = Mathf.Max(0, lo.y); z <= Mathf.Min(map.depth - 1, hi.y); z++)
                for (int x = Mathf.Max(0, lo.x); x <= Mathf.Min(map.width - 1, hi.x); x++)
                {
                    int index = z * map.width + x;
                    if ((map.cells[index] & 192) > style) continue;
                    var p = new Vector2(map.origin.x + (x + .5f) * spacing, map.origin.y + (z + .5f) * spacing) - a;
                    float u = Cross(p, c) / det, v = Cross(b, p) / det;
                    if (u < -.0001f || v < -.0001f || u + v > 1.0001f) continue;
                    float height = a3.y + (b3.y - a3.y) * u + (c3.y - a3.y) * v;
                    byte sample = (byte)(style | (1 + Mathf.Clamp(Mathf.RoundToInt(height * 100), 0, 62)));
                    map.cells[index] = Math.Max(map.cells[index], sample);
                }
        }
    }

    static IEnumerable<Vector3> Anchors(DistrictGeometry layout, DistrictWalkMap map)
    {
        foreach (var road in layout.roads)
            foreach (bool right in new[] { false, true })
                foreach (float fraction in new[] { .26f, .69f })
                {
                    var section = road.curve.AtDistance(Mathf.Lerp(road.sections[0].distance, road.sections[^1].distance, fraction));
                    var style = DistrictRoadside.At(road.street, right, section.distance);
                    bool sidewalk = style.kind == DistrictRoadsideKind.Sidewalk;
                    float lateral = section.width / 2 + (sidewalk ? style.width * .52f : -.48f);
                    var target = DistrictGeometry.World(section.At(right ? lateral : -lateral));
                    if (map.Nearest(target, 2.2f, out var point, sidewalk ? DistrictWalkMap.Sidewalk : DistrictWalkMap.Roadside))
                        yield return point;
                }
    }

    static Vector3[] Loop(DistrictWalkMap map, Vector3 start, Vector3[] anchors, System.Random random,
        Dictionary<Vector2Int, int> routeCounts)
    {
        var choices = anchors.Where(point => Vector3.Distance(start, point) is > 39 and < 81)
            .OrderBy(point => routeCounts.GetValueOrDefault(Area(point, 25)) + random.NextDouble() * 4).ToArray();
        Vector3[] fallback = null;
        foreach (var middle in choices.Take(8))
        {
            var first = map.Route(start, middle, 38000);
            if (first == null) continue;
            foreach (var last in choices.Where(point => Vector3.Distance(middle, point) is > 38 and < 100).Take(7))
            {
                var second = map.Route(middle, last, 38000);
                var third = second == null ? null : map.Route(last, start, 38000);
                if (third == null) continue;
                var loop = first.Concat(second.Skip(1)).Concat(third.Skip(1).SkipLast(1)).ToArray();
                float length = Length(loop);
                if (length is <= 120 or >= 330) continue;
                if (RouteAreas(loop).All(area => routeCounts.GetValueOrDefault(area) < 5)) return loop;
                fallback ??= loop;
            }
        }
        return fallback;
    }

    static float Length(IReadOnlyList<Vector3> path)
        => path.Zip(path.Skip(1), Vector3.Distance).Sum() + Vector3.Distance(path[0], path[^1]);
    static Vector2 Flat(Vector3 point) => new(point.x, point.z);
    static float Cross(Vector2 a, Vector2 b) => a.x * b.y - a.y * b.x;
    static Vector2Int Area(Vector3 point, float size) => new(Mathf.FloorToInt(point.x / size), Mathf.FloorToInt(point.z / size));
    static IEnumerable<Vector2Int> RouteAreas(Vector3[] route) => route.Select(point => Area(point, 25)).Distinct();
}
