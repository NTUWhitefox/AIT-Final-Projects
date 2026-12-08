using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace AIT.Riding.Authoring
{
    public static class DistrictRoadsideGeometry
    {
        const float DrainHeight = .011f, WalkHeight = .128f, RampLength = 1.8f;
        readonly struct Ramp
        {
            internal readonly float beyond, landingWidth;
            internal Ramp(float beyond, float landingWidth) { this.beyond = beyond; this.landingWidth = landingWidth; }
        }

        readonly struct Edge
        {
            internal readonly Vector2 point, outward;
            internal readonly float station;
            internal Edge(Vector2 point, Vector2 outward, float station)
            { this.point = point; this.outward = outward; this.station = station; }
        }

        readonly struct Mouth
        {
            internal readonly DistrictGeometry.Road road;
            internal readonly bool start, right;
            internal Edge Edge => RoadEdge(road, right, start ? road.sections[0].distance : road.sections[^1].distance);
            internal DistrictRoadsideStyle Style => DistrictRoadside.At(road.street, right, Edge.station + (start ? .001f : -.001f));
            internal (string, bool, bool) Key => (road.street.id, start, right);

            internal Mouth(DistrictGeometry.Road road, string node, bool leftAsSeenFromJunction)
            {
                this.road = road;
                start = road.street.start == node;
                right = start != leftAsSeenFromJunction;
            }
        }

        public static Vector2 PointAt(DistrictGeometry.Road road, bool right, float station) => RoadEdge(road, right, station).point;

        public static void AddLayers(DistrictGeometry geometry, List<DistrictPavement.Layer> layers)
        {
            var builder = new Surfaces();
            var roads = geometry.roads.ToDictionary(road => road.street.id);
            var caps = new Dictionary<(string, bool, bool), float>();
            var rampsAtMouth = new Dictionary<(string, bool, bool), Ramp>();

            foreach (var corner in geometry.corners)
            {
                var a = new Mouth(roads[corner.first], corner.node, true);
                var b = new Mouth(roads[corner.second], corner.node, false);
                float sine = Cross(corner.firstDirection, corner.secondDirection);
                float limit = sine > .015f && corner.firstAvailable > .01f && corner.secondAvailable > .01f
                    ? Mathf.Max(.10f, Mathf.Min(corner.firstAvailable, corner.secondAvailable) * sine * .86f)
                    : float.PositiveInfinity;
                caps[a.Key] = caps[b.Key] = limit;
                Join(corner.edge, a, b, limit);
            }
            foreach (var end in geometry.ends)
            {
                var a = new Mouth(roads[end.street.id], end.node, true);
                var b = new Mouth(roads[end.street.id], end.node, false);
                Join(end.edge, a, b, float.PositiveInfinity, flat: !end.Rounded);
            }
            foreach (var road in geometry.roads)
            foreach (bool right in new[] { false, true })
            {
                float start = road.sections[0].distance, end = road.sections[^1].distance;
                float firstCap = caps.TryGetValue((road.street.id, true, right), out var a) ? a : float.PositiveInfinity;
                float lastCap = caps.TryGetValue((road.street.id, false, right), out var b) ? b : float.PositiveInfinity;
                float blend = Mathf.Min(2.75f, (end - start) / 2);
                var spans = DistrictRoadside.Sections(road.street, right, start, end);
                for (int spanIndex = 0; spanIndex < spans.Count; spanIndex++)
                {
                    var span = spans[spanIndex];
                    if (span.style.kind == DistrictRoadsideKind.None) continue;
                    var cuts = new SortedSet<float> { span.from, span.to };
                    foreach (var section in road.sections)
                        if (section.distance > span.from + .001f && section.distance < span.to - .001f)
                            cuts.Add(section.distance);
                    if (firstCap < span.style.width && start + blend > span.from && start + blend < span.to) cuts.Add(start + blend);
                    if (lastCap < span.style.width && end - blend > span.from && end - blend < span.to) cuts.Add(end - blend);
                    var edge = cuts.Select(station => RoadEdge(road, right, station)).ToArray();
                    var widths = edge.Select(sample => Mathf.Min(
                        Taper(firstCap, sample.station - start, span.style.width),
                        Taper(lastCap, end - sample.station, span.style.width))).ToArray();
                    Ramp? firstRamp = null, lastRamp = null;
                    if (span.style.kind == DistrictRoadsideKind.Sidewalk)
                    {
                        firstRamp = spanIndex > 0 ? RampTo(spans[spanIndex - 1].style, widths[0]) : RampAtMouth(true);
                        lastRamp = spanIndex < spans.Count - 1 ? RampTo(spans[spanIndex + 1].style, widths[^1]) : RampAtMouth(false);
                    }
                    builder.Run(edge, widths, span.style, firstRamp, lastRamp);
                }

                Ramp? RampAtMouth(bool atStart)
                {
                    if (atStart ? road.flatStart : road.flatEnd) return new Ramp(0, 0);
                    return rampsAtMouth.TryGetValue((road.street.id, atStart, right), out var ramp) ? ramp : null;
                }

                float Taper(float cap, float distance, float width) => cap >= width
                    ? width : Mathf.Lerp(cap, width, Mathf.InverseLerp(0, blend, distance));
            }
            builder.Append(layers);
            return;

            void Join(Vector2[] points, Mouth a, Mouth b, float limit, bool flat = false)
            {
                if (points.Length < 2) return;
                var first = a.Style;
                var last = b.Style;
                // A raised sidewalk stops at a square dead end. A rounded end can carry the walk around.
                if (flat && first.kind == DistrictRoadsideKind.Sidewalk) first = new DistrictRoadsideStyle(DistrictRoadsideKind.None);
                if (flat && last.kind == DistrictRoadsideKind.Sidewalk) last = new DistrictRoadsideStyle(DistrictRoadsideKind.None);
                if (first.kind == DistrictRoadsideKind.None && last.kind == DistrictRoadsideKind.None) return;
                float firstWidth = Mathf.Min(first.width, limit), lastWidth = Mathf.Min(last.width, limit);
                float meetingWidth = Mathf.Min(firstWidth, lastWidth);
                var path = new List<Edge>();
                float length = 0;
                for (int i = 0; i < points.Length; i++)
                {
                    var before = i == 0 ? Vector2.zero : points[i] - points[i - 1];
                    var after = i == points.Length - 1 ? Vector2.zero : points[i + 1] - points[i];
                    length += before.magnitude;
                    var outward = RightOf((before.normalized + after.normalized).normalized);
                    if (!flat && i == 0) outward = a.Edge.outward;
                    if (!flat && i == points.Length - 1) outward = b.Edge.outward;
                    path.Add(new Edge(points[i], outward, length));
                }
                if (length < .001f)
                {
                    ContinueRamp(a, first, last, 0, meetingWidth);
                    ContinueRamp(b, last, first, 0, meetingWidth);
                    return;
                }
                var widthLimits = new List<float>();
                for (int i = 0; i < path.Count; i++)
                {
                    float width = Mathf.Max(firstWidth, lastWidth);
                    if (i > 0 && i < path.Count - 1)
                    {
                        var before = points[i] - points[i - 1];
                        var after = points[i + 1] - points[i];
                        float turn = Cross(before, after);
                        // The inside of a tight curve cannot accept a constant-width offset.
                        if (turn < -.0001f)
                        {
                            float radius = before.magnitude * after.magnitude * (before + after).magnitude / (-2 * turn);
                            width = Mathf.Min(width, Mathf.Max(.08f, radius * .82f));
                        }
                    }
                    widthLimits.Add(width);
                }
                if (first.kind == last.kind)
                {
                    var widths = path.Select((edge, i) =>
                        Mathf.Min(Mathf.Lerp(firstWidth, lastWidth, edge.station / length), widthLimits[i])).ToArray();
                    builder.Run(path, widths, first, detail: false);
                }
                else
                {
                    float mid = length / 2;
                    int index = path.FindIndex(edge => edge.station >= mid);
                    var middle = At(path, mid);
                    float t = Mathf.InverseLerp(path[index - 1].station, path[index].station, mid);
                    float middleLimit = Mathf.Lerp(widthLimits[index - 1], widthLimits[index], t);
                    float landingWidth = Mathf.Min(meetingWidth, middleLimit);
                    Ramp? firstRamp = first.kind == DistrictRoadsideKind.Sidewalk ? new Ramp(0, landingWidth) : null;
                    Ramp? lastRamp = last.kind == DistrictRoadsideKind.Sidewalk ? new Ramp(0, landingWidth) : null;
                    bool bothFlat = first.kind != DistrictRoadsideKind.Sidewalk && last.kind != DistrictRoadsideKind.Sidewalk;
                    builder.Run(path.Take(index).Append(middle).ToArray(),
                        HalfWidths(Enumerable.Range(0, index), firstWidth, firstRamp.HasValue),
                        first, lastRamp: firstRamp, detail: false);
                    int skip = Mathf.Abs(path[index].station - mid) < .001f ? index + 1 : index;
                    builder.Run(new[] { middle }.Concat(path.Skip(skip)).ToArray(),
                        HalfWidths(Enumerable.Range(skip, path.Count - skip), lastWidth, lastRamp.HasValue, prepend: true),
                        last, firstRamp: lastRamp, detail: false);
                    ContinueRamp(a, first, last, mid, landingWidth);
                    ContinueRamp(b, last, first, mid, landingWidth);

                    float[] HalfWidths(IEnumerable<int> indices, float width, bool raised, bool prepend = false)
                    {
                        var values = indices.Select(i => Mathf.Min(widthLimits[i], bothFlat
                            ? Mathf.Lerp(landingWidth, width, Mathf.Abs(path[i].station - mid) / mid)
                            : width));
                        float atJoin = raised ? Mathf.Min(width, middleLimit) : landingWidth;
                        return (prepend ? values.Prepend(atJoin) : values.Append(atJoin)).ToArray();
                    }
                }
                if (!flat) return;
                WrapFlatEnd(a.Edge, path[0], first);
                WrapFlatEnd(b.Edge, path[^1], last);
            }

            void ContinueRamp(Mouth mouth, DistrictRoadsideStyle style, DistrictRoadsideStyle opposite,
                float beyond, float landingWidth)
            {
                if (style.kind == DistrictRoadsideKind.Sidewalk && opposite.kind != DistrictRoadsideKind.Sidewalk && beyond < RampLength)
                    rampsAtMouth[mouth.Key] = new Ramp(beyond, landingWidth);
            }

            void WrapFlatEnd(Edge side, Edge end, DistrictRoadsideStyle style)
            {
                if (style.kind == DistrictRoadsideKind.None) return;
                var outer = end.point + side.outward * style.width;
                builder.Run(new[] { end, new Edge(outer, end.outward, style.width) },
                    new[] { style.width, style.width }, style, detail: false);
            }
        }

        static Ramp? RampTo(DistrictRoadsideStyle style, float width) =>
            style.kind == DistrictRoadsideKind.Sidewalk ? null : new Ramp(0, Mathf.Min(width, style.width));

        static Vector2 RightOf(Vector2 direction) => new(direction.y, -direction.x);
        static float Cross(Vector2 a, Vector2 b) => a.x * b.y - a.y * b.x;
        static Edge RoadEdge(DistrictGeometry.Road road, bool right, float station)
        {
            var sections = road.sections;
            int a = 0, b = sections.Length - 1;
            while (b - a > 1)
            {
                int mid = (a + b) / 2;
                if (station < sections[mid].distance) b = mid;
                else a = mid;
            }
            return Between(Of(sections[a]), Of(sections[b]), station);

            Edge Of(DistrictCurve.Section section)
            {
                float sign = right ? 1 : -1;
                float offset = section.width * .5f * sign;
                var edge = section.At(offset);
                return new Edge(edge, (section.At(offset + sign) - edge).normalized, section.distance);
            }
        }

        static Edge Between(Edge a, Edge b, float station)
        {
            float t = Mathf.InverseLerp(a.station, b.station, station);
            return new Edge(Vector2.Lerp(a.point, b.point, t), Vector2.Lerp(a.outward, b.outward, t).normalized, station);
        }

        static Edge At(IReadOnlyList<Edge> edges, float station)
        {
            for (int i = 1; i < edges.Count; i++)
                if (station <= edges[i].station || i == edges.Count - 1) return Between(edges[i - 1], edges[i], station);
            return edges[0];
        }

        sealed class Surfaces
        {
            readonly RoadSurfaceMesh drainage = new(), sidewalk = new() { smoothLighting = true }, curb = new(),
                joints = new(), holes = new(), cover = new();

            internal void Append(List<DistrictPavement.Layer> layers)
            {
                Add("Drainage", drainage, new Color(.57f, .56f, .52f));
                Add("Sidewalk paving", sidewalk, new Color(.65f, .62f, .55f));
                Add("Raised curb", curb, new Color(.72f, .69f, .61f));
                Add("Concrete seams", joints, new Color(.50f, .48f, .45f));
                Add("Drain openings", holes, new Color(.265f, .27f, .265f));
                Add("Drain cover", cover, new Color(.47f, .49f, .46f));
                return;
                void Add(string name, RoadSurfaceMesh mesh, Color tint)
                {
                    if (mesh.triangles.Count > 0) layers.Add(new DistrictPavement.Layer(name, mesh, tint));
                }
            }

            internal void Run(IReadOnlyList<Edge> edge, IReadOnlyList<float> widths, DistrictRoadsideStyle style,
                Ramp? firstRamp = null, Ramp? lastRamp = null, bool detail = true)
            {
                if (style.kind == DistrictRoadsideKind.None || edge.Count < 2) return;
                bool raised = style.kind == DistrictRoadsideKind.Sidewalk;
                if (raised && (firstRamp.HasValue || lastRamp.HasValue))
                    (edge, widths) = SampleRamps(edge, widths, firstRamp, lastRamp);
                float start = edge[0].station, end = edge[^1].station;
                float height = raised ? WalkHeight : DrainHeight;
                var heights = edge.Select(sample => HeightAt(sample.station)).ToArray();
                var top = raised ? sidewalk : drainage;
                for (int i = 1; i < edge.Count; i++)
                {
                    var a = edge[i - 1]; var b = edge[i];
                    float yA = heights[i - 1], yB = heights[i];
                    var ax = a.point + a.outward * widths[i - 1];
                    var bx = b.point + b.outward * widths[i];
                    if (!raised)
                    {
                        DistrictPavement.Strip(top, a.point, b.point, bx, ax, height);
                        continue;
                    }
                    var ac = a.point + a.outward * Mathf.Min(.16f, widths[i - 1] * .36f);
                    var bc = b.point + b.outward * Mathf.Min(.16f, widths[i] * .36f);
                    DistrictPavement.Strip(curb, a.point, b.point, bc, ac, yA, yB);
                    DistrictPavement.Strip(top, ac, bc, bx, ax, yA, yB);
                    Face(curb, a.point, b.point, .009f, yA, yB, -(a.outward + b.outward));
                    Face(curb, ax, bx, -.016f, yA, yB, a.outward + b.outward);
                    if (detail && Mathf.Min(widths[i - 1], widths[i]) >= 1.25f && yA == WalkHeight && yB == WalkHeight)
                    {
                        var midA = a.point + a.outward * (widths[i - 1] * .51f);
                        var midB = b.point + b.outward * (widths[i] * .51f);
                        DistrictPavement.Strip(joints, midA - a.outward * .012f, midB - b.outward * .012f,
                            midB + b.outward * .012f, midA + a.outward * .012f, height + .003f);
                    }
                }
                if (raised)
                {
                    var a = edge[0]; var b = edge[^1];
                    if (!firstRamp.HasValue)
                        Face(curb, a.point, a.point + a.outward * widths[0], -.016f, heights[0], heights[0], a.point - edge[1].point);
                    if (!lastRamp.HasValue)
                        Face(curb, b.point, b.point + b.outward * widths[^1], -.016f, heights[^1], heights[^1], b.point - edge[^2].point);
                }
                if (!detail) return;
                float spacing = raised ? 1.10f : 1.50f;
                // A single pass over edge samples keeps joints thin even in a large district.
                int sample = 1;
                for (float at = start + spacing; at < end - .055f; at += spacing)
                {
                    while (sample < edge.Count - 1 && edge[sample].station < at) sample++;
                    var section = Between(edge[sample - 1], edge[sample], at);
                    float t = Mathf.InverseLerp(edge[sample - 1].station, edge[sample].station, at);
                    if (raised && (heights[sample - 1] != WalkHeight || heights[sample] != WalkHeight)) continue;
                    float width = Mathf.Lerp(widths[sample - 1], widths[sample], t);
                    float halfJoint = raised ? .014f : .010f;
                    Patch(joints, section, raised ? .165f : .015f, width - .012f, -halfJoint, halfJoint, height + .003f);
                }
                if (raised) return;
                sample = 1;
                int n = 0;
                for (float at = start + Mathf.Min(3.75f, (end - start) * .5f); at < end - .30f; at += 8.5f, n++)
                {
                    while (sample < edge.Count - 1 && edge[sample].station < at) sample++;
                    var section = Between(edge[sample - 1], edge[sample], at);
                    float t = Mathf.InverseLerp(edge[sample - 1].station, edge[sample].station, at);
                    float width = Mathf.Lerp(widths[sample - 1], widths[sample], t);
                    if (width < .19f) continue;
                    bool grate = style.cover == DistrictDrainCover.Grate ||
                        style.cover == DistrictDrainCover.Alternating && n % 2 == 0;
                    Patch(holes, section, .045f, width - .045f, -.24f, .24f, height + .002f);
                    if (grate)
                    {
                        for (float bar = -.195f; bar <= .20f; bar += .065f)
                            Patch(cover, section, .060f, width - .060f, bar, bar + .023f, height + .004f);
                    }
                    else
                    {
                        Patch(drainage, section, .063f, width - .063f, -.218f, .218f, height + .004f);
                        for (float slot = -.12f; slot < .14f; slot += .12f)
                            Patch(holes, section, width * .30f, width * .70f, slot - .018f, slot + .018f, height + .006f);
                    }
                }

                float HeightAt(float station)
                {
                    if (!raised) return DrainHeight;
                    float first = Progress(firstRamp, station - start);
                    float last = Progress(lastRamp, end - station);
                    return Mathf.SmoothStep(DrainHeight, WalkHeight, Mathf.Min(first, last));
                }

                void Patch(RoadSurfaceMesh surface, Edge section, float inner, float outer, float from, float to, float y)
                {
                    if (outer <= inner) return;
                    var along = RightOf(section.outward);
                    var a = section.point + section.outward * inner;
                    var b = section.point + section.outward * outer;
                    DistrictPavement.Strip(surface, a + along * from, a + along * to, b + along * to, b + along * from, y);
                }
            }

            static float Progress(Ramp? ramp, float distance) =>
                ramp.HasValue ? Mathf.Clamp01((ramp.Value.beyond + distance) / RampLength) : 1;

            static (Edge[], float[]) SampleRamps(IReadOnlyList<Edge> edge, IReadOnlyList<float> widths,
                Ramp? first, Ramp? last)
            {
                float start = edge[0].station, end = edge[^1].station;
                var stations = new SortedSet<float>(edge.Select(sample => sample.station));
                Insert(first, true);
                Insert(last, false);
                var samples = new Edge[stations.Count];
                var sizes = new float[stations.Count];
                int source = 1, i = 0;
                foreach (float station in stations)
                {
                    while (source < edge.Count - 1 && edge[source].station < station) source++;
                    samples[i] = Between(edge[source - 1], edge[source], station);
                    float t = Mathf.InverseLerp(edge[source - 1].station, edge[source].station, station);
                    float width = Mathf.Lerp(widths[source - 1], widths[source], t);
                    sizes[i++] = Mathf.Min(Rounded(first, station - start, width), Rounded(last, end - station, width));
                }
                return (samples, sizes);

                void Insert(Ramp? ramp, bool atStart)
                {
                    if (!ramp.HasValue) return;
                    float length = Mathf.Min(end - start, RampLength - ramp.Value.beyond);
                    int divisions = Mathf.Max(1, Mathf.CeilToInt(length / .18f));
                    for (int step = 1; step <= divisions; step++)
                    {
                        float distance = length * step / divisions;
                        float station = atStart ? start + distance : end - distance;
                        if (station > start + .0001f && station < end - .0001f) stations.Add(station);
                    }
                }

                static float Rounded(Ramp? ramp, float distance, float width)
                {
                    if (!ramp.HasValue) return width;
                    float t = Progress(ramp, distance);
                    // A quarter ellipse rounds the outside edge while keeping the curb line anchored.
                    return Mathf.Lerp(Mathf.Min(width, ramp.Value.landingWidth), width, Mathf.Sqrt(t * (2 - t)));
                }
            }

            static void Face(RoadSurfaceMesh surface, Vector2 a, Vector2 b, float baseY, float topA, float topB, Vector2 outward)
            {
                if ((a - b).sqrMagnitude < .000001f) return;
                if (Vector2.Dot(RightOf(b - a), outward) > 0) { (a, b) = (b, a); (topA, topB) = (topB, topA); }
                surface.Polygon(new List<Vector3> { DistrictGeometry.World(a, baseY), DistrictGeometry.World(b, baseY),
                    DistrictGeometry.World(b, topB), DistrictGeometry.World(a, topA) }, .5f);
            }
        }
    }
}
