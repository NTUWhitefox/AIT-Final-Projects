using System;
using System.Collections.Generic;
using System.Linq;
using AIT.Riding;
using UnityEngine;

public sealed partial class NavigationDistrictBuilder
{
    const float ParkingPitch = .95f;
    const float RedHalfWidth = .053f;
    const float ParkingRedClearance = .22f;
    readonly List<Vector3> curbCornerChecks = new List<Vector3>();
    readonly List<Vector3> parkingClearChecks = new List<Vector3>();
    readonly List<Vector3> parkingResumeChecks = new List<Vector3>();

    [Serializable] sealed class CurbGroup
    {
        public string from, to;
        public int side, count;
        public float start;
        public float End => start + count * ParkingPitch;

        public Street On(Layout layout) => layout.streets.Single(street => street.from == from && street.to == to);
    }

    readonly struct ResidentialCurb
    {
        public readonly Vector3 position, inward;
        public readonly float redInset, coverReach;

        public ResidentialCurb(Vector3 position, Vector3 inward, Street street)
        {
            this.position = position;
            this.inward = inward;
            redInset = street.HasSharedAsphalt ? Mathf.Clamp(.105f + street.sidewalk * .55f, .17f, .31f) : .13f;
            coverReach = street.HasSharedAsphalt ? .29f : Mathf.Clamp(street.sidewalk + .23f, .33f, .95f);
        }

        public Vector3 RedCentre => position + inward * redInset;
        public Vector3 CoverInner => position + inward * (redInset - RedHalfWidth - .012f);
        public Vector3 CoverOuter => position - inward * coverReach;
        public static ResidentialCurb OnStreet(Street street, Section section, int side) => new ResidentialCurb(
            section.At(side * (section.halfWidth + (street.HasSharedAsphalt ? street.sidewalk : 0))), -side * section.right, street);
    }

    void BuildResidentialEdges(Street street, Section a, Section b, float distance, float length)
    {
        float start = Vector3.Distance(street.a.Centre, street.sections[0].centre);
        foreach (int side in new[] { -1, 1 })
        {
            var first = ResidentialCurb.OnStreet(street, a, side);
            var last = ResidentialCurb.OnStreet(street, b, side);
            if (!street.raisedSidewalk) BuildDrainCovers(first, last, distance, length);

            float cursor = 0;
            foreach (var parking in street.parking.Where(group => group.side == side).OrderBy(group => group.start))
            {
                float before = Mathf.Clamp01((parking.start - ParkingRedClearance - start - distance) / length);
                if (before > cursor) PaintRedEdge(first, last, cursor, before);
                cursor = Mathf.Max(cursor, Mathf.Clamp01((parking.End + ParkingRedClearance - start - distance) / length));
            }
            if (cursor < 1) PaintRedEdge(first, last, cursor, 1);
        }
    }

    void BuildResidentialCorner(Arm arm, Arm next, Vector3[] curb)
    {
        var sections = new ResidentialCurb[curb.Length];
        sections[0] = new ResidentialCurb(curb[0], -arm.Port.right, arm.street);
        sections[^1] = new ResidentialCurb(curb[^1], next.Port.right, next.street);
        for (int i = 1; i < curb.Length - 1; i++)
        {
            Vector3 before = CityRoadNetwork.Right((curb[i] - curb[i - 1]).normalized);
            Vector3 after = CityRoadNetwork.Right((curb[i + 1] - curb[i]).normalized);
            Vector3 inward = (before + after).normalized;
            inward /= Mathf.Max(.6f, Vector3.Dot(inward, after));
            sections[i] = new ResidentialCurb(curb[i], inward, i * 2 < curb.Length ? arm.street : next.street);
        }

        var cornerNormal = CityRoadNetwork.Right((curb[^1] - curb[0]).normalized);
        bool angledMouth = curb.Length == 2 && (Vector3.Dot(cornerNormal, sections[0].inward) < 0 ||
            Vector3.Dot(cornerNormal, sections[^1].inward) < 0);
        if (angledMouth)
        {
            // A reversed approach tangent can make a direct join cut through the verge.
            // The two radial points lie on the shared edges of the junction's asphalt triangles.
            var centre = (arm.atStart ? arm.street.a : arm.street.b).Centre;
            var a = sections[0];
            var b = sections[^1];
            var turns = new[] { a.RedCentre, Vector3.MoveTowards(a.position, centre, a.redInset + .07f),
                Vector3.MoveTowards(b.position, centre, b.redInset + .07f), b.RedCentre };
            var widths = new[] { a.inward * RedHalfWidth, cornerNormal * RedHalfWidth,
                cornerNormal * RedHalfWidth, b.inward * RedHalfWidth };
            for (int i = 1; i < turns.Length; i++)
            {
                CurbRibbon("AlleyRed", turns[i - 1] - widths[i - 1], turns[i - 1] + widths[i - 1],
                    turns[i] - widths[i], turns[i] + widths[i], 0, 1, GridRoadGeometry.PaintY);
                curbCornerChecks.Add(Vector3.Lerp(turns[i - 1], turns[i], .5f));
            }
        }

        bool flat = !arm.street.raisedSidewalk && !next.street.raisedSidewalk;
        float distance = 0;
        for (int i = 1; i < sections.Length; i++)
        {
            var a = sections[i - 1];
            var b = sections[i];
            float length = Vector3.Distance(a.position, b.position);
            if (length < .001f) continue;
            if (!angledMouth)
            {
                PaintRedEdge(a, b, 0, 1);
                curbCornerChecks.Add(Vector3.Lerp(a.RedCentre, b.RedCentre, .5f));
            }
            if (flat) BuildDrainCovers(a, b, distance, length);
            distance += length;
        }
    }

    void PaintRedEdge(ResidentialCurb a, ResidentialCurb b, float lo, float hi)
    {
        var widthA = a.inward * RedHalfWidth;
        var widthB = b.inward * RedHalfWidth;
        CurbRibbon("AlleyRed", a.RedCentre - widthA, a.RedCentre + widthA, b.RedCentre - widthB, b.RedCentre + widthB,
            lo, hi, GridRoadGeometry.PaintY);
    }

    void BuildDrainCovers(ResidentialCurb a, ResidentialCurb b, float distance, float length)
    {
        const float pitch = .98f;
        float end = distance + length;
        var innerA = a.CoverInner;
        var innerB = b.CoverInner;
        var outerA = a.CoverOuter;
        var outerB = b.CoverOuter;
        CurbRibbon("DrainJoint", innerA, outerA, innerB, outerB, 0, 1, .010f);
        for (int index = Mathf.FloorToInt(distance / pitch); index * pitch < end; index++)
        {
            float station = index * pitch;
            void Tile(string key, float first, float last, float inset, float height)
            {
                float lo = Mathf.Max(distance, station + first);
                float hi = Mathf.Min(end, station + last);
                if (hi <= lo) return;
                CurbRibbon(key, Vector3.Lerp(innerA, outerA, inset), Vector3.Lerp(outerA, innerA, inset),
                    Vector3.Lerp(innerB, outerB, inset), Vector3.Lerp(outerB, innerB, inset),
                    (lo - distance) / length, (hi - distance) / length, height);
            }
            Tile("AlleyDrain", .018f, pitch - .018f, 0, .013f);
            if (index % 8 != 3) continue;
            Tile("DrainGrate", .19f, .79f, .09f, .015f);
            for (int slot = 0; slot < 5; slot++)
                Tile("DrainJoint", .23f + .105f * slot, .254f + .105f * slot, .18f, .016f);
        }
    }

    void CurbRibbon(string key, Vector3 a, Vector3 aOuter, Vector3 b, Vector3 bOuter, float lo, float hi, float height)
    {
        var offset = Vector3.up * height;
        var innerStart = Vector3.Lerp(a, b, lo) + offset;
        var outerStart = Vector3.Lerp(aOuter, bOuter, lo) + offset;
        var outerEnd = Vector3.Lerp(aOuter, bOuter, hi) + offset;
        var innerEnd = Vector3.Lerp(a, b, hi) + offset;
        // The two ends of a slab can meet where a tight corner tapers its width.
        if (IntersectCurbEdges(innerStart, outerStart, outerEnd, innerEnd, out var seam))
        {
            Polygon(key, seam, outerStart, outerEnd);
            Polygon(key, seam, innerEnd, innerStart);
        }
        else if (IntersectCurbEdges(outerStart, outerEnd, innerEnd, innerStart, out seam))
        {
            Polygon(key, seam, outerEnd, innerEnd);
            Polygon(key, seam, innerStart, outerStart);
        }
        else Polygon(key, innerStart, outerStart, outerEnd, innerEnd);
    }

    static bool IntersectCurbEdges(Vector3 a, Vector3 b, Vector3 c, Vector3 d, out Vector3 intersection)
    {
        intersection = default;
        Vector3 first = b - a;
        Vector3 second = d - c;
        float cross = Vector3.Cross(first, second).y;
        if (Mathf.Abs(cross) < .00001f) return false;
        float t = Vector3.Cross(c - a, second).y / cross;
        float u = Vector3.Cross(c - a, first).y / cross;
        if (t <= 0 || t >= 1 || u <= 0 || u >= 1) return false;
        intersection = a + first * t;
        return true;
    }

    int BuildParking(Layout layout, CityRoadNetwork network)
    {
        const float depth = 1.8f, line = .08f;
        int total = 0;
        foreach (var group in layout.parkingGroups)
        {
            var street = group.On(layout);
            float length = Vector3.Distance(street.a.Centre, street.b.Centre);
            float end = group.End;
            if (street.curved || street.endWidth > 0 || street.width - depth < 5.1f ||
                !street.HasSharedAsphalt ||
                group.start < street.Portal(true) * length + .4f || end > street.Portal(false) * length - .4f)
                throw new InvalidOperationException($"Scooter bays conflict with curb or junction on {street.from}/{street.to}.");

            var section = street.Sample(group.start / length);
            var first = section.At(group.side * (section.halfWidth + street.sidewalk - depth / 2 - .16f), GridRoadGeometry.PaintY + .001f);
            var last = first + section.forward * (group.count * ParkingPitch);
            var footprint = Rectangle((first + last) / 2, section.forward * (group.count * ParkingPitch / 2), section.right * (depth / 2));
            if (footprint.Any(point => !network.IsDrivable(point)))
                throw new InvalidOperationException($"Scooter bays run outside asphalt on {street.from}/{street.to}.");
            for (int index = 0; index <= group.count; index++)
            {
                var bay = first + section.forward * (ParkingPitch * index);
                Polygon("ParkingWhite", Rectangle(bay, section.forward * (line / 2), section.right * (depth / 2)));
            }
            var inner = (first + last) / 2 - group.side * section.right * (depth / 2);
            Polygon("ParkingWhite", Rectangle(inner, (last - first) / 2, section.right * (line / 2)));
            Vector3 RedAt(float station) => ResidentialCurb.OnStreet(street, street.Sample(station / length), group.side).RedCentre;
            for (int index = 0; index < group.count; index++)
                parkingClearChecks.Add(RedAt(group.start + (index + .5f) * ParkingPitch));
            parkingResumeChecks.Add(RedAt(group.start - ParkingRedClearance - .12f));
            parkingResumeChecks.Add(RedAt(end + ParkingRedClearance + .12f));
            total += group.count;
        }
        return total;
    }

    void BuildPlanters(Layout layout, List<CityRoadArea> occupied)
    {
        foreach (var group in layout.planterGroups)
        {
            var street = group.On(layout);
            float length = Vector3.Distance(street.a.Centre, street.b.Centre);
            for (int index = 0; index < group.count; index++)
            {
                var section = street.Sample((group.start + index * .84f) / length);
                float radius = index == 0 ? .28f : .22f;
                var point = section.At(group.side * (section.halfWidth + street.sidewalk + .62f + index % 2 * .13f));
                var plot = Area(Rectangle(point, Vector3.right * radius, Vector3.forward * radius));
                if (occupied.Any(other => Overlaps(plot, other)))
                    throw new InvalidOperationException($"Planter overlaps road, footpath or another fixture at {point} on {street.from}/{street.to}.");
                occupied.Add(plot);
                Polygon("DoorConcrete", Rectangle(point + Vector3.up * .009f, Vector3.right * (radius + .12f),
                    Vector3.forward * (radius + .12f)));
                float potHeight = index == 0 ? .45f : .33f;
                TaperedCylinder("PlanterClay", point, point + Vector3.up * potHeight, radius * .70f, radius, 8);
                TaperedCylinder("Trunks", point + Vector3.up * potHeight, point + Vector3.up * (potHeight + .015f), radius * .77f, radius * .77f, 8);
                PlantCrown(point + Vector3.up * (potHeight + radius * .70f), new Vector3(radius * 1.0f, radius * 1.5f, radius * .86f), index, "Leaves");
                PlantCrown(point + new Vector3(radius * .43f, potHeight + radius * 1.12f, -.08f),
                    Vector3.one * radius * .55f, index + 2, "PlantShoots");
            }
        }
    }

    void BuildTree(Vector3 root, float scale, int shape)
    {
        Vector3 At(Vector3 local) => root + Quaternion.Euler(0, shape * 53, 0) * (local * scale);
        Vector3 fork = At(new Vector3(.16f, 2.55f, .08f));
        Vector3 tip = At(new Vector3(-.06f, 4.2f, .15f));
        TaperedCylinder("Trunks", root, fork, .19f * scale, .112f * scale, 7);
        TaperedCylinder("Trunks", fork, tip, .112f * scale, .045f * scale, 7);
        var clusters = new[]
        {
            new Vector3(-1.30f, 3.98f, .15f), new Vector3(.85f, 4.31f, -.78f),
            new Vector3(.66f, 4.14f, 1.20f), new Vector3(-.08f, 5.25f, .04f)
        };
        for (int index = 0; index < clusters.Length; index++)
        {
            var crown = At(clusters[index]);
            TaperedCylinder("Trunks", index == 3 ? tip : fork, crown, .071f * scale, .030f * scale, 6);
            PlantCrown(crown, new Vector3(1.35f, index == 3 ? 1.27f : 1.0f, 1.19f) * scale,
                shape + index, index == 3 ? "PlantShoots" : "Leaves");
        }
    }

    void PlantCrown(Vector3 centre, Vector3 size, int shape, string key)
    {
        const int sides = 8;
        var rings = new Vector3[3][];
        for (int row = 0; row < rings.Length; row++)
        {
            float y = (row - 1) * .60f;
            float radius = row == 1 ? 1f : .76f;
            rings[row] = Enumerable.Range(0, sides).Select(side =>
            {
                float step = (side + (row % 2) * .32f) * 2 * Mathf.PI / sides + shape * .41f;
                float bulge = radius * (1 + .13f * Mathf.Sin(step * 3 + shape + row));
                return centre + new Vector3(Mathf.Cos(step) * size.x * bulge,
                    size.y * (y + .08f * Mathf.Sin(step * 2 - shape)), -Mathf.Sin(step) * size.z * bulge);
            }).ToArray();
        }
        var bottom = centre - Vector3.up * size.y * .86f;
        var top = centre + new Vector3(.19f * size.x, size.y * .94f, -.12f * size.z);
        for (int side = 0; side < sides; side++)
        {
            int next = (side + 1) % sides;
            PlantTriangle(key, bottom, rings[0][next], rings[0][side]);
            for (int row = 0; row < 2; row++)
            {
                PlantTriangle(key, rings[row][side], rings[row][next], rings[row + 1][next]);
                PlantTriangle(key, rings[row][side], rings[row + 1][next], rings[row + 1][side]);
            }
            PlantTriangle(key, top, rings[2][side], rings[2][next]);
        }
    }

    void TaperedCylinder(string key, Vector3 start, Vector3 end, float startRadius, float endRadius, int sides)
    {
        Vector3 axis = (end - start).normalized;
        Vector3 right = Vector3.Cross(axis, Vector3.forward).normalized;
        Vector3 forward = Vector3.Cross(axis, right);
        Vector3 Radial(int index)
        {
            float angle = index * 2 * Mathf.PI / sides;
            return right * Mathf.Cos(angle) + forward * Mathf.Sin(angle);
        }
        for (int side = 0; side < sides; side++)
        {
            var a = Radial(side);
            var b = Radial(side + 1);
            PlantTriangle(key, start + a * startRadius, start + b * startRadius, end + b * endRadius);
            PlantTriangle(key, start + a * startRadius, end + b * endRadius, end + a * endRadius);
            PlantTriangle(key, end, end + a * endRadius, end + b * endRadius);
        }
    }

    void PlantTriangle(string key, Vector3 a, Vector3 b, Vector3 c)
    {
        // Preserve the outward winding of the three-dimensional mesh.
        if (!surfaces.TryGetValue(key, out var surface))
            surfaces.Add(key, surface = new GridRoadGeometry.Surface());
        int index = surface.vertices.Count;
        surface.vertices.AddRange(new[] { a, b, c });
        surface.uv.AddRange(new[] { Vector2.zero, Vector2.right, Vector2.up });
        surface.triangles.AddRange(new[] { index, index + 1, index + 2 });
    }
}
