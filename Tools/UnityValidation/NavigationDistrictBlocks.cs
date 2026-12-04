// Offline street frontage and block infill for Navigation District.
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
    const float RowGap = .10f;
    const float FireLaneWidth = 1.25f;
    Vector3 passageCamera, passageTarget;

    sealed class Building
    {
        public readonly GameObject prefab;
        public readonly Bounds bounds;
        public readonly int triangles;
        public Building(string name, string directory = KoboPrefabs)
        {
            prefab = AssetDatabase.LoadAssetAtPath<GameObject>(directory + name + ".prefab");
            if (!prefab) throw new FileNotFoundException("Missing Kobo prefab: " + name);
            var scratch = Object.Instantiate(prefab, Vector3.zero, Quaternion.identity);
            var renderers = scratch.GetComponentsInChildren<MeshRenderer>().Where(r => r.enabled).ToArray();
            bounds = renderers[0].bounds;
            foreach (var renderer in renderers)
            {
                bounds.Encapsulate(renderer.bounds);
                var mesh = renderer.GetComponent<MeshFilter>().sharedMesh;
                for (int i = 0; i < mesh.subMeshCount; i++) triangles += (int)mesh.GetIndexCount(i) / 3;
            }
            Object.DestroyImmediate(scratch);
        }
    }

    string BuildFrontages(Transform parent, Layout layout)
    {
        var combined = PrepareJoinedApartment();
        var shopHouses = new[]
        {
            combined, new Building("tb_kanban_shop_2f_01"), combined, new Building("tb_kanban_shop_2f_01_b"),
            new Building("tb_shop_house_3f_01_c"),
            new Building("tb_pencil_building_6f_01")
        };
        var houses = new[]
        {
            combined, combined, new Building("tb_house_modern_2f_01"), combined
        };
        var woodApartment = new Building("tb_wooden_apartment_2f_01");
        var workshops = new[] { new Building("tb_warehouse_workshop_01"), houses[1], shopHouses[1] };
        var apartments = new[] { combined, new Building("tb_mansion_5f_01"), woodApartment, new Building("tb_danchi_4f_01") };
        var occupied = roadAreas.Concat(frontageBuffers).ToList();
        BuildOpenSpaces(parent, layout.openSpaces, occupied);
        BuildPlanters(layout, occupied);
        var fixtures = occupied.ToArray();
        var buildings = new List<CityRoadArea>();
        var scenery = new GameObject("Kobo street frontages");
        scenery.transform.SetParent(parent, false);
        referenceApartment = BuildWestCorner(scenery.transform, layout.westCorner, combined, occupied, buildings);
        CityRoadArea Boundary(string[] ids) => Area(ids.Select(id => layout.junctions.Single(node => node.id == id).Centre).ToArray());
        bool Within(CityRoadArea face, CityRoadArea block) => face.boundary.All(point => CityRoadNetwork.Inside(point, block.boundary));
        var northBlock = Boundary(layout.residentialBlock.junctions);
        var eastBlock = Boundary(layout.eastHousingBoundary);
        var reviewBlock = Boundary(layout.reviewHousingBoundary);
        var centralBlock = Boundary(layout.centralHousingBoundary);
        var arterialNorthBlock = Boundary(layout.arterialNorthHousingBoundary);
        var westBlock = Boundary(layout.westHousingBoundary);
        var faces = CityBlocks(layout.junctions);
        var northParcels = faces.Where(face => Within(face, northBlock)).ToArray();
        var eastParcels = faces.Where(face => Within(face, eastBlock)).ToArray();
        var reviewParcels = faces.Where(face => Within(face, reviewBlock)).ToArray();
        var centralParcels = faces.Where(face => Within(face, centralBlock)).ToArray();
        var arterialNorthParcels = centralParcels.Where(face => Within(face, arterialNorthBlock)).ToArray();
        var westParcels = faces.Where(face => Within(face, westBlock)).ToArray();
        var southParcels = faces.Where(face => face.bounds.yMax <= World(0, 0).z + .01f)
            .OrderBy(face => face.bounds.center.x).ToArray();
        var detailed = northParcels.Concat(eastParcels).Concat(reviewParcels).Concat(centralParcels)
            .Concat(westParcels).Concat(southParcels).ToArray();
        if (eastParcels.Length != 4 || northParcels.Length != 4 || reviewParcels.Length != 2 || centralParcels.Length != 8 || westParcels.Length != 4)
            throw new InvalidOperationException($"Unexpected residential parcels: {eastParcels.Length} east, {northParcels.Length} north, {reviewParcels.Length} at the connector, {centralParcels.Length} central, {westParcels.Length} west.");
        if (arterialNorthParcels.Length != 3)
            throw new InvalidOperationException($"The two cross alleys should divide the arterial frontage into three blocks, found {arterialNorthParcels.Length}.");
        if (detailed.Distinct().Count() != faces.Count)
            throw new InvalidOperationException("Every enclosed block needs a housing layout or a designated open space.");
        foreach (var parcel in detailed)
        {
            var outline = parcel.boundary;
            var corners = outline.Where((point, index) =>
            {
                var incoming = point - outline[(index + outline.Length - 1) % outline.Length];
                var outgoing = outline[(index + 1) % outline.Length] - point;
                return Vector3.Dot(incoming, outgoing) <= 0 ||
                    Vector3.Cross(incoming.normalized, outgoing).sqrMagnitude > .000001f;
            });
            Polygon("ResidentialCourt", corners.Select(point => point - Vector3.up * .003f).ToArray());
        }
        ReserveRearPassages(layout.rearPassages, occupied);
        BuildAuthoredInfill(layout.frontageInfill, detailed, occupied, buildings);
        var housing = BuildHousingRows(scenery.transform, layout, northBlock, combined, shopHouses[4], occupied, buildings);
        var eastHousing = BuildStreetFacingHousing(scenery.transform, "East residential rows", layout, eastParcels, combined, shopHouses[4], occupied, buildings);
        var reviewHousing = BuildStreetFacingHousing(scenery.transform, "Connector residential rows", layout, reviewParcels, combined, shopHouses[4], occupied, buildings);
        int firstCentralPlot = buildings.Count;
        var centralHousing = BuildStreetFacingHousing(scenery.transform, "Central residential rows", layout, centralParcels, woodApartment, shopHouses[4], occupied, buildings);
        var centralHousePlots = buildings.Skip(firstCentralPlot).ToArray();
        int attachedWings = BuildAttachedRearWings(arterialNorthParcels, centralHousePlots, occupied, buildings, parallelToArterial: true);
        var westHousing = BuildStreetFacingHousing(scenery.transform, "Western residential rows", layout, westParcels, combined, shopHouses[4], occupied, buildings);
        var rearHousing = BuildRearFrontages(scenery.transform, layout.rearPassages, detailed, woodApartment, shopHouses[4], occupied, buildings);
        BuildApartmentTowers(layout, southParcels, occupied, buildings);
        int firstSouthPlot = buildings.Count;
        var southHousing = BuildStreetFacingHousing(scenery.transform, "South residential rows", layout, southParcels,
            combined, shopHouses[4], occupied, buildings, apartments[3]);
        var southHousePlots = buildings.Skip(firstSouthPlot).ToArray();
        int southWings = BuildAttachedRearWings(southParcels, southHousePlots, occupied, buildings);
        int count = 1, triangleCount = combined.triangles, joined = 0, passages = 0, paired = 1;
        foreach (var street in layout.streets)
        foreach (int side in new[] {-1, 1})
        {
            bool arterial = street.lanesPerDirection == 2;
            var choices = street.frontage switch
            {
                "apartments" => apartments,
                "workshops" => workshops,
                "shops" => shopHouses,
                _ => arterial ? shopHouses : houses
            };
            float end = Vector3.Distance(street.a.Centre, street.b.Centre);
            // Keep the junction mouths open. Footprints trim the excess at skewed corners.
            float startMargin = street.a.arms.Count > 1 ? 10 : 5f;
            float endMargin = street.b.arms.Count > 1 ? 10 : 5f;
            int pick = side > 0 ? 1 : 0;
            int run = 0;
            float cursor = startMargin;
            float lastEnd = float.NegativeInfinity;
            Building last = null;
            while (cursor < end - endMargin - 3)
            {
                bool placed = false;
                for (int i = 0; i < choices.Length; i++)
                {
                    var building = choices[(pick + i) % choices.Length];
                    var bounds = building.bounds;
                    float width = bounds.size.x;
                    if (cursor + width > end - endMargin) continue;
                    var section = street.Sample((cursor + width / 2) / end);
                    var rotation = Quaternion.LookRotation(-side * section.right);
                    var front = FrontageLine(street, section, side);
                    var position = front - rotation * new Vector3(bounds.center.x, 0, bounds.max.z);
                    var footprint = BuildingFootprint(bounds, position, rotation, .025f);
                    if (detailed.Any(parcel => Overlaps(footprint, parcel)) ||
                        occupied.Any(other => Overlaps(footprint, other))) continue;
                    occupied.Add(footprint);
                    buildings.Add(footprint);
                    var copy = (GameObject)PrefabUtility.InstantiatePrefab(building.prefab, scenery.transform);
                    copy.transform.SetPositionAndRotation(position, rotation);
                    if (building == combined)
                    {
                        paired++;
                        if (!referenceApartment && arterial && street.from == "west" && side == -1)
                            referenceApartment = copy.transform;
                    }
                    count++;
                    triangleCount += building.triangles;
                    pick += i + 1;
                    placed = true;

                    float gap = cursor - lastEnd;
                    if (last != null && !street.curved && street.endWidth <= 0 && gap < .19f)
                    {
                        JoinRow(street, side, (cursor + lastEnd) / (2 * end), last, building);
                        joined++;
                    }
                    else if (last != null && !street.curved && street.endWidth <= 0 && Mathf.Abs(gap - FireLaneWidth) < .07f)
                    {
                        AddFireLane(street, side, (cursor + lastEnd) / (2 * end), last, building, passageTarget == Vector3.zero && arterial);
                        passages++;
                        run = 0;
                    }
                    else run = 0;
                    last = building;
                    lastEnd = cursor + width;
                    cursor = lastEnd + (++run == 4 ? FireLaneWidth : RowGap);
                    break;
                }
                if (!placed) cursor += 1.25f;
            }
        }
        if (count < 20 || passages == 0 || passageTarget == Vector3.zero)
            throw new InvalidOperationException("Too few continuous frontages or no illustrated fire lane");
        var cornerSites = FindResidentialCornerSites(detailed);
        FitRemainingCorners(cornerSites, occupied, buildings);
        int closedGaps = CloseFrontageGaps(layout, detailed, occupied, buildings);
        string cornerReport = FinishCornerAudit(cornerSites, occupied, buildings);
        layout.fittedCorners = fittedCornerPlots.ToArray();
        BuildAuthoredInfill(layout.pocketInfill, detailed, occupied, buildings);
        int annexes = CloseFrontageGaps(layout, detailed, occupied, buildings, annexes: true);
        layout.builtPlots = buildings.ToArray();
        float southCoverage = BuildingCoverage(southParcels, fixtures, layout.builtPlots);
        return $"{count} Kobo frontages, including {paired} paired apartments; {joined} continuous joins, {passages} cross-passages at {FireLaneWidth:F2} m. " +
            $"{housing.buildings} authored frontages in the north rows, {eastHousing.buildings} in the east parcels, {reviewHousing.buildings} beside the western connector, {centralHousing.buildings} in the central parcels and {westHousing.buildings} in the west parcels. " +
            $"{rearHousing.buildings} rear frontages on {layout.rearPassages.Length} paved service passages. " +
            $"{layout.frontageInfill.Length} authored infill buildings and {closedGaps} additional narrow frontages. " +
            $"{fittedCornerPlots.Count} parcel-shaped corner buildings. {cornerReport} " +
            $"{layout.pocketInfill.Length} annotated gaps fitted and {annexes} small annexes beside existing houses. " +
            $"Three arterial north blocks with {attachedWings} rear wings attached to the front rows. " +
            $"{southParcels.Length} southern blocks with {southHousing.buildings} street-facing homes, {southWings} connected rear buildings and {layout.apartmentTowers.Length} towers; {southCoverage:P0} of usable southern area covered by building footprints. " +
            $"{triangleCount + housing.triangles + eastHousing.triangles + reviewHousing.triangles + centralHousing.triangles + westHousing.triangles + rearHousing.triangles + southHousing.triangles} prefab triangles before culling. Measured Unity bounds (W/H/D): " +
            $"{combined.bounds.size.ToString("F2")} m paired apartment exterior, {woodApartment.bounds.size.ToString("F2")} m two-storey apartment.";
    }

    static Vector3 FrontageLine(Street street, Section section, int side)
        => section.At(side * (section.halfWidth + street.sidewalk + (street.raisedSidewalk ? .38f : .20f)), street.SidewalkHeight);

    void JoinRow(Street street, int side, float t, Building a, Building b)
    {
        var section = street.Sample(t);
        var front = FrontageLine(street, section, side);
        var inward = section.right * side;
        float depth = Mathf.Min(a.bounds.size.z, b.bounds.size.z) - 1;
        float height = Mathf.Min(a.bounds.size.y, b.bounds.size.y) - 1.1f;
        var corners = Rectangle(front + inward * (depth / 2 + .7f), section.forward * .235f, inward * (depth / 2));
        BlockVolume(corners, height, "Facade0");
    }

    void AddFireLane(Street street, int side, float t, Building a, Building b, bool show)
    {
        var section = street.Sample(t);
        var front = FrontageLine(street, section, side);
        var inward = section.right * side;
        float depth = Mathf.Min(a.bounds.size.z, b.bounds.size.z);
        var ground = Rectangle(front + inward * (depth / 2) + Vector3.up * .006f,
            section.forward * (FireLaneWidth / 2), inward * (depth / 2));
        Polygon("Curb", ground);
        if (!show) return;
        passageCamera = front - inward * 3.4f - section.forward * 5.5f + Vector3.up * 1.55f;
        passageTarget = front + inward * 2.5f + Vector3.up * 2.1f;
    }

    static List<CityRoadArea> CityBlocks(Node[] nodes)
    {
        var around = nodes.ToDictionary(node => node, node => node.arms.OrderBy(arm =>
            Mathf.Atan2(arm.Port.forward.z, arm.Port.forward.x)).ToArray());
        var visited = new HashSet<Arm>();
        var faces = new List<CityRoadArea>();
        foreach (var start in nodes.SelectMany(node => node.arms))
        {
            if (visited.Contains(start)) continue;
            var points = new List<Vector3>();
            var edge = start;
            do
            {
                if (!visited.Add(edge)) throw new InvalidOperationException("Street graph has overlapping faces");
                int steps = edge.street.curved ? 12 : 1;
                for (int i = 0; i < steps; i++)
                {
                    float t = (float)i / steps;
                    points.Add(edge.street.Sample(edge.atStart ? t : 1 - t).centre);
                }
                var outlets = around[edge.Other];
                int reverse = Array.FindIndex(outlets, arm => arm.street == edge.street);
                edge = outlets[(reverse + outlets.Length - 1) % outlets.Length];
            } while (edge != start);
            float area = 0;
            for (int i = 0; i < points.Count; i++)
            {
                var a = points[i];
                var b = points[(i + 1) % points.Count];
                area += a.x * b.z - a.z * b.x;
            }
            if (area > 600) faces.Add(Area(points.ToArray()));
        }
        return faces;
    }

    static float BuildingCoverage(CityRoadArea[] blocks, CityRoadArea[] excluded, CityRoadArea[] buildings)
    {
        bool Covers(CityRoadArea area, Vector3 p) => area.bounds.Contains(new Vector2(p.x, p.z)) && CityRoadNetwork.Inside(p, area.boundary);
        int eligible = 0, built = 0;
        foreach (var block in blocks)
        for (float z = block.bounds.yMin + 2; z < block.bounds.yMax; z += 4)
        for (float x = block.bounds.xMin + 2; x < block.bounds.xMax; x += 4)
        {
            var p = new Vector3(x, 0, z);
            if (!Covers(block, p) || excluded.Any(area => Covers(area, p))) continue;
            eligible++;
            if (buildings.Any(area => Covers(area, p))) built++;
        }
        return eligible > 0 ? (float)built / eligible : 0;
    }

    static Vector3[] Rectangle(Vector3 p, Vector3 right, Vector3 depth)
        => new[] {p - right - depth, p - right + depth, p + right + depth, p + right - depth};

    void BlockVolume(Vector3[] corners, float height, string walls, string roof = "Roof")
    {
        Vector3 raised = Vector3.up * height;
        Polygon(roof, corners.Select(corner => corner + raised).ToArray());
        // The whole perimeter determines the wall winding, including concave corners.
        float winding = 0;
        for (int i = 1; i < corners.Length - 1; i++)
            winding += Vector3.Cross(corners[i] - corners[0], corners[i + 1] - corners[0]).y;
        if (winding < 0) Array.Reverse(corners);
        for (int i = 0; i < corners.Length; i++)
        {
            var a = corners[i];
            var b = corners[(i + 1) % corners.Length];
            Polygon(walls, a, b, b + raised, a + raised);
        }
    }

    void BuildOpenSpaces(Transform parent, OpenSpace[] spaces, List<CityRoadArea> occupied)
    {
        foreach (var space in spaces)
        {
            var boundary = space.Footprint();
            var area = Area(boundary);
            var obstruction = occupied.FirstOrDefault(other => Overlaps(area, other));
            if (obstruction != null)
                throw new InvalidOperationException($"Open space {space.id} intersects reserved ground at {obstruction.bounds}.");
            occupied.Add(area);
            if (space.id == "school-yard")
            {
                Polygon("ResidentialCourt", boundary.Select(point => point + Vector3.up * .016f).ToArray());
                BuildSchool(boundary);
                continue;
            }
            var centre = World(space.x, space.north);
            var x = Vector3.right * (space.width / 2);
            var z = Vector3.forward * (space.depth / 2);
            var ground = Material(space.id == "park" ? "Leaves" : "Pavement");
            Box(parent, space.id, centre, new Vector3(space.width, .03f, space.depth), ground);
            // Separate root so the ground slab's scale never stretches its fixtures.
            var fixtures = new GameObject(space.id + " fixtures").transform;
            fixtures.SetParent(parent, false);
            for (int i = 0; i < 5; i++)
            {
                var p = centre + (i - 2) * x * .32f + z * (i % 2 == 0 ? .68f : -.54f);
                PlaceTree(fixtures, p, 3.7f + i % 2 * .45f);
            }
            Box(fixtures, "Footpath", centre + Vector3.up * .017f, new Vector3(space.width * .86f, .012f, 2), Material("Pavement"));
        }
    }

    static void PlaceTree(Transform parent, Vector3 point, float crownHeight)
    {
        Box(parent, "Tree trunk", point + Vector3.up * 1.5f, new Vector3(.2f, 3, .2f), Material("Trunks"));
        var crown = GameObject.CreatePrimitive(PrimitiveType.Sphere);
        crown.name = "Tree crown";
        crown.transform.SetParent(parent, false);
        crown.transform.position = point + Vector3.up * crownHeight;
        crown.transform.localScale = new Vector3(3.3f, 3.8f, 3.1f);
        crown.GetComponent<MeshRenderer>().sharedMaterial = Material("Leaves");
        Object.DestroyImmediate(crown.GetComponent<Collider>());
    }

    void BuildSchool(Vector3[] boundary)
    {
        // Follow the clipped south-west corner before the rear wall meets the through lane.
        var southSpan = boundary[2] - boundary[1];
        var along = southSpan.normalized;
        var outward = Vector3.Cross(Vector3.up, along);
        var southWest = boundary[1] + Vector3.forward * .34f;
        var southEast = boundary[2] - along + Vector3.forward * .34f;
        var southwestChamfer = boundary[0] + Vector3.right + Vector3.forward * .45f;
        var east = boundary[3] - Vector3.right - Vector3.forward * 1.55f;
        var west = boundary[4] + Vector3.right - Vector3.forward * 1.55f;
        var front = (east + west) / 2;
        var rear = Vector3.Lerp(southWest, southEast, (front.x - southWest.x) / (southEast.x - southWest.x));
        var entry = front + Vector3.right * 3;
        var rearGate = along * 1.85f;
        Fence(west, entry - Vector3.right * 3.25f);
        Fence(entry + Vector3.right * 3.25f, east);
        Fence(east, southEast);
        Fence(southwestChamfer, west);
        BrickWall(southwestChamfer, southWest);
        BrickWall(southWest, rear - rearGate);
        BrickWall(rear + rearGate, southEast);
        Fence(rear - rearGate, rear + rearGate, true);
        Polygon("DoorConcrete", Rectangle((southEast + southWest) / 2 + outward * .33f + Vector3.up * .022f,
            (southEast - southWest) / 2, outward * .33f));
        Polygon("DoorConcrete", Rectangle(rear - outward * 1.5f + Vector3.up * .027f, along * 1.8f, outward * 2.1f));

        foreach (float side in new[] { -1f, 1f })
        {
            var post = entry + Vector3.right * (side * 3.28f);
            BlockVolume(Rectangle(post, Vector3.right * .33f, Vector3.forward * .36f), 2.85f, "CornerWall", "CornerTrim");
            var rearPost = rear + along * (side * 1.93f);
            BlockVolume(Rectangle(rearPost, along * .21f, outward * .23f), 1.86f, "SchoolBrick", "SchoolBrickJoint");
        }
        BlockVolume(Rectangle(entry + Vector3.up * 2.75f, Vector3.right * 3.78f, Vector3.forward * .59f),
            .27f, "CornerAwning", "CornerTrim");
        // Pedestrians can walk from the road shoulder through the gate to the schoolyard.
        Polygon("Pavement", Rectangle(entry + Vector3.up * .024f + Vector3.forward * 5.1f,
            Vector3.right * 22.4f, Vector3.forward * 1.1f));
        Polygon("DoorConcrete", Rectangle(entry + Vector3.up * .032f + Vector3.forward * .64f,
            Vector3.right * 2.9f, Vector3.forward * 5.9f));
        var court = rear + Vector3.forward * 15.4f + Vector3.up * .023f;
        Polygon("SchoolCourt", Rectangle(court, Vector3.right * 18, Vector3.forward * 10));
        foreach (float side in new[] { -1f, 1f })
        {
            Polygon("White", Rectangle(court + Vector3.up * .004f + Vector3.right * (side * 17.5f),
                Vector3.right * .045f, Vector3.forward * 9.5f));
            Polygon("White", Rectangle(court + Vector3.up * .004f + Vector3.forward * (side * 9.5f),
                Vector3.right * 17.5f, Vector3.forward * .045f));
        }
        Polygon("White", Rectangle(court + Vector3.up * .004f, Vector3.right * .045f, Vector3.forward * 9.5f));
        var wing = (entry + rear) / 2 - Vector3.right * 1.5f + Vector3.forward * 10;
        BlockVolume(Rectangle(wing, Vector3.right * 19, Vector3.forward * 5), 9.0f, "CornerWall", "CornerTrim");
        var northEast = wing + Vector3.forward * 5 + Vector3.right * 19;
        var northWest = northEast - Vector3.right * 38;
        var southWingWest = northWest - Vector3.forward * 10;
        var southWingEast = northEast - Vector3.forward * 10;
        Classrooms(northEast, northWest, 9, 3, true);
        Classrooms(southWingWest, southWingEast, 9, 3, false);
        Classrooms(southWingEast, northEast, 2, 3, false);
        var annex = wing - Vector3.right * 15.5f + Vector3.forward * 16.5f;
        BlockVolume(Rectangle(annex, Vector3.right * 3.5f, Vector3.forward * 11.5f), 6.05f, "CornerWall", "CornerTrim");
        Classrooms(annex + Vector3.right * 3.5f - Vector3.forward * 11.5f,
            annex + Vector3.right * 3.5f + Vector3.forward * 11.5f, 5, 2, false);

        var trees = new[] { entry + new Vector3(-12, 0, -4), entry + new Vector3(8, 0, -5),
            entry + new Vector3(22, 0, -12), east + new Vector3(-3.4f, 0, -27), east + new Vector3(-3.1f, 0, -42),
            west + new Vector3(4.25f, 0, -7), rear + new Vector3(7, 0, 2.8f),
            southWest + new Vector3(9, 0, 3.8f), southEast + new Vector3(-10, 0, 3.75f) };
        for (int index = 0; index < trees.Length; index++)
        {
            Vector3 tree = trees[index];
            BlockVolume(Rectangle(tree, Vector3.right * 1.44f, Vector3.forward * 1.16f), .17f, "CornerTrim", "Leaves");
            BuildTree(tree + Vector3.up * .17f, .88f + .13f * (index % 3), index);
        }

        void Classrooms(Vector3 start, Vector3 end, int bays, int floors, bool mainFront)
        {
            float length = Vector3.Distance(start, end);
            float pitch = (length - 1.1f) / bays;
            float width = pitch * .69f;
            for (int floor = 0; floor < floors; floor++)
            {
                float baseY = floor * 2.85f;
                FacadeStrip(start, end, .25f, length - .25f, baseY + .25f, baseY + .43f, .02f, .21f, "CornerTrim");
                for (int bay = 0; bay < bays; bay++)
                {
                    float left = .55f + (bay + .5f) * pitch - width / 2;
                    float sill = baseY + (mainFront && floor == 0 && bay == bays / 2 ? .08f : .80f);
                    FacadeStrip(start, end, left, left + width, sill, baseY + 2.20f, .025f, .075f, "CornerFrame");
                    FacadeStrip(start, end, left + .09f, left + width - .09f, sill + .11f, baseY + 2.12f, .076f, .092f, "CornerGlass");
                    FacadeStrip(start, end, left + width / 2 - .035f, left + width / 2 + .035f, sill, baseY + 2.20f, .093f, .112f, "CornerFrame");
                }
            }
        }

        void BrickWall(Vector3 start, Vector3 end)
        {
            float length = Vector3.Distance(start, end);
            FacadeStrip(start, end, 0, length, 0, 1.12f, -.13f, .13f, "SchoolBrick");
            FacadeStrip(start, end, 0, length, 1.12f, 1.20f, -.19f, .19f, "SchoolBrickJoint");
            for (float height = .14f; height < 1.10f; height += .14f)
                FacadeStrip(start, end, 0, length, height - .009f, height + .009f, .13f, .136f, "SchoolBrickJoint");
            for (int course = 1; course < 7; course++)
            for (float tile = 1.0f + (course * .71f % 1.6f); tile + .47f < length; tile += 1.66f + (course % 3) * .19f)
                FacadeStrip(start, end, tile, tile + .47f, course * .14f + .01f, (course + 1) * .14f - .01f, .131f, .143f, "SchoolBrickWarm");
            int panels = Mathf.CeilToInt(length / 4.7f);
            for (int panel = 0; panel <= panels; panel++)
            {
                float pier = Mathf.Lerp(.15f, length - .15f, (float)panel / panels);
                FacadeStrip(start, end, pier - .15f, pier + .15f, 0, 1.33f, -.22f, .22f, "SchoolBrick");
                FacadeStrip(start, end, pier - .19f, pier + .19f, 1.33f, 1.41f, -.25f, .25f, "SchoolBrickJoint");
            }
        }

        void Fence(Vector3 start, Vector3 end, bool gate = false)
        {
            float length = Vector3.Distance(start, end);
            float bottom = gate ? .09f : .42f;
            float top = gate ? 1.71f : 1.34f;
            if (!gate) FacadeStrip(start, end, 0, length, 0, .42f, -.12f, .12f, "CornerWall");
            FacadeStrip(start, end, 0, length, top - .11f, top - .06f, -.055f, .055f, "CornerFrame");
            int bays = Mathf.CeilToInt(length / 3.1f);
            for (int bay = 0; bay <= bays; bay++)
            {
                float post = Mathf.Lerp(.08f, length - .08f, (float)bay / bays);
                FacadeStrip(start, end, post - .075f, post + .075f, bottom, top, -.07f, .07f, "CornerFrame");
            }
            for (float distance = .34f; distance < length - .15f; distance += .34f)
                FacadeStrip(start, end, distance - .016f, distance + .016f, bottom, top - .06f, -.025f, .025f, "CornerFrame");
        }
    }

    static CityRoadArea BuildingFootprint(Bounds bounds, Vector3 position, Quaternion rotation, float gap)
    {
        var min = bounds.min;
        var max = bounds.max;
        Vector3 Corner(float x, float z)
        {
            var point = position + rotation * new Vector3(x, 0, z);
            point.y = 0;
            return point;
        }
        return Area(new[]
        {
            Corner(min.x - gap, min.z - gap), Corner(max.x + gap, min.z - gap),
            Corner(max.x + gap, max.z + gap), Corner(min.x - gap, max.z + gap)
        });
    }

    static bool Overlaps(CityRoadArea a, CityRoadArea b)
    {
        if (!a.bounds.Overlaps(b.bounds)) return false;
        if (a.boundary.Any(point => CityRoadNetwork.Inside(point, b.boundary)) ||
            b.boundary.Any(point => CityRoadNetwork.Inside(point, a.boundary))) return true;
        for (int i = 0; i < a.boundary.Length; i++)
        for (int j = 0; j < b.boundary.Length; j++)
        {
            var p = a.boundary[i];
            var q = a.boundary[(i + 1) % a.boundary.Length];
            var r = b.boundary[j];
            var s = b.boundary[(j + 1) % b.boundary.Length];
            float Side(Vector3 start, Vector3 end, Vector3 point) => Vector3.Cross(end - start, point - start).y;
            if (Side(p, q, r) * Side(p, q, s) < 0 && Side(r, s, p) * Side(r, s, q) < 0) return true;
        }
        return false;
    }

}
