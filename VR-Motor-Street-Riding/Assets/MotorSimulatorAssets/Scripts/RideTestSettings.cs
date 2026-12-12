using UnityEngine;

namespace AIT.Riding
{
    public enum RideInputSource { ViveControllers, Gamepad, Keyboard, External }
    public enum RideComfortMode { StableHorizon, UprightVehicle, ReducedCameraLean }
    public enum RideDisplayMode { Desktop, VR }

    [CreateAssetMenu(menuName = "AIT/Ride Test Settings")]
    public sealed class RideTestSettings : ScriptableObject
    {
        [HideInInspector] public int profileVersion = 1;
        [Header("Input (explicit selection; never mixes two sources)")]
        public RideInputSource inputSource = RideInputSource.ViveControllers;
        public bool enableSetupShortcuts;
        [Range(0, 0.5f)] public float steeringDeadzone = 0.15f;
        [Min(0.05f)] public float inputTimeoutSeconds = 0.25f;

        [Header("External handlebar (Pico 2 serial; raw volts and AS5600 degrees)")]
        [Range(1, 64)] public int externalComPort = 5;
        // Lever maps are linear between the released and full readings. The
        // deadband is in volts from the released end, so it survives recapture.
        public float throttleVoltsReleased = .874f, throttleVoltsFull = 1.076f;
        [Range(0, .2f)] public float throttleDeadbandVolts = .02f;
        public float brakeVoltsReleased = .44f, brakeVoltsFull = 1.14f;
        [Range(0, .2f)] public float brakeDeadbandVolts = .01f;
        [Range(-180, 180)] public float steeringCentreDegrees;
        // Virtual front-wheel degrees per handlebar degree. 1 = real scooter geometry;
        // the model still caps the wheel angle by speed and the turn by lateral acceleration.
        [Range(.25f, 3)] public float steeringGain = 1;
        public bool steeringInverted;
        [Range(0, 10)] public float steeringDeadbandDegrees = 1;

        [Header("Handlebar haptic cues (Pico PAT patterns; per study condition)")]
        public bool hapticTurnCues;
        public bool hapticFrontCues;
        public bool hapticBlindSpotCues;
        // Test aid when no handlebar is attached: each cue is also drawn on screen for its
        // pattern length. Keep off in the real study.
        public bool hapticVisualStandIn;
        // Front warning when the predicted time to contact drops below this.
        [Range(.8f, 4)] public float hapticFrontTtcSeconds = 2;
        // Turn cue when the next route turn is this many metres ahead.
        [Range(5, 150)] public float hapticTurnCueMetres = 15;
        // Rear-side zone in the rider's frame: from `behind` metres back to `ahead` metres
        // forward, between `inner` and `outer` metres to either side (nearest vehicle point).
        [Range(1, 20)] public float hapticBlindSpotBehindMetres = 5;
        [Range(0, 4)] public float hapticBlindSpotAheadMetres = 1;
        [Range(0, 2)] public float hapticBlindSpotInnerMetres = .6f;
        [Range(1, 6)] public float hapticBlindSpotOuterMetres = 2.5f;

        [Header("Planar scooter approximation (not validated vehicle dynamics)")]
        [Min(0.5f)] public float wheelbase = 1.33f;
        [Min(1)] public float maximumSpeedKph = 40;
        [HideInInspector] public bool overrideSectionSpeedCaps; // legacy profile fields
        [HideInInspector] public Vector3 sectionSpeedCapsKph = new Vector3(20, 30, 40);
        // Full-throttle launch acceleration; held up to fullTorqueSpeedKph, then
        // constant drive power (acceleration falls as 1/speed).
        [Min(0.1f)] public float acceleration = 2.2f;
        [Min(1)] public float fullTorqueSpeedKph = 25;
        [Min(0.1f)] public float brakingDeceleration = 4;
        [Min(0)] public float coastingDeceleration = 0.25f;
        [Min(0)] public float quadraticDrag = 0.003f;
        [Range(1, 45)] public float lowSpeedSteeringDegrees = 38;
        [Range(1, 20)] public float highSpeedSteeringDegrees = 5;
        [Min(1)] public float steeringRateDegreesPerSecond = 55;
        [Min(1)] public float maximumYawDegreesPerSecond = 28;
        [Min(1)] public float lowSpeedYawDegreesPerSecond = 75;
        [Min(1)] public float steeringTransitionSpeedKph = 25;
        [Range(.5f, 6)] public float maximumReverseSpeedKph = 3;
        [Min(.1f)] public float reverseAcceleration = .8f;
        [Min(0.1f)] public float maximumLateralAcceleration = 3;

        [Header("Rider fit, in metres relative to the vehicle ground origin")]
        public Vector3 seatedEyePosition = new Vector3(0, 1.35f, -0.28f);
        [Range(-60, 60)] public float desktopLookPitch = 18;
        [Range(-180, 180)] public float desktopLookYaw;
        [Header("Visual condition; change only while paused")]
        public RideComfortMode comfortMode = RideComfortMode.UprightVehicle;
        [Range(0, 30)] public float maximumBodyLeanDegrees = 18;
        [Range(0, 0.5f)] public float cameraLeanGain = 0.2f;
        [Range(0, 8)] public float maximumCameraLeanDegrees = 3;
        public bool vignetteEnabled;
        public bool mirrorsEnabled = true;
        [Range(5, 60)] public int mirrorUpdatesPerSecond = 30;
        [Range(128, 1024)] public int mirrorResolution = 256;
        public bool engineSoundEnabled = true;

        [Header("Navigation")]
        public bool phoneInFreeRide;
        public bool navigationHeadingUp = true;
        public RidePhoneSide navigationPhoneSide;

        [Header("Forward obstacle pilot")]
        public bool hazardEventsEnabled;
        [Range(.6f, 2f)] public float hazardLeadSeconds = 1.1f;
        // Whether a pilot ride schedules the mixed hazards; kept in the profile so a session cannot start without them by accident.
        public bool mixedEventsOn = true;
        [Range(3, 20)] public int mixedEventsPerFiveMinutes = 10;
        // Share of the baked background fleet that drives during a pilot ride; the rest stay parked out of play.
        [Range(30, 100)] public int backgroundTrafficPercent = 70;

        [Header("Logging (local; no network transmission)")]
        [Range(1, 90)] public int telemetryHz = 20;
        public bool recordFrameTimes = true;
        public bool showOperatorPanel = true;
    }
}
