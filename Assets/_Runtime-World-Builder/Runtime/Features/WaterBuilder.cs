using System.Collections.Generic;
using RuntimeWorldBuilder.Runtime.World;
using RuntimeWorldBuilder.SO.Settings;
using UnityEngine;

namespace RuntimeWorldBuilder.Runtime.Features
{
    public static class WaterBuilder
    {
        const float RiverSpacing = 3f;

        public static LakeData CreateLake(TerrainWorld world, TerrainSettings s, Vector2 center, float radius, float depth,
            FeatureMaterials mats, Transform parent)
        {
            string label = depth > 4f ? "Lake" : "Pond";
            var feature = new GameObject(label);
            feature.transform.SetParent(parent, false);

            LakeData lake = null;
            world.BeginEdit(label);
            try { lake = CreateLakeInternal(world, s, center, radius, depth, mats, feature.transform); }
            finally
            {
                if (lake != null)
                    world.AddEditHook(
                        () => { if (feature != null) feature.SetActive(false); WaterRegistry.Remove(lake); },
                        () => { if (feature != null) { feature.SetActive(true); WaterRegistry.Add(lake); } },
                        () => { if (feature != null) UnityEngine.Object.Destroy(feature); });
                world.EndEdit();
            }
            if (lake == null) UnityEngine.Object.Destroy(feature);
            return lake;
        }

        /// Old entry point (used by FeaturePlacer). Rivers are now editable features, see FeatureOps.
        public static RiverData CreateRiver(TerrainWorld world, TerrainSettings s, List<Vector2> control, float width, float depth,
            FeatureMaterials mats, Transform parent)
        {
            var f = FeatureOps.CreateRiver(world, s, control, width, depth, mats, parent);
            return f != null ? f.River : null;
        }

        // ---------------- Lake / pond (a pond is just a small, shallow lake) ----------------
        public static LakeData CreateLakeInternal(TerrainWorld world, TerrainSettings s, Vector2 center, float radius, float depth,
            FeatureMaterials mats, Transform parent)
        {
            var lake = new LakeData { Center = center, Radius = radius, Depth = depth, Seed = Random.Range(0f, 500f) };
            float maxH = s.maxHeight;
            float bank = Mathf.Max(6f, radius * 0.5f);

            // water level = lowest point of the rim, so water never sits above the surrounding ground
            float minRim = float.MaxValue; int ok = 0;
            for (int i = 0; i < 24; i++)
            {
                float a = i / 24f * Mathf.PI * 2f;
                float r = lake.RadiusAt(a) + bank * 0.5f;
                if (world.TrySampleHeight01(center.x + Mathf.Cos(a) * r, center.y + Mathf.Sin(a) * r, out float h))
                { minRim = Mathf.Min(minRim, h * maxH); ok++; }
            }
            if (ok < 12) { Debug.LogWarning("Lake: too close to the terrain edge"); return null; }
            lake.Level = minRim - 0.3f;

            float reach = radius * 1.3f + bank;
            world.ModifyHeights("Lake", center - Vector2.one * reach, center + Vector2.one * reach, (wx, wz, cur01) =>
            {
                float dx = wx - center.x, dz = wz - center.y;
                float d = Mathf.Sqrt(dx * dx + dz * dz);
                float r = lake.RadiusAt(Mathf.Atan2(dz, dx));
                if (d > r + bank) return cur01;

                float curM = cur01 * maxH, target;
                if (d <= r)
                {
                    float u = d / r;
                    target = lake.Level - depth * (1f - u * u);              // bowl, deepest in the middle
                }
                else
                {
                    float t = (d - r) / bank;
                    float shore = lake.Level + (d - r) * 0.3f;               // gentle bank rising from the waterline
                    target = Mathf.Lerp(shore, curM, t * t * (3f - 2f * t));
                }
                return Mathf.Min(curM, target) / maxH;
            });

            // water surface: triangle fan following the noisy shoreline
            const int seg = 64;
            var v = new Vector3[seg + 1];
            var uv = new Vector2[seg + 1];
            var tri = new int[seg * 3];
            v[0] = new Vector3(center.x, lake.Level, center.y); uv[0] = new Vector2(0.5f, 0.5f);
            for (int i = 0; i < seg; i++)
            {
                float a = i / (float)seg * Mathf.PI * 2f;
                float r = lake.RadiusAt(a) + 0.5f;                            // tuck the edge slightly into the bank
                v[i + 1] = new Vector3(center.x + Mathf.Cos(a) * r, lake.Level, center.y + Mathf.Sin(a) * r);
                uv[i + 1] = new Vector2(v[i + 1].x * 0.05f, v[i + 1].z * 0.05f);
                tri[i * 3] = 0; tri[i * 3 + 1] = (i + 1) % seg + 1; tri[i * 3 + 2] = i + 1;
            }
            // uv2.x = 0 at the centre, 1 at the shore: the pond shader grows moss and duckweed toward the edge
            var uv2 = new Vector2[seg + 1];
            for (int i = 1; i <= seg; i++) uv2[i] = new Vector2(1f, 0f);
            var mesh = new Mesh { name = "LakeWater", vertices = v, uv = uv, uv2 = uv2, triangles = tri };
            mesh.RecalculateNormals(); mesh.RecalculateBounds();
            bool pond = depth <= 4f;
            RibbonMesh.Spawn(pond ? "Pond" : "Lake", mesh, pond ? mats.Pond : mats.Lake, parent, false, false);

            // no trees in or right at the water: a clearing "line" of zero length is a circle around the centre.
            // Grass may grow to just past the noisy shoreline (it hides under the water), trees stay a bank-width back.
            VegetationClearings.Add(parent.gameObject, new[] { center, center }, radius * 1.25f + bank * 0.5f, radius * 0.95f);

            WaterRegistry.Add(lake);
            return lake;
        }

        // ---------------- River ----------------
        /// control[0] should be the upstream (higher) end. The bed only ever slopes downhill along the path.
        /// seed = meander seed (kept in the feature so editing a point does not re-roll the whole shape).
        /// If the path reaches an existing river or lake it ENDS there (a confluence) instead of crossing it.
        /// delta (optional) records every terrain sample the river changes.
        public static RiverData CreateRiverInternal(TerrainWorld world, TerrainSettings s, List<Vector2> control, float width, float depth,
            float seed, FeatureMaterials mats, Transform parent, HeightDelta delta)
        {
            var raw = PathSpline.Sample(control, RiverSpacing);
            if (raw.Count < 2) return null;

            var water = BuildRiver(world, s, raw, width, depth, seed, mats, parent, delta);
            return water == null ? null : Register(world, s, water, width);
        }

        /// Makes the river known to roads and other rivers, and remembers how well it sits in the ground right now.
        static RiverData Register(TerrainWorld world, TerrainSettings s, List<Vector3> water, float width)
        {
            var data = new RiverData { HalfWidth = width * 0.5f, Fit = new float[water.Count] };
            data.Points.AddRange(water);
            for (int i = 0; i < water.Count; i++) data.Fit[i] = Misfit(world, s, data, i);
            WaterRegistry.Add(data);
            return data;
        }

        // ---------------- keeping a river in the ground ----------------
        const float FitTolerance = 0.25f;                       // metres the ground may move before the river is cut again

        /// Metres by which the river is wrong at sample i: water standing above its lower bank, or ground above the water.
        static float Misfit(TerrainWorld world, TerrainSettings s, RiverData r, int i)
        {
            float y = r.Points[i].y;
            float c = world.TrySampleHeight01(r.Points[i].x, r.Points[i].z, out float h) ? h * s.maxHeight : y;
            return Mathf.Max(y - LowerBank(world, s, r.Points, i, r.HalfWidth, y), c - y);
        }

        /// True when an edit moved the ground at the river so far that the water would float or be buried.
        /// bad (optional) collects where.
        public static bool NeedsRecut(TerrainWorld world, TerrainSettings s, RiverData r, List<Vector2> bad = null)
        {
            bool any = false;
            for (int i = 0; i < r.Points.Count; i++)
            {
                if (Misfit(world, s, r, i) <= r.Fit[i] + FitTolerance) continue;
                if (bad == null) return true;
                bad.Add(new Vector2(r.Points[i].x, r.Points[i].z));
                any = true;
            }
            return any;
        }

        /// Takes the ground as it is now as good, so what cannot be improved is not tried again at every edit.
        public static void AcceptFit(TerrainWorld world, TerrainSettings s, RiverData r)
        {
            for (int i = 0; i < r.Points.Count; i++) r.Fit[i] = Mathf.Max(r.Fit[i], Misfit(world, s, r, i));
        }

        /// True where the water level of a river differs from an earlier version of it.
        public static bool Moved(RiverData a, RiverData b, int i) => Mathf.Abs(a.Points[i].y - b.Points[i].y) > 0.05f;

        /// Lowest ground just outside the channel, on both sides of sample i.
        static float LowerBank(TerrainWorld world, TerrainSettings s, IList<Vector3> p, int i, float hw, float fallback)
        {
            Vector3 t = p[Mathf.Min(i + 1, p.Count - 1)] - p[Mathf.Max(i - 1, 0)];
            t.y = 0f;
            t = t.sqrMagnitude < 1e-6f ? Vector3.forward : t.normalized;
            float low = float.MaxValue;
            foreach (float d in new[] { hw * 1.15f, hw + 5f, -hw * 1.15f, -hw - 5f })
                if (world.TrySampleHeight01(p[i].x + t.z * d, p[i].z - t.x * d, out float h)) low = Mathf.Min(low, h * s.maxHeight);
            return low == float.MaxValue ? fallback : low;
        }

        /// The ground under a finished river was changed by something else (brush, stamp, lake, erosion): the river keeps
        /// its course and cuts itself into the new ground. Where the ground went down the water goes down with it (and
        /// stays down further on, water never climbs); where it was raised the river cuts through at its old level.
        public static RiverData RecutRiver(TerrainWorld world, TerrainSettings s, RiverData old, float width, float depth,
            float seed, FeatureMaterials mats, Transform parent, HeightDelta delta)
        {
            const int Ease = 15;                                // samples up- and downstream that may ease into the new level
            int n = old.Points.Count;
            var surf = new float[n];
            var cut = new bool[n];                              // the channel must be dug again here
            for (int i = 0; i < n; i++)
            {
                float y = old.Points[i].y;
                bool wrong = Misfit(world, s, old, i) > old.Fit[i] + FitTolerance;
                float bank = LowerBank(world, s, old.Points, i, old.HalfWidth, y);
                surf[i] = wrong && bank < y ? bank - Freeboard(width) : y;
                if (wrong) for (int k = -Ease; k <= Ease; k++) cut[Mathf.Clamp(i + k, 0, n - 1)] = true;
            }
            for (int i = 1; i < n; i++) surf[i] = Mathf.Min(surf[i], surf[i - 1]);

            // a big drop became a waterfall, a small one is eased into rapids
            var steps = SmoothBetweenFalls(surf, FindFalls(surf, RiverSpacing));
            for (int i = 0; i < n; i++) if (cut[i]) surf[i] = Mathf.Min(surf[i], steps[i]);
            for (int i = 1; i < n; i++) surf[i] = Mathf.Min(surf[i], surf[i - 1]);

            var water = new List<Vector3>(n);
            var on = new bool[n - 1];
            for (int i = 0; i < n; i++)
            {
                water.Add(new Vector3(old.Points[i].x, surf[i], old.Points[i].z));
                if (surf[i] < old.Points[i].y - 0.02f) cut[i] = true;
            }
            for (int i = 0; i < n - 1; i++) on[i] = cut[i] || cut[i + 1];

            var falls = FindFalls(surf, RiverSpacing);
            Carve(world, s, water, falls, width, depth, seed, on, delta);
            SpawnWater(water, falls, width, mats, parent);
            KeepClear(water, width, parent);
            return Register(world, s, water, width);
        }

        /// How far the water stays below its lower bank.
        static float Freeboard(float width) => Mathf.Clamp(width * 0.04f, 0.4f, 0.8f);

        static List<Vector3> BuildRiver(TerrainWorld world, TerrainSettings s, List<Vector2> raw, float width, float depth,
            float seed, FeatureMaterials mats, Transform parent, HeightDelta delta)
        {
            const float Spacing = RiverSpacing;
            float maxH = s.maxHeight, hw = width * 0.5f;

            // 0) confluence: stop where the path meets another river or lake (skip the first few samples, so a river
            //    may start right next to one). Without this, the second river dug a channel under the first river's
            //    water and left it floating in the air.
            float mergeLevel = float.NaN;
            for (int i = 3; i < raw.Count; i++)
                if (WaterRegistry.TryGet(raw[i].x, raw[i].y, hw * 0.6f, out float lv))
                {
                    raw = raw.GetRange(0, i + 1);
                    mergeLevel = lv;
                    break;
                }

            int n = raw.Count;
            if (n < 2) return null;

            int taperN = TaperSamples(width);

            // 1) gentle meander so it doesn't look ruler-straight
            var pts = new List<Vector2>(n);
            float amp = width * 1.0f;
            for (int i = 0; i < n; i++)
            {
                Vector2 t = raw[Mathf.Min(i + 1, n - 1)] - raw[Mathf.Max(i - 1, 0)];
                t = t.sqrMagnitude < 1e-6f ? Vector2.up : t.normalized;
                var nrm = new Vector2(-t.y, t.x);
                float fade = Mathf.SmoothStep(0f, 1f, Mathf.Min(i, n - 1 - i) / (float)taperN);
                float off = (Mathf.PerlinNoise(seed + i * Spacing * 0.012f, seed) - 0.5f) * 2f * amp * fade;
                pts.Add(raw[i] + nrm * off);
            }

            // 2) water level: clearly below the lower of the two banks, so it can never float
            var course = new List<Vector3>(n);
            foreach (var p in pts) course.Add(new Vector3(p.x, 0f, p.y));
            var surf = new float[n];
            for (int i = 0; i < n; i++)
            {
                float c = world.TrySampleHeight01(pts[i].x, pts[i].y, out float h) ? h * maxH : 0f;
                surf[i] = Mathf.Min(c, LowerBank(world, s, course, i, hw, c)) - Freeboard(width);
            }
            var orig = (float[])surf.Clone();

            // 2a) waterfalls: wherever the ground drops steeply and far enough, the river keeps its level up to a lip
            //     and falls. Smoothing must not cross a fall, or the cliff turns into a long ramp of water.
            var falls = FindFalls(orig, Spacing);
            surf = SmoothBetweenFalls(surf, falls);
            for (int i = 0; i < n; i++) surf[i] = Mathf.Min(surf[i], orig[i]);   // smoothing may only lower it
            for (int i = 1; i < n; i++) surf[i] = Mathf.Min(surf[i], surf[i - 1]); // always flows downhill

            // below each lip the water sits at the pool level all the way down the cliff (the fall cuts its gorge)
            foreach (var f in falls)
                for (int i = f.x + 1; i < f.y; i++) surf[i] = surf[f.y];

            // easing into the water level of the river / lake it joins
            if (!float.IsNaN(mergeLevel))
            {
                int blend = Mathf.Min(n - 1, taperN);
                for (int k = 0; k <= blend; k++)
                {
                    int i = n - 1 - k;
                    float t = Mathf.SmoothStep(0f, 1f, 1f - k / (float)Mathf.Max(1, blend));
                    surf[i] = Mathf.Min(surf[i], Mathf.Lerp(surf[i], mergeLevel, t));
                }
                for (int i = 1; i < n; i++) surf[i] = Mathf.Min(surf[i], surf[i - 1]);
            }

            var water = new List<Vector3>(n);
            for (int i = 0; i < n; i++) water.Add(new Vector3(pts[i].x, surf[i], pts[i].y));

            // 3) channel, 4) water
            Carve(world, s, water, falls, width, depth, seed, null, delta);
            SpawnWater(water, falls, width, mats, parent);
            KeepClear(water, width, parent);
            return water;
        }

        /// Samples over which the river rises to its full depth at both ends.
        static int TaperSamples(float width) => Mathf.Max(3, Mathf.CeilToInt(Mathf.Max(width * 2f, 20f) / RiverSpacing));

        /// Evens out the water level, but never across a waterfall: that would turn the cliff into a ramp of water.
        static float[] SmoothBetweenFalls(float[] surf, List<Vector2Int> falls)
        {
            int n = surf.Length;
            var seg = new int[n];                                  // which stretch between falls each sample is in
            foreach (var f in falls) for (int i = f.x + 1; i < n; i++) seg[i]++;
            for (int pass = 0; pass < 10; pass++)
            {
                var tmp = (float[])surf.Clone();
                for (int i = 0; i < n; i++)
                {
                    float sum = 0f;
                    for (int k = -2; k <= 2; k++)
                    {
                        int j = Mathf.Clamp(i + k, 0, n - 1);
                        sum += seg[j] == seg[i] ? surf[j] : surf[i];
                    }
                    tmp[i] = sum / 5f;
                }
                surf = tmp;
            }
            return surf;
        }

        /// Water depth along the river: deep pools and shallow riffles follow each other every few river widths, bends are
        /// deeper than straights, and both ends run out shallow. bend = -1..1, how sharply the river turns there.
        static float[] BedDepths(int n, float width, float depth, float seed, float[] bend)
        {
            float d0 = Mathf.Min(depth, width * 0.2f);             // real rivers are shallow compared to their width
            int taperN = TaperSamples(width);
            var d = new float[n];
            for (int i = 0; i < n; i++)
            {
                float m = i * RiverSpacing;
                float pool = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.25f, 0.75f, Mathf.PerlinNoise(seed + m / (width * 3f), seed + 31.7f)));
                float rough = Mathf.PerlinNoise(seed + m * 0.15f, seed + 77.3f) - 0.5f;
                float f = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(Mathf.Min(i, n - 1 - i) / (float)taperN));
                d[i] = d0 * (Mathf.Lerp(0.4f, 1.35f, pool) + 0.35f * Mathf.Abs(bend[i]) + 0.25f * rough) * f;
            }
            return d;
        }

        /// Digs the channel (carve only, no raised banks): a bed whose deepest line swings to the outside of every bend, the
        /// shoreline just inside half the width, a low bank, then the natural ground.
        /// on = null: first cut, with wide valley sides. Otherwise only the marked pieces are cut, with plain 1:2 banks.
        static void Carve(TerrainWorld world, TerrainSettings s, List<Vector3> water, List<Vector2Int> falls, float width,
            float depth, float seed, bool[] on, HeightDelta delta)
        {
            const float BankHeight = 1f, BankRun = 2.5f, RecutReach = 45f;
            const float Tuck = 0.6f;                            // the shore starts this far inside the water's edge, which hides it
            int n = water.Count;
            float maxH = s.maxHeight, hw = width * 0.5f;

            // how sharply the river bends, evened out over a few samples (+ = to the left)
            var k = RoadRouter.Curvature(water);
            var bend = new float[n];
            for (int i = 0; i < n; i++)
            {
                float sum = 0f;
                for (int j = -5; j <= 5; j++) sum += k[Mathf.Clamp(i + j, 0, n - 1)];
                bend[i] = Mathf.Clamp(sum / 11f * width * 3f, -1f, 1f);
            }

            // deepest line: outside of the bends, wandering a little on straights
            var d = BedDepths(n, width, depth, seed, bend);
            var deep = new List<Vector3>(n);
            for (int i = 0; i < n; i++)
            {
                Vector3 t = water[Mathf.Min(i + 1, n - 1)] - water[Mathf.Max(i - 1, 0)];
                t.y = 0f;
                t = t.sqrMagnitude < 1e-6f ? Vector3.forward : t.normalized;
                float wander = (Mathf.PerlinNoise(seed + i * RiverSpacing / (width * 4f), seed + 55.1f) - 0.5f) * 0.5f;
                float side = Mathf.Clamp(bend[i] * 0.45f + wander, -0.5f, 0.5f) * hw;
                deep.Add(water[i] + new Vector3(t.z, 0f, -t.x) * side + Vector3.down * d[i]);
            }

            // plunge pools: falling water digs a deep hole where it lands
            foreach (var f in falls)
            {
                float extra = Mathf.Min((water[f.x].y - water[f.x + 1].y) * 0.25f, 4f);
                for (int i = f.x + 1; i <= Mathf.Min(f.y + 2, n - 1); i++)
                    deep[i] += Vector3.down * (extra * (i <= f.y ? 1f : 0.5f));      // eases back up after the pool
            }

            float valley = Mathf.Max(width * 3f, 20f);          // how far the valley sides blend into natural ground
            float reach = hw + (on == null ? valley : RecutReach);
            var surR = new PathRaster(water, reach, s.CellSpacing, on);
            var bedR = new PathRaster(deep, width * 2f, s.CellSpacing, on);
            world.ModifyHeights("River", surR.Min, surR.Max, (wx, wz, cur01) =>
            {
                if (!surR.TrySample(wx, wz, out float dist, out float surY)) return cur01;
                float curM = cur01 * maxH, target;
                float x = dist - hw + Tuck;
                if (x < 0f)
                {
                    // 0 on the deepest line, 1 at the shore, whichever side the deepest line is on
                    if (!bedR.TrySample(wx, wz, out float dd, out float bedY)) return cur01;
                    target = Mathf.Lerp(bedY, surY, Mathf.SmoothStep(0f, 1f, dd / (dd - x)));
                }
                else
                {
                    float bank = surY + BankHeight * Mathf.SmoothStep(0f, 1f, x / BankRun);
                    target = on == null
                        ? Mathf.Lerp(bank, curM, Mathf.SmoothStep(0f, 1f, x / valley))
                        : Mathf.Lerp(bank + Mathf.Max(0f, x - BankRun) * 0.5f, curM,
                            Mathf.SmoothStep(0f, 1f, (x - RecutReach + 12f) / 12f));
                }
                return Mathf.Min(curM, target) / maxH;
            }, delta);
        }

        /// No vegetation in the channel: grass up to the waterline, trees set back past the bank.
        static void KeepClear(List<Vector3> water, float width, Transform parent)
        {
            var centre = new List<Vector2>(water.Count);
            foreach (var p in water) centre.Add(new Vector2(p.x, p.z));
            VegetationClearings.Add(parent.gameObject, centre, width * 0.5f + Mathf.Max(4f, width * 0.5f), width * 0.5f + 0.3f);
        }

        /// The water itself; slightly wider than the channel so its edges tuck under the shore.
        /// Split at every fall: the stretch above ends at the lip, the next one starts in the pool.
        static void SpawnWater(List<Vector3> water, List<Vector2Int> falls, float width, FeatureMaterials mats, Transform parent)
        {
            int n = water.Count;
            var block = new MaterialPropertyBlock();
            block.SetFloat("_Width", width + 0.4f);
            int start = 0;
            for (int fi = 0; fi <= falls.Count; fi++)
            {
                int end = fi < falls.Count ? falls[fi].x : n - 1;
                if (end - start >= 1)
                {
                    var riverGo = RibbonMesh.SpawnChunked("River", water.GetRange(start, end - start + 1), width + 0.4f, 0f, 0.1f,
                        false, mats.Water, parent, false, false);
                    foreach (var r in riverGo.GetComponentsInChildren<MeshRenderer>()) r.SetPropertyBlock(block);
                }
                if (fi < falls.Count)
                {
                    int a = falls[fi].x;
                    SpawnWaterfall(water[a], water[a + 1], width, mats, parent);
                    start = a + 1;
                }
            }
        }

        const float FallSlope = 0.6f;     // ground steeper than this (rise / run, ~31 degrees) can become a waterfall
        const float MinFallDrop = 3f;     // ...if it drops at least this far in one go (metres)

        /// <summary>
        /// Finds the waterfalls along a river: runs of samples where the ground keeps dropping faster than FallSlope.
        /// Returns (lip index, bottom index) for every run whose total drop is at least MinFallDrop.
        /// </summary>
        static List<Vector2Int> FindFalls(float[] ground, float spacing)
        {
            int n = ground.Length;
            var m = (float[])ground.Clone();
            for (int i = 1; i < n; i++) m[i] = Mathf.Min(m[i], m[i - 1]);   // the water only goes down

            var falls = new List<Vector2Int>();
            float step = FallSlope * spacing;
            for (int i = 0; i < n - 1;)
            {
                if (m[i] - m[i + 1] <= step) { i++; continue; }
                int a = i;
                while (i < n - 1 && m[i] - m[i + 1] > step) i++;
                if (m[a] - m[i] >= MinFallDrop) falls.Add(new Vector2Int(a, i));
            }
            return falls;
        }

        /// <summary>
        /// Builds one waterfall from the lip down to the pool: a sheet that leaves the edge with the river's speed and
        /// curves down under gravity (a real fall is a parabola, not a slope), plus a cloud of mist where it lands.
        /// </summary>
        static void SpawnWaterfall(Vector3 lip, Vector3 pool, float width, FeatureMaterials mats, Transform parent)
        {
            float drop = lip.y - pool.y + 0.3f;                    // lands a little under the pool surface
            if (drop <= 0.5f) return;
            Vector3 dir = pool - lip; dir.y = 0f;
            float run = dir.magnitude;
            dir = run > 1e-4f ? dir / run : Vector3.forward;

            const float G = 9.81f;
            float time = Mathf.Sqrt(2f * drop / G);
            // fast enough to clear the cliff and land in the pool, never slower than a normal river
            float speed = Mathf.Max(2.5f, run * 1.1f / time);

            int steps = Mathf.Clamp(Mathf.CeilToInt(drop / 1.5f), 6, 24);
            var sheet = new List<Vector3>(steps + 1);
            for (int k = 0; k <= steps; k++)
            {
                float t = time * k / steps;
                sheet.Add(lip + dir * (speed * t) + Vector3.down * (0.5f * G * t * t));
            }

            float length = 0f;
            for (int k = 1; k < sheet.Count; k++) length += Vector3.Distance(sheet[k - 1], sheet[k]);

            var go = RibbonMesh.SpawnChunked("Waterfall", sheet, width * 0.9f, 0f, 1f, false, mats.Waterfall, parent, false, false);
            var block = new MaterialPropertyBlock();
            block.SetFloat("_Length", length);
            block.SetFloat("_StreakScale", Mathf.Max(4f, width * 1.5f));
            block.SetFloat("_Speed", Mathf.Lerp(3f, 9f, Mathf.InverseLerp(3f, 40f, drop)));   // taller falls look faster
            foreach (var r in go.GetComponentsInChildren<MeshRenderer>()) r.SetPropertyBlock(block);

            SpawnMist(sheet[sheet.Count - 1], dir, width, drop, go.transform);
        }

        /// <summary>Asserts FindFalls: a 10 m cliff is one fall, a gentle slope or a 2 m step is none.</summary>
        public static void SelfCheckFalls()
        {
            // flat 20, cliff down to 10 over two samples, flat 10
            var cliff = new float[] { 20, 20, 20, 15, 10, 10, 10 };
            var f = FindFalls(cliff, 3f);
            Debug.Assert(f.Count == 1 && f[0] == new Vector2Int(2, 4), "cliff should be one fall from 2 to 4");

            var gentle = new float[] { 20, 19.5f, 19, 18.5f, 18, 17.5f };   // 1:6 slope
            Debug.Assert(FindFalls(gentle, 3f).Count == 0, "gentle slope is not a fall");

            var step = new float[] { 10, 10, 8, 8 };                         // steep but only 2 m
            Debug.Assert(FindFalls(step, 3f).Count == 0, "small step is not a fall");

            // the bed must have clearly deeper and shallower places, and never rise above the water
            var d = BedDepths(200, 12f, 3f, 5f, new float[200]);
            float lo = float.MaxValue, hi = 0f;
            for (int i = 20; i < 180; i++) { lo = Mathf.Min(lo, d[i]); hi = Mathf.Max(hi, d[i]); }
            Debug.Assert(lo > 0.2f && hi > lo * 1.8f && d[0] == 0f, $"river depth should vary, got {lo:F2} to {hi:F2} m");
            Debug.Log("Waterfall self-check done (failed asserts above, if any).");
        }

        static Texture2D softDot;

        /// <summary>
        /// Spray and mist at the foot of a fall: soft white puffs thrown up and outward that drift and fade.
        /// Bigger, taller falls throw more and higher.
        /// </summary>
        static void SpawnMist(Vector3 at, Vector3 dir, float width, float drop, Transform parent)
        {
            var go = new GameObject("WaterfallMist");
            go.transform.SetParent(parent, false);
            go.transform.position = at;
            go.transform.rotation = Quaternion.LookRotation(dir);

            var ps = go.AddComponent<ParticleSystem>();
            ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);   // configure before it plays
            float power = Mathf.Clamp(drop / 10f, 0.4f, 3f);

            var main = ps.main;
            main.loop = true;
            main.startLifetime = new ParticleSystem.MinMaxCurve(1.5f, 3.5f);
            main.startSpeed = new ParticleSystem.MinMaxCurve(1f * power, 3.5f * power);
            main.startSize = new ParticleSystem.MinMaxCurve(0.6f * power, 2.2f * power);   // fine spray, not cotton balls
            main.startRotation = new ParticleSystem.MinMaxCurve(0f, Mathf.PI * 2f);
            main.startColor = new Color(1f, 1f, 1f, 0.18f);
            main.gravityModifier = 0.05f;                               // heavy spray sinks back slowly
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.maxParticles = 800;

            var em = ps.emission;
            em.rateOverTime = Mathf.Clamp(width * power * 14f, 30f, 300f);

            var shape = ps.shape;
            shape.shapeType = ParticleSystemShapeType.Box;
            shape.scale = new Vector3(width * 0.9f, 0.3f, 1.5f);
            shape.rotation = new Vector3(-60f, 0f, 0f);                 // thrown up and away from the cliff

            var size = ps.sizeOverLifetime;
            size.enabled = true;
            size.size = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.Linear(0f, 0.5f, 1f, 1.6f));   // mist spreads out

            var col = ps.colorOverLifetime;
            col.enabled = true;
            var grad = new Gradient();
            grad.SetKeys(
                new[] { new GradientColorKey(Color.white, 0f), new GradientColorKey(Color.white, 1f) },
                new[] { new GradientAlphaKey(0f, 0f), new GradientAlphaKey(1f, 0.15f), new GradientAlphaKey(0f, 1f) });
            col.color = grad;

            var noise = ps.noise;                                       // turbulent air above the pool
            noise.enabled = true;
            noise.strength = 0.6f;
            noise.frequency = 0.4f;

            if (softDot == null) softDot = MakeSoftDot();
            var pr = go.GetComponent<ParticleSystemRenderer>();
            // Sprites/Default is already kept in builds by this project (rain uses it)
            pr.sharedMaterial = new Material(Shader.Find("Sprites/Default")) { mainTexture = softDot };
            pr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            ps.Play();
        }

        /// <summary>Round, soft-edged white texture for mist particles (made once).</summary>
        static Texture2D MakeSoftDot()
        {
            const int N = 64;
            var tex = new Texture2D(N, N, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp, name = "MistDot" };
            var px = new Color32[N * N];
            for (int y = 0; y < N; y++)
                for (int x = 0; x < N; x++)
                {
                    float d = Vector2.Distance(new Vector2(x + 0.5f, y + 0.5f), new Vector2(N / 2f, N / 2f)) / (N / 2f);
                    float a = Mathf.Clamp01(1f - d);
                    px[y * N + x] = new Color32(255, 255, 255, (byte)(a * a * 255));
                }
            tex.SetPixels32(px);
            tex.Apply();
            return tex;
        }
    }
}