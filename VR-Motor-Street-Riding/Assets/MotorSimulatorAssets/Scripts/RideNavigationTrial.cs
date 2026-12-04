using System;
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
        Vector3 previousPosition;
        RideNavigationExit finishGate, missedExit;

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
        public bool ShowingPhone => session.Running && (phase == Phase.Active || (phase == Phase.FreeRide && PhoneInFreeRide));
        public bool ShowingFreeMap => phase == Phase.FreeRide && session.Running && PhoneInFreeRide;
        public int Origin { get; private set; } = -1;
        public int Destination { get; private set; } = -1;
        public RideNavigationPlan Selected { get; private set; }
        public string Result { get; private set; } = "";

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

        internal void BeginSelected()
        {
            var path = Selected.Path;
            finishGate = new RideNavigationExit { position = path[^1], direction = (path[^1] - path[^2]).normalized, halfWidth = 4 };
            session.RelocateForNavigation(path[0], Quaternion.LookRotation(path[1] - path[0]).eulerAngles.y);
            nextDecision = 0;
            missedExit = null;
            phase = Phase.Active;
            if (!IsFixedRoute) session.Emit("navigation_preview", $"{RunInfo}, seconds={Time.unscaledTime - planningStarted:F1}");
            session.Emit("navigation_start", RunInfo);
        }

        internal void Cancel()
        {
            if (phase == Phase.Active)
                session.Emit("navigation_end", $"{RunInfo}, result=cancelled");
            phase = Phase.FreeRide;
            IsFixedRoute = false;
            Result = "";
            Origin = Destination = -1;
            Selected = null;
        }

        internal void RideStarted()
        {
            previousPosition = session.Model.position;
        }

        void Update()
        {
            if (phone != null) phone.Refresh(session.Model.position, session.Model.yaw);
        }

        void FixedUpdate()
        {
            if (phase != Phase.Active || !session.Running) return;
            var current = session.Model.position;
            if (missedExit != null && missedExit.Crossed(current, previousPosition)) missedExit = null;
            var decisions = Selected.Decisions;
            if (nextDecision < decisions.Length)
            {
                var decision = decisions[nextDecision];
                for (int i = 0; i < decision.exits.Length; i++)
                {
                    if (!decision.exits[i].Crossed(previousPosition, current)) continue;
                    bool correct = i == decision.expectedExit;
                    session.Emit("navigation_decision", $"{RunInfo}, junction={decision.junction}, expected={decision.exits[decision.expectedExit].road}, exit={decision.exits[i].road}, correct={correct}");
                    if (correct) { nextDecision++; missedExit = null; }
                    else if (IsFixedRoute) missedExit = decision.exits[i];
                    else Finish("wrong_exit", "偏離指定路線");
                    break;
                }
            }
            if (nextDecision == decisions.Length && finishGate.Crossed(previousPosition, current))
                Finish("arrived", "已抵達終點");
            previousPosition = current;
        }

        void Finish(string result, string message)
        {
            phase = Phase.Finished;
            Result = message;
            session.Emit("navigation_end", $"{RunInfo}, result={result}");
            session.Pause(message);
        }

        string RunInfo => $"route={RouteId}, mode={ActiveMode}, mount={PhoneSide}, heading_up={HeadingUp}";
        string RouteId => IsFixedRoute ? FixedRouteId : $"pin-{Origin + 1}-{Destination + 1}";
        RideNavigationMode ActiveMode => IsFixedRoute ? RideNavigationMode.Phone : Mode;

        internal void NextInstruction(Vector3 position, out string instruction, out int metres)
        {
            if (missedExit != null)
            {
                instruction = "請接回路線";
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
            float progress = IsFixedRoute
                ? Selected.Line.Nearest(position, nextDecision > 0 ? decisions[nextDecision - 1].distance : 0,
                    nextDecision < decisions.Length ? decisions[nextDecision].distance : Selected.Length)
                : Selected.Line.Nearest(position);
            metres = Mathf.Max(0, Mathf.RoundToInt((remaining - progress) / 5) * 5);
        }

        void OnDestroy()
        {
            if (phone != null) phone.Dispose();
        }
    }
}
