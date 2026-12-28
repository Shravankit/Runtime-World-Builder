using System;
using System.IO;
using RuntimeWorldBuilder.Data;
using RuntimeWorldBuilder.Runtime.Export;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace RuntimeWorldBuilder.EditorTools
{
    /// Tools > Runtime World Builder > World Editor
    ///
    /// The app's tools in the Unity editor, without Play mode: sculpt, stamp, roads, rivers, lakes, extend, and import /
    /// export of the same .rwbworld files. This class is only the window; the work is in EditorWorld (the open world) and
    /// the SceneTool classes (one per tab).
    public sealed class WorldEditorWindow : EditorWindow
    {
        static readonly string[] Tabs = { "World", "Sculpt", "Stamp", "Roads & Water", "Import / Export" };
        const float AutoStashSeconds = 120f;

        [SerializeField] WorldEditorAssets assets = new();
        [SerializeField] SculptTool sculpt = new();
        [SerializeField] StampTool stamp = new();
        [SerializeField] PathTool path = new();
        [SerializeField] int tab;
        [SerializeField] string worldName = "World";
        [SerializeField] bool unsaved;                              // changes that are not in a .rwbworld file yet
        [SerializeField] int chunksX = 4, chunksZ = 4;
        [SerializeField] float maxHeight = 200f, heightmapHeight = 150f;
        [SerializeField] Texture2D newHeightmap;
        [SerializeField] bool showAssets;

        EditorWorld world;
        SerializedObject self;
        Vector2 scroll;
        double lastTick, nextStash;
        Action job;                                                 // buttons that open dialogs or take long run after OnGUI

        /// The assets of the open window, for its tools.
        public static WorldEditorAssets Assets { get; private set; }

        [MenuItem("Tools/Runtime World Builder/World Editor", priority = 0)]
        static void Open() => GetWindow<WorldEditorWindow>("World Editor").minSize = new Vector2(460f, 420f);

        SceneTool Tool => tab switch { 1 => sculpt, 2 => stamp, 3 => path, _ => null };

        // ------------------------------------------------------------------ lifetime
        /// <summary>Also runs after every script reload: brings back the world that was open.</summary>
        void OnEnable()
        {
            assets.FindMissing();
            Assets = assets;
            self = new SerializedObject(this);
            world = new EditorWorld(assets);
            world.Changed += () => { unsaved = true; Repaint(); };
            world.BeforeUndo += () => Tool?.Cancel(world);
            SceneView.duringSceneGui += OnSceneGUI;
            EditorApplication.update += OnUpdate;
            EditorApplication.playModeStateChanged += OnPlayMode;
            EditorSceneManager.sceneClosing += OnSceneClosing;
            EditorApplication.delayCall += Resume;
        }

        /// <summary>Also runs before every script reload and when the editor quits: the world goes into the Library folder.</summary>
        void OnDisable()
        {
            SceneView.duringSceneGui -= OnSceneGUI;
            EditorApplication.update -= OnUpdate;
            EditorApplication.playModeStateChanged -= OnPlayMode;
            EditorSceneManager.sceneClosing -= OnSceneClosing;
            EditorApplication.delayCall -= Resume;
            Suspend();
        }

        void OnPlayMode(PlayModeStateChange s)
        {
            if (s == PlayModeStateChange.ExitingEditMode) Suspend();
            else if (s == PlayModeStateChange.EnteredEditMode) Resume();
        }

        /// <summary>The scene the world is shown in goes away: show it in the next one.</summary>
        void OnSceneClosing(Scene scene, bool removing)
        {
            if (!world.IsOpen || scene != world.Scene) return;
            Suspend();
            EditorApplication.delayCall += Resume;
        }

        void Suspend()
        {
            Tool?.Cancel(world);
            world.Suspend();
        }

        void Resume()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode || world.IsOpen || !EditorWorld.HasStash) return;
            Run("Opening the world...", () => world.Resume());
            nextStash = EditorApplication.timeSinceStartup + AutoStashSeconds;
        }

        /// <summary>Every editor update: the brush, painting, planting and the sea.</summary>
        void OnUpdate()
        {
            double now = EditorApplication.timeSinceStartup;
            float dt = Mathf.Clamp((float)(now - lastTick), 0f, 0.1f);
            lastTick = now;
            if (job != null) { var run = job; job = null; run(); Repaint(); return; }
            if (!world.IsOpen) return;
            Tool?.Tick(world, dt);
            world.Tick();

            // a copy for crash recovery, but not while something is being drawn or dragged
            if (now < nextStash || GUIUtility.hotControl != 0 || world.World.PendingWorkCount > 0) return;
            nextStash = now + AutoStashSeconds;
            if (world.HasUnstashedChanges) Run(null, world.Stash);
        }

        void OnSceneGUI(SceneView view)
        {
            if (!world.IsOpen || Tool == null) return;
            string was = Tool.Status;
            Tool.HandleScene(world);
            if (Tool.Status != was) Repaint();
        }

        /// <summary>Runs work with a progress bar (if it has a text) and shows errors instead of losing them.</summary>
        void Run(string text, Action work)
        {
            try
            {
                if (text != null) EditorUtility.DisplayProgressBar("World Editor", text, 0.5f);
                work();
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                EditorUtility.ClearProgressBar();
                EditorUtility.DisplayDialog("World Editor", e.Message, "OK");
            }
            finally { EditorUtility.ClearProgressBar(); }
            SceneView.RepaintAll();
        }

        // ------------------------------------------------------------------ window
        void OnGUI()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                EditorGUILayout.HelpBox("The world editor pauses in Play mode. The open world comes back afterwards.", MessageType.Info);
                return;
            }
            self.Update();
            int t = GUILayout.Toolbar(tab, Tabs, GUILayout.Height(26f));
            if (t != tab) { Tool?.Cancel(world); tab = t; SceneView.RepaintAll(); }

            scroll = EditorGUILayout.BeginScrollView(scroll);
            EditorGUILayout.Space();
            if (Tool != null && !world.IsOpen)
                EditorGUILayout.HelpBox("Make a world in the World tab or import one first.", MessageType.Info);
            else if (Tool != null) Tool.OnPanel(world, self.FindProperty(tab switch { 1 => nameof(sculpt), 2 => nameof(stamp), _ => nameof(path) }));
            else if (tab == 0) WorldTab();
            else FileTab();
            EditorGUILayout.EndScrollView();
            self.ApplyModifiedProperties();

            string state = !world.IsOpen ? "No world open" : worldName + (unsaved ? " * (not exported)" : "");
            if (world.IsOpen && world.World.PendingWorkCount > 0) state += "  -  painting and planting...";
            if (!string.IsNullOrEmpty(Tool?.Status)) state += "  -  " + Tool.Status;
            EditorGUILayout.LabelField(state, EditorStyles.helpBox);
        }

        /// <summary>New world, extend, close, and the assets to build with.</summary>
        void WorldTab()
        {
            if (world.IsOpen)
            {
                var w = world.World;
                float size = world.Settings.chunkSize;
                EditorGUILayout.LabelField("Size", $"{(w.Max.x - w.Min.x + 1) * size:0} x {(w.Max.y - w.Min.y + 1) * size:0} m, up to {world.Settings.maxHeight:0} m high");
                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUILayout.PrefixLabel("Add a row of chunks");
                    if (GUILayout.Button("-X")) job = () => world.Extend(1, 0, 0, 0);
                    if (GUILayout.Button("+X")) job = () => world.Extend(0, 1, 0, 0);
                    if (GUILayout.Button("-Z")) job = () => world.Extend(0, 0, 1, 0);
                    if (GUILayout.Button("+Z")) job = () => world.Extend(0, 0, 0, 1);
                }
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("Show whole world")) Frame();
                    if (GUILayout.Button("Close world")) job = CloseWorld;
                }
                EditorGUILayout.Space();
            }

            EditorGUILayout.LabelField("New world", EditorStyles.boldLabel);
            chunksX = EditorGUILayout.IntSlider("Chunks X", chunksX, 1, 16);
            chunksZ = EditorGUILayout.IntSlider("Chunks Z", chunksZ, 1, 16);
            if (assets.settings != null)
                EditorGUILayout.LabelField(" ", $"{chunksX * assets.settings.chunkSize:0} x {chunksZ * assets.settings.chunkSize:0} m");
            maxHeight = EditorGUILayout.Slider(new GUIContent("Highest possible (m)", "Peaks above this are cut flat."), maxHeight, 10f, 1000f);
            newHeightmap = (Texture2D)EditorGUILayout.ObjectField(new GUIContent("Heightmap", "Empty = generated hills."), newHeightmap, typeof(Texture2D), false);
            if (newHeightmap != null) heightmapHeight = EditorGUILayout.Slider("Heightmap height (m)", heightmapHeight, 1f, maxHeight);
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Load heightmap file...")) job = () => { var t = StampTool.LoadFile(); if (t != null) newHeightmap = t; };
                using (new EditorGUI.DisabledScope(!assets.Complete || (newHeightmap != null && !newHeightmap.isReadable)))
                    if (GUILayout.Button("Create world")) job = CreateWorld;
            }
            if (newHeightmap != null && !newHeightmap.isReadable)
                EditorGUILayout.HelpBox("Turn on Read/Write in this texture's import settings to use it.", MessageType.Warning);

            EditorGUILayout.Space();
            showAssets = EditorGUILayout.Foldout(showAssets, "Settings, biome, plants and materials", true);
            if (showAssets) EditorGUILayout.PropertyField(self.FindProperty(nameof(assets)), true);
            if (!assets.Complete) EditorGUILayout.HelpBox("Terrain settings and biome are needed.", MessageType.Error);
        }

        /// <summary>Import and export of .rwbworld files, and the folder with prefab and demo scene.</summary>
        void FileTab()
        {
            EditorGUILayout.LabelField("Import", EditorStyles.boldLabel);
            if (GUILayout.Button("Import .rwbworld and edit it...", GUILayout.Height(28f))) job = Import;
            EditorGUILayout.HelpBox("Opens a world exported from Play mode, a build or this window.", MessageType.None);

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Export", EditorStyles.boldLabel);
            using (new EditorGUI.DisabledScope(!world.IsOpen))
            {
                worldName = EditorGUILayout.TextField("World name", worldName);
                if (GUILayout.Button("Export .rwbworld...", GUILayout.Height(28f))) job = () => Export();
                if (GUILayout.Button("Export and create Unity folder...", GUILayout.Height(28f)))
                    job = () => { if (Export() is string file) WorldFolderBuilder.Create(WorldPackage.Load(file), file); };
            }
            EditorGUILayout.HelpBox("The .rwbworld file can be imported in Play mode and in builds (Import / Export button, bottom right).\n" +
                                    "The Unity folder holds terrain data, models, a prefab and a demo scene to use in your game.", MessageType.None);
        }

        // ------------------------------------------------------------------ actions
        /// <summary>Asks before changes that are in no file are thrown away.</summary>
        bool MayDiscard() => !world.IsOpen || !unsaved || EditorUtility.DisplayDialog("World Editor",
            $"'{worldName}' has changes that are not exported. Discard them?", "Discard", "Cancel");

        void CreateWorld()
        {
            if (!MayDiscard()) return;
            Tool?.Cancel(world);
            Run("Creating the world...", () =>
            {
                world.New(chunksX, chunksZ, maxHeight, newHeightmap, heightmapHeight);
                worldName = "World";
                unsaved = true;
                Frame();
            });
        }

        void CloseWorld()
        {
            if (!MayDiscard()) return;
            Tool?.Cancel(world);
            world.Close();
            EditorWorld.DeleteStash();
            unsaved = false;
        }

        void Import()
        {
            if (!MayDiscard()) return;
            string file = EditorUtility.OpenFilePanel("Import world", ExportFolder(), WorldPackage.Extension);
            if (!string.IsNullOrEmpty(file)) ImportFile(file);
        }

        /// <summary>Opens a world file in place of the current world.</summary>
        internal void ImportFile(string file) => Run("Importing " + Path.GetFileName(file) + "...", () =>
        {
            var p = WorldPackage.Load(file);
            world.Load(p);
            worldName = p.name;
            unsaved = false;
            Frame();
        });

        /// <summary>Saves the world where the user wants it. Returns the path, or null when cancelled or failed.</summary>
        string Export()
        {
            string file = EditorUtility.SaveFilePanel("Export world", ExportFolder(), WorldImporterWindow.Safe(worldName), WorldPackage.Extension);
            if (string.IsNullOrEmpty(file)) return null;
            return ExportFile(file) ? file : null;
        }

        /// <summary>Writes the open world to a file.</summary>
        internal bool ExportFile(string file)
        {
            bool done = false;
            Run("Exporting...", () =>
            {
                world.ToPackage(worldName, true).Save(file);
                unsaved = false;
                done = true;
            });
            return done;
        }

        static string ExportFolder()
        {
            Directory.CreateDirectory(WorldExporter.ExportFolder);
            return WorldExporter.ExportFolder;
        }

        void Frame() => SceneView.lastActiveSceneView?.Frame(world.World.GetBounds(), false);
    }
}
