using System.Collections.Generic;
using RuntimeWorldBuilder.Runtime.World;
using RuntimeWorldBuilder.SO.Settings;
using UnityEngine;

namespace RuntimeWorldBuilder.Runtime.Features
{
    public enum FeatureKind { Road, River }

    /// A road or river that stays editable after it is built: its control points, its style, the objects it spawned
    /// and a record of exactly which terrain samples it changed (so they can be given back).
    public sealed class PathFeature
    {
        public FeatureKind Kind;
        public string Name;
        public List<Vector2> Control = new();     // the points the user clicked (x = world X, y = world Z)
        public RoadStyle Road;                    // roads only
        public float Width, Depth, Seed;          // rivers only (Seed keeps the meander the same when editing)
        public GameObject Root;                   // parent of every mesh this feature spawned
        public HeightDelta Delta;                 // terrain samples changed by this feature
        public RiverData River;                   // rivers only: what roads use to detect water

        public float HalfWidth => Kind == FeatureKind.Road ? (Road != null ? Road.width * 0.5f : 4f) : Width * 0.5f;
    }

    /// All editable roads and rivers currently in the world.
    public static class FeatureRegistry
    {
        static readonly List<PathFeature> all = new();
        public static IReadOnlyList<PathFeature> All => all;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics() => all.Clear();

        public static void Add(PathFeature f) { if (!all.Contains(f)) all.Add(f); }
        public static void Remove(PathFeature f) => all.Remove(f);
        public static void Clear() => all.Clear();

        /// Nearest control point within radius. only = restrict to one feature (null = any).
        public static bool TryPickPoint(Vector2 p, float radius, PathFeature only, out PathFeature found, out int index)
        {
            found = null; index = -1;
            float best = radius * radius;
            foreach (var f in all)
            {
                if (only != null && f != only) continue;
                for (int i = 0; i < f.Control.Count; i++)
                {
                    float d2 = (f.Control[i] - p).sqrMagnitude;
                    if (d2 <= best) { best = d2; found = f; index = i; }
                }
            }
            return found != null;
        }

        /// Nearest point on a path's curve. segment = index of the control segment it lies on (insert at segment + 1).
        public static bool TryPickPath(Vector2 p, float tolerance, PathFeature only,
            out PathFeature found, out int segment, out Vector2 closest)
        {
            found = null; segment = -1; closest = default;
            float best = float.MaxValue;

            foreach (var f in all)
            {
                if (only != null && f != only) continue;
                if (f.Control.Count < 2) continue;

                float reach = Mathf.Max(tolerance, f.HalfWidth);
                var curve = PathSpline.Sample(f.Control, 3f);
                for (int i = 0; i < curve.Count; i++)
                {
                    float d = (curve[i] - p).magnitude;
                    if (d <= reach && d < best) { best = d; found = f; closest = curve[i]; }
                }
            }
            if (found == null) return false;

            // which control segment is that curve point nearest to?
            float bestSeg = float.MaxValue;
            for (int i = 0; i < found.Control.Count - 1; i++)
            {
                Vector2 a = found.Control[i], b = found.Control[i + 1], ab = b - a;
                float len2 = ab.sqrMagnitude;
                float t = len2 > 1e-8f ? Mathf.Clamp01(Vector2.Dot(closest - a, ab) / len2) : 0f;
                float d = (closest - (a + ab * t)).sqrMagnitude;
                if (d < bestSeg) { bestSeg = d; segment = i; }
            }
            return true;
        }

        /// A feature of this kind with either end near p (used to continue / extend it, so roads join instead of
        /// overlapping). If the FIRST point matched, the control list is replaced by a reversed copy so the caller
        /// can always append at the end; the path itself is the same.
        public static bool TryFindEnd(Vector2 p, float radius, FeatureKind kind, out PathFeature found)
        {
            found = null;
            float best = float.MaxValue;
            bool atStart = false;
            foreach (var f in all)
            {
                if (f.Kind != kind || f.Control.Count < 2) continue;
                float r = Mathf.Max(radius, f.HalfWidth * 4f);       // a click anywhere on the road's end counts
                float dEnd = (f.Control[f.Control.Count - 1] - p).magnitude;
                float dStart = (f.Control[0] - p).magnitude;
                if (dEnd <= r && dEnd < best) { best = dEnd; found = f; atStart = false; }
                if (dStart <= r && dStart < best) { best = dStart; found = f; atStart = true; }
            }
            if (found != null && atStart)
            {
                var rev = new List<Vector2>(found.Control);       // new list: undo keeps the old one untouched
                rev.Reverse();
                found.Control = rev;
            }
            return found != null;
        }
    }

    /// Create / edit / delete roads and rivers. Every call is ONE undo step.
    public static class FeatureOps
    {
        const float RoadSpacing = 2f, RiverSpacing = 3f;

        static bool Valid(List<Vector2> c, FeatureKind kind) =>
            c != null && c.Count >= 2 && PathSpline.Sample(c, kind == FeatureKind.Road ? RoadSpacing : RiverSpacing).Count >= 2;

        public static PathFeature CreateRoad(TerrainWorld world, TerrainSettings s, List<Vector2> control, RoadStyle style,
            FeatureMaterials mats, Transform parent)
        {
            if (!Valid(control, FeatureKind.Road)) return null;
            var f = new PathFeature
            {
                Kind = FeatureKind.Road,
                Name = "Road",
                Control = new List<Vector2>(control),
                Road = JsonUtility.FromJson<RoadStyle>(JsonUtility.ToJson(style)),   // own copy of the style
            };
            return Create(world, s, f, mats, parent);
        }

        public static PathFeature CreateRiver(TerrainWorld world, TerrainSettings s, List<Vector2> control, float width, float depth,
            FeatureMaterials mats, Transform parent)
        {
            if (!Valid(control, FeatureKind.River)) return null;
            var f = new PathFeature
            {
                Kind = FeatureKind.River,
                Name = "River",
                Control = new List<Vector2>(control),
                Width = width,
                Depth = depth,
                Seed = Random.Range(0f, 500f),
            };
            return Create(world, s, f, mats, parent);
        }

        static bool Build(TerrainWorld world, TerrainSettings s, PathFeature f, FeatureMaterials mats,
            Transform parent, HeightDelta delta, out RiverData river)
        {
            river = null;
            if (f.Kind == FeatureKind.Road)
                return RoadBuilder.BuildInternal(world, s, f.Control, f.Road, mats, parent, delta);

            river = WaterBuilder.CreateRiverInternal(world, s, f.Control, f.Width, f.Depth, f.Seed, mats, parent, delta);
            return river != null;
        }

        static PathFeature Create(TerrainWorld world, TerrainSettings s, PathFeature f, FeatureMaterials mats, Transform parent)
        {
            var root = new GameObject(f.Name);
            root.transform.SetParent(parent, false);
            var delta = new HeightDelta();

            RiverData river = null;
            bool ok = false;
            world.BeginEdit(f.Name);
            try { ok = Build(world, s, f, mats, root.transform, delta, out river); }
            finally
            {
                if (ok)
                {
                    f.Root = root; f.Delta = delta; f.River = river;
                    FeatureRegistry.Add(f);
                    world.AddEditHook(
                        () =>
                        {
                            if (root != null) root.SetActive(false);
                            FeatureRegistry.Remove(f);
                            if (f.River != null) WaterRegistry.Remove(f.River);
                        },
                        () =>
                        {
                            if (root != null) root.SetActive(true);
                            FeatureRegistry.Add(f);
                            if (f.River != null) WaterRegistry.Add(f.River);
                        },
                        () => { if (root != null) UnityEngine.Object.Destroy(root); });
                }
                world.EndEdit();
            }
            if (!ok) UnityEngine.Object.Destroy(root);
            return ok ? f : null;
        }

        /// Moves / adds / removes control points: gives the old terrain back, then builds the path again.
        public static bool Rebuild(TerrainWorld world, TerrainSettings s, PathFeature f, List<Vector2> control, FeatureMaterials mats)
        {
            if (f == null || f.Root == null || !Valid(control, f.Kind)) return false;   // checked first: nothing is touched on failure

            var oldRoot = f.Root; var oldDelta = f.Delta; var oldRiver = f.River; var oldControl = f.Control;
            var newControl = new List<Vector2>(control);
            var newRoot = new GameObject(f.Name);
            newRoot.transform.SetParent(oldRoot.transform.parent, false);
            var newDelta = new HeightDelta();

            var draft = new PathFeature
            {
                Kind = f.Kind,
                Name = f.Name,
                Control = newControl,
                Road = f.Road,
                Width = f.Width,
                Depth = f.Depth,
                Seed = f.Seed,
            };

            RiverData newRiver = null;
            bool ok = false;
            world.BeginEdit("Edit " + f.Name);
            try
            {
                if (oldRiver != null) WaterRegistry.Remove(oldRiver);      // so the new path does not "see" its old self
                oldRoot.SetActive(false);                                  // same for roads: its old mesh is not a junction
                world.RestoreDelta(oldDelta);
                ok = Build(world, s, draft, mats, newRoot.transform, newDelta, out newRiver);
            }
            finally
            {
                if (ok)
                {
                    oldRoot.SetActive(false);
                    f.Root = newRoot; f.Delta = newDelta; f.Control = newControl; f.River = newRiver;
                    if (newRiver != null) WaterRegistry.Add(newRiver);

                    world.AddEditHook(
                        () =>   // undo
                        {
                            if (newRoot != null) newRoot.SetActive(false);
                            if (oldRoot != null) oldRoot.SetActive(true);
                            f.Root = oldRoot; f.Delta = oldDelta; f.Control = oldControl;
                            if (newRiver != null) WaterRegistry.Remove(newRiver);
                            f.River = oldRiver;
                            if (oldRiver != null) WaterRegistry.Add(oldRiver);
                        },
                        () =>   // redo
                        {
                            if (oldRoot != null) oldRoot.SetActive(false);
                            if (newRoot != null) newRoot.SetActive(true);
                            f.Root = newRoot; f.Delta = newDelta; f.Control = newControl;
                            if (oldRiver != null) WaterRegistry.Remove(oldRiver);
                            f.River = newRiver;
                            if (newRiver != null) WaterRegistry.Add(newRiver);
                        },
                        () => { if (newRoot != null) UnityEngine.Object.Destroy(newRoot); });
                }
                else
                {
                    oldRoot.SetActive(true);
                    if (oldRiver != null) WaterRegistry.Add(oldRiver);
                }
                world.EndEdit();
            }
            if (!ok) UnityEngine.Object.Destroy(newRoot);
            return ok;
        }

        /// Removes the road / river and gives its terrain back.
        public static bool Delete(TerrainWorld world, PathFeature f)
        {
            if (f == null || f.Root == null) return false;
            var root = f.Root; var river = f.River;

            world.BeginEdit("Delete " + f.Name);
            world.RestoreDelta(f.Delta);
            root.SetActive(false);
            FeatureRegistry.Remove(f);
            if (river != null) WaterRegistry.Remove(river);

            world.AddEditHook(
                () =>
                {
                    if (root != null) root.SetActive(true);
                    FeatureRegistry.Add(f);
                    if (river != null) WaterRegistry.Add(river);
                },
                () =>
                {
                    if (root != null) root.SetActive(false);
                    FeatureRegistry.Remove(f);
                    if (river != null) WaterRegistry.Remove(river);
                });
            world.EndEdit();
            return true;
        }
    }
}