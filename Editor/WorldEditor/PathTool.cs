using System;
using System.Collections.Generic;
using RuntimeWorldBuilder.Runtime.Features;
using UnityEditor;
using UnityEngine;

namespace RuntimeWorldBuilder.EditorTools
{
    /// Roads, rivers, lakes and ponds, built by the same code as in Play mode (FeatureOps, WaterBuilder).
    /// Draw: click points, Enter builds, Backspace removes the last one, Esc cancels; starting on the end of an existing
    ///   path continues it.
    /// Edit points: drag points, Shift+click a path = add a point, Ctrl+click = add at the end, Delete = remove the point.
    [Serializable]
    public sealed class PathTool : SceneTool
    {
        enum Kind { Road, River, Lake, Pond }
        static readonly string[] Names = { "Road", "River", "Lake", "Pond" };

        [SerializeField] Kind kind;
        [SerializeField] bool edit;
        [SerializeField] RoadStyle road = new();
        [SerializeField] float riverWidth = 24f, riverDepth = 4f, lakeRadius = 45f, lakeDepth = 8f, pondRadius = 12f, pondDepth = 2f;

        [NonSerialized] readonly List<Vector2> points = new();  // draw mode: clicked so far
        [NonSerialized] PathFeature extend;                     // draw mode: the path being continued
        [NonSerialized] PathFeature selected;                   // edit mode
        [NonSerialized] int index = -1;
        [NonSerialized] List<Vector2> draft;                    // control points while one is dragged

        bool IsPath => kind == Kind.Road || kind == Kind.River;
        bool Editing => edit && IsPath;
        static FeatureMaterials Mats => WorldEditorWindow.Assets.materials;

        // ------------------------------------------------------------------ window
        /// <summary>Type, draw / edit switch, sizes, and buttons for everything that also has a key.</summary>
        public override void OnPanel(EditorWorld w, SerializedProperty self)
        {
            var k = (Kind)GUILayout.Toolbar((int)kind, Names, GUILayout.Height(24f));
            if (k != kind) { Cancel(w); kind = k; }
            if (IsPath)
            {
                bool on = GUILayout.Toolbar(edit ? 1 : 0, new[] { "Draw", "Edit points" }) == 1;
                if (on != edit) { Cancel(w); edit = on; }
            }
            EditorGUILayout.Space();

            switch (kind)
            {
                case Kind.Road:
                    if (!edit) EditorGUILayout.PropertyField(self.FindPropertyRelative(nameof(road)), new GUIContent("Road settings"), true);
                    break;
                case Kind.River when !edit:
                    riverWidth = EditorGUILayout.Slider("Width (m)", riverWidth, 2f, 100f);
                    riverDepth = EditorGUILayout.Slider("Depth (m)", riverDepth, 0.5f, 20f);
                    break;
                case Kind.Lake:
                    lakeRadius = EditorGUILayout.Slider("Radius (m)", lakeRadius, 20f, 150f);
                    lakeDepth = EditorGUILayout.Slider("Depth (m)", lakeDepth, 4.5f, 20f);      // up to 4 m counts as a pond
                    break;
                case Kind.Pond:
                    pondRadius = EditorGUILayout.Slider("Radius (m)", pondRadius, 5f, 30f);
                    pondDepth = EditorGUILayout.Slider("Depth (m)", pondDepth, 0.5f, 4f);
                    break;
            }

            if (Editing)
            {
                using (new EditorGUI.DisabledScope(selected == null))
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("Delete point")) RemovePoint(w);
                    if (GUILayout.Button("Delete whole path")) DeletePath(w);
                }
                EditorGUILayout.HelpBox("Click a road or river and drag its points. Shift+click on it adds a point, Ctrl+click adds one at " +
                                        "the end, Delete removes the selected point, Shift+Delete the whole path.", MessageType.None);
            }
            else if (IsPath)
            {
                using (new EditorGUI.DisabledScope(points.Count == 0))
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("Build (Enter)")) Build(w);
                    if (GUILayout.Button("Undo point (Backspace)")) RemoveLast();
                    if (GUILayout.Button("Cancel (Esc)")) Cancel(w);
                }
                EditorGUILayout.HelpBox((kind == Kind.River ? "Click from high ground to low ground. " : "Click the points of the road. ") +
                                        "Start on the end of an existing one to continue it.", MessageType.None);
            }
            else EditorGUILayout.HelpBox("Click in the Scene view to place it.", MessageType.None);
        }

        // ------------------------------------------------------------------ scene
        protected override void OnScene(EditorWorld w, Event e, Vector3? mouse)
        {
            // an undo can take away the path that is being worked on
            if (selected != null && !IsAlive(selected)) Select(null, -1);
            if (extend != null && !IsAlive(extend)) extend = null;
            index = selected != null ? Mathf.Min(index, selected.Control.Count - 1) : -1;

            if (Editing) EditKeys(w, e);
            else if (IsPath)
            {
                if (points.Count > 0 && (Key(e, KeyCode.Return) || Key(e, KeyCode.KeypadEnter))) Build(w);
                else if (points.Count > 0 && Key(e, KeyCode.Backspace)) RemoveLast();
                else if ((points.Count > 0 || extend != null) && Key(e, KeyCode.Escape)) Cancel(w);
            }
            if (e.type == EventType.Repaint) Draw(w, mouse);
        }

        static bool IsAlive(PathFeature f)
        {
            foreach (var x in FeatureRegistry.All) if (x == f) return true;
            return false;
        }

        /// <summary>Esc and Delete. The Delete key arrives as a command, because it is a shortcut of the Scene view.</summary>
        void EditKeys(EditorWorld w, Event e)
        {
            if (selected == null) return;
            if (Key(e, KeyCode.Escape)) { if (draft != null) draft = null; else Select(null, -1); return; }
            bool command = e.commandName == "Delete" || e.commandName == "SoftDelete";
            if (e.type == EventType.ValidateCommand && command) e.Use();
            else if (e.type == EventType.ExecuteCommand && command) { RemovePoint(w); e.Use(); }
            else if (e.type == EventType.KeyDown && e.keyCode == KeyCode.Delete)
            {
                if (e.shift) DeletePath(w); else RemovePoint(w);
                e.Use();
            }
        }

        protected override void OnPress(EditorWorld w, Event e, Vector3 at)
        {
            var p = new Vector2(at.x, at.z);
            if (Editing) { PressEdit(w, e, at, p); return; }
            switch (kind)
            {
                case Kind.Lake: Place(w, p, lakeRadius, lakeDepth, "Lake"); return;
                case Kind.Pond: Place(w, p, pondRadius, pondDepth, "Pond"); return;
            }

            var type = kind == Kind.Road ? FeatureKind.Road : FeatureKind.River;
            if (points.Count == 0 && extend == null && FeatureRegistry.TryFindEnd(p, 12f, type, out extend))
            {
                Status = $"Continuing the {Names[(int)kind].ToLower()}: click more points, then Enter.";
                return;
            }
            points.Add(p);
            Status = $"{points.Count} point(s). Enter builds the {Names[(int)kind].ToLower()}.";
        }

        void Place(EditorWorld w, Vector2 p, float radius, float depth, string name)
        {
            bool ok = WaterBuilder.CreateLake(w.World, w.Settings, p, radius, depth, Mats, w.FeatureRoot) != null;
            Status = ok ? name + " created." : name + " does not fit here: too close to the terrain edge.";
        }

        /// <summary>Builds the drawn points as a new path, or adds them to the one being continued.</summary>
        void Build(EditorWorld w)
        {
            if (extend == null && points.Count < 2) { Status = "At least 2 points are needed."; return; }
            bool ok;
            if (extend != null)
            {
                var c = new List<Vector2>(extend.Control);
                c.AddRange(points);
                ok = FeatureOps.Rebuild(w.World, w.Settings, extend, c, Mats);
            }
            else if (kind == Kind.Road) ok = FeatureOps.CreateRoad(w.World, w.Settings, points, road, Mats, w.FeatureRoot) != null;
            else ok = FeatureOps.CreateRiver(w.World, w.Settings, points, riverWidth, riverDepth, Mats, w.FeatureRoot) != null;
            Cancel(w);
            Status = ok ? Names[(int)kind] + " built." : Names[(int)kind] + " could not be built, see the Console.";
        }

        void RemoveLast()
        {
            points.RemoveAt(points.Count - 1);
            Status = $"{points.Count} point(s).";
        }

        public override void Cancel(EditorWorld w)
        {
            points.Clear();
            extend = null;
            draft = null;
            Select(null, -1);
            Status = "";
        }

        // ------------------------------------------------------------------ edit points
        void Select(PathFeature f, int point)
        {
            selected = f;
            index = point;
            draft = null;
        }

        /// <summary>Click in edit mode, in the same order as the app: add a point, grab a point, select a path.</summary>
        void PressEdit(EditorWorld w, Event e, Vector3 at, Vector2 p)
        {
            float reach = Mathf.Max(4f, Vector3.Distance(Camera.current.transform.position, at) * 0.02f);
            if (selected != null && (e.control || e.command))
            {
                Apply(w, new List<Vector2>(selected.Control) { p }, selected.Control.Count, "Point added at the end.");
                return;
            }
            if (selected != null && e.shift && FeatureRegistry.TryPickPath(p, reach, selected, out _, out int seg, out var q))
            {
                var c = new List<Vector2>(selected.Control);
                c.Insert(seg + 1, q);
                Apply(w, c, seg + 1, "Point added.");
                return;
            }

            if (selected != null && FeatureRegistry.TryPickPoint(p, reach, selected, out _, out int i)) Grab(selected, i);
            else if (FeatureRegistry.TryPickPoint(p, reach, null, out var f, out i)) Grab(f, i);
            else if (FeatureRegistry.TryPickPath(p, reach, null, out f, out _, out _)) Select(f, -1);
            else Select(null, -1);
            Status = selected != null ? $"{selected.Name} selected, {selected.Control.Count} points." : "";
        }

        void Grab(PathFeature f, int point)
        {
            Select(f, point);
            draft = new List<Vector2>(f.Control);
        }

        protected override void OnDrag(EditorWorld w, Event e, Vector3 at)
        {
            if (draft != null) draft[index] = new Vector2(at.x, at.z);
        }

        /// <summary>The path is rebuilt once, when the point is let go.</summary>
        protected override void OnRelease(EditorWorld w)
        {
            var moved = draft;
            draft = null;
            if (moved != null && (moved[index] - selected.Control[index]).sqrMagnitude > 0.25f) Apply(w, moved, index, "Point moved.");
        }

        void Apply(EditorWorld w, List<Vector2> control, int point, string done)
        {
            bool ok = FeatureOps.Rebuild(w.World, w.Settings, selected, control, Mats);
            if (ok) index = point;
            Status = ok ? done : "The path could not be rebuilt, see the Console.";
        }

        void RemovePoint(EditorWorld w)
        {
            if (index < 0) { Status = "Click a point first."; return; }
            if (selected.Control.Count <= 2) { Status = "A path needs 2 points. Use Delete whole path."; return; }
            var c = new List<Vector2>(selected.Control);
            c.RemoveAt(index);
            Apply(w, c, Mathf.Min(index, c.Count - 1), "Point removed.");
        }

        void DeletePath(EditorWorld w)
        {
            if (selected == null) return;
            string name = selected.Name;
            FeatureOps.Delete(w.World, selected);
            Select(null, -1);
            Status = name + " deleted, the ground is restored.";
        }

        // ------------------------------------------------------------------ drawing
        /// <summary>The path being drawn or edited, and the outline of a lake before it is placed.</summary>
        void Draw(EditorWorld w, Vector3? mouse)
        {
            Handles.color = new Color(1f, 0.9f, 0.1f);
            if (!IsPath)
            {
                if (mouse.HasValue) Handles.DrawWireDisc(mouse.Value + Vector3.up, Vector3.up, kind == Kind.Lake ? lakeRadius : pondRadius, 3f);
                return;
            }

            var show = new List<Vector2>();
            if (Editing) { if (selected != null) show.AddRange(draft ?? selected.Control); }
            else
            {
                if (extend != null) show.Add(extend.Control[extend.Control.Count - 1]);
                show.AddRange(points);
            }
            if (show.Count == 0) return;

            if (show.Count > 1)
                Handles.DrawAAPolyLine(5f, PathSpline.Sample(show, 4f).ConvertAll(p => w.OnGround(p, 1.5f)).ToArray());
            for (int i = 0; i < show.Count; i++)
            {
                Vector3 at = w.OnGround(show[i], 2f);
                bool chosen = Editing && i == index;
                Handles.color = chosen ? Color.white : new Color(1f, 0.3f, 0.1f);
                Handles.SphereHandleCap(0, at, Quaternion.identity, HandleUtility.GetHandleSize(at) * (chosen ? 0.28f : 0.18f), EventType.Repaint);
            }
        }
    }
}
