using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RuntimeWorldBuilder.Data;
using RuntimeWorldBuilder.Runtime.Export;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace RuntimeWorldBuilder.EditorTools
{
    /// Tools > Runtime World Builder > Import World
    ///
    /// Turns a .rwbworld file (exported from the in-game World page) into regular Unity assets:
    ///   <folder>/Terrain/Chunk_x_z.asset   TerrainData (heights, splat, trees, grass) - editable with Unity's terrain tools
    ///   <folder>/Layers/*.terrainlayer     terrain layers (+ textures) that were not already in the project
    ///   <folder>/Meshes.asset              road / river / lake meshes
    ///   <folder>/Materials/*.mat           only for materials that could not be found in the project
    ///   <folder>/<World>.prefab            the whole world, ready to drop in any scene
    /// and optionally places it in the open scene and/or packs the folder as a .unitypackage.
    public sealed class WorldImporterWindow : EditorWindow
    {
        string filePath = "";
        string outputFolder = "Assets/WorldExports";
        bool placeInScene = true, createPrefab = true, exportPackage;
        WorldPackage preview;
        string previewError;
        Vector2 scroll;

        [MenuItem("Tools/Runtime World Builder/Import World...", priority = 10)]
        static void Open() => GetWindow<WorldImporterWindow>(true, "Import World", true).minSize = new Vector2(440, 330);

        [MenuItem("Tools/Runtime World Builder/Open Exports Folder", priority = 30)]
        static void OpenExports() => EditorUtility.RevealInFinder(DefaultExportDir());

        static string DefaultExportDir()
        {
            string d = Path.Combine(Application.persistentDataPath, "WorldExports");
            Directory.CreateDirectory(d);
            return d;
        }

        void OnGUI()
        {
            scroll = EditorGUILayout.BeginScrollView(scroll);
            EditorGUILayout.LabelField("World file", EditorStyles.boldLabel);
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.SelectableLabel(string.IsNullOrEmpty(filePath) ? "(none)" : filePath,
                    EditorStyles.textField, GUILayout.Height(EditorGUIUtility.singleLineHeight));
                if (GUILayout.Button("Browse...", GUILayout.Width(80)))
                {
                    string dir = string.IsNullOrEmpty(filePath) ? DefaultExportDir() : Path.GetDirectoryName(filePath);
                    string f = EditorUtility.OpenFilePanel("Open world file", dir, WorldPackage.Extension);
                    if (!string.IsNullOrEmpty(f)) { filePath = f; LoadPreview(); }
                }
            }

            if (preview != null)
            {
                int trees = preview.chunks.Sum(c => c.trees.Count);
                EditorGUILayout.HelpBox(
                    $"{preview.name}\n{preview.chunks.Count} terrain chunks · {preview.layers.Count} layers · {trees:N0} trees · " +
                    $"{preview.detailProtos.Count} grass types · {preview.meshes.Count} road/water meshes\n" +
                    $"Exported {preview.createdUtc} with Unity {preview.unityVersion}", MessageType.Info);
            }
            else if (!string.IsNullOrEmpty(previewError)) EditorGUILayout.HelpBox(previewError, MessageType.Error);

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Output", EditorStyles.boldLabel);
            using (new EditorGUILayout.HorizontalScope())
            {
                outputFolder = EditorGUILayout.TextField("Assets folder", outputFolder);
                if (GUILayout.Button("...", GUILayout.Width(30)))
                {
                    string f = EditorUtility.OpenFolderPanel("Output folder (inside Assets)", Application.dataPath, "");
                    if (!string.IsNullOrEmpty(f) && ToAssetPath(f) is string ap) outputFolder = ap;
                }
            }
            placeInScene = EditorGUILayout.Toggle("Place in open scene", placeInScene);
            createPrefab = EditorGUILayout.Toggle("Create prefab", createPrefab);
            exportPackage = EditorGUILayout.Toggle("Also export .unitypackage", exportPackage);

            EditorGUILayout.Space();
            using (new EditorGUI.DisabledScope(preview == null || EditorApplication.isPlayingOrWillChangePlaymode))
            {
                if (GUILayout.Button("Import", GUILayout.Height(30))) Import();
                if (GUILayout.Button("Create folder with demo scene", GUILayout.Height(30))) WorldFolderBuilder.Create(preview, filePath);
            }
            if (EditorApplication.isPlayingOrWillChangePlaymode)
                EditorGUILayout.HelpBox("Exit Play mode to import (assets made in Play mode would be lost).", MessageType.Warning);
            EditorGUILayout.EndScrollView();
        }

        void LoadPreview()
        {
            preview = null; previewError = null;
            try { preview = WorldPackage.Load(filePath); }
            catch (Exception e) { previewError = e.Message; }
        }

        // ------------------------------------------------------------------ import
        void Import()
        {
            var p = preview;
            string folder = UniqueFolder($"{outputFolder.TrimEnd('/')}/{Safe(p.name)}");
            var created = new Dictionary<string, Object>();     // AssetRef key -> asset made for it during this import
            WorldPackageBuilder.Result result = null;

            try
            {
                EditorUtility.DisplayProgressBar("Import World", "Writing textures...", 0.1f);
                WriteEmbeddedTextures(p, folder, created);

                EditorUtility.DisplayProgressBar("Import World", "Building terrain...", 0.3f);
                result = WorldPackageBuilder.Build(p, (r, t) => Resolve(r, t, created));
                WorldImportRuntime.AddClearings(p, result.root.transform);   // keeps procedural grass off roads / water

                EditorUtility.DisplayProgressBar("Import World", "Saving assets...", 0.6f);
                SaveAssets(result, folder);

                string prefabPath = null;
                if (createPrefab)
                {
                    prefabPath = $"{folder}/{Safe(p.name)}.prefab";
                    if (placeInScene) PrefabUtility.SaveAsPrefabAssetAndConnect(result.root, prefabPath, InteractionMode.AutomatedAction);
                    else PrefabUtility.SaveAsPrefabAsset(result.root, prefabPath);
                }

                if (placeInScene)
                {
                    Undo.RegisterCreatedObjectUndo(result.root, "Import World");
                    Selection.activeGameObject = result.root;
                    EditorSceneManager.MarkSceneDirty(result.root.scene);
                    SceneView.lastActiveSceneView?.FrameSelected();
                }
                else DestroyImmediate(result.root);

                AssetDatabase.SaveAssets();
                AssetDatabase.Refresh();

                if (exportPackage)
                {
                    string pkg = EditorUtility.SaveFilePanel("Save .unitypackage", DefaultExportDir(), Safe(p.name), "unitypackage");
                    if (!string.IsNullOrEmpty(pkg))
                        AssetDatabase.ExportPackage(folder, pkg, ExportPackageOptions.Recurse | ExportPackageOptions.IncludeDependencies);
                }

                foreach (var w in result.warnings.Distinct()) Debug.LogWarning("[Import World] " + w);
                Debug.Log($"[Import World] '{p.name}' imported to {folder}" + (prefabPath != null ? $" (prefab: {prefabPath})" : ""));
                EditorGUIUtility.PingObject(AssetDatabase.LoadAssetAtPath<Object>(prefabPath ?? folder));
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                if (result?.root != null) DestroyImmediate(result.root);
                EditorUtility.DisplayDialog("Import World", "Import failed:\n" + e.Message, "OK");
            }
            finally { EditorUtility.ClearProgressBar(); }
        }

        /// Layer textures that are not in this project are written as PNG files so they import as normal textures.
        internal static void WriteEmbeddedTextures(WorldPackage p, string folder, Dictionary<string, Object> created)
        {
            var pending = new List<(string path, WorldPackage.TextureData tex)>();
            foreach (var l in p.layers)
            {
                if (ResolveExisting(l.asset, typeof(TerrainLayer)) != null) continue;
                foreach (var t in new[] { l.diffuse, l.normal })
                {
                    if (t == null || t.png == null || t.asset.IsEmpty || ResolveExisting(t.asset, typeof(Texture2D)) != null) continue;
                    if (created.ContainsKey(Key(t.asset)) || pending.Any(x => Key(x.tex.asset) == Key(t.asset))) continue;
                    EnsureFolder($"{folder}/Textures");
                    string path = AssetDatabase.GenerateUniqueAssetPath($"{folder}/Textures/{Safe(t.asset.name)}.png");
                    File.WriteAllBytes(path, t.png);
                    pending.Add((path, t));
                }
            }
            if (pending.Count == 0) return;
            AssetDatabase.Refresh();
            foreach (var (path, t) in pending)
            {
                if (t.isNormal && AssetImporter.GetAtPath(path) is TextureImporter ti)
                {
                    ti.textureType = TextureImporterType.NormalMap;
                    ti.SaveAndReimport();
                }
            }
            foreach (var (path, t) in pending) created[Key(t.asset)] = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
        }

        /// Saves a TerrainData made in memory. Creating the asset resets its painted layers to the first one, so they are written again.
        internal static void SaveTerrainData(TerrainData td, string path)
        {
            var painted = td.GetAlphamaps(0, 0, td.alphamapWidth, td.alphamapHeight);
            AssetDatabase.CreateAsset(td, path);
            if (painted.GetLength(2) > 0) td.SetAlphamaps(0, 0, painted);
        }

        static void SaveAssets(WorldPackageBuilder.Result r, string folder)
        {
            // terrain layers first (TerrainData references them)
            var layerDone = new HashSet<TerrainLayer>();
            foreach (var t in r.terrains)
                foreach (var l in t.terrainData.terrainLayers)
                {
                    if (l == null || EditorUtility.IsPersistent(l) || !layerDone.Add(l)) continue;
                    EnsureFolder($"{folder}/Layers");
                    AssetDatabase.CreateAsset(l, AssetDatabase.GenerateUniqueAssetPath($"{folder}/Layers/{Safe(l.name)}.terrainlayer"));
                }

            EnsureFolder($"{folder}/Terrain");
            for (int i = 0; i < r.terrains.Count; i++)
            {
                var t = r.terrains[i];
                EditorUtility.DisplayProgressBar("Import World", $"Saving {t.name}", 0.6f + 0.3f * i / Mathf.Max(1, r.terrains.Count));
                SaveTerrainData(t.terrainData, $"{folder}/Terrain/{Safe(t.name)}.asset");
                var col = t.GetComponent<TerrainCollider>();
                if (col != null) col.terrainData = t.terrainData;
            }

            // meshes in one asset file, materials made for missing ones as .mat
            Object meshContainer = null;
            var matDone = new HashSet<Material>();
            foreach (var mf in r.root.GetComponentsInChildren<MeshFilter>(true))
            {
                var mesh = mf.sharedMesh;
                if (mesh != null && !EditorUtility.IsPersistent(mesh))
                {
                    if (meshContainer == null)
                    {
                        AssetDatabase.CreateAsset(mesh, $"{folder}/Meshes.asset");
                        meshContainer = mesh;
                    }
                    else AssetDatabase.AddObjectToAsset(mesh, meshContainer);
                }
                foreach (var m in mf.GetComponent<MeshRenderer>().sharedMaterials)
                {
                    if (m == null || EditorUtility.IsPersistent(m) || !matDone.Add(m)) continue;
                    EnsureFolder($"{folder}/Materials");
                    AssetDatabase.CreateAsset(m, AssetDatabase.GenerateUniqueAssetPath($"{folder}/Materials/{Safe(m.name)}.mat"));
                }
            }
        }

        // ------------------------------------------------------------------ asset lookup
        static Object Resolve(WorldPackage.AssetRef r, Type type, Dictionary<string, Object> created)
        {
            if (r == null || r.IsEmpty) return null;
            if (created.TryGetValue(Key(r), out var o) && o != null && type.IsInstanceOfType(o)) return o;
            return ResolveExisting(r, type);
        }

        internal static Object ResolveExisting(WorldPackage.AssetRef r, Type type)
        {
            if (r == null || r.IsEmpty) return null;
            if (!string.IsNullOrEmpty(r.guid))
            {
                string path = AssetDatabase.GUIDToAssetPath(r.guid);
                if (!string.IsNullOrEmpty(path))
                {
                    var a = AssetDatabase.LoadAssetAtPath(path, type);
                    if (a != null) return a;
                }
            }
            if (string.IsNullOrEmpty(r.name)) return null;
            string filter = type == typeof(GameObject) ? "t:Prefab" : $"t:{type.Name}";
            foreach (var g in AssetDatabase.FindAssets($"{r.name} {filter}"))
            {
                string path = AssetDatabase.GUIDToAssetPath(g);
                if (!string.Equals(Path.GetFileNameWithoutExtension(path), r.name, StringComparison.OrdinalIgnoreCase)) continue;
                var a = AssetDatabase.LoadAssetAtPath(path, type);
                if (a != null) return a;
            }
            return null;
        }

        internal static string Key(WorldPackage.AssetRef r) => r.guid + "|" + r.name;

        // ------------------------------------------------------------------ paths
        internal static string Safe(string s)
        {
            foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
            return string.IsNullOrWhiteSpace(s) ? "World" : s.Trim();
        }

        internal static string ToAssetPath(string abs)
        {
            abs = abs.Replace('\\', '/');
            string data = Application.dataPath.Replace('\\', '/');
            if (abs == data) return "Assets";
            return abs.StartsWith(data + "/") ? "Assets" + abs.Substring(data.Length) : null;
        }

        internal static string UniqueFolder(string path)
        {
            EnsureFolder(Path.GetDirectoryName(path).Replace('\\', '/'));
            string unique = AssetDatabase.GenerateUniqueAssetPath(path);
            EnsureFolder(unique);
            return unique;
        }

        internal static void EnsureFolder(string path)
        {
            if (AssetDatabase.IsValidFolder(path)) return;
            string parent = Path.GetDirectoryName(path).Replace('\\', '/');
            EnsureFolder(parent);
            AssetDatabase.CreateFolder(parent, Path.GetFileName(path));
        }
    }
}
