// Offline import and human-scale reference for the combined Kobo apartments.
using System;
using System.Linq;
using AIT.Riding;
using AIT.Riding.Editor;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

public sealed partial class NavigationDistrictBuilder
{
    const string ApartmentName = "JoinedApartment";
    const float SquareMetresPerPing = 400f / 121f;
    Transform referenceApartment;
    string apartmentScaleReport;

    static Transform Part(Transform house, string name) =>
        house.GetComponentsInChildren<Transform>(true).Single(part => part.name == name);

    Building PrepareJoinedApartment()
    {
        string path = Root + "/" + ApartmentName + ".fbx";
        var importer = (ModelImporter)AssetImporter.GetAtPath(path);
        if (!importer) throw new InvalidOperationException("Joined apartment FBX was not generated");
        importer.useFileScale = true;
        importer.preserveHierarchy = true;
        importer.importAnimation = false;
        importer.materialImportMode = ModelImporterMaterialImportMode.ImportStandard;
        importer.materialName = ModelImporterMaterialName.BasedOnMaterialName;
        importer.materialLocation = ModelImporterMaterialLocation.InPrefab;
        importer.SaveAndReimport();

        var root = Object.Instantiate(AssetDatabase.LoadAssetAtPath<GameObject>(path));
        root.name = "Kobo three-storey apartment, shared stair";
        foreach (var renderer in root.GetComponentsInChildren<MeshRenderer>())
            renderer.sharedMaterials = renderer.sharedMaterials.Select(source =>
            {
                string key = source.name.Split('.')[0];
                string materialPath = "Assets/MotorSimulatorAssets/BuildingComparisonLocal/Generated/Kobo_" + key + ".mat";
                var material = AssetDatabase.LoadAssetAtPath<Material>(materialPath);
                if (!material) throw new InvalidOperationException("Missing Kobo material for " + key);
                return material;
            }).ToArray();
        var footprint = root.AddComponent<BoxCollider>();
        var origin = Part(root.transform, "Floor datum 0").position;
        var across = Part(root.transform, "Shell end").position - origin;
        var depth = Part(root.transform, "Shell rear").position - origin;
        float firstRise = Part(root.transform, "Floor datum 1").position.y - origin.y;
        float secondRise = Part(root.transform, "Floor datum 2").position.y - origin.y - firstRise;
        float door = Part(root.transform, "Stair doorway head").position.y - Part(root.transform, "Shared stair entrance").position.y;
        float floorArea = across.magnitude * depth.magnitude;
        if (Mathf.Abs(firstRise - 3) > .01f || Mathf.Abs(secondRise - 3) > .01f ||
            Mathf.Abs(door - 2.1f) > .01f || floorArea / SquareMetresPerPing < 20 || floorArea / SquareMetresPerPing > 40)
            throw new InvalidOperationException($"Combined apartment scale is out of bounds: {firstRise:F2}/{secondRise:F2} m levels; {floorArea:F1} m2");
        if (Vector3.Dot(depth.normalized, root.transform.forward) > -.99f)
            throw new InvalidOperationException("Apartment entrance must face local +Z");
        var roof = new Bounds(origin, Vector3.zero);
        foreach (var renderer in root.GetComponentsInChildren<MeshRenderer>()) roof.Encapsulate(renderer.bounds);
        var collisionCenter = origin + (across + depth) / 2;
        collisionCenter.y = (roof.max.y + origin.y) / 2;
        footprint.center = root.transform.InverseTransformPoint(collisionCenter);
        footprint.size = new Vector3(across.magnitude, roof.max.y - origin.y, depth.magnitude);
        PrefabUtility.SaveAsPrefabAsset(root, Root + "/" + ApartmentName + ".prefab");
        Object.DestroyImmediate(root);
        apartmentScaleReport = $"Joined apartment shell {across.magnitude:F2} x {depth.magnitude:F2} m; about {floorArea:F0} m2 ({floorArea / SquareMetresPerPing:F1} ping) per full floor, exterior estimate. " +
            $"Floor datums {firstRise:F2}/{secondRise:F2} m apart, one {door:F2} m shared entry and two ground-floor shop bays.";
        return new Building(ApartmentName, Root + "/");
    }

    void CaptureApartmentScale(RideTestSession session)
    {
        if (!referenceApartment) throw new InvalidOperationException("No joined street apartment for scale review");
        var origin = Part(referenceApartment, "Floor datum 0").position;
        var forward = referenceApartment.forward;
        var across = (Part(referenceApartment, "Shell end").position - origin).normalized;
        var nav = session.gameObject.scene;
        var source = EditorSceneManager.OpenScene(RideScenes.KoboTrafficPath, OpenSceneMode.Additive);
        GameObject adult, bike;
        float originalAdultHeight, originalHelmetHeight;
        try
        {
            var sourceRoot = source.GetRootGameObjects();
            var pedestrian = sourceRoot.SelectMany(root => root.GetComponentsInChildren<CityPedestrian>())
                .First(actor => actor.animationPlayer.name == "StreetMale");
            var scooter = sourceRoot.SelectMany(root => root.GetComponentsInChildren<CityTrafficVehicle>())
                .Single(actor => actor.steeringAssembly);
            originalAdultHeight = SkinnedBounds(pedestrian.animationPlayer.gameObject).size.y;
            originalHelmetHeight = scooter.GetComponentsInChildren<MeshRenderer>().Single(render => render.name == "Helmet")
                .bounds.max.y - scooter.transform.position.y;
            adult = Object.Instantiate(pedestrian.animationPlayer.gameObject);
            bike = Object.Instantiate(scooter.gameObject);
            SceneManager.MoveGameObjectToScene(adult, nav);
            SceneManager.MoveGameObjectToScene(bike, nav);
        }
        finally { EditorSceneManager.CloseScene(source, true); }

        var actorLine = origin + forward * 3.3f;
        actorLine.y = referenceApartment.position.y + .003f;
        var rotation = Quaternion.LookRotation(forward);
        adult.transform.SetPositionAndRotation(actorLine + across * 4.8f, rotation);
        var adultBounds = SkinnedBounds(adult);
        adult.transform.position += Vector3.up * (actorLine.y - adultBounds.min.y);
        bike.transform.SetPositionAndRotation(actorLine + across * 8.15f, Quaternion.LookRotation(across));
        var helmet = bike.GetComponentsInChildren<MeshRenderer>().Single(render => render.name == "Helmet");
        float helmetHeight = helmet.bounds.max.y - actorLine.y;
        float seatedEye = session.settingsTemplate.seatedEyePosition.y;
        if (adultBounds.size.y < 1.55f || adultBounds.size.y > 1.95f ||
            Mathf.Abs(adultBounds.size.y - originalAdultHeight) > .015f || Mathf.Abs(helmetHeight - originalHelmetHeight) > .015f)
            throw new InvalidOperationException($"Reference transform changed heights: adult {originalAdultHeight:F3}/{adultBounds.size.y:F3} m, helmet {originalHelmetHeight:F3}/{helmetHeight:F3} m");

        var ruler = actorLine + across * 3.05f;
        for (int i = 0; i < 6; i++)
            Box(null, "Half-metre reference", ruler + Vector3.up * (.25f + i * .5f),
                new Vector3(.19f, .5f, .19f), Material(i % 2 == 0 ? "White" : "SignalMetal"));
        Box(null, "Seated eye datum", ruler + Vector3.up * seatedEye,
            new Vector3(.49f, .032f, .23f), Material("Yellow"));
        Vector3 camera = actorLine + forward * 7.6f + across * 6.5f + Vector3.up * seatedEye;
        Vector3 target = origin + across * 6.5f + Vector3.up * 4.2f;
        UrbanVehiclePreviewBuilder.Capture("../NavigationDistrict/apartment-scale.png", camera, target, 64);
        System.IO.File.AppendAllLines(Output + "/authoring.txt", new[]
        {
            apartmentScaleReport,
            $"Scale image: adult {adultBounds.size.y:F2} m, helmeted seated NPC {helmetHeight:F2} m, desktop riding eye {seatedEye:F2} m above the road."
        });
    }

    static Bounds SkinnedBounds(GameObject actor)
    {
        var mesh = new Mesh();
        bool first = true;
        var bounds = new Bounds();
        try
        {
            foreach (var renderer in actor.GetComponentsInChildren<SkinnedMeshRenderer>())
            {
                renderer.BakeMesh(mesh, true);
                foreach (var vertex in mesh.vertices)
                {
                    var point = renderer.transform.TransformPoint(vertex);
                    if (first) { bounds = new Bounds(point, Vector3.zero); first = false; }
                    else bounds.Encapsulate(point);
                }
            }
        }
        finally { Object.DestroyImmediate(mesh); }
        if (first) throw new InvalidOperationException("No visible adult reference mesh");
        return bounds;
    }
}
