using System;
using System.Linq;
using AIT.Riding.Authoring;
using UnityEditor;
using UnityEngine;

namespace AIT.Riding.Editor
{
    public sealed partial class DistrictEditorWindow
    {
        [SerializeField] string selectedMovement, partnerNode;
        [SerializeField] bool showJunctionMovements = true;
        int waypointAction;

        void ShowTrafficJunction(DistrictSignalLayout layout)
        {
            var junction = layout.trafficJunction;
            if (junction == null)
            {
                if (layout.plan?.enabled != true && layout.CanEnable && PanelButton("以這個節點定義路口"))
                {
                    Edit("建立單節點路口", () => draft.AddTrafficJunction(layout.node.id));
                    return;
                }
                var neighbors = layout.approaches.Select(arm => arm.atStart ? arm.road.street.end : arm.road.street.start)
                    .Distinct().Where(id => draft.JunctionAt(id) == null && geometry.junctions.Any(area => area.id == id)).ToArray();
                if (neighbors.Length == 0) return;
                int current = Mathf.Max(0, Array.IndexOf(neighbors, partnerNode));
                partnerNode = neighbors[PanelPopup("相鄰節點", current, neighbors)];
                if (PanelButton("與相鄰節點共同定義路口"))
                    Edit("建立跨節點路口", () => draft.AddTrafficJunction(layout.node.id, partnerNode));
                return;
            }

            var label = EditorGUI.DelayedTextField(PanelField("路口名稱"), junction.label ?? "");
            if (label != (junction.label ?? "")) Edit("更改路口名稱", () => junction.label = label.Trim());
            PanelLabel("組成節點", string.Join("、", junction.nodes));
            if (layout.internalRoads.Length > 0)
                PanelLabel("路口內街段", string.Join("、", layout.internalRoads.Select(road => road.street.id)));
            showJunctionMovements = PanelToggle("在 Scene View 顯示動線", showJunctionMovements);
            PanelLabel("車道動線", EditorStyles.boldLabel);

            var records = junction.movements;
            int selected = records.FindIndex(value => value.id == selectedMovement);
            for (int i = 0; i < records.Count; i++)
            {
                var value = records[i];
                string from = layout.approaches.FirstOrDefault(arm => arm.Id == value.entry)?.road.street.id ?? "失效入口";
                string to = layout.approaches.FirstOrDefault(arm => arm.Id == value.exit)?.road.street.id ?? "失效出口";
                if (PanelButton($"{(i == selected ? "● " : "")}{from} ({value.entryLane}) → {to} ({value.exitLane})"))
                {
                    selected = i;
                    selectedMovement = value.id;
                    waypointAction = 0;
                    SceneView.RepaintAll();
                }
            }
            using (new EditorGUI.DisabledScope(layout.approaches.Length < 2))
                if (PanelButton("新增車道動線"))
                {
                    var entry = layout.approaches.FirstOrDefault(arm => arm.Id == signalArm) ?? layout.approaches[0];
                    var exit = layout.approaches.Where(arm => arm != entry).OrderBy(arm => Vector2.Dot(arm.Inward, entry.Inward)).First();
                    var movement = new DistrictJunctionMovement { id = Guid.NewGuid().ToString("N"), entry = entry.Id, exit = exit.Id };
                    Edit("新增車道動線", () => records.Add(movement));
                    selectedMovement = movement.id;
                    waypointAction = 0;
                    return;
                }

            if (selected >= 0) ShowJunctionMovement(layout, records[selected]);
            if (PanelButton("移除路口定義及其號誌"))
                Edit("移除路口定義及其號誌", () => draft.RemoveTrafficJunction(junction));
        }

        void ShowJunctionMovement(DistrictSignalLayout layout, DistrictJunctionMovement movement)
        {
            using var box = new EditorGUILayout.VerticalScope(EditorStyles.helpBox);
            var entry = Pick("入口", movement.entry);
            var exit = Pick("出口", movement.exit);
            int entryLane = Mathf.Clamp(PanelInt("進口車道（內側為 1）", movement.entryLane), 1, entry?.Lanes ?? 1);
            int exitLane = Mathf.Clamp(PanelInt("出口車道（內側為 1）", movement.exitLane), 1, exit?.Lanes ?? 1);
            float width = PanelFloat("檢查通行寬度 (m)", movement.width);
            width = float.IsFinite(width) ? Mathf.Clamp(width, .55f, 4) : movement.width;
            if (entry?.Id != movement.entry || exit?.Id != movement.exit || entryLane != movement.entryLane ||
                exitLane != movement.exitLane || width != movement.width)
                Edit("修改車道動線", () =>
                {
                    movement.entry = entry?.Id;
                    movement.exit = exit?.Id;
                    movement.entryLane = entryLane;
                    movement.exitLane = exitLane;
                    movement.width = width;
                });

            if (PanelButton(waypointAction == -1 ? "取消新增轉折點" : "到圖上加轉折點"))
                waypointAction = waypointAction == -1 ? 0 : -1;
            for (int i = 0; i < movement.waypoints.Count; i++)
            {
                using var row = new EditorGUILayout.HorizontalScope();
                if (PanelButton(waypointAction == i + 1 ? $"取消移動點 {i+1}" : $"移動點 {i+1}"))
                    waypointAction = waypointAction == i + 1 ? 0 : i + 1;
                if (!PanelButton($"移除點 {i+1}")) continue;
                int removed = i;
                Edit("移除動線轉折點", () => movement.waypoints.RemoveAt(removed));
                waypointAction = 0;
                break;
            }
            if (waypointAction != 0) PanelLabel("點 Scene View 設定位置。", EditorStyles.wordWrappedLabel);
            var runtime = layout.movements.Find(path => path.definition == movement);
            if (runtime != null && runtime.MinimumRadius < 100)
                PanelLabel("最小轉彎半徑", $"{runtime.MinimumRadius:F1} m");
            if (runtime != null && runtime.conflicts.Length > 0)
                PanelLabel("有交會的動線", $"{runtime.conflicts.Length} 條");
            if (PanelButton("移除這條動線"))
            {
                Edit("移除車道動線", () => layout.trafficJunction.movements.Remove(movement));
                selectedMovement = null;
                waypointAction = 0;
            }

            DistrictSignalLayout.Approach Pick(string label, string id)
            {
                int at = Array.FindIndex(layout.approaches, arm => arm.Id == id);
                var choices = layout.approaches.Select(arm => $"{arm.road.street.id} · 節點 {arm.Node}").Prepend("選擇街段").ToArray();
                int choice = PanelPopup(label, at + 1, choices) - 1;
                return choice < 0 ? null : layout.approaches[choice];
            }
        }

        bool PlaceMovementWaypoint(DistrictSignalLayout layout, Vector2 point)
        {
            if (waypointAction == 0) return false;
            var movement = layout.movements.Find(path => path.definition.id == selectedMovement);
            if (movement == null) { waypointAction = 0; return false; }
            var list = movement.definition.waypoints;
            if (waypointAction > 0 && waypointAction <= list.Count)
            {
                int index = waypointAction - 1;
                Edit("移動動線轉折點", () => list[index] = point);
            }
            else
            {
                var anchors = list.Prepend(movement.path[0]).Append(movement.path[^1]).ToArray();
                int index = Enumerable.Range(0, anchors.Length - 1).OrderBy(i =>
                {
                    var edge = anchors[i + 1] - anchors[i];
                    float along = Mathf.Clamp01(Vector2.Dot(point - anchors[i], edge) / Mathf.Max(edge.sqrMagnitude, .0001f));
                    return (point - (anchors[i] + edge * along)).sqrMagnitude;
                }).First();
                Edit("新增動線轉折點", () => list.Insert(index, point));
            }
            waypointAction = 0;
            return true;
        }

        void DrawJunctionMovements(DistrictSignalLayout layout, Vector2? pointer)
        {
            if (!showJunctionMovements) return;
            foreach (var movement in layout.movements)
            {
                bool selected = movement.definition.id == selectedMovement;
                Color color = movement.entry.settings?.group switch
                {
                    DistrictSignalGroup.A => PhaseAColor,
                    DistrictSignalGroup.B => new Color(1f, .37f, .40f),
                    DistrictSignalGroup.C => PhaseCColor,
                    DistrictSignalGroup.D => PhaseDColor,
                    _ => RoadEdge
                };
                using var scope = new Handles.DrawingScope(color);
                Polyline(movement.path, selected ? 6 : 3.5f);
                int mid = movement.path.Length * 2 / 3;
                var tip = movement.path[mid];
                var forward = (tip - movement.path[mid - 1]).normalized;
                var right = new Vector2(forward.y, -forward.x);
                Polyline(new[] { tip - forward * .95f + right * .38f, tip, tip - forward * .95f - right * .38f }, selected ? 5 : 3);
                if (!selected) continue;
                for (int i = 0; i < movement.definition.waypoints.Count; i++)
                {
                    var point = movement.definition.waypoints[i];
                    DrawNodeRing(point, .065f, true);
                    DrawTag(point, (i + 1).ToString());
                }
                if (waypointAction != 0 && pointer is Vector2 mouse) DrawNodeRing(mouse, .065f, true);
            }
        }
    }
}
