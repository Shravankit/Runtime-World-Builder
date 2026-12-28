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
    ///   - roads, rivers and lakes rebuilt from their saved meshes; roads and rivers stay editable as paths
    ///     (files from before paths were stored: static meshes only);
    ///   - clearings so procedural grass stays off roads and water, and the saved grass look and wind.
    public static class WorldImportRuntime
    {
        public const string ImportedFeaturesName = "RoadsAndWater (imported)";
        static GameObject importedRoot;
        public static GameObject ImportedRoot => importedRoot;
        static bool hooked;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics() { importedRoot = null; hooked = false; }

        /// <summary>Builds the world. The caller then swaps it in and destroys its old one. If the file does not fit, this
        /// throws and the old world and settings are as before. mats: for rebuilding edited paths; null = paths stay static.</summary>
        public static TerrainWorld Build(WorldPackage p, TerrainSettings s, TerrainBiomeSettings biome,
            VegetationSettings veg, List<string> warnings, FeatureMaterials mats = null)
        {
            if (p.chunks.Count == 0) throw new InvalidOperationException("The world file has no terrain.");
            var first = p.chunks[0];
            if (p.chunks.Any(c => c.heightRes != first.heightRes || c.size != first.size))
                throw new InvalidOperationException("Chunks in the world file have different sizes.");

            // the grid must match the file exactly
            var (oldSize, oldHeight, oldRes) = (s.chunkSize, s.maxHeight, s.heightmapResolution);
            s.chunkSize = first.size.x;
            s.maxHeight = first.size.y;
            s.heightmapResolution = first.heightRes;

            var heights = new Dictionary<Vector2Int, float[,]>();
            foreach (var c in p.chunks) heights[c.coord] = WorldPackageBuilder.Heights(c);
            var min = new Vector2Int(p.chunks.Min(c => c.coord.x), p.chunks.Min(c => c.coord.y));
            var max = new Vector2Int(p.chunks.Max(c => c.coord.x), p.chunks.Max(c => c.coord.y));

            var res = new WorldPackageBuilder.Result();
            TerrainWorld world = null;
            try
            {
                world = new TerrainWorld(s, biome, min, max, heights, new List<Stamp.HeightmapStamp>(), veg);
                world.CancelPendingWork();
                PaintAndPlant(p, world, res);
            }
            catch
            {
                world?.DestroyAll();
                (s.chunkSize, s.maxHeight, s.heightmapResolution) = (oldSize, oldHeight, oldRes);
                throw;
            }

            // the terrain is complete: now the old roads and water may go (also those of an earlier import)
            HookClear();
            FeatureEvents.RequestClear();
            if (p.meshes.Count > 0 || p.clearings.Count > 0 || p.paths.Count > 0)
            {
                importedRoot = new GameObject(ImportedFeaturesName);
                WorldPackageBuilder.BuildMeshes(p, importedRoot.transform, Resolve, res, false);
                AddClearings(p, importedRoot.transform, mats != null ? RestorePaths(p, importedRoot.transform, mats) : null);
                if (!Application.isPlaying)             // components only switch themselves on in Play mode
                    foreach (var c in importedRoot.GetComponentsInChildren<ClearingLine>())
                        VegetationClearings.Add(c.gameObject, c.line, c.treeRadius, c.grassRadius);
            }
            foreach (var l in p.lakes)
                WaterRegistry.Add(new LakeData { Center = l.center, Radius = l.radius, Level = l.level, Depth = l.depth, Seed = l.seed });

            ApplyGrass(p.grass);
            ProceduralGrass.InvalidateAll();
            warnings?.AddRange(res.warnings.Distinct());
            return world;
        }

        /// <summary>Writes the exact paint, trees and detail grass of the file over the terrain.</summary>
        static void PaintAndPlant(WorldPackage p, TerrainWorld world, WorldPackageBuilder.Result res)
        {
            var sh = WorldPackageBuilder.BuildShared(p, Resolve, res);
            foreach (var c in p.chunks)
            {
                if (!world.TryGetChunk(c.coord, out var d) || d.Terrain == null) continue;
                WorldPackageBuilder.ApplyChunk(d.Terrain.terrainData, c, sh);
                WorldPackageBuilder.ApplyTerrainSettings(d.Terrain, c, sh);
            }
        }

        /// <summary>Makes the imported roads and rivers editable again. Returns the object of each path. A road without a
        /// bridge is only paint on the terrain, so it has no meshes in the file and gets an empty object.</summary>
        static GameObject[] RestorePaths(WorldPackage p, Transform parent, FeatureMaterials mats)
        {
            var roots = new GameObject[p.paths.Count];
            for (int i = 0; i < roots.Length; i++)
            {
                var d = p.paths[i];
                var t = parent.Find(d.group);
                if (t == null)
                {
                    t = new GameObject(d.group).transform;
                    t.SetParent(parent, false);
                }
                roots[i] = t.gameObject;

                var delta = new HeightDelta();
                foreach (var c in d.delta)
                    for (int k = 0; k < c.cell.Length; k++) delta.Add(c.coord, c.cell[k] & 0xFFFF, c.cell[k] >> 16, c.before[k], c.after[k]);
                var f = new PathFeature
                {
                    Kind = d.river ? FeatureKind.River : FeatureKind.Road, Name = d.river ? "River" : "Road",
                    Control = new List<Vector2>(d.control), Road = d.river ? null : JsonUtility.FromJson<RoadStyle>(d.style),
                    Width = d.width, Depth = d.depth, Seed = d.seed, Mats = mats, Root = t.gameObject, Delta = delta,
                };
                if (d.river)
                {
                    f.River = new RiverData { HalfWidth = d.width * 0.5f, Fit = d.fit };
                    f.River.Points.AddRange(d.water);
                    WaterRegistry.Add(f.River);
                }
                FeatureRegistry.Add(f);
            }
            return roots;
        }

        /// <summary>Self-check: a painted road (no meshes) must come back from a file as an editable road with its points,
        /// style and terrain changes.</summary>
        public static void SelfCheck()
        {
            var p = new WorldPackage { name = "check" };
            p.paths.Add(new WorldPackage.PathData
            {
                group = "Road_1", control = new[] { new Vector2(1f, 2f), new Vector2(30f, 40f) },
                style = JsonUtility.ToJson(new RoadStyle { width = 7.5f }),
                delta = { new WorldPackage.DeltaData { coord = new Vector2Int(-1, 2), cell = new[] { 5 * 65536 + 300 }, before = new[] { 0.25f }, after = new[] { 0.5f } } },
            });
            p.lakes.Add(new WorldPackage.LakeData { center = new Vector2(8f, 9f), radius = 45f, level = 12f, depth = 8f, seed = 3f });

            string file = System.IO.Path.GetTempFileName();
            var parent = new GameObject("SelfCheck");
            PathFeature f = null;
            try
            {
                p.Save(file);
                var q = WorldPackage.Load(file);
                var roots = RestorePaths(q, parent.transform, null);
                f = FeatureRegistry.All.FirstOrDefault(x => x.Root == roots[0]);
                Debug.Assert(f != null && f.Kind == FeatureKind.Road, "[SelfCheck] The painted road was not restored.");
                Debug.Assert(f != null && f.Control[1] == new Vector2(30f, 40f) && f.Road.width == 7.5f, "[SelfCheck] Road points or style changed.");
                var cell = f.Delta.Chunks.First().Value[0];
                Debug.Assert(cell.X == 300 && cell.Z == 5 && cell.Before == 0.25f && cell.After == 0.5f, "[SelfCheck] Terrain changes of the road changed.");
                Debug.Assert(q.lakes.Count == 1 && q.lakes[0].radius == 45f, "[SelfCheck] The lake was not restored.");
                Debug.Log("[SelfCheck] World file check finished.");
            }
            finally
            {
                if (f != null) FeatureRegistry.Remove(f);
                WorldObject.Destroy(parent);
                System.IO.File.Delete(file);
            }
        }

        /// <summary>Keeps vegetation off roads and water. A clearing of an editable path (paths[i] is its object) belongs to
        /// that object, so it moves and disappears with it; the others become ClearingLine components.</summary>
        public static void AddClearings(WorldPackage p, Transform parent, GameObject[] paths = null)
        {
            if (p.clearings.Count == 0) return;
            var root = new GameObject("Clearings").transform;
            root.SetParent(parent, false);
            for (int i = 0; i < p.clearings.Count; i++)
            {
                var c = p.clearings[i];
                if (paths != null && c.path >= 0 && paths[c.path] != null)
                {
                    VegetationClearings.Add(paths[c.path], c.line, c.treeRadius, c.grassRadius);
                    continue;
                }
                var go = new GameObject($"Clearing_{i}");
                go.SetActive(false);                                  // fill data before OnEnable registers it
                go.transform.SetParent(root, false);
                var cl = go.AddComponent<ClearingLine>();
                cl.line = c.line;
                cl.treeRadius = c.treeRadius;
                cl.grassRadius = c.grassRadius;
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

        /// <summary>Removes the roads and water of the last import.</summary>
        public static void ClearImported()
        {
            if (importedRoot != null) WorldObject.Destroy(importedRoot);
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
