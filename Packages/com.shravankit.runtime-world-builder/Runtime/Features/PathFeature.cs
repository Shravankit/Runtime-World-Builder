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
        public FeatureMaterials Mats;             // for rebuilding it when the ground or a neighbour changes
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
            f.Mats = mats;

            RiverData river = null;
            bool ok = false;
            world.BeginEdit(f.Name);
            try
            {
                // roads already in the river's way are taken out first and come back with a bridge
                var roads = RoadsNear(f, f.Control);
                foreach (var r in roads) TakeOut(world, r);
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
                            () => { if (root != null) WorldObject.Destroy(root); });
                    }
                    foreach (var r in roads) PutBack(world, s, r, r.Control, r.Mats);
                }
            }
            finally { world.EndEdit(); }
            if (!ok) WorldObject.Destroy(root);
            return ok ? f : null;
        }

        /// Moves / adds / removes control points: gives the old terrain back, then builds the path again.
        /// Roads beside a moved river are rebuilt with it, so their bridges end up where the water is now.
        public static bool Rebuild(TerrainWorld world, TerrainSettings s, PathFeature f, List<Vector2> control, FeatureMaterials mats)
        {
            if (f == null || f.Root == null || !Valid(control, f.Kind)) return false;   // checked first: nothing is touched on failure

            world.BeginEdit("Edit " + f.Name);
            try
            {
                var roads = RoadsNear(f, control);
                foreach (var r in roads) TakeOut(world, r);
                TakeOut(world, f);
                bool ok = PutBack(world, s, f, new List<Vector2>(control), mats);
                foreach (var r in roads) PutBack(world, s, r, r.Control, r.Mats);
                return ok;
            }
            finally { world.EndEdit(); }
        }

        /// First half of a rebuild: hides the path and gives its terrain back, so nothing "sees" its old self.
        static void TakeOut(TerrainWorld world, PathFeature f)
        {
            if (f.River != null) WaterRegistry.Remove(f.River);
            f.Root.SetActive(false);
            world.RestoreDelta(f.Delta);
        }

        /// Second half of a rebuild: builds a path that was taken out again, along control.
        static bool PutBack(TerrainWorld world, TerrainSettings s, PathFeature f, List<Vector2> control, FeatureMaterials mats)
        {
            var root = new GameObject(f.Name);
            root.transform.SetParent(f.Root.transform.parent, false);
            var delta = new HeightDelta();
            var draft = new PathFeature { Kind = f.Kind, Control = control, Road = f.Road, Width = f.Width, Depth = f.Depth, Seed = f.Seed };

            RiverData river = null;
            bool ok = false;
            try { ok = Build(world, s, draft, mats, root.transform, delta, out river); }
            finally
            {
                if (ok) { f.Mats = mats; Swap(world, f, root, delta, control, river); }
                else
                {
                    WorldObject.Destroy(root);
                    f.Root.SetActive(true);
                    if (f.River != null) WaterRegistry.Add(f.River);
                }
            }
            return ok;
        }

        /// Replaces what a path consists of by a newly built version, and back again on undo.
        static void Swap(TerrainWorld world, PathFeature f, GameObject root, HeightDelta delta, List<Vector2> control, RiverData river)
        {
            var old = (f.Root, f.Delta, f.Control, f.River);
            var now = (Root: root, Delta: delta, Control: control, River: river);

            void Use((GameObject Root, HeightDelta Delta, List<Vector2> Control, RiverData River) v)
            {
                if (f.Root != null) f.Root.SetActive(false);
                if (f.River != null) WaterRegistry.Remove(f.River);
                (f.Root, f.Delta, f.Control, f.River) = v;
                if (f.Root != null) f.Root.SetActive(true);
                if (f.River != null) WaterRegistry.Add(f.River);
            }

            Use(now);
            world.AddEditHook(() => Use(old), () => Use(now), () => { if (root != null) WorldObject.Destroy(root); });
        }

        /// Roads whose surface lies on ground a river shapes (its old course and the new one); none if f is a road.
        static List<PathFeature> RoadsNear(PathFeature f, List<Vector2> control)
        {
            if (f.Kind != FeatureKind.River) return new List<PathFeature>();
            var line = PathSpline.Sample(control, RiverSpacing * 2f);
            if (f.River != null) foreach (var p in f.River.Points) line.Add(new Vector2(p.x, p.z));
            return RoadsNear(line, f.Width * 0.5f + Mathf.Max(f.Width * 3f, 20f));
        }

        /// Roads with a mesh piece (road or bridge, about 100 m long) within margin of any of these points.
        static List<PathFeature> RoadsNear(List<Vector2> points, float margin)
        {
            var found = new List<PathFeature>();
            foreach (var road in FeatureRegistry.All)
            {
                if (road.Kind != FeatureKind.Road || road.Root == null) continue;
                foreach (var mf in road.Root.GetComponentsInChildren<MeshFilter>())
                {
                    var b = mf.sharedMesh.bounds;                // road meshes are built in world space
                    if (!points.Exists(p => p.x > b.min.x - margin && p.x < b.max.x + margin &&
                                            p.y > b.min.z - margin && p.y < b.max.z + margin)) continue;
                    found.Add(road);
                    break;
                }
            }
            return found;
        }

        /// <summary>Switches on river and road repair after terrain edits. Play mode calls it by itself, the World Editor when it opens a world.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        public static void FollowEdits()
        {
            TerrainWorld.EditEnding -= KeepRiversInGround;       // entering Play mode without a domain reload
            TerrainWorld.EditEnding += KeepRiversInGround;
        }

        /// Runs at the end of every terrain edit (brush, stamp, lake, road, erosion). A river whose ground was changed is
        /// cut into the ground again, and roads crossing it are rebuilt to fit. Part of the same undo step.
        static void KeepRiversInGround(TerrainWorld world)
        {
            if (!Core.Service.ServiceRegistry.TryResolve<TerrainSettings>(out var s)) return;
            const float RoadMargin = 15f;

            // roads beside the damage give their ground back first, so the river is cut into natural ground
            var bad = new List<Vector2>();
            foreach (var f in FeatureRegistry.All) if (f.River != null) WaterBuilder.NeedsRecut(world, s, f.River, bad);
            if (bad.Count == 0) return;
            var roads = RoadsNear(bad, RoadMargin);
            foreach (var r in roads) TakeOut(world, r);

            // a lowered river can leave another one that flows into it hanging, so look again until all of them fit
            var moved = new List<Vector2>();
            for (int pass = 0; pass < 3; pass++)
            {
                bool any = false;
                foreach (var f in FeatureRegistry.All)
                {
                    if (f.River == null || f.Root == null || !WaterBuilder.NeedsRecut(world, s, f.River)) continue;
                    any = true;
                    var old = f.River;
                    var root = new GameObject(f.Name);
                    root.transform.SetParent(f.Root.transform.parent, false);
                    var delta = new HeightDelta(f.Delta);
                    WaterRegistry.Remove(old);
                    var river = WaterBuilder.RecutRiver(world, s, old, f.Width, f.Depth, f.Seed, f.Mats, root.transform, delta);
                    Swap(world, f, root, delta, f.Control, river);
                    for (int i = 0; i < old.Points.Count; i++)
                        if (WaterBuilder.Moved(old, river, i)) moved.Add(new Vector2(old.Points[i].x, old.Points[i].z));
                }
                if (!any) break;
            }
            foreach (var r in RoadsNear(moved, RoadMargin))
                if (!roads.Contains(r)) { TakeOut(world, r); roads.Add(r); }
            foreach (var r in roads) PutBack(world, s, r, r.Control, r.Mats);
            foreach (var f in FeatureRegistry.All) if (f.River != null) WaterBuilder.AcceptFit(world, s, f.River);
        }

        /// Removes the road / river and gives its terrain back.
        public static bool Delete(TerrainWorld world, PathFeature f)
        {
            if (f == null || f.Root == null) return false;
            var root = f.Root; var river = f.River;

            world.BeginEdit("Delete " + f.Name);
            var roads = RoadsNear(f, f.Control);        // roads over a deleted river need no bridge any more
            foreach (var r in roads) TakeOut(world, r);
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
            if (roads.Count > 0 && Core.Service.ServiceRegistry.TryResolve<TerrainSettings>(out var s))
                foreach (var r in roads) PutBack(world, s, r, r.Control, r.Mats);
            world.EndEdit();
            return true;
        }
    }
}