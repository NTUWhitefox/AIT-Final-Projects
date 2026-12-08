using System;
using System.Collections.Generic;
using System.Linq;
using AIT.Riding.Authoring;
using UnityEngine;

namespace AIT.Riding.Editor
{
    internal static class DistrictFacadeDetails
    {
        internal const string ObjectName = "Facade details";
        readonly struct FrontFace
        {
            readonly Vector3 a, b, c;
            internal readonly Vector3 min, max;

            internal FrontFace(Vector3 a, Vector3 b, Vector3 c)
            {
                this.a = a; this.b = b; this.c = c;
                min = Vector3.Min(a, Vector3.Min(b, c));
                max = Vector3.Max(a, Vector3.Max(b, c));
            }

            internal float DepthAt(float x, float y)
            {
                if (x < min.x || x > max.x || y < min.y || y > max.y) return float.NegativeInfinity;
                var ab = b - a;
                var ac = c - a;
                float det = ab.x * ac.y - ab.y * ac.x;
                if (Mathf.Abs(det) < .0001f) return float.NegativeInfinity;
                float dx = x - a.x, dy = y - a.y;
                float u = (dx * ac.y - dy * ac.x) / det;
                float v = (ab.x * dy - ab.y * dx) / det;
                return u >= -.0001f && v >= -.0001f && u + v <= 1.0001f ? a.z + ab.z * u + ac.z * v : float.NegativeInfinity;
            }
        }

        sealed class Frontage
        {
            internal readonly List<FrontFace> faces = new();
            internal readonly List<Bounds> windows = new();

            internal float DepthAt(float x, float y)
            {
                float depth = float.NegativeInfinity;
                foreach (var face in faces) depth = Mathf.Max(depth, face.DepthAt(x, y));
                return depth;
            }
        }

        static readonly Dictionary<(string, float), Frontage> Frontages = new();
        internal static void Clear() => Frontages.Clear();

        internal static void Apply(GameObject house, DistrictBuildingModel model, DistrictBuilding building, HideFlags flags,
            Func<Material, Material> saveMaterial)
        {
            var look = building.facadeAppearance;
            if (look.windows == DistrictFacadeWindows.Original && look.sign == DistrictShopSign.Original) return;
            var key = (building.model, model.DepthAdjustment(building));
            if (!Frontages.TryGetValue(key, out var frontage))
                Frontages[key] = frontage = ReadFrontage(house, model.bounds);

            var details = new DistrictPencilBuilding.DetailMesh();
            int variant = 0;
            foreach (char c in building.id ?? "") variant = (variant * 31 + c) & 0x7fffffff;
            bool added = false;
            if (model.HasFacadeWindows && look.windows != DistrictFacadeWindows.Original)
                foreach (var window in frontage.windows)
                {
                    int bay = Mathf.RoundToInt(window.center.x / 2.2f);
                    if ((bay + variant) % 3 == 0) continue;
                    var top = window.center;
                    top.y = window.max.y + .075f;
                    top.z += .19f;
                    if (look.windows == DistrictFacadeWindows.Hoods)
                    {
                        details.Box(top, new Vector3(window.size.x + .17f, .095f, .44f), DistrictPencilBuilding.Sill);
                        details.Box(top + Vector3.forward * .215f, new Vector3(window.size.x + .17f, .105f, .043f),
                            DistrictPencilBuilding.Frame);
                    }
                    else
                    {
                        var centre = window.center + Vector3.forward * .074f;
                        for (int i = -1; i <= 1; i++)
                            details.Box(centre + Vector3.right * (i * window.size.x * .25f),
                                new Vector3(.051f, window.size.y * .91f, .059f), DistrictPencilBuilding.Frame);
                        details.Box(centre, new Vector3(window.size.x * .93f, .042f, .060f), DistrictPencilBuilding.Frame);
                    }
                    added = true;
                }

            if (model.HasShopFront && look.sign != DistrictShopSign.Original)
            {
                bool blade = look.sign == DistrictShopSign.Blade;
                float width = Mathf.Min(2.45f, model.bounds.size.x * .37f);
                float centreX = model.key == "tb_kanban_shop_2f_01" ? 0 : model.bounds.min.x + width * .8f;
                float x = blade ? model.bounds.max.x - .80f : centreX;
                float y = blade ? 4.43f : (model.HasFacadeWindows ? 3.88f : 3.60f);
                float depth = frontage.DepthAt(x, y);
                if (!float.IsFinite(depth))
                {
                    x -= .31f;
                    y -= .19f;
                    depth = frontage.DepthAt(x, y);
                }
                if (float.IsFinite(depth))
                {
                    if (blade)
                    {
                        var at = new Vector3(x, y, depth + .32f);
                        details.Box(at + new Vector3(0, .34f, -.19f), new Vector3(.075f, .095f, .40f), DistrictPencilBuilding.Sill);
                        details.Box(at, new Vector3(.11f, .94f, .45f), DistrictPencilBuilding.Frame);
                        var tile = DistrictPencilBuilding.Tile(4 + variant % 2, .33f);
                        details.Picture(at - Vector3.right * .057f, Vector3.left, .405f, .89f, tile);
                        details.Picture(at + Vector3.right * .057f, Vector3.right, .405f, .89f, tile);
                    }
                    else
                    {
                        depth = Mathf.Max(depth, frontage.DepthAt(x - width * .40f, y), frontage.DepthAt(x + width * .40f, y));
                        var at = new Vector3(x, y, depth + .074f);
                        details.Box(at, new Vector3(width, .47f, .17f), DistrictPencilBuilding.Frame);
                        details.Picture(at + Vector3.forward * .087f, Vector3.forward, width - .05f, .43f,
                            DistrictPencilBuilding.Tile(variant % 4));
                    }
                    added = true;
                }
            }

            if (!added) return;
            var visual = new GameObject(ObjectName, typeof(MeshFilter), typeof(MeshRenderer)) { hideFlags = flags };
            visual.transform.SetParent(house.transform, false);
            visual.GetComponent<MeshFilter>().sharedMesh = details.Create(flags, ObjectName);
            visual.GetComponent<MeshRenderer>().sharedMaterials = saveMaterial != null
                ? Enumerable.Range(0, DistrictPencilBuilding.MaterialCount).Select(i => saveMaterial(DistrictPencilBuilding.MakeMaterial(i))).ToArray()
                : DistrictPencilBuilding.GetPreviewMaterials();
        }

        static Frontage ReadFrontage(GameObject house, Bounds bounds)
        {
            var frontage = new Frontage();
            foreach (var filter in house.GetComponentsInChildren<MeshFilter>())
            {
                var mesh = filter.sharedMesh;
                if (!mesh) continue;
                var matrix = house.transform.worldToLocalMatrix * filter.transform.localToWorldMatrix;
                var vertices = mesh.vertices.Select(matrix.MultiplyPoint3x4).ToArray();
                var materials = filter.GetComponent<MeshRenderer>().sharedMaterials;
                for (int slot = 0; slot < mesh.subMeshCount; slot++)
                {
                    bool glass = slot < materials.Length && materials[slot] && materials[slot].name == "Kobo_palette32_WindowGlow";
                    var indices = mesh.GetTriangles(slot);
                    for (int i = 0; i < indices.Length; i += 3)
                    {
                        var a = vertices[indices[i]]; var b = vertices[indices[i + 1]]; var c = vertices[indices[i + 2]];
                        var normal = Vector3.Cross(b - a, c - a).normalized;
                        if (normal.z < .95f) continue;
                        var face = new FrontFace(a, b, c);
                        if (face.min.z < bounds.max.z - 2.7f) continue;
                        if (face.min.y <= 4.88f && face.max.y >= 3.35f) frontage.faces.Add(face);
                        var size = face.max - face.min;
                        if (!glass || face.min.y < 4.25f || size.x is < .47f or > 3.25f || size.y is < .45f or > 2.50f || size.z > .02f)
                            continue;
                        var candidate = new Bounds((face.max + face.min) * .5f, size);
                        if (!frontage.windows.Any(existing => (existing.center - candidate.center).sqrMagnitude < .0324f))
                            frontage.windows.Add(candidate);
                    }
                }
            }
            return frontage;
        }
    }
}
