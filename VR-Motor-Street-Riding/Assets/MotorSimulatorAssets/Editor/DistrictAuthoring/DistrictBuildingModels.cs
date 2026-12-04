using System.Collections.Generic;
using System.Linq;
using AIT.Riding.Authoring;
using UnityEditor;
using UnityEngine;

namespace AIT.Riding.Editor
{
    internal sealed class DistrictBuildingModel
    {
        const string LocalAssets = "Assets/MotorSimulatorAssets/BuildingComparisonLocal/";
        const string Kobo = LocalAssets + "Prefabs/Kobo/";
        const string Apartments = LocalAssets + "NavigationDistrict/";
        static DistrictBuildingModel[] catalog;
        static readonly Bounds MissingBounds = new(Vector3.up * .75f, new Vector3(1.5f, 1.5f, 1.5f));

        internal static DistrictBuildingModel[] Catalog => catalog ??= new[]
        {
            new DistrictBuildingModel("JoinedApartment", "三層雙併公寓", Apartments),
            new DistrictBuildingModel("JoinedApartmentThree", "三層公寓 · 三列窗", Apartments, ".fbx"),
            new DistrictBuildingModel(DistrictCornerBuilding.Key, "雙面窗轉角樓"),
            new DistrictBuildingModel("tb_shop_house_3f_01", "三層店住"),
            new DistrictBuildingModel("tb_shop_house_3f_01_c", "三層店住 · C 版"),
            new DistrictBuildingModel("tb_kanban_shop_2f_01", "兩層街角店面"),
            new DistrictBuildingModel("tb_house_modern_2f_01", "兩層住宅"),
            new DistrictBuildingModel("tb_wooden_apartment_2f_01", "兩層外梯公寓"),
            new DistrictBuildingModel("tb_danchi_4f_01", "四層長排公寓"),
            new DistrictBuildingModel("tb_mansion_5f_01", "五層公寓"),
            new DistrictBuildingModel("tb_pencil_building_6f_01", "六層窄面樓"),
            new DistrictBuildingModel("tb_mansion_10f_01", "十層住宅大樓"),
            new DistrictBuildingModel("tb_tower_mansion_24f_01", "高層住宅塔樓"),
            new DistrictBuildingModel("tb_warehouse_workshop_01", "小型廠房")
        };

        internal readonly string key, label;
        internal readonly GameObject prefab;
        internal readonly Bounds bounds;
        readonly MeshRenderer[] renderers;
        readonly Vector3 origin;
        internal Texture2D Thumbnail { get; private set; }
        internal bool IsCorner => key == DistrictCornerBuilding.Key;
        internal bool Available => IsCorner || (prefab && renderers.Length > 0);

        DistrictBuildingModel(string key, string label, string folder = Kobo, string extension = ".prefab")
        {
            this.key = key;
            this.label = label;
            if (IsCorner)
            {
                bounds = new DistrictCornerBuilding(DistrictCornerBuildingSize.Default).bounds;
                return;
            }
            prefab = AssetDatabase.LoadAssetAtPath<GameObject>(folder + key + extension);
            renderers = prefab ? prefab.GetComponentsInChildren<MeshRenderer>()
                .Where(renderer => renderer.enabled && renderer.TryGetComponent<MeshFilter>(out var filter) && filter.sharedMesh)
                .ToArray() : System.Array.Empty<MeshRenderer>();
            if (renderers.Length == 0) { bounds = MissingBounds; return; }

            var root = prefab.transform;
            var sourceSpace = Matrix4x4.Scale(root.localScale) * root.worldToLocalMatrix;
            var outline = new Bounds();
            bool first = true;
            foreach (var renderer in renderers)
            {
                var mesh = renderer.GetComponent<MeshFilter>().sharedMesh.bounds;
                var matrix = sourceSpace * renderer.localToWorldMatrix;
                for (int i = 0; i < 8; i++)
                {
                    var corner = new Vector3((i & 1) == 0 ? mesh.min.x : mesh.max.x,
                        (i & 2) == 0 ? mesh.min.y : mesh.max.y, (i & 4) == 0 ? mesh.min.z : mesh.max.z);
                    var point = matrix.MultiplyPoint3x4(corner);
                    if (first) { outline = new Bounds(point, Vector3.zero); first = false; }
                    else outline.Encapsulate(point);
                }
            }
            origin = new Vector3(outline.center.x, outline.min.y, outline.center.z);
            bounds = new Bounds(outline.center - origin, outline.size);
        }

        internal static DistrictBuildingModel Find(string key) => Catalog.FirstOrDefault(model => model.key == key);
        internal static void Invalidate()
        {
            if (catalog != null)
                foreach (var model in catalog)
                    if (model.Thumbnail) Object.DestroyImmediate(model.Thumbnail);
            catalog = null;
            DistrictCornerBuilding.ClearPreviewMaterials();
        }
        internal static Bounds BoundsOf(DistrictBuildingModel model, DistrictBuilding building = null) =>
            model?.IsCorner == true && building != null ? new DistrictCornerBuilding(building.corner).bounds : model?.bounds ?? MissingBounds;

        internal static Quaternion Rotation(float yaw) => Quaternion.Euler(0, yaw, 0);

        internal static void SetPose(Transform visual, DistrictBuilding building) =>
            visual.SetPositionAndRotation(DistrictGeometry.World(building.point), Rotation(building.yaw));

        internal static bool Hit(Ray ray, DistrictBuilding building, out float distance)
        {
            var rotation = Quaternion.Inverse(Rotation(building.yaw));
            var local = new Ray(rotation * (ray.origin - DistrictGeometry.World(building.point)), rotation * ray.direction);
            var model = Find(building.model);
            return model?.IsCorner == true ? new DistrictCornerBuilding(building.corner).Hit(local, out distance) :
                BoundsOf(model).IntersectRay(local, out distance);
        }

        internal void RenderThumbnail()
        {
            if (Thumbnail || !Available) return;
            var preview = new PreviewRenderUtility();
            Mesh temporary = null;
            try
            {
                var visual = CreateVisual(null, label, HideFlags.HideAndDontSave);
                if (IsCorner) temporary = visual.GetComponent<MeshFilter>().sharedMesh;
                preview.AddSingleGO(visual);
                preview.ambientColor = new Color(.58f, .60f, .64f);
                preview.lights[0].transform.rotation = Quaternion.Euler(42, -24, 0);
                preview.lights[0].intensity = 1.12f;
                var camera = preview.camera;
                var outward = new Vector3(.67f, .40f, 1).normalized;
                var facing = Quaternion.LookRotation(-outward);
                float radius = bounds.extents.magnitude;
                camera.transform.SetPositionAndRotation(bounds.center + outward * (radius * 2.5f), facing);
                camera.nearClipPlane = .01f;
                camera.farClipPlane = radius * 5;
                camera.orthographic = true;
                camera.orthographicSize = 1.10f * Mathf.Max(Extent(facing * Vector3.right), Extent(facing * Vector3.up));
                preview.BeginStaticPreview(new Rect(0, 0, 160, 160));
                preview.Render(allowScriptableRenderPipeline: true, updatefov: false);
                Thumbnail = preview.EndStaticPreview();
                Thumbnail.hideFlags = HideFlags.HideAndDontSave;
            }
            finally
            {
                preview.Cleanup();
                if (temporary) Object.DestroyImmediate(temporary);
            }

            float Extent(Vector3 axis) => Vector3.Dot(bounds.extents,
                new Vector3(Mathf.Abs(axis.x), Mathf.Abs(axis.y), Mathf.Abs(axis.z)));
        }

        internal GameObject CreateVisual(Transform parent, string name, HideFlags flags = HideFlags.None, DistrictBuilding building = null)
        {
            if (IsCorner) return new DistrictCornerBuilding(building?.corner ?? DistrictCornerBuildingSize.Default).Create(parent, name, flags);
            var house = new GameObject(name) { hideFlags = flags };
            house.transform.SetParent(parent, false);
            var content = new GameObject(prefab.name) { hideFlags = flags };
            content.transform.SetParent(house.transform, false);
            content.transform.localPosition = -origin;
            content.transform.localScale = prefab.transform.localScale;
            var copied = new Dictionary<Transform, Transform> { [prefab.transform] = content.transform };
            foreach (var source in renderers)
            {
                var part = CopyTransform(source.transform).gameObject;
                part.AddComponent<MeshFilter>().sharedMesh = source.GetComponent<MeshFilter>().sharedMesh;
                var renderer = part.AddComponent<MeshRenderer>();
                renderer.sharedMaterials = source.sharedMaterials;
                renderer.shadowCastingMode = source.shadowCastingMode;
                renderer.receiveShadows = source.receiveShadows;
            }
            return house;

            Transform CopyTransform(Transform source)
            {
                if (copied.TryGetValue(source, out var existing)) return existing;
                var targetParent = CopyTransform(source.parent);
                var part = new GameObject(source.name) { hideFlags = flags };
                var target = part.transform;
                target.SetParent(targetParent, false);
                target.SetLocalPositionAndRotation(source.localPosition, source.localRotation);
                target.localScale = source.localScale;
                copied.Add(source, target);
                return target;
            }
        }

        internal static void DestroyPreview(GameObject visual)
        {
            if (!visual) return;
            if (visual.TryGetComponent<MeshFilter>(out var filter) && filter.sharedMesh && !EditorUtility.IsPersistent(filter.sharedMesh))
                Object.DestroyImmediate(filter.sharedMesh);
            Object.DestroyImmediate(visual);
        }
    }
}
