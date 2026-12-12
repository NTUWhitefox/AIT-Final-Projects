using UnityEngine;

namespace AIT.Riding
{
    // Whether a vehicle body placed at a pose is hidden from the rider by the
    // street scenery. The test uses the rider's eye position only, never the
    // direction the head is turned, so a staged vehicle cannot appear when the
    // rider looks back along the road. Enabled mirrors count as additional eyes
    // whenever they could show the pose, whether or not the rider is glancing.
    //
    // Buildings carry no colliders, so sight lines are tested against the baked
    // walk surface: a line that runs through a solid block (cells without any
    // surface) for more than a post's width is blocked. Physics colliders still
    // count for parked vehicles and other solid props.
    internal static class RideStudyVisibility
    {
        const float RayShortening = .55f;
        const float SolidRunMetres = 1.6f;
        static readonly RaycastHit[] hits = new RaycastHit[16];
        static readonly Vector3[] samples = new Vector3[9];

        internal static bool Hidden(RideTestSession ride, DistrictWalkMap map, RideMirror[] mirrors, Vector3 position, Vector3 heading,
            float halfWidth, float halfLength, float lookAheadSeconds = .6f)
        {
            var model = ride.Model;
            Vector3 eye = Eye(ride);
            Vector3 eyeOffset = eye - model.position;
            Fill(position, heading, halfWidth, halfLength);
            if (!HiddenFrom(ride, map, eye)) return false;
            if (lookAheadSeconds > 0 && model.speed > .5f &&
                !HiddenFrom(ride, map, model.ProjectTravel(model.speed * lookAheadSeconds) + eyeOffset)) return false;
            if (ride.Settings.mirrorsEnabled && mirrors != null)
                foreach (var mirror in mirrors)
                    if (mirror && mirror.isActiveAndEnabled && mirror.mirrorCamera &&
                        InMirrorView(mirror.mirrorCamera, position) && !HiddenFrom(ride, map, mirror.mirrorCamera.transform.position))
                        return false;
            return true;
        }

        static Vector3 Eye(RideTestSession ride)
            => ride.headCamera ? ride.headCamera.transform.position : ride.Model.position + Vector3.up * 1.4f;

        static void Fill(Vector3 position, Vector3 heading, float halfWidth, float halfLength)
        {
            var right = CityRoadNetwork.Right(heading);
            int n = 0;
            for (int level = 0; level < 2; level++)
            {
                var up = Vector3.up * (level == 0 ? .55f : 1.25f);
                samples[n++] = position + up + heading * halfLength + right * halfWidth;
                samples[n++] = position + up + heading * halfLength - right * halfWidth;
                samples[n++] = position + up - heading * halfLength + right * halfWidth;
                samples[n++] = position + up - heading * halfLength - right * halfWidth;
            }
            samples[n] = position + Vector3.up * .95f;
        }

        static bool HiddenFrom(RideTestSession ride, DistrictWalkMap map, Vector3 eye)
        {
            foreach (var point in samples)
                if (!Blocked(ride, map, eye, point)) return false;
            return true;
        }

        static bool Blocked(RideTestSession ride, DistrictWalkMap map, Vector3 eye, Vector3 point)
        {
            var delta = point - eye;
            float length = delta.magnitude - RayShortening;
            if (length <= .05f) return false;
            var direction = delta / delta.magnitude;
            int count = Physics.RaycastNonAlloc(eye, direction, hits, length,
                Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < count; i++)
            {
                var hit = hits[i].transform;
                if (!hit) continue;
                if (ride.vehicleRoot && hit.IsChildOf(ride.vehicleRoot)) continue;
                // Moving road users do not hide anything for long.
                if (hit.GetComponentInParent<CityTrafficVehicle>() || hit.GetComponentInParent<CityPedestrian>() ||
                    hit.GetComponentInParent<RideHazardActor>()) continue;
                return true;
            }
            if (!map || map.cells == null) return false;
            float step = DistrictWalkMap.CellSize * .8f;
            float solid = 0;
            for (float along = .8f; along <= length; along += step)
            {
                var sample = eye + direction * along;
                if (map.Surface(sample) == 0)
                {
                    solid += step;
                    if (solid >= SolidRunMetres) return true;
                }
                else solid = 0;
            }
            return false;
        }

        static bool InMirrorView(Camera camera, Vector3 position)
        {
            var view = camera.WorldToViewportPoint(position + Vector3.up * .9f);
            return view.z > .1f && view.x is > -.25f and < 1.25f && view.y is > -.25f and < 1.25f;
        }
    }
}
