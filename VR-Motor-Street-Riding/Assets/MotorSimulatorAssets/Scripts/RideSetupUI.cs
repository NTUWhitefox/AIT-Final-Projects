using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.UI;
using UnityEngine.XR;
using UnityEngine.XR.Interaction.Toolkit.UI;

namespace AIT.Riding
{
    // One menu for both displays. VR uses the SampleScene XRI UI event path.
    [DefaultExecutionOrder(200)]
    public sealed class RideSetupUI : MonoBehaviour
    {
        // World-space text is rasterised at fontSize × this. At 10 a size-28 CJK glyph was
        // 280 px and the menu overflowed the 4096 px dynamic font atlas. At 0.0012 m per
        // unit and ~1.3 m away, 3 still exceeds the headset's pixel density.
        const float VrTextPixelsPerUnit = 3;
        public bool IsOpen { get; private set; }
        public Canvas MenuCanvas { get; private set; }
        public IReadOnlyList<Button> Buttons => buttons;
        readonly List<Button> buttons = new List<Button>();
        RideTestSession session;
        RectTransform panel, pageRoot;
        Font font;
        Text title, status, help;
        Text pilotDebugText, pilotTargetText, picoLive, driveSummary;
        Canvas pilotDebugCanvas, pilotTargetCanvas;
        CanvasGroup contactPulse;
        float nextPilotDebugUpdate;
        GameObject eventSystem;
        public RideControllerUI ControllerUI { get; private set; }
        bool menuWasHeld, anchored, startRequested, startNavigation, pickOrigin;
        enum Page { Home, Settings, Navigation, Pilot, Formal }
        Page page;
        // Study build: stays hidden (no auto-open, no left-X) and only F2 brings it up for
        // on-site handlebar calibration; F2 again returns to the participant panel.
        internal bool Dormant;
        string message = "", profileName;
        float nextStatus, startRequestedAt;

        public void Configure(RideTestSession owner)
        {
            session = owner;
            font = Font.CreateDynamicFontFromOSFont(new[] { "Microsoft JhengHei", "Arial" }, 32);
            var root = new GameObject("Ride in-game menu", typeof(RectTransform), typeof(Canvas),
                typeof(CanvasScaler), typeof(GraphicRaycaster));
            root.layer = 2;
            root.transform.SetParent(session.vehicleRoot, false);
            MenuCanvas = root.GetComponent<Canvas>();
            MenuCanvas.worldCamera = session.headCamera;
            MenuCanvas.sortingOrder = 50;
            var scaler = root.GetComponent<CanvasScaler>();
            if (session.Display.Mode == RideDisplayMode.VR)
            {
                MenuCanvas.renderMode = RenderMode.WorldSpace;
                ((RectTransform)root.transform).sizeDelta = new Vector2(940, 780);
                root.transform.localScale = Vector3.one * .0012f;
                scaler.dynamicPixelsPerUnit = VrTextPixelsPerUnit;
                root.GetComponent<GraphicRaycaster>().enabled = false;
                root.AddComponent<TrackedDeviceGraphicRaycaster>();
                eventSystem = new GameObject("Ride XR menu input", typeof(EventSystem), typeof(XRUIInputModule));
                eventSystem.transform.SetParent(session.trackingOrigin, false);
                eventSystem.GetComponent<XRUIInputModule>().uiCamera = session.headCamera;
                ControllerUI = eventSystem.AddComponent<RideControllerUI>();
                ControllerUI.Configure();
                ControllerUI.Menu = (RectTransform)root.transform;
            }
            else
            {
                MenuCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
                scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
                scaler.referenceResolution = new Vector2(1000, 820);
                scaler.matchWidthOrHeight = 1;
                if (!FindFirstObjectByType<EventSystem>())
                {
                    eventSystem = new GameObject("Ride menu input", typeof(EventSystem), typeof(InputSystemUIInputModule));
                    eventSystem.GetComponent<InputSystemUIInputModule>().AssignDefaultActions();
                }
            }
            panel = Rect("Panel", root.transform, Vector2.zero, new Vector2(940, 780));
            panel.gameObject.AddComponent<Image>().color = new Color(.035f, .05f, .07f, .98f);
            title = Label(panel, "騎行選單", new Vector2(0, 345), new Vector2(860, 60), 38);
            status = Label(panel, "", new Vector2(0, 260), new Vector2(860, 100), 25);
            pageRoot = Rect("Controls", panel, new Vector2(0, -40), new Vector2(900, 470));
            help = Label(panel, "", new Vector2(0, -345), new Vector2(880, 70), 26);
            if (!Dormant) Open();
        }

        public void Open()
        {
            if (!session || !MenuCanvas) return;
            if (session.Running) { session.Pause("Opened ride menu"); return; }
            if (session.districtMap) session.districtMap.Dismiss();
            if (session.StudyUI && session.StudyUI.IsOpen) session.StudyUI.Close();
            session.Display.ReleaseDesktopPointer();
            startRequested = false;
            IsOpen = true;
            page = session.Pilot.Engaged ? Page.Pilot :
                session.Navigation && session.Navigation.Engaged ? Page.Navigation : Page.Home;
            anchored = false;
            MenuCanvas.gameObject.SetActive(true);
            BuildPage(); PositionPanel();
            if (ControllerUI) ControllerUI.SetMenuOpen(true);
        }
        public void Close()
        {
            IsOpen = false; startRequested = false; countdownEnds = -1;
            if (session && session.input.HasPico) session.input.Pico.setupHold = false;
            if (ControllerUI) ControllerUI.SetMenuOpen(false);
            if (MenuCanvas) MenuCanvas.gameObject.SetActive(false);
        }
        public void Reanchor() { if (IsOpen) PositionPanel(); }

        // World-space UI normally depth-tests against the scene, so a parked car, a wall
        // or the scooter itself could hide the menu. Draw it last and ignore depth.
        Material overlayMaterial;
        bool overlayDirty = true;
        void ApplyOverlayMaterial()
        {
            overlayDirty = false;
            if (session.Display.Mode != RideDisplayMode.VR || !MenuCanvas) return;
            if (!overlayMaterial)
            {
                overlayMaterial = new Material(Canvas.GetDefaultCanvasMaterial()) { name = "Ride menu (always on top)" };
                overlayMaterial.SetInt("unity_GUIZTestMode", (int)UnityEngine.Rendering.CompareFunction.Always);
                overlayMaterial.renderQueue = 4000;
            }
            foreach (var graphic in MenuCanvas.GetComponentsInChildren<Graphic>(true))
                if (graphic.material != overlayMaterial) graphic.material = overlayMaterial;
        }

        void PositionPanel()
        {
            if (session.Display.Mode != RideDisplayMode.VR) return;
            var camera = session.headCamera.transform;
            MenuCanvas.transform.SetPositionAndRotation(camera.position + camera.forward * 1.3f, camera.rotation);
            anchored = session.HeadTracked;
        }
        void Update()
        {
            if (Keyboard.current != null && Keyboard.current.f2Key.wasPressedThisFrame)
            {
                if (Dormant) session.OpenMenu(); // the study build never shows this menu
                else Open();
            }
            if (IsOpen && !Dormant && Keyboard.current != null) HandleFormalKeys(Keyboard.current);
            if (session.Display.Mode == RideDisplayMode.VR)
            {
                var left = InputDevices.GetDeviceAtXRNode(XRNode.LeftHand);
                bool menuHeld = left.TryGetFeatureValue(UnityEngine.XR.CommonUsages.primaryButton, out bool pressed) && pressed;
                if (menuHeld && !menuWasHeld && !IsOpen && !Dormant) Open();
                menuWasHeld = menuHeld;
            }
            if (IsOpen)
            {
                if (!anchored && session.HeadTracked) PositionPanel();
                if (Time.unscaledTime >= nextStatus)
                {
                    nextStatus = Time.unscaledTime + .1f;
                    status.text = $"{session.Display.Status} | {session.Settings.inputSource}: {(session.CurrentInput.connected ? "已連接" : "未連接")}\n{session.Status}\n{message}";
                    if (page == Page.Settings && picoLive && session.input.HasPico) picoLive.text = session.input.Pico.Describe();
                    if (page == Page.Settings && driveSummary) driveSummary.text = DriveSummary(session.Settings);
                }
            }
        }
        void LateUpdate()
        {
            if (overlayDirty && IsOpen) ApplyOverlayMaterial();
            UpdateContactPulse();
            UpdatePilotDebug();
            UpdateCountdown();
            // XRI clicks on trigger RELEASE. EventSystem runs before Session.Update;
            // wait until the session has sampled that release before checking throttle.
            if (!startRequested) return;
            if ((session.CurrentInput.throttle > .05f || session.CurrentInput.reverse > .05f) && !session.CurrentInput.stopHeld)
            {
                message = "請完全放開油門／扳機與倒退鍵以開始騎行。";
                if (Time.realtimeSinceStartup - startRequestedAt < 2) return;
                message = "開始已取消；請放開油門與倒退鍵後再選開始。";
                startRequested = false; return;
            }
            startRequested = false; message = "";
            if (startNavigation) session.TryStartNavigation();
            else session.TryStart();
        }

        void BuildPage()
        {
            for (int i = pageRoot.childCount - 1; i >= 0; i--)
            {
                var child = pageRoot.GetChild(i);
                child.gameObject.SetActive(false);
                Release(child.gameObject);
            }
            buttons.Clear();
            overlayDirty = true;
            picoLive = driveSummary = null;
            if (session.input.HasPico) session.input.Pico.setupHold = false;
            title.text = page switch
            {
                Page.Settings => "設定",
                Page.Navigation => session.Navigation.IsFixedRoute ? "固定路線測試" : "導航測試",
                Page.Pilot => FormalRun ? $"正式實驗 · 條件 {formalCondition}" : "實驗試跑",
                Page.Formal => "正式實驗",
                _ => "騎行選單"
            };
            help.text = session.Display.Mode == RideDisplayMode.VR
                ? page == Page.Settings ? "用控制器指向設定，滑動觸控板／搖桿捲動。"
                    : "控制器射線指向按鈕，按扳機選取。左 X 開啟／暫停，右 A 或鍵盤 C 重新置中。"
                : page == Page.Settings ? "滑鼠滾輪可捲動設定。"
                    : session.districtMap && session.districtMap.Available && session.CanUseDistrictMap
                        ? "滑鼠轉頭，C 回正，M 開啟地圖。Esc／P 暫停，F2 開選單。"
                    : "滑鼠轉頭，C 回正。Esc／P 暫停，F2 開選單。";
            if (page != Page.Settings && session.Display.Mode == RideDisplayMode.Desktop &&
                session.Settings.inputSource == RideInputSource.Keyboard)
                help.text += "\nS 輕煞，空白鍵重煞。";
            if (page == Page.Formal || (page == Page.Pilot && FormalRun))
                help.text = "電腦鍵盤：0–5 開始該條件，Enter 繼續／返回，Esc 取消倒數。" +
                    (session.Display.Mode == RideDisplayMode.VR ? "控制器射線指向按鈕，按扳機選取。" : "");
            if (page == Page.Settings) { BuildSettings(); return; }
            if (page == Page.Navigation) { BuildNavigation(); return; }
            if (page == Page.Pilot) { BuildPilot(); return; }
            if (page == Page.Formal) { BuildFormal(); return; }

            var navigation = session.Navigation;
            bool hasNavigation = navigation && navigation.Available && session.districtMap;
            float y = hasNavigation ? 168 : 42;
            HomeButton("Start", "開始自由騎行", () =>
            {
                if (navigation) navigation.Cancel();
                RequestStart();
            });
            if (hasNavigation) HomeButton("NavigationTest", "導航測試", OpenPlanner);
            if (hasNavigation) HomeButton("FormalStudy", "正式實驗", () => ChangePage(Page.Formal));
            if (hasNavigation) HomeButton("ExperimentPilot", "實驗試跑", () => ChangePage(Page.Pilot));
            HomeButton("Settings", "設定", () => ChangePage(Page.Settings));

            void HomeButton(string id, string label, Action action)
            {
                AddButton(id, label, new Vector2(0, y), new Vector2(650, 68), action);
                y -= 84;
            }
        }

        void RequestStart(bool navigation = false)
        {
            startRequested = true;
            startNavigation = navigation;
            startRequestedAt = Time.realtimeSinceStartup;
        }

        void ChangePage(Page value)
        {
            page = value;
            message = "";
            BuildPage();
        }

        void OpenPlanner()
        {
            session.Navigation.OpenPlanner();
            pickOrigin = session.Navigation.Origin < 0;
            ChangePage(Page.Navigation);
        }

        void LeavePlanner()
        {
            session.Navigation.Cancel();
            ChangePage(Page.Home);
        }

        void OpenFixedRoute()
        {
            session.Navigation.OpenFixedRoute();
            ChangePage(Page.Navigation);
        }

        void BuildPilot()
        {
            var pilot = session.Pilot;
            if (!pilot.Engaged)
            {
                Label(pageRoot, $"本趟時間上限  {RideExperimentPilot.TimeLabel(pilot.LimitSeconds)}",
                    new Vector2(0, 175), new Vector2(395, 55), 29);
                AddButton("PilotTimeDown", "−30 秒", new Vector2(-255, 175), new Vector2(134, 52),
                    () => { pilot.AdjustDuration(-1); BuildPage(); }).interactable = pilot.LimitSeconds > 30;
                AddButton("PilotTimeUp", "+30 秒", new Vector2(255, 175), new Vector2(134, 52),
                    () => { pilot.AdjustDuration(1); BuildPage(); });
                if (pilot.CanUseLeadBrake)
                {
                    AddButton("PilotMixed", "混合事件  " + (pilot.MixedEnabled ? "開" : "關"),
                        new Vector2(-167, 101), new Vector2(315, 58), () => { pilot.ToggleMixed(); BuildPage(); });
                }
                AddPilotDebugButton(new Vector2(pilot.CanUseLeadBrake ? 167 : 0, 101), new Vector2(315, 58));
                if (pilot.CanUseLeadBrake)
                {
                    AddButton("PilotBlindSpot", "側後方事件  " + (pilot.BlindSpotEnabled ? "開" : "關"),
                        new Vector2(-167, 33), new Vector2(315, 53), () => { pilot.ToggleBlindSpot(); BuildPage(); });
                }
                AddButton("PilotTimed", "計時自由騎行", new Vector2(0, -35), new Vector2(650, 58), () => PreparePilot(false));
                AddButton("PilotRoute", "計時騎行 · 手機導航", new Vector2(0, -105), new Vector2(650, 58), () => PreparePilot(true));
                AddButton("Back", "返回", new Vector2(0, -180), new Vector2(650, 53), () => ChangePage(Page.Home));
                return;
            }
            if (countdownEnds >= 0) { BuildCountdown(); return; }
            if (pilot.UsesRoute && session.Navigation.Planning)
            {
                BuildPilotRoutes();
                return;
            }
            string prefix = FormalRun ? FormalConditions[formalCondition].label : pilot.UsesRoute ? "導航試跑" : "計時自由騎行";
            Label(pageRoot, $"{prefix} · {RideExperimentPilot.TimeLabel(pilot.ActiveSeconds)} / {RideExperimentPilot.TimeLabel(pilot.LimitSeconds)}",
                new Vector2(0, 143), new Vector2(760, 60), 30);
            if (pilot.Finished)
                Label(pageRoot, pilot.UsesRoute ? NavigationResult(pilot.Result) : pilot.Result,
                    new Vector2(0, 50), new Vector2(760, 83), 31);
            else
                AddButton("Start", pilot.Active ? "繼續試跑" : "開始試跑", new Vector2(0, 49), new Vector2(650, 68),
                    () => StartPilot(false));
            AddButton("PilotEnd", pilot.Finished ? FormalRun ? "返回正式實驗" : "返回試跑選擇" : "結束本趟",
                new Vector2(0, -60), new Vector2(650, 68), LeavePilot);
            if (!pilot.Finished) AddPilotDebugButton(new Vector2(-265, -166), new Vector2(275, 52));
            if (pilot.DebugEnabled)
                Label(pageRoot, DebugStatus(), new Vector2(pilot.Finished ? 0 : 145, -164), new Vector2(525, 110), 21);
        }

        void AddPilotDebugButton(Vector2 position, Vector2 size)
        {
            var pilot = session.Pilot;
            AddButton("PilotDebug", "事件偵錯  " + (pilot.DebugEnabled ? "開" : "關"),
                position, size, () => { pilot.ToggleDebug(); BuildPage(); });
        }

        void UpdatePilotDebug()
        {
            var pilot = session.Pilot;
            bool visible = !IsOpen && session.Running && pilot.DebugEnabled;
            if (!visible)
            {
                if (pilotDebugCanvas && pilotDebugCanvas.enabled) pilotDebugCanvas.enabled = false;
                if (pilotTargetCanvas && pilotTargetCanvas.enabled) pilotTargetCanvas.enabled = false;
                return;
            }

            if (!pilotDebugCanvas) BuildPilotDebug();
            bool hasTarget = pilot.HasTarget;
            if (!pilotDebugCanvas.enabled || Time.unscaledTime >= nextPilotDebugUpdate)
            {
                pilotDebugText.text = DebugStatus();
                pilotDebugText.color = hasTarget ? new Color(1, .79f, .33f) : Color.white;
                nextPilotDebugUpdate = Time.unscaledTime + .1f;
            }
            pilotDebugCanvas.enabled = true;
            pilotTargetCanvas.enabled = hasTarget;
            if (!hasTarget) return;
            var camera = session.headCamera.transform;
            Vector3 position = pilot.TargetPosition;
            pilotTargetCanvas.transform.SetPositionAndRotation(position, camera.rotation);
            pilotTargetCanvas.transform.localScale = Vector3.one * Mathf.Clamp(Vector3.Distance(position, camera.position) * .00054f, .001f, .014f);
            pilotTargetText.text = pilot.BlindSpotEnabled ? $"▼ {pilot.TargetLabel}" : $"▼ {pilot.TargetLabel} #{pilot.Presented}";
        }

        string DebugStatus()
        {
            string contacts = $"人車碰撞 {session.ObstacleContacts}";
            return session.Pilot.HasEvents ? $"{session.Pilot.DebugStatus}\n{contacts}" : contacts;
        }

        void UpdateContactPulse()
        {
            const float duration = .52f;
            float age = Time.unscaledTime - session.LastContactAt;
            if (IsOpen || !session.Running || age >= duration)
            {
                if (contactPulse) contactPulse.gameObject.SetActive(false);
                return;
            }

            if (!contactPulse) BuildContactPulse();
            contactPulse.gameObject.SetActive(true);
            contactPulse.alpha = .92f * (1 - Mathf.SmoothStep(0, 1, age / duration));
        }

        void BuildContactPulse()
        {
            bool vr = session.Display.Mode == RideDisplayMode.VR;
            var size = new Vector2(214, 46);
            var root = Rect("Ride contact feedback", vr ? session.headCamera.transform : null, Vector2.zero, size);
            var canvas = root.gameObject.AddComponent<Canvas>();
            canvas.renderMode = vr ? RenderMode.WorldSpace : RenderMode.ScreenSpaceOverlay;
            canvas.worldCamera = session.headCamera;
            canvas.sortingOrder = 46;
            var scaler = root.gameObject.AddComponent<CanvasScaler>();
            if (vr)
            {
                root.localPosition = new Vector3(0, -.18f, 1.15f);
                root.localScale = Vector3.one * .00115f;
                scaler.dynamicPixelsPerUnit = VrTextPixelsPerUnit;
            }
            else
            {
                scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
                scaler.referenceResolution = new Vector2(1440, 810);
                scaler.matchWidthOrHeight = .5f;
            }
            var line = Rect("Contact badge", root, Vector2.zero, size);
            if (!vr) line.anchorMin = line.anchorMax = new Vector2(.5f, .22f);
            var background = line.gameObject.AddComponent<Image>();
            background.color = new Color(.24f, .075f, .05f, .92f);
            background.raycastTarget = false;
            foreach (int side in new[] { -1, 1 })
            {
                var accent = Rect("Contact accent", line, new Vector2(side * (size.x / 2 - 2), 0), new Vector2(4, size.y));
                var image = accent.gameObject.AddComponent<Image>();
                image.color = new Color(1, .53f, .33f, 1);
                image.raycastTarget = false;
            }
            Label(line, "碰撞", Vector2.zero, size - new Vector2(20, 0), 24);
            contactPulse = root.gameObject.AddComponent<CanvasGroup>();
            contactPulse.interactable = contactPulse.blocksRaycasts = false;
        }

        void BuildPilotDebug()
        {
            bool vr = session.Display.Mode == RideDisplayMode.VR;
            var size = new Vector2(480, 149);
            var root = Rect("Pilot event debug", vr ? session.headCamera.transform : null, Vector2.zero, size);
            pilotDebugCanvas = root.gameObject.AddComponent<Canvas>();
            pilotDebugCanvas.enabled = false;
            pilotDebugCanvas.sortingOrder = 45;
            var scaler = root.gameObject.AddComponent<CanvasScaler>();
            RectTransform panel;
            if (vr)
            {
                pilotDebugCanvas.renderMode = RenderMode.WorldSpace;
                pilotDebugCanvas.worldCamera = session.headCamera;
                root.localPosition = new Vector3(.32f, .31f, 1.35f);
                root.localScale = Vector3.one * .0012f;
                scaler.dynamicPixelsPerUnit = VrTextPixelsPerUnit;
                panel = Rect("Panel", root, Vector2.zero, size);
            }
            else
            {
                pilotDebugCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
                scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
                scaler.referenceResolution = new Vector2(1440, 810);
                scaler.matchWidthOrHeight = .5f;
                panel = Rect("Panel", root, Vector2.zero, size);
                panel.anchorMin = panel.anchorMax = panel.pivot = Vector2.one;
                panel.anchoredPosition = new Vector2(-20, -20);
            }
            var background = panel.gameObject.AddComponent<Image>();
            background.color = new Color(.038f, .055f, .075f, .91f);
            background.raycastTarget = false;
            pilotDebugText = Label(panel, "", Vector2.zero, size - new Vector2(32, 14), 23);
            pilotDebugText.alignment = TextAnchor.MiddleLeft;

            var marker = Rect("Pilot event target", session.vehicleRoot, Vector2.zero, new Vector2(145, 42));
            pilotTargetCanvas = marker.gameObject.AddComponent<Canvas>();
            pilotTargetCanvas.renderMode = RenderMode.WorldSpace;
            pilotTargetCanvas.worldCamera = session.headCamera;
            var labelBackground = marker.gameObject.AddComponent<Image>();
            labelBackground.color = new Color(.11f, .076f, .023f, .94f);
            labelBackground.raycastTarget = false;
            pilotTargetText = Label(marker, "", Vector2.zero, marker.sizeDelta, 23);
            pilotTargetText.color = new Color(1, .79f, .33f);
        }

        void PreparePilot(bool phoneRoute)
        {
            session.Pilot.Prepare(phoneRoute);
            ChangePage(Page.Pilot);
        }

        void LeavePilot()
        {
            bool resetCurb = session.Pilot.CurbMerge != null;
            bool formal = FormalRun;
            countdownEnds = -1;
            session.Pilot.Close("operator_end");
            session.Navigation.Cancel();
            if (resetCurb) session.ResetToStage(session.StageIndex);
            formalCondition = -1;
            session.Pilot.ClearFormal();
            ChangePage(formal ? Page.Formal : Page.Pilot);
        }

        // ---- Formal study: one button per condition (ExperimentDesign.md, 五個條件) ----
        // Each button applies that condition's navigation and haptic switches, prepares a timed
        // mixed-hazard run, then counts down so the rider can put the controller down and take
        // the handlebar before the ride starts by itself.
        const float CountdownSeconds = 10;
        static readonly (string label, bool phone, bool turn, bool alert)[] FormalConditions =
        {
            ("0 教學（全部示範）", true, true, true),
            ("1 自由騎行（基準）", false, false, false),
            ("2 手機導航", true, false, false),
            ("3 導航＋觸覺轉向", true, true, false),
            ("4 自由騎行＋緊急警示", false, false, true),
            ("5 導航＋轉向＋警示", true, true, true),
        };
        int formalSeconds = 300, formalCondition = -1;
        bool countdownNavigation;
        float countdownEnds = -1, nextStartAttempt;
        Text countdownDigits, countdownStatus;
        bool FormalRun => formalCondition >= 0 && session.Pilot.Engaged;

        void BuildFormal()
        {
            Label(pageRoot, $"每趟時間  {RideExperimentPilot.TimeLabel(formalSeconds)}", new Vector2(0, 198), new Vector2(395, 52), 29);
            AddButton("FormalTimeDown", "−30 秒", new Vector2(-255, 198), new Vector2(134, 50),
                () => { formalSeconds = Mathf.Max(30, formalSeconds - 30); BuildPage(); }).interactable = formalSeconds > 30;
            AddButton("FormalTimeUp", "+30 秒", new Vector2(255, 198), new Vector2(134, 50),
                () => { formalSeconds += 30; BuildPage(); });
            for (int i = 0; i < FormalConditions.Length; i++)
            {
                int condition = i;
                var c = FormalConditions[i];
                string detail = $"{(c.phone ? "手機導航" : "無導航")} · 轉向{(c.turn ? "開" : "關")} · 警示{(c.alert ? "開" : "關")}";
                var position = new Vector2(i % 2 == 0 ? -222 : 222, 112 - i / 2 * 98);
                AddButton($"Formal{i}", $"{c.label}\n<size=19>{detail}</size>", position,
                    new Vector2(430, 86), () => LaunchFormal(condition), fontSize: 26);
            }
            AddButton("Back", "返回", new Vector2(0, -192), new Vector2(650, 50), () => ChangePage(Page.Home));
        }

        void LaunchFormal(int condition)
        {
            var c = FormalConditions[condition];
            var pilot = session.Pilot;
            var s = session.Settings;
            s.hapticTurnCues = c.turn;
            s.hapticFrontCues = s.hapticBlindSpotCues = c.alert;
            if (session.Navigation) session.Navigation.Cancel();
            pilot.ConfigureFormal(condition, formalSeconds);
            pilot.Prepare(c.phone);
            if (c.phone && !session.Navigation.CanLaunch)
            {
                pilot.Close("formal_no_route");
                pilot.ClearFormal();
                session.Navigation.Cancel();
                message = "找不到可用的導航起點，請再按一次。";
                BuildPage();
                return;
            }
            formalCondition = condition;
            session.Emit("formal_condition", FormattableString.Invariant(
                $"condition={condition};phone={c.phone};haptic_turn={c.turn};haptic_alert={c.alert};limit_s={formalSeconds}"));
            page = Page.Pilot;
            StartPilot(c.phone);
        }

        // The experimenter drives the formal flow from the PC keyboard (the Unity window must
        // have focus), so the rider never needs a controller: digits 0–5 start that condition
        // from the home or formal page, Enter is the pilot page's main button (start, resume or
        // return), Esc cancels a countdown.
        static readonly Key[] DigitKeys = { Key.Digit0, Key.Digit1, Key.Digit2, Key.Digit3, Key.Digit4, Key.Digit5 };
        static readonly Key[] NumpadKeys = { Key.Numpad0, Key.Numpad1, Key.Numpad2, Key.Numpad3, Key.Numpad4, Key.Numpad5 };

        void HandleFormalKeys(Keyboard keyboard)
        {
            if (countdownEnds >= 0)
            {
                if (keyboard.escapeKey.wasPressedThisFrame)
                {
                    countdownEnds = -1;
                    session.Emit("formal_countdown_cancelled", $"condition={formalCondition};source=keyboard");
                    BuildPage();
                }
                return;
            }
            bool hasNavigation = session.Navigation && session.Navigation.Available && session.districtMap;
            if ((page == Page.Formal || page == Page.Home) && hasNavigation)
            {
                for (int i = 0; i < FormalConditions.Length; i++)
                    if (keyboard[DigitKeys[i]].wasPressedThisFrame || keyboard[NumpadKeys[i]].wasPressedThisFrame)
                    {
                        session.Emit("formal_keyboard", $"condition={i}");
                        LaunchFormal(i);
                        return;
                    }
                return;
            }
            if (page != Page.Pilot || !FormalRun) return;
            if (!keyboard.enterKey.wasPressedThisFrame && !keyboard.numpadEnterKey.wasPressedThisFrame) return;
            var pilot = session.Pilot;
            if (pilot.Finished) { LeavePilot(); return; }
            if (pilot.UsesRoute && session.Navigation.Planning)
            {
                if (session.Navigation.CanLaunch) StartPilot(true);
                else message = "目前找不到可用的首段路線。";
                return;
            }
            StartPilot(false);
        }

        // Formal runs start (and resume) through the countdown; free piloting starts at once.
        void StartPilot(bool navigation)
        {
            if (!FormalRun) { RequestStart(navigation); return; }
            countdownNavigation = navigation;
            countdownEnds = Time.realtimeSinceStartup + CountdownSeconds;
            nextStartAttempt = 0;
            message = "";
            session.Emit("formal_countdown", FormattableString.Invariant($"condition={formalCondition};seconds={CountdownSeconds:F0}"));
            BuildPage();
        }

        void BuildCountdown()
        {
            Label(pageRoot, FormalConditions[formalCondition].label, new Vector2(0, 200), new Vector2(760, 46), 30);
            Label(pageRoot, "請放下控制器，雙手握住把手，放開油門。\n倒數結束後自動開始。", new Vector2(0, 135), new Vector2(800, 84), 27);
            countdownDigits = Label(pageRoot, "", new Vector2(0, 20), new Vector2(400, 150), 120);
            countdownStatus = Label(pageRoot, "", new Vector2(0, -85), new Vector2(800, 56), 23);
            countdownStatus.color = new Color(1, .79f, .33f);
            AddButton("CountdownCancel", "取消", new Vector2(0, -175), new Vector2(400, 56), () =>
            {
                countdownEnds = -1;
                session.Emit("formal_countdown_cancelled", $"condition={formalCondition}");
                BuildPage();
            });
            UpdateCountdown();
        }

        void UpdateCountdown()
        {
            if (countdownEnds < 0) return;
            float now = Time.realtimeSinceStartup, left = countdownEnds - now;
            if (countdownDigits) countdownDigits.text = left > 0 ? Mathf.CeilToInt(left).ToString() : "0";
            if (left > 0 || now < nextStartAttempt) return;
            // Retry twice a second: the rider may still hold the throttle or nearby blocks may
            // still be loading. Session.Status says which; give up after 30 s.
            nextStartAttempt = now + .5f;
            if (countdownNavigation ? session.TryStartNavigation() : session.TryStart()) { countdownEnds = -1; return; }
            if (countdownStatus) countdownStatus.text = "等待中：" + session.Status;
            if (now - countdownEnds > 30)
            {
                countdownEnds = -1;
                message = "無法自動開始：" + session.Status;
                if (IsOpen) BuildPage();
            }
        }

        void BuildPilotRoutes()
        {
            var pilot = session.Pilot;
            var trial = session.Navigation;
            RoutePreview();
            const float right = 264;
            Label(pageRoot, "首段導航", new Vector2(right, 169), new Vector2(314, 44), 29);
            string detail = trial.Selected == null ? "目前找不到可用的首段路線" :
                $"約 {trial.Selected.Length:0} 公尺\n抵達即換下一站\n本趟時間 {RideExperimentPilot.TimeLabel(pilot.LimitSeconds)}";
            Label(pageRoot, detail, new Vector2(right, 59), new Vector2(315, 102), 23);
            AddButton("NavigationStart", "開始試跑", new Vector2(right, -105), new Vector2(300, 58),
                () => StartPilot(true)).interactable = trial.CanLaunch;
            AddButton("Back", "返回", new Vector2(right, -179), new Vector2(300, 50), LeavePilot);
        }

        RectTransform RoutePreview()
        {
            var bounds = session.districtMap.worldBounds;
            float aspect = bounds.width / bounds.height;
            float height = Mathf.Min(426, 542 / aspect);
            var target = Rect("Route preview", pageRoot, new Vector2(-175, 2), new Vector2(height * aspect, height));
            RideNavigationMap.Create(target, session.districtMap, session.Navigation.Selected?.Path).Show(bounds, aspect);
            return target;
        }

        void BuildNavigation()
        {
            var trial = session.Navigation;
            if (trial.IsFixedRoute) { BuildFixedRoute(trial); return; }
            if (!trial.Planning)
            {
                if (trial.CanStart)
                    AddButton("Start", "繼續本趟", new Vector2(0, 122), new Vector2(650, 70), () => RequestStart());
                else Label(pageRoot, NavigationResult(trial.Result), new Vector2(0, 122), new Vector2(780, 86), 31);
                AddButton("NavigationTest", "選擇新路線", new Vector2(0, 16), new Vector2(650, 68), OpenPlanner);
                AddButton("Back", "結束本趟", new Vector2(0, -88), new Vector2(650, 68), LeavePlanner);
                return;
            }

            var map = session.districtMap;
            var target = RoutePreview();
            float width = target.sizeDelta.x;
            float height = target.sizeDelta.y;
            for (int i = 0; i < map.teleportPoints.Length; i++)
            {
                int index = i;
                var point = map.teleportPoints[index].position;
                var offset = new Vector2((Mathf.InverseLerp(map.worldBounds.xMin, map.worldBounds.xMax, point.x) - .5f) * width,
                    (Mathf.InverseLerp(map.worldBounds.yMin, map.worldBounds.yMax, point.z) - .5f) * height);
                var pin = AddButton($"RoutePin{index + 1}", (index + 1).ToString(), offset, new Vector2(31, 29), () =>
                {
                    trial.SelectPoint(index, pickOrigin);
                    if (pickOrigin && trial.Destination < 0) pickOrigin = false;
                    BuildPage();
                }, target, 18, labelPadding: new Vector2(2, 4));
                pin.GetComponent<Image>().color = index == trial.Origin ? new Color32(39, 120, 88, 255)
                    : index == trial.Destination ? new Color32(157, 79, 41, 255) : new Color32(54, 75, 91, 255);
            }

            const float right = 264;
            Label(pageRoot, pickOrigin ? "在地圖上選起點" : "在地圖上選終點", new Vector2(right, 201), new Vector2(324, 40), 25);
            AddButton("SelectOrigin", (pickOrigin ? "● " : "") + "起點 " + PointLabel(trial.Origin),
                new Vector2(right - 76, 147), new Vector2(145, 58), () => { pickOrigin = true; BuildPage(); }, fontSize: 22);
            AddButton("SelectDestination", (!pickOrigin ? "● " : "") + "終點 " + PointLabel(trial.Destination),
                new Vector2(right + 76, 147), new Vector2(145, 58), () => { pickOrigin = false; BuildPage(); }, fontSize: 22);
            AddButton("NavigationMemory", (trial.Mode == RideNavigationMode.PreviewOnly ? "● " : "") + "只看一遍地圖",
                new Vector2(right, 77), new Vector2(300, 52), () => { trial.SetMode(RideNavigationMode.PreviewOnly); BuildPage(); }, fontSize: 24);
            AddButton("NavigationPhone", (trial.Mode == RideNavigationMode.Phone ? "● " : "") + "手機持續導航",
                new Vector2(right, 20), new Vector2(300, 52), () => { trial.SetMode(RideNavigationMode.Phone); BuildPage(); }, fontSize: 24);
            string distance = trial.Selected != null ? $"{trial.Selected.Length:0} m" :
                trial.Origin >= 0 && trial.Destination >= 0
                    ? (trial.Origin == trial.Destination ? "請選不同的起終點" : "找不到可通行路線") : "";
            Label(pageRoot, distance, new Vector2(right, -36), new Vector2(314, 39), 24);
            AddButton("NavigationStart", "開始測試", new Vector2(right, -91), new Vector2(300, 64),
                () => RequestStart(navigation: true)).interactable = trial.CanLaunch;
            AddButton("Back", "返回", new Vector2(right, -176), new Vector2(300, 55), LeavePlanner);
        }

        void BuildFixedRoute(RideNavigationTrial trial)
        {
            if (trial.Planning)
            {
                Label(pageRoot, $"沿車上的手機導航騎到終點。全程約 {trial.Selected.Length / 1000:0.0} 公里。",
                    new Vector2(0, 116), new Vector2(760, 80), 28);
                AddButton("NavigationStart", "開始測試", new Vector2(0, 10), new Vector2(650, 68),
                    () => RequestStart(navigation: true));
            }
            else
            {
                if (trial.CanStart)
                    AddButton("Start", "繼續本趟", new Vector2(0, 122), new Vector2(650, 70), () => RequestStart());
                else Label(pageRoot, NavigationResult(trial.Result), new Vector2(0, 122), new Vector2(780, 86), 31);
                AddButton("FixedRouteRestart", "從起點重跑", new Vector2(0, 16), new Vector2(650, 68), OpenFixedRoute);
            }
            AddButton("Back", trial.Planning ? "返回" : "結束本趟", new Vector2(0, -88), new Vector2(650, 68), LeavePlanner);
        }

        static string PointLabel(int index) => index < 0 ? "未選" : (index + 1).ToString();

        string NavigationResult(string message) => string.IsNullOrEmpty(session.Navigation.ScoreLabel)
            ? message : $"{message}\n{session.Navigation.ScoreLabel}";

        void BuildSettings()
        {
            var frame = Rect("Settings scroll", pageRoot, new Vector2(-30, -17), new Vector2(790, 420));
            var scroll = frame.gameObject.AddComponent<ScrollRect>();
            scroll.horizontal = false;
            scroll.movementType = ScrollRect.MovementType.Clamped;
            scroll.scrollSensitivity = 45;
            var viewport = Rect("Viewport", frame, Vector2.zero, frame.sizeDelta);
            viewport.gameObject.AddComponent<Image>().color = new Color(.055f, .082f, .11f);
            viewport.gameObject.AddComponent<RectMask2D>();
            var content = Rect("Settings sections", viewport, Vector2.zero, new Vector2(770, 0));
            content.anchorMin = content.anchorMax = new Vector2(.5f, 1);
            content.pivot = new Vector2(.5f, 1);
            content.anchoredPosition = Vector2.zero;
            scroll.viewport = viewport;
            scroll.content = content;

            float y = -23;
            void Section(string name)
            {
                var heading = Label(content, name, new Vector2(0, y), new Vector2(724, 45), 30);
                heading.alignment = TextAnchor.MiddleLeft;
                heading.color = new Color32(150, 205, 229, 255);
                y -= 49;
            }
            void Switch(string id, Func<string> value, Action apply)
            {
                Button button = null;
                button = AddButton(id, value(), new Vector2(0, y), new Vector2(724, 55), () =>
                {
                    apply();
                    button.GetComponentInChildren<Text>().text = value();
                    session.Emit("settings", id);
                }, content);
                y -= 63;
            }
            Action Adjust(string id, Func<string> value, Action<float> adjust)
            {
                var label = Label(content, value(), new Vector2(0, y), new Vector2(500, 52), 27);
                void Refresh() => label.text = value();
                void Apply(float direction) { adjust(direction); Refresh(); session.Emit("settings", id); }
                AddButton(id + "Minus", "−", new Vector2(-307, y), new Vector2(100, 54), () => Apply(-1), content);
                AddButton(id + "Plus", "+", new Vector2(307, y), new Vector2(100, 54), () => Apply(1), content);
                y -= 63;
                return Refresh;
            }
            void Pair(string leftId, Func<string> leftValue, Action leftApply, string rightId, Func<string> rightValue, Action rightApply)
            {
                Button left = null, right = null;
                void Apply(Action apply, string id)
                {
                    apply();
                    left.GetComponentInChildren<Text>().text = leftValue();
                    right.GetComponentInChildren<Text>().text = rightValue();
                    session.Emit("settings", id);
                }
                left = AddButton(leftId, leftValue(), new Vector2(-183, y), new Vector2(358, 55), () => Apply(leftApply, leftId), content, 23);
                right = AddButton(rightId, rightValue(), new Vector2(183, y), new Vector2(358, 55), () => Apply(rightApply, rightId), content, 23);
                y -= 63;
            }

            var settings = session.Settings;
            var trial = session.Navigation;
            if (trial)
            {
                Section("導航");
                Switch("FreeRidePhone", () => "自由騎行顯示手機地圖  " + OnOff(trial.PhoneInFreeRide),
                    () => settings.phoneInFreeRide = !settings.phoneInFreeRide);
                Switch("HeadingUp", () => "車頭朝上（旋轉地圖）  " + OnOff(trial.HeadingUp),
                    () => settings.navigationHeadingUp = !settings.navigationHeadingUp);
                Switch("NavigationMount", () => "手機架  " + (trial.PhoneSide == RidePhoneSide.Left ? "左側" : "右側"),
                    () => settings.navigationPhoneSide = trial.PhoneSide == RidePhoneSide.Left ? RidePhoneSide.Right : RidePhoneSide.Left);
            }
            if (session.Hazards && session.Hazards.Available)
            {
                Section("前方障礙測試");
                Switch("HazardEvents", () => "突發事件（自由／固定路線）  " + OnOff(settings.hazardEventsEnabled),
                    () => settings.hazardEventsEnabled = !settings.hazardEventsEnabled);
                Adjust("HazardLead", () => $"事件開始時的目標接近時間　{settings.hazardLeadSeconds:0.0} 秒",
                    d => settings.hazardLeadSeconds = Mathf.Clamp(Mathf.Round(settings.hazardLeadSeconds * 10 + d) / 10, .6f, 2));
            }
            // The mixed scheduler lives on the session, not on the fixed-route hazard module, so this
            // row shows in every scene.
            Section("混合事件");
            Adjust("MixedDensity", () => $"混合事件密度　每 5 分鐘 {settings.mixedEventsPerFiveMinutes} 次",
                d => settings.mixedEventsPerFiveMinutes = Mathf.Clamp(settings.mixedEventsPerFiveMinutes + (int)Mathf.Sign(d), 3, 20));
            Adjust("BackgroundTraffic", () => $"背景車流　{settings.backgroundTrafficPercent}%",
                d => settings.backgroundTrafficPercent = Mathf.Clamp(settings.backgroundTrafficPercent + 10 * (int)Mathf.Sign(d), 30, 100));
            Section("輸入與視角");
            Switch("Input", () => "輸入  " + settings.inputSource, () =>
            {
                int next = ((int)settings.inputSource + 1) % 4;
                settings.inputSource = (RideInputSource)(session.Display.Mode == RideDisplayMode.Desktop && next == 0 ? 1 : next);
            });
            Adjust("EyeHeight", () => $"眼睛高度　{settings.seatedEyePosition.y:0.00} m", d => ChangeEye(1, d));
            Adjust("EyeForward", () => $"眼睛前後　{settings.seatedEyePosition.z:0.00} m", d => ChangeEye(2, d));
            Adjust("EyeSide", () => $"眼睛左右　{settings.seatedEyePosition.x:0.00} m", d => ChangeEye(0, d));
            Switch("Recenter", () => "以目前坐姿置中", () => { session.Calibrate(); PositionPanel(); });

            // Hardware mapping. The port stays open while this page is shown so
            // readings can be checked before switching the input to External.
            var pico = session.input.Pico;
            pico.setupHold = true;
            Section("外接把手（Pico）");
            picoLive = Label(content, pico.Describe(), new Vector2(0, y - 8), new Vector2(724, 70), 21);
            y -= 86;
            Adjust("PicoPort", () => $"序列埠　COM{settings.externalComPort}",
                d => settings.externalComPort = Mathf.Clamp(settings.externalComPort + (int)d, 1, 64));
            Pair("ThrottleReleased", () => $"記錄油門放開 {settings.throttleVoltsReleased:0.000} V",
                () => settings.throttleVoltsReleased = CaptureVolts(true, settings.throttleVoltsFull),
                "ThrottleFull", () => $"記錄油門全開 {settings.throttleVoltsFull:0.000} V",
                () => settings.throttleVoltsFull = CaptureVolts(true, settings.throttleVoltsReleased));
            Adjust("ThrottleDeadband", () => $"油門起始死區　{settings.throttleDeadbandVolts:0.000} V",
                d => settings.throttleDeadbandVolts = Mathf.Clamp(Mathf.Round(settings.throttleDeadbandVolts * 200 + d) / 200, 0, .2f));
            Pair("BrakeReleased", () => $"記錄煞車放開 {settings.brakeVoltsReleased:0.000} V",
                () => settings.brakeVoltsReleased = CaptureVolts(false, settings.brakeVoltsFull),
                "BrakeFull", () => $"記錄煞車全握 {settings.brakeVoltsFull:0.000} V",
                () => settings.brakeVoltsFull = CaptureVolts(false, settings.brakeVoltsReleased));
            Adjust("BrakeDeadband", () => $"煞車起始死區　{settings.brakeDeadbandVolts:0.000} V",
                d => settings.brakeDeadbandVolts = Mathf.Clamp(Mathf.Round(settings.brakeDeadbandVolts * 200 + d) / 200, 0, .2f));
            Switch("SteeringCentre", () => $"以目前把手位置為中心（{settings.steeringCentreDegrees:0.0}°）", () =>
            {
                if (!pico.TryGetSmoothed(out _, out _, out float degrees)) throw new InvalidOperationException("尚未收到 Pico 轉向資料。");
                settings.steeringCentreDegrees = Mathf.Round(degrees * 10) / 10;
            });
            Adjust("SteeringGain", () => $"轉向係數（車輪角／把手角）×{settings.steeringGain:0.00}",
                d => settings.steeringGain = Mathf.Clamp(Mathf.Round(settings.steeringGain * 20 + d) / 20, .25f, 3));
            Switch("SteeringInvert", () => "轉向方向  " + (settings.steeringInverted ? "反向" : "正常"),
                () => settings.steeringInverted = !settings.steeringInverted);
            Adjust("SteeringDeadband", () => $"轉向中心死區　{settings.steeringDeadbandDegrees:0.0}°",
                d => settings.steeringDeadbandDegrees = Mathf.Clamp(settings.steeringDeadbandDegrees + d * .5f, 0, 10));

            // Study toggles decide which cues the ride may send; tests always send.
            var haptics = session.Haptics;
            Section("觸覺提示（Pico）");
            Switch("HapticTurn", () => "導航左右轉提示  " + OnOff(settings.hapticTurnCues),
                () => settings.hapticTurnCues = !settings.hapticTurnCues);
            Switch("HapticFront", () => "前方障礙警示  " + OnOff(settings.hapticFrontCues),
                () => settings.hapticFrontCues = !settings.hapticFrontCues);
            Switch("HapticBlindSpot", () => "左右後方來車警示  " + OnOff(settings.hapticBlindSpotCues),
                () => settings.hapticBlindSpotCues = !settings.hapticBlindSpotCues);
            Adjust("HapticFrontTtc", () => $"前方警示 TTC 門檻　{settings.hapticFrontTtcSeconds:0.0} 秒",
                d => settings.hapticFrontTtcSeconds = Mathf.Clamp(Mathf.Round(settings.hapticFrontTtcSeconds * 10 + d) / 10, .8f, 4));
            Adjust("HapticTurnMetres", () => $"轉向提示距離路口　{settings.hapticTurnCueMetres:0} m",
                d => settings.hapticTurnCueMetres = Mathf.Clamp(settings.hapticTurnCueMetres + d * 5, 5, 150));
            Adjust("HapticZoneBehind", () => $"後方區域 向後　{settings.hapticBlindSpotBehindMetres:0.0} m",
                d => settings.hapticBlindSpotBehindMetres = Mathf.Clamp(settings.hapticBlindSpotBehindMetres + d * .5f, 1, 20));
            Adjust("HapticZoneAhead", () => $"後方區域 向前延伸　{settings.hapticBlindSpotAheadMetres:0.0} m",
                d => settings.hapticBlindSpotAheadMetres = Mathf.Clamp(settings.hapticBlindSpotAheadMetres + d * .5f, 0, 4));
            Adjust("HapticZoneInner", () => $"後方區域 側向內緣　{settings.hapticBlindSpotInnerMetres:0.0} m",
                d => settings.hapticBlindSpotInnerMetres = Mathf.Clamp(Mathf.Round(settings.hapticBlindSpotInnerMetres * 10 + d) / 10, 0,
                    settings.hapticBlindSpotOuterMetres - .2f));
            Adjust("HapticZoneOuter", () => $"後方區域 側向外緣　{settings.hapticBlindSpotOuterMetres:0.0} m",
                d => settings.hapticBlindSpotOuterMetres = Mathf.Clamp(Mathf.Round(settings.hapticBlindSpotOuterMetres * 10 + d * 2) / 10,
                    Mathf.Max(1, settings.hapticBlindSpotInnerMetres + .2f), 6));
            void TestCue(RideHapticCue cue, string label)
                => message = $"測試{label}：{haptics.Cue(cue, "menu_test", force: true)}";
            Pair("HapticTestLeft", () => "測試 左轉", () => TestCue(RideHapticCue.TurnLeft, "左轉"),
                "HapticTestRight", () => "測試 右轉", () => TestCue(RideHapticCue.TurnRight, "右轉"));
            Pair("HapticTestBlindLeft", () => "測試 左後方", () => TestCue(RideHapticCue.BlindSpotLeft, "左後方"),
                "HapticTestBlindRight", () => "測試 右後方", () => TestCue(RideHapticCue.BlindSpotRight, "右後方"));
            Pair("HapticTestFront", () => "測試 前方障礙", () => TestCue(RideHapticCue.FrontObstacle, "前方障礙"),
                "HapticStop", () => "全部停止", () => { haptics.StopAll("menu"); message = "已送出停止"; });

            Section("舒適");
            string[] comfort = { "車身傾斜，視角水平", "車身與視角皆直立", "車身傾斜，視角小幅傾斜" };
            Switch("Comfort", () => comfort[(int)settings.comfortMode], session.CycleComfort);
            Switch("Vignette", () => "騎乘時縮小周邊視野  " + OnOff(settings.vignetteEnabled), () => settings.vignetteEnabled = !settings.vignetteEnabled);
            Switch("Mirrors", () => "後照鏡反射  " + OnOff(settings.mirrorsEnabled), () => settings.mirrorsEnabled = !settings.mirrorsEnabled);
            Section("操控與速度");
            Adjust("SpeedLimit", () => $"騎行速度上限　{settings.maximumSpeedKph:0.#} km/h",
                d => settings.maximumSpeedKph = Mathf.Clamp(settings.maximumSpeedKph + d * 5, 1, 120));
            Adjust("LaunchAcceleration", () => $"全油門起步加速　{settings.acceleration:0.0} m/s²",
                d => settings.acceleration = Mathf.Clamp(Mathf.Round(settings.acceleration * 10 + d) / 10, .1f, 10));
            Adjust("FullTorqueSpeed", () => $"定扭力至　{settings.fullTorqueSpeedKph:0} km/h",
                d => settings.fullTorqueSpeedKph = Mathf.Clamp(settings.fullTorqueSpeedKph + d, 1, 120));
            Adjust("BrakeDecel", () => $"全煞減速　{settings.brakingDeceleration:0.00} m/s²",
                d => settings.brakingDeceleration = Mathf.Clamp(settings.brakingDeceleration + d * .25f, .25f, 15));
            Adjust("Coasting", () => $"滾動與引擎阻力　{settings.coastingDeceleration:0.00} m/s²",
                d => settings.coastingDeceleration = Mathf.Clamp(Mathf.Round(settings.coastingDeceleration * 20 + d) / 20, 0, 5));
            Adjust("AirDrag", () => $"風阻係數　{settings.quadraticDrag * 1000:0.0}×10⁻³ /m",
                d => settings.quadraticDrag = Mathf.Clamp(Mathf.Round(settings.quadraticDrag * 2000 + d) / 2000, 0, 1));
            Adjust("LateralLimit", () => $"轉彎側向加速度上限　{settings.maximumLateralAcceleration:0.00} m/s²",
                d => settings.maximumLateralAcceleration = Mathf.Clamp(settings.maximumLateralAcceleration + d * .25f, .5f, 8));
            driveSummary = Label(content, DriveSummary(settings), new Vector2(0, y), new Vector2(724, 52), 21);
            y -= 60;
            var refreshSteering = Adjust("SteeringLock", () => $"低速最大轉角　{settings.lowSpeedSteeringDegrees:0.#}°",
                d => settings.lowSpeedSteeringDegrees = Mathf.Clamp(settings.lowSpeedSteeringDegrees + d * 2, 1, 45));
            var refreshYaw = Adjust("LowYaw", () => $"低速轉向上限　{settings.lowSpeedYawDegreesPerSecond:0.#}°/s",
                d => settings.lowSpeedYawDegreesPerSecond = Mathf.Clamp(settings.lowSpeedYawDegreesPerSecond + d * 5, 1, 180));
            var refreshReverse = Adjust("ReverseSpeed", () => $"倒退速度上限　{settings.maximumReverseSpeedKph:0.#} km/h",
                d => settings.maximumReverseSpeedKph = Mathf.Clamp(settings.maximumReverseSpeedKph + d * .5f, .5f, 6));
            Switch("ManeuverDefaults", () => "套用低速操控預設", () =>
            {
                settings.lowSpeedSteeringDegrees = 38; settings.lowSpeedYawDegreesPerSecond = 75;
                settings.steeringTransitionSpeedKph = 25; settings.maximumReverseSpeedKph = 3;
                refreshSteering();
                refreshYaw();
                refreshReverse();
            });
            Section("整套設定");
            BuildProfileControls(content, y);
            y -= 126;
            content.sizeDelta = new Vector2(content.sizeDelta.x, -y + 10);
            foreach (RectTransform row in content)
            {
                var position = row.anchoredPosition;
                row.anchorMin = row.anchorMax = new Vector2(.5f, 1);
                row.anchoredPosition = position;
            }
            scroll.verticalNormalizedPosition = 1;
            void Scroll(float amount)
            {
                scroll.StopMovement();
                scroll.verticalNormalizedPosition = Mathf.Clamp01(scroll.verticalNormalizedPosition + amount /
                    Mathf.Max(1, content.rect.height - viewport.rect.height));
            }
            AddButton("Back", "返回", new Vector2(359, 222), new Vector2(125, 44), () => ChangePage(Page.Home), fontSize: 22);
            AddButton("ScrollUp", "↑", new Vector2(407, 165), new Vector2(55, 75), () => Scroll(210));
            AddButton("ScrollDown", "↓", new Vector2(407, -182), new Vector2(55, 75), () => Scroll(-210));
        }

        static string OnOff(bool enabled) => enabled ? "開" : "關";

        float CaptureVolts(bool throttle, float otherEnd)
        {
            var pico = session.input.Pico;
            if (!pico.TryGetSmoothed(out float throttleVolts, out float brakeVolts, out _))
                throw new InvalidOperationException("尚未收到 Pico 資料，請確認序列埠。");
            float volts = Mathf.Round((throttle ? throttleVolts : brakeVolts) * 1000) / 1000;
            if (Mathf.Abs(volts - otherEnd) < .02f)
                throw new InvalidOperationException("放開與全開（全握）的讀值至少要差 0.02 V。");
            message = $"已記錄 {(throttle ? "油門" : "煞車")} {volts:0.000} V";
            return volts;
        }

        // Full-throttle and full-brake figures from the same model the ride and event predictions use.
        static string DriveSummary(RideTestSettings s)
        {
            const float dt = 1f / 90;
            float cap = s.maximumSpeedKph / 3.6f, speed = 0, t = 0, to30 = float.NaN, toCap = float.NaN;
            while (t < 60 && float.IsNaN(toCap))
            {
                speed = PlanarScooterModel.ForwardSpeed(speed, 1, s, s.maximumSpeedKph, dt);
                t += dt;
                if (float.IsNaN(to30) && speed >= 30 / 3.6f) to30 = t;
                if (speed >= cap * .97f) toCap = t;
            }
            float brakeFrom = Mathf.Min(30, s.maximumSpeedKph) / 3.6f, distance = 0;
            for (speed = brakeFrom; speed > 0;)
            {
                speed = PlanarScooterModel.BrakeSpeed(speed, 1, s, dt);
                distance += speed * dt;
            }
            string a30 = float.IsNaN(to30) ? "未達 30 km/h" : $"0→30 km/h {to30:0.0} s";
            string aCap = float.IsNaN(toCap) ? "60 s 內未達上限" : $"達上限 {toCap:0.0} s";
            return $"全油門 {a30}，{aCap}\n{brakeFrom * 3.6f:0} km/h 全煞停止距離 {distance:0.0} m（不含反應時間）";
        }

        void BuildProfileControls(RectTransform content, float y)
        {
            var names = RideSettingsProfiles.Names();
            int selected = Mathf.Max(0, Array.IndexOf(names, profileName));
            profileName = names.Length > 0 ? names[selected] : null;
            var name = Label(content, profileName ?? "尚無設定檔", new Vector2(0, y), new Vector2(496, 52), 26);
            void Select(int direction)
            {
                selected = (selected + direction + names.Length) % names.Length;
                profileName = name.text = names[selected];
            }
            AddButton("PreviousProfile", "〈", new Vector2(-307, y), new Vector2(100, 52), () => Select(-1), content).interactable = names.Length > 1;
            AddButton("NextProfile", "〉", new Vector2(307, y), new Vector2(100, 52), () => Select(1), content).interactable = names.Length > 1;
            y -= 63;
            AddButton("LoadProfile", "載入", new Vector2(-246, y), new Vector2(232, 52), () =>
            {
                var loaded = RideSettingsProfiles.Load(profileName);
                try { session.ApplySettings(loaded); session.Calibrate(); PositionPanel(); }
                finally { Release(loaded); }
                message = "已載入 " + profileName;
                Refresh();
            }, content).interactable = profileName != null;
            AddButton("SaveProfile", "儲存", new Vector2(0, y), new Vector2(232, 52), () =>
            {
                RideSettingsProfiles.Save(profileName, session.Settings);
                message = "已儲存 " + profileName;
            }, content).interactable = profileName != null;
            AddButton("NewProfile", "另存新設定檔", new Vector2(246, y), new Vector2(232, 52), () =>
            {
                int index = 1;
                string fresh;
                do { fresh = "profile_" + (index++).ToString("000"); } while (Array.IndexOf(names, fresh) >= 0);
                RideSettingsProfiles.Save(fresh, session.Settings);
                profileName = fresh;
                message = "已儲存 " + profileName;
                Refresh();
            }, content, 24);

            void Refresh()
            {
                BuildPage();
                pageRoot.GetComponentInChildren<ScrollRect>().verticalNormalizedPosition = 0;
            }
        }

        void ChangeEye(int axis, float direction)
        {
            var changed = Instantiate(session.Settings);
            try
            {
                var eye = changed.seatedEyePosition;
                eye[axis] += .02f * direction;
                changed.seatedEyePosition = eye;
                session.ApplySettings(changed);
                session.Calibrate();
                PositionPanel();
            }
            finally { Release(changed); }
        }


        Button AddButton(string id, string title, Vector2 position, Vector2 size, Action action,
            Transform parent = null, int fontSize = 28, Vector2? labelPadding = null)
        {
            var rect = Rect(id, parent ? parent : pageRoot, position, size);
            rect.gameObject.AddComponent<Image>().color = new Color(.14f, .21f, .29f);
            var button = rect.gameObject.AddComponent<Button>();
            button.navigation = new Navigation { mode = Navigation.Mode.None };
            button.onClick.AddListener(() => { startRequested = false; try { action(); } catch (Exception e) { message = e.Message; Debug.LogWarning(e.Message); } });
            Label(rect, title, Vector2.zero, size - (labelPadding ?? new Vector2(12, 4)), fontSize);
            buttons.Add(button); return button;
        }
        Text Label(Transform parent, string value, Vector2 position, Vector2 size, int fontSize)
        {
            var text = Rect("Label", parent, position, size).gameObject.AddComponent<Text>();
            text.font = font; text.fontSize = fontSize; text.text = value; text.color = Color.white;
            text.alignment = TextAnchor.MiddleCenter; text.raycastTarget = false;
            return text;
        }
        static RectTransform Rect(string name, Transform parent, Vector2 position, Vector2 size)
        {
            var rect = new GameObject(name, typeof(RectTransform)).GetComponent<RectTransform>();
            rect.gameObject.layer = 2; rect.SetParent(parent, false); rect.sizeDelta = size; rect.anchoredPosition = position;
            return rect;
        }
        static void Release(UnityEngine.Object value)
        { if (Application.isPlaying) Destroy(value); else DestroyImmediate(value); }
        void OnDestroy()
        {
            if (MenuCanvas) Release(MenuCanvas.gameObject);
            if (pilotDebugCanvas) Release(pilotDebugCanvas.gameObject);
            if (pilotTargetCanvas) Release(pilotTargetCanvas.gameObject);
            if (contactPulse) Release(contactPulse.gameObject);
            if (eventSystem) Release(eventSystem);
            if (font) Release(font);
        }
    }
}
