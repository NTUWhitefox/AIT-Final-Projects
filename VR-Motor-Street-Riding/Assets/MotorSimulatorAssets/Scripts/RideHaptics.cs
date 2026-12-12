using System;
using UnityEngine;

namespace AIT.Riding
{
    public enum RideHapticCue { TurnLeft, TurnRight, FrontObstacle, BlindSpotLeft, BlindSpotRight }

    // Unity-side interface to the handlebar vibration patterns in the Pico's main.py
    // (PAT,0 left turn · PAT,1 right turn · PAT,2 front obstacle · PAT,3,L/R blind spot).
    // Game code asks for a cue by meaning (Cue); this class applies the study toggles,
    // arbitrates priority and logs every step:
    //   haptic_cue    request and outcome (sent / delayed / deferred / suppressed / preempted / disabled / no_port)
    //   haptic_write  the moment the reader thread wrote the command to the port
    //   haptic_reply  the Pico's ACK / DONE / ERR line and its arrival time
    // Disabled cues are still logged so conditions without haptics keep the same candidates.
    public sealed class RideHaptics : MonoBehaviour
    {
        // A lower-priority cue waits at most this long for a higher one to finish.
        public const float MaxDeferSeconds = .8f;
        const float DoneSlackSeconds = .3f;

        RideTestSession session;
        int nextId;
        int activeId;
        RideHapticCue? active;
        float activeUntil;
        Pending? pending;

        struct Pending { public int id; public RideHapticCue cue; public string reason; public float requestedAt; }

        public static string Command(RideHapticCue cue) => cue switch
        {
            RideHapticCue.TurnLeft => "PAT,0",
            RideHapticCue.TurnRight => "PAT,1",
            RideHapticCue.FrontObstacle => "PAT,2",
            RideHapticCue.BlindSpotLeft => "PAT,3,L",
            RideHapticCue.BlindSpotRight => "PAT,3,R",
            _ => throw new ArgumentOutOfRangeException(nameof(cue))
        };

        // Pattern lengths from main.py: 3 × 150 ms wave, 1.0 s burst, 2 × (500 on + 500 off).
        public static float Duration(RideHapticCue cue) => cue switch
        {
            RideHapticCue.FrontObstacle => 1.0f,
            RideHapticCue.BlindSpotLeft or RideHapticCue.BlindSpotRight => 2.0f,
            _ => .45f
        };

        static int Priority(RideHapticCue cue) => cue switch
        {
            RideHapticCue.FrontObstacle => 3,
            RideHapticCue.BlindSpotLeft or RideHapticCue.BlindSpotRight => 2,
            _ => 1
        };

        public bool Enabled(RideHapticCue cue)
        {
            var s = session.Settings;
            return cue switch
            {
                RideHapticCue.FrontObstacle => s.hapticFrontCues,
                RideHapticCue.BlindSpotLeft or RideHapticCue.BlindSpotRight => s.hapticBlindSpotCues,
                _ => s.hapticTurnCues
            };
        }

        bool AnyEnabled => session.Settings.hapticTurnCues || session.Settings.hapticFrontCues || session.Settings.hapticBlindSpotCues;
        public bool Busy => active.HasValue && Time.realtimeSinceStartup < activeUntil;
        // Cues actually written to the handlebar, per kind (tutorial stages wait on these).
        readonly int[] sent = new int[5];
        readonly float[] lastSentAt = { float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity };
        // Seconds since this cue last reached the rider (vibration or on-screen stand-in); +∞ if never.
        public float SecondsSince(RideHapticCue cue) => Time.realtimeSinceStartup - lastSentAt[(int)cue];
        public int Sent(RideHapticCue cue) => sent[(int)cue];
        public bool PortOpen => session.input.HasPico && session.input.Pico.PortOpen;

        public void Configure(RideTestSession owner)
        {
            session = owner;
            session.SessionEvent += OnSessionEvent;
        }

        void OnDestroy() { if (session) session.SessionEvent -= OnSessionEvent; }

        // Requests a cue; returns the logged status. `force` skips the study toggles and
        // priority (menu tests). `reason` names the trigger, e.g. "nav_turn;junction=N22".
        // Raised for every cue that would play (visual stand-in on); the study panel draws it.
        public event Action<RideHapticCue> CueShown;

        public string Cue(RideHapticCue cue, string reason, bool force = false)
        {
            int id = ++nextId;
            if (!force && !Enabled(cue)) return Log(id, cue, "disabled", reason);
            bool visual = session.Settings && session.Settings.hapticVisualStandIn;
            if (visual) CueShown?.Invoke(cue);
            if (!PortOpen)
            {
                if (visual) { sent[(int)cue]++; lastSentAt[(int)cue] = Time.realtimeSinceStartup; }
                return Log(id, cue, visual ? "visual_only" : "no_port", reason);
            }
            if (!force && Busy && Priority(cue) < Priority(active.Value))
            {
                if (pending is Pending old) Log(old.id, old.cue, "suppressed", old.reason, "replaced_by=" + id);
                pending = new Pending { id = id, cue = cue, reason = reason, requestedAt = Time.realtimeSinceStartup };
                return Log(id, cue, "deferred", reason, $"behind={activeId}:{active}");
            }
            return Send(id, cue, reason, 0);
        }

        public void StopAll(string reason)
        {
            if (pending is Pending waiting) Log(waiting.id, waiting.cue, "suppressed", waiting.reason, "stop=" + reason);
            pending = null;
            active = null;
            bool queued = PortOpen && session.input.Pico.QueueLine("STOP");
            session.Emit("haptic_stop", $"reason={reason};queued={queued}");
        }

        string Send(int id, RideHapticCue cue, string reason, float delay)
        {
            string preempted = Busy ? $"preempted={activeId}:{active}" : "";
            if (!session.input.Pico.QueueLine(Command(cue))) return Log(id, cue, "no_port", reason);
            sent[(int)cue]++;
            lastSentAt[(int)cue] = Time.realtimeSinceStartup;
            active = cue;
            activeId = id;
            activeUntil = Time.realtimeSinceStartup + Duration(cue) + DoneSlackSeconds;
            return Log(id, cue, delay > 0 ? "delayed" : "sent", reason,
                FormattableString.Invariant($"delay_s={delay:F3}") + (preempted.Length > 0 ? ";" + preempted : ""));
        }

        string Log(int id, RideHapticCue cue, string status, string reason, string extra = "")
        {
            session.Emit("haptic_cue", FormattableString.Invariant(
                $"id={id};cue={cue};command={Command(cue)};status={status};active_s={session.Pilot.ActiveSeconds:F3}") +
                (extra.Length > 0 ? ";" + extra : "") + ";reason=" + reason);
            return status;
        }

        void Update()
        {
            if (!session) return;
            bool any = AnyEnabled;
            if (any || session.input.HasPico) session.input.Pico.hapticsHold = any;
            if (!session.input.HasPico) return;

            var pico = session.input.Pico;
            while (pico.TryTakeMessage(out var message))
            {
                string at = FormattableString.Invariant($"at_s={message.RealtimeSinceStartup:F4}");
                if (message.written || message.failed)
                    session.Emit("haptic_write", $"command={message.text};ok={message.written};{at}");
                else
                {
                    session.Emit("haptic_reply", $"{message.text};{at}");
                    // DONE,PAT,<id>[,<side>] ends the running pattern early.
                    if (active is RideHapticCue running && message.text == "DONE," + Command(running))
                        activeUntil = Mathf.Min(activeUntil, Time.realtimeSinceStartup);
                }
            }

            if (pending is not Pending next) return;
            float waited = Time.realtimeSinceStartup - next.requestedAt;
            if (waited > MaxDeferSeconds)
            {
                pending = null;
                Log(next.id, next.cue, "suppressed", next.reason, FormattableString.Invariant($"waited_s={waited:F3}"));
            }
            else if (!Busy)
            {
                pending = null;
                Send(next.id, next.cue, next.reason, waited);
            }
        }

        void OnSessionEvent(string name, string detail)
        {
            if (name == "pause" || name == "stage_reset") StopAll(name);
        }
    }
}
