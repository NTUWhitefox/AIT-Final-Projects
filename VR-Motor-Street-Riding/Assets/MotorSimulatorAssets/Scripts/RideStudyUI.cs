using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Rendering.Universal;
using UnityEngine.UI;

namespace AIT.Riding
{
    // Participant flow of the formal study, run by the on-site helper from the PC keyboard
    // only (the Unity window must have focus): Esc opens the panel (pausing the ride) and
    // closes it again (3 s countdown, then the ride resumes), ↑↓ pick a row, ←→ adjust a
    // value, Enter confirms. Inside 設定, Esc goes back one page. The rider never needs a
    // controller, and the helper never sees the developer menu.
    //   Welcome    → participant number, start the practice ride, 設定.
    //   Practice   → one open-ended rolling-navigation ride with all haptics on and no mixed
    //                events. Eight stages, each with a small task the ride can detect
    //                (✓ on the panel and on a one-line strip at the bottom of the view);
    //                the helper advances with 下一關 after the rider confirms. Comfort and
    //                camera rows sit on the same panel: adjust, close, ask, repeat.
    //   Conditions → conditions 1–5 with the count of completed runs; Enter starts a 10 s
    //                countdown, the run ends by itself at the time limit and comes back here.
    //   設定        → one short page per topic (handlebar, navigation, haptics, view, drive,
    //                traffic, profiles). The "study" profile is loaded at start-up and is
    //                where 儲存 writes, so on-site calibration survives a restart.
    public sealed class RideStudyUI : MonoBehaviour
    {
        enum Page { Welcome, Practice, Conditions, Run, Finished, Settings, SetHandlebar, SetNavigation, SetHaptics, SetHapticTest, SetView, SetDrive, SetTraffic, SetProfile }
        const float VrTextPixelsPerUnit = 3;
        const int FormalCountdown = 10, PracticeCountdown = 5, ResumeCountdown = 3;
        const float FastKph = 15, ReverseMetres = 2, ForcedFallbackSeconds = 20;
        const string AutoProfile = "study";
        static readonly (string label, bool phone, bool turn, bool alert)[] Conditions =
        {
            ("1 自由騎行（基準）", false, false, false),
            ("2 手機導航", true, false, false),
            ("3 手機導航＋轉向震動", true, true, false),
            ("4 自由騎行＋緊急警示", false, false, true),
            ("5 手機導航＋轉向＋警示", true, true, true),
        };
        static readonly string[] ConditionKeys = { "free", "phone", "phone_turn", "free_alert", "phone_turn_alert" };
        static readonly (string name, string task, string hud)[] Stages =
        {
            ("油門", "輕催油門，把速度催到 15 km/h。", "催到 15 km/h"),
            ("煞車", "騎到 15 km/h 以上，再用煞車把車停下來。", "從 15 km/h 煞停"),
            ("倒退", "按住倒退鍵，往後退 2 公尺。", "倒退 2 m"),
            ("手機導航", "照手機畫面的指示騎，完成一個轉彎。", "照手機完成一個轉彎"),
            ("轉向震動", "轉彎前把手會震：左轉左邊震、右轉右邊震。完成一次有震動的轉彎。", "震動後完成轉彎"),
            ("前方警示", "在車流裡正常騎。快撞上前面的車時，把手會震動提醒。", "正常騎，留意前車"),
            ("側後警示", "正常騎一段，記得用後照鏡看後方。有車從側後方貼近時，那一側的把手會震動提醒。", "正常騎，留意後照鏡"),
            ("試乘完成", "試乘結束，可以先休息一下。", "試乘完成"),
        };
        static readonly string[] ComfortNames = { "車身傾斜，畫面保持水平", "車身和畫面都不傾斜", "車身傾斜，畫面跟著小幅傾斜" };
        static readonly string[] InputNames = { "VR 控制器", "遊戲手把", "鍵盤", "外接把手（Pico）" };

        sealed class Row
        {
            public Func<string> text;
            public Action<int> adjust;
            public Action activate;
            public int lines = 1;
            public bool live;
            public string tag;                 // names the value a diagram should highlight
            public Action<RectTransform> draw; // diagram row: drawn instead of text
            public float height;
            public RectTransform rect;
            public Text view;
            public Image back;
            public bool Selectable => adjust != null || activate != null;
        }

        RideTestSession session;
        Font font;
        Canvas canvas;
        RectTransform panel, listRoot;
        Text title, status, hint, countdownDigits, countdownStatus;
        Material overlayMaterial;
        bool overlayDirty = true;
        readonly List<Row> rows = new();
        int selected;
        Page page, returnPage = Page.Welcome;
        string message = "";
        bool anchored, counted;
        float nextStatus;
        int openedFrame = -1;
        int participant = 1, formalSeconds = 300, condition = -1;
        readonly int[] completed = new int[Conditions.Length];
        string profileName = AutoProfile;
        // Tutorial stage state.
        int stage;
        bool stageDone, fastSeen;
        float reversed;
        int turnsBase, cuesBase, frontBase, blindBase;
        float stageRideSeconds; // riding time in the current stage, for the silent fallback
        RideStudyForcedEvents forced;
        RideStudyRunLog runLog;
        // For the telemetry: who is riding, and which practice stage (1–8, 0 outside practice).
        internal int Participant => participant;
        internal int PracticeStage => session && session.Pilot.Engaged && session.Pilot.Tutorial ? stage + 1 : 0;
        // Countdown before any (re)start: the rider grips the handlebar, then the session
        // starts by itself; retries twice a second while the throttle is held or blocks load.
        float countdownEnds = -1, nextStartAttempt;
        bool countdownNavigation;
        string countdownTitle = "", countdownNote = "";
        Canvas hudCanvas;
        // Helper-only strip on the PC window (screen-space overlays never reach the headset):
        // what the forced encounter is waiting for, rider speed, run progress.
        Canvas helperCanvas;
        Text helperText;
        // VR only: the panel floats in front of the rider's head, so the PC window gets its own
        // copy (a camera that sees only the panel, shown on the right of the PC window). The
        // helper can read and drive the panel whichever way the rider is looking.
        Camera pcCamera;
        RenderTexture pcTexture;
        Canvas pcCanvas;
        // Visual stand-in for haptic cues (no handlebar attached): left / front / right slots.
        Canvas cueCanvas;
        readonly Text[] cueSlots = new Text[3];
        readonly float[] cueUntil = new float[3];
        Text hudText;
        float nextHud, nextHelper;

        public bool IsOpen { get; private set; }
        bool InSettings => page >= Page.Settings;

        internal void Configure(RideTestSession owner)
        {
            session = owner;
            font = Font.CreateDynamicFontFromOSFont(new[] { "Microsoft JhengHei", "Arial" }, 32);
            BuildCanvas();
            BuildHud();
            BuildCueHud();
            BuildHelperHud();
            BuildPcCopy();
            forced = new RideStudyForcedEvents(session, session.districtMap ? session.districtMap.GetComponentInChildren<DistrictTrafficFlow>() : null);
            if (session.Haptics) session.Haptics.CueShown += OnCueShown;
            runLog = new RideStudyRunLog(session);
        }

        void Start()
        {
            AutoLoadProfile();
            Open();
        }

        // ---- Panel ----
        void BuildCanvas()
        {
            var root = new GameObject("Study panel", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler));
            root.layer = 2;
            root.transform.SetParent(session.vehicleRoot, false);
            canvas = root.GetComponent<Canvas>();
            canvas.worldCamera = session.headCamera;
            canvas.sortingOrder = 55;
            var scaler = root.GetComponent<CanvasScaler>();
            var size = new Vector2(960, 960);
            if (session.Display.Mode == RideDisplayMode.VR)
            {
                canvas.renderMode = RenderMode.WorldSpace;
                ((RectTransform)root.transform).sizeDelta = size;
                root.transform.localScale = Vector3.one * .0012f;
                scaler.dynamicPixelsPerUnit = VrTextPixelsPerUnit;
            }
            else
            {
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
                scaler.referenceResolution = new Vector2(1000, 1000);
                scaler.matchWidthOrHeight = 1;
            }
            panel = Rect("Panel", root.transform, Vector2.zero, size);
            panel.gameObject.AddComponent<Image>().color = new Color(.035f, .05f, .07f, .98f);
            title = Label(panel, "受試者模式", new Vector2(0, 440), new Vector2(900, 56), 36);
            status = Label(panel, "", new Vector2(0, 384), new Vector2(900, 60), 21);
            status.color = new Color(.8f, .86f, .92f);
            listRoot = Rect("Rows", panel, new Vector2(0, -25), new Vector2(920, 760));
            hint = Label(panel, "", new Vector2(0, -450), new Vector2(900, 40), 22);
            hint.color = new Color(.65f, .72f, .8f);
            root.SetActive(false);
        }

        void BuildCueHud()
        {
            bool vr = session.Display.Mode == RideDisplayMode.VR;
            var size = new Vector2(1200, 520);
            var root = Rect("Haptic cue stand-in", vr ? session.headCamera.transform : null, Vector2.zero, size);
            cueCanvas = root.gameObject.AddComponent<Canvas>();
            cueCanvas.enabled = false;
            cueCanvas.sortingOrder = 46;
            var scaler = root.gameObject.AddComponent<CanvasScaler>();
            if (vr)
            {
                cueCanvas.renderMode = RenderMode.WorldSpace;
                cueCanvas.worldCamera = session.headCamera;
                root.localPosition = new Vector3(0, .04f, 1.4f);
                root.localScale = Vector3.one * .0012f;
                scaler.dynamicPixelsPerUnit = VrTextPixelsPerUnit;
            }
            else
            {
                cueCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
                scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
                scaler.referenceResolution = new Vector2(1440, 810);
                scaler.matchWidthOrHeight = .5f;
            }
            Vector2[] places = { new(-440, 0), new(0, 170), new(440, 0) };
            for (int i = 0; i < 3; i++)
            {
                var slot = Rect("Cue", root, places[i], new Vector2(300, 90));
                var back = slot.gameObject.AddComponent<Image>();
                back.color = new Color(.03f, .04f, .06f, .85f);
                back.raycastTarget = false;
                cueSlots[i] = Label(slot, "", Vector2.zero, new Vector2(290, 86), 34);
                slot.gameObject.SetActive(false);
            }
        }

        void OnCueShown(RideHapticCue cue)
        {
            int slot = cue switch { RideHapticCue.TurnLeft or RideHapticCue.BlindSpotLeft => 0, RideHapticCue.FrontObstacle => 1, _ => 2 };
            var text = cueSlots[slot];
            if (!text) return;
            text.text = cue switch
            {
                RideHapticCue.TurnLeft => "◀ 左轉震動",
                RideHapticCue.TurnRight => "右轉震動 ▶",
                RideHapticCue.FrontObstacle => "▲ 前方警示震動",
                RideHapticCue.BlindSpotLeft => "◀ 左後方來車震動",
                _ => "右後方來車震動 ▶"
            };
            text.color = cue switch
            {
                RideHapticCue.FrontObstacle => new Color(1, .35f, .3f),
                RideHapticCue.BlindSpotLeft or RideHapticCue.BlindSpotRight => new Color(1, .7f, .25f),
                _ => new Color(.5f, .8f, 1)
            };
            text.transform.parent.gameObject.SetActive(true);
            cueUntil[slot] = Time.unscaledTime + RideHaptics.Duration(cue) + .4f;
            cueCanvas.enabled = true;
        }

        void UpdateCueHud()
        {
            if (!cueCanvas || !cueCanvas.enabled) return;
            bool any = false;
            for (int i = 0; i < 3; i++)
            {
                if (!cueSlots[i]) continue;
                var slot = cueSlots[i].transform.parent.gameObject;
                if (slot.activeSelf && Time.unscaledTime >= cueUntil[i]) slot.SetActive(false);
                any |= slot.activeSelf;
            }
            if (!any) cueCanvas.enabled = false;
        }

        void BuildHud()
        {
            bool vr = session.Display.Mode == RideDisplayMode.VR;
            var size = new Vector2(820, 48);
            var root = Rect("Study stage strip", vr ? session.headCamera.transform : null, Vector2.zero, size);
            hudCanvas = root.gameObject.AddComponent<Canvas>();
            hudCanvas.enabled = false;
            hudCanvas.sortingOrder = 45;
            var scaler = root.gameObject.AddComponent<CanvasScaler>();
            RectTransform strip;
            if (vr)
            {
                hudCanvas.renderMode = RenderMode.WorldSpace;
                hudCanvas.worldCamera = session.headCamera;
                root.localPosition = new Vector3(0, -.34f, 1.4f);
                root.localScale = Vector3.one * .0012f;
                scaler.dynamicPixelsPerUnit = VrTextPixelsPerUnit;
                strip = Rect("Strip", root, Vector2.zero, size);
            }
            else
            {
                hudCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
                scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
                scaler.referenceResolution = new Vector2(1440, 810);
                scaler.matchWidthOrHeight = .5f;
                strip = Rect("Strip", root, Vector2.zero, size);
                strip.anchorMin = strip.anchorMax = new Vector2(.5f, 0);
                strip.pivot = new Vector2(.5f, 0);
                strip.anchoredPosition = new Vector2(0, 24);
            }
            var background = strip.gameObject.AddComponent<Image>();
            background.color = new Color(.038f, .055f, .075f, .82f);
            background.raycastTarget = false;
            hudText = Label(strip, "", Vector2.zero, size - new Vector2(24, 8), 23);
        }

        // World-space UI depth-tests against the scene; draw the panel last and ignore depth
        // so a wall or the scooter never hides it (same trick as the developer menu).
        void ApplyOverlayMaterial()
        {
            overlayDirty = false;
            if (session.Display.Mode != RideDisplayMode.VR || !canvas) return;
            if (!overlayMaterial)
            {
                overlayMaterial = new Material(Canvas.GetDefaultCanvasMaterial()) { name = "Study panel (always on top)" };
                overlayMaterial.SetInt("unity_GUIZTestMode", (int)UnityEngine.Rendering.CompareFunction.Always);
                overlayMaterial.renderQueue = 4000;
            }
            foreach (var graphic in canvas.GetComponentsInChildren<Graphic>(true))
                if (graphic.material != overlayMaterial) graphic.material = overlayMaterial;
            foreach (var extra in new[] { hudCanvas, cueCanvas })
                if (extra)
                    foreach (var graphic in extra.GetComponentsInChildren<Graphic>(true))
                        if (graphic.material != overlayMaterial) graphic.material = overlayMaterial;
        }

        void PositionPanel()
        {
            if (session.Display.Mode != RideDisplayMode.VR) return;
            var camera = session.headCamera.transform;
            canvas.transform.SetPositionAndRotation(camera.position + camera.forward * 1.3f, camera.rotation);
            anchored = session.HeadTracked;
        }

        public void Open()
        {
            if (!session || !canvas) return;
            if (session.Running) { session.Pause("Study panel"); return; } // Pause() calls back here
            if (session.districtMap) session.districtMap.Dismiss();
            if (session.SetupUI && session.SetupUI.IsOpen) session.SetupUI.Close();
            session.Display.ReleaseDesktopPointer();
            var pilot = session.Pilot;
            if (pilot.Engaged && pilot.Tutorial) page = Page.Practice;
            else if (pilot.Engaged && pilot.Finished)
            {
                page = Page.Finished;
                if (!counted && condition >= 0)
                {
                    counted = true;
                    completed[condition]++;
                    session.Emit("study_run_complete", FormattableString.Invariant(
                        $"participant={participant};condition={condition + 1};completed={completed[condition]}"));
                    runLog.End("complete");
                }
            }
            else if (pilot.Engaged) page = Page.Run;
            else page = Page.Welcome;
            IsOpen = true;
            openedFrame = Time.frameCount;
            anchored = false;
            canvas.gameObject.SetActive(true);
            Rebuild();
            PositionPanel();
            ShowPcCopy(true);
        }

        public void Close()
        {
            IsOpen = false;
            countdownEnds = -1;
            HoldPico(false);
            if (canvas) canvas.gameObject.SetActive(false);
            ShowPcCopy(false);
        }

        // ---- Input ----
        void Update()
        {
            if (session.Running) UpdateStage();
            runLog?.Step(Time.deltaTime);
            UpdateHud();
            UpdateCueHud();
            UpdateHelperHud();
            var keyboard = Keyboard.current;
            if (keyboard == null) return;
            bool escape = keyboard.escapeKey.wasPressedThisFrame;
            if (!IsOpen)
            {
                if (escape && session.Running) session.Pause("Study panel");
                return;
            }
            if (openedFrame == Time.frameCount) return; // the key that opened the panel
            if (countdownEnds >= 0)
            {
                if (escape) CancelCountdown();
                else UpdateCountdown();
                return;
            }
            if (escape)
            {
                if (page == Page.Settings) ChangePage(returnPage);
                else if (InSettings) ChangePage(Page.Settings);
                else if (page == Page.Practice || page == Page.Run) Resume();
                return;
            }
            if (keyboard.upArrowKey.wasPressedThisFrame) Move(-1);
            else if (keyboard.downArrowKey.wasPressedThisFrame) Move(1);
            else if (keyboard.leftArrowKey.wasPressedThisFrame) Adjust(-1);
            else if (keyboard.rightArrowKey.wasPressedThisFrame) Adjust(1);
            else if (keyboard.enterKey.wasPressedThisFrame || keyboard.numpadEnterKey.wasPressedThisFrame) Activate();
        }

        void LateUpdate()
        {
            if (!IsOpen) return;
            if (overlayDirty) ApplyOverlayMaterial();
            if (!anchored && session.HeadTracked) PositionPanel();
            AimPcCamera();
            if (Time.unscaledTime >= nextStatus)
            {
                nextStatus = Time.unscaledTime + .1f;
                RefreshStatus();
            }
        }

        void Move(int direction)
        {
            if (rows.Count == 0) return;
            int index = selected;
            for (int i = 0; i < rows.Count; i++)
            {
                index = (index + direction + rows.Count) % rows.Count;
                if (rows[index].Selectable) { selected = index; break; }
            }
            Refresh();
        }

        void Adjust(int direction)
        {
            if (selected < 0 || selected >= rows.Count || rows[selected].adjust == null) return;
            try { rows[selected].adjust(direction); session.Emit("settings", $"study:{page}:{selected}"); }
            catch (Exception e) { message = e.Message; Debug.LogWarning(e.Message); }
            Refresh();
        }

        void Activate()
        {
            if (selected < 0 || selected >= rows.Count || rows[selected].activate == null) return;
            try { rows[selected].activate(); }
            catch (Exception e) { message = e.Message; Debug.LogWarning(e.Message); Refresh(); }
        }

        void ChangePage(Page value)
        {
            if (!InSettings && value == Page.Settings) returnPage = page;
            HoldPico(value == Page.SetHandlebar);
            page = value;
            message = "";
            selected = 0;
            Rebuild();
        }

        // Keeps the Pico port open while its page is shown so readings can be checked before
        // the input source is switched to the handlebar.
        void HoldPico(bool hold)
        {
            var pico = session.input ? session.input.Pico : null; if (pico) pico.setupHold = hold;
        }

        // ---- Pages ----
        void Rebuild()
        {
            for (int i = listRoot.childCount - 1; i >= 0; i--)
            {
                var child = listRoot.GetChild(i);
                child.gameObject.SetActive(false);
                Destroy(child.gameObject);
            }
            rows.Clear();
            overlayDirty = true;
            hint.text = countdownEnds >= 0 ? "Esc 取消倒數"
                : InSettings ? "↑↓ 選項　←→ 調整　Enter 確認　Esc 回上一頁"
                : "Esc 開／關面板　↑↓ 選項　←→ 調整　Enter 確認";
            title.text = countdownEnds >= 0 ? countdownTitle : page switch
            {
                Page.Welcome => "受試者模式",
                Page.Practice => "試乘",
                Page.Conditions => "正式實驗",
                Page.Run => condition >= 0 ? Conditions[condition].label : "正式實驗",
                Page.Finished => "本趟結束",
                Page.Settings => "設定",
                Page.SetHandlebar => "設定 · 把手",
                Page.SetNavigation => "設定 · 導航與手機",
                Page.SetHaptics => "設定 · 震動提示",
                Page.SetHapticTest => "設定 · 震動測試",
                Page.SetView => "設定 · 畫面與暈眩",
                Page.SetDrive => "設定 · 速度與操控",
                Page.SetTraffic => "設定 · 車流與事件",
                Page.SetProfile => "設定 · 存檔",
                _ => "受試者模式"
            };
            if (countdownEnds >= 0) { BuildCountdown(); return; }
            countdownDigits = countdownStatus = null;
            switch (page)
            {
                case Page.Welcome: BuildWelcome(); break;
                case Page.Practice: BuildPractice(); break;
                case Page.Conditions: BuildConditions(); break;
                case Page.Run: BuildRun(); break;
                case Page.Finished: BuildFinished(); break;
                case Page.Settings: BuildSettings(); break;
                case Page.SetHandlebar: BuildHandlebar(); break;
                case Page.SetNavigation: BuildNavigation(); break;
                case Page.SetHaptics: BuildHaptics(); break;
                case Page.SetHapticTest: BuildHapticTest(); break;
                case Page.SetView: BuildView(); break;
                case Page.SetDrive: BuildDrive(); break;
                case Page.SetTraffic: BuildTraffic(); break;
                case Page.SetProfile: BuildProfile(); break;
            }
            Layout();
            if (selected >= rows.Count || !rows[selected].Selectable)
            {
                selected = -1;
                Move(1);
            }
            else Refresh();
            RefreshStatus();
        }

        void BuildWelcome()
        {
            AddRow(() => $"受試者編號　　{participant}", adjust: d => participant = Mathf.Clamp(participant + d, 1, 999));
            AddRow(() => "試乘（熟悉操作與提示，無時間限制）", activate: StartPractice);
            AddRow(() => "正式實驗（條件 1–5）", activate: () => ChangePage(Page.Conditions));
            AddRow(() => "設定（把手校正、導航、震動、畫面、速度、存檔）", activate: () => ChangePage(Page.Settings));
            AddRow(() => "受試者坐好、戴好頭盔後再開始。開始前請確認下方狀態：把手已連接、頭盔追蹤中。", lines: 2);
            AddRow(() => "打開紀錄資料夾（在電腦螢幕上開啟）", activate: OpenRecordFolder);
        }

        // The session folder (telemetry, events, actors, runs) in Explorer on the PC.
        void OpenRecordFolder()
        {
            var directory = session.telemetry ? session.telemetry.OutputDirectory : null;
            if (string.IsNullOrEmpty(directory)) { message = "紀錄沒有啟動，請關掉程式重開。"; Rebuild(); return; }
            Application.OpenURL("file:///" + directory.Replace("\\", "/"));
            message = "已在電腦上開啟：" + directory;
            Rebuild();
        }

        void BuildPractice()
        {
            var s = Stages[stage];
            AddRow(() => $"關卡 {stage + 1}／{Stages.Length}　{s.name}" + (stageDone ? "　✓ 已完成" : ""));
            AddRow(() => s.task, lines: 2);
            AddRow(() => session.Pilot.Active ? "繼續騎行" : "開始騎行", activate: Resume);
            if (stage < Stages.Length - 1) AddRow(() => "下一關", activate: () => { SetStage(stage + 1); Rebuild(); });
            if (stage > 0) AddRow(() => "上一關", activate: () => { SetStage(stage - 1); Rebuild(); });
            switch (stage)
            {
                case 4:
                    AddRow(() => "再震一次：左轉", activate: () => Demo(RideHapticCue.TurnLeft));
                    AddRow(() => "再震一次：右轉", activate: () => Demo(RideHapticCue.TurnRight));
                    break;
                case 5:
                    AddRow(() => "再震一次：前方警示", activate: () => Demo(RideHapticCue.FrontObstacle));
                    break;
                case 6:
                    AddRow(() => "再震一次：左後方", activate: () => Demo(RideHapticCue.BlindSpotLeft));
                    AddRow(() => "再震一次：右後方", activate: () => Demo(RideHapticCue.BlindSpotRight));
                    break;
            }
            AddRow(() => "── 視角與暈眩（改完選「繼續騎行」，問受試者感覺）──");
            ComfortRows();
            AddRow(() => "設定（其他項目）", activate: () => ChangePage(Page.Settings));
            AddRow(() => "結束試乘", activate: EndPractice);
        }

        void ComfortRows()
        {
            var settings = session.Settings;
            AddRow(() => $"眼睛高度　{settings.seatedEyePosition.y:0.00} m", adjust: d => ChangeEye(1, d));
            AddRow(() => $"眼睛前後　{settings.seatedEyePosition.z:0.00} m", adjust: d => ChangeEye(2, d));
            AddRow(() => $"轉彎時的傾斜　{ComfortNames[(int)settings.comfortMode]}", adjust: d =>
            {
                settings.comfortMode = (RideComfortMode)(((int)settings.comfortMode + d + 3) % 3);
                session.Emit("comfort", settings.comfortMode.ToString());
            });
            AddRow(() => $"轉彎時車身最多傾斜　{settings.maximumBodyLeanDegrees:0}°", adjust: d =>
                settings.maximumBodyLeanDegrees = Mathf.Clamp(settings.maximumBodyLeanDegrees + 3 * d, 0, 30));
            AddRow(() => $"騎行時畫面周圍變暗（減少暈眩）　{OnOff(settings.vignetteEnabled)}", adjust: d => settings.vignetteEnabled = !settings.vignetteEnabled);
            AddRow(() => "重新置中（受試者坐正、看正前方時按）", activate: () => { session.Calibrate(); PositionPanel(); message = session.Status; Refresh(); });
        }

        void BuildConditions()
        {
            AddRow(() => $"受試者編號　　{participant}", adjust: d => participant = Mathf.Clamp(participant + d, 1, 999));
            AddRow(() => $"每趟時間　　{RideExperimentPilot.TimeLabel(formalSeconds)}", adjust: d => formalSeconds = Mathf.Max(60, formalSeconds + 30 * d));
            for (int i = 0; i < Conditions.Length; i++)
            {
                int index = i;
                var c = Conditions[i];
                string detail = $"{(c.phone ? "手機導航" : "無導航")} · 轉向震動{OnOff(c.turn)} · 警示{OnOff(c.alert)}";
                AddRow(() => $"{c.label}　　已完成 {completed[index]} 次\n<size=19>{detail}</size>", activate: () => LaunchCondition(index), lines: 2);
            }
            AddRow(() => "返回主選單", activate: () => ChangePage(Page.Welcome));
            AddRow(() => "設定", activate: () => ChangePage(Page.Settings));
        }

        void BuildRun()
        {
            var pilot = session.Pilot;
            AddRow(() => $"已騎 {RideExperimentPilot.TimeLabel(pilot.ActiveSeconds)} / {RideExperimentPilot.TimeLabel(pilot.LimitSeconds)}", live: true);
            AddRow(() => session.Pilot.Active ? "繼續騎行" : "開始騎行", activate: Resume);
            AddRow(() => "中止本趟，回到條件列表（不計入完成次數）", activate: () =>
            {
                session.Emit("study_run_abort", FormattableString.Invariant(
                    $"participant={participant};condition={condition + 1};active_s={pilot.ActiveSeconds:F1}"));
                runLog.End("aborted");
                ClosePilot("operator_end");
                ChangePage(Page.Conditions);
            });
        }

        void BuildFinished()
        {
            var pilot = session.Pilot;
            string label = condition >= 0 ? Conditions[condition].label : "本趟";
            AddRow(() => $"{label}　完成　{pilot.Result}");
            AddRow(() => "可以先讓受試者休息、填表單。");
            AddRow(() => "回到條件列表", activate: () => { ClosePilot("run_complete"); ChangePage(Page.Conditions); });
        }

        // ---- Settings ----
        void BuildSettings()
        {
            AddRow(() => "返回", activate: () => ChangePage(returnPage));
            AddRow(() => "把手　序列埠、油門煞車記錄、轉向中心與方向", activate: () => ChangePage(Page.SetHandlebar));
            AddRow(() => "導航與手機　車頭朝上、手機架左右", activate: () => ChangePage(Page.SetNavigation));
            AddRow(() => "震動提示　開關、前方警示提早幾秒、路口前幾公尺、側後範圍", activate: () => ChangePage(Page.SetHaptics));
            AddRow(() => "震動測試　逐一試震、全部停止", activate: () => ChangePage(Page.SetHapticTest));
            AddRow(() => "畫面與暈眩　眼睛位置、置中、轉彎傾斜、後照鏡", activate: () => ChangePage(Page.SetView));
            AddRow(() => "速度與操控　速度上限、起步、煞車、低速轉向", activate: () => ChangePage(Page.SetDrive));
            AddRow(() => "車流與事件　突發事件次數、路上車輛多寡", activate: () => ChangePage(Page.SetTraffic));
            AddRow(() => "存檔　儲存／載入整套設定", activate: () => ChangePage(Page.SetProfile));
            AddRow(() => $"改完設定請到「存檔」儲存。程式每次啟動會自動載入名為「{AutoProfile}」的設定檔。", lines: 2);
        }

        void BuildHandlebar()
        {
            var settings = session.Settings;
            var pico = session.input.Pico;
            AddRow(() => "返回", activate: () => ChangePage(Page.Settings));
            AddRow(() => pico ? pico.Describe() : "這個場景沒有 Pico 輸入元件。", lines: 2, live: true);
            AddRow(() => $"輸入來源　{InputNames[(int)settings.inputSource]}", adjust: d =>
            {
                int count = InputNames.Length;
                int next = ((int)settings.inputSource + d + count) % count;
                if (session.Display.Mode == RideDisplayMode.Desktop && next == 0) next = d > 0 ? 1 : count - 1;
                settings.inputSource = (RideInputSource)next;
            });
            AddRow(() => $"序列埠　COM{settings.externalComPort}", adjust: d => settings.externalComPort = Mathf.Clamp(settings.externalComPort + d, 1, 64));
            AddRow(() => $"記錄油門放開　目前 {settings.throttleVoltsReleased:0.000} V（放開油門後按 Enter）",
                activate: () => settings.throttleVoltsReleased = CaptureVolts(true, settings.throttleVoltsFull));
            AddRow(() => $"記錄油門全開　目前 {settings.throttleVoltsFull:0.000} V（油門催到底時按 Enter）",
                activate: () => settings.throttleVoltsFull = CaptureVolts(true, settings.throttleVoltsReleased));
            AddRow(() => $"油門忽略範圍　放開後 {settings.throttleDeadbandVolts:0.000} V 以內不算催油",
                adjust: d => settings.throttleDeadbandVolts = Mathf.Clamp(Mathf.Round(settings.throttleDeadbandVolts * 200 + d) / 200, 0, .2f));
            AddRow(() => $"記錄煞車放開　目前 {settings.brakeVoltsReleased:0.000} V（放開煞車後按 Enter）",
                activate: () => settings.brakeVoltsReleased = CaptureVolts(false, settings.brakeVoltsFull));
            AddRow(() => $"記錄煞車全握　目前 {settings.brakeVoltsFull:0.000} V（煞車握到底時按 Enter）",
                activate: () => settings.brakeVoltsFull = CaptureVolts(false, settings.brakeVoltsReleased));
            AddRow(() => $"煞車忽略範圍　放開後 {settings.brakeDeadbandVolts:0.000} V 以內不算煞車",
                adjust: d => settings.brakeDeadbandVolts = Mathf.Clamp(Mathf.Round(settings.brakeDeadbandVolts * 200 + d) / 200, 0, .2f));
            AddRow(() => $"以目前把手位置為中心　目前 {settings.steeringCentreDegrees:0.0}°（把手擺正時按 Enter）", activate: () =>
            {
                if (pico == null || !pico.TryGetSmoothed(out _, out _, out float degrees)) throw new InvalidOperationException("尚未收到 Pico 轉向資料。");
                settings.steeringCentreDegrees = Mathf.Round(degrees * 10) / 10;
                message = $"已記錄中心 {settings.steeringCentreDegrees:0.0}°";
                Refresh();
            });
            AddRow(() => $"轉向方向　{(settings.steeringInverted ? "反向" : "正常")}", adjust: d => settings.steeringInverted = !settings.steeringInverted);
            AddRow(() => $"轉向靈敏度　把手轉 1° 車輪轉 {settings.steeringGain:0.00}°",
                adjust: d => settings.steeringGain = Mathf.Clamp(Mathf.Round(settings.steeringGain * 20 + d) / 20, .25f, 3));
            AddRow(() => $"轉向忽略範圍　把手在中心左右 {settings.steeringDeadbandDegrees:0.0}° 內不算轉",
                adjust: d => settings.steeringDeadbandDegrees = Mathf.Clamp(settings.steeringDeadbandDegrees + d * .5f, 0, 10));
            AddRow(() => "改完到「存檔」儲存，否則重開程式就會消失。");
        }

        void BuildNavigation()
        {
            var settings = session.Settings;
            AddRow(() => "返回", activate: () => ChangePage(Page.Settings));
            AddRow(() => $"車頭朝上（地圖跟著轉）　{OnOff(settings.navigationHeadingUp)}", adjust: d => settings.navigationHeadingUp = !settings.navigationHeadingUp);
            AddRow(() => $"手機架　{(settings.navigationPhoneSide == RidePhoneSide.Left ? "左側" : "右側")}",
                adjust: d => settings.navigationPhoneSide = settings.navigationPhoneSide == RidePhoneSide.Left ? RidePhoneSide.Right : RidePhoneSide.Left);
            AddRow(() => $"自由騎行也顯示手機地圖　{OnOff(settings.phoneInFreeRide)}", adjust: d => settings.phoneInFreeRide = !settings.phoneInFreeRide);
            AddRow(() => $"轉向震動在路口前　{settings.hapticTurnCueMetres:0} m 發出",
                adjust: d => settings.hapticTurnCueMetres = Mathf.Clamp(settings.hapticTurnCueMetres + d * 5, 5, 150), tag: "turn");
            AddDiagram(230, DrawTurnCue);
            AddRow(() => "導航條件（2、3、5）會自動顯示手機；自由騎行條件（1、4）不顯示。", lines: 2);
        }

        // ---- Diagrams (top-down, rider heading up; 1 Unity unit = 1 m) ----
        Image Box(Transform parent, Vector2 centre, Vector2 size, Color color)
        {
            var image = Rect("Box", parent, centre, size).gameObject.AddComponent<Image>();
            image.color = color;
            image.raycastTarget = false;
            return image;
        }

        Text Note(Transform parent, string value, Vector2 position, Vector2 size, int fontSize, Color color, TextAnchor anchor = TextAnchor.MiddleLeft)
        {
            var text = Label(parent, value, position, size, fontSize);
            text.color = color;
            text.alignment = anchor;
            return text;
        }

        static readonly Color Road = new(.2f, .22f, .25f), Marking = new(.85f, .85f, .8f), Self = new(.45f, .75f, 1),
            Other = new(.7f, .7f, .7f), Zone = new(1, .55f, .15f, .35f), ZoneHot = new(1, .7f, .25f, .6f),
            Ink = new(.85f, .9f, .95f), Hot = new(1, .85f, .3f);

        void DrawScooter(Transform parent, Vector2 centre, float scale, Color color, string label)
        {
            Box(parent, centre, new Vector2(.77f * scale, 1.9f * scale), color);
            Box(parent, centre + new Vector2(0, .75f * scale), new Vector2(.5f * scale, .25f * scale), Color.white); // headlight end
            if (label.Length > 0) Note(parent, label, centre + new Vector2(0, -1.1f * scale - 10), new Vector2(120, 22), 18, Ink, TextAnchor.MiddleCenter);
        }

        void DrawTurnCue(RectTransform area)
        {
            var s = session.Settings;
            float h = area.sizeDelta.y, w = area.sizeDelta.x;
            float metres = s.hapticTurnCueMetres + 6;            // scooter sits 6 m below the cue point
            float scale = (h - 50) / Mathf.Max(12, metres + 6);   // junction near the top
            float bottom = -h / 2 + 12, junction = bottom + (metres + 3) * scale;
            Box(area, new Vector2(0, (bottom + junction) / 2 + 20), new Vector2(3.2f * scale, junction - bottom + 40), Road);
            Box(area, new Vector2(0, junction + 1.6f * scale), new Vector2(w - 40, 3.2f * scale), Road);                // cross street
            Box(area, new Vector2(0, junction), new Vector2(3.2f * scale, 3), Marking);                              // stop line
            float scooterY = bottom + 1 * scale;
            DrawScooter(area, new Vector2(0, scooterY), scale, Self, "");
            float cueY = junction - s.hapticTurnCueMetres * scale;
            bool hot = SelectedTag == "turn";
            Box(area, new Vector2(0, cueY), new Vector2(3.2f * scale + 24, 3), hot ? Hot : Ink);
            Note(area, $"◀ 到這裡把手開始震動（路口前 {s.hapticTurnCueMetres:0} m）", new Vector2(w / 4 + 10, cueY), new Vector2(w / 2 - 20, 24), 20, hot ? Hot : Ink);
            Note(area, "路口（要轉彎的地方）", new Vector2(-w / 4 - 10, junction + 1.6f * scale), new Vector2(w / 2 - 20, 24), 20, Ink, TextAnchor.MiddleRight);
            Note(area, "俯視圖，受試者往上騎。左轉左邊震、右轉右邊震，到路口前每隔幾秒重複。", new Vector2(0, -h / 2 + 12), new Vector2(w - 20, 22), 17, new Color(.65f, .72f, .8f), TextAnchor.MiddleCenter);
        }

        void DrawRearZones(RectTransform area)
        {
            var s = session.Settings;
            float h = area.sizeDelta.y, w = area.sizeDelta.x;
            float behind = s.hapticBlindSpotBehindMetres, ahead = s.hapticBlindSpotAheadMetres;
            float inner = s.hapticBlindSpotInnerMetres, outer = s.hapticBlindSpotOuterMetres;
            float scale = Mathf.Min(30, (h - 90) / Mathf.Max(4, behind + ahead + 1.5f));
            float originY = -h / 2 + 58 + behind * scale;        // the rider; zone bottoms stay inside the area
            var origin = new Vector2(0, originY);
            Box(area, new Vector2(0, 0), new Vector2(2 * outer * scale + 3.2f * scale, h - 24), Road);
            string tag = SelectedTag;
            bool zoneHot = tag == "behind" || tag == "ahead" || tag == "inner" || tag == "outer";
            float zoneWidth = (outer - inner) * scale, zoneHeight = (behind + ahead) * scale;
            float zoneX = (inner + outer) / 2 * scale, zoneY = originY + (ahead - behind) / 2 * scale;
            foreach (int side in new[] { -1, 1 })
                Box(area, new Vector2(side * zoneX, zoneY), new Vector2(zoneWidth, zoneHeight), zoneHot ? ZoneHot : Zone);
            DrawScooter(area, origin, scale, Self, "受試者");
            // An overtaking scooter inside the right zone, nose level with the rider's rear wheel.
            DrawScooter(area, new Vector2(zoneX, originY - Mathf.Min(behind, 2.2f) * scale * .5f), scale * .9f, Other, "來車 ↑");
            Color C(string key) => tag == key ? Hot : Ink;
            float right = outer * scale + 12;
            Note(area, $"往後 {behind:0.0} m", new Vector2(right + 90, originY - behind * scale / 2), new Vector2(180, 24), 20, C("behind"));
            Note(area, $"往前 {ahead:0.0} m", new Vector2(right + 90, originY + ahead * scale / 2 + 2), new Vector2(180, 24), 20, C("ahead"));
            Note(area, $"離車身最近 {inner:0.0} m", new Vector2(-right - 90, originY + ahead * scale + 16), new Vector2(180, 24), 20, C("inner"), TextAnchor.MiddleRight);
            Note(area, $"離車身最遠 {outer:0.0} m", new Vector2(-right - 90, originY - behind * scale - 16), new Vector2(180, 24), 20, C("outer"), TextAnchor.MiddleRight);
            Note(area, $"前方：預計 {s.hapticFrontTtcSeconds:0.0} 秒內會撞上前車就震", new Vector2(-w / 2 + 230, h / 2 - 16), new Vector2(440, 24), 20, C("ttc"));
            Note(area, "橘色＝側後警示範圍：同向、比受試者快的車進到這裡，那一側的把手就震", new Vector2(0, -h / 2 + 12), new Vector2(w - 20, 22), 17, new Color(.65f, .72f, .8f), TextAnchor.MiddleCenter);
        }

        void BuildHaptics()
        {
            var settings = session.Settings;
            AddRow(() => "返回", activate: () => ChangePage(Page.Settings));
            AddDiagram(290, DrawRearZones);
            AddRow(() => $"畫面顯示代替震動（沒接把手時測試用，正式實驗請關）　{OnOff(settings.hapticVisualStandIn)}",
                adjust: d => settings.hapticVisualStandIn = !settings.hapticVisualStandIn);
            AddRow(() => $"導航左右轉提示　{OnOff(settings.hapticTurnCues)}　（正式條件會自動設定）", adjust: d => settings.hapticTurnCues = !settings.hapticTurnCues);
            AddRow(() => $"前方障礙警示　{OnOff(settings.hapticFrontCues)}　（正式條件會自動設定）", adjust: d => settings.hapticFrontCues = !settings.hapticFrontCues);
            AddRow(() => $"左右後方來車警示　{OnOff(settings.hapticBlindSpotCues)}　（正式條件會自動設定）", adjust: d => settings.hapticBlindSpotCues = !settings.hapticBlindSpotCues);
            AddRow(() => $"前方警示提早多久　預計 {settings.hapticFrontTtcSeconds:0.0} 秒內會撞上就震",
                adjust: d => settings.hapticFrontTtcSeconds = Mathf.Clamp(Mathf.Round(settings.hapticFrontTtcSeconds * 10 + d) / 10, .8f, 4), tag: "ttc");
            AddRow(() => $"側後警示範圍　往後 {settings.hapticBlindSpotBehindMetres:0.0} m",
                adjust: d => settings.hapticBlindSpotBehindMetres = Mathf.Clamp(settings.hapticBlindSpotBehindMetres + d * .5f, 1, 20), tag: "behind");
            AddRow(() => $"側後警示範圍　往前 {settings.hapticBlindSpotAheadMetres:0.0} m",
                adjust: d => settings.hapticBlindSpotAheadMetres = Mathf.Clamp(settings.hapticBlindSpotAheadMetres + d * .5f, 0, 4), tag: "ahead");
            AddRow(() => $"側後警示範圍　離車身最近 {settings.hapticBlindSpotInnerMetres:0.0} m",
                adjust: d => settings.hapticBlindSpotInnerMetres = Mathf.Clamp(Mathf.Round(settings.hapticBlindSpotInnerMetres * 10 + d) / 10, 0,
                    settings.hapticBlindSpotOuterMetres - .2f), tag: "inner");
            AddRow(() => $"側後警示範圍　離車身最遠 {settings.hapticBlindSpotOuterMetres:0.0} m",
                adjust: d => settings.hapticBlindSpotOuterMetres = Mathf.Clamp(Mathf.Round(settings.hapticBlindSpotOuterMetres * 10 + d * 2) / 10,
                    Mathf.Max(1, settings.hapticBlindSpotInnerMetres + .2f), 6), tag: "outer");
            AddRow(() => "轉向震動在路口前幾公尺發出，在「導航與手機」頁調。");
        }

        void BuildHapticTest()
        {
            AddRow(() => "返回", activate: () => ChangePage(Page.Settings));
            AddRow(() => session.Haptics && session.Haptics.PortOpen ? "把手連線中，按 Enter 試震。"
                : session.Settings.hapticVisualStandIn ? "沒接把手：目前用畫面顯示代替震動，按 Enter 會在畫面上顯示。"
                : "把手序列埠未開啟：先到「把手」頁檢查序列埠與輸入來源，或在「震動提示」開啟畫面顯示代替震動。", live: true);
            AddRow(() => "試震：左轉", activate: () => Demo(RideHapticCue.TurnLeft));
            AddRow(() => "試震：右轉", activate: () => Demo(RideHapticCue.TurnRight));
            AddRow(() => "試震：前方警示", activate: () => Demo(RideHapticCue.FrontObstacle));
            AddRow(() => "試震：左後方", activate: () => Demo(RideHapticCue.BlindSpotLeft));
            AddRow(() => "試震：右後方", activate: () => Demo(RideHapticCue.BlindSpotRight));
            AddRow(() => "全部停止", activate: () => { session.Haptics.StopAll("study_menu"); message = "已送出停止"; Refresh(); });
        }

        void BuildView()
        {
            var settings = session.Settings;
            AddRow(() => "返回", activate: () => ChangePage(Page.Settings));
            ComfortRows();
            AddRow(() => $"眼睛左右　{settings.seatedEyePosition.x:0.00} m", adjust: d => ChangeEye(0, d));
            AddRow(() => $"後照鏡反射　{OnOff(settings.mirrorsEnabled)}", adjust: d => settings.mirrorsEnabled = !settings.mirrorsEnabled);
            AddRow(() => $"引擎聲　{OnOff(settings.engineSoundEnabled)}", adjust: d => settings.engineSoundEnabled = !settings.engineSoundEnabled);
        }

        void BuildDrive()
        {
            var settings = session.Settings;
            AddRow(() => "返回", activate: () => ChangePage(Page.Settings));
            AddRow(() => $"騎行速度上限　{settings.maximumSpeedKph:0.#} km/h", adjust: d => settings.maximumSpeedKph = Mathf.Clamp(settings.maximumSpeedKph + d * 5, 1, 120));
            AddRow(() => $"起步加速度　{settings.acceleration:0.0} m/s²（越大起步越快）",
                adjust: d => settings.acceleration = Mathf.Clamp(Mathf.Round(settings.acceleration * 10 + d) / 10, .1f, 10));
            AddRow(() => $"煞車力道　{settings.brakingDeceleration:0.00} m/s²（越大煞得越快）",
                adjust: d => settings.brakingDeceleration = Mathf.Clamp(settings.brakingDeceleration + d * .25f, .25f, 15));
            AddRow(() => DriveSummary(settings), lines: 2);
            AddRow(() => $"低速時車輪最多轉　{settings.lowSpeedSteeringDegrees:0.#}°",
                adjust: d => settings.lowSpeedSteeringDegrees = Mathf.Clamp(settings.lowSpeedSteeringDegrees + d * 2, 1, 45));
            AddRow(() => $"低速時車頭最快轉　每秒 {settings.lowSpeedYawDegreesPerSecond:0.#}°",
                adjust: d => settings.lowSpeedYawDegreesPerSecond = Mathf.Clamp(settings.lowSpeedYawDegreesPerSecond + d * 5, 1, 180));
            AddRow(() => $"倒退速度上限　{settings.maximumReverseSpeedKph:0.#} km/h",
                adjust: d => settings.maximumReverseSpeedKph = Mathf.Clamp(settings.maximumReverseSpeedKph + d * .5f, .5f, 6));
            AddRow(() => $"過彎最大側向加速度　{settings.maximumLateralAcceleration:0.00} m/s²（越小過彎時自動減速越多）",
                adjust: d => settings.maximumLateralAcceleration = Mathf.Clamp(settings.maximumLateralAcceleration + d * .25f, .5f, 8));
            AddRow(() => "恢復低速操控預設值（車輪 38°、每秒 75°、倒退 3 km/h）", activate: () =>
            {
                settings.lowSpeedSteeringDegrees = 38; settings.lowSpeedYawDegreesPerSecond = 75;
                settings.steeringTransitionSpeedKph = 25; settings.maximumReverseSpeedKph = 3;
                message = "已套用低速預設";
                Refresh();
            });
        }

        void BuildTraffic()
        {
            var settings = session.Settings;
            AddRow(() => "返回", activate: () => ChangePage(Page.Settings));
            AddRow(() => $"突發事件數　每 5 分鐘 {settings.mixedEventsPerFiveMinutes} 次",
                adjust: d => settings.mixedEventsPerFiveMinutes = Mathf.Clamp(settings.mixedEventsPerFiveMinutes + d, 3, 20));
            AddRow(() => $"路上車輛多寡　{settings.backgroundTrafficPercent}%（100% 最多）",
                adjust: d => settings.backgroundTrafficPercent = Mathf.Clamp(settings.backgroundTrafficPercent + 10 * d, 30, 100));
            AddRow(() => "正式條件 1–5 都會排混合事件（前車急煞、臨停駛出、轉角行人、側後超車）；試乘不排。", lines: 2);
        }

        void BuildProfile()
        {
            var names = RideSettingsProfiles.Names();
            int index = Mathf.Max(0, Array.IndexOf(names, profileName));
            if (names.Length > 0 && Array.IndexOf(names, profileName) < 0) profileName = names[index];
            AddRow(() => "返回", activate: () => ChangePage(Page.Settings));
            AddRow(() => $"目前設定檔　{profileName}" + (names.Length > 1 ? $"　（{index + 1}/{names.Length}）" : ""), adjust: d =>
            {
                if (names.Length == 0) return;
                index = (index + d + names.Length) % names.Length;
                profileName = names[index];
            });
            AddRow(() => $"儲存到「{profileName}」", activate: () =>
            {
                RideSettingsProfiles.Save(profileName, session.Settings);
                message = $"已儲存 {profileName}";
                session.Emit("settings", $"study_profile_saved={profileName}");
                Rebuild();
            });
            AddRow(() => $"載入「{profileName}」", activate: () =>
            {
                if (Array.IndexOf(names, profileName) < 0) throw new InvalidOperationException("這個設定檔還沒儲存過。");
                LoadProfile(profileName);
                message = $"已載入 {profileName}";
                Rebuild();
            });
            AddRow(() => $"選回自動載入的「{AutoProfile}」", activate: () => { profileName = AutoProfile; Rebuild(); });
            AddRow(() => "另存新設定檔", activate: () =>
            {
                int n = 1;
                string fresh;
                do { fresh = "profile_" + (n++).ToString("000"); } while (Array.IndexOf(names, fresh) >= 0);
                RideSettingsProfiles.Save(fresh, session.Settings);
                profileName = fresh;
                message = $"已儲存 {fresh}";
                Rebuild();
            });
            AddRow(() => $"程式啟動時自動載入「{AutoProfile}」。設定檔資料夾：{RideSettingsProfiles.DirectoryPath}", lines: 2);
        }

        void AutoLoadProfile()
        {
            try
            {
                if (Array.IndexOf(RideSettingsProfiles.Names(), AutoProfile) < 0)
                {
                    session.Emit("settings", $"study_autoload=none;folder={RideSettingsProfiles.DirectoryPath}");
                    return;
                }
                LoadProfile(AutoProfile);
                message = $"已自動載入設定檔 {AutoProfile}";
                session.Emit("settings", $"study_autoload={AutoProfile}");
            }
            catch (Exception e)
            {
                message = "自動載入設定檔失敗：" + e.Message;
                Debug.LogWarning(message);
            }
        }

        void LoadProfile(string name)
        {
            var loaded = RideSettingsProfiles.Load(name);
            try
            {
                // Frame-time recording cannot change mid-session; keep the running value.
                loaded.recordFrameTimes = session.Settings.recordFrameTimes;
                session.ApplySettings(loaded);
            }
            finally { Destroy(loaded); }
        }

        float CaptureVolts(bool throttle, float otherEnd)
        {
            var pico = session.input.Pico;
            if (!pico.TryGetSmoothed(out float throttleVolts, out float brakeVolts, out _))
                throw new InvalidOperationException("尚未收到 Pico 資料，請確認序列埠。");
            float volts = Mathf.Round((throttle ? throttleVolts : brakeVolts) * 1000) / 1000;
            if (Mathf.Abs(volts - otherEnd) < .02f)
                throw new InvalidOperationException("放開與全開（全握）的讀值至少要差 0.02 V。");
            message = $"已記錄 {(throttle ? "油門" : "煞車")} {volts:0.000} V";
            session.Emit("settings", $"study_capture_{(throttle ? "throttle" : "brake")}={volts:0.000}");
            Refresh();
            return volts;
        }

        // Full-throttle and full-brake figures from the same model the ride uses.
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

        void BuildCountdown()
        {
            Label(listRoot, countdownNote, new Vector2(0, 230), new Vector2(880, 90), 28);
            countdownDigits = Label(listRoot, "", new Vector2(0, 40), new Vector2(400, 180), 130);
            countdownStatus = Label(listRoot, "", new Vector2(0, -110), new Vector2(880, 60), 23);
            countdownStatus.color = new Color(1, .79f, .33f);
            UpdateCountdown();
        }

        Row AddRow(Func<string> text, Action<int> adjust = null, Action activate = null, int lines = 1, bool live = false, string tag = null)
        {
            var row = new Row { text = text, adjust = adjust, activate = activate, lines = lines, live = live, tag = tag };
            rows.Add(row);
            return row;
        }

        void AddDiagram(float height, Action<RectTransform> draw) => rows.Add(new Row { draw = draw, height = height });

        string SelectedTag => selected >= 0 && selected < rows.Count ? rows[selected].tag : null;

        void Redraw(Row row)
        {
            if (!row.rect) return;
            for (int i = row.rect.childCount - 1; i >= 0; i--)
            {
                var child = row.rect.GetChild(i);
                child.gameObject.SetActive(false);
                Destroy(child.gameObject);
            }
            row.draw(row.rect);
        }

        void Layout()
        {
            const float rowHeight = 42, lineHeight = 27, gap = 3;
            float y = 375;
            foreach (var row in rows)
            {
                if (row.draw != null)
                {
                    row.rect = Rect("Diagram", listRoot, new Vector2(0, y - row.height / 2), new Vector2(900, row.height));
                    Redraw(row);
                    y -= row.height + gap;
                    continue;
                }
                float height = rowHeight + (row.lines - 1) * lineHeight;
                var rect = Rect("Row", listRoot, new Vector2(0, y - height / 2), new Vector2(900, height));
                row.back = rect.gameObject.AddComponent<Image>();
                row.back.raycastTarget = false;
                row.view = Label(rect, "", Vector2.zero, new Vector2(870, height - 4), row.lines > 1 ? 22 : 25);
                row.view.alignment = TextAnchor.MiddleLeft;
                y -= height + gap;
            }
        }

        void Refresh()
        {
            for (int i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                if (row.draw != null) { Redraw(row); continue; }
                if (!row.view) continue;
                row.view.text = row.text();
                bool current = i == selected;
                row.back.color = current ? new Color(.17f, .32f, .47f) : row.Selectable ? new Color(.1f, .14f, .19f) : Color.clear;
                row.view.color = current ? Color.white : row.Selectable ? new Color(.9f, .93f, .96f) : new Color(.72f, .78f, .84f);
                if (row.adjust != null && current) row.view.text = "◀  " + row.view.text + "  ▶";
                else if (row.activate != null && current) row.view.text = "▶  " + row.view.text;
            }
        }

        void RefreshStatus()
        {
            if (!status) return;
            bool connected = session.CurrentInput.connected;
            string tracking = session.Display.Mode == RideDisplayMode.VR ? (session.HeadTracked ? "頭盔追蹤中" : "頭盔未追蹤") : "桌面模式";
            string input = InputNames[Mathf.Clamp((int)session.Settings.inputSource, 0, InputNames.Length - 1)];
            status.text = $"輸入：{input}　{(connected ? "已連接" : "未連接")}　|　{tracking}\n{session.Status}\n{message}";
            bool live = page == Page.Run || page == Page.Practice;
            if (!live) foreach (var row in rows) if (row.live) { live = true; break; }
            if (live) Refresh();
        }

        // ---- Flow ----
        void StartPractice()
        {
            var s = session.Settings;
            s.hapticTurnCues = s.hapticFrontCues = s.hapticBlindSpotCues = true;
            if (!session.Navigation) { message = "這個場景沒有導航資料，無法試乘。"; Rebuild(); return; }
            session.Navigation.Cancel();
            var pilot = session.Pilot;
            pilot.ConfigureTutorial();
            pilot.Prepare(true);
            if (!session.Navigation.CanLaunch)
            {
                pilot.Close("study_no_route");
                pilot.ClearFormal();
                session.Navigation.Cancel();
                message = "找不到可用的導航起點，請再按一次。";
                Rebuild();
                return;
            }
            condition = -1;
            counted = false;
            message = "";
            SetStage(0);
            session.Emit("study_practice_start", $"participant={participant}");
            runLog.Begin(participant, 0, "practice", 1, true, true, true);
            // Shown paused first: the helper can set eye height and comfort, then 開始騎行.
            ChangePage(Page.Practice);
        }

        void EndPractice()
        {
            session.Emit("study_practice_end", FormattableString.Invariant(
                $"participant={participant};stage={stage + 1};active_s={session.Pilot.ActiveSeconds:F1}"));
            runLog.End("practice_end");
            ClosePilot("practice_end");
            ChangePage(Page.Welcome);
        }

        void LaunchCondition(int index)
        {
            var c = Conditions[index];
            var s = session.Settings;
            s.hapticTurnCues = c.turn;
            s.hapticFrontCues = s.hapticBlindSpotCues = c.alert;
            if (session.Navigation) session.Navigation.Cancel();
            var pilot = session.Pilot;
            pilot.ConfigureFormal(index + 1, formalSeconds);
            pilot.Prepare(c.phone);
            if (c.phone && (!session.Navigation || !session.Navigation.CanLaunch))
            {
                pilot.Close("formal_no_route");
                pilot.ClearFormal();
                if (session.Navigation) session.Navigation.Cancel();
                message = "找不到可用的導航起點，請再按一次。";
                Rebuild();
                return;
            }
            condition = index;
            counted = false;
            message = "";
            session.Emit("formal_condition", FormattableString.Invariant(
                $"condition={index + 1};participant={participant};phone={c.phone};haptic_turn={c.turn};haptic_alert={c.alert};limit_s={formalSeconds};source=study"));
            runLog.Begin(participant, index + 1, ConditionKeys[index], completed[index] + 1, c.phone, c.turn, c.alert);
            page = Page.Run;
            BeginCountdown(FormalCountdown, c.phone, c.label, "請雙手握住把手，放開油門。\n倒數結束後自動開始。");
        }

        // Starts a prepared run, or resumes a paused one, after a countdown.
        void Resume()
        {
            var pilot = session.Pilot;
            if (!pilot.Engaged) return;
            if (pilot.Active) BeginCountdown(ResumeCountdown, false, "繼續騎行", "請雙手握住把手，放開油門。\n倒數結束後自動繼續。");
            else BeginCountdown(pilot.Tutorial ? PracticeCountdown : FormalCountdown, pilot.UsesRoute,
                pilot.Tutorial ? "試乘" : condition >= 0 ? Conditions[condition].label : "開始",
                "請雙手握住把手，放開油門。\n倒數結束後自動開始。");
        }

        void ClosePilot(string reason)
        {
            runLog?.End("closed_" + reason); // no-op when the run was already summarised
            forced?.Cancel(reason);
            session.Pilot.Close(reason);
            if (session.Navigation) session.Navigation.Cancel();
            session.ResetToStage(session.StageIndex);
            session.Pilot.ClearFormal();
        }

        void Demo(RideHapticCue cue)
        {
            message = "測試震動：" + session.Haptics.Cue(cue, "study_demo", force: true);
            Refresh();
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
            finally { Destroy(changed); }
        }

        static string OnOff(bool enabled) => enabled ? "開" : "關";

        // ---- Countdown ----
        void BeginCountdown(int seconds, bool navigation, string heading, string note)
        {
            HoldPico(false);
            countdownEnds = Time.realtimeSinceStartup + seconds;
            countdownNavigation = navigation;
            countdownTitle = heading;
            countdownNote = note;
            nextStartAttempt = 0;
            session.Emit("study_countdown", FormattableString.Invariant($"seconds={seconds};navigation={navigation};page={page}"));
            Rebuild();
        }

        void UpdateCountdown()
        {
            if (countdownEnds < 0) return;
            float now = Time.realtimeSinceStartup, left = countdownEnds - now;
            if (countdownDigits) countdownDigits.text = left > 0 ? Mathf.CeilToInt(left).ToString() : "0";
            if (left > 0 || now < nextStartAttempt) return;
            nextStartAttempt = now + .5f;
            if (countdownNavigation ? session.TryStartNavigation() : session.TryStart()) { countdownEnds = -1; return; }
            if (countdownStatus) countdownStatus.text = "等待中：" + session.Status;
            if (now - countdownEnds > 30)
            {
                countdownEnds = -1;
                message = "無法自動開始：" + session.Status;
                Rebuild();
            }
        }

        void CancelCountdown()
        {
            countdownEnds = -1;
            session.Emit("study_countdown_cancelled", $"page={page}");
            Rebuild(); // the prepared run stays; 開始騎行 starts it, 中止 or 結束試乘 drops it
        }

        // ---- Tutorial stages ----
        void SetStage(int index)
        {
            stage = Mathf.Clamp(index, 0, Stages.Length - 1);
            stageDone = fastSeen = false;
            reversed = 0;
            turnsBase = session.Navigation ? session.Navigation.TurnsTaken : 0;
            cuesBase = TurnCues;
            frontBase = FrontCues;
            blindBase = BlindCues;
            stageRideSeconds = 0;
            var pilot = session.Pilot;
            forced.Cancel("stage_change");
            session.Emit("study_stage", FormattableString.Invariant(
                $"participant={participant};stage={stage + 1};name={Stages[stage].name};active_s={pilot.ActiveSeconds:F1}"));
        }

        int TurnCues => session.Haptics ? session.Haptics.Sent(RideHapticCue.TurnLeft) + session.Haptics.Sent(RideHapticCue.TurnRight) : 0;
        int FrontCues => session.Haptics ? session.Haptics.Sent(RideHapticCue.FrontObstacle) : 0;
        int BlindCues => session.Haptics ? session.Haptics.Sent(RideHapticCue.BlindSpotLeft) + session.Haptics.Sent(RideHapticCue.BlindSpotRight) : 0;

        void UpdateStage()
        {
            var pilot = session.Pilot;
            if (!pilot.Engaged || !pilot.Tutorial) return;
            if (stage == 6) forced.Step(Time.deltaTime);
            if (stageDone) return;
            if (session.Model.speed > 1f) stageRideSeconds += Time.deltaTime;
            float speed = session.Model.speed, fast = FastKph / 3.6f;
            bool done = false;
            switch (stage)
            {
                case 0: done = speed >= fast; break;
                case 1:
                    if (speed >= fast) fastSeen = true;
                    done = fastSeen && session.CurrentInput.brake > .3f && speed < .3f;
                    break;
                case 2:
                    if (speed < 0) reversed += -speed * Time.deltaTime;
                    done = reversed >= ReverseMetres;
                    break;
                case 3: done = session.Navigation && session.Navigation.TurnsTaken > turnsBase; break;
                case 4: done = TurnCues > cuesBase && session.Navigation && session.Navigation.TurnsTaken > turnsBase; break;
                case 5: done = FrontCues > frontBase; break; // traffic gives this one by itself
                case 6:
                    done = BlindCues > blindBase || forced.Presented;
                    // Nobody passed the rider for a while: quietly send one scooter past.
                    if (!done && !forced.Active && stageRideSeconds >= ForcedFallbackSeconds) forced.BeginOvertake();
                    break;
            }
            if (!done) return;
            stageDone = true;
            session.Emit("study_stage_done", FormattableString.Invariant(
                $"participant={participant};stage={stage + 1};name={Stages[stage].name};active_s={pilot.ActiveSeconds:F1}"));
        }

        void BuildHelperHud()
        {
            var size = new Vector2(1400, 40);
            var root = Rect("Helper strip (PC window only)", null, Vector2.zero, size);
            helperCanvas = root.gameObject.AddComponent<Canvas>();
            helperCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
            helperCanvas.sortingOrder = 60;
            var scaler = root.gameObject.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1440, 810);
            scaler.matchWidthOrHeight = .5f;
            var strip = Rect("Strip", root, Vector2.zero, size);
            strip.anchorMin = strip.anchorMax = new Vector2(.5f, 1);
            strip.pivot = new Vector2(.5f, 1);
            strip.anchoredPosition = new Vector2(0, -4);
            var back = strip.gameObject.AddComponent<Image>();
            back.color = new Color(.1f, .08f, .02f, .9f);
            back.raycastTarget = false;
            helperText = Label(strip, "", Vector2.zero, size - new Vector2(20, 6), 19);
            helperText.color = new Color(1, .85f, .45f);
            helperCanvas.enabled = false;
        }

        void BuildPcCopy()
        {
            if (session.Display.Mode != RideDisplayMode.VR) return;
            pcTexture = new RenderTexture(1024, 1024, 16, RenderTextureFormat.ARGB32) { name = "Study panel (PC copy)", antiAliasing = 2 };
            pcTexture.Create();
            var eye = new GameObject("Study panel PC camera");
            eye.transform.SetParent(transform, false);
            pcCamera = eye.AddComponent<Camera>();
            pcCamera.enabled = false;
            pcCamera.orthographic = true;
            pcCamera.orthographicSize = 480 * .0012f; // half the panel height (960 units at 0.0012 m)
            pcCamera.aspect = 1;
            pcCamera.nearClipPlane = .01f;
            pcCamera.farClipPlane = .1f; // a thin slab around the panel: nothing else on its layer gets in
            pcCamera.cullingMask = 1 << 2;
            pcCamera.clearFlags = CameraClearFlags.SolidColor;
            pcCamera.backgroundColor = new Color(.035f, .05f, .07f, 1);
            pcCamera.depth = -20;
            pcCamera.stereoTargetEye = StereoTargetEyeMask.None;
            pcCamera.targetTexture = pcTexture;
            var data = pcCamera.GetUniversalAdditionalCameraData();
            data.allowXRRendering = false;
            data.renderPostProcessing = false;
            data.renderShadows = false;

            var root = Rect("Study panel (PC window copy)", null, Vector2.zero, new Vector2(10, 10));
            pcCanvas = root.gameObject.AddComponent<Canvas>();
            pcCanvas.renderMode = RenderMode.ScreenSpaceOverlay; // never reaches the headset
            pcCanvas.sortingOrder = 58;
            var scaler = root.gameObject.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1440, 810);
            scaler.matchWidthOrHeight = 1;
            var frame = Rect("Frame", root, Vector2.zero, new Vector2(700, 736));
            frame.anchorMin = frame.anchorMax = frame.pivot = new Vector2(1, .5f);
            frame.anchoredPosition = new Vector2(-12, -14);
            var back = frame.gameObject.AddComponent<Image>();
            back.color = new Color(.1f, .08f, .02f, .95f);
            back.raycastTarget = false;
            var caption = Label(frame, "頭盔裡的面板（電腦副本，受試者看到的是同一個）", new Vector2(0, 346), new Vector2(680, 30), 17);
            caption.color = new Color(1, .85f, .45f);
            var image = Rect("Panel image", frame, new Vector2(0, -16), new Vector2(690, 690)).gameObject.AddComponent<RawImage>();
            image.texture = pcTexture;
            image.raycastTarget = false;
            pcCanvas.enabled = false;
        }

        void ShowPcCopy(bool show)
        {
            if (!pcCamera) return;
            if (show) AimPcCamera();
            pcCamera.enabled = show;
            pcCanvas.enabled = show;
        }

        // The capture camera sits just in front of the panel, looking at it head-on.
        void AimPcCamera()
        {
            if (!pcCamera || !canvas) return;
            var panelPose = canvas.transform;
            pcCamera.transform.SetPositionAndRotation(panelPose.position - panelPose.forward * .05f, panelPose.rotation);
        }

        void UpdateHelperHud()
        {
            if (!helperCanvas || Time.unscaledTime < nextHelper) return;
            nextHelper = Time.unscaledTime + .2f;
            var pilot = session.Pilot;
            string text = "";
            if (pilot.Engaged && pilot.Tutorial)
            {
                var s = Stages[stage];
                text = $"操作者資訊（受試者看不到）　關卡 {stage + 1} {s.name}{(stageDone ? " ✓" : "")}　速度 {session.Model.speed * 3.6f:0} km/h";
                if (stage == 5) text += $"　前方警示 {FrontCues - frontBase} 次";
                else if (stage == 6) text += $"　側後警示 {BlindCues - blindBase} 次" + (forced.Status.Length > 0 ? "　|　" + forced.Status : "");
            }
            else if (pilot.Engaged && condition >= 0)
                text = $"操作者資訊（受試者看不到）　{Conditions[condition].label}　{RideExperimentPilot.TimeLabel(pilot.ActiveSeconds)} / {RideExperimentPilot.TimeLabel(pilot.LimitSeconds)}　事件 {pilot.Presented}　碰撞 {runLog.Collisions}　錯轉 {runLog.WrongTurns}/{runLog.Decisions} 路口　速度 {session.Model.speed * 3.6f:0} km/h";
            var telemetry = session.telemetry;
            if (!telemetry || !string.IsNullOrEmpty(telemetry.Error))
                text = "⚠ 紀錄已停止（" + (telemetry ? telemetry.Error : "沒有紀錄元件") + "）：請記下時間，關掉程式重開。" + (text.Length > 0 ? "　" + text : "");
            helperText.text = text;
            helperCanvas.enabled = text.Length > 0;
        }

        void UpdateHud()
        {
            if (!hudCanvas) return;
            var pilot = session.Pilot;
            bool visible = !IsOpen && session.Running && pilot.Engaged && pilot.Tutorial;
            if (!visible) { if (hudCanvas.enabled) hudCanvas.enabled = false; return; }
            if (!hudCanvas.enabled || Time.unscaledTime >= nextHud)
            {
                nextHud = Time.unscaledTime + .2f;
                var s = Stages[stage];
                hudText.text = $"{stage + 1}／{Stages.Length}　{s.name}：{s.hud}" + (stageDone ? "　✓" : "");
                hudText.color = stageDone ? new Color(.6f, 1, .7f) : Color.white;
            }
            hudCanvas.enabled = true;
        }

        // ---- Helpers ----
        Text Label(Transform parent, string value, Vector2 position, Vector2 size, int fontSize)
        {
            var text = Rect("Label", parent, position, size).gameObject.AddComponent<Text>();
            text.font = font; text.fontSize = fontSize; text.text = value; text.color = Color.white;
            text.alignment = TextAnchor.MiddleCenter; text.raycastTarget = false;
            text.supportRichText = true;
            return text;
        }

        static RectTransform Rect(string name, Transform parent, Vector2 position, Vector2 size)
        {
            var rect = new GameObject(name, typeof(RectTransform)).GetComponent<RectTransform>();
            rect.gameObject.layer = 2; rect.SetParent(parent, false); rect.sizeDelta = size; rect.anchoredPosition = position;
            return rect;
        }

        void OnDestroy()
        {
            if (canvas) Destroy(canvas.gameObject);
            if (hudCanvas) Destroy(hudCanvas.gameObject);
            if (cueCanvas) Destroy(cueCanvas.gameObject);
            if (helperCanvas) Destroy(helperCanvas.gameObject);
            if (pcCanvas) Destroy(pcCanvas.gameObject);
            if (pcCamera) { pcCamera.targetTexture = null; Destroy(pcCamera.gameObject); }
            if (pcTexture) { pcTexture.Release(); Destroy(pcTexture); }
            if (session && session.Haptics) session.Haptics.CueShown -= OnCueShown;
            runLog?.Dispose();
            if (overlayMaterial) Destroy(overlayMaterial);
            if (font) Destroy(font);
        }
    }
}
