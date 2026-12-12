using System;
using System.Linq;
using UnityEngine;

namespace AIT.Riding
{
    public enum RideHazardKind { CurbMerge, PedestrianCrossing, UnsignalizedJunction, LaneChange }

    [Serializable]
    public sealed class RideHazardSite
    {
        public string id;
        public RideHazardKind kind;
        public RideHazardActor actor;
        public Vector3 approach, conflict;
        public float halfLane, speed;
        public Vector3[] path;
        public Vector3[] occluderEdges;
        public float rollDistance;
        public bool indicate;
        public int roadsideGroup;
        public float walkAlong, acceleration, leadAdjustment;
    }

    [DefaultExecutionOrder(-25)]
    public sealed class RideHazardEvents : MonoBehaviour
    {
        public RideHazardSite[] sites;
        public DistrictTrafficFlow traffic;
        public bool Available => traffic && sites is { Length: > 0 };
        public RideHazardSite ActiveSite => active?.site;

        sealed class State
        {
            public RideHazardSite site;
            public int segment;
            public float rolled, rollSpeed, walked, motionSpeed;
            public Vector3 entryLane;
            public bool selected, used, retire;
            public Vector3 Offset => site.approach * (rolled + walked);
        }

        RideTestSession ride;
        State[] states;
        State active;
        bool enabledForRide, brakeSeen, steeringSeen, laneEntered;
        double began, blockedSince, nextEvent;
        float initialSteering;
        int sequence;
        const float RiderNose = .99f;

        public void Configure(RideTestSession session)
        {
            ride = session;
            if (!Available) return;
            states = Array.ConvertAll(sites, site => new State { site = site });
            ride.SessionEvent += SessionEvent;
            ResetSites();
        }

        void OnDestroy()
        {
            if (ride) ride.SessionEvent -= SessionEvent;
        }

        void SessionEvent(string name, string detail)
        {
            if (name == "stage_reset" || name == "map_teleport") ResetSites();
            if (name == "navigation_start" && ride.Navigation && ride.Navigation.FixedRouteActive) ResetSites();
            if (name == "pause" && active != null) Finish("interrupted");
        }

        bool WantEvents => !ride.Pilot.Engaged && ride.Settings.hazardEventsEnabled &&
            (!ride.Navigation || !ride.Navigation.Engaged || ride.Navigation.FixedRouteActive);

        void ResetSites()
        {
            if (states == null) return;
            if (active != null) Finish("reset");
            enabledForRide = WantEvents;
            nextEvent = 0;
            int seed = Guid.NewGuid().GetHashCode();
            var random = new System.Random(seed);
            foreach (var state in states)
            {
                state.used = state.retire = false;
                state.rolled = state.rollSpeed = state.walked = state.motionSpeed = 0;
                state.selected = state.site.roadsideGroup == 0;
                state.segment = 1;
                var site = state.site;
                site.actor.gameObject.SetActive(enabledForRide);
                var direction = site.walkAlong == 0 ? site.path[1] - site.path[0] : site.approach * Mathf.Sign(site.walkAlong);
                site.actor.Place(site.path[0], Heading(direction), 0);
            }
            if (!enabledForRide) return;
            foreach (var group in states.Where(state => state.site.roadsideGroup != 0).GroupBy(state => state.site.roadsideGroup))
            {
                var choices = group.ToArray();
                choices[random.Next(choices.Length)].selected = true;
            }
            if (ride.Navigation && ride.Navigation.FixedRouteActive)
                ride.Emit("hazard_schedule", $"seed={seed};sites={string.Join("|", states.Where(state => state.selected).Select(state => state.site.id))}");
        }

        void FixedUpdate()
        {
            if (states == null) return;
            if (WantEvents != enabledForRide) ResetSites();
            if (!enabledForRide || !ride.Running) return;

            Vector3 player = ride.Model.position;
            var forward = Quaternion.Euler(0, ride.Model.yaw, 0) * Vector3.forward;
            foreach (var candidate in states)
            {
                var site = candidate.site;
                if (candidate.retire && Vector3.Distance(player, site.actor.transform.position) > 45)
                {
                    site.actor.gameObject.SetActive(false);
                    candidate.retire = false;
                }
                if (!candidate.used && site.walkAlong != 0) WalkAlongCurb(candidate, player);
                if (active != null || !candidate.selected || candidate.used || Time.fixedTimeAsDouble < nextEvent ||
                    !TryStart(candidate, player, forward, ride.Model.speed)) continue;
            }
            if (active == null) return;
            ObserveResponse();
            Advance();
        }

        void WalkAlongCurb(State candidate, Vector3 player)
        {
            var site = candidate.site;
            var relative = player - site.path[0];
            if (relative.sqrMagnitude > 48 * 48 || candidate.walked == site.walkAlong ||
                Mathf.Abs(Vector3.Dot(relative, CityRoadNetwork.Right(site.approach))) > site.halfLane * 3 + 1.5f) return;
            float next = Mathf.MoveTowards(candidate.walked, site.walkAlong, 1.32f * Time.fixedDeltaTime);
            var facing = Heading(site.approach * Mathf.Sign(site.walkAlong));
            var destination = site.path[0] + site.approach * next;
            if (!traffic.HazardStepClear(site.actor, destination, facing))
            {
                site.actor.Place(site.actor.transform.position, facing, 0);
                return;
            }
            site.actor.Place(destination, facing, next == site.walkAlong ? 0 : Mathf.Abs(next - candidate.walked));
            candidate.walked = next;
        }

        bool TryStart(State candidate, Vector3 player, Vector3 forward, float riderSpeed)
        {
            var site = candidate.site;
            bool roadside = site.acceleration > 0 || site.walkAlong != 0;
            if (riderSpeed < 2.2f || Vector3.Dot(forward, site.approach) < (roadside ? .88f : .94f) || ride.CurrentInput.brake > .15f)
                return false;
            Vector3 target = site.conflict + candidate.Offset;
            var right = CityRoadNetwork.Right(site.approach);
            if (Mathf.Abs(Vector3.Dot(target - player, right)) > site.halfLane - .15f) return false;

            float gap = ApproachGap(candidate, player);
            float goal = ride.Settings.hazardLeadSeconds + site.leadAdjustment;
            if (site.walkAlong != 0)
            {
                if (Mathf.Abs(candidate.walked) < .65f) return false;
                float across = Vector3.Dot(site.actor.transform.position - player, right);
                goal = Mathf.Max(goal, (across - .48f) / site.speed + .25f);
            }
            if (site.rollDistance > 0 && (candidate.rolled > 0 || gap / riderSpeed <= goal + 1.25f) && gap > 1)
            {
                if (!CurbMergeClear(site, candidate.Offset, site.rollDistance - candidate.rolled))
                    return false;
                Vector3 stepStart = site.actor.transform.position;
                float speed = Mathf.Min(riderSpeed * .48f, 4.4f);
                float step = Mathf.Min(site.rollDistance - candidate.rolled, speed * Time.fixedDeltaTime);
                var pose = Heading(site.approach);
                if (step > .001f && traffic.HazardStepClear(site.actor, stepStart + site.approach * step, pose))
                {
                    candidate.rolled += step;
                    candidate.rollSpeed = speed;
                    site.actor.Place(stepStart + site.approach * step, pose, step, site.indicate && SignalOn);
                }
                else candidate.rollSpeed = 0;
            }

            float closingSpeed = riderSpeed - candidate.rollSpeed;
            if (closingSpeed < .7f || (site.rollDistance > 0 && (candidate.rolled < 1.6f || candidate.rollSpeed < .7f))) return false;
            gap = ApproachGap(candidate, player);
            float lead = gap / closingSpeed;
            if (lead > goal || lead < goal - (roadside ? .38f : .14f)) return false;
            if (!CurbMergeClear(site, candidate.Offset)) return false;
            if (!traffic.HazardEntryClear(site.actor, site.path, candidate.Offset, site.speed * 1.25f,
                player, site.conflict + candidate.Offset)) return false;

            candidate.used = true;
            candidate.entryLane = site.acceleration > 0
                ? site.conflict + right * Vector3.Dot(player - target, right) : site.conflict;
            active = candidate;
            began = Time.fixedTimeAsDouble;
            blockedSince = -1;
            initialSteering = ride.CurrentInput.steering;
            brakeSeen = steeringSeen = laneEntered = false;
            sequence++;
            ride.Emit("hazard_onset", Detail(FormattableString.Invariant(
                $"sim_s={began:F3};speed_kph={riderSpeed * 3.6f:F2};cap_kph={ride.StageSpeedCapKph:F1};target_lead_s={goal:F2};projected_lead_s={lead:F3};closing_mps={closingSpeed:F2};gap_m={gap:F2};indicator={site.indicate};walked_m={Mathf.Abs(candidate.walked):F2}")));
            return true;
        }

        bool CurbMergeClear(RideHazardSite site, Vector3 offset, float roll = 0)
        {
            if (site.kind != RideHazardKind.CurbMerge) return true;
            Vector3[] path = site.path;
            if (roll > .01f)
            {
                path = new Vector3[site.path.Length + 1];
                path[0] = site.path[0];
                for (int i = 0; i < site.path.Length; i++) path[i + 1] = site.path[i] + site.approach * roll;
            }
            float length = 0;
            for (int i = 1; i < path.Length; i++)
                length += Vector3.Distance(path[i - 1], path[i]);
            float padding = site.actor.body is BoxCollider box ? box.size.z * .5f + .45f : 1.6f;
            return traffic.HazardPedestriansClear(path, offset, padding, length / Mathf.Max(1, site.speed) + 1.2f);
        }

        static float ApproachGap(State state, Vector3 rider)
        {
            var site = state.site;
            Vector3 rear = site.conflict + state.Offset;
            if ((site.rollDistance > 0 || site.acceleration > 0) && site.actor.body is BoxCollider box)
            {
                rear = site.actor.transform.TransformPoint(box.center - Vector3.forward * (box.size.z * .5f));
                // Allow for the forward travel from parking to the first part of the merge.
                if (site.acceleration > 0)
                    rear += site.approach * (.35f * Vector3.Dot(site.conflict - site.path[0], site.approach));
            }
            return Vector3.Dot(rear - rider, site.approach) - RiderNose;
        }

        void ObserveResponse()
        {
            if (!brakeSeen && ride.CurrentInput.brake > .15f)
            {
                brakeSeen = true;
                ride.Emit("hazard_brake", Detail(ElapsedField));
            }
            if (!steeringSeen && Mathf.Abs(ride.CurrentInput.steering - initialSteering) > .2f)
            {
                steeringSeen = true;
                ride.Emit("hazard_steer", Detail(ElapsedField));
            }
        }

        void Advance()
        {
            var site = active.site;
            var actor = site.actor;
            var target = site.path[active.segment] + active.Offset;
            Vector3 from = actor.transform.position;
            Vector3 direction = site.path[active.segment] - site.path[active.segment - 1];
            float motionSpeed = site.speed;
            if (site.acceleration > 0)
            {
                float distanceToStop = Vector3.Distance(from, site.path[^1]);
                float targetSpeed = Mathf.Clamp(Mathf.Sqrt(5 * distanceToStop), .6f, site.speed);
                motionSpeed = active.motionSpeed = Mathf.MoveTowards(active.motionSpeed, targetSpeed, site.acceleration * Time.fixedDeltaTime);
            }
            if (site.rollDistance > 0)
                motionSpeed = active.rollSpeed * direction.magnitude / Mathf.Max(.01f, Vector3.Dot(direction, site.approach));
            Vector3 next = Vector3.MoveTowards(from, target, motionSpeed * Time.fixedDeltaTime);
            var rotation = Heading(direction);
            if (site.walkAlong != 0)
                rotation = Quaternion.RotateTowards(actor.transform.rotation, rotation, 310 * Time.fixedDeltaTime);
            if (!traffic.HazardStepClear(actor, next, rotation))
            {
                if (blockedSince < 0) blockedSince = Time.fixedTimeAsDouble;
                if (Time.fixedTimeAsDouble - blockedSince > .75) Finish("traffic_interrupted");
                return;
            }
            blockedSince = -1;
            actor.Place(next, rotation, Vector3.Distance(from, next), site.indicate && SignalOn && !laneEntered);
            float halfWidth = site.acceleration > 0 ? .44f : Mathf.Min(site.halfLane, .9f);
            if (!laneEntered && actor.ReachesLane(active.entryLane, CityRoadNetwork.Right(site.approach), halfWidth))
            {
                laneEntered = true;
                ride.Emit("hazard_lane_entry", Detail(ElapsedField));
            }
            if (traffic.HazardTouchesRider(actor))
            {
                ride.RegisterContact(actor.body);
                if (active == null) return;
            }
            if ((next - target).sqrMagnitude < .000001f && ++active.segment == site.path.Length) Finish("cleared");
        }

        public void NotifyContact(RideHazardActor actor)
        {
            if (active != null && actor && active.site.actor == actor) Finish("contact");
        }

        void Finish(string outcome)
        {
            ObserveResponse();
            ride.Emit("hazard_end", Detail($"{ElapsedField};outcome={outcome};brake={brakeSeen};steer={steeringSeen};entered_lane={laneEntered}"));
            active.site.actor.Place(active.site.actor.transform.position, active.site.actor.transform.rotation, 0);
            active.retire = true;
            active = null;
            nextEvent = ride.Navigation && ride.Navigation.FixedRouteActive ? began + 10 : Time.fixedTimeAsDouble + 14;
        }

        string Detail(string data) => $"event={sequence};site={active.site.id};kind={active.site.kind};{data}";
        string ElapsedField => FormattableString.Invariant($"elapsed_s={Time.fixedTimeAsDouble - began:F3}");
        static bool SignalOn => Mathf.Repeat(Time.fixedTime, .74f) < .37f;
        static Quaternion Heading(Vector3 direction) =>
            Quaternion.LookRotation(Vector3.ProjectOnPlane(direction, Vector3.up), Vector3.up);
    }
}
