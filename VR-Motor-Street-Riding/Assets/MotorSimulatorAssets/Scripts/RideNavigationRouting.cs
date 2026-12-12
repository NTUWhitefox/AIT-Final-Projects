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
            [NonSerialized] internal float length;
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
        string[] roads;
        float longestLane;

        static readonly (uint seed, int index)[] TrialRoutes = { (0x2C6DEEF5, 2), (0x4810F6CA, 2), (0x7A7CAFC0, 1) };

        public (int origin, int destination, RideNavigationPlan plan, string id)[] ExperimentRoutes(Func<Vector3, bool> originClear)
        {
            var routes = new (int, int, RideNavigationPlan, string)[TrialRoutes.Length];
            var pins = new int[5];
            for (int slot = 0; slot < TrialRoutes.Length; slot++)
            {
                var (seed, index) = TrialRoutes[slot];
                var random = new System.Random(unchecked((int)seed));
                var used = new HashSet<(int, int)>();
                int found = 0;
                for (int attempt = 0; attempt < 1200; attempt++)
                {
                    for (int i = 0; i < pins.Length; i++) pins[i] = random.Next(stops.Length);
                    if (!DistinctPins(pins) || used.Contains((pins[0], pins[^1]))) continue;
                    var plan = PlanTrial(pins, random);
                    if (!UsefulTrial(plan) || !originClear(plan.Path[0])) continue;
                    if (found++ == index)
                    {
                        routes[slot] = (pins[0], pins[^1], plan, $"pilot-{seed:X8}-{(char)('A' + index)}");
                        break;
                    }
                    used.Add((pins[0], pins[^1]));
                }
            }
            return routes;
        }

        internal (int origin, int destination, RideNavigationPlan plan, string id) MixedExperimentRoute(
            Func<Vector3, bool> originClear, Func<RideNavigationPlan, bool> hasOpportunities)
        {
            const int seed = 0x638C179B;
            var random = new System.Random(seed);
            var pins = new int[6];
            for (int attempt = 0; attempt < 2600; attempt++)
            {
                for (int i = 0; i < pins.Length; i++) pins[i] = random.Next(stops.Length);
                if (!DistinctPins(pins)) continue;
                var plan = PlanTrial(pins, random, allowRevisit: true);
                if (!UsefulTrial(plan, 1350, 1520, maximumStraight: 185) ||
                    !originClear(plan.Path[0]) || !hasOpportunities(plan)) continue;
                return (pins[0], pins[^1], plan, $"pilot-{seed:X8}-D");
            }
            return default;
        }

        static bool DistinctPins(int[] pins)
        {
            for (int i = 1; i < pins.Length; i++)
                for (int j = 0; j < i; j++)
                    if (pins[i] == pins[j]) return false;
            return true;
        }

        static bool UsefulTrial(RideNavigationPlan plan, float minimum = 700, float maximum = 1150, float maximumStraight = 130)
        {
            if (plan == null || plan.Length < minimum || plan.Length > maximum) return false;
            int left = 0, right = 0;
            float previous = 0;
            foreach (var decision in plan.Decisions)
            {
                if (decision.turn == 0) continue;
                if (decision.distance - previous > maximumStraight) return false;
                previous = decision.distance;
                if (decision.turn < 0) left++;
                else right++;
            }
            return left >= 3 && right >= 3 && left + right >= 8 && plan.Length - previous <= maximumStraight;
        }

        public RideNavigationPlan Plan(int origin, int destination)
        {
            if (origin < 0 || destination < 0 || origin == destination || origin >= stops.Length || destination >= stops.Length)
                return null;
            var from = stops[origin];
            var to = stops[destination];
            var plan = FindPlan(from.position, from.Candidates, to.position, to.Candidates);
            return IsSimple(plan) ? plan : null;
        }

        internal (RideNavigationPlan plan, int destination) NextLeg(Vector3 position, Vector3 forward, int preferredLane,
            IReadOnlyCollection<int> recentStops, System.Random random, Func<RideNavigationPlan, int> opportunities,
            Func<Vector3, bool> startClear = null)
        {
            EnsureLines();
            var sources = NearbyLanes(position, forward, preferredLane);
            if (sources.Length == 0) return default;
            var stopsInRange = new List<int>();
            for (int i = 0; i < stops.Length; i++)
            {
                float gap = (stops[i].position - position).sqrMagnitude;
                if (gap is >= 35 * 35 and <= 360 * 360) stopsInRange.Add(i);
            }
            var choices = new List<(RideNavigationPlan plan, int destination, float score)>();
            for (int i = 0; i < stopsInRange.Count; i++)
            {
                int j = random.Next(i, stopsInRange.Count);
                (stopsInRange[i], stopsInRange[j]) = (stopsInRange[j], stopsInRange[i]);
                int destination = stopsInRange[i];
                var stop = stops[destination];
                var plan = FindPlan(position, sources, stop.position, stop.Candidates);
                if (!IsSimple(plan) || plan.Length is < 95 or > 340 || plan.LongestStraight < 27 ||
                    startClear?.Invoke(plan.Path[0]) == false) continue;
                int turns = 0;
                foreach (var decision in plan.Decisions) if (decision.turn != 0) turns++;
                if (turns == 0) continue;
                float score = opportunities(plan) * 1.25f + Mathf.Min(turns, 4) * .5f + random.Next(0, 7) -
                    Mathf.Abs(plan.Length - 215) / 65f;
                foreach (int recent in recentStops)
                    if (recent == destination) { score -= 12; break; }
                choices.Add((plan, destination, score));
            }
            if (choices.Count == 0) return default;
            choices.Sort((a, b) => b.score.CompareTo(a.score));
            int shortlist = 1;
            while (shortlist < Math.Min(6, choices.Count) && choices[0].score - choices[shortlist].score <= 6)
                shortlist++;
            var choice = choices[random.Next(shortlist)];
            return (choice.plan, choice.destination);
        }

        int[] NearbyLanes(Vector3 position, Vector3 forward, int preferredLane)
        {
            var candidates = new List<(int lane, float score)>();
            for (int i = 0; i < lanes.Length; i++)
            {
                var line = lines[i];
                if (line.Points.Length < 2) continue;
                float at = line.Nearest(position, maxDistance: 6.5f);
                if (at < 0) continue;
                float gap = (line.At(at) - position).sqrMagnitude;
                float alignment = Vector3.Dot((line.At(at + 1) - line.At(at - 1)).normalized, forward);
                if (gap <= 42 && alignment > .55f)
                    candidates.Add((i, gap + (1 - alignment) * 6 - (i == preferredLane ? 5 : 0)));
            }
            candidates.Sort((a, b) => a.score.CompareTo(b.score));
            if (candidates.Count == 0) return Array.Empty<int>();
            // Preserve the approach direction. A nearby parallel lane is a fallback, not an opposing U-turn.
            int best = candidates[0].lane;
            int parallel = candidates.FindIndex(1, candidate => roads[candidate.lane] == roads[best] &&
                lanes[candidate.lane].junction == lanes[best].junction);
            return parallel < 0 ? new[] { best } : new[] { best, candidates[parallel].lane };
        }

        internal NavigationLine AlignedLane(Vector3 position, Vector3 forward)
        {
            EnsureLines();
            var candidates = NearbyLanes(position, forward, -1);
            return candidates.Length > 0 ? lines[candidates[0]] : null;
        }

        internal bool IsSimple(RideNavigationPlan plan)
        {
            if (plan == null) return false;
            EnsureLines();
            var traversedRoads = new HashSet<string>();
            var enteredJunctions = new HashSet<int>();
            for (int i = 0; i < plan.Lanes.Length; i++)
            {
                int lane = plan.Lanes[i];
                if (!traversedRoads.Add(roads[lane]) ||
                    i < plan.Lanes.Length - 1 && !enteredJunctions.Add(lanes[lane].junction)) return false;
            }
            return true;
        }

        public RideNavigationPlan PlanTrial(int[] pins, System.Random random, bool allowRevisit = false)
        {
            var origin = stops[pins[0]];
            var destination = stops[pins[^1]];
            var chain = new List<int>();
            var visited = new HashSet<int>();
            var lanesVisited = allowRevisit ? new HashSet<int>() : null;
            var penalties = new float[lanes.Length];
            for (int i = 0; i < penalties.Length; i++) penalties[i] = (float)random.NextDouble() * 9;
            for (int i = 1; i < pins.Length; i++)
            {
                var from = stops[pins[i - 1]];
                var to = stops[pins[i]];
                var sources = i == 1 ? from.Candidates : new[] { chain[^1] };
                var blocked = allowRevisit ? null : visited;
                var leg = FindPlan(from.position, sources, to.position, to.Candidates, blocked: blocked);
                if (leg == null || leg.Length < 115 || leg.Length > 440) return null;
                var varied = FindPlan(from.position, sources, to.position, to.Candidates, penalties, blocked, straightCost: 9);
                if (varied != null && varied.Length <= leg.Length + 50) leg = varied;
                if (i > 1) chain.RemoveAt(chain.Count - 1);
                chain.AddRange(leg.Lanes);
                for (int j = 0; j < leg.Lanes.Length - 1; j++)
                {
                    int lane = leg.Lanes[j];
                    if (allowRevisit)
                    {
                        if (lanesVisited.Add(lane)) penalties[lane] += 65;
                    }
                    else if (!visited.Add(lanes[lane].junction)) return null;
                }
            }
            if (allowRevisit && lanesVisited.Count < (chain.Count - 1) * .84f) return null;
            return BuildPlan(chain, origin.position, destination.position, destination.Candidates);
        }

        internal RideNavigationPlan Replan(RideNavigationDecision decision, int exit, Vector3 position, Vector3 forward,
            RideNavigationPlan destination, int resumeDecision = -1)
        {
            EnsureLines();
            var candidates = new HashSet<int>();
            if (decision != null)
                foreach (var lane in lanes)
                {
                    if (lane.junction != decision.junctionIndex) continue;
                    foreach (var turn in lane.turns)
                        if (turn.exit == exit) candidates.Add(turn.lane);
                }

            var nearby = new List<(int lane, float error)>();
            for (int i = 0; i < lanes.Length; i++)
            {
                if (candidates.Count > 0 && !candidates.Contains(i)) continue;
                var line = lines[i];
                float station = line.Nearest(position);
                float error = (line.At(station) - position).sqrMagnitude;
                var direction = line.At(station + 1) - line.At(station - 1);
                if (error < 25 && Vector3.Dot(direction.normalized, forward) > .25f)
                    nearby.Add((i, error));
            }
            nearby.Sort((a, b) => a.error.CompareTo(b.error));
            foreach (var lane in nearby)
            {
                if (resumeDecision >= 0)
                {
                    // Rejoin the remaining trial route beyond the missed junction.
                    for (int i = resumeDecision + 1; i < Math.Min(destination.Decisions.Length, resumeDecision + 5); i++)
                    {
                        int join = destination.Decisions[i].outgoingIndex;
                        int joinLane = destination.Lanes[join];
                        if (join == destination.Lanes.Length - 1) break;
                        var approach = FindPlan(position, new[] { lane.lane }, lines[joinLane].At(1), new[] { joinLane });
                        if (approach == null || approach.Length < 10 || approach.Length > 220) continue;
                        var chain = new List<int>(approach.Lanes);
                        for (int j = join + 1; j < destination.Lanes.Length; j++) chain.Add(destination.Lanes[j]);
                        var merged = BuildPlan(chain, position, destination.Destination, destination.DestinationLanes);
                        if (IsSimple(merged)) return merged;
                    }
                }
                var plan = FindPlan(position, new[] { lane.lane }, destination.Destination, destination.DestinationLanes);
                if (IsSimple(plan)) return plan;
            }
            return null;
        }

        internal NavigationLine GetLaneLine(int lane) { EnsureLines(); return lines[lane]; }

        RideNavigationPlan FindPlan(Vector3 origin, int[] sources, Vector3 destination, int[] destinations,
            float[] penalties = null, HashSet<int> blocked = null, float straightCost = 0)
        {
            EnsureLines();
            int count = lanes.Length;
            var previous = new int[count];
            var costs = new float[count];
            var pending = new SortedSet<(float cost, int lane)>();
            Array.Fill(previous, -1);
            Array.Fill(costs, float.PositiveInfinity);
            foreach (int i in sources)
            {
                float start = lines[i].Nearest(origin);
                float cost = lines[i].Length - start;
                if (Array.IndexOf(destinations, i) >= 0 && lines[i].Nearest(destination) < start)
                {
                    // The destination is behind us on this lane. Seed its outgoing turns,
                    // so the search can return from a legal circuit rather than backing up.
                    if (blocked == null || !blocked.Contains(lanes[i].junction))
                        foreach (var turn in lanes[i].turns) Queue(turn.lane, cost + TurnCost(turn), -i - 2);
                }
                else Queue(i, cost, -1);
            }

            float best = float.PositiveInfinity;
            int last = -1;
            while (pending.Count > 0)
            {
                var (cost, lane) = pending.Min;
                pending.Remove(pending.Min);
                if (cost != costs[lane]) continue;
                if (Array.IndexOf(destinations, lane) >= 0)
                {
                    float end = lines[lane].Nearest(destination);
                    float total = cost - lines[lane].Length + end;
                    if (total >= .5f && total < best) { best = total; last = lane; }
                }
                if (blocked == null || !blocked.Contains(lanes[lane].junction))
                    foreach (var turn in lanes[lane].turns) Queue(turn.lane, cost + TurnCost(turn), lane);
                // A cheaper station at any destination can only occur on its final lane.
                if (cost > best + longestLane) break;
            }
            if (last < 0) return null;
            var chain = new List<int>();
            int link = last;
            for (; link >= 0; link = previous[link]) chain.Add(link);
            if (link < -1) chain.Add(-link - 2);
            chain.Reverse();
            return BuildPlan(chain, origin, destination, destinations);

            float TurnCost(Turn turn)
                => turn.length + lines[turn.lane].Length + (penalties?[turn.lane] ?? 0) + (turn.direction == 0 ? straightCost : 0);

            void Queue(int lane, float cost, int parent)
            {
                if (cost >= costs[lane]) return;
                costs[lane] = cost;
                previous[lane] = parent;
                pending.Add((cost, lane));
            }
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
            if (lines != null) return;
            lines = Array.ConvertAll(lanes, lane => new NavigationLine(lane.path));
            roads = new string[lanes.Length];
            foreach (var lane in lanes)
                foreach (var turn in lane.turns)
                {
                    turn.length = NavigationLine.LengthOf(turn.path);
                    roads[turn.lane] = junctions[lane.junction].exits[turn.exit].road;
                }
            for (int i = 0; i < roads.Length; i++) roads[i] ??= $"lane-{i}";
            foreach (var line in lines) longestLane = Mathf.Max(longestLane, line.Length);
        }

        RideNavigationPlan BuildPlan(List<int> chain, Vector3 origin, Vector3 destination, int[] destinations = null)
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
                        junctionIndex = lanes[lane].junction, outgoingLane = nextLane, outgoingIndex = i + 1,
                        outgoingStart = travelled + connector.Length,
                        expectedExit = turn.exit, turn = turn.direction, exits = exits
                    });
                }
                travelled += connector.Append(path, 0, connector.Length);
            }
            return path.Count < 2 ? null : new RideNavigationPlan(path.ToArray(), decisions.ToArray(), chain.ToArray(),
                destination, destinations ?? new[] { chain[^1] });
        }
    }

    public sealed class RideNavigationPlan
    {
        internal NavigationLine Line { get; }
        public Vector3[] Path => Line.Points;
        public RideNavigationDecision[] Decisions { get; }
        public float Length => Line.Length;
        internal float LongestStraight
        {
            get
            {
                float last = 0, longest = 0;
                foreach (var decision in Decisions)
                {
                    longest = Mathf.Max(longest, decision.distance - last);
                    last = decision.distance;
                }
                return Mathf.Max(longest, Length - last);
            }
        }
        internal int[] Lanes { get; }
        internal int[] DestinationLanes { get; }
        internal Vector3 Destination { get; }

        public float FindDirectedStation(Vector3 point, Vector3 approach, float radius)
        {
            float station = Line.Nearest(point, maxDistance: radius);
            if (station < 0) return -1;
            var heading = (Line.At(station + 1.5f) - Line.At(station - 1.5f)).normalized;
            return Vector3.Dot(heading, approach) >= .9f ? station : -1;
        }

        internal RideNavigationPlan(Vector3[] path, RideNavigationDecision[] decisions, int[] lanes,
            Vector3 destination, int[] destinationLanes)
        {
            Line = new NavigationLine(path);
            Decisions = decisions;
            Lanes = lanes;
            Destination = destination;
            DestinationLanes = destinationLanes;
        }
    }

    sealed class NavigationLine
    {
        public Vector3[] Points { get; }
        readonly float[] distances;
        readonly Bounds bounds;
        public float Length => distances[^1];
        internal float StationAt(int index) => distances[index];

        public NavigationLine(Vector3[] points)
        {
            Points = points;
            distances = new float[points.Length];
            var lineBounds = new Bounds(points.Length > 0 ? points[0] : Vector3.zero, Vector3.zero);
            for (int i = 1; i < points.Length; i++)
            {
                distances[i] = distances[i - 1] + Vector3.Distance(points[i - 1], points[i]);
                lineBounds.Encapsulate(points[i]);
            }
            bounds = lineBounds;
        }

        public static float LengthOf(Vector3[] points)
        {
            float distance = 0;
            for (int i = 1; i < points.Length; i++) distance += Vector3.Distance(points[i - 1], points[i]);
            return distance;
        }

        public float Nearest(Vector3 position, float start = 0, float end = float.PositiveInfinity,
            float maxDistance = float.PositiveInfinity)
        {
            bool limited = !float.IsPositiveInfinity(maxDistance);
            float best = maxDistance * maxDistance, progress = limited ? -1 : start;
            if (limited && bounds.SqrDistance(position) > best) return -1;
            for (int i = 1; i < Points.Length; i++)
            {
                if (distances[i] < start) continue;
                if (distances[i - 1] > end) break;
                var a = Points[i - 1];
                var b = Points[i];
                if (limited && (position.x < Mathf.Min(a.x, b.x) - maxDistance || position.x > Mathf.Max(a.x, b.x) + maxDistance ||
                    position.z < Mathf.Min(a.z, b.z) - maxDistance || position.z > Mathf.Max(a.z, b.z) + maxDistance)) continue;
                var line = b - a;
                if (line.sqrMagnitude < .000001f) continue;
                float t = Mathf.Clamp(Vector3.Dot(position - a, line) / line.sqrMagnitude,
                    Mathf.InverseLerp(distances[i - 1], distances[i], start),
                    Mathf.InverseLerp(distances[i - 1], distances[i], end));
                float error = (position - a - t * line).sqrMagnitude;
                if (error > best || error == best && progress >= 0) continue;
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
