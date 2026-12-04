using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace AIT.Riding.Authoring
{
    public sealed class DistrictGeometry
    {
        const float MinimumBetweenJunctions = 1.5f;

        public sealed class Road
        {
            public DistrictStreet street;
            public DistrictCurve curve;
            public float startTrim, endTrim;
            internal float startLeft, startRight, endLeft, endRight;
            internal bool flatStart, flatEnd;
            public DistrictCurve.Section[] sections;

            public string BranchAnchor(float distance)
            {
                float toEnd = curve.Length - distance;
                bool nearStart = distance <= startTrim + MinimumBetweenJunctions;
                bool nearEnd = toEnd <= endTrim + MinimumBetweenJunctions;
                if (nearStart && (!nearEnd || distance <= toEnd)) return street.start;
                return nearEnd ? street.end : null;
            }
        }

        public sealed class Corner
        {
            public string node, first, second;
            public DistrictCorner definition;
            public Vector2 apex, firstDirection, secondDirection;
            public Vector2[] edge;
            public float firstAvailable, secondAvailable, firstCut, secondCut;
            public Vector2 Marker => edge[edge.Length / 2];
        }

        public sealed class Junction
        {
            public string id;
            public Vector2[] boundary;
        }

        public sealed class RoadEnd
        {
            public string node;
            public DistrictStreet street;
            public Vector2[] edge;
            public bool Rounded => edge.Length > 2;
        }

        public readonly struct Issue
        {
            public readonly Vector2 point;
            public readonly string text;
            public Issue(Vector2 point, string text) { this.point = point; this.text = text; }
        }

        sealed class Arm
        {
            public readonly Road road;
            public readonly bool start;
            public readonly Curb left, right;
            public Vector2 Direction => start ? road.curve.Sections[0].forward : -road.curve.Sections[^1].forward;
            public bool JoinsAtOffset => (start ? road.street.startOffset : road.street.endOffset) != Vector2.zero;

            public Arm(Road road, bool start)
            {
                this.road = road;
                this.start = start;
                left = new Curb(this, -1);
                right = new Curb(this, 1);
            }

            public Vector2 Edge(float setback, int side)
            {
                var section = road.curve.AtDistance(start ? setback : road.curve.Length - setback);
                return section.At(section.width * .5f * (start ? side : -side));
            }
        }

        sealed class Curb
        {
            readonly Arm arm;
            readonly int side;
            public float trim, minimum, requested;
            public Vector2 Point => arm.Edge(trim, side);
            public Vector2 Direction
            {
                get
                {
                    var tangent = arm.Edge(trim + .10f, side) - arm.Edge(trim - .10f, side);
                    return tangent.sqrMagnitude > .000001f ? tangent.normalized : arm.Direction;
                }
            }

            public Curb(Arm arm, int side) { this.arm = arm; this.side = side; }

            public void Reserve(float toApex, float cut, bool fixedCut)
            {
                float apex = trim + toApex;
                minimum = Mathf.Max(.08f, apex + (fixedCut ? cut : 0) + .025f);
                requested = Mathf.Max(1.1f, apex + cut + .45f);
            }
        }

        public readonly List<Road> roads = new();
        public readonly List<Junction> junctions = new();
        public readonly List<Corner> corners = new();
        public readonly List<RoadEnd> ends = new();
        public readonly List<Issue> issues = new();

        public static DistrictGeometry Build(DistrictDraft draft)
        {
            var result = new DistrictGeometry();
            var arms = draft.nodes.ToDictionary(node => node.id, _ => new List<Arm>());
            var links = new List<(Arm start, Arm end)>();
            foreach (var street in draft.streets)
            {
                var start = draft.FindNode(street.start);
                var end = draft.FindNode(street.end);
                if (start == null || end == null || start == end)
                {
                    result.Warn(start?.point ?? Vector2.zero, $"{street.id} 缺少有效端點。");
                    continue;
                }
                var road = new Road { street = street, curve = new DistrictCurve(street, start.point, end.point) };
                result.roads.Add(road);
                var startArm = new Arm(road, true);
                var endArm = new Arm(road, false);
                arms[start.id].Add(startArm);
                arms[end.id].Add(endArm);
                links.Add((startArm, endArm));
            }

            var junctions = draft.nodes.Where(node => arms[node.id].Count > 1).Select(node =>
                (node, arms: arms[node.id].OrderBy(arm => Mathf.Atan2(arm.Direction.y, arm.Direction.x)).ToArray())).ToArray();
            TrimArms(draft, links, junctions);
            foreach (var (node, ordered) in junctions) result.MakeJunction(draft, node, ordered);
            foreach (var node in draft.nodes)
                if (arms[node.id].Count == 1) result.MakeEnd(node, arms[node.id][0]);
            foreach (var road in result.roads) result.MakeRoad(road);
            result.CheckCrossings();
            return result;
        }

        static void TrimArms(DistrictDraft draft, List<(Arm start, Arm end)> links, (DistrictNode node, Arm[] arms)[] junctions)
        {
            // Both ends share the available length on each curb independently.
            for (int pass = 0; pass < 5; pass++)
            {
                foreach (var (node, arms) in junctions)
                for (int i = 0; i < arms.Length; i++)
                {
                    var a = arms[i];
                    var b = arms[(i + 1) % arms.Length];
                    var first = a.left;
                    var second = b.right;
                    if (pass == 0)
                    {
                        first.requested = second.requested = 1.1f;
                        first.minimum = second.minimum = .08f;
                    }
                    float turn = Cross(a.Direction, b.Direction);
                    bool exterior = RoundsExterior(arms, turn);
                    if (turn <= .015f && !exterior) continue;
                    var alongFirst = first.Direction;
                    var alongSecond = second.Direction;
                    if (Cross(alongFirst, alongSecond) * (exterior ? -1 : 1) <= .015f ||
                        !Intersect(first.Point, alongFirst, second.Point, alongSecond, out float t, out float u)) continue;
                    var corner = draft.FindCorner(node.id, a.road.street.id, b.road.street.id);
                    Cuts(corner, alongFirst, alongSecond, exterior, first.trim + t, second.trim + u, out float cutA, out float cutB);
                    bool fixedCut = corner != null && corner.type != DistrictCornerType.Automatic;
                    first.Reserve(t, cutA, fixedCut);
                    second.Reserve(u, cutB, fixedCut);
                }
                foreach (var (start, end) in links)
                {
                    float available = Mathf.Max(0, start.road.curve.Length - MinimumBetweenJunctions);
                    Allocate(start.left, end.right, available);
                    Allocate(start.right, end.left, available);
                }
            }
            foreach (var (start, end) in links)
            {
                var road = start.road;
                road.startLeft = start.left.trim;
                road.startRight = start.right.trim;
                road.endLeft = end.right.trim;
                road.endRight = end.left.trim;
                road.startTrim = (road.startLeft + road.startRight) * .5f;
                road.endTrim = (road.endLeft + road.endRight) * .5f;
            }
        }

        void MakeEnd(DistrictNode node, Arm arm)
        {
            var left = arm.left.Point;
            var right = arm.right.Point;
            var edge = new[] { left, right };
            if (node.endStyle == DistrictEndStyle.Round)
            {
                var across = (left - right) / 2;
                var centre = (left + right) / 2;
                float radius = across.magnitude;
                int steps = Mathf.Clamp(Mathf.CeilToInt(Mathf.PI * radius / .45f), 10, 48);
                edge = new Vector2[steps + 1];
                edge[0] = left;
                edge[^1] = right;
                for (int i = 1; i < steps; i++)
                {
                    float angle = Mathf.PI * i / steps;
                    edge[i] = centre + across * Mathf.Cos(angle) - arm.Direction * (radius * Mathf.Sin(angle));
                }
            }
            else if (arm.start) arm.road.flatStart = true;
            else arm.road.flatEnd = true;
            ends.Add(new RoadEnd { node = node.id, street = arm.road.street, edge = edge });
        }

        static void Allocate(Curb start, Curb end, float available)
        {
            float required = start.minimum + end.minimum;
            if (required > available)
            {
                start.trim = start.minimum * available / required;
                end.trim = end.minimum * available / required;
                return;
            }
            float flexible = start.requested + end.requested - required;
            float fraction = flexible > 0 ? Mathf.Min(1, (available - required) / flexible) : 0;
            start.trim = Mathf.Lerp(start.minimum, start.requested, fraction);
            end.trim = Mathf.Lerp(end.minimum, end.requested, fraction);
        }

        void MakeJunction(DistrictDraft draft, DistrictNode node, Arm[] arms)
        {
            var boundary = new List<Vector2>();
            for (int i = 0; i < arms.Length; i++)
            {
                var a = arms[i]; var b = arms[(i + 1) % arms.Length];
                var from = a.left.Point;
                var to = b.right.Point;
                var corner = new Corner
                {
                    node = node.id, first = a.road.street.id, second = b.road.street.id,
                    definition = draft.FindCorner(node.id, a.road.street.id, b.road.street.id),
                    firstDirection = a.left.Direction, secondDirection = b.right.Direction
                };
                float turn = Cross(a.Direction, b.Direction);
                bool exterior = RoundsExterior(arms, turn);
                corner.edge = JoinCorner(node, corner, from, to, turn > .015f || exterior, exterior, a.left.trim, b.right.trim);
                corners.Add(corner);
                AddPoint(boundary, a.right.Point);
                foreach (var point in corner.edge) AddPoint(boundary, point);
            }
            if (boundary.Count > 2 && (boundary[0] - boundary[^1]).sqrMagnitude < .000001f) boundary.RemoveAt(boundary.Count - 1);
            if (boundary.Count < 3 || SelfCrosses(boundary, true))
                Warn(node.point, $"{node.id} 的路口邊界交疊。請移開接入道路或縮短街角。");
            else junctions.Add(new Junction { id = node.id, boundary = boundary.ToArray() });
        }

        static bool RoundsExterior(Arm[] arms, float turn) =>
            turn < -.015f && (arms.Length == 2 || arms.Any(arm => arm.JoinsAtOffset));

        Vector2[] JoinCorner(DistrictNode node, Corner corner, Vector2 from, Vector2 to, bool joins,
            bool exterior, float firstTrim, float secondTrim)
        {
            var a = corner.firstDirection; var b = corner.secondDirection;
            corner.apex = (from + to) / 2;
            if (!joins || Cross(a, b) * (exterior ? -1 : 1) <= .015f ||
                !Intersect(from, a, to, b, out float t, out float u) || t > 0 || u > 0)
            {
                if (joins || (corner.definition != null && corner.definition.type != DistrictCornerType.Automatic))
                    Warn(corner.apex, $"{node.id}（{corner.first}／{corner.second}）的路緣無法接合，請檢查角度與相鄰路口間距。");
                return new[] { from, to };
            }
            corner.apex = from + a * t;
            corner.firstAvailable = -t;
            corner.secondAvailable = -u;
            Cuts(corner.definition, a, b, exterior, firstTrim + t, secondTrim + u, out float cutA, out float cutB);
            var type = corner.definition?.type ?? DistrictCornerType.Automatic;
            if (type == DistrictCornerType.Automatic)
            {
                cutA = Mathf.Min(cutA, -t * .82f);
                cutB = Mathf.Min(cutB, -u * .82f);
            }
            if (cutA > -t + .001f || cutB > -u + .001f)
            {
                Warn(corner.apex, $"{node.id}（{corner.first}／{corner.second}）設定的接合距離需 {cutA:F1}／{cutB:F1} m，兩側可用 {-t:F1}／{-u:F1} m。");
                if (type == DistrictCornerType.Round) return new[] { from, corner.apex, to };
                cutA = Mathf.Min(cutA, -t);
                cutB = Mathf.Min(cutB, -u);
            }
            corner.firstCut = cutA; corner.secondCut = cutB;
            var begin = corner.apex + a * cutA;
            var end = corner.apex + b * cutB;
            var points = new List<Vector2> { from };
            AddPoint(points, begin);
            if (type == DistrictCornerType.Round)
            {
                float radius = Mathf.Max(.05f, corner.definition.radius);
                float halfAngle = Vector2.Angle(a, b) * Mathf.Deg2Rad / 2;
                var centre = corner.apex + (a + b).normalized * (radius / Mathf.Max(.001f, Mathf.Sin(halfAngle)));
                var start = begin - centre;
                float angle = Vector2.SignedAngle(start, end - centre) * Mathf.Deg2Rad;
                int count = Mathf.Clamp(Mathf.CeilToInt(Mathf.Abs(angle) * radius / .45f), 8, 48);
                for (int i = 1; i < count; i++)
                {
                    float at = angle * i / count;
                    AddPoint(points, centre + new Vector2(start.x * Mathf.Cos(at) - start.y * Mathf.Sin(at),
                        start.x * Mathf.Sin(at) + start.y * Mathf.Cos(at)));
                }
            }
            else if (type != DistrictCornerType.Chamfer)
            {
                var controlA = corner.apex;
                var controlB = corner.apex;
                if (type == DistrictCornerType.Custom)
                {
                    controlA = begin - a * (cutA * Mathf.Clamp(corner.definition.firstHandle, .05f, 1.75f));
                    controlB = end - b * (cutB * Mathf.Clamp(corner.definition.secondHandle, .05f, 1.75f));
                }
                else
                {
                    controlA = Vector2.Lerp(begin, corner.apex, 2f / 3);
                    controlB = Vector2.Lerp(end, corner.apex, 2f / 3);
                }
                int count = Mathf.Clamp(Mathf.CeilToInt((cutA + cutB) / .45f), 8, 48);
                if (type == DistrictCornerType.Custom && corner.definition.hasFold)
                {
                    var fold = corner.apex + corner.definition.foldOffset;
                    var hinge = Vector2.Lerp(fold, controlA, .25f);
                    for (int i = 1; i <= count / 2; i++)
                        AddPoint(points, DistrictCurve.Cubic(begin, controlA, hinge, fold, (float)i / (count / 2)));
                    hinge = Vector2.Lerp(fold, controlB, .25f);
                    for (int i = 1; i < count / 2; i++)
                        AddPoint(points, DistrictCurve.Cubic(fold, hinge, controlB, end, (float)i / (count / 2)));
                }
                else
                    for (int i = 1; i < count; i++)
                        AddPoint(points, DistrictCurve.Cubic(begin, controlA, controlB, end, (float)i / count));
            }
            AddPoint(points, end);
            AddPoint(points, to);
            return points.ToArray();
        }

        static void Cuts(DistrictCorner corner, Vector2 a, Vector2 b, bool exterior, float firstApex, float secondApex,
            out float first, out float second)
        {
            var type = corner?.type ?? DistrictCornerType.Automatic;
            if (type == DistrictCornerType.Round)
                first = second = Mathf.Max(.05f, corner.radius) /
                    Mathf.Max(.001f, Mathf.Tan(Vector2.Angle(a, b) * Mathf.Deg2Rad / 2));
            else if (type == DistrictCornerType.Automatic)
            {
                // The outside apex is behind the node. Extend the fillet to meet the same
                // approximate road stations as the inside fillet when space is available.
                first = 2.8f + (exterior ? Mathf.Max(0, -2 * firstApex) : 0);
                second = 2.8f + (exterior ? Mathf.Max(0, -2 * secondApex) : 0);
            }
            else { first = Mathf.Max(.05f, corner.firstCut); second = Mathf.Max(.05f, corner.secondCut); }
        }

        void MakeRoad(Road road)
        {
            var curve = road.curve;
            float end = curve.Length - road.endTrim;
            road.sections = RoadSections(road, end);
            float remaining = curve.Length - Mathf.Max(road.startLeft + road.endLeft, road.startRight + road.endRight);
            if (remaining < MinimumBetweenJunctions - .001f)
                Warn(road.sections[0].point, $"{road.street.id} 路緣在扣除路口後只剩 {remaining:F2} m，至少需 {MinimumBetweenJunctions:F2} m。");
            var narrow = road.street.startWidth < road.street.endWidth ? curve.Sections[0] : curve.Sections[^1];
            if (narrow.width < road.street.MinimumWidth - .0001f)
            {
                float measured = road.street.LaneWidth(narrow.width);
                Warn(narrow.point, $"{road.street.id} 每車道 {measured:F2} m，至少需要 {road.street.MinimumLaneWidth:F2} m。");
            }
            var outline = road.sections.Select(s => s.At(-s.width / 2))
                .Concat(road.sections.Reverse().Select(s => s.At(s.width / 2))).ToArray();
            if (SelfCrosses(outline, true)) Warn(road.sections[road.sections.Length / 2].point, $"{road.street.id} 的道路邊界交疊。");
            for (int i = 1; i < road.sections.Length; i++)
            {
                var a = road.sections[i - 1]; var b = road.sections[i];
                var facing = a.forward + b.forward;
                if (Vector2.Dot(b.At(-b.width / 2) - a.At(-a.width / 2), facing) > 0 &&
                    Vector2.Dot(b.At(b.width / 2) - a.At(a.width / 2), facing) > 0) continue;
                Warn(b.point, $"{road.street.id} 曲線太緊，內側路緣折回。");
                break;
            }
        }

        static DistrictCurve.Section[] RoadSections(Road road, float end)
        {
            var curve = road.curve;
            float start = road.startTrim;
            var stations = curve.Sections.Where(s => s.distance > start + .001f && s.distance < end - .001f)
                .Select(s => s.distance).Prepend(start).Append(end);
            if (Mathf.Abs(road.startLeft - road.startRight) < .00001f && Mathf.Abs(road.endLeft - road.endRight) < .00001f)
                return stations.Select(curve.AtDistance).ToArray();

            float sideEndLeft = curve.Length - road.endLeft;
            float sideEndRight = curve.Length - road.endRight;
            float commonStart = Mathf.Max(road.startLeft, road.startRight);
            float commonEnd = Mathf.Min(sideEndLeft, sideEndRight);
            float transition = Mathf.Clamp((commonEnd - commonStart) / 3, 0, 4);
            float squareFrom = commonStart + transition;
            float squareTo = commonEnd - transition;
            return stations.Select(station =>
            {
                var centre = curve.AtDistance(station);
                return new DistrictCurve.Section(centre, curve.AtDistance(SideStation(road.startLeft, sideEndLeft)),
                    curve.AtDistance(SideStation(road.startRight, sideEndRight)));

                float SideStation(float sideStart, float sideEnd)
                {
                    // Use the original cross sections through most of the road. Where staggered
                    // mouths overlap, blend the two curb stations across the short connector.
                    if (transition <= .001f) return Mathf.Lerp(sideStart, sideEnd, Mathf.InverseLerp(start, end, station));
                    if (station < squareFrom) return Mathf.Lerp(sideStart, squareFrom, Mathf.InverseLerp(start, squareFrom, station));
                    if (station > squareTo) return Mathf.Lerp(squareTo, sideEnd, Mathf.InverseLerp(squareTo, end, station));
                    return station;
                }
            }).ToArray();
        }

        void CheckCrossings()
        {
            for (int i = 0; i < roads.Count; i++)
            for (int j = i + 1; j < roads.Count; j++)
            {
                var a = roads[i]; var b = roads[j];
                if (TryCross(a.sections, b.sections, out var point))
                    Warn(point, $"{a.street.id} 與 {b.street.id} 相交。請用「接支巷」建立共用路口。");
            }
        }

        static bool TryCross(DistrictCurve.Section[] first, DistrictCurve.Section[] second, out Vector2 point)
        {
            for (int i = 1; i < first.Length; i++)
            for (int j = 1; j < second.Length; j++)
            {
                var a = first[i - 1].point;
                var b = first[i].point;
                var c = second[j - 1].point;
                var d = second[j].point;
                if (!Intersect(a, b - a, c, d - c, out float t, out float u) ||
                    t < -.0001f || t > 1.0001f || u < -.0001f || u > 1.0001f) continue;
                point = Vector2.Lerp(a, b, t);
                return true;
            }
            point = default;
            return false;
        }

        static bool SelfCrosses(IReadOnlyList<Vector2> outline, bool closed)
        {
            int count = closed ? outline.Count : outline.Count - 1;
            for (int i = 0; i < count; i++)
            for (int j = i + 2; j < count; j++)
            {
                if (closed && i == 0 && j == count - 1) continue;
                if (Crosses(outline[i], outline[(i + 1) % outline.Count], outline[j], outline[(j + 1) % outline.Count], out _))
                    return true;
            }
            return false;
        }

        static bool Crosses(Vector2 a, Vector2 b, Vector2 c, Vector2 d, out Vector2 point)
        {
            point = default;
            if (!Intersect(a, b - a, c, d - c, out float t, out float u)) return false;
            if (t <= .0001f || t >= .9999f || u <= .0001f || u >= .9999f) return false;
            point = Vector2.Lerp(a, b, t);
            return true;
        }

        static bool Intersect(Vector2 p, Vector2 a, Vector2 q, Vector2 b, out float t, out float u)
        {
            float determinant = Cross(a, b);
            t = u = 0;
            if (Mathf.Abs(determinant) < .00001f) return false;
            t = Cross(q - p, b) / determinant;
            u = Cross(q - p, a) / determinant;
            return true;
        }

        static float Cross(Vector2 a, Vector2 b) => a.x * b.y - a.y * b.x;
        static void AddPoint(List<Vector2> points, Vector2 point)
        {
            if (points.Count == 0 || (points[^1] - point).sqrMagnitude > .000001f) points.Add(point);
        }

        void Warn(Vector2 point, string text) => issues.Add(new Issue(point, text));
        public static Vector3 World(Vector2 point, float height = 0) => new(point.x, height, point.y);
    }
}
