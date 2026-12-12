using System.Linq;
using AIT.Riding.Authoring;
using AIT.Riding.Editor;
using UnityEngine;

internal sealed class DistrictPlacedObstacle
{
    public readonly DistrictBuilding placement;
    public readonly bool parked;
    public readonly Bounds localBounds;
    public readonly Vector2[] outline;
    public readonly Rect bounds;
    public GameObject visual;
    public bool movingParking;

    public DistrictPlacedObstacle(DistrictBuilding placement, DistrictBuildingModel model)
    {
        this.placement = placement;
        parked = model.category == DistrictBuildingModel.Category.Vehicle;
        localBounds = DistrictBuildingModel.BoundsOf(model, placement);
        var min = localBounds.min;
        var max = localBounds.max;
        var shape = model.IsCorner ? new DistrictCornerBuilding(placement.corner).footprint :
            new[] { new Vector2(min.x, min.z), new Vector2(max.x, min.z), new Vector2(max.x, max.z), new Vector2(min.x, max.z) };
        var rotation = DistrictBuildingModel.Rotation(placement.yaw);
        outline = shape.Select(point =>
        {
            var offset = rotation * DistrictGeometry.World(point);
            return placement.point + new Vector2(offset.x, offset.z);
        }).ToArray();
        bounds = Rect.MinMaxRect(outline.Min(p => p.x), outline.Min(p => p.y), outline.Max(p => p.x), outline.Max(p => p.y));
    }

    public bool Within(Vector2 point, float padding)
    {
        if (point.x < bounds.xMin - padding || point.x > bounds.xMax + padding ||
            point.y < bounds.yMin - padding || point.y > bounds.yMax + padding) return false;
        bool inside = false;
        for (int i = 0, j = outline.Length - 1; i < outline.Length; j = i++)
        {
            var a = outline[j];
            var b = outline[i];
            var edge = b - a;
            var relative = point - a;
            float t = Mathf.Clamp01(Vector2.Dot(relative, edge) / Mathf.Max(.000001f, edge.sqrMagnitude));
            if ((relative - edge * t).sqrMagnitude < padding * padding) return true;
            if ((a.y > point.y) != (b.y > point.y) && point.x < a.x + edge.x * relative.y / edge.y) inside = !inside;
        }
        return inside;
    }

    public bool Overlaps(DistrictPlacedObstacle other)
    {
        if (!bounds.Overlaps(other.bounds)) return false;
        if (outline.Any(point => other.Within(point, 0)) || other.outline.Any(point => Within(point, 0))) return true;
        for (int i = 0; i < outline.Length; i++)
            for (int j = 0; j < other.outline.Length; j++)
            {
                Vector2 a = outline[i], b = outline[(i + 1) % outline.Length];
                Vector2 c = other.outline[j], d = other.outline[(j + 1) % other.outline.Length];
                if (Cross(b - a, c - a) * Cross(b - a, d - a) < 0 &&
                    Cross(d - c, a - c) * Cross(d - c, b - c) < 0) return true;
            }
        return false;
    }

    static float Cross(Vector2 a, Vector2 b) => a.x * b.y - a.y * b.x;
}
