using UnityEngine;

namespace AIT.Riding
{
    // Fixed-step, intentionally stable, no balancing or countersteering model.
    // Visual lean never feeds back into trajectory or tracked head pose.
    public sealed class PlanarScooterModel
    {
        internal const float StudyLightBrake = .32f;
        internal const float StudyReactionSeconds = .70f;
        public Vector3 position;
        public float yaw, speed, steeringDegrees, yawRate, lateralAcceleration, acceleration;

        internal Vector3 Forward => Quaternion.Euler(0, yaw, 0) * Vector3.forward;

        internal Vector3 ProjectTravel(float distance)
        {
            var forward = Forward;
            // Keep the rider's current steering briefly. The phone route cannot predict their choice.
            float curved = Mathf.Min(distance, 2.5f);
            float radians = Mathf.Clamp(yawRate / Mathf.Max(2, speed) * curved, -.40f, .40f);
            var first = Quaternion.Euler(0, radians * Mathf.Rad2Deg * .5f, 0) * forward;
            var continued = Quaternion.Euler(0, radians * Mathf.Rad2Deg, 0) * forward;
            return position + first * curved + continued * (distance - curved);
        }

        internal Vector3 ProjectHazardTravel(float distance, Vector3 approach)
        {
            if (Vector3.Dot(Forward, approach) < .95f || Mathf.Abs(yawRate) > .60f) return ProjectTravel(distance);
            // Preserve the current lane position and steering through the near part of the approach.
            float near = Mathf.Min(distance, Mathf.Clamp(speed * .30f, 1, 2.5f));
            return ProjectTravel(near) + approach * (distance - near);
        }

        public void Reset(Vector3 p, float heading)
        {
            position = p; yaw = heading;
            speed = steeringDegrees = yawRate = lateralAcceleration = acceleration = 0;
        }

        static float Drag(float speed, RideTestSettings settings)
            => settings.coastingDeceleration + settings.quadraticDrag * speed * speed;

        internal static float BrakeSpeed(float speed, float input, RideTestSettings settings, float dt)
            => Mathf.MoveTowards(speed, 0, (Mathf.Clamp01(input) * settings.brakingDeceleration + Drag(speed, settings)) * dt);

        internal static string StudyBrakeParameters(RideTestSettings s) => System.FormattableString.Invariant(
            $"reaction_assumed_s={StudyReactionSeconds:F2};light_brake_command={StudyLightBrake:F2};full_brake_command=1.00;full_brake_mps2={s.brakingDeceleration:F3};coast_mps2={s.coastingDeceleration:F3};quadratic_drag={s.quadraticDrag:F5}");

        internal const float GovernorSeconds = .8f;
        internal const float DirectSteeringRate = 240;

        // Low-speed lock is independent of the global maximum driving speed.
        static float SteeringSpeedFraction(float speed, RideTestSettings s)
            => Mathf.SmoothStep(0, 1, Mathf.Abs(speed) / Mathf.Max(.1f, s.steeringTransitionSpeedKph / 3.6f));

        internal static float MaxSteerDegrees(float speed, RideTestSettings s)
            => Mathf.Lerp(s.lowSpeedSteeringDegrees, s.highSpeedSteeringDegrees, SteeringSpeedFraction(speed, s));

        // Throttle is a drive-force request. Below fullTorqueSpeedKph the drive is
        // torque-limited (constant acceleration); above it, power-limited, so the
        // available acceleration falls as 1/speed. The speed cap acts like a
        // scooter speed limiter: it trims drive so speed settles on the cap
        // instead of being clamped, and closing the throttle coasts down through
        // rolling resistance and v² air drag.
        internal static float DriveAcceleration(float speed, float throttle, RideTestSettings settings, float capKph)
        {
            float torqueLimitSpeed = Mathf.Max(.1f, settings.fullTorqueSpeedKph / 3.6f);
            float available = settings.acceleration * Mathf.Min(1, torqueLimitSpeed / Mathf.Max(speed, .01f));
            float cap = Mathf.Min(settings.maximumSpeedKph, capKph) / 3.6f;
            float governor = Mathf.Max(0, Drag(speed, settings) + (cap - speed) / GovernorSeconds);
            return Mathf.Min(Mathf.Clamp01(throttle) * available, governor);
        }

        internal static float ForwardSpeed(float speed, float throttle, RideTestSettings settings, float capKph, float dt)
            => Mathf.Max(0, speed + (DriveAcceleration(speed, throttle, settings, capKph) - Drag(speed, settings)) * dt);

        // Deceleration once reverse is released: a scooter pushed backwards with the feet
        // rolls out over ~0.5 s instead of stopping dead (the brake lever still stops at once).
        internal const float ReverseRollOut = 1.2f;

        public void Step(RideInputFrame input, RideTestSettings s, float capKph, float dt)
        {
            if (dt <= 0) return;
            float previousSpeed = speed;
            float reverse = Mathf.Clamp01(input.reverse);
            // Braking always reduces the magnitude; it never selects reverse.
            if (input.brake > .02f)
                speed = BrakeSpeed(speed, input.brake, s, dt);
            else if (reverse > .02f)
            {
                // Direction changes pass through a stationary step.
                if (speed > 0) speed = Mathf.MoveTowards(speed, 0, s.brakingDeceleration * dt);
                else speed = Mathf.MoveTowards(speed, -reverse * s.maximumReverseSpeedKph / 3.6f, s.reverseAcceleration * dt);
            }
            else if (speed < 0)
                speed = Mathf.MoveTowards(speed, 0, ReverseRollOut * dt); // rolls out after a push or reverse release
            else
                speed = ForwardSpeed(speed, input.throttle, s, capKph, dt);
            acceleration = (speed - previousSpeed) / dt;
            float magnitude = Mathf.Abs(speed);
            float fraction = SteeringSpeedFraction(speed, s);
            float maxSteer = MaxSteerDegrees(speed, s);
            // A physical handlebar is already a position; only a light filter, not the stick/key slew.
            float steerRate = input.directSteering ? Mathf.Max(s.steeringRateDegreesPerSecond, DirectSteeringRate) : s.steeringRateDegreesPerSecond;
            steeringDegrees = Mathf.MoveTowards(steeringDegrees,
                Mathf.Clamp(input.steering, -1, 1) * maxSteer, steerRate * dt);
            float requestedRate = speed * Mathf.Tan(steeringDegrees * Mathf.Deg2Rad) / Mathf.Max(0.5f, s.wheelbase);
            float rateLimit = Mathf.Min(Mathf.Lerp(s.lowSpeedYawDegreesPerSecond, s.maximumYawDegreesPerSecond, fraction) * Mathf.Deg2Rad,
                s.maximumLateralAcceleration / Mathf.Max(magnitude, 0.1f));
            yawRate = Mathf.Clamp(requestedRate, -rateLimit, rateLimit);
            lateralAcceleration = speed * yawRate;
            // Midpoint integration reduces direction bias on sustained turns.
            float midYaw = yaw + yawRate * Mathf.Rad2Deg * dt * 0.5f;
            position += Quaternion.Euler(0, midYaw, 0) * Vector3.forward * speed * dt;
            yaw = Mathf.Repeat(yaw + yawRate * Mathf.Rad2Deg * dt, 360);
        }

        public void Stop()
        {
            speed = yawRate = lateralAcceleration = acceleration = 0;
        }
    }
}
