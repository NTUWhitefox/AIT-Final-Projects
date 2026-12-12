using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.XR;
using UnityEngine.XR.Interaction.Toolkit;
using UnityEngine.XR.Interaction.Toolkit.Inputs.Readers;
using UnityEngine.XR.Interaction.Toolkit.Interactors;
using UnityEngine.XR.Interaction.Toolkit.UI;

namespace AIT.Riding
{
    // SampleScene uses XRUIInputModule + TrackedDeviceGraphicRaycaster.
    // These UI-only rays use the Starter Assets Position/Rotation fallback
    // and UI Press bindings, without adding locomotion to the seated rig.
    public sealed class RideControllerUI : MonoBehaviour
    {
        public IReadOnlyList<XRRayInteractor> Rays => rays;
        readonly List<XRRayInteractor> rays = new List<XRRayInteractor>();
        readonly List<InputAction> actions = new List<InputAction>();
        // Ray and hit dot are drawn here, not by XRInteractorLineVisual: in the Player its hit
        // landed behind the menu. The dot sits where the controller ray meets the menu plane.
        // Yellow: XRI's UI raycast also reports a hit (hover/click works). Red: the ray is on
        // the menu but XRI reports no UI hit, so a click would not register.
        sealed class Pointer { public XRRayInteractor ray; public LineRenderer line; public Transform dot; public MeshRenderer dotRenderer; }
        readonly List<Pointer> pointers = new List<Pointer>();
        // Hit dot keeps a fixed angular size (~1.6°) whatever the distance; ray is 6 mm wide.
        const float ReticleAngularSize = .028f, RayWidth = .006f, IdleRayLength = 1.5f;
        static readonly Color UiHitColor = new Color(1, .85f, .2f), NoUiHitColor = new Color(1, .25f, .2f);
        static readonly Color RayOnMenu = new Color(.2f, .9f, 1), RayIdle = new Color(.6f, .7f, .8f, .45f);
        public RectTransform Menu { get; set; }
        Camera uiCamera;
        Material lineMaterial, reticleMaterial;
        MaterialPropertyBlock dotColor;
        readonly Vector3[] corners = new Vector3[4];

        public void Configure()
        {
            var module = GetComponent<XRUIInputModule>();
            uiCamera = module.uiCamera;
            module.enableXRInput = true;
            module.enableMouseInput = module.enableTouchInput = module.enableGamepadInput = module.enableJoystickInput = false;
            module.trackedScrollDeltaMultiplier = .2f;
            var manager = gameObject.AddComponent<XRInteractionManager>();
            // The menu draws on top of the world (RideSetupUI.ApplyOverlayMaterial). The ray and
            // its hit marker must draw after it, also ignoring depth, or the menu hides them and
            // the ray looks as if it passes straight through the panel.
            lineMaterial = OverlayMaterial(Color.white, 4001);
            reticleMaterial = OverlayMaterial(Color.white, 4002);
            dotColor = new MaterialPropertyBlock();
            Application.onBeforeRender += Refresh;
            CreateRay("LeftHand", manager);
            CreateRay("RightHand", manager);
        }
        void CreateRay(string hand, XRInteractionManager manager)
        {
            var obj = new GameObject(hand + " UI Ray");
            obj.SetActive(false); obj.layer = 2; obj.transform.SetParent(transform, false);
            string device = "<XRController>{" + hand + "}";
            var driver = obj.AddComponent<TrackedPoseDriver>();
            var position = Action(hand + " Position", InputActionType.Value, "Vector3");
            position.AddCompositeBinding("Vector3Fallback").With("first", device + "/pointerPosition").With("second", device + "/devicePosition");
            var rotation = Action(hand + " Rotation", InputActionType.Value, "Quaternion");
            rotation.AddCompositeBinding("QuaternionFallback").With("first", device + "/pointerRotation").With("second", device + "/deviceRotation");
            var tracking = Action(hand + " Tracking", InputActionType.Value, "Integer"); tracking.AddBinding(device + "/trackingState");
            driver.positionInput = new InputActionProperty(position);
            driver.rotationInput = new InputActionProperty(rotation);
            driver.trackingStateInput = new InputActionProperty(tracking);
            var ray = obj.AddComponent<XRRayInteractor>();
            ray.interactionManager = manager; ray.enableUIInteraction = true;
            ray.maxRaycastDistance = 5; ray.raycastMask = 1 << 2; // Same layer as the menu.
            ray.referenceFrame = transform;
            var press = new XRInputButtonReader("UI Press", inputSourceMode: XRInputButtonReader.InputSourceMode.InputAction);
            press.inputActionPerformed.AddBinding(device + "/{TriggerButton}");
            press.inputActionValue.AddBinding(device + "/{Trigger}");
            actions.Add(press.inputActionPerformed); actions.Add(press.inputActionValue);
            ray.uiPressInput = press;
            var scroll = new XRInputValueReader<Vector2>("UI Scroll", XRInputValueReader.InputSourceMode.InputAction);
            scroll.inputAction.AddBinding(device + "/{Primary2DAxis}");
            actions.Add(scroll.inputAction);
            ray.uiScrollInput = scroll;
            var line = obj.AddComponent<LineRenderer>();
            line.sharedMaterial = lineMaterial; line.useWorldSpace = true; line.positionCount = 2;
            line.startWidth = line.endWidth = RayWidth; line.numCapVertices = 2;
            line.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off; line.receiveShadows = false;
            var dot = CreateReticle(hand, transform);
            pointers.Add(new Pointer { ray = ray, line = line, dot = dot.transform, dotRenderer = dot.GetComponent<MeshRenderer>() });
            rays.Add(ray); obj.SetActive(true);
        }
        static Material OverlayMaterial(Color color, int queue)
        {
            var material = new Material(Canvas.GetDefaultCanvasMaterial()) { name = "Ride UI ray (always on top)", color = color };
            material.SetInt("unity_GUIZTestMode", (int)UnityEngine.Rendering.CompareFunction.Always);
            material.renderQueue = queue;
            return material;
        }
        // Dot at the hit point on the menu plane.
        GameObject CreateReticle(string hand, Transform parent)
        {
            var dot = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            dot.name = hand + " UI hit point";
            Destroy(dot.GetComponent<Collider>()); // must never block the ray itself
            dot.layer = 2; dot.transform.SetParent(parent, false);
            dot.transform.localScale = Vector3.one * .014f;
            var renderer = dot.GetComponent<MeshRenderer>();
            renderer.sharedMaterial = reticleMaterial;
            renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            dot.SetActive(false);
            return dot;
        }
        InputAction Action(string name, InputActionType type, string control)
        {
            var action = new InputAction(name, type, expectedControlType: control);
            actions.Add(action); return action;
        }
        void LateUpdate() => Refresh();

        // Runs after the poses are final (late update and again just before rendering).
        void Refresh()
        {
            if (!uiCamera) uiCamera = Camera.main;
            Plane plane = default;
            bool hasMenu = Menu && Menu.gameObject.activeInHierarchy;
            if (hasMenu)
            {
                Menu.GetWorldCorners(corners);
                plane = new Plane(corners[0], corners[1], corners[2]);
            }
            foreach (var p in pointers)
            {
                if (!p.ray || !p.ray.gameObject.activeInHierarchy) { if (p.dot) p.dot.gameObject.SetActive(false); continue; }
                var origin = p.ray.rayOriginTransform ? p.ray.rayOriginTransform : p.ray.transform;
                var ray = new Ray(origin.position, origin.forward);
                bool onMenu = false;
                Vector3 end = ray.GetPoint(IdleRayLength);
                if (hasMenu && plane.Raycast(ray, out float distance) && distance <= p.ray.maxRaycastDistance)
                {
                    Vector3 hit = ray.GetPoint(distance);
                    onMenu = Menu.rect.Contains((Vector2)Menu.InverseTransformPoint(hit));
                    if (onMenu) end = hit;
                }
                p.line.SetPosition(0, ray.origin);
                p.line.SetPosition(1, end);
                p.line.startColor = p.line.endColor = onMenu ? RayOnMenu : RayIdle;
                p.dot.gameObject.SetActive(onMenu);
                if (!onMenu) continue;
                p.dot.position = end;
                float eyeDistance = uiCamera ? Vector3.Distance(uiCamera.transform.position, end) : 1.3f;
                p.dot.localScale = Vector3.one * Mathf.Max(.01f, eyeDistance * ReticleAngularSize);
                dotColor.SetColor("_Color", p.ray.TryGetCurrentUIRaycastResult(out _) ? UiHitColor : NoUiHitColor);
                p.dotRenderer.SetPropertyBlock(dotColor);
            }
        }
        public void SetMenuOpen(bool open)
        {
            foreach (var ray in rays) ray.gameObject.SetActive(open);
            foreach (var p in pointers) if (p.dot) p.dot.gameObject.SetActive(false);
        }
        void OnDestroy()
        {
            Application.onBeforeRender -= Refresh;
            // Disable consumers before releasing their embedded actions.
            foreach (var ray in rays) if (ray) ray.gameObject.SetActive(false);
            foreach (var action in actions) action.Dispose();
            foreach (var material in new[] { lineMaterial, reticleMaterial })
                if (material) { if (Application.isPlaying) Destroy(material); else DestroyImmediate(material); }
        }
    }
}
