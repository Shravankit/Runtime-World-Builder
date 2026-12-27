using UnityEngine;

namespace RuntimeWorldBuilder.Runtime.Features
{
    /// Rain-droplet hydraulic erosion on a plain height grid. Carves gullies on slopes
    /// and fills flats with sediment. Pure math: no terrain access, so it is easy to test.
    public static class HydraulicErosion
    {
        const int MaxSteps = 30;            // how far one droplet can travel (cells)
        const float Inertia = 0.05f;        // 0 = follows slope exactly, 1 = never turns
        const float CapacityK = 4f;         // how much sediment fast, steep water can carry
        const float MinCapacity = 0.01f;    // keeps droplets eroding a little on gentle slopes
        const float ErodeRate = 0.3f, DepositRate = 0.3f;
        const float Evaporate = 0.02f, Gravity = 4f;

        /// <summary>
        /// Runs <paramref name="droplets"/> raindrops over <paramref name="grid"/> (row-major, gw x gh) in place.
        /// <paramref name="metresPerUnit"/> converts a grid value to metres per cell (maxHeight / cellSpacing),
        /// so slopes and erosion amounts behave the same at any terrain scale.
        /// Cells that are NaN (off the terrain) stop any droplet that touches them.
        /// </summary>
        public static void Run(float[] grid, int gw, int gh, int droplets, float metresPerUnit, System.Random rng)
        {
            if (gw < 3 || gh < 3 || droplets <= 0) return;
            float toUnits = 1f / metresPerUnit;

            for (int d = 0; d < droplets; d++)
            {
                // start somewhere random, away from the edge so the 2x2 cell lookups stay inside
                float px = 1f + (float)rng.NextDouble() * (gw - 3), pz = 1f + (float)rng.NextDouble() * (gh - 3);
                float dirX = 0f, dirZ = 0f, speed = 1f, water = 1f, sediment = 0f;

                for (int step = 0; step < MaxSteps; step++)
                {
                    int ix = (int)px, iz = (int)pz;
                    if (!Sample(grid, gw, px, pz, out float h, out float gx, out float gz)) break;

                    // turn toward downhill, keeping a bit of the old direction (inertia)
                    dirX = dirX * Inertia - gx * (1f - Inertia);
                    dirZ = dirZ * Inertia - gz * (1f - Inertia);
                    float len = Mathf.Sqrt(dirX * dirX + dirZ * dirZ);
                    if (len < 1e-6f) break;                         // flat spot: droplet stops
                    dirX /= len; dirZ /= len;

                    float nx = px + dirX, nz = pz + dirZ;
                    if (nx < 0f || nz < 0f || nx >= gw - 1 || nz >= gh - 1) break;
                    if (!Sample(grid, gw, nx, nz, out float nh, out _, out _)) break;

                    // dh in metres: negative when going downhill
                    float dh = (nh - h) * metresPerUnit;
                    float capacity = Mathf.Max(-dh * speed * water * CapacityK, MinCapacity);

                    if (sediment > capacity || dh > 0f)
                    {
                        // uphill: fill the pit we're in (never more than the step height);
                        // otherwise drop the overload
                        float dep = dh > 0f ? Mathf.Min(dh, sediment) : (sediment - capacity) * DepositRate;
                        sediment -= dep;
                        Splat(grid, gw, ix, iz, px - ix, pz - iz, dep * toUnits);
                    }
                    else
                    {
                        // never dig deeper than the drop to the next cell, or we'd make spikes
                        float ero = Mathf.Min((capacity - sediment) * ErodeRate, -dh);
                        sediment += ero;
                        Splat(grid, gw, ix, iz, px - ix, pz - iz, -ero * toUnits);
                    }

                    speed = Mathf.Sqrt(Mathf.Max(0f, speed * speed - dh * Gravity));
                    water *= 1f - Evaporate;
                    px = nx; pz = nz;
                }
            }
        }

        /// <summary>
        /// Rains <paramref name="droplets"/> drops on a circle of real terrain and writes the result back as one undo step.
        /// The change fades out toward the rim, so there is no visible step at the edge of the area.
        /// Returns false if the area is off the terrain.
        /// </summary>
        public static bool ErodeArea(World.TerrainWorld world, SO.Settings.TerrainSettings s, Vector2 c, float radius,
            int droplets, string label, System.Random rng)
        {
            float sp = s.CellSpacing;
            // snapshot one grid cell per heightmap sample (plus a margin) so droplets read untouched neighbours
            int gx0 = Mathf.FloorToInt((c.x - radius) / sp) - 2, gz0 = Mathf.FloorToInt((c.y - radius) / sp) - 2;
            int gw = Mathf.CeilToInt(2f * radius / sp) + 5, gh = gw;
            var grid = new float[gw * gh];
            bool any = false;
            for (int j = 0; j < gh; j++)
                for (int i = 0; i < gw; i++)
                {
                    bool ok = world.TrySampleHeight01((gx0 + i) * sp, (gz0 + j) * sp, out float h);
                    grid[j * gw + i] = ok ? h : float.NaN;
                    any |= ok;
                }
            if (!any) return false;

            var eroded = (float[])grid.Clone();
            Run(eroded, gw, gh, droplets, s.maxHeight / sp, rng);

            world.ModifyHeights(label, c - Vector2.one * radius, c + Vector2.one * radius, (wx, wz, cur) =>
            {
                float dx = wx - c.x, dz = wz - c.y;
                float t = Mathf.Sqrt(dx * dx + dz * dz) / radius;
                if (t >= 1f) return cur;
                float w = 1f - t * t * (3f - 2f * t);                       // smooth fade to 0 at the rim
                int i = Mathf.RoundToInt(wx / sp) - gx0, j = Mathf.RoundToInt(wz / sp) - gz0;
                if (i < 0 || j < 0 || i >= gw || j >= gh) return cur;
                float e = eroded[j * gw + i];
                return float.IsNaN(e) ? cur : cur + (e - grid[j * gw + i]) * w;   // apply only the change
            });
            return true;
        }

        /// <summary>Bilinear height and slope at (x, z). False if any of the 4 corner cells is NaN.</summary>
        static bool Sample(float[] g, int gw, float x, float z, out float h, out float gx, out float gz)
        {
            int ix = (int)x, iz = (int)z;
            float u = x - ix, v = z - iz;
            int i = iz * gw + ix;
            float a = g[i], b = g[i + 1], c = g[i + gw], e = g[i + gw + 1];   // a b / c e  (row z, row z+1)
            h = gx = gz = 0f;
            if (float.IsNaN(a) || float.IsNaN(b) || float.IsNaN(c) || float.IsNaN(e)) return false;
            gx = (b - a) * (1f - v) + (e - c) * v;
            gz = (c - a) * (1f - u) + (e - b) * u;
            h = a * (1f - u) * (1f - v) + b * u * (1f - v) + c * (1f - u) * v + e * u * v;
            return true;
        }

        /// <summary>Adds <paramref name="amount"/> to the 4 cells around a point, split by bilinear weights.</summary>
        static void Splat(float[] g, int gw, int ix, int iz, float u, float v, float amount)
        {
            int i = iz * gw + ix;
            g[i] += amount * (1f - u) * (1f - v);
            g[i + 1] += amount * u * (1f - v);
            g[i + gw] += amount * (1f - u) * v;
            g[i + gw + 1] += amount * u * v;
        }

        /// <summary>
        /// Self-check: rain on a tilted plane must change heights, keep them finite and roughly
        /// conserve soil (what is dug up is dropped again or carried off the edge).
        /// </summary>
        public static void SelfCheck()
        {
            const int n = 64;
            var g = new float[n * n];
            for (int z = 0; z < n; z++)
                for (int x = 0; x < n; x++)
                    g[z * n + x] = 0.5f + 0.004f * x + 0.001f * Mathf.Sin(z);   // slope + ripples so channels form
            float before = 0f; foreach (var h in g) before += h;
            var orig = (float[])g.Clone();

            Run(g, n, n, 2000, 400f, new System.Random(1));

            float after = 0f, maxChange = 0f;
            for (int i = 0; i < g.Length; i++)
            {
                Debug.Assert(!float.IsNaN(g[i]) && !float.IsInfinity(g[i]), "erosion produced a bad height");
                after += g[i];
                maxChange = Mathf.Max(maxChange, Mathf.Abs(g[i] - orig[i]));
            }
            Debug.Assert(maxChange > 1e-5f, "erosion changed nothing");
            Debug.Assert(after <= before + 1e-3f, "erosion created soil out of nowhere");
            Debug.Log($"[HydraulicErosion] self-check done. max change {maxChange:F5}, soil {before:F3} -> {after:F3}");
        }
    }
}
