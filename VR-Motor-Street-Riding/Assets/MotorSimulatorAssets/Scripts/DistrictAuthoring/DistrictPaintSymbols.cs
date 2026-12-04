using System.Collections.Generic;
using UnityEngine;

namespace AIT.Riding.Authoring
{
    static class DistrictPaintSymbols
    {
        // Stroke coordinates in a 12 x 12 square. Drawn as road stencils and stretched along the lane.
        static readonly int[][] Slow =
        {
            new[] { 2, 11, 2, 1 }, new[] { 1, 9, 0, 6 }, new[] { 3, 9, 4, 7 },
            new[] { 5, 11, 10, 11, 10, 8, 5, 8, 5, 11 }, new[] { 5, 9, 10, 9 },
            new[] { 4, 7, 11, 7, 11, 5, 4, 5, 4, 7 }, new[] { 6, 7, 6, 5 }, new[] { 9, 7, 9, 5 },
            new[] { 4, 4, 10, 4, 8, 2, 4, 1 }, new[] { 5, 4, 7, 2, 11, 1 }
        };
        static readonly int[][] Stop =
        {
            new[] { 4, 11, 2, 7, 0, 5 }, new[] { 2, 7, 2, 1 },
            new[] { 7, 12, 8, 11 }, new[] { 4, 10, 11, 10 },
            new[] { 5, 9, 10, 9, 10, 7, 5, 7, 5, 9 },
            new[] { 4, 5, 4, 6, 11, 6, 11, 5 }, new[] { 5, 4, 10, 4 },
            new[] { 8, 4, 8, 1, 6, 1 }
        };

        // Traced from Taipei City Traffic Engineering Office standard drawing S174-2,
        // which follows Article 174-2 of the Road Traffic Signs, Markings and Signals Regulations.
        // Coordinates are metres across and forward of the centre of the unscaled stencil.
        const float ScooterWidth = .80f;
        const float ScooterLength = 2.5f;
        static readonly Vector2[][] ScooterContours =
        {
            // Helmet crown
            new Vector2[]
            {
                new(.158f, 1.071f), new(.158f, 1.11f), new(.096f, 1.126f), new(.032f, 1.134f),
                new(-.033f, 1.134f), new(-.097f, 1.126f), new(-.161f, 1.11f), new(-.161f, 1.071f),
                new(-.2f, 1.071f), new(-.185f, 1.129f), new(-.154f, 1.178f), new(-.111f, 1.216f),
                new(-.059f, 1.241f), new(0, 1.25f), new(.059f, 1.241f), new(.111f, 1.216f),
                new(.154f, 1.178f), new(.184f, 1.129f), new(.198f, 1.071f),
            },
            // Helmet chin
            new Vector2[]
            {
                new(.198f, 1.05f), new(.188f, .987f), new(.16f, .933f), new(.117f, .89f),
                new(.063f, .862f), new(0, .852f), new(-.064f, .862f), new(-.119f, .89f),
                new(-.162f, .933f), new(-.19f, .987f), new(-.2f, 1.05f), new(-.161f, 1.05f),
                new(-.161f, 1.01f), new(-.097f, .994f), new(-.033f, .987f), new(.032f, .987f),
                new(.096f, .994f), new(.158f, 1.01f), new(.158f, 1.05f),
            },
            // Torso and handlebars
            new Vector2[]
            {
                new(-.121f, .22f), new(-.2f, .849f), new(-.121f, .831f), new(-.041f, .821f),
                new(.04f, .821f), new(.12f, .831f), new(.198f, .852f), new(.119f, .22f),
                new(.198f, .199f), new(.352f, .199f), new(.376f, .195f), new(.394f, .177f),
                new(.398f, .153f), new(.398f, .118f), new(.394f, .094f), new(.376f, .077f),
                new(.352f, .069f), new(.142f, .069f), new(.118f, .09f), new(.091f, .107f),
                new(.062f, .119f), new(.032f, .127f), new(0, .129f), new(-.032f, .127f),
                new(-.063f, .119f), new(-.092f, .107f), new(-.119f, .09f), new(-.144f, .069f),
                new(-.354f, .069f), new(-.378f, .077f), new(-.394f, .094f), new(-.401f, .118f),
                new(-.401f, .153f), new(-.394f, .177f), new(-.378f, .195f), new(-.354f, .202f),
                new(-.2f, .199f),
            },
            // Left arm
            new Vector2[]
            {
                new(-.231f, .849f), new(-.2f, .651f), new(-.301f, .53f), new(-.2f, .22f),
                new(-.282f, .22f), new(-.401f, .53f),
            },
            // Right arm
            new Vector2[]
            {
                new(.28f, .22f), new(.198f, .22f), new(.298f, .53f), new(.198f, .651f),
                new(.228f, .849f), new(.398f, .53f),
            },
            // Headlight
            new Vector2[]
            {
                new(-.151f, -.071f), new(-.144f, -.023f), new(-.122f, .018f), new(-.09f, .051f),
                new(-.048f, .073f), new(0, .08f), new(.047f, .073f), new(.088f, .051f),
                new(.12f, .018f), new(.141f, -.023f), new(.149f, -.071f), new(.141f, -.118f),
                new(.12f, -.159f), new(.088f, -.191f), new(.047f, -.212f), new(0, -.22f),
                new(-.048f, -.212f), new(-.09f, -.191f), new(-.122f, -.159f), new(-.144f, -.118f),
            },
            // Left leg
            new Vector2[]
            {
                new(-.2f, -.066f), new(-.198f, -.104f), new(-.188f, -.14f), new(-.172f, -.174f),
                new(-.149f, -.204f), new(-.121f, -.229f), new(-.24f, -.539f), new(-.144f, -.8f),
                new(-.144f, -.949f), new(-.228f, -.949f), new(-.401f, -.539f),
            },
            // Right leg
            new Vector2[]
            {
                new(.198f, -.066f), new(.398f, -.539f), new(.226f, -.949f), new(.142f, -.949f),
                new(.142f, -.8f), new(.24f, -.539f), new(.119f, -.229f), new(.147f, -.204f),
                new(.17f, -.174f), new(.186f, -.14f), new(.196f, -.104f),
            },
            // Front tire
            new Vector2[]
            {
                new(.054f, -1.25f), new(-.056f, -1.25f), new(-.065f, -1.247f), new(-.072f, -1.24f),
                new(-.077f, -1.229f), new(-.077f, -.39f), new(-.072f, -.38f), new(-.065f, -.372f),
                new(-.056f, -.369f), new(.054f, -.369f), new(.064f, -.372f), new(.072f, -.38f),
                new(.075f, -.39f), new(.075f, -1.229f), new(.072f, -1.24f), new(.064f, -1.247f),
            },
        };
        static readonly RoadSurfaceMesh ScooterStencil = BuildScooterStencil();

        internal static void Bar(RoadSurfaceMesh surface, Vector2 a, Vector2 b, float width)
        {
            var d = b - a;
            var n = new Vector2(d.y, -d.x).normalized * (width / 2);
            DistrictPavement.Strip(surface, a - n, a + n, b + n, b - n, .023f);
        }

        internal static void Draw(RoadSurfaceMesh surface, DistrictMarkKind kind, DistrictPaintGeometry.Placement p, float length)
        {
            if (kind is DistrictMarkKind.Slow or DistrictMarkKind.Stop)
            {
                foreach (var stroke in kind == DistrictMarkKind.Slow ? Slow : Stop)
                for (int i = 2; i < stroke.Length; i += 2)
                    Bar(surface, Letter(stroke[i - 2], stroke[i - 1]), Letter(stroke[i], stroke[i + 1]), p.width * .065f);
                return;
            }

            float shaft = Mathf.Min(p.width * .13f, length * .16f);
            Bar(surface, p.At(0, -.5f * length), p.At(0, -.1f * length), shaft);
            if (kind is DistrictMarkKind.Straight or DistrictMarkKind.StraightLeft or DistrictMarkKind.StraightRight)
            {
                var tip = p.At(0, .48f * length);
                Bar(surface, p.At(0, -.1f * length), tip - p.forward * (shaft * 1.95f), shaft);
                ArrowHead(surface, tip, p.forward, shaft);
            }
            if (kind is DistrictMarkKind.Left or DistrictMarkKind.StraightLeft) Turn(-1);
            if (kind is DistrictMarkKind.Right or DistrictMarkKind.StraightRight) Turn(1);

            Vector2 Letter(int x, int y) => p.At((x - 5.5f) * p.width / 12, (y - 6.5f) * length / 12);

            void Turn(int side)
            {
                var start = p.At(0, -.13f * length);
                var tip = p.At(side * .48f * p.width, .16f * length);
                var end = tip - p.across * side * shaft * 1.25f;
                var previous = start;
                for (int i = 1; i <= 9; i++)
                {
                    var point = DistrictCurve.Cubic(start, start + p.forward * length * .23f,
                        end - p.across * side * p.width * .18f, end, i / 9f);
                    Bar(surface, previous, point, shaft);
                    previous = point;
                }
                ArrowHead(surface, tip, p.across * side, shaft);
            }
        }

        static void ArrowHead(RoadSurfaceMesh surface, Vector2 tip, Vector2 direction, float width)
        {
            var end = tip - direction * width * 2.1f;
            var side = new Vector2(direction.y, -direction.x) * width * 1.3f;
            surface.Polygon(new List<Vector3> { World(tip), World(end + side), World(end - side) }, .5f);
        }

        internal static void Scooter(RoadSurfaceMesh surface, DistrictPaintGeometry.Placement p, float station,
            float clearWidth, float clearLength)
        {
            float scale = Mathf.Clamp01(Mathf.Min((clearWidth - .10f) / ScooterWidth, (clearLength - .10f) / ScooterLength));
            if (scale <= 0) return;

            int first = surface.vertices.Count;
            foreach (var vertex in ScooterStencil.vertices)
            {
                var point = p.At(vertex.x * scale, station + vertex.z * scale);
                surface.vertices.Add(World(point));
                surface.uv.Add(point * .5f);
            }
            foreach (int index in ScooterStencil.triangles) surface.triangles.Add(first + index);
        }

        static RoadSurfaceMesh BuildScooterStencil()
        {
            var mesh = new RoadSurfaceMesh();
            foreach (var contour in ScooterContours)
            {
                var polygon = new List<Vector3>(contour.Length);
                foreach (var point in contour) polygon.Add(World(point));
                mesh.Polygon(polygon, .5f);
            }
            return mesh;
        }

        static Vector3 World(Vector2 p) => DistrictGeometry.World(p, .023f);
    }
}
