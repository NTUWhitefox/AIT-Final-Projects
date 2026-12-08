using System.Collections.Generic;
using UnityEngine;

namespace AIT.Riding
{
    // Traffic follows baked paths. The swept footprint is checked against the
    // current poses of road users before the next movement step is accepted.
    public sealed class DistrictTrafficFlow : MonoBehaviour
    {
        public RideTestSession session;
        public CityTrafficVehicle[] vehicles;
        public CityPedestrian[] pedestrians;
        public RideHazardEvents hazards;

        readonly Dictionary<CityTrafficVehicle, BoxCollider> bodies = new();
        readonly List<Footprint> obstacles = new();
        readonly List<Footprint> nearby = new();

        void Awake()
        {
            foreach (var vehicle in vehicles) bodies.Add(vehicle, vehicle.GetComponent<BoxCollider>());
        }

        internal float FreeDistance(CityTrafficVehicle vehicle)
        {
            CollectObstacles(vehicle, null);
            float horizon = Mathf.Max(7, vehicle.Speed * vehicle.Speed / (2 * vehicle.braking) +
                vehicle.Speed * vehicle.followingTime + 4);
            return ClearDistance(vehicle, vehicle.Progress, horizon);
        }

        internal bool ExitClear(CityTrafficVehicle vehicle, float junctionExit, float rearClear)
        {
            // Called immediately after the same vehicle's approach sweep.
            float distance = Mathf.Max(0, rearClear - junctionExit) + .45f;
            return ClearDistance(vehicle, junctionExit, distance) >= distance - .001f;
        }

        float ClearDistance(CityTrafficVehicle vehicle, float start, float length)
        {
            if (obstacles.Count == 0) return length;
            var body = bodies[vehicle];
            vehicle.Sample(start, out var origin, out _, out _);
            // Path distance bounds the sweep's reach even on a bend.
            float radius = length + new Vector2(body.center.x, body.center.z - vehicle.rearAxleZ).magnitude +
                new Vector2(body.size.x * .5f + .13f, body.size.z * .5f + .13f).magnitude;
            nearby.Clear();
            foreach (var obstacle in obstacles)
                if (obstacle.Within(origin, radius)) nearby.Add(obstacle);
            if (nearby.Count == 0) return length;

            const float spacing = .4f;
            int samples = Mathf.CeilToInt(length / spacing);
            for (int i = 0; i <= samples; i++)
            {
                float distance = Mathf.Min(length, i * spacing);
                vehicle.Sample(start + distance, out var axle, out float yaw, out _);
                var rotation = Quaternion.Euler(0, yaw, 0);
                var p = axle - rotation * Vector3.forward * vehicle.rearAxleZ;
                if (Blocked(VehicleBox(body, p, rotation, .13f), nearby))
                    return Mathf.Max(0, distance - spacing);
            }
            return length;
        }

        internal bool PedestrianPathClear(CityPedestrian actor, Vector3 from, Vector3 to)
        {
            CollectObstacles(null, actor);
            int samples = Mathf.Max(1, Mathf.CeilToInt(Vector3.Distance(from, to) / .4f));
            for (int i = 0; i <= samples; i++)
                if (Blocked(PedestrianBox(Vector3.Lerp(from, to, (float)i / samples)), obstacles)) return false;
            return true;
        }

        internal bool HazardStepClear(RideHazardActor actor, Vector3 point, Quaternion heading)
        {
            CollectObstacles(null, null, actor, includeRider: false);
            return !Blocked(HazardBox(actor, point, heading), obstacles);
        }

        internal bool HazardEntryClear(RideHazardActor actor, Vector3[] path, Vector3 offset, float distance, Vector3 player, Vector3 conflict)
        {
            CollectObstacles(null, null, actor, includeRider: false);
            var direction = (conflict - player).normalized;
            var heading = Quaternion.LookRotation(direction);
            float lead = Vector3.Distance(player, conflict);
            for (float station = 0; station <= lead; station += .75f)
                if (Blocked(new Footprint(player + direction * station, heading, new Vector2(.44f, .88f)), obstacles))
                    return false;
            for (int i = 1; i < path.Length && distance > 0; i++)
            {
                Vector3 delta = path[i] - path[i - 1];
                float travel = Mathf.Min(distance, delta.magnitude);
                int samples = Mathf.Max(1, Mathf.CeilToInt(travel / .32f));
                heading = Quaternion.LookRotation(Vector3.ProjectOnPlane(delta, Vector3.up).normalized);
                for (int step = 0; step <= samples; step++)
                    if (Blocked(HazardBox(actor, path[i - 1] + offset + delta.normalized * (travel * step / samples), heading), obstacles))
                        return false;
                distance -= travel;
            }
            return true;
        }

        internal bool HazardTouchesRider(RideHazardActor actor) =>
            HazardBox(actor, actor.transform.position, actor.transform.rotation).Overlaps(RiderBox());

        Footprint RiderBox()
        {
            var player = session.Model;
            return new Footprint(player.position, Quaternion.Euler(0, player.yaw, 0), new Vector2(.39f, .99f));
        }

        void CollectObstacles(CityTrafficVehicle exceptVehicle, CityPedestrian exceptActor,
            RideHazardActor exceptHazard = null, bool includeRider = true)
        {
            obstacles.Clear();
            foreach (var vehicle in vehicles)
            {
                if (vehicle == exceptVehicle || !vehicle.isActiveAndEnabled) continue;
                var pose = vehicle.transform;
                obstacles.Add(VehicleBox(bodies[vehicle], pose.position, pose.rotation, 0));
            }
            foreach (var actor in pedestrians)
                if (actor != exceptActor && actor.isActiveAndEnabled) obstacles.Add(PedestrianBox(actor.transform.position));
            if (hazards && hazards.Available)
                foreach (var site in hazards.sites)
                {
                    var actor = site.actor;
                    if (actor == exceptHazard || !actor.isActiveAndEnabled) continue;
                    var pose = actor.transform;
                    obstacles.Add(HazardBox(actor, pose.position, pose.rotation));
                }
            if (includeRider) obstacles.Add(RiderBox());
        }

        static Footprint HazardBox(RideHazardActor actor, Vector3 position, Quaternion rotation) =>
            actor.body is BoxCollider box ? VehicleBox(box, position, rotation, 0)
                : PedestrianBox(position);

        static Footprint VehicleBox(BoxCollider body, Vector3 position, Quaternion rotation, float margin) =>
            new(position + rotation * body.center, rotation, new Vector2(body.size.x * .5f + margin, body.size.z * .5f + margin));

        static Footprint PedestrianBox(Vector3 position) =>
            new(position, Quaternion.identity, new Vector2(.26f, .26f));

        static bool Blocked(Footprint candidate, List<Footprint> obstacles)
        {
            foreach (var other in obstacles)
                if (candidate.Overlaps(other)) return true;
            return false;
        }

        readonly struct Footprint
        {
            readonly Vector2 centre, right, forward, half;
            readonly float radius;

            public Footprint(Vector3 centre, Quaternion direction, Vector2 half)
            {
                this.centre = Flat(centre);
                right = Flat(direction * Vector3.right);
                forward = Flat(direction * Vector3.forward);
                this.half = half;
                radius = half.magnitude;
            }

            public bool Within(Vector3 point, float reach)
            {
                reach += radius;
                return (Flat(point) - centre).sqrMagnitude <= reach * reach;
            }

            public bool Overlaps(Footprint other)
            {
                var delta = other.centre - centre;
                float reach = radius + other.radius;
                return delta.sqrMagnitude <= reach * reach &&
                    !Separated(right, delta, other) && !Separated(forward, delta, other) &&
                    !Separated(other.right, delta, other) && !Separated(other.forward, delta, other);
            }

            bool Separated(Vector2 axis, Vector2 delta, Footprint other) =>
                Mathf.Abs(Vector2.Dot(delta, axis)) > Extent(axis) + other.Extent(axis);

            float Extent(Vector2 axis) => Mathf.Abs(Vector2.Dot(right, axis)) * half.x +
                Mathf.Abs(Vector2.Dot(forward, axis)) * half.y;

            static Vector2 Flat(Vector3 p) => new(p.x, p.z);
        }
    }
}
