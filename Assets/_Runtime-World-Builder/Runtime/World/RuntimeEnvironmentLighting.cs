using UnityEngine;
using UnityEngine.Rendering;

namespace RuntimeWorldBuilder.Runtime.World
{
    /// Makes the world's ambient light independent of baked lighting data.
    /// In the Editor, Unity computes skybox ambient on the fly; in a build it only uses whatever was baked,
    /// which for a runtime-generated world is often stale or black, so terrain renders far too dark.
    /// This sets an explicit sky / horizon / ground ambient at startup and refreshes the environment.
    [DisallowMultipleComponent]
    public class RuntimeEnvironmentLighting : MonoBehaviour
    {
        [Header("Ambient (Trilight)")]
        public Color skyColor = new(0.55f, 0.66f, 0.80f);
        public Color equatorColor = new(0.48f, 0.50f, 0.48f);
        public Color groundColor = new(0.26f, 0.24f, 0.20f);
        [Range(0f, 2f)] public float ambientIntensity = 1f;

        [Header("Sun")]
        public Light sun;
        [Range(0f, 3f)] public float sunIntensity = 1.3f;

        [Header("Reflections")]
        [Range(0f, 1f)] public float reflectionIntensity = 0.6f;

        void Awake() => Apply();

        [ContextMenu("Apply now")]
        public void Apply()
        {
            RenderSettings.ambientMode = AmbientMode.Trilight;
            RenderSettings.ambientSkyColor = skyColor * ambientIntensity;
            RenderSettings.ambientEquatorColor = equatorColor * ambientIntensity;
            RenderSettings.ambientGroundColor = groundColor * ambientIntensity;
            RenderSettings.reflectionIntensity = reflectionIntensity;

            // In a player, changing ambientMode / colours does NOT recompute the ambient probe (only the Editor does);
            // URP shaders read the probe, so write it directly: sky from above, equator from the sides, ground from below.
            var sh = new SphericalHarmonicsL2();
            sh.AddAmbientLight(equatorColor * ambientIntensity);
            sh.AddDirectionalLight(Vector3.up, (skyColor - equatorColor) * ambientIntensity, 1f);
            sh.AddDirectionalLight(Vector3.down, (groundColor - equatorColor) * ambientIntensity, 1f);
            RenderSettings.ambientProbe = sh;

            if (sun == null) sun = RenderSettings.sun;
            if (sun == null)
                foreach (var l in FindObjectsByType<Light>(FindObjectsSortMode.None))
                    if (l.type == LightType.Directional) { sun = l; break; }
            if (sun != null) { sun.intensity = sunIntensity; RenderSettings.sun = sun; }

            DynamicGI.UpdateEnvironment();
        }

        void OnValidate() { if (Application.isPlaying) Apply(); }
    }
}
