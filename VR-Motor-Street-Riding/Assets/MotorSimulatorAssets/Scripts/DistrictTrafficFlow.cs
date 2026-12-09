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
        public DistrictPedestrianFlow walking;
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
            float room = ClearDistance(vehicle, vehicle.Progress, horizon, out var walker);
            if (walking && walker != null && room < 1.35f && vehicle.Speed < .45f)
                walking.NoteStoppedVehicle(walker, vehicle);
            return room;
        }

        internal bool ExitClear(CityTrafficVehicle vehicle, float junctionExit, float rearClear)
        {
            // Called immediately after the same vehicle's approach sweep.
            float distance = Mathf.Max(0, rearClear - junctionExit) + .45f;
            return ClearDistance(vehicle, junctionExit, distance, out _) >= distance - .001f;
        }

        internal bool PassageClear(CityTrafficVehicle vehicle, float clear, CityTrafficTurn turn = null)
        {
            float distance = Mathf.Max(.45f, clear - vehicle.Progress + .45f);
            return ClearDistance(vehicle, vehicle.Progress, distance, out _, turn?.permitsFollowingInJunction == true ? turn : null) >=
                distance - .001f;
        }

        float ClearDistance(CityTrafficVehicle vehicle, float start, float length, out DistrictPedestrianFlow.Walker blocker,
            CityTrafficTurn following = null)
        {
            blocker = null;
            if (obstacles.Count == 0) return length;
            var body = bodies[vehicle];
            vehicle.Sample(start, out var origin, out _, out _);
            // Path distance bounds the sweep's reach even on a bend.
            float radius = length + new Vector2(body.center.x, body.center.z - vehicle.rearAxleZ).magnitude +
                new Vector2(body.size.x * .5f + .13f, body.size.z * .5f + .13f).magnitude;
            nearby.Clear();
            foreach (var obstacle in obstacles)
                if (obstacle.Within(origin, radius) && (following == null || !obstacle.vehicle ||
                    !obstacle.vehicle.AdvancingThrough(following))) nearby.Add(obstacle);
            if (nearby.Count == 0) return length;

            const float spacing = .4f;
            int samples = Mathf.CeilToInt(length / spacing);
            for (int i = 0; i <= samples; i++)
            {
                float distance = Mathf.Min(length, i * spacing);
                vehicle.Sample(start + distance, out var axle, out float yaw, out _);
                var rotation = Quaternion.Euler(0, yaw, 0);
                var p = axle - rotation * Vector3.forward * vehicle.rearAxleZ;
                var moving = VehicleBox(body, p, rotation, .13f);
                bool blocked = false;
                foreach (var obstacle in nearby)
                {
                    if (!moving.Overlaps(obstacle)) continue;
                    blocked = true;
                    blocker ??= obstacle.walker;
                    if (blocker != null) break;
                }
                if (blocked) return Mathf.Max(0, distance - spacing);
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

        internal bool WalkerStepClear(Vector3 from, Vector3 next, Vector3 lookAhead)
        {
            const float anticipation = .42f;
            var origin = PedestrianBox(from);
            var foot = PedestrianBox(next);
            var projected = PedestrianBox(lookAhead);
            foreach (var vehicle in vehicles)
            {
                if (!vehicle.isActiveAndEnabled || (vehicle.transform.position - from).sqrMagnitude > 12 * 12) continue;
                var pose = vehicle.transform;
                var body = bodies[vehicle];
                bool near = foot.Overlaps(VehicleBox(body, pose.position, pose.rotation, .05f));
                vehicle.Sample(vehicle.Progress + vehicle.Speed * anticipation, out var axle, out float yaw, out _);
                var rotation = Quaternion.Euler(0, yaw, 0);
                var forecast = axle - rotation * Vector3.forward * vehicle.rearAxleZ;
                bool risk = projected.Overlaps(VehicleBox(body, forecast, rotation, .08f));
                if (!near && !risk) continue;
                if (vehicle.Speed >= .45f) return false;
                var actual = VehicleBox(body, pose.position, pose.rotation, 0);
                float before = actual.Gap(origin), after = actual.Gap(foot);
                // Inside the buffer, only a step that opens the gap may be taken.
                if (after <= before + .00001f || after < 0 && before >= 0 ||
                    risk && actual.Gap(projected) < after - .002f) return false;
            }
            var rider = session.Model;
            var heading = Quaternion.Euler(0, rider.yaw, 0);
            if (foot.Overlaps(RiderBox()) || projected.Overlaps(new Footprint(
                rider.position + heading * Vector3.forward * (rider.speed * anticipation), heading, new Vector2(.39f, .99f))))
                return false;
            return !hazards || !hazards.Available || HazardActorsClear();

            bool HazardActorsClear()
            {
                foreach (var site in hazards.sites)
                    if (site.actor.isActiveAndEnabled &&
                        foot.Overlaps(HazardBox(site.actor, site.actor.transform.position, site.actor.transform.rotation))) return false;
                return true;
            }
        }

        internal bool ClearsStoppedVehicle(Vector3 point, CityTrafficVehicle vehicle)
        {
            if (!vehicle || !vehicle.isActiveAndEnabled) return true;
            var walker = PedestrianBox(point);
            var body = bodies[vehicle];
            for (float d = 0; d <= 3.2f; d += .4f)
            {
                vehicle.Sample(vehicle.Progress + d, out var axle, out float yaw, out _);
                var rotation = Quaternion.Euler(0, yaw, 0);
                if (walker.Overlaps(VehicleBox(body, axle - rotation * Vector3.forward * vehicle.rearAxleZ, rotation, .22f)))
                    return false;
            }
            return true;
        }

        internal bool HazardPedestriansClear(Vector3[] path, Vector3 offset, float padding, float seconds)
            => !walking || walking.ClearOfPedestrians(path, offset, padding, seconds);

        internal bool WalkerCrossingClear(Vector3 from, Vector3 to)
        {
            var direction = Vector3.ProjectOnPlane(to - from, Vector3.up);
            var corridor = new Footprint((from + to) * .5f, Quaternion.LookRotation(direction),
                new Vector2(.45f, direction.magnitude * .5f - .12f));
            foreach (var vehicle in vehicles)
            {
                if (!vehicle.isActiveAndEnabled) continue;
                var pose = vehicle.transform;
                if (corridor.Overlaps(VehicleBox(bodies[vehicle], pose.position, pose.rotation, .04f))) return false;
            }
            return !corridor.Overlaps(RiderBox());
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
                obstacles.Add(VehicleBox(bodies[vehicle], pose.position, pose.rotation, 0, vehicle));
            }
            foreach (var actor in pedestrians)
                if (actor != exceptActor && actor.isActiveAndEnabled) obstacles.Add(PedestrianBox(actor.transform.position));
            if (walking)
                foreach (var walker in walking.walkers)
                    if (walker.body && walker.body.gameObject.activeInHierarchy) obstacles.Add(PedestrianBox(walker.body.position, walker));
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

        static Footprint VehicleBox(BoxCollider body, Vector3 position, Quaternion rotation, float margin, CityTrafficVehicle vehicle = null) =>
            new(position + rotation * body.center, rotation, new Vector2(body.size.x * .5f + margin, body.size.z * .5f + margin), vehicle);

        static Footprint PedestrianBox(Vector3 position, DistrictPedestrianFlow.Walker walker = null) =>
            new(position, Quaternion.identity, new Vector2(.26f, .26f), walker: walker);

        static bool Blocked(Footprint candidate, List<Footprint> obstacles)
        {
            foreach (var other in obstacles)
                if (candidate.Overlaps(other)) return true;
            return false;
        }

        readonly struct Footprint
        {
            public readonly CityTrafficVehicle vehicle;
            public readonly DistrictPedestrianFlow.Walker walker;
            readonly Vector2 centre, right, forward, half;
            readonly float radius;

            public Footprint(Vector3 centre, Quaternion direction, Vector2 half, CityTrafficVehicle vehicle = null,
                DistrictPedestrianFlow.Walker walker = null)
            {
                this.vehicle = vehicle;
                this.walker = walker;
                this.centre = Flat(centre);
                right = Flat(direction * Vector3.right);
                forward = Flat(direction * Vector3.forward);
                this.half = half;
                radius = half.magnitude;
            }

            public float Gap(Footprint other)
            {
                var delta = other.centre - centre;
                return Mathf.Max(Mathf.Max(Gap(right, delta, other), Gap(forward, delta, other)),
                    Mathf.Max(Gap(other.right, delta, other), Gap(other.forward, delta, other)));
            }

            float Gap(Vector2 axis, Vector2 delta, Footprint other) =>
                Mathf.Abs(Vector2.Dot(delta, axis)) - Extent(axis) - other.Extent(axis);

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
