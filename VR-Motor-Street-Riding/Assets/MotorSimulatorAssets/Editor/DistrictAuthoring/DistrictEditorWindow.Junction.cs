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
        static readonly string[] SignalGroups = { "未分配", "A 相", "B 相", "C 相", "D 相" };
        static readonly Color PhaseAColor = new(.37f, .70f, 1);
        static readonly Color PhaseBColor = new(1, .62f, .28f);
        static readonly Color PhaseCColor = new(.83f, .57f, 1);
        static readonly Color PhaseDColor = new(.44f, .85f, .62f);
        [SerializeField] string signalArm;
        [SerializeField] int signalPreview;
        [SerializeField] bool signalTimingExpanded, signalFindingsExpanded;
        bool? placingSignalPole;
        DistrictSignalLayout signalLayout;
        DistrictGeometry signalGeometry;
        readonly List<(string node, string text)> signalBuildErrors = new();

        void RefreshSignalChecks()
        {
            signalBuildErrors.Clear();
            if (!draft) return;
            var layouts = draft.signalPlans.Where(plan => plan.enabled).Select(plan => DistrictSignalLayout.ForPlan(draft, geometry, plan))
                .Concat(DistrictSignalLayout.ForPriorityControl(draft, geometry));
            foreach (var layout in layouts)
            {
                signalBuildErrors.AddRange(layout.findings.Where(finding => finding.blocking)
                    .Select(finding => (layout.node?.id ?? layout.plan?.node, finding.text)));
            }
        }

        void ShowSignalBuildErrors()
        {
            if (signalBuildErrors.Count == 0) return;
            var issue = signalBuildErrors[0];
            if (mode == ToolMode.Junction && issue.node == selectedNode) return;
            PanelNotice(issue.text, MessageType.Error);
            if (draft.FindNode(issue.node) != null && PanelButton("查看有問題的路口 " + issue.node))
            {
                SetMode(ToolMode.Junction);
                SelectSignalJunction(issue.node);
                FocusSignalJunction();
            }
        }

        DistrictSignalLayout CurrentSignalLayout()
        {
            var node = draft.FindNode(selectedNode);
            if (node == null) return null;
            if (signalLayout?.node != node || signalGeometry != geometry)
            {
                signalLayout = new DistrictSignalLayout(draft, geometry, node);
                signalGeometry = geometry;
            }
            return signalLayout;
        }

        void ShowJunction()
        {
            var nodes = draft.nodes.Where(node =>
            {
                var junction = draft.JunctionAt(node.id);
                return junction != null ? junction.Anchor == node.id : geometry.junctions.Any(area => area.id == node.id) ||
                    draft.SignalPlanAt(node.id) != null;
            }).ToArray();
            if (nodes.Length == 0) { PanelLabel("先接出至少三個進口的道路節點。", EditorStyles.wordWrappedLabel); return; }
            int current = Array.FindIndex(nodes, node => node.id == selectedNode) + 1;
            var names = nodes.Select(node =>
            {
                var junction = draft.JunctionAt(node.id);
                string label = junction != null ? $"{junction.id} · {junction.Label}" :
                    draft.SignalPlanAt(node.id) != null ? $"{node.id} · 單節點路口" : $"節點 {node.id}";
                if (draft.SignalPlanAt(node.id)?.enabled == true) return label + " · 有號誌";
                return label + (junction?.priorityStops.Count > 0 ? " · 無號誌停讓" : "");
            }).Prepend("選擇節點或路口").ToArray();
            int chosen = PanelPopup("節點／路口", current, names);
            if (chosen != current)
            {
                SelectSignalJunction(chosen == 0 ? null : nodes[chosen - 1].id);
                FocusSignalJunction();
            }

            var layout = CurrentSignalLayout();
            if (layout == null) return;
            if (PanelButton("聚焦選取範圍")) FocusSignalJunction();
            string label = layout.trafficJunction == null ? $"節點 {layout.node.id}" : $"路口 {layout.Id}";
            PanelLabel($"{label}　{layout.approaches.Length} 個外部進口", EditorStyles.boldLabel);
            ShowTrafficJunction(layout);
            if (layout.plan == null)
            {
                using (new EditorGUI.DisabledScope(!layout.CanEnable || layout.approaches.Length > 4 && layout.trafficJunction == null))
                    if (PanelButton("啟用車用號誌"))
                    {
                        Edit("啟用路口號誌", () =>
                        {
                            draft.signalPlans.Add(new DistrictSignalPlan { node = layout.node.id, junction = layout.trafficJunction?.id });
                            new DistrictSignalLayout(draft, geometry, layout.node).SuggestGroups();
                        });
                        return;
                    }
                if (layout.approaches.Length > 4 && layout.trafficJunction == null)
                    PanelLabel("五個以上進口需要先定義路口的車道動線。", EditorStyles.wordWrappedLabel);
            }
            else
            {
                bool enabled = PanelToggle("啟用車用號誌", layout.plan.enabled);
                if (enabled != layout.plan.enabled) Edit("切換路口號誌", () => layout.plan.enabled = enabled);
                if (enabled) ShowSignalPlan(layout);
            }
            var issues = geometry.issues.Where(issue => Vector2.Distance(issue.point, layout.node.point) <= 22).ToArray();
            foreach (var issue in issues) PanelNotice(issue.text, MessageType.Error);
            if (layout.plan?.enabled != true)
            {
                foreach (var finding in layout.findings)
                    PanelNotice(finding.text, finding.blocking ? MessageType.Error : MessageType.Warning);
                if (layout.trafficJunction != null) PanelLabel("無號誌進口", EditorStyles.boldLabel);
                foreach (var arm in layout.approaches)
                {
                    PanelLabel(arm.Label, $"{arm.Lanes} 車道 · {arm.Mouth.width:F1} m");
                    if (layout.trafficJunction == null) continue;
                    var stops = layout.trafficJunction.priorityStops;
                    ShowJunctionMark(arm, DistrictMarkKind.StopLine, "停讓停止線", arm.priorityStop?.stopLine, id =>
                    {
                        stops.RemoveAll(stop => stop.entry == arm.Id);
                        if (!string.IsNullOrEmpty(id)) stops.Add(new DistrictPriorityStop { entry = arm.Id, stopLine = id });
                    });
                }
            }
        }

        void ShowSignalPlan(DistrictSignalLayout layout)
        {
            PanelLabel("檢查", EditorStyles.boldLabel);
            int blocking = layout.findings.Count(finding => finding.blocking);
            if (layout.findings.Count == 0) PanelLabel("進口、燈頭與標線的基本檢查通過。", EditorStyles.wordWrappedLabel);
            else
            {
                signalFindingsExpanded = PanelFoldout(signalFindingsExpanded,
                    $"需修正 {blocking} 項 · 待確認 {layout.findings.Count - blocking} 項");
                if (signalFindingsExpanded || blocking > 0)
                    foreach (var finding in layout.findings.Where(finding => signalFindingsExpanded || finding.blocking))
                        PanelNotice(finding.text, finding.blocking ? MessageType.Error : MessageType.Warning);
            }
            if (layout.plan.approaches.Any(settings => !layout.approaches.Any(arm => arm.Id == settings.id)) &&
                PanelButton("移除失效設定"))
                Edit("移除失效進口設定", () => layout.plan.approaches.RemoveAll(settings =>
                    !layout.approaches.Any(arm => arm.Id == settings.id)));

            signalTimingExpanded = PanelFoldout(signalTimingExpanded, "時相與週期");
            if (signalTimingExpanded)
            {
                if (layout.trafficJunction == null && layout.approaches.Length is 3 or 4 && PanelButton("依進口方向建議 A／B 分組"))
                    Edit("套用建議的 A／B 分組", layout.SuggestGroups);
                Timing("A 相", layout.plan.phaseA, value => layout.plan.phaseA = value);
                Timing("B 相", layout.plan.phaseB, value => layout.plan.phaseB = value);
                if (layout.plan.UsesPhase(DistrictSignalGroup.C))
                    Timing("C 相", layout.plan.phaseC, value => layout.plan.phaseC = value);
                if (layout.plan.UsesPhase(DistrictSignalGroup.D))
                    Timing("D 相", layout.plan.phaseD, value => layout.plan.phaseD = value);
                float offset = PanelFloat("週期偏移 (秒)", layout.plan.offset);
                if (offset != layout.plan.offset && float.IsFinite(offset))
                    Edit("調整路口號誌偏移", () => layout.plan.offset = offset);
            }
            var previews = SignalPreviews(layout.plan);
            int preview = PanelPopup("燈色預覽", Mathf.Clamp(signalPreview, 0, previews.Length - 1),
                previews.Select(value => value.label).ToArray());
            if (preview != signalPreview) { signalPreview = preview; SceneView.RepaintAll(); }

            EditorGUILayout.Space();
            PanelLabel("進口、燈頭與標線", EditorStyles.boldLabel);
            foreach (var arm in layout.approaches)
            {
                var group = ValidSignalGroup(arm.settings?.group);
                string stop = string.IsNullOrEmpty(arm.settings?.stopLine) ? "未綁停止線" : "已選停止線";
                if (PanelButton($"{(arm.Id == signalArm ? "● " : "")}{arm.Label} · {SignalGroups[(int)group]} · {stop}"))
                {
                    signalArm = arm.Id;
                    placingSignalPole = null;
                    SceneView.RepaintAll();
                }
            }
            var active = layout.approaches.FirstOrDefault(arm => arm.Id == signalArm) ?? layout.approaches.FirstOrDefault();
            if (active == null) return;
            signalArm = active.Id;
            var settings = active.settings;
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                PanelLabel($"{active.Label}　{active.Lanes} 車道 · {active.Mouth.width:F1} m", EditorStyles.boldLabel);
                PanelLabel("來車方位", $"{Bearing(-active.Inward):F0}°");
                int group = PanelPopup("分配時相", (int)ValidSignalGroup(settings?.group), SignalGroups);
                if (group != (int)(settings?.group ?? DistrictSignalGroup.Unassigned))
                {
                    Edit("調整進口時相", () => layout.Configure(active).group = (DistrictSignalGroup)group);
                    return;
                }
                if (settings == null) return;
                ShowJunctionMark(active, DistrictMarkKind.StopLine, "停止線", settings.stopLine, id => settings.stopLine = id);
                ShowJunctionMark(active, DistrictMarkKind.Crosswalk, "斑馬線", settings.crosswalk, id => settings.crosswalk = id);
                ShowJunctionMark(active, DistrictMarkKind.ScooterBox, "停等區", settings.queueBox, id => settings.queueBox = id);
                ShowSignalHead(layout, active, far: false);
                ShowSignalHead(layout, active, far: true);
            }
        }

        static DistrictSignalGroup ValidSignalGroup(DistrictSignalGroup? group) =>
            group is >= DistrictSignalGroup.A and <= DistrictSignalGroup.D ? group.Value : DistrictSignalGroup.Unassigned;

        static (string label, DistrictSignalGroup group, bool amber)[] SignalPreviews(DistrictSignalPlan plan)
        {
            var entries = new List<(string, DistrictSignalGroup, bool)>
            {
                ("A 綠", DistrictSignalGroup.A, false), ("A 黃", DistrictSignalGroup.A, true),
                ("全紅", DistrictSignalGroup.Unassigned, false),
                ("B 綠", DistrictSignalGroup.B, false), ("B 黃", DistrictSignalGroup.B, true)
            };
            if (plan?.UsesPhase(DistrictSignalGroup.C) == true)
                entries.AddRange(new[] { ("C 綠", DistrictSignalGroup.C, false), ("C 黃", DistrictSignalGroup.C, true) });
            if (plan?.UsesPhase(DistrictSignalGroup.D) == true)
                entries.AddRange(new[] { ("D 綠", DistrictSignalGroup.D, false), ("D 黃", DistrictSignalGroup.D, true) });
            return entries.ToArray();
        }

        void Timing(string label, DistrictSignalTiming value, Action<DistrictSignalTiming> set)
        {
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                PanelLabel(label, EditorStyles.boldLabel);
                var timing = new DistrictSignalTiming
                {
                    green = PanelFloat("綠燈 (秒)", value.Green),
                    amber = PanelFloat("黃燈 (秒)", value.Amber),
                    clearance = PanelFloat("全紅 (秒)", value.Clearance)
                };
                if (float.IsFinite(timing.green) && float.IsFinite(timing.amber) && float.IsFinite(timing.clearance) &&
                    (timing.Green != value.Green || timing.Amber != value.Amber || timing.Clearance != value.Clearance))
                    Edit("調整「" + label + "」秒數", () => set(new DistrictSignalTiming
                    { green = timing.Green, amber = timing.Amber, clearance = timing.Clearance }));
            }
        }

        void ShowJunctionMark(DistrictSignalLayout.Approach arm, DistrictMarkKind kind, string label, string id, Action<string> set)
        {
            var marks = arm.Candidates(kind);
            var entries = marks.Select(mark =>
            {
                float distance = arm.FromMouth(DistrictPaintGeometry.Locate(arm.road, mark).station);
                return distance < -.02f ? $"路口內 {-distance:F1} m" : $"離路口邊緣 {Mathf.Max(0, distance):F1} m";
            }).Prepend("未綁定").ToArray();
            int current = 1 + Array.FindIndex(marks, mark => mark.id == id);
            bool lost = current == 0 && !string.IsNullOrEmpty(id);
            if (lost) { entries = entries.Append("已失效").ToArray(); current = entries.Length - 1; }
            int next = PanelPopup(label, current, entries);
            if (next != current)
            {
                Edit("綁定" + label, () => set(next == 0 ? null : marks[next - 1].id));
                return;
            }

            if (current > 0 && !lost)
            {
                var mark = marks[current - 1];
                if (DistrictMarkings.LinkedStop(arm.road.street, mark) == null)
                {
                    float before = arm.FromMouth(mark.station);
                    float distance = PanelFloat(label + "距路口邊緣 (m)", before);
                    float station = Mathf.Clamp(arm.Station(Mathf.Clamp(distance, arm.MinimumMarkDistance(kind),
                        Mathf.Min(arm.Available, 35))), 0, arm.road.curve.Length);
                    if (float.IsFinite(distance) && distance != before && Mathf.Abs(station - mark.station) > .001f)
                        Edit("移動" + label, () => mark.station = station);
                    if (kind == DistrictMarkKind.Crosswalk)
                        PanelLabel("0 m 是路段與路口的銜接處，負值往路口內。", EditorStyles.wordWrappedLabel);
                }
                else PanelLabel("停等區跟隨它所共用的停止線。", EditorStyles.wordWrappedLabel);
                return;
            }
        }

        void ShowSignalHead(DistrictSignalLayout layout, DistrictSignalLayout.Approach arm, bool far)
        {
            var settings = arm.settings;
            var head = far ? settings.far : settings.near;
            string name = far ? "對面燈頭" : "近端右側燈頭";
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                bool enabled = PanelToggle(name, head.enabled);
                if (enabled != head.enabled)
                {
                    Edit("切換" + name, () => head.enabled = enabled);
                    placingSignalPole = null;
                }
                if (!enabled) return;
                if (far && ShowFarMount(layout, arm)) return;
                bool placing = placingSignalPole == far;
                if (PanelButton(placing ? "取消放置" : "到圖上點放" + name + "的基座"))
                {
                    placingSignalPole = placing ? null : far;
                    SceneView.RepaintAll();
                }
                if (placing) PanelLabel("點 Scene View 的路邊。Esc 取消放置。", EditorStyles.wordWrappedLabel);
                if (head.customPole && PanelButton("基座回到自動位置"))
                    Edit("恢復自動桿位", () => head.customPole = false);
                if (head.customPole)
                {
                    var offset = new Vector2(PanelFloat("橫向偏移 (m)", head.poleOffset.x), PanelFloat("沿來向偏移 (m)", head.poleOffset.y));
                    if (float.IsFinite(offset.x) && float.IsFinite(offset.y) && offset != head.poleOffset)
                        Edit("微調號誌桿位", () => head.poleOffset = offset);
                }
                float height = Mathf.Clamp(PanelFloat("燈心高度 (m)", head.height), 2.5f, 9);
                float armLength = Mathf.Clamp(PanelFloat("吊臂長度 (m)", head.arm), 0, 8);
                float yaw = Mathf.Clamp(PanelFloat("燈面旋轉 (°)", head.yaw), -180, 180);
                if (float.IsFinite(height) && float.IsFinite(armLength) && float.IsFinite(yaw) &&
                    (head.height != height || head.arm != armLength || head.yaw != yaw))
                    Edit("調整" + name, () => { head.height = height; head.arm = armLength; head.yaw = yaw; });
            }
        }

        bool ShowFarMount(DistrictSignalLayout layout, DistrictSignalLayout.Approach arm)
        {
            var settings = arm.settings;
            var choices = layout.approaches.Where(other => other != arm && other.settings?.near.enabled == true &&
                !layout.NearSupportInUse(arm, other))
                .OrderBy(other => Vector2.Dot(arm.Inward, other.Inward)).ToArray();
            int current = Array.FindIndex(choices, other => other.Id == settings.farOnNearOf) + 1;
            var entries = choices.Select(other => "雙頭 · " + other.Label).Prepend("獨立桿").ToArray();
            if (current == 0 && !string.IsNullOrEmpty(settings.farOnNearOf))
            {
                entries = entries.Append("雙頭 · 桿位失效").ToArray();
                current = entries.Length - 1;
            }
            int next = PanelPopup("對面燈的桿位", current, entries);
            if (next != current)
            {
                Edit("調整對面燈的桿位", () => settings.farOnNearOf = next == 0 ? null : choices[next - 1].Id);
                placingSignalPole = null;
                return true;
            }
            if (current == 0) return false;
            var support = layout.NearSupport(arm);
            if (support == null) return true;
            PanelLabel($"與 {support.Label} 的近端燈背對背。桿位、吊臂及燈高跟隨該燈頭。", EditorStyles.wordWrappedLabel);
            if (PanelButton($"編輯 {support.Label} 的近端燈"))
            {
                signalArm = support.Id;
                placingSignalPole = null;
                SceneView.RepaintAll();
            }
            return true;
        }

        void FocusSignalJunction()
        {
            var view = SceneView.lastActiveSceneView;
            var node = draft.FindNode(selectedNode);
            if (view && node != null)
            {
                var points = draft.JunctionAt(node.id)?.nodes.Select(draft.FindNode).Where(member => member != null)
                    .Select(member => member.point).ToArray() ?? new[] { node.point };
                var centre = points.Aggregate(Vector2.zero, (sum, point) => sum + point) / Mathf.Max(1, points.Length);
                view.LookAt(DistrictGeometry.World(centre), Quaternion.Euler(90, 0, 0), 26, true, true);
            }
        }

        void SelectSignalJunction(string id)
        {
            ClearSelection();
            selectedNode = draft.JunctionAt(id)?.Anchor ?? id;
            signalArm = null;
            placingSignalPole = null;
            selectedMovement = null;
            waypointAction = 0;
            SceneView.RepaintAll();
        }

        static Vector2 SignalArrow(DistrictSignalLayout.Approach arm)
        {
            var section = arm.road.curve.AtDistance(arm.Station(Mathf.Min(5.5f, arm.Available * .42f)));
            return section.point + arm.Right * (section.width * .21f);
        }

        void ClickJunction(Vector2 point)
        {
            var layout = CurrentSignalLayout();
            if (layout != null)
            {
                if (PlaceMovementWaypoint(layout, point)) return;
                var selected = layout.approaches.FirstOrDefault(arm => arm.Id == signalArm);
                if (placingSignalPole is bool far && selected?.settings != null)
                {
                    var head = far ? selected.settings.far : selected.settings.near;
                    var baseline = layout.Locate(selected, head, far).automaticPole;
                    var delta = point - baseline;
                    Edit("放置號誌桿", () =>
                    {
                        head.customPole = true;
                        head.poleOffset = new Vector2(Vector2.Dot(delta, selected.Right), Vector2.Dot(delta, selected.Inward));
                    });
                    placingSignalPole = null;
                    return;
                }
                var arm = layout.approaches.OrderBy(approach => (SignalArrow(approach) - point).sqrMagnitude).FirstOrDefault();
                if (arm != null && Near(SignalArrow(arm), point, .15f)) { signalArm = arm.Id; return; }
            }
            var node = PickNode(point);
            if (node != null && (geometry.junctions.Any(junction => junction.id == node.id) ||
                draft.JunctionAt(node.id) != null || draft.SignalPlanAt(node.id) != null)) SelectSignalJunction(node.id);
        }

        void DrawJunction(Vector2? pointer)
        {
            var layout = CurrentSignalLayout();
            if (layout == null) return;
            var previews = SignalPreviews(layout.plan);
            var preview = previews[Mathf.Clamp(signalPreview, 0, previews.Length - 1)];
            foreach (var junction in layout.footprints)
                SelectedOutline(junction.boundary.Append(junction.boundary[0]).ToArray(), 3);
            DrawJunctionMovements(layout, pointer);
            foreach (var arm in layout.approaches)
            {
                var settings = layout.plan?.enabled == true ? arm.settings : null;
                var group = ValidSignalGroup(settings?.group);
                Color groupColor = group switch
                {
                    DistrictSignalGroup.A => PhaseAColor, DistrictSignalGroup.B => PhaseBColor,
                    DistrictSignalGroup.C => PhaseCColor, DistrictSignalGroup.D => PhaseDColor, _ => RoadEdge
                };
                var arrow = SignalArrow(arm);
                var tail = arrow - arm.Inward * 2;
                Handles.color = groupColor;
                Polyline(new[] { tail, arrow, arrow - arm.Inward * .65f + arm.Right * .4f, arrow,
                    arrow - arm.Inward * .65f - arm.Right * .4f }, arm.Id == signalArm ? 6 : 3);
                DrawTag(tail, arm.road.street.id + (group == DistrictSignalGroup.Unassigned ? "" : " · " + SignalGroups[(int)group]));
                if (settings == null) continue;
                if (settings.near.enabled) Lamp(false, settings.near);
                if (settings.far.enabled) Lamp(true, settings.far);
                if (arm.Id != signalArm) continue;
                DrawMark(settings.stopLine, DistrictMarkKind.StopLine);
                DrawMark(settings.crosswalk, DistrictMarkKind.Crosswalk);
                DrawMark(settings.queueBox, DistrictMarkKind.ScooterBox);
                if (placingSignalPole.HasValue && pointer is Vector2 mouse) DrawNodeRing(mouse, .08f, true);

                void Lamp(bool far, DistrictSignalHead head)
                {
                    var mount = layout.Locate(arm, head, far);
                    Handles.color = groupColor;
                    Polyline(new[] { mount.pole, mount.lamp, mount.lamp + mount.facing * .82f }, 2.5f);
                    DrawNodeRing(mount.pole, .033f, false);
                    bool active = group != DistrictSignalGroup.Unassigned && group == preview.group;
                    Handles.color = !active ? new Color(1, .27f, .25f) : preview.amber ? Color.yellow : Color.green;
                    var point = DistrictGeometry.World(mount.lamp, .10f);
                    Handles.DrawWireDisc(point, Vector3.up, HandleUtility.GetHandleSize(point) * .06f, 4);
                    if (mount.sharedPole && arm.Id == signalArm) DrawTag(mount.lamp + mount.facing, "雙頭");
                }

                void DrawMark(string id, DistrictMarkKind kind)
                {
                    var mark = arm.Find(id, kind);
                    if (mark == null) return;
                    var p = DistrictPaintGeometry.Locate(arm.road, mark);
                    float half = p.width * .5f;
                    float front = kind == DistrictMarkKind.Crosswalk ? mark.length / 2 : 0;
                    float back = kind == DistrictMarkKind.StopLine ? 0 : front - mark.length;
                    SelectedOutline(new[] { p.At(-half, front), p.At(half, front), p.At(half, back), p.At(-half, back), p.At(-half, front) }, 3);
                }
            }
        }
    }
}
