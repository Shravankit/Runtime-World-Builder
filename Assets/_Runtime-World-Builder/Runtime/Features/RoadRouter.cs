using System.Collections.Generic;
using RuntimeWorldBuilder.Runtime.World;
using RuntimeWorldBuilder.SO.Settings;
using UnityEngine;

namespace RuntimeWorldBuilder.Runtime.Features
{
    /// Lays a road out the way an engineer would: between each pair of clicked points it finds the cheapest
    /// route over the terrain, where steep ground, every bridge and the surroundings of another bridge cost extra. Roads therefore
    /// wind along hillsides, follow valleys and switch back on mountains instead of going straight up.
    /// The route is then simplified and eased so no curve is tighter than the style's minimum radius.
    public static class RoadRouter
    {
        const float BridgeGap = 8f;            // metres kept free between two bridges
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
            float hw = st.width * 0.5f;
            // places another bridge already stands (x, z, distance to keep), so two bridges never overlap
            var keepOff = new List<Vector3>();
            foreach (var bridge in Object.FindObjectsByType<BridgeSpan>(FindObjectsSortMode.None))
                foreach (var p in bridge.Points) keepOff.Add(new Vector3(p.x, p.y, p.z + hw + BridgeGap));

            var rough = new List<Vector2> { control[0] };
            for (int i = 0; i < control.Count - 1; i++)
            {
                var seg = CachedSegment(world, s, control[i], control[i + 1], st, cell, keepOff);
                for (int k = 1; k < seg.Count; k++)                     // seg[0] == previous end
                {
                    rough.Add(seg[k]);
                    // this road's own crossing counts too when it comes back over the same river
                    if (WaterRegistry.TryGet(seg[k].x, seg[k].y, hw, out _)) keepOff.Add(new Vector3(seg[k].x, seg[k].y, st.width + BridgeGap));
                }
            }

            // drop the grid staircase but keep the shape of the route
            var simple = Simplify(rough, cell * 0.8f);
            // cut out detours the terrain does not force, so flat ground gets real straights
            simple = Straighten(world, s, simple, st, cell, keepOff);
            // straights joined by circular arcs: no curve tighter than the floor, so the ribbon never folds over itself
            float floor = Mathf.Max(st.width * 1.25f, 8f);
            var line = Fillet(simple, Mathf.Max(st.minCurveRadius, floor), floor, spacing * 0.5f);
            // the arcs can only shorten a route; if it got much longer something degenerate happened, keep the route
            if (Length(line) > Length(simple) * 1.5f + 50f) return PathSpline.Sample(simple, spacing);
            // no spline here: next to a long straight it overshoots the short arc points and folds the road back on itself
            return PathSpline.Even(line, spacing);
        }

        /// Total length of a polyline (infinite if any point is not a finite number).
        static float Length(List<Vector2> p)
        {
            float len = 0f;
            for (int i = 1; i < p.Count; i++) len += Vector2.Distance(p[i - 1], p[i]);
            return float.IsNaN(len) ? float.PositiveInfinity : len;
        }

        /// String-pulling: from each vertex, jump to the farthest later vertex that a straight road can reach without
        /// climbing steeper than maxGrade, crossing water or passing another bridge. Bends the terrain needs (hillsides, switchbacks) stay.
        static List<Vector2> Straighten(TerrainWorld world, TerrainSettings s, List<Vector2> p, RoadStyle st, float cell, List<Vector3> keepOff)
        {
            if (p.Count < 3) return p;
            const int LookAhead = 16;                          // bounds the cost; chained jumps still cover long runs
            var res = new List<Vector2> { p[0] };
            for (int i = 0; i < p.Count - 1;)
            {
                int j = Mathf.Min(p.Count - 1, i + LookAhead);
                while (j > i + 1 && !Drivable(world, s, p[i], p[j], st, cell, keepOff)) j--;
                res.Add(p[j]);
                i = j;
            }
            return res;
        }

        /// True when the straight line a-b stays on the terrain, off water, and no steeper than the road's max grade.
        static bool Drivable(TerrainWorld world, TerrainSettings s, Vector2 a, Vector2 b, RoadStyle st, float cell, List<Vector3> keepOff)
        {
            float len = Vector2.Distance(a, b);
            // grade over >= 10 m: the road profile is smoothed later, so small lumps must not block a straight
            int steps = Mathf.Max(1, Mathf.CeilToInt(len / Mathf.Max(cell * 2f, 10f)));
            float run = len / steps, maxH = s.maxHeight;
            if (!world.TrySampleHeight01(a.x, a.y, out float prev)) return false;
            prev *= maxH;
            for (int k = 1; k <= steps; k++)
            {
                Vector2 q = Vector2.Lerp(a, b, k / (float)steps);
                if (!world.TrySampleHeight01(q.x, q.y, out float h01)) return false;
                float h = h01 * maxH;
                if (Mathf.Abs(h - prev) / run > st.maxGrade) return false;
                if (WaterRegistry.TryGet(q.x, q.y, st.width * 0.5f, out _)) return false;
                if (keepOff.Exists(o => (new Vector2(o.x, o.y) - q).sqrMagnitude < o.z * o.z)) return false;
                prev = h;
            }
            return true;
        }

        /// Replaces every corner of the polyline with a circular arc (radius `radius`, never below `minRadius`).
        /// Corners whose arcs would not fit on their straights are merged into one corner (same turn direction),
        /// given a tighter radius (S-bends), or dropped. Returns a dense polyline, one point every `step` metres on arcs.
        public static List<Vector2> Fillet(List<Vector2> p, float radius, float minRadius, float step)
        {
            var v = new List<Vector2>(p);
            var r = new List<float>();
            for (int i = 0; i < v.Count; i++) r.Add(radius);

            for (int iter = 0; iter < p.Count * 4 + 50 && v.Count >= 3; iter++)
            {
                int n = v.Count;
                // find the straight whose two arcs overlap the most
                int worst = -1; float worstRatio = 1f;
                for (int k = 0; k < n - 1; k++)
                {
                    float len = Vector2.Distance(v[k], v[k + 1]);
                    float need = Tangent(v, r, k) + Tangent(v, r, k + 1);
                    float ratio = len > 1e-4f ? need / len : float.MaxValue;
                    if (ratio > worstRatio) { worstRatio = ratio; worst = k; }
                }
                if (worst < 0) break;

                int a = worst, b = worst + 1;
                bool aIn = a > 0, bIn = b < n - 1;
                if (!aIn || !bIn) { int drop = aIn ? a : b; v.RemoveAt(drop); r.RemoveAt(drop); continue; }  // next to an end: straighten

                float ta = Turn(v, a), tb = Turn(v, b);
                if (Mathf.Sign(ta) == Mathf.Sign(tb) && Intersect(v[a - 1], v[a], v[b + 1], v[b], out var x))
                {
                    // two bends the same way = one bigger bend at the point where the straights meet
                    v[a] = x; r[a] = Mathf.Min(r[a], r[b]);
                    v.RemoveAt(b); r.RemoveAt(b);
                    continue;
                }
                if (Mathf.Sign(ta) != Mathf.Sign(tb))
                {
                    // S-bend: shrink both radii until the arcs meet in the middle, if that stays drivable
                    float fit = Vector2.Distance(v[a], v[b]) / (Mathf.Tan(Mathf.Abs(ta) * 0.5f) + Mathf.Tan(Mathf.Abs(tb) * 0.5f)) * 0.999f;
                    if (fit >= minRadius) { r[a] = Mathf.Min(r[a], fit); r[b] = Mathf.Min(r[b], fit); continue; }
                }
                int gone = Mathf.Abs(ta) < Mathf.Abs(tb) ? a : b;      // drop the gentler corner
                v.RemoveAt(gone); r.RemoveAt(gone);
            }

            // build: straight, arc, straight, arc ...
            var res = new List<Vector2> { v[0] };
            for (int i = 1; i < v.Count - 1; i++)
            {
                float turn = Turn(v, i);
                if (Mathf.Abs(turn) < 1e-3f) { res.Add(v[i]); continue; }
                Vector2 d0 = (v[i] - v[i - 1]).normalized;
                Vector2 pin = v[i] - d0 * Tangent(v, r, i);
                Vector2 centre = pin + new Vector2(-d0.y, d0.x) * (Mathf.Sign(turn) * r[i]);
                Vector2 arm = pin - centre;
                int steps = Mathf.Max(2, Mathf.CeilToInt(Mathf.Abs(turn) * r[i] / step));
                for (int s = 0; s <= steps; s++) res.Add(centre + Rotate(arm, turn * s / steps));
            }
            res.Add(v[v.Count - 1]);
            return res;
        }

        /// Signed turn at vertex i in radians (+ = left). Clamped below 179 degrees so a reversal has a huge, finite arc.
        static float Turn(List<Vector2> v, int i)
        {
            float t = Vector2.SignedAngle(v[i] - v[i - 1], v[i + 1] - v[i]);
            return Mathf.Clamp(t, -179f, 179f) * Mathf.Deg2Rad;
        }

        /// Distance from corner i back along its straight to where its arc starts (0 at the ends).
        static float Tangent(List<Vector2> v, List<float> r, int i) =>
            i <= 0 || i >= v.Count - 1 ? 0f : r[i] * Mathf.Tan(Mathf.Abs(Turn(v, i)) * 0.5f);

        /// Where the ray a0->a1 (continued past a1) meets the ray b0->b1 (continued past b1); false if they never do.
        static bool Intersect(Vector2 a0, Vector2 a1, Vector2 b0, Vector2 b1, out Vector2 x)
        {
            Vector2 da = a1 - a0, db = b1 - b0;
            float cross = da.x * db.y - da.y * db.x;
            x = default;
            if (Mathf.Abs(cross) < 1e-6f) return false;
            Vector2 w = b1 - a1;
            float t = (w.x * db.y - w.y * db.x) / cross, u = (w.x * da.y - w.y * da.x) / cross;
            if (t <= 0f || u <= 0f) return false;
            x = a1 + da * t;
            // nearly parallel straights meet absurdly far away (once: kilometres out -> billions of samples, out of
            // memory). A real merged corner lies close to both old corners.
            float near = Vector2.Distance(a1, b1) * 2f + 1f;
            return Vector2.Distance(x, a1) <= near && Vector2.Distance(x, b1) <= near;
        }

        /// Rotates v by angle radians counter-clockwise.
        static Vector2 Rotate(Vector2 v, float a)
        {
            float c = Mathf.Cos(a), s = Mathf.Sin(a);
            return new Vector2(v.x * c - v.y * s, v.x * s + v.y * c);
        }

        /// Self-check for Fillet: zig-zags and a hairpin must come out with no curve tighter than the floor radius.
        public static void SelfCheckFillet()
        {
            const float Floor = 10f;
            var cases = new[]
            {
                new List<Vector2> { new(0, 0), new(40, 0), new(40, 40), new(80, 40), new(80, 80) },   // 90 degree zig-zag
                new List<Vector2> { new(0, 0), new(100, 0), new(100, 3), new(0, 3) },                  // hairpin that folds back
                new List<Vector2> { new(0, 0), new(30, 0), new(32, 2), new(34, 0), new(80, 0) },       // tiny kink on a straight
            };
            foreach (var c in cases)
            {
                var line = Fillet(c, 25f, Floor, 1f);
                for (int i = 1; i < line.Count - 1; i++)
                {
                    Vector2 a = line[i] - line[i - 1], b = line[i + 1] - line[i];
                    float len = (a.magnitude + b.magnitude) * 0.5f;
                    if (len < 1e-4f) continue;
                    float k = Mathf.Abs(Vector2.SignedAngle(a, b)) * Mathf.Deg2Rad / len;
                    Debug.Assert(k <= 1.3f / Floor, $"curve tighter than {Floor} m at {line[i]} (radius {1f / k:F1} m)");
                }
                var road = PathSpline.Even(line, 2f);        // what the road is really built from
                for (int i = 1; i < road.Count - 1; i++)
                {
                    float turn = Vector2.Angle(road[i] - road[i - 1], road[i + 1] - road[i]);
                    Debug.Assert(turn < 20f, $"road folds by {turn:F0} degrees at {road[i]}");
                }
            }
            Debug.Log("Road fillet self-check done (failed asserts above, if any).");
        }

        // shortcut: the key does not see terrain sculpted inside the corridor after a segment was routed, so such a
        // segment keeps its old route until one of its points moves; add a terrain version number to the key if that matters.
        static readonly Dictionary<string, List<Vector2>> segCache = new();

        /// The A* search is the slow part of a rebuild. Moving one point only changes its two segments, so the
        /// others come from this cache. The ground height at both ends is part of the key, so re-carved ends miss.
        static List<Vector2> CachedSegment(TerrainWorld world, TerrainSettings s, Vector2 a, Vector2 b, RoadStyle st, float cell, List<Vector3> keepOff)
        {
            world.TrySampleHeight01(a.x, a.y, out float ha);
            world.TrySampleHeight01(b.x, b.y, out float hb);
            string key = $"{a.x:F2},{a.y:F2},{b.x:F2},{b.y:F2},{ha:F4},{hb:F4},{st.width},{st.maxGrade},{st.slopeAvoidance},{cell}";
            if (segCache.TryGetValue(key, out var hit)) return hit;
            if (segCache.Count > 512) segCache.Clear();          // bound memory; refilling is just a slower rebuild
            var seg = RouteSegment(world, s, a, b, st, cell, keepOff);
            segCache[key] = seg;
            return seg;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetCache() => segCache.Clear();

        // ------------------------------------------------------------------ A* over a height grid
        static List<Vector2> RouteSegment(TerrainWorld world, TerrainSettings s, Vector2 a, Vector2 b, RoadStyle st, float cell, List<Vector3> keepOff)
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

            var taken = new bool[count];                       // too close to another bridge
            foreach (var o in keepOff)
            {
                int x0 = Mathf.Max(0, Mathf.CeilToInt((o.x - o.z - min.x) / cell)), x1 = Mathf.Min(w - 1, Mathf.FloorToInt((o.x + o.z - min.x) / cell));
                int z0 = Mathf.Max(0, Mathf.CeilToInt((o.y - o.z - min.y) / cell)), z1 = Mathf.Min(h - 1, Mathf.FloorToInt((o.y + o.z - min.y) / cell));
                for (int z = z0; z <= z1; z++)
                    for (int x = x0; x <= x1; x++)
                        if ((new Vector2(min.x + x * cell - o.x, min.y + z * cell - o.y)).sqrMagnitude < o.z * o.z) taken[z * w + x] = true;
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
                    if (taken[ni]) mult += 25f;                   // only if a clicked point leaves no other way

                    float ng = g[cur] + len * mult;
                    if (IsWater(ni))
                    {
                        // cross water straight, where it is narrow, and only once: every bridge costs a detour's worth
                        ng += len * 6f;
                        if (!IsWater(cur)) ng += 60f;
                    }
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
