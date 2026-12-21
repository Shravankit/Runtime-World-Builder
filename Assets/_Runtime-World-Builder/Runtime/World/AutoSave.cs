using System.IO;
using RuntimeWorldBuilder.Core.Service;
using RuntimeWorldBuilder.Data;
using RuntimeWorldBuilder.SO.Settings;
using RuntimeWorldBuilder.UI;
using UnityEngine;
using UnityEngine.UIElements;

namespace RuntimeWorldBuilder.Runtime.World
{
    /// Saves the terrain to a hidden "_autosave" slot every few minutes while there are unsaved edits,
    /// and detects a crash on the next start: a session.lock file is written on start and deleted on a clean quit.
    /// If the lock is still there at start, the last session crashed: the Load slot is pre-filled with
    /// the autosave and the user is told to press Load to get their work back.
    [DisallowMultipleComponent]
    public class AutoSave : MonoBehaviour
    {
        public const string Slot = "_autosave";

        [Tooltip("Seconds between autosaves (only saves if something changed).")]
        public float intervalSeconds = 120f;

        TerrainWorld lastWorld;
        int savedVersion;
        float nextSave;

        static string LockPath => Path.Combine(Application.persistentDataPath, "TerrainSaves", "session.lock");

        /// <summary>Checks for a crash marker from the last run, offers recovery, then marks this session as running.</summary>
        void Start()
        {
            nextSave = Time.unscaledTime + intervalSeconds;
            bool crashed = File.Exists(LockPath);
            bool haveAutosave = File.Exists(Path.Combine(TerrainSerializer.SlotPath(Slot), "world.json"));
            if (crashed && haveAutosave) OfferRecovery();

            Directory.CreateDirectory(Path.GetDirectoryName(LockPath));
            File.WriteAllText(LockPath, System.DateTime.Now.ToString("O"));
        }

        /// <summary>Clean exit: remove the crash marker. (Also runs when leaving Play mode in the Editor.)</summary>
        void OnApplicationQuit()
        {
            if (File.Exists(LockPath)) File.Delete(LockPath);
        }

        /// <summary>Every interval, saves to the autosave slot if the world's heights changed since the last autosave.</summary>
        void Update()
        {
            if (!ServiceRegistry.TryResolve(out TerrainWorld world) || !ServiceRegistry.TryResolve(out TerrainSettings s)) return;
            // new / loaded world: its current state is the baseline, only later edits need saving
            if (world != lastWorld) { lastWorld = world; savedVersion = world.Version; }

            if (Time.unscaledTime < nextSave) return;
            nextSave = Time.unscaledTime + intervalSeconds;
            if (world.Version == savedVersion) return;

            // shortcut: saves on the main thread (a short hitch with many edited chunks). Move the file writing
            // to a background thread if autosave hitches become noticeable.
            try
            {
                TerrainSerializer.Save(world, s, Slot);
                savedVersion = world.Version;
                Status("Autosaved");
            }
            catch (System.Exception e)
            {
                // never lose the session over a failed autosave: log it and try again next interval
                Debug.LogError("[AutoSave] failed: " + e.Message);
            }
        }

        /// <summary>Puts the autosave slot name in the World page's name field and tells the user how to recover.</summary>
        void OfferRecovery()
        {
            var doc = FindFirstObjectByType<UIDocument>();
            var name = doc != null ? doc.rootVisualElement.Q<TextField>("txt-world-name") : null;
            if (name != null) name.value = Slot;
            Status("Last session closed unexpectedly. Open World and press Load to recover your autosave.");
            Debug.LogWarning("[AutoSave] previous session did not exit cleanly; autosave available in slot " + Slot);
        }

        static void Status(string msg) => FindFirstObjectByType<RuntimeWorldBuilderUI>()?.SetStatusMessage(msg);
    }
}
