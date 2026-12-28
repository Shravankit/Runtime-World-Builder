using System.Collections.Generic;
using UnityEngine;

namespace RuntimeWorldBuilder.Runtime.Features
{
    /// Builds the 3D model of one bridge along the road's own centre line, so it fits any span, bend and slope.
    ///   Asphalt road: paved deck, concrete slab, girders and kerbs, concrete piers, steel guard rails.
    ///   Path road:    timber deck of separate planks, beams, trestle legs with cross braces, wooden rails.
    /// Rails carry a solid wall collider on both sides, so neither vehicles nor the walking player can fall off.
    public static class BridgeModel
    {
        public const string RailName = "Rail";      // PlayerPreviewTool finds the rails by this name
        const float RailHeight = 1.1f;
        const float Edge = 0.5f;                    // the structure is this much wider than the road on each side
        const float PartLength = 60f;               // metres per mesh, so the camera can cull far parts

        /// Everything the parts need to know about one bridge.
        public sealed class Input
        {
            public IList<Vector3> Line;             // centre line of the driving surface, for the WHOLE road
            public int From, To;                    // samples the deck covers
            public int RailFrom, RailTo;            // the rails start a little earlier and end a little later, on land
            public float Width, Depth;              // road width, structure depth below the surface
            public float EdgeDrop;                  // how far the road edges lie below the centre line (crown)
            public System.Func<float, float, float> Ground;     // terrain height in metres at x, z
        }

        /// Spawns the structure and rails under parent. The driving surface itself belongs to the caller, except for the
        /// timber deck: there `surface` is the smooth collider the planks get (null for asphalt).
        public static void Spawn(Input b, bool timber, Mesh surface, FeatureMaterials mats, Transform parent)
        {
            var frame = new Frame(b.Line);
            if (timber) Timber(b, frame, surface, mats, parent);
            else Concrete(b, frame, mats, parent);

            foreach (float side in new[] { -1f, 1f }) Rails(b, frame, side, timber, mats, parent);
        }

        // ------------------------------------------------------------------ height profile
        /// How much each road sample must be raised so the deck clears the water. The raised road is a gentle hump: rounded
        /// over the water, then ramps of at most maxSlope down to the original road, eased in where they meet it. Where the
        /// road already runs down to the river the ramps are short, because the hump only has to meet it.
        public static float[] Lift(float[] y, float[] level, bool[] water, float clearance, float maxSlope, float spacing)
        {
            const float CrestRadius = 250f;         // metres: how gently the top of the hump is rounded
            const int Pad = 3, Ease = 5;            // samples
            const float HillShare = 0.5f;           // extra slope on a falling road, as a share of maxSlope
            int n = y.Length;
            var lift = new float[n];
            float round = maxSlope * CrestRadius;   // the crest reaches the full slope after this distance
            for (int j = 0; j < n; j++)
            {
                if (!water[j] || level[j] + clearance <= y[j]) continue;
                for (int i = 0; i < n; i++)
                {
                    float d = Mathf.Max(0, Mathf.Abs(i - j) - Pad) * spacing;
                    float drop = d < round ? d * d / (2f * CrestRadius) : (d - round * 0.5f) * maxSlope;
                    // a road that itself falls away faster than the ramp would never be met: there the raise fades out
                    float hump = level[j] + clearance - drop - y[i], fade = level[j] + clearance - y[j] - drop * HillShare;
                    lift[i] = Mathf.Max(lift[i], Mathf.Min(hump, fade));
                }
            }
            for (int pass = 0; pass < 2; pass++)
            {
                var tmp = (float[])lift.Clone();
                for (int i = 0; i < n; i++)
                {
                    float sum = 0f;
                    for (int k = -Ease; k <= Ease; k++) sum += lift[Mathf.Clamp(i + k, 0, n - 1)];
                    tmp[i] = sum / (2 * Ease + 1);
                }
                lift = tmp;
            }
            // the easing shaves a little off the top: scale it back until every water sample is clear again
            float scale = 1f;
            for (int i = 0; i < n; i++)
                if (water[i] && lift[i] > 1e-3f) scale = Mathf.Max(scale, (level[i] + clearance - y[i]) / lift[i]);
            for (int i = 0; i < n; i++) lift[i] *= scale;
            return lift;
        }

        /// Brings the raised road down to the ground wherever it has to be there: at its ends and where it meets another road
        /// (stop). The ramp then uses whatever length there is between the water and that point.
        public static void ComeDown(float[] lift, bool[] water, bool[] stop)
        {
            int n = lift.Length;
            for (int i = 0; i < n; i++)
            {
                if (!stop[i] || water[i]) continue;
                foreach (int dir in new[] { -1, 1 })
                {
                    int w = i + dir;
                    while (w >= 0 && w < n && !water[w] && !stop[w]) w += dir;
                    if (w < 0 || w >= n || !water[w]) continue;
                    for (int k = i + dir; k != w; k += dir)
                        lift[k] = Mathf.Min(lift[k], lift[w] * Mathf.SmoothStep(0f, 1f, (k - i) / (float)(w - i)));
                }
                lift[i] = 0f;
            }
        }

        /// Checks the profile on a flat road, a hillside road and two rivers close together: the deck always clears the
        /// water, is never steeper than allowed and never changes slope suddenly. Results go to the Console.
        public static void SelfCheck()
        {
            const float Clearance = 1.6f, MaxSlope = 0.07f, Sp = 2f;
            foreach (float slope in new[] { 0f, 0.12f })
            {
                int n = 200;
                var y = new float[n]; var lvl = new float[n]; var water = new bool[n];
                for (int i = 0; i < n; i++)
                {
                    y[i] = 50f + i * Sp * slope;
                    water[i] = (i >= 90 && i < 102) || (i >= 118 && i < 124);
                    lvl[i] = water[i] ? y[i] - 0.5f : float.MinValue;
                }
                var lift = Lift(y, lvl, water, Clearance, MaxSlope, Sp);

                float minGap = float.MaxValue, maxGrade = 0f, maxKink = 0f;
                for (int i = 0; i < n; i++)
                {
                    float Y(int k) => y[k] + lift[k];
                    if (water[i]) minGap = Mathf.Min(minGap, Y(i) - lvl[i]);
                    if (i > 0) maxGrade = Mathf.Max(maxGrade, Mathf.Abs(Y(i) - Y(i - 1)) / Sp);
                    if (i > 0 && i < n - 1) maxKink = Mathf.Max(maxKink, Mathf.Abs(Y(i + 1) - 2f * Y(i) + Y(i - 1)) / Sp);
                }
                Debug.Assert(minGap >= Clearance - 0.01f, $"[Bridge] deck only {minGap:F2} m above the water");
                Debug.Assert(maxGrade <= Mathf.Max(MaxSlope, slope + MaxSlope * 0.7f), $"[Bridge] slope {maxGrade:P1} is too steep");
                Debug.Assert(maxKink <= 0.03f, $"[Bridge] slope jumps by {maxKink:P1} between two samples");
                Debug.Assert(lift[0] < 0.001f && lift[n - 1] < 0.001f, "[Bridge] the raise does not return to the ground");

                // the same road ending 30 m behind the bridge: it must be back on the ground there
                var stop = new bool[n]; stop[139] = true;
                ComeDown(lift, water, stop);
                Debug.Assert(lift[139] == 0f && lift[131] < lift[124], "[Bridge] a road that ends behind a bridge stops in the air");
                Debug.Log($"[Bridge] self-check, road slope {slope:P0}: clearance {minGap:F2} m, steepest {maxGrade:P1}, " +
                          $"largest slope change {maxKink:P2} per {Sp} m");
            }
        }

        // ------------------------------------------------------------------ concrete bridge
        /// Slab, kerbs, girders, abutments and piers.
        static void Concrete(Input b, Frame f, FeatureMaterials mats, Transform parent)
        {
            float hw = b.Width * 0.5f, outer = hw + Edge;
            const float Slab = 0.3f;
            float cover = b.EdgeDrop + 0.03f;                   // the slab sits just under the asphalt's lowest edge
            float girder = Mathf.Max(0.4f, b.Depth - Slab), under = cover + Slab + girder;

            Parts("BridgeStructure", b, f, b.From, b.To, mats.Bridge, parent, (m, from, to) =>
            {
                m.Sweep(f, from, to, -outer, outer, -cover - Slab, -cover);
                m.Sweep(f, from, to, -outer, -hw, -cover, 0.25f);        // kerbs
                m.Sweep(f, from, to, hw, outer, -cover, 0.25f);
                int girders = Mathf.Max(2, Mathf.RoundToInt(b.Width / 3f));
                for (int g = 0; g < girders; g++)
                {
                    float x = Mathf.Lerp(-hw + 0.5f, hw - 0.5f, g / (girders - 1f));
                    m.Sweep(f, from, to, x - 0.22f, x + 0.22f, -under, -cover - Slab);
                }
            });

            var piers = new Builder();
            foreach (float d in Supports(f, b.From, b.To, 16f))
            {
                f.At(d, out var p, out var right, out var fwd);
                float top = p.y - under, ground = LowestGround(b, p, right, hw);
                if (top - ground < 1f) continue;                 // the bank is right under the deck here
                piers.Box(p + Vector3.down * (under + 0.35f), right, Vector3.up, fwd, new Vector3(outer, 0.35f, 0.6f));   // cap
                float r = Mathf.Clamp(b.Width * 0.07f, 0.4f, 1f);
                foreach (float x in new[] { -hw * 0.6f, hw * 0.6f })
                {
                    Vector3 foot = p + right * x; foot.y = ground - 1f;
                    piers.Cylinder(foot, new Vector3(foot.x, top - 0.6f, foot.z), r);
                }
            }
            Abutments(piers, b, f, outer, under);
            piers.Spawn("BridgePiers", mats.Bridge, parent, null);
        }

        // ------------------------------------------------------------------ timber bridge
        /// Planks (with the smooth collider), beams and trestles.
        static void Timber(Input b, Frame f, Mesh surface, FeatureMaterials mats, Transform parent)
        {
            float hw = b.Width * 0.5f, outer = hw + Edge;
            const float Pitch = 0.24f, Plank = 0.08f;
            float beam = Mathf.Max(0.3f, b.Depth * 0.5f), under = Plank + beam;

            // the planks are separate boxes; everything drives and walks on one smooth collider instead of their gaps
            var deck = new Builder();
            float start = f.Dist[b.From], end = f.Dist[b.To];
            int planks = Mathf.Max(1, Mathf.RoundToInt((end - start) / Pitch));
            for (int i = 0; i < planks; i++)
            {
                f.At(start + (i + 0.5f) * (end - start) / planks, out var p, out var right, out var fwd);
                Vector3 up = Vector3.Cross(fwd, right);
                float r1 = Hash(i), r2 = Hash(i + 5000);         // hand-laid: lengths and heights differ slightly
                deck.Box(p + up * (r1 * 0.012f - 0.006f - Plank * 0.5f) + right * ((r2 - 0.5f) * 0.12f), right, up, fwd,
                    new Vector3(outer + 0.05f, Plank * 0.5f, Pitch * 0.47f));
            }
            deck.Spawn("BridgeDeck", mats.BridgeWood, parent, surface);

            Parts("BridgeStructure", b, f, b.From, b.To, mats.BridgeWood, parent, (m, from, to) =>
            {
                int beams = Mathf.Max(3, Mathf.RoundToInt(b.Width / 1.6f));
                for (int g = 0; g < beams; g++)
                {
                    float x = Mathf.Lerp(-hw + 0.2f, hw - 0.2f, g / (beams - 1f));
                    m.Sweep(f, from, to, x - 0.13f, x + 0.13f, -under, -Plank);
                }
                m.Sweep(f, from, to, -hw - 0.2f, -hw, 0f, 0.2f);         // wheel guards
                m.Sweep(f, from, to, hw, hw + 0.2f, 0f, 0.2f);
            });

            var legs = new Builder();
            foreach (float d in Supports(f, b.From, b.To, 6f))
            {
                f.At(d, out var p, out var right, out var fwd);
                float top = p.y - under, ground = LowestGround(b, p, right, hw);
                if (top - ground < 0.8f) continue;
                legs.Box(p + Vector3.down * (under + 0.17f), right, Vector3.up, fwd, new Vector3(outer, 0.17f, 0.17f));   // cap
                var feet = new List<Vector3>(); var heads = new List<Vector3>();
                foreach (float x in new[] { -1f, 0f, 1f })
                {
                    float x0 = x * (hw - 0.3f), lean = x * Mathf.Min(1f, (top - ground) * 0.12f);     // outer legs lean outwards
                    Vector3 head = p + right * x0; head.y = top - 0.3f;
                    Vector3 foot = p + right * (x0 + lean); foot.y = ground - 1f;
                    legs.Cylinder(foot, head, 0.17f);
                    feet.Add(foot); heads.Add(head);
                }
                if (top - ground < 2f) continue;
                // X brace between the outer legs, one on each face of the trestle
                Vector3 off = fwd * 0.2f;
                legs.Beam(Vector3.Lerp(heads[0], feet[0], 0.75f) + off, Vector3.Lerp(heads[2], feet[2], 0.05f) + off, 0.07f, 0.1f);
                legs.Beam(Vector3.Lerp(heads[2], feet[2], 0.75f) - off, Vector3.Lerp(heads[0], feet[0], 0.05f) - off, 0.07f, 0.1f);
            }
            Abutments(legs, b, f, outer, under);
            legs.Spawn("BridgePiers", mats.BridgeWood, parent, null);
        }

        // ------------------------------------------------------------------ rails
        /// Posts and rails along one side, starting on land before the bridge and ending on land after it. The visible
        /// mesh has gaps, so the collider is a plain solid wall of the same height.
        static void Rails(Input b, Frame f, float side, bool timber, FeatureMaterials mats, Transform parent)
        {
            float x = side * (b.Width * 0.5f + (timber ? 0.32f : 0.25f));
            float w = timber ? 0.06f : 0.05f;
            var mat = timber ? mats.BridgeWood : mats.BridgeSteel;

            var wall = new Builder();
            wall.Sweep(f, b.RailFrom, b.RailTo, x - 0.12f, x + 0.12f, -0.4f, RailHeight);

            var m = new Builder();
            m.Sweep(f, b.RailFrom, b.RailTo, x - w * 1.6f, x + w * 1.6f, RailHeight - 0.1f, RailHeight);     // hand rail
            if (timber)
            {
                m.Sweep(f, b.RailFrom, b.RailTo, x - w * 0.6f, x + w * 0.6f, 0.52f, 0.68f);
            }
            else
            {
                m.Sweep(f, b.RailFrom, b.RailTo, x - w * 0.7f, x + w * 0.7f, 0.75f, 0.83f);
                m.Sweep(f, b.RailFrom, b.RailTo, x - w * 0.7f, x + w * 0.7f, 0.45f, 0.62f);
            }

            float start = f.Dist[b.RailFrom] + 0.1f, end = f.Dist[b.RailTo] - 0.1f;
            int posts = Mathf.Max(1, Mathf.RoundToInt((end - start) / 2f));
            for (int i = 0; i <= posts; i++)
            {
                f.At(Mathf.Lerp(start, end, i / (float)posts), out var p, out var right, out var fwd);
                fwd.y = 0f;
                const float Bottom = -0.5f;                      // on land the post goes into the ground
                m.Box(p + right * x + Vector3.up * (RailHeight + Bottom - 0.02f) * 0.5f, right, Vector3.up, fwd.normalized,
                    new Vector3(w * 1.2f, (RailHeight - Bottom - 0.02f) * 0.5f, w * 1.2f));
            }
            m.Spawn(RailName, mat, parent, wall.ToMesh(RailName + "Wall"));
        }

        // ------------------------------------------------------------------ shared pieces
        /// Closes the gap between the deck and the bank at both ends.
        static void Abutments(Builder m, Input b, Frame f, float outer, float under)
        {
            foreach (int i in new[] { b.From, b.To })
            {
                f.At(f.Dist[i], out var p, out var right, out var fwd);
                fwd.y = 0f; fwd.Normalize();
                float bottom = Mathf.Min(LowestGround(b, p, right, outer), p.y - under) - 1f, top = p.y - 0.12f;
                p += fwd * (i == b.From ? 0.5f : -0.5f);         // stands under the deck, not in the road
                p.y = (top + bottom) * 0.5f;
                m.Box(p, right, Vector3.up, fwd, new Vector3(outer - 0.02f, (top - bottom) * 0.5f, 0.45f));
            }
        }

        /// Evenly spaced support positions (metres along the road), none at the very ends.
        static IEnumerable<float> Supports(Frame f, int from, int to, float spacing)
        {
            float a = f.Dist[from], len = f.Dist[to] - a;
            int spans = Mathf.Max(1, Mathf.RoundToInt(len / spacing));
            for (int i = 1; i < spans; i++) yield return a + len * i / spans;
        }

        /// Lowest terrain below the deck's centre and both edges, so no leg ends in the air on a slope.
        static float LowestGround(Input b, Vector3 p, Vector3 right, float half)
        {
            float g = b.Ground(p.x, p.z);
            foreach (float x in new[] { -half, half }) g = Mathf.Min(g, b.Ground(p.x + right.x * x, p.z + right.z * x));
            return g;
        }

        /// Splits a long run into meshes of about PartLength metres.
        static void Parts(string name, Input b, Frame f, int from, int to, Material mat, Transform parent,
            System.Action<Builder, int, int> build)
        {
            for (int a = from; a < to;)
            {
                int e = a + 1;
                while (e < to && f.Dist[e] - f.Dist[a] < PartLength) e++;
                var m = new Builder();
                build(m, a, e);
                m.Spawn(name, mat, parent, null);
                a = e;
            }
        }

        /// Repeatable pseudo-random number 0..1, so rebuilding a bridge gives the same planks.
        static float Hash(int i) => Mathf.Repeat(Mathf.Sin(i * 12.9898f) * 43758.547f, 1f);

        // ------------------------------------------------------------------ road frame
        /// Position, distance and direction along the centre line.
        sealed class Frame
        {
            public readonly IList<Vector3> P;
            public readonly Vector3[] Right, Up;
            public readonly float[] Dist;

            public Frame(IList<Vector3> p)
            {
                P = p;
                int n = p.Count;
                Right = new Vector3[n]; Up = new Vector3[n]; Dist = new float[n];
                for (int i = 0; i < n; i++)
                {
                    Vector3 t = p[Mathf.Min(i + 1, n - 1)] - p[Mathf.Max(i - 1, 0)];
                    t = t.sqrMagnitude < 1e-6f ? Vector3.forward : t.normalized;
                    Right[i] = new Vector3(t.z, 0f, -t.x).normalized;
                    Up[i] = Vector3.Cross(t, Right[i]);
                    if (i > 0) Dist[i] = Dist[i - 1] + Vector3.Distance(p[i], p[i - 1]);
                }
            }

            /// Interpolated point and axes d metres along the line.
            public void At(float d, out Vector3 p, out Vector3 right, out Vector3 fwd)
            {
                int i = System.Array.BinarySearch(Dist, d);
                if (i < 0) i = ~i - 1;
                i = Mathf.Clamp(i, 0, P.Count - 2);
                float t = Mathf.Clamp01((d - Dist[i]) / Mathf.Max(1e-5f, Dist[i + 1] - Dist[i]));
                p = Vector3.Lerp(P[i], P[i + 1], t);
                right = Vector3.Lerp(Right[i], Right[i + 1], t).normalized;
                fwd = Vector3.Cross(right, Vector3.Lerp(Up[i], Up[i + 1], t)).normalized;
            }
        }

        // ------------------------------------------------------------------ mesh builder
        /// Collects simple solids into one mesh. UVs are in metres with V along the longest side, so wood grain always
        /// runs along the timber.
        sealed class Builder
        {
            readonly List<Vector3> v = new(), nor = new();
            readonly List<Vector2> uv = new();
            readonly List<int> tri = new();

            /// One flat face; corners go round it. `normal` is the side it is seen from.
            void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 normal, Vector2 ua, Vector2 ub, Vector2 uc, Vector2 ud)
            {
                int k = v.Count;
                v.Add(a); v.Add(b); v.Add(c); v.Add(d);
                for (int i = 0; i < 4; i++) nor.Add(normal);
                uv.Add(ua); uv.Add(ub); uv.Add(uc); uv.Add(ud);
                Face(k, Vector3.Dot(Vector3.Cross(b - a, c - a), normal) > 0f);
            }

            /// Two triangles for the last four vertices, flipped when the corners run the other way round.
            void Face(int k, bool clockwise)
            {
                int b = clockwise ? k + 1 : k + 3, d = clockwise ? k + 3 : k + 1;
                tri.Add(k); tri.Add(b); tri.Add(k + 2);
                tri.Add(k); tri.Add(k + 2); tri.Add(d);
            }

            /// Solid box; half = half size along right / up / fwd.
            public void Box(Vector3 c, Vector3 right, Vector3 up, Vector3 fwd, Vector3 half)
            {
                var ax = new[] { right, up, fwd };
                int longest = half.x >= half.y && half.x >= half.z ? 0 : half.y >= half.z ? 1 : 2;
                float shift = Hash(v.Count);                     // every timber shows a different piece of the texture
                for (int n = 0; n < 3; n++)
                {
                    int p = (n + 1) % 3, q = (n + 2) % 3;        // the face's own two axes, q = the longer one
                    if (p == longest || (q != longest && half[p] > half[q])) (p, q) = (q, p);
                    Vector3 P = ax[p] * half[p], Q = ax[q] * half[q];
                    float u = half[p] * 2f, w = half[q] * 2f;
                    foreach (float s in new[] { -1f, 1f })
                    {
                        Vector3 o = c + ax[n] * (half[n] * s);
                        Quad(o - P - Q, o + P - Q, o + P + Q, o - P + Q, ax[n] * s,
                            new Vector2(shift, shift), new Vector2(shift + u, shift),
                            new Vector2(shift + u, shift + w), new Vector2(shift, shift + w));
                    }
                }
            }

            /// Square beam between two points.
            public void Beam(Vector3 a, Vector3 b, float halfWidth, float halfHeight)
            {
                Vector3 fwd = (b - a).normalized;
                Vector3 side = Vector3.Cross(Mathf.Abs(fwd.y) > 0.99f ? Vector3.forward : Vector3.up, fwd).normalized;
                Box((a + b) * 0.5f, side, Vector3.Cross(fwd, side), fwd,
                    new Vector3(halfWidth, halfHeight, Vector3.Distance(a, b) * 0.5f));
            }

            /// Round post between two points, without end caps (both ends are always inside something).
            public void Cylinder(Vector3 a, Vector3 b, float r)
            {
                const int Sides = 12;
                Vector3 axis = (b - a).normalized, x = Vector3.Cross(axis, Vector3.forward).normalized, y = Vector3.Cross(axis, x);
                float len = Vector3.Distance(a, b);
                for (int i = 0; i < Sides; i++)
                {
                    float a0 = i * Mathf.PI * 2f / Sides, a1 = (i + 1) * Mathf.PI * 2f / Sides;
                    Vector3 n0 = x * Mathf.Cos(a0) + y * Mathf.Sin(a0), n1 = x * Mathf.Cos(a1) + y * Mathf.Sin(a1);
                    int k = v.Count;
                    Quad(a + n0 * r, a + n1 * r, b + n1 * r, b + n0 * r, (n0 + n1).normalized,
                        new Vector2(a0 * r, 0f), new Vector2(a1 * r, 0f), new Vector2(a1 * r, len), new Vector2(a0 * r, len));
                    nor[k] = nor[k + 3] = n0; nor[k + 1] = nor[k + 2] = n1;        // smooth all the way round
                }
            }

            /// Solid bar following the road from sample a to sample b: x0..x1 across (+ = right), y0..y1 above the surface.
            public void Sweep(Frame f, int a, int b, float x0, float x1, float y0, float y1)
            {
                // corner k of the cross-section at sample i: 0 bottom left, 1 top left, 2 top right, 3 bottom right
                Vector3 Corner(int i, int k) => f.P[i] + f.Right[i] * (k < 2 ? x0 : x1) + Vector3.up * (k == 1 || k == 2 ? y1 : y0);
                Vector3 Normal(int i, int side) => side == 0 ? -f.Right[i] : side == 1 ? f.Up[i] : side == 2 ? f.Right[i] : -f.Up[i];

                float u = 0f;
                for (int side = 0; side < 4; side++)
                {
                    int k0 = side, k1 = (side + 1) % 4;
                    float u1 = u + (side % 2 == 0 ? y1 - y0 : x1 - x0);
                    for (int i = a; i < b; i++)
                    {
                        int k = v.Count;
                        Quad(Corner(i, k0), Corner(i, k1), Corner(i + 1, k1), Corner(i + 1, k0), Normal(i, side),
                            new Vector2(u, f.Dist[i]), new Vector2(u1, f.Dist[i]),
                            new Vector2(u1, f.Dist[i + 1]), new Vector2(u, f.Dist[i + 1]));
                        nor[k + 2] = nor[k + 3] = Normal(i + 1, side);             // shade smoothly along the bend
                    }
                    u = u1;
                }
                foreach (int i in new[] { a, b })                // end caps
                {
                    Vector3 fwd = Vector3.Cross(f.Right[i], f.Up[i]) * (i == a ? -1f : 1f);
                    Quad(Corner(i, 0), Corner(i, 1), Corner(i, 2), Corner(i, 3), fwd,
                        new Vector2(0f, y0), new Vector2(0f, y1), new Vector2(x1 - x0, y1), new Vector2(x1 - x0, y0));
                }
            }

            /// The finished mesh.
            public Mesh ToMesh(string name)
            {
                var m = new Mesh { name = name };
                if (v.Count > 65000) m.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
                m.SetVertices(v); m.SetNormals(nor); m.SetUVs(0, uv); m.SetTriangles(tri, 0);
                m.RecalculateBounds(); m.RecalculateTangents();
                return m;
            }

            /// Puts the mesh in the scene; collider (optional) is the shape physics uses instead of the visible mesh.
            public void Spawn(string name, Material mat, Transform parent, Mesh collider)
            {
                if (v.Count == 0) return;
                var go = RibbonMesh.Spawn(name, ToMesh(name), mat, parent, false);
                if (collider != null) go.AddComponent<MeshCollider>().sharedMesh = collider;
            }
        }
    }

    /// Sits on every bridge so later roads can keep their own bridges away from it. Hidden bridges (undone, deleted) are
    /// not found, because Unity only finds active objects.
    public sealed class BridgeSpan : MonoBehaviour
    {
        /// Bridge line as x, z and the half width of the structure.
        public readonly List<Vector3> Points = new();

        public void Set(IList<Vector3> line, int from, int to, float halfWidth)
        {
            for (int i = from; i <= to; i++) Points.Add(new Vector3(line[i].x, line[i].z, halfWidth));
        }
    }
}
