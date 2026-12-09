using System;
using System.Collections.Generic;
using System.Linq;
using AIT.Riding;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

internal sealed class DistrictTrafficLamps
{
    const string Output = "Assets/MotorSimulatorAssets/DistrictRideGenerated";
    const string Folder = Output + "/Indicator Lenses";
    enum Cut { Whole, ScooterTail, SedanFront, SedanRear, SuvFront, SuvRear }

    readonly Material amber, litAmber;
    readonly Dictionary<(Mesh, int), (Mesh rest, Mesh mainLens, Mesh left, Mesh right)> assembled = new();

    internal DistrictTrafficLamps()
    {
        if (!AssetDatabase.IsValidFolder(Folder))
            AssetDatabase.CreateFolder(Output, "Indicator Lenses");
        amber = Finish("Traffic Amber", new Color(.63f, .34f, .09f), Color.black);
        litAmber = Finish("Traffic Amber Lit", new Color(1, .64f, .19f), new Color(2.7f, 1.03f, .11f));
    }

    internal void Install(CityTrafficVehicle vehicle, string modelName, bool scooter)
    {
        var parts = vehicle.GetComponentsInChildren<MeshRenderer>();
        var head = parts.Single(part => part.name == (scooter ? "Body_Amber" : "Coachwork"));
        var tail = parts.Single(part => part.name == (scooter ? "Body_BrakeLight" : "BrakeLight"));
        bool suv = modelName == "SUV";
        InstallPair(vehicle.transform, head, scooter ? "Amber" : "Headlamp", modelName, "Front",
            scooter ? Cut.Whole : suv ? Cut.SuvFront : Cut.SedanFront);
        InstallPair(vehicle.transform, tail, "Brake", modelName, "Rear",
            scooter ? Cut.ScooterTail : suv ? Cut.SuvRear : Cut.SedanRear);
        vehicle.litIndicatorMaterial = litAmber;
    }

    void InstallPair(Transform vehicle, MeshRenderer source, string materialName, string model, string end, Cut cut)
    {
        int submesh = Array.FindIndex(source.sharedMaterials, material => material && material.name == materialName);
        var filter = source.GetComponent<MeshFilter>();
        if (!filter || !filter.sharedMesh || submesh < 0)
            throw new InvalidOperationException($"No {end} lamp geometry for {model}.");

        var original = filter.sharedMesh;
        if (!assembled.TryGetValue((original, submesh), out var parts))
        {
            string prefix = model + " " + end;
            var (baseLens, left, right) = Split(original, submesh, vehicle.worldToLocalMatrix * source.localToWorldMatrix, cut);
            if (left == null || right == null)
                throw new InvalidOperationException($"Could not split the existing {end} lamps on {model}.");
            if (original.subMeshCount > 1)
            {
                var body = Object.Instantiate(original);
                body.SetTriangles(Array.Empty<int>(), submesh);
                parts.rest = Save(body, prefix + " Body");
                if (baseLens) parts.mainLens = Save(baseLens, prefix + " Main lens");
            }
            else if (baseLens)
                parts.rest = Save(baseLens, prefix + " Main lens");
            parts.left = Save(left, prefix + " Left indicators");
            parts.right = Save(right, prefix + " Right indicators");
            assembled.Add((original, submesh), parts);
        }

        var main = source.sharedMaterials[submesh];
        filter.sharedMesh = parts.rest;
        if (original.subMeshCount > 1)
            CreateLens(source, parts.mainLens, main, source.name + " Lens");
        else if (!parts.rest)
            source.enabled = false;
        CreateLens(source, parts.left, amber, $"TurnSignal Left {end}");
        CreateLens(source, parts.right, amber, $"TurnSignal Right {end}");
    }

    static void CreateLens(MeshRenderer source, Mesh mesh, Material material, string name)
    {
        if (!mesh) return;
        var part = new GameObject(name, typeof(MeshFilter), typeof(MeshRenderer));
        part.transform.SetParent(source.transform, false);
        part.GetComponent<MeshFilter>().sharedMesh = mesh;
        part.GetComponent<MeshRenderer>().sharedMaterial = material;
    }

    static Material Finish(string name, Color colour, Color emission)
    {
        string path = $"{Output}/{name}.mat";
        var material = AssetDatabase.LoadAssetAtPath<Material>(path);
        if (!material)
        {
            material = new Material(Shader.Find("Universal Render Pipeline/Lit")) { name = name };
            AssetDatabase.CreateAsset(material, path);
        }
        material.color = colour;
        material.SetFloat("_Cull", (float)CullMode.Back);
        material.SetFloat("_Smoothness", .44f);
        material.EnableKeyword("_EMISSION");
        material.SetColor("_EmissionColor", emission);
        EditorUtility.SetDirty(material);
        return material;
    }

    static (Mesh rest, Mesh left, Mesh right) Split(Mesh mesh, int submesh, Matrix4x4 toVehicle, Cut cut)
    {
        Vector3[] vertices = mesh.vertices, normals = mesh.normals;
        Vector3[] coordinates = vertices.Select(vertex => toVehicle.MultiplyPoint3x4(vertex)).ToArray();
        int[] indices = mesh.GetTriangles(submesh);
        var rest = new LensMesh();
        var left = new LensMesh();
        var right = new LensMesh();
        var triangle = new LensVertex[3];
        for (int side = -1; side <= 1; side += 2)
        {
            // The cluster on this side determines the split, including all scooter shell variants.
            var bounds = new Bounds();
            bool hasBounds = false;
            foreach (int index in indices)
            {
                Vector3 p = coordinates[index];
                if (p.x * side <= .002f) continue;
                if (hasBounds) bounds.Encapsulate(p);
                else { bounds = new Bounds(p, Vector3.zero); hasBounds = true; }
            }

            LensMesh indicator = side < 0 ? left : right;
            for (int i = 0; i < indices.Length; i += 3)
            {
                for (int j = 0; j < 3; j++)
                {
                    int index = indices[i + j];
                    triangle[j] = new LensVertex(vertices[index], normals[index], coordinates[index]);
                }
                var onSide = Clip(triangle, p => side * p.x);
                indicator.Add(Clip(onSide, LensDistance));
                if (cut != Cut.Whole)
                    rest.Add(Clip(onSide, p => -LensDistance(p)));
            }

            float LensDistance(Vector3 p)
            {
                float x = Mathf.InverseLerp(side * (side < 0 ? bounds.max.x : bounds.min.x),
                    side * (side < 0 ? bounds.min.x : bounds.max.x), side * p.x);
                float y = Mathf.InverseLerp(bounds.min.y, bounds.max.y, p.y);
                return cut switch
                {
                    Cut.Whole => 1,
                    Cut.ScooterTail => x - .65f + .10f * (y - .5f),
                    Cut.SedanFront => x - .69f - .12f * (y - .5f),
                    Cut.SedanRear => .30f - y + .15f * (x - .5f),
                    Cut.SuvFront => .35f - y + .23f * (x - .5f),
                    _ => y - .69f + .13f * (x - .5f)
                };
            }
        }
        return (rest.Build(), left.Build(), right.Build());
    }

    static List<LensVertex> Clip(IReadOnlyList<LensVertex> vertices, Func<Vector3, float> distance)
    {
        var clipped = new List<LensVertex>(5);
        if (vertices.Count == 0) return clipped;
        var previous = vertices[vertices.Count - 1];
        float from = distance(previous.vehiclePoint);
        foreach (var vertex in vertices)
        {
            float to = distance(vertex.vehiclePoint);
            if ((to >= 0) != (from >= 0)) clipped.Add(LensVertex.Lerp(previous, vertex, from / (from - to)));
            if (to >= 0) clipped.Add(vertex);
            previous = vertex;
            from = to;
        }
        return clipped;
    }

    readonly struct LensVertex
    {
        public readonly Vector3 point, normal, vehiclePoint;
        public LensVertex(Vector3 point, Vector3 normal, Vector3 vehiclePoint)
        { this.point = point; this.normal = normal; this.vehiclePoint = vehiclePoint; }

        public static LensVertex Lerp(LensVertex from, LensVertex to, float t) => new(
            Vector3.Lerp(from.point, to.point, t), Vector3.Lerp(from.normal, to.normal, t).normalized,
            Vector3.Lerp(from.vehiclePoint, to.vehiclePoint, t));
    }

    sealed class LensMesh
    {
        readonly List<Vector3> vertices = new(), normals = new();
        readonly List<int> triangles = new();

        public void Add(List<LensVertex> polygon)
        {
            if (polygon.Count < 3) return;
            int first = vertices.Count;
            foreach (var vertex in polygon)
            {
                vertices.Add(vertex.point);
                normals.Add(vertex.normal);
            }
            for (int i = 1; i < polygon.Count - 1; i++)
            {
                triangles.Add(first);
                triangles.Add(first + i);
                triangles.Add(first + i + 1);
            }
        }

        public Mesh Build()
        {
            if (triangles.Count == 0) return null;
            var mesh = new Mesh();
            mesh.SetVertices(vertices);
            mesh.SetNormals(normals);
            mesh.SetTriangles(triangles, 0);
            return mesh;
        }
    }

    static Mesh Save(Mesh mesh, string name)
    {
        mesh.name = name;
        string path = $"{Folder}/{name}.asset";
        var saved = AssetDatabase.LoadAssetAtPath<Mesh>(path);
        if (!saved)
        {
            AssetDatabase.CreateAsset(mesh, path);
            return mesh;
        }
        EditorUtility.CopySerialized(mesh, saved);
        Object.DestroyImmediate(mesh);
        return saved;
    }
}
