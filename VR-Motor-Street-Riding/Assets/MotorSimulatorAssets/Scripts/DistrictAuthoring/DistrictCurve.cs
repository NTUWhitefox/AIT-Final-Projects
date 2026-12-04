using System.Collections.Generic;
using UnityEngine;

namespace AIT.Riding.Authoring
{
    // Metres in the horizontal X/Z plane. This is shared by the editor and the baker.
    public sealed class DistrictCurve
    {
        public readonly struct Section
        {
            public readonly Vector2 point, forward;
            public readonly float distance, parameter, width;
            readonly Vector2 leftEdge, rightEdge, leftNormal, rightNormal;
            readonly bool hasEdges;

            public Section(Vector2 point, Vector2 forward, float distance, float parameter, float width)
            {
                this.point = point;
                this.forward = forward;
                this.distance = distance;
                this.parameter = parameter;
                this.width = width;
                hasEdges = false;
                leftEdge = rightEdge = leftNormal = rightNormal = default;
            }

            internal Section(Section centre, Section left, Section right)
                : this(centre.point, centre.forward, centre.distance, centre.parameter, centre.width)
            {
                hasEdges = true;
                leftEdge = left.At(-left.width / 2);
                rightEdge = right.At(right.width / 2);
                leftNormal = left.Right;
                rightNormal = right.Right;
            }

            public Vector2 Right => new(forward.y, -forward.x);
            public Vector2 At(float offset)
            {
                if (!hasEdges) return point + Right * offset;
                float half = width / 2;
                if (offset < -half) return leftEdge + leftNormal * (offset + half);
                if (offset > half) return rightEdge + rightNormal * (offset - half);
                return Vector2.Lerp(leftEdge, rightEdge, Mathf.InverseLerp(-half, half, offset));
            }
        }

        readonly DistrictKnot[] points;
        readonly DistrictStreet street;
        public IReadOnlyList<Section> Sections { get; }
        public float Length { get; }

        public DistrictCurve(DistrictStreet street, Vector2 start, Vector2 end)
        {
            this.street = street;
            start += street.startOffset;
            end += street.endOffset;
            points = new DistrictKnot[street.knots.Count + 2];
            street.knots.CopyTo(points, 1);
            var outgoing = street.startHandle;
            var incoming = street.endHandle;
            if (outgoing == Vector2.zero && incoming == Vector2.zero && points.Length == 2)
            {
                outgoing = (end - start) / 3;
                incoming = -outgoing;
            }
            points[0] = new DistrictKnot { point = start, outgoing = outgoing };
            points[^1] = new DistrictKnot { point = end, incoming = incoming };
            var samples = new List<Section>();
            float length = 0;
            for (int span = 0; span < points.Length - 1; span++)
            {
                var a = points[span];
                var b = points[span + 1];
                float hull = a.outgoing.magnitude + b.incoming.magnitude +
                    Vector2.Distance(a.point + a.outgoing, b.point + b.incoming);
                int count = Mathf.Clamp(Mathf.CeilToInt(hull / 1.25f), 8, 900);
                for (int i = span == 0 ? 0 : 1; i <= count; i++)
                {
                    float t = (float)i / count;
                    var point = Cubic(a.point, a.point + a.outgoing, b.point + b.incoming, b.point, t);
                    if (samples.Count != 0) length += Vector2.Distance(samples[^1].point, point);
                    samples.Add(new Section(point, Direction(span, t), length, span + t, 0));
                }
            }
            Length = length;
            for (int i = 0; i < samples.Count; i++)
            {
                var s = samples[i];
                samples[i] = new Section(s.point, s.forward, s.distance, s.parameter, Width(s.distance));
            }
            Sections = samples;
        }

        public DistrictKnot[] Controls() => (DistrictKnot[])points.Clone();
        float Width(float distance) => Mathf.Lerp(street.startWidth, street.endWidth, Length > .001f ? distance / Length : 0);

        public Vector2 Point(float parameter)
        {
            int span = Mathf.Min(Mathf.FloorToInt(parameter), points.Length - 2);
            var a = points[span]; var b = points[span + 1];
            return Cubic(a.point, a.point + a.outgoing, b.point + b.incoming, b.point, parameter - span);
        }

        Vector2 Direction(int span, float t)
        {
            var a = points[span]; var b = points[span + 1];
            float s = 1 - t;
            var derivative = a.outgoing * (s * s) + (b.point + b.incoming - a.point - a.outgoing) * (2 * s * t)
                - b.incoming * (t * t);
            return derivative.sqrMagnitude > .000001f ? derivative.normalized : (b.point - a.point).normalized;
        }

        public Section AtDistance(float distance)
        {
            if (distance <= 0) return Sections[0];
            if (distance >= Length) return Sections[^1];
            int low = 0, high = Sections.Count - 1;
            while (low + 1 < high)
            {
                int mid = (low + high) / 2;
                if (Sections[mid].distance < distance) low = mid;
                else high = mid;
            }
            var a = Sections[low]; var b = Sections[high];
            float fraction = Mathf.InverseLerp(a.distance, b.distance, distance);
            float parameter = Mathf.Lerp(a.parameter, b.parameter, fraction);
            int span = Mathf.Min(Mathf.FloorToInt(parameter), points.Length - 2);
            return new Section(Point(parameter), Direction(span, parameter - span), distance, parameter, Width(distance));
        }

        public Section Nearest(Vector2 point)
        {
            float best = float.PositiveInfinity, metres = 0;
            for (int i = 1; i < Sections.Count; i++)
            {
                var a = Sections[i - 1]; var b = Sections[i];
                var delta = b.point - a.point;
                if (delta.sqrMagnitude < .000001f) continue;
                float fraction = Mathf.Clamp01(Vector2.Dot(point - a.point, delta) / delta.sqrMagnitude);
                float error = (point - a.point - delta * fraction).sqrMagnitude;
                if (error >= best) continue;
                best = error;
                metres = Mathf.Lerp(a.distance, b.distance, fraction);
            }
            return AtDistance(metres);
        }

        public static Vector2 Cubic(Vector2 a, Vector2 b, Vector2 c, Vector2 d, float t) =>
            Vector2.LerpUnclamped(Vector2.LerpUnclamped(Vector2.LerpUnclamped(a, b, t), Vector2.LerpUnclamped(b, c, t), t),
                Vector2.LerpUnclamped(Vector2.LerpUnclamped(b, c, t), Vector2.LerpUnclamped(c, d, t), t), t);

        public static void Divide(DistrictKnot a, DistrictKnot b, float t,
            out DistrictKnot left, out DistrictKnot pivot, out DistrictKnot right)
        {
            var p = a.point + a.outgoing;
            var q = b.point + b.incoming;
            var ab = Vector2.Lerp(a.point, p, t);
            var bc = Vector2.Lerp(p, q, t);
            var cd = Vector2.Lerp(q, b.point, t);
            var first = Vector2.Lerp(ab, bc, t);
            var last = Vector2.Lerp(bc, cd, t);
            var mid = Vector2.Lerp(first, last, t);
            left = a; left.outgoing = ab - a.point;
            right = b; right.incoming = cd - b.point;
            pivot = new DistrictKnot { point = mid, incoming = first - mid, outgoing = last - mid };
        }

        internal static bool TryRestoreSplit(DistrictKnot left, DistrictKnot pivot, DistrictKnot right,
            out DistrictKnot a, out DistrictKnot b)
        {
            a = left;
            b = right;
            float incoming = pivot.incoming.magnitude;
            float outgoing = pivot.outgoing.magnitude;
            if (incoming < .001f || outgoing < .001f) return false;

            // The de Casteljau cut scales the two tangent lengths by t and 1 - t.
            float t = incoming / (incoming + outgoing);
            a.outgoing /= t;
            b.incoming /= 1 - t;
            Divide(a, b, t, out _, out var check, out _);
            return (pivot.point - check.point).sqrMagnitude < .000001f &&
                (pivot.incoming - check.incoming).sqrMagnitude < .000001f &&
                (pivot.outgoing - check.outgoing).sqrMagnitude < .000001f;
        }
    }
}
