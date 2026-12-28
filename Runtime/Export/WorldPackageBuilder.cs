using System;
using System.Collections.Generic;
using RuntimeWorldBuilder.Data;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace RuntimeWorldBuilder.Runtime.Export
{
    /// Rebuilds a <see cref="WorldPackage"/> as plain Unity objects: one Terrain per chunk (with neighbours connected)
    /// plus the road / river / lake meshes. The result needs none of the Runtime World Builder scripts.
    ///
    /// Everything it creates (TerrainData, TerrainLayers, textures, meshes, materials) is in memory; the Editor importer
    /// saves them as assets afterwards.
    public static class WorldPackageBuilder
    {
        /// Finds an existing asset for a reference (Editor: by GUID, then by name). Return null if not found.
        public delegate Object Resolver(WorldPackage.AssetRef r, Type type);

        public sealed class Result
        {
            public GameObject root;
            public readonly List<Terrain> terrains = new();
            public readonly List<string> warnings = new();
        }

        /// Layers, tree and detail prototypes and the terrain material, shared by every chunk.
        public sealed class Shared
        {
            public TerrainLayer[] layers;
            public TreePrototype[] trees;
            public DetailPrototype[] details;
            public Material terrainMaterial;
        }

        public static Result Build(WorldPackage p, Resolver resolve)
        {
            resolve ??= (_, _) => null;
            var res = new Result { root = new GameObject(p.name) };
            var sh = BuildShared(p, resolve, res);

            // chunks
            var terrainRoot = new GameObject("Terrain").transform;
            terrainRoot.SetParent(res.root.transform, false);
            var byCoord = new Dictionary<Vector2Int, Terrain>();
            foreach (var c in p.chunks)
            {
                var t = BuildChunk(c, sh, terrainRoot);
                byCoord[c.coord] = t;
                res.terrains.Add(t);
            }
            foreach (var kv in byCoord)
            {
                byCoord.TryGetValue(kv.Key + Vector2Int.left, out var l);
                byCoord.TryGetValue(kv.Key + Vector2Int.up, out var u);
                byCoord.TryGetValue(kv.Key + Vector2Int.right, out var r);
                byCoord.TryGetValue(kv.Key + Vector2Int.down, out var d);
                kv.Value.SetNeighbors(l, u, r, d);
            }

            if (p.meshes.Count > 0)
            {
                var features = new GameObject("RoadsAndWater").transform;
                features.SetParent(res.root.transform, false);
                BuildMeshes(p, features, resolve, res);
            }
            return res;
        }

        public static Shared BuildShared(WorldPackage p, Resolver resolve, Result res)
        {
            resolve ??= (_, _) => null;
            var sh = new Shared
            {
                layers = new TerrainLayer[p.layers.Count],
                trees = new TreePrototype[p.treeProtos.Count],
                details = new DetailPrototype[p.detailProtos.Count],
                terrainMaterial = resolve(p.terrainMaterial, typeof(Material)) as Material,
            };
            for (int i = 0; i < sh.layers.Length; i++) sh.layers[i] = BuildLayer(p.layers[i], resolve, res);
            for (int i = 0; i < sh.trees.Length; i++)
            {
                var prefab = resolve(p.treeProtos[i].prefab, typeof(GameObject)) as GameObject;
                if (prefab == null) res.warnings.Add($"Tree prefab '{p.treeProtos[i].prefab.name}' not found: those trees are skipped.");
                sh.trees[i] = prefab != null ? new TreePrototype { prefab = prefab, bendFactor = p.treeProtos[i].bendFactor } : null;
            }
            for (int i = 0; i < sh.details.Length; i++) sh.details[i] = BuildDetail(p.detailProtos[i], resolve, res);
            return sh;
        }

        /// Road / river / lake meshes, rebuilt under parent at their exact world positions.
        /// surroundings = false leaves out the sea and shore (the running app makes its own).
        public static void BuildMeshes(WorldPackage p, Transform parent, Resolver resolve, Result res, bool surroundings = true)
        {
            resolve ??= (_, _) => null;
            var matCache = new Dictionary<string, Material>();
            foreach (var m in p.meshes)
                if (surroundings || !m.path.StartsWith(WorldExporter.SurroundingsName + "/")) BuildMesh(p, m, parent, resolve, matCache, res);
        }

        /// A material from its stored values, on top of the asset it was based on.
        public static Material BuildMaterial(WorldPackage.MaterialData d, Resolver resolve, Result res)
        {
            Material mat;
            if (resolve(d.basis, typeof(Material)) is Material basis) mat = new Material(basis);
            else
            {
                var sh = Shader.Find(d.shader);
                if (sh == null)
                {
                    sh = Shader.Find("Universal Render Pipeline/Lit");
                    res.warnings.Add($"Shader '{d.shader}' not found: '{d.name}' looks plain.");
                }
                mat = new Material(sh);
            }
            mat.name = d.name;
            foreach (var (n, v) in d.floats) if (mat.HasProperty(n)) mat.SetFloat(n, v);
            foreach (var (n, v) in d.vectors)
            {
                int at = mat.shader.FindPropertyIndex(n);
                if (at < 0) continue;
                if (mat.shader.GetPropertyType(at) == ShaderPropertyType.Color) mat.SetColor(n, v);     // colour space conversion
                else mat.SetVector(n, v);
            }
            foreach (var (n, t, st) in d.textures)
            {
                if (!mat.HasProperty(n)) continue;
                if (!t.IsEmpty && resolve(t, typeof(Texture)) is Texture tex) mat.SetTexture(n, tex);
                mat.SetTextureScale(n, new Vector2(st.x, st.y));
                mat.SetTextureOffset(n, new Vector2(st.z, st.w));
            }
            foreach (var k in d.keywords) mat.EnableKeyword(k);
            mat.renderQueue = d.renderQueue;
            return mat;
        }

        // ------------------------------------------------------------------ terrain
        public static float[,] Heights(WorldPackage.ChunkData c)
        {
            int hr = c.heightRes;
            var h = new float[hr, hr];
            for (int z = 0; z < hr; z++)
                for (int x = 0; x < hr; x++)
                    h[z, x] = c.heights[z * hr + x] / 65535f;
            return h;
        }

        static Terrain BuildChunk(WorldPackage.ChunkData c, Shared sh, Transform parent)
        {
            var td = new TerrainData { name = c.name, heightmapResolution = c.heightRes };
            td.size = c.size;
            td.SetHeights(0, 0, Heights(c));
            ApplyChunk(td, c, sh);

            var go = Terrain.CreateTerrainGameObject(td);
            go.name = c.name;
            go.transform.SetParent(parent, false);
            go.transform.position = c.position;
            var t2 = go.GetComponent<Terrain>();
            ApplyTerrainSettings(t2, c, sh);
            return t2;
        }

        public static void ApplyTerrainSettings(Terrain t2, WorldPackage.ChunkData c, Shared sh)
        {
            if (sh.terrainMaterial != null) t2.materialTemplate = sh.terrainMaterial;
            t2.basemapDistance = c.basemapDistance;
            t2.detailObjectDistance = c.detailDistance;
            t2.detailObjectDensity = c.detailDensity;
            t2.treeDistance = c.treeDistance;
            t2.treeBillboardDistance = c.treeBillboardDistance;
            t2.heightmapPixelError = c.heightmapPixelError;
            t2.drawInstanced = c.drawInstanced;
        }

        /// Writes the exact splat maps, trees and detail layers of a chunk onto an existing TerrainData.
        public static void ApplyChunk(TerrainData td, WorldPackage.ChunkData c, Shared sh)
        {
            var layers = sh.layers; var trees = sh.trees; var details = sh.details;

            // layers + splat
            if (c.alphaLayers > 0 && c.layerIndices != null)
            {
                var tl = new TerrainLayer[c.layerIndices.Length];
                for (int i = 0; i < tl.Length; i++) tl[i] = c.layerIndices[i] >= 0 ? layers[c.layerIndices[i]] : null;
                td.terrainLayers = tl;
                td.alphamapResolution = c.alphaRes;
                int ar = c.alphaRes, nl = c.alphaLayers;
                var a = new float[ar, ar, nl];
                for (int z = 0; z < ar; z++)
                    for (int x = 0; x < ar; x++)
                        for (int l = 0; l < nl; l++)
                            a[z, x, l] = c.alpha[(z * ar + x) * nl + l] / 255f;
                td.SetAlphamaps(0, 0, a);
            }

            // trees: keep only prototypes that resolved, remap indices
            td.SetTreeInstances(new TreeInstance[0], false);
            if (c.treeProtoIndices is { Length: > 0 })
            {
                var protos = new List<TreePrototype>();
                var remap = new int[c.treeProtoIndices.Length];
                for (int i = 0; i < remap.Length; i++)
                {
                    int g = c.treeProtoIndices[i];
                    var tp = g >= 0 ? trees[g] : null;
                    remap[i] = tp != null ? protos.Count : -1;
                    if (tp != null) protos.Add(tp);
                }
                td.treePrototypes = protos.ToArray();
                if (protos.Count > 0)
                {
                    var inst = new List<TreeInstance>(c.trees.Count);
                    foreach (var t in c.trees)
                    {
                        if (t.prototypeIndex < 0 || t.prototypeIndex >= remap.Length || remap[t.prototypeIndex] < 0) continue;
                        inst.Add(new TreeInstance
                        {
                            position = t.position, widthScale = t.widthScale, heightScale = t.heightScale, rotation = t.rotation,
                            color = t.color, lightmapColor = t.lightmapColor, prototypeIndex = remap[t.prototypeIndex],
                        });
                    }
                    td.SetTreeInstances(inst.ToArray(), false);
                }
            }

            // details
            if (c.detailProtoIndices is { Length: > 0 })
            {
                var protos = new List<DetailPrototype>();
                var src = new List<int>();
                for (int i = 0; i < c.detailProtoIndices.Length; i++)
                {
                    int g = c.detailProtoIndices[i];
                    if (g < 0 || details[g] == null) continue;
                    protos.Add(details[g]); src.Add(i);
                }
                if (protos.Count > 0)
                {
                    td.SetDetailResolution(c.detailRes, c.detailPerPatch);
                    td.detailPrototypes = protos.ToArray();
                    int dr = c.detailRes;
                    for (int k = 0; k < src.Count; k++)
                    {
                        var flat = c.detailLayers[src[k]];
                        var layer = new int[dr, dr];
                        for (int z = 0; z < dr; z++)
                            for (int x = 0; x < dr; x++)
                                layer[z, x] = flat[z * dr + x];
                        td.SetDetailLayer(0, 0, k, layer);
                    }
                }
                else td.detailPrototypes = new DetailPrototype[0];
            }
            else td.detailPrototypes = new DetailPrototype[0];
        }

        static TerrainLayer BuildLayer(WorldPackage.LayerData l, Resolver resolve, Result res)
        {
            if (resolve(l.asset, typeof(TerrainLayer)) is TerrainLayer existing) return existing;

            var tl = new TerrainLayer
            {
                name = string.IsNullOrEmpty(l.asset.name) ? "Layer" : l.asset.name,
                diffuseTexture = Texture(l.diffuse, resolve),
                normalMapTexture = Texture(l.normal, resolve),
                tileSize = l.tileSize, tileOffset = l.tileOffset,
                normalScale = l.normalScale, metallic = l.metallic, smoothness = l.smoothness, specular = l.specular,
            };
            if (tl.diffuseTexture == null) res.warnings.Add($"Terrain layer '{tl.name}' has no texture.");
            return tl;
        }

        static Texture2D Texture(WorldPackage.TextureData t, Resolver resolve)
        {
            if (t == null || t.asset.IsEmpty) return null;
            if (resolve(t.asset, typeof(Texture2D)) is Texture2D existing) return existing;
            if (t.png == null) return null;
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, true, t.isNormal) { name = t.asset.name };
            tex.LoadImage(t.png);
            tex.wrapMode = TextureWrapMode.Repeat;
            return tex;
        }

        static DetailPrototype BuildDetail(WorldPackage.DetailProtoData d, Resolver resolve, Result res)
        {
            var prefab = d.usePrototypeMesh ? resolve(d.prefab, typeof(GameObject)) as GameObject : null;
            var tex = !d.usePrototypeMesh ? resolve(d.texture, typeof(Texture2D)) as Texture2D : null;
            if (prefab == null && tex == null)
            {
                res.warnings.Add($"Grass/detail '{(d.usePrototypeMesh ? d.prefab.name : d.texture.name)}' not found: skipped.");
                return null;
            }
            return new DetailPrototype
            {
                usePrototypeMesh = d.usePrototypeMesh, prototype = prefab, prototypeTexture = tex,
                useInstancing = d.useInstancing, renderMode = (DetailRenderMode)d.renderMode,
                minWidth = d.minWidth, maxWidth = d.maxWidth, minHeight = d.minHeight, maxHeight = d.maxHeight,
                noiseSpread = d.noiseSpread, healthyColor = d.healthyColor, dryColor = d.dryColor,
            };
        }

        // ------------------------------------------------------------------ meshes
        static void BuildMesh(WorldPackage p, WorldPackage.MeshObjectData m, Transform root, Resolver resolve,
            Dictionary<string, Material> matCache, Result res)
        {
            var parent = EnsurePath(root, m.path, out string leaf);
            var go = new GameObject(leaf) { layer = m.layer };
            go.transform.SetParent(parent, true);
            go.transform.SetPositionAndRotation(m.position, m.rotation);
            go.transform.localScale = m.scale;

            var mesh = new Mesh { name = m.meshName };
            if (m.vertices.Length > 65535) mesh.indexFormat = IndexFormat.UInt32;
            mesh.vertices = m.vertices;
            if (m.normals != null) mesh.normals = m.normals;
            if (m.tangents != null) mesh.tangents = m.tangents;
            if (m.uv != null) mesh.uv = m.uv;
            if (m.uv2 != null) mesh.uv2 = m.uv2;
            if (m.colors != null) mesh.colors32 = m.colors;
            mesh.subMeshCount = m.subMeshes.Count;
            for (int s = 0; s < m.subMeshes.Count; s++) mesh.SetTriangles(m.subMeshes[s].triangles, s);
            if (m.normals == null) mesh.RecalculateNormals();
            mesh.RecalculateBounds();

            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var mr = go.AddComponent<MeshRenderer>();
            mr.shadowCastingMode = m.castShadows ? ShadowCastingMode.On : ShadowCastingMode.Off;
            mr.receiveShadows = m.receiveShadows;

            var mats = new Material[m.materials.Count];
            for (int i = 0; i < mats.Length; i++)
            {
                var r = m.materials[i];
                int own = m.materialData != null && i < m.materialData.Length ? m.materialData[i] : -1;
                string key = own >= 0 ? "#" + own : r.guid + "|" + r.name + "|" + m.materialShaders[i];
                if (!matCache.TryGetValue(key, out var mat) && own >= 0)
                    matCache[key] = mat = BuildMaterial(p.materials[own], resolve, res);
                else if (mat == null)
                {
                    mat = resolve(r, typeof(Material)) as Material;
                    if (mat == null && !r.IsEmpty)
                    {
                        var sh = Shader.Find(m.materialShaders[i]) ?? Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard");
                        mat = new Material(sh) { name = r.name };
                        res.warnings.Add($"Material '{r.name}' not found: created a placeholder with shader '{sh.name}'.");
                    }
                    matCache[key] = mat;
                }
                mats[i] = mat;
            }
            mr.sharedMaterials = mats;

            if (m.collider) go.AddComponent<MeshCollider>().sharedMesh = mesh;
        }

        static Transform EnsurePath(Transform root, string path, out string leaf)
        {
            var parts = path.Split('/');
            leaf = parts[^1];
            var cur = root;
            for (int i = 0; i < parts.Length - 1; i++)
            {
                var next = cur.Find(parts[i]);
                if (next == null)
                {
                    next = new GameObject(parts[i]).transform;
                    next.SetParent(cur, false);
                }
                cur = next;
            }
            return cur;
        }
    }
}
