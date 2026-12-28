using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace RuntimeWorldBuilder.Runtime.World
{
    /// Cuts draw calls and fixes build-only rendering for the runtime-built world. Put ONE in the scene.
    ///
    /// Build fix: terrain chunks, water and gizmos are created from code, so the build never sees their
    /// shaders and strips them (pink terrain). Referencing the material / shaders here keeps them in the build.
    ///
    /// Draw calls:
    /// - Terrain: GPU instanced drawing (one draw per chunk instead of one per patch), coarser far LOD,
    ///   basemap at distance, capped grass / billboard / tree distances.
    /// - Roads / rivers / water: each feature is static-batched once it stops changing (re-done on rebuild).
    /// - Materials: GPU instancing on.
    [DisallowMultipleComponent]
    public class DrawCallOptimizer : MonoBehaviour
    {
        [Header("Build fix (keeps shaders in the player)")]
        [Tooltip("Material for every terrain chunk. Use one made from 'Universal Render Pipeline/Terrain/Lit'.")]
        public Material terrainMaterial;
        [Tooltip("Shaders that are only found with Shader.Find at runtime (water, Sprites/Default, URP/Lit).")]
        public Shader[] keepShaders;

        [Header("Terrain")]
        [Tooltip("GPU-instanced terrain. OFF by default: in Windows builds it renders the terrain almost black " +
                 "(per-pixel normals break), while looking fine in the Editor. Test with F8 before enabling.")]
        public bool terrainInstancing = false;
        [Tooltip("Higher = coarser distant terrain = fewer triangles. Unity default is 5.")]
        [Range(1f, 50f)] public float pixelError = 8f;
        [Tooltip("Beyond this distance terrain draws one baked base map instead of every layer.")]
        public float basemapDistance = 400f;
        [Tooltip("Max grass draw distance (0 = leave vegetation settings alone).")]
        public float maxDetailDistance = 120f;
        [Tooltip("Max distance before trees turn into billboards (0 = leave as is).")]
        public float maxTreeBillboardDistance = 80f;
        [Tooltip("Max distance trees are drawn at all (0 = leave as is).")]
        public float maxTreeDistance = 1500f;
        [Tooltip("Global LOD bias. Lower = models switch to cheaper LODs closer to the camera. " +
                 "Trees are LODGroup prefabs, so this (not billboard distance) decides their cost: " +
                 "2 drew 11M triangles, 0.7 draws ~0.3M. 0 = leave the Quality setting alone.")]
        [Range(0f, 2f)] public float lodBias = 0.7f;

        [Header("Features (roads / rivers / water)")]
        [Tooltip("Names of the parent objects that hold generated features.")]
        public string[] featureRootNames = { "RoadsAndWater" };
        [Tooltip("Seconds a feature must stay unchanged before it is batched.")]
        public float settleSeconds = 1f;

        [Header("Scan")]
        public float scanInterval = 0.5f;

        readonly HashSet<EntityId> tunedTerrains = new();
        readonly HashSet<EntityId> tunedMaterials = new();
        readonly Dictionary<EntityId, float> firstSeen = new();
        readonly HashSet<EntityId> batched = new();
        static readonly Dictionary<MeshFilter, Mesh> sources = new();     // batched filter -> the mesh it had before
        float nextScan;
        int lastTerrainCount = -1;

        [Header("Debug keys (F7 trees/grass, F8 terrain instancing)")]
        public bool debugKeys = true;

        /// <summary>Applies the LOD bias once; Quality settings would otherwise keep their (high) default.</summary>
        void Start()
        {
            if (lodBias > 0f) QualitySettings.lodBias = lodBias;
        }

        void Update()
        {
            if (debugKeys && Input.GetKeyDown(KeyCode.F7))
                foreach (var t in Terrain.activeTerrains) t.drawTreesAndFoliage = !t.drawTreesAndFoliage;
            if (debugKeys && Input.GetKeyDown(KeyCode.F8))
            {
                terrainInstancing = !terrainInstancing;
                foreach (var t in Terrain.activeTerrains) t.drawInstanced = terrainInstancing;
                Debug.Log("[DrawCallOptimizer] terrain instancing " + terrainInstancing);
            }

            if (Time.unscaledTime < nextScan) return;
            nextScan = Time.unscaledTime + scanInterval;
            ScanTerrains();
            ScanFeatures();
        }

        // ---------------- Terrain ----------------

        void ScanTerrains()
        {
            var terrains = Terrain.activeTerrains;
            bool changed = terrains.Length != lastTerrainCount;
            foreach (var t in terrains)
            {
                if (t == null) continue;
                // the vegetation populator may re-apply its own distances, so clamp every scan (cheap)
                if (maxDetailDistance > 0f && t.detailObjectDistance > maxDetailDistance) t.detailObjectDistance = maxDetailDistance;
                if (maxTreeBillboardDistance > 0f && t.treeBillboardDistance > maxTreeBillboardDistance) t.treeBillboardDistance = maxTreeBillboardDistance;
                if (maxTreeDistance > 0f && t.treeDistance > maxTreeDistance) t.treeDistance = maxTreeDistance;

                if (!tunedTerrains.Add(t.GetEntityId())) continue;
                changed = true;

                if (terrainMaterial != null) t.materialTemplate = terrainMaterial;   // always: URP's built-in default loses shader variants in builds
                if (t.materialTemplate != null) EnableInstancing(t.materialTemplate);
                t.drawInstanced = terrainInstancing;
                t.heightmapPixelError = pixelError;
                t.basemapDistance = basemapDistance;
                t.reflectionProbeUsage = ReflectionProbeUsage.Off;
                t.allowAutoConnect = true;               // neighbours stitch LOD seams
            }
            if (changed)
            {
                lastTerrainCount = terrains.Length;
                Terrain.SetConnectivityDirty();
            }
        }

        // ---------------- Features ----------------

        void ScanFeatures()
        {
            float now = Time.unscaledTime;
            foreach (var n in featureRootNames)
            {
                var parentGo = GameObject.Find(n);
                if (parentGo == null) continue;
                var parent = parentGo.transform;
                for (int i = 0; i < parent.childCount; i++)
                {
                    var f = parent.GetChild(i).gameObject;
                    if (!f.activeInHierarchy) continue;            // hidden by undo: leave it alone
                    EntityId id = f.GetEntityId();
                    if (batched.Contains(id)) continue;
                    if (!firstSeen.TryGetValue(id, out float seen)) { firstSeen[id] = now; continue; }
                    if (now - seen < settleSeconds) continue;
                    Batch(f);
                    batched.Add(id);
                    firstSeen.Remove(id);
                }
            }
            if (batched.Count > 512) batched.Clear();               // forget destroyed features
        }

        void Batch(GameObject root)
        {
            var renderers = root.GetComponentsInChildren<MeshRenderer>();
            if (renderers.Length == 0) return;
            foreach (var r in renderers)
            {
                foreach (var m in r.sharedMaterials) if (m != null) EnableInstancing(m);
                r.reflectionProbeUsage = ReflectionProbeUsage.Off;
                r.lightProbeUsage = LightProbeUsage.Off;
                if (r.gameObject.name.Contains("Water")) r.shadowCastingMode = ShadowCastingMode.Off;
            }
            // Merges same-material meshes into one draw. Mesh colliders keep their own meshes, so picking still works.
            if (renderers.Length <= 1) return;
            foreach (var gone in new List<MeshFilter>(sources.Keys)) if (gone == null) sources.Remove(gone);
            foreach (var mf in root.GetComponentsInChildren<MeshFilter>())
                if (mf.sharedMesh != null && mf.sharedMesh.isReadable) sources[mf] = mf.sharedMesh;
            StaticBatchingUtility.Combine(root);
        }

        /// The mesh of an object as it was built. Batching swaps it for a merged one that cannot be read or exported.
        public static Mesh SourceMesh(MeshFilter mf) =>
            mf.sharedMesh != null && !mf.sharedMesh.isReadable && sources.TryGetValue(mf, out var m) && m != null ? m : mf.sharedMesh;

        void EnableInstancing(Material m)
        {
            if (!tunedMaterials.Add(m.GetEntityId())) return;
            m.enableInstancing = true;
        }

        /// Re-apply everything right away (e.g. after loading a save).
        public void ForceRescan()
        {
            tunedTerrains.Clear();
            firstSeen.Clear();
            batched.Clear();
            lastTerrainCount = -1;
            nextScan = 0f;
        }
    }
}
