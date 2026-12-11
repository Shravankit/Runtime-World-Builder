using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using RuntimeWorldBuilder.Core.Service;
using RuntimeWorldBuilder.Runtime.Features;
using RuntimeWorldBuilder.Runtime.World;
using RuntimeWorldBuilder.SO.Settings;
using UnityEngine;
using UnityEngine.UIElements;

namespace Showcase
{
    /// Scripted, hands-free tour of the Runtime World Builder for recording a video.
    /// Lives in its own folder and changes no project code: tools are picked through their real UI buttons,
    /// and terrain clicks / brush strokes are fed straight to WorldEditorTool.
    /// Started by Tools > Showcase > Record LinkedIn Video (see Editor/ShowcaseRecorder.cs).
    public class ShowcaseDirector : MonoBehaviour
    {
        public static void Begin(Action onStarted, Action onFinished)
        {
            var d = new GameObject("ShowcaseDirector").AddComponent<ShowcaseDirector>();
            d.onStarted = onStarted;
            d.onFinished = onFinished;
        }

        Action onStarted, onFinished;
        OrbitCameraController orbit;
        WorldEditorTool tool;
        TerrainWorld world;
        TerrainSettings settings;
        VisualElement uiRoot, overlay, cursor, cursorRing;
        Label caption;
        Vector2 cursorPos = new(-200, -200);   // panel coordinates

        IEnumerator Start()
        {
            Application.runInBackground = true;

            // wait for the world; if the scene wants "Edit Chunk (0,0)" pressed first, press it
            yield return new WaitForSeconds(1f);
            float nextPress = 0f;
            while (!ServiceRegistry.TryResolve(out world) || !ServiceRegistry.TryResolve(out settings))
            {
                if (Time.time >= nextPress)
                {
                    var btn = FindFirstObjectByType<UIDocument>()?.rootVisualElement?.Q<Button>("btn-edit-chunk");
                    if (btn != null)
                        using (var e = NavigationSubmitEvent.GetPooled()) { e.target = btn; btn.SendEvent(e); }
                    nextPress = Time.time + 5f;
                }
                yield return null;
            }
            yield return new WaitForSeconds(3f);

            var cam = Camera.main;
            orbit = cam != null ? cam.GetComponent<OrbitCameraController>() : null;
            tool = FindFirstObjectByType<WorldEditorTool>();
            uiRoot = FindFirstObjectByType<UIDocument>()?.rootVisualElement;
            if (orbit == null || tool == null || uiRoot == null)
            {
                Debug.LogError("[Showcase] Missing OrbitCameraController, WorldEditorTool or UIDocument.");
                onFinished?.Invoke();
                yield break;
            }
            BuildOverlay();

            onStarted?.Invoke();
            yield return null;
            yield return Script();
            onFinished?.Invoke();
        }

        // =====================================================================
        // The tour (about 75 seconds)
        // =====================================================================
        IEnumerator Script()
        {
            var b = world.GetBounds();
            Vector3 c = b.center;
            float S = Mathf.Min(b.extents.x, b.extents.z);
            float wide = Mathf.Max(S * 2.4f, 300f);
            float close = Mathf.Clamp(S * 0.9f, 150f, 1200f);
            float startYaw = orbit.Yaw;

            // 1. establishing shot
            yield return CameraTo(c, startYaw, 38f, wide, 0.5f);
            Caption("Runtime World Builder");
            yield return Orbit(35f, 4.5f);
            Caption("A terrain editor that runs inside the game");
            yield return Orbit(25f, 3.5f);

            // 2. sculpt
            Vector3 m = Ground(c + new Vector3(S * 0.15f, 0f, S * 0.3f));
            Caption("Sculpt mountains with a brush, live");
            yield return ClickButton("rail-sculpt");
            yield return ClickButton("btn-tool-hill");
            SetSlider("sld-brush-radius", Mathf.Clamp(S * 0.12f, 30f, 100f));
            SetSlider("sld-brush-strength", 1f);
            yield return CameraTo(m, orbit.Yaw + 20f, 35f, close, 1.5f);
            yield return Stroke(Spiral(m, S * 0.18f, 3f), 5f);
            Caption("Erosion carves natural ridges");
            yield return ClickButton("btn-tool-erosion");
            yield return Stroke(Spiral(m, S * 0.14f, 2f), 3f);
            yield return Orbit(30f, 2.5f);

            // 3. river
            Caption("Rivers cut their own bed through the land");
            yield return CameraTo(c, orbit.Yaw - 25f, 55f, close * 1.4f, 1.5f);
            yield return ClickButton("rail-water");
            yield return ClickButton("btn-builder-river");
            foreach (var p in Path(c, S, -0.15f, 0.12f)) yield return ClickWorld(p);
            yield return ClickButton("btn-water-finish");
            yield return Wait(2.5f);

            // 4. lake
            Caption("Drop in lakes and ponds");
            yield return ClickButton("btn-builder-lake");
            yield return ClickWorld(Ground(c + new Vector3(-S * 0.35f, 0f, -S * 0.3f)));
            yield return Wait(2f);

            // 5. road
            Caption("Roads follow and grade the terrain");
            yield return ClickButton("rail-roads");
            foreach (var p in Path(c, S, 0.3f, -0.08f)) yield return ClickWorld(p);
            yield return ClickButton("btn-spline-finish");
            yield return Wait(2.5f);

            // 6. cinematic finale
            yield return ClickButton("btn-hide-ui");
            cursor.style.display = DisplayStyle.None;
            cursorRing.style.display = DisplayStyle.None;
            Caption("Procedural GPU grass, all the way to the horizon");
            yield return CameraTo(m, orbit.Yaw + 60f, 12f, close * 0.6f, 3f);
            yield return Orbit(50f, 7f);
            Caption("Built in Unity · Runtime World Builder");
            yield return CameraTo(c, orbit.Yaw + 40f, 30f, wide, 4f);
            yield return Orbit(25f, 4f);
            HideCaption();
            yield return Wait(1.5f);
        }

        // =====================================================================
        // Camera
        // =====================================================================
        IEnumerator CameraTo(Vector3 target, float yaw, float pitch, float dist, float seconds)
        {
            typeof(OrbitCameraController).GetField("target", Priv)?.SetValue(orbit, target);
            orbit.Yaw = yaw; orbit.Pitch = pitch; orbit.Distance = dist;
            yield return Wait(seconds);   // the controller's own smoothing eases the move
        }

        IEnumerator Orbit(float degrees, float seconds)
        {
            for (float t = 0; t < seconds; t += Time.deltaTime)
            {
                orbit.Yaw += degrees / seconds * Time.deltaTime;
                yield return null;
            }
        }

        static IEnumerator Wait(float s) { yield return new WaitForSeconds(s); }

        // =====================================================================
        // Tool driving
        // =====================================================================
        static readonly BindingFlags Priv = BindingFlags.Instance | BindingFlags.NonPublic;
        void CallTool(string method, params object[] args) =>
            typeof(WorldEditorTool).GetMethod(method, Priv)?.Invoke(tool, args);

        IEnumerator ClickButton(string name)
        {
            var btn = uiRoot.Q<Button>(name);
            if (btn == null) { Debug.LogWarning($"[Showcase] Button '{name}' not found."); yield break; }
            yield return null;   // let layout settle after the previous click
            if (btn.resolvedStyle.display != DisplayStyle.None && btn.worldBound.width > 0)
                yield return MoveCursor(btn.worldBound.center, 0.6f);
            Pulse();
            using (var e = NavigationSubmitEvent.GetPooled())
            {
                e.target = btn;
                btn.SendEvent(e);
            }
            yield return Wait(0.4f);
        }

        IEnumerator ClickWorld(Vector3 p)
        {
            yield return MoveCursor(WorldToPanel(p), 0.4f);
            Pulse();
            CallTool("HandleTerrainClick", world, settings, new Vector2(p.x, p.z));
            yield return Wait(0.15f);
        }

        IEnumerator Stroke(List<Vector3> pts, float seconds)
        {
            yield return MoveCursor(WorldToPanel(pts[0]), 0.5f);
            Pulse();
            CallTool("BeginStroke", world, settings, new Vector2(pts[0].x, pts[0].z));
            for (float t = 0; t < seconds; t += Time.deltaTime)
            {
                float f = t / seconds * (pts.Count - 1);
                int i = Mathf.Min((int)f, pts.Count - 2);
                var p = Vector3.Lerp(pts[i], pts[i + 1], f - i);
                SetCursor(WorldToPanel(p));
                CallTool("ApplyBrush", world, settings, new Vector2(p.x, p.z));
                yield return null;
            }
            CallTool("EndStroke");
            yield return Wait(0.3f);
        }

        // =====================================================================
        // Geometry
        // =====================================================================
        static Vector3 Ground(Vector3 p) =>
            Physics.Raycast(new Vector3(p.x, 20000f, p.z), Vector3.down, out var hit, 40000f) ? hit.point : p;

        static List<Vector3> Spiral(Vector3 center, float radius, float turns)
        {
            var l = new List<Vector3>();
            int n = Mathf.CeilToInt(turns * 24);
            for (int i = 0; i <= n; i++)
            {
                float t = i / (float)n, a = t * turns * Mathf.PI * 2f, r = radius * (1f - t * 0.85f);
                l.Add(Ground(center + new Vector3(Mathf.Cos(a) * r, 0f, Mathf.Sin(a) * r)));
            }
            return l;
        }

        static List<Vector3> Path(Vector3 c, float S, float zOffset, float wiggle)
        {
            var l = new List<Vector3>();
            for (int i = 0; i < 6; i++)
            {
                float t = i / 5f;
                l.Add(Ground(c + new Vector3(Mathf.Lerp(-0.55f, 0.55f, t) * S, 0f,
                                             (zOffset + Mathf.Sin(t * Mathf.PI * 2f) * wiggle) * S)));
            }
            return l;
        }

        Vector2 WorldToPanel(Vector3 w)
        {
            Vector3 s = Camera.main.WorldToScreenPoint(w);
            return RuntimePanelUtils.ScreenToPanel(uiRoot.panel, new Vector2(s.x, Screen.height - s.y));
        }

        void SetSlider(string name, float v)
        {
            var s = uiRoot.Q<Slider>(name);
            if (s != null) s.value = Mathf.Clamp(v, s.lowValue, s.highValue);
        }

        // =====================================================================
        // Overlay (UI Toolkit, so the recorder captures it with the rest of the UI)
        // =====================================================================
        void BuildOverlay()
        {
            overlay = new VisualElement { pickingMode = PickingMode.Ignore };
            overlay.style.position = Position.Absolute;
            overlay.style.left = overlay.style.top = overlay.style.right = overlay.style.bottom = 0;

            caption = new Label { pickingMode = PickingMode.Ignore };
            caption.style.position = Position.Absolute;
            caption.style.left = caption.style.right = 0;
            caption.style.bottom = Length.Percent(12);
            caption.style.unityTextAlign = TextAnchor.MiddleCenter;
            caption.style.fontSize = 40;
            caption.style.unityFontStyleAndWeight = FontStyle.Bold;
            caption.style.color = Color.white;
            caption.style.textShadow = new TextShadow { offset = new Vector2(2, 2), blurRadius = 6, color = new Color(0, 0, 0, 0.8f) };
            caption.style.opacity = 0;
            caption.style.transitionProperty = new List<StylePropertyName> { "opacity" };
            caption.style.transitionDuration = new List<TimeValue> { new(0.5f, TimeUnit.Second) };

            cursorRing = Dot(36, new Color(1, 1, 1, 0), 3, new Color(1, 1, 1, 0.85f));
            cursor = Dot(14, Color.white, 2, new Color(0, 0, 0, 0.5f));

            overlay.Add(caption);
            overlay.Add(cursorRing);
            overlay.Add(cursor);
            uiRoot.Add(overlay);
            overlay.BringToFront();
        }

        static VisualElement Dot(float size, Color fill, float border, Color borderColor)
        {
            var e = new VisualElement { pickingMode = PickingMode.Ignore };
            e.style.position = Position.Absolute;
            e.style.width = e.style.height = size;
            e.style.backgroundColor = fill;
            e.style.borderTopLeftRadius = e.style.borderTopRightRadius =
                e.style.borderBottomLeftRadius = e.style.borderBottomRightRadius = size * 0.5f;
            e.style.borderTopWidth = e.style.borderBottomWidth = e.style.borderLeftWidth = e.style.borderRightWidth = border;
            e.style.borderTopColor = e.style.borderBottomColor = e.style.borderLeftColor = e.style.borderRightColor = borderColor;
            return e;
        }

        void SetCursor(Vector2 p)
        {
            cursorPos = p;
            cursor.style.left = p.x - 7; cursor.style.top = p.y - 7;
            cursorRing.style.left = p.x - 18; cursorRing.style.top = p.y - 18;
        }

        IEnumerator MoveCursor(Vector2 to, float seconds)
        {
            Vector2 from = cursorPos.x < -100 ? uiRoot.layout.center : cursorPos;
            for (float t = 0; t < seconds; t += Time.deltaTime)
            {
                SetCursor(Vector2.Lerp(from, to, Mathf.SmoothStep(0, 1, t / seconds)));
                yield return null;
            }
            SetCursor(to);
        }

        void Pulse() => StartCoroutine(PulseRoutine());

        IEnumerator PulseRoutine()
        {
            for (float t = 0; t < 0.35f; t += Time.deltaTime)
            {
                float k = 1f + Mathf.Sin(t / 0.35f * Mathf.PI) * 0.6f;
                cursorRing.style.scale = new Scale(new Vector3(k, k, 1));
                cursorRing.style.backgroundColor = new Color(0.3f, 0.8f, 1f, 0.35f * (k - 1f) / 0.6f);
                yield return null;
            }
            cursorRing.style.scale = new Scale(Vector3.one);
            cursorRing.style.backgroundColor = new Color(1, 1, 1, 0);
        }

        void Caption(string text) => StartCoroutine(CaptionRoutine(text));

        IEnumerator CaptionRoutine(string text)
        {
            if (caption.resolvedStyle.opacity > 0.01f) { caption.style.opacity = 0; yield return Wait(0.5f); }
            caption.text = text;
            caption.style.opacity = 1;
        }

        void HideCaption() => caption.style.opacity = 0;
    }
}
