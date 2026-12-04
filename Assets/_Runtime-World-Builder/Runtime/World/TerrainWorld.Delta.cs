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

        public void Add(Vector2Int chunk, int x, int z, float before, float after)
        {
            if (!Chunks.TryGetValue(chunk, out var list)) Chunks[chunk] = list = new List<Cell>();
            list.Add(new Cell { X = x, Z = z, Before = before, After = after });
        }
    }

    public partial class TerrainWorld
    {
        /// Gives the terrain back the values it had before a feature changed it.
        /// A sample is only restored if it still holds the value the feature wrote, so anything sculpted or built
        /// on top of it later (another road, a brush stroke) is left alone. Undoable; nests inside BeginEdit/EndEdit.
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
                    if (Mathf.Abs(H[c.Z, c.X] - c.After) > 1e-5f) continue;   // changed by someone else since
                    if (Mathf.Abs(c.Before - c.After) < 1e-7f) continue;

                    if (!touched) { Touch(d); touched = true; }
                    H[c.Z, c.X] = c.Before;
                    if (c.X < rx0) rx0 = c.X; if (c.X > rx1) rx1 = c.X;
                    if (c.Z < rz0) rz0 = c.Z; if (c.Z > rz1) rz1 = c.Z;
                }
                if (rx1 >= 0) CommitRegion(d, new Region(rx0, rz0, rx1, rz1));
            }
            EndEdit();
        }
    }
}