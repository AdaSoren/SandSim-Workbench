using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using ImGuiNET;
using SandSim.Workbench;
using Sdl3ImGui;
using SDL3;

namespace SandSim.App;

// Inside the namespace on purpose: these names win over same-named types a sim adds to SandSim.Core.
using SandSim.Core.Harness;

/// <summary>
/// Host window and testing tools. Everything here drives the sim only through
/// <see cref="ISimHarness"/>, so it works with any sim that has an adapter.
/// Simulation logic belongs in <c>SandSim.Core</c>.
/// </summary>
public sealed partial class SimWindow : SDL3Window
{
    private enum Tool { Inspect, Paint, Heat, Erase, Spark, Aim }

    private static readonly OverlayKind[] AllOverlays = (OverlayKind[])Enum.GetValues(typeof(OverlayKind));

    private SimFramebuffer _framebuffer;
    private readonly ViewportTexture _viewport;
    private readonly SimSession _session;
    private readonly AuditTracker _audit = new() { Capacity = 4000 };
    private readonly List<AuditTotals> _auditDrain = new();
    private int _auditCursor;
    private readonly List<DebugRect> _rects = new();
    private float[] _field = Array.Empty<float>();
    private readonly Stopwatch _wall = Stopwatch.StartNew();

    /// <summary>Latest snapshot from the sim thread; refreshed once per frame. All reads go through it.</summary>
    private SimSnapshot _sim = SimSnapshot.Empty;
    private int _seenGeneration = -1;
    private string? _sceneKey;           // selection in the scene combo
    private string _status = "";
    private Task<(bool Ok, int Id, string? Error)>? _pendingLaunch;

    // Run controls (applied to the session).
    private bool _playing { get => _session.Playing; set => _session.Playing = value; }
    private bool CanPause => _playing || _session.PlayToEndActive;
    private double _simSpeed = 0.1;      // sim seconds per wall second
    private double _stepDt;              // outer dt per Step call
    private double _playToEndMax = SimSession.DefaultPlayToEndMaxSimS;
    private double _wallAtLoad;

    // View.
    private OverlayKind _overlay = OverlayKind.Material;
    /// <summary>Game view gas colouring (View panel selector; the Animation window follows it when it uses the view's overlay).</summary>
    private GasColourMode _gasColour = GasColourMode.Heat;
    private static readonly string[] GasColourNames = { "heat (pressure ramp)", "material, brightness", "material, alpha" };
    private static string GasColourLabel(GasColourMode m) => m switch
    {
        GasColourMode.Brightness => "material/brightness",
        GasColourMode.Alpha => "material/alpha",
        _ => "heat",
    };
    private bool _autoRange;
    private bool _useLog;
    private double _rangeMin, _rangeMax;
    private bool _showChunks, _showDirty, _showFrames = true;
    private int _viewEventId;            // 0 = live
    private EventFrameWhich _viewWhich = EventFrameWhich.First;

    // Tools.
    private Tool _tool = Tool.Inspect;
    private (int X, int Y)? _selectedCell;
    private (int X, int Y)? _hoverCell;
    private (int X, int Y)? _lastBrushCell;

    // Event timeline (recorded frames). Viewing history never touches the live sim.
    private bool _viewingTimeline;
    private bool _timelinePlaying;
    private int _timelineIndex;
    private float _timelineFps = 10f;
    private float _timelinePlayAcc;
    private double _eventFrameStep = EventTimeline.DefaultEventFrameStepS;
    private float _approachCells = 2f;
    private double _impactSpanMs = SandSim.Workbench.ImpactStepping.DefaultSpanS * 1e3;
    private bool _showProjectiles = true;
    private int _timelineBudget = EventTimeline.DefaultFrameBudget;

    // View transform (1 = letterboxed fit). Zoom is around the cursor; pan is window pixels.
    private const float MinZoom = 0.25f, MaxZoom = 32f;
    private float _viewZoom = 1f, _viewPanX, _viewPanY;

    public SimWindow(string? initialModel = null)
        : base("SandSim Workbench", 1600, 960)
    {
        var catalog = ModelCatalog.Discover();
        string? root = WorkbenchPaths.FindRepoRoot();
        var neutral = WorkbenchScene.LoadFolder(root != null ? System.IO.Path.Combine(root, "scenes") : null);
        if (root != null) _scenarioPath = System.IO.Path.Combine(root, "scenarios", "stub", "stub-bullet-hull.json");
        var official = root != null ? SceneFiles.LoadFolder(System.IO.Path.Combine(root, "scenes")) : new List<SceneSpec>();
        _session = new SimSession(catalog, neutral, official) { SimSpeed = _simSpeed };
        var first = catalog.Find(initialModel) ?? catalog.Entries.FirstOrDefault(e => !e.IsBuiltIn && e.Problem == null) ?? catalog.Entries[0];
        _session.SwitchModel(first, keepScene: false);
        _framebuffer = new SimFramebuffer(1, 1);
        _viewport = new ViewportTexture(Renderer);
        ResetRangeToDefault();
    }

    public override void Update()
    {
        _sim = _session.Snapshot;
        if (_sim.LoadGeneration != _seenGeneration)
        {
            _seenGeneration = _sim.LoadGeneration;
            AfterSceneLoaded();
        }
        _auditDrain.Clear();
        _session.DrainAudit(ref _auditCursor, _auditDrain);
        foreach (var a in _auditDrain) _audit.Record(a);

        if (_pendingLaunch is { IsCompleted: true } t)
        {
            _pendingLaunch = null;
            if (t.IsCompletedSuccessfully)
            {
                var (ok, id, err) = t.Result;
                _launchFailed = !ok;
                _launchMessage = ok ? $"Launched as event {id}." : "Sim refused: " + (string.IsNullOrWhiteSpace(err) ? "(no reason given)" : err);
            }
            else
            {
                _launchFailed = true;
                _launchMessage = "Launch failed: " + t.Exception?.GetBaseException().Message;
            }
        }
        _session.SimSpeed = _simSpeed;
        _session.StepDt = _stepDt;
        _session.PlayToEndMaxSimS = _playToEndMax;
        _session.EventFrameStep = _eventFrameStep;
        _session.ApproachCellsPerFrame = _approachCells;
        _session.ImpactFineSpanS = _impactSpanMs * 1e-3;
        _session.Timeline.FrameBudget = _timelineBudget;
        _session.Overlay = _overlay == OverlayKind.ChunkDebug ? OverlayKind.ChunkDebug : _overlay;
        _session.ViewFrame = _viewEventId > 0 ? (_viewEventId, _viewWhich) : null;
        if (!_viewingTimeline && _session.SelectedCell != _selectedCell) _session.SelectedCell = _selectedCell;
        PollPackageTasks();
        AdvanceTimelinePlayback();
        ShotScript();
    }

    public override void Render()
    {
        RenderFramebuffer();
        _viewport.BlitToWindow(Width, Height, _viewZoom, _viewPanX, _viewPanY);
        HandleViewportMouse();
        DrawViewportOverlays();
        DrawControlPanel();
        DrawOverlayPanel();
        DrawToolsPanel();
        DrawLauncherPanel();
        DrawEventsPanel();
        DrawTimelinePanel();
        DrawAuditPanel();
        DrawComponentsPanel();
        DrawAnimationPanel();
        DrawPerformancePanel();
    }

    public override void HandleEvent(SDL.Event ev)
    {
        if (ImGui.GetIO().WantCaptureKeyboard)
            return;
        if ((SDL.EventType)ev.Type != SDL.EventType.KeyDown || ev.Key.Repeat)
            return;
        if (ev.Key.Key == SDL.Keycode.Space)
            _playing = !CanPause; // Pause cancels play-to-end; otherwise start Play
        else if (ev.Key.Key == SDL.Keycode.Period)
            StepSim(1);
    }

    public override void Dispose()
    {
        DisposeAnimation();
        _viewport.Dispose();
        _session.Dispose();
        base.Dispose();
    }

    // ------------------------------------------------------------ sim control

    /// <summary>Queue steps on the sim thread (through the scenario if one is armed). Never waits.</summary>
    private void StepSim(int count)
    {
        _playing = false;
        _session.Step(_stepDt, count);
    }

    private void SwitchModel(ModelEntry entry)
    {
        _session.SwitchModel(entry, keepScene: true);
    }

    private void LoadScene(string key)
    {
        _sceneKey = key;
        _session.LoadScene(key);
    }

    private void LoadScenarioFile(string path)
    {
        try
        {
            var sc = Scenario.Load(path);
            _session.LoadScenario(sc);
            _status = $"Scenario '{sc.Name}' queued.";
        }
        catch (Exception e)
        {
            _status = "Scenario load failed: " + e.Message;
        }
    }

    /// <summary>Runs on the UI thread when a new model or scene shows up in a snapshot.</summary>
    private void AfterSceneLoaded()
    {
        var g = _sim.Grid;
        // While a package is open the viewport shows its grid; the live scene's grid is picked up on Close package.
        if (_pkg == null)
        {
            if (g.Width > 0 && g.Height > 0 && (_framebuffer.Width != g.Width || _framebuffer.Height != g.Height))
                _framebuffer = new SimFramebuffer(g.Width, g.Height);
            _field = new float[Math.Max(1, g.CellCount)];
        }
        _stepDt = _sim.SuggestedDt > 0 ? _sim.SuggestedDt : 0.01;
        _audit.Reset();
        _auditCursor = 0;
        _viewEventId = 0;
        _selectedCell = null;
        _sceneKey = _sim.CurrentSceneKey;
        _wallAtLoad = _wall.Elapsed.TotalSeconds;
        if (!IsOverlayAvailable(_overlay))
            _overlay = OverlayKind.Material;
        if (_pkg == null) ResetView();
        ResetLauncherForScene();
        GoLive();
    }

    private void GoLive()
    {
        _viewingTimeline = _pkg != null; // a loaded package is always viewed as a recording
        _timelinePlaying = false;
    }

    private TimelineFrame[] TimelineFrames => _pkgFrames ?? _session.Timeline.Published;

    private TimelineFrame? ViewedTimelineFrame
    {
        get
        {
            if (!_viewingTimeline && _pkg == null) return null;
            var frames = TimelineFrames;
            if (frames.Length == 0) return null;
            int i = Math.Clamp(_timelineIndex, 0, frames.Length - 1);
            return frames[i];
        }
    }

    private void AdvanceTimelinePlayback()
    {
        if (!_timelinePlaying || !(_viewingTimeline || _pkg != null)) return;
        var frames = TimelineFrames;
        if (frames.Length < 2) { _timelinePlaying = false; return; }
        _timelinePlayAcc += Math.Clamp(ImGui.GetIO().DeltaTime, 0, 0.1f) * Math.Max(0.1f, _timelineFps);
        int advance = (int)_timelinePlayAcc;
        if (advance > 0)
        {
            _timelinePlayAcc -= advance;
            _timelineIndex += advance;
        }
        if (_timelineIndex >= frames.Length)
        {
            _timelineIndex = frames.Length - 1;
            _timelinePlaying = false;
        }
    }

    private void ResetView()
    {
        _viewZoom = 1f;
        _viewPanX = 0f;
        _viewPanY = 0f;
    }

    private bool IsOverlayAvailable(OverlayKind k)
    {
        // Workbench-only views: built from Material (+ Pressure / Density and Temperature when present).
        if (CompositeViews.IsComposite(k)) k = OverlayKind.Material;
        if (_pkg != null) return _pkg.Manifest.Overlays.Contains(k);
        foreach (var o in _sim.SupportedOverlays)
            if (o == k) return true;
        return false;
    }

    // ------------------------------------------------------------- rendering

    private FrameSnapshot? ViewedFrame =>
        _viewEventId > 0 && _sim.ViewedFrameKey is { } k && k.Id == _viewEventId && k.Which == _viewWhich ? _sim.ViewedFrame : null;

    private void RenderFramebuffer()
    {
        var g = ViewGrid;
        if (g.CellCount <= 0)
            return;
        if (_field.Length != g.CellCount || _framebuffer.Width != g.Width || _framebuffer.Height != g.Height)
            return; // a new grid arrived this frame; AfterSceneLoaded / OpenPackage / ClosePackage resize
        bool ok;
        var hist = ViewedTimelineFrame;
        var frame = hist?.Snapshot ?? ViewedFrame;
        if (frame != null)
        {
            var src = _overlay == OverlayKind.ChunkDebug ? OverlayKind.Material : _overlay;
            ok = frame.Overlays.TryGetValue(src, out var data) && data.Length >= g.CellCount;
            if (ok) data.AsSpan(0, g.CellCount).CopyTo(_field);
            else if (src == OverlayKind.Dust) { Array.Clear(_field); ok = true; } // models may store Dust only once there is dust
        }
        else
        {
            ok = _sim.Field != null && _sim.FieldKind == _overlay && _sim.Field.Length >= g.CellCount;
            if (ok) _sim.Field!.AsSpan(0, g.CellCount).CopyTo(_field);
        }
        if (!ok)
        {
            Array.Fill(_field, float.NaN);
        }
        if (_autoRange && !OverlayColorizer.IsCategorical(_overlay))
        {
            double mn = double.MaxValue, mx = double.MinValue;
            foreach (float v in _field)
            {
                if (!float.IsFinite(v)) continue;
                mn = Math.Min(mn, v); mx = Math.Max(mx, v);
            }
            if (mn <= mx) { _rangeMin = mn; _rangeMax = mx > mn ? mx : mn + 1; }
        }
        if (CompositeViews.IsComposite(_overlay))
            RenderComposite(_overlay, g, hist, frame);
        else if (_overlay == OverlayKind.Dust && ok)
        {
            // Dust is see-through: the material view underneath, each dusty cell mixed toward its dust colour.
            var mat = FrameOverlay(frame, _sim, OverlayKind.Material, _sim.MaterialField);
            if (mat.Length >= g.CellCount)
                OverlayColorizer.Render(OverlayKind.Material, mat[..g.CellCount], ViewMaterials, 0, 1, false, _framebuffer.Pixels);
            else
                OverlayColorizer.Render(OverlayKind.Dust, _field.AsSpan(0, g.CellCount), ViewMaterials, 0, 1, false, _framebuffer.Pixels);
            OverlayColorizer.BlendDust(_field.AsSpan(0, g.CellCount), ViewMaterials, _framebuffer.Pixels);
        }
        else
            OverlayColorizer.Render(_overlay, _field.AsSpan(0, g.CellCount), ViewMaterials, _rangeMin, _rangeMax, _useLog, _framebuffer.Pixels);
        _viewport.Upload(_framebuffer);
    }

    private MaterialPhaseTable? _phaseTable;
    private int _phaseTableGeneration = -1;
    private readonly PhaseChangeTracker _phaseTracker = new();
    private CellPhase[] _phaseBuf = Array.Empty<CellPhase>();
    private CellPhase[] _prevPhaseBuf = Array.Empty<CellPhase>();

    private MaterialPhaseTable Phases
    {
        get
        {
            if (_phaseTable == null || _phaseTableGeneration != _sim.LoadGeneration)
            {
                _phaseTable = MaterialPhaseTable.For(_sim.Model, _sim.Materials);
                _phaseTableGeneration = _sim.LoadGeneration;
                _phaseTracker.Reset();
            }
            return _phaseTable;
        }
    }

    private static ReadOnlySpan<float> FrameOverlay(FrameSnapshot? frame, SimSnapshot live, OverlayKind kind, ReadOnlySpan<float> liveField)
    {
        if (frame != null)
            return frame.Overlays.TryGetValue(kind, out var d) ? d : ReadOnlySpan<float>.Empty;
        return liveField;
    }

    /// <summary>Phase map of a timeline / stored-event frame, for the "previous step" comparison.</summary>
    private bool PhasesOfFrame(FrameSnapshot f, int n, CellPhase[] dest)
    {
        if (!f.Overlays.TryGetValue(OverlayKind.Material, out var mat) || mat.Length < n) return false;
        f.Overlays.TryGetValue(OverlayKind.Pressure, out var p);
        f.Overlays.TryGetValue(OverlayKind.Density, out var d);
        f.Overlays.TryGetValue(OverlayKind.Temperature, out var tf);
        CompositeViews.ComputePhases(ViewPhases, mat, p ?? ReadOnlySpan<float>.Empty, p == null ? d ?? ReadOnlySpan<float>.Empty : ReadOnlySpan<float>.Empty,
            dest.AsSpan(0, n), tf ?? ReadOnlySpan<float>.Empty);
        return true;
    }

    private void RenderComposite(OverlayKind kind, GridInfo g, TimelineFrame? hist, FrameSnapshot? frame)
    {
        int n = g.CellCount;
        var mat = FrameOverlay(frame, _sim, OverlayKind.Material, _sim.MaterialField);
        if (mat.Length < n) mat = _sim.MaterialField;
        ReadOnlySpan<float> p, d, tmp;
        if (frame != null)
        {
            frame.Overlays.TryGetValue(OverlayKind.Pressure, out var fp);
            frame.Overlays.TryGetValue(OverlayKind.Density, out var fd);
            frame.Overlays.TryGetValue(OverlayKind.Temperature, out var ft);
            tmp = ft ?? ReadOnlySpan<float>.Empty;
            p = fp ?? ReadOnlySpan<float>.Empty;
            d = fp == null ? fd ?? ReadOnlySpan<float>.Empty : ReadOnlySpan<float>.Empty;
        }
        else
        {
            tmp = _sim.TemperatureField ?? ReadOnlySpan<float>.Empty;
            p = _sim.GasPressureField ?? ReadOnlySpan<float>.Empty;
            d = _sim.GasPressureField == null ? _sim.GasDensityField ?? ReadOnlySpan<float>.Empty : ReadOnlySpan<float>.Empty;
        }
        if (_phaseBuf.Length < n) { _phaseBuf = new CellPhase[n]; _prevPhaseBuf = new CellPhase[n]; }
        var cur = _phaseBuf.AsSpan(0, n);
        CompositeViews.ComputePhases(ViewPhases, mat, p, d, cur, tmp);

        ReadOnlySpan<CellPhase> prev = ReadOnlySpan<CellPhase>.Empty;
        if (kind == OverlayKind.Phase)
        {
            if (hist != null)
            {
                var frames = TimelineFrames;
                int i = Math.Clamp(_timelineIndex, 0, frames.Length - 1);
                if (i > 0 && PhasesOfFrame(frames[i - 1].Snapshot, n, _prevPhaseBuf)) prev = _prevPhaseBuf.AsSpan(0, n);
            }
            else if (frame == null)
            {
                // Live: compare with the previously published snapshot (one sim-thread publish per step / edit).
                _phaseTracker.Update(_sim.LoadGeneration, "live:" + _sim.SimTime.ToString("R", System.Globalization.CultureInfo.InvariantCulture), cur);
                prev = _phaseTracker.Previous;
            }
        }
        CompositeViews.Render(kind, g.Width, g.Height, mat, p, d, cur, prev, ViewMaterials, _framebuffer.Pixels, _gasColour);
    }

    private Vector4 Dest => _viewport.LastDestRect;

    private Vector2 CellToScreen(double cx, double cy)
    {
        var d = Dest;
        var g = ViewGrid;
        return new Vector2(d.X + (float)(cx / g.Width) * d.Z, d.Y + (float)(cy / g.Height) * d.W);
    }

    private Vector2 WorldToScreen(double wx, double wy)
    {
        var (cx, cy) = ViewGrid.WorldToCell(wx, wy);
        return CellToScreen(cx, cy);
    }

    private (double X, double Y) ScreenToWorld(Vector2 p)
    {
        var d = Dest;
        var g = ViewGrid;
        double cx = (p.X - d.X) / d.Z * g.Width, cy = (p.Y - d.Y) / d.W * g.Height;
        return (g.OriginXM + cx * g.CellSizeM, g.OriginYM + (g.Height - cy) * g.CellSizeM);
    }

    private (int X, int Y)? ScreenToCell(Vector2 p)
    {
        var d = Dest;
        if (d.Z <= 0 || d.W <= 0) return null;
        var g = ViewGrid;
        int cx = (int)Math.Floor((p.X - d.X) / d.Z * g.Width), cy = (int)Math.Floor((p.Y - d.Y) / d.W * g.Height);
        return cx >= 0 && cy >= 0 && cx < g.Width && cy < g.Height ? (cx, cy) : null;
    }

    private void HandleViewportMouse()
    {
        var io = ImGui.GetIO();
        _hoverCell = null;
        if (io.WantCaptureMouse)
            return;
        var mouse = ImGui.GetMousePos();

        if (io.MouseWheel != 0 && Dest.Z > 0)
            ZoomAt(mouse, io.MouseWheel);

        // Middle-drag always pans. Right-drag pans too, except in the Aim tool (right-click sets direction).
        bool pan = ImGui.IsMouseDown(ImGuiMouseButton.Middle)
            || (_tool != Tool.Aim && ImGui.IsMouseDown(ImGuiMouseButton.Right));
        if (pan)
        {
            _viewPanX += io.MouseDelta.X;
            _viewPanY += io.MouseDelta.Y;
            _hoverCell = ScreenToCell(mouse);
            return;
        }

        _hoverCell = ScreenToCell(mouse);

        if (_hoverCell is { } hc)
        {
            ImGui.BeginTooltip();
            ImGui.Text($"cell ({hc.X}, {hc.Y})  {FormatOverlayValue(hc.X, hc.Y)}");
            ImGui.EndTooltip();
        }

        switch (_tool)
        {
            case Tool.Inspect:
                if (ImGui.IsMouseClicked(ImGuiMouseButton.Left) && _hoverCell != null)
                    _selectedCell = _hoverCell;
                break;
            case Tool.Paint or Tool.Heat or Tool.Erase:
                if (_hoverCell is { } c && ViewedFrame == null && ViewedTimelineFrame == null && (ImGui.IsMouseDown(ImGuiMouseButton.Left) || ImGui.IsMouseClicked(ImGuiMouseButton.Left)))
                {
                    // One queued paint per cell crossed, so a drag doesn't pile up hundreds of requests behind a busy sim.
                    if (_lastBrushCell != c || ImGui.IsMouseClicked(ImGuiMouseButton.Left)) ApplyBrush(c.X, c.Y);
                    _lastBrushCell = c;
                }
                else _lastBrushCell = null;
                break;
            case Tool.Spark:
                if (_hoverCell is { } sc && ViewedFrame == null && ViewedTimelineFrame == null && (ImGui.IsMouseDown(ImGuiMouseButton.Left) || ImGui.IsMouseClicked(ImGuiMouseButton.Left)))
                {
                    if (_lastBrushCell != sc || ImGui.IsMouseClicked(ImGuiMouseButton.Left)) ApplySpark(sc.X, sc.Y);
                    _lastBrushCell = sc;
                }
                else _lastBrushCell = null;
                break;
            case Tool.Aim:
                if (ViewedTimelineFrame != null) break;
                if (ImGui.IsMouseClicked(ImGuiMouseButton.Left))
                    AimPrimary(ScreenToWorld(mouse));
                else if (ImGui.IsMouseClicked(ImGuiMouseButton.Right))
                    AimSecondary(ScreenToWorld(mouse));
                break;
        }
    }

    private void ZoomAt(Vector2 mouse, float wheel)
    {
        var d = Dest;
        if (d.Z <= 0 || d.W <= 0) return;
        float old = _viewZoom;
        _viewZoom = Math.Clamp(old * MathF.Pow(1.15f, wheel), MinZoom, MaxZoom);
        if (Math.Abs(_viewZoom - old) < 1e-6f) return;
        var fit = _viewport.FitRect(Width, Height);
        if (fit.Z <= 0) return;
        float fx = (mouse.X - d.X) / d.Z, fy = (mouse.Y - d.Y) / d.W;
        float newW = fit.Z * _viewZoom, newH = fit.W * _viewZoom;
        _viewPanX = mouse.X - fx * newW - (fit.X + (fit.Z - newW) * 0.5f);
        _viewPanY = mouse.Y - fy * newH - (fit.Y + (fit.W - newH) * 0.5f);
    }

    private string FormatOverlayValue(int x, int y)
    {
        var hist = ViewedTimelineFrame;
        var g = hist?.Grid ?? ViewGrid;
        int i = y * g.Width + x;
        if (hist != null)
        {
            if (!hist.TryOverlay(CompositeViews.ModelOverlayFor(_overlay), out var data) || i < 0 || i >= data.Length) return "";
            float hv = data[i];
            return _overlay switch
            {
                OverlayKind.Material or OverlayKind.ChunkDebug => $"material {MaterialName((int)hv)}",
                OverlayKind.Game or OverlayKind.Phase => CompositeHover(i, frame: hist.Snapshot),
                OverlayKind.ComponentId => $"component {(int)hv}",
                OverlayKind.Dust => DustHover(hv),
                _ => float.IsNaN(hv) ? $"{_overlay}: n/a" : $"{_overlay}: {hv:G5} {_sim.DescribeOverlay(_overlay).Units}",
            };
        }
        if (i < 0 || i >= _field.Length) return "";
        float v = _field[i];
        return _overlay switch
        {
            OverlayKind.Material or OverlayKind.ChunkDebug => $"material {MaterialName((int)v)}",
            OverlayKind.Game or OverlayKind.Phase => CompositeHover(i, frame: null),
            OverlayKind.ComponentId => $"component {(int)v}",
            OverlayKind.Dust => DustHover(v),
            _ => float.IsNaN(v) ? $"{_overlay}: n/a" : $"{_overlay}: {v:G5} {_sim.DescribeOverlay(_overlay).Units}",
        };
    }

    private string DustHover(float v) =>
        v > 0 ? $"dust {MaterialName((int)v)} ~{OverlayColorizer.DustConcentration(v):G2} kg/m^3" : "no dust";

    private string CompositeHover(int i, FrameSnapshot? frame)
    {
        static float At(ReadOnlySpan<float> a, int i) => (uint)i < (uint)a.Length ? a[i] : float.NaN;
        ReadOnlySpan<float> mat, p, tmp;
        if (frame != null)
        {
            frame.Overlays.TryGetValue(OverlayKind.Material, out var fm);
            frame.Overlays.TryGetValue(OverlayKind.Pressure, out var fp);
            frame.Overlays.TryGetValue(OverlayKind.Temperature, out var ft);
            mat = fm; p = fp; tmp = ft;
        }
        else
        {
            mat = _sim.MaterialField; p = _sim.GasPressureField; tmp = _sim.TemperatureField;
        }
        float m = At(mat, i);
        var ph = ViewPhases.PhaseOf(m, At(p, i), float.NaN, At(tmp, i));
        string s = $"material {MaterialName(float.IsNaN(m) ? 0 : (int)m)}  phase {ph.ToString().ToLowerInvariant()}";
        if (ph == CellPhase.Gas && float.IsFinite(At(p, i))) s += $"  {At(p, i):G4} Pa";
        if (_overlay == OverlayKind.Phase && (uint)i < (uint)_phaseBuf.Length && PreviousPhase(i) is { } pp && pp != _phaseBuf[i])
            s += $"  (was {pp.ToString().ToLowerInvariant()})";
        return s;
    }

    private CellPhase? PreviousPhase(int i)
    {
        var hist = ViewedTimelineFrame;
        if (hist != null)
        {
            var frames = TimelineFrames;
            int k = Math.Clamp(_timelineIndex, 0, frames.Length - 1);
            if (k > 0 && (uint)i < (uint)_prevPhaseBuf.Length) return _prevPhaseBuf[i];
            return null;
        }
        var pv = _phaseTracker.Previous;
        return (uint)i < (uint)pv.Length ? pv[i] : null;
    }

    private string MaterialName(int id)
    {
        foreach (var m in ViewMaterials)
            if (m.Id == id) return $"{m.Name} ({id})";
        return id.ToString();
    }

    private void DrawViewportOverlays()
    {
        var dl = ImGui.GetBackgroundDrawList();
        var d = Dest;
        if (d.Z <= 0) return;
        dl.AddRect(new Vector2(d.X, d.Y), new Vector2(d.X + d.Z, d.Y + d.W), Col(90, 90, 110));

        _rects.Clear();
        var histOverlay = ViewedTimelineFrame;
        var frame = histOverlay?.Snapshot ?? ViewedFrame;
        if (frame != null) _rects.AddRange(frame.Rects);
        else _rects.AddRange(_sim.Rects);
        bool debugView = _overlay == OverlayKind.ChunkDebug;
        foreach (var r in _rects)
        {
            bool show = r.Kind switch
            {
                DebugRectKind.ChunkAwake or DebugRectKind.ChunkSleeping => _showChunks || debugView,
                DebugRectKind.DirtyRect => _showDirty || debugView,
                DebugRectKind.EventFrame or DebugRectKind.RefinedWindow => _showFrames || debugView,
                _ => false,
            };
            if (!show) continue;
            var (cr, cg, cb) = OverlayColorizer.RectColor(r.Kind);
            var a = CellToScreen(r.X, r.Y);
            var b = CellToScreen(r.X + r.W, r.Y + r.H);
            dl.AddRect(a, b, Col(cr, cg, cb), 0, ImDrawFlags.None, r.Kind == DebugRectKind.EventFrame ? 2f : 1f);
            if (r.Kind == DebugRectKind.EventFrame)
                dl.AddText(a + new Vector2(3, 2), Col(cr, cg, cb), $"event {r.Id}");
        }

        if (_selectedCell is { } s)
            dl.AddRect(CellToScreen(s.X, s.Y), CellToScreen(s.X + 1, s.Y + 1), Col(255, 255, 255), 0, ImDrawFlags.None, 2f);

        if ((IsBrushTool(_tool) || _tool == Tool.Spark) && _hoverCell is { } h)
        {
            var c = CellToScreen(h.X + 0.5, h.Y + 0.5);
            float rad = ((_tool == Tool.Spark ? _sparkRadius : _brushRadius) + 0.5f) * d.Z / ViewGrid.Width;
            dl.AddCircle(c, Math.Max(rad, 2f), _tool == Tool.Spark ? Col(255, 200, 60, 220) : Col(255, 255, 255, 180), 32, 1.5f);
            dl.AddText(c + new Vector2(Math.Max(rad, 2f) + 4, -6), Col(230, 230, 230, 220), BrushReadout(_tool));
        }

        // Spark glow: cells lit by the Spark tool in the last ~0.2 s of sim time, drawn bright over the live
        // Material / Game / Phase views (a plain overlay; the sim keeps the list).
        if (histOverlay == null && frame == null && _overlay is OverlayKind.Material or OverlayKind.Game or OverlayKind.Phase && _sim.SparkCells.Length > 0)
        {
            int gw = Math.Max(1, _sim.Grid.Width);
            foreach (int sc in _sim.SparkCells)
            {
                int sx = sc % gw, sy = sc / gw;
                var a0 = CellToScreen(sx, sy);
                var a1 = CellToScreen(sx + 1, sy + 1);
                dl.AddRectFilled(a0, a1, Col(255, 236, 140, 230));
                var mid = (a0 + a1) * 0.5f;
                dl.AddCircle(mid, Math.Max(3f, (a1.X - a0.X) * 1.5f), Col(255, 170, 40, 160), 12, 1.5f);
            }
        }

        // The launch preview is the spec being edited, not the launched projectile: only on the live view.
        if (_showPreview && histOverlay == null && frame == null)
            DrawLaunchPreview(dl);
        DrawBodyMarkers(dl);
        if (_showProjectiles)
            DrawProjectileTracks(dl, histOverlay?.SimTime ?? frame?.SimTime ?? _sim.SimTime);

        string label = histOverlay != null
            ? $"{(_pkg != null ? $"PACKAGE {System.IO.Path.GetFileName(_pkgFile)} (read-only)" : "TIMELINE")}  {histOverlay.KindLabel}  t = {histOverlay.SimTime:G6} s  ({Math.Clamp(_timelineIndex, 0, Math.Max(0, TimelineFrames.Length - 1)) + 1}/{TimelineFrames.Length})"
            : frame != null
            ? $"VIEWING event {_viewEventId} {_viewWhich.ToString().ToUpperInvariant()} frame at t = {frame.SimTime:G6} s"
            : $"LIVE  t = {_sim.SimTime:G6} s   {GravityText.Describe(_sim.Gravity)}";
        dl.AddText(new Vector2(d.X + 6, d.Y + 4), histOverlay != null || frame != null ? Col(255, 120, 220) : Col(220, 220, 220), label);
    }

    private static uint Col(int r, int g, int b, int a = 255) =>
        ImGui.GetColorU32(new Vector4(r / 255f, g / 255f, b / 255f, a / 255f));

    // ----------------------------------------------------------- run panel

    private void DrawControlPanel()
    {
        ImGui.SetNextWindowPos(new Vector2(10, 10), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new Vector2(380, 400), ImGuiCond.FirstUseEver);
        if (!ImGui.Begin("Sim"))
        {
            ImGui.End();
            return;
        }

        DrawBusyIndicator();
        DrawModelCombo();
        DrawSimOptions();
        DrawSceneCombo();

        ImGui.InputText("Scenario", ref _scenarioPath, 512);
        if (ImGui.Button("Load scenario")) LoadScenarioFile(_scenarioPath);
        if (_sim.ScenarioName != null)
        {
            ImGui.SameLine();
            ImGui.Text($"{_sim.ScenarioName}: {(_sim.ScenarioFinished ? "done" : $"to {_sim.ScenarioDurationS:G4} s")}");
        }

        ImGui.Separator();
        if (ImGui.Button(CanPause ? "Pause" : "Play")) _playing = !CanPause;
        if (ImGui.IsItemHovered() && _session.Busy != null) ImGui.SetTooltip("Pause takes effect when the running step returns. It also cancels Play to end of event.");
        ImGui.SameLine();
        if (ImGui.Button("Step")) StepSim(1);
        ImGui.SameLine();
        if (ImGui.Button("Step x10")) StepSim(10);

        bool evActive = _sim.AnyEventActive || _sim.PlayToEndActive;
        if (!evActive) ImGui.BeginDisabled();
        if (ImGui.Button("Play to end of event"))
            _ = _session.PlayToEndOfEvent(_playToEndMax);
        if (!evActive) ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(evActive
                ? "Steps as fast as the sim can go until every launched event has settled or been handed off, then pauses and shows the sim time taken. Pause stops at the next step. Model code mid-step can't be cancelled. Stops at the sim-time cap if an event is still active."
                : "No event is active. Launch a projectile, laser or blast first (or load a scenario that has one).");
        ImGui.InputDouble("Max sim time (s)", ref _playToEndMax, 0, 0, "%.4g");
        if (_playToEndMax <= 0) _playToEndMax = SimSession.DefaultPlayToEndMaxSimS;
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Safety cap: Play to end of event stops after this much additional sim time (default 30 s) if an event is still active.");

        ImGui.InputDouble("Step dt (s)", ref _stepDt, 0, 0, "%.6g");
        if (_stepDt <= 0) _stepDt = 1e-6;
        ImGui.SameLine();
        if (ImGui.SmallButton("sim")) _stepDt = _sim.SuggestedDt;
        float logSpeed = (float)Math.Log10(_simSpeed);
        if (ImGui.SliderFloat("Speed (log10 sim s / wall s)", ref logSpeed, -7f, 3f, "%.2f"))
            _simSpeed = Math.Pow(10, logSpeed);
        ImGui.Text($"= {_simSpeed:G3} sim s per wall s");

        ImGui.Separator();
        ImGui.Text($"Sim time:  {_sim.SimTime:G8} s");
        ImGui.TextDisabled(GravityText.Describe(_sim.Gravity));
        ImGui.Text($"Wall time: {_wall.Elapsed.TotalSeconds - _wallAtLoad:F1} s since load");
        ImGui.Text($"Last step: {_sim.LastStep.SubSteps} sub-steps, min dt {_sim.LastStep.MinDtS:G4} s, {_sim.LastStepWallS * 1000:F0} ms wall");
        if (_sim.Counters is { Available: true, Last: { } cs })
            ImGui.TextDisabled($"  cache misses {CounterFormat.Count(cs.Counts.CacheMisses)} ({CounterFormat.Percent(cs.Counts.MissRate)} of refs), {CounterFormat.Number(cs.Counts.MissesPerKiloInstructions)} per 1k instr (Performance window)");
        ImGui.Text($"Grid: {_sim.Grid.Width} x {_sim.Grid.Height} cells @ {_sim.Grid.CellSizeM:G4} m");
        if (_sim.Status.Length > 0) ImGui.TextWrapped(_sim.Status);
        if (_status.Length > 0) ImGui.TextWrapped(_status);
        ImGui.TextDisabled("Space: play/pause    .: step");
        ImGui.End();
    }

    private void DrawBusyIndicator()
    {
        // Always draws the same four lines and a separator, so the controls below never move
        // when the busy state flickers on and off (a moving button can't be clicked).
        var busy = _session.Busy;
        int pending = _session.PendingRequests;
        if (busy is { } b && b.Elapsed.TotalSeconds >= 0.25)
        {
            float pulse = 0.6f + 0.4f * (float)Math.Abs(Math.Sin(_wall.Elapsed.TotalSeconds * 3));
            ImGui.TextColored(new Vector4(1f, 0.75f * pulse, 0.2f, 1f), $"SIM BUSY {b.Elapsed.TotalSeconds:F1} s: {b.Label}");
            if (pending > 0) ImGui.TextColored(new Vector4(1f, 0.75f, 0.3f, 1f), $"{pending} request(s) queued behind it.");
            else ImGui.TextDisabled(" ");
            ImGui.TextDisabled("Model code can't be cancelled; it finishes, then queued requests run.");
            ImGui.TextDisabled("The view shows the last snapshot until then.");
        }
        else
        {
            ImGui.TextDisabled("Sim idle.");
            ImGui.TextDisabled(pending > 0 ? $"{pending} request(s) queued." : " ");
            ImGui.TextDisabled(" ");
            ImGui.TextDisabled(" ");
        }
        ImGui.Separator();
    }

    private static string DescribeModel(ModelEntry e)
    {
        if (e.Manifest == null) return "Built-in stub harness: drives the tools, no physics.";
        var b = e.Build;
        string src = b == null ? "build source unknown (rebuild the plugin)"
            : b.IsLive ? $"LIVE: branch {b.Branch} tip {e.ShortCommit} of {b.Repo}"
            : $"FROZEN snapshot {e.ShortCommit} (models/{e.Name}/source)" + (string.IsNullOrEmpty(b.FallbackReason) ? "" : $"; live not used: {b.FallbackReason}");
        return src + (e.Manifest.Notes != null ? "\n" + e.Manifest.Notes : "")
             + (e.HasSimOptions ? "\nGas options (Sim panel): " + string.Join(", ", e.SimOptionNames) : "");
    }

    private void DrawModelCombo()
    {
        var current = _sim.Model;
        string preview = current == null ? "(none loaded)" : current.DisplayName + (current.SourceLabel != null ? $"  [{current.SourceLabel}]" : "") + ModelOptionsSuffix();
        if (ImGui.BeginCombo("Model", preview))
        {
            foreach (var e in _session.Catalog.Entries)
            {
                string label = e.DisplayName + (e.SourceLabel != null ? $"  [{e.SourceLabel}]" : "") + (e.Problem != null ? "  (not built)" : "");
                if (e.Problem != null) ImGui.BeginDisabled();
                if (ImGui.Selectable(label + "##model" + e.Name, current == e) && current != e)
                    SwitchModel(e);
                if (e.Problem != null) ImGui.EndDisabled();
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    ImGui.SetTooltip(e.Problem ?? DescribeModel(e));
            }
            ImGui.EndCombo();
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Switching reloads the current scene in the new model when it has one with the same id (workbench scenes always).");
    }

    private void DrawSceneCombo()
    {
        var scenes = _sim.Scenes;
        if (scenes.Count == 0) return;
        _sceneKey ??= _sim.CurrentSceneKey;
        SceneEntry? sel = null;
        foreach (var s in scenes) if (s.Key == _sceneKey) sel = s;
        if (ImGui.BeginCombo("Scene", sel?.Label ?? "(pick a scene)", ImGuiComboFlags.HeightLarge))
        {
            foreach (var group in new[] { SceneSource.Model, SceneSource.Workbench })
            {
                bool any = false;
                foreach (var s in scenes) any |= s.Source == group;
                if (!any) continue;
                if (group == SceneSource.Workbench) ImGui.Separator();
                ImGui.TextDisabled(group == SceneSource.Model ? "Model scenes" : "Workbench scenes");
                foreach (var s in scenes)
                {
                    if (s.Source != group) continue;
                    if (ImGui.Selectable("  " + s.Label + "##scene" + s.Key, s.Key == _sceneKey)) _sceneKey = s.Key;
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip(s.Description);
                }
            }
            ImGui.EndCombo();
        }
        if (sel != null && ImGui.IsItemHovered()) ImGui.SetTooltip(sel.Description);
        if (ImGui.Button("Load / reset scene") && _sceneKey != null) LoadScene(_sceneKey);
    }

    private string _scenarioPath = "scenarios/stub/stub-bullet-hull.json";
}
