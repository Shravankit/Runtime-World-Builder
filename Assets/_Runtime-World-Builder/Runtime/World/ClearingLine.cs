using UnityEngine;

namespace RuntimeWorldBuilder.Runtime.World
{
    /// A saved road / river / lake clearing: keeps trees and procedural grass away from a centre line while enabled.
    /// Created by world import (runtime and Editor), so imported roads and water stay free of grass.
    public class ClearingLine : MonoBehaviour
    {
        [Tooltip("Centre line, world X / Z")]
        public Vector2[] line;
        public float treeRadius = 4f, grassRadius = 3f;

        void OnEnable()
        {
            VegetationClearings.Add(gameObject, line, treeRadius, grassRadius);
            ProceduralGrass.InvalidateAll();
        }

        void OnDisable()
        {
            VegetationClearings.Remove(gameObject);
            ProceduralGrass.InvalidateAll();
        }
    }
}
