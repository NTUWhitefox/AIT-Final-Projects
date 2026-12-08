using System.Linq;
using AIT.Riding.Authoring;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace AIT.Riding.Editor
{
    public sealed partial class DistrictEditorWindow
    {
        static readonly string[] RoadsideSides = { "左側", "右側" };
        static readonly string[] RoadsideKinds = { "平接排水", "抬高人行道", "留空" };
        static readonly string[] DrainCovers = { "交錯排列", "鐵格柵", "混凝土孔蓋" };
        static readonly Color RoadsideAccent = new(.97f, .73f, .38f);
        [SerializeField] bool rightRoadside;
        int roadsideSelection = -1;
        bool placingRoadside;
        float? roadsideStart;

        DistrictGeometry.Road RoadsideRoad() => geometry.roads.Find(road => road.street.id == selectedRoad);

        void ShowRoadside()
        {
            var road = RoadsideRoad();
            if (road == null) return;
            var street = road.street;
            PanelLabel($"{street.id}　{street.start} → {street.end}", EditorStyles.boldLabel);
            PanelLabel("左右以從起點走向終點為準。", EditorStyles.wordWrappedLabel);
            bool nextSide = PanelToolbar(rightRoadside ? 1 : 0, RoadsideSides) == 1;
            if (nextSide != rightRoadside)
            {
                rightRoadside = nextSide;
                ResetRoadsidePlacement();
                SceneView.RepaintAll();
            }
            if (placingRoadside)
            {
                PanelNotice(roadsideStart.HasValue ? "再點一下，指定區段終點。" : "點選路段上的區段起點。", MessageType.Info);
                if (PanelButton("取消新增區段"))
                {
                    ResetRoadsidePlacement();
                    SceneView.RepaintAll();
                }
                return;
            }

            var spans = street.roadside.Where(span => span.right == rightRoadside).OrderBy(span => span.from).ToArray();
            var current = roadsideSelection >= 0 && roadsideSelection < street.roadside.Count
                ? street.roadside[roadsideSelection] : null;
            if (current?.right != rightRoadside) current = null;
            int selected = System.Array.IndexOf(spans, current) + 1;
            if (spans.Length != 0)
            {
                int picked = PanelPopup("編輯範圍", selected, spans.Select(span =>
                    $"{span.from:F1}–{span.to:F1} m · {RoadsideKinds[(int)span.style.kind]}").Prepend("整側預設").ToArray());
                if (picked != selected)
                {
                    current = picked > 0 ? spans[picked - 1] : null;
                    roadsideSelection = current == null ? -1 : street.roadside.IndexOf(current);
                    SceneView.RepaintAll();
                }
            }
            if (current == null)
            {
                var basis = DistrictRoadside.Base(street, rightRoadside).Clamped();
                var next = RoadsideStyleFields(basis);
                if (!next.Equals(basis))
                    Edit("調整整側路緣", () =>
                    {
                        if (rightRoadside) street.rightRoadside = next;
                        else street.leftRoadside = next;
                    });
                if (PanelButton(street.LaneCount >= 4 ? "兩側預設設為人行道" : "兩側預設設為平接排水"))
                    Edit("套用兩側預設", () => street.leftRoadside = street.rightRoadside =
                        new DistrictRoadsideStyle(street.LaneCount >= 4 ? DistrictRoadsideKind.Sidewalk : DistrictRoadsideKind.Drainage));
            }
            else
            {
                var style = RoadsideStyleFields(current.style.Clamped());
                float a = Mathf.Clamp(PanelFloat("區段起點 (m)", current.from), 0, road.curve.Length);
                float b = Mathf.Clamp(PanelFloat("區段終點 (m)", current.to), 0, road.curve.Length);
                if (float.IsFinite(a) && float.IsFinite(b) && b - a >= .2f &&
                    (!Mathf.Approximately(a, current.from) || !Mathf.Approximately(b, current.to) || !style.Equals(current.style.Clamped())))
                {
                    var changed = new DistrictRoadsideSpan { right = rightRoadside, from = a, to = b, style = style };
                    Edit("調整路側區段", () =>
                    {
                        street.roadside.Remove(current);
                        DistrictRoadside.ReplaceSpan(street, changed);
                        roadsideSelection = street.roadside.IndexOf(changed);
                    });
                }
                if (PanelButton("刪除這段設定"))
                    Edit("移除路側區段", () => { street.roadside.Remove(current); roadsideSelection = -1; });
            }
            if (PanelButton("在圖上新增區段"))
            {
                roadsideStart = null;
                placingRoadside = true;
                SceneView.RepaintAll();
            }
        }

        DistrictRoadsideStyle RoadsideStyleFields(DistrictRoadsideStyle style)
        {
            var kind = (DistrictRoadsideKind)PanelPopup("路側型式", (int)style.kind, RoadsideKinds);
            if (kind != style.kind) style = new DistrictRoadsideStyle(kind).Clamped();
            if (kind == DistrictRoadsideKind.None) return style;
            style.width = PanelFloat("路外寬度 (m)", style.width);
            if (kind == DistrictRoadsideKind.Drainage)
                style.cover = (DistrictDrainCover)PanelPopup("排水蓋", (int)style.cover, DrainCovers);
            return style.Clamped();
        }

        void ClickRoadside(Vector2 point)
        {
            if (!PickRoad(point, out var road, out var sample)) return;
            if (!placingRoadside)
            {
                ClearSelection();
                selectedRoad = road.street.id;
                float across = Vector2.Dot(point - sample.point, sample.Right);
                if (Mathf.Abs(across) > sample.width * .22f) rightRoadside = across > 0;
                return;
            }
            if (road.street.id != selectedRoad)
            {
                message = "請點同一段道路來指定路側範圍。";
                return;
            }
            if (!roadsideStart.HasValue)
            {
                roadsideStart = sample.distance;
                return;
            }
            float from = Mathf.Min(roadsideStart.Value, sample.distance);
            float to = Mathf.Max(roadsideStart.Value, sample.distance);
            if (to - from < .2f)
            {
                message = "區段至少需 0.2 m。";
                return;
            }
            var span = new DistrictRoadsideSpan { right = rightRoadside, from = from, to = to,
                style = DistrictRoadside.At(road.street, rightRoadside, (from + to) * .5f) };
            Edit("新增路側區段", () =>
            {
                DistrictRoadside.ReplaceSpan(road.street, span);
                ResetRoadsidePlacement();
                roadsideSelection = road.street.roadside.IndexOf(span);
            });
        }

        void DrawRoadsideGuide(Vector2? pointer)
        {
            var road = RoadsideRoad();
            if (road == null) return;
            float from = road.sections[0].distance, to = road.sections[^1].distance;
            var restore = Handles.zTest;
            try
            {
                Handles.zTest = CompareFunction.Always;
                using (new Handles.DrawingScope(RoadsideAccent))
                    Polyline(road.sections.Select(s => DistrictRoadsideGeometry.PointAt(road, rightRoadside, s.distance)).ToArray(), 4.5f);
                if (!placingRoadside && roadsideSelection >= 0 && roadsideSelection < road.street.roadside.Count)
                {
                    var span = road.street.roadside[roadsideSelection];
                    if (span.right == rightRoadside)
                        Highlight(Mathf.Clamp(span.from, from, to), Mathf.Clamp(span.to, from, to));
                }
                else if (placingRoadside && pointer is Vector2 point && PickRoad(point, out var hovered, out var at) && road == hovered)
                {
                    float station = Mathf.Clamp(at.distance, from, to);
                    if (roadsideStart.HasValue)
                        Highlight(Mathf.Clamp(Mathf.Min(station, roadsideStart.Value), from, to),
                            Mathf.Clamp(Mathf.Max(station, roadsideStart.Value), from, to));
                    else DrawNodeRing(DistrictRoadsideGeometry.PointAt(road, rightRoadside, station), .09f, true);
                    DrawTag(DistrictRoadsideGeometry.PointAt(road, rightRoadside, station), $"{station:F1} m");
                }
            }
            finally { Handles.zTest = restore; }
            return;

            void Highlight(float a, float b)
            {
                var first = DistrictRoadsideGeometry.PointAt(road, rightRoadside, a);
                var last = DistrictRoadsideGeometry.PointAt(road, rightRoadside, b);
                SelectedOutline(road.sections.Where(section => section.distance > a && section.distance < b)
                    .Select(section => DistrictRoadsideGeometry.PointAt(road, rightRoadside, section.distance)).Prepend(first).Append(last).ToArray(), 5);
                DrawNodeRing(first, .09f, true);
                DrawNodeRing(last, .09f, true);
            }
        }

        void ResetRoadsidePlacement() { roadsideSelection = -1; placingRoadside = false; roadsideStart = null; }
    }
}
