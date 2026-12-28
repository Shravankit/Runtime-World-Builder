using System.Collections.Generic;
using UnityEngine;

namespace RuntimeWorldBuilder.Runtime.World
{
    /// Add to anything that should push grass aside (NPCs, vehicles, balls...).
    /// The walking preview player is handled automatically by ProceduralGrass.
    public class GrassInteractor : MonoBehaviour
    {
        [Tooltip("Radius of grass pushed aside, metres")]
        public float radius = 0.8f;
        [Tooltip("Offset from the transform to the point touching the ground")]
        public Vector3 offset;
        [Tooltip("Leave a flattened trail that slowly springs back")]
        public bool leaveTrail = true;

        internal static readonly List<GrassInteractor> All = new();

        public Vector3 Point => transform.position + offset;

        void OnEnable() => All.Add(this);
        void OnDisable() => All.Remove(this);
    }
}
