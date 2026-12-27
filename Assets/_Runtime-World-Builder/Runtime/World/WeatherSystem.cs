using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UIElements;

namespace RuntimeWorldBuilder.Runtime.World
{
    /// Time of day, fog and rain.
    /// - Sun angle, colour and ambient follow the clock (drives RuntimeEnvironmentLighting).
    /// - Rain is a particle system around the camera. Drops collide with the terrain and anything with a
    ///   collider, die where they hit (so overhangs shelter the ground) and spawn a small splash.
    /// - While it rains the terrain layers slowly turn glossy (wet) and dry out after it stops.
    [DisallowMultipleComponent]
    public class WeatherSystem : MonoBehaviour
    {
        [Header("Time of day")]
        [Range(0f, 24f)] public float hour = 13f;
        [Tooltip("Advance the clock automatically.")]
        public bool cycle;
        [Tooltip("Real seconds for one full in-game day when cycling.")]
        public float secondsPerDay = 240f;

        [Header("Weather")]
        [Range(0f, 1f)] public float rain;
        [Range(0f, 1f)] public float fog = 0.1f;
        [Tooltip("Drops per second at full rain.")]
        public int maxDropsPerSecond = 5000;
        [Tooltip("Width of the rain box around the camera (m). Smaller = denser for the same cost; fog hides the far rain.")]
        public float rainAreaSize = 40f;
        [Tooltip("Sideways wind on the drops (m/s, x = east, y = north).")]
        public Vector2 windPush = new(2.5f, 1f);
        [Tooltip("Seconds of full rain until the ground is soaked / seconds to dry out again.")]
        public float wetSeconds = 20f, drySeconds = 60f;
        [Range(0f, 1f)] public float wetSmoothness = 0.85f;
        [Tooltip("Optional. Left empty, 'Sprites/Default' is used (already kept in builds by this project).")]
        public Material rainMaterial;

        [Header("Rain shapes the terrain")]
        [Tooltip("Rain slowly carves gullies and fills hollows around the camera. Each pass is one undo step ('Rain erosion').")]
        public bool rainErodesTerrain;
        [Tooltip("Seconds of rain between erosion passes.")]
        public float erosionEverySeconds = 15f;
        [Tooltip("Radius (m) of ground eroded around the point below the camera.")]
        public float erosionRadius = 80f;
        [Tooltip("Raindrops simulated per pass at full rain.")]
        public int erosionDroplets = 4000;

        [Header("References")]
        public RuntimeEnvironmentLighting lighting;
        public UIDocument uiDocument;

        ParticleSystem rainPs, splashPs;
        ParticleSystemRenderer rainRenderer;
        Color baseSky, baseEquator, baseGround;
        float baseSunIntensity, sunYaw;
        float wet;                                   // 0 dry .. 1 soaked
        float rainTime;                              // seconds of rain since the last erosion pass
        float appliedHour = -1f, appliedRain = -1f, appliedWet = -1f;
        readonly Dictionary<TerrainLayer, float> drySmoothness = new();

        // ---------------- lifecycle ----------------

        /// <summary>Finds references, remembers the "clear noon" lighting as the base, builds the rain and binds the UI.</summary>
        void Start()
        {
            if (lighting == null) lighting = FindFirstObjectByType<RuntimeEnvironmentLighting>();
            if (lighting != null)
            {
                lighting.Apply();      // make sure lighting.sun is resolved
                baseSky = lighting.skyColor; baseEquator = lighting.equatorColor; baseGround = lighting.groundColor;
                baseSunIntensity = lighting.sunIntensity;
                if (lighting.sun != null) sunYaw = lighting.sun.transform.eulerAngles.y;
            }
            // work on a copy of the skybox so dimming it for rain never edits the project's asset
            if (RenderSettings.skybox != null)
            {
                skyAsset = RenderSettings.skybox;
                RenderSettings.skybox = new Material(skyAsset);
                if (skyAsset.HasProperty("_Exposure")) baseExposure = skyAsset.GetFloat("_Exposure");
                if (skyAsset.HasProperty("_SkyTint")) baseSkyTint = skyAsset.GetColor("_SkyTint");
            }
            CreateRain();
            CreateSkyProbe();
            BindUI();
        }

        Camera skyCam;
        RenderTexture skyCube;
        static readonly int RainAmountId = Shader.PropertyToID("_RainAmount");

        /// <summary>
        /// Sets up a sky-only cubemap used as the scene's default reflection. Unity's default reflection is baked in
        /// the Editor and never updates at runtime, so water and wet ground reflected a stale sky that didn't follow
        /// time of day or rain. (A realtime ReflectionProbe doesn't help here: this project renders Forward+.)
        /// The cubemap is re-rendered only when time / weather change (see RenderSkyReflection).
        /// </summary>
        void CreateSkyProbe()
        {
            skyCube = new RenderTexture(128, 128, 16, RenderTextureFormat.DefaultHDR)
            {
                dimension = UnityEngine.Rendering.TextureDimension.Cube,
                useMipMap = true,            // rough surfaces sample blurrier mips
                autoGenerateMips = true,
                name = "SkyReflection",
            };
            var go = new GameObject("SkyReflectionCamera");
            go.transform.SetParent(transform, false);
            skyCam = go.AddComponent<Camera>();
            skyCam.enabled = false;                  // only renders when asked
            skyCam.cullingMask = 0;                  // sky only: cheap, and correct from anywhere in the world
            skyCam.clearFlags = CameraClearFlags.Skybox;
            skyCam.farClipPlane = 10f;
            RenderSettings.defaultReflectionMode = UnityEngine.Rendering.DefaultReflectionMode.Custom;
        }

        /// <summary>Re-captures the sky into the reflection cubemap and makes it the scene's default reflection.</summary>
        void RenderSkyReflection()
        {
            if (skyCam == null || skyCube == null) return;
            skyCam.RenderToCubemap(skyCube);
            RenderSettings.customReflectionTexture = skyCube;
        }

        Material skyAsset;
        float baseExposure = 1.3f;
        Color baseSkyTint = new(0.5f, 0.5f, 0.5f);

        /// <summary>Puts the terrain layers back to their dry smoothness so assets aren't left modified.</summary>
        void OnDisable()
        {
            // shortcut: TerrainLayers are shared assets; we edit them live and restore here. A crash mid-rain leaves
            // them glossy in the Editor. Upgrade to per-terrain layer copies if that ever bites.
            foreach (var kv in drySmoothness) if (kv.Key != null) kv.Key.smoothness = kv.Value;
            drySmoothness.Clear();
            appliedWet = -1f;
            if (skyAsset != null) { RenderSettings.skybox = skyAsset; skyAsset = null; }
            RenderSettings.defaultReflectionMode = UnityEngine.Rendering.DefaultReflectionMode.Skybox;
            RenderSettings.customReflectionTexture = null;
        }

        /// <summary>Advances the clock, updates wetness, moves the rain with the camera and re-applies lighting when needed.</summary>
        void Update()
        {
            if (cycle && secondsPerDay > 0f) hour = Mathf.Repeat(hour + 24f * Time.deltaTime / secondsPerDay, 24f);

            // ground soaks up while it rains (faster in heavy rain) and dries slowly otherwise
            if (rain > 0.05f) wet = Mathf.MoveTowards(wet, rain, Time.deltaTime * rain / Mathf.Max(0.1f, wetSeconds));
            else wet = Mathf.MoveTowards(wet, 0f, Time.deltaTime / Mathf.Max(0.1f, drySeconds));

            UpdateRain();
            UpdateRainErosion();

            // DynamicGI.UpdateEnvironment is not free: only relight on a visible change
            if (Mathf.Abs(hour - appliedHour) > 0.02f || Mathf.Abs(rain - appliedRain) > 0.01f) ApplyLighting();
            if (Mathf.Abs(wet - appliedWet) > 0.01f) ApplyWetness();
            RenderSettings.fog = fog > 0.001f || rain > 0.01f;
            // plain exponential: thins out gently with distance, so the overview camera still sees the world in rain
            RenderSettings.fogMode = FogMode.Exponential;
            RenderSettings.fogDensity = fog * 0.004f + rain * 0.0015f;
        }

        // ---------------- sun & sky ----------------

        /// <summary>
        /// Sets sun rotation, intensity and colour from <see cref="hour"/>, and darkens / greys the ambient for
        /// night and rain. 6:00 = sunrise, 12:00 = sun overhead, 18:00 = sunset.
        /// </summary>
        void ApplyLighting()
        {
            appliedHour = hour; appliedRain = rain;
            if (lighting == null) return;

            float elevation = (hour / 24f) * 360f - 90f;            // degrees above the horizon
            float day = Mathf.Clamp01(Mathf.Sin(elevation * Mathf.Deg2Rad) * 3f);   // 0 at night, 1 a bit after sunrise
            float lowSun = 1f - Mathf.Clamp01(Mathf.Sin(elevation * Mathf.Deg2Rad) * 2.5f);  // 1 near the horizon: orange light

            if (lighting.sun != null)
            {
                lighting.sun.transform.rotation = Quaternion.Euler(elevation, sunYaw, 0f);
                lighting.sun.color = Color.Lerp(new Color(1f, 0.96f, 0.9f), new Color(1f, 0.55f, 0.3f), lowSun * day);
                lighting.sun.shadows = day > 0.01f ? LightShadows.Soft : LightShadows.None;
            }

            // night keeps a little blue moonlight; rain cuts direct sun hard and greys out the sky
            float ambient = Mathf.Lerp(0.12f, 1f, day) * (1f - 0.35f * rain);
            Color night = new(0.35f, 0.42f, 0.65f);
            Color grey = new(0.55f, 0.57f, 0.6f);
            lighting.skyColor = Color.Lerp(Color.Lerp(baseSky * night, baseSky, day), grey, rain * 0.6f) * ambient;
            lighting.equatorColor = Color.Lerp(baseEquator, grey * 0.8f, rain * 0.5f) * ambient;
            lighting.groundColor = baseGround * ambient;
            lighting.sunIntensity = baseSunIntensity * day * (1f - 0.75f * rain);
            // fog takes the horizon colour, so distant land fades into the sky instead of into flat grey
            RenderSettings.fogColor = Color.Lerp(Color.Lerp(baseSky, baseEquator, 0.5f), grey, rain * 0.7f) * ambient;
            // overcast: a duller, greyer sky (the procedural skybox already darkens on its own at night)
            var sky = RenderSettings.skybox;
            if (skyAsset != null && sky != null)
            {
                if (sky.HasProperty("_Exposure")) sky.SetFloat("_Exposure", baseExposure * (1f - 0.55f * rain));
                if (sky.HasProperty("_SkyTint")) sky.SetColor("_SkyTint", Color.Lerp(baseSkyTint, grey, rain * 0.8f));
            }
            lighting.Apply();
            RenderSkyReflection();                                     // reflections follow the new sky
            Shader.SetGlobalFloat(RainAmountId, rain);
        }

        // ---------------- rain ----------------

        /// <summary>
        /// Builds the rain particle system in code: a box of drops above the camera falling straight down,
        /// with world collision (drops die on impact) and a splash sub-emitter that fires on each hit.
        /// </summary>
        void CreateRain()
        {
            var streakMat = rainMaterial != null ? rainMaterial : MakeMaterial(StreakTexture());
            var dotMat = MakeMaterial(DotTexture());

            var go = new GameObject("Rain");
            go.transform.SetParent(transform, false);
            rainPs = go.AddComponent<ParticleSystem>();
            rainPs.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);   // must be stopped to change duration

            var main = rainPs.main;
            main.loop = true;
            main.startLifetime = 1.6f;
            main.startSpeed = new ParticleSystem.MinMaxCurve(18f, 24f);     // real drops fall ~9 m/s; faster reads better on screen
            main.startSize = new ParticleSystem.MinMaxCurve(0.008f, 0.02f); // thin: real streaks are hair-width
            // faint and slightly varied: real rain is mostly transparent, some drops catch more light
            main.startColor = new ParticleSystem.MinMaxGradient(new Color(0.7f, 0.75f, 0.85f, 0.12f), new Color(0.85f, 0.9f, 1f, 0.3f));
            main.maxParticles = 15000;
            main.simulationSpace = ParticleSystemSimulationSpace.World;  // drops keep falling where they are when the camera moves

            var shape = rainPs.shape;
            shape.shapeType = ParticleSystemShapeType.Box;
            shape.scale = new Vector3(rainAreaSize, rainAreaSize, 1f);
            shape.rotation = new Vector3(90f, 0f, 0f);                  // box emits along its +Z: point it down

            var emission = rainPs.emission;
            emission.rateOverTime = 0f;

            // constant sideways push = rain falling at a slant in the wind
            var vel = rainPs.velocityOverLifetime;
            vel.enabled = true;
            vel.space = ParticleSystemSimulationSpace.World;
            vel.x = windPush.x; vel.y = 0f; vel.z = windPush.y;

            // drops hit the terrain (and anything with a collider) and die there.
            // Low quality = voxel cache instead of a raycast per drop: far cheaper, fine for tiny particles.
            var col = rainPs.collision;
            col.enabled = true;
            col.type = ParticleSystemCollisionType.World;
            col.mode = ParticleSystemCollisionMode.Collision3D;
            col.quality = ParticleSystemCollisionQuality.Low;
            col.voxelSize = 0.5f;
            col.lifetimeLoss = 1f;
            col.bounce = 0f;

            var r = rainRenderer = go.GetComponent<ParticleSystemRenderer>();
            r.renderMode = ParticleSystemRenderMode.Stretch;            // motion-blurred streaks instead of dots
            r.velocityScale = 0.035f;
            r.lengthScale = 2f;
            r.maxParticleSize = 0.004f;                                 // stops drops right at the lens from becoming fat bars
            r.sharedMaterial = streakMat;
            r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            r.receiveShadows = false;

            // ---- splash: a couple of tiny droplets bouncing up where each drop lands ----
            var sgo = new GameObject("RainSplash");
            sgo.transform.SetParent(go.transform, false);
            splashPs = sgo.AddComponent<ParticleSystem>();
            splashPs.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
            var sm = splashPs.main;
            sm.loop = false;
            sm.playOnAwake = false;
            sm.startLifetime = new ParticleSystem.MinMaxCurve(0.12f, 0.25f);
            sm.startSpeed = new ParticleSystem.MinMaxCurve(0.8f, 2f);
            sm.startSize = new ParticleSystem.MinMaxCurve(0.015f, 0.04f);
            sm.startColor = new Color(0.85f, 0.9f, 1f, 0.35f);
            sm.gravityModifier = 1.5f;
            sm.maxParticles = 6000;
            sm.simulationSpace = ParticleSystemSimulationSpace.World;
            var se = splashPs.emission;
            se.rateOverTime = 0f;
            se.SetBursts(new[] { new ParticleSystem.Burst(0f, 2) });
            var ss = splashPs.shape;
            ss.shapeType = ParticleSystemShapeType.Hemisphere;
            ss.radius = 0.05f;
            // splashes fade out instead of popping
            var sCol = splashPs.colorOverLifetime;
            sCol.enabled = true;
            var fade = new Gradient();
            fade.SetKeys(new[] { new GradientColorKey(Color.white, 0f), new GradientColorKey(Color.white, 1f) },
                         new[] { new GradientAlphaKey(1f, 0f), new GradientAlphaKey(0f, 1f) });
            sCol.color = fade;
            var sr = sgo.GetComponent<ParticleSystemRenderer>();
            sr.sharedMaterial = dotMat;
            sr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;

            var sub = rainPs.subEmitters;
            sub.enabled = true;
            sub.AddSubEmitter(splashPs, ParticleSystemSubEmitterType.Collision, ParticleSystemSubEmitterProperties.InheritNothing);

            rainPs.Play();
        }

        /// <summary>
        /// Places the rain where the viewer can see it and sets the drop rate from <see cref="rain"/>.
        /// Near the ground (walking / low fly): the rain surrounds the camera.
        /// High up (the editor overview is often hundreds of metres up): the rain is moved to the ground the camera
        /// looks at, and the box, drop size and fall height grow with distance so it still reads as rain from far away.
        /// Without this, rain stuck to a high camera falls ~30 m and never reaches the terrain.
        /// </summary>
        void UpdateRain()
        {
            if (rainPs == null) return;
            var cam = Camera.main;
            if (cam == null) return;

            Vector3 camPos = cam.transform.position, anchor = camPos;
            float ground = GroundY(camPos, camPos.y - 1000f);
            if (camPos.y - ground > 60f)
            {
                // high camera: rain over the spot in the middle of the screen (or straight below if looking at the sky)
                var ray = new Ray(camPos, cam.transform.forward);
                anchor = Physics.Raycast(ray, out var hit, 5000f) ? hit.point : new Vector3(camPos.x, ground, camPos.z);
            }
            else anchor.y = ground;

            // k = 1 near the ground, up to 12 from far away: everything scales so the look stays the same on screen
            float k = Mathf.Clamp(Vector3.Distance(camPos, anchor) / 30f, 1f, 12f);
            float top = Mathf.Max(anchor.y, ground) + 25f * k;
            if (k <= 1.01f) top = Mathf.Max(top, camPos.y + 15f);              // walking: always start above the head

            // shift upwind so the slanted drops land on the anchor, not beside it
            float fallTime = (top - anchor.y) / 21f;
            rainPs.transform.position = new Vector3(anchor.x, top, anchor.z) - new Vector3(windPush.x, 0f, windPush.y) * fallTime;

            var shape = rainPs.shape;
            shape.scale = new Vector3(rainAreaSize * k, rainAreaSize * k, 1f);
            var main = rainPs.main;
            float life = fallTime + 0.6f;                                       // long enough to reach the ground
            main.startLifetime = life;
            // drop width grows with distance (not capped like k) so streaks stay about a pixel wide from the overview
            float sizeK = Mathf.Clamp(Vector3.Distance(camPos, anchor) / 15f, 1f, 60f);
            main.startSize = new ParticleSystem.MinMaxCurve(0.008f * sizeK, 0.02f * sizeK);
            rainRenderer.maxParticleSize = 0.004f * Mathf.Min(sizeK, 3f);
            var e = rainPs.emission;
            // same number of live drops at any distance (cost stays flat): rate scales down as lifetime grows
            e.rateOverTime = rain * maxDropsPerSecond * 1.6f / life;
        }

        /// <summary>Terrain height (m) under a point, or <paramref name="fallback"/> if there is no terrain there.</summary>
        static float GroundY(Vector3 p, float fallback)
        {
            if (Core.Service.ServiceRegistry.TryResolve(out TerrainWorld world)
                && Core.Service.ServiceRegistry.TryResolve(out SO.Settings.TerrainSettings s)
                && world.TrySampleHeight01(p.x, p.z, out float h01))
                return h01 * s.maxHeight;
            return fallback;
        }

        /// <summary>Transparent Sprites/Default material (already kept in builds by this project) with a texture.</summary>
        static Material MakeMaterial(Texture2D tex) => new(Shader.Find("Sprites/Default")) { mainTexture = tex };

        /// <summary>
        /// 8x64 soft streak: alpha fades out at both ends (along the fall direction) and toward the sides,
        /// so stretched particles look like motion-blurred drops instead of solid bars.
        /// </summary>
        static Texture2D StreakTexture()
        {
            const int w = 8, h = 64;
            var t = new Texture2D(w, h, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp };
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    float across = 1f - Mathf.Abs((x + 0.5f) / w * 2f - 1f);   // 1 at the centre line, 0 at the sides
                    float along = Mathf.Sin((y + 0.5f) / h * Mathf.PI);       // 0 at both tips, 1 in the middle
                    t.SetPixel(x, y, new Color(1f, 1f, 1f, across * across * along));
                }
            t.Apply();
            return t;
        }

        /// <summary>16x16 soft round dot for splash droplets.</summary>
        static Texture2D DotTexture()
        {
            const int n = 16;
            var t = new Texture2D(n, n, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp };
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    float dx = (x + 0.5f) / n * 2f - 1f, dy = (y + 0.5f) / n * 2f - 1f;
                    float a = Mathf.Clamp01(1f - Mathf.Sqrt(dx * dx + dy * dy));
                    t.SetPixel(x, y, new Color(1f, 1f, 1f, a * a));
                }
            t.Apply();
            return t;
        }

        // ---------------- rain erosion ----------------

        /// <summary>
        /// Counts rain time (weighted by intensity) and, every <see cref="erosionEverySeconds"/>, rains on the ground
        /// below the camera with the hydraulic erosion sim. Heavier rain = more drops per pass.
        /// Skipped while the user holds a mouse button, so a pass can never land in the middle of a brush stroke.
        /// </summary>
        void UpdateRainErosion()
        {
            if (!rainErodesTerrain || rain < 0.05f) return;
            rainTime += Time.deltaTime * rain;
            if (rainTime < erosionEverySeconds) return;
            if (Input.GetMouseButton(0) || Input.GetMouseButton(1)) return;   // wait for the stroke to end
            rainTime = 0f;

            var cam = Camera.main;
            if (cam == null || !Core.Service.ServiceRegistry.TryResolve(out TerrainWorld world)
                || !Core.Service.ServiceRegistry.TryResolve(out SO.Settings.TerrainSettings s)) return;

            var c = new Vector2(cam.transform.position.x, cam.transform.position.z);
            int drops = Mathf.CeilToInt(erosionDroplets * rain);
            Features.HydraulicErosion.ErodeArea(world, s, c, erosionRadius, drops, "Rain erosion",
                new System.Random(Time.frameCount));
        }

        // ---------------- wet ground ----------------

        /// <summary>
        /// Raises every terrain layer's smoothness toward <see cref="wetSmoothness"/> by <see cref="wet"/>.
        /// New chunks (world expanded mid-rain) are picked up because layers are looked up on every call.
        /// </summary>
        void ApplyWetness()
        {
            appliedWet = wet;
            foreach (var t in Terrain.activeTerrains)
            {
                var layers = t != null && t.terrainData != null ? t.terrainData.terrainLayers : null;
                if (layers == null) continue;
                foreach (var l in layers)
                {
                    if (l == null) continue;
                    if (!drySmoothness.TryGetValue(l, out float dry)) drySmoothness[l] = dry = l.smoothness;
                    l.smoothness = Mathf.Lerp(dry, Mathf.Max(dry, wetSmoothness), wet);
                }
            }
        }

        // ---------------- UI ----------------

        /// <summary>Binds the "SKY & WEATHER" controls in the World page, if they exist in the UXML.</summary>
        void BindUI()
        {
            if (uiDocument == null) uiDocument = FindFirstObjectByType<UIDocument>();
            var root = uiDocument != null ? uiDocument.rootVisualElement : null;
            if (root == null) return;

            var t = root.Q<Toggle>("tgl-day-cycle");
            // picking a time by hand stops the running clock, otherwise it would snap the slider straight back
            Bind(root.Q<Slider>("sld-time-of-day"), hour, v => { hour = v; if (cycle) { cycle = false; t?.SetValueWithoutNotify(false); } });
            Bind(root.Q<Slider>("sld-rain"), rain, v => rain = v);
            Bind(root.Q<Slider>("sld-fog"), fog, v => fog = v);
            if (t != null) { t.value = cycle; t.RegisterValueChangedCallback(e => cycle = e.newValue); }
            var er = root.Q<Toggle>("tgl-rain-erodes");
            if (er != null) { er.value = rainErodesTerrain; er.RegisterValueChangedCallback(e => rainErodesTerrain = e.newValue); }
        }

        /// <summary>Pushes the current value into a slider and writes changes back.</summary>
        static void Bind(Slider s, float current, System.Action<float> set)
        {
            if (s == null) return;
            s.SetValueWithoutNotify(current);
            s.RegisterValueChangedCallback(e => set(e.newValue));
        }

        /// <summary>Lets the time slider follow the clock while the day cycle runs.</summary>
        void LateUpdate()
        {
            if (!cycle || uiDocument == null) return;
            uiDocument.rootVisualElement?.Q<Slider>("sld-time-of-day")?.SetValueWithoutNotify(hour);
        }
    }
}
