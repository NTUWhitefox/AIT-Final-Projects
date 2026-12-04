using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AIT.Riding;
using AIT.Riding.Editor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

public sealed partial class NavigationDistrictBuilder
{
    public static void RunHazardRefresh()
    {
        var scene = EditorSceneManager.OpenScene(RideScenes.NavigationDistrictPath);
        var layout = ReadLayout(out var nodes);
        var traffic = Object.FindFirstObjectByType<DistrictTrafficFlow>();
        BuildHazards(traffic, layout, nodes);
        if (!EditorSceneManager.SaveScene(scene)) throw new InvalidOperationException("Could not save the obstacle pilot.");
    }

    static void BuildHazards(DistrictTrafficFlow traffic, Layout layout, Dictionary<string, Node> nodes)
    {
        var session = traffic.session;
        var root = session.transform.Find("Forward obstacle actors");
        if (root) Object.DestroyImmediate(root.gameObject);
        root = new GameObject("Forward obstacle actors").transform;
        root.SetParent(session.transform, false);
        var hazards = session.GetComponent<RideHazardEvents>();
        if (!hazards) hazards = session.gameObject.AddComponent<RideHazardEvents>();
        hazards.traffic = traffic;
        traffic.hazards = hazards;
        var scooter = traffic.vehicles.Single(vehicle => vehicle.name == "Scooter on the western connector");
        var sedan = traffic.vehicles.Single(vehicle => vehicle.name == "Sedan leaving the western entrance");
        var walkers = traffic.pedestrians.Where(pedestrian => pedestrian.animationPlayer && pedestrian.walkClip).ToArray();
        var walker = walkers.First(pedestrian => pedestrian.speed < 1.25f);
        var otherWalker = walkers.First(pedestrian => pedestrian.speed > 1.32f);
        var report = new List<string>();

        RideHazardSite Add(string id, RideHazardKind kind, Component template, Vector3 approach, Vector3 conflict,
            float halfLane, float speed, Vector3[] path, float roll = 0, bool indicate = false,
            int roadsideGroup = 0, float walkAlong = 0, float acceleration = 0, float leadAdjustment = 0)
        {
            var obj = Object.Instantiate(template.gameObject, root, true);
            obj.name = id + " " + kind;
            var moved = obj.AddComponent<RideHazardActor>();
            moved.body = obj.GetComponent<Collider>();
            moved.wheels = Array.Empty<Transform>();
            moved.turnLamps = Array.Empty<Renderer>();
            if (obj.TryGetComponent<CityTrafficVehicle>(out var vehicle))
            {
                moved.wheels = vehicle.wheels;
                moved.wheelRadius = vehicle.wheelRadius;
                if (indicate) moved.turnLamps = AddLeftIndicators(obj.transform, (BoxCollider)moved.body);
                Object.DestroyImmediate(vehicle);
            }
            if (obj.TryGetComponent<CityPedestrian>(out var actor))
            {
                moved.animationPlayer = actor.animationPlayer;
                moved.idle = actor.idleClip;
                moved.stride = actor.walkClip;
                Object.DestroyImmediate(actor);
            }
            var site = new RideHazardSite
            {
                id = id, kind = kind, actor = moved, approach = approach, conflict = conflict, path = path,
                halfLane = halfLane, speed = speed, rollDistance = roll, indicate = indicate,
                roadsideGroup = roadsideGroup, walkAlong = walkAlong, acceleration = acceleration, leadAdjustment = leadAdjustment
            };
            ValidateHazardGeometry(site, session.roadNetwork);
            var approachDirection = Quaternion.LookRotation(approach).eulerAngles.y;
            report.Add($"{id} {kind}: conflict ({conflict.x:F1}, {conflict.z:F1}), rider yaw {approachDirection:F0} degrees, " +
                $"entry ({path[0].x:F1}, {path[0].z:F1}), motion {speed:F1} m/s, group {roadsideGroup}, " +
                $"acceleration {acceleration:F1} m/s², sidewalk {walkAlong:F1} m, indicator bulbs {moved.turnLamps.Length}");
            obj.transform.SetPositionAndRotation(path[0], Quaternion.LookRotation(Vector3.ProjectOnPlane(path[1] - path[0], Vector3.up)));
            obj.SetActive(false);
            return site;
        }

        var obstacle = layout.eventSites.Single(site => site.id == "HAZ-S1");
        var south = layout.streets.Single(street => street.from == obstacle.from && street.to == obstacle.to);
        float length = Vector3.Distance(south.a.Centre, south.b.Centre);
        Street Road(string from, string to) => layout.streets.Single(street => street.from == from && street.to == to);

        RideHazardSite CurbMerge(string id, Street street, float station, int group, bool gentle)
        {
            var curb = street.Sample(station);
            var parked = curb.At(curb.halfWidth - .73f);
            float mergeLength = gentle ? 8.2f : 4.4f;
            var conflict = curb.At(curb.halfWidth * .5f) + curb.forward * mergeLength;
            float remaining = Vector3.Dot(street.sections[^1].centre - curb.centre, curb.forward);
            float pullOver = Mathf.Min(24, remaining - 1.5f);
            float pullInLength = Mathf.Min(5.2f, (pullOver - mergeLength) * .75f);
            if (pullInLength < 2.5f) throw new InvalidOperationException("Insufficient pull-out distance at " + id);
            var pullInStart = conflict + curb.forward * (pullOver - mergeLength - pullInLength);
            var stop = parked + curb.forward * pullOver;
            var path = HazardCurve(parked, parked + curb.forward * (gentle ? 3.2f : 1.5f),
                conflict - curb.forward * (gentle ? 3.2f : 1.6f), conflict)
                .Concat(HazardCurve(pullInStart, pullInStart + curb.forward * (pullInLength * .37f),
                    stop - curb.forward * (pullInLength * .36f), stop)).ToArray();
            return Add(id, RideHazardKind.CurbMerge, scooter, curb.forward, conflict, curb.halfWidth * .5f,
                gentle ? 4.3f : 5.2f, path, roadsideGroup: group, acceleration: gentle ? 2.4f : 6,
                leadAdjustment: gentle ? .85f : .12f);
        }

        RideHazardSite Crossing(string id, Street street, float station, int group, float walkAlong, float speed)
        {
            var foot = street.Sample(station);
            float shoulder = Mathf.Clamp(street.sidewalk * .52f, .27f, .56f);
            float pavement = street.SidewalkHeight;
            var walking = foot.forward * Mathf.Sign(walkAlong);
            var path = new[]
            {
                foot.At(foot.halfWidth + shoulder, pavement),
                foot.At(foot.halfWidth - .15f) + walking * .33f,
                foot.At(-foot.halfWidth + .14f) + walking * 1.25f,
                foot.At(-foot.halfWidth - shoulder, pavement) + walking * 1.60f,
                foot.At(-foot.halfWidth - shoulder, pavement) + walking * 4.40f
            };
            var conflict = foot.At(foot.halfWidth * .5f) + walking * .65f;
            return Add(id, RideHazardKind.PedestrianCrossing, walkAlong > 0 ? walker : otherWalker, foot.forward, conflict, foot.halfWidth * .5f,
                speed, path, roadsideGroup: group, walkAlong: walkAlong);
        }

        var junction = nodes["south-inner-east"];
        if (junction.Signalized) throw new InvalidOperationException("The side-street emergence needs an unsignalized junction.");
        var riderArm = junction.arms.Single(arm => arm.Other.id == "south-offset-mid");
        var crossingFrom = junction.arms.Single(arm => arm.Other.id == "south-inner-east-top").Port;
        var crossingTo = junction.arms.Single(arm => arm.Other.id == "south-inner-east-bottom").Port;
        Vector3 inJunction = -riderArm.Port.forward;
        var emergence = HazardCurve(crossingFrom.At(-.95f) - crossingFrom.forward * 2.7f,
            crossingFrom.At(-.95f) - crossingFrom.forward * 4.6f,
            crossingTo.At(.95f) - crossingTo.forward * 2.4f, crossingTo.At(.95f))
            .Append(crossingTo.At(.95f) + crossingTo.forward * 10).ToArray();

        RideHazardSite LaneChange(string id, string from, string to, float station, bool indicate)
        {
            var avenue = layout.streets.Single(street => street.from == from && street.to == to);
            var guide = avenue.Sample(station / Vector3.Distance(avenue.a.Centre, avenue.b.Centre));
            var start = guide.At(ArterialLaneOffset(true));
            var conflict = guide.At(ArterialLaneOffset(false)) + guide.forward * 7;
            var path = HazardCurve(start, start + guide.forward * 2.2f, conflict - guide.forward * 1.5f, conflict)
                .Append(conflict + guide.forward * 14).ToArray();
            return Add(id, RideHazardKind.LaneChange, sedan, guide.forward, conflict, 1.625f, 6.2f, path, 22, indicate);
        }

        hazards.sites = new[]
        {
            LaneChange("HZ-W1", "west", "near", 45, indicate: false),
            CurbMerge("HZ-S1", south, Mathf.Lerp(obstacle.startMetres, obstacle.endMetres, .23f) / length, 0, gentle: false),
            Crossing("HZ-S2", south, Mathf.Lerp(obstacle.startMetres, obstacle.endMetres, .73f) / length, 0, 10, 2.05f),
            Add("HZ-J1", RideHazardKind.UnsignalizedJunction, scooter, inJunction,
                junction.Centre + CityRoadNetwork.Right(inJunction) * 1.02f, 1.03f, 5.1f, emergence),
            LaneChange("HZ-E1", "east-junction", "east", 86, indicate: true),
            CurbMerge("HZ-N1", Road("west-inlet", "north-west"), .35f, 1, gentle: false),
            CurbMerge("HZ-N2", Road("north", "east-block-north"), .54f, 1, gentle: false),
            CurbMerge("HZ-M1", Road("market-west", "south-slope-south"), .52f, 2, gentle: true),
            CurbMerge("HZ-M2", Road("south-slope-west", "west-gate"), .34f, 2, gentle: true),
            Crossing("HZ-M3", Road("market-new-south", "market-west"), .38f, 3, 10, 1.78f),
            Crossing("HZ-M4", Road("south-slope-south", "west-south"), .57f, 3, -9, 1.9f),
            Crossing("HZ-N3", Road("near-north", "review-west"), .52f, 4, 8, 1.82f),
            Crossing("HZ-N4", Road("east-block-north", "east-branch-north"), .58f, 4, -8, 1.88f),
            Crossing("HZ-K1", Road("school-corner", "school-back-east"), .45f, 5, 9, 1.75f),
            Crossing("HZ-K2", Road("school-back-east", "east-junction"), .43f, 5, -7, 1.92f)
        };
        File.WriteAllLines(Output + "/hazard-authoring.txt", report);
    }

    static Renderer[] AddLeftIndicators(Transform car, BoxCollider body)
    {
        const string amber = "Assets/MotorSimulatorAssets/BuildingComparisonLocal/TrafficPreview/Materials/Amber.mat";
        var material = UnityEditor.AssetDatabase.LoadAssetAtPath<Material>(amber);
        if (!material) throw new InvalidOperationException("Missing the traffic preview amber lamp material.");
        return new[] { -1f, 1f }.Select(end =>
        {
            var lens = GameObject.CreatePrimitive(PrimitiveType.Cube);
            lens.name = end < 0 ? "Rear left amber indicator" : "Front left amber indicator";
            Object.DestroyImmediate(lens.GetComponent<Collider>());
            lens.transform.SetParent(car, false);
            lens.transform.localPosition = body.center + new Vector3(-body.size.x * .39f, -.11f, end * body.size.z * .50f);
            lens.transform.localScale = new Vector3(.19f, .06f, .035f);
            var renderer = lens.GetComponent<Renderer>();
            renderer.sharedMaterial = material;
            renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            return renderer;
        }).ToArray();
    }

    static IEnumerable<Vector3> HazardCurve(Vector3 start, Vector3 a, Vector3 b, Vector3 end)
    {
        var control = new[] { start, a, b, end };
        for (int i = 0; i <= 16; i++) yield return Bezier(control, i / 16f);
    }

    static void ValidateHazardGeometry(RideHazardSite site, CityRoadNetwork network)
    {
        if (site.path.Length < 2 || !site.actor.body || !network.IsDrivable(site.conflict, .32f))
            throw new InvalidOperationException("Invalid conflict point or actor at " + site.id);
        if (site.actor.body is not BoxCollider body) return;
        for (int segment = 1; segment < site.path.Length; segment++)
        {
            var a = site.path[segment - 1];
            var b = site.path[segment];
            var forward = (b - a).normalized;
            var right = CityRoadNetwork.Right(forward);
            int steps = Mathf.Max(1, Mathf.CeilToInt(Vector3.Distance(a, b) / .28f));
            for (int roll = 0; roll <= (site.rollDistance > 0 ? 1 : 0); roll++)
                for (int step = 0; step <= steps; step++)
                {
                    var centre = Vector3.Lerp(a, b, (float)step / steps) + site.approach * (roll * site.rollDistance);
                    for (int x = -1; x <= 1; x += 2)
                        for (int z = -1; z <= 1; z += 2)
                            if (!network.IsDrivable(centre + right * (body.center.x + x * body.size.x / 2) +
                                forward * (body.center.z + z * body.size.z / 2)))
                                throw new InvalidOperationException($"{site.id} clips the road edge near {centre:F2}.");
                }
        }
    }
}
