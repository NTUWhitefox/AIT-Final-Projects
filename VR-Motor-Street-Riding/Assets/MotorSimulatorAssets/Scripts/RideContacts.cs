using System.Collections.Generic;
using UnityEngine;

namespace AIT.Riding
{
    internal sealed class RideContacts
    {
        const float CoastClearance = .17f;
        const float RearmTime = .18f;
        const float WallNudge = .20f;
        static readonly Vector3 ProbeHeight = Vector3.up * .65f;
        readonly Dictionary<Component, float> touching = new();
        readonly HashSet<Component> nearby = new();
        readonly List<Component> previous = new();
        readonly Collider[] overlaps = new Collider[32];
        bool touchingWall;
        float wallClearTime;
        Vector3 wallCorrection;

        internal bool Begin(Collider collider)
        {
            if (!collider) return false;
            var key = ContactObject(collider);
            bool isNew = !touching.ContainsKey(key);
            touching[key] = 0;
            return isNew;
        }

        internal void ReleaseSeparated(Vector3 rider, float dt)
        {
            if (touching.Count == 0) return;
            int count = FindOverlaps(rider, RideTestSession.VehicleCollisionRadius + CoastClearance);
            if (count == overlaps.Length) return;
            nearby.Clear();
            for (int i = 0; i < count; i++) nearby.Add(ContactObject(overlaps[i]));
            previous.Clear();
            previous.AddRange(touching.Keys);
            foreach (var key in previous)
            {
                if (!key) { touching.Remove(key); continue; }
                if (nearby.Contains(key)) touching[key] = 0;
                else if (touching[key] + dt >= RearmTime) touching.Remove(key);
                else touching[key] += dt;
            }
        }

        internal void TouchWall(CityRoadNetwork road, Vector3 position, Vector3 attemptedDirection)
        {
            wallClearTime = 0;
            if (touchingWall) return;
            touchingWall = true;
            Vector3 away = -attemptedDirection.normalized;
            if (away.sqrMagnitude < .5f) away = Vector3.forward;
            const float radius = RideTestSession.VehicleCollisionRadius;
            for (int i = 0; i < 16; i++)
            {
                var offset = Quaternion.Euler(0, i * 22.5f, 0) * away * WallNudge;
                var target = position + offset;
                if (!road.IsDrivable(target, radius + .11f) || !road.IsDrivable(position + offset * .5f, radius) ||
                    !ClearSweep(position, target)) continue;
                wallCorrection = offset;
                break;
            }
        }

        internal void ReleaseWall(CityRoadNetwork road, Vector3 position, float dt)
        {
            if (!touchingWall) return;
            // The automatic nudge alone must not rearm the same wall contact.
            if (!road.IsDrivable(position, RideTestSession.VehicleCollisionRadius + WallNudge + .08f))
                wallClearTime = 0;
            else if ((wallClearTime += dt) >= RearmTime)
            {
                touchingWall = false;
                wallCorrection = Vector3.zero;
            }
        }

        internal Vector3 MoveAwayFromWall(CityRoadNetwork road, Vector3 position, float dt)
        {
            if (wallCorrection.sqrMagnitude < .000001f) return position;
            var step = Vector3.ClampMagnitude(wallCorrection, 1.35f * dt);
            var target = position + step;
            if (!road.IsDrivable(target, RideTestSession.VehicleCollisionRadius) || !ClearSweep(position, target))
            {
                wallCorrection = Vector3.zero;
                return position;
            }
            wallCorrection -= step;
            return target;
        }

        // ---- Wall assist ----
        // Pressing the throttle into the drivable-area edge at low speed used to
        // pin the scooter: each contact scaled speed to ~0, and with no speed the
        // kinematic model cannot yaw away. While the rider keeps the throttle on,
        // turn the heading toward the wall direction the scooter already leans
        // toward and ease it along and off the wall, ramping in over AssistRamp.
        const float AssistRamp = .4f, AssistSlide = 1.2f, AssistAway = .45f, AssistTurn = 55, AssistMaxSpeed = 2.5f;
        const float WallProbe = .45f, AssistExitAngle = .3f;
        float assist;

        internal Vector3 WallAssist(CityRoadNetwork road, Vector3 position, ref float yaw, RideInputFrame input, float speed,
            float dt, out bool started)
        {
            started = false;
            const float radius = RideTestSession.VehicleCollisionRadius;
            var forward = Quaternion.Euler(0, yaw, 0) * Vector3.forward;
            bool pushing = input.throttle > .1f && input.brake < .05f && speed >= 0 && speed < AssistMaxSpeed &&
                !road.IsDrivable(position + forward * WallProbe, radius);
            if (!pushing) { assist = 0; return position; }

            // The open side is the mean of the probe directions that are still drivable.
            Vector3 open = Vector3.zero;
            for (int i = 0; i < 16; i++)
            {
                var direction = Quaternion.Euler(0, i * 22.5f, 0) * Vector3.forward;
                if (road.IsDrivable(position + direction * WallProbe, radius)) open += direction;
            }
            if (open.sqrMagnitude < .01f) { assist = 0; return position; } // boxed in: leave it to reverse
            var normal = open.normalized;
            var tangent = Vector3.Cross(Vector3.up, normal);
            float side = Vector3.Dot(forward, tangent);
            if (Mathf.Abs(side) < .1f)
            {
                // Nearly head-on: follow the rider's steering, else the side with more room.
                var right = Vector3.Cross(Vector3.up, forward);
                side = Mathf.Abs(input.steering) > .05f ? input.steering * Vector3.Dot(right, tangent)
                    : road.IsDrivable(position + tangent * 1.5f, radius) ? 1 : -1;
            }
            var slide = tangent * Mathf.Sign(side);

            started = assist <= 0;
            assist = Mathf.MoveTowards(assist, 1, dt / AssistRamp);
            float strength = assist * Mathf.Clamp01(input.throttle);
            var exit = (slide + normal * AssistExitAngle).normalized;
            yaw = Mathf.Repeat(Mathf.MoveTowardsAngle(yaw, Quaternion.LookRotation(exit).eulerAngles.y, AssistTurn * strength * dt), 360);

            var target = position + (slide * AssistSlide + normal * AssistAway) * (strength * dt);
            if (road.IsDrivable(target, radius) && ClearSweep(position, target)) return target;
            target = position + normal * (AssistAway * strength * dt);
            return road.IsDrivable(target, radius) && ClearSweep(position, target) ? target : position;
        }

        internal Vector3 StopAtObstacle(Vector3 start, Vector3 proposed, out Collider obstacle)
        {
            var delta = proposed - start;
            const float radius = RideTestSession.VehicleCollisionRadius;
            const float lookAhead = RideTestSession.ContactLookAhead;
            if (delta.sqrMagnitude > .00000001f && Physics.SphereCast(start + ProbeHeight, radius,
                delta.normalized, out var hit, delta.magnitude + lookAhead, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore))
            {
                obstacle = hit.collider;
                return start + delta.normalized * Mathf.Clamp(hit.distance - lookAhead, 0, delta.magnitude);
            }

            // A moving hazard can already overlap the stopped scooter. Unity's sweep ignores
            // initial overlaps, so check the endpoint and permit movement that opens the gap.
            int count = FindOverlaps(proposed, radius);
            for (int i = 0; i < count; i++)
            {
                var collider = overlaps[i];
                if (delta.sqrMagnitude > .00000001f && Gap(collider, proposed + ProbeHeight) > Gap(collider, start + ProbeHeight) + .00001f) continue;
                obstacle = collider;
                return start;
            }
            obstacle = null;
            return proposed;
        }

        internal void Reset()
        {
            touching.Clear();
            touchingWall = false;
            wallClearTime = 0;
            wallCorrection = Vector3.zero;
            assist = 0;
        }

        static Component ContactObject(Collider collider)
        {
            var actor = collider.GetComponentInParent<RideHazardActor>();
            if (actor) return actor;
            var vehicle = collider.GetComponentInParent<CityTrafficVehicle>();
            if (vehicle) return vehicle;
            var parked = collider.GetComponentInParent<RideParkedVehicle>();
            if (parked) return parked;
            var person = collider.GetComponentInParent<CityPedestrian>();
            if (person) return person;
            return collider.attachedRigidbody ? (Component)collider.attachedRigidbody : collider.transform;
        }

        int FindOverlaps(Vector3 position, float radius) => Physics.OverlapSphereNonAlloc(position + ProbeHeight, radius,
            overlaps, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);

        static float Gap(Collider collider, Vector3 point)
        {
            // Concave mesh colliders do not support ClosestPoint. A bounds distance is sufficient
            // as a fallback for an existing overlap, while the sweep handles first contact.
            var nearest = collider is BoxCollider or CapsuleCollider or SphereCollider || collider is MeshCollider { convex: true }
                ? collider.ClosestPoint(point) : collider.bounds.ClosestPoint(point);
            float outside = Vector3.Distance(point, nearest);
            return outside > .00001f ? outside : Vector3.Distance(point, collider.bounds.center) - collider.bounds.extents.magnitude;
        }

        static bool ClearSweep(Vector3 start, Vector3 end)
        {
            var delta = end - start;
            const float radius = RideTestSession.VehicleCollisionRadius;
            return !Physics.CheckSphere(end + ProbeHeight, radius, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore) &&
                !Physics.SphereCast(start + ProbeHeight, radius, delta.normalized, out _, delta.magnitude,
                    Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
        }
    }
}
