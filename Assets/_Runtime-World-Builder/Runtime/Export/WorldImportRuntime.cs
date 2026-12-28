using System;
using System.Collections.Generic;
using System.Linq;
using RuntimeWorldBuilder.Data;
using RuntimeWorldBuilder.Runtime.Features;
using RuntimeWorldBuilder.Runtime.World;
using RuntimeWorldBuilder.SO.Biomes;
using RuntimeWorldBuilder.SO.Settings;
using RuntimeWorldBuilder.SO.Vegetation;
using UnityEngine;
using Object = UnityEngine.Object;

namespace RuntimeWorldBuilder.Runtime.Export
{
    /// Loads a .rwbworld file into the running world builder:
    ///   - a new, editable TerrainWorld from the exact heights (sculpt / stamps / expand keep working);
    ///   - the exact splat maps, trees and detail grass written over it (procedural paint / planting is skipped);
    ///   - roads, rivers and lakes rebuilt from their saved meshes (static: they can't be re-edited as paths);
    ///   - clearings so procedural grass stays off roads and water, and the saved grass look and wind.
    public static class WorldImportRuntime
    {
        public const string ImportedFeaturesName = "RoadsAndWater (imported)";
        static GameObject importedRoot;
        static bool hooked;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics() { importedRoot = null; hooked = false; }

        /// Builds the world. The caller replaces its old world with the result (and destroys the old one first).
        public static TerrainWorld Build(WorldPackage p, TerrainSettings s, TerrainBiomeSettings biome,
            VegetationSettings veg, List<string> warnings)
        {
            if (p.chunks.Count == 0) throw new InvalidOperationException("The world file has no terrain.");
            var first = p.chunks[0];
            if (p.chunks.Any(c => c.heightRes != first.heightRes || c.size != first.size))
                throw new InvalidOperationException("Chunks in the world file have different sizes.");

            // the grid must match the file exactly
            s.chunkSize = first.size.x;
            s.maxHeight = first.size.y;
            s.heightmapResolution = first.heightRes;

            var heights = new Dictionary<Vector2Int, float[,]>();
            foreach (var c in p.chunks) heights[c.coord] = WorldPackageBuilder.Heights(c);
            var min = new Vector2Int(p.chunks.Min(c => c.coord.x), p.chunks.Min(c => c.coord.y));
            var max = new Vector2Int(p.chunks.Max(c => c.coord.x), p.chunks.Max(c => c.coord.y));

            var world = new TerrainWorld(s, biome, min, max, heights, new List<Stamp.HeightmapStamp>(), veg);
            world.CancelPendingWork();

            // exact paint / trees / grass
            var res = new WorldPackageBuilder.Result();
            var sh = WorldPackageBuilder.BuildShared(p, Resolve, res);
            foreach (var c in p.chunks)
            {
                if (!world.TryGetChunk(c.coord, out var d) || d.Terrain == null) continue;
                WorldPackageBuilder.ApplyChunk(d.Terrain.terrainData, c, sh);
                WorldPackageBuilder.ApplyTerrainSettings(d.Terrain, c, sh);
            }
            if (res.root != null) Object.Destroy(res.root);

            // roads / water + clearings
            ClearImported();
            HookClear();
            if (p.meshes.Count > 0 || p.clearings.Count > 0)
            {
                importedRoot = new GameObject(ImportedFeaturesName);
                WorldPackageBuilder.BuildMeshes(p, importedRoot.transform, Resolve, res, false);
                AddClearings(p, importedRoot.transform);
            }

            ApplyGrass(p.grass);
            ProceduralGrass.InvalidateAll();
            warnings?.AddRange(res.warnings.Distinct());
            return world;
        }

        public static void AddClearings(WorldPackage p, Transform parent)
        {
            if (p.clearings.Count == 0) return;
            var root = new GameObject("Clearings").transform;
            root.SetParent(parent, false);
            for (int i = 0; i < p.clearings.Count; i++)
            {
                var go = new GameObject($"Clearing_{i}");
                go.SetActive(false);                                  // fill data before OnEnable registers it
                go.transform.SetParent(root, false);
                var cl = go.AddComponent<ClearingLine>();
                cl.line = p.clearings[i].line;
                cl.treeRadius = p.clearings[i].treeRadius;
                cl.grassRadius = p.clearings[i].grassRadius;
                go.SetActive(true);
            }
        }

        public static void ApplyGrass(WorldPackage.GrassSettingsData g) => ApplyGrass(g, ProceduralGrass.Main);

        public static void ApplyGrass(WorldPackage.GrassSettingsData g, ProceduralGrass pg)
        {
            if (g == null || pg == null) return;
            pg.heightRange = g.heightRange; pg.widthRange = g.widthRange; pg.density = g.density;
            pg.windStrength = g.windStrength; pg.windSpeed = g.windSpeed; pg.windScale = g.windScale; pg.flutter = g.flutter;
            pg.windAngle = g.windAngle; pg.pushStrength = g.pushStrength; pg.playerRadius = g.playerRadius; pg.recoverTime = g.recoverTime;
        }

        static void ClearImported()
        {
            if (importedRoot != null) Object.Destroy(importedRoot);
            importedRoot = null;
        }

        static void HookClear()
        {
            if (hooked) return;
            hooked = true;
            FeatureEvents.ClearRequested += ClearImported;     // load / rebuild / next import removes them
        }

        // ------------------------------------------------------------------ asset lookup at runtime
        static readonly Dictionary<(string, Type), Object> cache = new();

        static Object Resolve(WorldPackage.AssetRef r, Type type)
        {
            if (r == null || r.IsEmpty) return null;
#if UNITY_EDITOR
            if (!string.IsNullOrEmpty(r.guid))
            {
                string path = UnityEditor.AssetDatabase.GUIDToAssetPath(r.guid);
                if (!string.IsNullOrEmpty(path))
                {
                    var a = UnityEditor.AssetDatabase.LoadAssetAtPath(path, type);
                    if (a != null) return a;
                }
            }
#endif
            if (string.IsNullOrEmpty(r.name)) return null;
            if (cache.TryGetValue((r.name, type), out var hit) && hit != null) return hit;

            // anything already loaded (assets referenced by the scene / settings), prefabs not scene copies
            foreach (var o in Resources.FindObjectsOfTypeAll(type))
            {
                if (o.name != r.name) continue;
                if (o is GameObject go && go.scene.IsValid()) continue;
                cache[(r.name, type)] = o;
                return o;
            }
            return null;
        }
    }
}
