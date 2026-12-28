using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UIElements;

namespace RuntimeWorldBuilder.Runtime.Features
{
    /// One place that answers "is the mouse on the UI?" for every tool, so clicks never go through a panel.
    ///
    /// - OverUI: the pointer is over a visible, pickable UI Toolkit element (any UIDocument in the scene).
    /// - BlocksPointer: OverUI, OR a mouse button that went down on the UI is still held. This stops a drag that
    ///   started on a slider/scroll view from sculpting or painting the terrain once it leaves the panel.
    /// - Typing: a text field has keyboard focus (tools should ignore their shortcut keys).
    ///
    /// Updated once per frame, before any tool runs (see Driver).
    public static class UIPointer
    {
        public static bool OverUI { get; private set; }
        public static bool PressStartedOnUI { get; private set; }
        public static bool BlocksPointer => OverUI || PressStartedOnUI;
        public static bool Typing { get; private set; }

        /// Screen area (top-left origin) of an OnGUI panel, which UI Toolkit does not know about. Empty = none.
        public static Rect GuiPanel;

        static readonly List<UIDocument> docs = new();
        static float nextFind;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics()
        {
            OverUI = PressStartedOnUI = Typing = false;
            GuiPanel = default;
            docs.Clear();
            nextFind = 0f;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void CreateDriver()
        {
            var go = new GameObject("UIPointer") { hideFlags = HideFlags.HideInHierarchy };
            Object.DontDestroyOnLoad(go);
            go.AddComponent<Driver>();
        }

        [DefaultExecutionOrder(-10000)]   // before every tool's Update
        sealed class Driver : MonoBehaviour
        {
            void Update() => Refresh();
        }

        static void Refresh()
        {
            if (Time.unscaledTime >= nextFind || docs.Exists(d => d == null))
            {
                docs.Clear();
                docs.AddRange(Object.FindObjectsByType<UIDocument>(FindObjectsSortMode.None));
                nextFind = Time.unscaledTime + 1f;
            }

            Vector2 screen = Input.touchCount > 0 ? Input.GetTouch(0).position : (Vector2)Input.mousePosition;
            bool over = GuiPanel.Contains(new Vector2(screen.x, Screen.height - screen.y)), typing = false;
            foreach (var doc in docs)
            {
                if (doc == null || !doc.isActiveAndEnabled) continue;
                var root = doc.rootVisualElement;
                var panel = root?.panel;
                if (panel == null) continue;

                if (!over)
                {
                    var picked = panel.Pick(RuntimePanelUtils.ScreenToPanel(panel, screen));
                    over = IsBlocking(picked, root);
                }
                if (!typing)
                {
                    var f = panel.focusController?.focusedElement as VisualElement;
                    // any text-like input: TextField AND the number boxes on sliders (FloatField / IntegerField)
                    for (var e = f; e != null && !typing; e = e.parent) typing = e.ClassListContains(TextInputBaseField<string>.ussClassName);
                }
            }
            OverUI = over;
            Typing = typing;

            bool down = Input.GetMouseButtonDown(0) || Input.GetMouseButtonDown(1) || Input.GetMouseButtonDown(2);
            bool held = Input.GetMouseButton(0) || Input.GetMouseButton(1) || Input.GetMouseButton(2);
            if (down) PressStartedOnUI = over;
            else if (!held) PressStartedOnUI = false;
        }

        /// The full-screen root / template container and click-through (picking-mode Ignore) layout wrappers
        /// do not count: only real visible widgets and panels block the terrain.
        static bool IsBlocking(VisualElement e, VisualElement root)
        {
            if (e == null || e == root || e.parent == null) return false;
            if (e.pickingMode == PickingMode.Ignore) return false;
            for (var p = e; p != null; p = p.parent)
            {
                var s = p.resolvedStyle;
                if (s.display == DisplayStyle.None || s.visibility == Visibility.Hidden || s.opacity <= 0.01f) return false;
            }
            return true;
        }
    }
}
