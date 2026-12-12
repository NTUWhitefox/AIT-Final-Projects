using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using AIT.Riding;
using AIT.Riding.Authoring;
using AIT.Riding.Editor;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using Object = UnityEngine.Object;

[InitializeOnLoad]
public static class DistrictAuthoringCheck
{
    const string Key = "AIT.DistrictAuthoringCheck";
    const string Report = "Personal/DistrictAuthoring/play-check.txt";
    static readonly FieldInfo Focus = typeof(RideTestSession).GetField("focus", BindingFlags.Instance | BindingFlags.NonPublic);
    static RideTestSession ride;
    static Gamepad pad;
    static double started;
    static bool clickedStart;

    static DistrictAuthoringCheck()
    {
        EditorApplication.playModeStateChanged += state =>
        {
            if (state != PlayModeStateChange.EnteredPlayMode || !SessionState.GetBool(Key, false)) return;
            started = EditorApplication.timeSinceStartup;
            EditorApplication.update += Tick;
        };
    }

    public static void Prepare()
    {
        CheckEditableLineSections();
        CheckRoadsideSections();
        CheckMarkings();
        CheckCrosswalksAtJunctionMouths();
        CheckScooterBox();
        CheckSignalPlan();
        CheckBentSignalJunction();
        CheckConnectionsFromRoadEdges();
        CheckEndCapsAndThroughConnections();
        CheckStaggeredJunctions();
        CheckEndpointLocks();
        var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        var draft = new GameObject("District").AddComponent<DistrictDraft>();
        CheckBranchLifecycle(draft);
        var a = draft.AddNode(new Vector2(-40, 0));
        var b = draft.AddNode(new Vector2(40, 0));
        var main = draft.AddStreet(a, b, 2, 8);
        var initial = DistrictGeometry.Build(draft).roads.Single();
        Require(Mathf.Abs(initial.curve.Length - 80) < .001f, "Street scale is not in metres.");
        var history = new DistrictHistory();
        history.Sync(draft);
        string before = JsonUtility.ToJson(draft);
        var connection = initial.curve.Nearest(new Vector2(8, .5f));
        var split = draft.SplitStreet(main, initial.curve, connection.parameter, connection.width);
        var end = draft.AddNode(new Vector2(21, 28));
        draft.AddStreet(split, end, 1, 4.2f);
        history.Record(draft, before, "Attach alley");
        Require(draft.streets.Count == 3 && draft.streets.Count(street => street.start == split.id || street.end == split.id) == 3,
            "The branch lacks one shared junction node.");
        var unrelated = new GameObject("Unrelated Unity Undo");
        Undo.RecordObject(unrelated.transform, "Move unrelated object");
        unrelated.transform.position = Vector3.one;
        Undo.FlushUndoRecordObjects();
        Undo.PerformUndo();
        Require(unrelated.transform.position == Vector3.zero && draft.streets.Count == 3 && history.UndoLabel == "Attach alley",
            "Unity Undo changed the streets or the district history.");
        Object.DestroyImmediate(unrelated);
        Require(history.Restore(draft, false), "District undo was unavailable.");
        Require(draft.streets.Count == 1 && draft.nodes.Count == 2, "Undo did not revert the whole alley.");
        Require(history.Restore(draft, true), "District redo was unavailable.");
        Require(draft.streets.Count == 3, "Redo did not restore the split and alley.");
        var layout = DistrictGeometry.Build(draft);
        Require(layout.junctions.Count == 1 && layout.issues.Count == 0, Issues(layout));
        var alley = layout.roads.Single(road => road.street.Shared);
        var knot = draft.InsertKnot(alley.street, alley.curve, .48f);
        var modified = alley.street.knots[knot];
        modified.point = new Vector2(17, 13);
        alley.street.knots[knot] = modified;
        var bent = DistrictGeometry.Build(draft);
        Require(bent.issues.Count == 0 && bent.roads.Last().curve.Length > alley.curve.Length, Issues(bent));
        var corners = bent.corners.Where(corner => corner.firstAvailable > 1 && corner.secondAvailable > 1).ToArray();
        Require(corners.Length >= 2, "Missing independently editable alley corners.");
        var first = draft.AddCorner(corners[0].node, corners[0].first, corners[0].second);
        first.type = DistrictCornerType.Custom;
        first.firstCut = 1.4f; first.secondCut = 3.1f;
        first.firstHandle = .38f; first.secondHandle = .84f;
        var second = draft.AddCorner(corners[1].node, corners[1].first, corners[1].second);
        second.type = DistrictCornerType.Round; second.radius = 1.6f;
        var shaped = DistrictGeometry.Build(draft);
        Require(shaped.issues.Count == 0 && shaped.corners.Any(corner => corner.definition == first && corner.edge.Length > 5), Issues(shaped));
        first.hasFold = true;
        first.foldOffset = shaped.corners.Single(corner => corner.definition == first).Marker -
            shaped.corners.Single(corner => corner.definition == first).apex;
        Require(DistrictGeometry.Build(draft).issues.Count == 0, "A hand-shaped fold invalidated the road.");
        var fourth = draft.AddStreet(draft.nodes.Single(node => node.id == split.id),
            draft.AddNode(new Vector2(1, -24)), 2, 8);
        var crossroad = DistrictGeometry.Build(draft);
        Require(crossroad.issues.Count == 0 && crossroad.corners.Count == 4, Issues(crossroad));
        draft.RemoveStreet(fourth);
        main = draft.streets[0];
        main.endWidth = 7.3f;
        Require(DistrictGeometry.Build(draft).issues.Any(issue => issue.text.Contains("2.90")), "No diagnostic at the narrow end.");
        main.endWidth = 8;
        CheckDimensionsAndPreview(draft);
        var buildingFixture = AddBuildingFixture(draft);
        var cornerFixture = CheckCornerBuilding(draft);
        draft.nodes[0].positionLocked = true;
        EditorSceneManager.MarkSceneDirty(scene);
        Require(EditorSceneManager.SaveScene(scene, DistrictEditorWindow.AuthoringScene), "Could not save street data.");
        scene = EditorSceneManager.OpenScene(DistrictEditorWindow.AuthoringScene);
        var reopened = scene.GetRootGameObjects().Single().GetComponent<DistrictDraft>();
        Require(reopened.nodes[0].positionLocked && !reopened.nodes[1].positionLocked, "Endpoint locks did not survive reopening.");
        Require(reopened.streets.Last().knots.Count == 1 && reopened.corners.Count == 2, "Road changes did not survive reopening.");
        var reopenedBuilding = reopened.FindBuilding(buildingFixture.id);
        Require(reopened.buildings.Count == 3 && reopenedBuilding.model == buildingFixture.model &&
            reopenedBuilding.point == buildingFixture.point && reopenedBuilding.yaw == buildingFixture.yaw,
            "The building type, position, or rotation was lost on reopening.");
        var reopenedCorner = reopened.FindBuilding(cornerFixture.id);
        Require(reopenedCorner.corner.Equals(cornerFixture.corner) && reopenedCorner.point == cornerFixture.point &&
            reopenedCorner.yaw == cornerFixture.yaw, "The corner geometry parameters were lost on reopening.");
        var junction = DistrictGeometry.Build(reopened).junctions.Single();
        var signalFixture = AddSignalFixture(reopened, reopened.FindNode(junction.id));
        var mainPair = signalFixture.approaches.Where(arm => arm.settings.group == DistrictSignalGroup.A).ToArray();
        mainPair[0].settings.farOnNearOf = mainPair[1].Id;
        EditorSceneManager.MarkSceneDirty(scene);
        Require(EditorSceneManager.SaveScene(scene), "Could not save the signal fixture.");
        DistrictRideBake.Build();
        EditorSceneManager.OpenScene(DistrictEditorWindow.AuthoringScene);
        DistrictRidePreview.OpenResult(false, RideDisplayMode.Desktop);
        Require(UnityEngine.SceneManagement.SceneManager.GetActiveScene().path == DistrictRideBake.RideScene &&
            !EditorApplication.isPlayingOrWillChangePlaymode, "Inspecting the rebuilt scene entered Play Mode.");
        var signals = Object.FindFirstObjectByType<DistrictSignalController>();
        Require(signals && signals.junctionId == junction.id && signals.approaches.Length == 3 &&
            signals.approaches.All(arm => arm.lamps.Length == 2 && arm.lamps.All(lamp => lamp && lamp.sharedMaterial) &&
                !string.IsNullOrEmpty(arm.stopId) && Vector3.Distance(arm.stopStart, arm.stopEnd) > 1.6f),
            "The baked road preview lost lamps or the stop line coordinates.");
        var far = signals.approaches.Single(arm => arm.id == mainPair[0].Id).lamps[1].transform;
        var near = signals.approaches.Single(arm => arm.id == mainPair[1].Id).lamps[0].transform;
        var parts = signals.GetComponentsInChildren<Transform>();
        Require(Vector3.Dot(far.forward, near.forward) < -.999f &&
            Vector3.Distance(far.position, near.position - near.forward * .432f) < .001f &&
            parts.Count(part => part.name == "Pole") == 5 && parts.Count(part => part.name == "Arm") == 5,
            "The double head was not baked back-to-back above a single pole.");
        CheckCycle(signals);
        var buildingRoot = GameObject.Find("Buildings");
        var built = buildingRoot.transform.GetChild(0);
        var target = DistrictBuildingModel.Find(buildingFixture.model);
        var renderers = built.GetComponentsInChildren<MeshRenderer>();
        Require(buildingRoot.transform.childCount == 3 &&
            renderers.Length != 0 && renderers.All(renderer => renderer.GetComponent<MeshFilter>().sharedMesh) &&
            Mathf.Abs(renderers.Min(renderer => renderer.bounds.min.y)) < .01f &&
            buildingRoot.GetComponentsInChildren<Collider>(true).Length == 0 &&
            buildingRoot.GetComponentsInChildren<MonoBehaviour>(true).Length == 0 &&
            built.name == buildingFixture.id + " · " + target.label &&
            Vector3.Distance(built.position, DistrictGeometry.World(buildingFixture.point)) < .001f &&
            Quaternion.Angle(built.rotation, DistrictBuildingModel.Rotation(buildingFixture.yaw)) < .01f,
            "Buildings did not rebuild as grounded visual-only meshes with the authored pose.");
        var corner = buildingRoot.transform.GetChild(2);
        var shell = corner.GetComponent<MeshFilter>().sharedMesh;
        Require(corner.name.StartsWith(cornerFixture.id) && AssetDatabase.Contains(shell) &&
            shell.subMeshCount == DistrictCornerBuilding.MaterialNames.Length && shell.GetIndexCount(3) > 0 &&
            corner.GetComponent<MeshRenderer>().sharedMaterials.All(material => material && AssetDatabase.Contains(material)),
            "The custom corner shell did not persist as a glazed building in the ride scene.");
    }

    static DistrictBuilding AddBuildingFixture(DistrictDraft draft)
    {
        var catalog = DistrictBuildingModel.Catalog;
        var first = catalog.First(model => model.Available);
        var second = catalog.First(model => model != first && model.Available && !model.IsCorner);
        Require(first.bounds.size.x > 3 && first.bounds.size.y > 3 && Mathf.Abs(first.bounds.min.y) < .001f,
            "The model footprint or floor pivot is invalid.");
        var history = new DistrictHistory();
        history.Sync(draft);
        string empty = JsonUtility.ToJson(draft);
        var building = draft.AddBuilding(first.key, new Vector2(-30, 17), 0);
        history.Record(draft, empty, "Place building");
        string original = JsonUtility.ToJson(draft);
        building.point += new Vector2(2.25f, .5f);
        building.yaw = 37;
        history.Record(draft, original, "Move and rotate building");
        string id = building.id;
        Require(history.Restore(draft, false) && draft.FindBuilding(id).point == new Vector2(-30, 17) &&
            draft.FindBuilding(id).yaw == 0 && history.Restore(draft, true),
            "The building pose did not participate in the district undo and redo.");
        building = draft.FindBuilding(id);
        var copy = draft.AddBuilding(second.key, new Vector2(-9, 20), 90);
        var probe = new Ray(DistrictGeometry.World(building.point, 80), Vector3.down);
        Require(building.point == new Vector2(-27.75f, 17.5f) && building.yaw == 37 && copy.id != id &&
            DistrictBuildingModel.Hit(probe, building, out _) && !DistrictBuildingModel.Hit(probe, copy, out _),
            "Picking or stable building identity failed after moving and rotating.");
        return building;
    }

    static DistrictBuilding CheckCornerBuilding(DistrictDraft draft)
    {
        var building = draft.AddBuilding(DistrictCornerBuilding.Key, new Vector2(31, 18), 17);
        var first = new DistrictCornerBuilding(building.corner);
        var anchor = DistrictCornerBuilding.WorldPoint(building, first.apex);
        var left = DistrictCornerBuilding.WorldPoint(building, first.leftEnd);
        var next = building.corner;
        next.angle = 54;
        next.radius = 2.3f;
        next.floors = 6;
        DistrictCornerBuilding.SetSize(building, next);
        var rounded = new DistrictCornerBuilding(building.corner);
        Require(Vector2.Distance(anchor, DistrictCornerBuilding.WorldPoint(building, rounded.apex)) < .001f &&
            Vector2.Distance(left, DistrictCornerBuilding.WorldPoint(building, rounded.leftEnd)) < .001f &&
            Mathf.Abs(Vector2.Angle(rounded.leftEnd - rounded.apex, rounded.rightEnd - rounded.apex) - 54) < .01f &&
            rounded.footprint.Length > 4, "Changing the included angle shifted the anchored frontage or lost the rounding.");

        var sharpSize = DistrictCornerBuildingSize.Default;
        sharpSize.radius = 0;
        var sharp = new DistrictCornerBuilding(sharpSize);
        Require(sharp.footprint.Length == 4 && sharp.footprint.Contains(sharp.apex), "The square corner lost its apex.");
        var roof = new Ray(DistrictGeometry.World(rounded.apex, 60), Vector3.down);
        Require(!rounded.Hit(roof, out _) && rounded.Hit(new Ray(Vector3.up * 60, Vector3.down), out _),
            "Rounded corner picking did not follow the real footprint.");

        var right = DistrictCornerBuilding.WorldPoint(building, rounded.rightEnd);
        var setback = (rounded.leftEnd - rounded.apex) * .50f + (rounded.rightEnd - rounded.apex) * .23f;
        var target = DistrictCornerBuilding.WorldPoint(building, rounded.apex + setback);
        var formerRear = (rounded.rearEnd - rounded.apex) * .82f;
        Require(rounded.Hit(new Ray(DistrictGeometry.World(rounded.apex + formerRear, 60), Vector3.down), out _),
            "The original footprint did not cover its rear section.");
        DistrictCornerBuilding.SetSize(building, rounded.SizeAtRear(building, target));
        var recessed = new DistrictCornerBuilding(building.corner);
        Require(Vector2.Distance(left, DistrictCornerBuilding.WorldPoint(building, recessed.leftEnd)) < .001f &&
            Vector2.Distance(right, DistrictCornerBuilding.WorldPoint(building, recessed.rightEnd)) < .001f &&
            Vector2.Distance(target, DistrictCornerBuilding.WorldPoint(building, recessed.rearEnd)) < .001f &&
            recessed.size.angle == rounded.size.angle && recessed.radius == rounded.radius,
            "Adjusting the rear changed either window frontage or the rounded corner.");
        Require(!recessed.Hit(new Ray(DistrictGeometry.World(recessed.apex + formerRear, 60), Vector3.down), out _),
            "Picking still covered the removed area behind the concave rear.");
        CheckRoof(recessed);
        var beyondFront = DistrictCornerBuilding.WorldPoint(building, recessed.apex + new Vector2(4, 6));
        var constrained = new DistrictCornerBuilding(recessed.SizeAtRear(building, beyondFront));
        CheckRoof(constrained);

        foreach (float angle in new[] { 35f, 90f, 150f })
        {
            var size = DistrictCornerBuildingSize.Default;
            size.angle = angle;
            size.radius = 6;
            var variant = new DistrictCornerBuilding(size);
            var mesh = new Mesh();
            variant.FillMesh(mesh);
            Require(variant.radius <= size.radius && mesh.vertexCount < 3000 && mesh.GetIndexCount(3) > 0,
                "An extreme angle dropped the windows or generated an unbounded corner mesh.");
            Object.DestroyImmediate(mesh);
        }
        return building;

        static void CheckRoof(DistrictCornerBuilding house)
        {
            var mesh = new Mesh();
            house.FillMesh(mesh);
            var vertices = mesh.vertices;
            var triangles = mesh.GetTriangles(5);
            float doubledArea = 0;
            for (int i = 0; i < triangles.Length; i += 3)
            {
                var p = vertices[triangles[i]];
                float signed = Vector3.Cross(vertices[triangles[i + 1]] - p, vertices[triangles[i + 2]] - p).y;
                Require(signed > 0, "Rear movement produced an inverted roof triangle.");
                doubledArea += signed;
            }
            float outline = 0;
            for (int i = 0; i < house.footprint.Length; i++)
            {
                var a = house.footprint[i]; var b = house.footprint[(i + 1) % house.footprint.Length];
                outline += a.y * b.x - a.x * b.y;
            }
            Require(Mathf.Abs(outline - doubledArea) < .002f, "The roof did not match the adjusted outline.");
            Object.DestroyImmediate(mesh);
        }
    }

    static DistrictSignalLayout AddSignalFixture(DistrictDraft draft, DistrictNode node)
    {
        draft.signalPlans.Add(new DistrictSignalPlan { node = node.id });
        var layout = new DistrictSignalLayout(draft, DistrictGeometry.Build(draft), node);
        layout.SuggestGroups();
        foreach (var arm in layout.approaches)
        {
            var crossing = AddMark(DistrictMarkKind.Crosswalk, Mathf.Min(1.6f, arm.Available / 3));
            crossing.length = Mathf.Min(3, arm.Available / 2);
            arm.settings.crosswalk = crossing.id;
            var stop = AddMark(DistrictMarkKind.StopLine, Mathf.Min(4.1f, arm.Available * .9f));
            arm.settings.stopLine = stop.id;
            var box = AddMark(DistrictMarkKind.ScooterBox, arm.FromMouth(stop.station));
            box.stopLine = stop.id;
            arm.settings.queueBox = box.id;

            DistrictSurfaceMark AddMark(DistrictMarkKind kind, float distance)
            {
                var mark = DistrictSurfaceMark.Create(kind, arm.Station(distance), !arm.atStart);
                mark.lanes = arm.Lanes;
                arm.road.street.surfaceMarks.Add(mark);
                return mark;
            }
        }
        return new DistrictSignalLayout(draft, DistrictGeometry.Build(draft), node);
    }

    static void CheckSignalPlan()
    {
        var draft = new GameObject("Signal fixture").AddComponent<DistrictDraft>();
        var node = draft.AddNode(Vector2.zero);
        var incoming = draft.AddStreet(draft.AddNode(new Vector2(0, -60)), node, 4, 14.5f);
        draft.AddStreet(draft.AddNode(new Vector2(60, 2)), node, 2, 8);
        draft.AddStreet(node, draft.AddNode(new Vector2(-52, -4)), 2, 8);
        draft.AddStreet(node, draft.AddNode(new Vector2(3, 58)), 4, 14.5f);
        var layout = AddSignalFixture(draft, node);
        Require(layout.findings.Count == 0, string.Join("\n", layout.findings.Select(issue => issue.text)));
        var arm = layout.approaches.Single(value => value.road.street == incoming);
        var crossed = layout.approaches.First(value => value.settings.group != arm.settings.group);
        string id = arm.Id, stop = arm.settings.stopLine;
        Require(Vector2.Dot(layout.Locate(arm, arm.settings.near, false).facing, arm.Inward) < -.98f &&
            Vector2.Dot(layout.Locate(arm, arm.settings.far, true).pole - layout.Locate(arm, arm.settings.near, false).pole,
                arm.Inward) > 8, "The default heads are on the wrong sides of the junction.");
        var originalGroup = crossed.settings.group;
        crossed.settings.group = arm.settings.group;
        var conflict = new DistrictSignalLayout(draft, DistrictGeometry.Build(draft), node);
        Require(conflict.findings.Any(issue => issue.blocking), "Crossing approaches were accepted in the same group.");
        crossed.settings.group = originalGroup;

        var opposite = layout.approaches.Single(value => value != arm && value.settings.group == arm.settings.group);
        opposite.settings.farOnNearOf = arm.Id;
        arm.settings.near.customPole = true;
        arm.settings.near.poleOffset = new Vector2(.25f, .45f);
        arm.settings.near.height = 5.7f;
        arm.settings.near.yaw = 12;
        var near = layout.Locate(arm, arm.settings.near, far: false);
        var far = layout.Locate(opposite, opposite.settings.far, far: true);
        Require(far.sharedPole && far.pole == near.pole && far.height == 5.7f &&
            Vector2.Distance(far.ArmAttachment, near.ArmAttachment) < .001f &&
            Vector2.Dot(far.facing, near.facing) < -.999f, "A double head did not follow its near head.");
        arm.settings.near.enabled = false;
        var detached = new DistrictSignalLayout(draft, DistrictGeometry.Build(draft), node);
        Require(detached.findings.Any(issue => issue.blocking && issue.text.Contains("已停用或移除")),
            "A double head was allowed to depend on a disabled near head.");
        arm.settings.near.enabled = true;

        var curve = arm.road.curve;
        var middle = curve.AtDistance(curve.Length * .5f);
        var split = draft.SplitStreet(incoming, curve, middle.parameter, middle.width);
        var saved = new GameObject("Saved signal fixture").AddComponent<DistrictDraft>();
        JsonUtility.FromJsonOverwrite(JsonUtility.ToJson(draft), saved);
        var restored = new DistrictSignalLayout(saved, DistrictGeometry.Build(saved), saved.FindNode(node.id));
        var linked = restored.approaches.Single(value => value.Id == id);
        Require(linked.road.street.id != incoming.id && linked.Find(stop, DistrictMarkKind.StopLine) != null &&
            !restored.findings.Any(issue => issue.blocking), "Splitting or reopening broke the signal approach ID or its stop line.");
        var farOwner = restored.approaches.Single(value => value.Id == opposite.Id);
        Require(restored.NearSupport(farOwner) == linked, "Splitting or reopening detached a double head from the original near head.");
        saved.MergeThrough(split.id);
        var merged = new DistrictSignalLayout(saved, DistrictGeometry.Build(saved), saved.FindNode(node.id));
        Require(merged.approaches.Single(value => value.Id == id).Find(stop, DistrictMarkKind.StopLine) != null &&
            !merged.findings.Any(issue => issue.blocking), "Merging detached the original approach.");
        var removed = merged.approaches.Single(value => value.Id == id);
        DistrictMarkings.RemoveSurfaceMark(removed.road.street, removed.Find(stop, DistrictMarkKind.StopLine));
        Require(new DistrictSignalLayout(saved, DistrictGeometry.Build(saved), saved.FindNode(node.id)).findings
            .Any(issue => issue.blocking), "A missing stop line reference was not reported.");
        Object.DestroyImmediate(saved.gameObject);
        Object.DestroyImmediate(draft.gameObject);
    }

    static void CheckBentSignalJunction()
    {
        var draft = new GameObject("Bent three-way junction fixture").AddComponent<DistrictDraft>();
        var node = draft.AddNode(Vector2.zero);
        var stem = draft.AddStreet(node, draft.AddNode(new Vector2(68, 0)), 4, 14.5f);
        var north = draft.AddStreet(node, draft.AddNode(new Vector2(13.23f, 35.45f)), 2, 8);
        north.startOffset = new Vector2(-6.94f, 2.09f);
        var south = draft.AddStreet(node, draft.AddNode(new Vector2(38, -35)), 2, 8);
        south.startOffset = new Vector2(-6.55f, -1.89f);
        var layout = AddSignalFixture(draft, node);
        var a = layout.approaches.Single(arm => arm.road.street == north);
        var b = layout.approaches.Single(arm => arm.road.street == south);
        var c = layout.approaches.Single(arm => arm.road.street == stem);
        Require(Vector2.Dot(a.Inward, b.Inward) > -.65f && a.settings.group == b.settings.group &&
            a.settings.group != c.settings.group && !layout.findings.Any(issue => issue.blocking),
            "The broad bend of an offset three-way junction was not accepted as the shared phase.");
        Object.DestroyImmediate(draft.gameObject);
    }

    static void CheckCycle(DistrictSignalController signals)
    {
        var a = signals.approaches.First(arm => arm.group == DistrictSignalGroup.A);
        var b = signals.approaches.First(arm => arm.group == DistrictSignalGroup.B);
        var car = new GameObject("Junction probe");
        signals.ResetCycle();
        Require(signals.ReadSignal(a.id) == PreviewSignalColour.Green && signals.ReadSignal(b.id) == PreviewSignalColour.Red &&
            signals.TryEnter(a.id, car), "Phase A or its shared stop-line permission is wrong.");
        var values = new MaterialPropertyBlock();
        foreach (var lamp in a.lamps)
        {
            lamp.GetPropertyBlock(values);
            Require(Mathf.Abs(values.GetFloat("_Phase") - (float)PreviewSignalColour.Green) < .001f,
                "The near and far lamps for phase A did not display the same green.");
        }
        signals.Advance(signals.phaseA.Green);
        Require(signals.ReadSignal(a.id) == PreviewSignalColour.Amber, "Phase A skipped its amber.");
        signals.Advance(signals.phaseA.Amber + signals.phaseA.Clearance + .5f);
        Require(signals.ReadSignal(a.id) == PreviewSignalColour.Red && signals.ReadSignal(b.id) == PreviewSignalColour.Red,
            "The clearance grace period did not protect the occupied junction.");
        signals.Advance(2);
        var waiting = new GameObject("Waiting junction probe");
        Require(signals.ReadSignal(b.id) == PreviewSignalColour.Green && !signals.TryEnter(b.id, waiting),
            "The signal must resume cycling without granting entry into the occupied junction.");
        Object.DestroyImmediate(waiting);
        signals.Leave(car);
        signals.Advance(.1f);
        Require(signals.ReadSignal(b.id) == PreviewSignalColour.Green && signals.TryEnter(b.id, car),
            "Phase B did not open once the junction cleared.");
        signals.ResetCycle();
        Require(signals.ReadSignal(a.id) == PreviewSignalColour.Green && signals.TryEnter(a.id, car),
            "Reset did not restore the initial phase and release the previous entry.");
        signals.Leave(car);
        Object.DestroyImmediate(car);
    }

    static void CheckRoadsideSections()
    {
        var host = new GameObject("Roadside fixture");
        try
        {
            var draft = host.AddComponent<DistrictDraft>();
            var a = draft.AddNode(new Vector2(-30, 0));
            var b = draft.AddNode(new Vector2(30, 0));
            var main = draft.AddStreet(a, b, 4, 14.5f);
            main.leftRoadside = new DistrictRoadsideStyle(DistrictRoadsideKind.Sidewalk) { width = 2.2f };
            DistrictRoadside.ReplaceSpan(main, new DistrictRoadsideSpan { from = 12, to = 36,
                style = new DistrictRoadsideStyle(DistrictRoadsideKind.None) });
            var curve = new DistrictCurve(main, a.point, b.point);
            var node = draft.SplitStreet(main, curve, .5f, 14.5f);
            var continuation = draft.streets[1];
            var branch = draft.AddStreet(node, draft.AddNode(new Vector2(0, 30)), 1, 4.2f);
            Require(DistrictRoadside.At(main, false, 20).kind == DistrictRoadsideKind.None &&
                DistrictRoadside.At(continuation, false, 3).kind == DistrictRoadsideKind.None &&
                DistrictRoadside.At(continuation, false, 9).width == 2.2f &&
                DistrictRoadside.At(continuation, true, 3).kind == DistrictRoadsideKind.Drainage,
                "A split did not retain its independent roadside spans.");
            var junction = DistrictGeometry.Build(draft);
            Require(junction.issues.Count == 0, Issues(junction));
            var layers = DistrictPavement.Build(junction);
            var raised = layers.Single(layer => layer.name == "Sidewalk paving").surface.vertices;
            var drain = layers.Single(layer => layer.name == "Drainage").surface.vertices;
            Require(raised.All(vertex => vertex.y >= .010f && vertex.z >= 7.24f) &&
                raised.Any(vertex => vertex.y > .11f) && raised.Any(vertex => vertex.y < .012f) &&
                drain.Any(vertex => vertex.y < .025f) && layers.Any(layer => layer.name == "Drain openings"),
                "Roadside placement lost its height, side, or drainage covers.");
            var halfway = raised.Where(vertex => Mathf.Abs(vertex.x + 18.9f) < .035f).ToArray();
            Require(halfway.Any(vertex => vertex.z > 9f && vertex.y > .06f && vertex.y < .08f),
                "The sidewalk gap did not retain a rounded, descending approach.");
            draft.RemoveStreet(branch);
            Require(draft.streets.Count == 1 && DistrictRoadside.At(main, false, 34).kind == DistrictRoadsideKind.None &&
                DistrictRoadside.At(main, false, 38).width == 2.2f, "Joining moved a retained roadside range.");
            var data = JsonUtility.ToJson(draft);
            main.leftRoadside = default;
            main.roadside.Clear();
            JsonUtility.FromJsonOverwrite(data, draft);
            Require(DistrictRoadside.At(draft.streets[0], false, 38).width == 2.2f &&
                DistrictRoadside.At(draft.streets[0], false, 34).kind == DistrictRoadsideKind.None,
                "The district snapshot did not retain the roadside configuration.");
        }
        finally { Object.DestroyImmediate(host); }
    }

    static void CheckEditableLineSections()
    {
        var draft = new GameObject("Editable default markings").AddComponent<DistrictDraft>();
        var street = draft.AddStreet(draft.AddNode(Vector2.zero), draft.AddNode(new Vector2(60, 0)), 2, 8);
        var initial = DistrictMarkings.PaintedSections(street, 0, 60).Single();
        Require(initial.from == 0 && initial.to == 60 && initial.style.first == DistrictStroke.Solid &&
            street.lineMarks.Count == 0, "The implicit default was not displayed as one ordinary section.");

        var section = DistrictMarkings.EditTrack(street, 0, 60).Single();
        section.from = 4;
        section.to = 52;
        var layout = DistrictGeometry.Build(draft);
        var paint = DistrictPavement.Build(layout).Single(layer => layer.name == "Centre line").surface.vertices;
        Require(paint.Count > 0 && paint.All(vertex => vertex.x >= 3.999f && vertex.x <= 52.001f) &&
            DistrictMarkings.StyleAt(street, 0, 2).first == DistrictStroke.None &&
            DistrictMarkings.StyleAt(street, 0, 56).first == DistrictStroke.None, "Retreating the ends left default paint in the gaps.");

        var curve = layout.roads.Single().curve;
        var middle = curve.AtDistance(30);
        var connection = draft.SplitStreet(street, curve, middle.parameter, middle.width);
        var second = draft.streets.Last();
        Require(Mathf.Abs(DistrictMarkings.PaintedSections(second, 0, 30).Single().to - 22) < .002f &&
            DistrictMarkings.StyleAt(second, 0, 26).first == DistrictStroke.None, "Splitting restored paint in a retired end.");
        street = draft.MergeThrough(connection.id);
        Require(street != null && DistrictMarkings.PaintedSections(street, 0, 60).Single().from == 4, "Merging lost the edited range.");

        DistrictMarkings.ReplaceSpan(street, new DistrictLineMark { track = 0, from = 18, to = 22 }, 60);
        var remaining = DistrictMarkings.PaintedSections(street, 0, 60);
        Require(remaining.Length == 2 && remaining[0].to == 18 && remaining[1].from == 22,
            "Erasing a span stored an invisible section or disturbed its neighbours.");
        street.lineMarks.Clear();
        JsonUtility.FromJsonOverwrite(JsonUtility.ToJson(draft), draft);
        street = draft.streets.Single();
        Require(DistrictMarkings.PaintedSections(street, 0, 60).Length == 0 &&
            DistrictPavement.Build(DistrictGeometry.Build(draft)).All(layer => layer.name != "Centre line"),
            "Deleting the last section and reloading restored the default.");
        Object.DestroyImmediate(draft.gameObject);
    }

    static void CheckMarkings()
    {
        var draft = new GameObject("Marking fixture").AddComponent<DistrictDraft>();
        var start = draft.AddNode(Vector2.zero);
        var end = draft.AddNode(new Vector2(60, 0));
        var street = draft.AddStreet(start, end, 4, 14.5f);
        var blank = new DistrictLineStyle(DistrictPaintColour.White, DistrictStroke.None);
        var doubleYellow = new DistrictLineStyle(DistrictPaintColour.Yellow, DistrictStroke.Solid, DistrictStroke.Dashed);
        street.lineMarks.Add(new DistrictLineMark { entire = true, track = 0, style = blank });
        street.lineMarks.Add(new DistrictLineMark { track = 0, from = 16, to = 32, style = doubleYellow });
        street.lineMarks.Add(new DistrictLineMark { track = DistrictMarkings.RightEdge, from = 10, to = 20, style = blank });
        street.lineMarks.Add(new DistrictLineMark
        {
            track = DistrictMarkings.LeftEdge, entire = true,
            style = new DistrictLineStyle(DistrictPaintColour.Red, DistrictStroke.Solid)
        });
        var stop = DistrictSurfaceMark.Create(DistrictMarkKind.StopLine, 43, true);
        stop.lanes = 2;
        var box = DistrictSurfaceMark.Create(DistrictMarkKind.ScooterBox, 39, true);
        box.stopLine = stop.id;
        street.surfaceMarks.Add(stop);
        street.surfaceMarks.Add(box);
        var symbols = new[] { DistrictMarkKind.Straight, DistrictMarkKind.Left, DistrictMarkKind.Right,
            DistrictMarkKind.StraightLeft, DistrictMarkKind.StraightRight, DistrictMarkKind.Slow, DistrictMarkKind.Stop };
        for (int i = 0; i < symbols.Length; i++)
            street.surfaceMarks.Add(DistrictSurfaceMark.Create(symbols[i], 6 + i * 5, false));

        var geometry = DistrictGeometry.Build(draft);
        var road = geometry.roads.Single();
        var position = DistrictPaintGeometry.Locate(road, stop);
        var queue = DistrictPaintGeometry.Locate(road, box);
        Require(Vector2.Distance(position.origin, queue.origin) < .001f && Mathf.Abs(queue.width - 6.5f) < .001f,
            "Scooter box did not follow its two-lane stop line.");
        var editor = ScriptableObject.CreateInstance<DistrictEditorWindow>();
        try
        {
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
            var type = typeof(DistrictEditorWindow);
            type.GetField("geometry", fields).SetValue(editor, geometry);
            var pick = type.GetMethod("TrySelectStopLine", fields);
            Require((bool)pick.Invoke(editor, new object[] { position.At(position.width * .44f, 0) }) &&
                (string)type.GetField("selectedMark", fields).GetValue(editor) == stop.id,
                "Clicking the outside of a two-lane stop line did not select it.");
            Require(!(bool)pick.Invoke(editor, new object[] { position.At(0, 3) }),
                "Clicking away from the stop line incorrectly selected it.");
            var stock = new GUIStyle { fontSize = 12 };
            int originalSize = stock.fontSize;
            var style = type.GetMethod("PanelStyle", fields);
            Require(((GUIStyle)style.Invoke(editor, new object[] { stock })).fontSize == 15 && stock.fontSize == originalSize,
                "The panel font was not enlarged independently of Unity's global styles.");
            type.GetField("panelFont", fields).SetValue(editor, 19);
            Require(((GUIStyle)style.Invoke(editor, new object[] { stock })).fontSize == 19 && stock.fontSize == originalSize,
                "Changing the panel size modified Unity's global styles.");
        }
        finally { Object.DestroyImmediate(editor); }
        var layers = DistrictPavement.Build(geometry);
        var yellow = layers.Single(layer => layer.name == "Centre line").surface.vertices;
        Require(yellow.Count > 0 && yellow.All(vertex => vertex.x >= 15.999f && vertex.x <= 32.001f) &&
            yellow.Any(vertex => vertex.z > .08f) && yellow.Any(vertex => vertex.z < -.08f),
            "The centre line was not blank outside its double-line override.");
        var white = layers.Single(layer => layer.name == "Lane edge").surface.vertices;
        var red = layers.Single(layer => layer.name == "Alley red line").surface.vertices;
        Require(!red.Any(vertex => vertex.x > 10.01f && vertex.x < 19.99f && vertex.z < -6.95f) &&
            red.Any(vertex => vertex.x > 25 && vertex.x < 34 && vertex.z < -6.95f),
            "The curb gap affected the wrong stretch.");
        Require(white.Any(vertex => Mathf.Abs(vertex.x - 43) < .16f && vertex.z < -6) &&
            white.Any(vertex => Mathf.Abs(vertex.x - 40) < .12f && vertex.z < -6), "Stop line or shared scooter box mesh is missing.");
        foreach (var mark in street.surfaceMarks.Where(mark => symbols.Contains(mark.kind)))
            Require(white.Any(vertex => Mathf.Abs(vertex.x - mark.station) < 1.55f && vertex.z > .9f && vertex.z < 2.4f),
                $"No baked marking for {mark.kind}.");

        var crossing = DistrictSurfaceMark.Create(DistrictMarkKind.Crosswalk, 29, true);
        street.surfaceMarks.Add(crossing);
        var pedestrianPath = DistrictPaintGeometry.Locate(road, crossing);
        Require(Mathf.Abs(pedestrianPath.width - 14) < .001f && pedestrianPath.origin == new Vector2(29, 0),
            "The crosswalk did not span both directions of a four-lane road.");
        var withCrossing = DistrictPavement.Build(geometry);
        var crossingWhite = withCrossing.Single(layer => layer.name == "Lane edge").surface.vertices;
        Require(crossingWhite.Count(vertex => Mathf.Abs(vertex.x - 27.5f) < .002f && Mathf.Abs(vertex.z) < 6.85f) >= 26,
            "The generated surface is missing the parallel crosswalk bars.");
        var clippedYellow = withCrossing.Single(layer => layer.name == "Centre line").surface.vertices;
        Require(clippedYellow.All(vertex => vertex.x <= 27.501f || vertex.x >= 30.499f) &&
            clippedYellow.Any(vertex => vertex.x > 30.49f), "Lane paint did not resume correctly on the far side of the crosswalk.");

        var sample = road.curve.AtDistance(25);
        draft.SplitStreet(street, road.curve, sample.parameter, sample.width);
        var continuation = draft.streets.Last();
        Require(continuation.dashOffset > 24.99f && continuation.lineMarks.Any(mark => !mark.entire && mark.track == 0 &&
            Mathf.Abs(mark.from) < .001f && Mathf.Abs(mark.to - 7) < .002f), "Split shifted the line override or the dash phase.");
        var moved = continuation.surfaceMarks.Single(mark => mark.id == box.id);
        Require(DistrictMarkings.LinkedStop(continuation, moved)?.id == stop.id && Mathf.Abs(stop.station - 18) < .002f,
            "The stop line reference or stable ID was lost while splitting.");
        var reopened = new GameObject("Saved marking fixture").AddComponent<DistrictDraft>();
        JsonUtility.FromJsonOverwrite(JsonUtility.ToJson(draft), reopened);
        Require(reopened.streets.Last().surfaceMarks.Any(mark => mark.id == stop.id) &&
            DistrictMarkings.StyleAt(reopened.streets.Last(), 0, 3).second == DistrictStroke.Dashed,
            "Serialized street lost a marking.");
        Require(reopened.streets.Last().surfaceMarks.Any(mark => mark.id == crossing.id &&
            mark.kind == DistrictMarkKind.Crosswalk && Mathf.Abs(mark.station - 4) < .002f), "Serialized street lost the crosswalk.");
        var merged = draft.MergeThrough(continuation.start);
        Require(merged != null && DistrictMarkings.StyleAt(merged, 0, 27).second == DistrictStroke.Dashed &&
            DistrictMarkings.StyleAt(merged, 0, 12).first == DistrictStroke.None && Mathf.Abs(stop.station - 43) < .002f,
            "Merging changed the marking priorities or the stop line station.");
        DistrictMarkings.RemoveSurfaceMark(merged, stop);
        Require(string.IsNullOrEmpty(box.stopLine) && Mathf.Abs(box.station - 43) < .002f,
            "Removing a stop line displaced its scooter box.");
        Object.DestroyImmediate(reopened.gameObject);
        Object.DestroyImmediate(draft.gameObject);
    }

    static void CheckCrosswalksAtJunctionMouths()
    {
        var draft = new GameObject("Crosswalk mouth fixture").AddComponent<DistrictDraft>();
        var a = draft.AddNode(Vector2.zero);
        var b = draft.AddNode(Vector2.up * 40);
        var street = draft.AddStreet(a, b, 2, 8);
        foreach (var node in new[] { a, b })
        {
            draft.AddStreet(draft.AddNode(node.point - Vector2.right * 40), node, 4, 14.5f);
            draft.AddStreet(node, draft.AddNode(node.point + Vector2.right * 40), 4, 14.5f);
        }
        var geometry = DistrictGeometry.Build(draft);
        Require(geometry.issues.Count == 0, Issues(geometry));
        var road = geometry.roads.Single(value => value.street == street);
        var start = DistrictSurfaceMark.Create(DistrictMarkKind.Crosswalk, road.sections[0].distance - .6f, true);
        var end = DistrictSurfaceMark.Create(DistrictMarkKind.Crosswalk, road.sections[^1].distance + .6f, true);
        street.surfaceMarks.Add(start);
        street.surfaceMarks.Add(end);

        var paint = DistrictPavement.Build(geometry);
        var white = paint.Single(layer => layer.name == "Lane edge").surface.vertices;
        var yellow = paint.Single(layer => layer.name == "Centre line").surface.vertices;
        foreach (var (node, mark) in new[] { (a, start), (b, end) })
        {
            var arm = new DistrictSignalLayout(draft, geometry, node).approaches.Single(value => value.road == road);
            var placement = DistrictPaintGeometry.Locate(road, mark);
            Require(arm.FromMouth(mark.station) < 0 && arm.Candidates(DistrictMarkKind.Crosswalk).Single() == mark,
                "A crosswalk in the junction was unavailable for binding to the correct approach.");
            Require(white.Count(vertex => Mathf.Abs(vertex.x) < 3.8f && Mathf.Abs(vertex.z - placement.origin.y + 1.5f) < .002f) >= 14 &&
                white.Count(vertex => Mathf.Abs(vertex.x) < 3.8f && Mathf.Abs(vertex.z - placement.origin.y - 1.5f) < .002f) >= 14,
                "Some or all stripes disappeared when the crosswalk centre entered the junction.");
            Require(!yellow.Any(vertex => Mathf.Abs(vertex.x) < .3f && Mathf.Abs(vertex.z - placement.origin.y) < 1.49f),
                "The centre line continued underneath the crosswalk at the mouth.");
        }
        Object.DestroyImmediate(draft.gameObject);
    }

    static void CheckScooterBox()
    {
        var draft = new GameObject("Scooter box fixture").AddComponent<DistrictDraft>();
        var street = draft.AddStreet(draft.AddNode(Vector2.zero), draft.AddNode(new Vector2(60, 0)), 2, 8);
        var box = DistrictSurfaceMark.Create(DistrictMarkKind.ScooterBox, 22, false);
        box.width = 2.4f;
        box.angle = 23;
        street.surfaceMarks.Add(box);
        var layout = DistrictGeometry.Build(draft);
        var road = layout.roads.Single();
        var queue = DistrictPaintGeometry.Locate(road, box);
        var paint = WhitePaint();
        foreach (float side in new[] { -1f, 1f })
        {
            float outside = side * 1.16f;
            Require(PaintAt(paint, queue.At(outside, .05f)) == 1 &&
                PaintAt(paint, queue.At(outside, -3.05f)) == 1 &&
                PaintAt(paint, queue.At(outside, -.09f)) == 1 &&
                PaintAt(paint, queue.At(outside, -2.91f)) == 1,
                "Scooter box corner is open or paints over itself.");
        }
        Require(PaintAt(paint, queue.At(.014f, -.35f)) == 1 &&
            PaintAt(paint, queue.At(.017f, -.99f)) == 1 &&
            PaintAt(paint, queue.At(.022f, -2.65f)) == 1 &&
            PaintAt(paint, queue.At(.019f, -.445f)) == 0,
            "The stencil is missing a helmet, body or front tire, or fills the helmet visor.");
        Require(PaintAt(paint, queue.At(.6f, -1.42f)) == 0, "The scooter stencil has stray paint to the side.");

        var stop = DistrictSurfaceMark.Create(DistrictMarkKind.StopLine, 44, true);
        stop.width = 2;
        stop.angle = -12;
        street.surfaceMarks.Add(stop);
        box.stopLine = stop.id;
        queue = DistrictPaintGeometry.Locate(road, box);
        paint = WhitePaint();
        Require(PaintAt(paint, queue.At(.96f, -.13f)) == 1 &&
            PaintAt(paint, queue.At(1.16f, .05f)) == 1 &&
            PaintAt(paint, queue.At(1.16f, -.18f)) == 1,
            "A wider linked box separates from its stop line or paints the shared edge twice.");
        box.borders &= ~1;
        paint = WhitePaint();
        Require(PaintAt(paint, queue.At(1.16f, .05f)) == 0 &&
            PaintAt(paint, queue.At(.96f, -.13f)) == 1 &&
            PaintAt(paint, queue.At(1.16f, -.08f)) == 1,
            "Disabling the front border removed the shared stop line or painted an extension.");
        Object.DestroyImmediate(draft.gameObject);

        RoadSurfaceMesh WhitePaint() => DistrictPavement.Build(layout).Single(layer => layer.name == "Lane edge").surface;

        static int PaintAt(RoadSurfaceMesh mesh, Vector2 point)
        {
            int layers = 0;
            for (int i = 0; i < mesh.triangles.Count; i += 3)
            {
                var triangle = new[] { At(i), At(i + 1), At(i + 2) };
                if (Contains(triangle, point)) layers++;
            }
            return layers;

            Vector2 At(int index)
            {
                var vertex = mesh.vertices[mesh.triangles[index]];
                return new Vector2(vertex.x, vertex.z);
            }
        }
    }

    static void CheckConnectionsFromRoadEdges()
    {
        var draft = new GameObject("Roadside connections").AddComponent<DistrictDraft>();
        var end = draft.AddNode(Vector2.zero);
        var far = draft.AddNode(new Vector2(110, 0));
        var main = draft.AddStreet(end, far, 4, 14.5f);
        var map = DistrictGeometry.Build(draft);
        var sideOfEnd = new Vector2(0, 4.75f);
        Require(DistrictEditorWindow.LocateRoadEdge(draft, map, sideOfEnd + Vector2.left * .2f, .7f, out var edge) &&
            edge.node == end && Vector2.Distance(edge.point, sideOfEnd) < .001f, "The anchor at the edge of the road end was projected to its centre.");
        var branch = DistrictEditorWindow.ConnectAnchors(draft, edge, new DistrictEditorWindow.RoadAnchor(new Vector2(20, 46)), 2, 8);
        map = DistrictGeometry.Build(draft);
        Require(map.issues.Count == 0 && map.junctions.Count == 1 && map.ends.All(cap => cap.node != end.id), Issues(map));
        Require(map.roads.Single(road => road.street == branch).curve.Sections[0].point == sideOfEnd &&
            map.roads.Single(road => road.street == main).curve.Sections[0].point == end.point, "The saved connection shifted one of the approaches.");
        var pavement = new System.Collections.Generic.List<Vector2[]>();
        DistrictPavement.Build(map, pavement.Add);
        Require(pavement.Any(polygon => Contains(polygon, new Vector2(3, 4))) &&
            pavement.Any(polygon => Contains(polygon, new Vector2(8, 20))), "The bend at the road end contains a gap.");

        var outer = map.corners.Single(corner => corner.node == end.id &&
            corner.firstDirection.x * corner.secondDirection.y - corner.firstDirection.y * corner.secondDirection.x < 0);
        Vector2 secondPoint = outer.Marker;
        Require(DistrictEditorWindow.LocateRoadEdge(draft, map, secondPoint, .05f, out var second) &&
            second.node == end && second.point == secondPoint && second.Label.Contains("路口外緣"),
            "After adding one branch the generated outside corner could not be picked for a second.");
        string beforeSecond = JsonUtility.ToJson(draft);
        var secondTarget = new Vector2(-9, -38);
        var south = DistrictEditorWindow.ConnectAnchors(draft, second, new DistrictEditorWindow.RoadAnchor(secondTarget), 2, 8);
        var secondHistory = new DistrictHistory();
        secondHistory.Record(draft, beforeSecond, "Connect a second branch");
        map = DistrictGeometry.Build(draft);
        Require(map.issues.Count == 0 && map.junctions.Count == 1 && map.corners.Count(corner => corner.node == end.id) == 3 &&
            map.roads.Single(road => road.street == south).curve.Sections[0].point == secondPoint, Issues(map));
        Require(map.corners.Any(corner => corner.node == end.id && corner.edge.Length > 4 &&
            corner.firstDirection.x * corner.secondDirection.y - corner.firstDirection.y * corner.secondDirection.x < 0),
            "The red-circle outside curve became a straight edge after adding the second branch.");
        pavement.Clear();
        DistrictPavement.Build(map, pavement.Add);
        Require(pavement.Any(polygon => Contains(polygon, Vector2.Lerp(secondPoint, secondTarget, .45f))),
            "The second leg was not paved.");
        Require(secondHistory.Restore(draft, false) && JsonUtility.ToJson(draft) == beforeSecond, "Undo lost the first branch.");
        Require(secondHistory.Restore(draft, true), "Redo did not restore the second branch.");
        map = DistrictGeometry.Build(draft);
        main = draft.FindStreet(main.id);
        branch = draft.FindStreet(branch.id);

        Require(DistrictEditorWindow.LocateRoadEdge(draft, map, new Vector2(62, 7.25f), .7f, out var side) &&
            side.node == null && side.road?.street == main && Mathf.Abs(side.point.y - 7.25f) < .001f, "The side of a through street did not remain offset.");
        var alley = DistrictEditorWindow.ConnectAnchors(draft, side, new DistrictEditorWindow.RoadAnchor(new Vector2(63, 38)), 1, 4.2f);
        map = DistrictGeometry.Build(draft);
        Require(map.issues.Count == 0 && map.junctions.Count == 2 &&
            map.roads.Single(road => road.street == alley).curve.Sections[0].point == side.point, Issues(map));
        DistrictPavement.Build(map);

        var curve = map.roads.Single(road => road.street == branch).curve;
        var mid = curve.AtDistance(curve.Length * .65f);
        draft.SplitStreet(branch, curve, mid.parameter, mid.width);
        Require(DistrictGeometry.Build(draft).roads.Single(road => road.street == branch).curve.Sections[0].point == sideOfEnd,
            "Splitting the edge-connected road displaced its start.");
        Object.DestroyImmediate(draft.gameObject);
    }

    static void CheckEndCapsAndThroughConnections()
    {
        var draft = new GameObject("Closed and connected roads").AddComponent<DistrictDraft>();
        var west = draft.AddNode(new Vector2(-35, 0));
        west.endStyle = DistrictEndStyle.Round;
        var east = draft.AddNode(new Vector2(120, 0));
        var main = draft.AddStreet(west, east, 4, 14.5f);
        var mainCurve = new DistrictCurve(main, west.point, east.point);
        var leftJunction = draft.SplitStreet(main, mainCurve, 35f / 155, 14.5f);
        var rightSection = draft.streets.Single(road => road.start == leftJunction.id);
        var rightCurve = new DistrictCurve(rightSection, leftJunction.point, east.point);
        var rightJunction = draft.SplitStreet(rightSection, rightCurve, .75f, 14.5f);
        var bend = draft.AddNode(new Vector2(32, 46));
        draft.AddStreet(leftJunction, bend, 2, 8);
        var parallel = draft.AddStreet(rightJunction, draft.AddNode(new Vector2(90, 78)), 2, 8);
        var before = DistrictGeometry.Build(draft);
        var parallelGeometry = before.roads.Single(road => road.street == parallel);
        var from = new DistrictEditorWindow.RoadAnchor(bend.point, node: bend);
        var to = DistrictEditorWindow.AnchorOnRoad(draft, parallelGeometry, parallelGeometry.curve.Nearest(new Vector2(88, 55)));
        Require(to.node == null && to.road == parallelGeometry && !from.SharesStreetWith(to, draft),
            "The road body could not be picked as the destination.");
        string historyStart = JsonUtility.ToJson(draft);
        var node = to.Connect(draft);
        var connector = draft.AddStreet(from.Connect(draft), node, 2, 8);
        Require(draft.streets.Count(road => road.start == node.id || road.end == node.id) == 3,
            "Connecting to a road body left a disconnected stub.");
        var geometry = DistrictGeometry.Build(draft);
        Require(geometry.junctions.Count == 4 && geometry.issues.Count == 0, Issues(geometry));
        var outside = geometry.corners.Where(corner => corner.node == bend.id).Single(corner =>
            corner.firstDirection.x * corner.secondDirection.y - corner.firstDirection.y * corner.secondDirection.x < 0);
        Require(outside.edge.Length >= 8 && outside.firstCut > .5f && outside.secondCut > .5f,
            "The outside corner still used a single diagonal edge.");
        Require(Vector2.Dot((outside.edge[1] - outside.edge[0]).normalized, -outside.firstDirection) > .995f &&
            Vector2.Dot((outside.edge[^1] - outside.edge[^2]).normalized, outside.secondDirection) > .995f,
            "The exterior curb failed to meet the adjoining roads tangentially.");
        var cap = geometry.ends.Single(end => end.street == main);
        var tip = cap.edge[cap.edge.Length / 2];
        Require(cap.Rounded && Mathf.Abs(tip.x - (west.point.x - 7.25f)) < .03f, "Round cap has the wrong extent.");
        var areas = new System.Collections.Generic.List<Vector2[]>();
        var boundaries = new System.Collections.Generic.List<(Vector2 a, Vector2 b)>();
        DistrictPavement.Build(geometry, areas.Add, (a, b) => boundaries.Add((a, b)));
        Require(areas.Any(poly => Contains(poly, west.point + new Vector2(-6, 0))) &&
            boundaries.Contains((cap.edge[1], cap.edge[2])) &&
            !boundaries.Contains((cap.edge[0], cap.edge[^1])),
            "The rounded end missed the asphalt or collision boundary.");
        var flat = geometry.ends.Single(end => end.street == parallel || end.street.start == node.id);
        Require(!flat.Rounded && boundaries.Contains((flat.edge[0], flat.edge[^1])), "The flat end was left open.");

        var history = new DistrictHistory();
        history.Record(draft, historyStart, "Join two streets");
        Require(history.Restore(draft, false) && JsonUtility.ToJson(draft) == historyStart,
            "Undo failed to remove both the connector and the destination split.");
        Require(history.Restore(draft, true) && draft.FindStreet(connector.id) != null, "Redo failed to restore the connection.");

        JsonUtility.FromJsonOverwrite(historyStart, draft);
        bend = draft.FindNode(bend.id);
        var looseEnd = draft.AddNode(new Vector2(88, 55));
        var existing = draft.AddStreet(bend, looseEnd, 2, 8);
        var newGeometry = DistrictGeometry.Build(draft).roads.Single(road => road.street.id == parallel.id);
        var anchor = DistrictEditorWindow.AnchorOnRoad(draft, newGeometry, newGeometry.curve.Nearest(looseEnd.point));
        draft.JoinLooseEnd(looseEnd, anchor.Connect(draft), existing);
        Require(draft.FindNode(looseEnd.id) == null && DistrictGeometry.Build(draft).issues.Count == 0,
            "Repairing a loose end still left invalid geometry.");
        Object.DestroyImmediate(draft.gameObject);
    }

    static void CheckStaggeredJunctions()
    {
        var draft = new GameObject("Staggered junctions").AddComponent<DistrictDraft>();
        var west = draft.AddNode(new Vector2(-159, 0));
        var northJunction = draft.AddNode(new Vector2(-129.93692f, 0));
        var southJunction = draft.AddNode(new Vector2(-108.771194f, 0));
        var east = draft.AddNode(new Vector2(160, 0));
        var north = draft.AddNode(new Vector2(-80, 70));
        var south = draft.AddNode(new Vector2(-136, -17));
        draft.AddStreet(west, northJunction, 4, 14.5f);
        var connector = draft.AddStreet(northJunction, southJunction, 4, 14.5f);
        draft.AddStreet(southJunction, east, 4, 14.5f);
        draft.AddStreet(northJunction, north, 2, 8);
        var alley = draft.AddStreet(southJunction, south, 1, 4.2f);
        var layout = DistrictGeometry.Build(draft);
        Require(layout.junctions.Count == 2 && layout.issues.Count == 0, Issues(layout));
        var acute = layout.corners.Single(corner => corner.node == southJunction.id &&
            new[] { corner.first, corner.second }.Contains(connector.id) && new[] { corner.first, corner.second }.Contains(alley.id));
        Require(acute.edge.Length >= 8 && acute.firstCut > 1 && acute.secondCut > 1,
            "The 32-degree alley corner fell back to a chord instead of joining the curbs.");
        Require(Vector2.Dot((acute.edge[1] - acute.edge[0]).normalized, -acute.firstDirection) > .995f &&
            Vector2.Dot((acute.edge[^1] - acute.edge[^2]).normalized, acute.secondDirection) > .995f,
            "The corner no longer follows either approach curb.");
        var areas = new System.Collections.Generic.List<Vector2[]>();
        DistrictPavement.Build(layout, areas.Add);
        foreach (var point in new[] { west.point, northJunction.point, new Vector2(-120, 0), southJunction.point,
            new Vector2(-131, -14), new Vector2(-98, 45) })
            Require(areas.Any(polygon => Contains(polygon, point)), $"Gap in the staggered road at {point}.");

        var custom = draft.AddCorner(acute.node, acute.first, acute.second);
        custom.type = DistrictCornerType.Round;
        custom.radius = 45;
        Require(DistrictGeometry.Build(draft).issues.Any(issue => issue.text.Contains(acute.node)),
            "An oversized corner could overlap the adjacent junction without reporting a constraint.");
        Object.DestroyImmediate(draft.gameObject);
    }

    static bool Contains(Vector2[] polygon, Vector2 point)
    {
        bool inside = false;
        for (int i = 0, j = polygon.Length - 1; i < polygon.Length; j = i++)
        {
            var a = polygon[i];
            var b = polygon[j];
            if ((a.y > point.y) != (b.y > point.y) &&
                point.x >= Mathf.Lerp(a.x, b.x, (point.y - a.y) / (b.y - a.y))) inside = !inside;
        }
        return inside;
    }

    static void CheckEndpointLocks()
    {
        var host = new GameObject("Endpoint lock fixture");
        try
        {
            var draft = host.AddComponent<DistrictDraft>();
            draft.AddExample();
            var shared = draft.nodes[2];
            var end = draft.nodes[3];
            var attached = draft.streets.Last();
            Vector2 original = shared.point;
            var history = new DistrictHistory();
            history.Sync(draft);
            string before = JsonUtility.ToJson(draft);
            shared.positionLocked = true;
            history.Record(draft, before, "Lock endpoint");
            shared.MoveTo(original + Vector2.one);
            Require(shared.point == original, "A locked junction moved.");
            Require(history.Restore(draft, false) && !draft.FindNode(shared.id).positionLocked, "Lock undo failed.");
            Require(history.Restore(draft, true) && draft.FindNode(shared.id).positionLocked, "Lock redo failed.");
            shared = draft.FindNode(shared.id);
            end = draft.FindNode(end.id);
            attached = draft.FindStreet(attached.id);
            end.positionLocked = true;
            draft.JoinLooseEnd(end, draft.nodes[0], attached);
            Require(attached.end == end.id && draft.FindNode(end.id) == end, "Joining rewired a locked loose end.");
            draft.RemoveStreet(attached);
            Require(draft.FindNode(shared.id) == shared && draft.streets.Count == 2 && !draft.CanMergeThrough(shared.id),
                "Deleting a branch merged its locked junction.");
            var fresh = draft.AddNode(original + new Vector2(2, 30));
            draft.AddStreet(shared, fresh, 1, 4.2f);
            Require(shared.point == original && draft.streets.Last().start == shared.id,
                "A locked junction could not accept a new connection.");
            shared.positionLocked = false;
            shared.MoveTo(original + Vector2.one);
            Require(shared.point == original + Vector2.one, "An unlocked junction could not be moved.");
        }
        finally { Object.DestroyImmediate(host); }
    }

    static void CheckBranchLifecycle(DistrictDraft draft)
    {
        draft.AddExample();
        var t = DistrictGeometry.Build(draft);
        var tNode = t.junctions.Single().id;
        var left = t.roads[0];
        var right = t.roads[1];
        Require(left.BranchAnchor(left.curve.Length - left.endTrim - .5f) == tNode &&
            right.BranchAnchor(right.startTrim + .5f) == tNode &&
            right.BranchAnchor(right.curve.Length / 2) == null, "Clicks along the junction mouths did not reuse the node.");
        var opposite = draft.AddStreet(draft.FindNode(tNode), draft.AddNode(new Vector2(3, -28)), 1, 4.2f);
        var cross = DistrictGeometry.Build(draft);
        Require(draft.streets.Count == 4 && cross.junctions.Count == 1 && cross.issues.Count == 0, Issues(cross));
        draft.RemoveStreet(opposite);
        Require(draft.FindNode(tNode) != null && draft.streets.Count == 3, "Removing one branch dismantled the remaining T junction.");
        draft.RemoveStreet(draft.streets.Single(road => road.Shared));
        var reunited = draft.streets.Single();
        Require(draft.nodes.Count == 2 && reunited.id == left.street.id && reunited.knots.Count == 0 &&
            reunited.startHandle == Vector2.zero && reunited.endHandle == Vector2.zero, "The straight street did not reunite.");
        var afterDelete = DistrictGeometry.Build(draft);
        Require(afterDelete.junctions.Count == 0, "An artificial junction remained after deletion.");
        var reopenedCentre = afterDelete.roads.Single().curve;
        var oldPosition = reopenedCentre.Nearest(new Vector2(8, 0));
        var replacement = draft.SplitStreet(reunited, reopenedCentre, oldPosition.parameter, oldPosition.width);
        var replacementBranch = draft.AddStreet(replacement, draft.AddNode(new Vector2(16, -29)), 1, 4.2f);
        var reopenedT = DistrictGeometry.Build(draft);
        Require(reopenedT.issues.Count == 0 && reopenedT.junctions.Count == 1, Issues(reopenedT));
        draft.RemoveStreet(replacementBranch);
        draft.RemoveStreet(reunited);

        var a = draft.AddNode(new Vector2(-40, 0));
        var b = draft.AddNode(new Vector2(40, 0));
        var curved = draft.AddStreet(a, b, 2, 8);
        curved.startHandle = new Vector2(24, 9);
        curved.endHandle = new Vector2(-33, 6);
        curved.endWidth = 9.5f;
        var original = new DistrictCurve(curved, a.point, b.point);
        var middle = original.AtDistance(original.Length * .45f);
        var join = draft.SplitStreet(curved, original, middle.parameter, middle.width);
        var splitRight = draft.streets.Single(road => road.start == join.id);
        var branch = draft.AddStreet(join, draft.AddNode(join.point + new Vector2(2, 26)), 1, 4.2f);
        var history = new DistrictHistory();
        string before = JsonUtility.ToJson(draft);
        // Strip authoring metadata to also exercise existing scenes saved before merge support.
        var legacy = Regex.Replace(before, "\"splitGroup\":\"[^\"]*\"", "\"splitGroup\":\"\"");
        JsonUtility.FromJsonOverwrite(legacy, draft);
        branch = draft.FindStreet(branch.id);
        draft.RemoveStreet(branch);
        var single = draft.streets.Single();
        var restored = new DistrictCurve(single, a.point, b.point);
        Require(single.knots.Count == 0 && Mathf.Abs(single.endWidth - 9.5f) < .001f &&
            Vector2.Distance(restored.Point(.25f), original.Point(.25f)) < .002f &&
            Vector2.Distance(restored.Point(.75f), original.Point(.75f)) < .002f, "The legacy curved street changed shape or lost its taper.");
        history.Record(draft, legacy, "Delete branch");
        Require(history.Restore(draft, false) && draft.FindStreet(splitRight.id) != null && draft.streets.Count == 3,
            "Undo did not restore the branch and split street together.");
        Require(history.Restore(draft, true) && draft.streets.Count == 1, "Redo did not reunite the street.");
        draft.RemoveStreet(draft.streets.Single());
    }

    static void CheckDimensionsAndPreview(DistrictDraft draft)
    {
        var legacy = JsonUtility.FromJson<DistrictStreet>("{\"type\":1,\"startWidth\":7.3,\"endWidth\":7.5}");
        var shared = JsonUtility.FromJson<DistrictStreet>("{\"type\":2,\"startWidth\":4.2,\"endWidth\":4.2}");
        Require(legacy.LaneCount == 2 && Mathf.Abs(legacy.MinimumWidth - 7.1f) < .001f && shared.Shared,
            "Roads saved using the old presets changed dimensions.");
        Require(Mathf.Abs(DistrictEditorWindow.Bearing(Vector2.left) - 270) < .001f, "Bearing convention is wrong.");
        var focusRoad = draft.streets[0];
        var node = draft.FindNode(focusRoad.start);
        var history = new DistrictHistory();
        history.Sync(draft);
        string before = JsonUtility.ToJson(draft);
        node.point += Vector2.left;
        node.point += Vector2.left;
        history.Record(draft, before, "Drag endpoint");
        Require(history.Restore(draft, false) && JsonUtility.ToJson(draft) == before && history.UndoLabel == null,
            "An endpoint drag did not revert as one step.");
        focusRoad = draft.streets[0];
        var original = DistrictGeometry.Build(draft);
        int whiteTriangles = DistrictPavement.Build(original).Where(layer => layer.name == "Lane edge")
            .Sum(layer => layer.surface.triangles.Count);
        focusRoad.SetLaneCount(4);
        focusRoad.startWidth = 14.5f;
        focusRoad.endWidth = 15.5f;
        Require(Mathf.Abs(focusRoad.LaneWidth(focusRoad.startWidth) - 3.25f) < .001f, "Four-lane width is wrong.");
        var changed = DistrictGeometry.Build(draft);
        var widerWhite = DistrictPavement.Build(changed).Single(layer => layer.name == "Lane edge");
        Require(widerWhite.surface.triangles.Count > whiteTriangles, "Four-lane markings were missing.");
        focusRoad.SetLaneCount(2);
        focusRoad.startWidth = focusRoad.endWidth = 8;
        var preview = new DistrictSurfacePreview();
        try
        {
            preview.Update(original);
            Require(preview.Visible && preview.Error == null, "Road preview did not produce edit-mode objects.");
            Require(draft.gameObject.scene.GetRootGameObjects().Length == 1, "Preview geometry entered the authoring scene.");
        }
        finally { preview.Clear(); }
        Require(!preview.Visible, "Preview geometry was left behind.");
    }

    public static void Play()
    {
        EditorSceneManager.OpenScene(DistrictRideBake.RideScene);
        SessionState.SetBool(Key, true);
        FirstRideLaunch.PlayCurrentScene(RideDisplayMode.Desktop);
    }

    static void Tick()
    {
        try
        {
            Require(EditorApplication.timeSinceStartup - started < 30, "Desktop trial did not start or advance.");
            if (!ride)
            {
                ride = Object.FindFirstObjectByType<RideTestSession>();
                if (!ride || !ride.SetupUI) return;
                pad = InputSystem.AddDevice<Gamepad>("DistrictAuthoringCheckPad");
                pad.MakeCurrent();
                InputSystem.onBeforeUpdate += Feed;
                ride.Settings.inputSource = RideInputSource.Gamepad;
                ride.Settings.mirrorsEnabled = false;
                var network = ride.roadNetwork;
                foreach (var point in new[] { new Vector3(-35, 0, 0), new Vector3(8, 0, 0), new Vector3(35, 0, 0), new Vector3(20, 0, 22) })
                    Require(network.IsDrivable(point, .25f), $"Gap in the generated road at {point}.");
                return;
            }
            Focus.SetValue(ride, true);
            if (!clickedStart && ride.CurrentInput.connected)
            {
                clickedStart = true;
                ride.SetupUI.Buttons.Single(button => button.name == "Start").onClick.Invoke();
            }
            if (ride.Running && ride.Model.position.x > 27)
                Complete(null);
        }
        catch (Exception error) { Complete(error); }
    }

    static void Feed() => InputSystem.QueueStateEvent(pad, new GamepadState { rightTrigger = ride && ride.Running ? .75f : 0 });
    static string Issues(DistrictGeometry geometry) => string.Join("\n", geometry.issues.Select(issue => issue.text));
    static void Require(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); }

    static void Complete(Exception error)
    {
        EditorApplication.update -= Tick;
        InputSystem.onBeforeUpdate -= Feed;
        if (pad != null && pad.added) InputSystem.RemoveDevice(pad);
        SessionState.SetBool(Key, false);
        Directory.CreateDirectory(Path.GetDirectoryName(Report));
        File.WriteAllText(Report, error == null ? "PASS\nSplit, Undo/Redo, curved road, independent corner styles, width check, reopened scene and Desktop riding." : error.ToString());
        if (error != null) Debug.LogException(error);
        EditorApplication.Exit(error == null ? 0 : 1);
    }
}
