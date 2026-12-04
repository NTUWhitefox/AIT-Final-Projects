using System;
using System.Collections.Generic;
using System.Linq;
using AIT.Riding;
using UnityEngine;

public sealed partial class NavigationDistrictBuilder
{
    const float WalkwayFraction = .55f;

    static Arm Reverse(Arm arm) => arm.Other.arms.Single(other => other.street == arm.street);

    static Vector3[] LeftSidewalk(Arm arm)
    {
        var sections = arm.atStart ? arm.street.sections.AsEnumerable() : arm.street.sections.AsEnumerable().Reverse();
        float side = arm.atStart ? -1 : 1;
        return sections.Select(section => section.At(side * (section.halfWidth + arm.street.sidewalk * WalkwayFraction),
            arm.street.SidewalkHeight)).ToArray();
    }

    static Vector3[] WalkAroundBlock(Arm first)
    {
        var points = new List<Vector3>();
        var visited = new HashSet<Arm>();
        var street = first;
        do
        {
            if (!visited.Add(street))
                throw new InvalidOperationException("Non-closed pedestrian loop from " + first.Other.id);
            foreach (var point in LeftSidewalk(street)) Add(point);
            var junction = street.Other;
            var arms = junction.arms.OrderBy(arm => Mathf.Atan2(arm.Port.forward.x, arm.Port.forward.z)).ToArray();
            if (arms.Length < 2)
                throw new InvalidOperationException($"The pedestrian loop from {first.Other.id} runs into the map edge at {junction.id}.");
            var incoming = Reverse(street);
            var next = arms[(Array.IndexOf(arms, incoming) + 1) % arms.Length];
            var (curb, walk) = SampleJunctionCorner(incoming, next);
            var from = points[^1];
            var to = LeftSidewalk(next)[0];
            if (curb.Length > 2)
            {
                float travelled = 0;
                float length = curb.Zip(curb.Skip(1), Vector3.Distance).Sum();
                for (int i = 1; i < curb.Length - 1; i++)
                {
                    travelled += Vector3.Distance(curb[i - 1], curb[i]);
                    float t = travelled / Mathf.Max(.001f, length);
                    var point = Vector3.Lerp(curb[i], walk[i], WalkwayFraction);
                    point.y = Mathf.Lerp(from.y, to.y, t);
                    Add(point);
                }
            }
            Add(to);
            street = next;
        } while (street != first);
        return points.ToArray();

        void Add(Vector3 point)
        {
            if (points.Count == 0 || Vector3.Distance(points[^1], point) > .02f) points.Add(point);
        }
    }

    static float WalkLength(IReadOnlyList<Vector3> points) => points.Zip(points.Skip(1), Vector3.Distance).Sum();

    static CityPedestrianWaypoint[] WalkLoop(Arm arm, int side, float fraction, bool spreadAcrossLoop)
    {
        var first = side < 0 ? arm : Reverse(arm);
        float fromStart = side < 0 ? fraction : 1 - fraction;
        var points = WalkAroundBlock(first);
        var loop = points.Select(point => new CityPedestrianWaypoint(point)).ToArray();
        float length = WalkLength(spreadAcrossLoop ? points : LeftSidewalk(first));
        return RotateWalkLoop(loop, length * fromStart);
    }

    static CityPedestrianWaypoint[] WalkWithCrossing(Arm approach, CityJunction junction, int side)
    {
        float advance = 1.55f * SignalStopScale(approach);
        var inward = Reverse(approach);
        var outbound = BlockAtCrosswalk(approach, advance);
        var inbound = BlockAtCrosswalk(inward, WalkLength(LeftSidewalk(inward)) - advance);
        var first = side == 1 ? outbound : inbound;
        var second = side == 1 ? inbound : outbound;
        // Walk the entire block on each side before using the crossing again.
        var loop = first.Append(new CityPedestrianWaypoint(second[0].position, junction))
            .Concat(second.Skip(1)).Append(new CityPedestrianWaypoint(first[0].position, junction)).ToArray();
        return RotateWalkLoop(loop, WalkLength(first.Select(step => step.position).ToArray()) - 8);

        static CityPedestrianWaypoint[] BlockAtCrosswalk(Arm arm, float station) =>
            RotateWalkLoop(WalkAroundBlock(arm).Select(point => new CityPedestrianWaypoint(point)).ToArray(), station);
    }

    static CityPedestrianWaypoint[] AvenueWalkLoop(Arm arm, CityJunction near, CityJunction far, float fraction)
    {
        var reverse = Reverse(arm);
        var outPath = LeftSidewalk(arm);
        var inPath = LeftSidewalk(reverse);
        if (outPath.Length != 2 || inPath.Length != 2 || !near.signalControlled || !far.signalControlled)
            throw new InvalidOperationException("An avenue walking loop needs a straight street with a marked crossing at both ends.");

        float nearOffset = 1.55f * SignalStopScale(arm);
        float farOffset = 1.55f * SignalStopScale(reverse);
        var northStart = outPath[0] + arm.Port.forward * nearOffset;
        var northEnd = outPath[^1] + reverse.Port.forward * farOffset;
        var southStart = inPath[0] + reverse.Port.forward * farOffset;
        var southEnd = inPath[^1] + arm.Port.forward * nearOffset;
        var loop = new List<CityPedestrianWaypoint> { new(northStart) };
        AddSide(northStart, northEnd);
        loop.Add(new CityPedestrianWaypoint(southStart, far));
        AddSide(southStart, southEnd);
        loop.Add(new CityPedestrianWaypoint(northStart, near));
        return RotateWalkLoop(loop.ToArray(), fraction * WalkLength(loop.Select(step => step.position).ToArray()));

        void AddSide(Vector3 a, Vector3 b)
        {
            for (int i = 1; i <= 4; i++) loop.Add(new CityPedestrianWaypoint(Vector3.Lerp(a, b, i / 4f)));
        }
    }

    static CityPedestrianWaypoint[] RotateWalkLoop(CityPedestrianWaypoint[] loop, float station)
    {
        for (int i = 1; i < loop.Length; i++)
        {
            var from = loop[i - 1].position;
            var to = loop[i].position;
            float length = Vector3.Distance(from, to);
            if (station > length) { station -= length; continue; }
            if (loop[i].crossing)
                throw new InvalidOperationException("A pedestrian would spawn inside a crosswalk.");
            var pivot = new CityPedestrianWaypoint(Vector3.Lerp(from, to, station / length));
            var points = new List<CityPedestrianWaypoint> { pivot };
            foreach (var step in loop.Skip(i).Concat(loop.Skip(1).Take(i - 1)).Append(pivot))
                if (Vector3.Distance(points[^1].position, step.position) > .02f) points.Add(step);
            if (points[^1].position != pivot.position) points[^1] = pivot;
            return points.ToArray();
        }
        throw new InvalidOperationException("A pedestrian spawn lies beyond the end of its loop.");
    }
}
