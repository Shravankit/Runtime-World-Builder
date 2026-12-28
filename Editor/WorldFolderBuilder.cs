using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RuntimeWorldBuilder.Data;
using RuntimeWorldBuilder.Runtime.Export;
using RuntimeWorldBuilder.Runtime.World;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace RuntimeWorldBuilder.EditorTools
{
    /// Turns an exported .rwbworld file into a folder that holds everything the world uses, like an Asset Store demo:
    ///   Assets/Runtime World Builder/<World>/
    ///     <World>.rwbworld    the exported file itself
    ///     Demo Scene/         a ready scene: terrain, roads, bridges, water, sea, trees, grass, sky, sun, fog, camera
    ///     Prefab/             the whole world as one prefab, for any other scene
    ///     Terrain Data/       one TerrainData per chunk, editable with Unity's terrain tools
    ///     Terrain Layers/ Textures/ Materials/ Models/ Vegetation/
    /// Every asset is a copy, so changing them never changes the project's own. Shaders and scripts are not copied.
    /// Runs by itself after Play mode when "Export world" was pressed; Unity cannot save scenes while playing.
    [InitializeOnLoad]
    public static class WorldFolderBuilder
    {
        const string Root = "Assets/Runtime World Builder";
        static readonly string[] Shared = { ".cs", ".dll", ".asmdef", ".shader", ".hlsl", ".cginc", ".compute", ".shadergraph", ".shadersubgraph" };

        static WorldFolderBuilder()
        {
            EditorApplication.playModeStateChanged += s => { if (s == PlayModeStateChange.EnteredEditMode) EditorApplication.delayCall += BuildPending; };
        }

        /// Builds the folders of all worlds exported during the last Play session.
        static void BuildPending()
        {
            string pending = SessionState.GetString(WorldExporter.PendingKey, "");
            if (pending == "" || EditorApplication.isPlayingOrWillChangePlaymode) return;
            SessionState.EraseString(WorldExporter.PendingKey);
            foreach (string file in pending.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                try { Create(WorldPackage.Load(file), file); }
                catch (Exception e) { Debug.LogException(e); }
            }
        }

        /// Creates the folder and returns its path, or null if it failed (the reason is in the Console).
        public static string Create(WorldPackage p, string file)
        {
            string name = WorldImporterWindow.Safe(p.name);
            var before = SceneManager.GetActiveScene();
            bool untitled = string.IsNullOrEmpty(before.path);        // Unity cannot open a second scene next to an unsaved new one
            if (untitled && !EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return null;

            // an export saved somewhere in Assets gets its folder right there
            string home = File.Exists(file) ? WorldImporterWindow.ToAssetPath(Path.GetDirectoryName(Path.GetFullPath(file))) : null;
            if (home != null) AssetDatabase.Refresh();                // the folder may be new, made in the save dialog
            string folder = WorldImporterWindow.UniqueFolder($"{home ?? Root}/{name}");
            var scene = default(Scene);
            try
            {
                Progress("Copying textures, models and materials...", 0.05f);
                if (home == null && File.Exists(file)) File.Copy(file, $"{folder}/{name}.{WorldPackage.Extension}");
                var copies = CopyAssets(p, folder);
                var embedded = new Dictionary<string, Object>();
                WorldImporterWindow.WriteEmbeddedTextures(p, folder, embedded);     // only what this project does not have

                Object Resolve(WorldPackage.AssetRef r, Type type)
                {
                    if (r == null || r.IsEmpty) return null;
                    if (embedded.TryGetValue(WorldImporterWindow.Key(r), out var e) && type.IsInstanceOfType(e)) return e;
                    var original = WorldImporterWindow.ResolveExisting(r, type);
                    if (original == null) return null;
                    return copies.TryGetValue(AssetDatabase.GetAssetPath(original), out string copy) ? AssetDatabase.LoadAssetAtPath(copy, type) : original;
                }

                Progress("Building the world...", 0.4f);
                scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, untitled ? NewSceneMode.Single : NewSceneMode.Additive);
                SceneManager.SetActiveScene(scene);
                var result = WorldPackageBuilder.Build(p, Resolve);
                WorldImportRuntime.AddClearings(p, result.root.transform);

                Progress("Saving terrain and models...", 0.6f);
                SaveAssets(result, folder);
                AddLook(p, result, Resolve, folder);
                WorldImporterWindow.EnsureFolder(folder + "/Prefab");
                PrefabUtility.SaveAsPrefabAssetAndConnect(result.root, $"{folder}/Prefab/{name}.prefab", InteractionMode.AutomatedAction);

                Progress("Saving the demo scene...", 0.95f);
                WorldImporterWindow.EnsureFolder(folder + "/Demo Scene");
                string scenePath = $"{folder}/Demo Scene/{name}.unity";
                if (!EditorSceneManager.SaveScene(scene, scenePath)) throw new IOException("Could not save " + scenePath);
                AssetDatabase.SaveAssets();

                foreach (var w in result.warnings.Distinct()) Debug.LogWarning("[Export World] " + w);
                var asset = AssetDatabase.LoadAssetAtPath<SceneAsset>(scenePath);
                Debug.Log($"[Export World] '{p.name}' is in {folder}. Open {scenePath} to see it.", asset);
                EditorGUIUtility.PingObject(asset);
                return folder;
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                Debug.LogError($"[Export World] '{p.name}' could not be completed. The exported file is safe: {file}");
                return null;
            }
            finally
            {
                EditorUtility.ClearProgressBar();
                if (!untitled && scene.IsValid())
                {
                    SceneManager.SetActiveScene(before);
                    EditorSceneManager.CloseScene(scene, true);
                }
            }
        }

        static void Progress(string what, float t) => EditorUtility.DisplayProgressBar("Export World", what, t);

        // ------------------------------------------------------------------ copies of existing assets
        /// Copies every asset the world uses, and everything those use, into the folder. The copies point to each other
        /// instead of the originals: each gets a new GUID, and the old GUIDs are replaced in all copied text files.
        /// Returns original path -> path of the copy.
        static Dictionary<string, string> CopyAssets(WorldPackage p, string folder)
        {
            var roots = new HashSet<string>();
            void Add(WorldPackage.AssetRef r, Type type)
            {
                var o = WorldImporterWindow.ResolveExisting(r, type);
                if (o != null) roots.Add(AssetDatabase.GetAssetPath(o));
            }
            Add(p.terrainMaterial, typeof(Material));
            foreach (var l in p.layers)
            {
                if (WorldImporterWindow.ResolveExisting(l.asset, typeof(TerrainLayer)) != null) { Add(l.asset, typeof(TerrainLayer)); continue; }
                Add(l.diffuse.asset, typeof(Texture2D));
                Add(l.normal.asset, typeof(Texture2D));
            }
            foreach (var t in p.treeProtos) Add(t.prefab, typeof(GameObject));
            foreach (var d in p.detailProtos) { Add(d.prefab, typeof(GameObject)); Add(d.texture, typeof(Texture2D)); }
            foreach (var m in p.meshes)
                for (int i = 0; i < m.materials.Count; i++)
                    if (m.materialData == null || m.materialData[i] < 0) Add(m.materials[i], typeof(Material));
            foreach (var m in p.materials)
            {
                Add(m.basis, typeof(Material));
                foreach (var (_, texture, _) in m.textures) Add(texture, typeof(Texture));
            }
            if (p.look != null) { Add(p.look.skyAsset, typeof(Material)); Add(p.look.reflection, typeof(Texture)); }

            var copies = new Dictionary<string, string>();
            var stored = new Dictionary<string, string>();
            var guids = new Dictionary<string, string>();
            var saved = new HashSet<string>();                        // old GUIDs of the images stored as Unity assets
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string src in AssetDatabase.GetDependencies(roots.ToArray(), true))
            {
                string ext = Path.GetExtension(src).ToLowerInvariant();
                if (!src.StartsWith("Assets/") && !src.StartsWith(WorldEditorAssets.Package)) continue;
                string real = FileUtil.GetPhysicalPath(src);          // package files lie elsewhere on disk
                if (Shared.Contains(ext) || !File.Exists(real + ".meta")) continue;
                string dir = $"{folder}/{Category(src)}", dst = $"{dir}/{Path.GetFileName(src)}";
                for (int i = 2; !used.Add(dst); i++) dst = $"{dir}/{Path.GetFileNameWithoutExtension(src)} {i}{Path.GetExtension(src)}";
                WorldImporterWindow.EnsureFolder(dir);
                if (ext == ".hdr" || ext == ".exr")
                {
                    // Importing a second 8k sky needs gigabytes and crashed the Editor, so store the image as already imported.
                    var image = Object.Instantiate(AssetDatabase.LoadAssetAtPath<Texture>(src));
                    dst = Path.ChangeExtension(dst, ".asset");
                    AssetDatabase.CreateAsset(image, dst);
                    stored[src] = dst;
                    saved.Add(AssetDatabase.AssetPathToGUID(src));
                    guids[AssetDatabase.AssetPathToGUID(src)] = AssetDatabase.AssetPathToGUID(dst);
                    continue;
                }
                copies[src] = dst;
                guids[AssetDatabase.AssetPathToGUID(src)] = GUID.Generate().ToString();
            }

            // References to imported files are "type: 3", to Unity's own assets "type: 2".
            string Retarget(string text) => System.Text.RegularExpressions.Regex.Replace(text, "\\b([0-9a-f]{32})\\b(, type: 3)?",
                m => !guids.TryGetValue(m.Groups[1].Value, out string g) ? m.Value
                    : g + (m.Groups[2].Success && saved.Contains(m.Groups[1].Value) ? ", type: 2" : m.Groups[2].Value));
            foreach (var kv in copies)
            {
                string real = FileUtil.GetPhysicalPath(kv.Key);
                File.WriteAllText(kv.Value + ".meta", Retarget(File.ReadAllText(real + ".meta")));
                if (IsYaml(real)) File.WriteAllText(kv.Value, Retarget(File.ReadAllText(real)));
                else { File.Copy(real, kv.Value); File.SetAttributes(kv.Value, FileAttributes.Normal); }     // installed packages are read-only
            }
            AssetDatabase.SaveAssets();
            EditorUtility.UnloadUnusedAssetsImmediate();              // the imports below need the memory
            AssetDatabase.Refresh();
            foreach (var kv in stored) copies[kv.Key] = kv.Value;
            return copies;
        }

        /// Subfolder for an asset, by what it is.
        static string Category(string path)
        {
            if (path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)) return "Vegetation";       // only trees and plants use prefabs
            var t = AssetDatabase.GetMainAssetTypeAtPath(path);
            if (t == null) return "Other";
            if (typeof(Texture).IsAssignableFrom(t)) return "Textures";
            if (t == typeof(Material)) return "Materials";
            if (t == typeof(TerrainLayer)) return "Terrain Layers";
            return t == typeof(GameObject) || t == typeof(Mesh) ? "Models" : "Other";
        }

        /// True for assets saved as text, whose references can be replaced.
        static bool IsYaml(string path)
        {
            using var f = File.OpenRead(path);
            var head = new byte[5];
            return f.Read(head, 0, 5) == 5 && System.Text.Encoding.ASCII.GetString(head) == "%YAML";
        }

        // ------------------------------------------------------------------ assets made for this world
        /// Saves everything that so far exists only in memory: terrain, meshes (one file per kind of object), materials.
        static void SaveAssets(WorldPackageBuilder.Result r, string folder)
        {
            string New(string sub, string file)
            {
                WorldImporterWindow.EnsureFolder($"{folder}/{sub}");
                return AssetDatabase.GenerateUniqueAssetPath($"{folder}/{sub}/{WorldImporterWindow.Safe(file)}");
            }
            bool Unsaved(Object o) => o != null && !EditorUtility.IsPersistent(o);

            foreach (var t in r.terrains)
            {
                foreach (var l in t.terrainData.terrainLayers)
                    if (Unsaved(l)) AssetDatabase.CreateAsset(l, New("Terrain Layers", l.name + ".terrainlayer"));
                WorldImporterWindow.SaveTerrainData(t.terrainData, New("Terrain Data", t.name + ".asset"));
            }

            var files = new Dictionary<string, Mesh>();               // Road, River, Lake, Surroundings ... -> its first mesh
            var features = r.root.transform.Find("RoadsAndWater");
            foreach (var mf in r.root.GetComponentsInChildren<MeshFilter>(true))
            {
                var top = mf.transform;
                while (top.parent != null && top.parent != features) top = top.parent;
                if (Unsaved(mf.sharedMesh))
                {
                    if (files.TryGetValue(top.name, out var first)) AssetDatabase.AddObjectToAsset(mf.sharedMesh, first);
                    else AssetDatabase.CreateAsset(files[top.name] = mf.sharedMesh, New("Models", top.name + ".asset"));
                }
                foreach (var m in mf.GetComponent<MeshRenderer>().sharedMaterials)
                    if (Unsaved(m)) AssetDatabase.CreateAsset(m, New("Materials", m.name + ".mat"));
            }
        }

        /// Sky, sun, light, fog, grass and camera of the demo scene.
        static void AddLook(WorldPackage p, WorldPackageBuilder.Result r, WorldPackageBuilder.Resolver resolve, string folder)
        {
            var grass = new GameObject("Procedural Grass").AddComponent<ProceduralGrass>();
            WorldImportRuntime.ApplyGrass(p.grass, grass);

            var look = p.look;
            if (look == null) return;                                 // file from an older version
            Material sky = resolve(look.skyAsset, typeof(Material)) as Material;
            if (look.sky >= 0)
            {
                sky = WorldPackageBuilder.BuildMaterial(p.materials[look.sky], resolve, r);
                WorldImporterWindow.EnsureFolder(folder + "/Materials");
                AssetDatabase.CreateAsset(sky, AssetDatabase.GenerateUniqueAssetPath($"{folder}/Materials/{WorldImporterWindow.Safe(sky.name)}.mat"));
            }

            var sun = new GameObject("Sun").AddComponent<Light>();
            sun.type = LightType.Directional;
            sun.shadows = LightShadows.Soft;
            sun.color = look.sunColor;
            sun.intensity = look.sunIntensity;
            sun.transform.rotation = look.sunRotation;

            RenderSettings.skybox = sky;
            RenderSettings.sun = sun;
            RenderSettings.ambientMode = AmbientMode.Trilight;
            RenderSettings.ambientSkyColor = look.ambientSky;
            RenderSettings.ambientEquatorColor = look.ambientEquator;
            RenderSettings.ambientGroundColor = look.ambientGround;
            RenderSettings.reflectionIntensity = look.reflectionIntensity;
            if (resolve(look.reflection, typeof(Texture)) is Texture cube && cube.dimension == TextureDimension.Cube)
            {
                RenderSettings.defaultReflectionMode = DefaultReflectionMode.Custom;    // no light baking needed
                RenderSettings.customReflectionTexture = cube;
            }
            RenderSettings.fog = look.fog;
            RenderSettings.fogMode = (FogMode)look.fogMode;
            RenderSettings.fogColor = look.fogColor;
            RenderSettings.fogDensity = look.fogDensity;
            RenderSettings.fogStartDistance = look.fogStart;
            RenderSettings.fogEndDistance = look.fogEnd;

            var cam = new GameObject("Main Camera") { tag = "MainCamera" }.AddComponent<Camera>();
            cam.gameObject.AddComponent<AudioListener>();
            cam.transform.SetPositionAndRotation(look.cameraPosition, look.cameraRotation);
            cam.fieldOfView = look.fov; cam.nearClipPlane = look.near; cam.farClipPlane = look.far;
            cam.GetUniversalAdditionalCameraData().renderPostProcessing = true;
        }
    }
}
