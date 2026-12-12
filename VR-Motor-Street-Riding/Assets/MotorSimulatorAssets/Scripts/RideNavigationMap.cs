using UnityEngine;
using UnityEngine.UI;

namespace AIT.Riding
{
    [RequireComponent(typeof(CanvasRenderer))]
    public sealed class RideNavigationMap : MaskableGraphic
    {
        NavigationLine route;
        float routeStart;
        Rect district, view;
        RawImage background;
        bool live;
        Vector3 marker;
        float yaw;
        Quaternion mapRotation;
        static readonly Color32 RouteBlue = new Color32(70, 168, 243, 255);

        internal static RideNavigationMap Create(RectTransform rect, RideDistrictMap map, Vector3[] route)
        {
            rect.gameObject.AddComponent<RectMask2D>();
            var background = Child("Street map", rect).gameObject.AddComponent<RawImage>();
            background.texture = map.mapTexture;
            background.raycastTarget = false;
            background.rectTransform.anchorMin = background.rectTransform.anchorMax = new Vector2(.5f, .5f);
            var graphic = Child("Route", rect).gameObject.AddComponent<RideNavigationMap>();
            graphic.district = map.worldBounds;
            graphic.route = route is { Length: > 1 } ? new NavigationLine(route) : null;
            graphic.background = background;
            graphic.raycastTarget = false;
            return graphic;
        }

        static RectTransform Child(string name, RectTransform parent)
        {
            var child = new GameObject(name, typeof(RectTransform)).GetComponent<RectTransform>();
            child.gameObject.layer = parent.gameObject.layer;
            child.SetParent(parent, false);
            child.anchorMin = Vector2.zero;
            child.anchorMax = Vector2.one;
            child.offsetMin = child.offsetMax = Vector2.zero;
            return child;
        }

        internal void SetRoute(NavigationLine line, float start)
        {
            if (route == line && Mathf.Approximately(routeStart, start)) return;
            route = line;
            routeStart = start;
            SetVerticesDirty();
        }

        internal void Show(Rect bounds, float aspect, bool live = false, Vector3 marker = default, float yaw = 0, bool headingUp = false)
        {
            this.live = live;
            this.marker = marker;
            this.yaw = headingUp ? 0 : yaw;
            mapRotation = Quaternion.Euler(0, 0, headingUp ? yaw : 0);
            float width = Mathf.Max(bounds.width, bounds.height * aspect);
            float height = Mathf.Max(bounds.height, bounds.width / aspect);
            view = new Rect(bounds.center - new Vector2(width, height) / 2, new Vector2(width, height));
            var scale = new Vector2(rectTransform.rect.width / width, rectTransform.rect.height / height);
            background.rectTransform.sizeDelta = Vector2.Scale(district.size, scale);
            background.rectTransform.anchoredPosition = Vector2.Scale(mapRotation * (district.center - view.center), scale);
            background.rectTransform.localRotation = mapRotation;
            SetVerticesDirty();
        }

        protected override void OnPopulateMesh(VertexHelper mesh)
        {
            mesh.Clear();
            if (view.width <= 0) return;
            Rect rect = GetPixelAdjustedRect();
            Vector2 Point(Vector3 p)
            {
                var offset = mapRotation * new Vector2(p.x - view.center.x, p.z - view.center.y);
                return rect.center + new Vector2(offset.x / view.width * rect.width, offset.y / view.height * rect.height);
            }
            var points = route?.Points;
            for (int i = 1; points != null && i < points.Length; i++)
            {
                float segmentEnd = route.StationAt(i);
                if (segmentEnd <= routeStart) continue;
                float segmentStart = route.StationAt(i - 1);
                Vector3 start = segmentStart >= routeStart ? points[i - 1] :
                    Vector3.Lerp(points[i - 1], points[i], Mathf.InverseLerp(segmentStart, segmentEnd, routeStart));
                Vector2 a = Point(start), b = Point(points[i]);
                Vector2 edge = b - a;
                if (edge.sqrMagnitude < .0001f) continue;
                Vector2 normal = new Vector2(-edge.y, edge.x).normalized * (live ? 4 : 3);
                Quad(mesh, a + normal, b + normal, b - normal, a - normal, RouteBlue);
            }
            if (live)
            {
                var centre = Point(marker);
                var direction = (Vector2)(Quaternion.Euler(0, 0, -yaw) * Vector3.up);
                var side = new Vector2(direction.y, -direction.x);
                Triangle(mesh, centre + direction * 37, centre - direction * 22 + side * 25,
                    centre - direction * 22 - side * 25, new Color32(23, 39, 53, 255));
                Triangle(mesh, centre + direction * 32, centre - direction * 18 + side * 21,
                    centre - direction * 18 - side * 21, new Color32(255, 255, 255, 255));
                Triangle(mesh, centre + direction * 22, centre - direction * 11 + side * 13,
                    centre - direction * 11 - side * 13, new Color32(26, 99, 207, 255));
            }
            else if (points != null)
            {
                Diamond(mesh, Point(points[0]), 8, new Color32(122, 224, 165, 255));
                Diamond(mesh, Point(points[^1]), 8, new Color32(255, 177, 117, 255));
            }
        }

        static void Diamond(VertexHelper mesh, Vector2 center, float size, Color32 tint) =>
            Quad(mesh, center + Vector2.up * size, center + Vector2.right * size, center - Vector2.up * size, center - Vector2.right * size, tint);

        static void Quad(VertexHelper mesh, Vector2 a, Vector2 b, Vector2 c, Vector2 d, Color32 tint)
        {
            int start = mesh.currentVertCount;
            mesh.AddVert(a, tint, Vector2.zero); mesh.AddVert(b, tint, Vector2.zero);
            mesh.AddVert(c, tint, Vector2.zero); mesh.AddVert(d, tint, Vector2.zero);
            mesh.AddTriangle(start, start + 1, start + 2);
            mesh.AddTriangle(start, start + 2, start + 3);
        }

        static void Triangle(VertexHelper mesh, Vector2 a, Vector2 b, Vector2 c, Color32 tint)
        {
            int start = mesh.currentVertCount;
            mesh.AddVert(a, tint, Vector2.zero); mesh.AddVert(b, tint, Vector2.zero); mesh.AddVert(c, tint, Vector2.zero);
            mesh.AddTriangle(start, start + 1, start + 2);
        }
    }

    sealed class RideNavigationPhone
    {
        const float MapFraction = .76f;
        readonly RideNavigationTrial trial;
        readonly Transform[] mounts;
        readonly GameObject[] displays = new GameObject[2];
        readonly RideNavigationMap[] maps = new RideNavigationMap[2];
        readonly Text[] labels = new Text[2];
        readonly Font font;
        float nextRefresh;

        internal RideNavigationPhone(RideNavigationTrial trial, RideDistrictMap map, Transform left, Transform right)
        {
            this.trial = trial;
            mounts = new[] { left, right };
            font = Font.CreateDynamicFontFromOSFont(new[] { "Microsoft JhengHei", "Arial" }, 40);
            for (int i = 0; i < mounts.Length; i++)
            {
                var screen = mounts[i].Find("Display").GetComponent<RectTransform>();
                displays[i] = screen.gameObject;
                var view = new GameObject("Navigation content", typeof(RectTransform)).GetComponent<RectTransform>();
                view.gameObject.layer = screen.gameObject.layer;
                view.SetParent(screen, false);
                view.anchorMin = Vector2.zero; view.anchorMax = Vector2.one;
                view.offsetMin = view.offsetMax = Vector2.zero;
                var header = Region("Instruction", view, new Vector2(0, MapFraction), Vector2.one);
                header.gameObject.AddComponent<Image>().color = new Color32(28, 67, 79, 255);
                var text = Region("Next turn", header, Vector2.zero, Vector2.one).gameObject.AddComponent<Text>();
                text.font = font; text.fontSize = 50; text.color = Color.white;
                text.alignment = TextAnchor.MiddleCenter;
                text.raycastTarget = false;
                labels[i] = text;
                maps[i] = RideNavigationMap.Create(Region("Map viewport", view, Vector2.zero, new Vector2(1, MapFraction)), map, null);
                displays[i].SetActive(false);
                mounts[i].gameObject.SetActive(false);
            }
        }

        static RectTransform Region(string name, RectTransform parent, Vector2 lower, Vector2 upper)
        {
            var rect = new GameObject(name, typeof(RectTransform)).GetComponent<RectTransform>();
            rect.gameObject.layer = parent.gameObject.layer;
            rect.SetParent(parent, false);
            rect.anchorMin = lower; rect.anchorMax = upper;
            rect.offsetMin = rect.offsetMax = Vector2.zero;
            return rect;
        }

        internal void Refresh(Vector3 position, float yaw)
        {
            int selected = (int)trial.PhoneSide;
            for (int i = 0; i < mounts.Length; i++)
            {
                bool visible = trial.ShowingPhone && i == selected;
                if (mounts[i].gameObject.activeSelf != visible) mounts[i].gameObject.SetActive(visible);
                if (!visible) displays[i].SetActive(false);
            }
            bool guidance = trial.ShowingGuidance;
            if (!guidance && !trial.ShowingFreeMap)
            {
                displays[selected].SetActive(false);
                nextRefresh = 0;
                return;
            }
            displays[selected].SetActive(true);
            if (Time.unscaledTime >= nextRefresh)
            {
                nextRefresh = Time.unscaledTime + .12f;
                if (guidance)
                {
                    trial.NextInstruction(position, out string instruction, out int metres);
                    labels[selected].text = metres >= 0 ? $"{instruction}\n{metres} m" : instruction;
                }
                else labels[selected].text = "目前位置";
            }
            var centre = position + (trial.HeadingUp ? Quaternion.Euler(0, yaw, 0) * Vector3.forward : Vector3.forward) * 9;
            var map = maps[selected];
            map.SetRoute(guidance ? trial.GuidanceLine : null, guidance ? trial.GuidanceProgress(position) : 0);
            map.Show(new Rect(centre.x - 38, centre.z - 58, 76, 116), 320f / (600 * MapFraction), true, position, yaw, trial.HeadingUp);
        }

        internal void Dispose() { if (font) Object.Destroy(font); }
    }
}
