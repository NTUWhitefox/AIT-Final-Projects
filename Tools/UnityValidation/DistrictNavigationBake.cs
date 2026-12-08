using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AIT.Riding;
using AIT.Riding.Authoring;
using AIT.Riding.Editor;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

internal static class DistrictNavigationBake
{
    internal static void Build(GameObject district, RideTestSession session, DistrictGeometry geometry,
        IReadOnlyList<DistrictBuilding> buildings, RideNavigationGraph graph, string output)
    {
        const float margin = 13;
        var roads = session.roadNetwork.authoredRoadAreas;
        var map = district.AddComponent<RideDistrictMap>();
        session.districtMap = map;
        map.worldBounds = Rect.MinMaxRect(roads.Min(area => area.bounds.xMin) - margin, roads.Min(area => area.bounds.yMin) - margin,
            roads.Max(area => area.bounds.xMax) + margin, roads.Max(area => area.bounds.yMax) + margin);
        map.laneSegmentEndpoints = LaneSegments(geometry);
        map.mapTexture = RenderMap(map.worldBounds, roads, buildings, output);
        if (graph.stops.Length > 0)
            map.teleportPoints = graph.stops.Select(stop => NavigationPin(stop, graph)).ToArray();
        else
            map.teleportPoints = geometry.roads.Take(18).Select(road => road.curve.AtDistance(
                (road.sections[0].distance + road.sections[^1].distance) / 2))
                .Select(section => new RideDistrictMap.TeleportPoint
                {
                    position = World(section.point), yaw = Quaternion.LookRotation(World(section.forward)).eulerAngles.y
                }).Where(point => session.roadNetwork.IsDrivable(point.position, .65f)).ToArray();
        if (graph.stops.Length < 2) return;

        var trial = session.gameObject.AddComponent<RideNavigationTrial>();
        trial.graph = graph;
        var presentation = session.GetComponent<RidePresentation>();
        // The published original cockpit already contains both size-checked phone mounts.
        var template = EditorSceneManager.OpenScene(RideScenes.NavigationDistrictPath, OpenSceneMode.Additive);
        try
        {
            var source = template.GetRootGameObjects().Select(root => root.GetComponent<RideNavigationTrial>()).Single(value => value);
            trial.leftPhone = Object.Instantiate(source.leftPhone, presentation.handlebars, false);
            trial.rightPhone = Object.Instantiate(source.rightPhone, presentation.handlebars, false);
            trial.leftPhone.name = source.leftPhone.name;
            trial.rightPhone.name = source.rightPhone.name;
        }
        finally { EditorSceneManager.CloseScene(template, true); }
    }

    static Vector3[] LaneSegments(DistrictGeometry geometry)
    {
        var segments = new List<Vector3>();
        foreach (var road in geometry.roads)
            foreach (bool forward in new[] { true, false })
            {
                int direction = forward ? 1 : -1;
                int lanes = road.street.Shared ? 1 : road.street.LaneCount / 2;
                for (int lane = 1; lane <= lanes; lane++)
                {
                    Vector3? previous = null;
                    for (int i = 0; i < road.sections.Length; i++)
                    {
                        var section = road.sections[forward ? i : road.sections.Length - 1 - i];
                        float offset = road.street.Shared ? section.width * .22f : road.street.LaneWidth(section.width) * (lane - .5f);
                        var next = World(section.At(offset * direction));
                        if (previous.HasValue && (previous.Value - next).sqrMagnitude > .002f)
                        {
                            segments.Add(previous.Value);
                            segments.Add(next);
                        }
                        previous = next;
                    }
                }
            }
        return segments.ToArray();
    }

    static RideDistrictMap.TeleportPoint NavigationPin(RideNavigationGraph.Stop stop, RideNavigationGraph graph)
    {
        var points = graph.lanes[stop.forwardLane].path;
        int index = Mathf.Clamp(points.Length / 2, 1, points.Length - 2);
        return new RideDistrictMap.TeleportPoint
        {
            position = stop.position,
            yaw = Quaternion.LookRotation(points[index + 1] - points[index - 1]).eulerAngles.y
        };
    }

    static Texture2D RenderMap(Rect bounds, CityRoadArea[] roads, IReadOnlyList<DistrictBuilding> buildings, string output)
    {
        const int resolution = 1200;
        int width = Mathf.Max(16, Mathf.RoundToInt(resolution * bounds.width / Mathf.Max(bounds.width, bounds.height)));
        int height = Mathf.Max(16, Mathf.RoundToInt(resolution * bounds.height / Mathf.Max(bounds.width, bounds.height)));
        float dx = bounds.width / width, dz = bounds.height / height;
        var pixels = Enumerable.Repeat(new Color32(34, 50, 57, 255), width * height).ToArray();
        foreach (var building in buildings)
        {
            var model = DistrictBuildingModel.Find(building.model);
            if (model == null || model.category == DistrictBuildingModel.Category.Vehicle) continue;
            var box = DistrictBuildingModel.BoundsOf(model, building);
            var outline = model.IsCorner ? new DistrictCornerBuilding(building.corner).footprint :
                new[] { new Vector2(box.min.x, box.min.z), new Vector2(box.min.x, box.max.z),
                    new Vector2(box.max.x, box.max.z), new Vector2(box.max.x, box.min.z) };
            var rotation = DistrictBuildingModel.Rotation(building.yaw);
            var world = outline.Select(point => World(building.point) + rotation * World(point)).ToArray();
            Paint(world, Rect.MinMaxRect(world.Min(p => p.x), world.Min(p => p.z), world.Max(p => p.x), world.Max(p => p.z)),
                model.category == DistrictBuildingModel.Category.Plant ? new Color32(72, 103, 88, 255) : new Color32(81, 99, 104, 255));
        }
        foreach (var road in roads) Paint(road.boundary, road.bounds, new Color32(211, 223, 221, 255));
        var texture = new Texture2D(width, height, TextureFormat.RGB24, false);
        texture.SetPixels32(pixels);
        texture.Apply();
        string path = output + "/District Map.png";
        File.WriteAllBytes(path, texture.EncodeToPNG());
        Object.DestroyImmediate(texture);
        AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
        var importer = (TextureImporter)AssetImporter.GetAtPath(path);
        importer.mipmapEnabled = false;
        importer.npotScale = TextureImporterNPOTScale.None;
        importer.wrapMode = TextureWrapMode.Clamp;
        importer.textureCompression = TextureImporterCompression.Uncompressed;
        importer.SaveAndReimport();
        return AssetDatabase.LoadAssetAtPath<Texture2D>(path);

        void Paint(Vector3[] polygon, Rect area, Color32 colour)
        {
            int left = Mathf.Max(0, Mathf.FloorToInt((area.xMin - bounds.xMin) / dx));
            int right = Mathf.Min(width - 1, Mathf.CeilToInt((area.xMax - bounds.xMin) / dx));
            int bottom = Mathf.Max(0, Mathf.FloorToInt((area.yMin - bounds.yMin) / dz));
            int top = Mathf.Min(height - 1, Mathf.CeilToInt((area.yMax - bounds.yMin) / dz));
            for (int y = bottom; y <= top; y++)
                for (int x = left; x <= right; x++)
                {
                    var point = new Vector3(bounds.xMin + (x + .5f) * dx, 0, bounds.yMin + (y + .5f) * dz);
                    if (CityRoadNetwork.Inside(point, polygon)) pixels[y * width + x] = colour;
                }
        }
    }

    static Vector3 World(Vector2 value) => DistrictGeometry.World(value);
}
