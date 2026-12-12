using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using UnityEngine;

namespace AIT.Riding
{
    // Pico 2 handlebar over USB serial (main.py, 50 Hz):
    //   RIDE,throttle01,brake01,throttleV,brakeV,steeringDeg,steeringValid[,buttonState]
    // Unity maps the raw volts (fields 3–4) and angle (field 5) itself so the
    // calibration lives in the ride profile and can be tuned from the menu
    // without reflashing. Fields 1–2 (the Pico's own mapping) are ignored.
    // Commands go out on the same port through QueueLine (PAT,…, VIB,…, STOP);
    // the reader thread writes them and reports ACK/DONE/ERR replies (RideHaptics).
    // Win32 I/O is used because the project's .NET Standard profile has no System.IO.Ports.
    public sealed class PicoSerialRideInput : RideInputProvider
    {
        public RideTestSettings settings;
        // The settings page keeps the port open for live readouts and capture
        // even while another input source drives the scooter.
        public bool setupHold;
        // Haptic cues keep the port open even while another input source drives the scooter.
        public bool hapticsHold;

        public struct Sample
        {
            public float throttleVolts, brakeVolts, steeringDegrees;
            public bool steeringValid;
            public long ticks, validSteeringTicks;
            public int count;
            // GP14 toggle from main.py's eighth field; -1 when the Pico sends seven fields.
            public int buttonState;
        }

        // A command written to the Pico, or a reply line from it, with its Stopwatch time.
        public struct Message
        {
            public string text;
            public long ticks;
            public bool written, failed;
            public float RealtimeSinceStartup =>
                Time.realtimeSinceStartup - (float)((Stopwatch.GetTimestamp() - ticks) / (double)Stopwatch.Frequency);
        }

        readonly ConcurrentQueue<string> outgoing = new ConcurrentQueue<string>();
        readonly ConcurrentQueue<Message> messages = new ConcurrentQueue<Message>();
        public bool PortOpen { get { var h = handle; return running && h != null && !h.IsClosed; } }
        public bool TryTakeMessage(out Message message) => messages.TryDequeue(out message);

        readonly object gate = new object();
        Sample latest;
        float smoothThrottle, smoothBrake, smoothSteering, heldSteering;
        string threadStatus = "未啟動", lastReply = "";
        Thread worker;
        volatile bool running;
        SafeFileHandle handle;
        readonly object writeGate = new object();
        int openPort, lastSmoothed, rateCount, dropouts;
        float rateHz, rateWindowStart, longestDropout, dropoutStart = -1;

        // Signed model speed (m/s), supplied by RideInput before each read.
        public float Speed { get; set; }
        // A gap longer than this counts as a dropout; throttle is released after ThrottleCutSeconds.
        const float DropoutSeconds = .1f, ThrottleCutSeconds = .5f;

        public int Port => openPort;
        public float RateHz => rateHz;
        public string LastReply { get { lock (gate) return lastReply; } }
        public string Status { get { lock (gate) return threadStatus; } }

        public static string MappingParameters(RideTestSettings s) => FormattableString.Invariant(
            $"pico_com={s.externalComPort};throttle_v={s.throttleVoltsReleased:F3}-{s.throttleVoltsFull:F3};throttle_deadband_v={s.throttleDeadbandVolts:F3};brake_v={s.brakeVoltsReleased:F3}-{s.brakeVoltsFull:F3};brake_deadband_v={s.brakeDeadbandVolts:F3};steer_centre_deg={s.steeringCentreDegrees:F2};steer_gain={s.steeringGain:F2};dropout_throttle_cut_s={ThrottleCutSeconds:F2};steer_inverted={s.steeringInverted};steer_deadband_deg={s.steeringDeadbandDegrees:F2}");

        // Linear between released and full readings; works for either wiring direction.
        public static float MapLever(float volts, float released, float full, float deadbandVolts)
        {
            float span = full - released;
            if (Mathf.Abs(span) < 1e-4f) return 0;
            float fraction = (volts - released) / span;
            float dead = Mathf.Clamp(deadbandVolts / Mathf.Abs(span), 0, .9f);
            return Mathf.Clamp01((fraction - dead) / (1 - dead));
        }

        public static float RelativeSteeringDegrees(float degrees, RideTestSettings s)
        {
            // The AS5600 angle grows when the handlebar turns left (STEERING_DIRECTION = 1
            // in main.py), so negate it: Unity's positive steering is a right turn.
            float relative = -Mathf.DeltaAngle(s.steeringCentreDegrees, degrees);
            return s.steeringInverted ? -relative : relative;
        }

        // Requested front-wheel angle: gain × handlebar angle beyond the deadband.
        // Positive = turn right (matches keyboard D).
        public static float WheelDegrees(float degrees, RideTestSettings s)
        {
            float relative = RelativeSteeringDegrees(degrees, s);
            float magnitude = Mathf.Abs(relative) - s.steeringDeadbandDegrees;
            return magnitude <= 0 ? 0 : Mathf.Sign(relative) * magnitude * s.steeringGain;
        }

        // The model scales steering by its speed-dependent wheel-angle cap, so divide
        // by that cap: the handlebar then sets the wheel angle directly, as on a real scooter.
        public static float MapSteering(float degrees, RideTestSettings s, float speed)
            => Mathf.Clamp(WheelDegrees(degrees, s) / Mathf.Max(.1f, PlanarScooterModel.MaxSteerDegrees(speed, s)), -1, 1);

        public bool TryGetSample(out Sample sample)
        {
            lock (gate) sample = latest;
            return sample.count > 0;
        }

        // Short low-pass of the raw readings, used when capturing calibration points.
        public bool TryGetSmoothed(out float throttleVolts, out float brakeVolts, out float steeringDegrees)
        {
            throttleVolts = smoothThrottle; brakeVolts = smoothBrake; steeringDegrees = smoothSteering;
            return lastSmoothed > 0 && SampleAge(latest) < 1;
        }

        static double SampleAge(Sample s)
            => s.count == 0 ? double.PositiveInfinity : (Stopwatch.GetTimestamp() - s.ticks) / (double)Stopwatch.Frequency;

        // GP14 button (8th field, main.py button_held): 1 while held. Holding it is the rider
        // pushing backwards with the feet: full reverse command, no throttle needed; the
        // model's reverse speed cap and acceleration limit it, and release rolls out.
        // (main_toggle_backup.py on the Pico is the older firmware whose field toggled.)
        int lastButton = -1;
        public int Pushes { get; private set; }
        public bool Pushing { get; private set; }

        public override RideInputFrame ReadInput()
        {
            var frame = new RideInputFrame();
            if (!settings || !TryGetSample(out var s)) return frame;
            double age = SampleAge(s);
            // Dropouts never pause the ride: hold the last brake and steering, and
            // release the throttle if no line has arrived for ThrottleCutSeconds.
            // sampleTime stays the true arrival time, so telemetry's
            // input_sample_age_s still shows each gap.
            if (s.steeringValid) heldSteering = s.steeringDegrees;
            frame.connected = true;
            frame.directSteering = true;
            frame.sampleTime = Time.realtimeSinceStartup - (float)age;
            float lever = age > ThrottleCutSeconds ? 0 :
                MapLever(s.throttleVolts, settings.throttleVoltsReleased, settings.throttleVoltsFull, settings.throttleDeadbandVolts);
            if (s.buttonState >= 0)
            {
                if (s.buttonState == 1 && lastButton == 0) Pushes++;
                lastButton = s.buttonState;
            }
            // Like the throttle, a stale sample never keeps the scooter moving.
            Pushing = s.buttonState == 1 && age <= ThrottleCutSeconds;
            frame.throttle = lever;
            frame.reverse = Pushing ? 1 : 0;
            frame.brake = MapLever(s.brakeVolts, settings.brakeVoltsReleased, settings.brakeVoltsFull, settings.brakeDeadbandVolts);
            frame.steering = MapSteering(heldSteering, settings, Speed);
            return frame;
        }

        public string Describe()
        {
            if (!settings) return "";
            string link = running ? $"COM{openPort}  {Status}  {rateHz:0} Hz" : $"COM{settings.externalComPort}  未開啟";
            if (!TryGetSample(out var s) || SampleAge(s) > 1) return $"{link}\n尚未收到資料";
            float t = MapLever(s.throttleVolts, settings.throttleVoltsReleased, settings.throttleVoltsFull, settings.throttleDeadbandVolts);
            float b = MapLever(s.brakeVolts, settings.brakeVoltsReleased, settings.brakeVoltsFull, settings.brakeDeadbandVolts);
            string steer = s.steeringValid
                ? $"把手 {RelativeSteeringDegrees(s.steeringDegrees, settings):+0.0;-0.0}° → 車輪 {WheelDegrees(s.steeringDegrees, settings):+0.0;-0.0}°"
                : "轉向感測失效";
            string gaps = dropouts == 0 ? "" : $"　中斷 {dropouts} 次（最長 {longestDropout:0.00} s）";
            string gear = s.buttonState < 0 ? "" : $"　後蹬鍵 {(s.buttonState == 1 ? "按住（後退）" : "放開")}　共 {Pushes} 次";
            return $"{link}{gaps}{gear}\n油門 {s.throttleVolts:0.000} V → {t:0.00}　煞車 {s.brakeVolts:0.000} V → {b:0.00}　{steer}";
        }

        void Update()
        {
            bool want = settings && (settings.inputSource == RideInputSource.External || setupHold || hapticsHold);
            if (worker != null && (!want || settings.externalComPort != openPort)) StopWorker();
            if (want && worker == null) StartWorker(settings.externalComPort);

            if (TryGetSample(out var s) && s.count != lastSmoothed)
            {
                const float k = .25f; // ~0.1 s at 50 Hz
                bool first = lastSmoothed == 0;
                smoothThrottle = first ? s.throttleVolts : Mathf.Lerp(smoothThrottle, s.throttleVolts, k);
                smoothBrake = first ? s.brakeVolts : Mathf.Lerp(smoothBrake, s.brakeVolts, k);
                if (s.steeringValid) smoothSteering = first ? s.steeringDegrees : smoothSteering + Mathf.DeltaAngle(smoothSteering, s.steeringDegrees) * k;
                rateCount += s.count - lastSmoothed;
                lastSmoothed = s.count;
            }
            float now = Time.realtimeSinceStartup;
            if (worker != null && s.count > 0)
            {
                // Count gaps between lines (sensor flag 0 counts too) for the setup readout.
                double steeringAge = (Stopwatch.GetTimestamp() - s.validSteeringTicks) / (double)Stopwatch.Frequency;
                double gap = Math.Max(SampleAge(s), s.validSteeringTicks == 0 ? 0 : steeringAge);
                if (gap > DropoutSeconds && dropoutStart < 0) { dropoutStart = now - (float)gap; dropouts++; }
                if (dropoutStart >= 0) longestDropout = Mathf.Max(longestDropout, now - dropoutStart);
                if (gap <= DropoutSeconds) dropoutStart = -1;
            }
            if (now - rateWindowStart >= 1)
            {
                rateHz = rateCount / (now - rateWindowStart);
                rateCount = 0; rateWindowStart = now;
            }
        }

        void OnDisable() => StopWorker();

        void StartWorker(int port)
        {
            openPort = port;
            lock (gate) { latest = default; threadStatus = "連線中"; }
            lastSmoothed = 0;
            while (outgoing.TryDequeue(out _)) { }
            dropouts = 0; longestDropout = 0; dropoutStart = -1;
            running = true;
            worker = new Thread(() => Run(port)) { IsBackground = true, Name = "Pico serial COM" + port };
            worker.Start();
        }

        void StopWorker()
        {
            if (worker == null) return;
            running = false;
            if (!worker.Join(500)) UnityEngine.Debug.LogWarning("Pico serial reader did not stop within 0.5 s.");
            worker = null;
            lock (gate) { latest = default; threadStatus = "已關閉"; }
        }

        // Queues an ASCII command line (e.g. "PAT,2" or "STOP") for the reader thread,
        // which writes it between reads (within ~5 ms) so the main thread never blocks
        // on the port. Returns false if the line is invalid or the port is not open.
        public bool QueueLine(string line)
        {
            if (string.IsNullOrEmpty(line) || line.Length > 60) return false;
            foreach (char c in line) if (c < 0x20 || c > 0x7e) return false; // never send Ctrl-C/Ctrl-D to the REPL
            if (!PortOpen) return false;
            outgoing.Enqueue(line);
            return true;
        }

        void FlushOutgoing()
        {
            while (outgoing.TryDequeue(out string line))
            {
                var bytes = Encoding.ASCII.GetBytes(line + "\n");
                bool ok;
                lock (writeGate)
                {
                    var h = handle;
                    try { ok = h != null && !h.IsClosed && WriteFile(h, bytes, bytes.Length, out int written, IntPtr.Zero) && written == bytes.Length; }
                    catch (ObjectDisposedException) { ok = false; }
                }
                messages.Enqueue(new Message { text = line, ticks = Stopwatch.GetTimestamp(), written = ok, failed = !ok });
            }
        }

        void SetStatus(string value) { lock (gate) threadStatus = value; }

        void Run(int port)
        {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            var buffer = new byte[512];
            var line = new StringBuilder(96);
            while (running)
            {
                if (handle == null)
                {
                    var opened = Open(port, out string error);
                    if (opened == null) { SetStatus(error); Sleep(500); continue; }
                    lock (writeGate) handle = opened;
                    line.Clear();
                    SetStatus("已連線");
                }
                FlushOutgoing();
                if (!ReadFile(handle, buffer, buffer.Length, out int read, IntPtr.Zero))
                {
                    SetStatus($"讀取中斷 (Win32 {Marshal.GetLastWin32Error()})，重新連線");
                    CloseHandle(); Sleep(500); continue;
                }
                for (int i = 0; i < read; i++)
                {
                    byte b = buffer[i];
                    if (b == '\n') { Parse(line.ToString()); line.Clear(); }
                    else if (b == '\r') continue;
                    else if (line.Length < 120) line.Append((char)b);
                    else line.Clear(); // overlong line: drop it
                }
            }
            CloseHandle();
#else
            SetStatus("外接把手僅支援 Windows");
#endif
        }

        void Sleep(int ms)
        {
            for (int waited = 0; running && waited < ms; waited += 50) Thread.Sleep(50);
        }

        void CloseHandle()
        {
            lock (writeGate) { handle?.Dispose(); handle = null; }
        }

        void Parse(string text)
        {
            var parts = text.Split(',');
            if (parts[0] != "RIDE")
            {
                if (parts[0] == "ACK" || parts[0] == "DONE" || parts[0] == "ERR")
                {
                    lock (gate) lastReply = text;
                    messages.Enqueue(new Message { text = text, ticks = Stopwatch.GetTimestamp() });
                }
                return;
            }
            // Lines merged or cut at connect time fail the field count or number parse.
            // main.py added an eighth field (GP14 button toggle); older firmware sends seven.
            if (parts.Length != 7 && parts.Length != 8 || !Number(parts[3], out float throttleVolts) || !Number(parts[4], out float brakeVolts) ||
                !Number(parts[5], out float degrees) || (parts[6] != "0" && parts[6] != "1") ||
                parts.Length == 8 && parts[7] != "0" && parts[7] != "1") return;
            long now = Stopwatch.GetTimestamp();
            bool valid = parts[6] == "1";
            int button = parts.Length == 8 ? parts[7][0] - '0' : -1;
            lock (gate)
            {
                latest.throttleVolts = throttleVolts;
                latest.brakeVolts = brakeVolts;
                latest.steeringDegrees = degrees;
                latest.steeringValid = valid;
                latest.buttonState = button;
                latest.ticks = now;
                if (valid) latest.validSteeringTicks = now;
                latest.count++;
            }
        }

        static bool Number(string text, out float value)
            => float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
               !float.IsNaN(value) && !float.IsInfinity(value);

        // ---- Win32 serial ----
        static SafeFileHandle Open(int port, out string error)
        {
            error = null;
            var h = CreateFile(@"\\.\COM" + port, 0xC0000000, 0, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (h.IsInvalid)
            {
                int code = Marshal.GetLastWin32Error();
                h.Dispose();
                error = code == 2 ? $"找不到 COM{port}" : code == 5 ? $"COM{port} 被其他程式占用" : $"COM{port} 無法開啟 (Win32 {code})";
                return null;
            }
            var dcb = new DCB { DCBlength = (uint)Marshal.SizeOf<DCB>() };
            var timeouts = new COMMTIMEOUTS
            {
                // Return as soon as any byte arrives, or after 5 ms, so queued commands go out promptly.
                ReadIntervalTimeout = uint.MaxValue, ReadTotalTimeoutMultiplier = uint.MaxValue, ReadTotalTimeoutConstant = 5,
                WriteTotalTimeoutConstant = 100
            };
            if (!GetCommState(h, ref dcb))
            {
                error = $"COM{port} 設定失敗 (Win32 {Marshal.GetLastWin32Error()})";
                h.Dispose(); return null;
            }
            dcb.BaudRate = 115200; dcb.ByteSize = 8; dcb.Parity = 0; dcb.StopBits = 0;
            // fBinary | DTR_CONTROL_ENABLE | RTS_CONTROL_ENABLE. MicroPython only writes to USB CDC while DTR is set.
            dcb.Flags = 0x1 | 0x10 | 0x1000;
            if (!SetCommState(h, ref dcb) || !SetCommTimeouts(h, ref timeouts))
            {
                error = $"COM{port} 設定失敗 (Win32 {Marshal.GetLastWin32Error()})";
                h.Dispose(); return null;
            }
            PurgeComm(h, 0x0008);
            return h;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct DCB
        {
            public uint DCBlength, BaudRate, Flags;
            public ushort wReserved, XonLim, XoffLim;
            public byte ByteSize, Parity, StopBits;
            public sbyte XonChar, XoffChar, ErrorChar, EofChar, EvtChar;
            public ushort wReserved1;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct COMMTIMEOUTS
        {
            public uint ReadIntervalTimeout, ReadTotalTimeoutMultiplier, ReadTotalTimeoutConstant,
                WriteTotalTimeoutMultiplier, WriteTotalTimeoutConstant;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetCommState(SafeFileHandle h, ref DCB dcb);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetCommState(SafeFileHandle h, ref DCB dcb);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetCommTimeouts(SafeFileHandle h, ref COMMTIMEOUTS timeouts);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool PurgeComm(SafeFileHandle h, uint flags);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool ReadFile(SafeFileHandle h, byte[] buffer, int count, out int read, IntPtr overlapped);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool WriteFile(SafeFileHandle h, byte[] buffer, int count, out int written, IntPtr overlapped);
    }
}
