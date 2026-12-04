using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace AIT.Riding.Authoring
{
    public static class DistrictPavement
    {
        static readonly float[] Sides = { -1, 1 };

        public readonly struct Layer
        {
            public readonly string name;
            public readonly RoadSurfaceMesh surface;
            public readonly Color color;

            public Layer(string name, RoadSurfaceMesh surface, Color color)
            {
                this.name = name;
                this.surface = surface;
                this.color = color;
            }

            public Material CreateMaterial(Shader shader)
            {
                var material = new Material(shader) { name = name, color = color };
                material.SetFloat("_Smoothness", .05f);
                return material;
            }
        }

        public static List<Layer> Build(DistrictGeometry layout, Action<Vector2[]> addArea = null,
            Action<Vector2, Vector2> addBoundary = null)
        {
            var layers = new List<Layer>();
            var asphalt = new RoadSurfaceMesh();
            var gutter = new RoadSurfaceMesh();
            var white = new RoadSurfaceMesh();
            var yellow = new RoadSurfaceMesh();
            var red = new RoadSurfaceMesh();
            var paint = new[] { white, yellow, red };
            foreach (var road in layout.roads)
            {
                var sections = road.sections;
                for (int i = 1; i < sections.Length; i++)
                {
                    var a = sections[i - 1]; var b = sections[i];
                    var leftA = a.At(-a.width / 2); var leftB = b.At(-b.width / 2);
                    var rightA = a.At(a.width / 2); var rightB = b.At(b.width / 2);
                    AddAsphalt(leftA, rightA, rightB, leftB);
                    foreach (float side in Sides)
                    {
                        var edgeA = a.At(a.width / 2 * side); var edgeB = b.At(b.width / 2 * side);
                        addBoundary?.Invoke(edgeA, edgeB);
                        Strip(gutter, edgeA, edgeB, b.At((b.width / 2 + .45f) * side), a.At((a.width / 2 + .45f) * side), .010f);
                    }
                }
                DistrictPaintGeometry.PaintRoad(road, paint);
            }
            foreach (var junction in layout.junctions) AddAsphalt(junction.boundary);
            var roadById = layout.roads.ToDictionary(road => road.street.id);
            foreach (var corner in layout.corners)
            {
                DressEdge(corner.edge);
                DistrictPaintGeometry.PaintEdge(corner.edge, paint,
                    DistrictPaintGeometry.EdgeStyle(roadById[corner.first], corner.node, left: true),
                    DistrictPaintGeometry.EdgeStyle(roadById[corner.second], corner.node, left: false), false);
            }
            foreach (var end in layout.ends)
            {
                if (end.Rounded) AddAsphalt(end.edge);
                DressEdge(end.edge, flatEnd: !end.Rounded);
                DistrictPaintGeometry.PaintEdge(end.edge, paint,
                    DistrictPaintGeometry.EdgeStyle(roadById[end.street.id], end.node, left: true),
                    DistrictPaintGeometry.EdgeStyle(roadById[end.street.id], end.node, left: false), !end.Rounded);
            }
            AddLayer("Asphalt", asphalt, new Color(.20f, .23f, .25f));
            AddLayer("Drainage", gutter, new Color(.53f, .54f, .51f));
            AddLayer("Lane edge", white, new Color(.92f, .91f, .84f));
            AddLayer("Centre line", yellow, new Color(.89f, .71f, .18f));
            AddLayer("Alley red line", red, new Color(.76f, .24f, .22f));
            var ground = new RoadSurfaceMesh();
            if (layout.roads.Count == 0) return layers;
            var limits = layout.roads.SelectMany(road => road.sections).Select(section => section.point).ToArray();
            float xMin = limits.Min(p => p.x) - 22, xMax = limits.Max(p => p.x) + 22;
            float zMin = limits.Min(p => p.y) - 22, zMax = limits.Max(p => p.y) + 22;
            Strip(ground, new(xMin, zMin), new(xMax, zMin), new(xMax, zMax), new(xMin, zMax), -.015f);
            AddLayer("Ground", ground, new Color(.40f, .43f, .40f));

            return layers;

            void DressEdge(Vector2[] edge, bool flatEnd = false)
            {
                for (int i = 1; i < edge.Length; i++)
                {
                    var a = edge[i - 1];
                    var b = edge[i];
                    addBoundary?.Invoke(a, b);
                    var gutterA = Outward(edge, i - 1, .45f);
                    var gutterB = Outward(edge, i, .45f);
                    var along = flatEnd ? (b - a).normalized : Vector2.zero;
                    Strip(gutter, a - along * .45f, b + along * .45f, b + gutterB + along * .45f,
                        a + gutterA - along * .45f, .010f);
                }
            }

            void AddAsphalt(params Vector2[] polygon)
            {
                asphalt.Polygon(polygon.Select(p => World(p, .008f)).ToList(), .125f);
                addArea?.Invoke(polygon);
            }

            void AddLayer(string label, RoadSurfaceMesh surface, Color color)
            {
                if (surface.triangles.Count > 0) layers.Add(new Layer(label, surface, color));
            }
        }

        static Vector2 Outward(Vector2[] points, int i, float width)
        {
            var before = (points[i] - points[Mathf.Max(0, i - 1)]).normalized;
            var after = (points[Mathf.Min(points.Length - 1, i + 1)] - points[i]).normalized;
            var direction = (before + after).normalized;
            return new Vector2(direction.y, -direction.x) * width;
        }

        static Vector3 World(Vector2 point, float height = 0) => DistrictGeometry.World(point, height);
        internal static void Strip(RoadSurfaceMesh surface, Vector2 a, Vector2 b, Vector2 c, Vector2 d, float height)
        {
            // A narrow decorative strip can fold where an irregular edge turns sharply.
            // Keep the two faces local rather than treating the quad as a road polygon.
            Triangle(a, b, c);
            Triangle(a, c, d);

            void Triangle(Vector2 p, Vector2 q, Vector2 r)
            {
                if (Mathf.Abs((q.x - p.x) * (r.y - p.y) - (q.y - p.y) * (r.x - p.x)) < .000001f) return;
                surface.Polygon(new List<Vector3> { World(p, height), World(q, height), World(r, height) }, .5f);
            }
        }

    }
}
