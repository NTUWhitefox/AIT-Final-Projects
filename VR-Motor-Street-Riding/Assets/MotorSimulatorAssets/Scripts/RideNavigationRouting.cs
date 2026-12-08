using System;
using System.Collections.Generic;
using UnityEngine;

namespace AIT.Riding
{
    [Serializable]
    public sealed class RideNavigationGraph
    {
        [Serializable] public sealed class Junction
        {
            public string name;
            public Vector3 position;
            public RideNavigationExit[] exits;
        }
        [Serializable] public sealed class Lane
        {
            public int junction;
            public Vector3[] path;
            public Turn[] turns;
        }
        [Serializable] public sealed class Turn
        {
            public int lane, exit, direction;
            public Vector3[] path;
        }
        [Serializable] public sealed class Stop
        {
            public int forwardLane;
            public int[] candidateLanes;
            public Vector3 position;

            internal int[] Candidates => candidateLanes is { Length: > 0 } ? candidateLanes :
                new[] { forwardLane, forwardLane + 1 };
        }

        public Junction[] junctions;
        public Lane[] lanes;
        public Stop[] stops;
        NavigationLine[] lines;

        public RideNavigationPlan Plan(int origin, int destination)
        {
            if (origin < 0 || destination < 0 || origin == destination || origin >= stops.Length || destination >= stops.Length)
                return null;
            EnsureLines();
            var from = stops[origin];
            var to = stops[destination];
            var destinations = to.Candidates;
            int count = lanes.Length;
            var previous = new int[count];
            var arrived = new bool[count];
            var costs = new float[count];
            Array.Fill(previous, -1);
            Array.Fill(costs, float.PositiveInfinity);
            foreach (int i in from.Candidates)
                costs[i] = lines[i].Length - lines[i].Nearest(from.position);

            float best = float.PositiveInfinity;
            int last = -1;
            while (true)
            {
                int lane = -1;
                float cost = float.PositiveInfinity;
                for (int i = 0; i < count; i++)
                {
                    if (arrived[i] || costs[i] >= cost) continue;
                    lane = i; cost = costs[i];
                }
                if (lane < 0) break;
                arrived[lane] = true;
                if (Array.IndexOf(destinations, lane) >= 0)
                {
                    float end = lines[lane].Nearest(to.position);
                    float total = cost - lines[lane].Length + end;
                    if (total >= .5f && total < best) { best = total; last = lane; }
                }
                foreach (var turn in lanes[lane].turns)
                {
                    float nextCost = cost + NavigationLine.LengthOf(turn.path) + lines[turn.lane].Length;
                    if (arrived[turn.lane] || nextCost >= costs[turn.lane]) continue;
                    costs[turn.lane] = nextCost;
                    previous[turn.lane] = lane;
                }
            }
            if (last < 0) return null;
            var chain = new List<int>();
            for (int lane = last; lane >= 0; lane = previous[lane]) chain.Add(lane);
            chain.Reverse();
            return BuildPlan(chain, from.position, to.position);
        }

        internal RideNavigationPlan PlanFixedRoute(string[] nodes)
        {
            if (junctions == null || lanes == null || lanes.Length % 2 != 0 || nodes.Length < 2) return null;
            var chain = new List<int>(nodes.Length - 1);
            int from = Array.FindIndex(junctions, junction => junction.name == nodes[0]);
            for (int i = 1; i < nodes.Length; i++)
            {
                int to = Array.FindIndex(junctions, junction => junction.name == nodes[i]);
                if (from < 0 || to < 0) return null;
                // The district graph stores each street's two opposing directions as a consecutive pair.
                int lane = 0;
                while (lane < lanes.Length && (lanes[lane].junction != to || lanes[lane ^ 1].junction != from)) lane++;
                if (lane == lanes.Length) return null;
                chain.Add(lane);
                from = to;
            }
            EnsureLines();
            var first = lines[chain[0]];
            var last = lines[chain[^1]];
            return BuildPlan(chain, first.At(Mathf.Min(7, first.Length * .25f)),
                last.At(last.Length - Mathf.Min(7, last.Length * .25f)));
        }

        void EnsureLines()
        {
            if (lines == null) lines = Array.ConvertAll(lanes, lane => new NavigationLine(lane.path));
        }

        RideNavigationPlan BuildPlan(List<int> chain, Vector3 origin, Vector3 destination)
        {
            var path = new List<Vector3>();
            var decisions = new List<RideNavigationDecision>();
            float travelled = 0;
            for (int i = 0; i < chain.Count; i++)
            {
                int lane = chain[i];
                var line = lines[lane];
                float start = i == 0 ? line.Nearest(origin) : 0;
                float end = i == chain.Count - 1 ? line.Nearest(destination) : line.Length;
                travelled += line.Append(path, start, end);
                if (i == chain.Count - 1) break;
                int nextLane = chain[i + 1];
                var turn = Array.Find(lanes[lane].turns, entry => entry.lane == nextLane);
                if (turn == null) return null;
                var junction = junctions[lanes[lane].junction];
                var connector = new NavigationLine(turn.path);
                if (junction.exits.Length > 2)
                {
                    var exits = junction.exits;
                    if (i == chain.Count - 2)
                    {
                        var expected = exits[turn.exit];
                        var next = lines[chain[i + 1]];
                        var destinationPoint = next.At(next.Nearest(destination));
                        float available = Vector3.Dot(destinationPoint - turn.path[^1], expected.direction);
                        if (available < 3)
                        {
                            exits = (RideNavigationExit[])exits.Clone();
                            exits[turn.exit] = new RideNavigationExit
                            {
                                road = expected.road, direction = expected.direction, halfWidth = expected.halfWidth,
                                position = turn.path[^1] + expected.direction * Mathf.Max(.05f, available * .5f)
                            };
                        }
                    }
                    decisions.Add(new RideNavigationDecision
                    {
                        junction = junction.name, distance = travelled + connector.Nearest(junction.position),
                        expectedExit = turn.exit, turn = turn.direction, exits = exits
                    });
                }
                travelled += connector.Append(path, 0, connector.Length);
            }
            return path.Count < 2 ? null : new RideNavigationPlan(path.ToArray(), decisions.ToArray());
        }
    }

    public sealed class RideNavigationPlan
    {
        internal NavigationLine Line { get; }
        public Vector3[] Path => Line.Points;
        public RideNavigationDecision[] Decisions { get; }
        public float Length => Line.Length;

        internal RideNavigationPlan(Vector3[] path, RideNavigationDecision[] decisions)
        {
            Line = new NavigationLine(path);
            Decisions = decisions;
        }
    }

    sealed class NavigationLine
    {
        public Vector3[] Points { get; }
        readonly float[] distances;
        public float Length => distances[^1];

        public NavigationLine(Vector3[] points)
        {
            Points = points;
            distances = new float[points.Length];
            for (int i = 1; i < points.Length; i++) distances[i] = distances[i - 1] + Vector3.Distance(points[i - 1], points[i]);
        }

        public static float LengthOf(Vector3[] points)
        {
            float distance = 0;
            for (int i = 1; i < points.Length; i++) distance += Vector3.Distance(points[i - 1], points[i]);
            return distance;
        }

        public float Nearest(Vector3 position, float start = 0, float end = float.PositiveInfinity)
        {
            float best = float.PositiveInfinity, progress = start;
            for (int i = 1; i < Points.Length; i++)
            {
                if (distances[i] < start) continue;
                if (distances[i - 1] > end) break;
                var line = Points[i] - Points[i - 1];
                if (line.sqrMagnitude < .000001f) continue;
                float t = Mathf.Clamp(Vector3.Dot(position - Points[i - 1], line) / line.sqrMagnitude,
                    Mathf.InverseLerp(distances[i - 1], distances[i], start),
                    Mathf.InverseLerp(distances[i - 1], distances[i], end));
                float error = (position - Points[i - 1] - t * line).sqrMagnitude;
                if (error >= best) continue;
                best = error;
                progress = Mathf.Lerp(distances[i - 1], distances[i], t);
            }
            return progress;
        }

        public Vector3 At(float distance)
        {
            for (int i = 1; i < Points.Length; i++)
                if (distance <= distances[i])
                    return Vector3.Lerp(Points[i - 1], Points[i], Mathf.InverseLerp(distances[i - 1], distances[i], distance));
            return Points[^1];
        }

        public float Append(List<Vector3> target, float start, float end)
        {
            Add(At(start));
            for (int i = 1; i < Points.Length - 1; i++)
                if (distances[i] > start && distances[i] < end) Add(Points[i]);
            Add(At(end));
            return end - start;

            void Add(Vector3 point)
            {
                if (target.Count == 0 || (target[^1] - point).sqrMagnitude > .000001f) target.Add(point);
            }
        }
    }
}
