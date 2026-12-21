using System.Collections.Generic;
using RuntimeWorldBuilder.Runtime.World;
using RuntimeWorldBuilder.SO.Settings;
using UnityEngine;

namespace RuntimeWorldBuilder.Runtime.Features
{
    /// Lays a road out the way an engineer would: between each pair of clicked points it finds the cheapest
    /// route over the terrain, where steep ground costs a lot and water costs a little extra. Roads therefore
    /// wind along hillsides, follow valleys and switch back on mountains instead of going straight up.
    /// The route is then simplified and eased so no curve is tighter than the style's minimum radius.
    public static class RoadRouter
    {
        const int MaxCells = 360_000;          // per segment; bigger areas use coarser cells

        // 16 directions: 8 neighbours + 8 "knight" moves, so routes are not stuck at 45 degree angles
        static readonly Vector2Int[] Dirs =
        {
            new(1, 0), new(-1, 0), new(0, 1), new(0, -1),
            new(1, 1), new(1, -1), new(-1, 1), new(-1, -1),
            new(2, 1), new(2, -1), new(-2, 1), new(-2, -1),
            new(1, 2), new(1, -2), new(-1, 2), new(-1, -2),
        };

        /// Returns the road centre line, evenly sampled every `spacing` metres. It passes through (or very close to)
        /// every clicked control point.
        public static List<Vector2> Route(TerrainWorld world, TerrainSettings s, IList<Vector2> control, RoadStyle st, float spacing)
        {
            if (control.Count < 2) return new List<Vector2>(control);

            float cell = Mathf.Max(3f, s.CellSpacing);
            var rough = new List<Vector2> { control[0] };
            for (int i = 0; i < control.Count - 1; i++)
            {
                var seg = RouteSegment(world, s, control[i], control[i + 1], st, cell);
                for (int k = 1; k < seg.Count; k++) rough.Add(seg[k]);   // seg[0] == previous end
            }

            // drop the grid staircase but keep the shape of the route
            var simple = Simplify(rough, cell * 0.8f);
            var line = PathSpline.Sample(simple, spacing);
            EaseCurves(line, Mathf.Max(st.minCurveRadius, st.width), spacing);
            return PathSpline.Sample(line, spacing);
        }

        // ------------------------------------------------------------------ A* over a height grid
        static List<Vector2> RouteSegment(TerrainWorld world, TerrainSettings s, Vector2 a, Vector2 b, RoadStyle st, float cell)
        {
            float dist = Vector2.Distance(a, b);
            if (dist < cell * 4f) return new List<Vector2> { a, b };

            // search corridor: room to detour sideways, but bounded
            float margin = Mathf.Clamp(dist * 0.6f, 60f, 500f);
            Vector2 min = Vector2.Min(a, b) - Vector2.one * margin;
            Vector2 max = Vector2.Max(a, b) + Vector2.one * margin;
            int w = Mathf.CeilToInt((max.x - min.x) / cell) + 1;
            int h = Mathf.CeilToInt((max.y - min.y) / cell) + 1;
            while ((long)w * h > MaxCells)
            {
                cell *= 1.25f;
                w = Mathf.CeilToInt((max.x - min.x) / cell) + 1;
                h = Mathf.CeilToInt((max.y - min.y) / cell) + 1;
            }

            int count = w * h;
            float maxH = s.maxHeight;
            var height = new float[count];
            for (int z = 0; z < h; z++)
                for (int x = 0; x < w; x++)
                    height[z * w + x] = world.TrySampleHeight01(min.x + x * cell, min.y + z * cell, out float h01)
                        ? h01 * maxH : float.NaN;              // NaN = outside the terrain, cannot pass

            var water = new sbyte[count];                      // 0 unknown, 1 dry, 2 water (looked up lazily)
            float hw = st.width * 0.5f;
            bool IsWater(int idx)
            {
                if (water[idx] == 0)
                    water[idx] = WaterRegistry.TryGet(min.x + (idx % w) * cell, min.y + (idx / w) * cell, hw, out _) ? (sbyte)2 : (sbyte)1;
                return water[idx] == 2;
            }

            int Idx(Vector2 p) =>
                Mathf.Clamp(Mathf.RoundToInt((p.y - min.y) / cell), 0, h - 1) * w +
                Mathf.Clamp(Mathf.RoundToInt((p.x - min.x) / cell), 0, w - 1);

            int start = Idx(a), goal = Idx(b);
            if (float.IsNaN(height[start]) || float.IsNaN(height[goal])) return new List<Vector2> { a, b };

            var g = new float[count];
            var from = new int[count];
            System.Array.Fill(g, float.MaxValue);
            System.Array.Fill(from, -1);
            var closed = new bool[count];
            var open = new MinHeap(4096);

            float maxGrade = Mathf.Max(0.02f, st.maxGrade);
            float avoid = Mathf.Max(0f, st.slopeAvoidance);
            int gx = goal % w, gz = goal / w;
            float H(int idx) { float dx = idx % w - gx, dz = idx / w - gz; return Mathf.Sqrt(dx * dx + dz * dz) * cell; }

            g[start] = 0f;
            open.Push(start, H(start));
            bool found = false;

            while (open.Count > 0)
            {
                int cur = open.Pop();
                if (closed[cur]) continue;
                if (cur == goal) { found = true; break; }
                closed[cur] = true;

                int cx = cur % w, cz = cur / w;
                float ch = height[cur];
                foreach (var d in Dirs)
                {
                    int nx = cx + d.x, nz = cz + d.y;
                    if (nx < 0 || nz < 0 || nx >= w || nz >= h) continue;
                    int ni = nz * w + nx;
                    if (closed[ni]) continue;
                    float nh = height[ni];
                    if (float.IsNaN(nh)) continue;

                    float len = Mathf.Sqrt(d.x * d.x + d.y * d.y) * cell;
                    float grade = Mathf.Abs(nh - ch) / len;
                    float r = grade / maxGrade;

                    // gentle ground is almost free, ground steeper than the road may climb is very expensive
                    float mult = 1f + avoid * 0.6f * r * r;
                    if (r > 1f) mult += avoid * 10f * (r - 1f) + 2f;
                    if (IsWater(ni)) mult += 3f;                  // cross water only where it is narrow

                    float ng = g[cur] + len * mult;
                    if (ng >= g[ni]) continue;
                    g[ni] = ng;
                    from[ni] = cur;
                    open.Push(ni, ng + H(ni));
                }
            }

            if (!found) return new List<Vector2> { a, b };

            var cells = new List<Vector2>();
            for (int c = goal; c != -1; c = from[c])
                cells.Add(new Vector2(min.x + (c % w) * cell, min.y + (c / w) * cell));
            cells.Reverse();

            // use the exact clicked points at both ends
            cells[0] = a;
            cells[cells.Count - 1] = b;
            return cells;
        }

        // ------------------------------------------------------------------ shaping
        /// Douglas-Peucker: removes points that lie within tol of the line through their neighbours.
        static List<Vector2> Simplify(List<Vector2> p, float tol)
        {
            if (p.Count < 3) return new List<Vector2>(p);
            var keep = new bool[p.Count];
            keep[0] = keep[p.Count - 1] = true;
            var stack = new Stack<Vector2Int>();
            stack.Push(new Vector2Int(0, p.Count - 1));
            while (stack.Count > 0)
            {
                var r = stack.Pop();
                float best = 0f; int bi = -1;
                for (int i = r.x + 1; i < r.y; i++)
                {
                    float d = DistToSegment(p[i], p[r.x], p[r.y]);
                    if (d > best) { best = d; bi = i; }
                }
                if (bi >= 0 && best > tol)
                {
                    keep[bi] = true;
                    stack.Push(new Vector2Int(r.x, bi));
                    stack.Push(new Vector2Int(bi, r.y));
                }
            }
            var res = new List<Vector2>();
            for (int i = 0; i < p.Count; i++) if (keep[i]) res.Add(p[i]);
            return res;
        }

        static float DistToSegment(Vector2 p, Vector2 a, Vector2 b)
        {
            Vector2 ab = b - a;
            float t = ab.sqrMagnitude > 1e-8f ? Mathf.Clamp01(Vector2.Dot(p - a, ab) / ab.sqrMagnitude) : 0f;
            return Vector2.Distance(p, a + ab * t);
        }

        /// Relaxes only the bends that are tighter than minRadius, so straights and wide curves keep their place.
        static void EaseCurves(List<Vector2> p, float minRadius, float spacing)
        {
            int n = p.Count;
            if (n < 3) return;
            float maxTurn = spacing / minRadius;               // radians between consecutive samples
            var fix = new bool[n];
            for (int pass = 0; pass < 400; pass++)
            {
                bool any = false;
                System.Array.Clear(fix, 0, n);
                for (int i = 1; i < n - 1; i++)
                {
                    Vector2 d0 = p[i] - p[i - 1], d1 = p[i + 1] - p[i];
                    if (d0.sqrMagnitude < 1e-6f || d1.sqrMagnitude < 1e-6f) continue;
                    if (Vector2.Angle(d0, d1) * Mathf.Deg2Rad <= maxTurn) continue;
                    // relax the whole bend, not just the kinked sample: moving one point alone leaves a pinch
                    for (int k = Mathf.Max(1, i - 2); k <= Mathf.Min(n - 2, i + 2); k++) fix[k] = true;
                    any = true;
                }
                if (!any) break;
                for (int i = 1; i < n - 1; i++)
                    if (fix[i]) p[i] = Vector2.Lerp(p[i], (p[i - 1] + p[i + 1]) * 0.5f, 0.5f);
            }
        }

        /// Signed curvature (1/m) at every sample: + = turning left, - = turning right.
        public static float[] Curvature(IList<Vector3> p)
        {
            int n = p.Count;
            var k = new float[n];
            for (int i = 1; i < n - 1; i++)
            {
                Vector2 a = new(p[i].x - p[i - 1].x, p[i].z - p[i - 1].z);
                Vector2 b = new(p[i + 1].x - p[i].x, p[i + 1].z - p[i].z);
                float len = (a.magnitude + b.magnitude) * 0.5f;
                if (len < 1e-4f) continue;
                k[i] = Vector2.SignedAngle(a, b) * Mathf.Deg2Rad / len;
            }
            if (n > 1) { k[0] = k[1]; k[n - 1] = k[n - 2]; }
            return k;
        }

        // ------------------------------------------------------------------ tiny binary heap
        sealed class MinHeap
        {
            int[] items; float[] keys; public int Count;
            public MinHeap(int cap) { items = new int[cap]; keys = new float[cap]; }

            public void Push(int item, float key)
            {
                if (Count == items.Length)
                {
                    System.Array.Resize(ref items, Count * 2);
                    System.Array.Resize(ref keys, Count * 2);
                }
                int i = Count++;
                while (i > 0)
                {
                    int parent = (i - 1) >> 1;
                    if (keys[parent] <= key) break;
                    items[i] = items[parent]; keys[i] = keys[parent];
                    i = parent;
                }
                items[i] = item; keys[i] = key;
            }

            public int Pop()
            {
                int top = items[0];
                int lastItem = items[--Count]; float lastKey = keys[Count];
                int i = 0;
                while (true)
                {
                    int c = i * 2 + 1;
                    if (c >= Count) break;
                    if (c + 1 < Count && keys[c + 1] < keys[c]) c++;
                    if (keys[c] >= lastKey) break;
                    items[i] = items[c]; keys[i] = keys[c];
                    i = c;
                }
                if (Count > 0) { items[i] = lastItem; keys[i] = lastKey; }
                return top;
            }
        }
    }
}
