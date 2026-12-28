using System;
using System.Collections.Generic;
using RuntimeWorldBuilder.Data;
using RuntimeWorldBuilder.Runtime.Features;
using RuntimeWorldBuilder.Runtime.World;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace RuntimeWorldBuilder.Runtime.Export
{
    /// Captures the live world (terrain chunks + roads / rivers / lakes) into a <see cref="WorldPackage"/>.
    /// Works in builds and in the Editor's Play mode. In the Editor, asset GUIDs are recorded too, so the
    /// Editor importer can link back to the exact same prefabs, materials and textures.
    public static class WorldExporter
    {
        public const string FeatureRootName = "RoadsAndWater";
        public const string SurroundingsName = "Surroundings";      // the sea and shore around the terrain
        /// Editor only: files exported in Play mode that still have to become a folder with a demo scene (one per line).
        public const string PendingKey = "RuntimeWorldBuilder.PendingExports";

        /// Where exports go unless another place is chosen.
        public static string ExportFolder => System.IO.Path.Combine(Application.persistentDataPath, "WorldExports");

        /// Exports the world to the file path and returns it. The world is named after the file. In the Editor the file is also
        /// queued: WorldFolderBuilder turns it into a folder of assets when Play mode ends.
        public static string Export(TerrainWorld world, string path)
        {
            var p = Capture(world, System.IO.Path.GetFileNameWithoutExtension(path));
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
            p.Save(path);
#if UNITY_EDITOR
            string pending = UnityEditor.SessionState.GetString(PendingKey, "");
            if (!("\n" + pending).Contains("\n" + path + "\n")) UnityEditor.SessionState.SetString(PendingKey, pending + path + "\n");
#endif
            return path;
        }

        /// <summary>Takes the snapshot. embedTextures = false skips the PNG copies of textures this project has (much faster;
        /// only for files that never leave the project).</summary>
        public static WorldPackage Capture(TerrainWorld world, string worldName, bool embedTextures = true)
        {
            if (world == null) throw new ArgumentNullException(nameof(world));

            var p = new WorldPackage
            {
                name = string.IsNullOrWhiteSpace(worldName) ? "World" : worldName.Trim(),
                createdUtc = DateTime.UtcNow.ToString("o"),
                unityVersion = Application.unityVersion,
            };
            var layerIdx = new Dictionary<TerrainLayer, int>();
            var treeIdx = new Dictionary<GameObject, int>();
            var detailIdx = new Dictionary<string, int>();
            var matIdx = new Dictionary<string, int>();

            foreach (var d in world.Chunks)
            {
                var t = d.Terrain;
                if (t == null || t.terrainData == null) continue;
                if (p.terrainMaterial.IsEmpty && t.materialTemplate != null) p.terrainMaterial = Ref(t.materialTemplate);
                p.chunks.Add(CaptureChunk(p, d.Coord, t, layerIdx, treeIdx, detailIdx, embedTextures));
            }

            var groups = CapturePaths(p);

            // scene-root objects only (an imported group contains children with the same names)
            foreach (var go in UnityEngine.SceneManagement.SceneManager.GetActiveScene().GetRootGameObjects())
                if (go.name == FeatureRootName || go.name == WorldImportRuntime.ImportedFeaturesName)
                    CaptureMeshes(p, go.transform, "", matIdx, groups);       // live roads/water, and any from an earlier import
            var surroundings = Object.FindAnyObjectByType<SurroundingWater>();
            if (surroundings != null) CaptureMeshes(p, surroundings.transform, SurroundingsName + "/", matIdx);
            p.look = CaptureLook(p, matIdx);

            foreach (var (owner, line, tree, grass) in VegetationClearings.ActiveLines())
                p.clearings.Add(new WorldPackage.ClearingData
                {
                    line = (Vector2[])line.Clone(), treeRadius = tree, grassRadius = grass,
                    path = groups.TryGetValue(owner.transform, out string g0) ? p.paths.FindIndex(x => x.group == g0) : -1,
                });

            var g = ProceduralGrass.Main;
            if (g != null)
                p.grass = new WorldPackage.GrassSettingsData
                {
                    heightRange = g.heightRange, widthRange = g.widthRange, density = g.density,
                    windStrength = g.windStrength, windSpeed = g.windSpeed, windScale = g.windScale, flutter = g.flutter,
                    windAngle = g.windAngle, pushStrength = g.pushStrength, playerRadius = g.playerRadius, recoverTime = g.recoverTime,
                };

            return p;
        }

        // ------------------------------------------------------------------ editable roads, rivers, lakes
        /// <summary>Stores how every road and river was drawn. Returns the name of the mesh group each one is exported
        /// under: in the scene they are all called "Road" or "River", in the file every one needs its own name.</summary>
        static Dictionary<Transform, string> CapturePaths(WorldPackage p)
        {
            var groups = new Dictionary<Transform, string>();
            foreach (var f in FeatureRegistry.All)
            {
                if (f.Root == null || !f.Root.activeInHierarchy) continue;
                var d = new WorldPackage.PathData
                {
                    group = $"{f.Kind}_{p.paths.Count + 1}", river = f.Kind == FeatureKind.River, control = f.Control.ToArray(),
                    style = f.Road != null ? JsonUtility.ToJson(f.Road) : "",
                    width = f.Width, depth = f.Depth, seed = f.Seed, water = f.River?.Points.ToArray(), fit = f.River?.Fit,
                };
                foreach (var kv in f.Delta.Chunks)
                    d.delta.Add(new WorldPackage.DeltaData
                    {
                        coord = kv.Key,
                        cell = kv.Value.ConvertAll(c => c.Z * 65536 + c.X).ToArray(),
                        before = kv.Value.ConvertAll(c => c.Before).ToArray(),
                        after = kv.Value.ConvertAll(c => c.After).ToArray(),
                    });
                p.paths.Add(d);
                groups[f.Root.transform] = d.group;
            }
            foreach (var l in WaterRegistry.Lakes)
                p.lakes.Add(new WorldPackage.LakeData { center = l.Center, radius = l.Radius, level = l.Level, depth = l.Depth, seed = l.Seed });
            return groups;
        }

        // ------------------------------------------------------------------ terrain
        static WorldPackage.ChunkData CaptureChunk(WorldPackage p, Vector2Int coord, Terrain t,
            Dictionary<TerrainLayer, int> layerIdx, Dictionary<GameObject, int> treeIdx, Dictionary<string, int> detailIdx, bool embed)
        {
            var td = t.terrainData;
            var c = new WorldPackage.ChunkData
            {
                name = t.gameObject.name,
                coord = coord,
                position = t.transform.position,
                size = td.size,
                heightRes = td.heightmapResolution,
                basemapDistance = t.basemapDistance,
                detailDistance = t.detailObjectDistance,
                detailDensity = t.detailObjectDensity,
                treeDistance = t.treeDistance,
                treeBillboardDistance = t.treeBillboardDistance,
                heightmapPixelError = t.heightmapPixelError,
                drawInstanced = t.drawInstanced,
            };

            // heights
            int hr = td.heightmapResolution;
            var h = td.GetHeights(0, 0, hr, hr);
            c.heights = new ushort[hr * hr];
            for (int z = 0; z < hr; z++)
                for (int x = 0; x < hr; x++)
                    c.heights[z * hr + x] = (ushort)Mathf.RoundToInt(Mathf.Clamp01(h[z, x]) * 65535f);

            // terrain layers + splat maps
            var tls = td.terrainLayers;
            c.layerIndices = new int[tls.Length];
            for (int i = 0; i < tls.Length; i++) c.layerIndices[i] = AddLayer(p, tls[i], layerIdx, embed);
            c.alphaRes = td.alphamapResolution;
            c.alphaLayers = td.alphamapLayers;
            if (c.alphaLayers > 0)
            {
                var a = td.GetAlphamaps(0, 0, c.alphaRes, c.alphaRes);
                int ar = c.alphaRes, nl = c.alphaLayers;
                c.alpha = new byte[ar * ar * nl];
                for (int z = 0; z < ar; z++)
                    for (int x = 0; x < ar; x++)
                        for (int l = 0; l < nl; l++)
                            c.alpha[(z * ar + x) * nl + l] = (byte)Mathf.RoundToInt(Mathf.Clamp01(a[z, x, l]) * 255f);
            }

            // trees
            var tp = td.treePrototypes;
            c.treeProtoIndices = new int[tp.Length];
            for (int i = 0; i < tp.Length; i++)
            {
                var prefab = tp[i].prefab;
                if (prefab == null) { c.treeProtoIndices[i] = -1; continue; }
                if (!treeIdx.TryGetValue(prefab, out int gi))
                {
                    gi = p.treeProtos.Count;
                    p.treeProtos.Add(new WorldPackage.TreeProtoData { prefab = Ref(prefab), bendFactor = tp[i].bendFactor });
                    treeIdx[prefab] = gi;
                }
                c.treeProtoIndices[i] = gi;
            }
            foreach (var ti in td.treeInstances)
                c.trees.Add(new WorldPackage.TreeInstanceData
                {
                    position = ti.position, widthScale = ti.widthScale, heightScale = ti.heightScale, rotation = ti.rotation,
                    color = ti.color, lightmapColor = ti.lightmapColor, prototypeIndex = ti.prototypeIndex,
                });

            // details (mesh / billboard grass)
            var dp = td.detailPrototypes;
            c.detailRes = td.detailResolution;
            c.detailPerPatch = td.detailResolutionPerPatch;
            c.detailProtoIndices = new int[dp.Length];
            for (int i = 0; i < dp.Length; i++)
            {
                var proto = dp[i];
                string key = $"{(proto.prototype != null ? proto.prototype.GetEntityId() : default)}|{(proto.prototypeTexture != null ? proto.prototypeTexture.GetEntityId() : default)}|{proto.minWidth}|{proto.maxWidth}|{proto.minHeight}|{proto.maxHeight}";
                if (!detailIdx.TryGetValue(key, out int gi))
                {
                    gi = p.detailProtos.Count;
                    p.detailProtos.Add(new WorldPackage.DetailProtoData
                    {
                        prefab = Ref(proto.prototype), texture = Ref(proto.prototypeTexture),
                        usePrototypeMesh = proto.usePrototypeMesh, useInstancing = proto.useInstancing,
                        renderMode = (int)proto.renderMode,
                        minWidth = proto.minWidth, maxWidth = proto.maxWidth, minHeight = proto.minHeight, maxHeight = proto.maxHeight,
                        noiseSpread = proto.noiseSpread, healthyColor = proto.healthyColor, dryColor = proto.dryColor,
                    });
                    detailIdx[key] = gi;
                }
                c.detailProtoIndices[i] = gi;

                int dr = c.detailRes;
                var layer = td.GetDetailLayer(0, 0, dr, dr, i);
                var flat = new ushort[dr * dr];
                for (int z = 0; z < dr; z++)
                    for (int x = 0; x < dr; x++)
                        flat[z * dr + x] = (ushort)Mathf.Clamp(layer[z, x], 0, ushort.MaxValue);
                c.detailLayers.Add(flat);
            }
            return c;
        }

        static int AddLayer(WorldPackage p, TerrainLayer tl, Dictionary<TerrainLayer, int> idx, bool embed)
        {
            if (tl == null) return -1;
            if (idx.TryGetValue(tl, out int i)) return i;
            i = p.layers.Count;
            p.layers.Add(new WorldPackage.LayerData
            {
                asset = Ref(tl),
                diffuse = Tex(tl.diffuseTexture, false, embed),
                normal = Tex(tl.normalMapTexture, true, embed),
                tileSize = tl.tileSize, tileOffset = tl.tileOffset,
                normalScale = tl.normalScale, metallic = tl.metallic, smoothness = tl.smoothness, specular = tl.specular,
            });
            idx[tl] = i;
            return i;
        }

        // ------------------------------------------------------------------ roads / water
        static void CaptureMeshes(WorldPackage p, Transform root, string prefix, Dictionary<string, int> matIdx,
            Dictionary<Transform, string> groups = null)
        {
            foreach (var mf in root.GetComponentsInChildren<MeshFilter>(false))
            {
                var mesh = DrawCallOptimizer.SourceMesh(mf);
                var mr = mf.GetComponent<MeshRenderer>();
                if (mesh == null || mr == null || !mr.enabled) continue;
                if (!mesh.isReadable) { Debug.LogWarning($"[Export] Mesh '{mesh.name}' is not readable, skipped."); continue; }

                var tr = mf.transform;
                var m = new WorldPackage.MeshObjectData
                {
                    path = prefix + PathOf(tr, root, groups),           // relative to the group: "Lake/Lake", "Road 1/Road/Road_0"
                    position = tr.position, rotation = tr.rotation, scale = tr.lossyScale,
                    meshName = mesh.name,
                    vertices = mesh.vertices,
                    normals = mesh.normals is { Length: > 0 } n ? n : null,
                    tangents = mesh.tangents is { Length: > 0 } t ? t : null,
                    uv = mesh.uv is { Length: > 0 } u ? u : null,
                    uv2 = mesh.uv2 is { Length: > 0 } u2 ? u2 : null,
                    colors = mesh.colors32 is { Length: > 0 } col ? col : null,
                    collider = mf.GetComponent<MeshCollider>() != null,
                    castShadows = mr.shadowCastingMode != ShadowCastingMode.Off,
                    receiveShadows = mr.receiveShadows,
                    layer = mf.gameObject.layer,
                };
                for (int s = 0; s < mesh.subMeshCount; s++)
                    m.subMeshes.Add(new WorldPackage.SubMeshData { triangles = mesh.GetTriangles(s) });
                MaterialPropertyBlock block = null;
                if (mr.HasPropertyBlock()) mr.GetPropertyBlock(block = new MaterialPropertyBlock());
                m.materialData = Array.ConvertAll(mr.sharedMaterials, x => AddMaterial(p, x, block, matIdx));
                foreach (var mat in mr.sharedMaterials)
                {
                    m.materials.Add(Ref(mat));
                    m.materialShaders.Add(mat != null && mat.shader != null ? mat.shader.name : "");
                }
                p.meshes.Add(m);
            }
        }

        /// Stores the values of a material that is no asset, or whose renderer overrides some of them (a river's width).
        /// Returns its index, or -1 when the plain asset says it all.
        static int AddMaterial(WorldPackage p, Material mat, MaterialPropertyBlock block, Dictionary<string, int> idx)
        {
            if (mat == null || mat.shader == null) return -1;
            var basis = Ref(mat);
            bool asset = !string.IsNullOrEmpty(basis.guid);
            var d = new WorldPackage.MaterialData { name = mat.name, shader = mat.shader.name, renderQueue = mat.renderQueue };
            if (asset) d.basis = basis;
            else d.keywords.AddRange(mat.shaderKeywords);

            string key = mat.GetEntityId().ToString();
            var sh = mat.shader;
            for (int i = 0; i < sh.GetPropertyCount(); i++)
            {
                string n = sh.GetPropertyName(i);
                switch (sh.GetPropertyType(i))
                {
                    case ShaderPropertyType.Float:
                    case ShaderPropertyType.Range:
                        bool changed = block != null && block.HasFloat(n);
                        if (!changed && asset) break;
                        float v = changed ? block.GetFloat(n) : mat.GetFloat(n);
                        d.floats.Add((n, v));
                        if (changed) key += $"|{n}={v:R}";
                        break;
                    case ShaderPropertyType.Color when !asset: d.vectors.Add((n, mat.GetColor(n))); break;
                    case ShaderPropertyType.Vector when !asset: d.vectors.Add((n, mat.GetVector(n))); break;
                    case ShaderPropertyType.Texture when !asset:
                        Vector2 sc = mat.GetTextureScale(n), of = mat.GetTextureOffset(n);
                        d.textures.Add((n, Ref(mat.GetTexture(n)), new Vector4(sc.x, sc.y, of.x, of.y)));
                        break;
                }
            }
            if (asset && d.floats.Count == 0) return -1;
            if (!idx.TryGetValue(key, out int at)) { idx[key] = at = p.materials.Count; p.materials.Add(d); }
            return at;
        }

        /// Sky, sun, ambient light, fog and the camera as they are right now.
        static WorldPackage.LookData CaptureLook(WorldPackage p, Dictionary<string, int> matIdx)
        {
            var look = new WorldPackage.LookData
            {
                sky = AddMaterial(p, RenderSettings.skybox, null, matIdx), skyAsset = Ref(RenderSettings.skybox),
                reflection = Ref(RenderSettings.defaultReflectionMode == DefaultReflectionMode.Custom
                    ? RenderSettings.customReflectionTexture : ReflectionProbe.defaultTexture),
                reflectionIntensity = RenderSettings.reflectionIntensity,
                ambientSky = RenderSettings.ambientSkyColor, ambientEquator = RenderSettings.ambientEquatorColor,
                ambientGround = RenderSettings.ambientGroundColor,
                fog = RenderSettings.fog, fogMode = (int)RenderSettings.fogMode, fogColor = RenderSettings.fogColor,
                fogDensity = RenderSettings.fogDensity, fogStart = RenderSettings.fogStartDistance, fogEnd = RenderSettings.fogEndDistance,
                sunColor = Color.white, sunIntensity = 1f, sunRotation = Quaternion.Euler(50f, -30f, 0f),
                cameraRotation = Quaternion.identity, fov = 60f, near = 0.3f, far = 5000f,
            };
            var sun = RenderSettings.sun;
            if (sun != null) { look.sunColor = sun.color; look.sunIntensity = sun.intensity; look.sunRotation = sun.transform.rotation; }
            var cam = Camera.main;
            if (cam != null)
            {
                look.cameraPosition = cam.transform.position; look.cameraRotation = cam.transform.rotation;
                look.fov = cam.fieldOfView; look.near = cam.nearClipPlane; look.far = cam.farClipPlane;
            }
            return look;
        }

        static string PathOf(Transform t, Transform stop, Dictionary<Transform, string> groups)
        {
            string Name(Transform x) => groups != null && groups.TryGetValue(x, out string g) ? g : x.name;
            string s = Name(t);
            for (var x = t.parent; x != null && x != stop; x = x.parent) s = Name(x) + "/" + s;
            return s;
        }

        // ------------------------------------------------------------------ asset refs
        static WorldPackage.AssetRef Ref(Object o)
        {
            var r = new WorldPackage.AssetRef();
            if (o == null) return r;
            r.name = o.name;
#if UNITY_EDITOR
            if (UnityEditor.AssetDatabase.TryGetGUIDAndLocalFileIdentifier(o, out string guid, out long _)) r.guid = guid;
#endif
            return r;
        }

        static WorldPackage.TextureData Tex(Texture2D tex, bool normal, bool embed)
        {
            var t = new WorldPackage.TextureData { asset = Ref(tex), isNormal = normal };
            if (tex != null && (embed || t.asset.guid == "")) t.png = EncodePng(tex);
            return t;
        }

        /// PNG copy of any texture, also non-readable / compressed ones (GPU readback).
        static byte[] EncodePng(Texture2D tex)
        {
            try
            {
                if (tex.isReadable && !GraphicsFormatUtility_IsCompressed(tex)) return tex.EncodeToPNG();
            }
            catch { /* fall through to GPU copy */ }

            var rt = RenderTexture.GetTemporary(tex.width, tex.height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            var prev = RenderTexture.active;
            try
            {
                Graphics.Blit(tex, rt);
                RenderTexture.active = rt;
                var copy = new Texture2D(tex.width, tex.height, TextureFormat.RGBA32, false);
                copy.ReadPixels(new Rect(0, 0, tex.width, tex.height), 0, 0);
                copy.Apply();
                var png = copy.EncodeToPNG();
                WorldObject.Destroy(copy);
                return png;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[Export] Could not embed texture '{tex.name}': {e.Message}");
                return null;
            }
            finally
            {
                RenderTexture.active = prev;
                RenderTexture.ReleaseTemporary(rt);
            }
        }

        static bool GraphicsFormatUtility_IsCompressed(Texture2D t) =>
            UnityEngine.Experimental.Rendering.GraphicsFormatUtility.IsCompressedFormat(t.graphicsFormat);
    }
}
