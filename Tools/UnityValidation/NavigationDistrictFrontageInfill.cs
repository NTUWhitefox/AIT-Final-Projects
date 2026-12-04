using System;
using System.Collections.Generic;
using System.Linq;
using AIT.Riding;
using UnityEngine;

public sealed partial class NavigationDistrictBuilder
{
    [Serializable] sealed class FrontageInfill
    {
        public string id;
        public PlanPoint[] outline;
        public int floors;
        public int[] frontEdges;
    }

    void BuildAuthoredInfill(FrontageInfill[] entries, CityRoadArea[] parcels, List<CityRoadArea> occupied, List<CityRoadArea> buildings)
    {
        foreach (var entry in entries)
        {
            var outline = entry.outline.Select(point => point.Position).ToArray();
            var plot = Area(outline);
            if (!parcels.Any(parcel => ContainsPlot(parcel, plot)) || occupied.Any(area => Overlaps(plot, area)))
                throw new InvalidOperationException($"The frontage {entry.id} overlaps another use or lies outside its parcel.");
            occupied.Add(plot);
            buildings.Add(plot);
            BuildInfillShell(outline, entry.frontEdges, entry.floors);
        }
    }

    int CloseFrontageGaps(Layout layout, CityRoadArea[] parcels, List<CityRoadArea> occupied, List<CityRoadArea> buildings, bool annexes = false)
    {
        var widths = annexes ? new[] { 4.35f, 3.45f, 2.65f } : new[] { 6.15f, 5.10f, 4.10f, 3.10f };
        var depths = annexes ? new[] { 4.5f, 3.45f, 2.75f } : new[] { 9.0f, 7.1f, 5.15f };
        var streetEdges = new[] { 0 };
        int count = 0;
        foreach (var street in layout.streets.Where(street => street.residentialEdge && !street.curved && !street.raisedSidewalk))
        {
            float length = Vector3.Distance(street.a.Centre, street.b.Centre);
            foreach (int side in new[] { -1, 1 })
            {
                var parcel = parcels.SingleOrDefault(area => CityRoadNetwork.Inside(FrontageLine(street, street.Sample(.5f), side), area.boundary));
                if (parcel == null) continue;
                float cursor = 2.3f;
                float end = length - 2.3f;
                while (cursor + widths[^1] < end)
                {
                    var footprint = FindAvailablePlot();
                    if (footprint == null)
                    {
                        cursor += .34f;
                        continue;
                    }
                    occupied.Add(footprint);
                    buildings.Add(footprint);
                    int floors = annexes ? 1 : Vector3.Distance(footprint.boundary[0], footprint.boundary[1]) >= 4 ? 3 : 2;
                    BuildInfillShell(footprint.boundary, streetEdges, floors);
                    cursor += Vector3.Distance(footprint.boundary[0], footprint.boundary[1]) + RowGap;
                    count++;
                }

                CityRoadArea FindAvailablePlot()
                {
                    foreach (float width in widths)
                    {
                        if (cursor + width > end) continue;
                        var station = street.Sample((cursor + width / 2) / length);
                        var outward = -side * station.right;
                        var tangent = Vector3.Cross(outward, Vector3.up);
                        var front = FrontageLine(street, station, side) - outward * .24f;
                        var a = front - tangent * (width / 2);
                        var b = front + tangent * (width / 2);
                        foreach (float depth in depths)
                        {
                            var plot = Area(new[] { a, b, b - outward * depth, a - outward * depth });
                            if (!ContainsPlot(parcel, plot) || occupied.Any(area => Overlaps(plot, area))) continue;
                            if (annexes && !HasFrontageNeighbour(a, b, outward, tangent, depth)) continue;
                            return plot;
                        }
                    }
                    return null;
                }

                bool HasFrontageNeighbour(Vector3 a, Vector3 b, Vector3 outward, Vector3 tangent, float depth)
                {
                    var leftWall = a - tangent * .64f - outward * (depth / 2);
                    var rightWall = b + tangent * .64f - outward * (depth / 2);
                    return buildings.Any(area => Occupies(area, leftWall) || Occupies(area, rightWall));
                }
            }
        }
        return count;
    }

    static bool ContainsPlot(CityRoadArea parcel, CityRoadArea plot)
        => plot.boundary.All(point => CityRoadNetwork.Inside(point, parcel.boundary));

    void BuildInfillShell(Vector3[] outline, int[] streetEdges, int floors)
    {
        float height = floors * 3.0f;
        BlockVolume(outline.ToArray(), height, "CornerWall", "Roof");
        for (int i = 0; i < outline.Length; i++)
        {
            var a = outline[i];
            var b = outline[(i + 1) % outline.Length];
            float length = Vector3.Distance(a, b);
            FacadeStrip(a, b, 0, length, height - .2f, height + .26f, -.12f, .035f, "CornerTrim");
            if (!streetEdges.Contains(i) || length < 1.7f) continue;

            int bays = Mathf.Clamp(Mathf.RoundToInt((length - .7f) / 3.0f), 1, 4);
            float pitch = (length - .6f) / bays;
            for (int bay = 0; bay < bays; bay++)
            {
                float centre = .30f + (bay + .5f) * pitch;
                float half = Mathf.Min(1.45f, pitch * .40f);
                FacadeStrip(a, b, centre - half, centre + half, .05f, 2.52f, .015f, .053f, "CornerFrame");
                FacadeStrip(a, b, centre - half + .075f, centre - half * .28f, .10f, 2.45f, .054f, .075f, "CornerGlass");
                FacadeStrip(a, b, centre - half * .20f, centre + half - .075f, .36f, 2.45f, .054f, .079f, "CornerGlass");
                FacadeStrip(a, b, centre - half, centre + half, 2.57f, 2.76f, .015f, .17f, "CornerAwning");
                for (int floor = 1; floor < floors; floor++)
                {
                    float bottom = floor * 3f + .90f;
                    FacadeStrip(a, b, centre - half * .85f, centre + half * .85f, bottom, bottom + 1.14f, .015f, .045f, "CornerFrame");
                    FacadeStrip(a, b, centre - half * .85f + .065f, centre - .036f, bottom + .06f, bottom + 1.08f, .046f, .066f, "CornerGlass");
                    FacadeStrip(a, b, centre + .036f, centre + half * .85f - .065f, bottom + .06f, bottom + 1.08f, .046f, .066f, "CornerGlass");
                    FacadeStrip(a, b, centre - half * .91f, centre + half * .91f, bottom - .055f, bottom + .025f, .015f, .12f, "CornerTrim");
                }
            }
        }
    }
}
