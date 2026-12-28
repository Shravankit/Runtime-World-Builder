using System.Collections.Generic;
using UnityEngine;

namespace RuntimeWorldBuilder.Runtime.World
{
    /// Strips of ground where vegetation must not grow (the corridor a road is cut through).
    /// VegetationPopulator checks these every time it regrows a chunk, so roads stay clear after any terrain edit.
    /// Each clearing belongs to a GameObject (the road's root): while that object is inactive (deleted / undone)
    /// the clearing is ignored, and once it is destroyed the clearing is dropped, so the forest grows back.
    public static class VegetationClearings
    {
        const float BucketSize = 16f;
        public const float ShoulderSoftness = 4f;   // dirt / thinning grass fade continues this far past the tree clearance
        public const float BankReach = 20f;   // how far past the tree clearance the road's dug banks can reach

        sealed class Clearing
        {
            public GameObject Owner;
            public Vector2[] Line;
            public float TreeRadius, GrassRadius;
            public Rect Bounds;
            public Dictionary<Vector2Int, List<int>> Buckets;   // bucket -> segment indices near it
        }

        static readonly List<Clearing> all = new();

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics() => all.Clear();

        public static void Clear() => all.Clear();

        /// line: centre line (x = world X, y = world Z). Trees are kept treeRadius away, grass grassRadius away.
        public static void Add(GameObject owner, IList<Vector2> line, float treeRadius, float grassRadius)
        {
            if (owner == null || line == null || line.Count < 2) return;
            Remove(owner);

            float reach = Mathf.Max(treeRadius, grassRadius) + BankReach;   // painter looks this far out (see ShoulderWeight)
            var c = new Clearing
            {
                Owner = owner,
                Line = new Vector2[line.Count],
                TreeRadius = treeRadius,
                GrassRadius = grassRadius,
                Buckets = new Dictionary<Vector2Int, List<int>>(),
            };
            line.CopyTo(c.Line, 0);

            Vector2 min = c.Line[0], max = c.Line[0];
            for (int i = 0; i < c.Line.Length - 1; i++)
            {
                Vector2 a = c.Line[i], b = c.Line[i + 1];
                min = Vector2.Min(min, Vector2.Min(a, b));
                max = Vector2.Max(max, Vector2.Max(a, b));

                Vector2Int b0 = Bucket(Vector2.Min(a, b) - Vector2.one * reach);
                Vector2Int b1 = Bucket(Vector2.Max(a, b) + Vector2.one * reach);
                for (int bz = b0.y; bz <= b1.y; bz++)
                    for (int bx = b0.x; bx <= b1.x; bx++)
                    {
                        var key = new Vector2Int(bx, bz);
                        if (!c.Buckets.TryGetValue(key, out var list)) c.Buckets[key] = list = new List<int>();
                        list.Add(i);
                    }
            }
            c.Bounds = Rect.MinMaxRect(min.x - reach, min.y - reach, max.x + reach, max.y + reach);
            all.Add(c);
        }

        public static void Remove(GameObject owner) => all.RemoveAll(c => c.Owner == owner);

        /// Every clearing whose owner is alive and visible.
        public static IEnumerable<(GameObject owner, Vector2[] line, float treeRadius, float grassRadius)> ActiveLines()
        {
            foreach (var c in all)
                if (c.Owner != null && c.Owner.activeInHierarchy)
                    yield return (c.Owner, c.Line, c.TreeRadius, c.GrassRadius);
        }

        /// Changes whenever a clearing is added/removed or its owner is shown/hidden (lets ProceduralGrass regrow).
        public static int Signature()
        {
            int h = 17;
            foreach (var c in all)
                if (c.Owner != null && c.Owner.activeInHierarchy)
                    h = unchecked(h * 31 + c.Owner.GetHashCode() * 7 + c.Line.Length + c.Bounds.GetHashCode());
            return h;
        }

        public static bool BlocksTree(float wx, float wz) => Blocks(wx, wz, true);
        public static bool BlocksGrass(float wx, float wz) => Blocks(wx, wz, false);

        /// True if any clearing overlaps this world rectangle (lets callers skip the per-point test entirely).
        public static bool Any(Rect area)
        {
            Prune();
            foreach (var c in all)
                if (c.Owner.activeInHierarchy && c.Bounds.Overlaps(area)) return true;
            return false;
        }

        static bool Blocks(float wx, float wz, bool tree)
        {
            var p = new Vector2(wx, wz);
            var key = Bucket(p);
            for (int ci = all.Count - 1; ci >= 0; ci--)
            {
                var c = all[ci];
                if (c.Owner == null) { all.RemoveAt(ci); continue; }
                if (!c.Owner.activeInHierarchy || !c.Bounds.Contains(p)) continue;
                if (!c.Buckets.TryGetValue(key, out var segs)) continue;

                float r = tree ? c.TreeRadius : c.GrassRadius;
                float r2 = r * r;
                foreach (int i in segs)
                {
                    Vector2 a = c.Line[i], ab = c.Line[i + 1] - a;
                    float t = ab.sqrMagnitude > 1e-8f ? Mathf.Clamp01(Vector2.Dot(p - a, ab) / ab.sqrMagnitude) : 0f;
                    if ((a + ab * t - p).sqrMagnitude <= r2) return true;
                }
            }
            return false;
        }

        /// 0..1 how much of the road's shoulder texture belongs here: 1 out to the asphalt edge (grass radius),
        /// easing to 0 at the tree clearance edge (+ extra metres, at most BankReach). Used by TerrainPainter so roads blend into the ground.
        public static float ShoulderWeight(float wx, float wz, float extra = ShoulderSoftness)
        {
            var p = new Vector2(wx, wz);
            var key = Bucket(p);
            float best = 0f;
            foreach (var c in all)
            {
                if (c.Owner == null || !c.Owner.activeInHierarchy || !c.Bounds.Contains(p)) continue;
                if (!c.Buckets.TryGetValue(key, out var segs)) continue;

                float d2 = float.MaxValue;
                foreach (int i in segs)
                {
                    Vector2 a = c.Line[i], ab = c.Line[i + 1] - a;
                    float t = ab.sqrMagnitude > 1e-8f ? Mathf.Clamp01(Vector2.Dot(p - a, ab) / ab.sqrMagnitude) : 0f;
                    d2 = Mathf.Min(d2, (a + ab * t - p).sqrMagnitude);
                }
                float w = 1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(c.GrassRadius, c.TreeRadius + extra, Mathf.Sqrt(d2)));
                best = Mathf.Max(best, w);
            }
            return best;
        }

        static void Prune() => all.RemoveAll(c => c.Owner == null);

        static Vector2Int Bucket(Vector2 p) =>
            new(Mathf.FloorToInt(p.x / BucketSize), Mathf.FloorToInt(p.y / BucketSize));
    }
}
