using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace RuntimeWorldBuilder.Runtime.World
{
    /// GPU-instanced procedural grass around the camera.
    /// Grass grows where the painted terrain splat layer(s) in <see cref="grassLayers"/> are strong, on gentle slopes,
    /// and outside road/river clearings. The world is split into square tiles; tiles near the camera are generated
    /// on demand from the live terrain (height, normal, alphamap) and drawn with one indirect draw each.
    /// Terrain edits (heights or painting) rebuild only the tiles they touch.
    ///
    /// Created automatically at runtime if the scene has none (see Bootstrap); add it to a GameObject to tune it.
    [DefaultExecutionOrder(1000)]
    public class ProceduralGrass : MonoBehaviour
    {
        [Header("Material (empty = default ProceduralGrass shader)")]
        public Material material;

        [Header("Where grass grows")]
        [Tooltip("Terrain layer indices that grow grass (0 = Grass in TerrainBiomeSettings)")]
        public int[] grassLayers = { 0 };
        [Range(0f, 1f)] public float minLayerWeight = 0.35f;
        [Range(0f, 90f)] public float maxSlope = 40f;
        [Tooltip("Blade clusters per square metre near the camera")]
        [Range(0.5f, 30f)] public float density = 12f;
        [Tooltip("Size of grass patches in metres")]
        public float patchSize = 18f;
        [Range(0f, 1f)] public float patchiness = 0.25f;

        [Header("Blade shape")]
        public Vector2 heightRange = new(0.7f, 1.4f);  // tall, waist-high meadow grass
        public Vector2 widthRange = new(0.9f, 1.3f);
        [Range(1, 6)] public int bladesPerCluster = 4;
        [Range(1, 8)] public int segments = 5;
        public float bladeWidth = 0.07f;

        [Header("Rendering")]
        public float drawDistance = 110f;
        [Tooltip("Fraction of blades still drawn at the draw distance")]
        [Range(0.05f, 1f)] public float farDensity = 0.15f;
        [Tooltip("Blades get this much wider far away so thinner grass still covers the ground")]
        [Range(1f, 4f)] public float farWidthBoost = 2.2f;
        public float tileSize = 16f;
        [Range(1, 32)] public int tilesBuiltPerFrame = 6;
        public bool castShadows;
        public bool receiveShadows = true;
        [Tooltip("Empty = Camera.main")]
        public Camera targetCamera;

        [Header("Far grass (cheap LOD out to the horizon)")]
        [Tooltip("Second, much cheaper grass layer beyond Draw Distance: big sparse tiles, 1-triangle blades, no shadows")]
        public bool farGrass = true;
        public float farDrawDistance = 600f;
        [Tooltip("Blade clusters per square metre in the far layer (near the start of it)")]
        [Range(0.05f, 3f)] public float farLayerDensity = 0.6f;
        [Tooltip("Fraction of far blades still drawn at Far Draw Distance")]
        [Range(0.05f, 1f)] public float farEndDensity = 0.3f;
        [Tooltip("Far blades are this much wider so sparse grass still reads as a field")]
        [Range(1f, 8f)] public float farLayerWidthBoost = 3.5f;
        public float farTileSize = 64f;

        [Header("Interaction")]
        [Tooltip("Walking preview player pushes and tramples grass")]
        public bool playerInteraction = true;
        public float playerRadius = 0.7f;
        [Range(0f, 1.5f)] public float pushStrength = 1f;
        [Tooltip("Metres between footprints in the trampled trail")]
        public float trailSpacing = 0.45f;
        [Tooltip("Seconds for trampled grass to spring back")]
        public float recoverTime = 6f;

        [Header("Wind (overrides the material's wind values)")]
        [Range(0f, 2f)] public float windStrength = 0.8f;
        [Range(0f, 5f)] public float windSpeed = 1.8f;
        [Tooltip("Gust size, 1/metres: small = big slow gusts, large = many small ones")]
        [Range(0.005f, 0.5f)] public float windScale = 0.025f;  // big rolling gusts sweeping across the field
        [Range(0f, 1f)] public float flutter = 0.35f;
        [Tooltip("Wind direction in degrees (0 = +X, 90 = +Z)")]
        [Range(0f, 360f)] public float windAngle = 19f;

        /// The first enabled grass renderer in the scene (null if none), for UI and other tools.
        public static ProceduralGrass Main { get { foreach (var g in active) if (g != null) return g; return null; } }

        // ------------------------------------------------------------------
        const int Stride = sizeof(float) * 12;   // 3 x float4, must match GrassInstance in the shader

        struct Inst { public Vector4 posYaw, normalHeight, extra; }

        sealed class Tile
        {
            public ComputeBuffer instances, args;
            public int count, drawn = -1;
            public Bounds bounds;
            public bool dirty;
            public MaterialPropertyBlock mpb;
            public void Release()
            {
                instances?.Release(); args?.Release();
                instances = args = null;
            }
        }

        /// One LOD ring of grass: its own tile grid, cluster mesh, density and fade band.
        sealed class Layer
        {
            public string name;
            public float tileSize, density, range, fadeOutStart, fadeInStart, fadeInEnd, lodStart, endDensity, widen;
            public bool shadows;
            public int salt;
            public Mesh mesh;
            public readonly Dictionary<Vector2Int, Tile> tiles = new();
        }

        static readonly int InstancesId = Shader.PropertyToID("_Instances");
        static readonly int FadeId = Shader.PropertyToID("_GrassFade");
        static readonly int FadeInId = Shader.PropertyToID("_GrassFadeIn");
        static readonly HashSet<ProceduralGrass> active = new();

        /// Feet of the walking player, set by the app's walk mode; null = nobody is walking.
        public static Vector3? WalkerFeet;

        const int MaxPush = 16;   // must match MAX_PUSH in the shader
        static readonly int PushPosId = Shader.PropertyToID("_GrassPushPos");
        static readonly int PushWeightId = Shader.PropertyToID("_GrassPushWeight");
        static readonly int PushCountId = Shader.PropertyToID("_GrassPushCount");
        static readonly int PushStrengthId = Shader.PropertyToID("_GrassPushStrength");
        static readonly int WindDirId = Shader.PropertyToID("_WindDirection");
        static readonly int WindStrengthId = Shader.PropertyToID("_WindStrength");
        static readonly int WindSpeedId = Shader.PropertyToID("_WindSpeed");
        static readonly int WindScaleId = Shader.PropertyToID("_WindScale");
        static readonly int FlutterId = Shader.PropertyToID("_Flutter");
        struct Print { public Vector3 pos; public float radius, time; }
        readonly Vector4[] pushPos = new Vector4[MaxPush];
        readonly Vector4[] pushWeight = new Vector4[MaxPush];
        readonly List<Print> trail = new();
        readonly Dictionary<EntityId, Vector3> lastPrint = new();

        readonly Layer near = new() { name = "near", salt = 0 };
        readonly Layer far = new() { name = "far", salt = 0x2c1b3c6d };
        readonly List<Vector2Int> buildQueue = new();
        readonly List<Vector2Int> scratchKeys = new();
        readonly List<Inst> scratch = new();
        readonly uint[] argsData = new uint[5];
        readonly Plane[] frustum = new Plane[6];
        Material runtimeMaterial;
        int terrainSignature, clearingSignature;
        string settingsSignature;
        float builtTileSize, builtFarTileSize;

        // ------------------------------------------------------------------ bootstrap
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Bootstrap()
        {
            if (FindAnyObjectByType<ProceduralGrass>() != null) return;
            new GameObject("Procedural Grass").AddComponent<ProceduralGrass>();
        }

        /// Rebuild every grass tile (call after changes the terrain callbacks don't see).
        public static void InvalidateAll()
        {
            foreach (var g in active) g.MarkAll();
        }

        /// Rebuild grass tiles overlapping a world-space XZ rectangle.
        public static void InvalidateArea(Rect worldXZ)
        {
            foreach (var g in active) g.MarkArea(worldXZ);
        }

        void OnEnable()
        {
            active.Add(this);
            TerrainCallbacks.heightmapChanged += OnHeightmapChanged;
            TerrainCallbacks.textureChanged += OnTextureChanged;
        }

        void OnDisable()
        {
            active.Remove(this);
            TerrainCallbacks.heightmapChanged -= OnHeightmapChanged;
            TerrainCallbacks.textureChanged -= OnTextureChanged;
            ReleaseAll();
        }

        void OnDestroy()
        {
            if (near.mesh != null) Destroy(near.mesh);
            if (far.mesh != null) Destroy(far.mesh);
            if (runtimeMaterial != null) Destroy(runtimeMaterial);
        }

        void OnValidate()
        {
            // inspector tweaks while playing: rebuild everything
            if (!Application.isPlaying) return;
            if (near.mesh != null) { Destroy(near.mesh); near.mesh = null; }
            if (far.mesh != null) { Destroy(far.mesh); far.mesh = null; }
            MarkAll();
        }

        // ------------------------------------------------------------------ change tracking
        void OnHeightmapChanged(Terrain t, RectInt r, bool synched) =>
            MarkTexels(t, r, t.terrainData.heightmapResolution - 1);

        void OnTextureChanged(Terrain t, string name, RectInt r, bool synched) =>
            MarkTexels(t, r, t.terrainData.alphamapResolution);

        void MarkTexels(Terrain t, RectInt r, int res)
        {
            if (t == null || res <= 0) return;
            Vector3 size = t.terrainData.size, o = t.GetPosition();
            float sx = size.x / res, sz = size.z / res;
            MarkArea(Rect.MinMaxRect(o.x + (r.xMin - 1) * sx, o.z + (r.yMin - 1) * sz,
                                     o.x + (r.xMax + 1) * sx, o.z + (r.yMax + 1) * sz));
        }

        void MarkArea(Rect a)
        {
            MarkArea(near, a);
            MarkArea(far, a);
        }

        static void MarkArea(Layer L, Rect a)
        {
            if (L.tileSize <= 0f) return;
            int x0 = Mathf.FloorToInt(a.xMin / L.tileSize), x1 = Mathf.FloorToInt(a.xMax / L.tileSize);
            int z0 = Mathf.FloorToInt(a.yMin / L.tileSize), z1 = Mathf.FloorToInt(a.yMax / L.tileSize);
            for (int z = z0; z <= z1; z++)
                for (int x = x0; x <= x1; x++)
                    if (L.tiles.TryGetValue(new Vector2Int(x, z), out var tile)) tile.dirty = true;
        }

        void MarkAll()
        {
            foreach (var t in near.tiles.Values) t.dirty = true;
            foreach (var t in far.tiles.Values) t.dirty = true;
        }

        void DetectGlobalChanges()
        {
            // terrains appearing/disappearing (world extended or rebuilt)
            int sig = 17;
            foreach (var t in Terrain.activeTerrains)
                if (t != null) sig = sig * 31 + t.GetHashCode();
            if (sig != terrainSignature) { terrainSignature = sig; MarkAll(); }

            int cs = VegetationClearings.Signature();
            if (cs != clearingSignature) { clearingSignature = cs; MarkAll(); }

            if (!Mathf.Approximately(tileSize, builtTileSize)) { builtTileSize = tileSize = Mathf.Max(4f, tileSize); Release(near); }
            if (!Mathf.Approximately(farTileSize, builtFarTileSize)) { builtFarTileSize = farTileSize = Mathf.Max(16f, farTileSize); Release(far); }

            string ss = $"{density}|{farLayerDensity}|{minLayerWeight}|{maxSlope}|{patchSize}|{patchiness}|{heightRange}|{widthRange}|{string.Join(",", grassLayers ?? new int[0])}";
            if (ss != settingsSignature) { settingsSignature = ss; MarkAll(); }
        }

        // ------------------------------------------------------------------ per frame
        void LateUpdate()
        {
            var cam = targetCamera != null ? targetCamera : Camera.main;
            if (cam == null || Terrain.activeTerrains.Length == 0) return;
            if (!EnsureResources()) return;

            DetectGlobalChanges();

            Vector3 cp = cam.transform.position;
            ConfigureLayers();
            UpdateInteraction();
            GeometryUtility.CalculateFrustumPlanes(cam, frustum);

            int budget = tilesBuiltPerFrame;
            budget -= UpdateLayer(near, cp, budget);
            if (farGrass) UpdateLayer(far, cp, Mathf.Max(1, budget));
            else if (far.tiles.Count > 0) Release(far);
        }

        /// Near layer: full detail up to drawDistance, fading out over its last 30%.
        /// Far layer: fades in across that same band, so the hand-off has no visible line, then thins out to farDrawDistance.
        void ConfigureLayers()
        {
            float d = Mathf.Max(10f, drawDistance);
            near.tileSize = tileSize; near.density = density; near.range = d;
            near.fadeOutStart = d * 0.7f; near.fadeInStart = near.fadeInEnd = 0f;
            near.lodStart = d * 0.2f; near.endDensity = farDensity; near.widen = farWidthBoost;
            near.shadows = castShadows;

            float fr = Mathf.Max(farDrawDistance, d + farTileSize);
            far.tileSize = farTileSize; far.density = farLayerDensity; far.range = fr;
            far.fadeInStart = d * 0.6f; far.fadeInEnd = d;
            far.fadeOutStart = Mathf.Lerp(d, fr, 0.85f);
            far.lodStart = d; far.endDensity = farEndDensity; far.widen = farLayerWidthBoost;
            far.shadows = false;
        }

        /// Builds missing/dirty tiles (nearest first, within budget), frees far-away ones and draws the visible ones.
        /// Returns the number of tiles built.
        int UpdateLayer(Layer L, Vector3 cp, int budget)
        {
            float ts = L.tileSize, range = L.range;
            int r = Mathf.CeilToInt(range / ts);
            var ct = new Vector2Int(Mathf.FloorToInt(cp.x / ts), Mathf.FloorToInt(cp.z / ts));

            // drop tiles far behind the draw range
            scratchKeys.Clear();
            foreach (var kv in L.tiles)
                if (TileDistance(kv.Key, ts, cp) > range + ts * 2f) scratchKeys.Add(kv.Key);
            foreach (var k in scratchKeys) { L.tiles[k].Release(); L.tiles.Remove(k); }

            // queue missing / dirty tiles that can show up, nearest first
            buildQueue.Clear();
            for (int z = ct.y - r; z <= ct.y + r; z++)
                for (int x = ct.x - r; x <= ct.x + r; x++)
                {
                    var key = new Vector2Int(x, z);
                    if (!InBand(L, key, cp)) continue;
                    if (!L.tiles.TryGetValue(key, out var t) || t.dirty) buildQueue.Add(key);
                }
            buildQueue.Sort((a, b) => TileDistance(a, ts, cp).CompareTo(TileDistance(b, ts, cp)));
            int built = 0;
            for (int i = 0; i < buildQueue.Count && built < budget; i++, built++) BuildTile(L, buildQueue[i]);

            // draw
            if (L.mesh == null) return built;
            var fade = new Vector4(L.fadeOutStart, range, L.widen, 0f);
            var fadeIn = new Vector4(L.fadeInStart, L.fadeInEnd, 0f, 0f);
            var shadows = L.shadows ? ShadowCastingMode.On : ShadowCastingMode.Off;
            float lodSpan = Mathf.Max(1f, range - L.lodStart);

            foreach (var kv in L.tiles)
            {
                var t = kv.Value;
                if (t.count == 0 || t.instances == null) continue;
                if (!InBand(L, kv.Key, cp) || !GeometryUtility.TestPlanesAABB(frustum, t.bounds)) continue;

                // instances are shuffled, so drawing a prefix thins the tile evenly
                float d = TileDistance(kv.Key, ts, cp);
                float lod = Mathf.Lerp(1f, L.endDensity, Mathf.Clamp01((d - L.lodStart) / lodSpan));
                int n = Mathf.Clamp(Mathf.CeilToInt(t.count * lod), 1, t.count);
                if (n != t.drawn)
                {
                    argsData[0] = L.mesh.GetIndexCount(0);
                    argsData[1] = (uint)n;
                    argsData[2] = L.mesh.GetIndexStart(0);
                    argsData[3] = L.mesh.GetBaseVertex(0);
                    argsData[4] = 0;
                    t.args.SetData(argsData);
                    t.drawn = n;
                }
                t.mpb.SetVector(FadeId, fade);
                t.mpb.SetVector(FadeInId, fadeIn);
                Graphics.DrawMeshInstancedIndirect(L.mesh, 0, runtimeMaterial, t.bounds, t.args, 0, t.mpb,
                    shadows, receiveShadows, gameObject.layer);
            }
            return built;
        }

        /// Tile overlaps the layer's distance band (closest point inside range, farthest point past the fade-in start).
        static bool InBand(Layer L, Vector2Int k, Vector3 cp)
        {
            if (TileDistance(k, L.tileSize, cp) > L.range) return false;
            if (L.fadeInStart <= 0f) return true;
            float x0 = k.x * L.tileSize, z0 = k.y * L.tileSize;
            float dx = Mathf.Max(Mathf.Abs(cp.x - x0), Mathf.Abs(cp.x - (x0 + L.tileSize)));
            float dz = Mathf.Max(Mathf.Abs(cp.z - z0), Mathf.Abs(cp.z - (z0 + L.tileSize)));
            return dx * dx + dz * dz > L.fadeInStart * L.fadeInStart;
        }

        // ------------------------------------------------------------------ interaction
        void UpdateInteraction()
        {
            float now = Time.time;
            int n = 0;
            trail.RemoveAll(t => now - t.time > recoverTime);
            if (trail.Count > 64) trail.RemoveRange(0, trail.Count - 64);

            void Live(EntityId id, Vector3 p, float r, bool leaveTrail)
            {
                if (n < MaxPush) { pushPos[n] = new Vector4(p.x, p.y, p.z, r); pushWeight[n] = new Vector4(1f, 0, 0, 0); n++; }
                if (!leaveTrail) return;
                if (!lastPrint.TryGetValue(id, out var lp) || (lp - p).sqrMagnitude > trailSpacing * trailSpacing)
                {
                    lastPrint[id] = p;
                    trail.Add(new Print { pos = p, radius = r * 0.8f, time = now });
                }
            }

            if (playerInteraction && WalkerFeet.HasValue)
                Live(default, WalkerFeet.Value, playerRadius, true);
            foreach (var gi in GrassInteractor.All)
                if (gi != null) Live(gi.GetEntityId(), gi.Point, gi.radius, gi.leaveTrail);

            // newest footprints first; they fade out (grass springs back) over recoverTime
            for (int i = trail.Count - 1; i >= 0 && n < MaxPush; i--)
            {
                var t = trail[i];
                float k = 1f - (now - t.time) / Mathf.Max(0.01f, recoverTime);
                pushPos[n] = new Vector4(t.pos.x, t.pos.y, t.pos.z, t.radius);
                pushWeight[n] = new Vector4(k * k * 0.8f, 0, 0, 0);
                n++;
            }

            Shader.SetGlobalVectorArray(PushPosId, pushPos);
            Shader.SetGlobalVectorArray(PushWeightId, pushWeight);
            Shader.SetGlobalFloat(PushCountId, n);
            Shader.SetGlobalFloat(PushStrengthId, pushStrength);
        }

        static float TileDistance(Vector2Int k, float tileSize, Vector3 cp)
        {
            // distance from camera (XZ) to the closest point of the tile
            float x0 = k.x * tileSize, z0 = k.y * tileSize;
            float dx = Mathf.Max(x0 - cp.x, 0f, cp.x - (x0 + tileSize));
            float dz = Mathf.Max(z0 - cp.z, 0f, cp.z - (z0 + tileSize));
            return Mathf.Sqrt(dx * dx + dz * dz);
        }

        bool EnsureResources()
        {
            if (runtimeMaterial == null || (material != null && runtimeMaterial.shader != material.shader))
            {
                if (runtimeMaterial != null) Destroy(runtimeMaterial);
                if (material != null) runtimeMaterial = new Material(material);
                else
                {
                    var shader = Resources.Load<Shader>("ProceduralGrass");
                    if (shader == null || !shader.isSupported)
                    {
                        Debug.LogError("ProceduralGrass: shader 'Resources/ProceduralGrass' missing or unsupported.");
                        enabled = false;
                        return false;
                    }
                    runtimeMaterial = new Material(shader);
                }
            }
            // wind is driven from here so it can be tuned at runtime (Nature page)
            runtimeMaterial.SetFloat(WindStrengthId, windStrength);
            runtimeMaterial.SetFloat(WindSpeedId, windSpeed);
            runtimeMaterial.SetFloat(WindScaleId, windScale);
            runtimeMaterial.SetFloat(FlutterId, flutter);
            float a = windAngle * Mathf.Deg2Rad;
            runtimeMaterial.SetVector(WindDirId, new Vector4(Mathf.Cos(a), 0f, Mathf.Sin(a), 0f));

            if (near.mesh == null) { near.mesh = BuildClusterMesh(bladesPerCluster, segments, 1234); MarkAll(); }
            if (far.mesh == null) { far.mesh = BuildClusterMesh(3, 1, 4321); MarkAll(); }   // 1 triangle per blade
            return true;
        }

        void ReleaseAll()
        {
            Release(near);
            Release(far);
        }

        static void Release(Layer L)
        {
            foreach (var t in L.tiles.Values) t.Release();
            L.tiles.Clear();
        }

        // ------------------------------------------------------------------ tile generation
        void BuildTile(Layer L, Vector2Int key)
        {
            float tileSize = L.tileSize;
            if (!L.tiles.TryGetValue(key, out var tile)) L.tiles[key] = tile = new Tile { mpb = new MaterialPropertyBlock() };
            tile.dirty = false;

            scratch.Clear();
            float x0 = key.x * tileSize, z0 = key.y * tileSize;
            var rect = new Rect(x0, z0, tileSize, tileSize);
            var rng = new System.Random(unchecked(key.x * 73856093 ^ key.y * 19349663 ^ 0x5bd1e995 ^ L.salt));

            foreach (var terrain in Terrain.activeTerrains)
            {
                if (terrain == null || terrain.terrainData == null) continue;
                var td = terrain.terrainData;
                Vector3 to = terrain.GetPosition(), size = td.size;
                var tr = new Rect(to.x, to.z, size.x, size.z);
                if (!tr.Overlaps(rect)) continue;
                var part = Rect.MinMaxRect(Mathf.Max(rect.xMin, tr.xMin), Mathf.Max(rect.yMin, tr.yMin),
                                           Mathf.Min(rect.xMax, tr.xMax), Mathf.Min(rect.yMax, tr.yMax));
                if (part.width <= 0f || part.height <= 0f) continue;
                Generate(terrain, td, to, size, part, rng, L.density);
            }

            // Fisher-Yates shuffle so any prefix is an even sample (distance LOD draws a prefix)
            for (int i = scratch.Count - 1; i > 0; i--)
            {
                int j = rng.Next(i + 1);
                (scratch[i], scratch[j]) = (scratch[j], scratch[i]);
            }

            tile.Release();
            tile.count = scratch.Count;
            tile.drawn = -1;
            if (tile.count == 0) return;

            float minY = float.MaxValue, maxY = float.MinValue;
            foreach (var s in scratch) { minY = Mathf.Min(minY, s.posYaw.y); maxY = Mathf.Max(maxY, s.posYaw.y); }
            float pad = heightRange.y * 1.5f + 1f;
            tile.bounds = new Bounds(new Vector3(x0 + tileSize * 0.5f, (minY + maxY) * 0.5f, z0 + tileSize * 0.5f),
                                     new Vector3(tileSize + pad * 2f, maxY - minY + pad * 2f, tileSize + pad * 2f));

            tile.instances = new ComputeBuffer(tile.count, Stride);
            tile.instances.SetData(scratch);
            tile.args = new ComputeBuffer(1, argsData.Length * sizeof(uint), ComputeBufferType.IndirectArguments);
            tile.mpb.SetBuffer(InstancesId, tile.instances);
        }

        void Generate(Terrain terrain, TerrainData td, Vector3 to, Vector3 size, Rect part, System.Random rng, float density)
        {
            // alphamap sub-block covering this part of the tile
            int aRes = td.alphamapResolution, layers = td.alphamapLayers;
            float[,,] alpha = null;
            int ax0 = 0, az0 = 0, aw = 0, ah = 0;
            if (layers > 0 && grassLayers != null && grassLayers.Length > 0)
            {
                ax0 = Mathf.Clamp(Mathf.FloorToInt((part.xMin - to.x) / size.x * aRes), 0, aRes - 1);
                az0 = Mathf.Clamp(Mathf.FloorToInt((part.yMin - to.z) / size.z * aRes), 0, aRes - 1);
                int ax1 = Mathf.Clamp(Mathf.CeilToInt((part.xMax - to.x) / size.x * aRes), ax0 + 1, aRes);
                int az1 = Mathf.Clamp(Mathf.CeilToInt((part.yMax - to.z) / size.z * aRes), az0 + 1, aRes);
                aw = ax1 - ax0; ah = az1 - az0;
                alpha = td.GetAlphamaps(ax0, az0, aw, ah);
            }

            float minUp = Mathf.Cos(maxSlope * Mathf.Deg2Rad);
            float fadeUp = Mathf.Cos(Mathf.Max(0f, maxSlope - 8f) * Mathf.Deg2Rad);
            float inv = 1f / Mathf.Max(1f, patchSize);
            bool clearings = VegetationClearings.Any(part);

            // stratified jitter: one candidate per grid cell
            int total = Mathf.CeilToInt(density * part.width * part.height);
            int n = Mathf.Max(1, Mathf.CeilToInt(Mathf.Sqrt(total)));
            float cx = part.width / n, cz = part.height / n;

            for (int gz = 0; gz < n; gz++)
                for (int gx = 0; gx < n; gx++)
                {
                    // always consume the same RNG draws so edits don't reshuffle untouched grass
                    float jx = (float)rng.NextDouble(), jz = (float)rng.NextDouble();
                    float accept = (float)rng.NextDouble(), rand = (float)rng.NextDouble();
                    float yaw = (float)rng.NextDouble() * Mathf.PI * 2f;
                    float hr = (float)rng.NextDouble(), wr = (float)rng.NextDouble();

                    float wx = part.xMin + (gx + jx) * cx, wz = part.yMin + (gz + jz) * cz;
                    float nx = (wx - to.x) / size.x, nz = (wz - to.z) / size.z;

                    Vector3 normal = td.GetInterpolatedNormal(nx, nz);
                    if (normal.y < minUp) continue;

                    float w = 1f;
                    if (alpha != null)
                    {
                        int ix = Mathf.Clamp(Mathf.FloorToInt(nx * aRes) - ax0, 0, aw - 1);
                        int iz = Mathf.Clamp(Mathf.FloorToInt(nz * aRes) - az0, 0, ah - 1);
                        w = 0f;
                        foreach (int l in grassLayers)
                            if (l >= 0 && l < layers) w += alpha[iz, ix, l];
                    }
                    if (w < minLayerWeight * 0.5f) continue;

                    float patch = Mathf.PerlinNoise(wx * inv + 31.7f, wz * inv + 17.3f);
                    float cover = w * Mathf.Lerp(1f, Mathf.Clamp01(patch * 1.6f), patchiness);
                    cover *= Mathf.InverseLerp(minUp, fadeUp, normal.y) * 0.5f + 0.5f;   // thin out near max slope
                    float p = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(minLayerWeight * 0.6f, Mathf.Min(1f, minLayerWeight * 1.6f), cover));
                    // near roads the grass thins out and gets shorter across the dirt shoulder instead of stopping at a line
                    if (clearings) p *= 1f - VegetationClearings.ShoulderWeight(wx, wz);
                    if (p <= 0f || accept > p) continue;

                    float y = td.GetInterpolatedHeight(nx, nz) + to.y;
                    float height = Mathf.Lerp(heightRange.x, heightRange.y, hr) * Mathf.Lerp(0.55f, 1f, p);
                    float dry = Mathf.Clamp01(Mathf.PerlinNoise(wx * inv * 2.3f + 5f, wz * inv * 2.3f + 9f) * 1.3f - 0.35f
                                              + (1f - w) * 0.5f);

                    scratch.Add(new Inst
                    {
                        posYaw = new Vector4(wx, y, wz, yaw),
                        normalHeight = new Vector4(normal.x, normal.y, normal.z, height),
                        extra = new Vector4(Mathf.Lerp(widthRange.x, widthRange.y, wr), dry, rand, 0f),
                    });
                }
        }

        // ------------------------------------------------------------------ cluster mesh
        Mesh BuildClusterMesh(int bladesPerCluster, int segments, int seed)
        {
            var rng = new System.Random(seed);
            var verts = new List<Vector3>();
            var normals = new List<Vector3>();
            var uvs = new List<Vector2>();
            var colors = new List<Color>();
            var tris = new List<int>();

            for (int b = 0; b < bladesPerCluster; b++)
            {
                float ang = (float)rng.NextDouble() * Mathf.PI * 2f;
                float rad = b == 0 ? 0f : 0.05f + (float)rng.NextDouble() * 0.12f;
                var root = new Vector3(Mathf.Cos(ang) * rad, 0f, Mathf.Sin(ang) * rad);
                float face = (float)rng.NextDouble() * Mathf.PI * 2f;
                var right = new Vector3(Mathf.Cos(face), 0f, Mathf.Sin(face));
                var fwd = Vector3.Cross(right, Vector3.up);
                float lean = 0.1f + (float)rng.NextDouble() * 0.3f;
                float h = 0.75f + (float)rng.NextDouble() * 0.4f;
                float w = bladeWidth * (0.8f + (float)rng.NextDouble() * 0.4f);
                var col = new Color((float)rng.NextDouble(), 0f, 0f, 1f);
                int start = verts.Count;

                for (int s = 0; s <= segments; s++)
                {
                    float t = (float)s / segments;
                    var center = root + fwd * (lean * t * t) + Vector3.up * (t * h);
                    // normal of the curved blade, tilted toward the bend
                    var tangent = (fwd * (2f * lean * t) + Vector3.up * h).normalized;
                    var n = Vector3.Cross(right, tangent).normalized;
                    if (s == segments)
                    {
                        verts.Add(center); normals.Add(n); uvs.Add(new Vector2(0.5f, 1f)); colors.Add(col);
                    }
                    else
                    {
                        float hw = w * 0.5f * Mathf.Pow(1f - t, 0.7f);
                        verts.Add(center - right * hw); normals.Add(n); uvs.Add(new Vector2(0f, t)); colors.Add(col);
                        verts.Add(center + right * hw); normals.Add(n); uvs.Add(new Vector2(1f, t)); colors.Add(col);
                    }
                }

                for (int s = 0; s < segments; s++)
                {
                    int i0 = start + s * 2;
                    if (s == segments - 1)
                    {
                        tris.Add(i0); tris.Add(i0 + 2); tris.Add(i0 + 1);
                    }
                    else
                    {
                        tris.Add(i0); tris.Add(i0 + 2); tris.Add(i0 + 1);
                        tris.Add(i0 + 1); tris.Add(i0 + 2); tris.Add(i0 + 3);
                    }
                }
            }

            var m = new Mesh { name = "GrassCluster" };
            m.SetVertices(verts);
            m.SetNormals(normals);
            m.SetUVs(0, uvs);
            m.SetColors(colors);
            m.SetTriangles(tris, 0);
            m.bounds = new Bounds(Vector3.up * 0.5f, Vector3.one * 2f);
            return m;
        }
    }
}
