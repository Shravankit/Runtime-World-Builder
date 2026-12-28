using System;
using RuntimeWorldBuilder.Runtime.Features;
using UnityEditor;
using UnityEngine;

namespace RuntimeWorldBuilder.EditorTools
{
    /// Raise, lower, smooth, flatten and erode with the brush of the app (SculptBrush). One drag = one undo step.
    [Serializable]
    public sealed class SculptTool : SceneTool
    {
        static readonly string[] Names = { "Raise", "Lower", "Smooth", "Flatten", "Erosion", "Rain erosion" };
        static readonly Color[] Colors =
        {
            new(0.3f, 1f, 0.45f), new(1f, 0.4f, 0.35f), new(0.8f, 0.6f, 1f), new(0.4f, 0.7f, 1f), new(1f, 0.8f, 0.3f), new(0.3f, 0.85f, 1f)
        };

        public SculptBrush brush = new();
        public bool fixedHeight;
        public float flattenHeight = 25f;

        bool stroke, invert;
        Vector2 at;
        float flattenTarget;

        /// <summary>Brush settings, with the ranges of the app.</summary>
        public override void OnPanel(EditorWorld w, SerializedProperty self)
        {
            brush.mode = (SculptMode)GUILayout.SelectionGrid((int)brush.mode, Names, 3, GUILayout.Height(48f));
            EditorGUILayout.Space();
            brush.shape = (BrushShape)EditorGUILayout.EnumPopup("Shape", brush.shape);
            brush.radius = EditorGUILayout.Slider("Radius (m)", brush.radius, 5f, 200f);
            brush.strength = EditorGUILayout.Slider("Strength", brush.strength, 0.01f, 1f);
            brush.softness = EditorGUILayout.Slider("Softness", brush.softness, 0f, 1f);
            if (brush.mode == SculptMode.Flatten)
            {
                fixedHeight = EditorGUILayout.Toggle(new GUIContent("Fixed height", "Off = flatten to the height where the drag starts."), fixedHeight);
                using (new EditorGUI.DisabledScope(!fixedHeight)) flattenHeight = EditorGUILayout.FloatField("Height (m)", flattenHeight);
            }
            EditorGUILayout.HelpBox("Drag in the Scene view to sculpt. Shift swaps Raise and Lower, [ and ] change the size.", MessageType.None);
        }

        protected override void OnScene(EditorWorld w, Event e, Vector3? mouse)
        {
            brush.radius = SizeKeys(e, brush.radius, 5f, 200f);
            invert = e.shift;
            if (e.type == EventType.Repaint && mouse.HasValue) DrawRing(w, mouse.Value);
        }

        /// <summary>Starts a stroke, which is one undo step until the button is released.</summary>
        protected override void OnPress(EditorWorld w, Event e, Vector3 p)
        {
            stroke = true;
            at = new Vector2(p.x, p.z);
            w.World.BeginEdit(Names[(int)brush.mode]);
            if (fixedHeight) flattenTarget = Mathf.Clamp01(flattenHeight / w.Settings.maxHeight);
            else w.World.TrySampleHeight01(at.x, at.y, out flattenTarget);
        }

        protected override void OnDrag(EditorWorld w, Event e, Vector3 p) => at = new Vector2(p.x, p.z);
        protected override void OnRelease(EditorWorld w) => Cancel(w);

        /// <summary>While the button is held the brush keeps working, also when the mouse rests.</summary>
        public override void Tick(EditorWorld w, float dt)
        {
            if (!stroke) return;
            brush.Apply(w.World, w.Settings, at, dt, invert, flattenTarget);
            w.KeepAwake();
            SceneView.RepaintAll();
        }

        /// <summary>Ends the stroke; what was sculpted stays.</summary>
        public override void Cancel(EditorWorld w)
        {
            if (!stroke) return;
            stroke = false;
            w.World?.EndEdit();
        }

        /// <summary>The brush outline, lying on the ground.</summary>
        void DrawRing(EditorWorld w, Vector3 c)
        {
            const int N = 64;
            var line = new Vector3[N + 1];
            for (int i = 0; i <= N; i++)
            {
                float a = i / (float)N * Mathf.PI * 2f, x = Mathf.Cos(a), z = Mathf.Sin(a);
                if (brush.shape == BrushShape.Square) { float m = Mathf.Max(Mathf.Abs(x), Mathf.Abs(z)); x /= m; z /= m; }
                line[i] = w.OnGround(new Vector2(c.x + x * brush.radius, c.z + z * brush.radius));
            }
            Handles.color = Colors[(int)brush.mode];
            Handles.DrawAAPolyLine(4f, line);
        }
    }
}
