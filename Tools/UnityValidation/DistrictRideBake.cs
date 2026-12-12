using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AIT.Riding;
using AIT.Riding.Authoring;
using AIT.Riding.Editor;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

public static class DistrictRideBake
{
    public const string RideScene = RideScenes.DistrictRidePath;
    const string Templates = "Assets/MotorSimulatorAssets/DistrictTemplates";
    const string Output = "Assets/MotorSimulatorAssets/DistrictRideGenerated";
    const string Report = "Personal/DistrictAuthoring/build-result.txt";

    public static void Build()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Report));
        try
        {
            var scene = EditorSceneManager.OpenScene(DistrictEditorWindow.AuthoringScene);
            var draft = scene.GetRootGameObjects().Select(root => root.GetComponent<DistrictDraft>()).Single(value => value);
            var layout = DistrictGeometry.Build(draft);
            if (layout.issues.Count != 0) throw new InvalidOperationException(string.Join("\n", layout.issues.Select(issue => issue.text)));
            if (layout.roads.Count == 0) throw new InvalidOperationException("請先畫一段道路。");
            var signalLayouts = draft.signalPlans.Where(plan => plan.enabled)
                .Select(plan => DistrictSignalLayout.ForPlan(draft, layout, plan)).ToArray();
            var unsignalizedLayouts = DistrictSignalLayout.ForPriorityControl(draft, layout).ToArray();
            var conflicts = signalLayouts.Concat(unsignalizedLayouts).SelectMany(value => value.findings)
                .Where(finding => finding.blocking).ToArray();
            if (conflicts.Length != 0) throw new InvalidOperationException(string.Join("\n", conflicts.Select(finding => finding.text)));
            BuildScene(scene, layout, signalLayouts, unsignalizedLayouts, draft.buildings);
            File.WriteAllText(Report, $"PASS\n{layout.roads.Count} streets, {layout.junctions.Count} junctions.");
        }
        catch (Exception error)
        {
            File.WriteAllText(Report, "FAIL\n" + error.Message);
            throw;
        }
    }

    static void BuildScene(Scene authoring, DistrictGeometry layout, DistrictSignalLayout[] signalLayouts,
        DistrictSignalLayout[] unsignalizedLayouts, IReadOnlyList<DistrictBuilding> buildings)
    {
        Directory.CreateDirectory(Output);
        AssetDatabase.Refresh();
        var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
        SceneManager.SetActiveScene(scene);
        ConfigureLight();
        var roadRoot = new GameObject("District ride preview");
        var areas = new List<CityRoadArea>();
        var boundary = new List<Vector3>();
        var paving = DistrictPavement.Build(layout, Area, Boundary);
        foreach (var layer in paving) AddSurface(roadRoot, layer);
        var measures = layout.roads.SelectMany(road => road.sections.Skip(1).SelectMany((section, i) =>
            new[] { World(road.sections[i].point), World(section.point) })).ToArray();

        var network = ScriptableObject.CreateInstance<CityRoadNetwork>();
        network.networkId = "district-editor";
        network.authoredRoadAreas = areas.ToArray();
        network.roadBarrierEndpoints = boundary.ToArray();
        network = Save(network, "RoadNetwork.asset");
        var roadChoice = Environment.GetEnvironmentVariable("AIT_DISTRICT_START_ROAD");
        var approachChoice = Environment.GetEnvironmentVariable("AIT_DISTRICT_START_APPROACH");
        var approach = signalLayouts.Concat(unsignalizedLayouts).SelectMany(value => value.approaches)
            .FirstOrDefault(value => value.Id == approachChoice);
        var (selected, origin, direction) = StartPose(layout, roadChoice, approach);
        var spawnPoint = World(origin);
        if (!network.IsDrivable(spawnPoint, .35f)) throw new InvalidOperationException("選取街段的起點缺少可騎空間。");
        var course = roadRoot.AddComponent<RideTestCourse>();
        course.streetSegmentEndpoints = measures;
        course.stages = new[] { new RideTestStage
        {
            name = "街區編輯試騎", freeRoam = true, spawnPosition = spawnPoint,
            spawnYaw = Quaternion.LookRotation(World(direction)).eulerAngles.y,
            centreline = (approach?.atStart == true ? selected.sections.Reverse() : selected.sections)
                .Select(section => World(section.point)).ToArray()
        } };
        var ride = Object.Instantiate(Template<RideTestSession>("RideRig").gameObject);
        ride.name = "Ride rig";
        SceneManager.MoveGameObjectToScene(ride, scene);
        var session = ride.GetComponent<RideTestSession>();
        session.course = course;
        session.roadNetwork = network;
        session.worldStreamer = null;
        session.districtMap = null;
        session.vehicleRoot.SetPositionAndRotation(spawnPoint, Quaternion.Euler(0, course.stages[0].spawnYaw, 0));
        BuildSignals(roadRoot.transform, session, signalLayouts);
        foreach (var junction in unsignalizedLayouts)
        {
            var data = new GameObject(junction.Id + " · Stop control").AddComponent<DistrictUnsignalizedJunction>();
            data.transform.SetParent(roadRoot.transform, false);
            data.junctionId = junction.Id;
            data.approaches = junction.approaches.Select(BakeApproachData).ToArray();
            data.movements = junction.movements.Select(BakeMovement).ToArray();
        }
        var obstacles = BuildBuildings(roadRoot.transform, buildings);
        var walkMap = DistrictWalkBake.BakeSurface(paving, obstacles);
        var navigation = DistrictTrafficBake.Build(roadRoot.transform, session, layout, signalLayouts,
            unsignalizedLayouts, network, obstacles, walkMap, out var parking);
        DistrictWalkBake.Build(roadRoot.transform, session, roadRoot.GetComponentInChildren<DistrictTrafficFlow>(),
            layout, walkMap, obstacles.Where(obstacle => !obstacle.movingParking).ToArray(), parking,
            File.GetLastWriteTimeUtc(authoring.path).Ticks, signalLayouts);
        DistrictNavigationBake.Build(roadRoot, session, layout, buildings, navigation, Output);
        EditorSceneManager.CloseScene(authoring, true);
        SceneManager.SetActiveScene(scene);
        AssetDatabase.SaveAssets();
        if (!EditorSceneManager.SaveScene(scene, RideScene)) throw new IOException("無法儲存試騎場景。");

        void Area(params Vector2[] points)
        {
            var world = points.Select(p => World(p)).ToArray();
            areas.Add(new CityRoadArea
            {
                boundary = world,
                bounds = Rect.MinMaxRect(points.Min(p => p.x), points.Min(p => p.y), points.Max(p => p.x), points.Max(p => p.y))
            });
        }

        void Boundary(Vector2 a, Vector2 b) { boundary.Add(World(a)); boundary.Add(World(b)); }
    }

    internal static T Template<T>(string name) where T : Component
    {
        string path = $"{Templates}/{name}.prefab";
        var asset = AssetDatabase.LoadAssetAtPath<GameObject>(path);
        if (!asset || !asset.TryGetComponent<T>(out var component))
            throw new InvalidOperationException($"缺少街區範本 {path}（{typeof(T).Name}）。");
        return component;
    }

    internal static (DistrictGeometry.Road road, Vector2 point, Vector2 forward) StartPose(DistrictGeometry layout,
        string roadChoice, DistrictSignalLayout.Approach approach)
    {
        var road = approach?.road ?? layout.roads.FirstOrDefault(item => item.street.id == roadChoice) ?? layout.roads[0];
        DistrictCurve.Section section;
        int direction = approach?.atStart == true ? -1 : 1;
        if (approach == null)
        {
            float usable = road.curve.Length - road.startTrim - road.endTrim;
            section = road.curve.AtDistance(road.startTrim + Mathf.Min(7, usable / 3));
        }
        else
        {
            var stop = approach.Find(approach.StopLineId, DistrictMarkKind.StopLine);
            float distance = stop == null ? 0 : approach.FromMouth(stop.station);
            section = road.curve.AtDistance(approach.Station(Mathf.Min(distance + 6, approach.Available * .92f)));
        }
        float lateral = road.street.Shared ? section.width * .19f : road.street.LaneWidth(section.width) * (road.street.LaneCount / 2 - .5f);
        return (road, section.At(direction * lateral), direction * section.forward);
    }

    static List<DistrictPlacedObstacle> BuildBuildings(Transform parent, IReadOnlyList<DistrictBuilding> buildings)
    {
        var obstacles = new List<DistrictPlacedObstacle>();
        if (buildings.Count == 0) return obstacles;
        var root = new GameObject("Buildings");
        root.transform.SetParent(parent, false);
        var materials = new Dictionary<string, Material>();
        foreach (var building in buildings)
        {
            var model = DistrictBuildingModel.Find(building.model);
            if (model?.Available != true)
                throw new InvalidOperationException($"{building.id} 找不到建築素材「{model?.label ?? building.model}」。");
            var visual = model.CreateVisual(root.transform, building.id + " · " + model.label, building: building,
                saveMaterial: SaveMaterial);
            DistrictBuildingModel.SetPose(visual.transform, building);
            var obstacle = new DistrictPlacedObstacle(building, model) { visual = visual };
            obstacles.Add(obstacle);
            if (obstacle.parked)
            {
                visual.AddComponent<RideParkedVehicle>();
                var collider = visual.AddComponent<BoxCollider>();
                collider.center = obstacle.localBounds.center;
                collider.size = obstacle.localBounds.size;
            }
            var filters = visual.GetComponentsInChildren<MeshFilter>()
                .Where(filter => filter.sharedMesh && !AssetDatabase.Contains(filter.sharedMesh)).ToArray();
            for (int i = 0; i < filters.Length; i++)
            {
                var filter = filters[i];
                string name = model.IsCorner ? "Corner " + building.id :
                    filter.name == DistrictFacadeDetails.ObjectName ? "Facade " + building.id :
                    model.IsPencil ? $"Pencil {building.id} {i + 1}" : $"Depth {building.id} {i + 1}";
                filter.sharedMesh.name = name;
                filter.sharedMesh = Save(filter.sharedMesh, name + ".asset");
            }
        }
        return obstacles;

        Material SaveMaterial(Material material)
        {
            string name = material.name;
            if (materials.TryGetValue(name, out var saved))
            {
                Object.DestroyImmediate(material);
                return saved;
            }
            return materials[name] = Save(material, name + ".mat");
        }
    }

    static DistrictSignalController.Movement BakeMovement(DistrictSignalLayout.Movement movement) => new()
    {
        id = movement.definition.id, entry = movement.entry.Id, exit = movement.exit.Id,
        entryLane = movement.definition.entryLane, exitLane = movement.definition.exitLane, width = movement.definition.width,
        path = movement.path.Select(World).ToArray(), conflicts = movement.conflicts
    };

    static DistrictSignalController.Approach BakeApproachData(DistrictSignalLayout.Approach approach)
    {
        var stop = approach.Find(approach.StopLineId, DistrictMarkKind.StopLine);
        var data = new DistrictSignalController.Approach
        {
            id = approach.Id, street = approach.road.street.id, forward = !approach.atStart, lanes = approach.Lanes,
            group = approach.settings?.group ?? DistrictSignalGroup.Unassigned, stopId = stop?.id,
            queueId = approach.settings?.queueBox, crosswalkId = approach.settings?.crosswalk,
            lamps = Array.Empty<Renderer>()
        };
        if (stop != null)
        {
            var p = DistrictPaintGeometry.Locate(approach.road, stop);
            data.stopStart = World(p.At(-p.width / 2, 0));
            data.stopEnd = World(p.At(p.width / 2, 0));
        }
        return data;
    }

    static void BuildSignals(Transform parent, RideTestSession session, DistrictSignalLayout[] layouts)
    {
        if (layouts.Length == 0) return;
        const string Models = "Assets/MotorSimulatorAssets/Models/TrafficSignals/";
        var casing = AssetDatabase.LoadAssetAtPath<Mesh>(Models + "SignalHousing.asset");
        var lenses = AssetDatabase.LoadAssetAtPath<Mesh>(Models + "SignalLens.asset");
        var dark = AssetDatabase.LoadAssetAtPath<Material>(Models + "SignalHousing.mat");
        var metal = AssetDatabase.LoadAssetAtPath<Material>(Models + "SignalGalvanized.mat");
        var shader = Shader.Find("AIT/City Signal");
        if (!casing || !lenses || !dark || !metal || !shader)
            throw new InvalidOperationException("找不到既有橫式交通燈箱素材或號誌著色器。");
        var lights = Save(new Material(shader) { name = "District signal lenses" }, "Signal Lens.mat");

        foreach (var layout in layouts)
        {
            var controller = new GameObject(layout.Id + " · Traffic signals").AddComponent<DistrictSignalController>();
            controller.transform.SetParent(parent, false);
            controller.junctionId = layout.Id;
            controller.session = session;
            controller.phaseA = layout.plan.phaseA;
            controller.phaseB = layout.plan.phaseB;
            controller.phaseC = layout.plan.phaseC;
            controller.phaseD = layout.plan.phaseD;
            controller.offset = layout.plan.offset;
            controller.approaches = layout.approaches.Select(BakeApproach).ToArray();
            controller.movements = layout.movements.Select(BakeMovement).ToArray();
            controller.ResetCycle();

            DistrictSignalController.Approach BakeApproach(DistrictSignalLayout.Approach approach)
            {
                var settings = approach.settings;
                var data = BakeApproachData(approach);
                var heads = new List<Renderer>();
                var arm = new GameObject(approach.Label);
                arm.transform.SetParent(controller.transform, false);
                if (settings.near.enabled) heads.Add(Head(false, settings.near));
                if (settings.far.enabled) heads.Add(Head(true, settings.far));
                data.lamps = heads.ToArray();
                return data;

                Renderer Head(bool far, DistrictSignalHead headSettings)
                {
                    var mount = layout.Locate(approach, headSettings, far);
                    var support = new GameObject(far ? "Far signal" : "Near signal");
                    support.transform.SetParent(arm.transform, false);
                    var pole = World(mount.pole);
                    var lamp = DistrictGeometry.World(mount.lamp, mount.height);
                    var poleTop = DistrictGeometry.World(mount.pole, mount.height);
                    if (!mount.sharedPole)
                    {
                        Tube("Pole", pole, poleTop, .16f);
                        if ((poleTop - lamp).sqrMagnitude > .0001f)
                            Tube("Arm", poleTop, DistrictGeometry.World(mount.ArmAttachment, mount.height), .10f);
                    }
                    var head = new GameObject("Horizontal signal head");
                    head.transform.SetParent(support.transform, false);
                    head.transform.SetPositionAndRotation(lamp, Quaternion.LookRotation(World(mount.facing)));
                    Part(head.transform, "Housing with visors", casing, dark);
                    var renderer = Part(head.transform, "Lenses", lenses, lights);
                    renderer.shadowCastingMode = ShadowCastingMode.Off;
                    return renderer;

                    void Tube(string name, Vector3 from, Vector3 to, float diameter)
                    {
                        var part = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
                        part.name = name;
                        Object.DestroyImmediate(part.GetComponent<Collider>());
                        part.transform.SetParent(support.transform, false);
                        part.transform.SetPositionAndRotation((from + to) / 2,
                            Quaternion.FromToRotation(Vector3.up, to - from));
                        part.transform.localScale = new Vector3(diameter, (to - from).magnitude / 2, diameter);
                        part.GetComponent<MeshRenderer>().sharedMaterial = metal;
                    }
                }
            }
        }

        static Renderer Part(Transform parent, string name, Mesh mesh, Material material)
        {
            var part = new GameObject(name);
            part.transform.SetParent(parent, false);
            part.AddComponent<MeshFilter>().sharedMesh = mesh;
            var renderer = part.AddComponent<MeshRenderer>();
            renderer.sharedMaterial = material;
            return renderer;
        }
    }

    static Vector3 World(Vector2 point) => DistrictGeometry.World(point);

    static void AddSurface(GameObject root, DistrictPavement.Layer layer)
    {
        var material = layer.CreateMaterial(Shader.Find("Universal Render Pipeline/Lit"));
        var mesh = Save(layer.surface.Mesh(layer.name), layer.name + ".asset");
        var obj = new GameObject(layer.name, typeof(MeshFilter), typeof(MeshRenderer));
        obj.transform.SetParent(root.transform, false);
        obj.GetComponent<MeshFilter>().sharedMesh = mesh;
        obj.GetComponent<MeshRenderer>().sharedMaterial = Save(material, layer.name + ".mat");
    }

    static T Save<T>(T value, string file) where T : Object
    {
        string path = Output + "/" + file;
        var asset = AssetDatabase.LoadAssetAtPath<T>(path);
        if (asset)
        {
            EditorUtility.CopySerialized(value, asset);
            Object.DestroyImmediate(value);
            EditorUtility.SetDirty(asset);
            return asset;
        }
        AssetDatabase.CreateAsset(value, path);
        return value;
    }

    static void ConfigureLight()
    {
        RenderSettings.ambientMode = AmbientMode.Trilight;
        RenderSettings.ambientSkyColor = new Color(.75f, .81f, .85f);
        RenderSettings.ambientEquatorColor = new Color(.45f, .48f, .5f);
        RenderSettings.ambientGroundColor = new Color(.4f, .41f, .37f);
        var sun = new GameObject("Sun").AddComponent<Light>();
        sun.type = LightType.Directional;
        sun.intensity = 1.08f;
        sun.transform.rotation = Quaternion.Euler(46, -32, 0);
        RenderSettings.sun = sun;
    }
}
