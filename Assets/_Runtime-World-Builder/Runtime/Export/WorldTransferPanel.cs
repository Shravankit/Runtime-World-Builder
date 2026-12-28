using System.IO;
using RuntimeWorldBuilder.Data;
using RuntimeWorldBuilder.Runtime.Features;
using RuntimeWorldBuilder.Runtime.Testing;
using UnityEngine;

namespace RuntimeWorldBuilder.Runtime.Export
{
    /// Import / export of .rwbworld files while playing, in the editor and in builds. Drawn with OnGUI, so it needs no UXML
    /// and no scene setup: it adds itself to every scene that has a TerrainWorldTester.
    public sealed class WorldTransferPanel : MonoBehaviour
    {
        const float Width = 300f, Margin = 10f;

        TerrainWorldTester tester;
        bool open;
        string[] files = new string[0];
        string picked = "", message = "";
        Vector2 scroll;
        System.Func<string> job;                // import or export, started one frame after its message is on screen
        int jobFrame;

        /// <summary>Adds the panel when the scene has a world to import into.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Bootstrap()
        {
            var tester = FindAnyObjectByType<TerrainWorldTester>();
            if (tester == null) return;
            new GameObject("World Import / Export").AddComponent<WorldTransferPanel>().tester = tester;
        }

        /// <summary>Frees the screen area it was blocking.</summary>
        void OnDisable() => UIPointer.GuiPanel = default;

        /// <summary>Runs the waiting import or export. It blocks for a moment, so the message is drawn first.</summary>
        void Update()
        {
            if (job == null || Time.frameCount < jobFrame) return;
            var run = job;
            job = null;
            message = run();
            Refresh();
        }

        /// <summary>Shows text now and runs the work two frames later.</summary>
        void Begin(string text, System.Func<string> work)
        {
            message = text;
            job = work;
            jobFrame = Time.frameCount + 2;
        }

        /// <summary>Lists the worlds in the folder last exported to, newest first.</summary>
        void Refresh()
        {
            files = Directory.GetFiles(WorldFolders.ExportFolder, "*." + WorldPackage.Extension);
            System.Array.Sort(files, (a, b) => File.GetLastWriteTime(b).CompareTo(File.GetLastWriteTime(a)));
        }

        /// <summary>The panel: a small button at the bottom right that opens into the file list.</summary>
        void OnGUI()
        {
            // bigger on high resolution screens, so the text stays readable
            float scale = Mathf.Max(1f, Screen.height / 1080f);
            GUI.matrix = Matrix4x4.Scale(new Vector3(scale, scale, 1f));
            float w = open ? Width : 130f, h = open ? 330f : 26f;
            var r = new Rect(Screen.width / scale - w - Margin, Screen.height / scale - h - Bottom, w, h);
            UIPointer.GuiPanel = new Rect(r.position * scale, r.size * scale);

            if (!open)
            {
                if (GUI.Button(r, "Import / Export")) { open = true; message = ""; Refresh(); }
                return;
            }

            GUI.Box(r, GUIContent.none);
            GUI.Box(r, GUIContent.none);                    // twice: one box is too transparent over bright terrain
            GUILayout.BeginArea(new Rect(r.x + 8f, r.y + 6f, r.width - 16f, r.height - 12f));
            GUILayout.BeginHorizontal();
            GUILayout.Label("Import / Export world");
            if (GUILayout.Button("Close", GUILayout.Width(60f))) { open = false; picked = ""; }
            GUILayout.EndHorizontal();

            GUI.enabled = job == null;
            if (GUILayout.Button("Export this world...")) Begin("Exporting...", tester.ExportWorld);

            GUILayout.Label("Import:");
            scroll = GUILayout.BeginScrollView(scroll, GUI.skin.box, GUILayout.Height(110f));
            if (files.Length == 0) GUILayout.Label("No exported worlds yet.");
            foreach (string f in files)
                if (GUILayout.Button(Path.GetFileNameWithoutExtension(f))) picked = f;
            GUILayout.EndScrollView();
            if (GUILayout.Button("Browse for a file..."))
                Begin("", () => { picked = WorldFolders.PickImport() ?? picked; return ""; });       // a dialog must not open inside OnGUI

            // importing cannot be undone, so it takes a second click
            GUI.enabled = job == null && picked != "";
            if (GUILayout.Button(picked == "" ? "Pick a world above" : $"Replace this world with '{Path.GetFileNameWithoutExtension(picked)}'"))
            {
                string path = picked;
                picked = "";
                Begin("Importing...", () => tester.ImportWorld(path));
            }
            GUI.enabled = true;
            GUILayout.Label(message);
            GUILayout.EndArea();
        }

        const float Bottom = 60f;               // clear of the status bar
    }
}
