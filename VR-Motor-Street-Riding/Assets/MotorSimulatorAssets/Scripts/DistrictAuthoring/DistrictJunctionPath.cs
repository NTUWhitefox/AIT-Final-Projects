using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace AIT.Riding.Authoring
{
    internal static class DistrictJunctionPath
    {
        const float SampleSpacing = .35f;

        internal static Vector2[] Sample(DistrictJunctionMovement movement, DistrictSignalLayout.Approach entry,
            DistrictSignalLayout.Approach exit)
        {
            var stop = entry.Find(entry.StopLineId, DistrictMarkKind.StopLine);
            float entryDistance = stop == null ? 1.5f : entry.FromMouth(stop.station);
            var start = LaneAt(entry, entryDistance, movement.entryLane, inbound: true);
            var finish = LaneAt(exit, 1.65f, movement.exitLane, inbound: false);
            var points = new List<Vector2> { start.point };
            foreach (var waypoint in movement.waypoints)
                if ((points[^1] - waypoint).sqrMagnitude > .0001f) points.Add(waypoint);
            if ((points[^1] - finish.point).sqrMagnitude <= .0001f) points.RemoveAt(points.Count - 1);
            points.Add(finish.point);
            var result = new List<Vector2> { start.point };
            for (int i = 0; i + 1 < points.Count; i++)
            {
                Vector2 a = points[i], b = points[i + 1];
                Vector2 tangentA = i == 0 ? start.direction : (b - points[i - 1]).normalized;
                Vector2 tangentB = i + 2 == points.Count ? finish.direction : (points[i + 2] - a).normalized;
                float length = Vector2.Distance(a, b);
                float handleA = i == 0 ? length : HandleLength(length, Vector2.Distance(a, points[i - 1]));
                float handleB = i + 2 == points.Count ? length : HandleLength(length, Vector2.Distance(b, points[i + 2]));
                int count = Mathf.Max(2, Mathf.CeilToInt(length / SampleSpacing));
                for (int j = 1; j <= count; j++)
                    result.Add(DistrictCurve.Cubic(a, a + tangentA * (handleA / 3), b - tangentB * (handleB / 3), b, j / (float)count));
            }
            return result.ToArray();
        }

        static float HandleLength(float first, float second) => Mathf.Min((first + second) / 2, Mathf.Min(first, second) * 1.55f);

        internal static float MinimumRadius(Vector2[] path)
        {
            float radius = float.PositiveInfinity;
            for (int i = 1; i + 1 < path.Length; i++)
            {
                var incoming = path[i] - path[i - 1];
                var outgoing = path[i + 1] - path[i];
                float doubleArea = Mathf.Abs(incoming.x * outgoing.y - incoming.y * outgoing.x);
                if (doubleArea > .00002f)
                    radius = Mathf.Min(radius, incoming.magnitude * outgoing.magnitude * (incoming + outgoing).magnitude / (2 * doubleArea));
            }
            return radius;
        }

        static (Vector2 point, Vector2 direction) LaneAt(DistrictSignalLayout.Approach arm, float distance, int lane, bool inbound)
        {
            var section = arm.road.curve.AtDistance(arm.Station(Mathf.Clamp(distance, 0, arm.Available)));
            int direction = (arm.atStart == inbound) ? -1 : 1;
            float offset = arm.road.street.Shared ? section.width * .22f : arm.road.street.LaneWidth(section.width) * (lane - .5f);
            return (section.At(offset * direction), section.forward * direction);
        }

        internal static bool Fits(Vector2[] path, float width, IReadOnlyList<Vector2[]> pavement, out Vector2 outside)
        {
            for (int i = 0; i < path.Length; i++)
            {
                Vector2 tangent = (path[Mathf.Min(path.Length - 1, i + 1)] - path[Mathf.Max(0, i - 1)]).normalized;
                Vector2 edge = new Vector2(tangent.y, -tangent.x) * (width / 2);
                foreach (var point in new[] { path[i], path[i] - edge, path[i] + edge })
                    if (!pavement.Any(polygon => Contains(polygon, point)))
                    {
                        outside = point;
                        return false;
                    }
            }
            outside = default;
            return true;
        }

        internal static Vector2[][] Pavement(IEnumerable<DistrictGeometry.Road> roads, IEnumerable<DistrictGeometry.Junction> junctions)
        {
            var shapes = junctions.Select(node => node.boundary).ToList();
            foreach (var road in roads)
                for (int i = 1; i < road.sections.Length; i++)
                {
                    var a = road.sections[i - 1];
                    var b = road.sections[i];
                    shapes.Add(new[] { a.At(-a.width / 2), a.At(a.width / 2), b.At(b.width / 2), b.At(-b.width / 2) });
                }
            return shapes.ToArray();
        }

        internal static bool Conflicts(Vector2[] first, float firstWidth, Vector2[] second, float secondWidth)
        {
            float gap = (firstWidth + secondWidth) / 2 + SampleSpacing;
            return first.Any(a => second.Any(b => (a - b).sqrMagnitude < gap * gap));
        }

        internal static bool Contains(Vector2[] polygon, Vector2 point)
        {
            bool inside = false;
            for (int i = 0, j = polygon.Length - 1; i < polygon.Length; j = i++)
            {
                var a = polygon[j];
                var b = polygon[i];
                var edge = b - a;
                var delta = point - a;
                float along = Vector2.Dot(delta, edge);
                if (edge.sqrMagnitude > 1e-9f && Mathf.Abs(edge.x * delta.y - edge.y * delta.x) < .001f &&
                    along >= 0 && along <= edge.sqrMagnitude) return true;
                if ((a.y > point.y) != (b.y > point.y) && point.x < a.x + (b.x - a.x) * (point.y - a.y) / (b.y - a.y))
                    inside = !inside;
            }
            return inside;
        }
    }
}
