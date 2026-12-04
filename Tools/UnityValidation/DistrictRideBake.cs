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
    public const string RideScene = "Assets/Scenes/DistrictRide.unity";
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
            var signalLayouts = draft.signalPlans.Where(plan => plan.enabled).Select(plan =>
            {
                var node = draft.FindNode(plan.node);
                if (node == null) throw new InvalidOperationException(plan.node + " 的號誌找不到路口。");
                return new DistrictSignalLayout(draft, layout, node);
            }).ToArray();
            var conflicts = signalLayouts.SelectMany(value => value.findings).Where(finding => finding.blocking).ToArray();
            if (conflicts.Length != 0) throw new InvalidOperationException(string.Join("\n", conflicts.Select(finding => finding.text)));
            BuildScene(scene, layout, signalLayouts, draft.buildings);
            File.WriteAllText(Report, $"PASS\n{layout.roads.Count} streets, {layout.junctions.Count} junctions.");
        }
        catch (Exception error)
        {
            File.WriteAllText(Report, "FAIL\n" + error.Message);
            throw;
        }
    }

    static void BuildScene(Scene authoring, DistrictGeometry layout, DistrictSignalLayout[] signalLayouts,
        IReadOnlyList<DistrictBuilding> buildings)
    {
        Directory.CreateDirectory(Output);
        AssetDatabase.Refresh();
        var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
        SceneManager.SetActiveScene(scene);
        ConfigureLight();
        var roadRoot = new GameObject("District ride preview");
        var areas = new List<CityRoadArea>();
        var boundary = new List<Vector3>();
        foreach (var layer in DistrictPavement.Build(layout, Area, Boundary)) AddSurface(roadRoot, layer);
        var measures = layout.roads.SelectMany(road => road.sections.Skip(1).SelectMany((section, i) =>
            new[] { World(road.sections[i].point), World(section.point) })).ToArray();

        var network = ScriptableObject.CreateInstance<CityRoadNetwork>();
        network.networkId = "district-editor";
        network.authoredRoadAreas = areas.ToArray();
        network.roadBarrierEndpoints = boundary.ToArray();
        network = Save(network, "RoadNetwork.asset");
        var roadChoice = Environment.GetEnvironmentVariable("AIT_DISTRICT_START_ROAD");
        var selected = layout.roads.FirstOrDefault(road => road.street.id == roadChoice) ?? layout.roads[0];
        float usable = selected.curve.Length - selected.startTrim - selected.endTrim;
        var spawn = selected.curve.AtDistance(selected.startTrim + Mathf.Min(7, usable / 3));
        float laneOffset = selected.street.Shared ? spawn.width * .19f : selected.street.LaneWidth(spawn.width) * (selected.street.LaneCount / 2 - .5f);
        var spawnPoint = World(spawn.At(laneOffset));
        if (!network.IsDrivable(spawnPoint, .35f)) throw new InvalidOperationException("選取街段的起點缺少可騎空間。");
        var course = roadRoot.AddComponent<RideTestCourse>();
        course.streetSegmentEndpoints = measures;
        course.stages = new[] { new RideTestStage
        {
            name = "街區編輯試騎", freeRoam = true, spawnPosition = spawnPoint,
            spawnYaw = Quaternion.LookRotation(World(spawn.forward)).eulerAngles.y,
            centreline = selected.sections.Select(section => World(section.point)).ToArray()
        } };
        var template = EditorSceneManager.OpenScene(RideScenes.KoboTrafficPath, OpenSceneMode.Additive);
        var original = template.GetRootGameObjects().Select(root => root.GetComponent<RideTestSession>()).Single(ride => ride);
        var ride = Object.Instantiate(original.gameObject);
        ride.name = "Ride rig";
        SceneManager.MoveGameObjectToScene(ride, scene);
        var session = ride.GetComponent<RideTestSession>();
        session.course = course;
        session.roadNetwork = network;
        session.worldStreamer = null;
        session.districtMap = null;
        session.vehicleRoot.SetPositionAndRotation(spawnPoint, Quaternion.Euler(0, course.stages[0].spawnYaw, 0));
        BuildSignals(roadRoot.transform, session, signalLayouts);
        BuildBuildings(roadRoot.transform, buildings);
        EditorSceneManager.CloseScene(template, true);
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

    static void BuildBuildings(Transform parent, IReadOnlyList<DistrictBuilding> buildings)
    {
        if (buildings.Count == 0) return;
        var root = new GameObject("Buildings");
        root.transform.SetParent(parent, false);
        Material[] cornerMaterials = null;
        foreach (var building in buildings)
        {
            var model = DistrictBuildingModel.Find(building.model);
            if (model?.Available != true)
                throw new InvalidOperationException($"{building.id} 找不到建築素材「{model?.label ?? building.model}」。");
            var visual = model.CreateVisual(root.transform, building.id + " · " + model.label, building: building);
            DistrictBuildingModel.SetPose(visual.transform, building);
            if (model.IsCorner)
            {
                string name = "Corner " + building.id;
                var filter = visual.GetComponent<MeshFilter>();
                filter.sharedMesh.name = name;
                filter.sharedMesh = Save(filter.sharedMesh, name + ".asset");
                cornerMaterials ??= DistrictCornerBuilding.MaterialNames.Select((material, index) =>
                    Save(DistrictCornerBuilding.MakeMaterial(index), material + ".mat")).ToArray();
                visual.GetComponent<MeshRenderer>().sharedMaterials = cornerMaterials;
            }
        }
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
            var controller = new GameObject(layout.node.id + " · Traffic signals").AddComponent<DistrictSignalController>();
            controller.transform.SetParent(parent, false);
            controller.junctionId = layout.node.id;
            controller.session = session;
            controller.phaseA = layout.plan.phaseA;
            controller.phaseB = layout.plan.phaseB;
            controller.offset = layout.plan.offset;
            controller.approaches = layout.approaches.Select(BakeApproach).ToArray();
            controller.ResetCycle();

            DistrictSignalController.Approach BakeApproach(DistrictSignalLayout.Approach approach)
            {
                var settings = approach.settings;
                var stop = approach.Find(settings.stopLine, DistrictMarkKind.StopLine);
                var data = new DistrictSignalController.Approach
                {
                    id = approach.Id, street = approach.road.street.id, forward = !approach.atStart, lanes = approach.Lanes,
                    group = settings.group, stopId = stop?.id, queueId = settings.queueBox, crosswalkId = settings.crosswalk
                };
                if (stop != null)
                {
                    var p = DistrictPaintGeometry.Locate(approach.road, stop);
                    data.stopStart = World(p.At(-p.width / 2, 0));
                    data.stopEnd = World(p.At(p.width / 2, 0));
                }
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
