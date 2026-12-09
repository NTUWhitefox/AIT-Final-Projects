using System.Collections.Generic;
using System.Linq;
using AIT.Riding.Authoring;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace AIT.Riding.Editor
{
    public sealed partial class DistrictEditorWindow
    {
        [SerializeField] string selectedBuilding, buildingPalette;
        [SerializeField] bool repeatBuildings, snapBuildings = true, snapBuildingYaw;
        [SerializeField] DistrictBuildingModel.Category sceneryPalette;
        static readonly string[] SceneryPalettes = { "房型", "工地", "靜置車輛", "植栽" };
        static readonly string[] FacadePresets = { "原色", "暖米色", "灰綠", "灰藍", "砂岩", "灰粉", "自訂 RGB" };
        static readonly Color32[] FacadeTints = { default, new(224, 209, 180, 255), new(174, 197, 182, 255),
            new(173, 191, 208, 255), new(199, 181, 154, 255), new(212, 181, 177, 255) };
        static readonly string[] VehicleLiveries = { "純色", "上下雙色", "側條紋" };
        static readonly string[] WallFinishes = { "平塗水泥", "洗石子", "細面磚" };
        static readonly string[] WindowStyles = { "原有雙扇窗", "寬幅橫拉窗", "窄框格柵窗" };
        static readonly string[] FacadeWindows = { "原樣", "窗雨遮", "鐵窗格柵" };
        static readonly string[] ShopSigns = { "原樣", "橫招", "側掛招牌" };
        static readonly string[] CornerDetails = { "一樓雨遮", "冷氣室外機", "樓層飾帶" };
        static readonly string[] WallPresets = { "原有紅棕", "米白", "灰綠", "霧藍", "磚紅", "淺灰", "自訂 RGB" };
        static readonly Color32[] WallColours = { default, new(214, 203, 181, 255), new(154, 173, 158, 255),
            new(151, 169, 182, 255), new(174, 117, 100, 255), new(182, 183, 176, 255) };
        readonly Dictionary<string, (string model, GameObject visual, DistrictCornerBuildingSize corner,
            DistrictVehicleAppearance paint, DistrictCornerAppearance appearance, float depth,
            DistrictPencilAppearance pencil, Color32 wallTint, DistrictFacadeAppearance facade)> buildingVisuals = new();
        readonly DistrictBuilding stampBuilding = new();
        GameObject buildingRoot, buildingGhost;
        Material roofContrastMaterial;
        GUIStyle buildingTileLabel;
        string buildingDragLabel;
        bool placingBuilding;
        [SerializeField] bool cornerAppearanceExpanded = true;

        void ShowBuildings()
        {
            int nextPalette = PanelToolbar((int)sceneryPalette, SceneryPalettes);
            if (nextPalette != (int)sceneryPalette)
            {
                sceneryPalette = (DistrictBuildingModel.Category)nextPalette;
                buildingPalette = selectedBuilding = null;
                CancelBuildingPlacement();
                SceneView.RepaintAll();
            }
            var placed = draft.FindBuilding(selectedBuilding);
            bool buildingPaletteActive = sceneryPalette == DistrictBuildingModel.Category.Building;
            var catalog = DistrictBuildingModel.Catalog.Where(item => item.category == sceneryPalette).ToArray();
            var model = catalog.FirstOrDefault(item => item.key == buildingPalette) ?? catalog.FirstOrDefault(item => item.Available);
            if (placed != null)
            {
                var type = DistrictBuildingModel.Find(placed.model);
                PanelLabel($"{placed.id} · {type?.label ?? placed.model}", EditorStyles.boldLabel);
                if (type?.Available == true)
                {
                    var size = DistrictBuildingModel.BoundsOf(type, placed).size;
                    PanelLabel("外廓寬 × 深", $"{size.x:F1} × {size.z:F1} m");
                }
                else PanelNotice("找不到這個物件的素材，可從縮圖選擇替換。", MessageType.Warning);
                if (!placingBuilding)
                {
                    PanelLabel("拖中央方塊或箭頭移動，拉綠色圓環旋轉。", EditorStyles.wordWrappedLabel);
                    if (type?.IsCorner == true)
                    {
                        ShowCornerSize(placed);
                        ShowCornerAppearance(placed);
                    }
                    if (type?.Available == true && type.SupportsDepth) ShowBuildingDepth(type, placed);
                    if (type?.IsPencil == true) ShowPencilAppearance(placed);
                    if (type?.Available == true && type.category == DistrictBuildingModel.Category.Building && !type.IsCorner)
                        ShowFacadeTint(type, placed);
                    if (type?.Available == true && type.category == DistrictBuildingModel.Category.Vehicle)
                    {
                        ShowVehiclePaint(type, placed);
                        ShowParkingPassage(placed);
                    }
                    if (type?.Available == true && PanelButton("複製並放置"))
                        BeginBuildingPlacement(type, placed.yaw, placed);
                    using (new EditorGUI.DisabledScope(model?.Available != true || placed.model == model.key))
                        if (PanelButton(buildingPaletteActive ? "用選定房型替換" : "用選定物件替換")) Edit("替換街景", () =>
                        {
                            if (model.IsCorner)
                            {
                                placed.corner = DistrictCornerBuildingSize.Default;
                                placed.cornerAppearance = default;
                            }
                            placed.depthAdjustment = 0;
                            placed.wallTint = default;
                            placed.facadeAppearance = default;
                            if (model.IsPencil) placed.pencilAppearance = default;
                            placed.model = model.key;
                        });
                    if (PanelButton(buildingPaletteActive ? "移除這棟建築" : "移除這個物件"))
                        Edit("移除街景", () => { draft.buildings.Remove(placed); selectedBuilding = null; });
                }
                GUILayout.Space(6);
            }

            repeatBuildings = PanelToggle(buildingPaletteActive ? "連續放置同一房型" : "連續放置同款物件", repeatBuildings);
            snapBuildings = PanelToggle("位移吸附 0.25 m", snapBuildings);
            snapBuildingYaw = PanelToggle("旋轉吸附 15°", snapBuildingYaw);
            using (new EditorGUI.DisabledScope(!placingBuilding && model?.Available != true))
            {
                string action = placingBuilding ? "取消放置" : model != null ? "放置「" + model.label + "」" : "放置建築";
                if (PanelButton(action))
                {
                    if (placingBuilding) CancelBuildingPlacement();
                    else BeginBuildingPlacement(model, 0);
                }
            }

            int columns = Mathf.Clamp(Mathf.FloorToInt((position.width - 36) / 132), 2, 4);
            buildingTileLabel ??= new GUIStyle(EditorStyles.wordWrappedLabel) { alignment = TextAnchor.MiddleCenter };
            buildingTileLabel.fontSize = panelFont;
            bool renderedThumbnail = false, pendingThumbnail = false;
            for (int i = 0; i < catalog.Length; i += columns)
            {
                using var row = new EditorGUILayout.HorizontalScope();
                for (int column = 0; column < columns; column++)
                {
                    var rect = GUILayoutUtility.GetRect(90, 120, GUILayout.ExpandWidth(true));
                    if (i + column >= catalog.Length) continue;
                    var tile = catalog[i + column];
                    bool active = model == tile;
                    var background = active ? new Color(.16f, .43f, .40f) :
                        EditorGUIUtility.isProSkin ? new Color(.23f, .25f, .27f) : new Color(.82f, .85f, .86f);
                    EditorGUI.DrawRect(rect, background);
                    if (tile.Available && Event.current.type == EventType.Repaint)
                    {
                        if (!tile.Thumbnail && !renderedThumbnail)
                        {
                            tile.RenderThumbnail();
                            renderedThumbnail = true;
                        }
                        pendingThumbnail |= !tile.Thumbnail;
                        var icon = tile.Thumbnail ? tile.Thumbnail : tile.prefab ? AssetPreview.GetMiniThumbnail(tile.prefab) : null;
                        if (icon) GUI.DrawTexture(new Rect(rect.x + 4, rect.y + 3, rect.width - 8, 79), icon, ScaleMode.ScaleToFit);
                    }
                    var caption = new Rect(rect.x + 3, rect.y + 82, rect.width - 6, 36);
                    GUI.Label(caption, tile.Available ? tile.label : tile.label + "（缺素材）", buildingTileLabel);
                    using (new EditorGUI.DisabledScope(!tile.Available))
                        if (GUI.Button(rect, new GUIContent("", tile.label), GUIStyle.none))
                        {
                            buildingPalette = tile.key;
                            if (placingBuilding && stampBuilding.model != tile.key) BeginBuildingPlacement(tile, stampBuilding.yaw);
                            Repaint();
                        }
                }
            }
            if (pendingThumbnail) Repaint();
        }

        void ShowCornerSize(DistrictBuilding building)
        {
            var shape = new DistrictCornerBuilding(building.corner);
            var size = shape.size;
            size.angle = PanelFloat("兩側夾角 (°)", size.angle);
            size.radius = PanelFloat("圓角半徑 (m)", size.radius);
            size.left = PanelFloat("左側沿街長 (m)", size.left);
            size.right = PanelFloat("右側沿街長 (m)", size.right);
            size.floors = PanelInt("樓層", size.floors);
            size = size.Clamped();
            if (!size.Equals(shape.size))
                Edit("調整轉角樓", () => DistrictCornerBuilding.SetSize(building, size));
            if (shape.radius < shape.size.radius - .01f)
                PanelLabel("實際圓角半徑", $"{shape.radius:F2} m");
            PanelLabel("金色把手調夾角，紫色方塊移動後角。半徑 0 m 為尖角。", EditorStyles.wordWrappedLabel);
            if (size.rearOffset != Vector2.zero && PanelButton("恢復預設後角"))
                Edit("恢復預設後角", () =>
                {
                    var reset = building.corner;
                    reset.rearOffset = Vector2.zero;
                    DistrictCornerBuilding.SetSize(building, reset);
                });
        }

        void ShowVehiclePaint(DistrictBuildingModel model, DistrictBuilding building)
        {
            PanelLabel(model.supportsLivery ? "車身塗裝" : "車架塗裝", EditorStyles.boldLabel);
            var paint = building.vehicle;
            paint.customColour = PanelToggle(model.supportsLivery ? "自訂車身色" : "自訂車架色", paint.customColour);
            if (paint.customColour)
            {
                Color baseColour = building.vehicle.customColour ? (Color)paint.colour : model.DefaultPaint;
                paint.colour = EditorGUI.ColorField(PanelField(model.supportsLivery ? "車身色" : "車架色"), GUIContent.none,
                    baseColour, true, false, false);
            }
            if (model.supportsLivery)
            {
                paint.livery = (DistrictVehicleLivery)PanelPopup("花紋", (int)paint.livery, VehicleLiveries);
                if (paint.livery != DistrictVehicleLivery.Plain)
                {
                    Color accent = paint.accent.a == 0 ? (Color)DistrictVehicleAppearance.Default.accent : paint.accent;
                    paint.accent = EditorGUI.ColorField(PanelField("搭配色"), GUIContent.none, accent, true, false, false);
                }
            }
            if (!paint.Equals(building.vehicle)) Edit("調整車身塗裝", () => building.vehicle = paint);
        }

        void ShowCornerAppearance(DistrictBuilding building)
        {
            cornerAppearanceExpanded = PanelFoldout(cornerAppearanceExpanded, "立面外觀");
            if (!cornerAppearanceExpanded) return;
            var appearance = building.cornerAppearance;
            int preset = System.Array.IndexOf(WallColours, appearance.wallColour);
            if (preset < 0) preset = WallPresets.Length - 1;
            int chosen = PanelPopup("牆色預設", preset, WallPresets);
            if (chosen != preset && chosen < WallColours.Length) appearance.wallColour = WallColours[chosen];
            Color colour = DistrictCornerBuilding.WallColour(appearance);
            var next = EditorGUI.ColorField(PanelField("牆色 RGB"), GUIContent.none, colour, true, false, false);
            if (!next.Equals(colour)) appearance.wallColour = next;
            appearance.wallFinish = (DistrictWallFinish)PanelPopup("牆面材質", (int)appearance.wallFinish, WallFinishes);
            appearance.windows = (DistrictWindowStyle)PanelPopup("窗戶樣式", (int)appearance.windows, WindowStyles);
            int details = PanelMask("外牆裝飾", (int)appearance.details, CornerDetails);
            appearance.details = (DistrictCornerDetails)(details & ((1 << CornerDetails.Length) - 1));
            if (!appearance.Equals(building.cornerAppearance)) Edit("調整轉角樓外觀", () => building.cornerAppearance = appearance);
        }

        void ShowBuildingDepth(DistrictBuildingModel model, DistrictBuilding building)
        {
            float original = model.bounds.size.z;
            float depth = model.DepthAdjustment(building);
            float next = PanelFloat("進深 (m)", original + depth);
            PanelLabel("可調範圍", $"{original + DistrictBuildingModel.MinDepthAdjustment:F1}–{original + DistrictBuildingModel.MaxDepthAdjustment:F1} m");
            using (new EditorGUI.DisabledScope(Mathf.Approximately(depth, 0)))
                if (PanelButton("恢復原進深")) next = original;
            if (float.IsFinite(next) && !Mathf.Approximately(next, original + depth))
            {
                float delta = Mathf.Clamp(next - original, DistrictBuildingModel.MinDepthAdjustment, DistrictBuildingModel.MaxDepthAdjustment);
                if (!Mathf.Approximately(delta, depth)) Edit("調整建築進深", () => building.depthAdjustment = delta);
            }
        }

        void ShowFacadeTint(DistrictBuildingModel model, DistrictBuilding building)
        {
            var tint = building.wallTint;
            int preset = System.Array.IndexOf(FacadeTints, tint);
            if (preset < 0) preset = FacadePresets.Length - 1;
            int picked = PanelPopup("外牆配色", preset, FacadePresets);
            if (picked != preset && picked < FacadeTints.Length) tint = FacadeTints[picked];
            Color current = tint.a == 0 ? Color.white : (Color)tint;
            var entered = EditorGUI.ColorField(PanelField("外牆色調 RGB"), GUIContent.none, current, true, false, false);
            if (!entered.Equals(current)) tint = entered;
            var appearance = building.facadeAppearance;
            using (new EditorGUI.DisabledScope(tint.a == 0))
                appearance.repaintWall = PanelToggle("以選色重漆牆面", appearance.repaintWall && tint.a != 0);
            appearance.finish = (DistrictWallFinish)PanelPopup("牆面材質", (int)appearance.finish, WallFinishes);
            if (model.HasFacadeWindows)
                appearance.windows = (DistrictFacadeWindows)PanelPopup("街面窗戶裝飾", (int)appearance.windows, FacadeWindows);
            if (model.HasShopFront)
            {
                bool custom = PanelToggle("自訂店面飾色", appearance.shopTrim.a != 0);
                appearance.shopTrim = custom
                    ? EditorGUI.ColorField(PanelField("店面飾色 RGB"), GUIContent.none,
                        appearance.shopTrim.a != 0 ? (Color)appearance.shopTrim : new Color(.35f, .48f, .44f), true, false, false)
                    : default;
                appearance.sign = (DistrictShopSign)PanelPopup("店面招牌", (int)appearance.sign, ShopSigns);
            }
            if (!tint.Equals(building.wallTint) || !appearance.Equals(building.facadeAppearance))
                Edit("調整立面外觀", () => { building.wallTint = tint; building.facadeAppearance = appearance; });
        }

        void BeginBuildingPlacement(DistrictBuildingModel model, float yaw, DistrictBuilding source = null)
        {
            buildingPalette = stampBuilding.model = model.key;
            stampBuilding.yaw = yaw;
            stampBuilding.corner = source?.corner ?? DistrictCornerBuildingSize.Default;
            stampBuilding.cornerAppearance = source?.cornerAppearance ?? default;
            stampBuilding.pencilAppearance = source?.pencilAppearance ?? default;
            stampBuilding.depthAdjustment = source?.depthAdjustment ?? 0;
            stampBuilding.wallTint = source?.wallTint ?? default;
            stampBuilding.facadeAppearance = source?.facadeAppearance ?? default;
            stampBuilding.vehicle = source?.vehicle ?? DistrictVehicleAppearance.Default;
            placingBuilding = true;
            message = null;
            ClearBuildingGhost();
            SceneView.RepaintAll();
        }

        void CancelBuildingPlacement()
        {
            placingBuilding = false;
            ClearBuildingGhost();
        }

        void BuildingScene(SceneView view, Ray ray, Vector2? ground, int defaultControl)
        {
            var current = Event.current;
            if (current.type == EventType.KeyDown && current.keyCode == KeyCode.Escape)
            {
                if (placingBuilding) CancelBuildingPlacement();
                else if (buildingDragLabel != null && beforeDrag != null)
                {
                    JsonUtility.FromJsonOverwrite(beforeDrag, draft);
                    beforeDrag = buildingDragLabel = null;
                    GUIUtility.hotControl = 0;
                    MarkEdited();
                }
                else selectedBuilding = null;
                current.Use();
                Repaint();
                view.Repaint();
                return;
            }

            var selected = draft.FindBuilding(selectedBuilding);
            if (placingBuilding)
            {
                var model = DistrictBuildingModel.Find(stampBuilding.model);
                if (!ground.HasValue || model?.Available != true) ClearBuildingGhost();
                else
                {
                    stampBuilding.point = SnapBuilding(ground.Value);
                    if (!buildingGhost)
                    {
                        stampBuilding.id = draft.NextBuildingId();
                        buildingGhost = model.CreateVisual(null, "Building placement preview", HideFlags.HideAndDontSave, stampBuilding);
                        foreach (var renderer in buildingGhost.GetComponentsInChildren<MeshRenderer>())
                            renderer.shadowCastingMode = ShadowCastingMode.Off;
                    }
                    DistrictBuildingModel.SetPose(buildingGhost.transform, stampBuilding);
                    if (current.type == EventType.Repaint) DrawBuildingGuide(stampBuilding, true);
                }
            }
            else if (selected != null)
            {
                DrawBuildingHandles(selected);
                if (current.type == EventType.Repaint)
                {
                    DrawBuildingGuide(selected, true);
                    if (sceneryPalette == DistrictBuildingModel.Category.Vehicle) DrawParkingPassage(selected);
                }
            }
            if (current.type == EventType.Repaint && !placingBuilding && buildingDragLabel == null)
            {
                var hovered = PickBuilding(ray);
                if (hovered != null && hovered != selected) DrawBuildingGuide(hovered, false);
            }
            if (current.type != EventType.MouseDown || current.button != 0 || current.alt ||
                HandleUtility.nearestControl != defaultControl) return;
            if (placingBuilding)
            {
                if (!ground.HasValue || DistrictBuildingModel.Find(stampBuilding.model)?.Available != true) return;
                Edit("放置建築", () =>
                {
                    var building = draft.AddBuilding(stampBuilding.model, stampBuilding.point, stampBuilding.yaw);
                    building.corner = stampBuilding.corner;
                    building.cornerAppearance = stampBuilding.cornerAppearance;
                    building.pencilAppearance = stampBuilding.pencilAppearance;
                    building.depthAdjustment = stampBuilding.depthAdjustment;
                    building.wallTint = stampBuilding.wallTint;
                    building.facadeAppearance = stampBuilding.facadeAppearance;
                    building.vehicle = stampBuilding.vehicle;
                    selectedBuilding = building.id;
                });
                if (!repeatBuildings) CancelBuildingPlacement();
                else if (stampBuilding.pencilAppearance.signs == DistrictPencilSigns.Random) ClearBuildingGhost();
            }
            else
            {
                var picked = PickBuilding(ray);
                selectedBuilding = picked?.id;
                var model = DistrictBuildingModel.Find(picked?.model);
                if (model?.Available == true)
                {
                    buildingPalette = picked.model;
                    sceneryPalette = model.category;
                }
            }
            current.Use();
            Repaint();
            view.Repaint();
        }

        DistrictBuilding PickBuilding(Ray ray)
        {
            DistrictBuilding closest = null;
            float range = float.PositiveInfinity;
            foreach (var building in draft.buildings)
            {
                if (!DistrictBuildingModel.Hit(ray, building, out float distance) || distance >= range) continue;
                closest = building;
                range = distance;
            }
            return closest;
        }

        Vector2 SnapBuilding(Vector2 point) => snapBuildings
            ? new Vector2(Mathf.Round(point.x * 4), Mathf.Round(point.y * 4)) / 4 : point;

        void DrawBuildingHandles(DistrictBuilding building)
        {
            var model = DistrictBuildingModel.Find(building.model);
            var bounds = DistrictBuildingModel.BoundsOf(model, building);
            var pivot = DistrictGeometry.World(building.point, .08f);
            float handle = HandleUtility.GetHandleSize(pivot);
            var outer = new Vector2(Mathf.Max(-bounds.min.x, bounds.max.x), Mathf.Max(-bounds.min.z, bounds.max.z));
            float radius = Mathf.Max(handle * .78f, outer.magnitude + handle * .13f);
            var oldDepth = Handles.zTest;
            try
            {
                Handles.zTest = CompareFunction.Always;
                using (new Handles.DrawingScope(new Color(.47f, .91f, .42f)))
                {
                    var rotation = DistrictBuildingModel.Rotation(building.yaw);
                    EditorGUI.BeginChangeCheck();
                    var angle = Handles.Disc(rotation, pivot, Vector3.up, radius, false, 15f);
                    if (EditorGUI.EndChangeCheck())
                    {
                        float yaw = angle.eulerAngles.y;
                        if (snapBuildingYaw) yaw = Mathf.Repeat(Mathf.Round(yaw / 15f) * 15f, 360f);
                        if (Mathf.Abs(Mathf.DeltaAngle(building.yaw, yaw)) > .001f)
                        {
                            BeginBuildingDrag("旋轉建築");
                            building.yaw = yaw;
                            UpdateBuildingPose(building);
                        }
                    }
                }

                if (model?.IsCorner == true)
                {
                    DrawCornerAngleHandle(building, handle);
                    DrawCornerRearHandle(building, handle);
                }
                var translateX = pivot + Vector3.right * handle * .14f;
                var translateZ = pivot + Vector3.forward * handle * .14f;
                Vector3 x, z, position;
                using (new Handles.DrawingScope(Handles.xAxisColor))
                    x = Handles.Slider(translateX, Vector3.right, handle * .43f, Handles.ArrowHandleCap, 0);
                using (new Handles.DrawingScope(Handles.zAxisColor))
                    z = Handles.Slider(translateZ, Vector3.forward, handle * .43f, Handles.ArrowHandleCap, 0);
                using (new Handles.DrawingScope(Selected))
                    position = Handles.Slider2D(pivot, Vector3.up, Vector3.right, Vector3.forward,
                        handle * .11f, Handles.RectangleHandleCap, Vector2.zero);
                var movement = position - pivot + x - translateX + z - translateZ;
                if (movement.sqrMagnitude <= .000001f) return;
                var point = SnapBuilding(new Vector2(pivot.x + movement.x, pivot.z + movement.z));
                if ((point - building.point).sqrMagnitude <= .000001f) return;
                BeginBuildingDrag("移動建築");
                building.point = point;
                UpdateBuildingPose(building);
            }
            finally { Handles.zTest = oldDepth; }
        }

        void DrawCornerAngleHandle(DistrictBuilding building, float handle)
        {
            var shape = new DistrictCornerBuilding(building.corner);
            var apex = DistrictCornerBuilding.WorldPoint(building, shape.apex);
            var left = DistrictCornerBuilding.WorldPoint(building, shape.leftEnd);
            var right = DistrictCornerBuilding.WorldPoint(building, shape.rightEnd);
            var at = right + (right - apex).normalized * (handle * .26f);
            var pivot = DistrictGeometry.World(at, .08f);
            using var coloring = new Handles.DrawingScope(new Color(1, .71f, .26f));
            var moved = Handles.Slider2D(pivot, Vector3.up, Vector3.right, Vector3.forward,
                handle * .12f, Handles.DotHandleCap, Vector2.zero);
            if (Event.current.type == EventType.Repaint)
            {
                Polyline(new[] { right, at }, 4);
                DrawTag(at + (right - apex).normalized * (handle * .18f), $"夾角 {shape.size.angle:F0}°");
            }
            if ((moved - pivot).sqrMagnitude < .000001f) return;
            var vector = new Vector2(moved.x, moved.z) - apex;
            if (vector.sqrMagnitude < .01f) return;
            var direction = left - apex;
            float angle = Vector2.SignedAngle(direction, vector);
            if (snapBuildingYaw) angle = Mathf.Round(angle / 15) * 15;
            var size = shape.size;
            size.angle = Mathf.Clamp(angle, 35, 150);
            if (Mathf.Abs(size.angle - shape.size.angle) < .001f) return;
            BeginBuildingDrag("調整轉角樓夾角");
            DistrictCornerBuilding.SetSize(building, size);
            UpdateBuildingPose(building);
        }

        void DrawCornerRearHandle(DistrictBuilding building, float handle)
        {
            var shape = new DistrictCornerBuilding(building.corner);
            var at = DistrictCornerBuilding.WorldPoint(building, shape.rearEnd);
            var pivot = DistrictGeometry.World(at, .08f);
            using var coloring = new Handles.DrawingScope(new Color(.75f, .51f, 1));
            var moved = Handles.Slider2D(pivot, Vector3.up, Vector3.right, Vector3.forward,
                handle * .12f, Handles.RectangleHandleCap, Vector2.zero);
            if (Event.current.type == EventType.Repaint)
            {
                var outward = (at - DistrictCornerBuilding.WorldPoint(building, shape.apex)).normalized;
                DrawTag(at + outward * (handle * .30f), "後角");
            }
            if ((moved - pivot).sqrMagnitude < .000001f) return;
            var size = shape.SizeAtRear(building, SnapBuilding(new Vector2(moved.x, moved.z)));
            if ((size.rearOffset - shape.size.rearOffset).sqrMagnitude < .000001f) return;
            BeginBuildingDrag("移動轉角樓後角");
            DistrictCornerBuilding.SetSize(building, size);
            UpdateBuildingPose(building);
        }

        void BeginBuildingDrag(string label)
        {
            beforeDrag ??= JsonUtility.ToJson(draft);
            buildingDragLabel ??= label;
        }

        void UpdateBuildingPose(DistrictBuilding building)
        {
            if (buildingVisuals.TryGetValue(building.id, out var item) && item.visual)
            {
                if (building.model == DistrictCornerBuilding.Key && !item.corner.Equals(building.corner))
                {
                    RefreshCornerVisual(building, item.visual);
                    item.corner = building.corner;
                    buildingVisuals[building.id] = item;
                }
                DistrictBuildingModel.SetPose(item.visual.transform, building);
            }
            EditorUtility.SetDirty(draft);
            EditorSceneManager.MarkSceneDirty(draft.gameObject.scene);
            Repaint();
            SceneView.RepaintAll();
        }

        static void DrawBuildingGuide(DistrictBuilding building, bool selected)
        {
            var model = DistrictBuildingModel.Find(building.model);
            var corner = model?.IsCorner == true ? new DistrictCornerBuilding(building.corner) : null;
            var bounds = corner?.bounds ?? DistrictBuildingModel.BoundsOf(model, building);
            var rotation = DistrictBuildingModel.Rotation(building.yaw);
            Vector2 Point(float x, float z)
            {
                var offset = rotation * new Vector3(x, 0, z);
                return building.point + new Vector2(offset.x, offset.z);
            }

            var oldDepth = Handles.zTest;
            try
            {
                Handles.zTest = CompareFunction.Always;
                var outline = corner == null
                    ? new[] { Point(bounds.min.x, bounds.min.z), Point(bounds.min.x, bounds.max.z), Point(bounds.max.x, bounds.max.z),
                        Point(bounds.max.x, bounds.min.z), Point(bounds.min.x, bounds.min.z) }
                    : corner.footprint.Append(corner.footprint[0]).Select(local => Point(local.x, local.y)).ToArray();
                if (selected) SelectedOutline(outline);
                else
                {
                    using (new Handles.DrawingScope(RoadEdge)) Polyline(outline, 2.5f);
                }
                float arrow = Mathf.Clamp(bounds.extents.x * .22f, .5f, 1.35f);
                float front = corner?.apex.y ?? bounds.max.z;
                SelectedOutline(new[] { Point(-arrow, front), Point(0, front + arrow), Point(arrow, front) }, 3);
                string label = model?.label ?? building.model;
                string id = string.IsNullOrEmpty(building.id) ? "" : building.id + " · ";
                DrawTag(Point(0, front + arrow * 1.35f), id + label + (selected ? $" · {building.yaw:F0}°" : ""));
            }
            finally { Handles.zTest = oldDepth; }
        }

        void SyncBuildingVisuals()
        {
            if (!draft || EditorApplication.isPlayingOrWillChangePlaymode)
            {
                ClearBuildingVisuals();
                return;
            }
            var keep = new HashSet<string>();
            foreach (var building in draft.buildings)
            {
                var type = DistrictBuildingModel.Find(building.model);
                if (type?.Available != true) continue;
                keep.Add(building.id);
                if (!buildingVisuals.TryGetValue(building.id, out var entry) || !entry.visual || entry.model != building.model ||
                    (type.category == DistrictBuildingModel.Category.Vehicle && !entry.paint.Equals(building.vehicle)) ||
                    (type.IsCorner && !entry.appearance.Equals(building.cornerAppearance)) ||
                    (type.IsPencil && !entry.pencil.Equals(building.pencilAppearance)) ||
                    !entry.wallTint.Equals(building.wallTint) ||
                    !entry.facade.Equals(building.facadeAppearance) ||
                    entry.depth != type.DepthAdjustment(building))
                {
                    DistrictBuildingModel.DestroyPreview(entry.visual);
                    if (!buildingRoot) buildingRoot = new GameObject("District building preview") { hideFlags = HideFlags.HideAndDontSave };
                    var visual = type.CreateVisual(buildingRoot.transform, building.id + " · " + type.label, HideFlags.HideAndDontSave, building);
                    if (showRoofContrast && type.category == DistrictBuildingModel.Category.Building)
                        AddRoofContrast(visual, DistrictBuildingModel.BoundsOf(type, building).size.y);
                    buildingVisuals[building.id] = entry = (building.model, visual, building.corner, building.vehicle,
                        building.cornerAppearance, type.DepthAdjustment(building), building.pencilAppearance, building.wallTint,
                        building.facadeAppearance);
                }
                if (type.IsCorner && !entry.corner.Equals(building.corner))
                {
                    RefreshCornerVisual(building, entry.visual);
                    entry.corner = building.corner;
                    buildingVisuals[building.id] = entry;
                }
                DistrictBuildingModel.SetPose(entry.visual.transform, building);
            }
            foreach (string id in buildingVisuals.Keys.Where(id => !keep.Contains(id)).ToArray())
            {
                DistrictBuildingModel.DestroyPreview(buildingVisuals[id].visual);
                buildingVisuals.Remove(id);
            }
        }

        void RefreshCornerVisual(DistrictBuilding building, GameObject visual)
        {
            var shape = new DistrictCornerBuilding(building.corner);
            shape.FillMesh(visual.GetComponent<MeshFilter>().sharedMesh, building.cornerAppearance);
            var roof = visual.transform.Find(RoofContrastName);
            if (roof)
                SetRoofCutoff(roof.GetComponent<MeshRenderer>(), shape.bounds.size.y);
        }

        const string RoofContrastName = "Roof contrast preview";
        static readonly int RoofCutoff = Shader.PropertyToID("_RoofCutoff");

        void AddRoofContrast(GameObject visual, float height)
        {
            if (!roofContrastMaterial)
            {
                var shader = Shader.Find("Hidden/AIT/District Roof Contrast");
                if (!shader) return;
                roofContrastMaterial = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            }
            foreach (var source in visual.GetComponentsInChildren<MeshFilter>())
            {
                var mesh = source.sharedMesh;
                var overlay = new GameObject(RoofContrastName) { hideFlags = HideFlags.HideAndDontSave };
                overlay.transform.SetParent(source.transform, false);
                overlay.AddComponent<MeshFilter>().sharedMesh = mesh;
                var renderer = overlay.AddComponent<MeshRenderer>();
                renderer.sharedMaterials = Enumerable.Repeat(roofContrastMaterial, mesh.subMeshCount).ToArray();
                renderer.shadowCastingMode = ShadowCastingMode.Off;
                renderer.receiveShadows = false;
                SetRoofCutoff(renderer, height);
            }
        }

        static void SetRoofCutoff(MeshRenderer renderer, float height)
        {
            var properties = new MaterialPropertyBlock();
            properties.SetFloat(RoofCutoff, height * .67f);
            renderer.SetPropertyBlock(properties);
        }

        void ClearBuildingGhost()
        {
            DistrictBuildingModel.DestroyPreview(buildingGhost);
            buildingGhost = null;
        }

        void ClearBuildingVisuals()
        {
            ClearBuildingGhost();
            foreach (var item in buildingVisuals.Values) DistrictBuildingModel.DestroyPreview(item.visual);
            if (buildingRoot) Object.DestroyImmediate(buildingRoot);
            if (roofContrastMaterial) Object.DestroyImmediate(roofContrastMaterial);
            buildingRoot = null;
            roofContrastMaterial = null;
            buildingVisuals.Clear();
        }

        void OnProjectChange()
        {
            DistrictBuildingModel.Invalidate();
            ClearBuildingVisuals();
            SyncBuildingVisuals();
            Repaint();
        }
    }
}
