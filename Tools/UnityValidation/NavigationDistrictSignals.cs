using System;
using System.Collections.Generic;
using System.Linq;
using AIT.Riding;
using AIT.Riding.Editor;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

public sealed partial class NavigationDistrictBuilder
{
    const float SignalLensRadius = .15f;
    const int SignalLensSides = 24;

    static void ApplySignalCoverage(Layout layout)
    {
        var school = new HashSet<string>(layout.schoolSignalJunctions);
        foreach (var node in layout.junctions)
        {
            if (node.Signalized || node.arms.Count < 3) continue;
            if (!school.Contains(node.id) && !node.arms.Any(arm => arm.Port.halfWidth >= 3.5f)) continue;
            var primary = node.arms.OrderByDescending(arm => arm.Port.halfWidth).First();
            var continuation = node.arms.Where(arm => arm != primary)
                .OrderByDescending(arm => arm.Port.halfWidth -
                    2 * Vector3.Dot(arm.Port.forward, primary.Port.forward)).First();
            node.phaseA = new[] { primary.Other.id, continuation.Other.id };
            node.signalOffset = Mathf.Repeat(node.x * .19f + node.north * .13f, 46);
        }
    }

    sealed class SignalMast
    {
        public Vector3 foot, towardRoad;
        public bool compact;
        public List<SignalHead> heads = new List<SignalHead>();
    }

    readonly struct SignalHead
    {
        public readonly Arm approach;
        public readonly Vector3 centre, facing;
        public readonly bool near, overhead;

        public SignalHead(Arm approach, Vector3 centre, Vector3 facing, bool near, bool overhead)
        {
            this.approach = approach;
            this.centre = centre;
            this.facing = facing;
            this.near = near;
            this.overhead = overhead;
        }
    }

    public static void RunSignalRefresh()
    {
        var layout = ReadLayout(out var byId);
        var nodes = layout.junctions.Where(node => node.Signalized).ToArray();
        var scene = EditorSceneManager.OpenScene(RideScenes.NavigationDistrictPath);
        var runtime = Object.FindFirstObjectByType<CityRoadRuntime>();
        if (!runtime || !runtime.session || !runtime.network)
            throw new InvalidOperationException("The saved district has no road runtime.");
        string path = Output + "/paths.json";
        var report = JsonUtility.FromJson<Layout>(System.IO.File.ReadAllText(path));
        RemoveLegacySignalPaint(nodes);
        new NavigationDistrictBuilder().BuildSignals(runtime.transform, nodes, runtime.session, SignalKeepClear(report));
        if (runtime.GetComponentInChildren<DistrictTrafficFlow>())
            BuildDistrictTraffic(scene, runtime, layout, byId);
        EditorSceneManager.SaveScene(scene);
        AssetDatabase.SaveAssets();
        foreach (var node in report.junctions)
        {
            node.phaseA = byId[node.id].phaseA;
            node.signalOffset = byId[node.id].signalOffset;
        }
        report.schoolSignalJunctions = layout.schoolSignalJunctions;
        System.IO.File.WriteAllText(path, JsonUtility.ToJson(report, true));
        CaptureSignals();
    }

    static CityRoadArea[] SignalKeepClear(Layout layout) => layout.builtPlots.Concat(
        layout.openSpaces.Where(space => space.id == "school-yard").Select(space => Area(space.Footprint()))).ToArray();

    void BuildSignals(Transform parent, Node[] nodes, RideTestSession session, CityRoadArea[] keepClear)
    {
        var runtime = parent.GetComponent<CityRoadRuntime>();
        if (!runtime) runtime = parent.gameObject.AddComponent<CityRoadRuntime>();
        var existing = (runtime.junctions ?? Array.Empty<CityJunction>()).ToDictionary(junction => junction.name);
        runtime.session = session;
        runtime.network = session.roadNetwork;
        runtime.junctions = new CityJunction[nodes.Length];
        CreateSurfaceMaterial("SignalHousing", new Color32(37, 55, 50, 255));
        CreateSurfaceMaterial("SignalGalvanized", new Color32(135, 145, 144, 255));
        var housing = SaveSurface("SignalHousing", BuildSignalHousing());
        var lenses = Save(BuildSignalLens(), Root + "/SignalLens.asset");
        var installed = new List<(SignalHead head, CityRoadArea outline)>();
        int heads = 0, shared = 0;
        for (int i = 0; i < nodes.Length; i++)
        {
            var node = nodes[i];
            if (node.arms.Count < 3 || node.phaseA.Length >= node.arms.Count ||
                node.phaseA.Distinct().Count() != node.phaseA.Length ||
                node.phaseA.Any(id => !node.arms.Any(arm => arm.Other.id == id)))
                throw new InvalidOperationException("Invalid signal approach groups at " + node.id);
            string name = node.id + " signals";
            if (!existing.TryGetValue(name, out var controller))
            {
                var root = new GameObject(name);
                root.transform.SetParent(parent, false);
                controller = root.AddComponent<CityJunction>();
            }
            var junction = controller.transform;
            for (int j = junction.childCount - 1; j >= 0; j--)
            {
                var child = junction.GetChild(j);
                if (child.GetComponent<CitySignalView>() || child.name == "Galvanized masts and brackets")
                    Object.DestroyImmediate(child.gameObject);
            }
            controller.session = session;
            controller.signalControlled = true;
            controller.phaseOffsetSeconds = node.signalOffset;
            runtime.junctions[i] = controller;

            var masts = PlaceSignalHeads(node, runtime.network, keepClear, installed);
            var supports = new GridRoadGeometry.Surface();
            foreach (var mast in masts)
            {
                if (mast.heads.Count > 1) shared++;
                BuildSignalMast(supports, mast);
                foreach (var head in mast.heads)
                {
                    var lamps = new GameObject((head.near ? "Signal near " : "Signal far ") + head.approach.Other.id);
                    lamps.transform.SetParent(junction, false);
                    lamps.transform.SetPositionAndRotation(head.centre, Quaternion.LookRotation(head.facing));
                    lamps.transform.localScale = Vector3.one * (head.overhead ? 1 : 5f / 6);
                    SignalPart(lamps.transform, "Signal head housing and hoods", housing, surfaceMaterials["SignalHousing"]);
                    lamps.AddComponent<MeshFilter>().sharedMesh = lenses;
                    var renderer = lamps.AddComponent<MeshRenderer>();
                    renderer.shadowCastingMode = ShadowCastingMode.Off;
                    bool phaseA = node.phaseA.Contains(head.approach.Other.id);
                    var colour = controller.ReadSignal(phaseA);
                    renderer.sharedMaterial = Material(colour == PreviewSignalColour.Green ? "SignalGreen" : "SignalRed");
                    var block = new MaterialPropertyBlock();
                    block.SetFloat("_Phase", (int)colour);
                    renderer.SetPropertyBlock(block);
                    var view = lamps.AddComponent<CitySignalView>();
                    view.lamps = renderer;
                    view.node = i;
                    view.northSouth = phaseA;
                    heads++;
                }
            }
            SignalPart(junction, "Galvanized masts and brackets", SaveSurface(node.id + "-SignalSupports", supports),
                surfaceMaterials["SignalGalvanized"]);
        }
        var paint = parent.Find("Controlled stop lines and crossings");
        if (paint) Object.DestroyImmediate(paint.gameObject);
        SignalPart(parent, "Controlled stop lines and crossings",
            SaveSurface("SignalRoadMarkings", SignalPaint(nodes, includeLegacyYield: false)), Material("White"));
        Debug.Log($"District signal plan: {nodes.Length} junctions, {heads} heads, {shared} shared masts.");
    }

    static List<SignalMast> PlaceSignalHeads(Node node, CityRoadNetwork network, CityRoadArea[] keepClear,
        List<(SignalHead head, CityRoadArea outline)> installed)
    {
        var masts = new List<SignalMast>();
        var nearMasts = new Dictionary<Arm, SignalMast>();
        bool PointClear(Vector3 p) => !network.IsDrivable(p) && !keepClear.Any(plot =>
            plot.bounds.Contains(new Vector2(p.x, p.z)) && CityRoadNetwork.Inside(p, plot.boundary));
        bool FootClear(Vector3 p, float radius = .16f) => PointClear(p) && PointClear(p + radius * Vector3.right) &&
            PointClear(p - radius * Vector3.right) && PointClear(p + radius * Vector3.forward) &&
            PointClear(p - radius * Vector3.forward);
        SignalMast MastAt(SignalMast site)
        {
            var placed = masts.Find(mast => Vector3.Distance(mast.foot, site.foot) < .7f);
            if (placed != null) return placed;
            masts.Add(site);
            return site;
        }
        SignalMast FindShoulder(Arm arm, float side)
        {
            var port = arm.Port;
            float curbOffset = arm.Width(false) + Mathf.Clamp(arm.street.sidewalk * .30f, .19f, .52f);
            var preferred = port.At(side * curbOffset, arm.street.SidewalkHeight) + port.forward * .63f;
            var towardRoad = -side * port.right;
            if (FootClear(preferred)) return new SignalMast { foot = preferred, towardRoad = towardRoad };
            float margin = Mathf.Min(Vector3.Distance(port.centre, node.Centre) * .7f, 6f);
            float reach = Mathf.Min(SignalMarkingSpan(arm) - .18f, 7.5f);
            for (int size = 0; size < 2; size++)
            {
                bool compact = size == 1;
                float best = float.PositiveInfinity;
                Vector3? space = null;
                for (float along = -margin; along <= reach; along += .24f)
                    for (float offset = -.37f; offset <= .64f; offset += .06f)
                    {
                        var candidate = port.At(side * (curbOffset + offset), arm.street.SidewalkHeight) + port.forward * along;
                        float cost = Mathf.Abs(along - .63f) + 3f * Mathf.Abs(offset);
                        if (cost >= best || !FootClear(candidate, compact ? .088f : .16f)) continue;
                        best = cost;
                        space = candidate;
                    }
                if (space.HasValue)
                    return new SignalMast { foot = space.Value, towardRoad = towardRoad, compact = compact };
            }
            return null;
        }

        var rightCurb = node.arms.ToDictionary(arm => arm, arm => FindShoulder(arm, -1));
        var leftCurb = node.arms.ToDictionary(arm => arm, arm => FindShoulder(arm, 1));
        var sites = rightCurb.Values.Concat(leftCurb.Values).Where(site => site != null).ToArray();
        SignalHead FitCurbHead(SignalMast mast, Arm arm, bool near, Vector3 stop = default)
        {
            for (int tier = 0; tier < 3; tier++)
                for (int reach = 0; reach < 5; reach++)
                {
                    var bracket = mast.foot + mast.towardRoad * (.55f + .22f * reach);
                    var facing = near ? arm.Port.forward : Vector3.ProjectOnPlane(stop - bracket, Vector3.up).normalized;
                    var centre = bracket + facing * .69f;
                    centre.y = 4.81f + .37f * tier;
                    var head = new SignalHead(arm, centre, facing, near, overhead: false);
                    if (TryFitSignalHead(head, keepClear, installed)) return head;
                }
            throw new InvalidOperationException($"No clear horizontal signal mount at {node.id} from {arm.Other.id}.");
        }
        foreach (var arm in node.arms)
        {
            var port = arm.Port;
            // Closely built corners can leave only one curb wide enough for a pole.
            var site = rightCurb[arm] ?? leftCurb[arm] ?? sites.Where(other =>
                    Vector3.Dot(other.foot - node.Centre, port.forward) > 1.25f)
                .OrderBy(other => Vector3.Distance(other.foot, port.At(-arm.Width(false)))).FirstOrDefault();
            if (site == null) throw new InvalidOperationException($"No clear near sidewalk at {node.id} from {arm.Other.id}.");
            var near = MastAt(site);
            near.heads.Add(FitCurbHead(near, arm, near: true));
            nearMasts.Add(arm, near);
        }
        foreach (var arm in node.arms)
        {
            var port = arm.Port;
            var stop = port.At(-port.halfWidth * .47f) + port.forward * 4;
            var opposite = node.arms.OrderBy(other => Vector3.Dot(port.forward, other.Port.forward)).First();
            float Depth(Vector3 p) => Vector3.Dot(p - node.Centre, port.forward);
            float Left(Vector3 p) => Vector3.Dot(p - node.Centre, port.right);
            var oppositeFoot = nearMasts[opposite].foot;
            bool aligned = Vector3.Dot(port.forward, opposite.Port.forward) < -.85f && Depth(oppositeFoot) < -1.25f &&
                Left(oppositeFoot) > .3f;
            SignalMast far;
            if (aligned) far = nearMasts[opposite];
            else
            {
                var site = sites.Where(option => Depth(option.foot) < -1.25f).OrderBy(option =>
                    (Left(option.foot) < .2f ? 16 : 0) + Mathf.Abs(Left(option.foot) - port.halfWidth) +
                    .12f * Mathf.Abs(Depth(option.foot)) -
                    (masts.Any(mast => Vector3.Distance(mast.foot, option.foot) < .7f) ? 1.5f : 0)).FirstOrDefault();
                if (site != null) far = MastAt(site);
                else
                {
                    // Closed side of a T: use the verge behind the junction mouth.
                    Vector3? verge = null;
                    for (float depth = 1.4f; depth < 21 && !verge.HasValue; depth += .4f)
                        for (float left = port.halfWidth * .57f; left > -port.halfWidth * .75f; left -= .32f)
                        {
                            var point = node.Centre + port.right * left - port.forward * depth;
                            if (Vector3.Distance(point, stop) < 10 || !FootClear(point)) continue;
                            verge = point;
                            break;
                        }
                    if (!verge.HasValue) throw new InvalidOperationException($"No far signal verge at {node.id} from {arm.Other.id}.");
                    far = MastAt(new SignalMast { foot = verge.Value, towardRoad = port.forward });
                }
            }
            bool overhead = aligned && arm.street.lanesPerDirection == 2 && !far.heads.Any(head => head.overhead);
            SignalHead head;
            if (overhead)
            {
                var farPort = opposite.Port;
                var centre = farPort.At(-farPort.halfWidth * .18f, 5f) + farPort.forward * .63f;
                var facing = Vector3.ProjectOnPlane(stop - centre, Vector3.up).normalized;
                head = new SignalHead(arm, centre, facing, near: false, overhead: true);
                if (!TryFitSignalHead(head, keepClear, installed))
                    throw new InvalidOperationException($"Blocked cantilever signal at {node.id} from {arm.Other.id}.");
            }
            else head = FitCurbHead(far, arm, near: false, stop: stop);
            if (Depth(head.centre) >= 0 || Vector3.Distance(stop, head.centre) < 10)
                throw new InvalidOperationException($"Far signal at {node.id} from {arm.Other.id} is too close to the stop line.");
            far.heads.Add(head);
        }
        return masts;
    }

    static bool TryFitSignalHead(SignalHead head, CityRoadArea[] keepClear,
        List<(SignalHead head, CityRoadArea outline)> installed)
    {
        float scale = head.overhead ? 1 : 5f / 6;
        var right = CityRoadNetwork.Right(head.facing);
        // Include the back plate and the forward-projecting hoods in clearance.
        var outline = Area(Rectangle(head.centre + head.facing * (.02f * scale),
            right * (.55f * scale), head.facing * (.24f * scale)));
        if (keepClear.Any(plot => Overlaps(outline, plot)) ||
            installed.Any(other => Mathf.Abs(head.centre.y - other.head.centre.y) < .35f &&
                Overlaps(outline, other.outline)))
            return false;
        installed.Add((head, outline));
        return true;
    }

    static GridRoadGeometry.Surface SignalPaint(Node[] nodes, bool includeLegacyYield)
    {
        var paint = new NavigationDistrictBuilder();
        foreach (var node in nodes)
            foreach (var arm in node.arms)
            {
                float span = SignalMarkingSpan(arm);
                float scale = includeLegacyYield ? 1 : SignalStopScale(arm);
                paint.MarkApproach(arm, true, scale, crossing: includeLegacyYield || span >= (arm.Other.Signalized ? 5 : 2.5f));
                if (includeLegacyYield && !node.alleyJunction && arm.street.lanesPerDirection == 1)
                    paint.MarkApproach(arm, false);
            }
        return paint.surfaces["White"];
    }

    static float SignalMarkingSpan(Arm arm) =>
        Vector3.Distance(arm.street.sections[0].centre, arm.street.sections[^1].centre);

    static void RemoveLegacySignalPaint(Node[] nodes)
    {
        var white = AssetDatabase.LoadAssetAtPath<Mesh>(Root + "/White.asset");
        var oldMarks = SignalPaint(nodes, includeLegacyYield: true);
        // The old scene baked these quads into White. Match their vertices so
        // only crossing/stop paint at the controlled approaches is replaced.
        static Vector3Int Key(Vector3 p) => Vector3Int.RoundToInt(p * 1000);
        static (Vector3Int, Vector3Int, Vector3Int) TriangleKey(IReadOnlyList<Vector3> points, int a, int b, int c)
            => (Key(points[a]), Key(points[b]), Key(points[c]));
        var remove = new HashSet<(Vector3Int, Vector3Int, Vector3Int)>();
        for (int i = 0; i < oldMarks.triangles.Count; i += 3)
            remove.Add(TriangleKey(oldMarks.vertices, oldMarks.triangles[i], oldMarks.triangles[i + 1], oldMarks.triangles[i + 2]));
        var vertices = white.vertices;
        var indices = white.triangles;
        var keep = new List<int>(indices.Length);
        for (int i = 0; i < indices.Length; i += 3)
            if (!remove.Contains(TriangleKey(vertices, indices[i], indices[i + 1], indices[i + 2])))
            {
                keep.Add(indices[i]);
                keep.Add(indices[i + 1]);
                keep.Add(indices[i + 2]);
            }
        if (keep.Count == indices.Length) return;
        white.SetTriangles(keep, 0);
        EditorUtility.SetDirty(white);
    }

    static void CaptureSignals()
    {
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/signal-junction.png", World(434, -3.7f) + Vector3.up * 1.38f,
            World(498, 0) + Vector3.up * 2, 57);
        var signal = GameObject.Find("east-junction signals").transform.Find("Signal far south-inner-east-top");
        var signalEye = signal.position + signal.forward * 7 - signal.right * 1.3f;
        signalEye.y = 1.38f;
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/signal-detail.png", signalEye, signal.position, 39);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/signal-approach.png", World(182, -4.9f) + Vector3.up * 1.38f,
            World(221, -1.7f) + Vector3.up * 3.4f, 63);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/signal-school-front.png",
            World(390, 149.1f) + Vector3.up * 1.38f, World(417, 152) + Vector3.up * 2.1f, 66);
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/signal-school-rear.png",
            World(383, 50.1f) + Vector3.up * 1.38f, World(413, 55) + Vector3.up * 2.2f, 68);
    }

    static void SignalPart(Transform parent, string name, Mesh mesh, Material material)
    {
        var part = new GameObject(name);
        part.transform.SetParent(parent, false);
        part.AddComponent<MeshFilter>().sharedMesh = mesh;
        part.AddComponent<MeshRenderer>().sharedMaterial = material;
    }

    static GridRoadGeometry.Surface BuildSignalHousing()
    {
        var surface = new GridRoadGeometry.Surface();
        AddSignalCase(surface, Vector2.zero, .46f, .072f, -.216f, -.158f);
        for (int light = 0; light < 3; light++)
        {
            var centre = SignalLensCentre(light);
            AddSignalCase(surface, centre, .177f, .176f, -.175f, .035f);
            for (int side = 0; side < SignalLensSides; side++)
            {
                float a = 360f * side / SignalLensSides, b = 360f * (side + 1) / SignalLensSides;
                Quad(surface, LensPoint(centre, .168f, a, .034f), LensPoint(centre, .168f, b, .034f),
                    LensPoint(centre, .166f, b, .054f), LensPoint(centre, .166f, a, .054f));
                Quad(surface, LensPoint(centre, .166f, a, .054f), LensPoint(centre, .166f, b, .054f),
                    LensPoint(centre, .147f, b, .051f), LensPoint(centre, .147f, a, .051f));
            }
            AddSignalHood(surface, centre);
        }
        return surface;
    }

    static void AddSignalCase(GridRoadGeometry.Surface surface, Vector2 centre, float halfWidth, float halfHeight,
        float rear, float front)
    {
        const float corner = .021f, bevel = .010f;
        Vector3[] Ring(float z, float inset)
        {
            float x = centre.x, y = centre.y, w = halfWidth - inset, h = halfHeight - inset;
            return new[]
            {
                new Vector3(x + w, y - h + corner, z), new Vector3(x + w, y + h - corner, z),
                new Vector3(x + w - corner, y + h, z), new Vector3(x - w + corner, y + h, z),
                new Vector3(x - w, y + h - corner, z), new Vector3(x - w, y - h + corner, z),
                new Vector3(x - w + corner, y - h, z), new Vector3(x + w - corner, y - h, z)
            };
        }

        var rings = new[] { Ring(rear, bevel), Ring(rear + bevel, 0), Ring(front - bevel, 0), Ring(front, bevel) };
        for (int ring = 1; ring < rings.Length; ring++)
            for (int i = 0; i < 8; i++)
            {
                int j = (i + 1) % 8;
                Quad(surface, rings[ring - 1][i], rings[ring - 1][j], rings[ring][j], rings[ring][i]);
            }
        surface.Polygon(new List<Vector3>(rings[^1]), 0);
        var back = new List<Vector3>(rings[0]);
        back.Reverse();
        surface.Polygon(back, 0);
    }

    static void AddSignalHood(GridRoadGeometry.Surface surface, Vector2 centre)
    {
        const float inner = .156f, outer = .166f, baseZ = .049f;
        const int sides = 16;
        float Lip(float angle) => .101f + .154f * Mathf.Max(0, Mathf.Sin(angle * Mathf.Deg2Rad));
        for (int i = 0; i < sides; i++)
        {
            float a = -32 + 244f * i / sides, b = -32 + 244f * (i + 1) / sides;
            Vector3 oa = LensPoint(centre, outer, a, Lip(a)), ob = LensPoint(centre, outer, b, Lip(b));
            Vector3 ia = LensPoint(centre, inner, a, Lip(a)), ib = LensPoint(centre, inner, b, Lip(b));
            Vector3 outerA = LensPoint(centre, outer, a, baseZ), outerB = LensPoint(centre, outer, b, baseZ);
            Vector3 innerA = LensPoint(centre, inner, a, baseZ), innerB = LensPoint(centre, inner, b, baseZ);
            Quad(surface, outerA, outerB, ob, oa);
            Quad(surface, innerB, innerA, ia, ib);
            Quad(surface, oa, ob, ib, ia);
            if (i == 0) Quad(surface, innerA, outerA, oa, ia);
            if (i == sides - 1) Quad(surface, outerB, innerB, ib, ob);
        }
    }

    static Mesh BuildSignalLens()
    {
        var surface = new GridRoadGeometry.Surface();
        var colours = new List<Color>();
        var tint = new[] { new Color(1, .084f, .035f, 0), new Color(1, .57f, .035f, .5f), new Color(.035f, .94f, .31f, 1) };
        for (int light = 0; light < 3; light++)
        {
            int first = surface.vertices.Count;
            var centre = SignalLensCentre(light);
            surface.vertices.Add(new Vector3(centre.x, centre.y, .070f));
            colours.Add(tint[light]);
            for (int ring = 0; ring < 2; ring++)
            {
                float radius = SignalLensRadius * (ring == 0 ? .73f : 1);
                var colour = tint[light];
                if (ring == 1) { colour.r *= .74f; colour.g *= .74f; colour.b *= .74f; }
                for (int side = 0; side < SignalLensSides; side++)
                {
                    surface.vertices.Add(LensPoint(centre, radius, 360f * side / SignalLensSides, ring == 0 ? .062f : .047f));
                    colours.Add(colour);
                }
            }
            for (int side = 0; side < SignalLensSides; side++)
            {
                int a = first + 1 + side, b = first + 1 + (side + 1) % SignalLensSides;
                surface.triangles.AddRange(new[] { first, a, b, a, a + SignalLensSides, b + SignalLensSides,
                    a, b + SignalLensSides, b });
            }
        }
        surface.uv.AddRange(new Vector2[surface.vertices.Count]);
        var mesh = surface.Mesh("Horizontal traffic signal lenses");
        mesh.SetColors(colours);
        return mesh;
    }

    static Vector2 SignalLensCentre(int light)
    {
        // Local +X appears on the left when seen from the front.
        return new Vector2((1 - light) * .368f, 0);
    }

    static Vector3 LensPoint(Vector2 centre, float radius, float angle, float z)
    {
        float radians = angle * Mathf.Deg2Rad;
        return new Vector3(centre.x + Mathf.Cos(radians) * radius, centre.y + Mathf.Sin(radians) * radius, z);
    }

    static void BuildSignalMast(GridRoadGeometry.Surface surface, SignalMast mast)
    {
        var pole = mast.foot;
        var up = Vector3.up;
        float foot = mast.compact ? .085f : .155f;
        SweepSignalTube(surface, Vector3.right, new[] { pole - up * .012f, pole + up * .13f }, new[] { foot, foot - .01f });
        float top = mast.heads.Max(head => head.centre.y) + .15f;
        SweepSignalTube(surface, Vector3.right, new[] { pole + up * .09f, new Vector3(pole.x, top, pole.z) },
            mast.compact ? new[] { .061f, .052f } : new[] { .108f, .075f });
        var overhead = mast.heads.Find(head => head.overhead);
        if (overhead.overhead)
        {
            float height = overhead.centre.y - pole.y;
            var mount = overhead.centre - overhead.facing * .207f;
            var across = Vector3.ProjectOnPlane(mount - pole, up).normalized;
            var side = Vector3.Cross(up, across);
            SweepSignalTube(surface, side, new[] { pole + up * (height - .56f),
                pole + up * (height - .12f) + across * .15f, pole + up * (height + .095f) + across * .48f,
                mount + up * .12f }, new[] { .084f, .078f, .072f, .054f });
            SweepSignalTube(surface, side, new[] { mount - up * .06f, mount + up * .16f }, new[] { .043f, .043f });
        }
        foreach (var head in mast.heads)
        {
            if (head.overhead) continue;
            var poleAtHead = new Vector3(pole.x, head.centre.y, pole.z);
            var mount = head.centre - head.facing * .17f;
            var across = (mount - poleAtHead).normalized;
            var side = Vector3.Cross(up, across);
            SweepSignalTube(surface, side, new[] { poleAtHead - up * .20f,
                poleAtHead - up * .05f + across * .12f, mount }, new[] { .050f, .044f, .036f });
        }
    }

    static void SweepSignalTube(GridRoadGeometry.Surface surface, Vector3 side, Vector3[] points, float[] radii)
    {
        const int sides = 12;
        int first = surface.vertices.Count;
        for (int ring = 0; ring < points.Length; ring++)
        {
            var tangent = (points[Mathf.Min(ring + 1, points.Length - 1)] - points[Mathf.Max(ring - 1, 0)]).normalized;
            var up = Vector3.Cross(tangent, side).normalized;
            for (int i = 0; i < sides; i++)
            {
                float angle = 2 * Mathf.PI * i / sides;
                surface.vertices.Add(points[ring] + (side * Mathf.Cos(angle) + up * Mathf.Sin(angle)) * radii[ring]);
                surface.uv.Add(Vector2.zero);
            }
        }
        for (int ring = 1; ring < points.Length; ring++)
            for (int i = 0; i < sides; i++)
            {
                int a = first + (ring - 1) * sides + i, b = first + (ring - 1) * sides + (i + 1) % sides;
                surface.triangles.AddRange(new[] { a, b, b + sides, a, b + sides, a + sides });
            }
        int last = first + (points.Length - 1) * sides;
        for (int i = 1; i < sides - 1; i++)
            surface.triangles.AddRange(new[] { first, first + i + 1, first + i, last, last + i, last + i + 1 });
    }

    static void Quad(GridRoadGeometry.Surface surface, Vector3 a, Vector3 b, Vector3 c, Vector3 d)
    {
        int first = surface.vertices.Count;
        surface.vertices.AddRange(new[] { a, b, c, d });
        surface.uv.AddRange(new Vector2[4]);
        surface.triangles.AddRange(new[] { first, first + 1, first + 2, first, first + 2, first + 3 });
    }
}
