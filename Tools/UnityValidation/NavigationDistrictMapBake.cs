using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AIT.Riding;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

public sealed partial class NavigationDistrictBuilder
{
    [Serializable] sealed class TeleportSpec
    {
        public string from, to;
        public float station;
        public Vector3 position;
        public float yaw;
    }

    RideDistrictMap BakeDistrictMap(GameObject district, Layout layout, CityRoadNetwork network)
    {
        var map = district.AddComponent<RideDistrictMap>();
        const float margin = 24;
        map.worldBounds = Rect.MinMaxRect(roadAreas.Min(area => area.bounds.xMin) - margin,
            roadAreas.Min(area => area.bounds.yMin) - margin, roadAreas.Max(area => area.bounds.xMax) + margin,
            roadAreas.Max(area => area.bounds.yMax) + margin);
        var lanes = new List<Vector3>();
        foreach (var street in layout.streets)
        foreach (int side in new[] { 1, -1 })
        {
            var points = street.sections.Select(section => section.At(side *
                (street.lanesPerDirection == 2 ? 1.625f : section.halfWidth / 2))).ToArray();
            // Stay clear of junction mouths and physical road ends.
            points[0] = Vector3.MoveTowards(points[0], points[1], 2);
            points[points.Length - 1] = Vector3.MoveTowards(points[points.Length - 1], points[points.Length - 2], 2);
            if (side < 0) Array.Reverse(points);
            for (int i = 1; i < points.Length; i++)
            {
                if ((points[i] - points[i - 1]).sqrMagnitude < .01f) continue;
                lanes.Add(points[i - 1]);
                lanes.Add(points[i]);
            }
        }
        map.laneSegmentEndpoints = lanes.ToArray();
        map.teleportPoints = layout.teleportPoints.Select((point, index) =>
        {
            var street = layout.streets.Single(road => road.from == point.from && road.to == point.to);
            if (point.station <= street.Portal(true) || point.station >= street.Portal(false))
                throw new InvalidOperationException($"Teleport point {index + 1} must be between junctions.");
            var station = street.Sample(point.station);
            point.position = station.At(street.lanesPerDirection == 2 ? 1.625f : station.halfWidth / 2);
            point.yaw = Quaternion.LookRotation(station.forward).eulerAngles.y;
            if (!network.IsDrivable(point.position, .65f))
                throw new InvalidOperationException($"Teleport point {index + 1} must land on asphalt with clearance.");
            return new RideDistrictMap.TeleportPoint { position = point.position, yaw = point.yaw };
        }).ToArray();

        const int width = 1200;
        var bounds = map.worldBounds;
        int height = Mathf.RoundToInt(width * bounds.height / bounds.width);
        var pixels = Enumerable.Repeat(new Color32(38, 54, 61, 255), width * height).ToArray();
        float dx = bounds.width / width, dz = bounds.height / height;
        void Paint(CityRoadArea area, Color32 color)
        {
            int left = Mathf.Clamp(Mathf.FloorToInt((area.bounds.xMin - bounds.xMin) / dx), 0, width - 1);
            int right = Mathf.Clamp(Mathf.CeilToInt((area.bounds.xMax - bounds.xMin) / dx), 0, width - 1);
            int bottom = Mathf.Clamp(Mathf.FloorToInt((area.bounds.yMin - bounds.yMin) / dz), 0, height - 1);
            int top = Mathf.Clamp(Mathf.CeilToInt((area.bounds.yMax - bounds.yMin) / dz), 0, height - 1);
            for (int y = bottom; y <= top; y++)
            for (int x = left; x <= right; x++)
            {
                var p = new Vector3(bounds.xMin + (x + .5f) * dx, 0, bounds.yMin + (y + .5f) * dz);
                if (CityRoadNetwork.Inside(p, area.boundary)) pixels[y * width + x] = color;
            }
        }
        foreach (var plot in layout.builtPlots) Paint(plot, new Color32(81, 99, 103, 255));
        foreach (var space in layout.openSpaces)
            Paint(Area(space.Footprint()), new Color32(74, 110, 92, 255));
        foreach (var passage in layout.rearPassages)
        {
            var a = passage.start.Position;
            var b = passage.end.Position;
            var across = CityRoadNetwork.Right((b - a).normalized) * passage.width / 2;
            Paint(Area(Rectangle((a + b) / 2, across, (b - a) / 2)), new Color32(113, 105, 88, 255));
        }
        foreach (var road in roadAreas) Paint(road, new Color32(216, 223, 221, 255));
        var texture = new Texture2D(width, height, TextureFormat.RGB24, false);
        texture.SetPixels32(pixels);
        texture.Apply();
        string path = Root + "/DistrictMap.png";
        File.WriteAllBytes(path, texture.EncodeToPNG());
        Object.DestroyImmediate(texture);
        AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
        var importer = (TextureImporter)AssetImporter.GetAtPath(path);
        importer.mipmapEnabled = false;
        importer.textureCompression = TextureImporterCompression.Uncompressed;
        importer.npotScale = TextureImporterNPOTScale.None;
        importer.wrapMode = TextureWrapMode.Clamp;
        importer.SaveAndReimport();
        map.mapTexture = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
        return map;
    }

}
