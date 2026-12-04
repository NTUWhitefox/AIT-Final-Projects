using System;
using System.Collections.Generic;
using System.Linq;
using AIT.Riding;
using UnityEngine;

public sealed partial class NavigationDistrictBuilder
{
    [Serializable] sealed class ApartmentTower
    {
        public string from, to;
        public int side, floors;
        public float station, width, depth;
    }

    void BuildApartmentTowers(Layout layout, CityRoadArea[] parcels, List<CityRoadArea> occupied, List<CityRoadArea> buildings)
    {
        CreateSurfaceMaterial("ApartmentBase", new Color32(167, 156, 146, 255));
        CreateSurfaceMaterial("ApartmentWall", new Color32(211, 207, 191, 255));
        CreateSurfaceMaterial("ApartmentRail", new Color32(86, 99, 103, 255));
        foreach (var tower in layout.apartmentTowers)
        {
            var street = layout.streets.Single(road => road.from == tower.from && road.to == tower.to);
            var station = street.Sample(tower.station);
            var outward = -tower.side * station.right;
            var along = Vector3.Cross(outward, Vector3.up);
            var front = FrontageLine(street, station, tower.side) - outward * 1.2f;
            Vector3[] Shape(float sideInset, float frontInset, float backInset) => new[]
            {
                front - along * (tower.width / 2 - sideInset) - outward * frontInset,
                front + along * (tower.width / 2 - sideInset) - outward * frontInset,
                front + along * (tower.width / 2 - sideInset) - outward * (tower.depth - backInset),
                front - along * (tower.width / 2 - sideInset) - outward * (tower.depth - backInset)
            };
            var baseOutline = Shape(0, 0, 0);
            var footprint = Area(baseOutline);
            if (!parcels.Any(parcel => ContainsPlot(parcel, footprint)))
                throw new InvalidOperationException($"Apartment on {tower.from}/{tower.to} does not fit its southern block.");
            if (occupied.Any(area => Overlaps(footprint, area)))
                throw new InvalidOperationException($"Apartment on {tower.from}/{tower.to} intersects a reserved area.");
            occupied.Add(footprint);
            buildings.Add(footprint);

            const float podiumHeight = 6.45f;
            const float storyHeight = 2.94f;
            BlockVolume(baseOutline.ToArray(), podiumHeight, "ApartmentBase");
            var upper = Shape(1.7f, 1.9f, 2.3f);
            float top = podiumHeight + (tower.floors - 2) * storyHeight;
            BlockVolume(upper.Select(point => point + Vector3.up * podiumHeight).ToArray(), top - podiumHeight, "ApartmentWall");
            var roof = (upper[0] + upper[2]) / 2 + Vector3.up * top;
            BlockVolume(Rectangle(roof, along * 2.7f, outward * 3.9f), 2.25f, "ApartmentWall");
            Polygon("DoorConcrete", Rectangle(front + outward * .61f + Vector3.up * .013f, along * 2.2f, outward * .61f));
            for (int side = 0; side < upper.Length; side++)
            {
                var a = upper[side];
                var b = upper[(side + 1) % upper.Length];
                float length = Vector3.Distance(a, b);
                FacadeStrip(a, b, 0, length, top - .28f, top + .21f, -.17f, .12f, "ApartmentBase");
                int bays = Mathf.FloorToInt(length / 3.6f);
                float pitch = length / bays;
                for (int floor = 0; floor < tower.floors - 2; floor++)
                for (int bay = 0; bay < bays; bay++)
                {
                    float x = (bay + .5f) * pitch;
                    float y = podiumHeight + floor * storyHeight;
                    FacadeStrip(a, b, x - .99f, x + .99f, y + .88f, y + 2.31f, 0, .06f, "CornerGlass");
                    FacadeStrip(a, b, x - .035f, x + .035f, y + .88f, y + 2.31f, .06f, .087f, "ApartmentRail");
                    if ((bay + side) % 3 != 1) continue;
                    FacadeStrip(a, b, x - 1.33f, x + 1.33f, y + .16f, y + .34f, 0, 1.02f, "ApartmentWall");
                    FacadeStrip(a, b, x - 1.30f, x + 1.30f, y + .34f, y + 1.15f, .93f, .99f, "ApartmentRail");
                }
                var bottomA = baseOutline[side];
                var bottomB = baseOutline[(side + 1) % baseOutline.Length];
                float frontLength = Vector3.Distance(bottomA, bottomB);
                FacadeStrip(bottomA, bottomB, .6f, frontLength - .6f, 3.45f, 5.93f, 0, .07f, "ApartmentRail");
                for (float rib = .8f; rib < frontLength - .65f; rib += .66f)
                    FacadeStrip(bottomA, bottomB, rib, rib + .095f, 3.45f, 5.93f, .072f, .18f, "ApartmentBase");
                for (float bay = 2; bay < frontLength - 1.9f; bay += 3.5f)
                    FacadeStrip(bottomA, bottomB, bay - 1.16f, bay + 1.16f, .85f, 2.98f, 0, .057f, "CornerGlass");
                if (side == 0)
                {
                    float centre = frontLength / 2;
                    FacadeStrip(bottomA, bottomB, centre - 1.52f, centre + 1.52f, .04f, 2.84f, .059f, .093f, "CornerFrame");
                    FacadeStrip(bottomA, bottomB, centre - 2.1f, centre + 2.1f, 2.85f, 3.14f, 0, 1.28f, "ApartmentBase");
                }
            }
        }
    }
}
