using System.Collections;
using System.Collections.Generic;
using RuntimeWorldBuilder.SO.Biomes;
using RuntimeWorldBuilder.SO.Settings;
using RuntimeWorldBuilder.SO.Vegetation;
using UnityEngine;

namespace RuntimeWorldBuilder.Runtime.World
{
    public static class VegetationPopulator
    {
        const int RowsPerSlice = 16;        // grass rows per time slice
        const int SlopeRowsPerSlice = 64;   // slope rows per time slice

        // ---------- cached / reused data ----------
        sealed class ProtoSet
        {
            public TreePrototype[] trees;
            public DetailPrototype[] details;
            public int[] treeIdx, detailIdx;
            public int layerCount;
        }

        /// Evaluates the normalized biome layer weight at a point, using the same rules as TerrainPainter,
        /// so vegetation matches the painted texture without reading alphamaps back from the terrain.
        sealed class Sampler
        {
            readonly TerrainBiomeRule[] layers;
            readonly float ox, oz, size;
            readonly float[] w;

            public Sampler(TerrainBiomeSettings biome, Vector2Int coord, float chunkSize)
            {
                layers = biome != null ? biome.layers : null;
                ox = coord.x * chunkSize; oz = coord.y * chunkSize; size = chunkSize;
                w = new float[layers != null ? Mathf.Max(1, layers.Length) : 1];
            }

            public float Weight(int layer, float nx, float nz, float h01, float slopeDeg)
            {
                if (layers == null || layers.Length == 0) return layer == 0 ? 1f : 0f;
                if (layer < 0 || layer >= layers.Length) return 0f;

                float wx = ox + nx * size, wz = oz + nz * size, sum = 0f;
                for (int l = 0; l < layers.Length; l++)
                {
                    float v = layers[l].EvaluateWeight(h01, slopeDeg, wx, wz);
                    w[l] = v; sum += v;
                }
                if (sum < 1e-4f) return layer == 0 ? 1f : 0f;   // same fallback as TerrainPainter
                return w[layer] / sum;
            }
        }

        static readonly Dictionary<VegetationSettings, ProtoSet> protoCache = new();
        static readonly List<TreeInstance> treeBuffer = new();
        static int[,] layerBuffer;      // only one populate job runs at a time (see TerrainWorld.Tick)
        static float[,] slopeBuffer;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics() { protoCache.Clear(); treeBuffer.Clear(); layerBuffer = null; slopeBuffer = null; }

        /// Call if you edit rules/prefabs at runtime so prototypes are rebuilt.
        public static void InvalidateCache() => protoCache.Clear();

        /// Synchronous version (runs everything in one go).
        public static void Populate(TerrainChunkData chunk, TerrainSettings s, TerrainBiomeSettings biome, VegetationSettings veg)
        {
            var it = PopulateSteps(chunk, s, biome, veg);
            while (it.MoveNext()) { }
        }

        /// Time-sliced version. Step it with MoveNext() from TerrainWorld.Tick.
        public static IEnumerator PopulateSteps(TerrainChunkData chunk, TerrainSettings s,
            TerrainBiomeSettings biome, VegetationSettings veg)
        {
            if (veg == null || veg.vegetationRules == null || veg.vegetationRules.Length == 0) yield break;
            var terrain = chunk.Terrain;
            if (terrain == null) yield break;
            var td = terrain.terrainData;

            terrain.treeDistance = veg.treeDistance;
            terrain.treeBillboardDistance = veg.treeBillboardDistance;
            terrain.detailObjectDistance = veg.detailDistance;
            terrain.detailObjectDensity = veg.detailDensityScale;

            int nL = biome != null && biome.layers != null ? Mathf.Max(1, biome.layers.Length) : 1;
            var proto = GetPrototypes(veg, nL);

            // ---- prototypes (only touched when something actually changed) ----
            if (td.treePrototypes.Length != proto.trees.Length) td.treePrototypes = proto.trees;
            yield return null;
            if (terrain == null) yield break;

            if (proto.details.Length > 0)
            {
                if (td.detailResolution != veg.detailResolution)
                    td.SetDetailResolution(veg.detailResolution, veg.detailResolutionPerPatch);   // before SetDetailLayer
                if (td.detailPrototypes.Length != proto.details.Length) td.detailPrototypes = proto.details;
                yield return null;
                if (terrain == null) yield break;
            }

            // ---- slope map once per chunk, from our own height array, sliced into row blocks ----
            int hRes = s.heightmapResolution, last = hRes - 1;
            float[,] H = chunk.Heights;
            if (slopeBuffer == null || slopeBuffer.GetLength(0) != hRes) slopeBuffer = new float[hRes, hRes];
            var slope = slopeBuffer;
            float k = s.maxHeight / (2f * s.CellSpacing);

            for (int zStart = 0; zStart < hRes; zStart += SlopeRowsPerSlice)
            {
                int zEnd = Mathf.Min(zStart + SlopeRowsPerSlice, hRes);
                for (int z = zStart; z < zEnd; z++)
                {
                    int zl = Mathf.Max(z - 1, 0), zh = Mathf.Min(z + 1, last);
                    for (int x = 0; x < hRes; x++)
                    {
                        int xl = Mathf.Max(x - 1, 0), xh = Mathf.Min(x + 1, last);
                        float dx = (H[z, xh] - H[z, xl]) * k;
                        float dz = (H[zh, x] - H[zl, x]) * k;
                        slope[z, x] = Mathf.Atan(Mathf.Sqrt(dx * dx + dz * dz)) * Mathf.Rad2Deg;
                    }
                }
                yield return null;
                if (terrain == null) yield break;
            }

            // ---- rules ----
            var sampler = new Sampler(biome, chunk.Coord, s.chunkSize);
            Vector3 o3 = s.ChunkOrigin(chunk.Coord);
            var origin = new Vector2(o3.x, o3.z);
            // road corridors etc. only cost anything in chunks they actually touch
            bool cleared = VegetationClearings.Any(new Rect(origin, Vector2.one * s.chunkSize));
            treeBuffer.Clear();
            int dRes = veg.detailResolution;

            // props are rebuilt with the rest of the vegetation (terrain edits move the ground under them)
            var oldProps = terrain.transform.Find(PropRootName);
            if (oldProps != null) WorldObject.Destroy(oldProps.gameObject);
            Transform propRoot = null;

            for (int i = 0; i < veg.vegetationRules.Length; i++)
            {
                var r = veg.vegetationRules[i];
                if (r == null) continue;
                var rng = new System.Random(Hash(veg.seed, chunk.Coord, i));

                if (proto.treeIdx[i] >= 0)
                {
                    PlaceTrees(r, sampler, s.chunkSize, H, slope, proto.treeIdx[i], rng, treeBuffer, veg.maxTreesPerChunk,
                        cleared ? origin : (Vector2?)null);
                }
                else if (r.vegetationKind == VegetationKind.Prop && r.prefab != null && r.biomeLayerIndex < nL)
                {
                    if (propRoot == null)
                    {
                        propRoot = new GameObject(PropRootName).transform;
                        propRoot.SetParent(terrain.transform, false);
                    }
                    var it = PlaceProps(r, sampler, s, o3, H, slope, rng, propRoot, veg.maxPropsPerChunk,
                        cleared ? origin : (Vector2?)null);
                    while (true)
                    {
                        if (terrain == null) yield break;
                        if (!it.MoveNext()) break;
                        yield return null;
                    }
                }
                else if (proto.detailIdx[i] >= 0)
                {
                    var it = PaintGrass(td, r, sampler, veg, dRes, H, slope, proto.detailIdx[i], rng,
                        cleared ? origin : (Vector2?)null, s.chunkSize);
                    while (true)
                    {
                        if (terrain == null) yield break;
                        if (!it.MoveNext()) break;
                        yield return null;
                    }
                }

                yield return null;
                if (terrain == null) yield break;
            }

            if (proto.trees.Length > 0)
                td.SetTreeInstances(treeBuffer.ToArray(), true);   // snapToHeightmap: y follows the terrain
            treeBuffer.Clear();
            // props never move once placed: merge their meshes into a few draw calls
            if (Application.isPlaying && propRoot != null && propRoot.childCount > 0) StaticBatchingUtility.Combine(propRoot.gameObject);
            // no terrain.Flush(): it forces a heavy sync. Call it yourself only if you need colliders immediately.
        }

        // ---------- prototypes ----------
        static ProtoSet GetPrototypes(VegetationSettings veg, int nL)
        {
            if (protoCache.TryGetValue(veg, out var cached)
                && cached.treeIdx.Length == veg.vegetationRules.Length && cached.layerCount == nL)
                return cached;

            var treeProtos = new List<TreePrototype>();
            var detailProtos = new List<DetailPrototype>();
            int n = veg.vegetationRules.Length;
            var treeIdx = new int[n];
            var detailIdx = new int[n];

            for (int i = 0; i < n; i++)
            {
                var r = veg.vegetationRules[i];
                treeIdx[i] = detailIdx[i] = -1;
                if (r == null || r.biomeLayerIndex < 0 || r.biomeLayerIndex >= nL) continue;

                if (r.vegetationKind == VegetationKind.Tree && r.prefab != null)
                {
                    treeIdx[i] = treeProtos.Count;
                    treeProtos.Add(new TreePrototype { prefab = r.prefab });
                }
                else if (r.vegetationKind == VegetationKind.GrassMesh && r.prefab != null)
                {
                    detailIdx[i] = detailProtos.Count;
                    detailProtos.Add(MakeDetail(r, true));
                }
                else if (r.vegetationKind == VegetationKind.GrassTexture && r.texture != null)
                {
                    detailIdx[i] = detailProtos.Count;
                    detailProtos.Add(MakeDetail(r, false));
                }
            }

            var set = new ProtoSet
            {
                trees = treeProtos.ToArray(),
                details = detailProtos.ToArray(),
                treeIdx = treeIdx,
                detailIdx = detailIdx,
                layerCount = nL,
            };
            protoCache[veg] = set;
            return set;
        }

        static DetailPrototype MakeDetail(VegetationRule r, bool mesh)
        {
            var w = r.EffWidthScale; var h = r.EffHeightScale;
            return new DetailPrototype
            {
                usePrototypeMesh = mesh,
                prototype = mesh ? r.prefab : null,
                prototypeTexture = mesh ? null : r.texture,
                useInstancing = mesh,                              // mesh grass needs an instancing-enabled material
                renderMode = mesh ? DetailRenderMode.VertexLit : DetailRenderMode.GrassBillboard,
                minWidth = w.x,
                maxWidth = w.y,
                minHeight = h.x,
                maxHeight = h.y,
                healthyColor = r.EffHealthyColor,
                dryColor = r.EffDryColor,
                noiseSpread = r.noiseSpread * 10f,
                density = 1f,
            };
        }

        // ---------- trees: jittered grid, accepted by biome-layer weight ----------
        static void PlaceTrees(VegetationRule r, Sampler sampler, float chunkSize,
            float[,] H, float[,] slope, int protoIndex, System.Random rng, List<TreeInstance> output, int maxTrees,
            Vector2? clearOrigin)
        {
            if (r.density <= 0f) return;
            float step = Mathf.Sqrt(10000f / r.density);          // metres between grid points
            int n = Mathf.Max(1, Mathf.CeilToInt(chunkSize / step));
            float cell = chunkSize / n;

            float minH = r.minHeight01, maxH = r.EffMaxHeight01, maxSlope = r.EffMaxSlope, power = r.EffWeightPower;
            var ws = r.EffWidthScale; var hs = r.EffHeightScale;

            for (int gz = 0; gz < n; gz++)
                for (int gx = 0; gx < n; gx++)
                {
                    // always consume the RNG so results don't shift when filters change
                    float jx = (float)rng.NextDouble(), jz = (float)rng.NextDouble();
                    float accept = (float)rng.NextDouble();
                    float rot = (float)rng.NextDouble() * Mathf.PI * 2f;
                    float wScale = Mathf.Lerp(ws.x, ws.y, (float)rng.NextDouble());
                    float hScale = Mathf.Lerp(hs.x, hs.y, (float)rng.NextDouble());

                    if (output.Count >= maxTrees) continue;

                    float nx = (gx + jx) * cell / chunkSize, nz = (gz + jz) * cell / chunkSize;
                    if (clearOrigin.HasValue &&
                        VegetationClearings.BlocksTree(clearOrigin.Value.x + nx * chunkSize, clearOrigin.Value.y + nz * chunkSize))
                        continue;

                    // cheap rejections first
                    float h01 = Bilinear(H, nx, nz);
                    if (h01 < minH || h01 > maxH) continue;
                    float slopeDeg = Bilinear(slope, nx, nz);
                    if (slopeDeg > maxSlope) continue;

                    float w = sampler.Weight(r.biomeLayerIndex, nx, nz, h01, slopeDeg);
                    if (w < r.minLayerWeight) continue;
                    if (accept > Mathf.Pow(w, power)) continue;

                    output.Add(new TreeInstance
                    {
                        prototypeIndex = protoIndex,
                        position = new Vector3(nx, 0f, nz),       // y snapped by SetTreeInstances
                        widthScale = wScale,
                        heightScale = hScale,
                        rotation = rot,
                        color = Color.white,
                        lightmapColor = Color.white,
                    });
                }
        }

        // ---------- props: same jittered grid + filters as trees, but spawned as GameObjects ----------
        const string PropRootName = "Props";
        const int PropsPerSlice = 25;       // Instantiate is the expensive part: spread it over frames

        /// <summary>
        /// Places one prop rule in a chunk. Candidate points come from a jittered grid (spacing from density),
        /// then pass the same height / slope / biome-weight / road-clearing filters as trees.
        /// Buildings (footprintRadius &gt; 0) sit upright on the lowest ground under their footprint;
        /// small props tilt toward the ground normal by alignToSlope. Yields every few spawns.
        /// </summary>
        static IEnumerator PlaceProps(VegetationRule r, Sampler sampler, TerrainSettings s, Vector3 chunkOrigin,
            float[,] H, float[,] slope, System.Random rng, Transform parent, int maxProps, Vector2? clearOrigin)
        {
            if (r.density <= 0f || maxProps <= 0) yield break;
            float chunkSize = s.chunkSize;
            float step = Mathf.Sqrt(10000f / r.density);          // density is per hectare
            int n = Mathf.Max(1, Mathf.CeilToInt(chunkSize / step));
            float cell = chunkSize / n;
            float minH = r.minHeight01, maxH = r.EffMaxHeight01, maxSlope = r.EffMaxSlope, power = r.EffWeightPower;
            var ws = r.EffWidthScale; var hs = r.EffHeightScale;
            float foot = Mathf.Max(0f, r.footprintRadius) / chunkSize;   // footprint in 0..1 chunk units
            float e = 1f / Mathf.Max(1, s.heightmapResolution - 1);       // one heightmap cell, for the normal
            int placed = 0;

            for (int gz = 0; gz < n; gz++)
                for (int gx = 0; gx < n; gx++)
                {
                    // always consume the RNG so results don't shift when filters change
                    float jx = (float)rng.NextDouble(), jz = (float)rng.NextDouble();
                    float accept = (float)rng.NextDouble();
                    float yaw = (float)rng.NextDouble() * 360f;
                    float wScale = Mathf.Lerp(ws.x, ws.y, (float)rng.NextDouble());
                    float hScale = Mathf.Lerp(hs.x, hs.y, (float)rng.NextDouble());
                    if (placed >= maxProps) continue;

                    float nx = (gx + jx) * cell / chunkSize, nz = (gz + jz) * cell / chunkSize;
                    // keep the whole footprint inside this chunk, or neighbours could stack buildings on the seam
                    if (nx < foot || nz < foot || nx > 1f - foot || nz > 1f - foot) continue;
                    if (clearOrigin.HasValue &&
                        VegetationClearings.BlocksTree(clearOrigin.Value.x + nx * chunkSize, clearOrigin.Value.y + nz * chunkSize))
                        continue;

                    float h01 = Bilinear(H, nx, nz);
                    if (h01 < minH || h01 > maxH) continue;
                    float slopeDeg = Bilinear(slope, nx, nz);
                    if (slopeDeg > maxSlope) continue;
                    float w = sampler.Weight(r.biomeLayerIndex, nx, nz, h01, slopeDeg);
                    if (w < r.minLayerWeight || accept > Mathf.Pow(w, power)) continue;

                    Quaternion rot;
                    if (foot > 0f)
                    {
                        // building: lowest of centre + 4 footprint edges, so no corner hangs in the air
                        h01 = Mathf.Min(h01, Mathf.Min(Mathf.Min(Bilinear(H, nx - foot, nz), Bilinear(H, nx + foot, nz)),
                                                       Mathf.Min(Bilinear(H, nx, nz - foot), Bilinear(H, nx, nz + foot))));
                        rot = Quaternion.Euler(0f, yaw, 0f);
                    }
                    else
                    {
                        // ground normal from height differences one cell either side
                        float dx = (Bilinear(H, nx + e, nz) - Bilinear(H, nx - e, nz)) * s.maxHeight;
                        float dz = (Bilinear(H, nx, nz + e) - Bilinear(H, nx, nz - e)) * s.maxHeight;
                        var normal = new Vector3(-dx, 2f * e * chunkSize, -dz).normalized;
                        var up = Vector3.Slerp(Vector3.up, normal, r.alignToSlope);
                        rot = Quaternion.FromToRotation(Vector3.up, up) * Quaternion.Euler(0f, yaw, 0f);
                    }

                    var pos = chunkOrigin + new Vector3(nx * chunkSize, h01 * s.maxHeight - r.sinkDepth, nz * chunkSize);
                    var go = Object.Instantiate(r.prefab, pos, rot, parent);
                    go.transform.localScale = Vector3.Scale(go.transform.localScale, new Vector3(wScale, hScale, wScale));
                    placed++;
                    if (placed % PropsPerSlice == 0) yield return null;
                }
        }

        // ---------- grass: per detail cell, count from layer weight (time-sliced) ----------
        static IEnumerator PaintGrass(TerrainData td, VegetationRule r, Sampler sampler, VegetationSettings veg,
            int dRes, float[,] H, float[,] slope, int detailIndex, System.Random rng,
            Vector2? clearOrigin, float chunkSize)
        {
            float maxCount = Mathf.Clamp(r.density, 0f, Mathf.Min(16, veg.maxDetailPerCell));
            if (maxCount <= 0f) yield break;

            if (layerBuffer == null || layerBuffer.GetLength(0) != dRes)
                layerBuffer = new int[dRes, dRes];
            else
                System.Array.Clear(layerBuffer, 0, layerBuffer.Length);
            var layer = layerBuffer;                              // [z, x]

            float minH = r.minHeight01, maxH = r.EffMaxHeight01, maxSlope = r.EffMaxSlope, power = r.EffWeightPower;

            for (int z = 0; z < dRes; z++)
            {
                if ((z & (RowsPerSlice - 1)) == 0)
                {
                    yield return null;
                    if (td == null) yield break;
                }

                float nz = (z + 0.5f) / dRes;
                for (int x = 0; x < dRes; x++)
                {
                    float jitter = (float)rng.NextDouble();
                    float nx = (x + 0.5f) / dRes;
                    if (clearOrigin.HasValue &&
                        VegetationClearings.BlocksGrass(clearOrigin.Value.x + nx * chunkSize, clearOrigin.Value.y + nz * chunkSize))
                        continue;

                    float h01 = Bilinear(H, nx, nz);
                    if (h01 < minH || h01 > maxH) continue;
                    float slopeDeg = Bilinear(slope, nx, nz);
                    if (slopeDeg > maxSlope) continue;

                    float w = sampler.Weight(r.biomeLayerIndex, nx, nz, h01, slopeDeg);
                    if (w < r.minLayerWeight) continue;

                    float f = Mathf.Pow(w, power) * maxCount;
                    int count = Mathf.FloorToInt(f);
                    if (jitter < f - count) count++;              // stochastic rounding keeps edges soft
                    layer[z, x] = Mathf.Min(count, 16);
                }
            }

            td.SetDetailLayer(0, 0, detailIndex, layer);
        }

        // ---------- helpers ----------
        /// Bilinear sample of a [z, x] array with normalized 0..1 coordinates.
        static float Bilinear(float[,] a, float nx, float nz)
        {
            int resZ = a.GetLength(0), resX = a.GetLength(1);
            float fx = Mathf.Clamp01(nx) * (resX - 1), fz = Mathf.Clamp01(nz) * (resZ - 1);
            int x0 = (int)fx, z0 = (int)fz;
            int x1 = Mathf.Min(x0 + 1, resX - 1), z1 = Mathf.Min(z0 + 1, resZ - 1);
            float tx = fx - x0, tz = fz - z0;
            float top = Mathf.Lerp(a[z0, x0], a[z0, x1], tx);
            float bot = Mathf.Lerp(a[z1, x0], a[z1, x1], tx);
            return Mathf.Lerp(top, bot, tz);
        }

        static int Hash(int seed, Vector2Int c, int rule) =>
            unchecked(seed * 16777619 ^ c.x * 73856093 ^ c.y * 19349663 ^ rule * 83492791);
    }
}