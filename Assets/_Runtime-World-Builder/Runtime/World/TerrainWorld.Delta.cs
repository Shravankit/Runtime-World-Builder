using System.Collections.Generic;
using UnityEngine;

namespace RuntimeWorldBuilder.Runtime.World
{
    /// Every height sample a feature (road, river...) changed, with its value before and after.
    /// This is what lets a feature be moved or deleted without touching the rest of the terrain.
    public sealed class HeightDelta
    {
        public struct Cell
        {
            public int X, Z;                // index inside the chunk's Heights[z, x]
            public float Before, After;     // normalized 0..1
        }

        public readonly Dictionary<Vector2Int, List<Cell>> Chunks = new();

        public bool IsEmpty => Chunks.Count == 0;

        /// Empty record, or a copy that can be added to while the original stays as it is (undo needs it).
        public HeightDelta(HeightDelta from = null)
        {
            if (from == null) return;
            foreach (var kv in from.Chunks) Chunks[kv.Key] = new List<Cell>(kv.Value);
        }

        public void Add(Vector2Int chunk, int x, int z, float before, float after)
        {
            if (!Chunks.TryGetValue(chunk, out var list)) Chunks[chunk] = list = new List<Cell>();
            list.Add(new Cell { X = x, Z = z, Before = before, After = after });
        }
    }

    public partial class TerrainWorld
    {
        /// Gives the terrain back the values it had before a feature changed it.
        /// A sample that still holds the value the feature wrote gets its old value back; one changed later by
        /// something else (another road, a brush stroke) loses only this feature's change and keeps the later one.
        /// Undoable; nests inside BeginEdit/EndEdit.
        public void RestoreDelta(HeightDelta delta)
        {
            if (delta == null || delta.IsEmpty) return;

            BeginEdit("Restore terrain");
            foreach (var kv in delta.Chunks)
            {
                if (!chunks.TryGetValue(kv.Key, out var d)) continue;

                var H = d.Heights;
                var list = kv.Value;
                bool touched = false;
                int rx0 = int.MaxValue, rz0 = int.MaxValue, rx1 = -1, rz1 = -1;

                for (int i = list.Count - 1; i >= 0; i--)       // newest first, so repeated edits unwind correctly
                {
                    var c = list[i];
                    if (Mathf.Abs(c.Before - c.After) < 1e-7f) continue;

                    if (!touched) { Touch(d); touched = true; }
                    // Give back only this feature's own change. Where something else edited the sample later (another
                    // road, a brush), its change stays on top. Skipping those samples instead left a mix of restored and
                    // unrestored points, which showed up as sharp spikes beside overlapping roads.
                    H[c.Z, c.X] = Mathf.Abs(H[c.Z, c.X] - c.After) <= 1e-5f
                        ? c.Before
                        : Mathf.Clamp01(H[c.Z, c.X] + (c.Before - c.After));
                    if (c.X < rx0) rx0 = c.X; if (c.X > rx1) rx1 = c.X;
                    if (c.Z < rz0) rz0 = c.Z; if (c.Z > rz1) rz1 = c.Z;
                }
                if (rx1 >= 0) CommitRegion(d, new Region(rx0, rz0, rx1, rz1));
            }
            EndEdit();
        }
    }
}