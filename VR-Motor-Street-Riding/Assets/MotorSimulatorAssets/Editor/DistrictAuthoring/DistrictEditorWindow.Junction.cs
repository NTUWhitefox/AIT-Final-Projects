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
        static readonly string[] SignalGroups = { "未分配", "A 相", "B 相" };
        static readonly string[] SignalPreviews = { "A 綠", "A 黃", "全紅", "B 綠", "B 黃" };
        static readonly Color PhaseAColor = new(.37f, .70f, 1);
        static readonly Color PhaseBColor = new(1, .62f, .28f);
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
            foreach (var plan in draft.signalPlans.Where(plan => plan.enabled))
            {
                var node = draft.FindNode(plan.node);
                if (node == null)
                {
                    signalBuildErrors.Add((plan.node, plan.node + " 的號誌找不到路口。"));
                    continue;
                }
                var layout = new DistrictSignalLayout(draft, geometry, node);
                signalBuildErrors.AddRange(layout.findings.Where(finding => finding.blocking)
                    .Select(finding => (node.id, finding.text)));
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
            var nodes = draft.nodes.Where(node => geometry.junctions.Any(junction => junction.id == node.id) ||
                draft.signalPlans.Any(plan => plan.node == node.id)).ToArray();
            if (nodes.Length == 0) { PanelLabel("先接出至少三個進口的路口。", EditorStyles.wordWrappedLabel); return; }
            int current = Array.FindIndex(nodes, node => node.id == selectedNode) + 1;
            var names = nodes.Select(node => node.id + (draft.signalPlans.Any(plan => plan.enabled && plan.node == node.id) ? " · 有號誌" : ""))
                .Prepend("選擇路口").ToArray();
            int chosen = PanelPopup("路口", current, names);
            if (chosen != current)
            {
                SelectSignalJunction(chosen == 0 ? null : nodes[chosen - 1].id);
                FocusSignalJunction();
            }

            var layout = CurrentSignalLayout();
            if (layout == null) return;
            if (PanelButton("聚焦這個路口")) FocusSignalJunction();
            PanelLabel($"{layout.node.id}　{layout.approaches.Length} 個進口", EditorStyles.boldLabel);
            if (layout.plan == null)
            {
                using (new EditorGUI.DisabledScope(!layout.CanEnable || layout.approaches.Length > 4))
                    if (PanelButton("啟用兩時相號誌"))
                    {
                        Edit("啟用路口號誌", () =>
                        {
                            draft.signalPlans.Add(new DistrictSignalPlan { node = layout.node.id });
                            new DistrictSignalLayout(draft, geometry, layout.node).SuggestGroups();
                        });
                        return;
                    }
                if (layout.approaches.Length > 4) PanelLabel("目前的兩時相樣板支援三岔與四岔路口。", EditorStyles.wordWrappedLabel);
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
                foreach (var arm in layout.approaches)
                    PanelLabel(arm.Label, $"{arm.Lanes} 車道 · {arm.Mouth.width:F1} m");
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
                if (layout.approaches.Length is 3 or 4 && PanelButton("依進口方向建議 A／B 分組"))
                    Edit("套用建議的 A／B 分組", layout.SuggestGroups);
                Timing("A 相", layout.plan.phaseA, value => layout.plan.phaseA = value);
                Timing("B 相", layout.plan.phaseB, value => layout.plan.phaseB = value);
                float offset = PanelFloat("週期偏移 (秒)", layout.plan.offset);
                if (offset != layout.plan.offset && float.IsFinite(offset))
                    Edit("調整路口號誌偏移", () => layout.plan.offset = offset);
            }
            PanelLabel("燈色預覽");
            int preview = PanelToolbar(signalPreview, SignalPreviews);
            if (preview != signalPreview) { signalPreview = preview; SceneView.RepaintAll(); }

            EditorGUILayout.Space();
            PanelLabel("進口、燈頭與標線", EditorStyles.boldLabel);
            foreach (var arm in layout.approaches)
            {
                var group = arm.settings?.group ?? DistrictSignalGroup.Unassigned;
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
                int group = PanelPopup("分配時相", (int)(settings?.group ?? DistrictSignalGroup.Unassigned), SignalGroups);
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
                view.LookAt(DistrictGeometry.World(node.point), Quaternion.Euler(90, 0, 0), 26, true, true);
        }

        void SelectSignalJunction(string id)
        {
            ClearSelection();
            selectedNode = id;
            signalArm = null;
            placingSignalPole = null;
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
                draft.signalPlans.Any(plan => plan.node == node.id))) SelectSignalJunction(node.id);
        }

        void DrawJunction(Vector2? pointer)
        {
            var layout = CurrentSignalLayout();
            if (layout == null) return;
            var junction = geometry.junctions.Find(item => item.id == layout.node.id);
            if (junction != null) SelectedOutline(junction.boundary.Append(junction.boundary[0]).ToArray(), 3);
            foreach (var arm in layout.approaches)
            {
                var settings = layout.plan?.enabled == true ? arm.settings : null;
                var group = settings?.group ?? DistrictSignalGroup.Unassigned;
                Color groupColor = group == DistrictSignalGroup.A ? PhaseAColor : group == DistrictSignalGroup.B ? PhaseBColor : RoadEdge;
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
                    bool active = group == DistrictSignalGroup.A && signalPreview is 0 or 1 ||
                        group == DistrictSignalGroup.B && signalPreview is 3 or 4;
                    Handles.color = !active ? new Color(1, .27f, .25f) : signalPreview is 1 or 4 ? Color.yellow : Color.green;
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
