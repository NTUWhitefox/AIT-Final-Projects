using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

internal sealed class DistrictScooterVariants
{
    const string Parent = "Assets/MotorSimulatorAssets/DistrictRideGenerated";
    const string Folder = Parent + "/Scooter Variants";
    internal static readonly string[] Names = { "Commuter scooter", "Compact scooter", "Sport scooter",
        "Round-shell scooter", "Delivery scooter", "Touring scooter" };
    static readonly string[] Paints = {
        "45535A", "CFC6AC", "475C77", "9D4F45", "769188", "C39250", "2B3035", "798494",
        "406A69", "A7AFB0", "64587A", "DBCDB6", "49634D", "8B6854", "578592", "653F4B", "A2A57F"
    };
    static readonly string[] Jackets = {
        "304754", "656951", "9B4E46", "596B83", "AA845D", "777C83", "427072", "62546E",
        "B49D71", "4C4D53", "839387", "546A53", "A46C6C", "525B71", "C1A984"
    };
    static readonly string[] Trousers = { "303844", "4E5A6E", "666655", "454247", "63584C", "596568", "3F4C55", "37393C" };
    static readonly string[] Helmets = { "DED3BC", "333941", "596B76", "B56249", "78865D", "57678A",
        "B9BEC0", "895B68", "3D5C5A", "CA9957", "EBDFCE", "62606C" };
    static readonly string[] Accents = { "212B31", "CEC4A7", "3B514A", "9D7B51", "516E80", "634C55", "737974" };
    readonly Dictionary<(Mesh source, int style), Mesh> shells = new();
    readonly Dictionary<int, Mesh> outfits = new();
    readonly Dictionary<(string swatch, bool paint), Material> materials = new();
    Mesh trunk, screen;

    internal int Apply(AIT.Riding.CityTrafficVehicle vehicle, int index)
    {
        if (!AssetDatabase.IsValidFolder(Folder)) AssetDatabase.CreateFolder(Parent, "Scooter Variants");
        int shape = index % Names.Length;
        int outfit = (index / Names.Length + index * 2) % 5;
        var paint = Finish(Paints[(7 * index + 3) % Paints.Length], true);
        var accent = Finish(Accents[(3 * index + index / 4) % Accents.Length], false);
        var jacket = Finish(Jackets[(8 * index + 2 + index / 15) % Jackets.Length], false);
        var pants = Finish(Trousers[(index * 3 + index / 8) % Trousers.Length], false);
        var helmet = Finish(Helmets[(index * 5 + index / 12) % Helmets.Length], true);
        var root = vehicle.leaningVisual;
        var rider = root.Find("Helmeted rider");
        foreach (var filter in root.GetComponentsInChildren<MeshFilter>())
        {
            var renderer = filter.GetComponent<MeshRenderer>();
            if (!renderer || !filter.sharedMesh) continue;
            string name = filter.name;
            if (name.StartsWith("Body_") || name.StartsWith("Steer_"))
            {
                bool trim = name.EndsWith("_Trim");
                bool colourPanel = name.EndsWith("_Paint");
                bool shell = trim || colourPanel || name is "Body_BrakeLight" or "Body_Amber" or "Steer_Headlamp";
                if (shape > 0 && shell) filter.sharedMesh = Panel(filter, vehicle.transform, shape);
                if (colourPanel) SetMaterials(renderer, shape == 2 && name.StartsWith("Steer_") ? accent : paint);
                if (trim && shape is 2 or 3 && name.StartsWith("Body_")) SetMaterials(renderer, accent);
            }
            if (!rider || !filter.transform.IsChildOf(rider)) continue;
            switch (name)
            {
                case "Helmet":
                    SetMaterials(renderer, helmet);
                    break;
                case "Visor":
                    SetMaterials(renderer, Finish(index % 3 == 0 ? "4D5B62" : "333F48", true));
                    break;
                case "RiderBody":
                    Dress(filter, renderer, vehicle.transform, outfit, jacket, pants,
                        Finish(Accents[(index + 1) % Accents.Length], false));
                    break;
                default:
                    if (name.StartsWith("Glove") || name.StartsWith("Shoe"))
                        SetMaterials(renderer, Finish(index % 3 == 0 ? "575048" : "30363A", false));
                    break;
            }
        }

        if (shape == 4)
        {
            trunk ??= Stash(BoxMesh(), "Delivery case");
            var anchor = new Vector3(0, .94f, -.74f);
            Part(root, "Rear cargo case", trunk, anchor, new Vector3(.36f, .28f, .34f), Finish("374246", false));
            Part(root, "Cargo case reflector", trunk, anchor + new Vector3(0, -.016f, -.170f),
                new Vector3(.235f, .035f, .016f), Finish("9C4643", true));
        }
        if (shape == 5)
        {
            screen ??= Stash(ScreenMesh(), "Short windscreen");
            var mount = vehicle.steeringAssembly;
            var anchor = mount.InverseTransformPoint(vehicle.transform.TransformPoint(new Vector3(0, 1.08f, .57f)));
            Part(mount, "Short windscreen", screen, anchor, Vector3.one, Finish("536670", true));
        }
        return shape;
    }

    Mesh Panel(MeshFilter part, Transform vehicle, int shape)
    {
        var source = part.sharedMesh;
        if (shells.TryGetValue((source, shape), out var saved)) return saved;
        var mesh = Object.Instantiate(source);
        var toVehicle = vehicle.worldToLocalMatrix * part.transform.localToWorldMatrix;
        var toPart = toVehicle.inverse;
        var vertices = mesh.vertices;
        for (int i = 0; i < vertices.Length; i++)
        {
            var point = toVehicle.MultiplyPoint3x4(vertices[i]);
            float front = Mathf.SmoothStep(0, 1, Mathf.InverseLerp(.05f, .85f, point.z));
            float rear = Mathf.SmoothStep(0, 1, Mathf.InverseLerp(.08f, .80f, -point.z));
            switch (shape)
            {
                case 1:
                    point.x *= 1 - .22f * front - .17f * rear;
                    point.y -= .075f * front + .057f * rear;
                    point.z -= .07f * front - .07f * rear;
                    break;
                case 2:
                    point.x *= 1 - .26f * front - .07f * rear;
                    point.y += -.095f * front + .050f * rear;
                    point.z -= .09f * rear;
                    break;
                case 3:
                    point.x *= 1 + .10f * front - .12f * rear;
                    point.z -= .115f * front - .09f * rear;
                    point.y += .035f * front + .045f * rear;
                    break;
                case 4:
                    point.x *= 1 - .08f * front - .14f * rear;
                    point.y -= .04f * rear;
                    break;
                case 5:
                    point.x *= 1 + .075f * front;
                    point.y -= .035f * front;
                    break;
            }
            vertices[i] = toPart.MultiplyPoint3x4(point);
        }
        mesh.vertices = vertices;
        mesh.RecalculateBounds();
        return shells[(source, shape)] = Stash(mesh, $"{Names[shape]} {part.name}");
    }

    void Dress(MeshFilter filter, MeshRenderer renderer, Transform root, int style, Material jacket, Material trousers, Material accent)
    {
        var original = renderer.sharedMaterials;
        int top = Array.FindIndex(original, material => material.name == "Rider jacket");
        for (int i = 0; i < original.Length; i++)
        {
            if (i == top) original[i] = jacket;
            else if (original[i].name == "Trousers") original[i] = trousers;
        }
        if (top < 0 || style == 0)
        {
            renderer.sharedMaterials = original;
            return;
        }
        if (!outfits.TryGetValue(style, out var mesh))
        {
            mesh = Object.Instantiate(filter.sharedMesh);
            var verts = mesh.vertices;
            var toVehicle = root.worldToLocalMatrix * filter.transform.localToWorldMatrix;
            var transformed = Array.ConvertAll(verts, point => toVehicle.MultiplyPoint3x4(point));
            var jacketIndices = mesh.GetTriangles(top);
            var chest = new Bounds(transformed[jacketIndices[0]], Vector3.zero);
            foreach (int i in jacketIndices) chest.Encapsulate(transformed[i]);
            var primary = new List<int>();
            var detail = new List<int>();
            var width = Mathf.Max(.01f, chest.extents.x);
            for (int i = 0; i < jacketIndices.Length; i += 3)
            {
                var mean = (transformed[jacketIndices[i]] + transformed[jacketIndices[i + 1]] + transformed[jacketIndices[i + 2]]) / 3;
                var h = Mathf.InverseLerp(chest.min.y, chest.max.y, mean.y);
                var side = Mathf.Abs(mean.x - chest.center.x) / width;
                bool contrast = style switch
                {
                    1 => h > .62f,
                    2 => side > .51f,
                    3 => h is > .39f and < .57f,
                    _ => h < .31f || h > .85f
                };
                var bucket = contrast ? detail : primary;
                bucket.Add(jacketIndices[i]); bucket.Add(jacketIndices[i + 1]); bucket.Add(jacketIndices[i + 2]);
            }
            if (style == 4)
            {
                var toPart = toVehicle.inverse;
                var done = new HashSet<int>();
                foreach (int i in jacketIndices)
                {
                    if (!done.Add(i)) continue;
                    var point = transformed[i];
                    var h = Mathf.InverseLerp(chest.min.y, chest.max.y, point.y);
                    float weight = (1 - h) * (1 - Mathf.Clamp01(Mathf.Abs(point.x - chest.center.x) / width));
                    point.x += (point.x - chest.center.x) * weight * .23f;
                    point.z += (point.z - chest.center.z) * weight * .18f;
                    point.y -= weight * .05f;
                    verts[i] = toPart.MultiplyPoint3x4(point);
                }
                mesh.vertices = verts;
            }
            int last = mesh.subMeshCount++;
            mesh.SetTriangles(primary, top);
            mesh.SetTriangles(detail, last);
            mesh.RecalculateBounds();
            outfits.Add(style, mesh = Stash(mesh, "Rider outfit " + style));
        }
        filter.sharedMesh = mesh;
        Array.Resize(ref original, original.Length + 1);
        original[^1] = accent;
        renderer.sharedMaterials = original;
    }

    Material Finish(string swatch, bool paint)
    {
        if (materials.TryGetValue((swatch, paint), out var material)) return material;
        material = new Material(Shader.Find("Universal Render Pipeline/Lit"));
        ColorUtility.TryParseHtmlString("#" + swatch, out var color);
        material.color = color;
        material.SetFloat("_Smoothness", paint ? .29f : .10f);
        material.SetFloat("_Cull", 0);
        string path = Folder + "/" + (paint ? "Paint " : "Fabric ") + swatch + ".mat";
        material.name = System.IO.Path.GetFileNameWithoutExtension(path);
        var saved = AssetDatabase.LoadAssetAtPath<Material>(path);
        if (saved)
        {
            EditorUtility.CopySerialized(material, saved);
            Object.DestroyImmediate(material);
            EditorUtility.SetDirty(saved);
        }
        else
        {
            AssetDatabase.CreateAsset(material, path);
            saved = material;
        }
        return materials[(swatch, paint)] = saved;
    }

    static void SetMaterials(MeshRenderer renderer, Material material)
    {
        var slots = renderer.sharedMaterials;
        for (int i = 0; i < slots.Length; i++) slots[i] = material;
        renderer.sharedMaterials = slots;
    }

    static Mesh Stash(Mesh value, string label)
    {
        value.name = label;
        string path = Folder + "/" + label + ".asset";
        var asset = AssetDatabase.LoadAssetAtPath<Mesh>(path);
        if (asset)
        {
            EditorUtility.CopySerialized(value, asset);
            Object.DestroyImmediate(value);
            EditorUtility.SetDirty(asset);
            return asset;
        }
        AssetDatabase.CreateAsset(value, path);
        return value;
    }

    static void Part(Transform parent, string name, Mesh mesh, Vector3 point, Vector3 scale, Material material)
    {
        var part = new GameObject(name, typeof(MeshFilter), typeof(MeshRenderer));
        part.transform.SetParent(parent, false);
        part.transform.localPosition = point;
        part.transform.localScale = scale;
        part.GetComponent<MeshFilter>().sharedMesh = mesh;
        part.GetComponent<MeshRenderer>().sharedMaterial = material;
    }

    static Mesh BoxMesh()
    {
        var vertices = new List<Vector3>();
        var triangles = new List<int>();
        var octagon = new[] { new Vector2(-.37f, -.5f), new Vector2(.37f, -.5f), new Vector2(.5f, -.37f),
            new Vector2(.5f, .37f), new Vector2(.37f, .5f), new Vector2(-.37f, .5f),
            new Vector2(-.5f, .37f), new Vector2(-.5f, -.37f) };
        foreach (var ring in new (float y, float scale)[] { (-.5f, .78f), (-.34f, 1f), (.28f, 1f), (.50f, .79f) })
            foreach (var corner in octagon)
                vertices.Add(new Vector3(corner.x * ring.scale, ring.y, corner.y * ring.scale));
        for (int i = 0; i < 8; i++)
        {
            int next = (i + 1) % 8;
            for (int j = 0; j < 3; j++)
            {
                int start = i + j * 8, end = next + j * 8;
                triangles.AddRange(new[] { start, start + 8, end, end, start + 8, end + 8 });
            }
            if (i > 0 && i < 7) triangles.AddRange(new[] { 0, i, i + 1, 24, 25 + i, 24 + i });
        }
        var mesh = new Mesh();
        mesh.SetVertices(vertices);
        mesh.SetTriangles(triangles, 0);
        mesh.RecalculateNormals();
        return mesh;
    }

    static Mesh ScreenMesh()
    {
        var mesh = new Mesh
        {
            vertices = new[] { new Vector3(-.165f, 0, -.045f), new Vector3(0, -.02f, .015f),
                new Vector3(.165f, 0, -.045f), new Vector3(-.127f, .139f, -.080f),
                new Vector3(0, .178f, -.040f), new Vector3(.127f, .139f, -.080f) },
            triangles = new[] { 0, 1, 4, 0, 4, 3, 1, 2, 5, 1, 5, 4 }
        };
        mesh.RecalculateNormals();
        return mesh;
    }
}
