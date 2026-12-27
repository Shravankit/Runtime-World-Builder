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
            if (water == null) return null;

            var data = new RiverData { HalfWidth = width * 0.5f };
            data.Points.AddRange(water);
            WaterRegistry.Add(data);
            return data;
        }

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

            float valley = Mathf.Max(width * 3f, 20f);          // how far the valley sides blend into natural ground
            float d0 = Mathf.Min(depth, width * 0.2f);          // real rivers are shallow compared to their width
            int taperN = Mathf.Max(3, Mathf.CeilToInt(Mathf.Max(width * 2f, 20f) / Spacing));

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

            // 2) water level: never higher than the lower of the two banks, so it can never float
            float Ground(Vector2 p, float fallback) =>
                world.TrySampleHeight01(p.x, p.y, out float h) ? h * maxH : fallback;

            var surf = new float[n];
            for (int i = 0; i < n; i++)
            {
                Vector2 t = pts[Mathf.Min(i + 1, n - 1)] - pts[Mathf.Max(i - 1, 0)];
                t = t.sqrMagnitude < 1e-6f ? Vector2.up : t.normalized;
                var nrm = new Vector2(-t.y, t.x);
                float c = Ground(pts[i], 0f);
                float l = Ground(pts[i] + nrm * hw * 1.15f, c), r = Ground(pts[i] - nrm * hw * 1.15f, c);
                surf[i] = Mathf.Min(c, Mathf.Min(l, r)) - 0.15f;
            }
            var orig = (float[])surf.Clone();

            // 2a) waterfalls: wherever the ground drops steeply and far enough, the river keeps its level up to a lip
            //     and falls. Smoothing must not cross a fall, or the cliff turns into a long ramp of water.
            var falls = FindFalls(orig, Spacing);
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

            // 3) bed and water-surface polylines (bed rises to the surface at both ends)
            var bed = new List<Vector3>(n);
            var water = new List<Vector3>(n);
            for (int i = 0; i < n; i++)
            {
                float f = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(Mathf.Min(i, n - 1 - i) / (float)taperN));
                bed.Add(new Vector3(pts[i].x, surf[i] - d0 * f, pts[i].y));
                water.Add(new Vector3(pts[i].x, surf[i], pts[i].y));
            }

            // plunge pools: falling water digs a deep hole where it lands
            foreach (var f in falls)
            {
                float drop = surf[f.x] - surf[f.x + 1];
                float extra = Mathf.Min(drop * 0.25f, 4f);
                for (int i = f.x + 1; i <= Mathf.Min(f.y + 2, n - 1); i++)
                {
                    float k = i <= f.y ? 1f : 0.5f;                // eases back up after the pool
                    bed[i] -= Vector3.up * extra * k;
                }
            }

            // 4) carve ONLY (no raised banks): flat bed -> shoreline exactly at hw -> valley blend into natural ground
            float reach = hw + valley;
            var bedR = new PathRaster(bed, reach, s.CellSpacing);
            var surR = new PathRaster(water, reach, s.CellSpacing);
            float inner = hw * 0.5f;
            world.ModifyHeights("River", bedR.Min, bedR.Max, (wx, wz, cur01) =>
            {
                if (!bedR.TrySample(wx, wz, out float d, out float bedY)) return cur01;
                surR.TrySample(wx, wz, out _, out float surY);
                float curM = cur01 * maxH, target;
                if (d <= inner) target = bedY;
                else if (d <= hw) target = Mathf.Lerp(bedY, surY, Mathf.SmoothStep(0f, 1f, (d - inner) / (hw - inner)));
                else target = Mathf.Lerp(surY, curM, Mathf.SmoothStep(0f, 1f, (d - hw) / valley));
                return Mathf.Min(curM, target) / maxH;
            }, delta);

            // 4b) keep vegetation out of the channel: grass up to the waterline, trees set back past the bank
            var centre = new List<Vector2>(n);
            foreach (var p in water) centre.Add(new Vector2(p.x, p.z));
            VegetationClearings.Add(parent.gameObject, centre, hw + Mathf.Max(4f, width * 0.5f), hw + 0.3f);

            // 5) water ribbon; slightly wider than the channel so its edges tuck under the shore.
            //    Split at every fall: the stretch above ends at the lip, the next one starts in the pool.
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

            return water;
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