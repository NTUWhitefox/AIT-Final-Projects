using System;
using System.Collections.Generic;
using System.Linq;
using AIT.Riding.Authoring;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace AIT.Riding.Editor
{
    internal static class DistrictPencilBuilding
    {
        internal const string Key = "tb_pencil_building_6f_01";
        const string GraphicsPath = "Assets/MotorSimulatorAssets/Materials/BuildingFinishes/PencilGraphics.png";
        const string AwningPrefix = "Pencil awning ";
        internal static readonly Color DefaultAwning = new(.76f, .32f, .24f);
        internal const int Frame = 0, Sill = 2, Print = 3;
        const int Glass = 1;
        static readonly string[] MaterialNames = { "Pencil frame", "Pencil glass", "Pencil sill", "Pencil prints" };
        internal static int MaterialCount => MaterialNames.Length;
        static readonly Color32[] Colours = { new(64, 73, 75, 255), new(76, 107, 122, 255), new(175, 171, 150, 255),
            new(255, 255, 255, 255) };
        static Material[] previewMaterials;
        static readonly Rect FullUV = new(0, 0, 1, 1);

        internal static DistrictPencilSigns ResolveSigns(DistrictPencilSigns signs, string buildingId)
        {
            if (signs != DistrictPencilSigns.Random) return signs;
            uint hash = 2166136261;
            foreach (char letter in buildingId ?? "") hash = unchecked((hash ^ letter) * 16777619);
            return (DistrictPencilSigns)((int)DistrictPencilSigns.Fascia + hash % 3);
        }

        internal static void Apply(GameObject house, DistrictBuilding building, HideFlags flags, Func<Material, Material> saveMaterial)
        {
            var look = building.pencilAppearance;
            var signs = ResolveSigns(look.signs, building.id);
            if (look.awning.a != 0 || signs != DistrictPencilSigns.Original)
            {
                var filter = house.GetComponentInChildren<MeshFilter>();
                EditFront(filter, house.transform.worldToLocalMatrix * filter.transform.localToWorldMatrix, look.awning, signs,
                    flags, saveMaterial);
            }
            if (look.left.Equals(default(DistrictPencilWall)) && look.right.Equals(default(DistrictPencilWall)) &&
                signs is DistrictPencilSigns.Original or DistrictPencilSigns.None) return;
            var details = new DetailMesh();
            Wall(look.left, 1, 2.515f);
            Wall(look.right, -1, -2.485f);
            Signs();
            var display = new GameObject("Pencil building details", typeof(MeshFilter), typeof(MeshRenderer)) { hideFlags = flags };
            display.transform.SetParent(house.transform, false);
            display.GetComponent<MeshFilter>().sharedMesh = details.Create(flags);
            display.GetComponent<MeshRenderer>().sharedMaterials = saveMaterial != null
                ? Enumerable.Range(0, MaterialNames.Length).Select(i => saveMaterial(MakeMaterial(i))).ToArray()
                : GetPreviewMaterials();

            void Wall(DistrictPencilWall side, int direction, float x)
            {
                var facing = Vector3.right * direction;
                for (int floor = 0; floor < 5 && side.windows != DistrictPencilWindows.Original; floor++)
                {
                    float y = 4.98f + floor * 3.10f;
                    switch (side.windows)
                    {
                        case DistrictPencilWindows.Stairwell:
                            Window(2.85f, y - .18f, .73f, 1.02f);
                            break;
                        case DistrictPencilWindows.Pairs:
                            Window(3.00f, y, 1.22f, 1.12f);
                            Window(.65f, y, 1.22f, 1.12f);
                            break;
                        case DistrictPencilWindows.Staggered:
                            Window(floor % 2 == 0 ? 2.82f : .32f, y, 1.26f, 1.10f);
                            if (floor % 2 == 0) Window(-1.54f, y + .12f, .69f, .82f);
                            break;
                    }
                }
                if (Has(DistrictPencilWallDetails.Moss))
                    details.Picture(new Vector3(x + .013f * direction, .9f, .15f), facing, 8.2f, 1.65f, Tile(8));
                if (Has(DistrictPencilWallDetails.Posters))
                {
                    details.Picture(new Vector3(x + .024f * direction, 1.65f, 4.20f), facing, .58f, .62f, Tile(6, .54f));
                    details.Picture(new Vector3(x + .024f * direction, 1.49f, 3.54f), facing, .43f, .54f, Tile(7, .54f));
                }
                if (Has(DistrictPencilWallDetails.Graffiti))
                    details.Picture(new Vector3(x + .021f * direction, 1.36f, 1.25f), facing, 2.30f, 1.10f, Tile(9));

                bool Has(DistrictPencilWallDetails detail) => (side.details & detail) != 0;

                void Window(float z, float y, float width, float height)
                {
                    var at = new Vector3(x, y, z);
                    details.Box(at + facing * .015f, new Vector3(.08f, height, width), Frame);
                    details.Surface(at + facing * .058f, facing, Vector3.up, width - .12f, height - .12f, Glass, FullUV);
                    details.Surface(at + facing * .063f, facing, Vector3.up, .046f, height - .12f, Frame, FullUV);
                    details.Box(at + facing * .041f - Vector3.up * (height * .5f + .025f), new Vector3(.18f, .065f, width + .12f), Sill);
                }
            }

            void Signs()
            {
                switch (signs)
                {
                    case DistrictPencilSigns.Fascia:
                        Fascia(.18f, 3.75f, 3.82f, .60f, 0);
                        break;
                    case DistrictPencilSigns.Blade:
                        Fascia(.29f, 3.73f, 3.05f, .46f, 1);
                        Blade(-1.94f, 4.84f, 4);
                        break;
                    case DistrictPencilSigns.Stacked:
                        Fascia(.68f, 3.78f, 2.79f, .59f, 2);
                        Fascia(-1.23f, 3.78f, .96f, .59f, 3);
                        break;
                }

                void Fascia(float x, float y, float width, float height, int tile)
                {
                    var at = new Vector3(x, y, 5.83f);
                    details.Box(at, new Vector3(width, height, .16f), Frame);
                    details.Picture(at + Vector3.forward * .084f, Vector3.forward, width - .040f, height - .035f, Tile(tile));
                }

                void Blade(float x, float y, int tile)
                {
                    var at = new Vector3(x, y, 6.13f);
                    details.Box(at + new Vector3(0, .58f, -.29f), new Vector3(.10f, .10f, .28f), Sill);
                    details.Box(at - new Vector3(0, .58f, .29f), new Vector3(.10f, .10f, .28f), Sill);
                    details.Box(at, new Vector3(.15f, 1.54f, .66f), Frame);
                    var uv = Tile(tile, .33f);
                    details.Picture(at - Vector3.right * .079f, Vector3.left, .624f, 1.49f, uv);
                    details.Picture(at + Vector3.right * .079f, Vector3.right, .624f, 1.49f, uv);
                }
            }
        }

        static void EditFront(MeshFilter filter, Matrix4x4 toHouse, Color32 awning, DistrictPencilSigns signs, HideFlags flags,
            Func<Material, Material> saveMaterial)
        {
            var source = filter.sharedMesh;
            var positions = source.vertices.Select(toHouse.MultiplyPoint3x4).ToArray();
            var revised = Object.Instantiate(source);
            revised.name = source.name;
            revised.hideFlags = flags;
            var renderer = filter.GetComponent<MeshRenderer>();
            var materials = renderer.sharedMaterials.ToList();
            var recoloured = new List<int>();
            for (int slot = 0; slot < source.subMeshCount; slot++)
            {
                var keep = new List<int>();
                var indices = source.GetTriangles(slot);
                for (int i = 0; i < indices.Length; i += 3)
                {
                    var a = positions[indices[i]]; var b = positions[indices[i + 1]]; var c = positions[indices[i + 2]];
                    var low = Vector3.Min(a, Vector3.Min(b, c));
                    var high = Vector3.Max(a, Vector3.Max(b, c));
                    // These boxes are in the original, centred Kobo model's coordinates.
                    bool canopy = Within(low, high, new(-1.79f, 2.84f, 5.769f), new(2.22f, 3.456f, 6.582f)) &&
                        (high.z >= 6.53f || low.y < 3.10f || high.z < 5.777f);
                    bool oldSign = !canopy && (
                        Within(low, high, new(-1.789f, 3.115f, 5.770f), new(2.220f, 3.725f, 5.920f)) ||
                        Within(low, high, new(-2.215f, 4.195f, 5.770f), new(-1.855f, 18.856f, 6.680f)));
                    if (oldSign && signs != DistrictPencilSigns.Original) continue;
                    var target = canopy && awning.a != 0 ? recoloured : keep;
                    target.Add(indices[i]); target.Add(indices[i + 1]); target.Add(indices[i + 2]);
                }
                revised.SetTriangles(keep, slot, false);
            }
            if (recoloured.Count > 0)
            {
                var paint = new Material(Shader.Find("Universal Render Pipeline/Lit"))
                {
                    name = $"{AwningPrefix}{awning.r:X2}{awning.g:X2}{awning.b:X2}", color = awning,
                    hideFlags = flags
                };
                paint.SetFloat("_Smoothness", .12f);
                materials.Add(saveMaterial != null ? saveMaterial(paint) : paint);
                revised.subMeshCount++;
                revised.SetTriangles(recoloured, revised.subMeshCount - 1, false);
            }
            filter.sharedMesh = revised;
            renderer.sharedMaterials = materials.ToArray();
        }

        static bool Within(Vector3 low, Vector3 high, Vector3 min, Vector3 max) =>
            low.x >= min.x && low.y >= min.y && low.z >= min.z &&
            high.x <= max.x && high.y <= max.y && high.z <= max.z;

        internal static Rect Tile(int index, float cropWidth = 1)
        {
            const float padU = 1.5f / 1024, padV = 1.5f / 512;
            float crop = (1 - cropWidth) * .125f;
            return new Rect(index % 4 * .25f + crop + padU, .75f - index / 4 * .25f + padV,
                .25f * cropWidth - 2 * padU, .25f - 2 * padV);
        }

        internal static Material MakeMaterial(int index)
        {
            var material = new Material(Shader.Find("Universal Render Pipeline/Lit"))
                { name = MaterialNames[index], color = Colours[index] };
            material.SetFloat("_Smoothness", index == Glass ? .31f : .07f);
            if (index == Print)
            {
                material.mainTexture = AssetDatabase.LoadAssetAtPath<Texture2D>(GraphicsPath);
                material.SetFloat("_AlphaClip", 1);
                material.SetFloat("_Cutoff", .45f);
                material.SetOverrideTag("RenderType", "TransparentCutout");
                material.EnableKeyword("_ALPHATEST_ON");
                material.renderQueue = (int)RenderQueue.AlphaTest;
            }
            return material;
        }

        internal static Material[] GetPreviewMaterials() => previewMaterials ??= Enumerable.Range(0, MaterialNames.Length).Select(i =>
        {
            var material = MakeMaterial(i);
            material.hideFlags = HideFlags.HideAndDontSave;
            return material;
        }).ToArray();

        internal static void ClearPreviewMaterials()
        {
            if (previewMaterials == null) return;
            foreach (var material in previewMaterials)
                if (material) Object.DestroyImmediate(material);
            previewMaterials = null;
        }

        internal static void DestroyAwningPreview(GameObject visual)
        {
            var material = visual.GetComponentInChildren<MeshRenderer>()?.sharedMaterials
                .FirstOrDefault(item => item && item.name.StartsWith(AwningPrefix, StringComparison.Ordinal));
            if (material && !EditorUtility.IsPersistent(material)) Object.DestroyImmediate(material);
        }

        internal sealed class DetailMesh
        {
            readonly List<Vector3> vertices = new(), normals = new();
            readonly List<Vector2> uv = new();
            readonly List<int>[] faces = MaterialNames.Select(_ => new List<int>()).ToArray();

            internal void Picture(Vector3 centre, Vector3 normal, float width, float height, Rect tile) =>
                Surface(centre, normal, Vector3.up, width, height, Print, tile);

            internal void Box(Vector3 centre, Vector3 size, int slot)
            {
                var half = size * .5f;
                Surface(centre + Vector3.right * half.x, Vector3.right, Vector3.up, size.z, size.y, slot, FullUV);
                Surface(centre - Vector3.right * half.x, Vector3.left, Vector3.up, size.z, size.y, slot, FullUV);
                Surface(centre + Vector3.forward * half.z, Vector3.forward, Vector3.up, size.x, size.y, slot, FullUV);
                Surface(centre - Vector3.forward * half.z, Vector3.back, Vector3.up, size.x, size.y, slot, FullUV);
                Surface(centre + Vector3.up * half.y, Vector3.up, Vector3.forward, size.x, size.z, slot, FullUV);
                Surface(centre - Vector3.up * half.y, Vector3.down, Vector3.forward, size.x, size.z, slot, FullUV);
            }

            internal void Surface(Vector3 centre, Vector3 normal, Vector3 vertical, float width, float height, int slot, Rect area)
            {
                var x = Vector3.Cross(normal, vertical) * (width * .5f);
                var y = vertical * (height * .5f);
                int start = vertices.Count;
                vertices.AddRange(new[] { centre - x - y, centre + x - y, centre + x + y, centre - x + y });
                normals.AddRange(new[] { normal, normal, normal, normal });
                uv.AddRange(new[] { new Vector2(area.xMin, area.yMin), new Vector2(area.xMax, area.yMin),
                    new Vector2(area.xMax, area.yMax), new Vector2(area.xMin, area.yMax) });
                faces[slot].AddRange(new[] { start, start + 2, start + 1, start, start + 3, start + 2 });
            }

            internal Mesh Create(HideFlags flags, string name = "Pencil building details")
            {
                var mesh = new Mesh { name = name, hideFlags = flags };
                mesh.SetVertices(vertices);
                mesh.SetNormals(normals);
                mesh.SetUVs(0, uv);
                mesh.subMeshCount = faces.Length;
                for (int i = 0; i < faces.Length; i++) mesh.SetTriangles(faces[i], i, false);
                mesh.RecalculateBounds();
                return mesh;
            }
        }
    }
}
