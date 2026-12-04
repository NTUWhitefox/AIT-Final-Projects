using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace AIT.Riding.Authoring
{
    public static class DistrictPaintGeometry
    {
        public static float TrackOffset(DistrictStreet street, int track, float width) =>
            DistrictMarkings.IsEdge(track) ? Math.Sign(track) * (width / 2 - .245f) : track * street.LaneWidth(width);

        public static (float start, float end) TrackLimits(DistrictGeometry.Road road, int track)
        {
            bool edge = DistrictMarkings.IsEdge(track);
            return (road.sections[0].distance + (!edge && road.flatStart ? .65f : 0),
                road.sections[^1].distance - (!edge && road.flatEnd ? .65f : 0));
        }

        internal static void PaintRoad(DistrictGeometry.Road road, RoadSurfaceMesh[] colors)
        {
            var sections = road.sections;
            var crossings = road.street.surfaceMarks.Where(mark => mark.kind == DistrictMarkKind.Crosswalk && OnCentreline(road, mark.station))
                .Select(mark => (placement: Locate(road, mark), halfDepth: mark.length / 2))
                .ToArray();
            foreach (int track in DistrictMarkings.Tracks(road.street))
            {
                bool edge = DistrictMarkings.IsEdge(track);
                var (first, last) = TrackLimits(road, track);
                if (last <= first) continue;
                int section = 1;
                foreach (var mark in DistrictMarkings.PaintedSections(road.street, track, road.curve.Length))
                {
                    float from = Mathf.Max(first, mark.from), to = Mathf.Min(last, mark.to);
                    if (to <= from) continue;
                    var style = mark.style;
                    while (section < sections.Length && sections[section].distance <= from) section++;
                    for (int j = section; j < sections.Length && sections[j - 1].distance < to; j++)
                    {
                        var a = sections[j - 1];
                        var b = sections[j];
                        float aOffset = TrackOffset(road.street, track, a.width);
                        float bOffset = TrackOffset(road.street, track, b.width);
                        var left = a.At(aOffset);
                        var right = b.At(bOffset);
                        float start = Mathf.Max(from, a.distance);
                        float end = Mathf.Min(to, b.distance);
                        List<(float start, float end)> cuts = null;
                        if (!edge)
                            foreach (var (placement, halfDepth) in crossings)
                            {
                                if (!CrossingOverlap(left, right, placement, halfDepth, out float low, out float high)) continue;
                                cuts ??= new();
                                cuts.Add((Mathf.Lerp(a.distance, b.distance, low), Mathf.Lerp(a.distance, b.distance, high)));
                            }
                        float cursor = start;
                        if (cuts != null)
                        {
                            cuts.Sort((x, y) => x.start.CompareTo(y.start));
                            foreach (var cut in cuts)
                            {
                                PaintSegment(colors, style, left, right, a.Right, b.Right, a.distance, b.distance,
                                    cursor, Mathf.Min(cut.start, end), road.street.dashOffset);
                                cursor = Mathf.Max(cursor, cut.end);
                            }
                        }
                        PaintSegment(colors, style, left, right, a.Right, b.Right, a.distance, b.distance,
                            cursor, end, road.street.dashOffset);
                    }
                }
            }
            foreach (var mark in road.street.surfaceMarks) PaintSymbol(colors[(int)DistrictPaintColour.White], road, mark);
        }

        static bool OnCentreline(DistrictGeometry.Road road, float station) => station >= 0 && station <= road.curve.Length;

        static bool CrossingOverlap(Vector2 a, Vector2 b, Placement p, float halfDepth, out float low, out float high)
        {
            low = 0;
            high = 1;
            var from = a - p.origin;
            var delta = b - a;
            return Clip(Vector2.Dot(from, p.across), Vector2.Dot(delta, p.across), p.width / 2, ref low, ref high) &&
                Clip(Vector2.Dot(from, p.forward), Vector2.Dot(delta, p.forward), halfDepth, ref low, ref high);

            static bool Clip(float start, float direction, float extent, ref float low, ref float high)
            {
                if (Mathf.Abs(direction) < .0001f) return Mathf.Abs(start) <= extent;
                float first = (-extent - start) / direction, second = (extent - start) / direction;
                low = Mathf.Max(low, Mathf.Min(first, second));
                high = Mathf.Min(high, Mathf.Max(first, second));
                return high > low;
            }
        }

        internal static DistrictLineStyle EdgeStyle(DistrictGeometry.Road road, string node, bool left)
        {
            bool start = road.street.start == node;
            int side = start == left ? DistrictMarkings.LeftEdge : DistrictMarkings.RightEdge;
            var curve = road.curve;
            float station = start
                ? (side == DistrictMarkings.LeftEdge ? road.startLeft : road.startRight) + .002f
                : curve.Length - (side == DistrictMarkings.LeftEdge ? road.endLeft : road.endRight) - .002f;
            return DistrictMarkings.StyleAt(road.street, side, Mathf.Clamp(station, 0, curve.Length));
        }

        internal static void PaintEdge(Vector2[] path, RoadSurfaceMesh[] colors, DistrictLineStyle first,
            DistrictLineStyle second, bool flatEnd)
        {
            float length = 0;
            for (int i = 1; i < path.Length; i++) length += Vector2.Distance(path[i - 1], path[i]);
            float halfway = length / 2;
            float distance = 0;
            for (int i = 1; i < path.Length; i++)
            {
                var a = path[i - 1];
                var b = path[i];
                var delta = b - a;
                float end = distance + delta.magnitude;
                var n0 = Normal(path, i - 1);
                var n1 = Normal(path, i);
                var start = a - n0 * .245f;
                var finish = b - n1 * .245f;
                float margin = flatEnd ? .16f : 0;
                PaintSegment(colors, first, start, finish, n0, n1, distance, end,
                    Mathf.Max(distance, margin), Mathf.Min(end, halfway), 0);
                PaintSegment(colors, second, start, finish, n0, n1, distance, end,
                    Mathf.Max(distance, halfway), Mathf.Min(end, length - margin), 0);
                distance = end;
            }
        }

        static Vector2 Normal(Vector2[] path, int index)
        {
            var from = (path[index] - path[Mathf.Max(0, index - 1)]).normalized;
            var to = (path[Mathf.Min(path.Length - 1, index + 1)] - path[index]).normalized;
            var direction = (from + to).normalized;
            return new Vector2(direction.y, -direction.x);
        }

        static void PaintSegment(RoadSurfaceMesh[] surfaces, DistrictLineStyle style, Vector2 a, Vector2 b,
            Vector2 normalA, Vector2 normalB, float stationA, float stationB, float from, float to, float phase)
        {
            if (to <= from) return;
            float spread = (style.width + style.separation) / 2;
            Stroke(style.first, style.second == DistrictStroke.None ? 0 : -spread);
            Stroke(style.second, style.first == DistrictStroke.None ? 0 : spread);

            void Stroke(DistrictStroke stroke, float inset)
            {
                if (stroke == DistrictStroke.None) return;
                if (stroke == DistrictStroke.Solid)
                {
                    Paint(from, to, inset);
                    return;
                }
                float dash = Mathf.Max(.05f, style.dash);
                float period = dash + Mathf.Max(.05f, style.gap);
                float first = Mathf.Floor((from + phase) / period) * period - phase;
                for (float d = first; d < to; d += period)
                    Paint(Mathf.Max(from, d), Mathf.Min(to, d + dash), inset);
            }

            void Paint(float begin, float end, float inset)
            {
                if (end - begin < .0001f) return;
                float low = Mathf.InverseLerp(stationA, stationB, begin);
                float high = Mathf.InverseLerp(stationA, stationB, end);
                var c = Vector2.Lerp(a, b, low);
                var d = Vector2.Lerp(a, b, high);
                var n = Vector2.Lerp(normalA, normalB, low);
                var m = Vector2.Lerp(normalA, normalB, high);
                float half = Mathf.Max(.025f, style.width) / 2;
                DistrictPavement.Strip(surfaces[(int)style.colour], c + n * (inset - half), d + m * (inset - half),
                    d + m * (inset + half), c + n * (inset + half), .022f);
            }
        }

        public readonly struct Placement
        {
            public readonly Vector2 origin, across, forward;
            public readonly float width, station;

            internal Placement(Vector2 origin, Vector2 across, Vector2 forward, float width, float station)
            {
                this.origin = origin;
                this.across = across;
                this.forward = forward;
                this.width = width;
                this.station = station;
            }
            public Vector2 At(float x, float y) => origin + across * x + forward * y;
        }

        public static Placement Locate(DistrictGeometry.Road road, DistrictSurfaceMark mark)
        {
            var stop = DistrictMarkings.LinkedStop(road.street, mark);
            float station = stop?.station ?? mark.station;
            var section = road.curve.AtDistance(station);
            bool crossing = mark.kind == DistrictMarkKind.Crosswalk;
            int direction = crossing || mark.forward ? 1 : -1;
            var forward = section.forward * direction;
            if (mark.angle != 0)
            {
                float angle = mark.angle * Mathf.Deg2Rad;
                forward = new Vector2(forward.x * Mathf.Cos(angle) + forward.y * Mathf.Sin(angle),
                    forward.y * Mathf.Cos(angle) - forward.x * Mathf.Sin(angle));
            }
            var across = new Vector2(forward.y, -forward.x);
            if (crossing)
            {
                float spanWidth = mark.width > 0 ? mark.width : Mathf.Max(.10f, section.width - .50f);
                return new Placement(section.At(mark.offset), across, forward, spanWidth, station);
            }
            int available = road.street.Shared ? 1 : road.street.LaneCount / 2;
            int lane = Mathf.Clamp(mark.lane, 1, available);
            float laneWidth = road.street.LaneWidth(section.width);
            int span = Mathf.Clamp(mark.lanes, 1, available - lane + 1);
            float lateral = road.street.Shared ? 0 : (lane - 1 + span * .5f) * laneWidth;
            var origin = section.At((lateral + mark.offset) * direction);
            float width = mark.width > 0 ? mark.width : laneWidth * span;
            if (stop != null)
            {
                var line = Locate(road, stop);
                return new Placement(line.origin, line.across, line.forward, mark.width > 0 ? mark.width : line.width, station);
            }
            return new Placement(origin, across, forward, width, station);
        }

        static void PaintSymbol(RoadSurfaceMesh surface, DistrictGeometry.Road road, DistrictSurfaceMark mark)
        {
            var p = Locate(road, mark);
            // Crosswalks may be on the junction pavement that continues the untrimmed centreline.
            bool canPaint = mark.kind == DistrictMarkKind.Crosswalk ? OnCentreline(road, p.station) :
                p.station >= road.sections[0].distance && p.station <= road.sections[^1].distance;
            if (!canPaint) return;
            float half = p.width / 2;
            float stroke = Mathf.Max(.04f, mark.strokeWidth);
            if (mark.kind == DistrictMarkKind.StopLine)
            {
                Bar(p.At(-half, 0), p.At(half, 0), stroke);
                return;
            }
            if (mark.kind == DistrictMarkKind.Crosswalk)
            {
                float width = Mathf.Min(stroke, p.width);
                float gap = Mathf.Max(.05f, mark.stripeGap);
                float step = width + gap;
                int stripes = Mathf.Max(1, Mathf.FloorToInt((p.width + gap) / step));
                float depth = mark.length / 2;
                for (int i = 0; i < stripes; i++)
                {
                    float x = (i - (stripes - 1) * .5f) * step;
                    Bar(p.At(x, -depth), p.At(x, depth), width);
                }
                return;
            }
            if (mark.kind == DistrictMarkKind.ScooterBox)
            {
                PaintScooterBox(surface, road, mark, p, stroke);
                return;
            }
            DistrictPaintSymbols.Draw(surface, mark.kind, p, mark.length);

            void Bar(Vector2 a, Vector2 b, float width) => DistrictPaintSymbols.Bar(surface, a, b, width);
        }

        static void PaintScooterBox(RoadSurfaceMesh surface, DistrictGeometry.Road road, DistrictSurfaceMark mark,
            Placement p, float stroke)
        {
            var stop = DistrictMarkings.LinkedStop(road.street, mark);
            float stopHalfWidth = stop != null ? Locate(road, stop).width / 2 : 0;
            float stopHalfDepth = stop != null ? Mathf.Max(.04f, stop.strokeWidth) / 2 : 0;
            float half = p.width / 2;
            float sideWidth = Mathf.Min(stroke, half);
            float bandHalf = Mathf.Min(stroke, mark.length) / 2;
            bool front = (mark.borders & 1) != 0;
            bool rear = (mark.borders & 2) != 0;
            float frontHalf = stop != null ? stopHalfDepth : bandHalf;
            float back = -mark.length;
            float sideBack = back + (rear ? bandHalf : 0);
            float sideFront = front ? Mathf.Max(sideBack, -frontHalf) : 0;

            // Each transverse band owns both corners. The side bands end at its inner edge.
            if (front) Paint(-half, half, -frontHalf, frontHalf);
            if (rear) Paint(-half, half, back - bandHalf, front ? Mathf.Min(sideBack, -frontHalf) : sideBack);
            if ((mark.borders & 4) != 0) Paint(-half, -half + sideWidth, sideBack, sideFront);
            if ((mark.borders & 8) != 0) Paint(half - sideWidth, half, sideBack, sideFront);
            if (mark.symbol)
            {
                float clearWidth = p.width - ((mark.borders & 4) != 0 ? sideWidth : 0) -
                    ((mark.borders & 8) != 0 ? sideWidth : 0);
                float clearFront = front || stop != null ? -frontHalf : 0;
                DistrictPaintSymbols.Scooter(surface, p, (sideBack + clearFront) / 2, clearWidth, clearFront - sideBack);
            }

            void Paint(float left, float right, float start, float end)
            {
                // Subtract the existing stop line so a linked box never stacks paint over it.
                float innerLeft = Mathf.Max(left, -stopHalfWidth);
                float innerRight = Mathf.Min(right, stopHalfWidth);
                float overlapStart = Mathf.Max(start, -stopHalfDepth);
                float overlapEnd = Mathf.Min(end, stopHalfDepth);
                if (innerLeft >= innerRight || overlapStart >= overlapEnd)
                {
                    Quad(left, right, start, end);
                    return;
                }
                Quad(left, innerLeft, start, end);
                Quad(innerRight, right, start, end);
                Quad(innerLeft, innerRight, start, overlapStart);
                Quad(innerLeft, innerRight, overlapEnd, end);
            }

            void Quad(float left, float right, float start, float end)
            {
                if (right <= left || end <= start) return;
                DistrictPavement.Strip(surface, p.At(left, start), p.At(left, end), p.At(right, end), p.At(right, start), .023f);
            }
        }
    }
}
