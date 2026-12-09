using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AIT.Riding;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

internal static class DistrictPedestrianLooks
{
    const string Models = "Assets/MotorSimulatorAssets/Models/DistrictPedestrians";
    const string Kobo = "Assets/MotorSimulatorAssets/BuildingComparisonLocal/TrafficPreview/Pedestrians";
    const string Generated = "Assets/MotorSimulatorAssets/DistrictRideGenerated";
    const string Materials = Generated + "/Pedestrian Materials";

    [Serializable]
    sealed class Model
    {
        public string model, age;
        public float height, pace;
        public Model(string name, float height, float pace)
            => (model, age, this.height, this.pace) = (name, "adult", height, pace);
    }

    [Serializable]
    sealed class Catalogue { public Model[] models; }

    readonly struct Palette
    {
        public readonly string shirt, trousers, outer, trim, bag;
        public Palette(string shirt, string trousers, string outer, string trim, string bag)
            => (this.shirt, this.trousers, this.outer, this.trim, this.bag) = (shirt, trousers, outer, trim, bag);
    }

    static readonly Palette[] Palettes =
    {
        new("647B84", "86816C", "434D59", "AFB5AD", "64504B"),
        new("BCBCAD", "45566C", "788C79", "E1D6BA", "986853"),
        new("986257", "C0B39A", "5C6369", "C79477", "4F5866"),
        new("AD9972", "575653", "73677B", "D4CBB7", "617075"),
        new("628178", "414950", "A78870", "BCC9B6", "534652"),
        new("8C8190", "6D7175", "626E87", "C0AB81", "66785B"),
        new("7C899D", "5D5048", "7E534F", "D1C7B5", "4C5964"),
        new("CFBA8F", "54615C", "6C7B88", "E6D6A9", "817154"),
    };

    internal static string[] Apply(IReadOnlyList<DistrictPedestrianFlow.Walker> walkers)
    {
        var catalogue = JsonUtility.FromJson<Catalogue>(File.ReadAllText(Models + "/PedestrianFit.json"));
        var groups = catalogue.models.Concat(new[] { new Model("StreetMale", 1.74f, 1.027f), new Model("StreetFemale", 1.62f, 1f) })
            .GroupBy(model => model.age).ToDictionary(group => group.Key, group => group.ToArray());
        if (!AssetDatabase.IsValidFolder(Materials))
            AssetDatabase.CreateFolder(Generated, "Pedestrian Materials");
        var assets = groups.Values.SelectMany(value => value).ToDictionary(model => model.model, Load);
        var materials = new Dictionary<string, Material>();
        var appearances = new List<string>();
        // Alternate visual age groups across the distributed spawn sites, then rotate styles within each group.
        string[] ages = { "adult", "older", "adult", "child", "adult", "adult", "older", "adult", "child", "adult" };
        var used = new Dictionary<string, int>();
        var placed = new List<(Vector3 point, string model, int palette)>();
        for (int i = 0; i < walkers.Count; i++)
        {
            var walker = walkers[i];
            var age = ages[i % ages.Length];
            var models = groups[age];
            int number = used.GetValueOrDefault(age);
            var look = models[number % models.Length];
            var nearby = placed.Where(other => (walker.route[0] - other.point).sqrMagnitude < 35 * 35).ToArray();
            int first = (i * 3 + number / models.Length) % Palettes.Length;
            int palette = Enumerable.Range(0, Palettes.Length).Select(offset => (first + offset) % Palettes.Length)
                .OrderBy(option => nearby.Count(other => other.palette == option) +
                    placed.Count(other => other.model == look.model && other.palette == option) * 2).First();
            used[age] = number + 1;
            placed.Add((walker.route[0], look.model, palette));

            var (prefab, idle, walk) = assets[look.model];
            var human = Object.Instantiate(prefab, walker.visual, false);
            for (int child = walker.visual.childCount - 1; child >= 0; child--)
                if (walker.visual.GetChild(child) != human.transform) Object.DestroyImmediate(walker.visual.GetChild(child).gameObject);
            human.name = look.model;
            if (human.TryGetComponent<Animator>(out var controller)) Object.DestroyImmediate(controller);
            var animation = human.GetComponent<Animation>() ?? human.AddComponent<Animation>();
            foreach (AnimationState state in animation.Cast<AnimationState>().ToArray()) animation.RemoveClip(state.name);
            animation.AddClip(idle, idle.name);
            animation.AddClip(walk, walk.name);
            animation.clip = idle;
            animation.playAutomatically = false;
            animation.wrapMode = WrapMode.Loop;
            animation.cullingType = AnimationCullingType.AlwaysAnimate;
            foreach (var renderer in human.GetComponentsInChildren<SkinnedMeshRenderer>())
                renderer.sharedMaterials = renderer.sharedMaterials
                    .Select(source => Cloth(source.name.Split('.')[0], age, palette, number, materials)).ToArray();

            var mesh = new Mesh();
            idle.SampleAnimation(human, .35f);
            var body = Bounds(human, mesh);
            float scale = look.height / body.size.y;
            if (!(scale > .7f && scale < 1.45f)) throw new InvalidOperationException($"Unexpected scale for {look.model} ({scale:F3})");
            human.transform.localScale *= scale;
            human.transform.position += Vector3.up * (walker.visual.position.y - Bounds(human, mesh).min.y);
            body = Bounds(human, mesh);
            float floorDrift = 0;
            for (int sample = 0; sample < 12; sample++)
            {
                walk.SampleAnimation(human, sample * walk.length / 12);
                floorDrift = Mathf.Max(floorDrift, Mathf.Abs(Bounds(human, mesh).min.y - walker.visual.position.y));
            }
            idle.SampleAnimation(human, .35f);
            Object.DestroyImmediate(mesh);
            if (floorDrift > .05f) throw new InvalidOperationException($"{look.model} shoe contact drifts by {floorDrift:F3} m");
            var head = human.GetComponentsInChildren<Transform>().Single(bone => bone.name == "Head");
            float heads = body.size.y / (body.max.y - head.position.y);
            if (heads < (age == "child" ? 4.8f : 6.0f) || heads > (age == "child" ? 7.1f : 8.8f))
                throw new InvalidOperationException($"Unexpected {look.model} head proportion ({heads:F1})");
            var capsule = walker.body.GetComponent<CapsuleCollider>();
            capsule.height = look.height;
            capsule.center = Vector3.up * (look.height * .5f);
            capsule.radius = age == "child" ? .17f : .23f;
            walker.animation = animation;
            walker.walk = walk;
            walker.idle = idle;
            walker.referenceSpeed = look.pace * scale;
            float pace = Mathf.InverseLerp(1.02f, 1.41f, walker.speed);
            walker.speed = age switch
            {
                "child" => .94f + pace * .17f,
                "older" => .87f + pace * .18f,
                _ => 1.10f + pace * .31f
            };
            appearances.Add($"{walker.body.name}: {look.model}, {age}, palette {palette}, {look.height:F2} m, {heads:F1} heads, " +
                $"{walker.speed:F2} m/s, plant reference {walker.referenceSpeed:F2} m/s, ground ±{floorDrift:F3} m");
        }
        return appearances.ToArray();
    }

    static (GameObject prefab, AnimationClip idle, AnimationClip walk) Load(Model model)
    {
        string path = (model.model.StartsWith("Street", StringComparison.Ordinal) ? Kobo : Models) + "/" + model.model + ".fbx";
        var importer = AssetImporter.GetAtPath(path) as ModelImporter;
        if (!importer) throw new FileNotFoundException("Missing district pedestrian model", path);
        if (importer.animationType != ModelImporterAnimationType.Legacy || !importer.importAnimation)
        {
            importer.importAnimation = true;
            importer.animationType = ModelImporterAnimationType.Legacy;
            importer.SaveAndReimport();
        }
        var clips = AssetDatabase.LoadAllAssetsAtPath(path).OfType<AnimationClip>().ToArray();
        return (AssetDatabase.LoadAssetAtPath<GameObject>(path), Clip("Idle"), Clip("Walk"));

        AnimationClip Clip(string name) => clips.Single(clip => clip.name == name || clip.name.EndsWith("|" + name, StringComparison.Ordinal));
    }

    static Material Cloth(string slot, string age, int index, int person, Dictionary<string, Material> cache)
    {
        var palette = Palettes[index];
        (string hex, string texture, bool cutout) = slot switch
        {
            "Shirt" => (palette.shirt, null, false),
            "Trousers" => (palette.trousers, null, false),
            "Outer" => (palette.outer, null, false),
            "Trim" => (palette.trim, null, false),
            "Bag" => (palette.bag, null, false),
            "Strap" => ("45454A", null, false),
            "Shoes" => (index % 3 == 1 ? "B7AAA0" : "3B4143", null, false),
            "Soles" => ("908A7F", null, false),
            "Skin" => (new[] { "C6987B", "B9876B", "CC9F84", "AB7C64", "D2A588" }[person % 5], null, false),
            "MI_Eyes" => ("F1E7DC", "PedestrianEye.png", false),
            "MI_Hair_1" or "MI_Hair_2" => (age == "older" ? (person % 2 == 0 ? "A8A6A1" : "888486") :
                (person % 3 == 0 ? "5D4A42" : "44403F"), slot == "MI_Hair_1" ? "PedestrianHair1.png" : "PedestrianHair2.png", true),
            _ => throw new InvalidOperationException("Unmapped pedestrian material " + slot)
        };
        string key = texture == null ? hex : Path.GetFileNameWithoutExtension(texture) + " " + hex;
        if (cache.TryGetValue(key, out var cached)) return cached;
        string path = Materials + "/" + key + ".mat";
        var material = AssetDatabase.LoadAssetAtPath<Material>(path);
        if (!material)
        {
            material = new Material(Shader.Find("Universal Render Pipeline/Lit"));
            AssetDatabase.CreateAsset(material, path);
        }
        if (texture != null) material.SetTexture("_BaseMap", AssetDatabase.LoadAssetAtPath<Texture2D>(Kobo + "/" + texture));
        ColorUtility.TryParseHtmlString("#" + hex, out var color);
        material.SetColor("_BaseColor", color);
        material.SetFloat("_Smoothness", .10f);
        if (cutout)
        {
            material.SetFloat("_AlphaClip", 1);
            material.SetFloat("_Cutoff", .48f);
            material.SetFloat("_Cull", (int)CullMode.Off);
            material.EnableKeyword("_ALPHATEST_ON");
            material.SetOverrideTag("RenderType", "TransparentCutout");
            material.renderQueue = (int)RenderQueue.AlphaTest;
        }
        EditorUtility.SetDirty(material);
        cache.Add(key, material);
        return material;
    }

    static Bounds Bounds(GameObject human, Mesh buffer)
    {
        var bounds = new Bounds();
        bool empty = true;
        foreach (var renderer in human.GetComponentsInChildren<SkinnedMeshRenderer>())
        {
            renderer.BakeMesh(buffer, true);
            foreach (var vertex in buffer.vertices)
            {
                var point = renderer.transform.TransformPoint(vertex);
                if (empty) { bounds.center = point; empty = false; }
                else bounds.Encapsulate(point);
            }
        }
        if (empty) throw new InvalidOperationException($"Missing skinned mesh on {human.name}");
        return bounds;
    }
}
