using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using UnityEngine;

namespace RuntimeWorldBuilder.Data
{
    /// A complete, self-contained snapshot of a built world (.rwbworld file).
    ///
    /// Unlike the save slot (which stores only edits and re-generates the rest from the seed), this stores the final
    /// result: every chunk's heights, painted splat maps, trees, detail/grass layers, terrain layers, and every road /
    /// river / lake mesh. It needs none of the generator settings to rebuild, so it can be opened in any scene or
    /// project, at runtime or in the Editor (Tools > Runtime World Builder > Import World).
    ///
    /// Asset references (prefabs, materials, textures) are stored by name and, when exported from the Editor, by GUID.
    /// Terrain layer textures are also embedded as PNG so the ground looks the same even if the asset is missing.
    public sealed class WorldPackage
    {
        public const string Extension = "rwbworld";
        const string Magic = "RWBW";
        const int FormatVersion = 1;

        public string name = "World";
        public string createdUtc = "";
        public string unityVersion = "";
        public AssetRef terrainMaterial = new();
        public List<LayerData> layers = new();
        public List<TreeProtoData> treeProtos = new();
        public List<DetailProtoData> detailProtos = new();
        public List<ChunkData> chunks = new();
        public List<MeshObjectData> meshes = new();
        public List<ClearingData> clearings = new();       // keeps trees / GPU grass off roads and water
        public GrassSettingsData grass;                    // ProceduralGrass look (null = keep the scene's)
        public List<MaterialData> materials = new();       // materials that exist only at runtime (see MeshObjectData)
        public LookData look;                              // sky, light, fog and camera (null = older file)
        public List<PathData> paths = new();               // what keeps roads and rivers editable after an import
        public List<LakeData> lakes = new();               // so new roads still notice them

        // ------------------------------------------------------------------ data
        public sealed class AssetRef
        {
            public string name = "", guid = "";
            public bool IsEmpty => string.IsNullOrEmpty(name) && string.IsNullOrEmpty(guid);
        }

        public sealed class TextureData
        {
            public AssetRef asset = new();
            public byte[] png;                         // embedded copy (may be null)
            public bool isNormal;
        }

        public sealed class LayerData
        {
            public AssetRef asset = new();             // original TerrainLayer asset, if any
            public TextureData diffuse = new(), normal = new();
            public Vector2 tileSize, tileOffset;
            public float normalScale, metallic, smoothness;
            public Color specular;
        }

        public sealed class TreeProtoData { public AssetRef prefab = new(); public float bendFactor; }

        public sealed class DetailProtoData
        {
            public AssetRef prefab = new(), texture = new();
            public bool usePrototypeMesh, useInstancing;
            public int renderMode;
            public float minWidth, maxWidth, minHeight, maxHeight, noiseSpread;
            public Color healthyColor, dryColor;
        }

        public sealed class ChunkData
        {
            public string name;
            public Vector2Int coord;
            public Vector3 position, size;
            public int heightRes;
            public ushort[] heights;                   // heightRes * heightRes, row-major [z, x]
            public int alphaRes, alphaLayers;
            public int[] layerIndices;                 // chunk layer slot -> WorldPackage.layers index
            public byte[] alpha;                       // alphaRes * alphaRes * alphaLayers, [z, x, l]
            public List<TreeInstanceData> trees = new();
            public int detailRes, detailPerPatch;
            public int[] detailProtoIndices;           // chunk detail slot -> WorldPackage.detailProtos index
            public List<ushort[]> detailLayers = new(); // detailRes * detailRes each (density per cell)
            public int[] treeProtoIndices;             // chunk tree slot -> WorldPackage.treeProtos index
            public float basemapDistance, detailDistance, detailDensity, treeDistance, treeBillboardDistance;
            public float heightmapPixelError;
            public bool drawInstanced;
        }

        public struct TreeInstanceData
        {
            public Vector3 position;                   // normalised 0..1 within the chunk
            public float widthScale, heightScale, rotation;
            public Color32 color, lightmapColor;
            public int prototypeIndex;                 // chunk tree slot
        }

        public sealed class ClearingData
        {
            public Vector2[] line;
            public float treeRadius, grassRadius;
            public int path = -1;                      // index in WorldPackage.paths this belongs to, -1 = none
        }

        /// A road or river as it was drawn, plus the terrain samples it changed. Its meshes are in WorldPackage.meshes,
        /// below the group with the same name.
        public sealed class PathData
        {
            public string group = "", style = "";      // style: RoadStyle as JSON, roads only
            public bool river;
            public Vector2[] control;
            public float width, depth, seed;           // rivers only
            public Vector3[] water;                    // rivers only: surface points
            public float[] fit;
            public List<DeltaData> delta = new();
        }

        /// Samples of one chunk: cell = z * 65536 + x, with the height before and after.
        public sealed class DeltaData { public Vector2Int coord; public int[] cell; public float[] before, after; }

        public sealed class LakeData { public Vector2 center; public float radius, level, depth, seed; }

        public sealed class GrassSettingsData
        {
            public Vector2 heightRange, widthRange;
            public float density, windStrength, windSpeed, windScale, flutter, windAngle, pushStrength, playerRadius, recoverTime;
        }

        public sealed class SubMeshData { public int[] triangles; }

        /// A material made or changed while the app runs: the asset it is based on (if any) plus its values.
        public sealed class MaterialData
        {
            public AssetRef basis = new();
            public string name = "", shader = "";
            public List<(string name, float value)> floats = new();
            public List<(string name, Vector4 value)> vectors = new();                      // colours too
            public List<(string name, AssetRef texture, Vector4 scaleOffset)> textures = new();
            public List<string> keywords = new();
            public int renderQueue = -1;
        }

        /// What the demo scene needs besides the world itself.
        public sealed class LookData
        {
            public int sky = -1;                      // index in WorldPackage.materials
            public AssetRef skyAsset = new(), reflection = new();
            public Color ambientSky, ambientEquator, ambientGround, fogColor, sunColor;
            public float reflectionIntensity, fogDensity, fogStart, fogEnd, sunIntensity, fov, near, far;
            public bool fog;
            public int fogMode;
            public Vector3 cameraPosition;
            public Quaternion cameraRotation, sunRotation;
        }

        public sealed class MeshObjectData
        {
            public string path;                        // "RoadsAndWater/Road/Road_0"
            public Vector3 position, scale;
            public Quaternion rotation;
            public string meshName;
            public Vector3[] vertices, normals;
            public Vector4[] tangents;
            public Vector2[] uv, uv2;
            public Color32[] colors;
            public List<SubMeshData> subMeshes = new();
            public List<AssetRef> materials = new();
            public List<string> materialShaders = new();
            public int[] materialData;                // per material: index in WorldPackage.materials, -1 = the plain asset
            public bool collider, castShadows, receiveShadows;
            public int layer;
        }

        // ------------------------------------------------------------------ write
        public void Save(string path)
        {
            string tmp = path + ".tmp";
            using (var fs = File.Create(tmp))
            {
                fs.Write(Encoding.ASCII.GetBytes(Magic), 0, 4);
                fs.Write(BitConverter.GetBytes(FormatVersion), 0, 4);
                using var gz = new GZipStream(fs, System.IO.Compression.CompressionLevel.Optimal);
                using var w = new BinaryWriter(gz, Encoding.UTF8);
                Write(w);
            }
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }

        void Write(BinaryWriter w)
        {
            w.Write(name); w.Write(createdUtc); w.Write(unityVersion);
            W(w, terrainMaterial);

            w.Write(layers.Count);
            foreach (var l in layers)
            {
                W(w, l.asset); W(w, l.diffuse); W(w, l.normal);
                W(w, l.tileSize); W(w, l.tileOffset);
                w.Write(l.normalScale); w.Write(l.metallic); w.Write(l.smoothness); W(w, l.specular);
            }

            w.Write(treeProtos.Count);
            foreach (var t in treeProtos) { W(w, t.prefab); w.Write(t.bendFactor); }

            w.Write(detailProtos.Count);
            foreach (var d in detailProtos)
            {
                W(w, d.prefab); W(w, d.texture);
                w.Write(d.usePrototypeMesh); w.Write(d.useInstancing); w.Write(d.renderMode);
                w.Write(d.minWidth); w.Write(d.maxWidth); w.Write(d.minHeight); w.Write(d.maxHeight); w.Write(d.noiseSpread);
                W(w, d.healthyColor); W(w, d.dryColor);
            }

            w.Write(chunks.Count);
            foreach (var c in chunks)
            {
                w.Write(c.name); w.Write(c.coord.x); w.Write(c.coord.y);
                W(w, c.position); W(w, c.size);
                w.Write(c.heightRes); W(w, c.heights);
                w.Write(c.alphaRes); w.Write(c.alphaLayers); W(w, c.layerIndices); W(w, c.alpha);
                W(w, c.treeProtoIndices);
                w.Write(c.trees.Count);
                foreach (var t in c.trees)
                {
                    W(w, t.position); w.Write(t.widthScale); w.Write(t.heightScale); w.Write(t.rotation);
                    W(w, t.color); W(w, t.lightmapColor); w.Write(t.prototypeIndex);
                }
                w.Write(c.detailRes); w.Write(c.detailPerPatch); W(w, c.detailProtoIndices);
                w.Write(c.detailLayers.Count);
                foreach (var d in c.detailLayers) W(w, d);
                w.Write(c.basemapDistance); w.Write(c.detailDistance); w.Write(c.detailDensity);
                w.Write(c.treeDistance); w.Write(c.treeBillboardDistance); w.Write(c.heightmapPixelError);
                w.Write(c.drawInstanced);
            }

            w.Write(meshes.Count);
            foreach (var m in meshes)
            {
                w.Write(m.path); W(w, m.position); W(w, m.rotation); W(w, m.scale);
                w.Write(m.meshName);
                W(w, m.vertices); W(w, m.normals); W(w, m.tangents); W(w, m.uv); W(w, m.uv2); W(w, m.colors);
                w.Write(m.subMeshes.Count);
                foreach (var s in m.subMeshes) W(w, s.triangles);
                w.Write(m.materials.Count);
                for (int i = 0; i < m.materials.Count; i++) { W(w, m.materials[i]); w.Write(m.materialShaders[i] ?? ""); }
                w.Write(m.collider); w.Write(m.castShadows); w.Write(m.receiveShadows); w.Write(m.layer);
            }

            // ---- extras (added after the first release; older files simply end before this) ----
            w.Write(clearings.Count);
            foreach (var c in clearings) { W(w, c.line); w.Write(c.treeRadius); w.Write(c.grassRadius); }
            w.Write(grass != null);
            if (grass != null)
            {
                W(w, grass.heightRange); W(w, grass.widthRange);
                w.Write(grass.density); w.Write(grass.windStrength); w.Write(grass.windSpeed); w.Write(grass.windScale);
                w.Write(grass.flutter); w.Write(grass.windAngle); w.Write(grass.pushStrength); w.Write(grass.playerRadius);
                w.Write(grass.recoverTime);
            }

            // ---- demo scene extras (added later again) ----
            w.Write(materials.Count);
            foreach (var m in materials)
            {
                W(w, m.basis); w.Write(m.name); w.Write(m.shader); w.Write(m.renderQueue);
                w.Write(m.floats.Count); foreach (var (n, v) in m.floats) { w.Write(n); w.Write(v); }
                w.Write(m.vectors.Count); foreach (var (n, v) in m.vectors) { w.Write(n); W(w, (Color)v); }
                w.Write(m.textures.Count); foreach (var (n, t, st) in m.textures) { w.Write(n); W(w, t); W(w, (Color)st); }
                w.Write(m.keywords.Count); foreach (var k in m.keywords) w.Write(k);
            }
            foreach (var m in meshes) W(w, m.materialData);
            w.Write(look != null);
            if (look != null)
            {
                w.Write(look.sky); W(w, look.skyAsset); W(w, look.reflection);
                W(w, look.ambientSky); W(w, look.ambientEquator); W(w, look.ambientGround); W(w, look.fogColor); W(w, look.sunColor);
                w.Write(look.reflectionIntensity); w.Write(look.fogDensity); w.Write(look.fogStart); w.Write(look.fogEnd);
                w.Write(look.sunIntensity); w.Write(look.fov); w.Write(look.near); w.Write(look.far);
                w.Write(look.fog); w.Write(look.fogMode);
                W(w, look.cameraPosition); W(w, look.cameraRotation); W(w, look.sunRotation);
            }

            // ---- editable roads, rivers and lakes (added later again) ----
            w.Write(paths.Count);
            foreach (var p in paths)
            {
                w.Write(p.group); w.Write(p.style); w.Write(p.river); W(w, p.control);
                w.Write(p.width); w.Write(p.depth); w.Write(p.seed); W(w, p.water); W(w, p.fit);
                w.Write(p.delta.Count);
                foreach (var d in p.delta) { w.Write(d.coord.x); w.Write(d.coord.y); W(w, d.cell); W(w, d.before); W(w, d.after); }
            }
            foreach (var c in clearings) w.Write(c.path);
            w.Write(lakes.Count);
            foreach (var l in lakes) { W(w, l.center); w.Write(l.radius); w.Write(l.level); w.Write(l.depth); w.Write(l.seed); }
        }

        // ------------------------------------------------------------------ read
        public static WorldPackage Load(string path)
        {
            using var fs = File.OpenRead(path);
            var head = new byte[8];
            if (fs.Read(head, 0, 8) != 8 || Encoding.ASCII.GetString(head, 0, 4) != Magic)
                throw new InvalidDataException("Not a Runtime World Builder world file.");
            int ver = BitConverter.ToInt32(head, 4);
            if (ver != FormatVersion) throw new InvalidDataException($"Unsupported world file version {ver}.");

            using var gz = new GZipStream(fs, CompressionMode.Decompress);
            using var r = new BinaryReader(gz, Encoding.UTF8);
            var p = new WorldPackage { name = r.ReadString(), createdUtc = r.ReadString(), unityVersion = r.ReadString() };
            p.terrainMaterial = RRef(r);

            int n = r.ReadInt32();
            for (int i = 0; i < n; i++)
                p.layers.Add(new LayerData
                {
                    asset = RRef(r), diffuse = RTex(r), normal = RTex(r),
                    tileSize = RV2(r), tileOffset = RV2(r),
                    normalScale = r.ReadSingle(), metallic = r.ReadSingle(), smoothness = r.ReadSingle(), specular = RCol(r),
                });

            n = r.ReadInt32();
            for (int i = 0; i < n; i++) p.treeProtos.Add(new TreeProtoData { prefab = RRef(r), bendFactor = r.ReadSingle() });

            n = r.ReadInt32();
            for (int i = 0; i < n; i++)
                p.detailProtos.Add(new DetailProtoData
                {
                    prefab = RRef(r), texture = RRef(r),
                    usePrototypeMesh = r.ReadBoolean(), useInstancing = r.ReadBoolean(), renderMode = r.ReadInt32(),
                    minWidth = r.ReadSingle(), maxWidth = r.ReadSingle(), minHeight = r.ReadSingle(), maxHeight = r.ReadSingle(),
                    noiseSpread = r.ReadSingle(), healthyColor = RCol(r), dryColor = RCol(r),
                });

            n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                var c = new ChunkData { name = r.ReadString(), coord = new Vector2Int(r.ReadInt32(), r.ReadInt32()) };
                c.position = RV3(r); c.size = RV3(r);
                c.heightRes = r.ReadInt32(); c.heights = RU16(r);
                c.alphaRes = r.ReadInt32(); c.alphaLayers = r.ReadInt32(); c.layerIndices = RI32(r); c.alpha = RBytes(r);
                c.treeProtoIndices = RI32(r);
                int tn = r.ReadInt32();
                for (int t = 0; t < tn; t++)
                    c.trees.Add(new TreeInstanceData
                    {
                        position = RV3(r), widthScale = r.ReadSingle(), heightScale = r.ReadSingle(), rotation = r.ReadSingle(),
                        color = RC32(r), lightmapColor = RC32(r), prototypeIndex = r.ReadInt32(),
                    });
                c.detailRes = r.ReadInt32(); c.detailPerPatch = r.ReadInt32(); c.detailProtoIndices = RI32(r);
                int dn = r.ReadInt32();
                for (int d = 0; d < dn; d++) c.detailLayers.Add(RU16(r));
                c.basemapDistance = r.ReadSingle(); c.detailDistance = r.ReadSingle(); c.detailDensity = r.ReadSingle();
                c.treeDistance = r.ReadSingle(); c.treeBillboardDistance = r.ReadSingle(); c.heightmapPixelError = r.ReadSingle();
                c.drawInstanced = r.ReadBoolean();
                p.chunks.Add(c);
            }

            n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                var m = new MeshObjectData { path = r.ReadString(), position = RV3(r), rotation = RQ(r), scale = RV3(r) };
                m.meshName = r.ReadString();
                m.vertices = RV3A(r); m.normals = RV3A(r); m.tangents = RV4A(r); m.uv = RV2A(r); m.uv2 = RV2A(r); m.colors = RC32A(r);
                int sn = r.ReadInt32();
                for (int s = 0; s < sn; s++) m.subMeshes.Add(new SubMeshData { triangles = RI32(r) });
                int mn = r.ReadInt32();
                for (int k = 0; k < mn; k++) { m.materials.Add(RRef(r)); m.materialShaders.Add(r.ReadString()); }
                m.collider = r.ReadBoolean(); m.castShadows = r.ReadBoolean(); m.receiveShadows = r.ReadBoolean(); m.layer = r.ReadInt32();
                p.meshes.Add(m);
            }

            try
            {
                n = r.ReadInt32();
                for (int i = 0; i < n; i++)
                    p.clearings.Add(new ClearingData { line = RV2A(r), treeRadius = r.ReadSingle(), grassRadius = r.ReadSingle() });
                if (r.ReadBoolean())
                    p.grass = new GrassSettingsData
                    {
                        heightRange = RV2(r), widthRange = RV2(r),
                        density = r.ReadSingle(), windStrength = r.ReadSingle(), windSpeed = r.ReadSingle(), windScale = r.ReadSingle(),
                        flutter = r.ReadSingle(), windAngle = r.ReadSingle(), pushStrength = r.ReadSingle(), playerRadius = r.ReadSingle(),
                        recoverTime = r.ReadSingle(),
                    };

                n = r.ReadInt32();
                for (int i = 0; i < n; i++)
                {
                    var m = new MaterialData { basis = RRef(r), name = r.ReadString(), shader = r.ReadString(), renderQueue = r.ReadInt32() };
                    for (int k = r.ReadInt32(); k > 0; k--) m.floats.Add((r.ReadString(), r.ReadSingle()));
                    for (int k = r.ReadInt32(); k > 0; k--) m.vectors.Add((r.ReadString(), RCol(r)));
                    for (int k = r.ReadInt32(); k > 0; k--) m.textures.Add((r.ReadString(), RRef(r), RCol(r)));
                    for (int k = r.ReadInt32(); k > 0; k--) m.keywords.Add(r.ReadString());
                    p.materials.Add(m);
                }
                foreach (var m in p.meshes) m.materialData = RI32(r);
                if (r.ReadBoolean())
                    p.look = new LookData
                    {
                        sky = r.ReadInt32(), skyAsset = RRef(r), reflection = RRef(r),
                        ambientSky = RCol(r), ambientEquator = RCol(r), ambientGround = RCol(r), fogColor = RCol(r), sunColor = RCol(r),
                        reflectionIntensity = r.ReadSingle(), fogDensity = r.ReadSingle(), fogStart = r.ReadSingle(), fogEnd = r.ReadSingle(),
                        sunIntensity = r.ReadSingle(), fov = r.ReadSingle(), near = r.ReadSingle(), far = r.ReadSingle(),
                        fog = r.ReadBoolean(), fogMode = r.ReadInt32(),
                        cameraPosition = RV3(r), cameraRotation = RQ(r), sunRotation = RQ(r),
                    };

                n = r.ReadInt32();
                for (int i = 0; i < n; i++)
                {
                    var d = new PathData
                    {
                        group = r.ReadString(), style = r.ReadString(), river = r.ReadBoolean(), control = RV2A(r),
                        width = r.ReadSingle(), depth = r.ReadSingle(), seed = r.ReadSingle(), water = RV3A(r), fit = RF32(r),
                    };
                    for (int k = r.ReadInt32(); k > 0; k--)
                        d.delta.Add(new DeltaData { coord = new Vector2Int(r.ReadInt32(), r.ReadInt32()), cell = RI32(r), before = RF32(r), after = RF32(r) });
                    p.paths.Add(d);
                }
                foreach (var c in p.clearings) c.path = r.ReadInt32();
                n = r.ReadInt32();
                for (int i = 0; i < n; i++)
                    p.lakes.Add(new LakeData { center = RV2(r), radius = r.ReadSingle(), level = r.ReadSingle(), depth = r.ReadSingle(), seed = r.ReadSingle() });
            }
            catch (EndOfStreamException) { /* file from before clearings / grass / materials and look / paths were exported */ }
            return p;
        }

        // ------------------------------------------------------------------ helpers
        static void W(BinaryWriter w, AssetRef a) { w.Write(a?.name ?? ""); w.Write(a?.guid ?? ""); }
        static AssetRef RRef(BinaryReader r) => new() { name = r.ReadString(), guid = r.ReadString() };

        static void W(BinaryWriter w, TextureData t) { W(w, t.asset); W(w, t.png); w.Write(t.isNormal); }
        static TextureData RTex(BinaryReader r) => new() { asset = RRef(r), png = RBytes(r), isNormal = r.ReadBoolean() };

        static void W(BinaryWriter w, Vector2 v) { w.Write(v.x); w.Write(v.y); }
        static void W(BinaryWriter w, Vector3 v) { w.Write(v.x); w.Write(v.y); w.Write(v.z); }
        static void W(BinaryWriter w, Quaternion q) { w.Write(q.x); w.Write(q.y); w.Write(q.z); w.Write(q.w); }
        static void W(BinaryWriter w, Color c) { w.Write(c.r); w.Write(c.g); w.Write(c.b); w.Write(c.a); }
        static void W(BinaryWriter w, Color32 c) { w.Write(c.r); w.Write(c.g); w.Write(c.b); w.Write(c.a); }
        static Vector2 RV2(BinaryReader r) => new(r.ReadSingle(), r.ReadSingle());
        static Vector3 RV3(BinaryReader r) => new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        static Quaternion RQ(BinaryReader r) => new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        static Color RCol(BinaryReader r) => new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        static Color32 RC32(BinaryReader r) => new(r.ReadByte(), r.ReadByte(), r.ReadByte(), r.ReadByte());

        static void W(BinaryWriter w, byte[] a) { w.Write(a?.Length ?? -1); if (a != null) w.Write(a); }
        static byte[] RBytes(BinaryReader r) { int n = r.ReadInt32(); return n < 0 ? null : r.ReadBytes(n); }

        static void W(BinaryWriter w, int[] a) { w.Write(a?.Length ?? -1); if (a != null) foreach (var v in a) w.Write(v); }
        static int[] RI32(BinaryReader r) { int n = r.ReadInt32(); if (n < 0) return null; var a = new int[n]; for (int i = 0; i < n; i++) a[i] = r.ReadInt32(); return a; }

        static void W(BinaryWriter w, float[] a) { w.Write(a?.Length ?? -1); if (a != null) foreach (var v in a) w.Write(v); }
        static float[] RF32(BinaryReader r) { int n = r.ReadInt32(); if (n < 0) return null; var a = new float[n]; for (int i = 0; i < n; i++) a[i] = r.ReadSingle(); return a; }

        static void W(BinaryWriter w, ushort[] a) { w.Write(a?.Length ?? -1); if (a != null) { var b = new byte[a.Length * 2]; Buffer.BlockCopy(a, 0, b, 0, b.Length); w.Write(b); } }
        static ushort[] RU16(BinaryReader r) { int n = r.ReadInt32(); if (n < 0) return null; var b = r.ReadBytes(n * 2); var a = new ushort[n]; Buffer.BlockCopy(b, 0, a, 0, b.Length); return a; }

        static void W(BinaryWriter w, Vector2[] a) { w.Write(a?.Length ?? -1); if (a != null) foreach (var v in a) W(w, v); }
        static void W(BinaryWriter w, Vector3[] a) { w.Write(a?.Length ?? -1); if (a != null) foreach (var v in a) W(w, v); }
        static void W(BinaryWriter w, Vector4[] a) { w.Write(a?.Length ?? -1); if (a != null) foreach (var v in a) { w.Write(v.x); w.Write(v.y); w.Write(v.z); w.Write(v.w); } }
        static void W(BinaryWriter w, Color32[] a) { w.Write(a?.Length ?? -1); if (a != null) foreach (var v in a) W(w, v); }
        static Vector2[] RV2A(BinaryReader r) { int n = r.ReadInt32(); if (n < 0) return null; var a = new Vector2[n]; for (int i = 0; i < n; i++) a[i] = RV2(r); return a; }
        static Vector3[] RV3A(BinaryReader r) { int n = r.ReadInt32(); if (n < 0) return null; var a = new Vector3[n]; for (int i = 0; i < n; i++) a[i] = RV3(r); return a; }
        static Vector4[] RV4A(BinaryReader r) { int n = r.ReadInt32(); if (n < 0) return null; var a = new Vector4[n]; for (int i = 0; i < n; i++) a[i] = new Vector4(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle()); return a; }
        static Color32[] RC32A(BinaryReader r) { int n = r.ReadInt32(); if (n < 0) return null; var a = new Color32[n]; for (int i = 0; i < n; i++) a[i] = RC32(r); return a; }
    }
}
