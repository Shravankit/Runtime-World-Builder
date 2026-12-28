using System;
using System.Collections.Generic;
using System.IO;
using RuntimeWorldBuilder.Core.Service;
using RuntimeWorldBuilder.Data;
using RuntimeWorldBuilder.Runtime.Export;
using RuntimeWorldBuilder.Runtime.Features;
using RuntimeWorldBuilder.Runtime.Stamp;
using RuntimeWorldBuilder.Runtime.World;
using RuntimeWorldBuilder.SO.Biomes;
using RuntimeWorldBuilder.SO.Settings;
using RuntimeWorldBuilder.SO.Vegetation;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace RuntimeWorldBuilder.EditorTools
{
    /// The world that is open in the World Editor window: the same TerrainWorld, roads and water as in Play mode, but
    /// running in edit mode.
    ///
    /// Its objects are shown in the open scene without belonging to it: they are hidden in the Hierarchy, never saved with
    /// the scene and gone in Play mode. What lasts is the .rwbworld file. Between script reloads, Play mode and editor
    /// restarts the world waits in a file in the Library folder (Suspend / Resume).
    public sealed class EditorWorld
    {
        static string StashPath => Path.GetFullPath("Library/RuntimeWorldBuilder/open-world." + WorldPackage.Extension);
        public static bool HasStash => File.Exists(StashPath);

        public TerrainWorld World { get; private set; }
        public TerrainSettings Settings { get; private set; }      // a copy: the project's own asset never changes
        public bool IsOpen => World != null;
        public Scene Scene { get; private set; }                   // the scene its objects are shown in
        public bool HasUnstashedChanges { get; private set; }

        /// The world was changed by an edit, undo or redo.
        public event Action Changed;
        /// Undo is about to change the world: tools must finish what they are doing.
        public event Action BeforeUndo;

        readonly WorldEditorAssets assets;
        Transform featureRoot;
        SurroundingWater sea;
        UndoMarker marker;
        int applied;                            // marker.step the world is at
        bool applying;
        double busyUntil;

        // kept from the imported file: edit mode has no grass renderer, and the open scene has its own sky
        WorldPackage.GrassSettingsData grass;
        WorldPackage.LookData look;
        WorldPackage.MaterialData sky;

        public EditorWorld(WorldEditorAssets assets) => this.assets = assets;

        /// Parent of new roads, rivers and lakes; named as in Play mode, so the exporter finds it.
        public Transform FeatureRoot
        {
            get
            {
                if (featureRoot == null) featureRoot = new GameObject(WorldExporter.FeatureRootName).transform;
                return featureRoot;
            }
        }

        // ------------------------------------------------------------------ open
        /// <summary>Makes a new world of chunksX x chunksZ chunks: the project's generated hills, or a heightmap stretched over
        /// all of it (white = heightMeters).</summary>
        public void New(int chunksX, int chunksZ, float maxHeight, Texture2D heightmap, float heightMeters)
        {
            Close();
            var s = Object.Instantiate(assets.settings);
            s.maxHeight = maxHeight;
            s.initialMin = Vector2Int.zero;
            s.initialMax = new Vector2Int(chunksX - 1, chunksZ - 1);
            var w = new TerrainWorld(s, assets.biome, assets.vegetation);
            if (heightmap != null)
            {
                Vector2 size = new Vector2(chunksX, chunksZ) * s.chunkSize;
                w.PlaceStamp(new HeightmapStamp
                {
                    heightmap = heightmap, position = size * 0.5f, size = size + Vector2.one * (s.CellSpacing * 2f),
                    heightMeters = heightMeters, blend = StampBlend.Replace, edgeFalloff = 0f,
                });
                w.ClearHistory();
            }
            (grass, look, sky) = (null, null, null);
            Open(w, s);
        }

        /// <summary>Opens an exported world in place of the current one. If the file cannot be used this throws, and the
        /// current world stays open.</summary>
        public void Load(WorldPackage p)
        {
            var s = Object.Instantiate(assets.settings);
            var warnings = new List<string>();
            FeatureEvents.ClearRequested += ClearFeatures;          // Build asks for it once the new terrain is complete
            TerrainWorld w;
            try { w = WorldImportRuntime.Build(p, s, assets.biome, assets.vegetation, warnings, assets.materials); }
            catch { Object.DestroyImmediate(s); throw; }
            finally { FeatureEvents.ClearRequested -= ClearFeatures; }

            CloseTerrain();
            foreach (string t in warnings) Debug.LogWarning("[World Editor] " + t);
            grass = p.grass;
            look = p.look;
            sky = look != null && look.sky >= 0 ? p.materials[look.sky] : null;
            Open(w, s);
        }

        /// <summary>Common end of New and Load: connects services, sea and undo.</summary>
        void Open(TerrainWorld w, TerrainSettings s)
        {
            World = w;
            Settings = s;
            Scene = SceneManager.GetActiveScene();
            ServiceRegistry.Register(World);
            ServiceRegistry.Register(Settings);
            FeatureOps.FollowEdits();
            sea = new GameObject("Surrounding Water").AddComponent<SurroundingWater>();

            marker = ScriptableObject.CreateInstance<UndoMarker>();
            marker.hideFlags = HideFlags.HideAndDontSave;
            applied = 0;
            World.HistoryChanged += OnHistoryChanged;
            Undo.undoRedoPerformed += OnUndoRedo;
            EditorSceneManager.sceneSaving += OnSceneSaving;
            EditorSceneManager.sceneSaved += OnSceneSaved;
            HasUnstashedChanges = true;
            SetFlags(HideFlags.HideInHierarchy);
            Physics.SyncTransforms();
            KeepAwake();
        }

        // ------------------------------------------------------------------ close
        /// <summary>Removes the world from the scene. Does not store anything.</summary>
        public void Close()
        {
            CloseTerrain();
            ClearFeatures();
            WorldImportRuntime.ClearImported();
        }

        /// <summary>Everything except roads and water, which an import replaces by itself.</summary>
        void CloseTerrain()
        {
            if (World == null) return;
            World.HistoryChanged -= OnHistoryChanged;
            Undo.undoRedoPerformed -= OnUndoRedo;
            EditorSceneManager.sceneSaving -= OnSceneSaving;
            EditorSceneManager.sceneSaved -= OnSceneSaved;
            Undo.ClearUndo(marker);
            Object.DestroyImmediate(marker);
            if (sea != null) Object.DestroyImmediate(sea.gameObject);
            World.DestroyAll();
            Object.DestroyImmediate(Settings);
            ServiceRegistry.UnRegister<TerrainWorld>();
            ServiceRegistry.UnRegister<TerrainSettings>();
            World = null;
            Settings = null;
        }

        /// <summary>Removes all roads, rivers and lakes that were drawn here. The carved ground stays.</summary>
        void ClearFeatures()
        {
            if (featureRoot != null) Object.DestroyImmediate(featureRoot.gameObject);
            featureRoot = null;
            WaterRegistry.Clear();
            FeatureRegistry.Clear();
        }

        // ------------------------------------------------------------------ Library copy
        /// <summary>Stores the world in the Library folder, so a crash or restart does not lose it.</summary>
        public void Stash()
        {
            if (World == null || (!HasUnstashedChanges && HasStash)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(StashPath));
            ToPackage("open world", false).Save(StashPath);
            HasUnstashedChanges = false;
        }

        /// <summary>Stores the world and takes it out of the scene (before Play mode, script reloads, scene changes).</summary>
        public void Suspend()
        {
            if (World == null) return;
            try { Stash(); }
            catch (Exception e) { Debug.LogError("[World Editor] The open world could not be stored, its latest changes are lost: " + e); }
            Close();
        }

        /// <summary>Brings the stored world back. False when there is none.</summary>
        public bool Resume()
        {
            if (World != null || !HasStash) return false;
            Load(WorldPackage.Load(StashPath));
            HasUnstashedChanges = false;
            return true;
        }

        public static void DeleteStash() => File.Delete(StashPath);

        // ------------------------------------------------------------------ export
        /// <summary>The world as a package. embedTextures = false is for files that stay in this project.</summary>
        public WorldPackage ToPackage(string name, bool embedTextures)
        {
            World.FinishPendingWork();
            if (sea != null) sea.BuildNow(World, Settings);
            var p = WorldExporter.Capture(World, name, embedTextures);
            if (grass != null) p.grass = grass;
            if (look != null)
            {
                p.look = look;
                look.sky = -1;
                if (sky != null) { look.sky = p.materials.Count; p.materials.Add(sky); }
            }
            return p;
        }

        // ------------------------------------------------------------------ live update
        /// <summary>Paints and plants a little, like every frame in Play mode. Call on every editor update.</summary>
        public void Tick()
        {
            if (World == null) return;
            KeepUnselected();
            if (World.PendingWorkCount > 0)
            {
                World.Tick(8f);
                KeepAwake();
            }
            // the editor only draws and updates components when asked to; the sea follows edits a moment later
            if (EditorApplication.timeSinceStartup < busyUntil) EditorApplication.QueuePlayerLoopUpdate();
        }

        /// <summary>Keeps the scene view and the sea updating for the next moments.</summary>
        public void KeepAwake() => busyUntil = EditorApplication.timeSinceStartup + 2.0;

        /// <summary>Adds rows of chunks. New chunks use the same ground textures as the existing ones.</summary>
        public void Extend(int left, int right, int down, int up)
        {
            TerrainLayer[] layers = null;
            foreach (var c in World.Chunks) { layers = c.Terrain.terrainData.terrainLayers; break; }
            World.Extend(left, right, down, up);
            foreach (var c in World.Chunks) c.Terrain.terrainData.terrainLayers = layers;
        }

        /// <summary>Closest point of this world's terrain on a ray; other terrains in the scene are ignored.</summary>
        public bool Raycast(Ray ray, out Vector3 point)
        {
            point = default;
            float best = float.MaxValue;
            foreach (var hit in Physics.RaycastAll(ray, 50000f))
            {
                if (hit.distance >= best || !(hit.collider is TerrainCollider)) continue;
                bool ours = false;
                foreach (var c in World.Chunks) ours |= c.Terrain != null && c.Terrain.gameObject == hit.collider.gameObject;
                if (!ours) continue;
                best = hit.distance;
                point = hit.point;
            }
            return best < float.MaxValue;
        }

        /// <summary>A point on the ground (metres) at world X, Z, raised by lift.</summary>
        public Vector3 OnGround(Vector2 p, float lift = 1f)
        {
            World.TrySampleHeight01(p.x, p.y, out float h);
            return new Vector3(p.x, h * Settings.maxHeight + lift, p.y);
        }

        // ------------------------------------------------------------------ undo
        /// <summary>A new step in the world's history becomes a step in Unity's undo list.</summary>
        void OnHistoryChanged()
        {
            SetFlags(HideFlags.HideInHierarchy);
            HasUnstashedChanges = true;
            KeepAwake();
            Changed?.Invoke();
            if (applying || !World.CanUndo) return;          // undoing right now, or the history was cleared
            Undo.IncrementCurrentGroup();
            Undo.RegisterCompleteObjectUndo(marker, World.UndoLabel);
            marker.step++;
            applied = marker.step;
        }

        /// <summary>Ctrl+Z / Ctrl+Y: follows the marker to the step Unity went to.</summary>
        void OnUndoRedo()
        {
            if (marker == null || applied == marker.step) return;
            BeforeUndo?.Invoke();
            applying = true;
            try
            {
                for (; applied > marker.step && World.Undo(); applied--) { }
                for (; applied < marker.step && World.Redo(); applied++) { }
            }
            finally { applying = false; applied = marker.step; }
        }

        // ------------------------------------------------------------------ keeping out of the scene file
        void OnSceneSaving(Scene scene, string path) => SetFlags(HideFlags.HideInHierarchy | HideFlags.DontSave);
        void OnSceneSaved(Scene scene) => SetFlags(HideFlags.HideInHierarchy);

        /// <summary>A click in the Scene view can still select hidden objects; without this the Move tool or Delete key could
        /// break the world behind the tools' back.</summary>
        void KeepUnselected()
        {
            if (Selection.count == 0) return;
            var keep = Array.FindAll(Selection.objects, o => !(o is GameObject g) || !IsOurs(g.transform));
            if (keep.Length != Selection.objects.Length) Selection.objects = keep;
        }

        /// <summary>True for objects of this world: terrain chunks, roads, water and imported models.</summary>
        bool IsOurs(Transform t)
        {
            t = t.root;
            if (t == featureRoot || (sea != null && t == sea.transform)) return true;
            if (WorldImportRuntime.ImportedRoot != null && t == WorldImportRuntime.ImportedRoot.transform) return true;
            foreach (var c in World.Chunks) if (c.Terrain != null && c.Terrain.transform.root == t) return true;
            return false;
        }

        /// <summary>Sets the flags of every object of this world. DontSave is only on while a scene is saved, because Unity's
        /// Find functions (used by roads and export) skip objects that have it.</summary>
        void SetFlags(HideFlags flags)
        {
            void Set(Transform root)
            {
                if (root == null) return;
                foreach (var t in root.GetComponentsInChildren<Transform>(true)) t.gameObject.hideFlags = flags;
            }
            foreach (var c in World.Chunks) if (c.Terrain != null) Set(c.Terrain.transform);
            Set(featureRoot);
            if (sea != null) Set(sea.transform);
            if (WorldImportRuntime.ImportedRoot != null) Set(WorldImportRuntime.ImportedRoot.transform);
        }
    }
}
