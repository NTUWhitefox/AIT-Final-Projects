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
        const string Site = "Assets/MotorSimulatorAssets/Models/ConstructionSite/";
        const string Vehicles = "Assets/MotorSimulatorAssets/Models/ParkedVehicles/";
        const string Plants = "Assets/MotorSimulatorAssets/Models/DistrictPlants/";
        internal enum Category { Building, Construction, Vehicle, Plant }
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
            new DistrictBuildingModel(DistrictPencilBuilding.Key, "六層窄面樓"),
            new DistrictBuildingModel("tb_mansion_10f_01", "十層住宅大樓"),
            new DistrictBuildingModel("tb_tower_mansion_24f_01", "十五層住宅塔樓", Apartments, ".fbx", assetName: "TowerApartment15"),
            new DistrictBuildingModel("tb_warehouse_workshop_01", "小型廠房"),
            new DistrictBuildingModel("FenceMeshSkirt", "綠框半網圍籬", Site),
            new DistrictBuildingModel("FenceWhiteMesh", "白色高鐵絲網", Site),
            new DistrictBuildingModel("FenceSolid", "綠色實心圍板", Site),
            new DistrictBuildingModel("ExcavatedSoil", "工地土堆", Site),
            new DistrictBuildingModel("StackedDrainPipes", "堆放水管", Site),
            new DistrictBuildingModel("ParkedSedan", "三廂轎車", Vehicles),
            new DistrictBuildingModel("ParkedHatchback", "都會掀背車", Vehicles),
            new DistrictBuildingModel("ParkedSUV", "小型休旅車", Vehicles),
            new DistrictBuildingModel("ParkedBoxTruck", "廂型小貨車", Vehicles),
            new DistrictBuildingModel("ParkedMinibus", "社區小巴", Vehicles),
            new DistrictBuildingModel("ParkedBicycle", "城市腳踏車", Vehicles, supportsLivery: false),
            new DistrictBuildingModel("ParkedScooter", "通勤速克達", Vehicles, supportsLivery: false),
            new DistrictBuildingModel("ParkedVan", "短軸商用廂車", Vehicles),
            new DistrictBuildingModel("ParkedPickup", "平板小貨車", Vehicles),
            new DistrictBuildingModel("TreeRain", "榕樹 · 開展樹冠", Plants),
            new DistrictBuildingModel("TreeColumn", "窄冠行道樹", Plants),
            new DistrictBuildingModel("TreeAutumn", "街角小喬木", Plants),
            new DistrictBuildingModel("PlanterBroad", "陶盆闊葉植栽", Plants),
            new DistrictBuildingModel("PlanterFlowers", "圓盆花灌木", Plants),
            new DistrictBuildingModel("PlanterTrough", "長形水泥花槽", Plants),
            new DistrictBuildingModel("PocketPlanting", "低矮街角花圃", Plants)
        };

        internal readonly string key, label;
        internal readonly Category category;
        internal readonly bool supportsLivery;
        internal readonly GameObject prefab;
        internal readonly Bounds bounds;
        readonly MeshRenderer[] renderers;
        readonly Vector3 origin;
        internal Texture2D Thumbnail { get; private set; }
        internal bool IsCorner => key == DistrictCornerBuilding.Key;
        internal bool IsPencil => key == DistrictPencilBuilding.Key;
        internal bool HasShopFront => key is "JoinedApartment" or "JoinedApartmentThree" or
            "tb_shop_house_3f_01" or "tb_shop_house_3f_01_c" or "tb_kanban_shop_2f_01";
        internal bool HasFacadeWindows => key is "JoinedApartment" or "JoinedApartmentThree" or "tb_shop_house_3f_01" or
            "tb_shop_house_3f_01_c" or "tb_danchi_4f_01" or "tb_mansion_5f_01";
        internal bool SupportsDepth => key is "JoinedApartment" or "JoinedApartmentThree" or
            "tb_shop_house_3f_01" or "tb_shop_house_3f_01_c";
        internal const float MinDepthAdjustment = -2f, MaxDepthAdjustment = 2.5f;
        internal bool Available => IsCorner || (prefab && renderers.Length > 0);

        DistrictBuildingModel(string key, string label, string folder = Kobo, string extension = ".prefab",
            bool supportsLivery = true, string assetName = null)
        {
            this.key = key;
            this.label = label;
            category = folder == Vehicles ? Category.Vehicle : folder == Site ? Category.Construction :
                folder == Plants ? Category.Plant : Category.Building;
            this.supportsLivery = category == Category.Vehicle && supportsLivery;
            if (IsCorner)
            {
                bounds = new DistrictCornerBuilding(DistrictCornerBuildingSize.Default).bounds;
                return;
            }
            prefab = AssetDatabase.LoadAssetAtPath<GameObject>(folder + (assetName ?? key) + extension);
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
        internal Color DefaultPaint => renderers.SelectMany(renderer => renderer.sharedMaterials)
            .FirstOrDefault(DistrictVehiclePaint.IsPaint)?.color ?? (Color)DistrictVehicleAppearance.Default.colour;
        internal static void Invalidate()
        {
            if (catalog != null)
                foreach (var model in catalog)
                    if (model.Thumbnail) Object.DestroyImmediate(model.Thumbnail);
            catalog = null;
            DistrictCornerBuilding.ClearPreviewMaterials();
            DistrictPencilBuilding.ClearPreviewMaterials();
            DistrictFacadeDetails.Clear();
        }
        internal float DepthAdjustment(DistrictBuilding building) => SupportsDepth && building != null &&
            float.IsFinite(building.depthAdjustment)
                ? Mathf.Clamp(building.depthAdjustment, MinDepthAdjustment, MaxDepthAdjustment) : 0;

        internal static Bounds BoundsOf(DistrictBuildingModel model, DistrictBuilding building = null)
        {
            if (model == null) return MissingBounds;
            if (model.IsCorner && building != null) return new DistrictCornerBuilding(building.corner).bounds;
            var adjusted = model.bounds;
            adjusted.SetMinMax(adjusted.min - Vector3.forward * model.DepthAdjustment(building), adjusted.max);
            return adjusted;
        }

        internal static Quaternion Rotation(float yaw) => Quaternion.Euler(0, yaw, 0);

        internal static void SetPose(Transform visual, DistrictBuilding building) =>
            visual.SetPositionAndRotation(DistrictGeometry.World(building.point), Rotation(building.yaw));

        internal static bool Hit(Ray ray, DistrictBuilding building, out float distance)
        {
            var rotation = Quaternion.Inverse(Rotation(building.yaw));
            var local = new Ray(rotation * (ray.origin - DistrictGeometry.World(building.point)), rotation * ray.direction);
            var model = Find(building.model);
            return model?.IsCorner == true ? new DistrictCornerBuilding(building.corner).Hit(local, out distance) :
                BoundsOf(model, building).IntersectRay(local, out distance);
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

        internal GameObject CreateVisual(Transform parent, string name, HideFlags flags = HideFlags.None,
            DistrictBuilding building = null, System.Func<Material, Material> saveMaterial = null)
        {
            if (IsCorner) return new DistrictCornerBuilding(building?.corner ?? DistrictCornerBuildingSize.Default)
                .Create(parent, name, flags, building?.cornerAppearance ?? default, saveMaterial);
            var house = new GameObject(name) { hideFlags = flags };
            house.transform.SetParent(parent, false);
            var content = new GameObject(prefab.name) { hideFlags = flags };
            content.transform.SetParent(house.transform, false);
            content.transform.localPosition = -origin;
            content.transform.localScale = prefab.transform.localScale;
            var copied = new Dictionary<Transform, Transform> { [prefab.transform] = content.transform };
            float depth = DepthAdjustment(building);
            foreach (var source in renderers)
            {
                var part = CopyTransform(source.transform).gameObject;
                var mesh = source.GetComponent<MeshFilter>().sharedMesh;
                var toHouse = house.transform.worldToLocalMatrix * part.transform.localToWorldMatrix;
                part.AddComponent<MeshFilter>().sharedMesh = depth == 0 ? mesh : StretchSideWall(mesh, toHouse, depth, flags);
                var renderer = part.AddComponent<MeshRenderer>();
                renderer.sharedMaterials = source.sharedMaterials;
                renderer.shadowCastingMode = source.shadowCastingMode;
                renderer.receiveShadows = source.receiveShadows;
            }
            if (category == Category.Vehicle && building != null)
            {
                var paint = building.vehicle;
                if (!supportsLivery) paint.livery = DistrictVehicleLivery.Plain;
                DistrictVehiclePaint.Apply(house, paint, saveMaterial);
            }
            if (IsPencil && building != null) DistrictPencilBuilding.Apply(house, building, flags, saveMaterial);
            if (category == Category.Building && building != null)
            {
                DistrictFacadePaint.Apply(house, building.wallTint, building.facadeAppearance.finish, building.facadeAppearance.repaintWall,
                    HasShopFront ? building.facadeAppearance.shopTrim : default, bounds.max.z, saveMaterial);
                if (HasFacadeWindows || HasShopFront) DistrictFacadeDetails.Apply(house, this, building, flags, saveMaterial);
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

        static Mesh StretchSideWall(Mesh source, Matrix4x4 toHouse, float depth, HideFlags flags)
        {
            // The shop-house family shares this blank strip. The ground-floor
            // frontage stays fixed and every feature behind the strip moves together.
            const float rearEdge = 1.55f, frontEdge = 4.15f;
            var mesh = Object.Instantiate(source);
            mesh.name = source.name;
            mesh.hideFlags = flags;
            var vertices = mesh.vertices;
            var change = toHouse.inverse.MultiplyVector(Vector3.back * depth);
            for (int i = 0; i < vertices.Length; i++)
            {
                float z = toHouse.MultiplyPoint3x4(vertices[i]).z;
                vertices[i] += change * (1 - Mathf.InverseLerp(rearEdge, frontEdge, z));
            }
            mesh.vertices = vertices;
            mesh.RecalculateBounds();
            return mesh;
        }

        internal static void DestroyPreview(GameObject visual)
        {
            if (!visual) return;
            DistrictVehiclePaint.DestroyPreviewPaint(visual);
            DistrictFacadePaint.Cleanup(visual);
            DistrictPencilBuilding.DestroyAwningPreview(visual);
            if (visual.GetComponent<MeshRenderer>()) DistrictCornerBuilding.DestroyWallPreview(visual);
            foreach (var mesh in visual.GetComponentsInChildren<MeshFilter>().Select(filter => filter.sharedMesh)
                .Where(mesh => mesh && !EditorUtility.IsPersistent(mesh)).Distinct())
                Object.DestroyImmediate(mesh);
            Object.DestroyImmediate(visual);
        }
    }
}
