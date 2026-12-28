using System;
using UnityEditor;
using UnityEngine;

namespace RuntimeWorldBuilder.EditorTools
{
    /// One tab of the World Editor window that works with the mouse in the Scene view.
    [Serializable]
    public abstract class SceneTool
    {
        static readonly int ControlHint = "RuntimeWorldBuilder.SceneTool".GetHashCode();

        /// The window's text line.
        public string Status = "";

        /// <summary>The settings in the window.</summary>
        public abstract void OnPanel(EditorWorld w, SerializedProperty self);

        /// <summary>Drawing and keys in the Scene view. mouse is the ground under the pointer, null when there is none.</summary>
        protected abstract void OnScene(EditorWorld w, Event e, Vector3? mouse);

        protected abstract void OnPress(EditorWorld w, Event e, Vector3 at);
        protected virtual void OnDrag(EditorWorld w, Event e, Vector3 at) { }
        protected virtual void OnRelease(EditorWorld w) { }

        /// <summary>Called on every editor update (dt in seconds).</summary>
        public virtual void Tick(EditorWorld w, float dt) { }

        /// <summary>Stops whatever is in progress: tab changed, undo, world closed.</summary>
        public virtual void Cancel(EditorWorld w) { }

        /// <summary>Turns Scene view events into press / drag / release. Alt and the other mouse buttons stay with the Scene
        /// view camera.</summary>
        public void HandleScene(EditorWorld w)
        {
            var e = Event.current;
            int id = GUIUtility.GetControlID(ControlHint, FocusType.Passive);
            var type = e.GetTypeForControl(id);
            bool held = GUIUtility.hotControl == id;

            if (type == EventType.Layout)
            {
                HandleUtility.AddDefaultControl(id);            // clicks go to this tool instead of selecting objects
                return;
            }

            bool needsMouse = e.isMouse || type == EventType.Repaint || type == EventType.KeyDown;
            Vector3? mouse = needsMouse && w.Raycast(HandleUtility.GUIPointToWorldRay(e.mousePosition), out var p) ? p : (Vector3?)null;

            OnScene(w, e, mouse);
            switch (type)
            {
                case EventType.MouseDown when e.button == 0 && !e.alt && HandleUtility.nearestControl == id && mouse.HasValue:
                    GUIUtility.hotControl = id;
                    OnPress(w, e, mouse.Value);
                    e.Use();
                    break;
                case EventType.MouseDrag when held:
                    if (mouse.HasValue) OnDrag(w, e, mouse.Value);
                    e.Use();
                    break;
                case EventType.MouseUp when held:
                    GUIUtility.hotControl = 0;
                    OnRelease(w);
                    e.Use();
                    break;
                case EventType.MouseMove:
                    SceneView.RepaintAll();                     // previews follow the pointer
                    break;
            }
        }

        /// <summary>True (and the event is used up) when this key was just pressed.</summary>
        protected static bool Key(Event e, KeyCode key)
        {
            if (e.type != EventType.KeyDown || e.keyCode != key) return false;
            e.Use();
            return true;
        }

        /// <summary>[ and ] change a size by 10% per press or key repeat.</summary>
        protected static float SizeKeys(Event e, float size, float min, float max)
        {
            if (Key(e, KeyCode.RightBracket)) size *= 1.1f;
            else if (Key(e, KeyCode.LeftBracket)) size /= 1.1f;
            return Mathf.Clamp(size, min, max);
        }
    }
}
