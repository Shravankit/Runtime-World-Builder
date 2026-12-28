using System.Collections.Generic;
using RuntimeWorldBuilder.Core.Service;
using RuntimeWorldBuilder.SO.Settings;
using UnityEngine;

namespace RuntimeWorldBuilder.Runtime.World
{
    /// Turns the terrain into an island: a natural shore slopes from every terrain edge down into a sea that reaches the
    /// horizon. The terrain itself is never changed; the shore and the sea are separate meshes outside it, rebuilt when
    /// the terrain edge changes (sculpting, extending, undo, loading). They have no colliders and are not registered as
    /// water, so roads, rivers and the mouse tools ignore them.
    /// In the editor it only exists while the World Editor window has a world open.
    [ExecuteAlways]
    public class SurroundingWater : MonoBehaviour
    {
        const float Step = 2f;                 // metres between shore samples along the edge
        const int MaxSamples = 6000;           // longer edges use wider steps
        const float FloorDepth = 15f;          // sea floor below the surface where the shore ends
        const float SeaReach = 9000f;          // far enough that fog hides the end

        // shore rows, 0 = terrain edge .. 1 = end of the shore
        static readonly float[] Rows = { 0f, 0.015f, 0.04f, 0.08f, 0.13f, 0.19f, 0.26f, 0.34f, 0.43f, 0.52f, 0.61f, 0.7f, 0.79f, 0.88f, 1f };

        Material shoreMat, seaMat;
        MeshFilter shore, sea;
        TerrainWorld builtWorld;
        int seenVersion = -1, builtHash;
        bool builtPainted;
        float changedAt, nextCheck;

        /// Creates the water in every scene that does not have its own.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Bootstrap()
        {
            if (FindAnyObjectByType<SurroundingWater>() != null) return;
            new GameObject("Surrounding Water").AddComponent<SurroundingWater>();
        }

        /// Loads the materials; without them (shaders stripped) the component switches itself off.
        void Awake()
        {
            var shader = Resources.Load<Shader>("Shore");
            var water = Resources.Load<Material>("Sea");
            if (shader == null || water == null)
            {
                Debug.LogWarning("[SurroundingWater] Resources/Shore.shader or Resources/Sea.mat is missing, no sea is drawn.");
                enabled = false;
                return;
            }
            shoreMat = new Material(shader);
            seaMat = water;
            shore = Child("Shore", shoreMat);
            sea = Child("Sea", seaMat);
        }

        /// Frees the runtime meshes and material.
        void OnDestroy()
        {
            if (shoreMat != null) WorldObject.Destroy(shoreMat);
            if (shore != null) WorldObject.Destroy(shore.sharedMesh);
            if (sea != null) WorldObject.Destroy(sea.sharedMesh);
        }

        /// One child object with its own renderer; no shadows (they would only cost time out there).
        MeshFilter Child(string childName, Material mat)
        {
            var go = new GameObject(childName);
            go.transform.SetParent(transform, false);
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = mat;
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            return go.AddComponent<MeshFilter>();
        }

        /// Watches the terrain and rebuilds shortly after it stopped changing, so sculpting never stutters.
        void Update()
        {
            if (Time.realtimeSinceStartup < nextCheck) return;
            nextCheck = Time.realtimeSinceStartup + 0.25f;
            if (!ServiceRegistry.TryResolve<TerrainWorld>(out var world) || !ServiceRegistry.TryResolve<TerrainSettings>(out var s)) return;

            if (world != builtWorld || world.Version != seenVersion)
            {
                if (world != builtWorld) builtHash = 0;
                builtWorld = world;
                seenVersion = world.Version;
                changedAt = Time.realtimeSinceStartup;
                return;
            }
            bool painted = world.PendingWorkCount == 0;
            if (changedAt >= 0f && Time.realtimeSinceStartup - changedAt >= 0.5f)
            {
                changedAt = -1f;
                Build(world, s, false);
                builtPainted = painted;
            }
            else if (changedAt < 0f && painted && !builtPainted)
            {
                builtPainted = true;
                Build(world, s, true);          // the terrain textures were painted after the first build: match them
            }
        }

        /// <summary>Brings shore and sea up to date at once (before an export).</summary>
        public void BuildNow(TerrainWorld world, TerrainSettings s)
        {
            if (enabled) Build(world, s, true);
        }

        // ------------------------------------------------------------------ meshes
        /// A point on the outline of the terrain and the direction that leads away from it.
        struct EdgePoint { public Vector2 Pos, Out; }

        /// Outline of the terrain, counted once round. Corners become a fan, so the shore turns them in an arc.
        static List<EdgePoint> Outline(Vector2 min, Vector2 max, float step)
        {
            const int Fan = 12;
            var pts = new List<EdgePoint>();
            var corner = new[] { min, new Vector2(max.x, min.y), max, new Vector2(min.x, max.y) };
            var outward = new[] { Vector2.down, Vector2.right, Vector2.up, Vector2.left };
            for (int side = 0; side < 4; side++)
            {
                Vector2 a = corner[side], b = corner[(side + 1) % 4];
                int n = Mathf.Max(1, Mathf.CeilToInt(Vector2.Distance(a, b) / step));
                for (int i = 0; i <= n; i++) pts.Add(new EdgePoint { Pos = Vector2.Lerp(a, b, i / (float)n), Out = outward[side] });
                for (int i = 1; i < Fan; i++)
                {
                    float ang = i * Mathf.PI * 0.5f / Fan;
                    pts.Add(new EdgePoint { Pos = b, Out = outward[side] * Mathf.Cos(ang) + outward[(side + 1) % 4] * Mathf.Sin(ang) });
                }
            }
            pts.Add(pts[0]);
            return pts;
        }

        /// Rebuilds shore and sea; skipped when the terrain edge is the same as last time (unless forced).
        void Build(TerrainWorld world, TerrainSettings s, bool force)
        {
            var min = new Vector2(world.Min.x, world.Min.y) * s.chunkSize;
            var max = new Vector2(world.Max.x + 1, world.Max.y + 1) * s.chunkSize;
            float around = 2f * (max.x - min.x + max.y - min.y);
            var edge = Outline(min, max, Mathf.Max(Step, around / MaxSamples));

            // terrain height along the outline (a hair inside it, where the terrain still answers)
            int n = edge.Count;
            var h = new float[n];
            float lowest = float.MaxValue;
            int hash = n;
            for (int i = 0; i < n; i++)
            {
                Vector2 p = Inside(edge[i].Pos, min, max);
                if (world.TrySampleHeight01(p.x, p.y, out float h01)) h[i] = h01 * s.maxHeight;
                lowest = Mathf.Min(lowest, h[i]);
                hash = System.HashCode.Combine(hash, h[i], p.x, p.y);
            }
            if (!force && hash == builtHash) return;
            builtHash = hash;

            float level = lowest - 1f;                 // the lowest edge becomes a beach, nothing is flooded
            BuildShore(world, s, edge, h, level, min, max);
            BuildSea(min, max, level);
        }

        /// Clamps a point to just inside the terrain.
        static Vector2 Inside(Vector2 p, Vector2 min, Vector2 max) =>
            new(Mathf.Clamp(p.x, min.x + 0.02f, max.x - 0.02f), Mathf.Clamp(p.y, min.y + 0.02f, max.y - 0.02f));

        /// The slope from the terrain edge down to the sea floor.
        void BuildShore(TerrainWorld world, TerrainSettings s, List<EdgePoint> edge, float[] h, float level, Vector2 min, Vector2 max)
        {
            int n = edge.Count, rows = Rows.Length + 2;     // + a hidden lip under the terrain edge, + the deep sea floor
            var smooth = Blur(h, Mathf.RoundToInt(50f / Step));
            var colors = EdgeColors(world, s, edge, min, max);
            var v = new Vector3[n * rows];
            var col = new Color[n * rows];
            float ox = s.seed % 1000 + 500f;                // Perlin noise repeats mirrored below zero

            for (int i = 0; i < n; i++)
            {
                Vector2 pos = edge[i].Pos, dir = edge[i].Out;
                float height = smooth[i] - level, width = height * 1.8f + 60f;
                for (int r = 0; r < rows; r++)
                {
                    int k = r * n + i;
                    if (r == 0)
                    {
                        // tucked under the terrain, so a coarser distant terrain mesh never shows a gap
                        v[k] = new Vector3(pos.x - dir.x * 3f, h[i] - 3f, pos.y - dir.y * 3f);
                        col[k] = colors[i];
                        continue;
                    }
                    bool deep = r == rows - 1;
                    float t = deep ? 1f : Rows[r - 1];
                    Vector2 p = pos + dir * (deep ? width + 500f : width * t);
                    float y;
                    if (deep) y = level - 60f;
                    else
                    {
                        // starts exactly at the terrain, forgets its small bumps on the way out, flattens towards the water
                        float top = Mathf.Lerp(h[i], smooth[i], Mathf.SmoothStep(0f, 1f, t / 0.4f)), floor = level - FloorDepth;
                        y = floor + (top - floor) * Mathf.Pow(1f - t, 1.7f);
                        float bumps = Mathf.PerlinNoise(p.x * 0.012f + ox, p.y * 0.012f + ox) - 0.5f
                                    + (Mathf.PerlinNoise(p.x * 0.045f + ox, p.y * 0.045f + ox) - 0.5f) * 0.4f;
                        y += bumps * (6f + height * 0.3f) * Mathf.Sin(Mathf.PI * Mathf.Pow(t, 0.7f));
                    }
                    v[k] = new Vector3(p.x, y, p.y);
                    var c = colors[i]; c.a = Mathf.Clamp01(1f - t / 0.3f);      // how much the edge's own textures count
                    col[k] = c;
                }
            }
            var m = Grid("Shore", v, n, rows);
            m.colors = col;
            m.RecalculateNormals();
            WeldLoop(m, n, rows);
            Replace(shore, m);

            shoreMat.SetFloat("_SeaLevel", level);
            SetTextures(world);
        }

        /// The flat sea from the terrain outline to the horizon. Rows get longer with distance.
        void BuildSea(Vector2 min, Vector2 max, float level)
        {
            float[] reach = { 0f, 60f, 160f, 400f, 1000f, 2500f, SeaReach };
            var edge = Outline(min, max, 128f);
            int n = edge.Count;
            var v = new Vector3[n * reach.Length];
            for (int r = 0; r < reach.Length; r++)
                for (int i = 0; i < n; i++)
                {
                    Vector2 p = edge[i].Pos + edge[i].Out * reach[r];
                    v[r * n + i] = new Vector3(p.x, level, p.y);
                }
            Replace(sea, Grid("Sea", v, n, reach.Length));
        }

        /// Mesh from rows of n points each, facing up.
        static Mesh Grid(string meshName, Vector3[] v, int n, int rows)
        {
            var tri = new int[(n - 1) * (rows - 1) * 6];
            int t = 0;
            for (int r = 0; r < rows - 1; r++)
                for (int i = 0; i < n - 1; i++)
                {
                    int a = r * n + i, b = a + 1, c = a + n, d = c + 1;
                    tri[t++] = a; tri[t++] = b; tri[t++] = c;
                    tri[t++] = b; tri[t++] = d; tri[t++] = c;
                }
            var m = new Mesh { name = meshName, indexFormat = UnityEngine.Rendering.IndexFormat.UInt32 };
            m.vertices = v;
            m.triangles = tri;
            m.RecalculateBounds();
            return m;
        }

        /// The outline ends where it starts: give both copies the same normal so no crease shows there.
        static void WeldLoop(Mesh m, int n, int rows)
        {
            var nor = m.normals;
            for (int r = 0; r < rows; r++)
            {
                int a = r * n, b = a + n - 1;
                nor[a] = nor[b] = (nor[a] + nor[b]).normalized;
            }
            m.normals = nor;
        }

        /// Swaps the mesh and frees the old one.
        static void Replace(MeshFilter f, Mesh m)
        {
            if (f.sharedMesh != null) WorldObject.Destroy(f.sharedMesh);
            f.sharedMesh = m;
        }

        /// Moving average along the closed outline.
        static float[] Blur(float[] h, int radius)
        {
            int n = h.Length;
            radius = Mathf.Clamp(radius, 1, n / 3);
            var src = h;
            for (int pass = 0; pass < 2; pass++)
            {
                var o = new float[n];
                double sum = 0;
                for (int k = -radius; k <= radius; k++) sum += src[(k + n) % n];
                for (int i = 0; i < n; i++)
                {
                    o[i] = (float)(sum / (2 * radius + 1));
                    sum += src[(i + radius + 1) % n] - src[(i - radius + n) % n];
                }
                src = o;
            }
            return src;
        }

        // ------------------------------------------------------------------ look
        /// Weights of the terrain's first three layers along the outline, so the shore starts with the same ground.
        static Color[] EdgeColors(TerrainWorld world, TerrainSettings s, List<EdgePoint> edge, Vector2 min, Vector2 max)
        {
            var c = new Color[edge.Count];
            for (int i = 0; i < c.Length; i++)
            {
                c[i] = new Color(1f, 0f, 0f, 1f);
                Vector2 p = Inside(edge[i].Pos, min, max);
                var coord = s.WorldToChunk(new Vector3(p.x, 0f, p.y));
                if (!world.TryGetChunk(coord, out var d) || d.Terrain == null) continue;
                var td = d.Terrain.terrainData;
                if (td.alphamapLayers < 1) continue;
                Vector3 o = s.ChunkOrigin(coord);
                int res = td.alphamapResolution;
                var a = td.GetAlphamaps(Mathf.Clamp((int)((p.x - o.x) / s.chunkSize * res), 0, res - 1),
                    Mathf.Clamp((int)((p.y - o.z) / s.chunkSize * res), 0, res - 1), 1, 1);
                int layers = td.alphamapLayers;
                c[i] = new Color(a[0, 0, 0], layers > 1 ? a[0, 0, 1] : 0f, layers > 2 ? a[0, 0, 2] : 0f, 1f);
            }
            return c;
        }

        /// Uses the terrain's own layer textures.
        // shortcut: only the first three layers, in the order grass, soil, rock; extend Shore.shader when a biome uses more
        void SetTextures(TerrainWorld world)
        {
            foreach (var d in world.Chunks)
            {
                if (d.Terrain == null) continue;
                var layers = d.Terrain.terrainData.terrainLayers;
                for (int i = 0; i < 3; i++)
                {
                    var l = layers.Length == 0 ? null : layers[Mathf.Min(i, layers.Length - 1)];
                    if (l == null) continue;
                    shoreMat.SetTexture("_Layer" + i, l.diffuseTexture);
                    shoreMat.SetTextureScale("_Layer" + i, new Vector2(1f / Mathf.Max(0.1f, l.tileSize.x), 1f / Mathf.Max(0.1f, l.tileSize.y)));
                }
                return;
            }
        }
    }
}
