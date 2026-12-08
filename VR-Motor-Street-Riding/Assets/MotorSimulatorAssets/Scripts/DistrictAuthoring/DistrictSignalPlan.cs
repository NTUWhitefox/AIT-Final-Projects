using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace AIT.Riding.Authoring
{
    public enum DistrictSignalGroup { Unassigned, A, B, C, D }

    [Serializable]
    public struct DistrictSignalTiming
    {
        public float green, amber, clearance;
        public float Green => Mathf.Clamp(green, 1, 180);
        public float Amber => Mathf.Clamp(amber, 1, 10);
        public float Clearance => Mathf.Clamp(clearance, 1, 15);
        public float Duration => Green + Amber + Clearance;
        public static DistrictSignalTiming Default => new() { green = 18, amber = 3, clearance = 2 };
    }

    [Serializable]
    public sealed class DistrictSignalHead
    {
        public bool enabled = true, customPole;
        public Vector2 poleOffset;
        public float height = 5.2f, arm = 1.35f, yaw;
    }

    [Serializable]
    public sealed class DistrictSignalApproach
    {
        public string id, stopLine, queueBox, crosswalk, farOnNearOf;
        public DistrictSignalGroup group;
        public DistrictSignalHead near = new(), far = new();
    }

    [Serializable]
    public sealed class DistrictSignalPlan
    {
        public string node, junction;
        public bool enabled = true;
        public DistrictSignalTiming phaseA = DistrictSignalTiming.Default, phaseB = DistrictSignalTiming.Default;
        public DistrictSignalTiming phaseC = DistrictSignalTiming.Default, phaseD = DistrictSignalTiming.Default;
        public float offset;
        public List<DistrictSignalApproach> approaches = new();
        public bool UsesPhase(DistrictSignalGroup group) => approaches.Any(approach => approach.group == group);
    }

    public sealed class DistrictSignalLayout
    {
        // Both housings extend 0.216 m behind the origin of the shared horizontal lamp mesh.
        const float BackToBackSpacing = .432f;

        public sealed class Approach
        {
            public DistrictGeometry.Road road;
            public bool atStart;
            public DistrictSignalApproach settings;
            public DistrictPriorityStop priorityStop;
            public string Id => road.street.ApproachId(atStart);
            public string Node => atStart ? road.street.start : road.street.end;
            public string Label => road.street.id + (atStart ? " 逆向" : " 順向");
            public DistrictCurve.Section Mouth => atStart ? road.sections[0] : road.sections[^1];
            internal Vector2 Outward => atStart ? road.curve.Sections[0].forward : -road.curve.Sections[^1].forward;
            public Vector2 Inward => Mouth.forward * (atStart ? -1 : 1);
            public Vector2 Right => new(Inward.y, -Inward.x);
            public float Available => road.sections[^1].distance - road.sections[0].distance;
            public int Lanes => road.street.Shared ? 1 : road.street.LaneCount / 2;
            public string StopLineId => priorityStop?.stopLine ?? settings?.stopLine;
            public float Station(float distance) => Mouth.distance + (atStart ? distance : -distance);
            public float FromMouth(float station) => (station - Mouth.distance) * (atStart ? 1 : -1);
            public float MinimumMarkDistance(DistrictMarkKind kind) =>
                kind == DistrictMarkKind.Crosswalk ? FromMouth(atStart ? 0 : road.curve.Length) : 0;

            public DistrictSurfaceMark Find(string id, DistrictMarkKind kind) =>
                string.IsNullOrEmpty(id) ? null : road.street.surfaceMarks.Find(mark => mark.id == id && mark.kind == kind);

            public DistrictSurfaceMark[] Candidates(DistrictMarkKind kind)
            {
                bool crossing = kind == DistrictMarkKind.Crosswalk;
                float first = MinimumMarkDistance(kind) - .02f;
                float last = Mathf.Min(Available + .02f, 35);
                return road.street.surfaceMarks.Where(mark => mark.kind == kind &&
                        (crossing ? mark.station >= 0 && mark.station <= road.curve.Length :
                            (DistrictMarkings.LinkedStop(road.street, mark) ?? mark).forward != atStart))
                    .Select(mark => (mark, distance: FromMouth(DistrictPaintGeometry.Locate(road, mark).station)))
                    .Where(entry => entry.distance >= first && entry.distance <= last)
                    .OrderBy(entry => entry.distance).Select(entry => entry.mark).ToArray();
            }
        }

        public readonly struct Mount
        {
            public readonly Vector2 pole, lamp, facing, automaticPole;
            public readonly float height;
            public readonly bool sharedPole;
            public Vector2 ArmAttachment => lamp - facing * (BackToBackSpacing / 2);

            public Mount(Vector2 pole, Vector2 lamp, Vector2 facing, Vector2 automaticPole, float height, bool sharedPole = false)
            {
                this.pole = pole;
                this.lamp = lamp;
                this.facing = facing;
                this.automaticPole = automaticPole;
                this.height = height;
                this.sharedPole = sharedPole;
            }
        }

        public readonly struct Finding
        {
            public readonly string text;
            public readonly bool blocking;
            public Finding(string text, bool blocking) { this.text = text; this.blocking = blocking; }
        }

        public readonly DistrictNode node;
        public readonly DistrictTrafficJunction trafficJunction;
        public readonly DistrictSignalPlan plan;
        public readonly Approach[] approaches;
        public readonly DistrictGeometry.Junction[] footprints;
        public readonly DistrictGeometry.Road[] internalRoads;
        public readonly List<Movement> movements = new();
        public readonly List<Finding> findings = new();
        readonly DistrictGeometry geometry;
        public string Id => trafficJunction?.id ?? node?.id ?? plan?.node;
        public string Label => trafficJunction == null ? node?.id : trafficJunction.Label;
        public bool CanEnable => HasConnectedNodes() && approaches.Length >= 3;
        public bool HasPriorityControl => plan?.enabled != true && trafficJunction?.priorityStops.Count > 0;

        public sealed class Movement
        {
            public DistrictJunctionMovement definition;
            public Approach entry, exit;
            public Vector2[] path;
            public float MinimumRadius => DistrictJunctionPath.MinimumRadius(path);
            public string[] conflicts = Array.Empty<string>();
        }

        public DistrictSignalLayout(DistrictDraft draft, DistrictGeometry geometry, DistrictNode node) :
            this(draft, geometry, node, draft.JunctionAt(node?.id), draft.SignalPlanAt(node?.id)) { }

        public static DistrictSignalLayout ForPlan(DistrictDraft draft, DistrictGeometry geometry, DistrictSignalPlan plan)
        {
            var junction = string.IsNullOrEmpty(plan.junction) ? null : draft.trafficJunctions.Find(value => value.id == plan.junction);
            return new DistrictSignalLayout(draft, geometry, draft.FindNode(junction?.Anchor ?? plan.node), junction, plan);
        }

        public static IEnumerable<DistrictSignalLayout> ForPriorityControl(DistrictDraft draft, DistrictGeometry geometry) =>
            draft.trafficJunctions.Where(junction => junction.priorityStops.Count > 0 &&
                draft.SignalPlanAt(junction.Anchor)?.enabled != true)
                .Select(junction => new DistrictSignalLayout(draft, geometry, draft.FindNode(junction.Anchor)));

        DistrictSignalLayout(DistrictDraft draft, DistrictGeometry geometry, DistrictNode node, DistrictTrafficJunction junction,
            DistrictSignalPlan plan)
        {
            this.geometry = geometry;
            this.node = node;
            trafficJunction = junction;
            this.plan = plan;
            var members = junction?.nodes.ToHashSet() ?? (node == null ? new HashSet<string>() : new HashSet<string> { node.id });
            footprints = geometry.junctions.Where(value => members.Contains(value.id)).ToArray();
            internalRoads = geometry.roads.Where(road => members.Contains(road.street.start) && members.Contains(road.street.end)).ToArray();
            approaches = geometry.roads.Where(road => members.Contains(road.street.start) != members.Contains(road.street.end))
                .Select(road =>
                {
                    bool atStart = members.Contains(road.street.start);
                    string id = road.street.ApproachId(atStart);
                    return new Approach { road = road, atStart = atStart,
                        settings = HasPriorityControl ? null : plan?.approaches.Find(value => value.id == id),
                        priorityStop = HasPriorityControl ? junction.priorityStops.Find(stop => stop.entry == id) : null };
                }).OrderBy(approach => Mathf.Atan2(approach.Outward.x, approach.Outward.y)).ToArray();
            if (junction != null)
            {
                if (draft.trafficJunctions.Any(other => other != junction && other.nodes.Any(members.Contains)))
                    Add("同一個節點只能歸屬一個路口。", true);
                if (draft.signalPlans.Any(other => other.enabled && other != plan &&
                    (other.junction == junction.id || string.IsNullOrEmpty(other.junction) && members.Contains(other.node))))
                    Add("此路口仍有重複啟用的號誌計畫。", true);
                BuildMovements();
            }
            if (plan?.enabled == true) Validate();
            if (HasPriorityControl) ValidatePriorityStops();
        }

        bool HasConnectedNodes()
        {
            if (trafficJunction == null) return footprints.Length == 1;
            var nodes = trafficJunction.nodes;
            if (nodes.Count == 0 || footprints.Length != nodes.Count) return false;
            var reached = new HashSet<string> { nodes[0] };
            for (int i = 1; i < nodes.Count; i++)
                foreach (var road in internalRoads)
                {
                    if (reached.Contains(road.street.start)) reached.Add(road.street.end);
                    if (reached.Contains(road.street.end)) reached.Add(road.street.start);
                }
            return reached.Count == nodes.Count;
        }

        void ValidatePriorityStops()
        {
            if (!CanEnable) Add("停讓路口需要至少三個進口及相連的節點。", true);
            foreach (var stop in trafficJunction.priorityStops)
            {
                var arm = approaches.FirstOrDefault(value => value.Id == stop.entry);
                if (arm == null || arm.priorityStop != stop ||
                    !arm.Candidates(DistrictMarkKind.StopLine).Any(mark => mark.id == stop.stopLine))
                    Add((arm?.Label ?? "停讓進口") + "的停止線綁定無效。", true);
            }
        }

        void BuildMovements()
        {
            var pavement = DistrictJunctionPath.Pavement(approaches.Select(arm => arm.road).Concat(internalRoads), footprints);
            var ids = new HashSet<string>();
            var connections = new HashSet<(string, int, string, int)>();
            foreach (var definition in trafficJunction.movements)
            {
                var entry = approaches.FirstOrDefault(arm => arm.Id == definition.entry);
                var exit = approaches.FirstOrDefault(arm => arm.Id == definition.exit);
                if (string.IsNullOrEmpty(definition.id) || !ids.Add(definition.id) || entry == null || exit == null || entry == exit)
                {
                    Add("動線有失效或重複的識別碼、入口或出口，請重新選擇。", true);
                    continue;
                }
                string label = $"{entry.road.street.id} → {exit.road.street.id}";
                if (!connections.Add((definition.entry, definition.entryLane, definition.exit, definition.exitLane)) ||
                    definition.entryLane < 1 || definition.entryLane > entry.Lanes || definition.exitLane < 1 || definition.exitLane > exit.Lanes ||
                    !float.IsFinite(definition.width) || definition.width is < .55f or > 4 ||
                    definition.waypoints.Any(point => !float.IsFinite(point.x) || !float.IsFinite(point.y)))
                {
                    Add(label + " 的車道、淨寬或轉折點無效。", true);
                    continue;
                }
                var path = DistrictJunctionPath.Sample(definition, entry, exit);
                movements.Add(new Movement { definition = definition, entry = entry, exit = exit, path = path });
                if (!DistrictJunctionPath.Fits(path, definition.width, pavement, out var outside))
                    Add($"{label} 的動線超出路面（{outside.x:F1}, {outside.y:F1}）。", true);
            }
            foreach (var movement in movements)
                movement.conflicts = movements.Where(other => other != movement &&
                    ((other.exit == movement.exit && other.definition.exitLane == movement.definition.exitLane) ||
                    DistrictJunctionPath.Conflicts(movement.path, movement.definition.width, other.path, other.definition.width)))
                    .Select(other => other.definition.id).ToArray();
        }

        public DistrictSignalApproach Configure(Approach approach)
        {
            if (approach.settings != null) return approach.settings;
            var settings = new DistrictSignalApproach { id = approach.Id };
            approach.settings = settings;
            plan.approaches.Add(settings);
            return settings;
        }

        public void SuggestGroups()
        {
            if (trafficJunction != null) return;
            if (approaches.Length is < 3 or > 4) return;
            int singleApproach = approaches.Length == 3 ? BranchIndex() : -1;
            for (int i = 0; i < approaches.Length; i++)
            {
                bool phaseA = approaches.Length == 3 ? i != singleApproach : i % 2 == 0;
                Configure(approaches[i]).group = phaseA ? DistrictSignalGroup.A : DistrictSignalGroup.B;
            }
        }

        int BranchIndex() => Enumerable.Range(0, 3)
            .OrderBy(i => Vector2.Dot(approaches[(i + 1) % 3].Inward, approaches[(i + 2) % 3].Inward)).First();

        public Approach NearSupport(Approach approach) => string.IsNullOrEmpty(approach.settings?.farOnNearOf) ? null :
            approaches.FirstOrDefault(candidate => candidate != approach && candidate.Id == approach.settings.farOnNearOf &&
                candidate.settings?.near.enabled == true);

        public bool NearSupportInUse(Approach approach, Approach support) =>
            approaches.Any(other => other != approach && other.settings?.far.enabled == true && other.settings.farOnNearOf == support.Id);

        public Mount Locate(Approach approach, DistrictSignalHead head, bool far)
        {
            var support = far ? NearSupport(approach) : null;
            if (support != null)
            {
                var back = Locate(support, support.settings.near, far: false);
                return new Mount(back.pole, back.lamp - back.facing * BackToBackSpacing, -back.facing,
                    back.automaticPole, back.height, sharedPole: true);
            }
            var mouth = approach.Mouth;
            var inward = approach.Inward;
            var right = approach.Right;
            Vector2 baseline;
            if (far)
            {
                var opposite = approaches.Where(value => value != approach)
                    .OrderByDescending(value => Vector2.Dot(-value.Inward, inward)).FirstOrDefault();
                if (opposite != null && Vector2.Dot(-opposite.Inward, inward) >= .72f)
                {
                    var section = opposite.road.curve.AtDistance(opposite.Station(Mathf.Min(2f, opposite.Available * .5f)));
                    baseline = section.point + opposite.Right * -(section.width / 2 + .65f);
                }
                else
                {
                    float depth = footprints.Length > 0 ? footprints.SelectMany(value => value.boundary)
                        .Max(point => Vector2.Dot(point - mouth.point, inward)) : mouth.width;
                    baseline = mouth.point + inward * (depth + .85f) + right * (mouth.width * .35f);
                }
            }
            else
            {
                var stop = approach.Find(approach.settings?.stopLine, DistrictMarkKind.StopLine);
                float distance = stop == null ? 1.75f : approach.FromMouth(stop.station);
                var section = approach.road.curve.AtDistance(approach.Station(Mathf.Clamp(distance, 0, approach.Available)));
                float direction = approach.atStart ? -1 : 1;
                baseline = section.At(direction * (section.width / 2 + .65f));
            }
            var pole = head.customPole ? baseline + right * head.poleOffset.x + inward * head.poleOffset.y : baseline;
            var facing = Quaternion.AngleAxis(head.yaw, Vector3.up) * DistrictGeometry.World(-inward);
            return new Mount(pole, pole - right * head.arm, new Vector2(facing.x, facing.z), baseline, head.height);
        }

        void Validate()
        {
            if (!CanEnable || !string.IsNullOrEmpty(plan.junction) && trafficJunction == null)
                Add("需要有效的路口範圍、相連節點及至少三個外部進口。", true);
            if (approaches.Length > 4 && trafficJunction == null)
                Add("五個以上進口需要先定義路口的車道動線。", true);
            if (plan.approaches.Any(settings => !approaches.Any(approach => approach.Id == settings.id)))
                Add("有已拆除的進口設定，請移除失效設定。", true);
            if (!approaches.Any(approach => approach.settings?.group == DistrictSignalGroup.A) ||
                !approaches.Any(approach => approach.settings?.group == DistrictSignalGroup.B))
                Add("A、B 需要各有進口。", true);

            int branch = trafficJunction == null && approaches.Length == 3 ? BranchIndex() : -1;
            for (int i = 0; i < approaches.Length; i++)
            {
                var approach = approaches[i];
                var settings = approach.settings;
                string label = approach.Label;
                if (settings == null || settings.group is < DistrictSignalGroup.A or > DistrictSignalGroup.D)
                { Add(label + "尚未分配時相。", true); continue; }
                for (int j = i + 1; j < approaches.Length; j++)
                {
                    var other = approaches[j];
                    if (settings.group != other.settings?.group) continue;
                    if (trafficJunction == null && approaches.Length == 4 && j - i != 2)
                        Add($"{label}與 {other.Label} 是四岔的相鄰進口，請分到不同時相。", true);
                    if (branch == i || branch == j)
                        Add($"{label}與 {other.Label} 同相，和建議配對不同。請確認兩向同時進場時的轉向動線。");
                }
                if (!settings.near.enabled && !settings.far.enabled)
                    Add(label + "至少需要一個燈頭。", true);
                if (settings.far.enabled && !string.IsNullOrEmpty(settings.farOnNearOf))
                {
                    var support = NearSupport(approach);
                    if (support == null)
                        Add(label + "所共用的近端燈頭已停用或移除，請重選對面燈頭的桿位。", true);
                    else if (NearSupportInUse(approach, support))
                        Add(support.Label + "的近端燈頭背面同時綁了多個遠端燈頭，請只保留一個。", true);
                }
                CheckHead(settings.near, far: false, approach);
                CheckHead(settings.far, far: true, approach);
                var stop = CheckMark(approach, settings.stopLine, DistrictMarkKind.StopLine, "停止線");
                var box = CheckMark(approach, settings.queueBox, DistrictMarkKind.ScooterBox, "停等區");
                var crossing = CheckMark(approach, settings.crosswalk, DistrictMarkKind.Crosswalk, "斑馬線");
                if (trafficJunction != null && !movements.Any(movement => movement.entry == approach))
                    Add(label + "尚未設定由此進場的動線。", true);
                if (stop == null)
                { Add(label + "尚未綁定停止線，車流沒有可用的停車位置。", trafficJunction != null); continue; }
                var placement = DistrictPaintGeometry.Locate(approach.road, stop);
                var section = approach.road.curve.AtDistance(stop.station);
                float laneWidth = approach.road.street.LaneWidth(section.width);
                int direction = approach.atStart ? -1 : 1;
                var lineEnd = placement.At(placement.width * .5f, 0);
                var lineStart = placement.At(-placement.width * .5f, 0);
                if (Enumerable.Range(0, approach.Lanes).Any(lane =>
                {
                    float lateral = approach.road.street.Shared ? (trafficJunction == null ? 0 : direction * section.width * .22f) :
                        direction * laneWidth * (lane + .5f);
                    float x = Vector2.Dot(section.At(lateral) - section.point, section.Right);
                    float a = Vector2.Dot(lineStart - section.point, section.Right);
                    float b = Vector2.Dot(lineEnd - section.point, section.Right);
                    return x < Mathf.Min(a, b) || x > Mathf.Max(a, b);
                })) Add(label + "的停止線沒有橫跨所有進口車道中心。", trafficJunction != null);
                if (crossing != null && approach.FromMouth(stop.station) <= approach.FromMouth(crossing.station) + crossing.length * .5f)
                    Add(label + "的停止線應在斑馬線的來車側。");
                if (box != null && box.stopLine != stop.id && approach.FromMouth(box.station) < approach.FromMouth(stop.station))
                    Add(label + "的停等區位於綁定停止線的路口側，請確認配置。");
            }
        }

        void CheckHead(DistrictSignalHead head, bool far, Approach approach)
        {
            if (!head.enabled) return;
            var mount = Locate(approach, head, far);
            string label = approach.Label + (far ? "的對面燈頭" : "的近端燈頭");
            if (OnRoad(mount.pole)) Add(label + "的桿位落在路面上。");
            if (Vector2.Dot(mount.facing, -approach.Inward) < .5f) Add(label + "偏離來車方向，請確認可見性。");
        }

        DistrictSurfaceMark CheckMark(Approach approach, string id, DistrictMarkKind kind, string label)
        {
            if (string.IsNullOrEmpty(id)) return null;
            var mark = approach.Candidates(kind).FirstOrDefault(value => value.id == id);
            if (mark == null) Add($"{approach.Label}的{label}已移除、超出進口範圍或改了來向。", true);
            return mark;
        }

        void Add(string text, bool blocking = false) => findings.Add(new Finding(Id + " · " + text, blocking));

        bool OnRoad(Vector2 point)
        {
            foreach (var road in geometry.roads)
            {
                var start = road.sections[0];
                var end = road.sections[^1];
                foreach (var section in road.sections)
                {
                    if ((section.point - point).sqrMagnitude > Mathf.Pow(section.width * .5f + 4, 2)) continue;
                    var nearest = road.curve.Nearest(point);
                    if (nearest.distance >= start.distance - .03f && nearest.distance <= end.distance + .03f &&
                        Mathf.Abs(Vector2.Dot(point - nearest.point, nearest.Right)) < nearest.width * .5f + .14f &&
                        Vector2.Dot(point - start.point, start.forward) >= -.03f &&
                        Vector2.Dot(point - end.point, end.forward) <= .03f) return true;
                    break;
                }
            }
            foreach (var value in geometry.junctions)
            {
                bool inside = false;
                var polygon = value.boundary;
                for (int i = 0, j = polygon.Length - 1; i < polygon.Length; j = i++)
                {
                    var a = polygon[i];
                    var b = polygon[j];
                    if ((a.y > point.y) != (b.y > point.y) &&
                        point.x < a.x + (b.x - a.x) * (point.y - a.y) / (b.y - a.y)) inside = !inside;
                }
                if (inside) return true;
            }
            return false;
        }
    }
}
