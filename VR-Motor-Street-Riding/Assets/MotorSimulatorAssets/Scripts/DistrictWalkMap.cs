using System;
using System.Collections.Generic;
using UnityEngine;

namespace AIT.Riding
{
    [PreferBinarySerialization]
    public sealed class DistrictWalkMap : ScriptableObject
    {
        public const float CellSize = .25f;
        public const float Radius = .325f;
        public const byte Roadside = 64, Sidewalk = 128;
        public const string BakedAsset = "Assets/MotorSimulatorAssets/DistrictRideGenerated/Walk Surface.asset";
        [Serializable]
        public sealed class ParkingCheck
        {
            public string id, walking;
            public string[] overlaps, lanes;
            public Vector3[] path;
        }

        [Serializable]
        public sealed class Crossing
        {
            public string junction, approach, mark;
            public Vector3 entry, exit;
        }

        public Vector2 origin;
        public int width, depth;
        public byte[] cells;
        public long sourceWriteUtcTicks;
        public ParkingCheck[] parkingChecks = Array.Empty<ParkingCheck>();
        public Crossing[] crossings = Array.Empty<Crossing>();
        Dictionary<int, List<int>> crossingStarts;
        Crossing[] indexedCrossings;

        public Vector2Int Cell(Vector3 p) => new(
            Mathf.FloorToInt((p.x - origin.x) / CellSize), Mathf.FloorToInt((p.z - origin.y) / CellSize));

        public byte Surface(int x, int z) => x >= 0 && x < width && z >= 0 && z < depth ? cells[z * width + x] : (byte)0;
        public byte Surface(Vector3 p)
        {
            var c = Cell(p);
            return Surface(c.x, c.y);
        }

        public Vector3 Point(int x, int z) => new(origin.x + (x + .5f) * CellSize,
            Height(Surface(x, z)), origin.y + (z + .5f) * CellSize);

        public static float Height(byte cell) => Mathf.Max(0, (cell & 63) - 1) * .01f;

        public bool CanWalk(Vector3 from, Vector3 to, bool keepPreference = false)
        {
            int count = Mathf.Max(1, Mathf.CeilToInt(Vector3.Distance(from, to) / (CellSize * .45f)));
            var last = Cell(from);
            byte kind = (byte)(Surface(from) & 192);
            for (int i = 0; i <= count; i++)
            {
                var cell = Cell(Vector3.Lerp(from, to, i / (float)count));
                byte surface = Surface(cell.x, cell.y);
                if (surface == 0 || keepPreference && (surface & 192) != kind) return false;
                if (cell.x != last.x && cell.y != last.y &&
                    (Surface(last.x, cell.y) == 0 || Surface(cell.x, last.y) == 0)) return false;
                last = cell;
            }
            return true;
        }

        public bool Nearest(Vector3 position, float range, out Vector3 point, byte preferred = 0)
        {
            point = default;
            var centre = Cell(position);
            int radius = Mathf.CeilToInt(range / CellSize);
            float best = float.PositiveInfinity;
            for (int z = centre.y - radius; z <= centre.y + radius; z++)
                for (int x = centre.x - radius; x <= centre.x + radius; x++)
                {
                    byte surface = Surface(x, z);
                    if (surface == 0) continue;
                    var candidate = Point(x, z);
                    float distance = (candidate - position).sqrMagnitude;
                    if (distance > range * range) continue;
                    float score = distance + (preferred != 0 && (surface & 192) != preferred ? 4 : 0);
                    if (score >= best) continue;
                    point = candidate;
                    best = score;
                }
            return float.IsFinite(best);
        }

        int Index(Vector3 p)
        {
            var cell = Cell(p);
            return cell.y * width + cell.x;
        }

        IReadOnlyList<int> Links(int cell)
        {
            if (indexedCrossings != crossings)
            {
                indexedCrossings = crossings;
                crossingStarts = new Dictionary<int, List<int>>();
                for (int i = 0; i < crossings.Length; i++)
                {
                    int start = Index(crossings[i].entry);
                    if (!crossingStarts.TryGetValue(start, out var links)) crossingStarts.Add(start, links = new());
                    links.Add(i);
                }
            }
            return crossingStarts != null && crossingStarts.TryGetValue(cell, out var found) ? found : Array.Empty<int>();
        }

        public int CrossingBetween(Vector3 from, Vector3 to)
        {
            int finish = Index(to);
            foreach (int link in Links(Index(from)))
                if (Index(crossings[link].exit) == finish) return link;
            return -1;
        }

        public Vector3[] Route(Vector3 from, Vector3 to, int searchLimit = 70000, Func<Vector3, bool> clear = null,
            bool allowCrossings = true)
        {
            var b = Cell(to);
            if (Surface(b.x, b.y) == 0) return null;
            int goal = b.y * width + b.x;
            return Search(from, searchLimit, index => index == goal, Estimate, clear, null, allowCrossings);

            float Estimate(int x, int z)
            {
                int dx = Mathf.Abs(b.x - x), dz = Mathf.Abs(b.y - z);
                return Mathf.Max(dx, dz) + .414214f * Mathf.Min(dx, dz);
            }
        }

        internal Vector3[] Refuge(Vector3 from, Func<Vector3, bool> suitable, Func<Vector3, Vector3, bool> canStep, int searchLimit = 540)
            => Search(from, searchLimit, index => suitable(Point(index % width, index / width)), (_, _) => 0,
                null, canStep, false);

        Vector3[] Search(Vector3 from, int searchLimit, Func<int, bool> atGoal, Func<int, int, float> estimate,
            Func<Vector3, bool> clear, Func<Vector3, Vector3, bool> canStep, bool allowCrossings)
        {
            var a = Cell(from);
            if (Surface(a.x, a.y) == 0) return null;
            int start = a.y * width + a.x;
            var nodes = new Dictionary<int, (float cost, int previous)> { [start] = (0, -1) };
            var open = new SortedSet<(float priority, int index, float cost)> { (estimate(a.x, a.y), start, 0) };
            while (open.Count > 0 && searchLimit > 0)
            {
                var current = open.Min;
                open.Remove(current);
                if (current.cost != nodes[current.index].cost) continue;
                searchLimit--;
                if (atGoal(current.index))
                {
                    var path = new List<Vector3>();
                    for (int n = current.index; n >= 0; n = nodes[n].previous) path.Add(Point(n % width, n / width));
                    path.Reverse();
                    if (canStep != null) path[0] = from;
                    return clear == null && canStep == null ? Simplify(path) : path.ToArray();
                }
                int x = current.index % width, z = current.index / width;
                if (allowCrossings && clear == null && crossings.Length != 0)
                    foreach (int link in Links(current.index))
                    {
                        var crossing = crossings[link];
                        var exit = Cell(crossing.exit);
                        float cost = Vector3.Distance(crossing.entry, crossing.exit) / CellSize;
                        Add(exit.x, exit.y, current, cost + 14);
                    }
                for (int dz = -1; dz <= 1; dz++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        if (dx == 0 && dz == 0) continue;
                        int nx = x + dx, nz = z + dz;
                        byte surface = Surface(nx, nz);
                        if (surface == 0) continue;
                        bool diagonal = dx != 0 && dz != 0;
                        if (diagonal && (Surface(nx, z) == 0 || Surface(x, nz) == 0)) continue;
                        if (clear != null && (!clear(Point(nx, nz)) || diagonal &&
                            (!clear(Point(nx, z)) || !clear(Point(x, nz))))) continue;
                        if (canStep != null && !canStep(current.index == start ? from : Point(x, z), Point(nx, nz)))
                            continue;
                        float weight = (surface & 192) switch { Sidewalk => 1, Roadside => 1.10f, _ => 1.70f };
                        Add(nx, nz, current, weight * (diagonal ? 1.414214f : 1));
                    }
            }
            return null;

            void Add(int x, int z, (float priority, int index, float cost) current, float cost)
            {
                int index = z * width + x;
                float price = current.cost + cost;
                if (nodes.TryGetValue(index, out var known) && price >= known.cost) return;
                nodes[index] = (price, current.index);
                open.Add((price + estimate(x, z), index, price));
            }
        }

        Vector3[] Simplify(List<Vector3> path)
        {
            var result = new List<Vector3> { path[0] };
            for (int from = 0; from < path.Count - 1;)
            {
                int to = from + 1;
                int limit = Mathf.Min(path.Count - 1, from + 12);
                if (CrossingBetween(path[from], path[to]) < 0)
                    while (to < limit && CrossingBetween(path[to], path[to + 1]) < 0 &&
                        CanWalk(path[from], path[to + 1], true)) to++;
                result.Add(path[to]);
                from = to;
            }
            return result.ToArray();
        }
    }
}
