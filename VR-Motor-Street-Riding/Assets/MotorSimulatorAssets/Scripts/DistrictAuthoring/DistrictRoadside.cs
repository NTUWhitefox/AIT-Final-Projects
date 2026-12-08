using System;
using System.Collections.Generic;
using UnityEngine;

namespace AIT.Riding.Authoring
{
    public enum DistrictRoadsideKind { Drainage, Sidewalk, None }
    public enum DistrictDrainCover { Alternating, Grate, Concrete }

    [Serializable]
    public struct DistrictRoadsideStyle
    {
        public DistrictRoadsideKind kind;
        public float width;
        public DistrictDrainCover cover;

        public DistrictRoadsideStyle(DistrictRoadsideKind kind) { this.kind = kind; width = 0; cover = default; }

        public DistrictRoadsideStyle Clamped()
        {
            var result = this;
            float requestedWidth = width;
            result.width = kind switch
            {
                DistrictRoadsideKind.Sidewalk => Limit(1.8f, .8f, 3.5f),
                DistrictRoadsideKind.Drainage => Limit(.45f, .25f, .85f),
                _ => 0
            };
            if (kind != DistrictRoadsideKind.Drainage) result.cover = default;
            return result;

            float Limit(float fallback, float min, float max) =>
                Mathf.Clamp(requestedWidth > 0 && float.IsFinite(requestedWidth) ? requestedWidth : fallback, min, max);
        }
    }

    [Serializable]
    public sealed class DistrictRoadsideSpan
    {
        public bool right;
        public float from, to;
        public DistrictRoadsideStyle style;
        internal DistrictRoadsideSpan Copy() => (DistrictRoadsideSpan)MemberwiseClone();
    }

    public static class DistrictRoadside
    {
        public static DistrictRoadsideStyle Base(DistrictStreet street, bool right) =>
            right ? street.rightRoadside : street.leftRoadside;

        public static DistrictRoadsideStyle At(DistrictStreet street, bool right, float station)
        {
            for (int i = street.roadside.Count - 1; i >= 0; i--)
            {
                var span = street.roadside[i];
                if (span.right == right && station >= span.from && station < span.to) return span.style.Clamped();
            }
            return Base(street, right).Clamped();
        }

        public static List<DistrictRoadsideSpan> Sections(DistrictStreet street, bool right, float from, float to)
        {
            var result = new List<DistrictRoadsideSpan>();
            if (to <= from) return result;
            var stops = new SortedSet<float> { from, to };
            foreach (var span in street.roadside)
            {
                if (span.right != right || !(span.to > span.from)) continue;
                stops.Add(Mathf.Clamp(span.from, from, to));
                stops.Add(Mathf.Clamp(span.to, from, to));
            }
            float start = from;
            foreach (float end in stops)
            {
                if (end <= start) continue;
                var style = At(street, right, (start + end) * .5f);
                Append(result, right, start, end, style);
                start = end;
            }
            return result;
        }

        public static void ReplaceSpan(DistrictStreet street, DistrictRoadsideSpan update)
        {
            for (int i = street.roadside.Count - 1; i >= 0; i--)
            {
                var existing = street.roadside[i];
                if (existing.right != update.right || existing.from >= update.to || existing.to <= update.from) continue;
                street.roadside.RemoveAt(i);
                if (existing.from < update.from)
                {
                    var before = existing.Copy();
                    before.to = update.from;
                    street.roadside.Add(before);
                }
                if (existing.to > update.to)
                {
                    var after = existing.Copy();
                    after.from = update.to;
                    street.roadside.Add(after);
                }
            }
            street.roadside.Add(update);
        }

        internal static void Split(DistrictStreet left, DistrictStreet right, float station)
        {
            right.leftRoadside = left.leftRoadside;
            right.rightRoadside = left.rightRoadside;
            foreach (var span in left.roadside)
            {
                if (span.to <= station) continue;
                var relative = span.Copy();
                relative.from = Mathf.Max(0, span.from - station);
                relative.to -= station;
                right.roadside.Add(relative);
            }
            left.roadside.RemoveAll(span => span.from >= station);
            foreach (var span in left.roadside) span.to = Mathf.Min(span.to, station);
        }

        internal static void Join(DistrictStreet left, DistrictStreet right, float station, float rightLength)
        {
            var combined = new List<DistrictRoadsideSpan>();
            foreach (bool side in new[] { false, true })
            {
                var basis = Base(left, side).Clamped();
                foreach (var span in Sections(left, side, 0, station))
                    if (!span.style.Equals(basis)) Append(combined, side, span.from, span.to, span.style);
                foreach (var span in Sections(right, side, 0, rightLength))
                    if (!span.style.Equals(basis)) Append(combined, side, station + span.from, station + span.to, span.style);
            }
            left.roadside = combined;
        }

        static void Append(List<DistrictRoadsideSpan> sections, bool right, float from, float to, DistrictRoadsideStyle style)
        {
            if (sections.Count > 0 && sections[^1].right == right && Mathf.Abs(sections[^1].to - from) < .0001f &&
                sections[^1].style.Equals(style))
                sections[^1].to = to;
            else
                sections.Add(new DistrictRoadsideSpan { right = right, from = from, to = to, style = style });
        }
    }
}
