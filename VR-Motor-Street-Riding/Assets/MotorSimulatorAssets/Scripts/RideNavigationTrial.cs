using System;
using System.Collections.Generic;
using UnityEngine;

namespace AIT.Riding
{
    public enum RideNavigationMode { PreviewOnly, Phone }
    public enum RidePhoneSide { Left, Right }

    [Serializable]
    public sealed class RideNavigationExit
    {
        public string road;
        public Vector3 position, direction;
        public float halfWidth;

        public bool Crossed(Vector3 before, Vector3 after)
        {
            float from = Vector3.Dot(before - position, direction);
            float to = Vector3.Dot(after - position, direction);
            if (from > 0 || to <= 0) return false;
            var crossing = Vector3.LerpUnclamped(before, after, -from / (to - from));
            return Mathf.Abs(Vector3.Dot(crossing - position, Vector3.Cross(Vector3.up, direction))) <= halfWidth;
        }
    }

    [Serializable]
    public sealed class RideNavigationDecision
    {
        public string junction;
        public float distance;
        public int expectedExit, turn; // -1 left, 0 straight, +1 right
        public RideNavigationExit[] exits;
        internal int junctionIndex, outgoingLane, outgoingIndex;
        // Turn cues played for this decision (RideHapticTriggers), for the decision log.
        internal int cueCount;
        internal float cueFirstAt = -1, cueFirstMetres;
        internal string cueFirstStatus = "";
        internal void NoteCue(float metres, string status)
        {
            if (cueCount++ == 0) { cueFirstAt = Time.time; cueFirstMetres = metres; cueFirstStatus = status; }
        }
        internal float outgoingStart;
    }

    public sealed class RideNavigationTrial : MonoBehaviour
    {
        enum Phase { FreeRide, Planning, Active, Finished }
        const string FixedRouteId = "district-loop-v1";
        static readonly string[] FixedRouteJunctions =
        {
            "west", "near", "far", "south-inner-west-top", "west-cut-south", "south-inner-mid-top",
            "east-cut-south", "south-inner-east-top", "east-junction", "east", "east-estate-east", "east-gate",
            "river-slope-east", "river-slope-lower", "river-bend", "south-short-bottom", "market-east",
            "market-new-south", "market-west", "south-slope-south", "west-south", "south-slope-west",
            "west-gate", "south-park-west", "west", "west-inlet", "north-west", "near-north", "review-west",
            "near-end", "north", "east-block-north", "east-branch-north", "school-north", "east-diagonal-north",
            "east-diagonal-mid", "east-link-south", "school-corner", "school-back-east", "east-junction"
        };
        public RideNavigationGraph graph;
        public Transform leftPhone, rightPhone;

        RideTestSession session;
        RideNavigationPhone phone;
        RideNavigationPlan fixedRoute;
        Phase phase;
        float planningStarted;
        int nextDecision;
        int pendingWrongExit = -1;
        // Rider heading on the way into the next junction (8–30 m before it), to name the turn
        // actually taken there (left / right / straight / U) in the decision log.
        RideNavigationDecision approachFor;
        float approachYaw;
        Vector3 previousPosition;
        RideNavigationExit finishGate;
        string pilotRouteId;
        bool replanning, nextLegPending;
        System.Random legRandom;
        readonly Queue<int> recentStops = new();
        int legNumber;
        float visibleProgress, offRouteMetres;
        double legPlanningMs;
        double nextReplan;

        public RideNavigationMode Mode { get; private set; }
        public RidePhoneSide PhoneSide => session.Settings.navigationPhoneSide;
        public bool PhoneInFreeRide => session.Settings.phoneInFreeRide;
        public bool HeadingUp => session.Settings.navigationHeadingUp;
        public bool Available => graph != null && graph.stops != null && graph.stops.Length > 1;
        public bool FixedRouteAvailable => fixedRoute != null;
        public bool IsFixedRoute { get; private set; }
        internal bool FixedRouteActive => IsFixedRoute && phase == Phase.Active;
        public bool Planning => phase == Phase.Planning;
        public bool Engaged => phase != Phase.FreeRide;
        public bool CanStart => phase is Phase.FreeRide or Phase.Active;
        public bool CanLaunch => Planning && Selected != null;
        public bool ShowingGuidance => phase == Phase.Active && session.Running && ActiveMode == RideNavigationMode.Phone;
        public bool ShowingPhone => session.Running && (phase == Phase.Active || ShowingFreeMap);
        public bool ShowingFreeMap => phase == Phase.FreeRide && session.Running && PhoneInFreeRide && !session.Pilot.Engaged;
        public int Origin { get; private set; } = -1;
        public int Destination { get; private set; } = -1;
        public RideNavigationPlan Selected { get; private set; }
        public string Result { get; private set; } = "";
        internal int TurnsTaken { get; private set; }
        internal int WrongTurns { get; private set; }
        internal int Replans { get; private set; }
        internal bool PhoneGuidanceActive => phase == Phase.Active && ActiveMode == RideNavigationMode.Phone;
        internal bool Rolling => legRandom != null;
        internal int LegNumber => legNumber;
        internal RideNavigationPlan EventPlan => replanning || nextLegPending ? null : Selected;
        internal NavigationLine GuidanceLine => EventPlan?.Line;
        internal string ScoreLabel => TurnsTaken == 0 ? "" : $"錯轉 {WrongTurns}／{TurnsTaken} · {(float)WrongTurns / TurnsTaken:P0}";

        internal void Configure(RideTestSession owner)
        {
            session = owner;
            phone = new RideNavigationPhone(this, session.districtMap, leftPhone, rightPhone);
            fixedRoute = graph?.PlanFixedRoute(FixedRouteJunctions);
        }

        internal void SetMode(RideNavigationMode mode) { if (Planning && !IsFixedRoute) Mode = mode; }

        internal void OpenPlanner()
        {
            if (session.Running || !Available || Planning) return;
            Cancel();
            planningStarted = Time.unscaledTime;
            phase = Phase.Planning;
        }

        internal void OpenFixedRoute()
        {
            if (session.Running || !FixedRouteAvailable) return;
            Cancel();
            IsFixedRoute = true;
            Selected = fixedRoute;
            phase = Phase.Planning;
        }

        internal void SelectPoint(int index, bool origin)
        {
            if (!Planning || IsFixedRoute || index < 0 || index >= graph.stops.Length) return;
            if (origin) Origin = index;
            else Destination = index;
            Selected = graph.Plan(Origin, Destination);
        }

        internal void SelectPilotRoute(string id, RideNavigationPlan plan, int origin, int destination)
        {
            if (!Planning) return;
            pilotRouteId = id;
            legRandom = null;
            Selected = plan;
            Origin = origin;
            Destination = destination;
            Mode = RideNavigationMode.Phone;
        }

        internal void OpenRolling(int seed)
        {
            OpenPlanner();
            if (!Planning) return;
            legRandom = new System.Random(seed);
            pilotRouteId = $"rolling-{seed:X8}";
            Mode = RideNavigationMode.Phone;
            var origins = new int[graph.stops.Length];
            for (int i = 0; i < origins.Length; i++) origins[i] = i;
            for (int i = 0; i < origins.Length; i++)
            {
                int next = legRandom.Next(i, origins.Length);
                (origins[i], origins[next]) = (origins[next], origins[i]);
                Origin = origins[i];
                var stop = graph.stops[Origin];
                var lanes = stop.Candidates;
                var lane = lanes[legRandom.Next(lanes.Length)];
                var line = graph.GetLaneLine(lane);
                float at = line.Nearest(stop.position);
                if (ChooseLeg(line.At(at), (line.At(at + 1) - line.At(at - 1)).normalized,
                    lane, "start", session.NavigationOriginClear)) return;
            }
            Origin = -1;
        }

        bool ChooseLeg(Vector3 position, Vector3 forward, int approachLane, string reason,
            Func<Vector3, bool> startClear = null)
        {
            double began = Time.realtimeSinceStartupAsDouble;
            var (plan, destination) = graph.NextLeg(position, forward, approachLane, recentStops, legRandom,
                session.Pilot.LegOpportunityScore, startClear);
            if (plan == null) return false;
            Selected = plan;
            Destination = destination;
            nextDecision = 0;
            pendingWrongExit = -1;
            nextLegPending = replanning = false;
            visibleProgress = offRouteMetres = 0;
            legNumber++;
            recentStops.Enqueue(destination);
            if (recentStops.Count > 3) recentStops.Dequeue();
            SetFinishGate();
            legPlanningMs = (Time.realtimeSinceStartupAsDouble - began) * 1000;
            if (phase == Phase.Active) LogLeg(reason);
            return true;
        }

        void LogLeg(string reason)
        {
            int left = 0, right = 0;
            foreach (var decision in Selected.Decisions)
                if (decision.turn < 0) left++;
                else if (decision.turn > 0) right++;
            session.Emit("navigation_leg", FormattableString.Invariant(
                $"route={RouteId};leg={legNumber};origin={Origin + 1};destination={Destination + 1};reason={reason};active_s={session.Pilot.ActiveSeconds:F3};length_m={Selected.Length:F1};left={left};right={right};straight_m={Selected.LongestStraight:F1};plan_ms={legPlanningMs:F1}"));
        }

        internal void BeginSelected()
        {
            var path = Selected.Path;
            SetFinishGate();
            session.RelocateForNavigation(path[0], Quaternion.LookRotation(path[1] - path[0]).eulerAngles.y);
            nextDecision = 0;
            pendingWrongExit = -1;
            TurnsTaken = WrongTurns = Replans = 0;
            nextLegPending = replanning = false;
            visibleProgress = 0;
            phase = Phase.Active;
            if (!IsFixedRoute) session.Emit("navigation_preview", $"{RunInfo}, seconds={Time.unscaledTime - planningStarted:F1}");
            session.Emit("navigation_start", RunInfo);
            if (Rolling) LogLeg("start");
        }

        internal void Cancel()
        {
            if (phase == Phase.Active)
                session.Emit("navigation_end", $"{RunInfo}, result=cancelled, {ScoreInfo}");
            phase = Phase.FreeRide;
            IsFixedRoute = false;
            pilotRouteId = null;
            Result = "";
            Origin = Destination = -1;
            Selected = null;
            nextLegPending = replanning = false;
            legRandom = null;
            recentStops.Clear();
            legNumber = 0;
            visibleProgress = 0;
            pendingWrongExit = -1;
        }

        internal void RideStarted()
        {
            previousPosition = session.Model.position;
            pendingWrongExit = -1;
        }

        void Update()
        {
            if (phone != null) phone.Refresh(session.Model.position, session.Model.yaw);
        }

        void FixedUpdate()
        {
            if (phase != Phase.Active || !session.Running) return;
            var current = session.Model.position;
            var forward = Quaternion.Euler(0, session.Model.yaw, 0) * Vector3.forward;
            var movement = current - previousPosition;
            if (session.Model.speed < -.05f || session.CurrentInput.reverse > .05f || Vector3.Dot(movement, forward) < -.005f)
            {
                pendingWrongExit = -1;
                offRouteMetres = 0;
                previousPosition = current;
                return;
            }
            if (nextLegPending || replanning)
            {
                if (NavigationClock >= nextReplan)
                {
                    if (nextLegPending) AdvanceLeg(current, forward);
                    else Replan(null, -1, current);
                }
                previousPosition = current;
                return;
            }
            var decisions = Selected.Decisions;
            if (nextDecision < decisions.Length)
            {
                var decision = decisions[nextDecision];
                float toJunction = decision.distance - RouteProgress(current);
                if (toJunction > 8 && toJunction < 30) { approachFor = decision; approachYaw = session.Model.yaw; }
                if (pendingWrongExit >= 0)
                {
                    var exit = decision.exits[pendingWrongExit];
                    var offset = current - exit.position;
                    float outward = Vector3.Dot(offset, exit.direction);
                    if (outward < 0 || Mathf.Abs(Vector3.Dot(offset, CityRoadNetwork.Right(exit.direction))) > exit.halfWidth + .35f)
                        pendingWrongExit = -1;
                    else if (outward >= .85f && MovesInto(exit))
                    {
                        int taken = pendingWrongExit;
                        pendingWrongExit = -1;
                        RecordDecision(decision, taken);
                        if (PhoneGuidanceActive) Replan(decision, taken, current);
                        else Finish("wrong_exit", "偏離指定路線");
                        previousPosition = current;
                        return;
                    }
                }
                for (int i = 0; i < decision.exits.Length; i++)
                {
                    if (!MovesInto(decision.exits[i]) || !decision.exits[i].Crossed(previousPosition, current)) continue;
                    if (i != decision.expectedExit) { pendingWrongExit = i; continue; }
                    pendingWrongExit = -1;
                    RecordDecision(decision, i);
                    nextDecision++;
                    break;
                }
                if (Rolling && nextDecision < decisions.Length && decisions[nextDecision] == decision &&
                    pendingWrongExit < 0 && ConfirmExpectedExit(decision, current, forward, movement))
                {
                    RecordDecision(decision, decision.expectedExit);
                    nextDecision++;
                }
            }
            if (nextDecision == decisions.Length && MovesInto(finishGate) && finishGate.Crossed(previousPosition, current))
            {
                if (Rolling)
                {
                    session.Emit("navigation_leg_arrived", $"route={RouteId};leg={legNumber};destination={Destination + 1}");
                    AdvanceLeg(current, forward);
                }
                else Finish("arrived", "已抵達終點");
            }
            else if (Rolling && movement.sqrMagnitude > .00001f)
            {
                float progress = RouteProgress(current);
                if ((Selected.Line.At(progress) - current).sqrMagnitude <= 6 * 6) offRouteMetres = 0;
                else if ((offRouteMetres += movement.magnitude) >= 8)
                {
                    offRouteMetres = 0;
                    Replan(null, -1, current);
                }
            }
            previousPosition = current;

            bool MovesInto(RideNavigationExit exit) => Vector3.Dot(forward, exit.direction) > .26f &&
                Vector3.Dot(movement, exit.direction) > .001f;
        }

        bool ConfirmExpectedExit(RideNavigationDecision decision, Vector3 position, Vector3 forward, Vector3 movement)
        {
            var exit = decision.exits[decision.expectedExit];
            var gap = position - exit.position;
            if (Vector3.Dot(gap, exit.direction) is < .8f or > 7.5f ||
                Mathf.Abs(Vector3.Dot(gap, CityRoadNetwork.Right(exit.direction))) > exit.halfWidth + .6f ||
                Vector3.Dot(forward, exit.direction) < .6f || Vector3.Dot(movement, exit.direction) < .005f) return false;
            float start = decision.outgoingStart + .6f;
            float end = Mathf.Min(start + 8, Selected.Length);
            if (nextDecision + 1 < Selected.Decisions.Length)
                end = Mathf.Min(end, Selected.Decisions[nextDecision + 1].distance);
            if (end <= start) return false;
            float at = Selected.Line.Nearest(position, start, end);
            return at > start && (Selected.Line.At(at) - position).sqrMagnitude <= 2.8f * 2.8f;
        }

        double NavigationClock => Rolling ? session.Pilot.ActiveSeconds : Time.fixedTimeAsDouble;

        void AdvanceLeg(Vector3 position, Vector3 forward)
        {
            int preferred = nextLegPending ? -1 : Selected.Lanes[^1];
            if (ChooseLeg(position, forward, preferred, "arrival")) return;
            nextLegPending = true;
            nextReplan = NavigationClock + .65;
        }

        void RecordDecision(RideNavigationDecision decision, int exit)
        {
            bool correct = exit == decision.expectedExit;
            bool counted = decision.turn != 0 || !correct;
            if (counted) TurnsTaken++;
            if (!correct) WrongTurns++;
            // Turn actually taken, relative to the approach heading: -1 left, 0 straight, +1 right, 2 U-turn.
            var approach = approachFor == decision ? Quaternion.Euler(0, approachYaw, 0) * Vector3.forward : ApproachFromExpected(decision);
            var outgoing = decision.exits[exit].direction;
            float along = Vector3.Dot(outgoing, approach), across = Vector3.Dot(outgoing, CityRoadNetwork.Right(approach));
            int chosen = along > .7f ? 0 : along < -.7f ? 2 : across > 0 ? 1 : -1;
            string error = correct ? "none"
                : chosen == 2 ? "u_turn"
                : decision.turn != 0 && chosen == 0 ? "missed_turn"
                : decision.turn != 0 && chosen == -decision.turn ? "wrong_side"
                : decision.turn == 0 ? "turned_instead_of_straight"
                : "wrong_exit_same_side";
            var model = session.Model;
            string cue = decision.cueCount == 0 ? "cue_count=0"
                : FormattableString.Invariant($"cue_count={decision.cueCount}, cue_first_m={decision.cueFirstMetres:F1}, cue_first_s_before={Time.time - decision.cueFirstAt:F2}, cue_first_status={decision.cueFirstStatus}");
            session.Emit("navigation_decision", $"{RunInfo}, junction={decision.junction}, expected={decision.exits[decision.expectedExit].road}, exit={decision.exits[exit].road}, correct={correct}, counted_turn={counted}, " +
                FormattableString.Invariant($"expected_turn={decision.turn}, chosen_turn={chosen}, error_type={error}, phone_guidance={PhoneGuidanceActive}, rider_mps={model.speed:F2}, x={model.position.x:F1}, z={model.position.z:F1}, active_s={session.Pilot.ActiveSeconds:F2}, ") +
                $"{cue}, {ScoreInfo}");
        }

        // Approach direction implied by the expected exit and its turn (orthogonal junctions).
        static Vector3 ApproachFromExpected(RideNavigationDecision decision)
        {
            var outgoing = decision.exits[decision.expectedExit].direction;
            return decision.turn > 0 ? -CityRoadNetwork.Right(outgoing) : decision.turn < 0 ? CityRoadNetwork.Right(outgoing) : outgoing;
        }

        void Replan(RideNavigationDecision decision, int exit, Vector3 position)
        {
            var forward = Quaternion.Euler(0, session.Model.yaw, 0) * Vector3.forward;
            var replacement = graph.Replan(decision, exit, position, forward, Selected, !Rolling && pilotRouteId != null ? nextDecision : -1);
            if (replacement == null)
            {
                if (Rolling && ChooseLeg(position, forward, -1, "reroute"))
                {
                    Replans++;
                    return;
                }
                if (!replanning) session.Emit("navigation_replan_pending", $"{RunInfo}, {ScoreInfo}");
                replanning = true;
                nextReplan = NavigationClock + .5;
                return;
            }
            Selected = replacement;
            SetFinishGate();
            nextDecision = 0;
            replanning = false;
            visibleProgress = offRouteMetres = 0;
            Replans++;
            session.Emit("navigation_replan", FormattableString.Invariant(
                $"{RunInfo}, remaining_m={replacement.Length:F1}, {ScoreInfo}"));
        }

        void SetFinishGate()
        {
            var path = Selected.Path;
            finishGate = new RideNavigationExit
            {
                position = path[^1],
                direction = (path[^1] - Selected.Line.At(Selected.Length - 1.5f)).normalized,
                halfWidth = 4
            };
        }

        internal bool TryGetUpcomingTurn(Vector3 position, out RideNavigationDecision decision, out float metres)
        {
            decision = null;
            metres = 0;
            return PhoneGuidanceActive && TryGetNextTurn(position, out decision, out metres);
        }

        // The next route decision that needs a turn, in any guidance mode (haptic turn cues).
        internal bool TryGetNextTurn(Vector3 position, out RideNavigationDecision decision, out float metres)
        {
            decision = null;
            metres = 0;
            if (phase != Phase.Active || EventPlan == null) return false;
            var decisions = Selected.Decisions;
            for (int i = nextDecision; i < decisions.Length; i++)
            {
                if (decisions[i].turn == 0) continue;
                decision = decisions[i];
                metres = decision.distance - RouteProgress(position);
                return true;
            }
            return false;
        }

        void Finish(string result, string message)
        {
            phase = Phase.Finished;
            Result = message;
            session.Emit("navigation_end", $"{RunInfo}, result={result}, {ScoreInfo}");
            session.Pilot.Finish(result, message);
            session.Pause(message);
        }

        internal void EndPilotAtTimeLimit() => Finish("time_limit", "導航試跑已達時間上限");

        string RunInfo => $"route={RouteId}, mode={ActiveMode}, mount={PhoneSide}, heading_up={HeadingUp}";
        string ScoreInfo => FormattableString.Invariant(
            $"wrong_turns={WrongTurns}, total_turns={TurnsTaken}, replans={Replans}, error_rate={(TurnsTaken == 0 ? "na" : ((double)WrongTurns / TurnsTaken).ToString("F4", System.Globalization.CultureInfo.InvariantCulture))}");
        internal string RouteId => pilotRouteId ?? (IsFixedRoute ? FixedRouteId : $"pin-{Origin + 1}-{Destination + 1}");
        RideNavigationMode ActiveMode => IsFixedRoute ? RideNavigationMode.Phone : Mode;

        internal void NextInstruction(Vector3 position, out string instruction, out int metres)
        {
            if (nextLegPending || replanning)
            {
                instruction = nextLegPending ? "規劃下一站" : "重新規劃中";
                metres = -1;
                return;
            }
            instruction = "終點";
            var decisions = Selected.Decisions;
            float remaining = Selected.Length;
            for (int i = nextDecision; i < decisions.Length; i++)
            {
                var decision = decisions[i];
                if (decision.turn == 0) continue;
                instruction = decision.turn < 0 ? "← 左轉" : "右轉 →";
                remaining = decision.distance;
                break;
            }
            float progress = GuidanceProgress(position);
            metres = Mathf.Max(0, Mathf.RoundToInt((remaining - progress) / 5) * 5);
        }

        internal float RouteProgress(Vector3 position)
        {
            var decisions = Selected.Decisions;
            return Selected.Line.Nearest(position, nextDecision > 0 ? decisions[nextDecision - 1].distance : 0,
                nextDecision < decisions.Length ? decisions[nextDecision].outgoingStart + 1f : Selected.Length);
        }

        internal float GuidanceProgress(Vector3 position)
        {
            if (EventPlan == null) return 0;
            float projected = RouteProgress(position);
            if (Vector3.SqrMagnitude(Selected.Line.At(projected) - position) <= 3.5f * 3.5f)
                visibleProgress = Mathf.Max(visibleProgress, projected);
            return visibleProgress;
        }

        void OnDestroy()
        {
            if (phone != null) phone.Dispose();
        }
    }
}
