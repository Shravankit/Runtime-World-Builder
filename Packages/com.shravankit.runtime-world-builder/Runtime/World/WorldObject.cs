using UnityEngine;

namespace RuntimeWorldBuilder.Runtime.World
{
    /// Lets the same building code run in Play mode and in the editor's World Editor window.
    public static class WorldObject
    {
        /// <summary>Destroys an object: at the end of the frame while playing, at once in the editor (where Unity allows only that).</summary>
        public static void Destroy(Object o)
        {
            if (Application.isPlaying) Object.Destroy(o);
            else Object.DestroyImmediate(o);
        }
    }
}
