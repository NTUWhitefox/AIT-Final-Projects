using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.Rendering;

namespace AIT.Riding.Authoring
{
    public class RoadSurfaceMesh
    {
        public readonly List<Vector3> vertices = new List<Vector3>();
        public readonly List<int> triangles = new List<int>();
        public readonly List<Vector2> uv = new List<Vector2>();
        internal bool smoothLighting;
        public void Polygon(List<Vector3> polygon, float uvScale)
        {
            if (polygon.Count < 3) return;
            var remaining = Enumerable.Range(0, polygon.Count).ToList();
            // Remove redundant collinear points before ear clipping.
            for (int i = remaining.Count - 1; i >= 0 && remaining.Count > 3; i--)
            {
                var a = polygon[remaining[(i + remaining.Count - 1) % remaining.Count]];
                var b = polygon[remaining[i]]; var c = polygon[remaining[(i + 1) % remaining.Count]];
                if (Vector3.Cross(b - a, c - b).sqrMagnitude < .00000001f) remaining.RemoveAt(i);
            }
            int first = vertices.Count; vertices.AddRange(polygon); uv.AddRange(polygon.Select(p => new Vector2(p.x, p.z) * uvScale));
            double area = 0; for (int i = 0; i < polygon.Count; i++) { var a = polygon[i]; var b = polygon[(i + 1) % polygon.Count]; area += (double)a.x * b.z - (double)b.x * a.z; }
            if (Math.Abs(area) < .00001)
            {
                // Vertical curb/wall quads have zero projected area.
                for (int i = 1; i < polygon.Count - 1; i++) triangles.AddRange(new[] { first, first + i, first + i + 1 });
                return;
            }
            if (area > 0) remaining.Reverse();
            int guard = 0;
            while (remaining.Count > 2 && guard++ < polygon.Count * polygon.Count)
            {
                bool cut = false;
                for (int i = 0; i < remaining.Count; i++)
                {
                    int a = remaining[(i + remaining.Count - 1) % remaining.Count], b = remaining[i], c = remaining[(i + 1) % remaining.Count];
                    if (Cross(polygon[b] - polygon[a], polygon[c] - polygon[b]) >= -.000001f) continue;
                    bool occupied = remaining.Any(k => k != a && k != b && k != c && InTriangle(polygon[k], polygon[a], polygon[b], polygon[c]));
                    if (occupied) continue;
                    triangles.AddRange(new[] { first + a, first + b, first + c }); remaining.RemoveAt(i); cut = true; break;
                }
                if (!cut) throw new Exception("Road polygon could not be triangulated: " + string.Join(" / ", polygon.Select(p => p.ToString("F4"))));
            }
        }
        static float Cross(Vector3 a, Vector3 b) => a.x * b.z - a.z * b.x;
        static bool InTriangle(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
            => Cross(b - a, p - a) < -.000001f && Cross(c - b, p - b) < -.000001f && Cross(a - c, p - c) < -.000001f;
        public Mesh Mesh(string name)
        {
            var mesh = new Mesh { name = name, indexFormat = IndexFormat.UInt32 };
            mesh.SetVertices(vertices); mesh.SetTriangles(triangles, 0); mesh.SetUVs(0, uv);
            if (smoothLighting) mesh.SetNormals(NormalsByPosition());
            else mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }

        List<Vector3> NormalsByPosition()
        {
            // Strip triangles have independent vertex indices but should light as one sloped surface.
            var shared = new Dictionary<Vector3, Vector3>();
            for (int i = 0; i < triangles.Count; i += 3)
            {
                var a = vertices[triangles[i]];
                var b = vertices[triangles[i + 1]];
                var c = vertices[triangles[i + 2]];
                var normal = Vector3.Cross(b - a, c - a);
                Add(a, normal);
                Add(b, normal);
                Add(c, normal);
            }
            return vertices.Select(point => shared.TryGetValue(point, out var normal) ? normal.normalized : Vector3.up).ToList();

            void Add(Vector3 point, Vector3 normal)
            {
                shared.TryGetValue(point, out var sum);
                shared[point] = sum + normal;
            }
        }
    }
}
