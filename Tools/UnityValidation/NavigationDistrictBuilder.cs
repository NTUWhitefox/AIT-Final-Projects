// Offline authoring. The working project's Assets contain the baked scene only.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AIT.Riding;
using AIT.Riding.Editor;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

public sealed partial class NavigationDistrictBuilder
{
    const string Output = "Personal/NavigationDistrict";
    const string Root = "Assets/MotorSimulatorAssets/BuildingComparisonLocal/NavigationDistrict";
    const string GridMaterials = "Assets/MotorSimulatorAssets/GridCityGenerated/";
    const string KoboPrefabs = "Assets/MotorSimulatorAssets/BuildingComparisonLocal/Prefabs/Kobo/";
    const float Curb = .15f;
    const float JunctionSetback = 17f;

    [Serializable] sealed class Layout
    {
        public Node[] junctions;
        public Street[] streets;
        public Route[] routes;
        public CityRoadEventSite[] eventSites;
        public string[] schoolSignalJunctions;
        public OpenSpace[] openSpaces;
        public WestCorner westCorner;
        public TeleportSpec[] teleportPoints;
        public ResidentialBlock residentialBlock;
        public string[] eastHousingBoundary;
        public string[] reviewHousingBoundary;
        public string[] centralHousingBoundary;
        public string[] arterialNorthHousingBoundary;
        public string[] westHousingBoundary;
        public CurbGroup[] parkingGroups, planterGroups;
        public RearPassage[] rearPassages;
        public FrontageInfill[] frontageInfill;
        public FrontageInfill[] pocketInfill;
        public ApartmentTower[] apartmentTowers;
        public CityRoadArea[] builtPlots;
        public CityRoadArea[] fittedCorners;
        public Vector3[] curbCornerChecks, parkingClearChecks, parkingResumeChecks;
    }

    [Serializable] sealed class Node
    {
        public string id;
        public float x, north, signalOffset;
        public string[] phaseA;
        public bool alleyJunction;
        public bool Signalized => phaseA != null && phaseA.Length != 0;
        public Vector3 Centre => World(x, north);
        [NonSerialized] public readonly List<Arm> arms = new List<Arm>();
    }

    [Serializable] sealed class OpenSpace
    {
        public string id;
        public float x, north, width, depth;
        public PlanPoint[] outline;

        public Vector3[] Footprint() => outline is { Length: >= 3 }
            ? outline.Select(point => point.Position).ToArray()
            : Rectangle(World(x, north), Vector3.right * (width / 2), Vector3.forward * (depth / 2));
    }

    [Serializable] sealed class Street
    {
        public string from, to, frontage;
        public float width, endWidth, sidewalk, controlX, controlNorth, startSetback, endSetback;
        public int lanesPerDirection;
        public bool curved, raisedSidewalk, sharedPaving, residentialEdge;
        [NonSerialized] public Node a, b;
        [NonSerialized] public readonly List<Section> sections = new List<Section>();
        [NonSerialized] public readonly List<CurbGroup> parking = new List<CurbGroup>();
        public float SidewalkHeight => raisedSidewalk ? Curb : 0;
        public bool HasSharedAsphalt => sharedPaving && !raisedSidewalk;

        public Section Sample(float t)
        {
            Vector3 start = a.Centre, end = b.Centre;
            float halfWidth = (endWidth > 0 ? Mathf.Lerp(width, endWidth, t) : width) / 2;
            if (!curved) return new Section(Vector3.Lerp(start, end, t), (end - start).normalized, halfWidth);
            Vector3 guide = World(controlX, controlNorth);
            Vector3 left = Vector3.Lerp(start, guide, t);
            Vector3 right = Vector3.Lerp(guide, end, t);
            return new Section(Vector3.Lerp(left, right, t), (right - left).normalized, halfWidth);
        }

        public float Portal(bool start)
        {
            Node node = start ? a : b;
            if (node.arms.Count == 1) return start ? 0 : 1;
            float specified = start ? startSetback : endSetback;
            float setback = specified > 0 ? specified : node.alleyJunction ? 4.5f : JunctionSetback;
            Vector3 outward = Sample(start ? 0 : 1).forward * (start ? 1 : -1);
            float lo = 0, hi = .5f;
            for (int i = 0; i < 22; i++)
            {
                float d = (lo + hi) / 2;
                Vector3 point = Sample(start ? d : 1 - d).centre;
                if (Vector3.Dot(point - node.Centre, outward) < setback) lo = d;
                else hi = d;
            }
            return start ? hi : 1 - hi;
        }

        public void BuildSections()
        {
            float begin = Portal(true), end = Portal(false);
            if (end <= begin) throw new InvalidOperationException($"Portals overlap on {from}/{to}");
            sections.Add(Sample(begin));
            Subdivide(begin, end, 0);
        }

        void Subdivide(float a, float b, int depth)
        {
            var first = Sample(a);
            var last = Sample(b);
            float mid = (a + b) / 2;
            var middle = Sample(mid);
            bool accurate = new[] { -1f, 1f }.All(side => (
                middle.At(side * (middle.halfWidth + sidewalk)) -
                (first.At(side * (first.halfWidth + sidewalk)) + last.At(side * (last.halfWidth + sidewalk))) / 2).sqrMagnitude <= .0025f);
            if (accurate || depth == 8)
            {
                sections.Add(last);
                return;
            }
            Subdivide(a, mid, depth + 1);
            Subdivide(mid, b, depth + 1);
        }
    }

    readonly struct Section
    {
        public readonly Vector3 centre, forward, right;
        public readonly float halfWidth;
        public Section(Vector3 centre, Vector3 forward, float halfWidth = 0)
        {
            this.centre = centre;
            this.forward = forward;
            this.halfWidth = halfWidth;
            right = CityRoadNetwork.Right(forward);
        }
        public Vector3 At(float offset, float height = 0) => centre + right * offset + Vector3.up * height;
    }

    sealed class Arm
    {
        public readonly Street street;
        public readonly bool atStart;
        public Node Other => atStart ? street.b : street.a;
        public Arm(Street street, bool atStart) { this.street = street; this.atStart = atStart; }
        public Section Port
        {
            get
            {
                var sample = atStart ? street.sections[0] : street.sections[street.sections.Count - 1];
                return new Section(sample.centre, atStart ? sample.forward : -sample.forward, sample.halfWidth);
            }
        }
        public float Width(bool outer) => Port.halfWidth + (outer || street.HasSharedAsphalt ? street.sidewalk : 0);
    }

    [Serializable] sealed class Route
    {
        public string id;
        public bool closed;
        public string[] junctions;
        public Vector3[] samples;
    }

    readonly Dictionary<string, GridRoadGeometry.Surface> surfaces = new Dictionary<string, GridRoadGeometry.Surface>();
    readonly List<CityRoadArea> roadAreas = new List<CityRoadArea>();
    readonly List<CityRoadArea> frontageBuffers = new List<CityRoadArea>();
    readonly List<Vector3> barrierEndpoints = new List<Vector3>();
    static Vector3 World(float x, float north) => new Vector3(x - 340, 0, north - 75);

    public static void Run() => new NavigationDistrictBuilder().Build();

    void Build()
    {
        Directory.CreateDirectory(Root);
        AssetDatabase.Refresh();
        var layout = ReadLayout(out var nodes);
        foreach (var street in layout.streets) BuildStreet(street);
        foreach (var node in layout.junctions) BuildJunction(node);

        var network = ScriptableObject.CreateInstance<CityRoadNetwork>();
        network.networkId = "navigation-district";
        network.version = "20";
        network.authoredRoadAreas = roadAreas.ToArray();
        network.roadBarrierEndpoints = barrierEndpoints.ToArray();
        network.eventSites = BakeEventSites(layout, nodes);
        network = Save(network, Root + "/RoadNetwork.asset");
        foreach (var route in layout.routes) BakeRoute(route, nodes, network);

        EditorSceneManager.OpenScene(RideScenes.KoboTrafficPath);
        var session = Object.FindFirstObjectByType<RideTestSession>();
        foreach (var root in SceneManager.GetActiveScene().GetRootGameObjects())
            if (root != session.gameObject && !root.GetComponent<Light>()) Object.DestroyImmediate(root);
        var district = new GameObject("Navigation district");
        var course = district.AddComponent<RideTestCourse>();
        session.course = course;
        session.roadNetwork = network;
        session.worldStreamer = null;
        var first = layout.routes[0].samples;
        Vector3 start = first[0];
        float yaw = Quaternion.LookRotation(first[1] - start).eulerAngles.y;
        course.stages = new[] { new RideTestStage { name = "不規則街區", freeRoam = true, spawnPosition = start, spawnYaw = yaw, centreline = first } };
        course.streetSegmentEndpoints = layout.streets.SelectMany(street => street.sections.Zip(street.sections.Skip(1),
            (a, b) => new[] {a.centre, b.centre}).SelectMany(pair => pair)).ToArray();
        session.vehicleRoot.SetPositionAndRotation(start, Quaternion.Euler(0, yaw, 0));
        RenderSettings.fog = true;
        RenderSettings.fogStartDistance = 170;
        RenderSettings.fogEndDistance = 420;

        var ground = Object.Instantiate(Material("Land"));
        ground.name = "Urban plot paving";
        ground.SetColor("_BaseColor", new Color(.42f, .414f, .393f));
        ground = Save(ground, Root + "/UrbanPlotPaving.mat");
        Box(district.transform, "Paved district ground", World(380, -38) + Vector3.down * .102f, new Vector3(800, .19f, 630), ground);
        CreateSurfaceMaterial("AlleyRed", new Color32(177, 55, 49, 255));
        CreateSurfaceMaterial("AlleyDrain", new Color32(142, 140, 133, 255));
        CreateSurfaceMaterial("DrainJoint", new Color32(100, 99, 95, 255));
        CreateSurfaceMaterial("DrainGrate", new Color32(65, 65, 63, 255));
        CreateSurfaceMaterial("DoorConcrete", new Color32(122, 121, 115, 255));
        CreateSurfaceMaterial("ResidentialCourt", new Color32(109, 108, 103, 255));
        CreateSurfaceMaterial("SchoolCourt", new Color32(106, 135, 126, 255));
        CreateSurfaceMaterial("SchoolBrick", new Color32(166, 150, 135, 255));
        CreateSurfaceMaterial("SchoolBrickJoint", new Color32(127, 115, 104, 255));
        CreateSurfaceMaterial("SchoolBrickWarm", new Color32(176, 132, 112, 255));
        CreateSurfaceMaterial("PlanterClay", new Color32(152, 106, 81, 255));
        CreateSurfaceMaterial("PlantShoots", new Color32(110, 132, 89, 255));
        surfaceMaterials.Add("ParkingWhite", Material("White"));
        int parkingSpaces = BuildParking(layout, network);
        string frontageReport = BuildFrontages(district.transform, layout);
        BuildSignals(district.transform, layout.junctions.Where(node => node.Signalized).ToArray(), session, SignalKeepClear(layout));
        session.districtMap = BakeDistrictMap(district, layout, network);
        BuildNavigationPilot(session, layout);
        int bakedTriangles = 0;
        foreach (var entry in surfaces)
        {
            var mesh = SaveSurface(entry.Key, entry.Value);
            var surface = new GameObject(entry.Key);
            surface.transform.SetParent(district.transform, false);
            surface.AddComponent<MeshFilter>().sharedMesh = mesh;
            var renderer = surface.AddComponent<MeshRenderer>();
            renderer.sharedMaterial = surfaceMaterials.TryGetValue(entry.Key, out var material) ? material : Material(entry.Key);
            renderer.shadowCastingMode = entry.Key is "Trunks" or "Leaves" or "PlantShoots" ? ShadowCastingMode.On : ShadowCastingMode.Off;
            bakedTriangles += (int)mesh.GetIndexCount(0) / 3;
        }
        if (!EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), RideScenes.NavigationDistrictPath))
            throw new InvalidOperationException("Could not save the district scene");
        var scene = SceneManager.GetActiveScene();
        BuildDistrictTraffic(scene, district.GetComponent<CityRoadRuntime>(), layout, nodes);
        if (!EditorSceneManager.SaveScene(scene))
            throw new InvalidOperationException("Could not save the district traffic");
        AssetDatabase.SaveAssets();
        layout.curbCornerChecks = curbCornerChecks.ToArray();
        layout.parkingClearChecks = parkingClearChecks.ToArray();
        layout.parkingResumeChecks = parkingResumeChecks.ToArray();
        File.WriteAllText(Output + "/paths.json", JsonUtility.ToJson(layout, false));
        File.WriteAllLines(Output + "/authoring.txt", new[]
        {
            $"{layout.streets.Count(street => !street.curved)} straight streets, {layout.streets.Count(street => street.curved)} curved streets, {layout.junctions.Count(node => node.arms.Count > 2)} junctions, {bakedTriangles} batched road and block mesh triangles.",
            $"{layout.streets.Count(street => !street.raisedSidewalk)} streets without raised sidewalks; {barrierEndpoints.Count / 2} invisible boundary segments.",
            $"{Vector3.Distance(nodes["near"].Centre, nodes["far"].Centre):F1} m between left-turn options; {Vector3.Distance(nodes["east-junction"].Centre, nodes["east"].Centre):F0} m east arterial.",
            $"{Vector3.Distance(nodes["first-right"].Centre, nodes["second-right"].Centre):F1} m between right-turn options.",
            $"{layout.junctions.Count(node => node.Signalized)} signalized junctions; {network.eventSites.Length} dry event sites.",
            $"{parkingSpaces} marked scooter bays in {layout.parkingGroups.Length} groups. {layout.planterGroups.Sum(group => group.count)} pots in {layout.planterGroups.Length} groups.", frontageReport,
            string.Join("; ", layout.routes.Select(route => $"{route.id}: {route.samples.Zip(route.samples.Skip(1), Vector3.Distance).Sum():F1} m; inside asphalt with clearance"))
        });
        Capture(session);
    }

    void BuildStreet(Street street)
    {
        var sections = street.sections;
        float distance = 0;
        for (int i = 1; i < sections.Count; i++)
        {
            var a = sections[i - 1];
            var b = sections[i];
            float ah = a.halfWidth, bh = b.halfWidth;
            Asphalt(a.At(-ah), a.At(ah), b.At(bh), b.At(-bh));
            float sidewalkHeight = street.SidewalkHeight;
            RoadEdge(a.At(-ah), b.At(-bh), a.At(-ah - street.sidewalk), b.At(-bh - street.sidewalk), sidewalkHeight, sidewalkHeight, street.HasSharedAsphalt);
            RoadEdge(b.At(bh), a.At(ah), b.At(bh + street.sidewalk), a.At(ah + street.sidewalk), sidewalkHeight, sidewalkHeight, street.HasSharedAsphalt);
            float length = Vector3.Distance(a.centre, b.centre);
            if (street.residentialEdge)
                BuildResidentialEdges(street, a, b, distance, length);
            else if (!street.HasSharedAsphalt && street.width >= 7)
            {
                Paint(a, b, street.lanesPerDirection == 2 ? -.13f : 0, .11f);
                if (street.lanesPerDirection == 2) Paint(a, b, .13f, .11f);
            }
            foreach (float side in new[] {-1f, 1f})
            {
                if (!street.residentialEdge && !street.HasSharedAsphalt && Mathf.Min(ah, bh) >= 4.5f)
                    Paint(a, b, side * (ah - .32f), .11f, "White", endOffset: side * (bh - .32f));
                if (street.lanesPerDirection != 2) continue;
                float end = distance + length;
                for (float dash = Mathf.Floor(distance / 8) * 8; dash < end; dash += 8)
                {
                    float lo = (Mathf.Max(distance, dash + 1) - distance) / length;
                    float hi = (Mathf.Min(end, dash + 4) - distance) / length;
                    if (hi > lo) Paint(a, b, side * 3.25f, .14f, "White", lo, hi);
                }
            }
            distance += length;
        }
    }

    void BuildJunction(Node node)
    {
        var sorted = node.arms.OrderBy(arm => Mathf.Atan2(arm.Port.forward.x, arm.Port.forward.z)).ToArray();
        if (sorted.Length == 1)
        {
            var end = sorted[0];
            var p = end.Port;
            float h = end.Width(false);
            Vector3 extension = -p.forward * end.street.sidewalk;
            RoadEdge(p.At(h), p.At(-h), p.At(h + end.street.sidewalk) + extension,
                p.At(-h - end.street.sidewalk) + extension, end.street.SidewalkHeight, end.street.SidewalkHeight, false);
            return;
        }
        var boundary = new List<Vector3>();
        for (int i = 0; i < sorted.Length; ++i)
        {
            var arm = sorted[i];
            var next = sorted[(i + 1) % sorted.Length];
            boundary.Add(arm.Port.At(-arm.Width(false)));
            var (curb, walk) = SampleJunctionCorner(arm, next);
            RecordFrontageCorner(node, arm, next, walk);
            if (arm.street.residentialEdge && next.street.residentialEdge)
                BuildResidentialCorner(arm, next, curb);
            float heightA = arm.street.SidewalkHeight, heightB = next.street.SidewalkHeight;
            float length = Mathf.Max(.001f, curb.Zip(curb.Skip(1), Vector3.Distance).Sum());
            float distance = 0;
            for (int step = 0; step < curb.Length - 1; step++)
            {
                boundary.Add(curb[step]);
                float from = distance / length;
                distance += Vector3.Distance(curb[step], curb[step + 1]);
                float to = distance / length;
                RoadEdge(curb[step], curb[step + 1], walk[step], walk[step + 1],
                    Mathf.Lerp(heightA, heightB, from), Mathf.Lerp(heightA, heightB, to), false);
            }
            if (!node.Signalized && !node.alleyJunction && sorted.Length >= 3 && arm.street.lanesPerDirection == 1)
                MarkApproach(arm, false);
        }
        roadAreas.Add(Area(boundary.ToArray()));
        Vector3 centre = node.Centre;
        Vector3 raise = Vector3.up * GridRoadGeometry.AsphaltY;
        for (int i = 0; i < boundary.Count; i++)
        {
            Vector3 a = boundary[i];
            Vector3 b = boundary[(i + 1) % boundary.Count];
            float area = Vector3.Cross(a - centre, b - centre).y;
            if (area < -.001f) throw new InvalidOperationException($"Overlapping approaches at {node.id}");
            if (area > .001f) Polygon("Asphalt", centre + raise, a + raise, b + raise);
        }
    }

    static (Vector3[] curb, Vector3[] walk) SampleJunctionCorner(Arm arm, Arm next)
    {
        var inner = Corner(arm, next, false, out bool innerTangent);
        var outer = Corner(arm, next, true, out bool outerTangent);
        float available = new[] { inner, outer }.Min(points =>
            Mathf.Min(Vector3.Distance(points[1], points[0]), Vector3.Distance(points[1], points[2])));
        float fillet = innerTangent && outerTangent ? Mathf.Min(4.5f, available * .8f) : 0;
        return (CornerSamples(inner, fillet), CornerSamples(outer, fillet));
    }

    static Vector3[] CornerSamples(Vector3[] control, float fillet)
    {
        if (fillet < .08f) return new[] { control[0], control[2] };
        var curve = new[]
        {
            Vector3.MoveTowards(control[1], control[0], fillet),
            control[1],
            Vector3.MoveTowards(control[1], control[2], fillet)
        };
        var corners = new Vector3[9];
        corners[0] = control[0];
        corners[corners.Length - 1] = control[2];
        for (int i = 0; i <= 6; i++) corners[i + 1] = Bezier(curve, i / 6f);
        return corners;
    }

    static Vector3[] Corner(Arm a, Arm b, bool outer, out bool tangent)
    {
        var from = a.Port.At(a.Width(outer));
        var to = b.Port.At(-b.Width(outer));
        var d = a.Port.forward;
        var e = b.Port.forward;
        Vector3 control = (from + to) / 2;
        tangent = false;
        float cross = Vector3.Cross(d, e).y;
        // Outer corners of bends have a clockwise gap over 180 degrees.
        if (Mathf.Abs(cross) > .12f)
        {
            float u = Vector3.Cross(to - from, e).y / cross;
            float v = Vector3.Cross(to - from, d).y / cross;
            if (u <= 0 && v <= 0 && u >= -40 && v >= -40)
            {
                control = from + d * u;
                tangent = true;
            }
        }
        return new[] { from, control, to };
    }

    void MarkApproach(Arm arm, bool controlled, float distanceScale = 1, bool crossing = true)
    {
        var port = arm.Port;
        if (crossing)
            for (float x = -arm.Width(false) + .65f; x < arm.Width(false) - .45f; x += .85f)
                MarkRect(port, x, 1.55f * distanceScale, .42f, 2.1f * distanceScale);
        if (controlled)
        {
            float half = arm.Width(false);
            MarkRect(port, -half / 2, 4 * distanceScale, half - .65f, Mathf.Min(.34f, distanceScale));
        }
        else
            for (float x = -arm.Width(false) + .62f; x < -.24f; x += .72f)
                MarkRect(port, x, 3.25f, .45f, .28f);
    }

    void MarkRect(Section p, float offset, float distance, float width, float length)
    {
        var a = new Section(p.centre + p.forward * (distance - length / 2), p.forward);
        var b = new Section(p.centre + p.forward * (distance + length / 2), p.forward);
        Paint(a, b, offset, width, "White");
    }

    static Layout ReadLayout(out Dictionary<string, Node> nodes)
    {
        var layout = JsonUtility.FromJson<Layout>(File.ReadAllText(Output + "/layout.json"));
        nodes = layout.junctions.ToDictionary(node => node.id);
        foreach (var street in layout.streets)
        {
            street.a = nodes[street.from];
            street.b = nodes[street.to];
            street.a.arms.Add(new Arm(street, true));
            street.b.arms.Add(new Arm(street, false));
        }
        foreach (var group in layout.parkingGroups) group.On(layout).parking.Add(group);
        foreach (var street in layout.streets) street.BuildSections();
        ApplySignalCoverage(layout);
        return layout;
    }

    static CityRoadEventSite[] BakeEventSites(Layout layout, Dictionary<string, Node> nodes)
    {
        if (layout.eventSites.Select(site => site.id).Distinct().Count() != layout.eventSites.Length)
            throw new InvalidOperationException("Event site IDs must be unique");
        foreach (var site in layout.eventSites)
        {
            if (!string.IsNullOrEmpty(site.junction))
            {
                site.start = site.end = nodes[site.junction].Centre;
                continue;
            }
            var street = layout.streets.Single(s => s.from == site.from && s.to == site.to);
            float length = Vector3.Distance(street.a.Centre, street.b.Centre);
            if (street.curved || site.startMetres < street.Portal(true) * length ||
                site.endMetres > street.Portal(false) * length || site.endMetres <= site.startMetres ||
                (site.kind == "lane-change" && street.lanesPerDirection < 2))
                throw new InvalidOperationException("Event window overlaps a junction or uses an incompatible street: " + site.id);
            var begin = street.Sample(site.startMetres / length);
            site.start = begin.centre;
            site.end = street.Sample(site.endMetres / length).centre;
            site.approachYaw = Quaternion.LookRotation(begin.forward).eulerAngles.y;
        }
        return layout.eventSites;
    }

    void Paint(Section a, Section b, float offset, float width, string key = "Yellow", float lo = 0, float hi = 1,
        float? endOffset = null, float y = GridRoadGeometry.PaintY)
    {
        float half = width / 2, end = endOffset ?? offset;
        Polygon(key, Vector3.Lerp(a.At(offset - half, y), b.At(end - half, y), lo),
            Vector3.Lerp(a.At(offset + half, y), b.At(end + half, y), lo),
            Vector3.Lerp(a.At(offset + half, y), b.At(end + half, y), hi),
            Vector3.Lerp(a.At(offset - half, y), b.At(end - half, y), hi));
    }

    void Asphalt(params Vector3[] points)
    {
        roadAreas.Add(Area(points));
        Polygon("Asphalt", points.Select(p => p + Vector3.up * GridRoadGeometry.AsphaltY).ToArray());
    }

    void RoadEdge(Vector3 a, Vector3 b, Vector3 outerA, Vector3 outerB, float heightA, float heightB, bool sharedPaving)
    {
        if (sharedPaving && heightA <= 0 && heightB <= 0)
        {
            Asphalt(a, b, outerB, outerA);
            barrierEndpoints.Add(outerA);
            barrierEndpoints.Add(outerB);
            return;
        }
        barrierEndpoints.Add(a);
        barrierEndpoints.Add(b);
        if ((outerA - a).sqrMagnitude < .000001f && (outerB - b).sqrMagnitude < .000001f) return;
        frontageBuffers.Add(Area(new[] {a, b, outerB, outerA}));
        if (heightA <= 0 && heightB <= 0) return;
        var ground = Vector3.up * GridRoadGeometry.AsphaltY;
        var raisedA = Vector3.up * Mathf.Max(GridRoadGeometry.AsphaltY, heightA);
        var raisedB = Vector3.up * Mathf.Max(GridRoadGeometry.AsphaltY, heightB);
        Polygon("Pavement", a + raisedA, b + raisedB, outerB + raisedB, outerA + raisedA);
        if (heightA <= GridRoadGeometry.AsphaltY)
            Polygon("Curb", b + ground, a + ground, b + raisedB);
        else if (heightB <= GridRoadGeometry.AsphaltY)
            Polygon("Curb", b + ground, a + ground, a + raisedA);
        else
            Polygon("Curb", b + ground, a + ground, a + raisedA, b + raisedB);
    }

    void Polygon(string key, params Vector3[] points)
    {
        if (!surfaces.TryGetValue(key, out var surface))
            surfaces.Add(key, surface = new GridRoadGeometry.Surface());
        surface.Polygon(points.ToList(), key == "Asphalt" ? .125f : .5f);
    }

    static void BakeRoute(Route route, Dictionary<string, Node> nodes, CityRoadNetwork network)
    {
        var result = new List<Vector3>();
        for (int i = 1; i < route.junctions.Length; i++)
        {
            Node from = nodes[route.junctions[i - 1]], to = nodes[route.junctions[i]];
            var arm = from.arms.Single(candidate => candidate.street.a == to || candidate.street.b == to);
            var lane = LaneSamples(arm);
            if (result.Count == 0)
                lane[0] += arm.Port.forward * Mathf.Min(18, Vector3.Distance(lane[0], lane[1]) * .4f);
            if (i == route.junctions.Length - 1)
            {
                if (route.closed)
                {
                    if (from.id != route.junctions[0] || to.id != route.junctions[1] || lane.Length != 2)
                        throw new InvalidOperationException($"Loop {route.id} must end along its original straight starting street");
                    lane[1] = result[0];
                }
                else
                {
                    Vector3 last = lane[lane.Length - 1] - lane[lane.Length - 2];
                    lane[lane.Length - 1] -= last.normalized * Mathf.Min(18, last.magnitude * .4f);
                }
            }
            if (result.Count > 0)
            {
                Vector3 a = result[result.Count - 1], b = lane[0];
                var inDirection = (a - result[result.Count - 2]).normalized;
                var outDirection = (lane[1] - b).normalized;
                var connector = TurnConnector(a, b, inDirection, outDirection, network);
                if (connector == null)
                    throw new InvalidOperationException($"Route {route.id} cannot fit its turn at {from.id}");
                result.AddRange(connector.Skip(1).Take(connector.Length - 2));
            }
            result.AddRange(lane);
        }
        for (int i = 1; i < result.Count; i++)
        {
            int checks = Mathf.Max(1, Mathf.CeilToInt(Vector3.Distance(result[i - 1], result[i]) / .4f));
            for (int j = 0; j <= checks; j++)
            {
                var point = Vector3.Lerp(result[i - 1], result[i], j / (float)checks);
                if (!network.IsDrivable(point, .55f))
                    throw new InvalidOperationException($"Route {route.id} leaves asphalt near {point} at sample {i}");
            }
        }
        route.samples = result.ToArray();
    }

    static float ArterialLaneOffset(bool outsideLane) => outsideLane ? 4.875f : 1.625f;

    static Vector3[] LaneSamples(Arm arm, bool outsideLane = false)
    {
        var sections = arm.atStart ? arm.street.sections.AsEnumerable() : arm.street.sections.AsEnumerable().Reverse();
        float side = arm.atStart ? 1 : -1;
        float arterialOffset = ArterialLaneOffset(outsideLane);
        return sections.Select(sample => sample.At(side * (arm.street.lanesPerDirection == 2 ? arterialOffset : sample.halfWidth / 2))).ToArray();
    }

    static Vector3[] TurnConnector(Vector3 from, Vector3 to, Vector3 entry, Vector3 exit, CityRoadNetwork network)
    {
        // Wider turns stay on the incoming heading until nearer the centre of the junction.
        Vector3[] widest = null;
        foreach (float fraction in new[] { .46f, .54f, .62f, .7f })
        {
            float handle = Vector3.Distance(from, to) * fraction;
            var control = new[] { from, from + entry * handle, to - exit * handle, to };
            var samples = Enumerable.Range(0, 25).Select(i => Bezier(control, i / 24f)).ToArray();
            var checks = samples.Concat(samples.Zip(samples.Skip(1), (a, b) => (a + b) / 2)).ToArray();
            if (checks.All(p => network.IsDrivable(p, 1.07f))) return samples;
            if (checks.All(p => network.IsDrivable(p, .55f))) widest = samples;
        }
        return widest;
    }

    static Vector3 Bezier(Vector3[] points, float t)
    {
        Vector3 a = Vector3.Lerp(points[0], points[1], t);
        Vector3 b = Vector3.Lerp(points[1], points[2], t);
        return points.Length == 3 ? Vector3.Lerp(a, b, t) :
            Vector3.Lerp(Vector3.Lerp(a, b, t), Vector3.Lerp(b, Vector3.Lerp(points[2], points[3], t), t), t);
    }

    static CityRoadArea Area(Vector3[] points) => new CityRoadArea
    {
        boundary = points,
        bounds = Rect.MinMaxRect(points.Min(p => p.x), points.Min(p => p.z), points.Max(p => p.x), points.Max(p => p.z))
    };

    static Transform Box(Transform parent, string name, Vector3 position, Vector3 size, Material material)
    {
        var obj = GameObject.CreatePrimitive(PrimitiveType.Cube);
        obj.name = name;
        obj.transform.SetParent(parent, false);
        obj.transform.position = position;
        obj.transform.localScale = size;
        obj.GetComponent<MeshRenderer>().sharedMaterial = material;
        Object.DestroyImmediate(obj.GetComponent<Collider>());
        return obj.transform;
    }

    static Material Material(string name) => AssetDatabase.LoadAssetAtPath<Material>(GridMaterials + name + ".mat");

    static Mesh SaveSurface(string name, GridRoadGeometry.Surface surface)
    {
        string path = Root + "/" + name + ".asset";
        var mesh = AssetDatabase.LoadAssetAtPath<Mesh>(path);
        if (!mesh)
        {
            mesh = surface.Mesh(name);
            AssetDatabase.CreateAsset(mesh, path);
            return mesh;
        }
        // Rebuild the live vertex buffer too, so this editor can render the changed roads before reopening.
        mesh.Clear(false);
        mesh.SetVertices(surface.vertices);
        mesh.SetTriangles(surface.triangles, 0);
        mesh.SetUVs(0, surface.uv);
        mesh.RecalculateNormals();
        mesh.RecalculateBounds();
        EditorUtility.SetDirty(mesh);
        return mesh;
    }

    static T Save<T>(T asset, string path) where T : Object
    {
        var existing = AssetDatabase.LoadAssetAtPath<T>(path);
        if (!existing) { AssetDatabase.CreateAsset(asset, path); return asset; }
        EditorUtility.CopySerialized(asset, existing);
        EditorUtility.SetDirty(existing);
        Object.DestroyImmediate(asset);
        return existing;
    }

    void Capture(RideTestSession session)
    {
        foreach (var camera in Object.FindObjectsByType<Camera>(FindObjectsSortMode.None)) camera.enabled = false;
        foreach (var mirror in session.GetComponentsInChildren<RideMirror>(true)) mirror.enabled = false;
        RenderSettings.fog = false;
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/overview.png", World(382, -43) + new Vector3(0, 625, -17), World(382, -43), 54, 1100);
        RenderSettings.fog = true;
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/two-turns.png", World(128, -2.35f) + Vector3.up * 1.38f,
            World(202, 4) + Vector3.up * 2, 64);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/right-turns.png", World(210.4f, 54) + Vector3.up * 1.38f,
            World(214, 134) + Vector3.up * 2, 68);
        CaptureSignals();
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/south-market.png", World(446, -262) + Vector3.up * 1.38f,
            World(387, -268) + Vector3.up * 2, 60);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/fire-alley.png", passageCamera, passageTarget, 61);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/west-corner-main.png",
            World(79, 4.875f) + Vector3.up * 1.38f, World(55, 12) + Vector3.up * 3.7f, 60);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/west-corner-side.png",
            World(29, -.8f) + Vector3.up * 1.38f, World(53, 14) + Vector3.up * 3.8f, 62);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/alley-flush.png",
            World(177.5f, 79.1f) + Vector3.up * 1.38f, World(201, 82) + Vector3.up * 2.5f, 67);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/alley-drain.png",
            World(209.4f, 103.5f) + Vector3.up * 1.38f, World(213, 127) + Vector3.up * 2.4f, 67);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/north-alleys.png",
            World(251, 182) + new Vector3(0, 85, -22), World(276, 183), 49);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/north-alleys-eye.png",
            World(249, 161.85f) + Vector3.up * 1.38f, World(278, 165) + Vector3.up * 2.1f, 67);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/east-south-alley-mouth.png",
            World(324.8f, 170.4f) + Vector3.up * 1.38f, World(310, 163.5f) + Vector3.up * 2, 73);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/east-north-alley-mouth.png",
            World(335.2f, 193.8f) + Vector3.up * 1.38f, World(314, 194) + Vector3.up * 2, 67);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/east-choices.png",
            World(394, 195) + new Vector3(-12, 140, -44), World(378, 193), 48);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/north-crosslink.png",
            World(275, 192.4f) + Vector3.up * 1.38f, World(293, 192.8f) + Vector3.up * 1.8f, 71);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/review-connector.png",
            World(207.5f, 117.7f) + Vector3.up * 1.38f, World(187, 125.8f) + Vector3.up * 2.2f, 68);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/north-street-detail.png",
            World(226, 136.7f) + Vector3.up * 1.38f, World(256, 142) + Vector3.up * 1.95f, 67);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/upper-revised.png",
            World(226, 155) + new Vector3(0, 150, -30), World(226, 152), 45);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/school-front.png",
            World(395.5f, 152.9f) + Vector3.up * 1.38f, World(395.5f, 117) + Vector3.up * 2.1f, 68);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/school-approach.png",
            World(372, 149.1f) + Vector3.up * 1.38f, World(400, 141) + Vector3.up * 2, 66);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/central-blocks.png",
            World(331, 118) + new Vector3(-8, 220, -30), World(331, 111), 50);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/school-rear.png",
            World(384.5f, 50.35f) + Vector3.up * 1.38f, World(399, 57) + Vector3.up * 1.65f, 70);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/school-rear-overhead.png",
            World(392, 51) + new Vector3(0, 100, -10), World(392, 70), 51);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/block-lanes.png",
            World(344, 19) + new Vector3(0, 222, -12), World(344, 32), 53);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/block-lanes-eye.png",
            World(286.5f, 24) + Vector3.up * 1.38f, World(281.5f, 44) + Vector3.up * 1.6f, 68);
        RenderSettings.fog = false;
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/south-overhead.png",
            World(352, -132) + new Vector3(0, 506, -.1f), World(352, -132), 55, 720);
        RenderSettings.fog = true;
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/south-west-eye.png",
            World(139, -117.5f) + Vector3.up * 1.38f, World(155, -113) + Vector3.up * 7, 72);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/south-centre-eye.png",
            World(347.5f, -13) + Vector3.up * 1.38f, World(360, -36) + Vector3.up * 6, 73);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/south-river-eye.png",
            World(482, -196.4f) + Vector3.up * 1.38f, World(515, -187) + Vector3.up * 8, 72);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/south-offset-overhead.png",
            World(352, -52) + new Vector3(0, 223, -8), World(352, -58), 55);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/south-offset-eye.png",
            World(332.3f, -49.7f) + Vector3.up * 1.38f, World(353, -45) + Vector3.up * 1.5f, 72);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/west-infill.png", World(124, 66) + new Vector3(0, 180, -28), World(124, 62), 48);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/west-approach.png",
            World(65, 31.9f) + Vector3.up * 1.38f, World(100, 31) + Vector3.up * 1.6f, 68);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/residential-parking.png",
            World(277, 81.5f) + Vector3.up * 1.38f, World(289, 80.5f) + Vector3.up * .8f, 66);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/residential-red-corner.png",
            World(213.1f, 111) + Vector3.up * 1.38f, World(203, 120.5f) + Vector3.up * .55f, 73);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/residential-red-straight.png",
            World(193, 123.6f) + Vector3.up * 1.38f, World(163, 133.5f) + Vector3.up * 1.10f, 67);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/filled-row-gap.png",
            World(172, 43) + Vector3.up * 1.38f, World(173, 51) + Vector3.up * 2, 70);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/filled-low-corner.png",
            World(201, 43.3f) + Vector3.up * 1.38f, World(214, 39) + Vector3.up * 1.9f, 72);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/filled-signal-corner.png",
            World(206.87f, 84.25f) + Vector3.up * 1.38f, World(208, 63) + Vector3.up * 1.9f, 73);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/filled-east-bend.png",
            World(376.5f, 191.8f) + Vector3.up * 1.38f, World(385.5f, 191.4f) + Vector3.up * 1.6f, 66);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/filled-school-bend.png",
            World(350.5f, 90) + Vector3.up * 1.38f, World(348.1f, 109) + Vector3.up * 1.85f, 67);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/pocket-west-walk.png",
            World(95.2f, 71.6f) + Vector3.up * 1.38f, World(96.9f, 66.2f) + Vector3.up * 1.90f, 72);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/pocket-school-street.png",
            World(351.6f, 150.7f) + Vector3.up * 1.38f, World(354.5f, 159.2f) + Vector3.up * 2.25f, 70);
        CaptureApartmentScale(session);
    }
}
