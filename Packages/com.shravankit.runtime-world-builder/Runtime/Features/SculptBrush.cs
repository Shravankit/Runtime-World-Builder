using System;
using RuntimeWorldBuilder.Runtime.World;
using RuntimeWorldBuilder.SO.Settings;
using UnityEngine;

namespace RuntimeWorldBuilder.Runtime.Features
{
    public enum SculptMode { Raise, Lower, Smooth, Flatten, Erosion, RainErosion }
    public enum BrushShape { SoftRound, HardRound, Square }

    /// The sculpt brush itself, without any input or UI: used by WorldEditorTool in Play mode and by the World Editor
    /// window in the editor, so both sculpt exactly alike.
    [Serializable]
    public sealed class SculptBrush
    {
        public SculptMode mode;
        public BrushShape shape;
        public float radius = 60f;
        public float strength = 0.6f;
        public float softness = 0.5f;
        [Tooltip("Metres per second at strength 1 for Raise / Lower.")]
        public float raiseMetersPerSecond = 25f;
        [Tooltip("Slopes steeper than this are eroded down.")]
        public float erosionTalusDegrees = 30f;
        [Tooltip("Rain erosion: raindrops per square metre per second at strength 1.")]
        public float rainDropletsPerM2 = 0.5f;

        int rainSeed;                       // different rain every time

        /// <summary>0..1 brush weight at an offset from the brush centre.</summary>
        float Weight(float dx, float dz)
        {
            float r = radius;
            float d = shape == BrushShape.Square ? Mathf.Max(Mathf.Abs(dx), Mathf.Abs(dz)) : Mathf.Sqrt(dx * dx + dz * dz);
            float t = d / r;
            if (t >= 1f) return 0f;
            float fall = shape == BrushShape.HardRound ? 0.05f : Mathf.Max(0.001f, softness);
            float inner = 1f - fall;
            if (t <= inner) return 1f;
            float u = (t - inner) / fall;
            return 1f - u * u * (3f - 2f * u);
        }

        /// <summary>Applies the brush once at c (world X, Z), for deltaTime seconds of holding the button. invert swaps Raise and
        /// Lower.</summary>
        public void Apply(TerrainWorld world, TerrainSettings s, Vector2 c, float deltaTime, bool invert, float flattenTarget01)
        {
            float dt = Mathf.Min(deltaTime, 0.05f);
            float r = radius, maxH = s.maxHeight, sp = s.CellSpacing;
            Vector2 min = c - Vector2.one * r, max = c + Vector2.one * r;
            float rate = Mathf.Clamp01(strength * dt * 10f);

            switch (mode)
            {
                case SculptMode.Raise:
                case SculptMode.Lower:
                    {
                        bool up = (mode == SculptMode.Raise) != invert;
                        float amt = (up ? 1f : -1f) * raiseMetersPerSecond * strength * dt / maxH;
                        world.ModifyHeights(up ? "Raise" : "Lower", min, max, (wx, wz, cur) =>
                        {
                            float w = Weight(wx - c.x, wz - c.y);
                            return w <= 0f ? cur : cur + amt * w;
                        });
                        break;
                    }
                case SculptMode.Flatten:
                    {
                        float target = flattenTarget01;
                        world.ModifyHeights("Flatten", min, max, (wx, wz, cur) =>
                        {
                            float w = Weight(wx - c.x, wz - c.y);
                            return w <= 0f ? cur : Mathf.Lerp(cur, target, w * rate);
                        });
                        break;
                    }
                case SculptMode.Smooth:
                case SculptMode.Erosion:
                case SculptMode.RainErosion:
                    {
                        // neighbours need an untouched copy of the heights, so snapshot the brush area first
                        int gx0 = Mathf.FloorToInt(min.x / sp) - 3, gz0 = Mathf.FloorToInt(min.y / sp) - 3;
                        int gw = Mathf.CeilToInt(max.x / sp) + 3 - gx0 + 1, gh = Mathf.CeilToInt(max.y / sp) + 3 - gz0 + 1;
                        var grid = new float[gw * gh];
                        for (int j = 0; j < gh; j++)
                            for (int i = 0; i < gw; i++)
                                grid[j * gw + i] = world.TrySampleHeight01((gx0 + i) * sp, (gz0 + j) * sp, out float h) ? h : float.NaN;

                        float Get(int i, int j, float fallback)
                        {
                            if (i < 0 || j < 0 || i >= gw || j >= gh) return fallback;
                            float v = grid[j * gw + i];
                            return float.IsNaN(v) ? fallback : v;
                        }

                        if (mode == SculptMode.Smooth)
                        {
                            world.ModifyHeights("Smooth", min, max, (wx, wz, cur) =>
                            {
                                float w = Weight(wx - c.x, wz - c.y);
                                if (w <= 0f) return cur;
                                int ci = Mathf.RoundToInt(wx / sp) - gx0, cj = Mathf.RoundToInt(wz / sp) - gz0;
                                float sum = 0f; int n = 0;
                                for (int dj = -2; dj <= 2; dj++)
                                    for (int di = -2; di <= 2; di++) { sum += Get(ci + di, cj + dj, cur); n++; }
                                return Mathf.Lerp(cur, sum / n, w * rate);
                            });
                        }
                        else if (mode == SculptMode.RainErosion)
                        {
                            // rain on the snapshot, then blend the eroded result in by brush weight.
                            // Droplet count scales with brush area and strength, so a bigger / stronger brush rains harder.
                            var eroded = (float[])grid.Clone();
                            int drops = Mathf.CeilToInt(Mathf.PI * r * r * rainDropletsPerM2 * strength * dt);
                            HydraulicErosion.Run(eroded, gw, gh, drops, maxH / sp, new System.Random(rainSeed++));
                            world.ModifyHeights("Rain Erosion", min, max, (wx, wz, cur) =>
                            {
                                float w = Weight(wx - c.x, wz - c.y);
                                if (w <= 0f) return cur;
                                int ci = Mathf.RoundToInt(wx / sp) - gx0, cj = Mathf.RoundToInt(wz / sp) - gz0;
                                if (ci < 0 || cj < 0 || ci >= gw || cj >= gh) return cur;
                                float e = eroded[cj * gw + ci];
                                return float.IsNaN(e) ? cur : cur + (e - grid[cj * gw + ci]) * w;   // apply only the change
                            });
                        }
                        else
                        {
                            float talus = Mathf.Tan(erosionTalusDegrees * Mathf.Deg2Rad) * sp / maxH;
                            float k = rate * 0.4f;      // <= 0.4 * 0.5 = stable for 4 neighbours
                            world.ModifyHeights("Erosion", min, max, (wx, wz, cur) =>
                            {
                                float w = Weight(wx - c.x, wz - c.y);
                                if (w <= 0f) return cur;
                                int ci = Mathf.RoundToInt(wx / sp) - gx0, cj = Mathf.RoundToInt(wz / sp) - gz0;
                                float d = 0f;
                                for (int n = 0; n < 4; n++)
                                {
                                    int ni = ci + (n == 0 ? 1 : n == 1 ? -1 : 0), nj = cj + (n == 2 ? 1 : n == 3 ? -1 : 0);
                                    float diff = cur - Get(ni, nj, cur);
                                    if (diff > talus) d -= diff - talus;            // too steep: shed material downhill
                                    else if (diff < -talus) d += -diff - talus;     // pit next to a cliff: receive it
                                }
                                return cur + d * k * w;
                            });
                        }
                        break;
                    }
            }
        }
    }
}
