using System;
using System.Collections.Generic;
using RuntimeWorldBuilder.Runtime.World;
using RuntimeWorldBuilder.SO.Settings;
using UnityEngine;

namespace RuntimeWorldBuilder.Runtime.Features
{
    public enum RoadSurface { Path, Asphalt }

    [Serializable]
    public class RoadStyle
    {
        public float width = 8f;
        public float shoulder = 6f;            // minimum blend zone (the bank below normally reaches further)
        [Range(0.02f, 0.4f)] public float maxGrade = 0.12f;   // rise / run
        [Tooltip("Height of a bridge deck above the water. Low = an almost flat bridge from bank to bank.")]
        public float deckAboveWater = 1.6f;
        [Tooltip("Steepest climb onto a bridge (rise / run).")]
        [Range(0.03f, 0.2f)] public float maxBridgeGrade = 0.07f;
        public float deckThickness = 0.8f;

        [Header("Natural look")]
        [Tooltip("Embankment (fill) slope below the road: metres of run per 1 m of height. 3 = about 18 degrees.")]
        [Min(1f)] public float sideSlope = 3f;
        [Tooltip("Cut slope above the road: metres of run per 1 m of height. Real cuts are steeper than fills so they reach the hillside quickly. 2 = about 27 degrees.")]
        [Min(0.75f)] public float cutSlope = 3f;
        [Tooltip("Flat strip beside the asphalt before the bank starts.")]
        public float verge = 1.5f;
        [Tooltip("The road may dig at most this deep into the ground. Smaller = road follows the terrain, no trenches.")]
        public float maxCutDepth = 2f;
        [Tooltip("The road may rise at most this high above the ground (embankment).")]
        public float maxFillHeight = 1.5f;
        [Tooltip("Length of the rounded crest at the top of a bank (metres). 0 = sharp edge.")]
        public float crestRounding = 6f;
        [Tooltip("How softly a bank rounds into the natural ground where they meet (metres of height).")]
        public float toeRounding = 3f;
        [Tooltip("Steepest slope allowed anywhere around the road after it is built (degrees). Steeper ground slumps down like loose soil, so no walls or cliffs are left.")]
        [Range(20f, 60f)] public float maxBankAngle = 33f;

        [Header("Real-world layout")]
        [Tooltip("Route between the clicked points over the terrain, avoiding steep ground (winds along hillsides, switchbacks on mountains). Off = straight curve through the points.")]
        public bool followTerrain = true;
        [Tooltip("How hard the route tries to avoid steep ground. 0 = shortest path, 1 = normal, 3 = strongly prefers flat ground.")]
        [Range(0f, 3f)] public float slopeAvoidance = 1f;
        [Tooltip("No bend is tighter than this (metres). Mountain roads ~15, country roads ~30, highways 100+.")]
        [Min(5f)] public float minCurveRadius = 25f;

        [Header("Road surface")]
        [Tooltip("Path = a worn dirt track in the grass (the terrain's road layer shows through, no asphalt or lines). Asphalt = paved road with markings.")]
        public RoadSurface surface = RoadSurface.Path;
        [Tooltip("Cross fall from the centre line to the edges so rain drains off (0.02 = 2%).")]
        [Range(0f, 0.05f)] public float crown = 0.02f;
        [Tooltip("Largest tilt into a curve (0.06 = 6%). Limited further on wide roads so the inner edge stays above ground.")]
        [Range(0f, 0.1f)] public float maxBanking = 0.06f;
        [Tooltip("Height of the asphalt above the graded ground.")]
        public float surfaceThickness = 0.12f;
        [Tooltip("Extra tree-free distance beyond the verge (metres). Real roads keep a cleared strip.")]
        public float treeClearance = 2.5f;
    }

    public static class RoadBuilder
    {
        const float Spacing = 2f;

        /// Old entry point (used by FeaturePlacer). Roads are now editable features, see FeatureOps.
        public static bool Build(TerrainWorld world, TerrainSettings s, List<Vector2> control, RoadStyle st,
            FeatureMaterials mats, Transform parent)
            => FeatureOps.CreateRoad(world, s, control, st, mats, parent) != null;

        /// Carves the terrain and spawns the road meshes under parent.
        /// delta (optional) records every terrain sample the road changes, so it can be moved or deleted later.
        public static bool BuildInternal(TerrainWorld world, TerrainSettings s, List<Vector2> control, RoadStyle st,
            FeatureMaterials mats, Transform parent, HeightDelta delta = null)
        {
            var pts = st.followTerrain
                ? RoadRouter.Route(world, s, control, st, Spacing)
                : PathSpline.Sample(control, Spacing);
            float maxH = s.maxHeight, hw = st.width * 0.5f;
            Physics.SyncTransforms();                   // other roads and bridges are found by their colliders
            ReachLand(world, pts, st, maxH, parent);
            int n = pts.Count;
            if (n < 2) return false;

            // 1) terrain height + water detection along the path (water must already exist to be detected)
            var h = new float[n]; var lvl = new float[n]; var water = new bool[n];
            var wet = new bool[n];                      // over the water or right beside it: the road must stay above its level
            const float AboveShore = 0.5f;
            float lastH = 0f;
            for (int i = 0; i < n; i++)
            {
                if (world.TrySampleHeight01(pts[i].x, pts[i].y, out float h01)) lastH = h01 * maxH;
                h[i] = lastH;
                lvl[i] = float.MinValue;
                if (WaterRegistry.TryGet(pts[i].x, pts[i].y, hw + 1.5f, out float lv)) { water[i] = wet[i] = true; lvl[i] = lv; }
                else if (WaterRegistry.TryGet(pts[i].x, pts[i].y, hw + Mathf.Max(0f, st.verge) + 4f, out lv))
                {
                    // beside steep rapids the water next to the upper edge of the road stands higher than next to its middle
                    float side = hw + Mathf.Max(0f, st.verge);
                    foreach (var o in new[] { Vector2.up, Vector2.down, Vector2.left, Vector2.right })
                        if (WaterRegistry.TryGet(pts[i].x + o.x * side, pts[i].y + o.y * side, side, out float lo)) lv = Mathf.Max(lv, lo);
                    wet[i] = true; lvl[i] = lv + AboveShore - st.deckAboveWater;
                }
            }

            // bridge = water samples + 2 samples of landing on each bank
            var isB = new bool[n];
            for (int i = 0; i < n; i++)
                if (water[i]) for (int k = -2; k <= 2; k++) isB[Mathf.Clamp(i + k, 0, n - 1)] = true;

            // 2) road profile: smooth over land (light smoothing so the road still follows the ground)
            var y = (float[])h.Clone();
            for (int pass = 0; pass < 6; pass++)
            {
                var tmp = (float[])y.Clone();
                for (int i = 0; i < n; i++)
                {
                    if (isB[i]) continue;
                    float sum = 0f;
                    for (int k = -2; k <= 2; k++) sum += y[Mathf.Clamp(i + k, 0, n - 1)];
                    tmp[i] = sum / 5f;
                }
                y = tmp;
            }

            // bridges start as a straight line between the two banks; 2a raises them clear of the water
            for (int i = 0; i < n;)
            {
                if (!isB[i]) { i++; continue; }
                int a = i;
                while (i < n && isB[i]) i++;
                int b = i - 1;
                float ya = a > 0 ? y[a - 1] : h[a], yb = b < n - 1 ? y[b + 1] : h[b];
                for (int k = a; k <= b; k++) y[k] = Mathf.Lerp(ya, yb, (k - a + 1) / (float)(b - a + 2));
            }

            // grade limit, then keep the road close to the real ground (no deep trenches, no tall walls).
            // The clamp comes last, so where the terrain itself is steeper than maxGrade the road follows it.
            float g = st.maxGrade * Spacing;
            float cutMax = Mathf.Max(0f, st.maxCutDepth), fillMax = Mathf.Max(0f, st.maxFillHeight);
            for (int rep = 0; rep < 3; rep++)
            {
                for (int i = 1; i < n; i++) y[i] = Mathf.Clamp(y[i], y[i - 1] - g, y[i - 1] + g);
                for (int i = n - 2; i >= 0; i--) y[i] = Mathf.Clamp(y[i], y[i + 1] - g, y[i + 1] + g);
                for (int i = 0; i < n; i++)
                    if (!isB[i]) y[i] = Mathf.Clamp(y[i], h[i] - cutMax, h[i] + fillMax);

                // a final light smooth keeps the clamped profile from kinking
                var tmp = (float[])y.Clone();
                for (int i = 0; i < n; i++)
                {
                    if (isB[i]) continue;
                    float sum = 0f;
                    for (int k = -1; k <= 1; k++) sum += y[Mathf.Clamp(i + k, 0, n - 1)];
                    tmp[i] = Mathf.Clamp(sum / 3f, h[i] - cutMax, h[i] + fillMax);
                }
                y = tmp;
            }

            // vertical curves: the clamp above copies every terrain lump bigger than cut/fill into the road.
            // A long unclamped smooth (about 20 m each way) turns those into gentle crests and dips; the banks absorb
            // the small extra cut or fill, then the grade limit runs once more.
            for (int pass = 0; pass < 4; pass++)
            {
                var tmp = (float[])y.Clone();
                for (int i = 0; i < n; i++)
                {
                    float sum = 0f;
                    for (int k = -10; k <= 10; k++) sum += y[Mathf.Clamp(i + k, 0, n - 1)];
                    tmp[i] = sum / 21f;
                }
                y = tmp;
            }
            for (int i = 1; i < n; i++) y[i] = Mathf.Clamp(y[i], y[i - 1] - g, y[i - 1] + g);
            for (int i = n - 2; i >= 0; i--) y[i] = Mathf.Clamp(y[i], y[i + 1] - g, y[i + 1] + g);

            // 2a) junctions: where this road meets another road or bridge, it takes that surface's height,
            //     easing in over the approach so neither road is cut away or left floating
            var sink = new bool[n]; var onDeck = new bool[n]; var meets = new bool[n];
            const float Approach = 30f;
            int span = Mathf.CeilToInt(Approach / Spacing);
            var wgt = new float[n]; var target = new float[n];
            for (int i = 0; i < n; i++)
            {
                float other = OtherRoadY(pts[i], maxH, parent, out onDeck[i]);
                if (float.IsNaN(other)) continue;
                meets[i] = true;
                for (int k = -span; k <= span; k++)
                {
                    int j = i + k;
                    if (j < 0 || j >= n) continue;
                    float w = Mathf.SmoothStep(0f, 1f, 1f - Mathf.Abs(k) / (span + 1f));
                    if (w > wgt[j]) { wgt[j] = w; target[j] = other - (st.surfaceThickness - GroundBelowSurface); }
                    if (Mathf.Abs(k) <= 3) sink[j] = true;     // inside / at the edge of the other road
                }
            }
            for (int i = 0; i < n; i++) if (wgt[i] > 0f) y[i] = Mathf.Lerp(y[i], target[i], wgt[i]);

            // 2b) raise the road over the water with long, gentle ramps. This comes after the grade limit, which would
            //     otherwise pull the deck back down to the banks (and under a steep river). The ramps end where the road
            //     ends or meets another road, so a bridge never stops in the air.
            for (int i = 0; i < n; i++) if (onDeck[i]) wet[i] = false;      // the other bridge is already high enough
            meets[0] = meets[n - 1] = true;
            var lift = BridgeModel.Lift(y, lvl, wet, st.deckAboveWater, st.maxBridgeGrade, Spacing);
            BridgeModel.ComeDown(lift, wet, meets);
            for (int i = 0; i < n; i++) y[i] += lift[i];
            var bridgeRuns = ExtendBridges(isB, water, onDeck, lift, y, h);
            var toBridge = BridgeFade(isB);

            // 3) carve / fill terrain along land segments: flat road + verge, then a gentle bank
            //    that slopes at a fixed gradient (with a rounded crest) until it meets natural ground.
            var prof = new List<Vector3>(n);
            for (int i = 0; i < n; i++) prof.Add(new Vector3(pts[i].x, y[i], pts[i].y));

            var segOn = new bool[n - 1];
            for (int i = 0; i < n - 1; i++) segOn[i] = !isB[i] && !isB[i + 1] && !onDeck[i] && !onDeck[i + 1];

            float fillRun = Mathf.Max(1f, st.sideSlope), cutRun = Mathf.Max(0.75f, st.cutSlope);
            float flatHw = hw + Mathf.Max(0f, st.verge);
            float round = Mathf.Max(0f, st.crestRounding);
            float toe = Mathf.Max(0.01f, st.toeRounding);

            // rounded edge at the road, then a straight bank: height gained after x metres for a given run
            float Off(float x, float run)
            {
                float g = 1f / run;
                return round > 0.01f ? (x < round ? x * x / (2f * round) : x - round * 0.5f) * g : x * g;
            }

            // How far out do the banks have to go? Walk across the real ground on both sides of every sample
            // until the bank meets it. (The old code guessed from the centre line only, so on a hillside the bank
            // stopped short and left a vertical wall.)
            const float MaxReach = 45f, Fade = 10f;   // beyond this the settling pass (3b) shapes the slope
            float step = Mathf.Max(1f, s.CellSpacing);
            float reachSide = Mathf.Max(0.5f, st.shoulder);
            for (int i = 0; i < n; i += 2)
            {
                if (isB[i]) continue;
                Vector2 t = pts[Mathf.Min(i + 1, n - 1)] - pts[Mathf.Max(i - 1, 0)];
                if (t.sqrMagnitude < 1e-6f) continue;
                t.Normalize();
                var right = new Vector2(t.y, -t.x);
                float bed = y[i] - GroundBelowSurface;

                foreach (float side in new[] { -1f, 1f })
                {
                    float meet = MaxReach;
                    for (float x = 0f; x <= MaxReach; x += step)
                    {
                        Vector2 q = pts[i] + right * (side * (flatHw + x));
                        if (!world.TrySampleHeight01(q.x, q.y, out float g01)) { meet = x; break; }
                        float gm = g01 * maxH;
                        if (gm > bed + Off(x, cutRun)) continue;        // still cutting into the hill
                        if (gm < bed - Off(x, fillRun)) continue;       // still building the embankment
                        meet = x;
                        break;
                    }
                    reachSide = Mathf.Max(reachSide, st.verge + meet + toe * cutRun + 2f);
                }
            }
            reachSide = Mathf.Min(reachSide + Fade, MaxReach + Fade);
            float reach = hw + reachSide;

            var raster = new PathRaster(prof, reach, s.CellSpacing, segOn);
            var whole = bridgeRuns.Count > 0 ? new PathRaster(prof, reach, s.CellSpacing) : raster;     // land and bridges
            // the closest part of the road is a bridge, not a road on the ground
            bool AtBridge(float wx, float wz, float d, out float dWhole, out float yWhole)
                => whole.TrySample(wx, wz, out dWhole, out yWhole) && dWhole < d - 0.01f;
            var settle = new SettleGrid(world, s, raster);              // natural ground, before the road touches it
            var others = new RoadMask(raster, maxH, parent);            // other roads' beds and river channels: banks keep off
            world.ModifyHeights("Road", raster.Min, raster.Max, (wx, wz, cur01) =>
            {
                if (!raster.TrySample(wx, wz, out float d, out float roadY)) return cur01;
                float curM = cur01 * maxH;
                float bed = roadY - GroundBelowSurface;

                bool front = AtBridge(wx, wz, d, out float dw, out _);
                if (d <= flatHw && !front) return bed / maxH;           // road bed + verge: flat, just under the asphalt
                if (others.Has(wx, wz)) return cur01;                   // another road's bed or a river: leave it alone

                float x = d - flatHw;
                if (front)
                {
                    // under the first metres of a bridge the embankment ends in a short slope, so it never fills the river
                    if (curM > bed) return cur01;
                    x = Mathf.Max(x, Mathf.Sqrt(Mathf.Max(0f, d * d - dw * dw)) * fillRun / AbutmentRun);
                }
                float target = curM > bed
                    ? SmoothMin(curM, bed + Off(x, cutRun), toe)        // cut: bank rises from the road, rounds over at the top
                    : SmoothMax(curM, bed - Off(x, fillRun), toe);      // fill: embankment falls away, rounds into the toe

                // last few metres always hand back to the natural ground, so no edge can ever be a wall
                float fade = Mathf.SmoothStep(0f, 1f, (d - (reach - Fade)) / Fade);
                return Mathf.Lerp(target, curM, fade) / maxH;
            }, delta);

            // 3b) let the banks settle like real soil: nothing steeper than the angle of repose, no hard creases
            SettleBanks(world, s, settle, raster, others, flatHw, reach, st.maxBankAngle, delta);

            // 3c) no ground may stick up through a bridge deck
            if (bridgeRuns.Count > 0)
                world.ModifyHeights("Road", whole.Min, whole.Max, (wx, wz, cur01) =>
                {
                    if (!raster.TrySample(wx, wz, out float d, out _)) d = float.MaxValue;
                    if (!AtBridge(wx, wz, d, out float dw, out float deckY) || others.HasRoad(wx, wz)) return cur01;
                    if (dw > flatHw + 1f && others.Has(wx, wz)) return cur01;   // a steep river is higher than the deck further up: keep its banks
                    float top = deckY - 2f * GroundBelowSurface + Off(Mathf.Max(0f, dw - flatHw), cutRun);
                    float fade = Mathf.SmoothStep(0f, 1f, (dw - (reach - Fade)) / Fade);
                    return Mathf.Min(cur01, Mathf.Lerp(top / maxH, cur01, fade));
                }, delta);

            // 4) road surface: one continuous line over land and bridges, so markings and slope run on without a seam
            bool timber = st.surface == RoadSurface.Path;
            var line = new List<Vector3>(n);
            // at a junction this road sits a few mm under the other one, so the crossing shows one clean surface
            for (int k = 0; k < n; k++)
                line.Add(prof[k] + Vector3.up * (st.surfaceThickness - GroundBelowSurface - (sink[k] ? JunctionSink : 0f)));
            var bank = Banking(line, st);
            for (int k = 0; k < n; k++) bank[k] *= toBridge[k];         // decks are level from side to side

            float dist = 0f; int part = 0, next = 0;
            foreach (var run in bridgeRuns)
            {
                int a = Mathf.Max(run.x - 1, 0), b = Mathf.Min(run.y + 1, n - 1);
                Land(next, a);
                // 5) the bridge: starts on the last sample of road and ends on the next one
                SpawnBridge(a, b);
                next = b;
            }
            Land(next, n - 1);

            // road surface on the ground, samples a..b
            void Land(int a, int b)
            {
                if (b <= a) return;
                var surf = SpawnSurface(line, bank, a, b, st, "Road", SkirtWidth, mats.Road, parent, ref dist, ref part);
                // a path keeps the mesh only for its colliders (walking, junction detection); the painted dirt is the look
                if (timber) foreach (var mr in surf.GetComponentsInChildren<MeshRenderer>()) mr.enabled = false;
            }

            // driving surface plus the bridge model under and beside it
            void SpawnBridge(int a, int b)
            {
                var go = new GameObject("Bridge");
                go.transform.SetParent(parent, false);
                int deckPart = 0, ra = a, rb = b;
                Mesh planks = null;
                if (timber)
                    planks = BuildSurface(line, new float[n], hw, 0f, st.width, st.surfaceThickness, 0.05f, a, b + 1, ref dist);
                else
                    SpawnSurface(line, bank, a, b, st, "BridgeDeck", 0.05f, mats.Road, go.transform, ref dist, ref deckPart);

                // guard rails reach a few metres onto the banks, but never across another road
                while (ra > 0 && a - ra < 4 && !sink[ra - 1]) ra--;
                while (rb < n - 1 && rb - b < 4 && !sink[rb + 1]) rb++;
                BridgeModel.Spawn(new BridgeModel.Input
                {
                    Line = line, From = a, To = b, RailFrom = ra, RailTo = rb,
                    Width = st.width, Depth = st.deckThickness, EdgeDrop = Mathf.Max(0f, st.crown) * hw,
                    Ground = (x, z) => world.TrySampleHeight01(x, z, out float g01) ? g01 * maxH : 0f,
                }, timber, planks, mats, go.transform);
                go.AddComponent<BridgeSpan>().Set(line, a, b, hw);
            }

            // 4b) keep the road corridor free of trees (out to the verge) and grass (on the asphalt). The terrain edit
            //     above already queued the chunks for regrowth, which will respect this clearing.
            VegetationClearings.Add(parent.gameObject, pts, hw + Mathf.Max(0f, st.verge) + st.treeClearance, hw + 0.5f);
            return true;
        }

        /// A road that ends in the water, or right behind a bridge, is carried on straight ahead to firm ground: there has to
        /// be room to come down from the bridge. If there is no land ahead (a lake), it ends at the shore instead.
        static void ReachLand(TerrainWorld world, List<Vector2> pts, RoadStyle st, float maxH, Transform self)
        {
            const float RunOut = 30f, Farthest = 120f;
            float margin = st.width * 0.5f + 1.5f;
            for (int end = 0; end < 2; end++)
            {
                pts.Reverse();                                  // handles the start first, then the end
                int last = pts.Count - 1, near = Mathf.CeilToInt(RunOut / Spacing);
                int wetAt = -1;
                for (int i = last; i >= Mathf.Max(0, last - near) && wetAt < 0; i--)
                    if (WaterRegistry.TryGet(pts[i].x, pts[i].y, margin, out _)) wetAt = i;
                if (wetAt < 0 || last < 2 || !float.IsNaN(OtherRoadY(pts[last], maxH, self, out _))) continue;

                Vector2 dir = (pts[last] - pts[last - 2]).normalized;
                float dry = (last - wetAt) * Spacing;
                for (float d = 0f; dry < RunOut && d < Farthest; d += Spacing)
                {
                    Vector2 p = pts[pts.Count - 1] + dir * Spacing;
                    if (!world.TrySampleHeight01(p.x, p.y, out _)) break;
                    dry = WaterRegistry.TryGet(p.x, p.y, margin, out _) ? 0f : dry + Spacing;
                    pts.Add(p);
                    if (!float.IsNaN(OtherRoadY(p, maxH, self, out _))) break;      // joins another road
                }
                if (dry > 0f) continue;

                int shore = pts.Count - 1;
                while (shore > 0 && WaterRegistry.TryGet(pts[shore].x, pts[shore].y, margin + 4f, out _)) shore--;
                if (shore >= 2) pts.RemoveRange(shore + 1, pts.Count - shore - 1);
            }
        }

        /// Decides where the raised road stands on a bridge and where on an embankment, and returns the bridges
        /// (first and last sample). A bridge continues past the water until an embankment fits between it and the shore.
        /// Where another road's bridge already carries the road (onDeck), no second one is built.
        static List<Vector2Int> ExtendBridges(bool[] isB, bool[] water, bool[] onDeck, float[] lift, float[] y, float[] ground)
        {
            const float MaxEmbankment = 4f, Landing = 4f;
            const int MinLandGap = 8;               // samples: a shorter piece of land between two bridges is bridged too
            int n = isB.Length;
            var toWater = new float[n];
            float run = 1e6f;
            for (int i = 0; i < n; i++) { run = water[i] ? 0f : run + Spacing; toWater[i] = run; }
            run = 1e6f;
            for (int i = n - 1; i >= 0; i--) { run = water[i] ? 0f : run + Spacing; toWater[i] = Mathf.Min(toWater[i], run); }

            for (int i = 0; i < n; i++)
            {
                float fill = y[i] - ground[i];
                if (lift[i] > 0.01f && (fill > MaxEmbankment || toWater[i] < Landing + AbutmentRun * Mathf.Max(0f, fill))) isB[i] = true;
                if (onDeck[i]) isB[i] = false;
            }

            var runs = new List<Vector2Int>();
            for (int i = 0; i < n; i++)
            {
                if (!isB[i]) continue;
                int a = i;
                while (i + 1 < n && isB[i + 1]) i++;
                if (runs.Count > 0 && a - runs[runs.Count - 1].y <= MinLandGap &&
                    System.Array.IndexOf(onDeck, true, runs[runs.Count - 1].y, a - runs[runs.Count - 1].y) < 0)
                {
                    for (int k = runs[runs.Count - 1].y; k < a; k++) isB[k] = true;
                    runs[runs.Count - 1] = new Vector2Int(runs[runs.Count - 1].x, i);
                }
                else runs.Add(new Vector2Int(a, i));
            }
            return runs;
        }

        /// 0 on a bridge, easing to 1 about 16 m away from it.
        static float[] BridgeFade(bool[] isB)
        {
            const float Samples = 8f;
            int n = isB.Length;
            var f = new float[n];
            float d = Samples;
            for (int i = 0; i < n; i++) { d = isB[i] ? -1f : d + 1f; f[i] = d; }
            d = Samples;
            for (int i = n - 1; i >= 0; i--)
            {
                d = isB[i] ? -1f : d + 1f;
                f[i] = Mathf.SmoothStep(0f, 1f, Mathf.Min(f[i], d) / Samples);
            }
            return f;
        }

        const float AbutmentRun = 1.5f;             // metres of run per metre of height where an embankment ends at a bridge
        const float JunctionSink = 0.04f;
        static readonly RaycastHit[] hitBuf = new RaycastHit[16];

        /// Height of the highest OTHER road or bridge surface straight below p, or NaN if there is none; deck = it is a bridge.
        /// Surface meshes are named "Road_n" / "BridgeDeck..." and carry colliders; self is this road's own parent.
        static float OtherRoadY(Vector2 p, float maxH, Transform self, out bool deck)
        {
            deck = false;
            int c = Physics.RaycastNonAlloc(new Vector3(p.x, maxH + 100f, p.y), Vector3.down, hitBuf, maxH + 400f,
                ~0, QueryTriggerInteraction.Ignore);
            float best = float.NaN;
            for (int k = 0; k < c; k++)
            {
                var col = hitBuf[k].collider;
                bool bridge = col.name.StartsWith("BridgeDeck");
                if (!(bridge || col.name.StartsWith("Road_")) || col.transform.IsChildOf(self)) continue;
                if (float.IsNaN(best) || hitBuf[k].point.y > best) { best = hitBuf[k].point.y; deck = bridge; }
            }
            return best;
        }

        /// Coarse (3 m) mask of where other roads, rivers and lakes lie inside this road's work area, grown by one cell to
        /// cover skirts and shores. Banks and soil settling skip those cells, so building near a road never undermines it,
        /// and a river keeps its banks: without them its water would stand above the ground.
        sealed class RoadMask
        {
            readonly Vector2 min; readonly int w, h; readonly float sp = 3f;
            readonly byte[] on; readonly bool any;               // 0 free, 1 water, 2 road
            const float Shore = 4f;

            public RoadMask(PathRaster raster, float maxH, Transform self)
            {
                // settling soil spreads beyond the banks, so water is looked for in that margin as well
                min = raster.Min - Vector2.one * SettleGrid.Margin;
                w = Mathf.CeilToInt((raster.Max.x + SettleGrid.Margin - min.x) / sp) + 1;
                h = Mathf.CeilToInt((raster.Max.y + SettleGrid.Margin - min.y) / sp) + 1;
                var hitCell = new byte[w * h];
                for (int z = 0; z < h; z++)
                    for (int x = 0; x < w; x++)
                    {
                        float wx = min.x + x * sp, wz = min.y + z * sp;
                        if (!raster.TrySample(wx, wz, out _, out _)) continue;     // a ray for every cell of a long road is slow
                        if (!float.IsNaN(OtherRoadY(new Vector2(wx, wz), maxH, self, out _))) { hitCell[z * w + x] = 2; any = true; }
                    }
                foreach (var c in WaterRegistry.Circles())
                {
                    float r = c.z + Shore;
                    int x0 = Mathf.Max(0, Mathf.CeilToInt((c.x - r - min.x) / sp)), x1 = Mathf.Min(w - 1, Mathf.FloorToInt((c.x + r - min.x) / sp));
                    int z0 = Mathf.Max(0, Mathf.CeilToInt((c.y - r - min.y) / sp)), z1 = Mathf.Min(h - 1, Mathf.FloorToInt((c.y + r - min.y) / sp));
                    for (int z = z0; z <= z1; z++)
                        for (int x = x0; x <= x1; x++)
                        {
                            float dx = min.x + x * sp - c.x, dz = min.y + z * sp - c.y;
                            if (dx * dx + dz * dz > r * r || hitCell[z * w + x] != 0) continue;
                            hitCell[z * w + x] = 1; any = true;
                        }
                }
                if (!any) return;
                on = new byte[w * h];
                for (int z = 0; z < h; z++)
                    for (int x = 0; x < w; x++)
                    {
                        byte what = hitCell[z * w + x];
                        if (what == 0) continue;
                        for (int dz = -1; dz <= 1; dz++)
                            for (int dx = -1; dx <= 1; dx++)
                            {
                                int nx = x + dx, nz = z + dz;
                                if (nx >= 0 && nz >= 0 && nx < w && nz < h && on[nz * w + nx] < what) on[nz * w + nx] = what;
                            }
                    }
            }

            /// True if (wx, wz) lies under or right beside another road or water.
            public bool Has(float wx, float wz) => At(wx, wz) > 0;
            /// Same, other roads only.
            public bool HasRoad(float wx, float wz) => At(wx, wz) == 2;

            int At(float wx, float wz)
            {
                if (!any) return 0;
                int x = Mathf.RoundToInt((wx - min.x) / sp), z = Mathf.RoundToInt((wz - min.y) / sp);
                return x >= 0 && z >= 0 && x < w && z < h ? on[z * w + x] : 0;
            }
        }

        /// Coarse grid around the road (soil does not need 1 m detail); remembers the natural ground before the carve.
        sealed class SettleGrid
        {
            public readonly Vector2 Min, Max;
            public readonly int W, H;
            public readonly float Sp;
            public readonly float[] Natural;
            public const float Margin = 40f;                           // room for a slumped bank to spread out
            public readonly bool Valid;

            public SettleGrid(TerrainWorld world, TerrainSettings s, PathRaster raster)
            {
                Sp = Mathf.Max(s.CellSpacing, 3f);
                int pad = Mathf.CeilToInt(Margin / Sp);
                Min = raster.Min - Vector2.one * (pad * Sp);
                Max = raster.Max + Vector2.one * (pad * Sp);
                W = Mathf.RoundToInt((Max.x - Min.x) / Sp) + 1;
                H = Mathf.RoundToInt((Max.y - Min.y) / Sp) + 1;
                Valid = (long)W * H <= 2_500_000;
                if (!Valid) return;
                Natural = new float[W * H];
                for (int z = 0; z < H; z++)
                    for (int x = 0; x < W; x++)
                        Natural[z * W + x] = world.TrySampleHeight01(Min.x + x * Sp, Min.y + z * Sp, out float h01)
                            ? h01 * s.maxHeight : float.NaN;
            }
        }

        /// Works on a coarse copy of the heights around the road: any slope the road made steeper than maxAngle
        /// slumps (height moves from the high cell to the low one, like soil settling), then the reshaped ground gets a
        /// light blur to remove creases. Ground that was already steep before the road keeps its natural steepness,
        /// and the road bed itself never moves. The change is blended back onto the fine terrain.
        static void SettleBanks(TerrainWorld world, TerrainSettings s, SettleGrid g, PathRaster raster, RoadMask others,
            float flatHw, float reach, float maxAngle, HeightDelta delta)
        {
            if (!g.Valid) return;
            float maxH = s.maxHeight, sp = g.Sp;
            Vector2 min = g.Min, max = g.Max;
            int w = g.W, h = g.H;

            int n = w * h;
            var H = new float[n];
            var orig = new float[n];
            var free = new bool[n];        // may change
            var shaped = new bool[n];      // inside the road's bank zone: gets the crease blur
            for (int z = 0; z < h; z++)
                for (int x = 0; x < w; x++)
                {
                    int i = z * w + x;
                    float wx = min.x + x * sp, wz = min.y + z * sp;
                    if (float.IsNaN(g.Natural[i]) || !world.TrySampleHeight01(wx, wz, out float h01)) continue;
                    H[i] = orig[i] = h01 * maxH;
                    bool near = raster.TrySample(wx, wz, out float d, out _);
                    free[i] = (!near || d > flatHw + sp) && !others.Has(wx, wz);   // road beds (this one's and others') stay put
                    shaped[i] = near && d > flatHw && d < reach;
                }

            // edge cells of the grid are the link to the untouched world: keep them fixed
            for (int x = 0; x < w; x++) { free[x] = false; free[(h - 1) * w + x] = false; }
            for (int z = 0; z < h; z++) { free[z * w] = false; free[z * w + w - 1] = false; }

            // 1) slump: talus relaxation. Only cells next to a change are revisited, so flat ground costs nothing.
            float lim = Mathf.Tan(Mathf.Clamp(maxAngle, 15f, 70f) * Mathf.Deg2Rad) * sp;
            float limD = lim * 1.41421356f;
            var active = new List<int>(n / 8);
            var next = new List<int>(n / 8);
            var stamp = new int[n];
            for (int z = 1; z < h - 1; z++)
                for (int x = 1; x < w - 1; x++)
                    if (!float.IsNaN(g.Natural[z * w + x])) active.Add(z * w + x);

            int[] nb = { 1, -1, w, -w, w + 1, w - 1, -w + 1, -w - 1 };
            for (int iter = 1; iter <= 500 && active.Count > 0; iter++)
            {
                next.Clear();
                foreach (int i in active)
                {
                    bool moved = false;
                    for (int k = 0; k < 8; k++)
                    {
                        int j = i + nb[k];
                        if (j < 0 || j >= n) continue;
                        if (float.IsNaN(g.Natural[j])) continue;          // outside the terrain
                        float natural = Mathf.Abs(g.Natural[i] - g.Natural[j]) + 0.05f;
                        if (Relax(H, free, i, j, Mathf.Max(k < 4 ? lim : limD, natural)) > 0.02f) moved = true;
                    }
                    if (!moved) continue;
                    for (int k = 0; k < 8; k++)
                    {
                        int j = i + nb[k];
                        if (j < w || j >= n - w || stamp[j] == iter || float.IsNaN(g.Natural[j])) continue;
                        stamp[j] = iter;
                        next.Add(j);
                    }
                    if (stamp[i] != iter) { stamp[i] = iter; next.Add(i); }
                }
                (active, next) = (next, active);
            }

            // 2) soften creases where the banks meet the road edge and the natural ground
            var changedBySlump = new bool[n];
            for (int i = 0; i < n; i++) changedBySlump[i] = Mathf.Abs(H[i] - orig[i]) > 0.01f;
            var tmp = new float[n];
            for (int pass = 0; pass < 3; pass++)
            {
                System.Array.Copy(H, tmp, n);
                for (int z = 1; z < h - 1; z++)
                    for (int x = 1; x < w - 1; x++)
                    {
                        int i = z * w + x;
                        if (!free[i] || !(shaped[i] || changedBySlump[i])) continue;
                        float sum = H[i] * 4f
                            + (H[i - 1] + H[i + 1] + H[i - w] + H[i + w]) * 2f
                            + H[i - w - 1] + H[i - w + 1] + H[i + w - 1] + H[i + w + 1];
                        tmp[i] = sum / 16f;
                    }
                System.Array.Copy(tmp, H, n);
            }

            // change per coarse cell, applied to the fine terrain with bilinear interpolation
            var D = new float[n];
            bool any = false;
            for (int i = 0; i < n; i++) { D[i] = H[i] - orig[i]; if (Mathf.Abs(D[i]) > 0.005f) any = true; }
            if (!any) return;

            world.ModifyHeights("Road", min, max, (wx, wz, cur01) =>
            {
                if (raster.TrySample(wx, wz, out float d, out _) && d <= flatHw) return cur01;   // never the road bed
                if (others.Has(wx, wz)) return cur01;                                          // nor another road's
                float fx = (wx - min.x) / sp, fz = (wz - min.y) / sp;
                int x0 = Mathf.FloorToInt(fx), z0 = Mathf.FloorToInt(fz);
                if (x0 < 0 || z0 < 0 || x0 >= w - 1 || z0 >= h - 1) return cur01;
                float tx = fx - x0, tz = fz - z0;
                int i = z0 * w + x0;
                float dv = Mathf.Lerp(Mathf.Lerp(D[i], D[i + 1], tx), Mathf.Lerp(D[i + w], D[i + w + 1], tx), tz);
                if (Mathf.Abs(dv) < 0.005f) return cur01;

                // Small changes keep the fine ground detail (add the change). Where the soil really moved, use the
                // settled surface itself: adding a smooth change to a step narrower than a grid cell keeps the step.
                float surface = Mathf.Lerp(Mathf.Lerp(H[i], H[i + 1], tx), Mathf.Lerp(H[i + w], H[i + w + 1], tx), tz);
                float take = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.05f, 0.6f, Mathf.Abs(dv)));
                return Mathf.Lerp(cur01 * maxH + dv, surface, take) / maxH;
            }, delta);
        }

        /// Moves height from the higher to the lower of two cells until their difference is within lim.
        static float Relax(float[] H, bool[] free, int a, int b, float lim)
        {
            float diff = H[a] - H[b];
            float excess = Mathf.Abs(diff) - lim;
            if (excess <= 0f) return 0f;
            bool fa = free[a], fb = free[b];
            if (!fa && !fb) return 0f;

            float move = excess * (fa && fb ? 0.5f : 1f) * 0.9f;     // a bit under-relaxed: stable
            float sign = Mathf.Sign(diff);
            if (fa) H[a] -= sign * move;
            if (fb) H[b] += sign * move;
            return excess;
        }

        static float SmoothMin(float a, float b, float k)
        {
            float h = Mathf.Max(k - Mathf.Abs(a - b), 0f) / k;
            return Mathf.Min(a, b) - h * h * k * 0.25f;
        }

        static float SmoothMax(float a, float b, float k) => -SmoothMin(-a, -b, k);

        // ---------------------------------------------------------------- road surface mesh
        const float GroundBelowSurface = 0.1f;   // the graded bed sits this far under the road's design line
        const float SkirtWidth = 0.9f, SkirtBelowGround = 0.15f;
        const int SamplesPerMesh = 48;

        /// Sideways tilt at every sample: in curves the whole section leans toward the inside, easing in and out.
        static float[] Banking(List<Vector3> c, RoadStyle st)
        {
            int n = c.Count;
            float maxBank = Mathf.Max(0f, st.maxBanking);
            float radius = Mathf.Max(5f, st.minCurveRadius);

            // banking from curvature: full bank at the minimum radius, none on straights, smoothed along the road
            var k = RoadRouter.Curvature(c);
            var bank = new float[n];
            for (int i = 0; i < n; i++) bank[i] = Mathf.Clamp(k[i] * radius, -1f, 1f) * maxBank;
            for (int pass = 0; pass < 4; pass++)
            {
                var tmp = (float[])bank.Clone();
                for (int i = 0; i < n; i++)
                {
                    float sum = 0f;
                    for (int j = -3; j <= 3; j++) sum += bank[Mathf.Clamp(i + j, 0, n - 1)];
                    tmp[i] = sum / 7f;
                }
                bank = tmp;
            }
            return bank;
        }

        /// Spawns the paved surface over samples a..b of the road, in pieces the camera can cull.
        /// Cross-section per sample, left to right: skirt, edge, centre, edge, skirt.
        /// The centre is crowned so the surface drains to both sides. The skirts run down into the ground so the
        /// edges never float or show a gap on uneven terrain. dist and part carry on from one stretch to the next.
        static GameObject SpawnSurface(List<Vector3> c, float[] bank, int a, int b, RoadStyle st, string name, float skirt,
            Material mat, Transform parent, ref float dist, ref int part)
        {
            var group = new GameObject(name);
            group.transform.SetParent(parent, false);
            for (int start = a; start < b; start += SamplesPerMesh - 1)
            {
                int end = Mathf.Min(start + SamplesPerMesh, b + 1);
                var mesh = BuildSurface(c, bank, st.width * 0.5f, Mathf.Max(0f, st.crown), st.width, st.surfaceThickness, skirt,
                    start, end, ref dist);
                mesh.name = name + "_" + part++;
                RibbonMesh.Spawn(mesh.name, mesh, mat, group.transform, true, false);
            }
            return group;
        }

        static Mesh BuildSurface(List<Vector3> c, float[] bank, float hw, float crown, float width, float thickness,
            float skirt, int from, int to, ref float dist)
        {
            const int Cols = 5;
            int n = to - from;
            var v = new Vector3[n * Cols];
            var uv = new Vector2[n * Cols];
            // u across the asphalt texture; skirts reuse the edge texels
            float[] us = { 0f, 0f, 0.5f, 1f, 1f };
            float uvPerMeter = 1f / Mathf.Max(1f, width);     // keep the texture square: one tile per road width

            for (int i = 0; i < n; i++)
            {
                int g = from + i;
                Vector3 t = c[Mathf.Min(g + 1, c.Count - 1)] - c[Mathf.Max(g - 1, 0)];
                t.y = 0f;
                t = t.sqrMagnitude < 1e-6f ? Vector3.forward : t.normalized;
                Vector3 right = new Vector3(t.z, 0f, -t.x);
                if (i > 0) dist += Vector3.Distance(c[g], c[g - 1]);

                // bank > 0 = curve to the left: left (inner) edge goes down, right (outer) edge goes up
                float b = bank[g];
                float inner = -Mathf.Max(crown, Mathf.Abs(b));
                float outer = Mathf.Abs(b) <= crown ? 2f * Mathf.Abs(b) - crown : Mathf.Abs(b);
                float leftFall = b >= 0f ? inner : outer;
                float rightFall = b >= 0f ? outer : inner;

                // like a real road, banking raises the outer edge: the low edge never drops more than the crown,
                // so it cannot sink into the graded bed
                float lift = Mathf.Max(0f, -Mathf.Min(leftFall, rightFall) - crown) * hw;

                Vector3 centre = c[g] + Vector3.up * lift;
                Vector3 le = centre - right * hw + Vector3.up * (leftFall * hw);
                Vector3 re = centre + right * hw + Vector3.up * (rightFall * hw);

                // skirts are anchored to the ground (not the edge), so a raised outer edge is still closed off
                float skirtY = c[g].y - thickness - SkirtBelowGround;
                Vector3 ls = le - right * skirt; ls.y = skirtY;
                Vector3 rs = re + right * skirt; rs.y = skirtY;

                int o = i * Cols;
                v[o] = ls; v[o + 1] = le; v[o + 2] = centre; v[o + 3] = re; v[o + 4] = rs;
                float vv = dist * uvPerMeter;
                for (int j = 0; j < Cols; j++) uv[o + j] = new Vector2(us[j], vv);
            }

            var tri = new int[(n - 1) * (Cols - 1) * 6];
            int ti = 0;
            for (int i = 0; i < n - 1; i++)
                for (int j = 0; j < Cols - 1; j++)
                {
                    int a = i * Cols + j, b = a + 1, c2 = a + Cols, d = c2 + 1;
                    tri[ti++] = a; tri[ti++] = c2; tri[ti++] = b;
                    tri[ti++] = b; tri[ti++] = c2; tri[ti++] = d;
                }

            var m = new Mesh { name = "RoadSurface" };
            m.vertices = v; m.uv = uv; m.triangles = tri;
            m.RecalculateNormals(); m.RecalculateBounds(); m.RecalculateTangents();
            return m;
        }
    }
}