using System;
using System.Collections.Generic;
using RuntimeWorldBuilder.Runtime.Stamp;
using UnityEngine;

namespace RuntimeWorldBuilder.Runtime.World
{
    public partial class TerrainWorld
    {
        // ---------- settings ----------
        public int MaxHistory = 30;
        public long MaxHistoryBytes = 256L * 1024 * 1024;

        // ---------- state ----------
        readonly List<Op> undoStack = new();
        readonly List<Op> redoStack = new();

        int depth;
        string pendingLabel;
        Dictionary<Vector2Int, Snap> pendingSnaps;
        List<HeightmapStamp> pendingStamps;
        List<EditHook> pendingHooks;

        public event Action HistoryChanged;
        /// Raised at the end of every edit that touched the terrain, while its undo step is still open: whatever a
        /// listener changes (rivers following the ground) belongs to the same step.
        public static event Action<TerrainWorld> EditEnding;

        public bool CanUndo => depth == 0 && undoStack.Count > 0;
        public bool CanRedo => depth == 0 && redoStack.Count > 0;
        public string UndoLabel => undoStack.Count > 0 ? undoStack[undoStack.Count - 1].Label : "";
        public string RedoLabel => redoStack.Count > 0 ? redoStack[redoStack.Count - 1].Label : "";

        // ---------- operations ----------
        abstract class Op
        {
            public string Label;
            public abstract long Bytes { get; }
            public abstract void Undo(TerrainWorld w);
            public abstract void Redo(TerrainWorld w);
            /// Called when this step was undone and can never be redone any more (a new edit cleared the redo stack).
            public virtual void Discard() { }
        }

        sealed class Snap
        {
            public Vector2Int Coord;
            public float[,] Before, After;
            public bool DirtyBefore, DirtyAfter;
        }

        /// Extra things that belong to an edit (roads, rivers, lakes...). Run when the step is undone / redone / discarded.
        sealed class EditHook
        {
            public Action OnUndo, OnRedo, OnDiscard;
        }

        static void Run(Action a)
        {
            if (a == null) return;
            try { a(); }
            catch (Exception e) { Debug.LogException(e); }
        }

        sealed class EditOp : Op
        {
            public readonly List<Snap> Snaps = new();
            public readonly List<HeightmapStamp> AddedStamps = new();
            public readonly List<EditHook> Hooks = new();

            public override long Bytes
            {
                get { long b = 0; foreach (var s in Snaps) b += (s.Before.LongLength + s.After.LongLength) * 4; return b; }
            }

            public override void Undo(TerrainWorld w)
            {
                foreach (var st in AddedStamps) w.stamps.Remove(st);
                foreach (var sn in Snaps) w.Restore(sn.Coord, sn.Before, sn.DirtyBefore);
                for (int i = Hooks.Count - 1; i >= 0; i--) Run(Hooks[i].OnUndo);
            }

            public override void Redo(TerrainWorld w)
            {
                foreach (var st in AddedStamps) if (!w.stamps.Contains(st)) w.stamps.Add(st);
                foreach (var sn in Snaps) w.Restore(sn.Coord, sn.After, sn.DirtyAfter);
                foreach (var h in Hooks) Run(h.OnRedo);
            }

            public override void Discard()
            {
                foreach (var h in Hooks) Run(h.OnDiscard);
            }
        }

        sealed class ExtendOp : Op
        {
            public Vector2Int OldMin, OldMax;
            public int L, R, D, U;
            public List<Vector2Int> Created;

            public override long Bytes => 256;

            public override void Undo(TerrainWorld w)
            {
                foreach (var c in Created) w.RemoveChunk(c);
                w.Min = OldMin; w.Max = OldMax;
                w.Version++;
            }

            public override void Redo(TerrainWorld w) => w.ExtendInternal(L, R, D, U);
        }

        // ---------- recording ----------
        /// Start grouping changes into ONE undo step (e.g. mouse-down of a brush stroke). Calls can nest.
        public void BeginEdit(string label)
        {
            if (depth++ > 0) return;
            pendingLabel = label;
            pendingSnaps = new Dictionary<Vector2Int, Snap>();
            pendingStamps = new List<HeightmapStamp>();
            pendingHooks = new List<EditHook>();
        }

        /// Snapshot a chunk BEFORE you change its Heights. Safe to call repeatedly.
        public void Touch(TerrainChunkData d)
        {
            if (depth == 0 || pendingSnaps.ContainsKey(d.Coord)) return;
            pendingSnaps[d.Coord] = new Snap
            {
                Coord = d.Coord,
                Before = (float[,])d.Heights.Clone(),
                DirtyBefore = d.Dirty,
            };
        }

        /// Attach non-terrain results (road / river / lake objects) to the CURRENT edit group.
        /// Call between BeginEdit and EndEdit. onUndo / onRedo run with the step; onDiscard runs when the
        /// step was undone and then thrown away, so you can destroy the hidden objects.
        public void AddEditHook(Action onUndo, Action onRedo, Action onDiscard = null)
        {
            if (depth == 0 || pendingHooks == null)
            {
                Debug.LogWarning("TerrainWorld.AddEditHook must be called between BeginEdit and EndEdit.");
                return;
            }
            pendingHooks.Add(new EditHook { OnUndo = onUndo, OnRedo = onRedo, OnDiscard = onDiscard });
        }

        void NoteStampAdded(HeightmapStamp st) { if (depth > 0) pendingStamps.Add(st); }

        /// Finish the group and push it on the undo stack (nothing is pushed if nothing changed).
        public void EndEdit()
        {
            if (depth == 0) return;
            if (depth == 1 && pendingSnaps.Count > 0)
            {
                Run(() => EditEnding?.Invoke(this));
                depth = 1;                                  // even if a listener failed half way through its own edit
            }
            if (--depth > 0) return;

            var op = new EditOp { Label = pendingLabel };
            foreach (var sn in pendingSnaps.Values)
            {
                if (!chunks.TryGetValue(sn.Coord, out var d)) continue;
                if (SameHeights(sn.Before, d.Heights)) { d.Dirty = sn.DirtyBefore; continue; }   // touched but unchanged

                sn.After = (float[,])d.Heights.Clone();
                sn.DirtyAfter = d.Dirty;
                op.Snaps.Add(sn);
            }
            op.AddedStamps.AddRange(pendingStamps);
            op.Hooks.AddRange(pendingHooks);
            pendingSnaps = null; pendingStamps = null; pendingHooks = null;

            if (op.Snaps.Count == 0 && op.AddedStamps.Count == 0 && op.Hooks.Count == 0) return;
            PushOp(op);
        }

        static bool SameHeights(float[,] a, float[,] b)
        {
            int n0 = a.GetLength(0), n1 = a.GetLength(1);
            for (int z = 0; z < n0; z++)
                for (int x = 0; x < n1; x++)
                    if (a[z, x] != b[z, x]) return false;
            return true;
        }

        void PushOp(Op op)
        {
            DiscardRedo();
            undoStack.Add(op);
            TrimHistory();
            HistoryChanged?.Invoke();
        }

        void DiscardRedo()
        {
            foreach (var o in redoStack) o.Discard();
            redoStack.Clear();
        }

        void TrimHistory()
        {
            long total = 0;
            foreach (var o in undoStack) total += o.Bytes;
            while (undoStack.Count > 1 && (undoStack.Count > MaxHistory || total > MaxHistoryBytes))
            {
                total -= undoStack[0].Bytes;
                undoStack.RemoveAt(0);
            }
        }

        // ---------- undo / redo ----------
        public bool Undo()
        {
            if (!CanUndo) return false;
            var op = undoStack[undoStack.Count - 1];
            undoStack.RemoveAt(undoStack.Count - 1);
            op.Undo(this);
            redoStack.Add(op);
            HistoryChanged?.Invoke();
            return true;
        }

        public bool Redo()
        {
            if (!CanRedo) return false;
            var op = redoStack[redoStack.Count - 1];
            redoStack.RemoveAt(redoStack.Count - 1);
            op.Redo(this);
            undoStack.Add(op);
            HistoryChanged?.Invoke();
            return true;
        }

        public void ClearHistory()
        {
            DiscardRedo();
            undoStack.Clear();
            depth = 0;
            pendingSnaps = null; pendingStamps = null; pendingHooks = null;
            HistoryChanged?.Invoke();
        }

        void Restore(Vector2Int c, float[,] src, bool dirty)
        {
            if (!chunks.TryGetValue(c, out var d)) return;
            Array.Copy(src, d.Heights, src.Length);
            d.Terrain.terrainData.SetHeights(0, 0, d.Heights);
            int last = s.heightmapResolution - 1;
            QueuePaint(d, new Region(0, 0, last, last));
            d.Dirty = dirty;
            Version++;
        }
    }
}