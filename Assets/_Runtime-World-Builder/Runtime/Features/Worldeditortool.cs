using System.Collections.Generic;
using RuntimeWorldBuilder.Core.Service;
using RuntimeWorldBuilder.Runtime.Import;
using RuntimeWorldBuilder.Runtime.Testing;
using RuntimeWorldBuilder.Runtime.World;
using RuntimeWorldBuilder.SO.Settings;
using RuntimeWorldBuilder.UI;
using UnityEngine;
using UnityEngine.UIElements;

namespace RuntimeWorldBuilder.Runtime.Features
{
    /// Drives Road / River / Lake / Pond / Raise / Lower / Smooth / Flatten / Erosion / Stamp from the rail tabs.
    /// Sculpt tools are a continuous brush: hold LMB and drag. Shift = invert Raise/Lower.
    /// [ ] and + - change brush size. One drag = one undo step.
    ///
    /// ROAD / RIVER (draw mode): click points, Enter / Build finishes, Backspace removes the last point, Esc cancels.
    ///   If your first click is on the LAST point of an existing road / river, the new points continue that one.
    ///
    /// ROAD / RIVER (edit mode, key E or the Edit button): every road and river stays editable.
    ///   Click a path           select it (its points show up)
    ///   Drag a point           move it. The terrain under the old path is given back, the path is rebuilt on release.
    ///   Shift + click path     add a point there
    ///   Ctrl  + click terrain  add a point at the end
    ///   Delete                 remove the selected point        Shift + Delete = delete the whole road / river
    ///   Esc                    deselect / leave edit mode       Ctrl+Z undoes any of these
    public class WorldEditorTool : MonoBehaviour
    {
        private enum Mode { None, Stamp, Road, River, Lake, Pond, Hill, Valley, Flatten, Smooth, Erosion, Hydraulic }

        [Header("Feature Materials")]
        [SerializeField] private FeatureMaterials materials = new();
        [SerializeField] private RoadStyle road = new();

        [Header("Water")]
        [SerializeField] private float riverWidth = 24f, riverDepth = 4f;
        [SerializeField] private float lakeRadius = 45f, lakeDepth = 8f;
        [SerializeField] private float pondRadius = 12f, pondDepth = 2f;

        [Header("Path editing")]
        [Tooltip("Click within this many metres of the LAST point of a road / river to continue it (grows with its width).")]
        [SerializeField] private float extendSnapDistance = 12f;
        [SerializeField] private KeyCode editModeKey = KeyCode.E;
        [Tooltip("UI Toolkit button names that switch to EDIT mode / back to DRAW mode. Put the names from your UXML here.")]
        [SerializeField] private string[] editModeButtons = { "btn-spline-edit", "btn-water-edit-points" };
        [SerializeField] private string[] drawModeButtons = { "btn-spline-draw", "btn-water-draw-spline" };

        [Header("Sculpt Brush")]
        [SerializeField] private float shapeRadius = 60f;
        [Tooltip("Metres per second at strength 1 for Raise / Lower.")]
        [SerializeField] private float raiseMetersPerSecond = 25f;
        [Tooltip("Slopes steeper than this are eroded down.")]
        [SerializeField] private float erosionTalusDegrees = 30f;
        [Tooltip("Rain Erode: raindrops per square metre per second at strength 1.")]
        [SerializeField] private float rainDropletsPerM2 = 0.5f;

        [Header("References")]
        [SerializeField] private HeightmapPlacer stamper;
        [SerializeField] private UIDocument uiDocument;
        [SerializeField] private RuntimeWorldBuilderUI builderUI;

        private Mode mode = Mode.None;
        private readonly List<Vector2> points = new();     // draw mode: points clicked so far
        private PathFeature extendFeature;                  // draw mode: the road / river being continued
        private bool editMode;
        private PathFeature selected;                       // edit mode
        private int selIndex = -1;
        private bool dragging;
        private List<Vector2> draft;                        // control points while a point is being dragged
        private readonly List<Vector2> preview = new();     // what the line + markers show
        private LineRenderer lineRenderer, brushRing;
        private Transform featureRoot;
        private VisualElement uiRoot;
        private bool stamperOn = true;
        private readonly List<GameObject> markers = new();
        private static Material markerMat;

        // brush state (bound to the Sculpt tab)
        private float brushStrength = 0.8f, brushFalloff = 0.5f, flattenHeightM = 25f;
        private int brushShape;                 // 0 soft round, 1 hard round, 2 square
        private bool showOutline = true, lockTarget;
        private bool strokeActive;
        private TerrainWorld strokeWorld;
        private float flattenTarget01;

        // ---------------- lifecycle ----------------
        private void OnEnable() => FeatureEvents.ClearRequested += ClearFeatures;

        private void OnDisable()
        {
            FeatureEvents.ClearRequested -= ClearFeatures;
            EndStroke();
            HideRing();
            SetStamper(true);
            ResetPathState();
            ClearPreviewLine();
        }

        private void Awake() => CreateLineRenderers();

        private void Start()
        {
            if (stamper == null) stamper = FindFirstObjectByType<HeightmapPlacer>();
            if (uiDocument == null) uiDocument = FindFirstObjectByType<UIDocument>();
            if (builderUI == null) builderUI = FindFirstObjectByType<RuntimeWorldBuilderUI>();

            uiRoot = uiDocument != null ? uiDocument.rootVisualElement : null;

            if (builderUI != null)
            {
                builderUI.OnToolModeChanged += OnToolModeChanged;
                builderUI.OnActiveToolSelected += OnActiveToolSelected;
            }
            else Debug.LogError("[WorldEditorTool] RuntimeWorldBuilderUI not found - tools cannot be selected.");

            if (uiRoot != null)
            {
                Click("btn-spline-finish", FinishCurrentFeature);
                Click("btn-water-finish", FinishCurrentFeature);
                Click("btn-spline-cancel", Cancel);
                Click("btn-water-cancel", Cancel);
                Click("btn-spline-undo-pt", RemoveLastPoint);
                Click("btn-water-undo-pt", RemoveLastPoint);
                Click("btn-clear-features", ClearFeatures);

                foreach (var n in editModeButtons) Click(n, () => SetEditMode(true));
                foreach (var n in drawModeButtons) Click(n, () => SetEditMode(false));

                BindSlider("sld-path-width", v => road.width = v);
                BindSlider("sld-road-shoulder", v => road.shoulder = v);
                BindSlider("sld-road-radius", v => road.minCurveRadius = v);
                BindToggle("tgl-road-route", v => road.followTerrain = v);
                BindSlider("sld-water-width", v => riverWidth = v);
                BindSlider("sld-water-depth", v => { riverDepth = v; lakeDepth = Mathf.Max(2f, v); pondDepth = Mathf.Clamp(v * 0.5f, 0.5f, 5f); });
                BindSlider("sld-water-radius", v => { lakeRadius = v; pondRadius = Mathf.Min(v, 30f); });

                // sculpt brush
                BindSlider("sld-brush-radius", v => shapeRadius = Mathf.Max(5f, v * 2f));
                BindSlider("sld-brush-strength", v => brushStrength = v);
                BindSlider("sld-brush-falloff", v => brushFalloff = v);
                BindToggle("tgl-brush-outline", v => showOutline = v);
                BindToggle("tgl-lock-target", v => lockTarget = v);
                BindFloat("fld-flatten-height", v => flattenHeightM = v);
                var shape = uiRoot.Q<DropdownField>("dd-brush-shape");
                if (shape != null)
                {
                    brushShape = Mathf.Max(0, shape.choices.IndexOf(shape.value));
                    shape.RegisterValueChangedCallback(e => brushShape = Mathf.Max(0, shape.choices.IndexOf(e.newValue)));
                }
            }
            SetStamper(false);
        }

        private void OnDestroy()
        {
            if (builderUI != null)
            {
                builderUI.OnToolModeChanged -= OnToolModeChanged;
                builderUI.OnActiveToolSelected -= OnActiveToolSelected;
            }
            if (lineRenderer != null) Destroy(lineRenderer.gameObject);
            if (brushRing != null) Destroy(brushRing.gameObject);
        }

        private void Click(string name, System.Action a)
        {
            if (string.IsNullOrEmpty(name)) return;
            var b = uiRoot.Q<Button>(name);
            if (b != null) b.clicked += a;
        }

        private void BindSlider(string name, System.Action<float> set)
        {
            var s = uiRoot.Q<Slider>(name);
            if (s == null) return;
            set(s.value);
            s.RegisterValueChangedCallback(e => set(e.newValue));
        }

        private void BindToggle(string name, System.Action<bool> set)
        {
            var t = uiRoot.Q<Toggle>(name);
            if (t == null) return;
            set(t.value);
            t.RegisterValueChangedCallback(e => set(e.newValue));
        }

        private void BindFloat(string name, System.Action<float> set)
        {
            var f = uiRoot.Q<FloatField>(name);
            if (f == null) return;
            set(f.value);
            f.RegisterValueChangedCallback(e => set(e.newValue));
        }

        private void CreateLineRenderers()
        {
            var mat = new Material(Shader.Find("Sprites/Default"));

            var go = new GameObject("WorldEditorLine");
            go.transform.SetParent(transform, false);
            lineRenderer = go.AddComponent<LineRenderer>();
            lineRenderer.material = mat;
            lineRenderer.startColor = lineRenderer.endColor = new Color(1f, 0.9f, 0.1f);
            lineRenderer.widthMultiplier = 1.5f;
            lineRenderer.useWorldSpace = true;
            lineRenderer.positionCount = 0;

            var rg = new GameObject("BrushRing");
            rg.transform.SetParent(transform, false);
            rg.layer = 2;
            brushRing = rg.AddComponent<LineRenderer>();
            brushRing.material = mat;
            brushRing.useWorldSpace = true;
            brushRing.positionCount = RingPoints + 1;
            brushRing.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            brushRing.enabled = false;
        }

        // ---------------- tool selection from UI ----------------
        private void OnToolModeChanged(RuntimeWorldBuilderUI.ToolMode tab)
        {
            SetMode(tab == RuntimeWorldBuilderUI.ToolMode.Stamps ? Mode.Stamp : Mode.None);
        }

        private void OnActiveToolSelected(string tool)
        {
            switch (tool)
            {
                case "Raise": SetMode(Mode.Hill); break;
                case "Lower": SetMode(Mode.Valley); break;
                case "Flatten": SetMode(Mode.Flatten); break;
                case "Smooth": SetMode(Mode.Smooth); break;
                case "Erosion": SetMode(Mode.Erosion); break;
                case "Hydraulic": SetMode(Mode.Hydraulic); break;
                case "Road": SetMode(Mode.Road); break;
                case "River": SetMode(Mode.River); break;
                case "Lake": SetMode(Mode.Lake); break;
                case "Pond": SetMode(Mode.Pond); break;
                    // Move / Rotate / Scale belong to the Objects tab: ignored here
            }
        }

        private void SetMode(Mode m)
        {
            EndStroke();
            mode = m;
            editMode = false;
            ResetPathState();
            ClearPreviewLine();
            if (!IsBrush(m)) HideRing();
            Debug.Log("[WorldEditorTool] Active tool = " + m);
            builderUI?.SetStatusMessage(m == Mode.None ? "No terrain tool active" : $"Tool: {m}");
        }

        private static bool IsBrush(Mode m) =>
            m == Mode.Hill || m == Mode.Valley || m == Mode.Flatten || m == Mode.Smooth || m == Mode.Erosion || m == Mode.Hydraulic;

        private bool IsPathMode => mode == Mode.Road || mode == Mode.River;

        private void SetStamper(bool on)
        {
            HeightmapPlacer.ToolAllowed = on;
            if (stamper == null || stamperOn == on) return;
            stamperOn = on;
            foreach (var lr in stamper.GetComponents<LineRenderer>()) lr.enabled = on;
            var ghost = stamper.transform.Find("StampGhost");
            var arrow = stamper.transform.Find("StampArrow");
            if (ghost != null) ghost.gameObject.SetActive(on);
            if (arrow != null) arrow.gameObject.SetActive(on);
        }

        // ---------------- UI pointer ----------------
        private bool IsPointerOverUI()
        {
            // shared check: any visible panel, or a drag that started on the UI
            if (UIPointer.BlocksPointer || HeightmapImportTool.OverPanel) return true;
            if (uiRoot == null || uiRoot.panel == null) return false;
            var p = RuntimePanelUtils.ScreenToPanel(uiRoot.panel, Input.mousePosition);
            var picked = uiRoot.panel.Pick(p);
            return picked != null && picked != uiRoot && picked.pickingMode != PickingMode.Ignore;
        }

        private bool Typing()
        {
            var f = uiRoot?.panel?.focusController?.focusedElement as VisualElement;
            return f != null && (f is TextField || f.GetFirstAncestorOfType<TextField>() != null);
        }

        private Transform Root
        {
            get
            {
                if (featureRoot == null) featureRoot = new GameObject("RoadsAndWater").transform;
                return featureRoot;
            }
        }

        // ---------------- update ----------------
        private void Update()
        {
            if (MarkerCount > 0) UpdateMarkers();

            bool overUI = IsPointerOverUI() || OrbitCameraController.BlocksTools;
            bool preview = PlayerPreviewTool.Active;

            SetStamper(mode == Mode.Stamp && !overUI && !preview);

            bool brush = IsBrush(mode);
            if (!brush || preview) { HideRing(); EndStroke(); }

            if (mode == Mode.None || mode == Mode.Stamp || preview) return;
            if (!ServiceRegistry.TryResolve<TerrainWorld>(out var world)) return;
            if (!ServiceRegistry.TryResolve<TerrainSettings>(out var settings)) return;

            if (brush) { UpdateBrush(world, settings, overUI); return; }

            if (IsPathMode && !Typing() && !OrbitCameraController.BlocksTools && Input.GetKeyDown(editModeKey)) SetEditMode(!editMode);
            if (editMode && IsPathMode) { UpdateEdit(world, settings, overUI); return; }

            if (!Typing())
            {
                if (Input.GetKeyDown(KeyCode.Escape)) { Cancel(); return; }
                if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter)) Finish(world, settings);
                if (Input.GetKeyDown(KeyCode.Backspace)) RemoveLastPoint(world, settings);
            }

            if (overUI || !Input.GetMouseButtonDown(0) || Camera.main == null) return;
            if (!Physics.Raycast(Camera.main.ScreenPointToRay(Input.mousePosition), out var hit, 20000f)) return;

            HandleTerrainClick(world, settings, new Vector2(hit.point.x, hit.point.z));
        }

        private void HandleTerrainClick(TerrainWorld world, TerrainSettings s, Vector2 p)
        {
            switch (mode)
            {
                case Mode.Road:
                case Mode.River:
                    {
                        var kind = mode == Mode.Road ? FeatureKind.Road : FeatureKind.River;
                        // first click on the last point of an existing road / river = continue that one
                        if (points.Count == 0 && extendFeature == null &&
                            FeatureRegistry.TryFindEnd(p, extendSnapDistance, kind, out var existing))
                        {
                            extendFeature = existing;
                            RefreshLine(world, s);
                            Status($"Continuing the {kind.ToString().ToLower()}. Click to add points, Enter / Build to finish.");
                            break;
                        }
                        points.Add(p);
                        RefreshLine(world, s);
                        Status(extendFeature != null
                            ? $"Continuing: {points.Count} new point(s). Enter / Build to finish."
                            : $"{mode}: {points.Count} points. Enter / Build to finish.");
                        break;
                    }
                case Mode.Lake:
                    Status(WaterBuilder.CreateLake(world, s, p, lakeRadius, lakeDepth, materials, Root) != null ? "Lake created." : "Lake failed. Check Console.");
                    break;
                case Mode.Pond:
                    Status(WaterBuilder.CreateLake(world, s, p, pondRadius, pondDepth, materials, Root) != null ? "Pond created." : "Pond failed. Check Console.");
                    break;
            }
        }

        // ---------------- edit mode (move / add / remove points of existing roads and rivers) ----------------
        private void SetEditMode(bool on)
        {
            if (on && !IsPathMode) { Status("Pick the Road or River tool first."); return; }
            if (editMode == on) return;

            editMode = on;
            ResetPathState();
            ClearPreviewLine();
            Status(on
                ? "Edit points: click a road / river, drag its points. Shift+click path = add point, Ctrl+click = add at end, Delete = remove point, Shift+Delete = delete path."
                : "Draw mode.");
        }

        private static float PickRadius(float cameraDistance) => Mathf.Max(4f, cameraDistance * 0.02f);

        private void UpdateEdit(TerrainWorld world, TerrainSettings s, bool overUI)
        {
            bool shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
            bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl) ||
                        Input.GetKey(KeyCode.LeftCommand) || Input.GetKey(KeyCode.RightCommand);

            if (!Typing())
            {
                if (Input.GetKeyDown(KeyCode.Escape))
                {
                    if (dragging) CancelDrag(world, s);
                    else if (selected != null) Select(null, -1, world, s);
                    else SetEditMode(false);
                    return;
                }
                if (!dragging && selected != null && !ctrl && Input.GetKeyDown(KeyCode.Delete))
                {
                    if (shift) DeleteSelected(world, s); else RemoveSelectedPoint(world, s);
                    return;
                }
            }

            RaycastHit hit = default;
            bool canRay = Camera.main != null && (dragging || !overUI);
            bool hasHit = canRay && Physics.Raycast(Camera.main.ScreenPointToRay(Input.mousePosition), out hit, 20000f);
            var p = new Vector2(hit.point.x, hit.point.z);

            if (dragging)
            {
                if (Input.GetMouseButton(0)) { if (hasHit) { draft[selIndex] = p; RefreshLine(world, s); } }
                else EndDrag(world, s);
                return;
            }

            if (!hasHit || !Input.GetMouseButtonDown(0)) return;
            float pickR = PickRadius(hit.distance);

            // Ctrl + click: add a point at the end of the selected path
            if (selected != null && ctrl)
            {
                var c = new List<Vector2>(selected.Control) { p };
                ApplyEdit(world, s, c, c.Count - 1, "Point added at the end.");
                return;
            }

            // Shift + click on the selected path: insert a point there
            if (selected != null && shift &&
                FeatureRegistry.TryPickPath(p, pickR, selected, out _, out int seg, out Vector2 q))
            {
                var c = new List<Vector2>(selected.Control);
                c.Insert(seg + 1, q);
                ApplyEdit(world, s, c, seg + 1, "Point added.");
                return;
            }

            // grab a point: the selected path's first, then any path's
            if (selected != null && FeatureRegistry.TryPickPoint(p, pickR, selected, out _, out int idx))
            { BeginDrag(idx, world, s); return; }

            if (FeatureRegistry.TryPickPoint(p, pickR, null, out var f, out idx))
            { Select(f, idx, world, s); BeginDrag(idx, world, s); return; }

            if (FeatureRegistry.TryPickPath(p, pickR, null, out f, out _, out _))
            { Select(f, -1, world, s); return; }

            Select(null, -1, world, s);
        }

        private void Select(PathFeature f, int index, TerrainWorld world, TerrainSettings s)
        {
            selected = f;
            selIndex = index;
            dragging = false;
            draft = null;
            RefreshLine(world, s);
            if (f != null) Status($"{f.Name} selected ({f.Control.Count} points). Drag a point to move it.");
        }

        private void BeginDrag(int index, TerrainWorld world, TerrainSettings s)
        {
            selIndex = index;
            draft = new List<Vector2>(selected.Control);
            dragging = true;
            RefreshLine(world, s);
        }

        private void EndDrag(TerrainWorld world, TerrainSettings s)
        {
            var moved = draft;
            bool changed = selected != null && selIndex >= 0 && selIndex < selected.Control.Count &&
                           (draft[selIndex] - selected.Control[selIndex]).sqrMagnitude > 0.25f;
            dragging = false;
            draft = null;

            if (changed) ApplyEdit(world, s, moved, selIndex, "Point moved.");
            else RefreshLine(world, s);
        }

        private void CancelDrag(TerrainWorld world, TerrainSettings s)
        {
            dragging = false;
            draft = null;
            RefreshLine(world, s);
        }

        private void ApplyEdit(TerrainWorld world, TerrainSettings s, List<Vector2> control, int newSelIndex, string okMessage)
        {
            if (FeatureOps.Rebuild(world, s, selected, control, materials))
            {
                selIndex = Mathf.Clamp(newSelIndex, -1, selected.Control.Count - 1);
                Status(okMessage + " (Ctrl+Z to undo)");
            }
            else Status("Could not rebuild that path. Check Console.");
            RefreshLine(world, s);
        }

        private void RemoveSelectedPoint(TerrainWorld world, TerrainSettings s)
        {
            if (selected == null) return;
            if (selIndex < 0 || selIndex >= selected.Control.Count) { Status("Click a point first."); return; }
            if (selected.Control.Count <= 2) { Status("A path needs at least 2 points. Shift+Delete deletes the whole path."); return; }

            var c = new List<Vector2>(selected.Control);
            c.RemoveAt(selIndex);
            ApplyEdit(world, s, c, Mathf.Min(selIndex, c.Count - 1), "Point removed.");
        }

        private void DeleteSelected(TerrainWorld world, TerrainSettings s)
        {
            if (selected == null) return;
            string name = selected.Name;
            FeatureOps.Delete(world, selected);
            Select(null, -1, world, s);
            Status(name + " deleted, terrain restored. (Ctrl+Z to undo)");
        }

        // ---------------- sculpt brush ----------------
        const int RingPoints = 64;

        private void UpdateBrush(TerrainWorld world, TerrainSettings s, bool overUI)
        {
            if (!Typing())
            {
                // size: + - keys and [ ]
                float f = SizeKeys.Factor(Time.deltaTime);
                if (Input.GetKey(KeyCode.RightBracket)) f *= Mathf.Pow(2f, Time.deltaTime);
                if (Input.GetKey(KeyCode.LeftBracket)) f *= Mathf.Pow(2f, -Time.deltaTime);
                if (f != 1f)
                {
                    shapeRadius = Mathf.Clamp(shapeRadius * f, 5f, 200f);
                    uiRoot?.Q<Slider>("sld-brush-radius")?.SetValueWithoutNotify(shapeRadius * 0.5f);
                }
            }

            RaycastHit hit = default;
            bool hasHit = !overUI && Camera.main != null &&
                          Physics.Raycast(Camera.main.ScreenPointToRay(Input.mousePosition), out hit, 20000f);

            if (showOutline && hasHit) DrawRing(world, s, hit.point); else HideRing();

            if (!strokeActive && hasHit && Input.GetMouseButtonDown(0))
                BeginStroke(world, s, new Vector2(hit.point.x, hit.point.z));

            if (!strokeActive) return;
            if (!Input.GetMouseButton(0)) { EndStroke(); return; }
            if (hasHit) ApplyBrush(world, s, new Vector2(hit.point.x, hit.point.z));
        }

        private void BeginStroke(TerrainWorld world, TerrainSettings s, Vector2 c)
        {
            strokeActive = true;
            strokeWorld = world;
            world.BeginEdit(mode switch
            {
                Mode.Hill => "Raise",
                Mode.Valley => "Lower",
                Mode.Flatten => "Flatten",
                Mode.Smooth => "Smooth",
                Mode.Hydraulic => "Rain Erosion",
                _ => "Erosion"
            });

            if (mode == Mode.Flatten)
            {
                if (lockTarget) flattenTarget01 = Mathf.Clamp01(flattenHeightM / s.maxHeight);
                else if (!world.TrySampleHeight01(c.x, c.y, out flattenTarget01)) flattenTarget01 = 0f;
            }
        }

        private void EndStroke()
        {
            if (!strokeActive) return;
            strokeActive = false;
            strokeWorld?.EndEdit();     // one undo step for the whole drag
            strokeWorld = null;
        }

        /// 0..1 brush weight at an offset from the brush centre.
        private float BrushWeight(float dx, float dz)
        {
            float r = shapeRadius;
            float d = brushShape == 2 ? Mathf.Max(Mathf.Abs(dx), Mathf.Abs(dz)) : Mathf.Sqrt(dx * dx + dz * dz);
            float t = d / r;
            if (t >= 1f) return 0f;
            float fall = brushShape == 1 ? 0.05f : Mathf.Max(0.001f, brushFalloff);
            float inner = 1f - fall;
            if (t <= inner) return 1f;
            float u = (t - inner) / fall;
            return 1f - u * u * (3f - 2f * u);
        }

        private void ApplyBrush(TerrainWorld world, TerrainSettings s, Vector2 c)
        {
            float dt = Mathf.Min(Time.deltaTime, 0.05f);
            float r = shapeRadius, maxH = s.maxHeight, sp = s.CellSpacing;
            Vector2 min = c - Vector2.one * r, max = c + Vector2.one * r;
            bool shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
            float rate = Mathf.Clamp01(brushStrength * dt * 10f);

            switch (mode)
            {
                case Mode.Hill:
                case Mode.Valley:
                    {
                        bool up = (mode == Mode.Hill) != shift;
                        float amt = (up ? 1f : -1f) * raiseMetersPerSecond * brushStrength * dt / maxH;
                        world.ModifyHeights(up ? "Raise" : "Lower", min, max, (wx, wz, cur) =>
                        {
                            float w = BrushWeight(wx - c.x, wz - c.y);
                            return w <= 0f ? cur : cur + amt * w;
                        });
                        break;
                    }
                case Mode.Flatten:
                    {
                        float target = flattenTarget01;
                        world.ModifyHeights("Flatten", min, max, (wx, wz, cur) =>
                        {
                            float w = BrushWeight(wx - c.x, wz - c.y);
                            return w <= 0f ? cur : Mathf.Lerp(cur, target, w * rate);
                        });
                        break;
                    }
                case Mode.Smooth:
                case Mode.Erosion:
                case Mode.Hydraulic:
                    {
                        // neighbours need an untouched copy of the heights, so snapshot the brush area first
                        int gx0 = Mathf.FloorToInt(min.x / sp) - 3, gz0 = Mathf.FloorToInt(min.y / sp) - 3;
                        int gw = Mathf.CeilToInt(max.x / sp) + 3 - gx0 + 1, gh = Mathf.CeilToInt(max.y / sp) + 3 - gz0 + 1;
                        var grid = new float[gw * gh];
                        for (int j = 0; j < gh; j++)
                            for (int i = 0; i < gw; i++)
                                grid[j * gw + i] = world.TrySampleHeight01((gx0 + i) * sp, (gz0 + j) * sp, out float h) ? h : float.NaN;

                        float Get(int i, int j, float fallback)
                        {
                            if (i < 0 || j < 0 || i >= gw || j >= gh) return fallback;
                            float v = grid[j * gw + i];
                            return float.IsNaN(v) ? fallback : v;
                        }

                        if (mode == Mode.Smooth)
                        {
                            world.ModifyHeights("Smooth", min, max, (wx, wz, cur) =>
                            {
                                float w = BrushWeight(wx - c.x, wz - c.y);
                                if (w <= 0f) return cur;
                                int ci = Mathf.RoundToInt(wx / sp) - gx0, cj = Mathf.RoundToInt(wz / sp) - gz0;
                                float sum = 0f; int n = 0;
                                for (int dj = -2; dj <= 2; dj++)
                                    for (int di = -2; di <= 2; di++) { sum += Get(ci + di, cj + dj, cur); n++; }
                                return Mathf.Lerp(cur, sum / n, w * rate);
                            });
                        }
                        else if (mode == Mode.Hydraulic)
                        {
                            // rain on the snapshot, then blend the eroded result in by brush weight.
                            // Droplet count scales with brush area and strength, so a bigger / stronger brush rains harder.
                            var eroded = (float[])grid.Clone();
                            int drops = Mathf.CeilToInt(Mathf.PI * r * r * rainDropletsPerM2 * brushStrength * dt);
                            HydraulicErosion.Run(eroded, gw, gh, drops, maxH / sp, new System.Random(Time.frameCount));
                            world.ModifyHeights("Rain Erosion", min, max, (wx, wz, cur) =>
                            {
                                float w = BrushWeight(wx - c.x, wz - c.y);
                                if (w <= 0f) return cur;
                                int ci = Mathf.RoundToInt(wx / sp) - gx0, cj = Mathf.RoundToInt(wz / sp) - gz0;
                                if (ci < 0 || cj < 0 || ci >= gw || cj >= gh) return cur;
                                float e = eroded[cj * gw + ci];
                                return float.IsNaN(e) ? cur : cur + (e - grid[cj * gw + ci]) * w;   // apply only the change
                            });
                        }
                        else
                        {
                            float talus = Mathf.Tan(erosionTalusDegrees * Mathf.Deg2Rad) * sp / maxH;
                            float k = rate * 0.4f;      // <= 0.4 * 0.5 = stable for 4 neighbours
                            world.ModifyHeights("Erosion", min, max, (wx, wz, cur) =>
                            {
                                float w = BrushWeight(wx - c.x, wz - c.y);
                                if (w <= 0f) return cur;
                                int ci = Mathf.RoundToInt(wx / sp) - gx0, cj = Mathf.RoundToInt(wz / sp) - gz0;
                                float d = 0f;
                                for (int n = 0; n < 4; n++)
                                {
                                    int ni = ci + (n == 0 ? 1 : n == 1 ? -1 : 0), nj = cj + (n == 2 ? 1 : n == 3 ? -1 : 0);
                                    float diff = cur - Get(ni, nj, cur);
                                    if (diff > talus) d -= diff - talus;            // too steep: shed material downhill
                                    else if (diff < -talus) d += -diff - talus;     // pit next to a cliff: receive it
                                }
                                return cur + d * k * w;
                            });
                        }
                        break;
                    }
            }
        }

        private void DrawRing(TerrainWorld world, TerrainSettings s, Vector3 center)
        {
            if (brushRing == null) return;
            brushRing.enabled = true;

            Color col = mode switch
            {
                Mode.Hill => new Color(0.3f, 1f, 0.45f),
                Mode.Valley => new Color(1f, 0.4f, 0.35f),
                Mode.Flatten => new Color(0.4f, 0.7f, 1f),
                Mode.Smooth => new Color(0.8f, 0.6f, 1f),
                Mode.Hydraulic => new Color(0.3f, 0.85f, 1f),
                _ => new Color(1f, 0.8f, 0.3f)
            };
            brushRing.startColor = brushRing.endColor = col;
            brushRing.widthMultiplier = Mathf.Max(0.3f, shapeRadius * 0.02f);

            for (int i = 0; i <= RingPoints; i++)
            {
                float a = i / (float)RingPoints * Mathf.PI * 2f;
                float cx = Mathf.Cos(a), sz = Mathf.Sin(a);
                if (brushShape == 2) { float m = Mathf.Max(Mathf.Abs(cx), Mathf.Abs(sz)); cx /= m; sz /= m; }
                float x = center.x + cx * shapeRadius, z = center.z + sz * shapeRadius;
                float y = world.TrySampleHeight01(x, z, out float h01) ? h01 * s.maxHeight : center.y;
                brushRing.SetPosition(i, new Vector3(x, y + 1.5f, z));
            }
        }

        private void HideRing()
        {
            if (brushRing != null && brushRing.enabled) brushRing.enabled = false;
        }

        // ---------------- finish / cancel (draw mode) ----------------
        private void FinishCurrentFeature()
        {
            if (ServiceRegistry.TryResolve<TerrainWorld>(out var w) && ServiceRegistry.TryResolve<TerrainSettings>(out var s))
                Finish(w, s);
        }

        private void Finish(TerrainWorld world, TerrainSettings s)
        {
            if (mode != Mode.Road && mode != Mode.River) return;

            int needed = extendFeature != null ? 1 : 2;
            if (points.Count < needed)
            {
                Status(needed == 1 ? "Add at least 1 point to continue it." : "You need at least 2 points.");
                return;
            }

            if (extendFeature != null)
            {
                // continuing = the same path with more points at the end (rebuilt in one undo step)
                var c = new List<Vector2>(extendFeature.Control);
                c.AddRange(points);
                Status(FeatureOps.Rebuild(world, s, extendFeature, c, materials)
                    ? $"{extendFeature.Name} extended." : $"{extendFeature.Name} could not be extended. Check Console.");
            }
            else if (mode == Mode.Road)
                Status(FeatureOps.CreateRoad(world, s, points, road, materials, Root) != null ? "Road built." : "Road failed.");
            else
                Status(FeatureOps.CreateRiver(world, s, points, riverWidth, riverDepth, materials, Root) != null ? "River built." : "River failed.");

            extendFeature = null;
            points.Clear();
            ClearPreviewLine();
        }

        private void RemoveLastPoint()
        {
            if (ServiceRegistry.TryResolve<TerrainWorld>(out var w) && ServiceRegistry.TryResolve<TerrainSettings>(out var s))
                RemoveLastPoint(w, s);
        }

        private void RemoveLastPoint(TerrainWorld w, TerrainSettings s)
        {
            if (editMode) return;
            if (points.Count == 0)
            {
                if (extendFeature != null)
                {
                    extendFeature = null;
                    RefreshLine(w, s);
                    Status("Continuing cancelled.");
                }
                return;
            }
            points.RemoveAt(points.Count - 1);
            RefreshLine(w, s);
            Status($"{points.Count} points remaining.");
        }

        private void Cancel()
        {
            if (editMode) return;
            ResetPathState();
            ClearPreviewLine();
        }

        private void ResetPathState()
        {
            extendFeature = null;
            selected = null;
            selIndex = -1;
            dragging = false;
            draft = null;
            points.Clear();
        }

        // ---------------- preview ----------------
        private int MarkerCount => preview.Count;

        private void RebuildPreview()
        {
            preview.Clear();
            if (editMode)
            {
                if (selected != null) preview.AddRange(draft ?? selected.Control);
                return;
            }
            if (extendFeature != null && extendFeature.Control.Count > 0)
                preview.Add(extendFeature.Control[extendFeature.Control.Count - 1]);
            preview.AddRange(points);
        }

        private void RefreshLine(TerrainWorld world, TerrainSettings s)
        {
            if (lineRenderer == null) return;

            RebuildPreview();
            List<Vector2> sampled = preview.Count >= 2 ? PathSpline.Sample(preview, 4f) : preview;
            lineRenderer.positionCount = sampled.Count;
            for (int i = 0; i < sampled.Count; i++)
            {
                float y = world.TrySampleHeight01(sampled[i].x, sampled[i].y, out float h01) ? h01 * s.maxHeight : 0f;
                lineRenderer.SetPosition(i, new Vector3(sampled[i].x, y + 1.5f, sampled[i].y));
            }
            UpdateMarkers();
        }

        private void ClearPreviewLine()
        {
            preview.Clear();
            if (lineRenderer != null) lineRenderer.positionCount = 0;
            UpdateMarkers();
        }

        public void ClearFeatures()
        {
            if (featureRoot != null) { Destroy(featureRoot.gameObject); featureRoot = null; }
            WaterRegistry.Clear();
            FeatureRegistry.Clear();
            ResetPathState();
            ClearPreviewLine();
            Status("Road and water objects cleared. Terrain carving remains.");
        }

        private void Status(string msg)
        {
            Debug.Log("[WorldEditorTool] " + msg);
            builderUI?.SetStatusMessage(msg);
        }

        private void UpdateMarkers()
        {
            if (!ServiceRegistry.TryResolve<TerrainWorld>(out var w) || !ServiceRegistry.TryResolve<TerrainSettings>(out var s)) return;
            if (markerMat == null) { markerMat = new Material(Shader.Find("Sprites/Default")); markerMat.color = new Color(1f, 0.3f, 0.1f); }

            int count = preview.Count;
            while (markers.Count < count)
            {
                var m = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                Destroy(m.GetComponent<Collider>());
                m.layer = 2;
                m.GetComponent<MeshRenderer>().sharedMaterial = markerMat;
                m.transform.SetParent(transform, false);
                markers.Add(m);
            }
            for (int i = 0; i < markers.Count; i++)
            {
                bool on = i < count;
                markers[i].SetActive(on);
                if (!on) continue;
                Vector2 xz = preview[i];
                w.TrySampleHeight01(xz.x, xz.y, out float h01);
                var pos = new Vector3(xz.x, h01 * s.maxHeight + 2f, xz.y);
                float d = Camera.main != null ? Vector3.Distance(Camera.main.transform.position, pos) : 100f;
                float size = Mathf.Max(1.5f, d * 0.012f);
                if (editMode && i == selIndex) size *= 1.7f;        // the selected point is bigger
                markers[i].transform.position = pos;
                markers[i].transform.localScale = Vector3.one * size;
            }
        }
    }
}