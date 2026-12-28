using UnityEngine;

namespace RuntimeWorldBuilder.EditorTools
{
    /// Counts the edits of the open world. Unity's undo system records this number; when Ctrl+Z changes it back, EditorWorld
    /// takes the same number of steps in the world's own history (which knows how to undo terrain, roads and water).
    public sealed class UndoMarker : ScriptableObject
    {
        public int step;
    }
}
