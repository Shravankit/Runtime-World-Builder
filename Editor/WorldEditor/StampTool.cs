using System;
using RuntimeWorldBuilder.Runtime.Import;
using RuntimeWorldBuilder.Runtime.Stamp;
using UnityEditor;
using UnityEngine;

namespace RuntimeWorldBuilder.EditorTools
{
    /// Places mountains and other heightmap stamps with a click, with a preview of the ground they will make.
    [Serializable]
    public sealed class StampTool : SceneTool
    {
        public Texture2D heightmap;
        public HeightmapStamp stamp = new();

        [NonSerialized] HeightmapStamp preview;             // rebuilt when the texture changes: a stamp caches its pixels

        /// <summary>Heightmap choice and stamp settings.</summary>
        public override void OnPanel(EditorWorld w, SerializedProperty self)
        {
            var library = WorldEditorWindow.Assets.heightmaps;
            if (library != null && library.textures.Count > 0)
            {
                var icons = library.textures.ConvertAll(t => new GUIContent(AssetPreview.GetAssetPreview(t), t != null ? t.name : ""));
                int was = library.textures.IndexOf(heightmap);
                int now = GUILayout.SelectionGrid(was, icons.ToArray(), 5, GUILayout.Height(60f * Mathf.Ceil(icons.Count / 5f)));
                if (now != was) heightmap = library.textures[now];
            }
            heightmap = (Texture2D)EditorGUILayout.ObjectField("Heightmap", heightmap, typeof(Texture2D), false);
            if (heightmap != null && !heightmap.isReadable)
                EditorGUILayout.HelpBox("Turn on Read/Write in this texture's import settings to use it.", MessageType.Warning);
            if (GUILayout.Button("Load heightmap file..."))
            {
                var t = LoadFile();
                if (t != null) heightmap = t;
            }

            EditorGUILayout.Space();
            stamp.size = EditorGUILayout.Vector2Field("Size (m)", stamp.size);
            stamp.size = Vector2.Max(stamp.size, Vector2.one * 10f);
            stamp.heightMeters = EditorGUILayout.Slider("Height (m)", stamp.heightMeters, 0f, 300f);
            stamp.yawDegrees = EditorGUILayout.Slider("Rotation", stamp.yawDegrees, 0f, 360f);
            stamp.blend = (StampBlend)EditorGUILayout.EnumPopup("Blend", stamp.blend);
            if (stamp.blend != StampBlend.Add) stamp.baseY = EditorGUILayout.FloatField("Base height (m)", stamp.baseY);
            stamp.edgeFalloff = EditorGUILayout.Slider("Soft edge", stamp.edgeFalloff, 0f, 0.5f);
            stamp.strength = EditorGUILayout.Slider("Strength", stamp.strength, 0f, 1f);
            stamp.invert = EditorGUILayout.Toggle("Invert", stamp.invert);
            EditorGUILayout.HelpBox("Click in the Scene view to place the stamp. [ and ] change the size.", MessageType.None);
        }

        /// <summary>Lets the user pick a PNG / JPG / RAW / R16 file; null when cancelled or unreadable.</summary>
        public static Texture2D LoadFile()
        {
            string path = EditorUtility.OpenFilePanel("Heightmap", "", "png,jpg,jpeg,raw,r16");
            if (string.IsNullOrEmpty(path)) return null;
            var t = HeightmapImporter.Load(path, false, false, false, out string error);
            if (t == null) EditorUtility.DisplayDialog("Heightmap", "Could not read this file:\n" + error, "OK");
            else t.hideFlags = HideFlags.DontSave;          // keep it when another scene is opened
            return t;
        }

        bool Ready => heightmap != null && heightmap.isReadable;

        protected override void OnScene(EditorWorld w, Event e, Vector3? mouse)
        {
            float was = stamp.size.x, now = SizeKeys(e, was, 10f, 5000f);
            if (now != was) stamp.size *= now / was;
            if (e.type == EventType.Repaint && mouse.HasValue && Ready) DrawPreview(w, new Vector2(mouse.Value.x, mouse.Value.z));
        }

        protected override void OnPress(EditorWorld w, Event e, Vector3 p)
        {
            if (!Ready) { Status = "Pick a heightmap first."; return; }
            w.World.PlaceStamp(At(new HeightmapStamp(), new Vector2(p.x, p.z)));
            Status = "Stamp placed.";
        }

        /// <summary>Copies the settings of the panel to a stamp at a position.</summary>
        HeightmapStamp At(HeightmapStamp s, Vector2 p)
        {
            s.heightmap = heightmap; s.position = p; s.yawDegrees = stamp.yawDegrees; s.size = stamp.size;
            s.heightMeters = stamp.heightMeters; s.baseY = stamp.baseY; s.blend = stamp.blend;
            s.edgeFalloff = stamp.edgeFalloff; s.strength = stamp.strength; s.invert = stamp.invert;
            return s;
        }

        /// <summary>A wire grid with the heights the stamp would leave.</summary>
        void DrawPreview(EditorWorld w, Vector2 centre)
        {
            const int N = 24;
            if (preview == null || preview.heightmap != heightmap) preview = new HeightmapStamp();
            At(preview, centre).Prepare();
            var rot = Quaternion.Euler(0f, stamp.yawDegrees, 0f);

            // point of the grid, u and v from 0 to 1 across the stamp
            Vector3 Point(float u, float v)
            {
                Vector3 o = rot * new Vector3((u - 0.5f) * stamp.size.x, 0f, (v - 0.5f) * stamp.size.y);
                Vector2 p = centre + new Vector2(o.x, o.z);
                float maxH = w.Settings.maxHeight;
                w.World.TrySampleHeight01(p.x, p.y, out float cur);
                preview.TryEvaluate(p.x, p.y, cur, maxH, out float h, out _);
                return new Vector3(p.x, h * maxH + 0.5f, p.y);
            }

            var line = new Vector3[N + 1];
            for (int along = 0; along < 2; along++)
                for (int i = 0; i <= N; i++)
                {
                    for (int k = 0; k <= N; k++) line[k] = along == 0 ? Point(k / (float)N, i / (float)N) : Point(i / (float)N, k / (float)N);
                    bool edge = i == 0 || i == N;
                    Handles.color = edge ? Color.yellow : new Color(0.3f, 0.7f, 1f, 0.5f);
                    Handles.DrawAAPolyLine(edge ? 4f : 1.5f, line);
                }
        }
    }
}
