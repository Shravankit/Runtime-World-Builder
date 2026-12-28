using System;
using System.Collections.Generic;
using UnityEngine;

namespace RuntimeWorldBuilder.Runtime.Features
{
    public sealed class LakeData
    {
        public Vector2 Center;               // world X,Z
        public float Radius, Level, Depth, Seed;

        /// Organic shoreline: radius varies smoothly with angle (seamless around the circle).
        public float RadiusAt(float ang)
        {
            float n = Mathf.PerlinNoise(Seed + 5f + Mathf.Cos(ang) * 1.5f, Seed + 5f + Mathf.Sin(ang) * 1.5f);
            return Radius * (1f + (n - 0.5f) * 0.6f);
        }
    }

    public sealed class RiverData
    {
        public List<Vector3> Points = new();  // x/z world, y = water surface (metres)
        public float HalfWidth;
        public float[] Fit;                    // how well each point sat in the ground when built (see WaterBuilder.Misfit)
        public Vector2 Min, Max;               // XZ bounds of Points, set by WaterRegistry.Add

        public bool NearBounds(float x, float z, float margin)
        {
            float m = HalfWidth + margin;
            return x >= Min.x - m && x <= Max.x + m && z >= Min.y - m && z <= Max.y + m;
        }
    }

    /// Lets the road builder ask "is there water here?" so it can decide to place a bridge,
    /// and lets a new river notice an existing river / lake so it can end there instead of crossing it.
    public static class WaterRegistry
    {
        static readonly List<LakeData> lakes = new();
        static readonly List<RiverData> rivers = new();

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics() => Clear();

        public static IReadOnlyList<LakeData> Lakes => lakes;

        public static void Add(LakeData l) { if (!lakes.Contains(l)) lakes.Add(l); }
        public static void Remove(LakeData l) => lakes.Remove(l);

        public static void Add(RiverData r)
        {
            r.Min = new Vector2(float.MaxValue, float.MaxValue);
            r.Max = new Vector2(float.MinValue, float.MinValue);
            foreach (var p in r.Points)
            {
                r.Min = Vector2.Min(r.Min, new Vector2(p.x, p.z));
                r.Max = Vector2.Max(r.Max, new Vector2(p.x, p.z));
            }
            if (!rivers.Contains(r)) rivers.Add(r);
        }
        public static void Remove(RiverData r) => rivers.Remove(r);
        public static void Clear() { lakes.Clear(); rivers.Clear(); }

        /// All water as overlapping circles (x, z, radius).
        public static IEnumerable<Vector3> Circles()
        {
            foreach (var l in lakes) yield return new Vector3(l.Center.x, l.Center.y, l.Radius * 1.3f);
            foreach (var r in rivers)
                foreach (var p in r.Points) yield return new Vector3(p.x, p.z, r.HalfWidth);
        }

        public static bool TryGet(float x, float z, float margin, out float level)
        {
            level = float.MinValue;
            bool hit = false;

            foreach (var l in lakes)
            {
                float dx = x - l.Center.x, dz = z - l.Center.y;
                float quick = l.Radius * 1.3f + margin;           // cheap reject before the Perlin lookup
                if (dx * dx + dz * dz > quick * quick) continue;
                float d = Mathf.Sqrt(dx * dx + dz * dz);
                if (d <= l.RadiusAt(Mathf.Atan2(dz, dx)) + margin) { level = Mathf.Max(level, l.Level); hit = true; }
            }

            foreach (var r in rivers)
            {
                if (!r.NearBounds(x, z, margin)) continue;
                // the level where the river is closest: further up a steep river the water stands metres higher
                float best = r.HalfWidth + margin, at = float.MinValue;
                for (int i = 0; i < r.Points.Count - 1; i++)
                {
                    Vector3 a = r.Points[i], b = r.Points[i + 1];
                    float abx = b.x - a.x, abz = b.z - a.z, len2 = abx * abx + abz * abz;
                    float t = len2 > 1e-8f ? Mathf.Clamp01(((x - a.x) * abx + (z - a.z) * abz) / len2) : 0f;
                    float dx = x - (a.x + abx * t), dz = z - (a.z + abz * t);
                    if (dx * dx + dz * dz > best * best) continue;
                    best = Mathf.Sqrt(dx * dx + dz * dz);
                    at = Mathf.Lerp(a.y, b.y, t);
                }
                if (at == float.MinValue) continue;
                level = Mathf.Max(level, at);
                hit = true;
            }
            return hit;
        }
    }

    /// Assign real materials in the inspector. Fallbacks are created for quick testing (URP Lit).
    [Serializable]
    public class FeatureMaterials
    {
        public Material road, bridge, water, lake;

        public Material Road => road != null ? road : road = Make(new Color(0.18f, 0.18f, 0.2f), false);
        [Tooltip("Bridges of path roads / steel rails of asphalt bridges. Empty = Resources/BridgeWood, BridgeSteel.")]
        public Material bridgeWood, bridgeSteel;
        /// Concrete of asphalt bridges: the inspector material, else Resources/BridgeConcrete.
        public Material Bridge => bridge != null ? bridge : bridge = Load("BridgeConcrete", new Color(0.55f, 0.55f, 0.52f));
        public Material BridgeWood => bridgeWood != null ? bridgeWood : bridgeWood = Load("BridgeWood", new Color(0.36f, 0.27f, 0.19f));
        public Material BridgeSteel => bridgeSteel != null ? bridgeSteel : bridgeSteel = Load("BridgeSteel", new Color(0.6f, 0.62f, 0.64f));
        public Material Water => water != null ? water : water = MakeWater(false);
        public Material Lake => lake != null ? lake : lake = MakeWater(true);
        public Material waterfall;
        /// Falling-water sheet: the inspector material, else one made from Resources/Waterfall.shader.
        public Material Waterfall
        {
            get
            {
                if (waterfall != null) return waterfall;
                var sh = Resources.Load<Shader>("Waterfall");
                return waterfall = sh != null && sh.isSupported ? new Material(sh) : MakeWater(false);
            }
        }

        public Material pond;
        /// Still, mossy pond water: the inspector material, else Resources/Pond.shader; lake water if that is missing.
        public Material Pond
        {
            get
            {
                if (pond != null) return pond;
                var sh = Resources.Load<Shader>("Pond");
                return pond = sh != null && sh.isSupported ? new Material(sh) : Lake;
            }
        }

        /// A material from a Resources folder, or a plain coloured one if it is missing.
        static Material Load(string name, Color fallback)
        {
            var m = Resources.Load<Material>(name);
            return m != null ? m : Make(fallback, false);
        }

        static Material MakeWater(bool still)
        {
            var sh = Shader.Find("RuntimeWorldBuilder/Water");
            if (sh == null) return Make(new Color(0.1f, 0.35f, 0.5f, 0.65f), true);   // shader not included: plain fallback
            var m = new Material(sh);
            m.SetFloat("_Mode", still ? 1f : 0f);
            if (still)
            {
                m.SetFloat("_FlowSpeed", 0.08f);
                m.SetFloat("_RippleScale", 0.12f);
                m.SetFloat("_RippleStrength", 0.8f);
                m.SetFloat("_DepthDistance", 4f);
            }
            return m;
        }

        static Material Make(Color c, bool transparent)
        {
            var sh = Shader.Find("Universal Render Pipeline/Lit");
            if (sh == null) sh = Shader.Find("Standard");
            var m = new Material(sh);
            if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
            if (m.HasProperty("_Color")) m.SetColor("_Color", c);
            if (m.HasProperty("_Smoothness")) m.SetFloat("_Smoothness", transparent ? 0.95f : 0.15f);

            if (transparent && sh.name.Contains("Universal"))
            {
                m.SetFloat("_Surface", 1f);
                m.SetFloat("_Blend", 0f);
                m.SetFloat("_SrcBlend", (float)UnityEngine.Rendering.BlendMode.SrcAlpha);
                m.SetFloat("_DstBlend", (float)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                m.SetFloat("_ZWrite", 0f);
                m.SetFloat("_Cull", 0f);
                m.SetOverrideTag("RenderType", "Transparent");
                m.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
                m.renderQueue = (int)UnityEngine.Rendering.RenderQueue.Transparent;
            }
            return m;
        }
    }
}