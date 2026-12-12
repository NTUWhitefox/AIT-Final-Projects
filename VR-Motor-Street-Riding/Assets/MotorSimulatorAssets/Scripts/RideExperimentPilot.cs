using System;
using System.Collections.Generic;
using UnityEngine;
using Random = System.Random;

namespace AIT.Riding
{
    internal sealed class RideExperimentPilot
    {
        enum Phase { Closed, Ready, Active, Finished }

        const int DurationStep = 30;
        readonly RideTestSession session;
        readonly DistrictTrafficFlow traffic;
        Phase phase;
        int run;
        string route;
        float distance;
        RidePilotLeadBrake leadBrake;
        RidePilotCurbMerge curbMerge;
        RidePilotCornerCrossing crossing;
        RidePilotBlindSpot blindSpot;
        Random eventRandom;
        double nextMixedEvent;
        int eventGoal;

        internal RideExperimentPilot(RideTestSession session)
        {
            this.session = session;
            if (session.districtMap) traffic = session.districtMap.GetComponentInChildren<DistrictTrafficFlow>();
        }
        internal bool Engaged => phase != Phase.Closed;
        internal bool Active => phase == Phase.Active;
        internal bool Finished => phase == Phase.Finished;
        internal bool UsesRoute { get; private set; }
        internal int LimitSeconds { get; private set; } = 300;
        internal double ActiveSeconds { get; private set; }
        internal string Result { get; private set; }
        internal bool CanUseLeadBrake => traffic && traffic.vehicles is { Length: > 0 };
        internal bool CanUseCurbMerge => traffic && traffic.curbVehicles is { Length: > 0 };
        internal bool MixedEnabled { get => session.Settings.mixedEventsOn; private set => session.Settings.mixedEventsOn = value; }
        internal bool BlindSpotEnabled { get; private set; }
        internal bool LeadBrakeEnabled { get; private set; }
        internal bool CurbMergeEnabled { get; private set; }
        internal bool DebugEnabled { get; private set; }
        // Participant tutorial (RideStudyUI): one open-ended rolling-navigation run whose
        // lead-brake and overtake modules only step while the matching stage is on.
        internal bool Tutorial { get; private set; }
        internal RidePilotLeadBrake LeadBrake => leadBrake;
        internal RidePilotCurbMerge CurbMerge => curbMerge;
        internal bool HasEvents => leadBrake != null || curbMerge != null || crossing != null || blindSpot != null;
        internal int Presented => (leadBrake?.Presented ?? 0) + (curbMerge?.Presented ?? 0) + (crossing?.Presented ?? 0) + (blindSpot?.Presented ?? 0);
        int Calibrated => (leadBrake?.Calibrated ?? 0) + (curbMerge?.Calibrated ?? 0) + (crossing?.Calibrated ?? 0);
        internal bool HasTarget => leadBrake?.HasTarget == true || curbMerge?.HasTarget == true || crossing?.HasTarget == true || blindSpot?.HasTarget == true;
        internal Vector3 TargetPosition => blindSpot?.HasTarget == true ? blindSpot.TargetPosition : crossing?.HasTarget == true ? crossing.TargetPosition :
            curbMerge?.HasTarget == true ? curbMerge.TargetPosition : leadBrake.TargetPosition;
        internal string TargetLabel => blindSpot?.HasTarget == true ? blindSpot.SideLabel :
            crossing?.HasTarget == true ? "行人衝出" : curbMerge?.HasTarget == true ? "臨停駛出" : "前車急煞";
        internal string DebugStatus => MixedEnabled
            ? $"混合事件 {Presented}/{eventGoal} · 急煞 {leadBrake?.Presented ?? 0} · 臨停 {curbMerge?.Presented ?? 0} · 行人 {crossing?.Presented ?? 0} · 側後 {blindSpot?.Presented ?? 0}\n" +
                (blindSpot?.HasTarget == true ? blindSpot.Status : HasTarget ? TargetLabel :
                    ActiveSeconds < nextMixedEvent ? "等待下一個時機" : "尋找可用位置")
            : blindSpot != null ? $"側後事件 {blindSpot.Presented} · {blindSpot.Status}"
            : leadBrake?.DebugStatus(ActiveSeconds) ?? curbMerge?.DebugStatus ?? "";
        internal static string TimeLabel(double seconds) => $"{(int)seconds / 60}:{(int)seconds % 60:00}";

        internal void AdjustDuration(int steps)
        {
            if (!Engaged) LimitSeconds = Math.Max(DurationStep, LimitSeconds + steps * DurationStep);
        }

        internal void ToggleLeadBrake()
        {
            if (Engaged || !CanUseLeadBrake) return;
            LeadBrakeEnabled = !LeadBrakeEnabled;
            if (LeadBrakeEnabled) CurbMergeEnabled = false;
        }

        internal void ToggleCurbMerge()
        {
            if (Engaged || !CanUseCurbMerge) return;
            CurbMergeEnabled = !CurbMergeEnabled;
            if (CurbMergeEnabled) LeadBrakeEnabled = false;
        }

        internal void ToggleMixed()
        {
            if (Engaged) return;
            Condition = -1;
            MixedEnabled = !MixedEnabled;
            if (MixedEnabled) BlindSpotEnabled = false;
        }

        internal void ToggleBlindSpot()
        {
            if (Engaged || !CanUseLeadBrake) return;
            Condition = -1;
            BlindSpotEnabled = !BlindSpotEnabled;
            if (BlindSpotEnabled)
            {
                MixedEnabled = false;
                LeadBrakeEnabled = false;
                CurbMergeEnabled = false;
            }
        }

        // Formal study condition (0 = tutorial, 1–5 per ExperimentDesign.md), or -1 for free piloting.
        internal int Condition { get; private set; } = -1;

        // Sets the event schedule of a formal condition: every condition runs the same mixed
        // hazards (front events and the rear-side overtake); only navigation and haptics differ.
        internal void ConfigureFormal(int condition, int seconds)
        {
            if (Engaged) Close("formal_reconfigure");
            Tutorial = false;
            Condition = condition;
            LimitSeconds = Math.Max(DurationStep, seconds);
            MixedEnabled = CanUseLeadBrake;
            BlindSpotEnabled = LeadBrakeEnabled = CurbMergeEnabled = false;
            DebugEnabled = false;
        }

        internal void ClearFormal() { if (!Engaged) { Condition = -1; Tutorial = false; } }

        internal void ConfigureTutorial()
        {
            if (Engaged) Close("tutorial_reconfigure");
            Condition = 0;
            Tutorial = true;
            LimitSeconds = 36000;
            MixedEnabled = false;
            BlindSpotEnabled = LeadBrakeEnabled = CurbMergeEnabled = false;
            DebugEnabled = false;
        }

        internal void ToggleDebug()
        {
            DebugEnabled = !DebugEnabled;
            if (Active)
                session.Emit("hazard_debug_display", FormattableString.Invariant(
                    $"run={run};enabled={DebugEnabled};active_s={ActiveSeconds:F3}"));
        }

        internal void Prepare(bool phoneRoute)
        {
            PrepareRun(phoneRoute);
            if (phoneRoute) session.Navigation.OpenRolling(Guid.NewGuid().GetHashCode());
        }

        void PrepareRun(bool phoneRoute)
        {
            session.ResetToStage(session.StageIndex);
            UsesRoute = phoneRoute;
            phase = Phase.Ready;
            ActiveSeconds = distance = 0;
            Result = "";
        }

        internal int LegOpportunityScore(RideNavigationPlan plan)
        {
            if (!MixedEnabled || !traffic) return 0;
            int score = 0;
            int curbSites = curbMerge != null ? curbMerge.UnusedSitesOn(plan) : RidePilotCurbMerge.SiteCount(traffic, plan);
            if (curbSites > 0 && (curbMerge?.Presented ?? 0) < 2)
                score += (curbMerge?.Presented ?? 0) == 0 ? ActiveSeconds >= LimitSeconds * .4 ? 7 : 4 : 2;
            if ((crossing?.Presented ?? 0) < 2 && RidePilotCornerCrossing.RouteSiteCount(traffic, plan, firstOnly: true, rolling: UsesRoute && session.Navigation.Rolling) > 0)
                score += (crossing?.Presented ?? 0) == 0 ? 3 : 1;
            if ((leadBrake?.Presented ?? 0) < 2 && plan.LongestStraight >= RideTurnLeadSpawner.MixedStraightMinimum &&
                RideTurnLeadSpawner.HasMixedStudySite(plan, traffic))
                score += (leadBrake?.Presented ?? 0) == 0 ? ActiveSeconds >= LimitSeconds * .28 ? 8 : 5 : 2;
            if ((blindSpot?.Presented ?? 0) < 2 && RidePilotBlindSpot.HasPassingApproach(plan, session.roadNetwork))
                score += (blindSpot?.Presented ?? 0) == 0 ? ActiveSeconds >= LimitSeconds * .28 ? 7 : 3 : 1;
            return score;
        }

        internal bool AllowsStart(bool launchingRoute) => phase switch
        {
            Phase.Ready => UsesRoute == launchingRoute,
            Phase.Active => !launchingRoute,
            Phase.Finished => false,
            _ => true
        };

        internal void Started()
        {
            if (phase != Phase.Ready) return;
            run++;
            route = UsesRoute ? session.Navigation.RouteId : "free";
            phase = Phase.Active;
            leadBrake = (MixedEnabled || LeadBrakeEnabled) && CanUseLeadBrake ? new RidePilotLeadBrake(session, traffic) : null;
            curbMerge = (MixedEnabled || CurbMergeEnabled) && CanUseCurbMerge ? new RidePilotCurbMerge(session, traffic) : null;
            crossing = MixedEnabled && traffic && traffic.cornerPedestrian && traffic.cornerCrossings.Length > 0
                ? new RidePilotCornerCrossing(session, traffic) : null;
            blindSpot = (MixedEnabled || BlindSpotEnabled) && CanUseLeadBrake ? new RidePilotBlindSpot(session, traffic) : null;
            if (traffic) traffic.ApplyBackgroundTraffic(session.Settings.backgroundTrafficPercent);
            var plan = UsesRoute ? session.Navigation.Selected : null;
            string routeLength = UsesRoute ? FormattableString.Invariant($";planned_m={session.Navigation.Selected.Length:F1}") : "";
            var s = session.Settings;
            session.Emit("study_pilot_start", $"{Info};max_active_s={LimitSeconds};debug={DebugEnabled};background_traffic={s.backgroundTrafficPercent}" +
                $";haptic_turn={s.hapticTurnCues};haptic_front={s.hapticFrontCues};haptic_blind_spot={s.hapticBlindSpotCues}{routeLength}");
            LogRiderDynamics();
            leadBrake?.Start(run, LimitSeconds, MixedEnabled, curbMerge);
            curbMerge?.Start(run, plan, MixedEnabled, UsesRoute && session.Navigation.Rolling);
            crossing?.Start(run, plan, UsesRoute && session.Navigation.Rolling);
            if (MixedEnabled)
            {
                int seed = Guid.NewGuid().GetHashCode();
                eventRandom = new Random(seed);
                eventGoal = Math.Max(1, (int)Math.Round(LimitSeconds * Mathf.Clamp(session.Settings.mixedEventsPerFiveMinutes, 3, 20) / 300d, MidpointRounding.AwayFromZero));
                nextMixedEvent = 12 + eventRandom.NextDouble() * 6;
                session.Emit("mixed_hazard_schedule", FormattableString.Invariant($"{Info};seed={seed};goal={eventGoal};curb_sites={(traffic ? RidePilotCurbMerge.SiteCount(traffic, plan, UsesRoute && session.Navigation.Rolling) : 0)};crossing_sites={crossing?.SiteCount ?? 0}"));
            }
        }

        internal void Step(float seconds, float metres)
        {
            if (!Active) return;
            ActiveSeconds = Math.Min(LimitSeconds, ActiveSeconds + seconds);
            distance += metres;
            if (ActiveSeconds < LimitSeconds)
            {
                if (UsesRoute && session.Navigation.Rolling) curbMerge?.FollowPlan(session.Navigation.EventPlan);
                if (Tutorial) { } // forced encounters are driven by RideStudyUI
                else if (MixedEnabled) StepMixed();
                else if (blindSpot != null) blindSpot.Step(ActiveSeconds);
                else
                {
                    leadBrake?.Step(ActiveSeconds, !UsesRoute || session.Navigation.EventPlan != null);
                    curbMerge?.Step(ActiveSeconds, !UsesRoute || session.Navigation.EventPlan != null);
                }
                return;
            }
            if (UsesRoute) session.Navigation.EndPilotAtTimeLimit();
            else
            {
                Finish("duration_complete", "計時試跑完成");
                session.Pause(Result);
            }
        }

        void StepMixed()
        {
            int previous = Presented;
            int leads = leadBrake?.Presented ?? 0, curb = curbMerge?.Presented ?? 0;
            int pedestrians = crossing?.Presented ?? 0, overtakes = blindSpot?.Presented ?? 0;
            int missing = (leadBrake != null && leads == 0 ? 1 : 0) + (curbMerge != null && curb == 0 ? 1 : 0) +
                (crossing != null && pedestrians == 0 ? 1 : 0) + (blindSpot != null && overtakes == 0 ? 1 : 0);
            int perTypeLimit = Math.Max(2, (eventGoal + 3) / 4);
            bool finalSlot = missing == 0 && previous == eventGoal - 1 && ActiveSeconds >= LimitSeconds * .65;
            bool CanSchedule(int count) => (count < perTypeLimit || finalSlot && count == perTypeLimit) &&
                (count == 0 || eventGoal - previous > missing);
            bool Busy() => leadBrake?.Busy == true || curbMerge?.Busy == true ||
                crossing?.Busy == true || blindSpot?.HasTarget == true;
            var plan = UsesRoute ? session.Navigation.EventPlan : null;
            // Reserve capacity for the second half and the final fifth. Earlier missed
            // opportunities remain available once the next time window opens.
            double fraction = ActiveSeconds / LimitSeconds;
            int unlocked = fraction < .2 ? 1 : fraction < .4 ? 3 : fraction < .5 ? 4 : fraction < .8 ? 5 : 7;
            int available = Mathf.Max(1, Mathf.FloorToInt(eventGoal * unlocked / 7f));
            bool open = (!UsesRoute || plan != null) && ActiveSeconds >= nextMixedEvent &&
                ActiveSeconds < LimitSeconds - 7 && previous < available;
            float station = plan == null ? 0 : session.Navigation.RouteProgress(session.Model.position);
            bool curbWindow = curbMerge != null && CanSchedule(curb) && curbMerge.Reserves(plan, station - 2, station + 32);
            bool crossingWindow = pedestrians == 0 && ActiveSeconds >= LimitSeconds * .55 &&
                crossing?.HasOpportunityAhead(plan, station) == true;
            bool Start(int count, int priority) => open && Presented == previous && !Busy() &&
                CanSchedule(count) && (count == 0 ? 0 : count < perTypeLimit ? 1 : 2) == priority &&
                (priority == 0 || !crossingWindow);

            // Observe every active event regardless of scheduling. An actual approach owns the
            // shared slot until completion, while an unsuccessful search leaves it available.
            leadBrake?.Step(ActiveSeconds, false);
            crossing?.Step(ActiveSeconds, false);
            blindSpot?.Step(ActiveSeconds, false);

            bool allowCurb = open && Presented == previous && CanSchedule(curb) && !Busy() &&
                (curbWindow || plan == null) && (curb == 0 || !crossingWindow);
            curbMerge?.Step(ActiveSeconds, allowCurb,
                allowNormalStart: !Busy() && !curbWindow,
                closed: !open ? "cooldown_or_budget" : Busy() ? "other_event" : "coverage_reserved");

            // Try unrepresented event types first. Local geometry and traffic determine
            // whether an attempt can start; they are never relaxed to satisfy a quota.
            for (int priority = 0; priority <= (finalSlot ? 2 : 1); priority++)
            {
                if (leadBrake != null && Start(leads, priority))
                    leadBrake.Step(ActiveSeconds, true, allowTraffic: ActiveSeconds >= 30);
                if (crossing != null && Start(pedestrians, priority))
                    crossing.Step(ActiveSeconds, true);
                if (blindSpot != null && Start(overtakes, priority))
                    blindSpot.Step(ActiveSeconds, true);
            }

            if (Presented > previous) nextMixedEvent = ActiveSeconds + 6 + eventRandom.NextDouble() * 2;
        }

        internal void LogRiderDynamics()
        {
            var s = session.Settings;
            session.Emit("study_rider_dynamics", FormattableString.Invariant(
                $"{Info};active_s={ActiveSeconds:F3};input_source={s.inputSource};speed_cap_kph={Mathf.Min(s.maximumSpeedKph, session.StageSpeedCapKph):F2};acceleration_mps2={s.acceleration:F3};full_torque_kph={s.fullTorqueSpeedKph:F1};governor_s={PlanarScooterModel.GovernorSeconds:F2};{PicoSerialRideInput.MappingParameters(s)};fixed_step_s={Time.fixedDeltaTime:F5};{PlanarScooterModel.StudyBrakeParameters(s)}"));
        }

        internal void Interrupted()
        {
            leadBrake?.End(ActiveSeconds, "paused");
            curbMerge?.Interrupted(ActiveSeconds);
            crossing?.Interrupted(ActiveSeconds);
            blindSpot?.Finish(ActiveSeconds, "paused");
        }

        internal void CornerContact(RideHazardActor actor) => crossing?.Contact(actor, ActiveSeconds);

        // Which scheduled event (if any) the actor of a contact belongs to, for the contact log.
        internal string EventOf(Component actor)
        {
            if (!actor) return "none";
            if (leadBrake != null && leadBrake.Owns(actor)) return "lead_brake";
            if (curbMerge != null && curbMerge.Owns(actor)) return "curb_merge";
            if (crossing != null && crossing.Owns(actor)) return "corner_pedestrian";
            if (blindSpot != null && blindSpot.Owns(actor)) return "rear_overtake";
            return "none";
        }

        internal void Contact(CityTrafficVehicle vehicle)
        {
            leadBrake?.Contact(vehicle, ActiveSeconds);
            curbMerge?.Contact(vehicle, ActiveSeconds);
            blindSpot?.Contact(vehicle, ActiveSeconds);
        }

        internal void Finish(string outcome, string message)
        {
            if (!Active) return;
            phase = Phase.Finished;
            Result = message;
            leadBrake?.FinishTrial(ActiveSeconds);
            curbMerge?.Finish(ActiveSeconds);
            crossing?.Finish(ActiveSeconds);
            blindSpot?.Finish(ActiveSeconds, "trial_ended");
            blindSpot?.LogSummary();
            string blindSpotCount = blindSpot == null ? "" : $";blind_spot_presented={blindSpot.Presented}";
            string mixedCounts = !MixedEnabled ? "" :
                $";lead_presented={leadBrake?.Presented ?? 0};curb_presented={curbMerge?.Presented ?? 0};pedestrian_presented={crossing?.Presented ?? 0}";
            string score = UsesRoute
                ? $";wrong_turns={session.Navigation.WrongTurns};total_turns={session.Navigation.TurnsTaken};replans={session.Navigation.Replans}" : "";
            session.Emit("study_pilot_end", FormattableString.Invariant(
                $"{Info};result={outcome};active_s={ActiveSeconds:F3};distance_m={distance:F2};hazards_presented={Presented};hazards_calibrated={Calibrated};vehicle_pedestrian_contacts={session.ObstacleContacts}{score}{blindSpotCount}{mixedCounts}"));
        }

        internal void Close(string reason)
        {
            Finish(reason, "");
            leadBrake = null;
            curbMerge = null;
            crossing = null;
            blindSpot = null;
            phase = Phase.Closed;
        }

        string Info => $"run={run};condition={Condition};mode={(UsesRoute ? session.Navigation.Rolling ? "rolling_phone" : "fixed_phone" : "timed_free")};route={route};scenario={Scenario}";
        string Scenario => Tutorial ? "tutorial" : BlindSpotEnabled ? "blind_spot_pilot" : MixedEnabled ? "mixed_hazards" :
            leadBrake != null ? "lead_brake_pilot" : curbMerge != null ? "curb_merge_pilot" : "background_only";
    }
}
