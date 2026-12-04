using System;
using System.Collections.Generic;
using System.Linq;
using AIT.Riding;
using UnityEditor;
using UnityEngine;

public sealed partial class NavigationDistrictBuilder
{
    [Serializable] sealed class ResidentialBlock
    {
        public string[] junctions;
        public ResidentialStrip[] rows;
    }

    [Serializable] sealed class ResidentialStrip
    {
        public string[] lowerStreet, upperStreet;
        public bool backToBack;
    }

    [Serializable] sealed class RearPassage
    {
        public string name;
        public PlanPoint start, end;
        public float width;

        public Street AsFrontage() => new Street
        {
            a = new Node { x = start.x, north = start.north },
            b = new Node { x = end.x, north = end.north },
            width = width
        };
    }

    void ReserveRearPassages(RearPassage[] passages, List<CityRoadArea> occupied)
    {
        foreach (var passage in passages)
        {
            var a = passage.start.Position;
            var b = passage.end.Position;
            var along = (b - a).normalized;
            var side = CityRoadNetwork.Right(along) * (passage.width / 2);
            var pavement = Rectangle((a + b) / 2, side, (b - a) / 2);
            var reserve = Area(pavement);
            if (occupied.Any(area => Overlaps(reserve, area)))
                throw new InvalidOperationException($"The rear passage {passage.name} intersects a road or occupied plot.");
            occupied.Add(reserve);
            Polygon("DoorConcrete", pavement.Select(point => point + Vector3.up * .004f).ToArray());
            int panelCount = Mathf.RoundToInt(Vector3.Distance(a, b) / 1.55f);
            for (int panel = 1; panel < panelCount; panel++)
            {
                var joint = Vector3.Lerp(a, b, (float)panel / panelCount) + Vector3.up * .008f;
                Polygon("DrainJoint", Rectangle(joint, side, along * .014f));
            }
        }
    }

    (int buildings, int triangles) BuildRearFrontages(Transform parent, RearPassage[] passages, CityRoadArea[] parcels,
        Building apartment, Building narrow, List<CityRoadArea> occupied, List<CityRoadArea> footprints)
    {
        var root = new GameObject("Housing along rear passages").transform;
        root.SetParent(parent, false);
        int buildings = 0;
        int triangles = 0;
        foreach (var passage in passages)
        {
            var street = passage.AsFrontage();
            var parcel = parcels.Single(area => CityRoadNetwork.Inside(street.a.Centre, area.boundary) &&
                CityRoadNetwork.Inside(street.b.Centre, area.boundary));
            int before = buildings;
            foreach (int side in new[] { -1, 1 })
            {
                var row = PlaceHousingRow(root, street, side, 2.4f, parcel, parcel, apartment, narrow, occupied, footprints);
                buildings += row.buildings;
                triangles += row.triangles;
            }
            if (buildings == before)
                throw new InvalidOperationException($"No entrance frontage fits along the rear passage {passage.name}.");
        }
        return (buildings, triangles);
    }

    (int buildings, int triangles) BuildHousingRows(Transform parent, Layout layout, CityRoadArea block,
        Building apartment, Building narrow, List<CityRoadArea> occupied, List<CityRoadArea> footprints)
    {
        var root = new GameObject("North residential rows").transform;
        root.SetParent(parent, false);
        int count = 0, triangles = 0;
        Street StreetByIds(string[] ids)
        {
            var direct = layout.streets.SingleOrDefault(street => street.from == ids[0] && street.to == ids[1]);
            if (direct != null) return direct;
            var a = layout.junctions.Single(node => node.id == ids[0]);
            var b = layout.junctions.Single(node => node.id == ids[1]);
            var forward = (b.Centre - a.Centre).normalized;
            var section = layout.streets.Single(street => street.a == a && !street.curved &&
                Vector3.Dot((street.b.Centre - a.Centre).normalized, forward) > .9999f);
            // A new junction divides the street mesh, but the frontage datum of the row is continuous.
            return new Street { a = a, b = b, from = a.id, to = b.id, width = section.width,
                sidewalk = section.sidewalk, raisedSidewalk = section.raisedSidewalk };
        }
        foreach (var strip in layout.residentialBlock.rows)
        {
            var lower = StreetByIds(strip.lowerStreet);
            var upper = StreetByIds(strip.upperStreet);
            var lowerWest = FrontageLine(lower, lower.Sample(0), -1);
            var lowerEast = FrontageLine(lower, lower.Sample(1), -1);
            var upperWest = FrontageLine(upper, upper.Sample(0), 1);
            var upperEast = FrontageLine(upper, upper.Sample(1), 1);
            if (strip.backToBack)
            {
                // Leave one shared service interval between the rear walls.
                var west = (lowerWest + upperWest) / 2;
                var east = (lowerEast + upperEast) / 2;
                var rearGap = Vector3.forward * .75f;
                BuildRow(lower, -1, Area(new[] { lowerWest, lowerEast, east - rearGap, west - rearGap }));
                BuildRow(upper, 1, Area(new[] { west + rearGap, east + rearGap, upperEast, upperWest }));
            }
            else BuildRow(lower, -1, Area(new[] { lowerWest, lowerEast, upperEast, upperWest }));
        }
        return (count, triangles);

        void BuildRow(Street street, int side, CityRoadArea parcelRow)
        {
            var row = PlaceHousingRow(root, street, side, 7, parcelRow, block, apartment, narrow, occupied, footprints);
            if (row.buildings < 4)
                throw new InvalidOperationException($"Incomplete residential row on {street.from}/{street.to} side {side}: {row.buildings} frontages.");
            count += row.buildings;
            triangles += row.triangles;
        }
    }

    (int buildings, int triangles) BuildStreetFacingHousing(Transform parent, string name, Layout layout, CityRoadArea[] parcels,
        Building apartment, Building narrow, List<CityRoadArea> occupied, List<CityRoadArea> footprints, Building fourStorey = null)
    {
        var root = new GameObject(name).transform;
        root.SetParent(parent, false);
        int count = 0, triangles = 0;
        foreach (var parcel in parcels)
        {
            int before = count;
            var streets = layout.streets.Where(street => CityRoadNetwork.Inside(street.a.Centre, parcel.boundary) &&
                CityRoadNetwork.Inside(street.b.Centre, parcel.boundary)).ToList();
            JoinArterialFrontages(streets);
            foreach (var street in streets.OrderByDescending(street => Vector3.Distance(street.a.Centre, street.b.Centre)))
            {
                var station = street.Sample(.5f);
                foreach (int side in new[] { -1, 1 })
                {
                    if (!CityRoadNetwork.Inside(FrontageLine(street, station, side), parcel.boundary)) continue;
                    var row = PlaceHousingRow(root, street, side, 5.5f, parcel, parcel, apartment, narrow, occupied, footprints, fourStorey);
                    count += row.buildings;
                    triangles += row.triangles;
                }
            }
            if (count - before < 3)
                throw new InvalidOperationException($"Incomplete {name} parcel near {parcel.bounds.center}.");
        }
        return (count, triangles);
    }

    static void JoinArterialFrontages(List<Street> streets)
    {
        for (int i = 0; i < streets.Count; i++)
        {
            var start = streets[i];
            if (start.lanesPerDirection != 2 || start.curved) continue;
            var direction = (start.b.Centre - start.a.Centre).normalized;
            var end = start.b;
            while (true)
            {
                var next = streets.FindIndex(i + 1, street => street.a == end && !street.curved &&
                    street.lanesPerDirection == 2 && street.width == start.width && street.sidewalk == start.sidewalk &&
                    street.raisedSidewalk == start.raisedSidewalk &&
                    Vector3.Dot(direction, (street.b.Centre - street.a.Centre).normalized) > .9999f);
                if (next < 0) break;
                end = streets[next].b;
                streets.RemoveAt(next);
            }
            if (end == start.b) continue;
            // A junction opening on the opposite side of the block does not divide this frontage.
            streets[i] = new Street { a = start.a, b = end, width = start.width, sidewalk = start.sidewalk,
                lanesPerDirection = 2, raisedSidewalk = start.raisedSidewalk };
        }
    }

    int BuildAttachedRearWings(CityRoadArea[] parcels, CityRoadArea[] housePlots,
        List<CityRoadArea> occupied, List<CityRoadArea> footprints, bool parallelToArterial = false)
    {
        int count = 0;
        float[] depths = parallelToArterial ? new[] { 11f, 9f, 7f, 5f, 3f } : new[] { 15f, 12f, 9f, 7f, 5f };
        foreach (var parcel in parcels)
        foreach (var house in housePlots)
        {
            if (!ContainsPlot(parcel, house)) continue;
            var rearward = (house.boundary[1] - house.boundary[2]).normalized;
            if (parallelToArterial && Mathf.Abs(rearward.z) < .95f) continue;
            var a = house.boundary[0];
            var b = house.boundary[1];
            float length = Vector3.Distance(a, b);
            if (length < 5) continue;
            var left = Vector3.Lerp(a, b, .085f);
            var right = Vector3.Lerp(a, b, .915f);
            foreach (float depth in depths)
            {
                var footprint = Area(Wing(depth));
                // Leave a narrow service gap before the opposite row or the side-lot wall.
                var clearance = Area(Wing(depth + 1.15f));
                if (!ContainsPlot(parcel, clearance) || occupied.Any(other => Overlaps(clearance, other))) continue;
                occupied.Add(footprint);
                footprints.Add(footprint);
                float height = depth >= 7.0f ? 5.9f : 3.05f;
                var outline = footprint.boundary;
                BlockVolume(outline.ToArray(), height, "CornerWall", "Roof");
                for (int i = 0; i < outline.Length; i++)
                {
                    var start = outline[i];
                    var end = outline[(i + 1) % outline.Length];
                    float wallLength = Vector3.Distance(start, end);
                    FacadeStrip(start, end, 0, wallLength, height - .15f, height + .1f, -.10f, .07f, "CornerTrim");
                }
                for (float x = .8f; x + 1.15f < length * .83f; x += 2.75f)
                    FacadeStrip(outline[0], outline[1], x, x + 1.15f, height - 2.05f, height - .96f, 0, .035f, "CornerGlass");
                count++;
                break;
            }

            Vector3[] Wing(float depth) => new[]
            {
                left + rearward * depth, right + rearward * depth,
                right + rearward * .035f, left + rearward * .035f
            };
        }
        return count;
    }

    (int buildings, int triangles) PlaceHousingRow(Transform parent, Street street, int side, float endMargin,
        CityRoadArea parcelRow, CityRoadArea block, Building apartment, Building narrow, List<CityRoadArea> occupied,
        List<CityRoadArea> footprints, Building fourStorey = null)
    {
        float length = Vector3.Distance(street.a.Centre, street.b.Centre);
        float cursor = endMargin;
        int count = 0, triangles = 0;
        var depths = new[] { 1f, .94f, .88f, .82f, .78f };
        while (cursor < length - endMargin)
        {
            if (fourStorey != null && count % 3 == 1 && TryPlace(fourStorey)) continue;
            if (!TryPlace(apartment) && !TryPlace(narrow)) cursor += .65f;
        }
        return (count, triangles);

        bool TryPlace(Building building)
        {
            var bounds = building.bounds;
            float width = bounds.size.x;
            if (cursor + width > length - endMargin) return false;
            var station = street.Sample((cursor + width / 2) / length);
            var rotation = Quaternion.LookRotation(-side * station.right);
            var front = FrontageLine(street, station, side) + side * station.right * .08f;
            foreach (float depthScale in depths)
            {
                var centre = bounds.center;
                centre.z *= depthScale;
                var size = bounds.size;
                size.z *= depthScale;
                var position = front - rotation * new Vector3(bounds.center.x, 0, bounds.max.z * depthScale);
                var footprint = BuildingFootprint(new Bounds(centre, size), position, rotation, .02f);
                if (!footprint.boundary.All(point => CityRoadNetwork.Inside(point, parcelRow.boundary) &&
                    CityRoadNetwork.Inside(point, block.boundary)) || occupied.Any(area => Overlaps(footprint, area))) continue;
                var copy = (GameObject)PrefabUtility.InstantiatePrefab(building.prefab, parent);
                copy.transform.SetPositionAndRotation(position, rotation);
                var scale = copy.transform.localScale;
                scale.z *= depthScale;
                copy.transform.localScale = scale;
                occupied.Add(footprint);
                footprints.Add(footprint);
                cursor += width + RowGap;
                count++;
                triangles += building.triangles;
                return true;
            }
            return false;
        }
    }
}
