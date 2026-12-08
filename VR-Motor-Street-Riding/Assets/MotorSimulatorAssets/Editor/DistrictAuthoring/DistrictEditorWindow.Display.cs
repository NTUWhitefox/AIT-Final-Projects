using System;
using System.Collections.Generic;
using System.Linq;
using AIT.Riding.Authoring;
using UnityEditor;
using UnityEngine;

namespace AIT.Riding.Editor
{
    public sealed partial class DistrictEditorWindow
    {
        enum StopLineDisplay { SelectedRoad, Nearby, Off }
        static readonly int[] PanelSizes = { 15, 17, 19 };
        static readonly string[] PanelSizeNames = { "15", "17", "19" };
        static readonly string[] StopDisplays = { "已選道路", "視窗附近", "關閉" };
        static readonly Color OutlineShadow = new(.05f, .09f, .12f, .94f);
        static readonly Color StopAccent = new(1f, .76f, .39f);
        static readonly Color LockedAccent = new(1f, .72f, .24f);

        [SerializeField] int panelFont = 15;
        [SerializeField] bool showRoadGuides = true, showGrid = true, showRoofContrast = true, displayExpanded;
        [SerializeField] StopLineDisplay stopLineDisplay = StopLineDisplay.SelectedRoad;
        readonly Dictionary<GUIStyle, GUIStyle> panelStyles = new();
        static GUIStyle sceneTag, scaleTag, stopTag;

        float PanelRow => panelFont + 10;

        GUIStyle PanelStyle(GUIStyle original)
        {
            if (!panelStyles.TryGetValue(original, out var style))
            {
                style = new GUIStyle(original) { fixedHeight = 0 };
                panelStyles.Add(original, style);
            }
            style.fontSize = panelFont;
            return style;
        }

        void PanelLabel(string label, GUIStyle style = null) => GUILayout.Label(label, PanelStyle(style ?? EditorStyles.label));

        void PanelLabel(string label, string value)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                PanelLabel(label);
                GUILayout.FlexibleSpace();
                PanelLabel(value);
            }
        }

        bool PanelButton(string label, float height = 0) => PanelButton(new GUIContent(label), height);

        bool PanelButton(GUIContent label, float height = 0) =>
            GUILayout.Button(label, PanelStyle(GUI.skin.button), GUILayout.Height(Mathf.Max(PanelRow + 2, height)));

        int PanelToolbar(int selected, string[] options)
        {
            var style = PanelStyle(EditorStyles.miniButton);
            float required = options.Max(label => style.CalcSize(new GUIContent(label)).x) * options.Length + 28;
            int columns = position.width >= required ? options.Length : (options.Length + 1) / 2;
            return GUILayout.SelectionGrid(selected, options, columns, style,
                GUILayout.Height(PanelRow * Mathf.CeilToInt((float)options.Length / columns)));
        }

        Rect PanelField(string label)
        {
            var style = PanelStyle(EditorStyles.label);
            float labelWidth = style.CalcSize(new GUIContent(label)).x + 10;
            if (labelWidth > (position.width - 24) * .48f)
            {
                PanelLabel(label, EditorStyles.wordWrappedLabel);
                return EditorGUILayout.GetControlRect(false, PanelRow);
            }
            var row = EditorGUILayout.GetControlRect(false, PanelRow);
            float split = Mathf.Min(row.width * .55f, Mathf.Max(labelWidth, position.width * .43f));
            GUI.Label(new Rect(row.x, row.y, split, row.height), label, style);
            return new Rect(row.x + split, row.y, Mathf.Max(1, row.width - split), row.height);
        }

        int PanelPopup(string label, int selected, string[] options) =>
            EditorGUI.Popup(PanelField(label), selected, options, PanelStyle(EditorStyles.popup));

        int PanelIntPopup(string label, int value, string[] options, int[] values)
        {
            int current = Mathf.Max(0, Array.IndexOf(values, value));
            return values[PanelPopup(label, current, options)];
        }

        float PanelFloat(string label, float value) =>
            EditorGUI.DelayedFloatField(PanelField(label), value, PanelStyle(EditorStyles.numberField));

        int PanelInt(string label, int value) =>
            EditorGUI.DelayedIntField(PanelField(label), value, PanelStyle(EditorStyles.numberField));

        int PanelMask(string label, int value, string[] options) =>
            EditorGUI.MaskField(PanelField(label), value, options, PanelStyle(EditorStyles.popup));

        bool PanelToggle(string label, bool value) =>
            EditorGUI.ToggleLeft(EditorGUILayout.GetControlRect(false, PanelRow), label, value, PanelStyle(EditorStyles.label));

        bool PanelFoldout(bool expanded, string label) => EditorGUI.Foldout(
            EditorGUILayout.GetControlRect(false, PanelRow), expanded, label, true, PanelStyle(EditorStyles.foldout));

        float PanelSlider(string label, float value, float min, float max)
        {
            var row = PanelField(label);
            float fieldWidth = Mathf.Min(64, row.width * .48f);
            var slider = new Rect(row.x, row.y + (row.height - 18) / 2, Mathf.Max(1, row.width - fieldWidth - 7), 18);
            value = GUI.HorizontalSlider(slider, value, min, max);
            var field = new Rect(row.xMax - fieldWidth, row.y, fieldWidth, row.height);
            return Mathf.Clamp(EditorGUI.DelayedFloatField(field, value, PanelStyle(EditorStyles.numberField)), min, max);
        }

        void PanelNotice(string text, MessageType severity)
        {
            var style = PanelStyle(EditorStyles.helpBox);
            style.wordWrap = true;
            var colour = GUI.contentColor;
            GUI.contentColor = severity switch
            {
                MessageType.Error => EditorGUIUtility.isProSkin ? new Color(1, .77f, .70f) : new Color(.55f, .13f, .08f),
                MessageType.Warning => EditorGUIUtility.isProSkin ? new Color(1, .86f, .64f) : new Color(.46f, .28f, .06f),
                _ => colour
            };
            GUILayout.Label(text, style);
            GUI.contentColor = colour;
        }

        void ShowDisplayOptions()
        {
            displayExpanded = PanelFoldout(displayExpanded, "畫面顯示");
            if (!displayExpanded) return;
            int nextFont = PanelIntPopup("面板字級", panelFont, PanelSizeNames, PanelSizes);
            if (nextFont != panelFont)
                EditorApplication.delayCall += () => { if (this) { panelFont = nextFont; Repaint(); } };
            bool nextSurface = PanelToggle("即時路面", liveSurface);
            if (nextSurface != liveSurface) { liveSurface = nextSurface; Refresh(); }
            bool nextRoofContrast = PanelToggle("俯視屋頂對比", showRoofContrast);
            if (nextRoofContrast != showRoofContrast)
            {
                showRoofContrast = nextRoofContrast;
                ClearBuildingVisuals();
                SyncBuildingVisuals();
                SceneView.RepaintAll();
            }
            EditorGUI.BeginChangeCheck();
            showRoadGuides = PanelToggle("道路輪廓與節點", showRoadGuides);
            showDimensions = PanelToggle("尺寸與角度", showDimensions);
            showGrid = PanelToggle("格線與比例尺", showGrid);
            stopLineDisplay = (StopLineDisplay)PanelPopup("停止線提示", (int)stopLineDisplay, StopDisplays);
            if (EditorGUI.EndChangeCheck()) SceneView.RepaintAll();
        }

        static void DrawTag(Vector2 point, string text) => Handles.Label(DistrictGeometry.World(point, .09f), text,
            sceneTag ??= new GUIStyle(EditorStyles.helpBox)
            {
                fontSize = 14, fontStyle = FontStyle.Bold, padding = new RectOffset(7, 7, 4, 4)
            });

        static void SelectedOutline(Vector2[] points, float width = 5)
        {
            Handles.color = OutlineShadow;
            Polyline(points, width + 3);
            Handles.color = Selected;
            Polyline(points, width);
        }

        static void DrawNodeRing(Vector2 point, float size, bool selected)
        {
            var at = DistrictGeometry.World(point, .08f);
            float radius = HandleUtility.GetHandleSize(at) * size;
            if (selected)
            {
                Handles.color = OutlineShadow;
                Handles.DrawWireDisc(at, Vector3.up, radius, 5);
                Handles.color = Selected;
            }
            Handles.DrawWireDisc(at, Vector3.up, radius, selected ? 3 : 2);
        }

        static void DrawLockedEndpoint(Vector2 point, bool selected)
        {
            var at = DistrictGeometry.World(point, .08f);
            float half = HandleUtility.GetHandleSize(at) * (selected ? .095f : .071f);
            var diamond = new[] { at + Vector3.forward * half, at + Vector3.right * half,
                at - Vector3.forward * half, at - Vector3.right * half };
            using var colour = new Handles.DrawingScope(LockedAccent);
            Handles.DrawAAConvexPolygon(diamond);
            Handles.color = OutlineShadow;
            Handles.DrawAAPolyLine(selected ? 3.5f : 2.5f,
                diamond[0], diamond[1], diamond[2], diamond[3], diamond[0]);
        }

        static float MarkPickDistance(Vector2 point, DistrictPaintGeometry.Placement placement, float halfDepth)
        {
            var delta = point - placement.origin;
            float x = Mathf.Max(0, Mathf.Abs(Vector2.Dot(delta, placement.across)) - placement.width / 2);
            float y = Mathf.Max(0, Mathf.Abs(Vector2.Dot(delta, placement.forward)) - halfDepth);
            return Mathf.Sqrt(x * x + y * y);
        }

        static bool MarkIsOnRoad(DistrictGeometry.Road road, DistrictPaintGeometry.Placement placement) =>
            placement.station >= road.sections[0].distance && placement.station <= road.sections[^1].distance;

        bool TrySelectStopLine(Vector2 point) => TrySelectRoadMark(point, DistrictMarkKind.StopLine);

        bool TrySelectRoadMark(Vector2 point, DistrictMarkKind kind)
        {
            var candidates = geometry.roads.SelectMany(road => road.street.surfaceMarks
                .Where(mark => mark.kind == kind)
                .Select(mark => (road, mark, placement: DistrictPaintGeometry.Locate(road, mark))));
            var hit = candidates.Where(item => MarkIsOnRoad(item.road, item.placement))
                .Select(item => (item.road, item.mark, distance: MarkPickDistance(point, item.placement,
                    kind == DistrictMarkKind.Crosswalk ? item.mark.length / 2 : 0)))
                .OrderBy(item => item.distance).FirstOrDefault();
            if (hit.mark == null || hit.distance >
                Mathf.Clamp(HandleUtility.GetHandleSize(DistrictGeometry.World(point)) * .075f, .3f, 1.2f))
                return false;
            ClearSelection();
            selectedRoad = hit.road.street.id;
            selectedMark = hit.mark.id;
            return true;
        }

        void DrawStopLineBadges(SceneView view)
        {
            if (stopLineDisplay == StopLineDisplay.Off) return;
            var camera = view.camera;
            var candidates = new List<(Vector2 shoulder, Vector2 direction, bool selected, float priority)>();
            foreach (var road in geometry.roads)
            {
                bool activeRoad = road.street.id == selectedRoad;
                if (stopLineDisplay == StopLineDisplay.SelectedRoad && !activeRoad) continue;
                foreach (var mark in road.street.surfaceMarks)
                {
                    if (mark.kind != DistrictMarkKind.StopLine) continue;
                    var p = DistrictPaintGeometry.Locate(road, mark);
                    if (!MarkIsOnRoad(road, p)) continue;
                    var shoulder = DistrictGeometry.World(p.At(p.width / 2, 0), .09f);
                    var viewport = camera.WorldToViewportPoint(shoulder);
                    if (viewport.z <= 0 || viewport.x is < .02f or > .98f || viewport.y is < .04f or > .96f) continue;
                    var pixel = HandleUtility.WorldToGUIPoint(shoulder);
                    var towardsKerb = pixel - HandleUtility.WorldToGUIPoint(DistrictGeometry.World(p.origin, .09f));
                    if (towardsKerb.sqrMagnitude < 4) continue;
                    bool active = mode == ToolMode.Markings && paintTool == PaintTool.StopLine && activeRoad && mark.id == selectedMark;
                    float priority = new Vector2(viewport.x - .5f, viewport.y - .5f).sqrMagnitude;
                    candidates.Add((pixel, towardsKerb.normalized, active, activeRoad ? priority - 1 : priority));
                }
            }
            if (candidates.Count == 0) return;
            var used = new List<Rect>(12);
            Handles.BeginGUI();
            foreach (var item in candidates.OrderByDescending(item => item.selected).ThenBy(item => item.priority))
            {
                var center = item.shoulder + item.direction * 23;
                var badge = new Rect(center.x - 12, center.y - 12, 24, 24);
                var margin = new Rect(badge.x - 6, badge.y - 5, badge.width + 12, badge.height + 10);
                if (used.Any(rect => rect.Overlaps(margin))) continue;
                used.Add(margin);
                var accent = item.selected ? Selected : StopAccent;
                Handles.color = accent;
                Handles.DrawAAPolyLine(2, item.shoulder, center);
                EditorGUI.DrawRect(badge, OutlineShadow);
                EditorGUI.DrawRect(new Rect(badge.x, badge.yMax - 2, badge.width, 2), accent);
                stopTag ??= new GUIStyle(EditorStyles.whiteLabel)
                    { alignment = TextAnchor.MiddleCenter, fontSize = 15, fontStyle = FontStyle.Bold };
                GUI.Label(badge, "停", stopTag);
                if (used.Count == 12) break;
            }
            Handles.EndGUI();
        }
    }
}
