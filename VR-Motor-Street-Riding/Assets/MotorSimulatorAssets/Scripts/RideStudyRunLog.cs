using System;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;

namespace AIT.Riding
{
    // One summary row per practice or formal run, built from the same session events that go to
    // events.csv, so the two always agree. Written to runs.csv in the session folder and appended
    // to RideTests/all_runs.csv (one file across sessions, for the day's overview).
    //   Primary measures: collisions (all / vehicle / pedestrian / caused by a scheduled event,
    //   per km and per 10 min) and junction decisions (wrong turns by type, wrong-turn rate).
    internal sealed class RideStudyRunLog
    {
        const string Header = "session_folder,participant,condition,condition_key,repetition,result,started_local,ended_local," +
            "active_s,distance_m,mean_speed_kph,max_speed_kph," +
            "collisions,collisions_vehicle,collisions_pedestrian,collisions_scheduled_event,collisions_per_km,collisions_per_10min," +
            "junction_decisions,turn_decisions,wrong_turns,wrong_turn_rate,wrong_rate_all_junctions," +
            "missed_turn,wrong_side,turned_instead_of_straight,u_turn,wrong_exit_same_side," +
            "hazards_presented,cues_turn,cues_front,cues_rear,wall_hits," +
            "phone,haptic_turn,haptic_alert,limit_s,front_ttc_setting_s,turn_cue_setting_m,traffic_percent,max_speed_setting_kph";
        static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

        readonly RideTestSession session;
        bool open;
        int participant, condition, repetition;
        string key = "";
        bool phone, turn, alert;
        DateTime started;
        double activeSeconds, distance;
        float maxSpeed;
        int collisions, vehicleCollisions, pedestrianCollisions, eventCollisions;
        int decisions, turnDecisions, wrongTurns, missed, wrongSide, extraTurn, uTurn, sameSide;
        int cuesTurn, cuesFront, cuesRear, wallHits;

        internal string LastError { get; private set; } = "";
        internal int Collisions => collisions;
        internal int WrongTurns => wrongTurns;
        internal int Decisions => decisions;

        internal RideStudyRunLog(RideTestSession session)
        {
            this.session = session;
            session.SessionEvent += OnEvent;
        }

        internal void Begin(int participant, int condition, string key, int repetition, bool phone, bool turn, bool alert)
        {
            if (open) End("replaced");
            open = true;
            this.participant = participant;
            this.condition = condition;
            this.key = key;
            this.repetition = repetition;
            this.phone = phone;
            this.turn = turn;
            this.alert = alert;
            started = DateTime.Now;
            activeSeconds = distance = 0;
            maxSpeed = 0;
            collisions = vehicleCollisions = pedestrianCollisions = eventCollisions = 0;
            decisions = turnDecisions = wrongTurns = missed = wrongSide = extraTurn = uTurn = sameSide = 0;
            cuesTurn = cuesFront = cuesRear = wallHits = 0;
        }

        // Called every frame; only riding time counts.
        internal void Step(float dt)
        {
            if (!open || !session.Running || !session.Pilot.Active) return;
            float speed = Mathf.Abs(session.Model.speed);
            activeSeconds += dt;
            distance += speed * dt;
            maxSpeed = Mathf.Max(maxSpeed, speed);
        }

        void OnEvent(string name, string detail)
        {
            if (!open) return;
            switch (name)
            {
                case "contact":
                    collisions++;
                    if (Field(detail, "kind") == "vehicle") vehicleCollisions++; else pedestrianCollisions++;
                    string scheduled = Field(detail, "scheduled_event");
                    if (scheduled.Length > 0 && scheduled != "none") eventCollisions++;
                    break;
                case "navigation_decision":
                    decisions++;
                    if (Field(detail, "counted_turn") == "True") turnDecisions++;
                    if (Field(detail, "correct") == "False") wrongTurns++;
                    switch (Field(detail, "error_type"))
                    {
                        case "missed_turn": missed++; break;
                        case "wrong_side": wrongSide++; break;
                        case "turned_instead_of_straight": extraTurn++; break;
                        case "u_turn": uTurn++; break;
                        case "wrong_exit_same_side": sameSide++; break;
                    }
                    break;
                case "haptic_cue":
                    string status = Field(detail, "status");
                    if (status is not ("sent" or "delayed" or "visual_only")) break;
                    string cue = Field(detail, "cue");
                    if (cue is "TurnLeft" or "TurnRight") cuesTurn++;
                    else if (cue == "FrontObstacle") cuesFront++;
                    else if (cue is "BlindSpotLeft" or "BlindSpotRight") cuesRear++;
                    break;
                case "wall_assist": wallHits++; break;
            }
        }

        // Value of key=value in a detail string (fields separated by ';' or ', ').
        static string Field(string detail, string name)
        {
            if (string.IsNullOrEmpty(detail)) return "";
            foreach (var part in detail.Split(';', ','))
            {
                var field = part.Trim();
                if (field.StartsWith(name + "=", StringComparison.Ordinal)) return field.Substring(name.Length + 1);
            }
            return "";
        }

        internal void End(string result)
        {
            if (!open) return;
            open = false;
            var s = session.Settings;
            double km = distance / 1000, tenMinutes = activeSeconds / 600;
            string Ratio(double count, double over) => over > 0 ? (count / over).ToString("0.####", Invariant) : "";
            string folder = session.telemetry ? Path.GetFileName(session.telemetry.OutputDirectory ?? "") : "";
            string row = string.Join(",", folder, participant, condition, key, repetition, result,
                started.ToString("yyyy-MM-dd HH:mm:ss", Invariant), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", Invariant),
                activeSeconds.ToString("0.0", Invariant), distance.ToString("0.0", Invariant),
                (activeSeconds > 0 ? distance / activeSeconds * 3.6 : 0).ToString("0.0", Invariant), (maxSpeed * 3.6f).ToString("0.0", Invariant),
                collisions, vehicleCollisions, pedestrianCollisions, eventCollisions, Ratio(collisions, km), Ratio(collisions, tenMinutes),
                decisions, turnDecisions, wrongTurns, Ratio(wrongTurns, turnDecisions), Ratio(wrongTurns, decisions),
                missed, wrongSide, extraTurn, uTurn, sameSide,
                session.Pilot.Presented, cuesTurn, cuesFront, cuesRear, wallHits,
                phone ? 1 : 0, turn ? 1 : 0, alert ? 1 : 0, session.Pilot.LimitSeconds,
                s.hapticFrontTtcSeconds.ToString("0.0", Invariant), s.hapticTurnCueMetres.ToString("0", Invariant),
                s.backgroundTrafficPercent, s.maximumSpeedKph.ToString("0", Invariant));
            session.Emit("study_run_summary", row);
            try
            {
                var directory = session.telemetry ? session.telemetry.OutputDirectory : null;
                if (string.IsNullOrEmpty(directory)) { LastError = "no telemetry folder"; return; }
                Append(Path.Combine(directory, "runs.csv"), row);
                Append(Path.Combine(Path.GetDirectoryName(directory), "all_runs.csv"), row);
            }
            catch (Exception e) { LastError = e.Message; Debug.LogError("Run summary not written: " + e.Message); }
        }

        static void Append(string path, string row)
        {
            bool fresh = !File.Exists(path);
            File.AppendAllText(path, (fresh ? Header + "\n" : "") + row + "\n", new UTF8Encoding(false));
        }

        internal void Dispose()
        {
            End("app_closed");
            session.SessionEvent -= OnEvent;
        }
    }
}
