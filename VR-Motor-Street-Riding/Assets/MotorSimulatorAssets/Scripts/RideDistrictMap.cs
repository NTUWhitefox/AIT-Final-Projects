using System;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.UI;

namespace AIT.Riding
{
    [DefaultExecutionOrder(-75)]
    public sealed class RideDistrictMap : MonoBehaviour
    {
        public Texture2D mapTexture;
        public Rect worldBounds;
        public Vector3[] laneSegmentEndpoints;
        public TeleportPoint[] teleportPoints;

        [Serializable]
        public sealed class TeleportPoint
        {
            public Vector3 position;
            public float yaw;
        }

        public bool Available => canvas;
        public bool IsOpen => Available && canvas.activeSelf;
        public bool ParkedLook { get; private set; }

        RideTestSession session;
        GameObject canvas;
        RectTransform map, rider;
        Font font;
        Text hint;
        const string MapHint = "點編號或道路傳送。編號旁的箭頭表示抵達後的朝向。";
        static readonly Color PanelColor = new Color32(24, 40, 46, 255);
        static readonly Color Muted = new Color32(179, 197, 194, 255);
        static readonly Color PinColor = new Color32(176, 87, 45, 255);

        public void Configure(RideTestSession owner)
        {
            session = owner;
            canvas = new GameObject("District map", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler),
                typeof(GraphicRaycaster));
            canvas.transform.SetParent(transform, false);
            var overlay = canvas.GetComponent<Canvas>();
            overlay.renderMode = RenderMode.ScreenSpaceOverlay;
            overlay.sortingOrder = 60;
            var scaler = canvas.GetComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1150, 780);
            scaler.matchWidthOrHeight = .5f;
            font = Font.CreateDynamicFontFromOSFont(new[] { "Microsoft JhengHei", "Arial" }, 26);

            var shade = Rect("Backdrop", canvas.transform, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
            shade.gameObject.AddComponent<Image>().color = new Color32(10, 19, 23, 228);
            var panel = Rect("Panel", shade, new Vector2(.055f, .045f), new Vector2(.945f, .955f), Vector2.zero, Vector2.zero);
            panel.gameObject.AddComponent<Image>().color = PanelColor;
            Label("街區地圖", Rect("Title", panel, Vector2.up, Vector2.up, new Vector2(22, -58), new Vector2(345, -11)), 29, Color.white);
            var close = AddButton(Rect("Close", panel, Vector2.one, Vector2.one, new Vector2(-168, -51), new Vector2(-21, -15)),
                "關閉  M／Esc", new Color32(42, 64, 69, 255), 17);
            close.onClick.AddListener(ReturnToMenu);

            var frame = Rect("Map frame", panel, Vector2.zero, Vector2.one, new Vector2(22, 50), new Vector2(-22, -65));
            map = Rect("Road map", frame, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
            var image = map.gameObject.AddComponent<RawImage>();
            image.texture = mapTexture;
            var aspect = map.gameObject.AddComponent<AspectRatioFitter>();
            aspect.aspectMode = AspectRatioFitter.AspectMode.FitInParent;
            aspect.aspectRatio = worldBounds.width / worldBounds.height;
            var clicks = map.gameObject.AddComponent<EventTrigger>();
            var click = new EventTrigger.Entry { eventID = EventTriggerType.PointerClick };
            click.callback.AddListener(data => ClickRoad((PointerEventData)data));
            clicks.triggers.Add(click);

            var marker = new Vector2(12, 10);
            var points = teleportPoints ?? Array.Empty<TeleportPoint>();
            for (int i = 0; i < points.Length; i++)
            {
                var point = points[i];
                var stop = MapAnchor(point.position);
                string number = (i + 1).ToString();
                var pin = AddButton(Rect("Teleport " + number, map, stop, stop, -marker, marker), number, PinColor, 14);
                pin.onClick.AddListener(() => Teleport(point.position, point.yaw));
                var heading = Quaternion.Euler(0, 0, -point.yaw);
                Vector2 offset = heading * Vector3.up * 16;
                var arrow = Rect("Direction " + number, map, stop, stop, offset - marker, offset + marker);
                arrow.localRotation = heading;
                Label("▲", arrow, 13, new Color32(255, 188, 127, 255)).alignment = TextAnchor.MiddleCenter;
            }

            rider = Rect("Rider position", map, Vector2.one / 2, Vector2.one / 2, -marker, marker);
            Label("▲", rider, 16, new Color32(18, 106, 108, 255)).alignment = TextAnchor.MiddleCenter;
            hint = Label(MapHint, Rect("Status", panel, Vector2.zero, Vector2.right, new Vector2(22, 9), new Vector2(-22, 49)), 19, Muted);
            canvas.SetActive(false);
        }

        void Update()
        {
            if (!session || Keyboard.current == null) return;
            if (IsOpen && Keyboard.current.escapeKey.wasPressedThisFrame)
            { ReturnToMenu(); return; }
            if (!Keyboard.current.mKey.wasPressedThisFrame) return;
            if (IsOpen) ReturnToMenu();
            else Open();
        }

        public void Open()
        {
            if (!Available || IsOpen || !session.CanUseDistrictMap) return;
            session.GetComponent<RidePresentation>().StopInspection();
            session.Pause("已暫停，可從地圖選一條道路。");
            session.SetupUI.Close();
            session.Display.ReleaseDesktopPointer();
            ParkedLook = false;
            hint.text = MapHint;
            rider.anchorMin = rider.anchorMax = MapAnchor(session.Model.position);
            rider.anchoredPosition = Vector2.zero;
            rider.localRotation = Quaternion.Euler(0, 0, -session.Model.yaw);
            canvas.SetActive(true);
            session.Emit("map_open", "Desktop district map");
        }

        Vector2 MapAnchor(Vector3 point) => new Vector2((point.x - worldBounds.xMin) / worldBounds.width,
            (point.z - worldBounds.yMin) / worldBounds.height);

        void ClickRoad(PointerEventData data)
        {
            if (data.button != PointerEventData.InputButton.Left ||
                !RectTransformUtility.ScreenPointToLocalPointInRectangle(map, data.position, data.pressEventCamera, out var p) ||
                !map.rect.Contains(p)) return;
            var world = new Vector3(
                Mathf.Lerp(worldBounds.xMin, worldBounds.xMax, (p.x - map.rect.xMin) / map.rect.width), 0,
                Mathf.Lerp(worldBounds.yMin, worldBounds.yMax, (p.y - map.rect.yMin) / map.rect.height));
            if (!session.roadNetwork.IsDrivable(world))
            { hint.text = "請點選淺色道路，或點附有箭頭的觀察點。"; return; }

            float closest = 23 * 23;
            Vector3 destination = default, direction = default;
            for (int i = 0; i + 1 < laneSegmentEndpoints.Length; i += 2)
            {
                var a = laneSegmentEndpoints[i];
                var line = laneSegmentEndpoints[i + 1] - a;
                float t = Mathf.Clamp01(Vector3.Dot(world - a, line) / line.sqrMagnitude);
                var candidate = a + line * t;
                float distance = (candidate - world).sqrMagnitude;
                if (distance >= closest || !session.roadNetwork.IsDrivable(candidate, .65f)) continue;
                closest = distance;
                destination = candidate;
                direction = line;
            }
            if (direction.sqrMagnitude <= 0)
            { hint.text = "請點選路口旁的直行車道。"; return; }
            Teleport(destination, Quaternion.LookRotation(direction).eulerAngles.y);
        }

        void Teleport(Vector3 point, float yaw)
        {
            if (!IsOpen || !session.RelocateForMap(point, yaw))
            { hint.text = "此處無法停車，請選另一段道路。"; return; }
            canvas.SetActive(false);
            ParkedLook = true;
        }

        void ReturnToMenu() => session.SetupUI.Open();

        public void Dismiss()
        {
            if (canvas) canvas.SetActive(false);
            ParkedLook = false;
        }

        void OnApplicationFocus(bool focused)
        {
            if (!focused && ParkedLook) ReturnToMenu();
        }

        static RectTransform Rect(string name, Transform parent, Vector2 min, Vector2 max, Vector2 lower, Vector2 upper)
        {
            var rect = (RectTransform)new GameObject(name, typeof(RectTransform)).transform;
            rect.SetParent(parent, false);
            rect.anchorMin = min; rect.anchorMax = max;
            rect.offsetMin = lower; rect.offsetMax = upper;
            return rect;
        }

        Text Label(string value, RectTransform rect, int size, Color color)
        {
            var text = Rect("Text", rect, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero).gameObject.AddComponent<Text>();
            text.font = font; text.fontSize = size; text.color = color; text.text = value;
            text.alignment = TextAnchor.MiddleLeft;
            text.raycastTarget = false;
            return text;
        }

        Button AddButton(RectTransform rect, string value, Color color, int size)
        {
            var image = rect.gameObject.AddComponent<Image>();
            image.color = color;
            var button = rect.gameObject.AddComponent<Button>();
            button.targetGraphic = image;
            Label(value, rect, size, Color.white).alignment = TextAnchor.MiddleCenter;
            return button;
        }
    }
}
