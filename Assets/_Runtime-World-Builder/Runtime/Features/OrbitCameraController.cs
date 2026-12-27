using RuntimeWorldBuilder.Runtime.Import;
using UnityEngine;

namespace RuntimeWorldBuilder.Runtime.Features
{
    /// Orbit / pan / zoom camera for viewing the runtime terrain from any angle.
    /// Put it on the Main Camera (and disable any other camera-move script on it).
    /// Because the tools raycast from Camera.main, points can be added from any view.
    ///
    /// Unity Scene-view controls:
    ///   RMB hold = look around, + WASD/QE = fly (Shift = fast, scroll while flying = fly speed)
    ///   Alt + LMB = orbit pivot | Alt + RMB = zoom | MMB = pan | F = focus point under cursor
    /// Also: Middle-drag + Ctrl = orbit | Scroll wheel / trackpad two-finger scroll = zoom
    /// Keys:   Arrows = orbit | Shift + Arrows = pan | PageUp/PageDown = zoom
    ///         Home = frame the whole terrain (north up) | End / Keypad7 = top-down | Keypad1 = front | Keypad3 = right | Keypad9 = opposite side
    /// Scroll ALWAYS zooms the camera. Brush / stamp size is changed with + and - (see SizeKeys).
    [DisallowMultipleComponent]
    [RequireComponent(typeof(Camera))]
    public class OrbitCameraController : MonoBehaviour
    {
        [Header("Default view")]
        [Tooltip("Tilt of the opening view. 0 = level with the ground, 90 = straight down.")]
        [SerializeField, Range(5f, 89f)] float defaultPitch = 40f;
        [Tooltip("Spare room around the terrain. 1 = touching the screen edges, 1.1 = 10% border.")]
        [SerializeField] float frameMargin = 1.08f;

        [Header("Orbit")]
        [SerializeField] float orbitSpeed = 3f;            // degrees per mouse unit
        [SerializeField] float keyOrbitSpeed = 90f;        // degrees per second
        [SerializeField] Vector2 pitchLimits = new(-85f, 89f);

        [Header("Fly (RMB + WASD)")]
        [SerializeField] float lookSpeed = 2.5f;
        [SerializeField] float flySpeed = 60f;             // m/s, scroll while holding RMB to change
        [SerializeField] float fastMultiplier = 4f;

        [Header("Pan / Zoom")]
        [SerializeField] float panSpeed = 1f;
        [SerializeField] float zoomSpeed = 0.1f;           // fraction of distance per scroll notch
        [SerializeField] float minDistance = 20f;
        [SerializeField] float maxDistance = 8000f;

        [Header("Feel")]
        [SerializeField] float smoothing = 14f;            // higher = snappier, 0 = instant

        Camera cam;

        Vector3 target;
        float yaw, pitch = 40f, distance = 800f;
        Vector3 cTarget; float cYaw, cPitch, cDistance;    // smoothed (current) values
        bool focused;
        bool dragOrbit, dragPan, dragLook, dragZoom;
        public static bool IsNavigating { get; private set; }
        /// True while the user is steering the camera (Alt held, RMB held, or any nav drag): tools should ignore clicks / keys.
        public static bool BlocksTools =>
            IsNavigating || Input.GetMouseButton(1) || Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt);

        public float Yaw { get => yaw; set => yaw = Mathf.Repeat(value, 360f); }
        public float Pitch { get => pitch; set => pitch = Mathf.Clamp(value, pitchLimits.x, pitchLimits.y); }
        public float Distance { get => distance; set => distance = Mathf.Clamp(value, minDistance, maxDistance); }

        void Awake() => cam = GetComponent<Camera>();

        void Start()
        {
            if (!focused)
            {
                // adopt whatever pose the camera already has
                var e = transform.eulerAngles;
                yaw = e.y;
                pitch = Mathf.Clamp(e.x > 180f ? e.x - 360f : e.x, pitchLimits.x, pitchLimits.y);
                target = transform.position + transform.forward * distance;
                Snap();
            }
        }

        /// Opening view: looking north (+Z points up the screen), tilted, with the WHOLE terrain inside the screen.
        /// The distance is computed from the camera's field of view and aspect ratio and the real terrain box.
        public void FrameBounds(Bounds b)
        {
            if (cam == null) cam = GetComponent<Camera>();
            focused = true;

            yaw = 0f;
            pitch = Mathf.Clamp(defaultPitch, pitchLimits.x, pitchLimits.y);
            target = b.center;

            var inv = Quaternion.Inverse(Quaternion.Euler(pitch, yaw, 0f));
            float tanV = Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad);
            float tanH = tanV * cam.aspect;

            // Every corner of the box must fit: |x| <= depth * tanH and |y| <= depth * tanV, with depth = distance + z
            float need = minDistance;
            Vector3 e = b.extents;
            for (int i = 0; i < 8; i++)
            {
                var corner = new Vector3((i & 1) == 0 ? -e.x : e.x, (i & 2) == 0 ? -e.y : e.y, (i & 4) == 0 ? -e.z : e.z);
                Vector3 c = inv * corner;   // camera space, relative to the target
                need = Mathf.Max(need, Mathf.Abs(c.x) / tanH - c.z, Mathf.Abs(c.y) / tanV - c.z);
            }

            distance = need * frameMargin;
            maxDistance = Mathf.Max(maxDistance, distance * 3f);
            cam.farClipPlane = Mathf.Max(cam.farClipPlane, (distance + b.size.magnitude) * 1.5f);
            Snap();
        }

        /// Kept for older callers. Prefer FrameBounds.
        public void FocusOn(Vector3 center, float span) =>
            FrameBounds(new Bounds(center, new Vector3(span, Mathf.Max(1f, span * 0.1f), span)));

        /// Smoothly turn to a heading / tilt (used by the compass and axis gizmo).
        public void SetView(float yawDegrees, float pitchDegrees)
        {
            Yaw = yawDegrees;
            Pitch = pitchDegrees;
        }

        void Snap()
        {
            cTarget = target; cYaw = yaw; cPitch = pitch; cDistance = distance;
            Apply();
        }

        void Update()
        {
            bool shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
            // camera drags / wheel zoom must not start on a panel (wheel over a scroll view scrolls it instead)
            bool overUI = UIPointer.OverUI || HeightmapImportTool.OverPanel;

            // ---- mouse (Unity Scene view). A drag that started in the viewport continues over panels. ----
            bool alt = Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt);
            bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
            if (!overUI)
            {
                if (Input.GetMouseButtonDown(0) && alt) dragOrbit = true;
                if (Input.GetMouseButtonDown(1)) { if (alt) dragZoom = true; else dragLook = true; }
                if (Input.GetMouseButtonDown(2)) { if (ctrl) dragOrbit = true; else dragPan = true; }
            }
            if (Input.GetMouseButtonUp(0)) dragOrbit = false;
            if (Input.GetMouseButtonUp(1)) dragLook = dragZoom = false;
            if (Input.GetMouseButtonUp(2)) dragPan = dragOrbit = false;
            IsNavigating = dragOrbit || dragPan || dragLook || dragZoom;

            float mx = Input.GetAxis("Mouse X"), my = Input.GetAxis("Mouse Y");
            float dt = Time.unscaledDeltaTime;
            if (dragOrbit)
            {
                Yaw += mx * orbitSpeed;
                Pitch -= my * orbitSpeed;
            }
            else if (dragPan)
            {
                PanScreen(-mx, -my, distance * 0.02f * panSpeed);
            }
            else if (dragZoom)
            {
                Distance = distance * (1f - (mx + my) * 0.03f);
            }
            else if (dragLook)
            {
                // first-person look: rotate around the camera itself, keep the pivot in front of it
                Vector3 eye = target - Quaternion.Euler(pitch, yaw, 0f) * Vector3.forward * distance;
                Yaw += mx * lookSpeed;
                Pitch -= my * lookSpeed;
                var rot = Quaternion.Euler(pitch, yaw, 0f);

                float speed = flySpeed * (shift ? fastMultiplier : 1f);
                var move = new Vector3(
                    (Input.GetKey(KeyCode.D) ? 1f : 0f) - (Input.GetKey(KeyCode.A) ? 1f : 0f),
                    (Input.GetKey(KeyCode.E) ? 1f : 0f) - (Input.GetKey(KeyCode.Q) ? 1f : 0f),
                    (Input.GetKey(KeyCode.W) ? 1f : 0f) - (Input.GetKey(KeyCode.S) ? 1f : 0f));
                eye += (rot * new Vector3(move.x, 0f, move.z) + Vector3.up * move.y) * speed * dt;
                target = eye + rot * Vector3.forward * distance;

                float sc = Input.mouseScrollDelta.y;
                if (sc != 0f) flySpeed = Mathf.Clamp(flySpeed * (1f + sc * 0.15f), 2f, 2000f);
            }

            // ---- zoom: scroll wheel / trackpad (not while flying: there it sets fly speed) ----
            float scroll = Mathf.Clamp(Input.mouseScrollDelta.y, -3f, 3f);
            if (scroll != 0f && !overUI && !dragLook)
                Distance = distance * (1f - scroll * zoomSpeed);
            if (Input.GetKey(KeyCode.PageUp)) Distance = distance * (1f - 1.5f * dt);
            if (Input.GetKey(KeyCode.PageDown)) Distance = distance * (1f + 1.5f * dt);

            // ---- F: focus the point under the cursor ----
            if (Input.GetKeyDown(KeyCode.F) && !dragLook && cam != null &&
                Physics.Raycast(cam.ScreenPointToRay(Input.mousePosition), out var fhit, 20000f))
            {
                target = fhit.point;
                Distance = Mathf.Min(distance, 150f);
            }

            // ---- keyboard orbit / pan ----
            float h = (Input.GetKey(KeyCode.RightArrow) ? 1f : 0f) - (Input.GetKey(KeyCode.LeftArrow) ? 1f : 0f);
            float v = (Input.GetKey(KeyCode.UpArrow) ? 1f : 0f) - (Input.GetKey(KeyCode.DownArrow) ? 1f : 0f);
            if (h != 0f || v != 0f)
            {
                if (shift) Pan(h * dt, v * dt, distance * 0.6f * panSpeed);
                else { Yaw += h * keyOrbitSpeed * dt; Pitch += v * keyOrbitSpeed * dt; }
            }

            // ---- view presets ----
            if (Input.GetKeyDown(KeyCode.Home)) ReframeFromWorld();
            if (Input.GetKeyDown(KeyCode.End) || Input.GetKeyDown(KeyCode.Keypad7)) Pitch = pitchLimits.y;
            if (Input.GetKeyDown(KeyCode.Keypad1)) { Yaw = 0f; Pitch = 15f; }
            if (Input.GetKeyDown(KeyCode.Keypad3)) { Yaw = 270f; Pitch = 15f; }
            if (Input.GetKeyDown(KeyCode.Keypad9)) Yaw += 180f;
        }

        void LateUpdate()
        {
            float k = smoothing <= 0f ? 1f : 1f - Mathf.Exp(-smoothing * Time.unscaledDeltaTime);
            cTarget = Vector3.Lerp(cTarget, target, k);
            cYaw = Mathf.LerpAngle(cYaw, yaw, k);
            cPitch = Mathf.Lerp(cPitch, pitch, k);
            cDistance = Mathf.Lerp(cDistance, distance, k);
            Apply();
        }

        void Apply()
        {
            var rot = Quaternion.Euler(cPitch, cYaw, 0f);
            transform.SetPositionAndRotation(cTarget + rot * new Vector3(0f, 0f, -cDistance), rot);
        }

        /// Moves the pivot along the camera's right axis and the ground-plane forward axis.
        void Pan(float right, float forward, float scale)
        {
            var yawRot = Quaternion.Euler(0f, yaw, 0f);
            target += (yawRot * Vector3.right * right + yawRot * Vector3.forward * forward) * scale;
        }

        /// Pans in screen space (right / up of the camera), like Unity's MMB pan.
        void PanScreen(float right, float up, float scale)
        {
            var rot = Quaternion.Euler(pitch, yaw, 0f);
            target += (rot * Vector3.right * right + rot * Vector3.up * up) * scale;
        }

        void ReframeFromWorld()
        {
            if (!Core.Service.ServiceRegistry.TryResolve<World.TerrainWorld>(out var world)) return;
            FrameBounds(world.GetBounds());
        }
    }
}