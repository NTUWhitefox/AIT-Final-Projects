using System;
using System.Collections.Generic;
using System.Linq;
using AIT.Riding;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

public sealed partial class NavigationDistrictBuilder
{
    void BuildNavigationPilot(RideTestSession session, Layout layout)
    {
        var trial = session.gameObject.AddComponent<RideNavigationTrial>();
        var junctionIndex = layout.junctions.Select((node, i) => (node, i)).ToDictionary(pair => pair.node, pair => pair.i);
        var streetIndex = layout.streets.Select((street, i) => (street, i)).ToDictionary(pair => pair.street, pair => pair.i);
        var arms = layout.streets.SelectMany(street => new[]
        {
            street.a.arms.Single(arm => arm.street == street), street.b.arms.Single(arm => arm.street == street)
        }).ToArray();
        int DirectedLane(Arm arm) => streetIndex[arm.street] * 2 + (arm.atStart ? 0 : 1);
        var lanes = arms.Select(arm => new RideNavigationGraph.Lane
        {
            junction = junctionIndex[arm.Other],
            path = LaneSamples(arm)
        }).ToArray();

        for (int i = 0; i < lanes.Length; i++)
        {
            var lane = lanes[i];
            var node = arms[i].Other;
            Vector3 incoming = (lane.path[^1] - lane.path[^2]).normalized;
            var turns = new List<RideNavigationGraph.Turn>();
            for (int j = 0; j < node.arms.Count; j++)
            {
                var arm = node.arms[j];
                if (arm.street == arms[i].street) continue;
                int next = DirectedLane(arm);
                var nextPath = lanes[next].path;
                Vector3 outgoing = (nextPath[1] - nextPath[0]).normalized;
                var connector = TurnConnector(lane.path[^1], nextPath[0], incoming, outgoing, session.roadNetwork);
                if (connector == null) continue;
                float angle = Vector3.SignedAngle(incoming, outgoing, Vector3.up);
                turns.Add(new RideNavigationGraph.Turn
                {
                    lane = next, exit = j, direction = Mathf.Abs(angle) < 35 ? 0 : (angle < 0 ? -1 : 1), path = connector
                });
            }
            lane.turns = turns.ToArray();
        }

        trial.graph = new RideNavigationGraph
        {
            lanes = lanes,
            stops = layout.teleportPoints.Select((point, i) => new RideNavigationGraph.Stop
            {
                forwardLane = streetIndex[layout.streets.Single(s => s.from == point.from && s.to == point.to)] * 2,
                position = session.districtMap.teleportPoints[i].position
            }).ToArray(),
            junctions = layout.junctions.Select(node => new RideNavigationGraph.Junction
            {
                name = node.id, position = node.Centre,
                exits = node.arms.Select(arm => new RideNavigationExit
                {
                    road = arm.Other.id, direction = arm.Port.forward, halfWidth = arm.Width(false) + .12f,
                    position = arm.Port.centre + arm.Port.forward * 2.4f
                }).ToArray()
            }).ToArray()
        };
        FitCockpit(session.GetComponent<RidePresentation>(), trial);
    }

    void FitCockpit(RidePresentation presentation, RideNavigationTrial trial)
    {
        var steering = presentation.handlebars;
        var hands = steering.Find("Static rider hands");
        var grips = steering.GetComponentsInChildren<MeshRenderer>().Where(r => r.name.StartsWith("Steer_Grip")).ToArray();
        if (grips.Length != 2 || !hands || hands.childCount != 2)
            throw new InvalidOperationException("The TDAL cockpit should have two grips and two hands.");
        RemoveOriginalCockpitHardware(steering);
        CreateSurfaceMaterial("Brake lever alloy", new Color32(120, 129, 134, 255));
        CreateSurfaceMaterial("Rider jacket cuff", new Color32(40, 52, 62, 255));
        CreateSurfaceMaterial("Phone case", new Color32(29, 36, 41, 255));
        CreateSurfaceMaterial("Phone mount", new Color32(54, 63, 66, 255));
        for (int side = -1; side <= 1; side += 2)
        {
            string name = side < 0 ? "Left" : "Right";
            var grip = grips.Select(r => steering.InverseTransformPoint(r.bounds.center)).Single(p => p.x * side > 0);
            var hand = hands.Cast<Transform>().Single(child => child.name.StartsWith(name));
            hand.position = steering.TransformPoint(grip + new Vector3(-side * .006f, .030f, -.006f));
            hand.localRotation = Quaternion.Euler(0, -side * 7f, side * 5f);
            ClearGripFromHand(hand, steering, grip, name);
            BuildSleeve(hand, steering, name, side);

            var lever = CockpitObject(name + " brake lever", steering);
            lever.localPosition = grip + new Vector3(-side * .085f, .008f, .043f);
            lever.gameObject.AddComponent<MeshFilter>().sharedMesh = Save(LeverMesh(side), Root + "/" + name + "BrakeLever.asset");
            lever.gameObject.AddComponent<MeshRenderer>().sharedMaterial = surfaceMaterials["Brake lever alloy"];
            var mount = BuildPhoneMount(steering, grip, side, name);
            if (side < 0)
            {
                presentation.leftBrakeLever = lever;
                trial.leftPhone = mount;
            }
            else
            {
                presentation.rightBrakeLever = lever;
                trial.rightPhone = mount;
            }
        }
    }

    static void RemoveOriginalCockpitHardware(Transform steering)
    {
        var filter = steering.Find("Steer_Metal").GetComponent<MeshFilter>();
        var mesh = Object.Instantiate(filter.sharedMesh);
        var vertices = mesh.vertices;
        var parts = Enumerable.Range(0, vertices.Length).ToArray();
        var weld = new Dictionary<Vector3, int>();
        for (int i = 0; i < vertices.Length; i++)
        {
            if (weld.TryGetValue(vertices[i], out int match)) Join(i, match);
            else weld.Add(vertices[i], i);
        }
        var triangles = Enumerable.Range(0, mesh.subMeshCount).Select(i => mesh.GetTriangles(i)).ToArray();
        foreach (var submesh in triangles)
        for (int i = 0; i < submesh.Length; i += 3)
        {
            Join(submesh[i], submesh[i + 1]);
            Join(submesh[i], submesh[i + 2]);
        }
        var bounds = new Dictionary<int, Bounds>();
        for (int i = 0; i < vertices.Length; i++)
        {
            int part = RootOf(i);
            var point = steering.InverseTransformPoint(filter.transform.TransformPoint(vertices[i]));
            if (!bounds.TryGetValue(part, out Bounds box)) box = new Bounds(point, Vector3.zero);
            box.Encapsulate(point);
            bounds[part] = box;
        }
        // The source includes two levers and two broad grip housings along the same axis as the replacement controls.
        var replaced = bounds.Where(entry =>
        {
            var b = entry.Value;
            bool outer = (b.min.x > .203f && b.max.x > .36f) || (b.max.x < -.203f && b.min.x < -.36f);
            return outer && b.min.y > .04f && b.max.y < .12f && b.max.z < .001f;
        }).Select(entry => entry.Key).ToHashSet();
        if (replaced.Count != 4) throw new InvalidOperationException($"Expected four overlapping TDAL control parts, found {replaced.Count}.");
        for (int submesh = 0; submesh < triangles.Length; submesh++)
        {
            var source = triangles[submesh];
            var kept = new List<int>(source.Length);
            for (int i = 0; i < source.Length; i += 3)
            {
                if (replaced.Contains(RootOf(source[i]))) continue;
                kept.Add(source[i]); kept.Add(source[i + 1]); kept.Add(source[i + 2]);
            }
            mesh.SetTriangles(kept, submesh);
        }
        mesh.name = "TDAL steering metal with fitted controls";
        filter.sharedMesh = Save(mesh, Root + "/FittedSteeringMetal.asset");

        int RootOf(int index)
        {
            while (parts[index] != index)
            {
                parts[index] = parts[parts[index]];
                index = parts[index];
            }
            return index;
        }
        void Join(int first, int second) => parts[RootOf(second)] = RootOf(first);
    }

    static void ClearGripFromHand(Transform hand, Transform steering, Vector3 grip, string name)
    {
        var filter = hand.GetComponent<MeshFilter>();
        var mesh = Object.Instantiate(filter.sharedMesh);
        mesh.name = name + " fitted grip pose";
        var vertices = mesh.vertices;
        for (int i = 0; i < vertices.Length; i++)
        {
            var inSteering = steering.InverseTransformPoint(hand.TransformPoint(vertices[i]));
            var offset = inSteering - grip;
            if (Mathf.Abs(offset.x) > .060f) continue;
            var radial = new Vector2(offset.y, offset.z);
            if (radial.sqrMagnitude >= .024f * .024f) continue;
            radial = radial.sqrMagnitude > .000001f ? radial.normalized * .024f : Vector2.up * .024f;
            inSteering.y = grip.y + radial.x;
            inSteering.z = grip.z + radial.y;
            vertices[i] = hand.InverseTransformPoint(steering.TransformPoint(inSteering));
        }
        mesh.vertices = vertices;
        mesh.RecalculateNormals();
        mesh.RecalculateBounds();
        filter.sharedMesh = Save(mesh, Root + "/" + name + "FittedHand.asset");
    }

    void BuildSleeve(Transform hand, Transform steering, string name, int side)
    {
        var held = hand.GetComponent<MeshFilter>().sharedMesh.vertices
            .Select(point => steering.InverseTransformPoint(hand.TransformPoint(point))).ToArray();
        float rear = held.Min(point => point.z);
        var seam = held.Where(point => point.z < rear + .009f).ToArray();
        var wrist = seam.Aggregate(Vector3.zero, (sum, point) => sum + point) / seam.Length;
        float halfWidth = (seam.Max(point => point.x) - seam.Min(point => point.x)) / 2 + .003f;
        float halfHeight = (seam.Max(point => point.y) - seam.Min(point => point.y)) / 2 + .003f;
        var vertices = new List<Vector3>();
        var indices = new List<int>();
        const int ring = 12;
        float[] along = { .011f, -.004f, -.045f, -.125f, -.215f, -.285f };
        for (int i = 0; i < along.Length; i++)
        {
            var centre = wrist + new Vector3(-side * i * .005f, -.008f * i, along[i]);
            float taper = 1 + i * .10f;
            for (int j = 0; j < ring; j++)
            {
                float angle = j * 2 * Mathf.PI / ring;
                vertices.Add(centre + new Vector3(Mathf.Cos(angle) * halfWidth * taper, Mathf.Sin(angle) * halfHeight * taper, 0));
            }
        }
        for (int i = 1; i < along.Length; i++)
        for (int j = 0; j < ring; j++)
        {
            int a = (i - 1) * ring + j, b = i * ring + j;
            int c = (i - 1) * ring + (j + 1) % ring, d = i * ring + (j + 1) % ring;
            indices.AddRange(new[] { a, b, c, c, b, d });
        }
        for (int j = 1; j < ring - 1; j++)
        {
            indices.AddRange(new[] { 0, j, j + 1 });
            int last = (along.Length - 1) * ring;
            indices.AddRange(new[] { last, last + j + 1, last + j });
        }
        var mesh = new Mesh { name = name + " jacket cuff" };
        mesh.SetVertices(vertices);
        mesh.SetTriangles(indices, 0);
        mesh.RecalculateNormals();
        mesh.RecalculateBounds();
        var sleeve = CockpitObject(mesh.name, steering);
        sleeve.gameObject.AddComponent<MeshFilter>().sharedMesh = Save(mesh, Root + "/" + name + "RiderSleeve.asset");
        sleeve.gameObject.AddComponent<MeshRenderer>().sharedMaterial = surfaceMaterials["Rider jacket cuff"];
    }

    static Mesh LeverMesh(int side)
    {
        Vector3[] spine =
        {
            new Vector3(0, 0, 0), new Vector3(.018f, -.001f, .017f), new Vector3(.043f, -.002f, .023f),
            new Vector3(.075f, -.003f, .019f), new Vector3(.112f, -.005f, .012f),
            new Vector3(.141f, -.004f, .006f), new Vector3(.153f, -.003f, .008f), new Vector3(.157f, -.003f, .010f)
        };
        float[] widths = { .007f, .008f, .0066f, .006f, .0055f, .0066f, .0078f, .002f };
        const int ring = 10;
        var vertices = new List<Vector3>();
        var indices = new List<int>();
        for (int i = 0; i < spine.Length; i++) spine[i].x *= side;
        for (int i = 0; i < spine.Length; i++)
        {
            var tangent = spine[Mathf.Min(i + 1, spine.Length - 1)] - spine[Mathf.Max(0, i - 1)];
            var cross = Vector3.Cross(Vector3.up, tangent).normalized;
            for (int j = 0; j < ring; j++)
            {
                float theta = j * 2 * Mathf.PI / ring;
                vertices.Add(spine[i] + Mathf.Cos(theta) * Vector3.up * (i == spine.Length - 1 ? .0019f : .0045f) +
                    Mathf.Sin(theta) * cross * widths[i]);
                if (i == 0) continue;
                int a = (i - 1) * ring + j, b = i * ring + j;
                int c = (i - 1) * ring + (j + 1) % ring, d = i * ring + (j + 1) % ring;
                indices.AddRange(new[] { a, b, c, c, b, d });
            }
        }
        for (int j = 1; j < ring - 1; j++)
        {
            indices.AddRange(new[] { 0, j, j + 1 });
            int end = (spine.Length - 1) * ring;
            indices.AddRange(new[] { end, end + j + 1, end + j });
        }
        var mesh = new Mesh { name = side < 0 ? "Left curved brake lever" : "Right curved brake lever" };
        mesh.SetVertices(vertices);
        mesh.SetTriangles(indices, 0);
        mesh.RecalculateNormals();
        mesh.RecalculateBounds();
        return mesh;
    }

    Transform BuildPhoneMount(Transform steering, Vector3 grip, int side, string name)
    {
        var mount = CockpitObject(name + " phone mount", steering);
        mount.localPosition = grip + new Vector3(-side * .157f, .167f, -.067f);
        mount.localRotation = Quaternion.Euler(24, side * 11f, side * -3f);
        var frame = surfaceMaterials["Phone case"];
        var bracket = surfaceMaterials["Phone mount"];
        Cuboid("Phone", mount, Vector3.zero, new Vector3(.076f, .147f, .011f), frame);
        Cuboid("Back clamp", mount, new Vector3(0, -.037f, .008f), new Vector3(.061f, .035f, .010f), bracket);
        foreach (int x in new[] { -1, 1 })
        foreach (int y in new[] { -1, 1 })
            Cuboid("Corner clamp", mount, new Vector3(x * .0355f, y * .068f, -.002f),
                new Vector3(.012f, .014f, .017f), bracket);
        var stem = mount.InverseTransformPoint(steering.TransformPoint(grip + new Vector3(-side * .112f, .026f, .015f)));
        var end = new Vector3(0, -.035f, .014f);
        var rod = Cuboid("Mounting arm", mount, (stem + end) / 2,
            new Vector3(.014f, Vector3.Distance(stem, end), .013f), bracket);
        rod.localRotation = Quaternion.FromToRotation(Vector3.up, (end - stem).normalized);

        var screen = new GameObject("Display", typeof(RectTransform), typeof(Canvas));
        screen.layer = mount.gameObject.layer;
        screen.transform.SetParent(mount, false);
        screen.transform.localPosition = new Vector3(0, 0, -.0059f);
        screen.transform.localScale = Vector3.one * .000213f;
        ((RectTransform)screen.transform).sizeDelta = new Vector2(320, 600);
        screen.GetComponent<Canvas>().renderMode = RenderMode.WorldSpace;
        screen.SetActive(false);
        mount.gameObject.SetActive(false);
        return mount;
    }

    static Transform CockpitObject(string name, Transform parent)
    {
        var gameObject = new GameObject(name);
        gameObject.layer = 2;
        gameObject.transform.SetParent(parent, false);
        return gameObject.transform;
    }

    static Transform Cuboid(string name, Transform parent, Vector3 position, Vector3 size, Material material)
    {
        var gameObject = GameObject.CreatePrimitive(PrimitiveType.Cube);
        gameObject.name = name;
        gameObject.layer = 2;
        Object.DestroyImmediate(gameObject.GetComponent<Collider>());
        var transform = gameObject.transform;
        transform.SetParent(parent, false);
        transform.localPosition = position;
        transform.localScale = size;
        gameObject.GetComponent<MeshRenderer>().sharedMaterial = material;
        return transform;
    }
}
