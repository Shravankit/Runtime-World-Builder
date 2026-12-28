using System.IO;
using RuntimeWorldBuilder.Data;
using SFB;
using UnityEngine;

namespace RuntimeWorldBuilder.Runtime.Export
{
    /// Asks the user where to save, load, export and import worlds, and remembers each place for the next time.
    /// Every method returns null when the user cancels.
    public static class WorldFolders
    {
        const string SaveKey = "RuntimeWorldBuilder.SaveFolder", ExportKey = "RuntimeWorldBuilder.ExportFolder";

        /// <summary>The folder used last, or the default one. It exists afterwards.</summary>
        static string Last(string key, string fallback)
        {
            string dir = PlayerPrefs.GetString(key, "");
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir = fallback);
            return dir;
        }

        static void Remember(string key, string dir)
        {
            PlayerPrefs.SetString(key, dir);
            PlayerPrefs.Save();
        }

        static string SaveFolder => Last(SaveKey, TerrainSerializer.SlotPath(""));
        public static string ExportFolder => Last(ExportKey, WorldExporter.ExportFolder);

        /// <summary>A name that can be used as a file or folder name.</summary>
        static string Safe(string name)
        {
            foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            return string.IsNullOrWhiteSpace(name) ? "World" : name.Trim();
        }

        static string PickFolder(string title)
        {
            var picked = StandaloneFileBrowser.OpenFolderPanel(title, SaveFolder, false);
            return picked == null || picked.Length == 0 || string.IsNullOrEmpty(picked[0]) ? null : picked[0];
        }

        /// <summary>Where to save the world: a folder with its name inside the folder the user picks. Picking the world's own
        /// folder saves over it.</summary>
        public static string PickSave(string name)
        {
            string dir = PickFolder($"Choose the folder to save '{name}' in");
            if (dir == null) return null;
            name = Safe(name);
            bool itself = IsWorld(dir) && Path.GetFileName(dir.TrimEnd('/', '\\')) == name;
            if (itself) return dir;
            Remember(SaveKey, dir);
            return Path.Combine(dir, name);
        }

        /// <summary>Which saved world to load: the picked folder itself, or the world called name inside it.</summary>
        public static string PickLoad(string name)
        {
            string dir = PickFolder("Choose the folder of a saved world");
            if (dir == null) return null;
            string inside = Path.Combine(dir, Safe(name));
            if (!IsWorld(dir) && IsWorld(inside)) { Remember(SaveKey, dir); return inside; }
            return dir;                                   // not a world: loading reports it
        }

        /// <summary>Whether a folder holds a saved world.</summary>
        public static bool IsWorld(string dir) => File.Exists(Path.Combine(dir, "world.json"));

        /// <summary>Folder and file name for an export.</summary>
        public static string PickExport(string name)
        {
            string file = StandaloneFileBrowser.SaveFilePanel("Export world", ExportFolder, Safe(name ?? ""), WorldPackage.Extension);
            if (string.IsNullOrEmpty(file)) return null;
            Remember(ExportKey, Path.GetDirectoryName(file));
            return file;
        }

        /// <summary>An exported world to import.</summary>
        public static string PickImport()
        {
            var picked = StandaloneFileBrowser.OpenFilePanel("Import world", ExportFolder, WorldPackage.Extension, false);
            return picked == null || picked.Length == 0 || string.IsNullOrEmpty(picked[0]) ? null : picked[0];
        }
    }
}
