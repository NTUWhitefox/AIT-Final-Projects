using System;
using System.Collections.Generic;
using System.Linq;
using AIT.Riding;
using UnityEditor;
using UnityEngine;

public sealed partial class NavigationDistrictBuilder
{
    [Serializable] sealed class PlanPoint
    {
        public float x, north;
        public Vector3 Position => World(x, north);
    }

    [Serializable] sealed class WestCorner
    {
        public PlanPoint[] outline;
    }

    readonly Dictionary<string, Material> surfaceMaterials = new Dictionary<string, Material>();

    Transform BuildWestCorner(Transform parent, WestCorner spec, Building adjacent, List<CityRoadArea> occupied,
        List<CityRoadArea> buildings)
    {
        var footprint = spec.outline.Select(point => point.Position).ToArray();
        var plot = Area(footprint);
        if (occupied.Any(other => Overlaps(plot, other)))
            throw new InvalidOperationException("The west corner shell intersects asphalt or a pedestrian buffer.");
        occupied.Add(plot);
        buildings.Add(plot);

        CreateSurfaceMaterial("CornerWall", new Color32(230, 219, 204, 255));
        CreateSurfaceMaterial("CornerTrim", new Color32(207, 201, 186, 255));
        CreateSurfaceMaterial("CornerFrame", new Color32(58, 66, 67, 255));
        CreateSurfaceMaterial("CornerGlass", new Color32(120, 149, 151, 255));
        CreateSurfaceMaterial("CornerAwning", new Color32(81, 148, 140, 255));

        var ground = footprint.Select(p => p + Vector3.up * Curb).ToArray();
        const float shellHeight = 9.24f;
        BlockVolume(ground.ToArray(), shellHeight, "CornerWall");
        for (int i = 0; i < ground.Length; i++)
        {
            var a = ground[i];
            var b = ground[(i + 1) % ground.Length];
            FacadeStrip(a, b, 0, Vector3.Distance(a, b), 9.24f, 9.71f, -.16f, .025f, "CornerTrim");
        }

        void Frontage(Vector3 a, Vector3 b)
        {
            float length = Vector3.Distance(a, b);
            float usable = length - 1.4f;
            int bays = Mathf.Max(1, Mathf.RoundToInt(usable / 2.7f));
            for (int i = 0; i < bays; i++)
            {
                float start = .7f + usable * i / bays;
                float end = start + usable / bays - .33f;
                float middle = (start + end) * .5f;
                var awning = FacadeStrip(a, b, start, end, 2.73f, 2.91f, .03f, .58f, "CornerAwning");
                var extension = Area(awning.Select(p => new Vector3(p.x, 0, p.z)).ToArray());
                if (occupied.Any(other => Overlaps(extension, other)))
                    throw new InvalidOperationException("A corner awning overhangs a road, shoulder or other structure.");
                occupied.Add(extension);
                FacadeStrip(a, b, start, end, .13f, 2.73f, .01f, .06f, "CornerFrame");
                FacadeStrip(a, b, start + .08f, middle - .045f, .29f, 2.58f, .061f, .087f, "CornerGlass");
                FacadeStrip(a, b, middle + .045f, end - .08f, .29f, 2.58f, .061f, .087f, "CornerGlass");
                foreach (float floor in new[] { 3f, 6f })
                {
                    FacadeStrip(a, b, start + .14f, end - .14f, floor + .93f, floor + 2.25f, .01f, .045f, "CornerFrame");
                    FacadeStrip(a, b, start + .20f, end - .20f, floor + 1, floor + 2.18f, .046f, .064f, "CornerGlass");
                    FacadeStrip(a, b, middle - .025f, middle + .025f, floor + 1, floor + 2.18f, .065f, .089f, "CornerFrame");
                    FacadeStrip(a, b, start + .10f, end - .10f, floor + .84f, floor + .93f, .013f, .21f, "CornerTrim");
                }
            }
        }
        Frontage(ground[1], ground[2]);
        Frontage(ground[4], ground[0]);
        FacadeStrip(ground[0], ground[1], .45f, 1.62f, .05f, 2.12f, .015f, .075f, "CornerFrame");

        var collision = new GridRoadGeometry.Surface();
        var roof = ground.Select(p => p + Vector3.up * shellHeight).ToArray();
        collision.Polygon(roof.ToList(), 1);
        for (int i = 0; i < ground.Length; i++)
        {
            int j = (i + 1) % ground.Length;
            collision.Polygon(new List<Vector3> { ground[j], ground[i], roof[i], roof[j] }, 1);
        }
        var corner = new GameObject("West corner shophouse");
        corner.transform.SetParent(parent, false);
        corner.AddComponent<MeshCollider>().sharedMesh = SaveSurface("CornerCollision", collision);

        // Keep a normal Kobo row beside the new polygon shell.
        var rotation = Quaternion.LookRotation(Vector3.back);
        var bounds = adjacent.bounds;
        var front = new Vector3(footprint[2].x + .09f + bounds.extents.x + .025f, Curb, World(0, 10.38f).z);
        var origin = front - rotation * new Vector3(bounds.center.x, 0, bounds.max.z);
        var adjacentPlot = BuildingFootprint(bounds, origin, rotation, .025f);
        if (occupied.Any(other => Overlaps(adjacentPlot, other)))
            throw new InvalidOperationException("The adjacent west corner apartment does not fit.");
        occupied.Add(adjacentPlot);
        buildings.Add(adjacentPlot);
        var apartment = (GameObject)PrefabUtility.InstantiatePrefab(adjacent.prefab, parent);
        apartment.transform.SetPositionAndRotation(origin, rotation);
        return apartment.transform;
    }

    void CreateSurfaceMaterial(string name, Color color)
    {
        var material = new Material(Shader.Find("Universal Render Pipeline/Lit")) { name = name };
        material.SetColor("_BaseColor", color);
        material.SetFloat("_Smoothness", .12f);
        surfaceMaterials.Add(name, Save(material, Root + "/" + name + ".mat"));
    }

    Vector3[] FacadeStrip(Vector3 a, Vector3 b, float start, float end, float bottom, float top,
        float inner, float outer, string material)
    {
        var tangent = (b - a).normalized;
        var outside = Vector3.Cross(Vector3.up, tangent);
        var p = a + tangent * start + Vector3.up * bottom;
        var q = a + tangent * end + Vector3.up * bottom;
        var corners = new[] { p + outside * inner, p + outside * outer, q + outside * outer, q + outside * inner };
        BlockVolume(corners.ToArray(), top - bottom, material, material);
        Polygon(material, corners.Select(point => point - Vector3.up * .001f).ToArray());
        // The underside faces down. Surface.Polygon orients horizontal faces upward.
        var surface = surfaces[material];
        int last = surface.triangles.Count - 1;
        for (int i = last; i >= last - 3; i -= 3)
            (surface.triangles[i], surface.triangles[i - 1]) = (surface.triangles[i - 1], surface.triangles[i]);
        return corners;
    }
}
