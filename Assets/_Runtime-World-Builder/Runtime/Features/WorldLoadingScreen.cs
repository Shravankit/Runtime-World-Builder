using System.Collections;
using RuntimeWorldBuilder.Core.Service;
using RuntimeWorldBuilder.Runtime.Import;
using RuntimeWorldBuilder.Runtime.World;
using UnityEngine;
using UnityEngine.UIElements;

namespace RuntimeWorldBuilder.Runtime.Features
{
    /// Full-screen loading screen for the whole world: shown at startup, and again whenever the world is
    /// rebuilt, loaded or expanded (the chunk count changes). It drives TerrainWorld.Tick at a high budget
    /// so texture painting, trees and grass finish fast, and reports each stage until everything is ready.
    /// Put it on the same GameObject as the UIDocument (or assign one).
    [DisallowMultipleComponent]
    public class WorldLoadingScreen : MonoBehaviour
    {
        [SerializeField] UIDocument uiDocument;
        [Tooltip("Milliseconds of world work per frame while loading. Higher = faster load, lower frame rate (hidden anyway).")]
        [SerializeField] float loadBudgetMs = 30f;
        [Tooltip("Give up waiting after this many seconds (the world keeps finishing in the background).")]
        [SerializeField] float maxWaitSeconds = 120f;
        [Tooltip("Also show the screen when the world is rebuilt, loaded or expanded later.")]
        [SerializeField] bool showOnWorldChange = true;
        [Tooltip("How much the loading screen darkens the world behind it. 0 = clear, 1 = solid.")]
        [SerializeField, Range(0f, 1f)] float backdropOpacity = 0.55f;

        LoadingOverlay overlay;
        TerrainWorld lastWorld;
        int lastChunkCount = -1;
        bool loading;

        void Reset() => uiDocument = GetComponent<UIDocument>();

        IEnumerator Start()
        {
            if (uiDocument == null) uiDocument = FindFirstObjectByType<UIDocument>();
            if (uiDocument == null) yield break;
            yield return null;                                   // let the main UI build first, so the overlay sits on top
            overlay = new LoadingOverlay(uiDocument.rootVisualElement);
            yield return Load("Building world", startup: true);
        }

        void Update()
        {
            if (loading || overlay == null || !showOnWorldChange) return;
            if (!ServiceRegistry.TryResolve<TerrainWorld>(out var w)) return;
            if (w != lastWorld || w.ChunkCount != lastChunkCount)
            {
                lastWorld = w; lastChunkCount = w.ChunkCount;
                if (w.PendingWorkCount > 0 && LoadingOverlay.VisibleCount == 0) StartCoroutine(Load("Loading world", startup: false));
            }
        }

        IEnumerator Load(string title, bool startup)
        {
            loading = true;
            overlay.SetBackdrop(backdropOpacity);
            overlay.Show(title, "Starting...");
            yield return null; yield return null;                // two frames so the overlay actually paints

            float start = Time.unscaledTime;

            // 1) wait for the world itself to exist
            TerrainWorld world = null;
            while (!ServiceRegistry.TryResolve(out world) || world == null || world.ChunkCount == 0)
            {
                overlay.Set("Generating terrain...");
                if (Time.unscaledTime - start > maxWaitSeconds) { Finish(); yield break; }
                yield return null;
            }

            // 2) texture painting, 3) trees & grass, both driven here at a high budget
            int paintTotal = 1, vegTotal = 1;
            while (world.PendingWorkCount > 0 && Time.unscaledTime - start < maxWaitSeconds)
            {
                world.Tick(loadBudgetMs);
                int paint = world.PendingPaintCount, veg = world.PendingVegetationCount;
                paintTotal = Mathf.Max(paintTotal, paint);
                vegTotal = Mathf.Max(vegTotal, veg);

                if (paint > 0)
                    overlay.Set($"Painting terrain textures  ({paintTotal - paint}/{paintTotal})",
                                0.05f + 0.35f * (1f - paint / (float)paintTotal));
                else
                    overlay.Set($"Planting trees and grass  ({vegTotal - veg}/{vegTotal} chunks)",
                                0.40f + 0.45f * (1f - veg / (float)vegTotal));
                yield return null;
            }

            // 4) roads, rivers and water are built synchronously with the world; report them
            int features = FeatureRegistry.All.Count;
            overlay.Set(features > 0 ? $"Building roads and water  ({features})" : "Building roads and water", 0.9f);
            yield return null;

            // 5) let the optimizer batch features; the frames spent here also compile shaders behind the overlay
            // (no Shader.WarmupAllShaders: it is a built-in-pipeline API and asserts under URP)
            overlay.Set("Optimizing...", 0.95f);
            var optimizer = FindFirstObjectByType<World.DrawCallOptimizer>();
            if (optimizer != null) optimizer.ForceRescan();
            float settle = Time.unscaledTime + 1.2f;            // optimizer batches features after they settle (~1s)
            while (Time.unscaledTime < settle) yield return null;

            overlay.Set("Ready", 1f);
            yield return null;

            lastWorld = world; lastChunkCount = world.ChunkCount;
            Finish();
        }

        void Finish()
        {
            overlay.Hide();
            loading = false;
        }
    }
}
