using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;

namespace AIT.Riding
{
    // Participant flow of the formal study, run by the on-site helper from the PC keyboard
    // only (the Unity window must have focus): Esc opens the panel (pausing the ride) and
    // closes it again (3 s countdown, then the ride resumes), ↑↓ pick a row, ←→ adjust a
    // value, Enter confirms. The rider never needs a controller.
    //   Welcome    → participant number, start the practice ride.
    //   Practice   → one open-ended rolling-navigation ride with all haptics on and no mixed
    //                events. Eight stages, each with a small task the ride can detect
    //                (✓ on the panel and on a one-line strip at the bottom of the view);
    //                the helper advances with 下一關 after the rider confirms. Comfort and
    //                camera rows sit on the same panel: adjust, close, ask, repeat.
    //   Conditions → conditions 1–5 with the count of completed runs; Enter starts a 10 s
    //                countdown, the run ends by itself at the time limit and comes back here.
    // The developer menu (RideSetupUI) stays dormant in this build; F2 brings it up for
    // handlebar calibration and F2 returns here.
    public sealed class RideStudyUI : MonoBehaviour
    {
        enum Page { Welcome, Practice, Conditions, Run, Finished }
        const float VrTextPixelsPerUnit = 3;
        const int FormalCountdown = 10, PracticeCountdown = 5, ResumeCountdown = 3;
        const float FastKph = 15, ReverseMetres = 2;
        static readonly (string label, bool phone, bool turn, bool alert)[] Conditions =
        {
            ("1 自由騎行（基準）", false, false, false),
            ("2 手機導航", true, false, false),
            ("3 手機導航＋轉向震動", true, true, false),
            ("4 自由騎行＋緊急警示", false, false, true),
            ("5 手機導航＋轉向＋警示", true, true, true),
        };
        static readonly (string name, string task, string hud)[] Stages =
        {
            ("油門", "輕催油門，把速度催到 15 km/h。", "催到 15 km/h"),
            ("煞車", "騎到 15 km/h 以上，再用煞車把車停下來。", "從 15 km/h 煞停"),
            ("倒退", "按住倒退鍵，往後退 2 公尺。", "倒退 2 m"),
            ("手機導航", "照手機畫面的指示騎，完成一個轉彎。", "照手機完成一個轉彎"),
            ("轉向震動", "轉彎前把手會震：左轉左邊震、右轉右邊震。完成一次有震動的轉彎。", "震動後完成轉彎"),
            ("前方警示", "系統會安排前車突然急煞；快撞上時把手會發出警示震動。跟著前車騎，體驗一次。", "等前車急煞"),
            ("側後警示", "系統會安排一台機車從後方超車；看後照鏡確認，被超車那一側的把手會震。體驗一次。", "等後方超車"),
            ("試乘完成", "試乘結束。按 Esc 開面板，選「結束試乘，進入正式實驗」。", "試乘完成，請開面板"),
        };
        static readonly string[] ComfortNames = { "穩定地平線", "車身直立", "減少鏡頭傾斜" };

        sealed class Row
        {
            public Func<string> text;
            public Action<int> adjust;
            public Action activate;
            public int lines = 1;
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
        Page page;
        string message = "";
        bool anchored, practiced, counted;
        float nextStatus;
        int openedFrame = -1;
        int participant = 1, formalSeconds = 300, condition = -1;
        readonly int[] completed = new int[Conditions.Length];
        // Tutorial stage state.
        int stage;
        bool stageDone, fastSeen;
        float reversed;
        int turnsBase, cuesBase, leadBase, blindBase;
        // Countdown before any (re)start: the rider grips the handlebar, then the session
        // starts by itself; retries twice a second while the throttle is held or blocks load.
        float countdownEnds = -1, nextStartAttempt;
        bool countdownNavigation;
        string countdownTitle = "", countdownNote = "";
        Canvas hudCanvas;
        Text hudText;
        float nextHud;

        public bool IsOpen { get; private set; }

        internal void Configure(RideTestSession owner)
        {
            session = owner;
            font = Font.CreateDynamicFontFromOSFont(new[] { "Microsoft JhengHei", "Arial" }, 32);
            BuildCanvas();
            BuildHud();
        }

        void Start() => Open();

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
            var size = new Vector2(960, 900);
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
                scaler.referenceResolution = new Vector2(1000, 940);
                scaler.matchWidthOrHeight = 1;
            }
            panel = Rect("Panel", root.transform, Vector2.zero, size);
            panel.gameObject.AddComponent<Image>().color = new Color(.035f, .05f, .07f, .98f);
            title = Label(panel, "受試者模式", new Vector2(0, 410), new Vector2(900, 56), 36);
            status = Label(panel, "", new Vector2(0, 352), new Vector2(900, 60), 21);
            status.color = new Color(.8f, .86f, .92f);
            listRoot = Rect("Rows", panel, new Vector2(0, -20), new Vector2(920, 700));
            hint = Label(panel, "Esc 開／關面板　↑↓ 選項　←→ 調整　Enter 確認", new Vector2(0, -420), new Vector2(900, 40), 22);
            hint.color = new Color(.65f, .72f, .8f);
            root.SetActive(false);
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
            if (hudCanvas)
                foreach (var graphic in hudCanvas.GetComponentsInChildren<Graphic>(true))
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
                }
            }
            else if (pilot.Engaged) page = Page.Run;
            else page = practiced ? Page.Conditions : Page.Welcome;
            IsOpen = true;
            openedFrame = Time.frameCount;
            anchored = false;
            canvas.gameObject.SetActive(true);
            Rebuild();
            PositionPanel();
        }

        public void Close()
        {
            IsOpen = false;
            countdownEnds = -1;
            if (canvas) canvas.gameObject.SetActive(false);
        }

        // ---- Input ----
        void Update()
        {
            if (session.Running) UpdateStage();
            UpdateHud();
            var keyboard = Keyboard.current;
            if (keyboard == null) return;
            bool escape = keyboard.escapeKey.wasPressedThisFrame;
            if (!IsOpen)
            {
                if (escape && session.Running && !(session.SetupUI && session.SetupUI.IsOpen)) session.Pause("Study panel");
                return;
            }
            if (openedFrame == Time.frameCount) return; // the key that opened the panel
            if (countdownEnds >= 0)
            {
                if (escape) CancelCountdown();
                else UpdateCountdown();
                return;
            }
            if (escape) { if (page == Page.Practice || page == Page.Run) Resume(); return; }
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
            try { rows[selected].adjust(direction); }
            catch (Exception e) { message = e.Message; Debug.LogWarning(e.Message); }
            Refresh();
        }

        void Activate()
        {
            if (selected < 0 || selected >= rows.Count || rows[selected].activate == null) return;
            try { rows[selected].activate(); }
            catch (Exception e) { message = e.Message; Debug.LogWarning(e.Message); Refresh(); }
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
            hint.text = countdownEnds >= 0 ? "Esc 取消倒數" : "Esc 開／關面板　↑↓ 選項　←→ 調整　Enter 確認";
            title.text = countdownEnds >= 0 ? countdownTitle : page switch
            {
                Page.Welcome => "受試者模式",
                Page.Practice => "試乘",
                Page.Conditions => "正式實驗",
                Page.Run => condition >= 0 ? Conditions[condition].label : "正式實驗",
                Page.Finished => "本趟結束",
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
            AddRow(() => "開始試乘", activate: StartPractice);
            AddRow(() => "跳過試乘，直接進入正式實驗", activate: () => { practiced = true; page = Page.Conditions; Rebuild(); });
            AddRow(() => "受試者坐好、戴好頭盔後再開始。開始前請確認下方狀態：把手已連接、頭盔追蹤中。", lines: 2);
        }

        void BuildPractice()
        {
            var s = Stages[stage];
            AddRow(() => $"關卡 {stage + 1}／{Stages.Length}　{s.name}" + (stageDone ? "　✓ 已完成" : ""));
            AddRow(() => s.task, lines: 2);
            AddRow(() => "繼續騎行", activate: Resume);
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
            AddRow(() => "── 舒適度與鏡頭（改完選「繼續騎行」，問受試者感覺）──");
            var settings = session.Settings;
            AddRow(() => $"眼睛高度　{settings.seatedEyePosition.y:0.00} m", adjust: d => ChangeEye(1, d));
            AddRow(() => $"眼睛前後　{settings.seatedEyePosition.z:0.00} m", adjust: d => ChangeEye(2, d));
            AddRow(() => $"舒適模式　{ComfortNames[(int)settings.comfortMode]}", adjust: d =>
            {
                settings.comfortMode = (RideComfortMode)(((int)settings.comfortMode + d + 3) % 3);
                session.Emit("comfort", settings.comfortMode.ToString());
            });
            AddRow(() => $"身體傾斜上限　{settings.maximumBodyLeanDegrees:0}°", adjust: d =>
                settings.maximumBodyLeanDegrees = Mathf.Clamp(settings.maximumBodyLeanDegrees + 3 * d, 0, 30));
            AddRow(() => $"騎乘時縮小周邊視野　{(settings.vignetteEnabled ? "開" : "關")}", adjust: d => settings.vignetteEnabled = !settings.vignetteEnabled);
            AddRow(() => "重新置中（受試者坐正、看正前方時按）", activate: () => { session.Calibrate(); PositionPanel(); message = session.Status; Refresh(); });
            AddRow(() => "結束試乘，進入正式實驗", activate: EndPractice);
        }

        void BuildConditions()
        {
            AddRow(() => $"受試者編號　　{participant}", adjust: d => participant = Mathf.Clamp(participant + d, 1, 999));
            AddRow(() => $"每趟時間　　{RideExperimentPilot.TimeLabel(formalSeconds)}", adjust: d => formalSeconds = Mathf.Max(60, formalSeconds + 30 * d));
            for (int i = 0; i < Conditions.Length; i++)
            {
                int index = i;
                var c = Conditions[i];
                string detail = $"{(c.phone ? "手機導航" : "無導航")} · 轉向震動{(c.turn ? "開" : "關")} · 警示{(c.alert ? "開" : "關")}";
                AddRow(() => $"{c.label}　　已完成 {completed[index]} 次\n<size=19>{detail}</size>", activate: () => LaunchCondition(index), lines: 2);
            }
            AddRow(() => "回到試乘", activate: StartPractice);
        }

        void BuildRun()
        {
            var pilot = session.Pilot;
            AddRow(() => $"已騎 {RideExperimentPilot.TimeLabel(pilot.ActiveSeconds)} / {RideExperimentPilot.TimeLabel(pilot.LimitSeconds)}");
            AddRow(() => "繼續騎行", activate: Resume);
            AddRow(() => "中止本趟，回到條件列表（不計入完成次數）", activate: () =>
            {
                session.Emit("study_run_abort", FormattableString.Invariant(
                    $"participant={participant};condition={condition + 1};active_s={pilot.ActiveSeconds:F1}"));
                ClosePilot("operator_end");
                page = Page.Conditions;
                Rebuild();
            });
        }

        void BuildFinished()
        {
            var pilot = session.Pilot;
            string label = condition >= 0 ? Conditions[condition].label : "本趟";
            AddRow(() => $"{label}　完成　{pilot.Result}");
            AddRow(() => "可以先讓受試者休息、填表單。", lines: 1);
            AddRow(() => "回到條件列表", activate: () => { ClosePilot("run_complete"); page = Page.Conditions; Rebuild(); });
        }

        void BuildCountdown()
        {
            Label(listRoot, countdownNote, new Vector2(0, 230), new Vector2(880, 90), 28);
            countdownDigits = Label(listRoot, "", new Vector2(0, 40), new Vector2(400, 180), 130);
            countdownStatus = Label(listRoot, "", new Vector2(0, -110), new Vector2(880, 60), 23);
            countdownStatus.color = new Color(1, .79f, .33f);
            UpdateCountdown();
        }

        Row AddRow(Func<string> text, Action<int> adjust = null, Action activate = null, int lines = 1)
        {
            var row = new Row { text = text, adjust = adjust, activate = activate, lines = lines };
            rows.Add(row);
            return row;
        }

        void Layout()
        {
            const float rowHeight = 44, lineHeight = 30, gap = 4;
            float y = 340;
            foreach (var row in rows)
            {
                float height = rowHeight + (row.lines - 1) * lineHeight;
                var rect = Rect("Row", listRoot, new Vector2(0, y - height / 2), new Vector2(900, height));
                row.back = rect.gameObject.AddComponent<Image>();
                row.back.raycastTarget = false;
                row.view = Label(rect, "", Vector2.zero, new Vector2(870, height - 4), row.lines > 1 ? 23 : 26);
                row.view.alignment = TextAnchor.MiddleLeft;
                y -= height + gap;
            }
        }

        void Refresh()
        {
            for (int i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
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
            status.text = $"把手（{session.Settings.inputSource}）：{(connected ? "已連接" : "未連接")}　|　{tracking}\n{session.Status}\n{message}";
            if (page == Page.Run || page == Page.Practice) Refresh();
        }

        // ---- Flow ----
        void StartPractice()
        {
            var s = session.Settings;
            s.hapticTurnCues = s.hapticFrontCues = s.hapticBlindSpotCues = true;
            if (session.Navigation) session.Navigation.Cancel();
            var pilot = session.Pilot;
            if (!session.Navigation) { message = "這個場景沒有導航資料，無法試乘。"; Rebuild(); return; }
            pilot.ConfigureTutorial();
            pilot.Prepare(true);
            if (!session.Navigation.CanLaunch)
            {
                pilot.Close("study_no_route");
                pilot.ClearFormal();
                if (session.Navigation) session.Navigation.Cancel();
                message = "找不到可用的導航起點，請再按一次。";
                Rebuild();
                return;
            }
            practiced = true;
            condition = -1;
            counted = false;
            message = "";
            SetStage(0);
            session.Emit("study_practice_start", $"participant={participant}");
            page = Page.Practice;
            BeginCountdown(PracticeCountdown, true, "試乘", "請雙手握住把手，放開油門。\n倒數結束後自動開始。");
        }

        void EndPractice()
        {
            session.Emit("study_practice_end", FormattableString.Invariant(
                $"participant={participant};stage={stage + 1};active_s={session.Pilot.ActiveSeconds:F1}"));
            ClosePilot("practice_end");
            page = Page.Conditions;
            message = "";
            Rebuild();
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
            if (c.phone && !session.Navigation.CanLaunch)
            {
                pilot.Close("formal_no_route");
                pilot.ClearFormal();
                session.Navigation.Cancel();
                message = "找不到可用的導航起點，請再按一次。";
                Rebuild();
                return;
            }
            condition = index;
            counted = false;
            message = "";
            session.Emit("formal_condition", FormattableString.Invariant(
                $"condition={index + 1};participant={participant};phone={c.phone};haptic_turn={c.turn};haptic_alert={c.alert};limit_s={formalSeconds};source=study"));
            page = Page.Run;
            BeginCountdown(FormalCountdown, c.phone, c.label, "請雙手握住把手，放開油門。\n倒數結束後自動開始。");
        }

        void Resume() => BeginCountdown(ResumeCountdown, false, "繼續騎行", "請雙手握住把手，放開油門。\n倒數結束後自動繼續。");

        void ClosePilot(string reason)
        {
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

        // ---- Countdown ----
        void BeginCountdown(int seconds, bool navigation, string heading, string note)
        {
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
            var pilot = session.Pilot;
            if (!pilot.Active)
            {
                // Never started: drop the prepared run so the list does not show a ghost run.
                ClosePilot("countdown_cancelled");
                page = page == Page.Practice ? Page.Welcome : Page.Conditions;
                if (page == Page.Welcome) practiced = false;
            }
            Rebuild();
        }

        // ---- Tutorial stages ----
        void SetStage(int index)
        {
            stage = Mathf.Clamp(index, 0, Stages.Length - 1);
            stageDone = fastSeen = false;
            reversed = 0;
            turnsBase = session.Navigation ? session.Navigation.TurnsTaken : 0;
            cuesBase = TurnCues;
            var pilot = session.Pilot;
            leadBase = pilot.LeadPresented;
            blindBase = pilot.BlindSpotPresented;
            pilot.TutorialLead = stage == 5;
            pilot.TutorialBlind = stage == 6;
            session.Emit("study_stage", FormattableString.Invariant(
                $"participant={participant};stage={stage + 1};name={Stages[stage].name};active_s={pilot.ActiveSeconds:F1}"));
        }

        int TurnCues => session.Haptics ? session.Haptics.Sent(RideHapticCue.TurnLeft) + session.Haptics.Sent(RideHapticCue.TurnRight) : 0;

        void UpdateStage()
        {
            var pilot = session.Pilot;
            if (!pilot.Engaged || !pilot.Tutorial || stageDone) return;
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
                case 5: done = pilot.LeadPresented > leadBase; break;
                case 6: done = pilot.BlindSpotPresented > blindBase; break;
            }
            if (!done) return;
            stageDone = true;
            session.Emit("study_stage_done", FormattableString.Invariant(
                $"participant={participant};stage={stage + 1};name={Stages[stage].name};active_s={pilot.ActiveSeconds:F1}"));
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
            if (overlayMaterial) Destroy(overlayMaterial);
            if (font) Destroy(font);
        }
    }
}
