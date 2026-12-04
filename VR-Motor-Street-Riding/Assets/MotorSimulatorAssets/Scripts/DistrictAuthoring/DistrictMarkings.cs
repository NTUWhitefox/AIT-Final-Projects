using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace AIT.Riding.Authoring
{
    public enum DistrictPaintColour { White, Yellow, Red }
    public enum DistrictStroke { None, Solid, Dashed }
    public enum DistrictMarkKind { StopLine, ScooterBox, Straight, Left, Right, StraightLeft, StraightRight, Slow, Stop, Crosswalk }

    [Serializable]
    public struct DistrictLineStyle
    {
        public DistrictPaintColour colour;
        public DistrictStroke first, second;
        public float width, separation, dash, gap;

        public DistrictLineStyle(DistrictPaintColour colour, DistrictStroke first, DistrictStroke second = DistrictStroke.None)
        {
            this.colour = colour;
            this.first = first;
            this.second = second;
            width = .10f;
            separation = .10f;
            dash = 4;
            gap = 6;
        }
    }

    [Serializable]
    public sealed class DistrictLineMark
    {
        public int track;
        public bool entire;
        public float from, to;
        public DistrictLineStyle style;

        internal DistrictLineMark Copy() => (DistrictLineMark)MemberwiseClone();
    }

    [Serializable]
    public sealed class DistrictSurfaceMark
    {
        public string id, stopLine;
        public DistrictMarkKind kind;
        public float station;
        public bool forward = true;
        public int lane = 1, lanes = 1;
        public float length = 3, width, angle, offset, strokeWidth = .15f;
        public float stripeGap = .60f;
        public bool symbol = true;
        public int borders = 15;
        public DistrictSurfaceMark Copy() => (DistrictSurfaceMark)MemberwiseClone();

        public static DistrictSurfaceMark Create(DistrictMarkKind kind, float station, bool forward)
        {
            return new DistrictSurfaceMark
            {
                id = Guid.NewGuid().ToString("N"), kind = kind, station = station, forward = forward,
                width = kind is DistrictMarkKind.StopLine or DistrictMarkKind.ScooterBox or DistrictMarkKind.Crosswalk ? 0 : 1.15f,
                strokeWidth = kind switch
                {
                    DistrictMarkKind.StopLine => .30f,
                    DistrictMarkKind.Crosswalk => .40f,
                    _ => .15f
                }
            };
        }
    }

    public static class DistrictMarkings
    {
        public const int LeftEdge = -100, RightEdge = 100;
        public static bool IsEdge(int track) => track == LeftEdge || track == RightEdge;
        public static bool HasPaint(DistrictLineStyle style) =>
            style.first != DistrictStroke.None || style.second != DistrictStroke.None;

        public static IEnumerable<int> Tracks(DistrictStreet street)
        {
            yield return LeftEdge;
            if (!street.Shared)
            {
                int perDirection = street.LaneCount / 2;
                for (int i = 1 - perDirection; i < perDirection; i++) yield return i;
            }
            yield return RightEdge;
        }

        public static DistrictLineStyle DefaultStyle(DistrictStreet street, int track)
        {
            if (IsEdge(track))
                return new DistrictLineStyle(street.Shared ? DistrictPaintColour.Red : DistrictPaintColour.White,
                    DistrictStroke.Solid) { width = .09f };
            if (track == 0) return new DistrictLineStyle(DistrictPaintColour.Yellow, DistrictStroke.Solid) { width = .11f };
            return new DistrictLineStyle(DistrictPaintColour.White, DistrictStroke.Dashed) { width = .11f, dash = 3, gap = 4 };
        }

        static DistrictLineStyle LegacyBaseStyle(DistrictStreet street, int track) =>
            street.lineMarks.FindLast(mark => mark.track == track && mark.entire)?.style ?? DefaultStyle(street, track);

        public static DistrictLineStyle StyleAt(DistrictStreet street, int track, float distance)
        {
            for (int i = street.lineMarks.Count - 1; i >= 0; i--)
            {
                var mark = street.lineMarks[i];
                if (mark.track == track && !mark.entire && distance >= mark.from && distance < mark.to) return mark.style;
            }
            return street.explicitLineTracks.Contains(track) ? default : LegacyBaseStyle(street, track);
        }

        // Old scenes keep their appearance until a track is edited. The UI shows its actual
        // painted intervals immediately, including paint inherited from the old default.
        public static DistrictLineMark[] PaintedSections(DistrictStreet street, int track, float length)
        {
            if (street.explicitLineTracks.Contains(track))
                return street.lineMarks.Where(mark => mark.track == track && !mark.entire && HasPaint(mark.style))
                    .OrderBy(mark => mark.from).ToArray();

            var boundaries = new SortedSet<float> { 0, length };
            foreach (var mark in street.lineMarks.Where(mark => mark.track == track && !mark.entire))
            {
                boundaries.Add(Mathf.Clamp(mark.from, 0, length));
                boundaries.Add(Mathf.Clamp(mark.to, 0, length));
            }
            var result = new List<DistrictLineMark>();
            float previous = 0;
            foreach (float end in boundaries)
            {
                if (end <= previous) continue;
                var style = StyleAt(street, track, (previous + end) / 2);
                if (HasPaint(style))
                {
                    if (result.Count > 0 && result[^1].to == previous && result[^1].style.Equals(style))
                        result[^1].to = end;
                    else
                        result.Add(new DistrictLineMark { track = track, from = previous, to = end, style = style });
                }
                previous = end;
            }
            return result.ToArray();
        }

        public static DistrictLineMark[] EditTrack(DistrictStreet street, int track, float length)
        {
            var sections = PaintedSections(street, track, length);
            if (street.explicitLineTracks.Contains(track)) return sections;
            street.lineMarks.RemoveAll(mark => mark.track == track);
            street.lineMarks.AddRange(sections);
            street.explicitLineTracks.Add(track);
            return sections;
        }

        public static void ReplaceSpan(DistrictStreet street, DistrictLineMark update, float length)
        {
            var sections = EditTrack(street, update.track, length);
            foreach (var mark in sections)
            {
                if (mark.to <= update.from || mark.from >= update.to) continue;
                street.lineMarks.Remove(mark);
                if (mark.from < update.from)
                {
                    var left = mark.Copy();
                    left.to = update.from;
                    street.lineMarks.Add(left);
                }
                if (mark.to > update.to)
                {
                    var right = mark.Copy();
                    right.from = update.to;
                    street.lineMarks.Add(right);
                }
            }
            if (HasPaint(update.style)) street.lineMarks.Add(update);
        }

        internal static void Split(DistrictStreet left, DistrictStreet right, float station)
        {
            right.dashOffset = left.dashOffset + station;
            right.explicitLineTracks.AddRange(left.explicitLineTracks);
            foreach (var mark in left.lineMarks)
            {
                if (!mark.entire && mark.to <= station) continue;
                var copy = mark.Copy();
                if (!copy.entire)
                {
                    copy.from = Mathf.Max(0, copy.from - station);
                    copy.to -= station;
                }
                right.lineMarks.Add(copy);
            }
            left.lineMarks.RemoveAll(mark => !mark.entire && mark.from >= station);
            foreach (var mark in left.lineMarks)
                if (!mark.entire) mark.to = Mathf.Min(mark.to, station);
            foreach (var mark in left.surfaceMarks)
            {
                var stop = LinkedStop(left, mark);
                if (stop != null) mark.station = stop.station;
            }
            for (int i = left.surfaceMarks.Count - 1; i >= 0; i--)
            {
                var mark = left.surfaceMarks[i];
                if (mark.station < station) continue;
                left.surfaceMarks.RemoveAt(i);
                mark.station -= station;
                right.surfaceMarks.Insert(0, mark);
            }
        }

        internal static void Join(DistrictStreet left, DistrictStreet right, float station, float rightLength)
        {
            var tracks = left.explicitLineTracks.Concat(right.explicitLineTracks)
                .Concat(left.lineMarks.Select(mark => mark.track)).Concat(right.lineMarks.Select(mark => mark.track))
                .Distinct().ToArray();
            var combined = new List<DistrictLineMark>();
            foreach (int track in tracks)
            {
                Append(PaintedSections(left, track, station), 0, station);
                Append(PaintedSections(right, track, rightLength), station, rightLength);
            }
            left.lineMarks.Clear();
            left.lineMarks.AddRange(combined);
            left.explicitLineTracks = tracks.ToList();
            foreach (var mark in right.surfaceMarks)
            {
                mark.station += station;
                left.surfaceMarks.Add(mark);
            }

            void Append(IEnumerable<DistrictLineMark> source, float start, float length)
            {
                foreach (var mark in source)
                {
                    var moved = mark.Copy();
                    moved.from = start + Mathf.Clamp(mark.from, 0, length);
                    moved.to = start + Mathf.Clamp(mark.to, 0, length);
                    if (moved.to <= moved.from) continue;
                    if (combined.Count > 0 && combined[^1].track == moved.track &&
                        Mathf.Abs(combined[^1].to - moved.from) < .001f && combined[^1].style.Equals(moved.style))
                        combined[^1].to = moved.to;
                    else combined.Add(moved);
                }
            }
        }

        public static DistrictSurfaceMark LinkedStop(DistrictStreet street, DistrictSurfaceMark mark) =>
            mark.kind == DistrictMarkKind.ScooterBox && !string.IsNullOrEmpty(mark.stopLine)
                ? street.surfaceMarks.Find(stop => stop.id == mark.stopLine && stop.kind == DistrictMarkKind.StopLine)
                : null;

        public static void UnlinkBox(DistrictSurfaceMark box, DistrictSurfaceMark stop)
        {
            if (stop == null) return;
            box.stopLine = null;
            box.station = stop.station;
            box.lane = stop.lane;
            box.lanes = stop.lanes;
            box.forward = stop.forward;
            box.angle = stop.angle;
            box.offset = stop.offset;
            if (box.width == 0) box.width = stop.width;
        }

        public static void RemoveSurfaceMark(DistrictStreet street, DistrictSurfaceMark mark)
        {
            if (mark.kind == DistrictMarkKind.StopLine)
                foreach (var box in street.surfaceMarks.Where(box => box.stopLine == mark.id))
                    UnlinkBox(box, mark);
            street.surfaceMarks.Remove(mark);
        }
    }
}
