using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AIT.Riding.Editor;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

public static class ParkedVehicleBuilder
{
    const string Output = "Assets/MotorSimulatorAssets/Models/ParkedVehicles";
    const string Reference = "Assets/MotorSimulatorAssets/BuildingComparisonLocal/TrafficPreview/Models/";
    enum Finish { Paint, Cargo, Glass, Tyre, Trim, Metal, Lens, Tail, Amber, Seat }
    static readonly string[] Colour = { "", "", "#364B59", "#25272A", "#373E40", "#889496", "#E9E5D1", "#A84F45", "#C8954F", "#524C45" };
    static readonly Dictionary<Finish, Material> common = new();

    public static void Build()
    {
        Directory.CreateDirectory(Output);
        AssetDatabase.Refresh();
        common.Clear();
        ExistingCar("Sedan", "Blue", "#556D90");
        ExistingCar("SUV", "White", "#E6DBCA");
        Hatchback();
        Truck();
        Minibus();
        Bicycle();
        BuildExtras();
        AssetDatabase.SaveAssets();
    }

    public static void BuildExtras()
    {
        common.Clear();
        ExistingCar("CommuterScooter", "Paint", "#B7B8AA", "ParkedScooter");
        Van();
        Pickup();
        AssetDatabase.SaveAssets();
    }

    static void ExistingCar(string original, string skin, string colour, string assetName = null)
    {
        var source = AssetDatabase.LoadAssetAtPath<GameObject>(Reference + original + ".fbx");
        if (!source) throw new InvalidOperationException("Missing existing vehicle: " + original);
        var instance = Object.Instantiate(source, Vector3.zero, Quaternion.identity);
        var meshes = new List<Mesh>();
        try
        {
            var parts = new SortedDictionary<Finish, List<CombineInstance>>();
            foreach (var renderer in instance.GetComponentsInChildren<MeshRenderer>())
            {
                var mesh = renderer.GetComponent<MeshFilter>().sharedMesh;
                var materials = renderer.sharedMaterials;
                for (int i = 0; i < mesh.subMeshCount; i++)
                {
                    string key = materials[i].name.Split('.')[0];
                    if (assetName == "ParkedScooter") key = key.Split('_').Last();
                    Finish finish = key == skin ? Finish.Paint : key switch
                    {
                        "Windows" => Finish.Glass, "Grey" => Finish.Metal, "Headlights" => Finish.Lens,
                        "TailLights" or "BrakeLight" => Finish.Tail, "Amber" => Finish.Amber, "Seat" => Finish.Seat,
                        "Metal" or "Hub" or "Rim" => Finish.Metal, "Headlamp" => Finish.Lens,
                        "Trim" or "Dash" or "Grip" => Finish.Trim, _ => Finish.Tyre
                    };
                    if (!parts.TryGetValue(finish, out var group)) parts.Add(finish, group = new List<CombineInstance>());
                    group.Add(new CombineInstance { mesh = mesh, subMeshIndex = i, transform = renderer.localToWorldMatrix });
                }
            }
            var sections = new List<CombineInstance>();
            foreach (var group in parts.Values)
            {
                var mesh = new Mesh { indexFormat = IndexFormat.UInt32 };
                meshes.Add(mesh);
                mesh.CombineMeshes(group.ToArray(), true, true);
                sections.Add(new CombineInstance { mesh = mesh, transform = Matrix4x4.identity });
            }
            var result = new Mesh { indexFormat = IndexFormat.UInt32 };
            result.CombineMeshes(sections.ToArray(), false, false);
            result.RecalculateBounds();
            if (!parts.ContainsKey(Finish.Paint)) throw new InvalidOperationException("No body paint on " + original);
            SaveVehicle(assetName ?? "Parked" + original, result, parts.Keys, colour);
        }
        finally
        {
            foreach (var mesh in meshes) Object.DestroyImmediate(mesh);
            Object.DestroyImmediate(instance);
        }
    }

    static void Hatchback()
    {
        var car = new Body();
        car.Loft(Finish.Paint, new(-2.04f, .75f, .42f, .74f), new(-1.89f, .865f, .34f, .91f),
            new(-1.30f, .89f, .34f, .91f), new(.92f, .89f, .34f, .90f), new(1.68f, .87f, .34f, .83f),
            new(1.99f, .76f, .40f, .75f));
        car.Cabin(.82f, .67f, .875f, 1.48f, -1.87f, -1.40f, .94f, .43f, 2);
        car.Axle(-1.31f, .785f, .295f, .177f);
        car.Axle(1.24f, .785f, .295f, .177f);
        car.FrontTrim(1.98f, .62f, .71f);
        car.RearTrim(-2.03f, .63f, .71f);
        car.Mirrors(.66f, .873f, .98f);
        for (int i = 0; i < 2; i++) car.DoorHandle(-1.07f + i * 1.22f, .89f, .89f);
        SaveVehicle("ParkedHatchback", car.Mesh(), car.Finishes, "#618B7F");
    }

    static void Truck()
    {
        var car = new Body();
        car.Box(Finish.Trim, new(0, .52f, -.08f), new(1.72f, .32f, 4.92f));
        car.Loft(Finish.Paint, new(.38f, .99f, .56f, 1.20f), new(1.00f, 1.04f, .49f, 1.22f),
            new(2.45f, 1.04f, .49f, 1.22f), new(2.71f, .97f, .57f, 1.19f));
        car.Cabin(1.01f, .92f, 1.16f, 2.24f, .49f, .60f, 2.65f, 2.43f, 1);
        car.Loft(Finish.Cargo, new(-2.72f, .98f, .87f, 2.72f), new(-2.65f, 1.04f, .84f, 2.76f),
            new(.24f, 1.04f, .84f, 2.76f), new(.30f, .99f, .87f, 2.72f));
        car.Box(Finish.Trim, new(0, .52f, -2.75f), new(1.98f, .15f, .14f));
        car.Box(Finish.Trim, new(0, .54f, 2.72f), new(1.88f, .13f, .13f));
        car.Box(Finish.Trim, new(0, 1.74f, -2.728f), new(.023f, 1.57f, .02f));
        foreach (float side in new[] { -1f, 1f })
        {
            car.Box(Finish.Metal, new(side * .22f, 1.54f, -2.75f), new(.04f, .28f, .046f));
            for (int i = 0; i < 2; i++)
                car.Box(Finish.Amber, new(side * 1.045f, .95f, -.52f - i * 1.76f), new(.016f, .064f, .14f));
        }
        car.Axle(-1.71f, .851f, .374f, .223f);
        car.Axle(1.69f, .851f, .374f, .223f);
        car.FrontTrim(2.70f, .84f, .86f);
        car.RearTrim(-2.77f, .61f, .80f);
        car.Mirrors(2.05f, 1.57f, 1.19f);
        car.DoorHandle(1.12f, 1.035f, 1.13f);
        SaveVehicle("ParkedBoxTruck", car.Mesh(), car.Finishes, "#557386");
    }

    static void Minibus()
    {
        var car = new Body();
        car.Loft(Finish.Paint, new(-3.06f, .94f, .48f, 1.21f), new(-2.86f, 1.035f, .40f, 1.23f),
            new(2.73f, 1.035f, .40f, 1.26f), new(3.05f, .95f, .49f, 1.20f));
        car.Cabin(1.025f, .91f, 1.19f, 2.52f, -2.96f, -2.79f, 2.93f, 2.43f, 5);
        car.Box(Finish.Trim, new(0, .61f, 3.05f), new(1.83f, .14f, .13f));
        car.Box(Finish.Trim, new(0, .59f, -3.07f), new(1.90f, .14f, .16f));
        car.Box(Finish.Trim, new(1.039f, .85f, 1.64f), new(.024f, .07f, .69f));
        car.Box(Finish.Trim, new(1.035f, 1.04f, 1.29f), new(.022f, .32f, .018f));
        car.Box(Finish.Trim, new(1.035f, 1.04f, 1.99f), new(.022f, .32f, .018f));
        car.Box(Finish.Trim, new(.17f, 2.55f, -1.08f), new(1.00f, .080f, 1.14f));
        car.Axle(-1.91f, .852f, .358f, .234f);
        car.Axle(1.78f, .852f, .358f, .234f);
        car.FrontTrim(3.04f, .93f, .84f);
        car.RearTrim(-3.06f, .86f, .86f);
        car.Mirrors(2.60f, 1.54f, 1.21f);
        SaveVehicle("ParkedMinibus", car.Mesh(), car.Finishes, "#CAB996");
    }

    static void Bicycle()
    {
        var bike = new Body();
        var rear = new Vector3(0, .337f, -.55f);
        var front = new Vector3(0, .337f, .58f);
        var crank = new Vector3(0, .33f, -.15f);
        var seat = new Vector3(0, .77f, -.34f);
        var head = new Vector3(0, .78f, .38f);
        var stem = new Vector3(0, .99f, .29f);
        foreach (var hub in new[] { front, rear })
        {
            bike.Hoop(hub, .337f, .308f, .041f, Finish.Tyre);
            bike.Hoop(hub, .312f, .298f, .032f, Finish.Metal);
            for (int i = 0; i < 8; i++)
            {
                float a = i * Mathf.PI / 4;
                bike.Rod(hub + Vector3.right * (i % 2 == 0 ? .025f : -.025f),
                    hub + new Vector3(0, Mathf.Cos(a) * .30f, Mathf.Sin(a) * .30f), .004f, Finish.Metal, 5);
            }
            bike.Rod(hub - Vector3.right * .069f, hub + Vector3.right * .069f, .028f, Finish.Metal);
        }
        foreach (var pair in new[] { (head, crank), (crank, seat), (seat, head + Vector3.down * .17f), (stem, head) })
            bike.Rod(pair.Item1, pair.Item2, .021f, Finish.Paint);
        foreach (float sign in new[] { -1f, 1f })
        {
            var side = Vector3.right * (sign * .052f);
            bike.Rod(rear + side, crank, .014f, Finish.Paint);
            bike.Rod(rear + side, seat, .013f, Finish.Paint);
            bike.Rod(front + side, head, .016f, Finish.Paint);
            var grip = stem + new Vector3(sign * .285f, .006f, -.075f);
            bike.Rod(stem, grip, .011f, Finish.Metal);
            bike.Rod(grip, grip - Vector3.right * (sign * .083f), .019f, Finish.Trim);
            var pedal = crank + new Vector3(sign * .10f, sign * .095f, sign * .11f);
            bike.Rod(crank + side, pedal, .014f, Finish.Metal);
            bike.Box(Finish.Trim, pedal + Vector3.right * (sign * .038f), new(.10f, .03f, .050f));
        }
        bike.Rod(seat, seat + Vector3.up * .135f, .015f, Finish.Metal);
        bike.Box(Finish.Seat, seat + new Vector3(0, .145f, -.028f), new(.148f, .050f, .237f));
        bike.Rod(crank + new Vector3(-.021f, -.025f, -.045f), new(-.23f, .01f, -.33f), .012f, Finish.Metal);
        SaveVehicle("ParkedBicycle", bike.Mesh(), bike.Finishes, "#65918C");
    }

    static void Van()
    {
        var van = new Body();
        van.Loft(Finish.Paint, new(-2.13f, .78f, .32f, 1.78f), new(-1.99f, .86f, .30f, 1.93f),
            new(.98f, .86f, .30f, 1.88f), new(1.72f, .84f, .32f, 1.16f), new(2.11f, .78f, .38f, 1.03f));
        van.Face(Finish.Glass, new(-.76f, 1.15f, 1.734f), new(.76f, 1.15f, 1.734f),
            new(.726f, 1.71f, 1.153f), new(-.726f, 1.71f, 1.153f));
        foreach (float side in new[] { -1f, 1f })
        {
            var x = .863f * side;
            var pane = new[] { new Vector3(x, 1.15f, 1.55f), new Vector3(x, 1.15f, .30f),
                new Vector3(x, 1.68f, .30f), new Vector3(x, 1.68f, 1.07f) };
            if (side < 0) Array.Reverse(pane);
            van.Face(Finish.Glass, pane);
            van.Box(Finish.Trim, new(x, .83f, -.65f), new(.02f, .065f, 2.24f));
            van.DoorHandle(.39f, .862f, 1.08f);
            van.DoorHandle(-.12f, .862f, 1.20f);
        }
        van.Box(Finish.Trim, new(0, .72f, -2.137f), new(1.55f, .12f, .075f));
        van.Box(Finish.Trim, new(0, 1.26f, -2.14f), new(.020f, .91f, .019f));
        van.Axle(1.23f, .74f, .308f, .175f);
        van.Axle(-1.32f, .74f, .308f, .175f);
        van.FrontTrim(2.12f, .87f, .63f);
        van.RearTrim(-2.14f, 1.03f, .67f);
        van.Mirrors(1.08f, 1.23f, .94f);
        SaveVehicle("ParkedVan", van.Mesh(), van.Finishes, "#A7AF9D");
    }

    static void Pickup()
    {
        var truck = new Body();
        truck.Loft(Finish.Paint, new(.13f, .80f, .37f, 1.02f), new(.42f, .89f, .36f, 1.06f),
            new(1.87f, .89f, .37f, 1.06f), new(2.12f, .80f, .43f, 1.00f));
        truck.Cabin(.86f, .77f, 1.02f, 1.94f, .28f, .44f, 2.00f, 1.76f, 1);
        truck.Box(Finish.Trim, new(0, .60f, -.64f), new(1.56f, .20f, 2.47f));
        truck.Box(Finish.Metal, new(0, .76f, -1.03f), new(1.74f, .09f, 2.26f));
        foreach (float side in new[] { -1f, 1f })
        {
            truck.Box(Finish.Paint, new(side * .86f, .98f, -1.00f), new(.09f, .39f, 2.24f));
            truck.Box(Finish.Metal, new(side * .87f, 1.19f, -1.00f), new(.095f, .034f, 2.26f));
        }
        truck.Box(Finish.Paint, new(0, .98f, -2.105f), new(1.70f, .38f, .09f));
        truck.Axle(1.30f, .72f, .30f, .17f);
        truck.Axle(-1.36f, .72f, .30f, .17f);
        truck.FrontTrim(2.13f, .84f, .68f);
        truck.RearTrim(-2.162f, .69f, .67f);
        truck.Mirrors(1.55f, 1.27f, .94f);
        truck.DoorHandle(.82f, .886f, 1.13f);
        SaveVehicle("ParkedPickup", truck.Mesh(), truck.Finishes, "#6B8BA1");
    }

    readonly struct Section
    {
        internal readonly float z, width, low, high;
        internal Section(float z, float width, float low, float high)
        { this.z = z; this.width = width; this.low = low; this.high = high; }
        internal Vector3[] Ring() => new[]
        {
            new Vector3(-width * .84f, low, z), new(width * .84f, low, z), new(width, low + .12f, z),
            new(width, high - .09f, z), new(width * .88f, high, z), new(-width * .88f, high, z),
            new(-width, high - .09f, z), new(-width, low + .12f, z)
        };
    }

    sealed class Body
    {
        readonly List<Vector3> vertices = new();
        readonly SortedDictionary<Finish, List<int>> indices = new();
        internal IEnumerable<Finish> Finishes => indices.Keys;

        internal void Face(Finish finish, params Vector3[] points)
        {
            if (!indices.TryGetValue(finish, out var faces)) indices.Add(finish, faces = new List<int>());
            int start = vertices.Count;
            vertices.AddRange(points);
            for (int i = 1; i < points.Length - 1; i++) faces.AddRange(new[] { start, start + i, start + i + 1 });
        }

        internal void Loft(Finish material, params Section[] sections)
        {
            var rings = sections.Select(section => section.Ring()).ToArray();
            Face(material, rings[0].Reverse().ToArray());
            for (int s = 1; s < rings.Length; s++)
            for (int i = 0; i < rings[s].Length; i++)
            {
                int next = (i + 1) % rings[s].Length;
                Face(material, rings[s - 1][i], rings[s - 1][next], rings[s][next], rings[s][i]);
            }
            Face(material, rings[^1]);
        }

        internal void Cabin(float width, float roofWidth, float belt, float height,
            float back, float topBack, float front, float topFront, int windows)
        {
            var a = new Vector3(-width, belt, back); var b = new Vector3(width, belt, back);
            var c = new Vector3(width, belt, front); var d = new Vector3(-width, belt, front);
            var e = new Vector3(-roofWidth, height, topBack); var f = new Vector3(roofWidth, height, topBack);
            var g = new Vector3(roofWidth, height, topFront); var h = new Vector3(-roofWidth, height, topFront);
            Face(Finish.Paint, e, h, g, f);
            Glaze(b, a, e, f, 1);
            Glaze(d, c, g, h, 1);
            Glaze(a, d, h, e, windows);
            Glaze(c, b, f, g, windows);

            void Glaze(Vector3 bottomL, Vector3 bottomR, Vector3 topR, Vector3 topL, int count)
            {
                Face(Finish.Paint, bottomL, bottomR, topR, topL);
                var normal = Vector3.Cross(bottomR - bottomL, topL - bottomL).normalized;
                // Small beads of bodywork remain at the top and bottom of each glass opening.
                const float margin = .064f, width = 1 - 2 * margin;
                for (int i = 0; i < count; i++)
                {
                    float lo = margin + width * i / count + .016f;
                    float hi = margin + width * (i + 1) / count - .016f;
                    Face(Finish.Glass, P(lo, .14f), P(hi, .14f), P(hi, .88f), P(lo, .88f));
                }
                Vector3 P(float u, float v) =>
                    Vector3.Lerp(Vector3.Lerp(bottomL, bottomR, u), Vector3.Lerp(topL, topR, u), v) + normal * .016f;
            }
        }

        internal void Box(Finish finish, Vector3 centre, Vector3 size)
        {
            var s = size / 2;
            Vector3 P(int x, int y, int z) => centre + Vector3.Scale(s, new Vector3(x, y, z));
            Face(finish, P(-1,-1,1), P(1,-1,1), P(1,1,1), P(-1,1,1));
            Face(finish, P(1,-1,-1), P(-1,-1,-1), P(-1,1,-1), P(1,1,-1));
            Face(finish, P(-1,-1,-1), P(-1,-1,1), P(-1,1,1), P(-1,1,-1));
            Face(finish, P(1,-1,1), P(1,-1,-1), P(1,1,-1), P(1,1,1));
            Face(finish, P(-1,1,1), P(1,1,1), P(1,1,-1), P(-1,1,-1));
            Face(finish, P(-1,-1,-1), P(1,-1,-1), P(1,-1,1), P(-1,-1,1));
        }

        internal void Rod(Vector3 from, Vector3 to, float radius, Finish finish, int sides = 8)
        {
            var axis = (to - from).normalized;
            var u = Vector3.Cross(Mathf.Abs(axis.y) < .9f ? Vector3.up : Vector3.forward, axis).normalized * radius;
            var v = Vector3.Cross(axis, u);
            Vector3 P(float a) => u * Mathf.Cos(a) + v * Mathf.Sin(a);
            var ring = Enumerable.Range(0, sides).Select(i => P(i * 2 * Mathf.PI / sides)).ToArray();
            for (int i = 0; i < sides; i++)
            {
                int j = (i + 1) % sides;
                Face(finish, from + ring[i], from + ring[j], to + ring[j], to + ring[i]);
            }
            Face(finish, ring.Reverse().Select(offset => from + offset).ToArray());
            Face(finish, ring.Select(offset => to + offset).ToArray());
        }

        internal void Hoop(Vector3 centre, float outer, float inner, float depth, Finish finish)
        {
            const int sides = 20;
            Vector3 P(int i, float r, float x)
            {
                float a = i * 2 * Mathf.PI / sides;
                return centre + new Vector3(x * depth / 2, r * Mathf.Cos(a), r * Mathf.Sin(a));
            }
            for (int i = 0; i < sides; i++)
            {
                int j = i + 1;
                Face(finish, P(i,outer,-1), P(j,outer,-1), P(j,outer,1), P(i,outer,1));
                Face(finish, P(j,inner,-1), P(i,inner,-1), P(i,inner,1), P(j,inner,1));
                Face(finish, P(i,outer,1), P(j,outer,1), P(j,inner,1), P(i,inner,1));
                Face(finish, P(j,outer,-1), P(i,outer,-1), P(i,inner,-1), P(j,inner,-1));
            }
        }

        internal void Axle(float z, float x, float radius, float tyre)
        {
            foreach (float side in new[] { -1f, 1f })
            {
                var centre = new Vector3(side * x, radius, z);
                var outward = Vector3.right * side;
                Rod(centre - outward * tyre / 2, centre + outward * tyre / 2, radius, Finish.Tyre, 20);
                var rim = centre + outward * (tyre / 2);
                Rod(rim, rim + outward * .017f, radius * .69f, Finish.Metal, 14);
                Rod(rim + outward * .016f, rim + outward * .025f, radius * .32f, Finish.Trim, 12);
            }
        }

        internal void FrontTrim(float z, float y, float x)
        {
            foreach (float sign in new[] { -1f, 1f }) Box(Finish.Lens, new(sign * x, y, z), new(.24f, .124f, .054f));
            Box(Finish.Trim, new(0, y - .05f, z + .013f), new(.55f, .105f, .038f));
            Box(Finish.Lens, new(0, y - .12f, z + .028f), new(.285f, .075f, .021f));
        }
        internal void RearTrim(float z, float y, float x)
        {
            foreach (float sign in new[] { -1f, 1f }) Box(Finish.Tail, new(sign * x, y, z), new(.205f, .13f, .053f));
            Box(Finish.Lens, new(0, y - .073f, z - .028f), new(.29f, .073f, .024f));
        }
        internal void Mirrors(float z, float y, float x)
        {
            foreach (float side in new[] { -1f, 1f })
            {
                Box(Finish.Trim, new(side * (x - .07f), y, z), new(.15f, .046f, .054f));
                Box(Finish.Paint, new(side * x, y + .047f, z), new(.145f, .099f, .080f));
                Box(Finish.Metal, new(side * x, y + .047f, z - .043f), new(.112f, .066f, .014f));
            }
        }
        internal void DoorHandle(float z, float x, float y)
        {
            foreach (float side in new[] { -1f, 1f })
                Box(Finish.Trim, new(side * x, y, z), new(.033f, .026f, .14f));
        }
        internal Mesh Mesh()
        {
            var mesh = new Mesh();
            mesh.SetVertices(vertices);
            mesh.subMeshCount = indices.Count;
            int index = 0;
            foreach (var list in indices.Values) mesh.SetTriangles(list, index++, false);
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }
    }

    static void SaveVehicle(string name, Mesh mesh, IEnumerable<Finish> finishes, string colour)
    {
        mesh.name = name;
        mesh = Save(mesh, name + ".asset");
        var root = new GameObject(name);
        try
        {
            root.AddComponent<MeshFilter>().sharedMesh = mesh;
            var datum = new Vector4(mesh.bounds.min.y, mesh.bounds.size.y, 0, 0);
            root.AddComponent<MeshRenderer>().sharedMaterials = finishes.Select(finish => finish switch
            {
                Finish.Paint => Paint(name, colour, datum),
                Finish.Cargo => Paint(name + " cargo", "#C5C6B9", datum),
                _ => Common(finish)
            }).ToArray();
            if (!PrefabUtility.SaveAsPrefabAsset(root, $"{Output}/{name}.prefab"))
                throw new InvalidOperationException("Could not save " + name);
            Debug.Log($"{name}: {mesh.bounds.size:F2} m, {mesh.triangles.Length / 3} triangles.");
        }
        finally { Object.DestroyImmediate(root); }
    }

    static Material Paint(string name, string colour, Vector4 datum)
    {
        var material = new Material(Shader.Find(DistrictVehiclePaint.ShaderName)) { name = name + " paint", color = Hex(colour) };
        material.SetVector("_BodyDatum", datum);
        material.SetColor("_Accent", Hex("#CED3C2"));
        return Save(material, material.name + ".mat");
    }

    static Material Common(Finish finish)
    {
        if (common.TryGetValue(finish, out var existing)) return existing;
        var material = new Material(Shader.Find("Universal Render Pipeline/Lit"))
            { name = "Vehicle " + finish, color = Hex(Colour[(int)finish]) };
        material.SetFloat("_Smoothness", finish == Finish.Glass ? .33f : .15f);
        return common[finish] = Save(material, material.name + ".mat");
    }

    static Color Hex(string colour) => ColorUtility.TryParseHtmlString(colour, out var value) ? value : Color.white;

    static T Save<T>(T asset, string file) where T : Object
    {
        string path = $"{Output}/{file}";
        var existing = AssetDatabase.LoadAssetAtPath<T>(path);
        if (!existing) { AssetDatabase.CreateAsset(asset, path); return asset; }
        EditorUtility.CopySerialized(asset, existing);
        Object.DestroyImmediate(asset);
        EditorUtility.SetDirty(existing);
        return existing;
    }
}
