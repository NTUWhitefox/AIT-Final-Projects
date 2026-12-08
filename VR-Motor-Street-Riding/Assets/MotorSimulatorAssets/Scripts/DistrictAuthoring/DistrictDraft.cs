using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace AIT.Riding.Authoring
{
    public enum DistrictCornerType { Automatic, Round, Chamfer, Custom }
    public enum DistrictEndStyle { Flat, Round }

    [Serializable]
    public sealed class DistrictNode
    {
        public string id;
        public Vector2 point;
        public DistrictEndStyle endStyle;
        public bool positionLocked;

        public void MoveTo(Vector2 next)
        {
            if (!positionLocked) point = next;
        }
    }

    [Serializable]
    public struct DistrictKnot
    {
        public Vector2 point, incoming, outgoing;
    }

    [Serializable]
    public sealed class DistrictStreet
    {
        public string id, start, end;
        [SerializeField] int type; // v1 scene data: ordinary, service, shared.
        [SerializeField] int laneCount;
        [SerializeField] internal string splitGroup;
        [SerializeField] internal string startApproach, endApproach;
        public float startWidth, endWidth;
        public Vector2 startOffset, endOffset;
        public Vector2 startHandle, endHandle;
        public List<DistrictKnot> knots = new();
        public List<DistrictLineMark> lineMarks = new();
        [SerializeField] internal List<int> explicitLineTracks = new();
        public List<DistrictSurfaceMark> surfaceMarks = new();
        public DistrictRoadsideStyle leftRoadside, rightRoadside;
        public List<DistrictRoadsideSpan> roadside = new();
        public float dashOffset;
        public int LaneCount => laneCount > 0 ? laneCount : type == 2 ? 1 : 2;
        public bool Shared => LaneCount == 1;
        public float MinimumLaneWidth => Shared ? 1.6f : laneCount == 0 && type == 1 ? 2.8f : 3f;
        public float MinimumWidth => PavedWidth(MinimumLaneWidth);
        public float LaneWidth(float width) => (width - (Shared ? 0 : 1.5f)) / LaneCount;
        public float PavedWidth(float laneWidth) => laneWidth * LaneCount + (Shared ? 0 : 1.5f);
        public void SetLaneCount(int count) => laneCount = count;
        public string ApproachId(bool atStart)
        {
            string saved = atStart ? startApproach : endApproach;
            return string.IsNullOrEmpty(saved) ? id + (atStart ? ":start" : ":end") : saved;
        }

        public static float DefaultWidth(int count) => count == 1 ? 4.2f : count * 3.25f + 1.5f;

        internal DistrictStreet CopySection() => new()
        {
            type = type, laneCount = laneCount, splitGroup = splitGroup, startWidth = startWidth, endWidth = endWidth,
            endOffset = endOffset
        };
    }

    [Serializable]
    public sealed class DistrictCorner
    {
        public string node, first, second;
        public DistrictCornerType type;
        public float radius = 2, firstCut = 2, secondCut = 3, firstHandle = .65f, secondHandle = .65f;
        public bool hasFold;
        public Vector2 foldOffset;
    }

    [Serializable]
    public struct DistrictCornerBuildingSize
    {
        public float angle, radius, left, right;
        public Vector2 rearOffset;
        public int floors;

        public static DistrictCornerBuildingSize Default => new() { angle = 90, radius = 1.7f, left = 11, right = 13, floors = 5 };

        public DistrictCornerBuildingSize Clamped()
        {
            return new DistrictCornerBuildingSize
            {
                angle = Mathf.Clamp(float.IsFinite(angle) ? angle : 90, 35, 150),
                radius = Mathf.Clamp(float.IsFinite(radius) ? radius : 1.7f, 0, 6),
                left = Mathf.Clamp(float.IsFinite(left) ? left : 11, 6, 24),
                right = Mathf.Clamp(float.IsFinite(right) ? right : 13, 6, 24),
                rearOffset = float.IsFinite(rearOffset.x) && float.IsFinite(rearOffset.y) ? rearOffset : Vector2.zero,
                floors = Mathf.Clamp(floors, 2, 10)
            };
        }
    }

    public enum DistrictVehicleLivery { Plain, TwoTone, SideStripe }

    public enum DistrictWallFinish { Painted, Aggregate, Tile }
    public enum DistrictWindowStyle { Original, Sliding, Grille }
    public enum DistrictFacadeWindows { Original, Hoods, Grilles }
    public enum DistrictShopSign { Original, Fascia, Blade }

    [Serializable]
    public struct DistrictFacadeAppearance
    {
        public DistrictWallFinish finish;
        public bool repaintWall;
        public Color32 shopTrim;
        public DistrictFacadeWindows windows;
        public DistrictShopSign sign;
    }

    [Flags]
    public enum DistrictCornerDetails { None = 0, Awnings = 1, AirConditioners = 2, FloorBands = 4 }

    [Serializable]
    public struct DistrictCornerAppearance
    {
        public Color32 wallColour;
        public DistrictWallFinish wallFinish;
        public DistrictWindowStyle windows;
        public DistrictCornerDetails details;
    }

    public enum DistrictPencilWindows { Original, Stairwell, Pairs, Staggered }
    public enum DistrictPencilSigns { Original, Fascia, Blade, Stacked, None, Random }

    [Flags]
    public enum DistrictPencilWallDetails { None = 0, Moss = 1, Posters = 2, Graffiti = 4 }

    [Serializable]
    public struct DistrictPencilWall
    {
        public DistrictPencilWindows windows;
        public DistrictPencilWallDetails details;
    }

    [Serializable]
    public struct DistrictPencilAppearance
    {
        public DistrictPencilWall left, right;
        public Color32 awning;
        public DistrictPencilSigns signs;
    }

    [Serializable]
    public struct DistrictVehicleAppearance
    {
        public bool customColour;
        public Color32 colour, accent;
        public DistrictVehicleLivery livery;

        public static DistrictVehicleAppearance Default => new()
        {
            colour = new(188, 193, 187, 255), accent = new(222, 210, 187, 255)
        };
    }

    [Serializable]
    public sealed class DistrictBuilding
    {
        public string id, model;
        public Vector2 point;
        public float yaw;
        public float depthAdjustment;
        public Color32 wallTint;
        public DistrictFacadeAppearance facadeAppearance;
        public DistrictCornerBuildingSize corner = DistrictCornerBuildingSize.Default;
        public DistrictCornerAppearance cornerAppearance;
        public DistrictPencilAppearance pencilAppearance;
        public DistrictVehicleAppearance vehicle = DistrictVehicleAppearance.Default;
    }

    public sealed class DistrictDraft : MonoBehaviour
    {
        public List<DistrictNode> nodes = new();
        public List<DistrictStreet> streets = new();
        public List<DistrictCorner> corners = new();
        public List<DistrictSignalPlan> signalPlans = new();
        public List<DistrictBuilding> buildings = new();
        public List<DistrictTrafficJunction> trafficJunctions = new();

        public DistrictNode FindNode(string id) => nodes.Find(node => node.id == id);
        public DistrictStreet FindStreet(string id) => streets.Find(street => street.id == id);
        public DistrictBuilding FindBuilding(string id) => buildings.Find(building => building.id == id);
        public DistrictTrafficJunction JunctionAt(string node) => trafficJunctions.Find(junction => junction.nodes.Contains(node));
        public DistrictSignalPlan SignalPlanAt(string node)
        {
            var junction = JunctionAt(node);
            return junction == null ? signalPlans.Find(plan => string.IsNullOrEmpty(plan.junction) && plan.node == node) :
                signalPlans.Find(plan => plan.junction == junction.id);
        }

        public DistrictTrafficJunction AddTrafficJunction(string first, string second = null)
        {
            if (FindNode(first) == null || JunctionAt(first) != null) return null;
            if (second != null && (first == second || FindNode(second) == null || JunctionAt(second) != null ||
                !streets.Any(road => Connects(road, first, second)))) return null;
            var junction = new DistrictTrafficJunction { id = second == null ? first :
                NextId(trafficJunctions.Select(value => value.id), "J") };
            junction.nodes.Add(first);
            if (second != null) junction.nodes.Add(second);
            trafficJunctions.Add(junction);

            var plans = signalPlans.Where(plan => string.IsNullOrEmpty(plan.junction) && junction.nodes.Contains(plan.node))
                .OrderBy(plan => plan.node == first ? 0 : 1).ToArray();
            if (plans.Length == 0) return junction;
            var merged = plans[0];
            merged.node = first;
            merged.junction = junction.id;
            var external = ExternalApproachIds(junction).ToHashSet();
            merged.approaches = plans.SelectMany(plan => plan.approaches).Where(arm => external.Contains(arm.id)).ToList();
            foreach (var approach in merged.approaches)
                if (!string.IsNullOrEmpty(approach.farOnNearOf) && !external.Contains(approach.farOnNearOf))
                {
                    approach.farOnNearOf = null;
                    approach.far.enabled = false;
                }
            foreach (var plan in plans.Skip(1)) signalPlans.Remove(plan);
            return junction;
        }

        IEnumerable<string> ExternalApproachIds(DistrictTrafficJunction junction)
        {
            foreach (var road in streets)
            {
                bool start = junction.nodes.Contains(road.start), end = junction.nodes.Contains(road.end);
                if (start != end) yield return road.ApproachId(start);
            }
        }

        static bool Connects(DistrictStreet road, string first, string second) =>
            (road.start == first && road.end == second) || (road.start == second && road.end == first);

        public void RemoveTrafficJunction(DistrictTrafficJunction junction)
        {
            trafficJunctions.Remove(junction);
            signalPlans.RemoveAll(plan => plan.junction == junction.id);
        }
        public DistrictCorner FindCorner(string node, string first, string second) =>
            corners.Find(corner => corner.node == node && corner.first == first && corner.second == second);

        public DistrictNode AddNode(Vector2 point)
        {
            var node = new DistrictNode { id = NextId(nodes.Select(n => n.id), "N"), point = point };
            nodes.Add(node);
            return node;
        }

        public string NextBuildingId() => NextId(buildings.Select(item => item.id), "B");

        public DistrictBuilding AddBuilding(string model, Vector2 point, float yaw)
        {
            var building = new DistrictBuilding
            {
                id = NextBuildingId(), model = model, point = point, yaw = yaw
            };
            buildings.Add(building);
            return building;
        }

        public DistrictStreet AddStreet(DistrictNode start, DistrictNode end, int laneCount, float width)
        {
            var street = new DistrictStreet { splitGroup = Guid.NewGuid().ToString("N"), startWidth = width, endWidth = width };
            street.SetLaneCount(laneCount);
            AttachStreet(street, start, end);
            return street;
        }

        void AttachStreet(DistrictStreet street, DistrictNode start, DistrictNode end)
        {
            street.id = NextId(streets.Select(s => s.id), "R");
            street.start = start.id;
            street.end = end.id;
            street.startApproach = Guid.NewGuid().ToString("N");
            street.endApproach = Guid.NewGuid().ToString("N");
            streets.Add(street);
        }

        public DistrictCorner AddCorner(string node, string first, string second)
        {
            var corner = new DistrictCorner { node = node, first = first, second = second };
            corners.Add(corner);
            return corner;
        }

        public void JoinLooseEnd(DistrictNode loose, DistrictNode target, DistrictStreet road)
        {
            if (loose.positionLocked || JunctionAt(loose.id) != null) return;
            if (road.start == loose.id)
            {
                road.start = target.id;
                road.startOffset = Vector2.zero;
            }
            else
            {
                road.end = target.id;
                road.endOffset = Vector2.zero;
            }
            nodes.Remove(loose);
            signalPlans.RemoveAll(plan => plan.node == loose.id);
        }

        // Split the actual cubic so adding a connection does not change the rest of the curve.
        public DistrictNode SplitStreet(DistrictStreet street, DistrictCurve curve, float parameter, float width)
        {
            var source = curve.Controls();
            int knot = Mathf.RoundToInt(parameter);
            DistrictKnot[] leftKnots, rightKnots;
            if (knot > 0 && knot < source.Length - 1 && Mathf.Abs(parameter - knot) < .00001f)
            {
                leftKnots = source.Take(knot + 1).ToArray();
                rightKnots = source.Skip(knot).ToArray();
            }
            else
            {
                int span = Mathf.Min(Mathf.FloorToInt(parameter), source.Length - 2);
                DistrictCurve.Divide(source[span], source[span + 1], parameter - span, out var a, out var cut, out var b);
                leftKnots = source.Take(span).Append(a).Append(cut).ToArray();
                rightKnots = new[] { cut, b }.Concat(source.Skip(span + 2)).ToArray();
            }
            var node = AddNode(leftKnots[^1].point);
            string previousEnd = street.end;
            float previousWidth = street.endWidth;
            if (string.IsNullOrEmpty(street.splitGroup)) street.splitGroup = Guid.NewGuid().ToString("N");
            var right = street.CopySection();
            AttachStreet(right, node, FindNode(previousEnd));
            right.endApproach = street.ApproachId(false);
            street.endApproach = Guid.NewGuid().ToString("N");
            street.end = node.id;
            street.endOffset = Vector2.zero;
            street.endWidth = right.startWidth = width;
            right.endWidth = previousWidth;
            StoreShape(street, leftKnots);
            StoreShape(right, rightKnots);
            float splitStation = curve.Nearest(node.point).distance;
            DistrictMarkings.Split(street, right, splitStation);
            DistrictRoadside.Split(street, right, splitStation);
            RemapCorners(previousEnd, street.id, right.id);
            return node;
        }

        public int InsertKnot(DistrictStreet street, DistrictCurve curve, float parameter)
        {
            var source = curve.Controls();
            int span = Mathf.Min(Mathf.FloorToInt(parameter), source.Length - 2);
            float t = parameter - span;
            DistrictCurve.Divide(source[span], source[span + 1], t, out var a, out var cut, out var b);
            StoreShape(street, source.Take(span).Concat(new[] { a, cut, b }).Concat(source.Skip(span + 2)).ToArray());
            return span;
        }

        static void StoreShape(DistrictStreet street, DistrictKnot[] points)
        {
            street.knots = points.Skip(1).Take(points.Length - 2).ToList();
            street.startHandle = points[0].outgoing;
            street.endHandle = points[^1].incoming;
        }

        static string NextId(IEnumerable<string> ids, string prefix)
        {
            var used = ids.ToHashSet();
            int i = 1;
            while (used.Contains($"{prefix}{i:00}")) i++;
            return $"{prefix}{i:00}";
        }

        public void RemoveStreet(DistrictStreet street)
        {
            streets.Remove(street);
            corners.RemoveAll(corner => corner.first == street.id || corner.second == street.id);
            foreach (string end in new[] { street.start, street.end })
            {
                if (!streets.Any(other => other.start == end || other.end == end))
                {
                    if (JunctionAt(end) == null) nodes.RemoveAll(node => node.id == end);
                    signalPlans.RemoveAll(plan => plan.node == end);
                }
                else
                    MergeThrough(end, onlySplit: true);
            }
        }

        public bool CanMergeThrough(string nodeId) =>
            FindContinuation(nodeId, false, out _, out _, out _);

        public DistrictStreet MergeThrough(string nodeId, bool onlySplit = false)
        {
            if (!FindContinuation(nodeId, onlySplit, out var first, out var second, out var shape)) return null;
            var leftCurve = new DistrictCurve(first, FindNode(first.start).point, FindNode(nodeId).point);
            var rightCurve = new DistrictCurve(second, FindNode(nodeId).point, FindNode(second.end).point);
            DistrictMarkings.Join(first, second, leftCurve.Length, rightCurve.Length);
            DistrictRoadside.Join(first, second, leftCurve.Length, rightCurve.Length);
            first.end = second.end;
            first.endApproach = second.ApproachId(false);
            first.endWidth = second.endWidth;
            first.endOffset = second.endOffset;
            if (string.IsNullOrEmpty(first.splitGroup)) first.splitGroup = second.splitGroup;
            StoreShape(first, shape);
            if (shape.Length == 2)
            {
                var straightHandle = (shape[1].point - shape[0].point) / 3;
                if ((first.startHandle - straightHandle).sqrMagnitude < .000001f &&
                    (first.endHandle + straightHandle).sqrMagnitude < .000001f)
                    first.startHandle = first.endHandle = Vector2.zero;
            }
            RemapCorners(second.end, second.id, first.id);
            corners.RemoveAll(corner => corner.node == nodeId);
            streets.Remove(second);
            nodes.RemoveAll(node => node.id == nodeId);
            signalPlans.RemoveAll(plan => plan.node == nodeId);
            return first;
        }

        bool FindContinuation(string nodeId, bool onlySplit, out DistrictStreet first, out DistrictStreet second,
            out DistrictKnot[] shape)
        {
            var attached = streets.Where(road => road.start == nodeId || road.end == nodeId).Take(3).ToArray();
            first = attached.FirstOrDefault(road => road.end == nodeId);
            second = attached.FirstOrDefault(road => road.start == nodeId);
            shape = null;
            if (JunctionAt(nodeId) != null || signalPlans.Any(plan => plan.node == nodeId && plan.enabled) ||
                attached.Length != 2 || first == null || second == null || first.start == second.end ||
                first.endOffset != Vector2.zero || second.startOffset != Vector2.zero ||
                first.LaneCount != second.LaneCount || first.MinimumLaneWidth != second.MinimumLaneWidth ||
                Mathf.Abs(first.endWidth - second.startWidth) > .005f)
                return false;

            bool sameSplit = !string.IsNullOrEmpty(first.splitGroup) && first.splitGroup == second.splitGroup;
            bool legacy = string.IsNullOrEmpty(first.splitGroup) || string.IsNullOrEmpty(second.splitGroup);
            if (onlySplit && !sameSplit && (!legacy || first.endHandle == Vector2.zero || second.startHandle == Vector2.zero))
                return false;
            var junction = FindNode(nodeId);
            var from = FindNode(first.start);
            var to = FindNode(second.end);
            if (junction == null || junction.positionLocked || from == null || to == null) return false;
            var left = new DistrictCurve(first, from.point, junction.point);
            var right = new DistrictCurve(second, junction.point, to.point);
            if (Vector2.Dot(left.Sections[^1].forward, right.Sections[0].forward) < .99996f) return false;
            float expectedWidth = Mathf.Lerp(first.startWidth, second.endWidth, left.Length / (left.Length + right.Length));
            if (Mathf.Abs(first.endWidth - expectedWidth) > .01f) return false;

            var a = left.Controls();
            var b = right.Controls();
            var seam = a[^1];
            seam.outgoing = b[0].outgoing;
            if (DistrictCurve.TryRestoreSplit(a[^2], seam, b[1], out var originalA, out var originalB))
                shape = a.Take(a.Length - 2).Append(originalA).Append(originalB).Concat(b.Skip(2)).ToArray();
            else
            {
                // Old drafts have no split group, so only auto-merge them if the split can be verified.
                if (onlySplit && !sameSplit) return false;
                shape = a.Take(a.Length - 1).Append(seam).Concat(b.Skip(1)).ToArray();
            }
            return true;
        }

        void RemapCorners(string atNode, string fromRoad, string toRoad)
        {
            foreach (var corner in corners.Where(corner => corner.node == atNode))
            {
                if (corner.first == fromRoad) corner.first = toRoad;
                if (corner.second == fromRoad) corner.second = toRoad;
            }
        }

        public void AddExample()
        {
            var a = AddNode(new Vector2(-40, 0));
            var b = AddNode(new Vector2(40, 0));
            var main = AddStreet(a, b, 2, 8);
            var c = SplitStreet(main, new DistrictCurve(main, a.point, b.point), .6f, 8);
            var d = AddNode(new Vector2(21, 28));
            AddStreet(c, d, 1, 4.2f);
        }
    }
}
