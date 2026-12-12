using System;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.XR;
using CommonUsages = UnityEngine.XR.CommonUsages;

namespace AIT.Riding
{
    [DefaultExecutionOrder(-50)]
    public sealed class RideTestSession : MonoBehaviour
    {
        internal const float VehicleCollisionRadius = .3f;
        internal const float ContactLookAhead = .03f;
        public RideTestSettings settingsTemplate;
        public RideInput input;
        public RideTestCourse course;
        public Transform vehicleRoot, vehicleVisual, riderLean, trackingOrigin;
        public Camera headCamera;
        public RideTelemetry telemetry;
        public RideWorldStreamer worldStreamer;
        public CityRoadNetwork roadNetwork;
        public RideDistrictMap districtMap;
        public RideTestSettings Settings { get; private set; }
        public RideDisplay Display { get; private set; }
        public RideSetupUI SetupUI { get; private set; }
        public RideStudyUI StudyUI { get; private set; }
        public bool MenuOpen => (SetupUI && SetupUI.IsOpen) || (StudyUI && StudyUI.IsOpen);
        // The panel a pause or the rider's menu button brings up: the participant panel in the
        // study build, otherwise the developer menu.
        public void OpenMenu() { if (StudyUI) StudyUI.Open(); else if (SetupUI) SetupUI.Open(); }
        // Handlebar vibration cues (Pico PAT patterns); see RideHaptics.Cue.
        public RideHaptics Haptics { get; private set; }
        internal RideHapticTriggers Triggers { get; private set; }
        internal int VehicleContacts { get; private set; }
        public RideNavigationTrial Navigation { get; private set; }
        public RideHazardEvents Hazards { get; private set; }
        internal RideExperimentPilot Pilot { get; private set; }
        public bool CanUseDistrictMap => !Pilot.Engaged && (!Navigation || !Navigation.Engaged);
        public bool Inspecting => GetComponent<RidePresentation>().Inspecting;
        public float StageSpeedCapKph => Settings.maximumSpeedKph;
        public PlanarScooterModel Model { get; } = new PlanarScooterModel();
        public RideInputFrame CurrentInput { get; private set; }
        public bool Running { get; private set; }
        public bool Calibrated { get; private set; }
        public int StageIndex { get; private set; }
        public string Status { get; private set; } = "Open the ride menu to start";
        public float LateralOffset { get; private set; }
        public float CourseProgress { get; private set; }
        public float BodyLean { get; private set; }
        public float CameraLean { get; private set; }
        public bool HeadTracked { get; private set; }
        internal int ObstacleContacts { get; private set; }
        internal float LastContactAt { get; private set; } = float.NegativeInfinity;
        public string StageName => course.stages[StageIndex].name;
        public event Action<string, string> SessionEvent;
        public Vector3 CalibrationOffset => trackingOrigin.localPosition;
        public Quaternion CalibrationRotation => trackingOrigin.localRotation;
        Vector3 previousPosition;
        float previousYaw, inputSampleTime, oldFixedStep;
        bool throttleReleased, focus = true, waitingForWorld, autoCentred, rightAWasHeld;
        int loggedPushes;
        float headSettledFor;
        // A Player starts with the runtime's raw tracking origin (SteamVR play-area
        // centre), so the head can sit metres off the seat or inside a parked car.
        // Centre on the seat automatically once the headset pose has settled.
        const float AutoCentreDelay = .75f;
        readonly RideContacts contacts = new();
        RideInputSource previousSource;

        void Awake()
        {
            Pilot = new RideExperimentPilot(this);
            Settings = Instantiate(settingsTemplate); // runtime controls never dirty the shared asset
            input.settings = Settings;
            Display = gameObject.AddComponent<RideDisplay>();
            Display.Configure(this, RideLaunchRequest.Mode);
            SetupUI = gameObject.AddComponent<RideSetupUI>();
            SetupUI.Dormant = RideLaunchRequest.Study;
            Haptics = gameObject.AddComponent<RideHaptics>();
            Haptics.Configure(this);
            Triggers = gameObject.AddComponent<RideHapticTriggers>();
            Triggers.Configure(this);
            if (districtMap && districtMap.mapTexture && Display.Mode == RideDisplayMode.Desktop) districtMap.Configure(this);
            Navigation = GetComponent<RideNavigationTrial>();
            if (Navigation) Navigation.Configure(this);
            Hazards = GetComponent<RideHazardEvents>();
            if (Hazards) Hazards.Configure(this);
            SetupUI.Configure(this);
            if (RideLaunchRequest.Study) { StudyUI = gameObject.AddComponent<RideStudyUI>(); StudyUI.Configure(this); }
            previousSource = Settings.inputSource;
            oldFixedStep = Time.fixedDeltaTime;
            Time.fixedDeltaTime = 1f / 90;
            ResetToStage(0);
        }

        void Update()
        {
            input.SignedSpeed = Model.speed;
            CurrentInput = input.ReadInput();
            if(waitingForWorld&&worldStreamer&&worldStreamer.ReadyToStart(Model.position))
            {waitingForWorld=false;Status="附近街區已就緒；請放開油門與倒退鍵，再選開始。";}
            inputSampleTime = CurrentInput.sampleTime;
            var hmd = InputDevices.GetDeviceAtXRNode(XRNode.Head);
            HeadTracked = hmd.isValid && hmd.TryGetFeatureValue(CommonUsages.isTracked, out bool tracked) && tracked;
            bool presenceOk = !hmd.TryGetFeatureValue(CommonUsages.userPresence, out bool present) || present;
            if (Display.Mode == RideDisplayMode.VR) UpdateRecentre(presenceOk);
            int pushes = input.HasPico ? input.Pico.Pushes : 0;
            if (pushes != loggedPushes)
            {
                loggedPushes = pushes;
                Emit("pico_push", FormattableString.Invariant($"count={pushes};speed_mps={Model.speed:F2}"));
            }
            if (Settings.inputSource != previousSource)
            {
                Pause("Input source changed");
                throttleReleased = false;
                previousSource = Settings.inputSource;
                Calibrated = false;
                Emit("input_source", Settings.inputSource.ToString());
            }
            if (CurrentInput.connected && CurrentInput.throttle < 0.05f && CurrentInput.reverse < .05f) throttleReleased = true;
            if (Running && (!CurrentInput.connected || (Display.Mode == RideDisplayMode.Desktop && !focus)))
                Pause("Input disconnected or desktop application lost focus");
            if (Running && Display.Mode == RideDisplayMode.VR && (!HeadTracked || !presenceOk))
                Pause("Headset tracking lost or headset removed");
            if (CurrentInput.stopHeld) Pause("Emergency stop");
            else if (CurrentInput.pausePressed && !(districtMap && districtMap.IsOpen))
            {
                if (Running) Pause("Rider paused");
                else if (Display.Mode == RideDisplayMode.VR) OpenMenu();
                else TryStart();
            }
            course.Measure(StageIndex, Model.position, out float offset, out float progress);
            LateralOffset = offset; CourseProgress = progress;
            if (Running && !course.stages[StageIndex].freeRoam && Mathf.Abs(offset) > course.stages[StageIndex].halfWidth + 4)
                Pause("Left the test corridor; pause and reset");
            var stage = course.stages[StageIndex];
            if (Running && stage.stopAtEnd && stage.centreline.Length > 1)
            {
                Vector3 end = stage.centreline[stage.centreline.Length - 1];
                Vector3 tangent = (end - stage.centreline[stage.centreline.Length - 2]).normalized;
                if (Vector3.Dot(Model.position - end, tangent) >= -2) Pause("Section completed");
            }
            if (Running && (worldStreamer ? !worldStreamer.Contains(Model.position) :
                Mathf.Abs(Model.position.x) > 500 || Mathf.Abs(Model.position.z) > 500))
                Pause("Test area boundary");
        }

        void FixedUpdate()
        {
            previousPosition = Model.position; previousYaw = Model.yaw;
            if (!Running) return;
            // The external handlebar rides through dropouts itself (holds the last
            // reading, releases throttle); a stale sample must not pause the ride.
            bool staleSample = Settings.inputSource != RideInputSource.External &&
                Time.realtimeSinceStartup - inputSampleTime > Settings.inputTimeoutSeconds;
            if (staleSample || inputSampleTime > Time.realtimeSinceStartup + 0.05f)
            { Pause("Input sample timed out"); return; }
            Vector3 before = Model.position;
            float previousSpeed = Model.speed;
            Model.Step(CurrentInput, Settings, StageSpeedCapKph, Time.fixedDeltaTime);
            if(worldStreamer&&!worldStreamer.TravelReady(before,Model.position))
            {
                Model.position=before;Model.yaw=previousYaw;
                Pause("前方街區尚未準備好；請等待後再選開始。");
                Emit("streaming_wait","Movement held at the last ready position");return;
            }
            float travelled = ResolveContacts(before, previousSpeed, Time.fixedDeltaTime);
            Pilot.Step(Time.fixedDeltaTime, travelled);
        }

        float ResolveContacts(Vector3 before, float previousSpeed, float dt)
        {
            Vector3 proposed = Model.position;
            Vector3 movement = proposed - before;
            bool atWall = roadNetwork && !roadNetwork.IsDrivable(proposed, VehicleCollisionRadius);
            var alongRoad = atWall ? roadNetwork.StopAtBarrier(before, proposed, VehicleCollisionRadius) : proposed;
            Model.position = contacts.StopAtObstacle(before, alongRoad, out var obstacle);
            float travelled = Vector3.Distance(before, Model.position);
            if (obstacle) RegisterContact(obstacle);
            if (atWall && !obstacle) contacts.TouchWall(roadNetwork, Model.position, movement);
            if (atWall || obstacle)
            {
                if (movement.sqrMagnitude > .00000001f) Model.speed *= Mathf.Clamp01(travelled / movement.magnitude);
                Model.acceleration = (Model.speed - previousSpeed) / dt;
                Model.lateralAcceleration = Model.speed * Model.yawRate;
            }
            if (roadNetwork)
            {
                Model.position = contacts.MoveAwayFromWall(roadNetwork, Model.position, dt);
                if (!atWall) contacts.ReleaseWall(roadNetwork, Model.position, dt);
                float yaw = Model.yaw;
                Model.position = contacts.WallAssist(roadNetwork, Model.position, ref yaw, CurrentInput, Model.speed, dt, out bool assistStarted);
                Model.yaw = yaw;
                if (assistStarted)
                    Emit("wall_assist", FormattableString.Invariant(
                        $"x={Model.position.x:F2};z={Model.position.z:F2};yaw_deg={Model.yaw:F1};speed_mps={Model.speed:F2};active_s={Pilot.ActiveSeconds:F3}"));
            }
            contacts.ReleaseSeparated(Model.position, dt);
            return travelled;
        }

        internal void RegisterContact(Collider obstacle)
        {
            if (!obstacle) return;
            var hazard = obstacle.GetComponentInParent<RideHazardActor>();
            var vehicle = obstacle.GetComponentInParent<CityTrafficVehicle>();
            var parked = obstacle.GetComponentInParent<RideParkedVehicle>();
            bool isVehicle = vehicle || parked || hazard && hazard.body is BoxCollider;
            bool isPedestrian = hazard && hazard.body is CapsuleCollider || obstacle.GetComponentInParent<DistrictPedestrianFlow>() ||
                obstacle.GetComponentInParent<CityPedestrian>();
            if ((!isVehicle && !isPedestrian) || !contacts.Begin(obstacle)) return;
            ObstacleContacts++;
            if (isVehicle) VehicleContacts++;
            LastContactAt = Time.unscaledTime;
            string actor = vehicle ? vehicle.name : parked ? parked.name : hazard ? hazard.name : obstacle.name;
            Component owner = hazard ? hazard : vehicle ? vehicle : parked ? parked : obstacle;
            Emit("contact", FormattableString.Invariant($"count={ObstacleContacts};kind={(isVehicle ? "vehicle" : "pedestrian")};actor={actor};speed_mps={Mathf.Abs(Model.speed):F2};active_s={Pilot.ActiveSeconds:F3}") + ContactDetail(obstacle, owner, parked));
            if (Hazards) Hazards.NotifyContact(hazard);
            Pilot.CornerContact(hazard);
            Pilot.Contact(vehicle);
        }

        // Context for the collision log: where, how fast relative to the other road user, from
        // which side, what the rider was doing, whether a scheduled event caused it, and how
        // long before it each warning last reached the rider.
        string ContactDetail(Collider obstacle, Component owner, RideParkedVehicle parked)
        {
            var forward = Model.Forward;
            var right = CityRoadNetwork.Right(forward);
            var point = obstacle.bounds.ClosestPoint(Model.position);
            var offset = point - Model.position;
            offset.y = 0;
            float bearing = offset.sqrMagnitude > .0001f ? Vector3.SignedAngle(forward, offset, Vector3.up) : 0;
            string side = Mathf.Abs(bearing) <= 45 ? "front" : Mathf.Abs(bearing) >= 135 ? "rear" : bearing > 0 ? "right" : "left";
            var otherVelocity = Triggers ? Triggers.VelocityOf(owner) : Vector2.zero;
            var riderVelocity = new Vector2(forward.x, forward.z) * Model.speed;
            var direction = new Vector2(offset.x, offset.z);
            float closing = direction.sqrMagnitude > .0001f ? Vector2.Dot(riderVelocity - otherVelocity, direction.normalized) : (riderVelocity - otherVelocity).magnitude;
            string scheduled = parked && parked.name.Contains("study pass-by") ? "practice_pass_by" : Pilot.EventOf(owner);
            string Since(RideHapticCue cue) { float s = Haptics ? Haptics.SecondsSince(cue) : float.PositiveInfinity; return float.IsInfinity(s) ? "na" : s.ToString("F2", System.Globalization.CultureInfo.InvariantCulture); }
            float blind = Mathf.Min(Haptics ? Haptics.SecondsSince(RideHapticCue.BlindSpotLeft) : float.PositiveInfinity, Haptics ? Haptics.SecondsSince(RideHapticCue.BlindSpotRight) : float.PositiveInfinity);
            var input = CurrentInput;
            return FormattableString.Invariant(
                $";condition={(Pilot.Engaged ? Pilot.Condition : -1)};x={Model.position.x:F2};z={Model.position.z:F2};yaw_deg={Model.yaw:F1};rider_mps={Model.speed:F2};other_mps={otherVelocity.magnitude:F2};closing_mps={closing:F2};bearing_deg={bearing:F0};side={side};steering={input.steering:F2};throttle={input.throttle:F2};brake={input.brake:F2};scheduled_event={scheduled};since_front_cue_s={Since(RideHapticCue.FrontObstacle)};since_rear_cue_s={(float.IsInfinity(blind) ? "na" : blind.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))}");
        }

        internal static float FixedRenderFraction =>
            Mathf.Clamp01((float)((Time.timeAsDouble - Time.fixedTimeAsDouble) / Time.fixedDeltaTime));

        void LateUpdate()
        {
            float t = Running ? FixedRenderFraction : 1;
            vehicleRoot.SetPositionAndRotation(Vector3.Lerp(previousPosition, Model.position, t),
                Quaternion.Euler(0, Mathf.LerpAngle(previousYaw, Model.yaw, t), 0));
            float requestedLean = -Mathf.Atan2(Model.lateralAcceleration, 9.81f) * Mathf.Rad2Deg;
            float targetBody = Settings.comfortMode == RideComfortMode.UprightVehicle ? 0 :
                Mathf.Clamp(requestedLean, -Settings.maximumBodyLeanDegrees, Settings.maximumBodyLeanDegrees);
            BodyLean = Mathf.Lerp(BodyLean, targetBody, 1 - Mathf.Exp(-6 * Time.deltaTime));
            CameraLean = Settings.comfortMode == RideComfortMode.ReducedCameraLean ?
                Mathf.Clamp(BodyLean * Settings.cameraLeanGain, -Settings.maximumCameraLeanDegrees,
                    Settings.maximumCameraLeanDegrees) : 0;
            vehicleVisual.localRotation = Quaternion.Euler(0, 0, BodyLean);
            // Roll about the calibrated eye, avoiding a sideways orbit of the head.
            Vector3 pivot = Settings.seatedEyePosition;
            riderLean.localRotation = Quaternion.Euler(0, 0, CameraLean);
            riderLean.localPosition = pivot - riderLean.localRotation * pivot;
        }

        public bool TryStart() => TryStart(false);
        internal bool TryStartNavigation() => TryStart(true);

        bool TryStart(bool launchNavigation)
        {
            if (Running) return true;
            if (!Pilot.AllowsStart(launchNavigation)) return RejectStart("請從目前的實驗試跑頁開始，或返回騎行選單。");
            if (districtMap && districtMap.IsOpen) return false;
            if (launchNavigation ? !Navigation || !Navigation.CanLaunch : Navigation && !Navigation.CanStart)
                return RejectStart("請在導航測試頁選擇起點、終點，再按開始");
            if (Inspecting) return RejectStart("Leave exterior inspection before riding");
            if (!Display.Ready) return RejectStart(Display.Status);
            if(worldStreamer&&!worldStreamer.ReadyToStart(Model.position))
            {waitingForWorld=true;worldStreamer.RetryFailed();return RejectStart(worldStreamer.PreparationStatus);}
            if (Display.Mode == RideDisplayMode.Desktop && !focus) return RejectStart("Click the Game view to give desktop input focus");
            if (!CurrentInput.connected) return RejectStart("Selected input is not connected: " + Settings.inputSource);
            if (CurrentInput.stopHeld) return RejectStart("Release the STOP button (left Grip / L1)");
            if (Time.realtimeSinceStartup - inputSampleTime > Settings.inputTimeoutSeconds || inputSampleTime > Time.realtimeSinceStartup + 0.05f)
                return RejectStart("Waiting for a fresh input sample");
            if (!throttleReleased || CurrentInput.throttle > 0.05f || CurrentInput.reverse > .05f)
                return RejectStart("Release the throttle and reverse control before starting");
            if (Display.Mode == RideDisplayMode.VR && !HeadTracked)
                return RejectStart("Waiting for headset tracking");
            if (!Calibrated && !Calibrate()) return RejectStart(Status);
            if (launchNavigation && !NavigationOriginClear(Navigation.Selected.Path[0]))
                return RejectStart("起點目前有障礙物，請稍後再試");
            if (launchNavigation) Navigation.BeginSelected();
            if (districtMap) districtMap.Dismiss();
            SetupUI.Close();
            if (StudyUI) StudyUI.Close();
            Running = true; Status = "Riding";
            Pilot.Started();
            if (Navigation) Navigation.RideStarted();
            Emit("start", StageName);
            return true;
        }

        internal bool NavigationOriginClear(Vector3 origin)
            => !Physics.CheckSphere(origin + Vector3.up * .65f, .4f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);

        bool RejectStart(string reason)
        {
            Status = reason;
            Emit("start_rejected", reason);
            return false;
        }

        public void Pause(string reason)
        {
            bool wasRunning = Running;
            Running = false; Model.Stop();
            previousPosition = Model.position; previousYaw = Model.yaw;
            throttleReleased = false;
            Status = reason;
            if (wasRunning)
            {
                Pilot.Interrupted();
                Emit("pause", reason);
                OpenMenu();
            }
        }

        internal bool RelocateForMap(Vector3 point, float yaw)
        {
            if (Running || !CanUseDistrictMap || worldStreamer || !course.stages[StageIndex].freeRoam || !roadNetwork.IsDrivable(point, .65f))
                return false;
            if (Physics.CheckSphere(point + Vector3.up * .65f, .4f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore))
                return false;
            ResetVehicleAt(point, yaw);
            Display.ResetDesktopView(useProfileAngles: false);
            Status = "已傳送並停車。滑鼠轉頭，F2 開啟騎行選單。";
            Emit("map_teleport", $"{point:F2}, {yaw:F1}°");
            return true;
        }

        public void ResetToStage(int index)
        {
            if (Running || course.stages == null || course.stages.Length == 0) return;
            Pilot.Close("stage_reset");
            ObstacleContacts = VehicleContacts = 0;
            if (Navigation) Navigation.Cancel();
            StageIndex = Mathf.Clamp(index, 0, course.stages.Length - 1);
            var stage = course.stages[StageIndex];
            ResetVehicleAt(stage.spawnPosition, stage.spawnYaw);
            Status = $"{stage.name}: paused; calibrate if needed, then start";
            waitingForWorld=worldStreamer&&!worldStreamer.ReadyToStart(Model.position);
            Emit("stage_reset", stage.name);
        }

        internal void RelocateForNavigation(Vector3 point, float yaw)
        {
            GetComponent<RidePresentation>().StopInspection();
            ResetVehicleAt(point, yaw);
            if (Display.Mode == RideDisplayMode.Desktop) Display.ResetDesktopView();
            Status = "導航測試起點";
        }

        void ResetVehicleAt(Vector3 point, float yaw)
        {
            Model.Reset(point, yaw);
            contacts.Reset();
            LastContactAt = float.NegativeInfinity;
            previousPosition = Model.position; previousYaw = Model.yaw;
            BodyLean = CameraLean = 0;
            vehicleRoot.SetPositionAndRotation(Model.position, Quaternion.Euler(0, Model.yaw, 0));
            throttleReleased = false;
        }

        // Auto-centre once after the headset starts tracking; afterwards the right
        // controller A button or the keyboard C key re-centres while paused.
        void UpdateRecentre(bool presenceOk)
        {
            headSettledFor = HeadTracked && presenceOk && Display.Ready ? headSettledFor + Time.unscaledDeltaTime : 0;
            bool keyboardRecentre = Keyboard.current != null && Keyboard.current.cKey.wasPressedThisFrame;
            // Read the right A button directly: with the Pico handlebar the controllers are
            // not the ride input, but the operator may still hold one.
            var right = InputDevices.GetDeviceAtXRNode(XRNode.RightHand);
            bool rightA = right.TryGetFeatureValue(CommonUsages.primaryButton, out bool a) && a;
            bool controllerRecentre = rightA && !rightAWasHeld;
            rightAWasHeld = rightA;
            bool wanted = (!autoCentred && headSettledFor >= AutoCentreDelay) ||
                controllerRecentre || keyboardRecentre;
            if (!wanted || Running || Inspecting) return;
            autoCentred = true; // one automatic attempt; manual requests always go through
            if (Calibrate()) SetupUI.Reanchor();
        }

        public bool Calibrate()
        {
            if (Running) return false;
            if (Inspecting) { Status = "Leave exterior inspection before calibrating"; return false; }
            if (!Display.Ready) { Status = Display.Status; return false; }
            if (Display.Mode == RideDisplayMode.VR && !HeadTracked)
            { Status = "Cannot calibrate without headset tracking"; return false; }
            riderLean.localRotation = Quaternion.identity; riderLean.localPosition = Vector3.zero;
            BodyLean = CameraLean = 0; vehicleVisual.localRotation = Quaternion.identity;
            if (Display.Mode == RideDisplayMode.Desktop) Display.ResetDesktopView();
            else
            {
                trackingOrigin.localRotation = Quaternion.Euler(0, -headCamera.transform.localEulerAngles.y, 0);
                trackingOrigin.localPosition = Settings.seatedEyePosition -
                    trackingOrigin.localRotation * headCamera.transform.localPosition;
            }
            Calibrated = true;
            Status = "Seated view calibrated; release throttle, then start";
            Emit("calibrate", $"{trackingOrigin.localPosition} / {trackingOrigin.localEulerAngles}");
            return true;
        }

        public void ApplySettings(RideTestSettings settings)
        {
            if (Running) throw new InvalidOperationException("Pause before changing settings.");
            RideSettingsProfiles.Validate(settings);
            if (settings.recordFrameTimes != Settings.recordFrameTimes)
                throw new InvalidOperationException("Change frame-file recording before Play; it cannot be toggled mid-session.");
            GetComponent<RidePresentation>().StopInspection();
            bool recenter = Settings.seatedEyePosition != settings.seatedEyePosition || Settings.inputSource != settings.inputSource;
            JsonUtility.FromJsonOverwrite(JsonUtility.ToJson(settings), Settings);
            if (Display.Mode == RideDisplayMode.Desktop)
            {
                if (Settings.inputSource == RideInputSource.ViveControllers) Settings.inputSource = RideInputSource.Keyboard;
                Display.ResetDesktopView();
            }
            if (recenter) Calibrated = false;
            Status = recenter ? "Settings loaded; view will center on start" : "Settings applied";
            Emit("settings", "Applied settings from in-game menu");
            if (Pilot?.Active == true) Pilot.LogRiderDynamics();
        }

        public void CycleComfort()
        {
            if (Running) return;
            Settings.comfortMode = (RideComfortMode)(((int)Settings.comfortMode + 1) % 3);
            Emit("comfort", Settings.comfortMode.ToString());
        }

        public void Emit(string name, string detail) => SessionEvent?.Invoke(name, detail);
        void OnApplicationFocus(bool hasFocus)
        {
            focus = hasFocus;
            if (!hasFocus && Settings && Display && Display.Mode == RideDisplayMode.Desktop) Pause("Desktop application lost focus");
        }
        void OnApplicationPause(bool paused) { if (paused && Settings) Pause("Application suspended"); }
        void OnDestroy()
        {
            Time.fixedDeltaTime = oldFixedStep;
            if (Settings) Destroy(Settings);
        }
    }
}
