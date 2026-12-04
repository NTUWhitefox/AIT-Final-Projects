using System.Collections.Generic;
using System.Linq;
using AIT.Riding.Authoring;
using UnityEngine;

namespace AIT.Riding.Editor
{
    internal sealed class DistrictCornerBuilding
    {
        internal const string Key = "district-corner-building";
        internal const float GroundFloor = 3.45f, Floor = 3f, Parapet = .52f;
        internal static readonly string[] MaterialNames = { "Corner wall", "Corner plinth", "Corner trim", "Corner glass", "Corner frame", "Corner roof" };
        static readonly Color[] Tints =
        {
            new(.58f, .43f, .36f), new(.34f, .35f, .36f), new(.72f, .69f, .61f),
            new(.22f, .35f, .41f), new(.28f, .30f, .29f), new(.40f, .44f, .44f)
        };
        static Material[] previewMaterials;

        internal readonly DistrictCornerBuildingSize size;
        internal readonly Vector2[] footprint;
        internal readonly Vector2 apex, leftEnd, rightEnd, rearEnd;
        internal readonly Bounds bounds;
        internal readonly float radius;
        readonly Vector2[] round;
        readonly Vector2 roundCentre;
        readonly float roofHeight;

        internal DistrictCornerBuilding(DistrictCornerBuildingSize settings)
        {
            var size = settings.Clamped();
            float half = size.angle * .5f * Mathf.Deg2Rad;
            var leftRay = new Vector2(-Mathf.Sin(half), -Mathf.Cos(half));
            var rightRay = new Vector2(-leftRay.x, leftRay.y);
            var left = leftRay * size.left;
            var right = rightRay * size.right;
            // Keep most of each frontage straight even on a very acute plot.
            radius = Mathf.Min(size.radius, Mathf.Min(size.left, size.right) * .44f * Mathf.Tan(half));
            if (radius < .01f) radius = 0;
            var outline = new List<Vector2> { left };
            int count = radius > 0 ? Mathf.Clamp(Mathf.CeilToInt((180 - size.angle) / 12), 3, 12) : 0;
            round = new Vector2[count + 1];
            if (count > 0)
            {
                float sweep = Mathf.PI / 2 - half;
                for (int i = 0; i <= count; i++)
                {
                    float a = Mathf.Lerp(-sweep, sweep, (float)i / count);
                    round[i] = new Vector2(Mathf.Sin(a), Mathf.Cos(a) - 1 / Mathf.Sin(half)) * radius;
                }
            }
            outline.AddRange(round);
            outline.Add(right);
            var defaultRear = left + right;
            var requestedRear = defaultRear + size.rearOffset;
            var rear = FitRear(requestedRear, leftRay, rightRay, round);
            if (rear != requestedRear) size.rearOffset = rear - defaultRear;
            this.size = size;
            outline.Add(rear);
            var min = outline.Aggregate(Vector2.Min);
            var max = outline.Aggregate(Vector2.Max);
            var centre = (min + max) * .5f;
            apex = -centre;
            roundCentre = apex + Vector2.down * (radius / Mathf.Sin(half));
            leftEnd = left - centre;
            rightEnd = right - centre;
            rearEnd = rear - centre;
            for (int i = 0; i < round.Length; i++) round[i] -= centre;
            footprint = outline.Select(point => point - centre).ToArray();
            roofHeight = GroundFloor + (size.floors - 1) * Floor;
            bounds = new Bounds(Vector3.up * ((roofHeight + Parapet) / 2),
                new Vector3(max.x - min.x, roofHeight + Parapet, max.y - min.y));
        }

        static Vector2 FitRear(Vector2 rear, Vector2 leftRay, Vector2 rightRay, Vector2[] arc)
        {
            // Keep the two back walls inside the forward faces, so they only meet at the rear corner.
            float sideways = rear.x / rightRay.x;
            float depth = rear.y / leftRay.y;
            float left = (depth - sideways) / 2;
            float right = (depth + sideways) / 2;
            const float inset = .25f;
            rear += leftRay * Mathf.Max(0, inset - left) + rightRay * Mathf.Max(0, inset - right);

            // A shallow lot can have a concave rear, but the rear must stay behind the rounded front.
            float retreat = 0;
            for (int i = 1; i < arc.Length; i++)
            {
                var normal = Outside(arc[i] - arc[i - 1]);
                retreat = Mathf.Max(retreat, (Vector2.Dot(rear - arc[i], normal) + .05f) / normal.y);
            }
            return rear + Vector2.down * retreat;
        }

        internal static Vector2 WorldPoint(DistrictBuilding building, Vector2 local)
        {
            var rotated = DistrictBuildingModel.Rotation(building.yaw) * DistrictGeometry.World(local);
            return building.point + new Vector2(rotated.x, rotated.z);
        }

        internal static void SetSize(DistrictBuilding building, DistrictCornerBuildingSize value)
        {
            var previous = new DistrictCornerBuilding(building.corner);
            var anchor = WorldPoint(building, previous.apex);
            var next = new DistrictCornerBuilding(value);
            building.yaw = Mathf.Repeat(building.yaw + (previous.size.angle - next.size.angle) * .5f, 360);
            building.corner = next.size;
            building.point += anchor - WorldPoint(building, next.apex);
        }

        internal DistrictCornerBuildingSize SizeAtRear(DistrictBuilding building, Vector2 target)
        {
            var delta = target - WorldPoint(building, rearEnd);
            var local = Quaternion.Inverse(DistrictBuildingModel.Rotation(building.yaw)) * World(delta, 0);
            var requested = size;
            requested.rearOffset += new Vector2(local.x, local.z);
            return new DistrictCornerBuilding(requested).size;
        }

        internal bool Hit(Ray ray, out float distance)
        {
            distance = 0;
            if (!bounds.IntersectRay(ray)) return false;
            float nearest = float.PositiveInfinity;
            var origin = new Vector2(ray.origin.x, ray.origin.z);
            var direction = new Vector2(ray.direction.x, ray.direction.z);
            if (Mathf.Abs(ray.direction.y) > .00001f)
            {
                CheckCap((bounds.max.y - ray.origin.y) / ray.direction.y);
                CheckCap(-ray.origin.y / ray.direction.y);
            }
            for (int i = 0; i < footprint.Length; i++)
            {
                var a = footprint[i];
                var edge = footprint[(i + 1) % footprint.Length] - a;
                var normal = Outside(edge);
                float approach = Vector2.Dot(direction, normal);
                if (Mathf.Abs(approach) < .00001f) continue;
                float at = Vector2.Dot(a - origin, normal) / approach;
                if (at < 0 || at >= nearest) continue;
                float height = ray.origin.y + ray.direction.y * at;
                if (height < 0 || height > bounds.max.y) continue;
                float along = Vector2.Dot(origin + direction * at - a, edge);
                if (along >= 0 && along <= edge.sqrMagnitude) nearest = at;
            }
            if (!float.IsFinite(nearest)) return false;
            distance = nearest;
            return true;

            void CheckCap(float at)
            {
                if (at < 0 || at >= nearest) return;
                var point = origin + direction * at;
                bool inside = false;
                for (int i = 0, j = footprint.Length - 1; i < footprint.Length; j = i++)
                {
                    var a = footprint[j]; var b = footprint[i];
                    if ((a.y > point.y) != (b.y > point.y) && point.x < a.x + (b.x - a.x) * (point.y - a.y) / (b.y - a.y))
                        inside = !inside;
                }
                if (inside) nearest = at;
            }
        }

        internal static Material MakeMaterial(int index)
        {
            var material = new Material(Shader.Find("Universal Render Pipeline/Lit"))
                { name = MaterialNames[index], color = Tints[index] };
            material.SetFloat("_Smoothness", index == 3 ? .36f : .09f);
            return material;
        }

        internal static void ClearPreviewMaterials()
        {
            if (previewMaterials != null)
                foreach (var material in previewMaterials)
                    if (material) Object.DestroyImmediate(material);
            previewMaterials = null;
        }

        internal GameObject Create(Transform parent, string name, HideFlags flags)
        {
            var obj = new GameObject(name, typeof(MeshFilter), typeof(MeshRenderer)) { hideFlags = flags };
            obj.transform.SetParent(parent, false);
            var mesh = new Mesh { name = "Corner building", hideFlags = flags };
            FillMesh(mesh);
            obj.GetComponent<MeshFilter>().sharedMesh = mesh;
            previewMaterials ??= Enumerable.Range(0, MaterialNames.Length).Select(i =>
            {
                var mat = MakeMaterial(i);
                mat.hideFlags = HideFlags.HideAndDontSave;
                return mat;
            }).ToArray();
            obj.GetComponent<MeshRenderer>().sharedMaterials = previewMaterials;
            return obj;
        }

        internal void FillMesh(Mesh mesh)
        {
            const int wall = 0, plinth = 1, trim = 2, glass = 3, frame = 4, roof = 5;
            var vertices = new List<Vector3>();
            var normals = new List<Vector3>();
            var faces = MaterialNames.Select(_ => new List<int>()).ToArray();
            for (int i = 0; i < footprint.Length; i++)
            {
                var a = footprint[i]; var b = footprint[(i + 1) % footprint.Length];
                bool curved = i > 0 && i < round.Length;
                Panel(a, b, 0, bounds.max.y, wall, curved: curved);
                Panel(a, b, .015f, .44f, plinth, .018f, curved);
                Panel(a, b, roofHeight - .11f, roofHeight + .07f, trim, .032f, curved);
                Panel(a, b, bounds.max.y - .10f, bounds.max.y, trim, .025f, curved);
            }
            // The rear point is on the inside of every frontage edge, including the arc.
            // Triangulating from that point fills the roof even when the rear is concave.
            for (int i = 0; i < footprint.Length - 2; i++)
            {
                int baseIndex = vertices.Count;
                vertices.Add(World(rearEnd, bounds.max.y));
                vertices.Add(World(footprint[i], bounds.max.y));
                vertices.Add(World(footprint[i + 1], bounds.max.y));
                normals.AddRange(new[] { Vector3.up, Vector3.up, Vector3.up });
                faces[roof].AddRange(new[] { baseIndex, baseIndex + 1, baseIndex + 2 });
            }

            Frontage(leftEnd, round[0]);
            Frontage(round[^1], rightEnd);
            if (round.Length > 1)
            {
                for (int level = 0; level < size.floors; level++)
                {
                    var (low, high) = WindowHeight(level);
                    // The corner has one continuous, curved glazing band with a slim frame.
                    for (int i = 1; i < round.Length; i++)
                    {
                        Panel(round[i - 1], round[i], low, high, frame, .025f, curved: true);
                        Panel(round[i - 1], round[i], low + .095f, high - .095f, glass, .044f, curved: true);
                    }
                }
            }

            mesh.Clear();
            mesh.SetVertices(vertices);
            mesh.SetNormals(normals);
            mesh.subMeshCount = faces.Length;
            for (int i = 0; i < faces.Length; i++) mesh.SetTriangles(faces[i], i, false);
            mesh.RecalculateBounds();

            void Frontage(Vector2 a, Vector2 b)
            {
                float span = Vector2.Distance(a, b);
                int bays = Mathf.Max(1, Mathf.RoundToInt((span - .45f) / 2.25f));
                for (int level = 0; level < size.floors; level++)
                {
                    var (low, high) = WindowHeight(level);
                    float bay = (span - .36f) / bays;
                    float width = Mathf.Min(level == 0 ? 2.55f : 1.66f, bay * (level == 0 ? .88f : .78f));
                    for (int i = 0; i < bays; i++)
                    {
                        float middle = .18f + (i + .5f) * bay;
                        var left = Vector2.LerpUnclamped(a, b, (middle - width / 2) / span);
                        var right = Vector2.LerpUnclamped(a, b, (middle + width / 2) / span);
                        var reveal = (right - left).normalized * .085f;
                        Panel(left, right, low, high, frame, .036f);
                        Panel(left + reveal, right - reveal, low + .09f, high - .09f, glass, .054f);
                        Panel((left + right) * .5f - reveal * .27f, (left + right) * .5f + reveal * .27f,
                            low + .09f, high - .09f, frame, .068f);
                        Panel(left - reveal * .45f, right + reveal * .45f, low - .07f, low + .015f, trim, .078f);
                    }
                }
            }

            static (float low, float high) WindowHeight(int level)
            {
                if (level == 0) return (.53f, 2.83f);
                float y = GroundFloor + (level - 1) * Floor;
                return (y + .66f, y + 2.28f);
            }

            void Panel(Vector2 a, Vector2 b, float low, float high, int material, float projection = 0, bool curved = false)
            {
                var normalA = curved ? (a - roundCentre).normalized : Outside(b - a);
                var normalB = curved ? (b - roundCentre).normalized : normalA;
                int start = vertices.Count;
                vertices.Add(World(a + normalA * projection, low));
                vertices.Add(World(a + normalA * projection, high));
                vertices.Add(World(b + normalB * projection, high));
                vertices.Add(World(b + normalB * projection, low));
                normals.AddRange(new[] { World(normalA, 0), World(normalA, 0), World(normalB, 0), World(normalB, 0) });
                faces[material].AddRange(new[] { start, start + 2, start + 1, start, start + 3, start + 2 });
            }
        }

        static Vector2 Outside(Vector2 edge) => new Vector2(-edge.y, edge.x).normalized;
        static Vector3 World(Vector2 point, float height) => DistrictGeometry.World(point, height);
    }
}
