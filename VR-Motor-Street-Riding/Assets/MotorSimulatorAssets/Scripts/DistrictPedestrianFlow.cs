using System;
using System.Collections.Generic;
using AIT.Riding.Authoring;
using UnityEngine;

namespace AIT.Riding
{
    [DefaultExecutionOrder(-10)]
    public sealed class DistrictPedestrianFlow : MonoBehaviour
    {
        [Serializable]
        public sealed class Walker
        {
            public Transform body, visual;
            public Animation animation;
            public AnimationClip idle, walk;
            public float speed, referenceSpeed;
            public Vector3[] route;
            [NonSerialized] public float travelled;
            internal int next, detourNext, yieldingTo, crossing = -1;
            internal float stalled, retryAfter;
            internal float progressAt, recoveryRetry, blockedUntil, holdUntil;
            internal bool walking, retreating, recovering;
            internal bool leavingEvent;
            internal Vector3 velocity, previous, passDirection;
            internal Vector3 progressPosition, yieldingVehiclePosition;
            internal Quaternion previousRotation;
            internal Vector3[] detour;
            internal CityTrafficVehicle blockingVehicle, yieldingVehicle;
        }

        static readonly int[] Steering = { 0, 25, -25, 50, -50, 76, -76 };
        static readonly int[] CrossingSteering = { 0, 25, -25, 50, -50, 76, -76, 110, -110, 145, -145, 180 };
        static readonly float[] RefugeOffsets = { .9f, -.9f, 1.4f, -1.4f, 2.1f, -2.1f };
        public RideTestSession session;
        public DistrictTrafficFlow traffic;
        public DistrictWalkMap map;
        public Walker[] walkers = Array.Empty<Walker>();
        public int YieldCount { get; private set; }
        public int CrossingCount { get; private set; }
        readonly Dictionary<string, DistrictSignalController> signals = new();
        RideMirror[] mirrors = Array.Empty<RideMirror>();
        const float BodyRadius = .26f, Separation = .65f, CrossingSetback = .9f, CrosswalkDrift = 3f, SecondYield = 6f;
        readonly Dictionary<int, Vector3> waitingPoints = new();
        float walkTime;
        int authoredWalkers = -1;

        void OnEnable()
        {
            if (authoredWalkers < 0) authoredWalkers = walkers.Length;
            if (session) session.SessionEvent += OnSessionEvent;
            if (session) mirrors = session.GetComponentsInChildren<RideMirror>(true);
            signals.Clear();
            if (transform.parent)
                foreach (var signal in transform.parent.GetComponentsInChildren<DistrictSignalController>())
                    signals[signal.junctionId] = signal;
            ResetWalkers();
        }

        void OnDisable()
        {
            if (session) session.SessionEvent -= OnSessionEvent;
            foreach (var walker in walkers) ReleaseCrossing(walker);
        }

        void OnSessionEvent(string name, string detail)
        {
            if (name == "stage_reset") ResetWalkers();
        }

        void ResetWalkers()
        {
            for (int i = authoredWalkers; i < walkers.Length; i++)
            {
                ReleaseCrossing(walkers[i]);
                walkers[i].body.gameObject.SetActive(false);
                Destroy(walkers[i].body.gameObject);
            }
            if (walkers.Length > authoredWalkers) Array.Resize(ref walkers, authoredWalkers);
            YieldCount = CrossingCount = 0;
            foreach (var walker in walkers)
            {
                ReleaseCrossing(walker);
                if (!walker.body || walker.route is not { Length: > 1 }) continue;
                walker.next = 1;
                walker.detour = null;
                walker.detourNext = 0;
                walker.yieldingTo = -1;
                walker.stalled = walker.retryAfter = walker.travelled = 0;
                walker.retreating = walker.recovering = false;
                walker.blockingVehicle = walker.yieldingVehicle = null;
                walker.recoveryRetry = walker.blockedUntil = walker.holdUntil = 0;
                walker.velocity = Vector3.zero;
                walker.body.SetPositionAndRotation(walker.route[0], Quaternion.LookRotation(Flat(walker.route[1] - walker.route[0])));
                NoteProgress(walker, walker.body.position);
                walker.previous = walker.body.position;
                walker.previousRotation = walker.body.rotation;
                Play(walker, false);
            }
        }

        void FixedUpdate()
        {
            if (!map || !session || !session.Running) return;
            walkTime += Time.fixedDeltaTime;
            for (int i = 0; i < walkers.Length; i++)
            {
                var walker = walkers[i];
                if (i >= authoredWalkers && walker.body && walker.body.gameObject.activeInHierarchy && OutsideView(walker.body.position))
                    walker.body.gameObject.SetActive(false);
                if (!walker.body || !walker.body.gameObject.activeInHierarchy || walker.route is not { Length: > 1 })
                {
                    ReleaseCrossing(walker);
                    continue;
                }
                walker.previous = walker.body.position;
                walker.previousRotation = walker.body.rotation;
                Step(i, walker);
            }
        }

        void LateUpdate()
        {
            bool running = session && session.Running;
            float t = running ? RideTestSession.FixedRenderFraction : 1;
            foreach (var walker in walkers)
            {
                if (!walker.body || walker.route is not { Length: > 1 }) continue;
                if (walker.visual) walker.visual.SetPositionAndRotation(Vector3.Lerp(walker.previous, walker.body.position, t),
                    Quaternion.Slerp(walker.previousRotation, walker.body.rotation, t));
                if (walker.animation)
                    foreach (AnimationState state in walker.animation)
                        state.speed = !running ? 0 : state.clip == walker.walk && walker.referenceSpeed > .01f
                            ? Mathf.Clamp(walker.velocity.magnitude / walker.referenceSpeed, .35f, 1.7f) : 1;
            }
        }

        void Step(int index, Walker walker)
        {
            float dt = Time.fixedDeltaTime;
            var position = walker.body.position;
            if (Flat(position - walker.progressPosition).sqrMagnitude >= .40f * .40f) NoteProgress(walker, position);
            if (walker.crossing >= 0)
            {
                Cross(index, walker, map.crossings[walker.crossing]);
                return;
            }
            if (LeaveCrossingExitClear(index, walker, position)) return;
            if (WaitAtRefuge(index, walker, position) || TryRecover(index, walker, position)) return;
            if (walker.yieldingTo >= 0 && !walker.retreating)
            {
                var other = walkers[walker.yieldingTo];
                if (other.body && other.body.gameObject.activeInHierarchy &&
                    Vector3.Dot(Flat(other.body.position - position), walker.passDirection) < .85f)
                {
                    Stop(walker);
                    return;
                }
                walker.yieldingTo = -1;
                SetDetour(walker, map.Route(position, walker.route[walker.next], 8500, allowCrossings: false));
            }

            var target = Target(walker);
            if (Flat(target - position).sqrMagnitude < .055f * .055f)
            {
                if (walker.detour != null)
                {
                    if (++walker.detourNext >= walker.detour.Length)
                    {
                        walker.detour = null;
                        if (walker.recovering)
                        {
                            walker.recovering = false;
                            walker.holdUntil = walkTime + 2.2f;
                            NoteProgress(walker, position);
                            Stop(walker);
                            return;
                        }
                        if (walker.retreating)
                        {
                            walker.retreating = false;
                            Stop(walker);
                            return;
                        }
                    }
                }
                else if (walker.leavingEvent && walker.next == walker.route.Length - 1)
                {
                    Vector3[] extension = null;
                    if (walkTime >= walker.retryAfter)
                    {
                        walker.retryAfter = walkTime + .45f;
                        extension = WalkAway(position, walker.body.forward);
                    }
                    if (extension is not { Length: > 1 }) { Stop(walker); return; }
                    walker.route = extension;
                    walker.next = 1;
                }
                else walker.next = (walker.next + 1) % walker.route.Length;
                target = Target(walker);
            }
            if (walker.detour == null)
            {
                int indexOfLink = RouteCrossing(walker, walker.next);
                if (indexOfLink >= 0)
                {
                    var link = map.crossings[indexOfLink];
                    var waiting = WaitingPoint(indexOfLink);
                    if (Flat(waiting - position).sqrMagnitude <= .13f * .13f)
                    {
                        // On a walk signal the pedestrian steps out; each step still needs clear space ahead.
                        if (signals.TryGetValue(link.junction, out var signal) && signal.PedestrianWindow(link.approach))
                        {
                            signal.BeginCrossing(link.approach);
                            walker.crossing = indexOfLink;
                            session.Emit("pedestrian_crossing_start", $"{walker.body.name};junction={link.junction};mark={link.mark}");
                            Cross(index, walker, link);
                        }
                        else Stop(walker);
                        return;
                    }
                    target = waiting;
                }
            }
            var desired = Flat(target - position);
            if (desired.sqrMagnitude < .000001f) { Stop(walker); return; }
            float step = Mathf.Min(desired.magnitude, walker.speed * dt);
            desired.Normalize();
            bool walkableHeading = false;
            foreach (int angle in Steering)
            {
                var heading = Quaternion.Euler(0, angle, 0) * desired;
                var next = position + heading * step;
                var probe = position + heading * Mathf.Min(.48f, Mathf.Max(step, Flat(target - position).magnitude));
                if (!map.CanWalk(position, probe)) continue;
                walkableHeading = true;
                if (!PeopleClear(index, position, next, probe) ||
                    traffic && !traffic.WalkerStepClear(position, next, probe)) continue;
                Walk(walker, next, heading, step);
                return;
            }

            walker.stalled += dt;
            Stop(walker);
            if (walker.recovering)
            {
                if (walker.stalled > .6f)
                {
                    walker.recovering = false;
                    walker.detour = null;
                    walker.yieldingVehicle = null;
                }
                return;
            }
            if (walker.stalled > .32f && walker.yieldingTo < 0 && walkTime >= walker.retryAfter)
            {
                walker.retryAfter = walkTime + .65f;
                ResolvePassing(index, walker, desired);
                // A straight line to the target can clip a kerb corner that the shorter step probes catch.
                // When no heading is walkable, follow cell centres instead of the simplified straight line.
                if (walker.yieldingTo < 0 && !walkableHeading)
                    SetDetour(walker, map.Route(position, target, 8500, _ => true, allowCrossings: false));
                else if (walker.yieldingTo < 0 && !map.CanWalk(position, target))
                    SetDetour(walker, map.Route(position, target, 8500, allowCrossings: false));
                if (walker.yieldingTo < 0 && traffic && walker.stalled > 1.1f)
                    RejoinAroundTraffic(index, walker);
            }
        }

        internal void NoteStoppedVehicle(Walker walker, CityTrafficVehicle vehicle)
        {
            if (walker.blockingVehicle && walker.blockingVehicle != vehicle && walkTime < walker.blockedUntil &&
                (walker.blockingVehicle.transform.position - walker.body.position).sqrMagnitude <
                (vehicle.transform.position - walker.body.position).sqrMagnitude) return;
            walker.blockingVehicle = vehicle;
            walker.blockedUntil = walkTime + .20f;
        }

        internal bool AdoptCrossing(RideHazardActor actor)
        {
            var position = actor.transform.position;
            var direction = actor.transform.forward;
            var connector = WalkAway(position, direction);
            if (connector is not { Length: > 1 }) return false;

            var walker = new Walker
            {
                body = actor.transform, visual = actor.transform.GetChild(0),
                animation = actor.animationPlayer, idle = actor.idle, walk = actor.stride,
                route = connector, speed = 1.35f, referenceSpeed = 1.32f, next = 1, leavingEvent = true,
                previous = position, previousRotation = actor.transform.rotation, yieldingTo = -1,
                velocity = direction * 1.35f
            };
            NoteProgress(walker, position);
            Array.Resize(ref walkers, walkers.Length + 1);
            walkers[^1] = walker;
            Play(walker, true);
            return true;
        }

        Vector3[] WalkAway(Vector3 from, Vector3 forward)
        {
            Vector3[] Find(float minDistance, float ahead) => map.Refuge(from, point =>
                (point - from).sqrMagnitude >= minDistance * minDistance && (point - from).sqrMagnitude <= 64 &&
                Vector3.Dot(point - from, forward) > ahead &&
                traffic.CornerRefugeClear(point) && (!session.roadNetwork.IsDrivable(point) ||
                    (map.Surface(point) & (DistrictWalkMap.Roadside | DistrictWalkMap.Sidewalk)) != 0),
                (a, b) => traffic.CornerRefugeClear(b), 1650);
            return Find(4, 2.2f) ?? Find(4, -8) ?? Find(2.4f, -8);
        }

        void NoteProgress(Walker walker, Vector3 position)
        {
            walker.progressPosition = position;
            walker.progressAt = walkTime;
        }

        bool WaitAtRefuge(int index, Walker walker, Vector3 position)
        {
            if (walker.holdUntil == 0) return false;
            var vehicle = walker.yieldingVehicle;
            if (walkTime < walker.holdUntil && (!vehicle || vehicle.isActiveAndEnabled &&
                Flat(vehicle.transform.position - walker.yieldingVehiclePosition).sqrMagnitude < 1.8f * 1.8f))
            {
                Stop(walker);
                return true;
            }
            walker.holdUntil = 0;
            walker.yieldingVehicle = null;
            NoteProgress(walker, position);
            if (traffic) RejoinAroundTraffic(index, walker);
            return false;
        }

        bool TryRecover(int index, Walker walker, Vector3 position)
        {
            if (walker.recovering || walkTime < walker.recoveryRetry) return false;
            float idle = walkTime - walker.progressAt;
            var vehicle = walkTime < walker.blockedUntil && walker.blockingVehicle &&
                walker.blockingVehicle.isActiveAndEnabled && walker.blockingVehicle.Speed < .45f
                ? walker.blockingVehicle : null;
            if (vehicle ? idle < 2.5f : idle < 4 || (walker.stalled < .35f && walker.yieldingTo < 0)) return false;

            // One person gives way in a face-to-face standoff, even when both chose the same passing direction.
            bool blockedByPerson = !vehicle && HasStoppedWalkerAhead(index, walker, position);
            if (!vehicle && !blockedByPerson) return false;
            walker.recoveryRetry = walkTime + 1.4f;
            var path = map.Refuge(position, IsRefuge, CanStep);
            if (path is { Length: > 1 })
            {
                BeginRecovery();
                walker.recovering = true;
                walker.yieldingVehicle = vehicle;
                if (vehicle) walker.yieldingVehiclePosition = vehicle.transform.position;
                SetDetour(walker, path);
                session.Emit("pedestrian_recovery", $"{walker.body.name};mode=refuge;blocker={(vehicle ? vehicle.name : "walker")}");
                return false;
            }

            if (idle < 12 || !OutsideView(position)) return false;
            // Only re-enter at a clear point on the existing route, before its next signal-controlled crossing.
            for (int offset = 0; offset < Mathf.Min(12, walker.route.Length); offset++)
            {
                int target = (walker.next + offset) % walker.route.Length;
                if (RouteCrossing(walker, target) >= 0) break;
                var point = walker.route[target];
                if (Flat(point - position).sqrMagnitude > 20 * 20 || !OutsideView(point) || !IsRefuge(point)) continue;
                BeginRecovery();
                walker.detour = null;
                walker.next = (target + 1) % walker.route.Length;
                walker.body.position = walker.previous = point;
                NoteProgress(walker, point);
                session.Emit("pedestrian_recovery", $"{walker.body.name};mode=offscreen_rejoin");
                return true;
            }
            return false;

            void BeginRecovery()
            {
                walker.yieldingTo = -1;
                walker.retreating = false;
                walker.stalled = 0;
                Stop(walker);
            }

            bool CanStep(Vector3 from, Vector3 to) => map.CanWalk(from, to) && PeopleClear(index, from, to, to) &&
                (!traffic || traffic.WalkerStepClear(from, to, to));

            bool IsRefuge(Vector3 point) =>
                Flat(point - position).sqrMagnitude >= 1.15f * 1.15f &&
                PeopleClear(index, point, point, point, .85f) &&
                (!traffic || traffic.WalkerStepClear(point, point, point) &&
                    (!vehicle || traffic.ClearsStoppedVehicle(point, vehicle)));
        }

        bool HasStoppedWalkerAhead(int index, Walker walker, Vector3 position)
        {
            var desired = Flat(Target(walker) - position).normalized;
            for (int i = 0; i < walkers.Length; i++)
            {
                var other = walkers[i];
                if (i == index || !other.body || !other.body.gameObject.activeInHierarchy || other.crossing >= 0 ||
                    other.recovering || other.velocity.sqrMagnitude > .10f) continue;
                // The walker listed later gives way first. If that one is still stuck after its turn, this one does.
                if (i > index && walkTime - other.progressAt < SecondYield) continue;
                var delta = Flat(other.body.position - position);
                if (delta.sqrMagnitude >= 1.7f * 1.7f) continue;
                if (Vector3.Dot(desired, delta) > .25f) return true;
                // Near a wall or kerb, the open way can turn well away from the target. A person standing
                // in one of the steering headings the walk map allows blocks the walker as well.
                foreach (int angle in Steering)
                {
                    var heading = Quaternion.Euler(0, angle, 0) * desired;
                    if (Vector3.Dot(heading, delta) > .25f && map.CanWalk(position, position + heading * .48f)) return true;
                }
            }
            return false;
        }

        bool OutsideView(Vector3 point)
        {
            if (!session.headCamera || Flat(point - session.Model.position).sqrMagnitude < 35 * 35) return false;
            var cameraPose = session.headCamera.transform;
            // Broad margin for the headset's wider view and the interpolation between simulation poses.
            if (Vector3.Dot(cameraPose.forward, (point - cameraPose.position).normalized) >= -.35f) return false;
            if (session.Settings.mirrorsEnabled)
                foreach (var mirror in mirrors)
                {
                    if (!mirror || !mirror.isActiveAndEnabled || !mirror.mirrorCamera) continue;
                    var view = mirror.mirrorCamera.WorldToViewportPoint(point + Vector3.up * .8f);
                    if (view.z > 0 && view.x is > -.12f and < 1.12f && view.y is > -.12f and < 1.12f) return false;
                }
            return true;
        }

        int RouteCrossing(Walker walker, int destination)
            => map.CrossingBetween(walker.route[(destination + walker.route.Length - 1) % walker.route.Length],
                walker.route[destination]);

        // Wait back on the pavement, clear of vehicles turning past the kerb, and step out from there.
        Vector3 WaitingPoint(int link)
        {
            if (waitingPoints.TryGetValue(link, out var point)) return point;
            var crossing = map.crossings[link];
            var back = Flat(crossing.entry - crossing.exit).normalized;
            point = crossing.entry;
            for (float setback = CrossingSetback; setback > .05f; setback -= .15f)
            {
                var candidate = crossing.entry + back * setback;
                if (!map.CanWalk(crossing.entry, candidate)) continue;
                point = candidate;
                break;
            }
            return waitingPoints[link] = point;
        }

        bool LeaveCrossingExitClear(int index, Walker walker, Vector3 position)
        {
            for (int i = 0; i < walkers.Length; i++)
            {
                var crossing = walkers[i];
                if (i == index || crossing.crossing < 0 || !crossing.body || !crossing.body.gameObject.activeInHierarchy)
                    continue;
                var from = crossing.body.position;
                if (Flat(position - from).sqrMagnitude > 1.8f * 1.8f) continue;
                var link = map.crossings[crossing.crossing];
                float clearance = DistanceToSegment(position, from, link.exit);
                if (clearance >= Separation + .17f) continue;
                var along = Flat(link.exit - link.entry).normalized;
                var side = CityRoadNetwork.Right(along);
                // An approaching walker waits to the side of the landing so an admitted crossing can clear.
                for (int direction = 0; direction < 3; direction++)
                {
                    var heading = direction == 0 ? side : direction == 1 ? -side : along;
                    float step = walker.speed * Time.fixedDeltaTime;
                    Vector3 next = position + heading * step, probe = position + heading * .30f;
                    if (DistanceToSegment(probe, from, link.exit) <= clearance + .06f ||
                        !map.CanWalk(position, probe) || !PeopleClear(index, position, next, probe) ||
                        traffic && !traffic.WalkerStepClear(position, next, probe)) continue;
                    Walk(walker, next, heading, step);
                    return true;
                }
            }
            return false;
        }

        void Walk(Walker walker, Vector3 next, Vector3 heading, float step)
        {
            float dt = Time.fixedDeltaTime;
            next.y = Mathf.MoveTowards(walker.body.position.y, DistrictWalkMap.Height(map.Surface(next)), dt * 1.3f);
            walker.velocity = heading * (step / dt);
            walker.body.SetPositionAndRotation(next, Quaternion.RotateTowards(walker.body.rotation,
                Quaternion.LookRotation(heading), dt * 420));
            walker.travelled += step;
            walker.stalled = 0;
            Play(walker, true);
        }

        void Cross(int index, Walker walker, DistrictWalkMap.Crossing link)
        {
            var position = walker.body.position;
            var remaining = Flat(link.exit - position);
            if (remaining.sqrMagnitude < .045f * .045f)
            {
                ReleaseCrossing(walker);
                walker.next = (walker.next + 1) % walker.route.Length;
                CrossingCount++;
                session.Emit("pedestrian_crossing_end", $"{walker.body.name};junction={link.junction};mark={link.mark}");
                return;
            }
            var desired = remaining.normalized;
            float step = Mathf.Min(walker.speed * Time.fixedDeltaTime, remaining.magnitude);
            Vector3 heading = default, next = default;
            // Head for the far kerb. When a stopped vehicle stands in the way, walk along it; otherwise step
            // around whoever is in the way on the crosswalk, or back away so a vehicle stopped in front can clear.
            bool open = TryHeading(desired, false);
            if (!open && traffic && traffic.AlongStoppedVehicle(position, desired, out var along)) open = TryHeading(along, true);
            for (int i = 1; !open && i < CrossingSteering.Length; i++)
                open = TryHeading(Quaternion.Euler(0, CrossingSteering[i], 0) * desired, true);
            if (!open)
            {
                Stop(walker);
                return;
            }
            float startDistance = Flat(next - link.entry).magnitude;
            float endDistance = Flat(next - link.exit).magnitude;
            next.y = Mathf.Max(link.entry.y * Mathf.Clamp01(1 - startDistance / .65f),
                link.exit.y * Mathf.Clamp01(1 - endDistance / .65f)) + .008f;
            walker.velocity = heading * (step / Time.fixedDeltaTime);
            walker.body.SetPositionAndRotation(next, Quaternion.RotateTowards(walker.body.rotation,
                Quaternion.LookRotation(heading), Time.fixedDeltaTime * 420));
            walker.travelled += step;
            Play(walker, true);

            bool TryHeading(Vector3 direction, bool detour)
            {
                heading = direction;
                next = position + heading * step;
                if (detour && DistanceToSegment(next, link.entry, link.exit) > CrosswalkDrift) return false;
                var probe = position + heading * Mathf.Min(.42f, remaining.magnitude);
                return PeopleClear(index, position, next, probe) && (!traffic || traffic.WalkerStepClear(position, next, probe));
            }
        }

        void ReleaseCrossing(Walker walker)
        {
            if (walker.crossing >= 0 && map && walker.crossing < map.crossings.Length)
            {
                var link = map.crossings[walker.crossing];
                if (signals.TryGetValue(link.junction, out var signal)) signal.EndCrossing(link.approach);
            }
            walker.crossing = -1;
        }

        void RejoinAroundTraffic(int index, Walker walker)
        {
            var here = walker.body.position;
            var sampled = new Dictionary<Vector2Int, bool>();
            for (int offset = 1; offset <= 5; offset += 2)
            {
                bool skipsCrossing = false;
                for (int n = 0; n <= offset; n++)
                    if (RouteCrossing(walker, (walker.next + n) % walker.route.Length) >= 0) { skipsCrossing = true; break; }
                if (skipsCrossing) break;
                int next = (walker.next + offset) % walker.route.Length;
                var target = walker.route[next];
                if ((target - here).sqrMagnitude > 8 * 8) break;
                var path = map.Route(here, target, 1100, Clear);
                if (path is not { Length: > 1 }) continue;
                walker.next = next;
                SetDetour(walker, path);
                return;
            }

            bool Clear(Vector3 point)
            {
                var cell = map.Cell(point);
                if (sampled.TryGetValue(cell, out bool value)) return value;
                return sampled[cell] = Free(point);
            }

            bool Free(Vector3 point)
            {
                if ((point - here).sqrMagnitude > 9 * 9 || !traffic.WalkerStepClear(point, point, point)) return false;
                for (int i = 0; i < walkers.Length; i++)
                    if (i != index && walkers[i].body && walkers[i].body.gameObject.activeInHierarchy &&
                        Flat(point - walkers[i].body.position).sqrMagnitude < Separation * Separation) return false;
                return true;
            }
        }

        bool PeopleClear(int index, Vector3 position, Vector3 next, Vector3 probe, float separation = Separation)
        {
            for (int i = 0; i < walkers.Length; i++)
            {
                if (i == index || !walkers[i].body || !walkers[i].body.gameObject.activeInHierarchy) continue;
                Vector3 other = walkers[i].body.position;
                if (Flat(other - position).sqrMagnitude > 4) continue;
                float before = Flat(position - other).sqrMagnitude;
                float after = Flat(next - other).sqrMagnitude;
                float contact = 2 * BodyRadius;
                if (after < separation * separation &&
                    (after <= before || after < contact * contact && before >= contact * contact)) return false;
                var direction = Flat(probe - position);
                if (Vector3.Dot(Flat(other - position), direction) <= 0) continue;
                if (Flat(probe - other - walkers[i].velocity * .22f).sqrMagnitude < separation * separation) return false;
            }
            return true;
        }

        void ResolvePassing(int index, Walker walker, Vector3 desired)
        {
            var here = walker.body.position;
            for (int i = 0; i < index; i++)
            {
                var other = walkers[i];
                if (!other.body || !other.body.gameObject.activeInHierarchy || other.yieldingTo >= 0) continue;
                var delta = Flat(other.body.position - here);
                if (delta.sqrMagnitude > 1.6f * 1.6f || Vector3.Dot(delta, desired) < .35f) continue;
                var approach = Flat(Target(other) - other.body.position).normalized;
                if (Vector3.Dot(desired, approach) > -.45f) continue;
                var side = CityRoadNetwork.Right(desired);
                for (float back = .75f; back <= 22; back += .75f)
                    foreach (float offset in RefugeOffsets)
                    {
                        var refuge = here - desired * back + side * offset;
                        if (!map.Nearest(refuge, .33f, out var free) || Mathf.Abs(Vector3.Dot(free - here, side)) < .68f ||
                            !map.CanWalk(free, free + side * Mathf.Sign(offset) * .20f)) continue;
                        var path = map.Route(here, free, 4800, allowCrossings: false);
                        if (path is not { Length: > 1 } || Vector3.Dot(Flat(path[1] - here), desired) > .12f) continue;
                        walker.yieldingTo = i;
                        walker.passDirection = approach;
                        walker.retreating = true;
                        SetDetour(walker, path);
                        YieldCount++;
                        return;
                    }
            }
        }

        internal bool ClearOfPedestrians(Vector3[] path, Vector3 offset, float padding, float seconds)
        {
            foreach (var walker in walkers)
            {
                if (!walker.body || !walker.body.gameObject.activeInHierarchy) continue;
                var person = walker.body.position;
                int following = walker.next, detour = walker.detourNext;
                float distance = walker.speed * seconds;
                while (true)
                {
                    for (int i = 1; i < path.Length; i++)
                        if (DistanceToSegment(person, path[i - 1] + offset, path[i] + offset) < padding + BodyRadius)
                            return false;
                    if (distance <= 0 || walker.route is not { Length: > 1 }) break;
                    var next = walker.detour != null && detour < walker.detour.Length
                        ? walker.detour[detour] : walker.route[following];
                    float step = Mathf.Min(.35f, distance);
                    if (Flat(next - person).sqrMagnitude < step * step)
                    {
                        if (walker.detour != null && detour < walker.detour.Length) detour++;
                        else following = (following + 1) % walker.route.Length;
                    }
                    person = Vector3.MoveTowards(person, next, step);
                    distance -= step;
                }
            }
            return true;
        }

        static float DistanceToSegment(Vector3 point, Vector3 a, Vector3 b)
        {
            var edge = Flat(b - a);
            var relative = Flat(point - a);
            float t = Mathf.Clamp01(Vector3.Dot(relative, edge) / Mathf.Max(.0001f, edge.sqrMagnitude));
            return (relative - t * edge).magnitude;
        }

        static Vector3 Target(Walker walker) => walker.detour != null ? walker.detour[walker.detourNext] : walker.route[walker.next];

        static void SetDetour(Walker walker, Vector3[] path)
        {
            walker.detour = path is { Length: > 1 } ? path : null;
            walker.detourNext = walker.detour != null ? 1 : 0;
        }

        static void Stop(Walker walker)
        {
            walker.velocity = Vector3.zero;
            Play(walker, false);
        }

        static void Play(Walker walker, bool moving)
        {
            if (!walker.animation) return;
            var clip = moving ? walker.walk : walker.idle;
            if (!clip || walker.walking == moving && walker.animation.IsPlaying(clip.name)) return;
            walker.animation.CrossFade(clip.name, .14f);
            walker.walking = moving;
        }

        static Vector3 Flat(Vector3 direction) => new(direction.x, 0, direction.z);
    }
}
