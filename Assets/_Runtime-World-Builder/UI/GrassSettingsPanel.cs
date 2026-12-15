using System;
using RuntimeWorldBuilder.Runtime.World;
using UnityEngine;
using UnityEngine.UIElements;

namespace RuntimeWorldBuilder.UI
{
    /// Binds the GRASS / GRASS PHYSICS sliders on the Nature page to the scene's <see cref="ProceduralGrass"/>.
    /// The grass object is created after the UI (see ProceduralGrass.Bootstrap), so it is looked up on every change,
    /// and the sliders are filled from its current values once it exists.
    public static class GrassSettingsPanel
    {
        static readonly (string name, Func<ProceduralGrass, float> get, Action<ProceduralGrass, float> set)[] Bindings =
        {
            ("sld-grass-min-height",   g => g.heightRange.x, (g, v) => g.heightRange = new Vector2(v, Mathf.Max(v, g.heightRange.y))),
            ("sld-grass-max-height",   g => g.heightRange.y, (g, v) => g.heightRange = new Vector2(Mathf.Min(v, g.heightRange.x), v)),
            ("sld-grass-density",      g => g.density,       (g, v) => g.density = v),
            ("sld-grass-wind-strength",g => g.windStrength,  (g, v) => g.windStrength = v),
            ("sld-grass-wind-speed",   g => g.windSpeed,     (g, v) => g.windSpeed = v),
            ("sld-grass-wind-angle",   g => g.windAngle,     (g, v) => g.windAngle = v),
            ("sld-grass-gust",         g => g.windScale,     (g, v) => g.windScale = v),
            ("sld-grass-flutter",      g => g.flutter,       (g, v) => g.flutter = v),
            ("sld-grass-push",         g => g.pushStrength,  (g, v) => g.pushStrength = v),
            ("sld-grass-push-radius",  g => g.playerRadius,  (g, v) => g.playerRadius = v),
            ("sld-grass-recover",      g => g.recoverTime,   (g, v) => g.recoverTime = v),
        };

        public static void Bind(VisualElement root)
        {
            if (root == null) return;
            foreach (var (name, _, set) in Bindings)
            {
                var s = root.Q<Slider>(name);
                if (s == null) continue;
                s.RegisterValueChangedCallback(e =>
                {
                    var g = ProceduralGrass.Main;
                    if (g == null) return;
                    set(g, e.newValue);
                    SyncHeights(root, g);           // min/max push each other
                });
            }

            // fill the sliders from the grass once it exists
            IVisualElementScheduledItem item = null;
            item = root.schedule.Execute(() =>
            {
                var g = ProceduralGrass.Main;
                if (g == null) return;
                foreach (var (name, get, _) in Bindings) root.Q<Slider>(name)?.SetValueWithoutNotify(get(g));
                item.Pause();
            }).Every(250);
        }

        static void SyncHeights(VisualElement root, ProceduralGrass g)
        {
            root.Q<Slider>("sld-grass-min-height")?.SetValueWithoutNotify(g.heightRange.x);
            root.Q<Slider>("sld-grass-max-height")?.SetValueWithoutNotify(g.heightRange.y);
        }
    }
}
