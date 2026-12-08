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
        public bool IsOpen { get; private set; }
        public Canvas MenuCanvas { get; private set; }
        public IReadOnlyList<Button> Buttons => buttons;
        readonly List<Button> buttons = new List<Button>();
        RideTestSession session;
        RectTransform panel, pageRoot;
        Font font;
        Text title, status, help;
        GameObject eventSystem;
        public RideControllerUI ControllerUI { get; private set; }
        bool menuWasHeld, anchored, startRequested, startNavigation, pickOrigin;
        enum Page { Home, Settings, Navigation }
        Page page;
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
                scaler.dynamicPixelsPerUnit = 10;
                root.GetComponent<GraphicRaycaster>().enabled = false;
                root.AddComponent<TrackedDeviceGraphicRaycaster>();
                eventSystem = new GameObject("Ride XR menu input", typeof(EventSystem), typeof(XRUIInputModule));
                eventSystem.transform.SetParent(session.trackingOrigin, false);
                eventSystem.GetComponent<XRUIInputModule>().uiCamera = session.headCamera;
                ControllerUI = eventSystem.AddComponent<RideControllerUI>();
                ControllerUI.Configure();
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
            Open();
        }

        public void Open()
        {
            if (!session || !MenuCanvas) return;
            if (session.Running) { session.Pause("Opened ride menu"); return; }
            if (session.districtMap) session.districtMap.Dismiss();
            session.Display.ReleaseDesktopPointer();
            startRequested = false;
            IsOpen = true;
            page = session.Navigation && session.Navigation.Engaged ? Page.Navigation : Page.Home;
            anchored = false;
            MenuCanvas.gameObject.SetActive(true);
            BuildPage(); PositionPanel();
            if (ControllerUI) ControllerUI.SetMenuOpen(true);
        }
        public void Close()
        {
            IsOpen = false; startRequested = false;
            if (ControllerUI) ControllerUI.SetMenuOpen(false);
            if (MenuCanvas) MenuCanvas.gameObject.SetActive(false);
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
            if (Keyboard.current != null && Keyboard.current.f2Key.wasPressedThisFrame) Open();
            if (session.Display.Mode == RideDisplayMode.VR)
            {
                var left = InputDevices.GetDeviceAtXRNode(XRNode.LeftHand);
                bool menuHeld = left.TryGetFeatureValue(UnityEngine.XR.CommonUsages.primaryButton, out bool pressed) && pressed;
                if (menuHeld && !menuWasHeld && !IsOpen) Open();
                menuWasHeld = menuHeld;
            }
            if (IsOpen)
            {
                if (!anchored && session.HeadTracked) PositionPanel();
                if (Time.unscaledTime >= nextStatus)
                {
                    nextStatus = Time.unscaledTime + .1f;
                    status.text = $"{session.Display.Status} | {session.Settings.inputSource}: {(session.CurrentInput.connected ? "已連接" : "未連接")}\n{session.Status}\n{message}";
                }
            }
        }
        void LateUpdate()
        {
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
            title.text = page switch
            {
                Page.Settings => "設定",
                Page.Navigation => session.Navigation.IsFixedRoute ? "固定路線測試" : "導航測試",
                _ => "騎行選單"
            };
            help.text = session.Display.Mode == RideDisplayMode.VR
                ? page == Page.Settings ? "用控制器指向設定，滑動觸控板／搖桿捲動。"
                    : "控制器射線指向按鈕，按扳機選取。左 X 開啟／暫停。"
                : page == Page.Settings ? "滑鼠滾輪可捲動設定。"
                    : session.districtMap && session.districtMap.Available ? "滑鼠轉頭，C 回正，M 開啟地圖。Esc／P 暫停，F2 開選單。"
                    : "滑鼠轉頭，C 回正。Esc／P 暫停，F2 開選單。";
            if (page == Page.Settings) { BuildSettings(); return; }
            if (page == Page.Navigation) { BuildNavigation(); return; }

            var navigation = session.Navigation;
            bool fixedRoute = navigation && navigation.FixedRouteAvailable;
            AddButton("Start", "開始自由騎行", new Vector2(0, fixedRoute ? 146 : 130), new Vector2(650, 74), () =>
            {
                if (navigation) navigation.Cancel();
                RequestStart();
            });
            if (navigation && navigation.Available)
                AddButton("NavigationTest", "導航測試", new Vector2(0, fixedRoute ? 52 : 23), new Vector2(650, 68), OpenPlanner);
            if (fixedRoute)
                AddButton("FixedRouteTest", "固定路線測試", new Vector2(0, -40), new Vector2(650, 68), OpenFixedRoute);
            AddButton("Settings", "設定", new Vector2(0, fixedRoute ? -132 : -81), new Vector2(650, 68), () => ChangePage(Page.Settings));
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

        void BuildNavigation()
        {
            var trial = session.Navigation;
            if (trial.IsFixedRoute) { BuildFixedRoute(trial); return; }
            if (!trial.Planning)
            {
                if (trial.CanStart)
                    AddButton("Start", "繼續本趟", new Vector2(0, 122), new Vector2(650, 70), () => RequestStart());
                else Label(pageRoot, trial.Result, new Vector2(0, 122), new Vector2(780, 74), 34);
                AddButton("NavigationTest", "選擇新路線", new Vector2(0, 16), new Vector2(650, 68), OpenPlanner);
                AddButton("Back", "結束本趟", new Vector2(0, -88), new Vector2(650, 68), LeavePlanner);
                return;
            }

            var map = session.districtMap;
            float aspect = map.worldBounds.width / map.worldBounds.height;
            float height = Mathf.Min(426, 542 / aspect);
            float width = height * aspect;
            var target = Rect("Route preview", pageRoot, new Vector2(-175, 2), new Vector2(width, height));
            RideNavigationMap.Create(target, map, trial.Selected?.Path).Show(map.worldBounds, aspect);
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
                else Label(pageRoot, trial.Result, new Vector2(0, 122), new Vector2(780, 74), 34);
                AddButton("FixedRouteRestart", "從起點重跑", new Vector2(0, 16), new Vector2(650, 68), OpenFixedRoute);
            }
            AddButton("Back", trial.Planning ? "返回" : "結束本趟", new Vector2(0, -88), new Vector2(650, 68), LeavePlanner);
        }

        static string PointLabel(int index) => index < 0 ? "未選" : (index + 1).ToString();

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
            Section("舒適");
            string[] comfort = { "車身傾斜，視角水平", "車身與視角皆直立", "車身傾斜，視角小幅傾斜" };
            Switch("Comfort", () => comfort[(int)settings.comfortMode], session.CycleComfort);
            Switch("Vignette", () => "騎乘時縮小周邊視野  " + OnOff(settings.vignetteEnabled), () => settings.vignetteEnabled = !settings.vignetteEnabled);
            Switch("Mirrors", () => "後照鏡反射  " + OnOff(settings.mirrorsEnabled), () => settings.mirrorsEnabled = !settings.mirrorsEnabled);
            Section("操控與速度");
            Adjust("SpeedLimit", () => $"騎行速度上限　{settings.maximumSpeedKph:0.#} km/h",
                d => settings.maximumSpeedKph = Mathf.Clamp(settings.maximumSpeedKph + d * 5, 1, 120));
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
            if (eventSystem) Release(eventSystem);
            if (font) Release(font);
        }
    }
}
