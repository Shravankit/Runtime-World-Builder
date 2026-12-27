using System;
using System.Collections.Generic;
using RuntimeWorldBuilder.Data;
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

        public static WorldPackage Capture(TerrainWorld world, string worldName)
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

            foreach (var d in world.Chunks)
            {
                var t = d.Terrain;
                if (t == null || t.terrainData == null) continue;
                if (p.terrainMaterial.IsEmpty && t.materialTemplate != null) p.terrainMaterial = Ref(t.materialTemplate);
                p.chunks.Add(CaptureChunk(p, d.Coord, t, layerIdx, treeIdx, detailIdx));
            }

            // scene-root objects only (an imported group contains children with the same names)
            foreach (var go in UnityEngine.SceneManagement.SceneManager.GetActiveScene().GetRootGameObjects())
                if (go.name == FeatureRootName || go.name == WorldImportRuntime.ImportedFeaturesName)
                    CaptureMeshes(p, go.transform);       // live roads/water, and any from an earlier import

            foreach (var (line, tree, grass) in VegetationClearings.ActiveLines())
                p.clearings.Add(new WorldPackage.ClearingData { line = (Vector2[])line.Clone(), treeRadius = tree, grassRadius = grass });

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

        // ------------------------------------------------------------------ terrain
        static WorldPackage.ChunkData CaptureChunk(WorldPackage p, Vector2Int coord, Terrain t,
            Dictionary<TerrainLayer, int> layerIdx, Dictionary<GameObject, int> treeIdx, Dictionary<string, int> detailIdx)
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
            for (int i = 0; i < tls.Length; i++) c.layerIndices[i] = AddLayer(p, tls[i], layerIdx);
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

        static int AddLayer(WorldPackage p, TerrainLayer tl, Dictionary<TerrainLayer, int> idx)
        {
            if (tl == null) return -1;
            if (idx.TryGetValue(tl, out int i)) return i;
            i = p.layers.Count;
            p.layers.Add(new WorldPackage.LayerData
            {
                asset = Ref(tl),
                diffuse = Tex(tl.diffuseTexture, false),
                normal = Tex(tl.normalMapTexture, true),
                tileSize = tl.tileSize, tileOffset = tl.tileOffset,
                normalScale = tl.normalScale, metallic = tl.metallic, smoothness = tl.smoothness, specular = tl.specular,
            });
            idx[tl] = i;
            return i;
        }

        // ------------------------------------------------------------------ roads / water
        static void CaptureMeshes(WorldPackage p, Transform root)
        {
            foreach (var mf in root.GetComponentsInChildren<MeshFilter>(false))
            {
                var mesh = mf.sharedMesh;
                var mr = mf.GetComponent<MeshRenderer>();
                if (mesh == null || mr == null || !mr.enabled) continue;
                if (!mesh.isReadable) { Debug.LogWarning($"[Export] Mesh '{mesh.name}' is not readable, skipped."); continue; }

                var tr = mf.transform;
                var m = new WorldPackage.MeshObjectData
                {
                    path = PathOf(tr, root),           // relative to the group: "Lake/Lake", "Road 1/Road/Road_0"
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
                foreach (var mat in mr.sharedMaterials)
                {
                    m.materials.Add(Ref(mat));
                    m.materialShaders.Add(mat != null && mat.shader != null ? mat.shader.name : "");
                }
                p.meshes.Add(m);
            }
        }

        static string PathOf(Transform t, Transform stop)
        {
            string s = t.name;
            for (var x = t.parent; x != null && x != stop; x = x.parent) s = x.name + "/" + s;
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

        static WorldPackage.TextureData Tex(Texture2D tex, bool normal)
        {
            var t = new WorldPackage.TextureData { asset = Ref(tex), isNormal = normal };
            if (tex != null) t.png = EncodePng(tex);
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
                Object.Destroy(copy);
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
