using System;
using System.Linq;
using AIT.Riding.Authoring;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace AIT.Riding.Editor
{
    public sealed partial class DistrictEditorWindow : EditorWindow
    {
        public const string AuthoringScene = "Assets/Scenes/DistrictAuthoring.unity";
        enum ToolMode { Select, DrawRoad, JoinAlley, JoinFromEdge, Markings, Junction, Buildings, Roadside, CurvePoint }
        static readonly string[] Tools = { "選取", "畫道路", "接支巷", "從路緣接出", "標線", "路口", "建築", "路側" };
        static readonly string[] LaneOptions = { "1 車道 · 雙向共用", "2 車道 · 每向 1", "4 車道 · 每向 2", "6 車道 · 每向 3" };
        static readonly int[] LaneCounts = { 1, 2, 4, 6 };
        static readonly string[] EndStyles = { "平封", "圓封" };
        static readonly string[] CornerTypes = { "自動接順", "圓角", "斜切", "自訂曲線" };
        static readonly Color RoadFill = new(.29f, .36f, .41f, .72f);
        static readonly Color RoadEdge = new(.65f, .73f, .77f);
        static readonly Color Selected = new(.29f, .91f, .85f);
        static readonly Color IssueColor = new(1, .44f, .35f);

        [SerializeField] string selectedRoad, selectedNode, firstCornerRoad, secondCornerRoad;
        [SerializeField] int selectedKnot = -1;
        [SerializeField] bool snap = true;
        [SerializeField] int roadLanes = 2, branchLanes = 1;
        [SerializeField] float roadWidth = 8, branchWidth = 4.2f;
        [SerializeField] bool liveSurface = true, showDimensions = true;
        [SerializeField] DistrictHistory history = new();
        [SerializeField] RideDisplayMode displayMode;
        readonly DistrictSurfacePreview surface = new();
        DistrictDraft draft;
        DistrictGeometry geometry;
        ToolMode mode;
        RoadAnchor? pending;
        string message;
        string beforeDrag, draggedNode;
        bool showCoordinates;
        Vector2 scroll;

        internal readonly struct RoadAnchor
        {
            internal readonly Vector2 point;
            internal readonly DistrictNode node;
            internal readonly DistrictGeometry.Road road;
            readonly DistrictCurve.Section section;
            readonly string edgeLabel;

            internal RoadAnchor(Vector2 point, DistrictNode node = null, DistrictGeometry.Road road = null,
                DistrictCurve.Section section = default, string edgeLabel = null)
            {
                this.point = point;
                this.node = node;
                this.road = road;
                this.section = section;
                this.edgeLabel = edgeLabel;
            }

            internal string Label => edgeLabel ??
                (node != null ? $"接既有節點 {node.id}" : road != null ? $"接到 {road.street.id} 中段" : null);

            internal DistrictNode Connect(DistrictDraft draft) => node ?? (road != null
                ? draft.SplitStreet(road.street, road.curve, section.parameter, section.width) : draft.AddNode(point));
            internal Vector2 OffsetFrom(DistrictNode junction) => edgeLabel != null ? point - junction.point : Vector2.zero;

            internal bool SharesStreetWith(RoadAnchor other, DistrictDraft draft)
            {
                if (road != null && other.road != null) return road.street == other.road.street;
                if (node != null && other.node != null)
                {
                    string nodeId = node.id;
                    return draft.streets.Any(street => HasNode(street, nodeId) && HasNode(street, other.node.id));
                }
                if (node != null && other.road != null) return HasNode(other.road.street, node.id);
                return road != null && other.node != null && HasNode(road.street, other.node.id);
            }
        }

        static bool HasNode(DistrictStreet street, string id) => street.start == id || street.end == id;

        [MenuItem("AIT/Riding/District Editor")]
        public static void Open()
        {
            var window = GetWindow<DistrictEditorWindow>("街區編輯");
            window.Show();
            if (!window.draft && !EditorApplication.isPlayingOrWillChangePlaymode && !DistrictRidePreview.Busy)
                window.OpenAuthoring();
        }

        void OnEnable()
        {
            minSize = new Vector2(360, 400);
            SceneView.duringSceneGui += OnSceneGUI;
            Undo.undoRedoPerformed += FindDraft;
            EditorSceneManager.activeSceneChangedInEditMode += SceneChanged;
            EditorApplication.playModeStateChanged += PlayModeChanged;
            FindDraft();
        }

        void OnDisable()
        {
            SceneView.duringSceneGui -= OnSceneGUI;
            Undo.undoRedoPerformed -= FindDraft;
            EditorSceneManager.activeSceneChangedInEditMode -= SceneChanged;
            EditorApplication.playModeStateChanged -= PlayModeChanged;
            EndDrag();
            surface.Clear();
            ClearBuildingVisuals();
            DistrictBuildingModel.Invalidate();
        }

        void PlayModeChanged(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.ExitingEditMode) { EndDrag(); surface.Clear(); ClearBuildingVisuals(); }
            else if (state == PlayModeStateChange.EnteredEditMode) FindDraft();
        }

        void SceneChanged(Scene oldScene, Scene newScene) { EndDrag(); CancelTool(); ClearBuildingVisuals(); FindDraft(); }

        void FindDraft()
        {
            var scene = SceneManager.GetActiveScene();
            draft = scene.path == AuthoringScene && scene.isLoaded
                ? scene.GetRootGameObjects().Select(root => root.GetComponent<DistrictDraft>()).FirstOrDefault(value => value)
                : null;
            if (draft && beforeDrag == null) history.Sync(draft);
            Refresh();
        }

        void Refresh()
        {
            geometry = draft ? DistrictGeometry.Build(draft) : null;
            RefreshSignalChecks();
            surface.Update(liveSurface && !EditorApplication.isPlayingOrWillChangePlaymode ? geometry : null);
            SyncBuildingVisuals();
            Repaint();
            SceneView.RepaintAll();
        }

        void OpenAuthoring()
        {
            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
            if (AssetDatabase.LoadAssetAtPath<SceneAsset>(AuthoringScene))
                EditorSceneManager.OpenScene(AuthoringScene);
            else
            {
                var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                new GameObject("District").AddComponent<DistrictDraft>();
                EditorSceneManager.SaveScene(scene, AuthoringScene);
            }
            FindDraft();
            TopView();
        }

        void OnGUI()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                PanelLabel("試騎中。停止 Play 後返回街區編輯。", EditorStyles.wordWrappedLabel);
                return;
            }
            if (!draft)
            {
                using (new EditorGUI.DisabledScope(DistrictRidePreview.Busy))
                    if (PanelButton("回到街區編輯", 32)) OpenAuthoring();
                if (!string.IsNullOrEmpty(DistrictRidePreview.Status)) PanelNotice(DistrictRidePreview.Status, MessageType.Info);
                return;
            }

            scroll = EditorGUILayout.BeginScrollView(scroll);
            using (new EditorGUILayout.HorizontalScope())
            {
                using (new EditorGUI.DisabledScope(history.UndoLabel == null))
                    if (PanelButton(new GUIContent("上一步", history.UndoLabel))) RestoreEdit(false);
                using (new EditorGUI.DisabledScope(history.RedoLabel == null))
                    if (PanelButton(new GUIContent("重做", history.RedoLabel))) RestoreEdit(true);
            }
            int shown = mode == ToolMode.CurvePoint ? 0 : (int)mode;
            int selected = PanelToolbar(shown, Tools);
            if (selected != shown) SetMode((ToolMode)selected);
            using (new EditorGUILayout.HorizontalScope())
            {
                if (PanelButton("俯視")) TopView();
                if (mode != ToolMode.Buildings) snap = PanelToggle("1 m 格線吸附", snap);
            }
            ShowDisplayOptions();
            if (mode == ToolMode.DrawRoad) DrawNewRoadSection(ref roadLanes, ref roadWidth);
            if (mode is ToolMode.JoinAlley or ToolMode.JoinFromEdge) DrawNewRoadSection(ref branchLanes, ref branchWidth);
            if (draft.streets.Count == 0 && PanelButton("加入斜接巷口範例"))
                Edit("加入斜接巷口範例", () => { draft.AddExample(); selectedRoad = draft.streets[0].id; TopView(); });
            PanelNotice(message ?? ToolHint(), MessageType.None);
            GUILayout.Space(9);
            if (mode is ToolMode.Select or ToolMode.CurvePoint) ShowSelection();
            else if (mode == ToolMode.Markings) ShowMarkings();
            else if (mode == ToolMode.Junction) ShowJunction();
            else if (mode == ToolMode.Buildings) ShowBuildings();
            else if (mode == ToolMode.Roadside) ShowRoadside();
            GUILayout.Space(8);
            ShowBuild();
            EditorGUILayout.EndScrollView();
        }

        string ToolHint() => mode switch
        {
            ToolMode.DrawRoad => pending.HasValue ? "點空地或另一條道路作為終點。Esc 取消。" : "點起點。可接到既有節點或道路中段。",
            ToolMode.JoinAlley => pending.HasValue ? "點空地或另一條道路作為巷尾。Esc 取消。" : "點既有節點，或點主街中段開新的巷口。",
            ToolMode.JoinFromEdge => pending.HasValue ? "點新道路的另一端。Esc 取消。" :
                "點道路側邊、尾端或已接成的路口外緣。可連續接路，Esc 回到選取。",
            ToolMode.Markings => "點道路，選擇要繪製的分界、停止線、停等區或圖樣。",
            ToolMode.Junction => "點節點或選擇已定義的路口。點進口箭頭可選試騎起點和編輯來向。",
            ToolMode.Buildings => placingBuilding ? "點地圖放置物件。Esc 結束放置。" :
                "點街景物件選取，或從縮圖選擇後按「放置」。",
            ToolMode.Roadside => "點道路，選擇單側或一段距離來設置人行道、排水帶。",
            ToolMode.CurvePoint => "在已選街段上點一下，再拖動新增的曲線點。",
            _ => "點道路、端點或街角。拖動選取後出現的控制點。"
        };

        int LaneField(int current) => PanelIntPopup("總車道數", current, LaneOptions, LaneCounts);

        void DrawNewRoadSection(ref int count, ref float width)
        {
            int next = LaneField(count);
            if (next != count) { count = next; width = DistrictStreet.DefaultWidth(count); }
            width = Mathf.Max(.2f, PanelFloat("路面總寬 (m)", width));
        }

        void ShowSelection()
        {
            var road = geometry.roads.Find(value => value.street.id == selectedRoad);
            var corner = CurrentCorner();
            var node = draft.FindNode(selectedNode);
            if (road != null)
            {
                var street = road.street;
                PanelLabel($"{street.id}　{street.start} → {street.end}", EditorStyles.boldLabel);
                PanelLabel("中心線長度", $"{road.curve.Length:F1} m");
                int count = LaneField(street.LaneCount);
                float from = PanelFloat("起點總寬 (m)", street.startWidth);
                float to = PanelFloat("終點總寬 (m)", street.endWidth);
                if (!street.Shared)
                {
                    float laneFrom = street.LaneWidth(from);
                    float laneTo = street.LaneWidth(to);
                    float enteredFrom = PanelFloat("起點每車道 (m)", laneFrom);
                    float enteredTo = PanelFloat("終點每車道 (m)", laneTo);
                    if (enteredFrom != laneFrom) from = street.PavedWidth(enteredFrom);
                    if (enteredTo != laneTo) to = street.PavedWidth(enteredTo);
                }
                if (count != street.LaneCount || from != street.startWidth || to != street.endWidth)
                    Edit("調整車道數與路寬", () =>
                    {
                        if (count != street.LaneCount) street.SetLaneCount(count);
                        street.startWidth = Mathf.Max(.2f, from);
                        street.endWidth = Mathf.Max(.2f, to);
                    });
                PanelLabel("最小每車道寬", $"{street.MinimumLaneWidth:F2} m");
                using (new EditorGUILayout.HorizontalScope())
                {
                    ShowEndpointLock(draft.FindNode(street.start), "起點");
                    ShowEndpointLock(draft.FindNode(street.end), "終點");
                }
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (PanelButton("加曲線點")) SetMode(ToolMode.CurvePoint);
                    using (new EditorGUI.DisabledScope(street.knots.Count == 0 && street.startHandle == Vector2.zero && street.endHandle == Vector2.zero))
                        if (PanelButton("拉直"))
                            Edit("拉直道路", () => { street.knots.Clear(); street.startHandle = street.endHandle = Vector2.zero; selectedKnot = -1; });
                }
                if (PanelButton("刪除這段道路"))
                    Edit("刪除街段", () => { draft.RemoveStreet(street); ClearSelection(); });
            }
            else if (corner != null)
            {
                PanelLabel($"{corner.node}　{corner.first}／{corner.second} 街角", EditorStyles.boldLabel);
                var old = corner.definition;
                var type = (DistrictCornerType)PanelPopup("接合", (int)(old?.type ?? DistrictCornerType.Automatic), CornerTypes);
                float radius = old?.radius ?? 2, a = old?.firstCut ?? Mathf.Max(1, corner.firstCut), b = old?.secondCut ?? Mathf.Max(1, corner.secondCut);
                float handleA = old?.firstHandle ?? .65f, handleB = old?.secondHandle ?? .65f;
                EditorGUI.BeginChangeCheck();
                if (type == DistrictCornerType.Round) radius = PanelFloat("圓角半徑 (m)", radius);
                if (type is DistrictCornerType.Chamfer or DistrictCornerType.Custom)
                {
                    a = PanelFloat(corner.first + " 接合距離 (m)", a);
                    b = PanelFloat(corner.second + " 接合距離 (m)", b);
                }
                if (type == DistrictCornerType.Custom)
                {
                    handleA = PanelSlider("第一側切線", handleA, .05f, 1.75f);
                    handleB = PanelSlider("第二側切線", handleB, .05f, 1.75f);
                }
                if (EditorGUI.EndChangeCheck() || type != (old?.type ?? DistrictCornerType.Automatic))
                    Edit("調整街角", () =>
                    {
                        var change = old ?? draft.AddCorner(corner.node, corner.first, corner.second);
                        change.type = type; change.radius = Mathf.Max(.05f, radius);
                        change.firstCut = Mathf.Max(.05f, a); change.secondCut = Mathf.Max(.05f, b);
                        change.firstHandle = handleA; change.secondHandle = handleB;
                    });
                if (old?.type == DistrictCornerType.Custom && PanelButton(old.hasFold ? "移除折點" : "加入可拖曳折點"))
                    Edit("調整街角折點", () =>
                    {
                        old.hasFold = !old.hasFold;
                        if (old.hasFold) old.foldOffset = corner.Marker - corner.apex;
                    });
            }
            else if (node != null)
            {
                PanelLabel($"{node.id}　道路端點", EditorStyles.boldLabel);
                bool locked = PanelToggle("鎖定端點位置", node.positionLocked);
                if (locked != node.positionLocked) SetEndpointLock(node, locked);
                var roads = RoadsAt(node.id).ToArray();
                foreach (var connected in roads)
                    PanelLabel(connected.street.id,
                        $"{connected.curve.Length:F1} m  ·  {Bearing(OutDirection(connected, node.id)):F1}°");
                PanelLabel("方位角以北為 0°，順時針增加。", EditorStyles.miniLabel);
                if (roads.Length == 1)
                {
                    var endStyle = (DistrictEndStyle)PanelPopup("尾端封口", (int)node.endStyle, EndStyles);
                    if (endStyle != node.endStyle) Edit("調整尾端封口", () => node.endStyle = endStyle);
                    if (!node.positionLocked) ShowLooseEndJoin(node, roads[0].street);
                }
                if (draft.CanMergeThrough(node.id) && PanelButton("合併相接路段"))
                    Edit("合併相接路段", () =>
                    {
                        var merged = draft.MergeThrough(node.id);
                        ClearSelection();
                        selectedRoad = merged.id;
                    });
                showCoordinates = PanelFoldout(showCoordinates, "精確座標");
                if (showCoordinates)
                {
                    using var disabled = new EditorGUI.DisabledScope(node.positionLocked);
                    float x = PanelFloat("X (m)", node.point.x);
                    float z = PanelFloat("Z (m)", node.point.y);
                    var point = new Vector2(x, z);
                    if (!node.positionLocked && point != node.point) Edit("移動道路端點", () => node.MoveTo(point));
                }
            }
        }

        void ShowEndpointLock(DistrictNode node, string end)
        {
            if (node != null && PanelButton($"{(node.positionLocked ? "解鎖" : "鎖定")}{end} {node.id}"))
                SetEndpointLock(node, !node.positionLocked);
        }

        void SetEndpointLock(DistrictNode node, bool locked) =>
            Edit(locked ? "鎖定道路端點" : "解鎖道路端點", () => node.positionLocked = locked);

        void ShowLooseEndJoin(DistrictNode node, DistrictStreet street)
        {
            var current = new RoadAnchor(node.point, node: node);
            if (!PickAttachment(node.point, out var target, excludedNode: node.id) || current.SharesStreetWith(target, draft))
                return;
            if (PanelButton(target.Label))
                Edit("把尾端接到既有道路", () =>
                {
                    var junction = target.Connect(draft);
                    draft.JoinLooseEnd(node, junction, street);
                    ClearSelection();
                    selectedNode = junction.id;
                });
        }

        void ShowBuild()
        {
            var selectedLayout = mode == ToolMode.Junction ? CurrentSignalLayout() : null;
            var start = selectedLayout?.plan?.enabled == true || selectedLayout?.HasPriorityControl == true
                ? selectedLayout.approaches.FirstOrDefault(arm => arm.Id == signalArm) : null;
            foreach (var issue in geometry.issues.Take(5)) PanelNotice(issue.text, MessageType.Error);
            ShowSignalBuildErrors();
            if (geometry.issues.Count > 5) PanelLabel($"另有 {geometry.issues.Count - 5} 處，見 Scene View 標記。");
            if (!string.IsNullOrEmpty(surface.Error)) PanelNotice(surface.Error, MessageType.Warning);
            using (new EditorGUI.DisabledScope(geometry.roads.Count == 0 || geometry.issues.Count != 0 ||
                signalBuildErrors.Count != 0 || DistrictRidePreview.Busy))
            {
                if (PanelButton("重建並檢視場景", 31))
                    DistrictRidePreview.Build(draft.gameObject.scene, selectedRoad, displayMode, startRide: false, approach: start?.Id);
                displayMode = (RideDisplayMode)PanelPopup("試騎模式", (int)displayMode, new[] { "Desktop", "VR" });
                if (start != null) PanelLabel("試騎起點", start.Label);
                if (PanelButton("開始試騎", 31))
                    DistrictRidePreview.Build(draft.gameObject.scene, selectedRoad, displayMode, startRide: true, approach: start?.Id);
            }
            if (!string.IsNullOrEmpty(DistrictRidePreview.Status)) PanelNotice(DistrictRidePreview.Status, MessageType.Info);
            if (DistrictRidePreview.Busy) Repaint();
        }

        void TopView()
        {
            var view = SceneView.lastActiveSceneView;
            if (!view) return;
            var bounds = new Bounds();
            if (draft && draft.nodes.Count > 0)
            {
                bounds.center = DistrictGeometry.World(draft.nodes[0].point);
                foreach (var node in draft.nodes) bounds.Encapsulate(DistrictGeometry.World(node.point));
            }
            if (draft)
                foreach (var building in draft.buildings) bounds.Encapsulate(DistrictGeometry.World(building.point));
            view.LookAt(bounds.center, Quaternion.Euler(90, 0, 0), Mathf.Max(15, bounds.extents.magnitude * 1.25f), true, true);
            view.Repaint();
        }

        void OnSceneGUI(SceneView view)
        {
            if (!draft || geometry == null || EditorApplication.isPlayingOrWillChangePlaymode) return;
            var current = Event.current;
            if (current.rawType == EventType.MouseUp) EndDrag();
            var ray = HandleUtility.GUIPointToWorldRay(current.mousePosition);
            var plane = new Plane(Vector3.up, Vector3.zero);
            bool overRoadPlane = plane.Raycast(ray, out float distance) && distance >= 0;
            var hit = overRoadPlane ? ray.GetPoint(distance) : Vector3.zero;
            var point = new Vector2(hit.x, hit.z);
            int passive = GUIUtility.GetControlID(FocusType.Passive);
            if (current.type == EventType.Layout && (overRoadPlane || mode == ToolMode.Buildings)) HandleUtility.AddDefaultControl(passive);
            if (current.type == EventType.Repaint) DrawMap(view, overRoadPlane ? point : null);
            if (current.type == EventType.MouseMove && mode != ToolMode.Select) view.Repaint();
            if (mode == ToolMode.Buildings)
            {
                BuildingScene(view, ray, overRoadPlane ? point : null, passive);
                return;
            }
            if (current.type == EventType.KeyDown && current.keyCode == KeyCode.Escape)
            {
                if (placingRoadside) { ResetRoadsidePlacement(); message = null; Repaint(); view.Repaint(); }
                else if (placingSignalPole.HasValue) { placingSignalPole = null; Repaint(); view.Repaint(); }
                else if (waypointAction != 0) { waypointAction = 0; Repaint(); view.Repaint(); }
                else SetMode(ToolMode.Select);
                current.Use();
                return;
            }
            if (mode == ToolMode.Select) DrawHandles();
            if (mode == ToolMode.Markings) DrawMarkingHandles();
            if (overRoadPlane && current.type == EventType.MouseDown && current.button == 0 &&
                !current.alt && HandleUtility.nearestControl == passive)
            {
                Click(point);
                current.Use();
            }
        }

        void DrawMap(SceneView view, Vector2? pointer)
        {
            if (showGrid && view.orthographic && Vector3.Dot(view.rotation * Vector3.forward, Vector3.down) > .98f) DrawScale(view);
            foreach (var road in geometry.roads)
            {
                var sections = road.sections;
                if (!surface.Visible)
                {
                    Handles.color = RoadFill;
                    for (int i = 1; i < sections.Length; i++)
                    {
                        var a = sections[i - 1]; var b = sections[i];
                        Handles.DrawAAConvexPolygon(DistrictGeometry.World(a.At(-a.width / 2)), DistrictGeometry.World(a.At(a.width / 2)),
                            DistrictGeometry.World(b.At(b.width / 2)), DistrictGeometry.World(b.At(-b.width / 2)));
                    }
                }
                bool active = road.street.id == selectedRoad;
                if (!showRoadGuides && !active) continue;
                foreach (float side in new[] { -1f, 1f })
                {
                    var edge = sections.Select(s => s.At(s.width / 2 * side)).ToArray();
                    if (active) SelectedOutline(edge);
                    else { Handles.color = RoadEdge; Polyline(edge, 2.5f); }
                }
                if (active)
                {
                    if (road.startTrim > 0) DrawSelectionMouth(sections[0]);
                    if (road.endTrim > 0) DrawSelectionMouth(sections[^1]);
                    if (!showDimensions) DrawTag(road.curve.AtDistance(road.curve.Length * .5f).point, road.street.id);
                }
                if (!showRoadGuides) continue;
                Handles.color = new Color(.66f, .69f, .72f, .62f);
                Polyline(sections.Select(s => s.point).ToArray(), 1.8f);
            }
            foreach (var end in geometry.ends)
            {
                if (!surface.Visible && end.Rounded)
                {
                    Handles.color = RoadFill;
                    Handles.DrawAAConvexPolygon(end.edge.Select(point => DistrictGeometry.World(point)).ToArray());
                }
                if (end.street.id == selectedRoad) SelectedOutline(end.edge);
                else if (showRoadGuides) { Handles.color = RoadEdge; Polyline(end.edge, 2.5f); }
            }
            var activeCorner = CurrentCorner();
            foreach (var corner in geometry.corners)
            {
                bool selected = corner == activeCorner;
                if (selected)
                {
                    SelectedOutline(corner.edge);
                    DrawTag(corner.Marker, $"{corner.node} · 街角");
                }
                else if (!showRoadGuides) continue;
                else { Handles.color = RoadEdge; Polyline(corner.edge, 2.5f); }
                DrawNodeRing(corner.Marker, selected ? .064f : .045f, selected);
            }
            foreach (var node in draft.nodes)
            {
                bool selected = activeCorner == null && selectedNode == node.id;
                if (node.positionLocked)
                {
                    DrawLockedEndpoint(node.point, selected);
                    if (selected) DrawTag(node.point, node.id + " · 已鎖定");
                    continue;
                }
                if (!showRoadGuides && !selected) continue;
                Handles.color = RoadEdge;
                DrawNodeRing(node.point, selected ? .091f : .063f, selected);
                if (selected) DrawTag(node.point, node.id);
            }
            if (showDimensions && mode is not (ToolMode.Junction or ToolMode.Buildings or ToolMode.Roadside)) DrawMeasurements();
            foreach (var issue in geometry.issues)
            {
                var at = DistrictGeometry.World(issue.point);
                Handles.color = IssueColor;
                Handles.DrawWireDisc(at, Vector3.up, HandleUtility.GetHandleSize(at) * .15f, 3);
                DrawTag(issue.point, issue.text);
            }

            if (mode == ToolMode.Markings) DrawMarkingGuide(pointer);
            if (mode == ToolMode.Junction) DrawJunction(pointer);
            else if (mode == ToolMode.Roadside) DrawRoadsideGuide(pointer);
            else if (mode != ToolMode.Buildings) DrawStopLineBadges(view);
            if (pointer is not { } mouse) return;
            Handles.color = Selected;
            if (pending.HasValue)
            {
                var endpoint = PlacementAt(mouse);
                var target = endpoint.point;
                var start = pending.Value.point;
                var forward = (target - start).normalized;
                float width = mode == ToolMode.DrawRoad ? roadWidth : branchWidth;
                var across = new Vector2(forward.y, -forward.x) * (width * .5f);
                Polyline(new[] { start, target }, 3);
                foreach (float side in new[] { -1f, 1f }) Polyline(new[] { start + across * side, target + across * side }, 2);
                DimensionLabel(target + across,
                    $"長 {Vector2.Distance(target, start):F1} m  ·  寬 {width:F2} m  ·  方位 {Bearing(forward):F1}°");
                if (endpoint.Label != null) DrawAnchor(endpoint);
            }
            else if (mode == ToolMode.JoinFromEdge && PickRoadEdge(mouse, out var edge))
                DrawAnchor(edge);
            else if ((mode == ToolMode.JoinAlley || mode == ToolMode.DrawRoad) && PickAttachment(mouse, out var attachment))
                DrawAnchor(attachment);
            else if (mode == ToolMode.CurvePoint && PickRoad(mouse, out var road, out var sample))
            {
                DrawNodeRing(sample.point, .10f, true);
                DrawTag(sample.point, $"{road.street.id} · {sample.distance:F1} m");
            }
        }

        static void DrawSelectionMouth(DistrictCurve.Section section) =>
            SelectedOutline(new[] { section.At(-section.width / 2), section.At(section.width / 2) }, 3.4f);

        static void DrawAnchor(RoadAnchor anchor)
        {
            DrawNodeRing(anchor.point, .10f, true);
            DrawTag(anchor.point, anchor.Label);
        }

        void DrawMeasurements()
        {
            Handles.color = Selected;
            string node = draggedNode ?? selectedNode;
            var connected = CurrentCorner() == null && node != null ? RoadsAt(node) : Enumerable.Empty<DistrictGeometry.Road>();
            var chosen = geometry.roads.Find(road => road.street.id == selectedRoad);
            var measured = connected.ToList();
            if (chosen != null && !measured.Contains(chosen)) measured.Add(chosen);
            foreach (var road in measured)
            {
                var curve = road.curve;
                var mid = curve.AtDistance(curve.Length * .5f);
                var start = curve.Sections[0];
                var end = curve.Sections[^1];
                var facing = node == road.street.end ? -end.forward : start.forward;
                float separation = HandleUtility.GetHandleSize(DistrictGeometry.World(mid.point)) * .14f;
                bool curved = curve.Length - Vector2.Distance(start.point, end.point) > .03f;
                var offsets = road.sections.Select(section => section.At(-section.width / 2 - separation)).ToArray();
                Polyline(offsets, 2.2f);
                DimensionLabel(mid.At(-mid.width / 2 - separation),
                    $"{road.street.id}  ·  {(curved ? "曲線長" : "長")} {curve.Length:F1} m  ·  方位 {Bearing(facing):F1}°");
                if (Mathf.Abs(start.width - end.width) < .005f)
                {
                    // Place a constant-width dimension away from the occupied junction mouth.
                    DrawWidth(curve.AtDistance(curve.Length * .62f));
                }
                else
                {
                    DrawWidth(start);
                    DrawWidth(end);
                }
            }
            if (node != null && CurrentCorner() == null) DrawJunctionAngles(node, measured.Where(road => road.street.start == node || road.street.end == node));
        }

        static void DrawWidth(DistrictCurve.Section section)
        {
            var a = section.At(-section.width / 2);
            var b = section.At(section.width / 2);
            float tick = HandleUtility.GetHandleSize(DistrictGeometry.World(section.point)) * .038f;
            Polyline(new[] { a, b }, 2.2f);
            foreach (var edge in new[] { a, b }) Polyline(new[] { edge - section.forward * tick, edge + section.forward * tick }, 3);
            DimensionLabel(section.At(section.width / 2 + tick * 2), $"寬 {section.width:F2} m");
        }

        void DrawJunctionAngles(string nodeId, System.Collections.Generic.IEnumerable<DistrictGeometry.Road> roads)
        {
            var directions = roads.Select(road => OutDirection(road, nodeId)).OrderBy(Bearing).ToArray();
            if (directions.Length < 2) return;
            var point = draft.FindNode(nodeId).point;
            float radius = HandleUtility.GetHandleSize(DistrictGeometry.World(point)) * .30f;
            for (int i = 0; i < directions.Length; i++)
            {
                var a = directions[i];
                float angle = Mathf.Repeat(Bearing(directions[(i + 1) % directions.Length]) - Bearing(a), 360);
                if (angle < .1f || angle > 180.01f || (directions.Length == 2 && i == 1 && Mathf.Abs(angle - 180) < .01f)) continue;
                Handles.DrawWireArc(DistrictGeometry.World(point, .045f), Vector3.up, DistrictGeometry.World(a), angle, radius, 2.2f);
                float middle = (Bearing(a) + angle / 2) * Mathf.Deg2Rad;
                DimensionLabel(point + new Vector2(Mathf.Sin(middle), Mathf.Cos(middle)) * radius * 1.08f, $"{angle:F0}°");
            }
        }

        static void DimensionLabel(Vector2 point, string text) => DrawTag(point, text);

        System.Collections.Generic.IEnumerable<DistrictGeometry.Road> RoadsAt(string node) =>
            geometry.roads.Where(road => road.street.start == node || road.street.end == node);

        static Vector2 OutDirection(DistrictGeometry.Road road, string node) =>
            road.street.start == node ? road.curve.Sections[0].forward : -road.curve.Sections[^1].forward;

        internal static float Bearing(Vector2 direction) =>
            Mathf.Repeat(Mathf.Atan2(direction.x, direction.y) * Mathf.Rad2Deg, 360);

        static void DrawScale(SceneView view)
        {
            var centre = new Vector2(view.pivot.x, view.pivot.z);
            float size = view.camera.orthographicSize;
            float wide = size * view.camera.aspect;
            float step = Mathf.Max(1, Mathf.Ceil(size / 55) * 10);
            if (size < 55) step = 1;
            for (float x = Mathf.Ceil((centre.x - wide) / step) * step; x < centre.x + wide; x += step)
            {
                bool major = Mathf.Abs(x % 10) < .001f;
                Handles.color = new Color(.58f, .65f, .70f, major ? .28f : .09f);
                Handles.DrawLine(new Vector3(x, -.022f, centre.y - size), new Vector3(x, -.022f, centre.y + size), major ? 1.4f : 0);
            }
            for (float z = Mathf.Ceil((centre.y - size) / step) * step; z < centre.y + size; z += step)
            {
                bool major = Mathf.Abs(z % 10) < .001f;
                Handles.color = new Color(.58f, .65f, .70f, major ? .28f : .09f);
                Handles.DrawLine(new Vector3(centre.x - wide, -.022f, z), new Vector3(centre.x + wide, -.022f, z), major ? 1.4f : 0);
            }
            float length = size < 18 ? 2 : size < 32 ? 5 : size < 120 ? 10 : 25;
            float pixels = Vector2.Distance(HandleUtility.WorldToGUIPoint(Vector3.zero),
                HandleUtility.WorldToGUIPoint(new Vector3(length, 0, 0)));
            Handles.BeginGUI();
            float y = view.position.height - 53;
            EditorGUI.DrawRect(new Rect(18, y - 22, Mathf.Max(63, pixels + 14), 33), OutlineShadow);
            GUI.Label(new Rect(25, y - 22, 76, 21), $"{length:0} m",
                scaleTag ??= new GUIStyle(EditorStyles.whiteBoldLabel) { fontSize = 14 });
            EditorGUI.DrawRect(new Rect(25, y, pixels, 3), Selected);
            Handles.EndGUI();
        }

        void DrawHandles()
        {
            Handles.color = Selected;
            var corner = CurrentCorner();
            if (corner != null && corner.firstAvailable > .01f && corner.secondAvailable > .01f)
            {
                CornerHandle(corner, true);
                CornerHandle(corner, false);
                if (corner.definition is { type: DistrictCornerType.Custom, hasFold: true } record)
                    MoveHandle(corner.apex + record.foldOffset, p => record.foldOffset = p - corner.apex, true);
                return;
            }
            var node = draft.FindNode(selectedNode);
            if (node != null) NodeHandle(node);
            var road = geometry.roads.Find(entry => entry.street.id == selectedRoad);
            if (road == null) return;
            var street = road.street;
            if (street.start != selectedNode) StreetEndHandle(street, true);
            if (street.end != selectedNode) StreetEndHandle(street, false);
            for (int i = 0; i < street.knots.Count; i++)
            {
                int index = i;
                var knot = street.knots[i];
                MoveHandle(knot.point, p => { knot.point = p; street.knots[index] = knot; selectedKnot = index; });
            }
            if (selectedKnot < 0 || selectedKnot >= street.knots.Count) return;
            var selected = street.knots[selectedKnot];
            var first = selected.point + selected.incoming;
            var last = selected.point + selected.outgoing;
            Polyline(new[] { first, last }, 1);
            MoveHandle(first, p => SetTangent(street, p - selected.point, true), true);
            MoveHandle(last, p => SetTangent(street, p - selected.point, false), true);
        }

        void NodeHandle(DistrictNode node)
        {
            if (node.positionLocked) return;
            MoveHandle(node.point, point =>
            {
                draggedNode = node.id;
                node.MoveTo(point);
            });
        }

        void StreetEndHandle(DistrictStreet street, bool start)
        {
            var node = draft.FindNode(start ? street.start : street.end);
            var offset = start ? street.startOffset : street.endOffset;
            if (node.positionLocked)
            {
                if (offset != Vector2.zero && Event.current.type == EventType.Repaint)
                    DrawLockedEndpoint(node.point + offset, true);
                return;
            }
            if (offset == Vector2.zero)
            {
                NodeHandle(node);
                return;
            }
            MoveHandle(node.point + offset, point =>
            {
                if (start) street.startOffset = point - node.point;
                else street.endOffset = point - node.point;
            });
        }

        void SetTangent(DistrictStreet street, Vector2 value, bool incoming)
        {
            var knot = street.knots[selectedKnot];
            if (incoming) { knot.incoming = value; knot.outgoing = -value.normalized * knot.outgoing.magnitude; }
            else { knot.outgoing = value; knot.incoming = -value.normalized * knot.incoming.magnitude; }
            street.knots[selectedKnot] = knot;
        }

        void CornerHandle(DistrictGeometry.Corner corner, bool first)
        {
            var direction = first ? corner.firstDirection : corner.secondDirection;
            float cut = first ? corner.firstCut : corner.secondCut;
            MoveHandle(corner.apex + direction * cut, p =>
            {
                var record = corner.definition ?? draft.AddCorner(corner.node, corner.first, corner.second);
                if (record.type is DistrictCornerType.Automatic or DistrictCornerType.Round)
                {
                    record.type = DistrictCornerType.Custom;
                    record.firstCut = corner.firstCut; record.secondCut = corner.secondCut;
                }
                float next = Mathf.Max(.05f, Vector2.Dot(p - corner.apex, direction));
                if (first) record.firstCut = next;
                else record.secondCut = next;
            }, true);
        }

        void MoveHandle(Vector2 point, Action<Vector2> change, bool small = false)
        {
            var world = DistrictGeometry.World(point);
            var moved = Handles.FreeMoveHandle(world, HandleUtility.GetHandleSize(world) * (small ? .10f : .15f),
                Vector3.zero, small ? Handles.CircleHandleCap : Handles.DotHandleCap);
            if ((moved - world).sqrMagnitude < .000001f) return;
            var target = Snap(new Vector2(moved.x, moved.z), subdivision: small ? .25f : 1);
            if ((target - point).sqrMagnitude < .000001f) return;
            beforeDrag ??= JsonUtility.ToJson(draft);
            change(target);
            MarkEdited();
        }

        void Click(Vector2 point)
        {
            message = null;
            if (mode == ToolMode.Markings) ClickMarkings(point);
            else if (mode == ToolMode.Junction) ClickJunction(point);
            else if (mode == ToolMode.Roadside) ClickRoadside(point);
            else if (mode == ToolMode.Select)
            {
                ClearSelection();
                var node = PickNode(point, lockedOnly: !showRoadGuides);
                var corner = showRoadGuides ? geometry.corners.OrderBy(value => Vector2.Distance(value.Marker, point)).FirstOrDefault() : null;
                if (corner != null && Near(corner.Marker, point, .092f) &&
                    (node == null || (corner.Marker - point).sqrMagnitude < (node.point - point).sqrMagnitude))
                { selectedNode = corner.node; firstCornerRoad = corner.first; secondCornerRoad = corner.second; }
                else if (node != null) selectedNode = node.id;
                else if (PickRoad(point, out var road, out _)) selectedRoad = road.street.id;
            }
            else if (mode == ToolMode.CurvePoint)
            {
                if (PickRoad(point, out var road, out var sample) && road.street.id == selectedRoad &&
                    Mathf.Abs(sample.parameter - Mathf.Round(sample.parameter)) > .025f)
                {
                    Edit("新增曲線點", () => selectedKnot = draft.InsertKnot(road.street, road.curve, sample.parameter));
                    SetMode(ToolMode.Select);
                }
                else message = "請點選已選街段內部，與既有控制點稍微錯開。";
            }
            else if (!pending.HasValue) SetStart(point);
            else FinishRoad(point);
            Repaint();
            SceneView.RepaintAll();
        }

        void SetStart(Vector2 point)
        {
            if (mode == ToolMode.JoinFromEdge)
            {
                if (PickRoadEdge(point, out var edge)) pending = edge;
                else message = "請把游標移到道路外緣，等接出提示再點。";
                return;
            }
            var start = PlacementAt(point);
            if (mode == ToolMode.JoinAlley && start.Label == null)
            { message = "請點選道路或路口作為巷口。"; return; }
            pending = start;
        }

        RoadAnchor PlacementAt(Vector2 point) => PickAttachment(point, out var target) ? target : new RoadAnchor(Snap(point));

        bool PickRoadEdge(Vector2 point, out RoadAnchor target)
        {
            float range = Mathf.Clamp(HandleUtility.GetHandleSize(DistrictGeometry.World(point)) * .10f, .5f, 2.5f);
            return LocateRoadEdge(draft, geometry, point, range, out target);
        }

        internal static bool LocateRoadEdge(DistrictDraft draft, DistrictGeometry geometry, Vector2 point,
            float range, out RoadAnchor target)
        {
            float bestDistance = range * range;
            Vector2 bestPoint = default;
            DistrictNode bestNode = null;
            DistrictGeometry.Road bestRoad = null;
            string bestLabel = null;

            foreach (var end in geometry.ends)
            {
                var node = draft.FindNode(end.node);
                string label = $"從 {end.street.id} 路緣接出";
                for (int i = 1; i < end.edge.Length; i++)
                    Consider(end.edge[i - 1], end.edge[i], label, node, null);
            }
            foreach (var corner in geometry.corners)
            {
                var node = draft.FindNode(corner.node);
                string label = $"從 {corner.node} 路口外緣接出";
                for (int i = 1; i < corner.edge.Length; i++)
                    Consider(corner.edge[i - 1], corner.edge[i], label, node, null);
            }
            foreach (var road in geometry.roads)
            {
                string label = $"從 {road.street.id} 路緣接出";
                for (int i = 1; i < road.sections.Length; i++)
                {
                    var a = road.sections[i - 1];
                    var b = road.sections[i];
                    Consider(a.At(-a.width / 2), b.At(-b.width / 2), label, null, road);
                    Consider(a.At(a.width / 2), b.At(b.width / 2), label, null, road);
                }
            }
            if (bestRoad != null)
            {
                var section = bestRoad.curve.Nearest(bestPoint);
                bestNode = draft.FindNode(bestRoad.BranchAnchor(section.distance));
                target = new RoadAnchor(bestPoint, bestNode, bestNode == null ? bestRoad : null, section, bestLabel);
            }
            else
            {
                target = new RoadAnchor(bestPoint, bestNode, edgeLabel: bestLabel);
            }
            return bestLabel != null;

            void Consider(Vector2 a, Vector2 b, string label, DistrictNode node, DistrictGeometry.Road road)
            {
                var delta = b - a;
                if (delta.sqrMagnitude < .000001f) return;
                var hit = a + delta * Mathf.Clamp01(Vector2.Dot(point - a, delta) / delta.sqrMagnitude);
                float distance = (point - hit).sqrMagnitude;
                if (distance >= bestDistance) return;
                bestDistance = distance;
                bestPoint = hit;
                bestNode = node;
                bestRoad = road;
                bestLabel = label;
            }
        }

        bool PickAttachment(Vector2 point, out RoadAnchor target, string excludedNode = null)
        {
            var node = PickNode(point, excludedNode);
            if (node != null)
            {
                target = new RoadAnchor(node.point, node: node);
                return true;
            }
            bool found = PickRoad(point, out var road, out var section, excludedNode);
            target = found ? AnchorOnRoad(draft, road, section) : default;
            return found;
        }

        internal static RoadAnchor AnchorOnRoad(DistrictDraft draft, DistrictGeometry.Road road, DistrictCurve.Section section)
        {
            var node = draft.FindNode(road.BranchAnchor(section.distance));
            return node != null ? new RoadAnchor(node.point, node: node) : new RoadAnchor(section.point, road: road, section: section);
        }

        void FinishRoad(Vector2 point)
        {
            var currentMode = mode;
            var from = pending.Value;
            var to = PlacementAt(point);
            if (Vector2.Distance(from.point, to.point) < 2)
            { message = "兩端至少相隔 2 m，請再選一次終點。"; return; }
            if (from.SharesStreetWith(to, draft))
            { message = "兩端已在同一街段，請選另一個終點。"; return; }
            Edit(mode == ToolMode.JoinFromEdge ? "從路緣接出道路" : mode == ToolMode.JoinAlley ? "接出支巷" : "畫道路", () =>
            {
                ClearSelection();
                int lanes = mode == ToolMode.DrawRoad ? roadLanes : branchLanes;
                float width = mode == ToolMode.DrawRoad ? roadWidth : branchWidth;
                selectedRoad = ConnectAnchors(draft, from, to, lanes, width).id;
            });
            SetMode(currentMode == ToolMode.JoinFromEdge ? currentMode : ToolMode.Select);
        }

        internal static DistrictStreet ConnectAnchors(DistrictDraft draft, RoadAnchor from, RoadAnchor to, int lanes, float width)
        {
            var start = from.Connect(draft);
            var destination = to.Connect(draft);
            var street = draft.AddStreet(start, destination, lanes, width);
            street.startOffset = from.OffsetFrom(start);
            street.endOffset = to.OffsetFrom(destination);
            return street;
        }

        void Edit(string label, Action change)
        {
            EndDrag();
            string before = JsonUtility.ToJson(draft);
            change();
            pending = null;
            history.Record(draft, before, label);
            MarkEdited();
        }

        void EndDrag()
        {
            if (beforeDrag == null) return;
            if (draft) history.Record(draft, beforeDrag, buildingDragLabel ?? "拖曳道路控制點");
            beforeDrag = draggedNode = null;
            buildingDragLabel = null;
            Repaint();
            SceneView.RepaintAll();
        }

        void RestoreEdit(bool forward)
        {
            EndDrag();
            if (!history.Restore(draft, forward)) return;
            var previous = mode;
            CancelTool();
            if (previous is ToolMode.Buildings or ToolMode.Roadside or ToolMode.Junction) mode = previous;
            if (draft.FindBuilding(selectedBuilding) == null) selectedBuilding = null;
            if (selectedRoad != null && draft.FindStreet(selectedRoad) == null) ClearSelection();
            if (selectedNode != null && draft.FindNode(selectedNode) == null) ClearSelection();
            selectedKnot = -1;
            MarkEdited();
        }

        void MarkEdited()
        {
            EditorUtility.SetDirty(draft);
            EditorSceneManager.MarkSceneDirty(draft.gameObject.scene);
            Refresh();
        }

        void SetMode(ToolMode next)
        {
            if (next == ToolMode.Buildings && mode != next) scroll = Vector2.zero;
            CancelTool();
            mode = next;
            SceneView.RepaintAll();
            Repaint();
        }
        void CancelTool()
        {
            pending = null;
            CancelMarkPlacement();
            CancelBuildingPlacement();
            ResetRoadsidePlacement();
            placingSignalPole = null;
            waypointAction = 0;
            mode = ToolMode.Select;
            message = null;
        }
        void ClearSelection()
        {
            selectedRoad = selectedNode = firstCornerRoad = secondCornerRoad = null;
            selectedKnot = -1;
            ResetRoadsidePlacement();
        }
        DistrictGeometry.Corner CurrentCorner() => geometry?.corners.Find(corner =>
            corner.node == selectedNode && corner.first == firstCornerRoad && corner.second == secondCornerRoad);

        DistrictNode PickNode(Vector2 p, string excludedNode = null, bool lockedOnly = false) =>
            draft.nodes.Where(node => node.id != excludedNode && (!lockedOnly || node.positionLocked))
            .OrderBy(node => (node.point - p).sqrMagnitude)
            .FirstOrDefault(node => excludedNode == null ? Near(node.point, p, .087f) : Vector2.Distance(node.point, p) < 1);
        static bool Near(Vector2 a, Vector2 b, float size) =>
            Vector2.Distance(a, b) < Mathf.Clamp(HandleUtility.GetHandleSize(DistrictGeometry.World(a)) * size, .45f, 2.4f);

        Vector2 Snap(Vector2 point, float subdivision = 1) =>
            snap ? new Vector2(Mathf.Round(point.x / subdivision), Mathf.Round(point.y / subdivision)) * subdivision : point;

        bool PickRoad(Vector2 point, out DistrictGeometry.Road road, out DistrictCurve.Section sample, string excludedNode = null)
        {
            road = null; sample = default;
            float best = float.PositiveInfinity;
            foreach (var option in geometry.roads)
            {
                if (excludedNode != null && HasNode(option.street, excludedNode)) continue;
                var nearest = option.curve.Nearest(point);
                float distance = Vector2.Distance(point, nearest.point);
                if (distance >= best || distance > nearest.width / 2 + 1.2f) continue;
                road = option; sample = nearest; best = distance;
            }
            return road != null;
        }

        static void Polyline(Vector2[] points, float width) =>
            Handles.DrawAAPolyLine(width, points.Select(point => DistrictGeometry.World(point, .045f)).ToArray());
    }
}
