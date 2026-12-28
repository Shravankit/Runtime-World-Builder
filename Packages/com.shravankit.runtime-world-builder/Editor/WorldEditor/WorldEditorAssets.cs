using System;
using RuntimeWorldBuilder.Runtime.Features;
using RuntimeWorldBuilder.SO.Biomes;
using RuntimeWorldBuilder.SO.HeightMap;
using RuntimeWorldBuilder.SO.Settings;
using RuntimeWorldBuilder.SO.Vegetation;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace RuntimeWorldBuilder.EditorTools
{
    /// The assets the World Editor builds with: the project's own if it has any, else the defaults of this package. They can
    /// be changed in the window's World tab.
    [Serializable]
    public sealed class WorldEditorAssets
    {
        /// Where Unity shows this package, however it was installed.
        public const string Package = "Packages/com.shravankit.runtime-world-builder/";

        public TerrainSettings settings;
        public TerrainBiomeSettings biome;
        public VegetationSettings vegetation;
        public HeightmapLibrary heightmaps;
        public FeatureMaterials materials = new();

        public bool Complete => settings != null && biome != null;

        /// <summary>Fills whatever is still empty with the project's own assets.</summary>
        public void FindMissing()
        {
            if (settings == null) settings = First<TerrainSettings>();
            if (biome == null) biome = First<TerrainBiomeSettings>();
            if (vegetation == null) vegetation = First<VegetationSettings>();
            if (heightmaps == null) heightmaps = First<HeightmapLibrary>();
            if (materials.road == null) materials.road = Mat("Road/Road.mat");
            if (materials.water == null) materials.water = Mat("Water/M_River.mat");
            if (materials.lake == null) materials.lake = Mat("Water/M_Lake.mat");
        }

        static Material Mat(string path) => AssetDatabase.LoadAssetAtPath<Material>(Package + "Shaders/" + path);

        /// <summary>The first asset of a type, the project's own before the ones in packages, or null.</summary>
        static T First<T>() where T : Object
        {
            var paths = Array.ConvertAll(AssetDatabase.FindAssets("t:" + typeof(T).Name), AssetDatabase.GUIDToAssetPath);
            string path = Array.Find(paths, p => p.StartsWith("Assets/")) ?? Array.Find(paths, p => p.StartsWith(Package));
            return path == null ? null : AssetDatabase.LoadAssetAtPath<T>(path);
        }
    }
}
