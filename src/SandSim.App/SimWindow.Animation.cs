using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using ImGuiNET;
using SandSim.Workbench;
using SandSim.Workbench.Animation;
using Sdl3ImGui;
using SDL3;

namespace SandSim.App;

// Inside the namespace on purpose: these names win over same-named types a sim adds to SandSim.Core.
using SandSim.Core.Harness;

/// <summary>
/// "Animation" window: package recorded event frames into a clip with a warped time curve, preview it, export it.
/// The preview is drawn by the same <see cref="AnimationRenderer"/> as the export (WYSIWYG, at preview size).
/// </summary>
public sealed partial class SimWindow
{
    private bool _showAnimation = true;
    private AnimationSpec _anim = new();
    private bool _animDirty = true;
    private AnimationClip? _animClip;
    private TimelineFrame[]? _animClipFrames;
    private AnimationRenderer? _animRenderer;
    private double _animVideoT;
    private bool _animPlaying, _animLoop = true;
    private double _animRenderedT = double.NaN;
    private int _animPreviewW, _animPreviewH;
    private Canvas? _animCanvas;
    private nint _animTexture;
    private int _animTexW, _animTexH;
    private string _animSpecPath = DefaultSpecPath();
    private string _animMessage = "";
    private double _animFitS = 10;
    private int _animResPreset = 1;
    private Task<ExportResult>? _animExport;
    private CancellationTokenSource? _animCancel;
    private readonly ExportProgress _animProgress = new();
    private bool _animOverlayFromView = true;
    private double _animSolvedFast = double.NaN;
    private FastestMover.Result? _animMover;
    private MoverTrack? _animMoverTrack;
    private string? _animMoverKey;
    private object? _animMoverFrames;
    private bool _animShowSpeed = true;
    private bool _animPresetChosen;

    // Recording density (Event timeline panel).
    private bool _adaptiveOn;
    private double _adaptiveFineMs = 0.1, _adaptiveSpanMs = 5;
    private double _recordAfterS, _recordAfterEveryMs = 5;
    private (int Index, double Ms)? _pendingKeyTime;
    private int[] _animLaunched = Array.Empty<int>();

    private static readonly (string Label, int W, int H)[] Resolutions =
    {
        ("854 x 480", 854, 480), ("1280 x 720", 1280, 720), ("1920 x 1080", 1920, 1080), ("2560 x 1440", 2560, 1440), ("3840 x 2160", 3840, 2160), ("custom", 0, 0),
    };

    private static string DefaultSpecPath()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(string.IsNullOrEmpty(home) ? "." : home, "SandSimAnimations", "animation.json");
    }

    private void MarkAnim() => _animDirty = true;

    /// <summary>Rebuild the clip when the spec was edited or the recording changed. Auto preset keys are regenerated.</summary>
    private void EnsureAnimClip()
    {
        var frames = TimelineFrames;
        var viewOverlay = _overlay == OverlayKind.ChunkDebug ? OverlayKind.Material : _overlay;
        if (_animOverlayFromView && (_anim.Render.Overlay != viewOverlay || _anim.Render.GasColour != _gasColour)) _animDirty = true;
        if (!_animDirty && ReferenceEquals(frames, _animClipFrames) && _animClip != null) return;
        _anim.Normalise();
        if (_animOverlayFromView)
        {
            _anim.Render.Overlay = viewOverlay;
            _anim.Render.GasColour = _gasColour;
        }
        if (_pkg != null)
        {
            var pm = _pkg.Manifest;
            _anim.Model = (pm.ModelDisplayName ?? pm.Model) + (pm.ModelCommit is { Length: >= 7 } mc ? $" [{pm.ModelSource} @ {mc[..7]}]" : "");
            _anim.Scene = pm.SceneId ?? pm.SceneKey;
        }
        else
        {
            _anim.Model = _sim.Model?.DisplayName;
            _anim.Scene = _sim.CurrentSceneId;
        }
        var tracks = ViewTracks;
        var launched = ViewLaunchedEventIds;
        // Until someone picks a preset (combo, key edit, spec load), start with the default for this recording:
        // fastest mover when it has speed data, else auto.
        if (!_animPresetChosen && frames.Length > 0) _anim.Preset = AnimationPresets.DefaultFor(frames);
        if (_anim.Preset == "auto")
        {
            var probe = new AnimationClip(_anim, frames, tracks, launched);
            if (_anim.Auto.TargetDurationS > 0)
            {
                var (keys, fast) = AnimationPresets.SolveFast(probe.SlowMoments, probe.StartSimS, probe.EndSimS, _anim.Auto, _anim.Easing);
                _anim.Keys = keys;
                _animSolvedFast = fast;
            }
            else
            {
                _anim.Keys = AnimationPresets.Auto(probe.SlowMoments, probe.StartSimS, probe.EndSimS, _anim.Auto, _anim.Easing);
                _animSolvedFast = double.NaN;
            }
        }
        else if (_anim.Preset == "mover")
        {
            var probe = new AnimationClip(_anim, frames, tracks, launched);
            // The per-frame measurement is the slow part; rates, ramp and target only rebuild the keys.
            string key = FastestMover.MeasureKey(probe);
            if (_animMoverTrack == null || key != _animMoverKey || !ReferenceEquals(frames, _animMoverFrames))
            {
                _animMoverTrack = FastestMover.MeasureClip(probe);
                _animMoverKey = key;
                _animMoverFrames = frames;
            }
            _animMover = FastestMover.ForClip(probe, _animMoverTrack);
            _anim.Keys = _animMover.Keys;
            _animSolvedFast = _animMover.FastRate;
        }
        else if (_anim.Preset == "constant" && _anim.Keys.Count != 1)
        {
            _anim.Keys = AnimationPresets.Constant(0, _anim.Keys.Count > 0 ? _anim.Keys[0].Rate : 0.01);
        }
        if (_anim.Preset != "mover") _animMover = null;
        _animClip = new AnimationClip(_anim, frames, tracks, launched);
        _animLaunched = launched;
        _animClipFrames = frames;
        _animRenderer = new AnimationRenderer(_animClip, ViewMaterials, ViewPhases);
        _animDirty = false;
        _animRenderedT = double.NaN;
        _animVideoT = Math.Clamp(_animVideoT, 0, _animClip.Curve.DurationS);
    }

    private void AdvanceAnimationPreview()
    {
        if (!_animPlaying || _animClip == null) return;
        _animVideoT += Math.Clamp(ImGui.GetIO().DeltaTime, 0, 0.1f);
        if (_animVideoT >= _animClip.Curve.DurationS)
        {
            if (_animLoop) _animVideoT = 0;
            else { _animVideoT = _animClip.Curve.DurationS; _animPlaying = false; }
        }
    }

    private void DrawAnimationPanel()
    {
        if (!_showAnimation) return;
        ImGui.SetNextWindowPos(new Vector2(910, 10), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new Vector2(680, 900), ImGuiCond.FirstUseEver);
        if (!ImGui.Begin("Animation", ref _showAnimation))
        {
            ImGui.End();
            return;
        }
        PollExport();
        EnsureAnimClip();
        AdvanceAnimationPreview();
        var clip = _animClip!;

        if (clip.Frames.Count == 0)
        {
            ImGui.TextWrapped("No recorded frames yet. Launch an event and press Play or Play to end of event; the Event timeline records frames while an event is active. " +
                              "Tip: switch on Adaptive frame step in the Event timeline window first for fine frames around the impact.");
            DrawAnimSpecFileRow();
            ImGui.End();
            return;
        }

        DrawAnimPreview(clip);
        ImGui.Separator();
        if (ImGui.CollapsingHeader("Events and range", ImGuiTreeNodeFlags.DefaultOpen)) DrawAnimEvents(clip);
        if (ImGui.CollapsingHeader("Time curve", ImGuiTreeNodeFlags.DefaultOpen)) DrawAnimCurve(clip);
        if (ImGui.CollapsingHeader("Look")) DrawAnimLook();
        if (ImGui.CollapsingHeader("Export", ImGuiTreeNodeFlags.DefaultOpen)) DrawAnimExport(clip);
        DrawAnimSpecFileRow();
        ImGui.End();
    }

    // ------------------------------------------------------------- preview

    private void DrawAnimPreview(AnimationClip clip)
    {
        var curve = clip.Curve;
        float availW = Math.Max(160, ImGui.GetContentRegionAvail().X);
        double aspect = (double)_anim.Render.Height / _anim.Render.Width;
        int pw = Math.Min((int)availW, 960) & ~1;
        int ph = Math.Max(16, (int)Math.Round(pw * aspect)) & ~1;
        if (_animCanvas == null || pw != _animPreviewW || ph != _animPreviewH)
        {
            _animPreviewW = pw; _animPreviewH = ph;
            _animCanvas = new Canvas(pw, ph);
            _animRenderedT = double.NaN;
        }
        if (_animRenderer != null && _animVideoT != _animRenderedT)
        {
            _animRenderer.Render(_animVideoT, _animCanvas);
            UploadAnimTexture(_animCanvas);
            _animRenderedT = _animVideoT;
        }
        if (_animTexture != 0)
            ImGui.Image(_animTexture.ToTextureRef(), new Vector2(pw, ph));
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Preview: drawn by the same renderer as the export, at preview size. Overlays scale with the output height.");

        if (ImGui.Button(_animPlaying ? "Pause##anim" : "Play##anim"))
        {
            if (!_animPlaying && _animVideoT >= curve.DurationS - 1e-6) _animVideoT = 0;
            _animPlaying = !_animPlaying;
        }
        ImGui.SameLine();
        if (ImGui.Button("|<##anim")) { _animVideoT = 0; }
        ImGui.SameLine();
        ImGui.Checkbox("Loop##anim", ref _animLoop);
        ImGui.SameLine();
        float vt = (float)_animVideoT;
        ImGui.SetNextItemWidth(Math.Max(100, ImGui.GetContentRegionAvail().X));
        if (ImGui.SliderFloat("##animscrub", ref vt, 0, (float)curve.DurationS, "video %.2f s"))
        {
            _animVideoT = vt;
            _animPlaying = false;
        }
        var info = _animRenderer!.Info(_animVideoT);
        double density = clip.RecordedFramesPerVideoSecond(info.SimTimeS, info.Rate);
        string how = _anim.Render.Interpolation switch
        {
            FrameInterpolation.Hold => "holding",
            FrameInterpolation.Nearest => "nearest",
            _ => "blending",
        };
        ImGui.Text($"sim t = {TimeCurve.FormatSimTime(info.SimTimeS)}   rate {(info.Holding ? "hold" : TimeCurve.FormatRate(info.Rate))}   recorded frame {info.Sample.A + 1}{(info.Sample.B != info.Sample.A ? $"->{info.Sample.B + 1}" : "")} of {clip.Frames.Count}");
        if (density > 0 && double.IsFinite(density) && density < _anim.Render.Fps)
            ImGui.TextColored(new Vector4(1f, 0.75f, 0.3f, 1f), $"Here the recording has {density:0.#} frames per video second (< {_anim.Render.Fps} fps): {how} between recorded frames. Record with a finer or adaptive frame step for smoother slow motion.");
        else
            ImGui.TextDisabled($"Recorded frames per video second here: {(double.IsFinite(density) ? density.ToString("0.#") : "inf")}.");
    }

    private void UploadAnimTexture(Canvas c)
    {
        if (_animTexture == 0 || _animTexW != c.Width || _animTexH != c.Height)
        {
            if (_animTexture != 0) SDL.DestroyTexture(_animTexture);
            _animTexture = SDL.CreateTexture(Renderer, SDL.PixelFormat.ABGR8888, SDL.TextureAccess.Streaming, c.Width, c.Height);
            if (_animTexture == 0) return;
            SDL.SetTextureScaleMode(_animTexture, SDL.ScaleMode.Linear);
            _animTexW = c.Width; _animTexH = c.Height;
        }
        SDL.UpdateTexture(_animTexture, IntPtr.Zero, c.Pixels, c.Width * 4);
    }

    private void DisposeAnimation()
    {
        _animCancel?.Cancel();
        if (_animTexture != 0) { SDL.DestroyTexture(_animTexture); _animTexture = 0; }
    }

    // --------------------------------------------------------------- events

    private void DrawAnimEvents(AnimationClip clip)
    {
        var all = EventMoment.FromTimeline(clip.Frames, clip.Tracks);
        ImGui.TextDisabled("Tick the events to include (none ticked = all). The range runs from the first launch minus the lead to the last settle plus the tail.");
        foreach (var m in all)
        {
            bool on = _anim.EventIds.Contains(m.EventId);
            if (ImGui.Checkbox($"{m.Label}##ev{m.EventId}", ref on))
            {
                if (on) _anim.EventIds.Add(m.EventId); else _anim.EventIds.Remove(m.EventId);
                MarkAnim();
            }
            ImGui.SameLine();
            ImGui.TextDisabled($"launch {TimeCurve.FormatSimTime(m.LaunchS)}, starts {TimeCurve.FormatSimTime(m.StartS)}, ends {TimeCurve.FormatSimTime(m.EndS)}");
        }
        double leadMs = _anim.LeadS * 1e3, tailMs = _anim.TailS * 1e3;
        ImGui.SetNextItemWidth(120);
        if (ImGui.InputDouble("Lead (ms)", ref leadMs, 0, 0, "%.4g")) { _anim.LeadS = Math.Max(0, leadMs * 1e-3); MarkAnim(); }
        ImGui.SameLine();
        ImGui.SetNextItemWidth(120);
        if (ImGui.InputDouble("Tail (ms)", ref tailMs, 0, 0, "%.4g")) { _anim.TailS = Math.Max(0, tailMs * 1e-3); MarkAnim(); }
        double recordedAfter = clip.Frames[^1].SimTime - clip.EndSimS;
        if (_anim.EndSimS == null && recordedAfter > 1e-6)
        {
            ImGui.SameLine();
            if (ImGui.SmallButton($"Include the {TimeCurve.FormatSimTime(recordedAfter)} recorded after"))
            {
                _anim.TailS += recordedAfter + 1e-9;
                MarkAnim();
            }
        }
        bool explicitRange = _anim.StartSimS != null || _anim.EndSimS != null;
        if (ImGui.Checkbox("Explicit range", ref explicitRange))
        {
            if (explicitRange) { _anim.StartSimS = clip.StartSimS; _anim.EndSimS = clip.EndSimS; }
            else { _anim.StartSimS = null; _anim.EndSimS = null; }
            MarkAnim();
        }
        if (explicitRange)
        {
            double s = (_anim.StartSimS ?? clip.StartSimS) * 1e3, e = (_anim.EndSimS ?? clip.EndSimS) * 1e3;
            ImGui.SameLine();
            ImGui.SetNextItemWidth(110);
            if (ImGui.InputDouble("start (ms)", ref s, 0, 0, "%.5g")) { _anim.StartSimS = s * 1e-3; MarkAnim(); }
            ImGui.SameLine();
            ImGui.SetNextItemWidth(110);
            if (ImGui.InputDouble("end (ms)", ref e, 0, 0, "%.5g")) { _anim.EndSimS = e * 1e-3; MarkAnim(); }
        }
        ImGui.Text($"Clip: {TimeCurve.FormatSimTime(clip.StartSimS)} to {TimeCurve.FormatSimTime(clip.EndSimS)} sim, {clip.FramesInRange} recorded frames, {clip.Curve.DurationS:0.00} s of video ({clip.Curve.FrameCount(_anim.Render.Fps)} frames at {_anim.Render.Fps} fps).");
    }

    // ---------------------------------------------------------------- curve

    private static readonly string[] PresetNames = { "auto", "mover", "constant", "manual" };
    private static readonly string[] PresetLabels = { "Auto: slow at event starts, fast between", "Fastest mover: slow while fast things fly", "Constant rate", "Manual keys" };
    private static readonly string[] MoverSources = { "auto", "speed", "bodies", "displacement" };

    private void DrawAnimCurve(AnimationClip clip)
    {
        int preset = Math.Max(0, Array.IndexOf(PresetNames, _anim.Preset));
        ImGui.SetNextItemWidth(300);
        if (ImGui.Combo("Preset", ref preset, PresetLabels, PresetLabels.Length))
        {
            _anim.Preset = PresetNames[preset];
            _animPresetChosen = true;
            MarkAnim();
        }
        ImGui.SameLine();
        int easing = (int)_anim.Easing;
        ImGui.SetNextItemWidth(120);
        if (ImGui.Combo("Easing", ref easing, new[] { "smooth", "log-linear", "step" }, 3)) { _anim.Easing = (RateEasing)easing; MarkAnim(); }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("How the rate moves between keys. Smooth eases log(rate) so speed-ups and slow-downs are felt as ramps; step cuts hard.");

        if (_anim.Preset == "auto")
        {
            var o = _anim.Auto;
            RateSlider("Slow rate", () => o.SlowRate, v => o.SlowRate = v);
            ImGui.SameLine();
            double tgt = o.TargetDurationS;
            ImGui.SetNextItemWidth(90);
            if (ImGui.InputDouble("Target length (s)", ref tgt, 0, 0, "%.3g")) { o.TargetDurationS = Math.Max(0, tgt); MarkAnim(); }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("The fast rate is solved so the clip lasts this long. 0 = use the fast rate as set. The slow parts are never sped up to fit.");
            if (o.TargetDurationS <= 0) RateSlider("Fast rate", () => o.FastRate, v => o.FastRate = v);
            else ImGui.TextDisabled($"Fast rate solved: {TimeCurve.FormatRate(_animSolvedFast)}");
            bool all = string.Equals(o.SlowFor, "all", StringComparison.OrdinalIgnoreCase);
            if (ImGui.Checkbox("Slow down for every event", ref all)) { o.SlowFor = all ? "all" : "launched"; MarkAnim(); }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Off (default): slow motion only for the events you launched (else the first event). v2 sims spawn many secondary impact events from debris; slowing for each makes very long clips.");
            ImGui.SameLine();
            ImGui.TextDisabled($"slow for: {string.Join(", ", clip.SlowMoments.Select(m => m.EventId))}");
            MsInput("Slow from (ms before start)", () => o.SlowLeadS, v => o.SlowLeadS = v);
            ImGui.SameLine();
            MsInput("Slow for (ms after start)", () => o.SlowSpanS, v => o.SlowSpanS = v);
            MsInput("Ramp to fast (ms)", () => o.RampS, v => o.RampS = v);
            ImGui.SameLine();
            double gap = o.GapVideoS;
            ImGui.SetNextItemWidth(90);
            if (ImGui.InputDouble("Quiet gaps take (video s)", ref gap, 0, 0, "%.3g")) { o.GapVideoS = Math.Max(0, gap); MarkAnim(); }
            ImGui.TextDisabled("Event start = predicted contact for projectiles, first Running frame otherwise. Edit any key below to switch to manual.");
        }
        else if (_anim.Preset == "mover")
        {
            DrawMoverControls();
        }
        else if (_anim.Preset == "constant" && _anim.Keys.Count > 0)
        {
            var k = _anim.Keys[0];
            RateSlider("Rate", () => k.Rate, v => k.Rate = v);
        }

        DrawRatePlot(clip);
        DrawKeyTable(clip);

        ImGui.SetNextItemWidth(90);
        ImGui.InputDouble("##fit", ref _animFitS, 0, 0, "%.3g");
        ImGui.SameLine();
        if (ImGui.Button("Fit to length (s)") && _animFitS > 0)
        {
            _anim.Keys = TimeCurve.ScaleToDuration(clip.StartSimS, clip.EndSimS, _anim.Keys, _animFitS, _anim.Easing);
            _anim.Preset = "manual";
            _animPresetChosen = true;
            MarkAnim();
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Multiply every key's rate by one factor so the clip lasts this long (holds keep their length). Switches to manual keys.");
    }

    private void DrawMoverControls()
    {
        var o = _anim.Mover;
        var m = _animMover;
        int mapping = (int)o.Mapping;
        ImGui.SetNextItemWidth(220);
        if (ImGui.Combo("Mapping##mv", ref mapping, new[] { "log: still..reference speed", "constant screen speed (1/speed)" }, 2)) { o.Mapping = (MoverMapping)mapping; MarkAnim(); }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("log: rate falls linearly in log-log from the fastest rate (still) to the slowest rate (reference speed). Target length solves the fastest rate.\n" +
                             "constant screen speed: rate = screen speed / fastest speed, clamped to [slowest, fastest], so the fastest thing always crosses the picture at the same pace. Target length solves the screen speed.\n" +
                             "A/B test requested by Jon, 10 Dec.");
        bool inverse = o.Mapping == MoverMapping.ConstantScreenSpeed;
        if (inverse)
        {
            ImGui.SameLine();
            if (o.TargetDurationS > 0)
                ImGui.TextDisabled(m != null && double.IsFinite(m.ScreenSpeedMs) ? $"screen speed solved: {m.ScreenSpeedMs:G3} m of sim per video s" : "");
            else
            {
                double scr = o.ScreenSpeedMs;
                ImGui.SetNextItemWidth(80);
                if (ImGui.InputDouble("Screen speed (m per video s)##mv", ref scr, 0, 0, "%.3g")) { o.ScreenSpeedMs = Math.Max(0, scr); MarkAnim(); }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Sim metres the fastest mover covers per second of video. 0 = slowest rate x reference speed (the reference speed plays at the slowest rate).");
                if (o.ScreenSpeedMs <= 0 && m != null && double.IsFinite(m.ScreenSpeedMs)) { ImGui.SameLine(); ImGui.TextDisabled($"using {m.ScreenSpeedMs:G3}"); }
            }
        }
        RateSlider("Slowest rate##mv", () => o.SlowRate, v => o.SlowRate = v);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Rate while the fastest mover is at or above the reference speed.");
        ImGui.SameLine();
        double tgt = o.TargetDurationS;
        ImGui.SetNextItemWidth(90);
        if (ImGui.InputDouble("Target length (s)##mv", ref tgt, 0, 0, "%.3g")) { o.TargetDurationS = Math.Max(0, tgt); MarkAnim(); }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(inverse
                ? "The screen speed is solved so the clip lasts this long; the slowest and fastest rates stay as set (so the impact can play faster than the slowest rate). 0 = use the screen speed as set."
                : "The fastest rate (when still) is solved so the clip lasts this long. 0 = use the fastest rate as set. The slowest rate is never changed to fit.");
        if (o.TargetDurationS <= 0 || inverse) RateSlider("Fastest rate##mv", () => o.FastRate, v => o.FastRate = v);
        else ImGui.TextDisabled($"Fastest rate (when still) solved: {TimeCurve.FormatRate(_animSolvedFast)}");

        double refS = o.ReferenceSpeedMs;
        ImGui.SetNextItemWidth(90);
        if (ImGui.InputDouble("Reference speed (m/s)##mv", ref refS, 0, 0, "%.4g")) { o.ReferenceSpeedMs = Math.Max(0, refS); MarkAnim(); }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip($"At or above this speed: the slowest rate (log mapping; for constant screen speed it sets the default screen speed). 0 = the launched projectile's speed, else {FastestMover.DefaultReferenceSpeedMs:0} m/s.");
        if (o.ReferenceSpeedMs <= 0 && m != null) { ImGui.SameLine(); ImGui.TextDisabled($"using {m.ReferenceSpeedMs:0.#} m/s"); }
        if (!inverse)
        {
            ImGui.SameLine();
            double still = o.StillSpeedMs;
            ImGui.SetNextItemWidth(70);
            if (ImGui.InputDouble("Still below (m/s)##mv", ref still, 0, 0, "%.3g")) { o.StillSpeedMs = Math.Max(0, still); MarkAnim(); }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip($"At or below this speed things count as still: the fastest rate. Between still and reference the rate falls linearly in log-log. 0 = reference / {FastestMover.AutoStillRatio:0}.");
            if (o.StillSpeedMs <= 0 && m != null) { ImGui.SameLine(); ImGui.TextDisabled($"using {m.StillSpeedMs:0.#} m/s"); }
        }

        double ramp = o.RampVideoS;
        ImGui.SetNextItemWidth(70);
        if (ImGui.InputDouble("Ramp (video s per x10)##mv", ref ramp, 0, 0, "%.3g")) { o.RampVideoS = Math.Max(0, ramp); MarkAnim(); }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Smoothing: the rate changes by at most x10 per this many seconds of video. Slow motion starts early enough to be fully slow when the fast thing appears and is never averaged away. 0 = follow every frame.");
        ImGui.SameLine();
        int minCells = o.MinCells;
        ImGui.SetNextItemWidth(70);
        if (ImGui.InputInt("Min cells##mv", ref minCells)) { o.MinCells = Math.Max(1, minCells); MarkAnim(); }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Outliers: a speed counts only if at least this many cells reach it (and at least the top-fraction of moving cells), or a body of at least this many cells has it.");
        ImGui.SameLine();
        double top = o.TopFraction * 100;
        ImGui.SetNextItemWidth(60);
        if (ImGui.InputDouble("Top %##mv", ref top, 0, 0, "%.3g")) { o.TopFraction = Math.Clamp(top / 100, 0, 1); MarkAnim(); }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Outliers: the speed reported is the one reached by this percentage of the moving cells (0.5 = the 99.5th percentile).");

        int src = Math.Max(0, Array.IndexOf(MoverSources, o.Source));
        ImGui.SetNextItemWidth(130);
        if (ImGui.Combo("Speed from##mv", ref src, new[] { "auto", "Speed overlay", "body velocities", "cell displacement" }, MoverSources.Length)) { o.Source = MoverSources[src]; MarkAnim(); }
        ImGui.SameLine();
        bool crop = o.CropOnly;
        if (ImGui.Checkbox("Only inside the frame##mv", ref crop)) { o.CropOnly = crop; MarkAnim(); }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Count only movers inside the framed (cropped) region; debris that has flown out of shot does not keep the clip slow.");
        ImGui.SameLine();
        ImGui.Checkbox("Speed line##mv", ref _animShowSpeed);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Draw the measured fastest-mover speed as a faint line on the rate plot (right-hand scale, m/s).");

        if (m != null)
        {
            var colour = m.Track.Source is MoverSource.SpeedOverlay or MoverSource.Bodies ? new Vector4(0.6f, 0.8f, 0.6f, 1f) : new Vector4(1f, 0.75f, 0.3f, 1f);
            ImGui.TextColored(colour, $"Speed from: {m.Track.Note}. Fastest seen {m.Track.MaxSpeedMs:0.#} m/s over {m.Track.Samples.Count} frames, {_anim.Keys.Count} keys.");
        }
        ImGui.TextDisabled("Keys are regenerated from the recording; edit any key below to switch to manual.");
    }

    private void RateSlider(string label, Func<double> get, Action<double> set)
    {
        float l = (float)Math.Log10(Math.Max(TimeCurve.MinRate, get()));
        ImGui.SetNextItemWidth(200);
        if (ImGui.SliderFloat(label, ref l, -6f, 3f, TimeCurve.FormatRate(Math.Pow(10, l))))
        {
            set(Math.Pow(10, l));
            MarkAnim();
        }
    }

    private void MsInput(string label, Func<double> get, Action<double> set)
    {
        double ms = get() * 1e3;
        ImGui.SetNextItemWidth(90);
        if (ImGui.InputDouble(label, ref ms, 0, 0, "%.4g")) { set(Math.Max(0, ms * 1e-3)); MarkAnim(); }
    }

    /// <summary>log10(rate) against video time, with event starts and the playhead. Click or drag to scrub.</summary>
    private void DrawRatePlot(AnimationClip clip)
    {
        var curve = clip.Curve;
        var dl = ImGui.GetWindowDrawList();
        var p = ImGui.GetCursorScreenPos();
        float w = Math.Max(200, ImGui.GetContentRegionAvail().X), h = 120;
        dl.AddRectFilled(p, p + new Vector2(w, h), Col(18, 18, 24));
        double D = Math.Max(1e-9, curve.DurationS);
        // Decades covering the curve, at least two.
        double lo = double.MaxValue, hi = double.MinValue;
        for (int i = 0; i <= 64; i++)
        {
            double r = curve.RateAt(curve.SimTimeAt(D * i / 64));
            lo = Math.Min(lo, Math.Log10(r)); hi = Math.Max(hi, Math.Log10(r));
        }
        foreach (var k in _anim.Keys) { lo = Math.Min(lo, Math.Log10(k.Rate)); hi = Math.Max(hi, Math.Log10(k.Rate)); }
        double lmin = Math.Floor(lo - 0.25), lmax = Math.Ceiling(hi + 0.25);
        if (lmax - lmin < 2) { lmin -= 1; lmax += 1; }
        float Y(double rate) => p.Y + h - 4 - (float)((Math.Clamp(Math.Log10(Math.Max(rate, 1e-12)), lmin, lmax) - lmin) / (lmax - lmin)) * (h - 8);
        float decadePx = (h - 8) / (float)(lmax - lmin);
        int every = Math.Max(1, (int)Math.Ceiling(16 / decadePx));
        for (int d = (int)lmin; d <= (int)lmax; d++)
        {
            float y = Y(Math.Pow(10, d));
            dl.AddLine(new Vector2(p.X, y), new Vector2(p.X + w, y), d == 0 ? Col(90, 90, 110) : Col(40, 40, 52));
            if ((d - (int)lmin) % every == 0) dl.AddText(new Vector2(p.X + 2, y - 14 < p.Y ? y + 1 : y - 14), Col(120, 120, 140), TimeCurve.FormatRate(Math.Pow(10, d)));
        }
        Vector2? prev = null;
        int n = (int)w;
        for (int i = 0; i <= n; i++)
        {
            double v = D * i / n;
            double r = curve.IsHolding(v) ? 1e-9 : curve.RateAt(curve.SimTimeAt(v));
            var c = AnimationRenderer.RateColour(curve.IsHolding(v) ? 0 : r);
            var pt = new Vector2(p.X + i, Y(r));
            if (prev is { } q) dl.AddLine(q, pt, Col(c.R, c.G, c.B), 2f);
            prev = pt;
        }
        if (_animMover is { } mv && _animShowSpeed && mv.Track.Samples.Count > 0)
            DrawSpeedLine(dl, p, w, h, curve, mv);
        foreach (var m in clip.Moments)
        {
            if (m.StartS < curve.StartSimS || m.StartS > curve.EndSimS) continue;
            float x = p.X + (float)(curve.VideoTimeAt(m.StartS) / D) * w;
            dl.AddLine(new Vector2(x, p.Y), new Vector2(x, p.Y + h), Col(255, 220, 90, 160));
        }
        bool manyKeys = _anim.Keys.Count > 40; // the mover preset makes one per recorded frame: dots would hide the curve
        foreach (var k in _anim.Keys)
        {
            if (k.SimTimeS < curve.StartSimS || k.SimTimeS > curve.EndSimS) continue;
            float x = p.X + (float)(curve.VideoTimeAt(k.SimTimeS) / D) * w;
            dl.AddCircleFilled(new Vector2(x, Y(k.Rate)), manyKeys ? 1.5f : 3.5f, Col(240, 240, 255, manyKeys ? 120 : 255));
        }
        float px = p.X + (float)(_animVideoT / D) * w;
        dl.AddLine(new Vector2(px, p.Y), new Vector2(px, p.Y + h), Col(255, 255, 255), 1.5f);
        ImGui.InvisibleButton("##rateplot", new Vector2(w, h));
        if (ImGui.IsItemActive())
        {
            _animVideoT = Math.Clamp((ImGui.GetMousePos().X - p.X) / w, 0, 1) * D;
            _animPlaying = false;
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Rate (log scale) against video time. Dots are keys, yellow lines event starts. Click or drag to scrub." +
                             (_animMover != null && _animShowSpeed ? "\nFaint blue: fastest-mover speed (log scale between the still and reference guides)." : ""));
    }

    /// <summary>The measured fastest-mover speed (log scale, right-hand labels) as a faint line over the rate plot.</summary>
    private void DrawSpeedLine(ImDrawListPtr dl, Vector2 p, float w, float h, TimeCurve curve, FastestMover.Result mv)
    {
        double D = Math.Max(1e-9, curve.DurationS);
        double still = Math.Max(1e-6, mv.StillSpeedMs);
        double top = Math.Max(Math.Max(mv.ReferenceSpeedMs, mv.Track.MaxSpeedMs), still * 10);
        double smin = Math.Floor(Math.Log10(still)), smax = Math.Ceiling(Math.Log10(top));
        float Y(double speed) => p.Y + h - 4 - (float)((Math.Clamp(Math.Log10(Math.Max(speed, 1e-12)), smin, smax) - smin) / (smax - smin)) * (h - 8);
        uint line = Col(120, 200, 255, 110);
        Vector2? prev = null;
        foreach (var s in mv.Track.Samples)
        {
            if (s.SimTimeS < curve.StartSimS || s.SimTimeS > curve.EndSimS) continue;
            var pt = new Vector2(p.X + (float)(curve.VideoTimeAt(s.SimTimeS) / D) * w, Y(s.SpeedMs));
            if (prev is { } q) dl.AddLine(q, pt, line, 1f);
            prev = pt;
        }
        // Reference and still speeds as dotted guides, labelled on the right.
        uint guide = Col(120, 200, 255, 60);
        var guides = _anim.Mover.Mapping == MoverMapping.ConstantScreenSpeed
            ? new[] { (mv.ReferenceSpeedMs, $"{mv.ReferenceSpeedMs:0.#} m/s ref") }
            : new[] { (mv.ReferenceSpeedMs, $"{mv.ReferenceSpeedMs:0.#} m/s ref"), (still, $"{still:0.###} m/s still") };
        foreach (var (speed, label) in guides)
        {
            float y = Y(speed);
            for (float x = p.X; x < p.X + w; x += 8) dl.AddLine(new Vector2(x, y), new Vector2(Math.Min(x + 4, p.X + w), y), guide);
            var size = ImGui.CalcTextSize(label);
            dl.AddText(new Vector2(p.X + w - size.X - 3, Math.Clamp(y - size.Y - 1, p.Y, p.Y + h - size.Y)), Col(120, 200, 255, 150), label);
        }
    }

    private void DrawKeyTable(AnimationClip clip)
    {
        int remove = -1;
        bool edited = false;
        if (ImGui.BeginTable("animkeys", 5, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.ScrollY,
                new Vector2(0, Math.Min(220, 26 * (_anim.Keys.Count + 1) + 8))))
        {
            ImGui.TableSetupColumn("sim t (ms)", ImGuiTableColumnFlags.WidthStretch, 1f);
            ImGui.TableSetupColumn("rate", ImGuiTableColumnFlags.WidthStretch, 1.6f);
            ImGui.TableSetupColumn("hold (video s)", ImGuiTableColumnFlags.WidthStretch, 0.8f);
            ImGui.TableSetupColumn("label", ImGuiTableColumnFlags.WidthStretch, 1f);
            ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, 24);
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableHeadersRow();
            for (int i = 0; i < _anim.Keys.Count; i++)
            {
                var k = _anim.Keys[i];
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                double ms = k.SimTimeS * 1e3;
                ImGui.SetNextItemWidth(-1);
                // Applied when the field loses focus: keys re-sort by time, which would move the row while typing.
                if (ImGui.InputDouble($"##kt{i}", ref ms, 0, 0, "%.5g")) _pendingKeyTime = (i, ms);
                if (ImGui.IsItemDeactivatedAfterEdit() && _pendingKeyTime is { } pk && pk.Index == i)
                {
                    k.SimTimeS = pk.Ms * 1e-3;
                    _pendingKeyTime = null;
                    edited = true;
                }
                ImGui.TableNextColumn();
                float l = (float)Math.Log10(k.Rate);
                ImGui.SetNextItemWidth(-1);
                if (ImGui.SliderFloat($"##kr{i}", ref l, -6f, 3f, TimeCurve.FormatRate(Math.Pow(10, l)))) { k.Rate = Math.Pow(10, l); edited = true; }
                ImGui.TableNextColumn();
                double hold = k.HoldS;
                ImGui.SetNextItemWidth(-1);
                if (ImGui.InputDouble($"##kh{i}", ref hold, 0, 0, "%.3g")) { k.HoldS = Math.Max(0, hold); edited = true; }
                ImGui.TableNextColumn();
                string lab = k.Label ?? "";
                ImGui.SetNextItemWidth(-1);
                if (ImGui.InputText($"##kl{i}", ref lab, 64)) { k.Label = lab.Length == 0 ? null : lab; edited = true; }
                ImGui.TableNextColumn();
                if (ImGui.SmallButton($"x##kd{i}")) remove = i;
            }
            ImGui.EndTable();
        }
        if (remove >= 0) { _anim.Keys.RemoveAt(remove); edited = true; }
        if (ImGui.Button("Add key at playhead"))
        {
            var info = _animRenderer!.Info(_animVideoT);
            _anim.Keys.Add(new RateKey(info.SimTimeS, Math.Max(info.Rate, TimeCurve.MinRate)));
            edited = true;
        }
        ImGui.SameLine();
        if (ImGui.Button("Hold 1 s at playhead"))
        {
            var info = _animRenderer!.Info(_animVideoT);
            _anim.Keys.Add(new RateKey(info.SimTimeS, Math.Max(clip.Curve.RateAt(info.SimTimeS), TimeCurve.MinRate), 1.0, "hold"));
            edited = true;
        }
        if (edited)
        {
            _anim.Preset = "manual";
            _animPresetChosen = true;
            MarkAnim();
        }
    }

    // ----------------------------------------------------------------- look

    private void DrawAnimLook()
    {
        var r = _anim.Render;
        var fx = r.Effects;
        if (ImGui.Checkbox("Use the main view's overlay", ref _animOverlayFromView)) MarkAnim();
        if (!_animOverlayFromView)
        {
            int ov = (int)r.Overlay;
            var names = AllOverlays.Where(k => k != OverlayKind.ChunkDebug).Select(k => k.ToString()).ToArray();
            var kinds = AllOverlays.Where(k => k != OverlayKind.ChunkDebug).ToArray();
            int idx = Math.Max(0, Array.IndexOf(kinds, r.Overlay));
            ImGui.SetNextItemWidth(160);
            if (ImGui.Combo("Overlay", ref idx, names, names.Length)) { r.Overlay = kinds[idx]; MarkAnim(); }
            if (r.Overlay == OverlayKind.Game)
            {
                int gm = (int)r.GasColour;
                ImGui.SetNextItemWidth(160);
                if (ImGui.Combo("Gas colour##anim", ref gm, GasColourNames, GasColourNames.Length)) { r.GasColour = (GasColourMode)gm; MarkAnim(); }
            }
        }
        else ImGui.TextDisabled($"Overlay: {r.Overlay}{(r.Overlay == OverlayKind.Game ? ", gas " + GasColourLabel(r.GasColour) : "")} (from the View panel)");
        int interp = (int)r.Interpolation;
        ImGui.SetNextItemWidth(160);
        if (ImGui.Combo("Between recorded frames", ref interp, new[] { "hold", "blend", "nearest" }, 3)) { r.Interpolation = (FrameInterpolation)interp; MarkAnim(); }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Hold shows the last recorded frame (exactly what was recorded); blend cross-fades cells and moves bodies smoothly; nearest snaps.");
        int crop = (int)r.Crop;
        ImGui.SetNextItemWidth(160);
        if (ImGui.Combo("Framing", ref crop, FramingNames, FramingNames.Length))
        {
            r.Crop = (CropMode)crop;
            if (r.Crop == CropMode.View) r.CaptureView(CurrentViewCells());
            MarkAnim();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("whole grid: everything; around the events: the event outlines, projectile paths and changed cells plus a margin;\n" +
                             "manual: a cell rectangle; whole ship: the ship's solid and liquid cells plus a small margin;\n" +
                             "current view: what the main view shows now (pan and zoom), stored as a cell rectangle;\n" +
                             "zoom to event: starts on the whole ship, zooms in close following the incoming shot, then tracks the most\n" +
                             "energetic moving debris through the impact, and zooms back out to the whole ship once things settle.");
        if (r.Crop == CropMode.View)
        {
            ImGui.TextDisabled($"view cells x {r.CropX}, y {r.CropY}, {r.CropW} x {r.CropH}");
            ImGui.SameLine();
            if (ImGui.SmallButton("Capture current view")) { r.CaptureView(CurrentViewCells()); MarkAnim(); }
        }
        else if (r.Crop == CropMode.Ship)
        {
            float m = (float)r.ShipMargin;
            ImGui.SetNextItemWidth(160);
            if (ImGui.SliderFloat("Margin##ship", ref m, 0f, 0.5f, "%.2f")) { r.ShipMargin = m; MarkAnim(); }
        }
        else if (r.Crop == CropMode.Manual)
        {
            int[] v = { r.CropX, r.CropY, r.CropW, r.CropH };
            ImGui.SetNextItemWidth(260);
            if (ImGui.InputInt4("x y w h", ref v[0])) { r.CropX = v[0]; r.CropY = v[1]; r.CropW = v[2]; r.CropH = v[3]; MarkAnim(); }
        }
        else if (r.Crop == CropMode.ZoomToEvent)
        {
            float m = (float)r.ShipMargin, zc = (float)AnimationRenderOptions.ClampCloseness(r.ZoomCloseness);
            ImGui.SetNextItemWidth(160);
            if (ImGui.SliderFloat("Zoom closeness##zoom", ref zc, (float)AnimationRenderOptions.MinZoomCloseness, (float)AnimationRenderOptions.MaxZoomCloseness,
                    "x%.1f", ImGuiSliderFlags.Logarithmic))
            { r.ZoomCloseness = AnimationRenderOptions.ClampCloseness(zc); MarkAnim(); }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip($"How much closer the close-up is than the whole-ship shot (x{AnimationRenderOptions.DefaultZoomCloseness:0} by default).\n" +
                                 "Lower = wider close-up, higher = tighter on the shot and the flying debris. Ctrl+click to type a value.");
            ImGui.SetNextItemWidth(160);
            if (ImGui.SliderFloat("Ship margin##zoom", ref m, 0f, 0.5f, "%.2f")) { r.ShipMargin = m; MarkAnim(); }
            if (_animClip != null && _animClip.MovingCamera) ImGui.TextDisabled("camera: " + _animClip.Zoom());
        }
        else if (r.Crop == CropMode.Event)
        {
            float m = (float)r.CropMargin;
            ImGui.SetNextItemWidth(160);
            if (ImGui.SliderFloat("Margin", ref m, 0f, 2f, "%.2f")) { r.CropMargin = m; MarkAnim(); }
        }
        ImGui.Separator();
        bool ch = false;
        ch |= Toggle("Rate readout", fx.RateReadout, v => fx.RateReadout = v);
        ImGui.SameLine(); ch |= Toggle("Dial", fx.Dial, v => fx.Dial = v);
        ImGui.SameLine(); ch |= Toggle("Scrub bar", fx.ScrubBar, v => fx.ScrubBar = v);
        ImGui.SameLine(); ch |= Toggle("Title", fx.Title, v => fx.Title = v);
        ch |= Toggle("Trails", fx.Trails, v => fx.Trails = v);
        ImGui.SameLine(); ch |= Toggle("Slow-mo tint", fx.SlowMoTint, v => fx.SlowMoTint = v);
        ImGui.SameLine(); ch |= Toggle("Event outlines", fx.EventOutlines, v => fx.EventOutlines = v);
        ch |= Toggle("Bodies", fx.Bodies, v => fx.Bodies = v);
        ImGui.SameLine(); ch |= Toggle("Projectiles (predicted)", fx.Projectiles, v => fx.Projectiles = v);
        float sh = (float)fx.TrailShutterS, ts = (float)fx.TintStrength;
        ImGui.SetNextItemWidth(160);
        if (ImGui.SliderFloat("Trail shutter (video s)", ref sh, 0.02f, 1.5f, "%.2f")) { fx.TrailShutterS = sh; ch = true; }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Trails cover rate × this much sim time: short and crisp in slow motion, long streaks when fast. Also smears the dial's hands.");
        ImGui.SetNextItemWidth(160);
        if (ImGui.SliderFloat("Tint strength", ref ts, 0f, 1f, "%.2f")) { fx.TintStrength = ts; ch = true; }
        if (ch) MarkAnim();
    }

    /// <summary>Framing combo labels, in <see cref="CropMode"/> order.</summary>
    private static readonly string[] FramingNames = { "whole grid", "around the events", "manual (cells)", "whole ship", "current view", "zoom to event" };

    /// <summary>The cells the main view shows right now (its pan and zoom), clamped to the grid.</summary>
    private (int X, int Y, int W, int H) CurrentViewCells()
    {
        var d = Dest;
        var g = ViewGrid;
        return AnimationRenderOptions.VisibleCells(d.X, d.Y, d.Z, d.W, Width, Height, g.Width, g.Height);
    }

    private static bool Toggle(string label, bool value, Action<bool> set)
    {
        if (!ImGui.Checkbox(label, ref value)) return false;
        set(value);
        return true;
    }

    // --------------------------------------------------------------- export

    private void DrawAnimExport(AnimationClip clip)
    {
        var r = _anim.Render;
        var o = _anim.Output;
        int res = _animResPreset;
        ImGui.SetNextItemWidth(160);
        if (ImGui.Combo("Resolution", ref res, Resolutions.Select(x => x.Label).ToArray(), Resolutions.Length))
        {
            _animResPreset = res;
            if (Resolutions[res].W > 0) { r.Width = Resolutions[res].W; r.Height = Resolutions[res].H; }
            MarkAnim();
        }
        if (Resolutions[_animResPreset].W == 0)
        {
            int[] wh = { r.Width, r.Height };
            ImGui.SameLine();
            ImGui.SetNextItemWidth(140);
            if (ImGui.InputInt2("w h", ref wh[0])) { r.Width = wh[0]; r.Height = wh[1]; MarkAnim(); }
        }
        ImGui.SameLine();
        int fps = r.Fps;
        if (ImGui.RadioButton("30 fps", fps == 30)) { r.Fps = 30; MarkAnim(); }
        ImGui.SameLine();
        if (ImGui.RadioButton("60 fps", fps == 60)) { r.Fps = 60; MarkAnim(); }

        string folder = o.Folder;
        ImGui.SetNextItemWidth(Math.Max(200, ImGui.GetContentRegionAvail().X - 140));
        if (ImGui.InputTextWithHint("Folder", "default: ~/SandSimAnimations/<name>-<time>", ref folder, 512)) o.Folder = folder;
        string name = _anim.Name;
        ImGui.SetNextItemWidth(200);
        if (ImGui.InputText("Name", ref name, 128)) { _anim.Name = name; MarkAnim(); }
        bool mp4 = o.Mp4, gif = o.Gif, keep = o.KeepPngs;
        if (ImGui.Checkbox("MP4", ref mp4)) o.Mp4 = mp4;
        ImGui.SameLine();
        if (ImGui.Checkbox("GIF", ref gif)) o.Gif = gif;
        if (o.Gif)
        {
            ImGui.SameLine();
            int gw = o.GifWidth;
            ImGui.SetNextItemWidth(90);
            if (ImGui.InputInt("GIF width", ref gw)) o.GifWidth = Math.Max(64, gw);
        }
        ImGui.SameLine();
        if (ImGui.Checkbox("Keep PNG sequence", ref keep)) o.KeepPngs = keep;
        string ff = AnimationExporter.ResolveFfmpeg(o.Ffmpeg);
        ImGui.TextDisabled($"ffmpeg: {ff}    {clip.Curve.FrameCount(r.Fps)} frames at {r.Width} x {r.Height}");

        bool running = _animExport is { IsCompleted: false };
        if (running)
        {
            ImGui.ProgressBar((float)_animProgress.Fraction, new Vector2(Math.Max(100, ImGui.GetContentRegionAvail().X - 90), 0),
                $"{_animProgress.Phase} {_animProgress.Done}/{_animProgress.Total}");
            ImGui.SameLine();
            if (ImGui.Button("Cancel")) _animCancel?.Cancel();
        }
        else if (ImGui.Button("Export##Btn"))
        {
            StartExport(clip);
        }
        if (_animMessage.Length > 0) ImGui.TextWrapped(_animMessage);
    }

    private void StartExport(AnimationClip clip)
    {
        var spec = _anim.Clone();
        var frames = clip.Frames;
        var exportClip = new AnimationClip(spec, frames, clip.Tracks, _animLaunched);
        string folder = spec.ResolveOutputFolder(DateTime.Now);
        _animCancel = new CancellationTokenSource();
        _animMessage = $"Exporting to {folder} ...";
        _animExport = AnimationExporter.RunAsync(exportClip, ViewMaterials, ViewPhases, folder, _animProgress, _animCancel.Token);
    }

    private void PollExport()
    {
        if (_animExport is not { IsCompleted: true } t) return;
        _animExport = null;
        _animMessage = t.IsCompletedSuccessfully ? t.Result.ToString() : "Export failed: " + t.Exception?.GetBaseException().Message;
        // Remembered for Save package (videos of the live recording only; a package's own export isn't re-packed).
        if (t.IsCompletedSuccessfully && _pkg == null) _animLastExport = t.Result;
    }

    // ----------------------------------------------------------- spec file

    private void DrawAnimSpecFileRow()
    {
        ImGui.Separator();
        ImGui.SetNextItemWidth(Math.Max(200, ImGui.GetContentRegionAvail().X - 170));
        ImGui.InputText("##animspec", ref _animSpecPath, 512);
        ImGui.SameLine();
        if (ImGui.Button("Save spec"))
        {
            try { _anim.Save(_animSpecPath); _animMessage = "Saved " + _animSpecPath; }
            catch (Exception e) { _animMessage = "Save failed: " + e.Message; }
        }
        ImGui.SameLine();
        if (ImGui.Button("Load spec"))
        {
            try
            {
                _anim = AnimationSpec.Load(_animSpecPath);
                _animPresetChosen = true; // the file's preset wins
                _animOverlayFromView = false;
                _animResPreset = Math.Max(0, Array.FindIndex(Resolutions, x => x.W == _anim.Render.Width && x.H == _anim.Render.Height));
                if (Resolutions[_animResPreset].W != _anim.Render.Width) _animResPreset = Resolutions.Length - 1;
                MarkAnim();
                _animMessage = "Loaded " + _animSpecPath + (_anim.Preset is "auto" or "mover" ? $" ({_anim.Preset} preset: keys are regenerated for this recording)" : "");
            }
            catch (Exception e) { _animMessage = "Load failed: " + e.Message; }
        }
        ImGui.TextDisabled("The spec (events, range, keys, look, output) is plain JSON. Exports also write animation.json and timing.csv next to the video.");
        ImGui.Separator();
        if (ViewingPackage)
            ImGui.TextColored(new Vector4(1f, 0.47f, 0.86f, 1f), $"Animating package {Path.GetFileName(_pkgFile)} (read-only). Close it in the Event timeline window to return to the live recording.");
        else
        {
            ImGui.BeginDisabled(PackageBusy);
            if (ImGui.Button("Save package...")) StartSavePackage();
            ImGui.EndDisabled();
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip($"Save the recording, its setup, this spec and the last export's video as one package:\n{_pkgPath}\n(the path is set in the Event timeline window).");
            ImGui.SameLine();
            ImGui.TextDisabled(Path.GetFileName(_pkgPath));
        }
        if (_pkgMessage.Length > 0) ImGui.TextWrapped(_pkgMessage);
    }
}
