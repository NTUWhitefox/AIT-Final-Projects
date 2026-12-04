using System;
using System.Linq;
using AIT.Riding.Authoring;
using UnityEditor;
using UnityEngine;

namespace AIT.Riding.Editor
{
    public sealed partial class DistrictEditorWindow
    {
        enum PaintTool { Line, StopLine, Box, Crosswalk, Symbol }
        static readonly string[] PaintTools = { "縱向線", "停止線", "停等區", "斑馬線", "箭頭／標字" };
        static readonly string[] StrokeNames = { "沒有線", "實線", "虛線" };
        static readonly string[] PaintColours = { "白", "黃", "紅" };
        static readonly string[] MarkNames = { "停止線", "機慢車停等區", "直行", "左轉", "右轉", "直行兼左轉", "直行兼右轉", "慢", "停", "斑馬線" };
        static readonly string[] SymbolNames = MarkNames.Skip(2).Take((int)DistrictMarkKind.Crosswalk - 2).ToArray();
        PaintTool paintTool;
        int paintTrack, selectedRange;
        string selectedMark;
        bool layingRange;
        float? rangeStart;
        DistrictLineStyle newStyle;
        DistrictSurfaceMark stamp;

        DistrictGeometry.Road MarkingRoad => geometry.roads.Find(road => road.street.id == selectedRoad);

        void ShowMarkings()
        {
            var road = MarkingRoad;
            if (road == null)
            {
                PanelLabel("在 Scene View 點道路以編輯標線。", EditorStyles.wordWrappedLabel);
                return;
            }
            PanelLabel($"{road.street.id}　{road.street.start} → {road.street.end}　{road.curve.Length:F1} m", EditorStyles.boldLabel);
            var next = (PaintTool)PanelToolbar((int)paintTool, PaintTools);
            if (paintTool != next)
            {
                paintTool = next;
                CancelMarkPlacement();
            }
            if (paintTool == PaintTool.Line) ShowLines(road);
            else ShowSurfaceMarks(road);
        }

        void ShowLines(DistrictGeometry.Road road)
        {
            var street = road.street;
            int[] tracks = DistrictMarkings.Tracks(street).ToArray();
            if (!tracks.Contains(paintTrack)) paintTrack = tracks[0];
            int track = PanelIntPopup("選擇分界", paintTrack, tracks.Select(TrackLabel).ToArray(), tracks);
            if (track != paintTrack)
            {
                paintTrack = track;
                selectedRange = 0;
                CancelMarkPlacement();
                SceneView.RepaintAll();
            }

            var ranges = MarkedRanges(road);
            if (layingRange)
            {
                newStyle = StyleFields(newStyle);
                PanelNotice(rangeStart.HasValue ? "在道路上點區段終點。" : "在道路上點區段起點。", MessageType.Info);
                if (PanelButton("取消放置")) CancelMarkPlacement();
                return;
            }

            DistrictLineMark selected = null;
            if (ranges.Length > 0)
            {
                selectedRange = Mathf.Clamp(selectedRange, 1, ranges.Length);
                int choice = PanelPopup("區段", selectedRange - 1, ranges.Select(mark => $"{mark.from:F1}–{mark.to:F1} m").ToArray()) + 1;
                if (choice != selectedRange)
                {
                    selectedRange = choice;
                    SceneView.RepaintAll();
                }
                selected = ranges[selectedRange - 1];
                EditorGUI.BeginChangeCheck();
                var style = StyleFields(selected.style);
                float start = PanelFloat("起點 (m)", selected.from);
                float end = PanelFloat("終點 (m)", selected.to);
                if (EditorGUI.EndChangeCheck())
                    Edit("調整標線區段", () => UpdateSelectedRange(road, start, end, style));
            }
            else
            {
                selectedRange = 0;
                PanelNotice("這條分界目前沒有標線。", MessageType.None);
            }

            using (new EditorGUILayout.HorizontalScope())
            {
                if (PanelButton("新增區段"))
                {
                    layingRange = true;
                    rangeStart = null;
                    newStyle = selected?.style ?? DistrictMarkings.DefaultStyle(street, paintTrack);
                }
                if (selected != null && PanelButton("刪除區段"))
                    Edit("刪除標線區段", () => UpdateSelectedRange(road, selected.from, selected.to, default));
            }
        }

        static string TrackLabel(int track)
        {
            if (track == DistrictMarkings.LeftEdge) return "左路緣";
            if (track == DistrictMarkings.RightEdge) return "右路緣";
            if (track == 0) return "中心分向線";
            return $"{(track < 0 ? "左" : "右")}側第 {Mathf.Abs(track)} 條車道分界";
        }

        DistrictLineStyle StyleFields(DistrictLineStyle style)
        {
            style.first = (DistrictStroke)PanelPopup("線型", (int)style.first, StrokeNames);
            if (style.first == DistrictStroke.None)
            {
                style.second = DistrictStroke.None;
                return style;
            }
            style.colour = (DistrictPaintColour)PanelPopup("顏色", (int)style.colour, PaintColours);
            style.second = (DistrictStroke)PanelPopup("第二條", (int)style.second, StrokeNames);
            style.width = Mathf.Clamp(PanelFloat("線寬 (m)", style.width), .025f, 1);
            if (style.second != DistrictStroke.None)
                style.separation = Mathf.Clamp(PanelFloat("雙線淨距 (m)", style.separation), .02f, 1);
            if (style.first == DistrictStroke.Dashed || style.second == DistrictStroke.Dashed)
            {
                style.dash = Mathf.Max(.05f, PanelFloat("虛線長 (m)", style.dash));
                style.gap = Mathf.Max(.05f, PanelFloat("虛線空隙 (m)", style.gap));
            }
            return style;
        }

        void ShowSurfaceMarks(DistrictGeometry.Road road)
        {
            var street = road.street;
            if (stamp != null)
            {
                DrawSurfaceFields(road, stamp, placing: true);
                PanelNotice("在道路上點標線位置。", MessageType.Info);
                if (PanelButton("取消放置")) CancelMarkPlacement();
                return;
            }

            var marks = street.surfaceMarks.Where(mark => PaintCategory(mark.kind) == paintTool).ToArray();
            var current = Array.FindIndex(marks, mark => mark.id == selectedMark);
            if (current < 0 && marks.Length > 0) current = 0;
            if (marks.Length > 0)
            {
                int index = PanelPopup("已有標線", current,
                    marks.Select(mark => $"{MarkNames[(int)mark.kind]}　{DistrictPaintGeometry.Locate(road, mark).station:F1} m").ToArray());
                var original = marks[index];
                selectedMark = original.id;
                var edited = original.Copy();
                EditorGUI.BeginChangeCheck();
                DrawSurfaceFields(road, edited, placing: false);
                if (EditorGUI.EndChangeCheck())
                    Edit("調整路面標線", () => street.surfaceMarks[street.surfaceMarks.IndexOf(original)] = edited);
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (PanelButton("複製並放置"))
                    {
                        stamp = edited.Copy();
                        stamp.id = Guid.NewGuid().ToString("N");
                        DistrictMarkings.UnlinkBox(stamp, DistrictMarkings.LinkedStop(street, stamp));
                    }
                    if (PanelButton("刪除這個標線"))
                        Edit("刪除路面標線", () => DistrictMarkings.RemoveSurfaceMark(street, original));
                }
            }
            if (PanelButton("新增並在圖上放置"))
            {
                var kind = paintTool switch
                {
                    PaintTool.StopLine => DistrictMarkKind.StopLine,
                    PaintTool.Box => DistrictMarkKind.ScooterBox,
                    PaintTool.Crosswalk => DistrictMarkKind.Crosswalk,
                    _ => DistrictMarkKind.Straight
                };
                stamp = DistrictSurfaceMark.Create(kind, 0, true);
                if (paintTool != PaintTool.Symbol) stamp.lanes = Mathf.Max(1, street.LaneCount / 2);
            }
        }

        static PaintTool PaintCategory(DistrictMarkKind kind) => kind switch
        {
            DistrictMarkKind.StopLine => PaintTool.StopLine,
            DistrictMarkKind.ScooterBox => PaintTool.Box,
            DistrictMarkKind.Crosswalk => PaintTool.Crosswalk,
            _ => PaintTool.Symbol
        };

        void DrawSurfaceFields(DistrictGeometry.Road road, DistrictSurfaceMark mark, bool placing)
        {
            bool symbol = PaintCategory(mark.kind) == PaintTool.Symbol;
            bool box = mark.kind == DistrictMarkKind.ScooterBox;
            bool crossing = mark.kind == DistrictMarkKind.Crosswalk;
            if (symbol) mark.kind = (DistrictMarkKind)(2 + PanelPopup("圖樣", (int)mark.kind - 2, SymbolNames));
            if (box)
            {
                var lines = road.street.surfaceMarks.Where(item => item.kind == DistrictMarkKind.StopLine).ToArray();
                int index = 1 + Array.FindIndex(lines, line => line.id == mark.stopLine);
                int choice = PanelPopup("共用停止線", index,
                    lines.Select(line => $"{line.station:F1} m · {(line.forward ? "順向" : "逆向")}").Prepend("獨立放置").ToArray());
                if (choice != index)
                {
                    var line = choice > 0 ? lines[choice - 1] : null;
                    if (line == null) DistrictMarkings.UnlinkBox(mark, lines[index - 1]);
                    else
                    {
                        mark.stopLine = line.id;
                        mark.station = line.station;
                    }
                }
            }
            bool linked = DistrictMarkings.LinkedStop(road.street, mark) != null;
            using (new EditorGUI.DisabledScope(linked))
            {
                if (!placing) mark.station = Mathf.Clamp(PanelFloat("位置 (m)", mark.station), 0, road.curve.Length);
                if (!crossing)
                {
                    mark.forward = PanelPopup("來向", mark.forward ? 0 : 1, new[] { "起點 → 終點", "終點 → 起點" }) == 0;
                    int available = Mathf.Max(1, road.street.LaneCount / 2);
                    mark.lane = Mathf.Clamp(PanelInt("車道（由內往外）", mark.lane), 1, available);
                    if (!symbol) mark.lanes = Mathf.Clamp(PanelInt("涵蓋車道數", mark.lanes), 1, available - mark.lane + 1);
                }
                mark.offset = PanelFloat("橫向偏移 (m)", mark.offset);
                mark.angle = PanelFloat("旋轉角度 (°)", mark.angle);
            }
            mark.width = Mathf.Max(0, PanelFloat(crossing ? "跨越寬度 (m，0 自動)" : "寬度 (m，0 為車道寬)", mark.width));
            if (symbol || box || crossing) mark.length = Mathf.Max(.1f, PanelFloat("縱深 (m)", mark.length));
            if (!symbol) mark.strokeWidth = Mathf.Clamp(PanelFloat(crossing ? "白條寬度 (m)" : "線寬 (m)", mark.strokeWidth), .04f, 1);
            if (crossing) mark.stripeGap = Mathf.Max(.05f, PanelFloat("白條間距 (m)", mark.stripeGap));
            if (box)
            {
                mark.borders = PanelMask("繪製邊線", mark.borders, new[] { "前", "後", "左", "右" }) & 15;
                mark.symbol = PanelToggle("機車圖示", mark.symbol);
            }
        }

        void ClickMarkings(Vector2 point)
        {
            var road = MarkingRoad;
            if (layingRange || stamp != null)
            {
                if (road == null) { CancelMarkPlacement(); return; }
                var nearest = road.curve.Nearest(point);
                if (Vector2.Distance(nearest.point, point) > nearest.width / 2 + .8f)
                { message = "請在目前選取的道路上放置。"; return; }
                float station = Mathf.Clamp(nearest.distance, road.sections[0].distance, road.sections[^1].distance);
                if (stamp != null)
                {
                    stamp.station = stamp.kind == DistrictMarkKind.Crosswalk ? nearest.distance :
                        DistrictMarkings.LinkedStop(road.street, stamp)?.station ?? station;
                    var mark = stamp;
                    Edit("放置路面標線", () => road.street.surfaceMarks.Add(mark));
                    selectedMark = mark.id;
                    CancelMarkPlacement();
                }
                else if (!rangeStart.HasValue) rangeStart = station;
                else if (Mathf.Abs(rangeStart.Value - station) < .05f) message = "起點和終點請相隔至少 0.05 m。";
                else
                {
                    var mark = new DistrictLineMark { track = paintTrack, style = newStyle };
                    SetRange(mark, road.curve.Length, rangeStart.Value, station);
                    Edit(DistrictMarkings.HasPaint(mark.style) ? "新增標線區段" : "清除區間標線",
                        () => DistrictMarkings.ReplaceSpan(road.street, mark, road.curve.Length));
                    selectedRange = Array.IndexOf(MarkedRanges(road), mark) + 1;
                    CancelMarkPlacement();
                }
                return;
            }
            if (paintTool == PaintTool.StopLine && TrySelectStopLine(point)) return;
            if (paintTool == PaintTool.Crosswalk && TrySelectRoadMark(point, DistrictMarkKind.Crosswalk)) return;
            if (!PickRoad(point, out var selected, out _)) return;
            if (selectedRoad != selected.street.id)
            {
                ClearSelection();
                selectedRoad = selected.street.id;
                selectedRange = 0;
                selectedMark = null;
            }
        }

        static void SetRange(DistrictLineMark range, float length, float a, float b)
        {
            range.from = Mathf.Clamp(Mathf.Min(a, b), 0, Mathf.Max(0, length - .05f));
            range.to = Mathf.Clamp(Mathf.Max(a, b), range.from + .05f, length);
        }

        DistrictLineMark[] MarkedRanges(DistrictGeometry.Road road) =>
            DistrictMarkings.PaintedSections(road.street, paintTrack, road.curve.Length);

        void UpdateSelectedRange(DistrictGeometry.Road road, float start, float end, DistrictLineStyle style)
        {
            var street = road.street;
            var ranges = DistrictMarkings.EditTrack(street, paintTrack, road.curve.Length);
            int index = selectedRange - 1;
            if (index < 0 || index >= ranges.Length) return;
            var mark = ranges[index];
            if (!DistrictMarkings.HasPaint(style))
            {
                street.lineMarks.Remove(mark);
                selectedRange = Mathf.Min(selectedRange, ranges.Length - 1);
                return;
            }
            float lower = index == 0 ? 0 : Mathf.Min(road.curve.Length, ranges[index - 1].to);
            float upper = index + 1 == ranges.Length ? road.curve.Length : Mathf.Min(road.curve.Length, ranges[index + 1].from);
            float minimum = Mathf.Min(.05f, upper - lower);
            mark.from = Mathf.Clamp(start, lower, upper - minimum);
            mark.to = Mathf.Clamp(end, mark.from + minimum, upper);
            mark.style = style;
        }

        void DrawMarkingGuide(Vector2? pointer)
        {
            var road = MarkingRoad;
            if (road == null) return;
            Handles.color = Selected;
            if (paintTool == PaintTool.Line && DistrictMarkings.Tracks(road.street).Contains(paintTrack))
            {
                if (layingRange)
                    Polyline(road.sections.Select(section => section.At(DistrictPaintGeometry.TrackOffset(road.street, paintTrack, section.width))).ToArray(), 2);
                var ranges = MarkedRanges(road);
                if (!layingRange && selectedRange > 0 && selectedRange <= ranges.Length)
                {
                    var range = ranges[selectedRange - 1];
                    var points = road.sections.Where(section => section.distance > range.from && section.distance < range.to)
                        .Select(section => section.At(DistrictPaintGeometry.TrackOffset(road.street, paintTrack, section.width)))
                        .Prepend(PaintTrackPoint(road, range.from)).Append(PaintTrackPoint(road, range.to)).ToArray();
                    SelectedOutline(points, 4);
                }
                if (layingRange && pointer is { } mouse)
                {
                    float station = road.curve.Nearest(mouse).distance;
                    var point = PaintTrackPoint(road, station);
                    DimensionLabel(point, $"{station:F1} m");
                    if (rangeStart.HasValue) DimensionLabel(PaintTrackPoint(road, rangeStart.Value), "起點");
                }
            }
            else if (stamp != null)
            {
                if (pointer.HasValue)
                {
                    stamp.station = road.curve.Nearest(pointer.Value).distance;
                    DrawSurfaceGuide(road, stamp);
                }
            }
            else
            {
                var selected = road.street.surfaceMarks.Find(mark => mark.id == selectedMark && PaintCategory(mark.kind) == paintTool);
                if (selected != null) DrawSurfaceGuide(road, selected);
            }
        }

        static void DrawSurfaceGuide(DistrictGeometry.Road road, DistrictSurfaceMark mark)
        {
            var p = DistrictPaintGeometry.Locate(road, mark);
            float half = p.width / 2;
            if (mark.kind == DistrictMarkKind.StopLine)
            {
                SelectedOutline(new[] { p.At(-half, 0), p.At(half, 0) });
                float tip = Mathf.Clamp(p.width * .25f, .45f, 1.15f);
                SelectedOutline(new[] { p.At(-tip * .42f, -tip), p.At(0, -tip * .38f), p.At(tip * .42f, -tip) }, 3);
                return;
            }
            float front = mark.kind == DistrictMarkKind.ScooterBox ? 0 : mark.length / 2;
            float back = front - mark.length;
            SelectedOutline(new[] { p.At(-half, front), p.At(half, front), p.At(half, back), p.At(-half, back), p.At(-half, front) });
        }

        void DrawMarkingHandles()
        {
            var road = MarkingRoad;
            if (road == null || stamp != null || layingRange) return;
            Handles.color = Selected;
            if (paintTool == PaintTool.Line)
            {
                var ranges = MarkedRanges(road);
                if (selectedRange <= 0 || selectedRange > ranges.Length) return;
                var range = ranges[selectedRange - 1];
                MoveHandle(PaintTrackPoint(road, range.from),
                    point => UpdateSelectedRange(road, Mathf.Min(road.curve.Nearest(point).distance, range.to - .05f), range.to, range.style), true);
                MoveHandle(PaintTrackPoint(road, range.to),
                    point => UpdateSelectedRange(road, range.from, Mathf.Max(road.curve.Nearest(point).distance, range.from + .05f), range.style), true);
                return;
            }
            var mark = road.street.surfaceMarks.Find(value => value.id == selectedMark && PaintCategory(value.kind) == paintTool);
            if (mark == null || DistrictMarkings.LinkedStop(road.street, mark) != null) return;
            MoveHandle(DistrictPaintGeometry.Locate(road, mark).origin, point => mark.station = road.curve.Nearest(point).distance, true);
        }

        Vector2 PaintTrackPoint(DistrictGeometry.Road road, float station)
        {
            var (first, last) = DistrictPaintGeometry.TrackLimits(road, paintTrack);
            station = Mathf.Clamp(station, first, Mathf.Max(first, last));
            var sections = road.sections;
            for (int i = 1; i < sections.Length; i++)
            {
                var b = sections[i];
                if (station > b.distance) continue;
                var a = sections[i - 1];
                return Vector2.Lerp(OnTrack(a), OnTrack(b), Mathf.InverseLerp(a.distance, b.distance, station));
            }
            return OnTrack(sections[^1]);

            Vector2 OnTrack(DistrictCurve.Section section) =>
                section.At(DistrictPaintGeometry.TrackOffset(road.street, paintTrack, section.width));
        }

        void CancelMarkPlacement()
        {
            layingRange = false;
            rangeStart = null;
            stamp = null;
        }
    }
}
