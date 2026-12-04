using UnityEngine;

namespace AIT.Riding
{
    [System.Serializable]
    public struct CityPedestrianWaypoint
    {
        public Vector3 position;
        public CityJunction crossing; // Crossing used on arrival at this waypoint.

        public CityPedestrianWaypoint(Vector3 position, CityJunction crossing = null)
        {
            this.position = position;
            this.crossing = crossing;
        }
    }

    public sealed class CityPedestrian : MonoBehaviour
    {
        public string actorId;
        public CityRoadRuntime runtime;
        public DistrictTrafficFlow districtFlow;
        public int node, arm;
        public float speed = 1.25f, initialWait;
        [Min(0)] public float walkReferenceSpeed;
        public bool useSidewalkRoute;
        public Vector3 sidewalkStart, sidewalkEnd;
        public bool useAuthoredCrossing;
        public Vector3 crossingStart, crossingEnd;
        public Vector3 crossingStartVerge, crossingEndVerge;
        [Min(0)] public float crossingReturnWait;
        public CityPedestrianWaypoint[] walkLoop;
        public Animation animationPlayer;
        public AnimationClip idleClip, walkClip;
        public bool Crossing { get; private set; }
        public int CrossingsCompleted { get; private set; }
        public CityJunction ActiveCrossing { get; private set; }
        public float WalkedDistance { get; private set; }
        public int WalkLoopsCompleted { get; private set; }
        bool HasWalkLoop => walkLoop != null && walkLoop.Length > 2;
        int nextWaypoint;
        float wait, progress;
        int side = -1;
        bool returning, leavingCrossing;
        void OnEnable() { if (runtime && runtime.session) runtime.session.SessionEvent += Event; }
        void OnDisable() { Release(); if (runtime && runtime.session) runtime.session.SessionEvent -= Event; }
        void Start() { ResetActor(); }
        void Event(string name, string detail) { if (name == "stage_reset") ResetActor(); }
        void ResetActor()
        {
            Release(); side = -1; progress = 0; wait = initialWait; CrossingsCompleted = 0;
            returning = leavingCrossing = false;
            nextWaypoint = 1; WalkedDistance = 0; WalkLoopsCompleted = 0;
            if (HasWalkLoop)
                transform.SetPositionAndRotation(walkLoop[0].position, Heading(walkLoop[1].position - walkLoop[0].position));
            else if (useSidewalkRoute)
            {
                Vector3 direction = sidewalkEnd - sidewalkStart;
                if (direction.sqrMagnitude > .001f)
                    transform.SetPositionAndRotation(sidewalkStart, Quaternion.LookRotation(direction));
            }
            else if (useAuthoredCrossing && crossingReturnWait > 0)
                transform.SetPositionAndRotation(crossingStartVerge, Heading(crossingStart - crossingStartVerge));
            else Pose();
            Play(false);
        }
        void Release()
        {
            if (ActiveCrossing) ActiveCrossing.EndPedestrian();
            ActiveCrossing = null;
            Crossing = false;
        }
        void Play(bool walk)
        {
            if (!animationPlayer) return; var clip = walk ? walkClip : idleClip;
            if (clip && !animationPlayer.IsPlaying(clip.name)) animationPlayer.CrossFade(clip.name, .15f);
        }
        void Update()
        {
            bool running = runtime && runtime.session.Running;
            if (animationPlayer)
                foreach (AnimationState state in animationPlayer)
                {
                    float animSpeed = state.clip == walkClip && walkReferenceSpeed > .01f ? speed / walkReferenceSpeed : 1;
                    state.speed = running ? animSpeed : 0;
                }
            if (!running) return;
            if (HasWalkLoop) { FollowWalkLoop(); return; }
            if (useSidewalkRoute) { UpdateSidewalk(); return; }
            if (!Crossing)
            {
                wait -= Time.deltaTime;
                if (wait > 0 || (useAuthoredCrossing && crossingReturnWait > 0 && !ApproachCrossing()) ||
                    (districtFlow && !districtFlow.PedestrianPathClear(this, crossingStart, crossingEnd)) ||
                    !runtime.junctions[node].TryBeginPedestrian()) return;
                ActiveCrossing = runtime.junctions[node];
                Crossing = true; progress = 0; Play(true);
                string junction = useAuthoredCrossing ? runtime.junctions[node].name : runtime.network.nodes[node].id;
                runtime.session.Emit("pedestrian_crossing_start", actorId + ";junction=" + junction);
            }
            float length = useAuthoredCrossing ? Vector3.Distance(crossingStart, crossingEnd)
                : 2 * (runtime.network.HalfRoad + runtime.network.sidewalkWidth / 2);
            float next = Mathf.Min(1, progress + speed * Time.deltaTime / length);
            if (districtFlow && !districtFlow.PedestrianPathClear(this, transform.position, CrossingPosition(next)))
            { Play(false); return; }
            progress = next; Pose();
            Play(true);
            if (progress < 1) return;
            side = -side; progress = 0; Release(); CrossingsCompleted++;
            leavingCrossing = useAuthoredCrossing && crossingReturnWait > 0;
            wait = leavingCrossing ? 0 : 5 + initialWait;
            Play(false); Pose();
            runtime.session.Emit("pedestrian_crossing_end", actorId);
        }

        void FollowWalkLoop()
        {
            if (wait > 0) { wait -= Time.deltaTime; return; }
            float remaining = speed * Time.deltaTime;
            while (remaining > .00001f)
            {
                var from = walkLoop[nextWaypoint - 1].position;
                var waypoint = walkLoop[nextWaypoint];
                var to = waypoint.position;
                float length = Vector3.Distance(from, to);
                if (waypoint.crossing && !Crossing)
                {
                    if ((districtFlow && !districtFlow.PedestrianPathClear(this, from, to)) ||
                        !waypoint.crossing.TryBeginPedestrian())
                    { Play(false); return; }
                    ActiveCrossing = waypoint.crossing;
                    Crossing = true;
                    runtime.session.Emit("pedestrian_crossing_start", actorId + ";junction=" + ActiveCrossing.name);
                }

                float advance = Mathf.Min(length - progress, remaining);
                var next = waypoint.crossing ? CrossingPoint(from, to, (progress + advance) / length) :
                    Vector3.Lerp(from, to, (progress + advance) / length);
                if (districtFlow && !districtFlow.PedestrianPathClear(this, transform.position, next))
                { Play(false); return; }
                transform.rotation = Quaternion.RotateTowards(transform.rotation, Heading(to - from), 400 * Time.deltaTime);
                transform.position = next;
                Play(true);
                progress += advance;
                WalkedDistance += advance;
                remaining -= advance;
                if (progress < length - .00001f) return;

                if (Crossing)
                {
                    Release();
                    CrossingsCompleted++;
                    runtime.session.Emit("pedestrian_crossing_end", actorId);
                }
                progress = 0;
                if (++nextWaypoint == walkLoop.Length)
                {
                    nextWaypoint = 1;
                    WalkLoopsCompleted++;
                }
            }
        }

        bool ApproachCrossing()
        {
            var curb = side < 0 ? crossingStart : crossingEnd;
            var verge = side < 0 ? crossingStartVerge : crossingEndVerge;
            if (leavingCrossing)
            {
                if (WalkToward(verge))
                {
                    leavingCrossing = false;
                    wait = crossingReturnWait;
                    Play(false);
                }
                return false;
            }
            if (!WalkToward(curb)) return false;
            Play(false);
            Pose();
            return true;
        }

        bool WalkToward(Vector3 target)
        {
            var delta = target - transform.position;
            if (delta.sqrMagnitude <= .000001f) return true;
            transform.rotation = Heading(delta);
            var next = Vector3.MoveTowards(transform.position, target, speed * Time.deltaTime);
            if (districtFlow && !districtFlow.PedestrianPathClear(this, transform.position, next))
            { Play(false); return false; }
            transform.position = next;
            Play(true);
            return (next - target).sqrMagnitude <= .000001f;
        }

        static Quaternion Heading(Vector3 direction) =>
            Quaternion.LookRotation(Vector3.ProjectOnPlane(direction, Vector3.up));
        void UpdateSidewalk()
        {
            Vector3 target = returning ? sidewalkStart : sidewalkEnd;
            Vector3 forward = returning ? sidewalkStart - sidewalkEnd : sidewalkEnd - sidewalkStart;
            if (forward.sqrMagnitude < .001f) return;
            Quaternion heading = Quaternion.LookRotation(forward);
            if (wait > 0)
            {
                wait -= Time.deltaTime;
                if (wait < .55f)
                    transform.rotation = Quaternion.RotateTowards(transform.rotation, heading, 400f * Time.deltaTime);
                return;
            }
            if (!WalkToward(target)) return;
            returning = !returning;
            wait = .92f;
            Play(false);
        }
        void Pose()
        {
            if (!runtime) return;
            if (useAuthoredCrossing)
            {
                Vector3 direction = Vector3.ProjectOnPlane(crossingEnd - crossingStart, Vector3.up) * -side;
                transform.SetPositionAndRotation(CrossingPosition(progress), Quaternion.LookRotation(direction));
                return;
            }
            var n = runtime.network; var outward = CityRoadNetwork.Direction(arm); var across = CityRoadNetwork.Right(-outward);
            float extent = n.HalfRoad + n.sidewalkWidth / 2;
            float x = Mathf.Lerp(side * extent, -side * extent, progress);
            float height = n.curbHeight * Mathf.Clamp01((Mathf.Abs(x) - n.HalfRoad) / .6f);
            transform.SetPositionAndRotation(n.nodes[node].position + outward * n.crossingDistance + across * x + Vector3.up * height,
                Quaternion.LookRotation(across * -side));
        }

        Vector3 CrossingPosition(float t)
        {
            float proportion = side < 0 ? t : 1 - t;
            return CrossingPoint(crossingStart, crossingEnd, proportion);
        }

        static Vector3 CrossingPoint(Vector3 from, Vector3 to, float proportion)
        {
            var position = Vector3.Lerp(from, to, proportion);
            float length = Vector3.Distance(from, to);
            // Step down at the curb and back up along the last portion of the crosswalk.
            position.y = from.y * Mathf.Clamp01(1 - proportion * length / .55f) +
                to.y * Mathf.Clamp01(1 - (1 - proportion) * length / .55f);
            return position;
        }
    }
}
