using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UIElements;

namespace RuntimeWorldBuilder.UI
{
    /// <summary>
    /// TERRAFORM runtime UI controller: top bar, tool rail, tool panel, HUD, toast and status bar.
    /// This class only drives the interface itself (tabs, segmented controls, visibility, readouts).
    /// The features read their controls by element name: WorldEditorTool (sculpt, roads, water),
    /// HeightmapImportTool, HeightmapPlacer (stamp), TerrainLayerImporter, VegetationTuner,
    /// TerrainWorldTester (save / load / undo / chunks), PlayerPreviewTool and NavigationGizmo.
    /// </summary>
    [RequireComponent(typeof(UIDocument))]
    public class RuntimeWorldBuilderUI : MonoBehaviour
    {
        // Serialized ints: keep existing values in this order, append new ones at the end.
        public enum ToolMode
        {
            Sculpt, Stamps, Roads, Paint, Materials, Nature, Library, Settings,
            Heightmap, Water, Objects, Chunks, World
        }

        private sealed class ToolDef
        {
            public ToolMode Mode;
            public string Rail, Page, Title, Subtitle;
        }

        // Order = number-key shortcut (1..8).
        private static readonly ToolDef[] Tools =
        {
            new ToolDef { Mode = ToolMode.Sculpt,    Rail = "rail-sculpt",    Page = "pop-sculpt",    Title = "Sculpt",     Subtitle = "Shape the terrain with a brush" },
            new ToolDef { Mode = ToolMode.Heightmap, Rail = "rail-heightmap", Page = "pop-heightmap", Title = "Heightmap",  Subtitle = "Build terrain from an elevation image" },
            new ToolDef { Mode = ToolMode.Stamps,    Rail = "rail-stamps",    Page = "pop-stamps",    Title = "Stamp",      Subtitle = "Press landforms into the terrain" },
            new ToolDef { Mode = ToolMode.Roads,     Rail = "rail-roads",     Page = "pop-roads",     Title = "Roads",      Subtitle = "Draw roads that follow the ground" },
            new ToolDef { Mode = ToolMode.Water,     Rail = "rail-water",     Page = "pop-water",     Title = "Water",      Subtitle = "Add rivers, lakes and ponds" },
            new ToolDef { Mode = ToolMode.Paint,     Rail = "rail-paint",     Page = "pop-paint",     Title = "Textures",   Subtitle = "Give the ground its surface" },
            new ToolDef { Mode = ToolMode.Nature,    Rail = "rail-nature",    Page = "pop-nature",    Title = "Vegetation", Subtitle = "Tune trees and grass" },
            new ToolDef { Mode = ToolMode.World,     Rail = "rail-world",     Page = "pop-world",     Title = "World",      Subtitle = "Save, load, expand and walk" },
        };

        private const float ToastFadeSeconds = 5f;

        [SerializeField] private UIDocument uiDocument;
        [SerializeField] private ToolMode startTool = ToolMode.World;

        // ---------- cached elements ----------
        private VisualElement _root, _topBar, _sidebar, _rightCluster, _statusBar, _toast, _toolPopover;
        private Label _lblActiveTool, _lblActiveDetail, _lblTitle, _lblSubtitle, _lblKicker;
        private Label _lblStatus, _lblSaveState, _lblCoords, _lblFps;
        private VisualElement _saveDot;
        private Button _btnShowUI;

        // ---------- state ----------
        private bool _uiHidden;
        private bool _playerMode;                   // M (place marker) or V (walk) active: panels hidden, status bar kept
        private VisualElement _statusHints, _statusMode;
        private Label _lblModeHint, _lblModeBadge;
        private ToolMode _currentMode;
        private string _sculptTool = "Raise";
        private string _waterType = "River";
        private float _toastTime;
        private float _fpsTimer;
        private int _fpsFrames;

        private readonly Dictionary<ToolMode, Button> _railButtons = new();
        private readonly Dictionary<ToolMode, VisualElement> _pages = new();
        private readonly Dictionary<ToolMode, ToolDef> _defs = new();
        private readonly Dictionary<ToolMode, int> _index = new();
        private Action<string> _setRoadSeg, _setRiverSeg;

        // ---------- events ----------
        /// <summary>Fires when a rail tab is chosen.</summary>
        public event Action<ToolMode> OnToolModeChanged;
        /// <summary>Fires when a viewport tool is picked: Raise, Lower, Smooth, Flatten, Erosion, Road, River, Lake, Pond.</summary>
        public event Action<string> OnActiveToolSelected;

        private void Reset() => uiDocument = GetComponent<UIDocument>();

        private void OnEnable()
        {
            if (uiDocument == null) uiDocument = GetComponent<UIDocument>();
            _root = uiDocument != null ? uiDocument.rootVisualElement : null;
            if (_root == null) return;

            CacheElements();
            BindHeader();
            BindRail();
            BindSculpt();
            BindRoadsAndWater();
            BindChips();
            BindDirtyTracking();
            GrassSettingsPanel.Bind(_root);

            SelectRailTool(startTool);
            SetSaveState(true);
            SetStatusMessage("Welcome. Pick a tool on the left, or press 1–8.");
        }

        private void CacheElements()
        {
            _topBar = _root.Q("top-bar");
            _sidebar = _root.Q("sidebar");
            _rightCluster = _root.Q("right-cluster");
            _statusBar = _root.Q("status-bar");
            _toast = _root.Q("toast");
            _toolPopover = _root.Q("tool-popover");
            _saveDot = _root.Q("save-dot");

            _lblActiveTool = _root.Q<Label>("lbl-active-tool");
            _lblActiveDetail = _root.Q<Label>("lbl-active-detail");
            _lblTitle = _root.Q<Label>("lbl-popover-title");
            _lblSubtitle = _root.Q<Label>("lbl-popover-subtitle");
            _lblKicker = _root.Q<Label>("lbl-popover-kicker");
            _lblStatus = _root.Q<Label>("lbl-status-msg");
            _lblSaveState = _root.Q<Label>("lbl-save-state");
            _lblCoords = _root.Q<Label>("lbl-coords");
            _lblFps = _root.Q<Label>("lbl-fps");
            _btnShowUI = _root.Q<Button>("btn-show-ui");
            _statusHints = _root.Q("status-hints");
            _statusMode = _root.Q("status-mode");
            _lblModeHint = _root.Q<Label>("lbl-mode-hint");
            _lblModeBadge = _root.Q<Label>("lbl-mode-badge");
        }

        // =====================================================================
        // Helpers
        // =====================================================================
        private void Click(string name, Action action)
        {
            var b = _root.Q<Button>(name);
            if (b != null) b.clicked += action;
        }

        private float F(string name, float def = 0f) => _root.Q<Slider>(name)?.value ?? def;

        private void Show(string name, bool visible) => _root.Q(name)?.EnableInClassList("hidden", !visible);

        /// <summary>One-active-at-a-time button group. Returns a setter that changes the highlight without firing.</summary>
        private Action<string> Segment(Action<string> onPick, params (string button, string id)[] items)
        {
            var group = new List<(Button b, string id)>();
            foreach (var (name, id) in items)
            {
                var b = _root.Q<Button>(name);
                if (b != null) group.Add((b, id));
            }

            void Highlight(string active)
            {
                foreach (var (b, id) in group) b.EnableInClassList("seg-btn--active", id == active);
            }

            foreach (var (b, id) in group)
            {
                var captured = id;
                b.clicked += () => { Highlight(captured); onPick?.Invoke(captured); };
            }
            return Highlight;
        }

        private bool IsTyping()
        {
            var focused = _root.panel?.focusController?.focusedElement as VisualElement;
            for (var e = focused; e != null; e = e.parent)
                if (e.ClassListContains("unity-base-text-field")) return true;
            return false;
        }

        // =====================================================================
        // Header
        // =====================================================================
        private void BindHeader()
        {
            // Save / load / undo / redo / walk are handled by TerrainWorldTester and PlayerPreviewTool;
            // here we only reflect the result in the UI.
            Click("btn-quick-save", MarkSaved);
            Click("btn-save-world", MarkSaved);
            Click("btn-quick-load", () => { SetSaveState(true); SetStatusMessage("Loading world..."); });
            Click("btn-load-world", () => { SetSaveState(true); SetStatusMessage("Loading world..."); });
            Click("btn-export-world", ExportWorld);
            Click("btn-hide-ui", ToggleUiHidden);
            Click("btn-show-ui", ToggleUiHidden);
        }

        private void MarkSaved()
        {
            SetSaveState(true);
            var name = _root.Q<TextField>("txt-world-name")?.value;
            SetStatusMessage(string.IsNullOrEmpty(name) ? "World saved." : $"World saved to '{name}'.");
        }

        /// <summary>Exports the current world. The work starts a moment later, so the message is on screen before the app is busy.</summary>
        private void ExportWorld()
        {
            void Say(string msg)
            {
                SetStatusMessage(msg);
                if (_root.Q<Label>("lbl-export") is { } l) l.text = msg;
            }

            if (!Core.Service.ServiceRegistry.TryResolve<Runtime.World.TerrainWorld>(out var world)) { Say("There is no world to export."); return; }
            if (world.PendingWorkCount > 0) { Say("The world is still being painted and planted. Try again in a moment."); return; }
            Say("Exporting the world...");
            _root.schedule.Execute(() =>
            {
                try
                {
                    string path = Runtime.Export.WorldExporter.Export(world, _root.Q<TextField>("txt-world-name")?.value);
                    Say(Application.isEditor
                        ? "Exported. Stop Play mode: the folder with the demo scene is created in Assets/Runtime World Builder."
                        : $"Exported to {path}");
                }
                catch (Exception e)
                {
                    Debug.LogException(e);
                    Say("Export failed: " + e.Message);
                }
            }).ExecuteLater(100);
        }

        private void ToggleUiHidden()
        {
            _uiHidden = !_uiHidden;
            ApplyVisibility();
        }

        /// H hides everything. Player preview (M / V) hides the panels but keeps the status bar,
        /// which then shows the player key hints instead of the editor ones.
        private void ApplyVisibility()
        {
            bool panelsHidden = _uiHidden || _playerMode;
            foreach (var e in new[] { _topBar, _sidebar, _rightCluster, _toast })
                e?.EnableInClassList("hidden", panelsHidden);
            _statusBar?.EnableInClassList("hidden", _uiHidden && !_playerMode);
            _btnShowUI?.EnableInClassList("hidden", !_uiHidden || _playerMode);
            _statusHints?.EnableInClassList("hidden", _playerMode);
            _statusMode?.EnableInClassList("hidden", !_playerMode);
        }

        private void UpdatePlayerMode()
        {
            bool on = RuntimeWorldBuilder.Runtime.Features.PlayerPreviewTool.Active;
            if (on != _playerMode)
            {
                _playerMode = on;
                if (on) _root.panel?.focusController?.focusedElement?.Blur();   // no stray focus eating keys
                ApplyVisibility();
            }
            if (!_playerMode) return;
            if (_lblModeBadge != null)
                _lblModeBadge.text = RuntimeWorldBuilder.Runtime.Features.PlayerPreviewTool.Walking ? "WALKING" : "PLACE MARKER";
            if (_lblModeHint != null)
                _lblModeHint.text = RuntimeWorldBuilder.Runtime.Features.PlayerPreviewTool.HudText;
        }

        private void Update()
        {
            if (_root == null) return;

            UpdatePlayerMode();

            // keyboard shortcuts (legacy Input, same as the rest of the project); none while walking / placing
            if (!IsTyping() && !_playerMode)
            {
                for (int i = 0; i < Tools.Length && i < 9; i++)
                    if (Input.GetKeyDown(KeyCode.Alpha1 + i))
                    {
                        if (_uiHidden) ToggleUiHidden();
                        SelectRailTool(Tools[i].Mode);
                    }

                if (Input.GetKeyDown(KeyCode.H)) ToggleUiHidden();

                // WorldEditorTool toggles path edit mode with E: mirror it on the Draw / Edit switch.
                if (Input.GetKeyDown(KeyCode.E) && !RuntimeWorldBuilder.Runtime.Features.OrbitCameraController.BlocksTools)
                {
                    if (_currentMode == ToolMode.Roads) ToggleSeg(ref _roadEdit, _setRoadSeg);
                    else if (_currentMode == ToolMode.Water && _waterType == "River") ToggleSeg(ref _riverEdit, _setRiverSeg);
                }
            }

            // toast fades once it is old news
            if (_toast != null)
                _toast.EnableInClassList("toast--fade", Time.unscaledTime - _toastTime > ToastFadeSeconds);

            UpdateFps();
            UpdateCursorReadout();
        }

        private bool _roadEdit, _riverEdit;

        private static void ToggleSeg(ref bool edit, Action<string> set)
        {
            edit = !edit;
            set?.Invoke(edit ? "Edit" : "Draw");
        }

        private void UpdateFps()
        {
            _fpsFrames++;
            _fpsTimer += Time.unscaledDeltaTime;
            if (_fpsTimer < 0.5f) return;
            if (_lblFps != null) _lblFps.text = $"{Mathf.RoundToInt(_fpsFrames / _fpsTimer)} FPS";
            _fpsFrames = 0;
            _fpsTimer = 0f;
        }

        private void UpdateCursorReadout()
        {
            if (_lblCoords == null) return;
            var cam = Camera.main;
            if (cam == null) return;
            if (Physics.Raycast(cam.ScreenPointToRay(Input.mousePosition), out var hit, 20000f))
                SetCursorWorldPosition(hit.point);
        }

        // =====================================================================
        // Rail + tool panel
        // =====================================================================
        private void BindRail()
        {
            for (int i = 0; i < Tools.Length; i++)
            {
                var def = Tools[i];
                _defs[def.Mode] = def;
                _index[def.Mode] = i;
                var page = _root.Q(def.Page);
                if (page != null) _pages[def.Mode] = page;

                var btn = _root.Q<Button>(def.Rail);
                if (btn == null) continue;
                _railButtons[def.Mode] = btn;
                var mode = def.Mode;
                btn.clicked += () =>
                {
                    // clicking the open tab again folds the panel away (the tool stays active)
                    if (mode == _currentMode && !_toolPopover.ClassListContains("hidden"))
                        _toolPopover.AddToClassList("hidden");
                    else
                        SelectRailTool(mode);
                };
            }

            Click("btn-close-popover", () => _toolPopover.AddToClassList("hidden"));
        }

        public void SelectRailTool(ToolMode mode)
        {
            if (!_defs.TryGetValue(mode, out var def)) def = Tools[0];
            mode = def.Mode;

            _currentMode = mode;
            _toolPopover?.RemoveFromClassList("hidden");

            foreach (var kvp in _pages) kvp.Value.EnableInClassList("hidden", kvp.Key != mode);
            foreach (var kvp in _railButtons) kvp.Value.EnableInClassList("rail-btn--active", kvp.Key == mode);

            if (_lblTitle != null) _lblTitle.text = def.Title;
            if (_lblSubtitle != null) _lblSubtitle.text = def.Subtitle;
            if (_lblKicker != null) _lblKicker.text = $"TOOL {_index[mode] + 1:00}";
            if (_lblActiveTool != null) _lblActiveTool.text = def.Title;

            // A tab switch resets WorldEditorTool's edit mode, so reset the switches too.
            _roadEdit = _riverEdit = false;
            _setRoadSeg?.Invoke("Draw");
            _setRiverSeg?.Invoke("Draw");

            OnToolModeChanged?.Invoke(mode);

            // Tabs that own a viewport tool activate it right away.
            switch (mode)
            {
                case ToolMode.Sculpt: OnActiveToolSelected?.Invoke(_sculptTool); break;
                case ToolMode.Roads: OnActiveToolSelected?.Invoke("Road"); break;
                case ToolMode.Water: OnActiveToolSelected?.Invoke(_waterType); break;
            }

            RefreshActiveDetail();
            SetStatusMessage(TabHint(mode));
        }

        private string TabHint(ToolMode mode) => mode switch
        {
            ToolMode.Sculpt => $"{_sculptTool}: click and drag on the terrain.",
            ToolMode.Heightmap => "Browse for a heightmap image, then Import & build.",
            ToolMode.Stamps => "Hover the terrain to place the stamp, click to apply.",
            ToolMode.Roads => "Click on the terrain to add road points. Enter builds the road.",
            ToolMode.Water => WaterHint(),
            ToolMode.Paint => "Import a texture set to paint every chunk.",
            ToolMode.Nature => "Vegetation settings apply live.",
            ToolMode.World => "Save your world, grow it with more chunks, or walk around in it.",
            _ => "Ready"
        };

        private string WaterHint() => _waterType == "River"
            ? "Click points from upstream to downstream. Enter creates the river."
            : $"Click the terrain to place a {_waterType.ToLowerInvariant()}.";

        // =====================================================================
        // Sculpt
        // =====================================================================
        private void BindSculpt()
        {
            Segment(id =>
                {
                    _sculptTool = id;
                    Show("grp-flatten", id == "Flatten");
                    OnActiveToolSelected?.Invoke(id);
                    RefreshActiveDetail();
                    SetStatusMessage(TabHint(ToolMode.Sculpt));
                },
                ("btn-tool-hill", "Raise"), ("btn-tool-valley", "Lower"), ("btn-tool-smooth", "Smooth"),
                ("btn-tool-flatten", "Flatten"), ("btn-tool-erosion", "Erosion"), ("btn-tool-hydraulic", "Hydraulic"));

            foreach (var n in new[] { "sld-brush-radius", "sld-brush-strength" })
                _root.Q<Slider>(n)?.RegisterValueChangedCallback(_ => RefreshActiveDetail());
        }

        // =====================================================================
        // Roads + Water
        // =====================================================================
        private void BindRoadsAndWater()
        {
            // WorldEditorTool listens to these same buttons; here we only keep the highlight in sync.
            _setRoadSeg = Segment(id => _roadEdit = id == "Edit", ("btn-spline-draw", "Draw"), ("btn-spline-edit", "Edit"));
            _setRiverSeg = Segment(id => _riverEdit = id == "Edit", ("btn-water-draw-spline", "Draw"), ("btn-water-edit-points", "Edit"));

            Segment(id =>
                {
                    _waterType = id;
                    bool river = id == "River";
                    Show("grp-river", river);
                    Show("grp-lake", !river);
                    Show("hints-river", river);
                    Show("hints-lake", !river);
                    Show("water-footer", river);
                    _riverEdit = false;
                    _setRiverSeg?.Invoke("Draw");
                    OnActiveToolSelected?.Invoke(id);
                    RefreshActiveDetail();
                    SetStatusMessage(WaterHint());
                },
                ("btn-builder-river", "River"), ("btn-builder-lake", "Lake"), ("btn-builder-pond", "Pond"));

            foreach (var n in new[] { "sld-path-width", "sld-water-width", "sld-water-radius", "sld-water-depth" })
                _root.Q<Slider>(n)?.RegisterValueChangedCallback(_ => RefreshActiveDetail());
        }

        // =====================================================================
        // Chip toggles (vegetation)
        // =====================================================================
        private void BindChips()
        {
            _root.Query<Toggle>(className: "chip").ForEach(t =>
            {
                t.EnableInClassList("chip--on", t.value);
                t.RegisterValueChangedCallback(e => t.EnableInClassList("chip--on", e.newValue));
            });
        }

        // =====================================================================
        // Unsaved-changes tracking: any button that edits the world marks it dirty.
        // =====================================================================
        private static readonly string[] EditingButtons =
        {
            "btn-undo", "btn-redo", "btn-apply-stamp", "btn-heightmap-import", "btn-heightmap-build",
            "btn-spline-finish", "btn-water-finish", "btn-clear-features", "btn-import-terrain-layer",
            "btn-expand-pos-x", "btn-expand-neg-x", "btn-expand-pos-z", "btn-expand-neg-z", "btn-edit-chunk"
        };

        private void BindDirtyTracking()
        {
            foreach (var n in EditingButtons) Click(n, () => SetSaveState(false));
        }

        // Brush strokes and one-click lakes happen in the viewport, not on a button.
        private void LateUpdate()
        {
            if (_root == null || _uiHidden) return;
            bool editsTerrain = _currentMode is ToolMode.Sculpt or ToolMode.Stamps
                || (_currentMode == ToolMode.Water && _waterType != "River");
            if (editsTerrain && Input.GetMouseButtonDown(0) && !RuntimeWorldBuilder.Runtime.Features.OrbitCameraController.BlocksTools && !PointerOverUI())
                SetSaveState(false);
        }

        private bool PointerOverUI()
        {
            var panel = _root.panel;
            if (panel == null) return false;
            var pos = RuntimePanelUtils.ScreenToPanel(panel, new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y));
            var picked = panel.Pick(pos);
            return picked != null && picked != _root && picked.pickingMode != PickingMode.Ignore;
        }

        // =====================================================================
        // Readouts
        // =====================================================================
        private void RefreshActiveDetail()
        {
            if (_lblActiveDetail == null) return;
            _lblActiveDetail.text = _currentMode switch
            {
                ToolMode.Sculpt => $"{_sculptTool} · {F("sld-brush-radius"):0} m · {F("sld-brush-strength") * 100f:0}%",
                ToolMode.Roads => $"Width {F("sld-path-width"):0.#} m",
                ToolMode.Water => _waterType == "River"
                    ? $"River · {F("sld-water-width"):0} m wide"
                    : $"{_waterType} · r {(_waterType == "Pond" ? Mathf.Min(F("sld-water-radius"), 30f) : F("sld-water-radius")):0} m",
                ToolMode.Stamps => "Hover + click to stamp",
                _ => string.Empty
            };
        }

        // =====================================================================
        // Public API
        // =====================================================================
        public void SetCursorWorldPosition(Vector3 p)
        {
            if (_lblCoords != null) _lblCoords.text = $"X {p.x,7:0.0}   Y {p.y,6:0.0}   Z {p.z,7:0.0}";
        }

        public void SetSaveState(bool saved)
        {
            if (_lblSaveState != null) _lblSaveState.text = saved ? "Saved" : "Unsaved changes";
            _saveDot?.EnableInClassList("save-dot--dirty", !saved);
        }

        /// <summary>Shows a short message in the toast above the status bar.</summary>
        public void SetStatusMessage(string msg)
        {
            if (_lblStatus == null || string.IsNullOrEmpty(msg)) return;
            _lblStatus.text = msg;
            _toastTime = Time.unscaledTime;
            _toast?.RemoveFromClassList("toast--fade");
        }
    }
}
