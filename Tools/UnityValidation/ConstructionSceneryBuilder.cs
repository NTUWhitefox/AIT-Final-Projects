using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

public static class ConstructionSceneryBuilder
{
    const string Output = "Assets/MotorSimulatorAssets/Models/ConstructionSite";
    const string Plants = "Assets/MotorSimulatorAssets/Models/DistrictPlants";
    const float HalfPanel = 1.25f;
    enum Finish { Green, Teal, Pale, Wire, Concrete, Charcoal, Ochre, Soil, LightSoil, DarkSoil, Pipe, PipeRim, Wood,
        Bark, FoliageDark, Foliage, FoliageLight, Olive, Bud, Terracotta, PlanterStone }
    static readonly Color32[] Palette =
    {
        new(56, 105, 92, 255), new(57, 114, 112, 255), new(212, 217, 209, 255), new(172, 186, 184, 255),
        new(128, 126, 115, 255), new(55, 55, 50, 255), new(191, 155, 73, 255),
        new(137, 104, 72, 255), new(157, 122, 85, 255), new(113, 83, 59, 255),
        new(103, 128, 135, 255), new(153, 170, 171, 255), new(128, 104, 77, 255),
        new(102, 87, 69, 255), new(65, 96, 67, 255), new(85, 123, 78, 255), new(111, 146, 90, 255),
        new(137, 149, 89, 255), new(193, 137, 142, 255), new(165, 112, 88, 255), new(177, 174, 159, 255)
    };
    static readonly Dictionary<Finish, Material> materials = new();

    public static void Build()
    {
        Directory.CreateDirectory(Output);
        AssetDatabase.Refresh();
        materials.Clear();
        Fence("FenceMeshSkirt", Finish.Green, 1.96f, .68f);
        Fence("FenceWhiteMesh", Finish.Pale, 2.13f, 0);
        Fence("FenceSolid", Finish.Green, 2.19f, 0, solid: true);
        SoilPile();
        PipeStack();
        AssetDatabase.SaveAssets();
    }

    public static void BuildPlants()
    {
        Directory.CreateDirectory(Plants);
        AssetDatabase.Refresh();
        materials.Clear();
        Tree("TreeRain", 6.5f, 2.8f, Finish.Foliage, 72);
        Tree("TreeColumn", 5.8f, 1.12f, Finish.FoliageDark, 34);
        Tree("TreeAutumn", 4.1f, 1.45f, Finish.Olive, 25);
        Pots();
        AssetDatabase.SaveAssets();
    }

    static void Tree(string name, float height, float spread, Finish leaves, int seed)
    {
        var model = new Model();
        var random = new System.Random(seed);
        var trunk = new Vector3(.16f, height * .54f, -.12f);
        Tube(model, Vector3.zero, trunk, height * .032f, height * .013f, Finish.Bark);
        for (int i = 0; i < 5; i++)
        {
            float angle = (i + .24f) * Mathf.PI * .4f;
            var radial = new Vector3(Mathf.Cos(angle), 0, Mathf.Sin(angle));
            var branch = radial * (spread * (.39f + .12f * (float)random.NextDouble())) +
                Vector3.up * (height * (.65f + .13f * (float)random.NextDouble()));
            Tube(model, trunk * (.77f + i * .043f), branch, height * .013f, .028f, Finish.Bark);
            Crown(model, branch + Vector3.up * (height * .078f),
                new Vector3(spread * .64f, height * .174f, spread * .61f), leaves, random);
        }
        Crown(model, new Vector3(-.10f, height * .84f, .12f),
            new Vector3(spread * .59f, height * .16f, spread * .57f), Finish.FoliageLight, random);
        SavePrefab(name, model, Plants);
    }

    static void Pots()
    {
        var clay = new Model();
        Tube(clay, Vector3.zero, Vector3.up * .47f, .24f, .34f, Finish.Terracotta);
        Tube(clay, Vector3.up * .41f, Vector3.up * .50f, .35f, .35f, Finish.Terracotta);
        Tube(clay, Vector3.up * .499f, Vector3.up * .505f, .30f, .30f, Finish.DarkSoil);
        var random = new System.Random(62);
        for (int i = 0; i < 9; i++)
        {
            float angle = i * 2.4f;
            var radial = new Vector3(Mathf.Cos(angle), 0, Mathf.Sin(angle));
            var crown = radial * (.25f + (float)random.NextDouble() * .25f) + Vector3.up * (.80f + .33f * (float)random.NextDouble());
            Tube(clay, Vector3.up * .49f, crown, .016f, .009f, Finish.FoliageDark);
            Crown(clay, crown, new Vector3(.21f, .31f, .16f), i % 3 == 0 ? Finish.FoliageLight : Finish.Foliage, random);
        }
        SavePrefab("PlanterBroad", clay, Plants);

        var flowers = new Model();
        Tube(flowers, Vector3.zero, Vector3.up * .40f, .30f, .40f, Finish.PlanterStone);
        Crown(flowers, new Vector3(0, .61f, 0), new Vector3(.52f, .36f, .48f), Finish.Foliage, random);
        for (int i = 0; i < 12; i++)
        {
            float angle = i * 2.4f;
            float radius = .14f + .24f * (float)random.NextDouble();
            Crown(flowers, new Vector3(Mathf.Sin(angle) * radius, .79f + .16f * (1 - radius / .4f), Mathf.Cos(angle) * radius),
                new Vector3(.10f, .075f, .095f), Finish.Bud, random);
        }
        SavePrefab("PlanterFlowers", flowers, Plants);

        Bedding("PlanterTrough", 1.85f, .56f, .45f);
        Bedding("PocketPlanting", 3.60f, 2.15f, .24f);
    }

    static void Bedding(string name, float width, float depth, float height)
    {
        var model = new Model();
        model.Box(Finish.PlanterStone, new Vector3(0, height * .5f, 0), new Vector3(width, height, depth));
        model.Box(Finish.DarkSoil, new Vector3(0, height - .003f, 0), new Vector3(width - .14f, .018f, depth - .14f));
        var random = new System.Random(93);
        int rows = depth > 1 ? 3 : 1;
        int columns = Mathf.FloorToInt(width / .48f);
        for (int r = 0; r < rows; r++)
        for (int i = 0; i < columns; i++)
        {
            var p = new Vector3(((i + .5f) / columns - .5f) * (width - .16f), height + .15f,
                ((r + .5f) / rows - .5f) * (depth - .28f));
            Crown(model, p, new Vector3(.29f, .22f + .08f * (float)random.NextDouble(), (depth - .1f) / (rows * 1.6f)),
                (i + r) % 3 == 0 ? Finish.FoliageLight : Finish.Foliage, random);
        }
        SavePrefab(name, model, Plants);
    }

    static void Tube(Model model, Vector3 a, Vector3 b, float lower, float upper, Finish material)
    {
        var axis = (b - a).normalized;
        var right = Vector3.Cross(axis, Mathf.Abs(axis.y) > .95f ? Vector3.forward : Vector3.up).normalized;
        var front = Vector3.Cross(axis, right);
        for (int i = 0; i < 9; i++)
        {
            var first = Ring(i); var next = Ring(i + 1);
            model.Quad(material, a + first * lower, a + next * lower, b + next * upper, b + first * upper);
            model.Triangle(material, b, b + first * upper, b + next * upper);
        }
        Vector3 Ring(int step)
        {
            float angle = step * 2 * Mathf.PI / 9;
            return Mathf.Cos(angle) * right + Mathf.Sin(angle) * front;
        }
    }

    static void Crown(Model model, Vector3 center, Vector3 radius, Finish material, System.Random random)
    {
        const int sides = 8;
        var rings = new[] { new Vector3[sides], new Vector3[sides], new Vector3[sides] };
        for (int level = 0; level < rings.Length; level++)
        for (int i = 0; i < sides; i++)
        {
            float angle = (i + level * .5f) * Mathf.PI * 2 / sides;
            float width = (level == 1 ? 1 : .74f) * (.84f + .26f * (float)random.NextDouble());
            rings[level][i] = center + Vector3.Scale(radius,
                new Vector3(Mathf.Cos(angle) * width, (level - 1) * .60f, Mathf.Sin(angle) * width));
        }
        for (int i = 0; i < sides; i++)
        {
            int next = (i + 1) % sides;
            Facet(rings[0][i], rings[0][next], center - Vector3.up * radius.y, material);
            for (int level = 0; level < 2; level++)
            {
                var tint = material is Finish.Foliage or Finish.FoliageDark && (i + level) % 4 == 0 ? Finish.FoliageLight : material;
                Facet(rings[level][i], rings[level + 1][i], rings[level][next], tint);
                Facet(rings[level][next], rings[level + 1][i], rings[level + 1][next], material);
            }
            Facet(rings[2][i], center + Vector3.up * radius.y, rings[2][next], material);
        }
        void Facet(Vector3 a, Vector3 b, Vector3 c, Finish tint)
        {
            if (Vector3.Dot(Vector3.Cross(b - a, c - a), (a + b + c) / 3 - center) < 0) (b, c) = (c, b);
            model.Triangle(tint, a, b, c);
        }
    }

    static void Fence(string name, Finish frame, float height, float skirt, bool solid = false)
    {
        var mesh = new Model();
        const float post = HalfPanel - .105f, bottom = .15f, rail = .036f;
        float top = height - .09f;
        const float inside = post - .034f;
        foreach (float side in new[] { -1f, 1f })
        {
            mesh.Box(Finish.Concrete, new(side * post, .075f, 0), new(.21f, .15f, .58f));
            mesh.Box(frame, new(side * post, height / 2, 0), new(.067f, height, .061f));
        }
        mesh.Box(frame, new(0, bottom, 0), new(post * 2, rail, .041f));
        mesh.Box(frame, new(0, top, 0), new(post * 2, rail, .041f));
        if (solid)
        {
            const int ribs = 19;
            float pitch = 2 * inside / ribs;
            for (int i = 0; i < ribs; i++)
            {
                float x = -inside + pitch * i;
                Fold(x, .002f, x + pitch * .20f, .020f, Finish.Teal);
                Fold(x + pitch * .20f, .020f, x + pitch * .75f, .020f, Finish.Green);
                Fold(x + pitch * .75f, .020f, x + pitch, .002f, Finish.Green);
            }
            mesh.Box(Finish.Charcoal, new(0, .32f, .024f), new(2 * inside, .13f, .018f));
            for (int i = 0; i < 8; i++)
            {
                float x = -inside + (i + .5f) * 2 * inside / 8;
                mesh.Quad(Finish.Ochre, new(x - .11f, .255f, .035f), new(x - .01f, .255f, .035f),
                    new(x + .055f, .385f, .035f), new(x - .045f, .385f, .035f));
            }
            void Fold(float left, float near, float right, float far, Finish tint) =>
                mesh.Quad(tint, new(left, bottom, near), new(right, bottom, far), new(right, top, far), new(left, top, near), twoSided: true);
        }
        else
        {
            float start = bottom + skirt;
            if (skirt > 0)
            {
                mesh.Box(Finish.Teal, new(0, bottom + skirt / 2, 0), new(2 * inside, skirt, .022f));
                mesh.Box(Finish.Green, new(0, bottom + .12f, .014f), new(2 * inside, .21f, .01f));
                mesh.Box(frame, new(0, start, 0), new(post * 2, rail, .041f));
            }
            // Two-sided strips keep the see-through lattice inexpensive at street-view distances.
            const int columns = 20;
            const float halfWire = .006f;
            var wire = frame == Finish.Pale ? Finish.Pale : Finish.Wire;
            for (int i = 1; i < columns; i++)
            {
                float x = Mathf.Lerp(-inside, inside, (float)i / columns);
                mesh.Quad(wire, new(x - halfWire, start, 0), new(x + halfWire, start, 0),
                    new(x + halfWire, top, 0), new(x - halfWire, top, 0), twoSided: true);
            }
            int rows = Mathf.RoundToInt((top - start) / .12f);
            for (int i = 1; i < rows; i++)
            {
                float y = Mathf.Lerp(start, top, (float)i / rows);
                mesh.Quad(wire, new(-inside, y - halfWire, .001f), new(inside, y - halfWire, .001f),
                    new(inside, y + halfWire, .001f), new(-inside, y + halfWire, .001f), twoSided: true);
            }
        }
        SavePrefab(name, mesh);
    }

    static void SoilPile()
    {
        var mesh = new Model();
        float[] outline = { .98f, .89f, 1f, .87f, .96f, 1f, .88f, .80f, .99f, .92f, .90f, .95f };
        var baseRing = new Vector3[outline.Length];
        var slope = new Vector3[outline.Length];
        for (int i = 0; i < outline.Length; i++)
        {
            float a = 2 * Mathf.PI * i / outline.Length;
            var ray = new Vector3(Mathf.Cos(a) * 1.77f, 0, Mathf.Sin(a) * 1.23f) * outline[i];
            baseRing[i] = ray;
            slope[i] = ray * (.52f + .07f * (i % 3)) + new Vector3(-.22f, .31f + .09f * (i % 4), .15f);
        }
        var peak = new Vector3(-.37f, 1.02f, .16f);
        for (int i = 0; i < outline.Length; i++)
        {
            int next = (i + 1) % outline.Length;
            mesh.Triangle(i % 3 == 0 ? Finish.DarkSoil : Finish.Soil, baseRing[i], slope[i], baseRing[next]);
            mesh.Triangle(i % 4 == 0 ? Finish.LightSoil : Finish.Soil, slope[i], slope[next], baseRing[next]);
            mesh.Triangle(i % 3 == 1 ? Finish.LightSoil : Finish.Soil, slope[i], peak, slope[next]);
        }
        SavePrefab("ExcavatedSoil", mesh);
    }

    static void PipeStack()
    {
        var mesh = new Model();
        foreach (float z in new[] { -.88f, .91f })
            mesh.Box(Finish.Wood, new(0, .045f, z), new(1.63f, .09f, .16f));
        for (int i = 0; i < 3; i++) Pipe(new((i - 1) * .482f, .329f, .045f * (i % 2)));
        for (int i = 0; i < 2; i++) Pipe(new((i - .5f) * .482f, .746f, -.08f * (i + 1)));
        SavePrefab("StackedDrainPipes", mesh);

        void Pipe(Vector3 centre)
        {
            const int segments = 14;
            const float outside = .238f, mouth = .207f, end = 1.33f, sleeve = 1.18f;
            for (int i = 0; i < segments; i++)
            {
                float a = 2 * Mathf.PI * i / segments, b = 2 * Mathf.PI * (i + 1) / segments;
                Vector3 P(float theta, float radius, float z) =>
                    centre + new Vector3(Mathf.Cos(theta) * radius, Mathf.Sin(theta) * radius, z);
                mesh.Quad(Finish.Pipe, P(a, outside, -end), P(b, outside, -end), P(b, outside, sleeve), P(a, outside, sleeve));
                mesh.Quad(Finish.PipeRim, P(a, outside, sleeve), P(b, outside, sleeve), P(b, outside, end), P(a, outside, end));
                mesh.Quad(Finish.PipeRim, P(a, outside, end), P(b, outside, end), P(b, mouth, end), P(a, mouth, end));
                mesh.Quad(Finish.Charcoal, P(b, mouth, -end), P(a, mouth, -end), P(a, mouth, end), P(b, mouth, end));
                mesh.Quad(Finish.PipeRim, P(b, outside, -end), P(a, outside, -end), P(a, mouth, -end), P(b, mouth, -end));
            }
        }
    }

    sealed class Model
    {
        readonly List<Vector3> vertices = new();
        readonly SortedDictionary<Finish, List<int>> faces = new();
        internal IEnumerable<Finish> Finishes => faces.Keys;
        List<int> Faces(Finish material)
        {
            if (!faces.TryGetValue(material, out var list)) faces.Add(material, list = new List<int>());
            return list;
        }
        internal void Triangle(Finish material, Vector3 a, Vector3 b, Vector3 c)
        {
            int i = vertices.Count;
            vertices.AddRange(new[] { a, b, c });
            Faces(material).AddRange(new[] { i, i + 1, i + 2 });
        }
        internal void Quad(Finish material, Vector3 a, Vector3 b, Vector3 c, Vector3 d, bool twoSided = false)
        {
            int i = vertices.Count;
            vertices.AddRange(new[] { a, b, c, d });
            Faces(material).AddRange(new[] { i, i + 1, i + 2, i, i + 2, i + 3 });
            if (twoSided) Quad(material, d, c, b, a);
        }
        internal void Box(Finish material, Vector3 centre, Vector3 size)
        {
            var min = centre - size / 2;
            var max = centre + size / 2;
            Vector3 V(int x, int y, int z) => new(x == 0 ? min.x : max.x, y == 0 ? min.y : max.y, z == 0 ? min.z : max.z);
            Quad(material, V(0, 0, 1), V(1, 0, 1), V(1, 1, 1), V(0, 1, 1));
            Quad(material, V(1, 0, 0), V(0, 0, 0), V(0, 1, 0), V(1, 1, 0));
            Quad(material, V(0, 0, 0), V(0, 0, 1), V(0, 1, 1), V(0, 1, 0));
            Quad(material, V(1, 0, 1), V(1, 0, 0), V(1, 1, 0), V(1, 1, 1));
            Quad(material, V(0, 1, 1), V(1, 1, 1), V(1, 1, 0), V(0, 1, 0));
            Quad(material, V(0, 0, 0), V(1, 0, 0), V(1, 0, 1), V(0, 0, 1));
        }
        internal Mesh ToMesh(string name)
        {
            var mesh = new Mesh { name = name };
            mesh.SetVertices(vertices);
            mesh.subMeshCount = faces.Count;
            int slot = 0;
            foreach (var stream in faces.Values) mesh.SetTriangles(stream, slot++, false);
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }
    }

    static void SavePrefab(string name, Model model, string output = Output)
    {
        var root = new GameObject(name);
        try
        {
            var geometry = Save(model.ToMesh(name), name + ".asset", output);
            root.AddComponent<MeshFilter>().sharedMesh = geometry;
            root.AddComponent<MeshRenderer>().sharedMaterials = model.Finishes.Select(finish => MaterialFor(finish, output)).ToArray();
            if (!PrefabUtility.SaveAsPrefabAsset(root, $"{output}/{name}.prefab"))
                throw new InvalidOperationException("Could not save " + name);
            Debug.Log($"{name}: {geometry.bounds.size}, {geometry.triangles.Length / 3} triangles.");
        }
        finally { Object.DestroyImmediate(root); }
    }

    static Material MaterialFor(Finish finish, string output)
    {
        if (materials.TryGetValue(finish, out var existing)) return existing;
        string name = (output == Plants ? "Plant " : "Site ") + finish;
        var material = new Material(Shader.Find("Universal Render Pipeline/Lit")) { name = name, color = Palette[(int)finish] };
        material.SetFloat("_Smoothness", finish is Finish.Pipe or Finish.PipeRim ? .19f : .07f);
        return materials[finish] = Save(material, name + ".mat", output);
    }

    static T Save<T>(T asset, string file, string output) where T : Object
    {
        string path = $"{output}/{file}";
        var existing = AssetDatabase.LoadAssetAtPath<T>(path);
        if (!existing)
        {
            AssetDatabase.CreateAsset(asset, path);
            return asset;
        }
        EditorUtility.CopySerialized(asset, existing);
        Object.DestroyImmediate(asset);
        EditorUtility.SetDirty(existing);
        return existing;
    }
}
