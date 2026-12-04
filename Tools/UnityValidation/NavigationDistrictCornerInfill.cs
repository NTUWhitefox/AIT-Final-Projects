using System.Collections.Generic;
using System.IO;
using System.Linq;
using AIT.Riding;
using UnityEngine;

public sealed partial class NavigationDistrictBuilder
{
    readonly List<CornerSite> frontageCorners = new List<CornerSite>();
    readonly List<CityRoadArea> fittedCornerPlots = new List<CityRoadArea>();

    sealed class CornerSite
    {
        public readonly string id;
        public readonly Vector3[] edge;
        public readonly float[] stations;
        public readonly float apex;
        public float Length => stations[^1];
        public CityRoadArea parcel;
        public bool fitted;
        public bool enclosed;

        public CornerSite(string id, Vector3[] edge)
        {
            this.id = id;
            this.edge = edge;
            stations = new float[edge.Length];
            for (int i = 1; i < stations.Length; i++)
                stations[i] = stations[i - 1] + Vector3.Distance(edge[i - 1], edge[i]);
            apex = stations.Length > 2 ? stations[stations.Length / 2] : Length / 2;
        }

        public Vector3 At(float station, float setback)
        {
            int end = 1;
            while (end < stations.Length - 1 && stations[end] < station) end++;
            var direction = (edge[end] - edge[end - 1]).normalized;
            var point = Vector3.Lerp(edge[end - 1], edge[end], Mathf.InverseLerp(stations[end - 1], stations[end], station));
            return point - CityRoadNetwork.Right(direction) * setback;
        }
    }

    void RecordFrontageCorner(Node node, Arm arm, Arm next, Vector3[] walk)
    {
        if (!arm.street.residentialEdge && !next.street.residentialEdge) return;
        float angle = Vector3.Angle(arm.Port.forward, next.Port.forward);
        if (angle > 166) return;
        var corner = new CornerSite($"{node.id} / {arm.Other.id} – {next.Other.id}", walk);
        if (corner.Length >= 2.8f) frontageCorners.Add(corner);
    }

    CornerSite[] FindResidentialCornerSites(CityRoadArea[] parcels)
    {
        var sites = new List<CornerSite>();
        foreach (var corner in frontageCorners)
        {
            var point = corner.At(corner.apex, 1.35f);
            corner.parcel = parcels.FirstOrDefault(parcel => Occupies(parcel, point));
            if (corner.parcel == null) continue;
            sites.Add(corner);
        }
        return sites.ToArray();
    }

    void FitRemainingCorners(CornerSite[] sites, List<CityRoadArea> occupied, List<CityRoadArea> buildings)
    {
        foreach (var site in sites)
        {
            if (OpenCornerCentre(site, occupied) is float centre)
                FitCornerBuilding(site, centre, occupied, buildings);
        }
    }

    void FitCornerBuilding(CornerSite site, float centre, List<CityRoadArea> occupied, List<CityRoadArea> buildings)
    {
        var plot = FindCornerFootprint(site, centre, occupied, false);
        if (plot == null) return;
        occupied.Add(plot);
        buildings.Add(plot);
        fittedCornerPlots.Add(plot);
        site.fitted = true;
        BuildInfillShell(plot.boundary, new[] { 0, 1 }, plot.bounds.size.sqrMagnitude >= 63 ? 3 : 2);
    }

    string FinishCornerAudit(CornerSite[] sites, List<CityRoadArea> occupied, List<CityRoadArea> buildings)
    {
        var checks = new List<string>();
        int walls = 0, open = 0;
        foreach (var site in sites)
        {
            if (OpenCornerCentre(site, occupied) is float centre)
                FitCornerBuilding(site, centre, occupied, buildings);
            if (OpenCornerCentre(site, occupied) is float remainingCentre)
            {
                var enclosure = FindCornerFootprint(site, remainingCentre, occupied, true);
                if (enclosure != null)
                {
                    occupied.Add(enclosure);
                    BlockVolume(enclosure.boundary.ToArray(), 1.62f, "CornerWall", "CornerTrim");
                    site.enclosed = true;
                    walls++;
                }
            }
            bool remaining = OpenCornerCentre(site, occupied).HasValue;
            if (remaining) open++;
            string status = remaining ? "open corner" : site.fitted ? "corner building" : site.enclosed ? "courtyard wall" :
                "street edge, narrow clearance, or reserved access";
            checks.Add($"{site.id}: {status}");
        }
        File.WriteAllLines(Output + "/corner-audit.txt", checks);
        return $"{sites.Length} residential corner sectors audited. Courtyard walls added: {walls}; broad untreated corner openings: {open}.";
    }

    static float? OpenCornerCentre(CornerSite site, List<CityRoadArea> occupied)
    {
        var nearby = occupied.Where(area => area.bounds.Overlaps(site.parcel.bounds)).ToArray();
        const float step = .68f;
        int contiguous = 0, widest = 0;
        float? centre = null;
        float start = Mathf.Max(.45f, site.apex - 4.5f);
        float end = Mathf.Min(site.Length - .45f, site.apex + 4.5f);
        for (float station = start; station < end; station += step)
        {
            // A large opening must stay clear from the sidewalk through the first metres of the lot.
            bool empty = true;
            for (float depth = .54f; depth <= 3.8f && empty; depth += .54f)
            {
                var point = site.At(station, depth);
                empty = Occupies(site.parcel, point) && !nearby.Any(area => Occupies(area, point));
            }
            contiguous = empty ? contiguous + 1 : 0;
            if (contiguous < 5 || contiguous <= widest) continue;
            widest = contiguous;
            centre = station - step * (contiguous - 1) / 2;
        }
        return centre;
    }

    static CityRoadArea FindCornerFootprint(CornerSite site, float centre, List<CityRoadArea> occupied, bool wall)
    {
        var spans = wall ? new[] { 6.2f, 4.6f, 3.2f } : new[] { 7.8f, 6.4f, 5.15f, 4.1f, 3.4f };
        var depths = wall ? new[] { .27f } : new[] { 7.0f, 5.3f, 3.9f, 2.85f };
        var shifts = new[] { 0f, -.85f, .85f, -1.7f, 1.7f, -2.55f, 2.55f, -3.4f, 3.4f };
        var nearest = occupied.Where(area => area.bounds.Overlaps(site.parcel.bounds)).ToArray();
        foreach (float setback in new[] { .43f, .67f, 1.05f, 1.55f })
        foreach (float span in spans)
        foreach (float shift in shifts)
        {
            float middle = centre + shift;
            float start = middle - span * .5f;
            float end = middle + span * .5f;
            if (start < .16f || end > site.Length - .16f) continue;
            Vector3 a = site.At(start, setback);
            Vector3 b = site.At(middle, setback);
            Vector3 c = site.At(end, setback);
            Vector3 outward = (site.At(middle, setback + 1) - b).normalized;
            if (Vector3.Dot(b - a, c - b) < 0 || Vector3.Distance(a, c) < span * .62f) continue;
            foreach (float depth in depths)
            {
                Vector3[] outline = { a, b, c, c + outward * depth, b + outward * depth, a + outward * depth };
                if (Vector3.Cross(b - a, outward).y >= -.045f || Vector3.Cross(c - b, outward).y >= -.045f) continue;
                var plot = Area(outline);
                if (!ContainsPlot(site.parcel, plot) || !Occupies(plot, site.At(centre, setback + depth * .5f)) ||
                    nearest.Any(area => Overlaps(plot, area))) continue;
                return plot;
            }
        }
        return null;
    }

    static bool Occupies(CityRoadArea area, Vector3 point)
        => area.bounds.Contains(new Vector2(point.x, point.z)) && CityRoadNetwork.Inside(point, area.boundary);
}
