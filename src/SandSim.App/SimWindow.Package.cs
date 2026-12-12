using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using ImGuiNET;
using SandSim.Core.Harness;
using SandSim.Workbench;
using SandSim.Workbench.Animation;
using SandSim.Workbench.Packages;

namespace SandSim.App;

/// <summary>
/// Packages (.sandpack): save the current recording + setup + animation spec, or load one as a read-only view. While a
/// package is open the Event timeline, the viewport and the Animation window show its frames; the live sim keeps its
/// own state and is never stepped, loaded or paused by anything here.
/// </summary>
public partial class SimWindow
{
    private SimPackage? _pkg;
    private TimelineFrame[]? _pkgFrames;
    private string? _pkgFile;
    private string _pkgPath = DefaultPackagePath();
    private string _pkgMessage = "";
    private Task<string>? _pkgSave;
    private Task<SimPackage>? _pkgLoad;
    private string? _pkgLoadPath;
    private MaterialPhaseTable? _pkgPhases;
    private ExportResult? _animLastExport;

    private static string DefaultPackagePath()
    {
        const string shots = "/workspace/sand-sim-workbench-shots/packages";
        string dir = Directory.Exists(Path.GetDirectoryName(shots)) ? shots
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) is { Length: > 0 } h ? h : ".", "SandSimPackages");
        return Path.Combine(dir, "recording" + SimPackage.Extension);
    }

    /// <summary>True while a loaded package (not the live session) is being viewed.</summary>
    private bool ViewingPackage => _pkg != null;

    private GridInfo ViewGrid => _pkg?.Grid ?? _sim.Grid;
    private IReadOnlyList<MaterialInfo> ViewMaterials => _pkg?.Materials ?? _sim.Materials;
    private IReadOnlyList<ProjectileTrack> ViewTracks => _pkg?.Tracks ?? _session.Tracks;
    private int[] ViewLaunchedEventIds => _pkg?.LaunchedEventIds ?? _session.LaunchedEventIds;

    private MaterialPhaseTable ViewPhases
    {
        get
        {
            if (_pkg == null) return Phases;
            return _pkgPhases ??= MaterialPhaseTable.For(_pkg.Manifest.Model is { } m ? _session.Catalog.Find(m) : null, _pkg.Materials);
        }
    }

    private void PollPackageTasks()
    {
        if (_pkgSave is { IsCompleted: true } s)
        {
            _pkgSave = null;
            _pkgMessage = s.IsCompletedSuccessfully ? s.Result : "Save failed: " + s.Exception?.GetBaseException().Message;
        }
        if (_pkgLoad is { IsCompleted: true } l)
        {
            _pkgLoad = null;
            if (l.IsCompletedSuccessfully) OpenPackage(l.Result, _pkgLoadPath!);
            else _pkgMessage = "Load failed: " + l.Exception?.GetBaseException().Message;
        }
        if (_pkgReplay is { IsCompleted: true } r)
        {
            _pkgReplay = null;
            _pkgMessage = r.IsCompletedSuccessfully ? r.Result : "Replay failed: " + r.Exception?.GetBaseException().Message;
        }
    }

    private Task<string>? _pkgReplay;

    private bool PackageBusy => _pkgSave is { IsCompleted: false } || _pkgLoad is { IsCompleted: false } || _pkgReplay is { IsCompleted: false };

    /// <summary>
    /// Close the open package and play its journal into the live sim (model, scene, then every step, brush stamp and
    /// launch in order), then compare the end state with the package's final state. Pause stops it.
    /// </summary>
    private void StartReplayPackage()
    {
        if (_pkg?.Journal is not { } journal) return;
        var final = _pkg.FinalFrame;
        string name = Path.GetFileName(_pkgFile) ?? "package";
        ClosePackage();
        _pkgMessage = $"Replaying {name}: {journal.Summary()} ... (Pause stops it)";
        _pkgReplay = Task.Run(async () =>
        {
            var res = await _session.Replay(journal).ConfigureAwait(false);
            string check = "";
            if (final != null && res.Ok)
            {
                var now = await _session.CaptureState().ConfigureAwait(false);
                var diffs = SimPackage.Compare(new[] { final }, new[] { now.Frame }, 3);
                check = diffs.Count == 0 ? " The end state matches the package's final state bit for bit." : " The end state DIFFERS from the package's: " + string.Join("; ", diffs);
            }
            return $"Replay of {name} {(res.Ok ? "done" : "stopped")}: {res.Steps} steps, {res.Stamps} brush stamps, {res.Launches} launches to t = {res.SimTimeS:G6} s " +
                   $"in {res.WallS:F1} s.{check}{(res.Notes.Count > 0 ? " Notes: " + string.Join("; ", res.Notes) : "")}";
        });
    }

    /// <summary>Save the live recording (never a loaded package's) with the Animation window's spec and the last export's videos.</summary>
    private void StartSavePackage()
    {
        if (ViewingPackage) { _pkgMessage = "Close the package first: Save package saves the live recording."; return; }
        if (!_sim.HasSim) { _pkgMessage = "No sim loaded."; return; }
        string path = _pkgPath.Trim();
        if (path.Length == 0) return;
        if (!path.EndsWith(SimPackage.Extension, StringComparison.OrdinalIgnoreCase)) path += SimPackage.Extension;
        _pkgPath = path;
        // Snapshot everything on the UI thread (immutable frames array, a clone of the spec), write on a worker.
        bool withAnim = _anim.Keys.Count > 0 || _animPresetChosen;
        var spec = withAnim ? _anim.Clone() : null;
        var attach = new List<(string, string)>();
        if (_animLastExport is { Ok: true } ex)
        {
            if (ex.Mp4Path != null && File.Exists(ex.Mp4Path)) attach.Add((Path.GetFileName(ex.Mp4Path), ex.Mp4Path));
            if (ex.GifPath != null && File.Exists(ex.GifPath)) attach.Add((Path.GetFileName(ex.GifPath), ex.GifPath));
        }
        double stepDt = _stepDt;
        _pkgMessage = $"Saving to {path} (waiting for the sim thread to capture the state) ...";
        // The live state and the journal are captured together on the sim thread (queued behind running work), the
        // timeline and setup are read here, and the file is written on a worker.
        var capture = _session.CaptureState();
        _pkgSave = Task.Run(async () =>
        {
            var state = await capture.ConfigureAwait(false);
            var pkg = SimPackage.FromSession(_session, spec, attach, stepDt, state: state);
            pkg.Save(path);
            long size = new FileInfo(path).Length;
            string journal = pkg.Journal != null ? $", journal ({pkg.Journal.Summary()})" : "";
            return $"Saved {path} ({size / (1024.0 * 1024.0):0.0} MB): {pkg.Frames.Count} frames, final state at t = {state.Frame.SimTime:G6} s{journal}" +
                   $"{(spec != null ? ", animation spec" : "")}{(attach.Count > 0 ? ", " + string.Join(", ", attach.Select(a => a.Item1)) : "")}.";
        });
    }

    private void StartLoadPackage()
    {
        string path = _pkgPath.Trim();
        if (!File.Exists(path)) { _pkgMessage = "No such file: " + path; return; }
        _pkgLoadPath = path;
        _pkgMessage = "Loading " + path + " ...";
        _pkgLoad = Task.Run(() => SimPackage.Load(path));
    }

    private void OpenPackage(SimPackage pkg, string path)
    {
        _pkg = pkg;
        // A session with no event recording (e.g. painting and Play only) shows its final state as its one frame.
        _pkgFrames = pkg.Frames.Count == 0 && pkg.FinalFrame != null ? new[] { pkg.FinalFrame } : pkg.Frames as TimelineFrame[] ?? pkg.Frames.ToArray();
        _pkgFile = path;
        _pkgPhases = null;
        _phaseTracker.Reset();
        _timelineIndex = 0;
        _timelinePlaying = false;
        _viewingTimeline = true;
        _viewEventId = 0;
        _selectedCell = null;
        var g = pkg.Grid;
        if (g.Width > 0 && g.Height > 0 && (_framebuffer.Width != g.Width || _framebuffer.Height != g.Height))
        {
            _framebuffer = new SimFramebuffer(g.Width, g.Height);
            ResetView();
        }
        _field = new float[Math.Max(1, g.CellCount)];
        if (!IsOverlayAvailable(_overlay)) _overlay = OverlayKind.Material;
        string anim = "";
        if (pkg.Animation != null)
        {
            _anim = pkg.Animation.Clone();
            _animPresetChosen = true;
            _animOverlayFromView = false;
            _animResPreset = Math.Max(0, Array.FindIndex(Resolutions, x => x.W == _anim.Render.Width && x.H == _anim.Render.Height));
            if (Resolutions[_animResPreset].W != _anim.Render.Width) _animResPreset = Resolutions.Length - 1;
            anim = $"; animation spec '{_anim.Name}' loaded into the Animation window";
        }
        MarkAnim();
        _pkgMessage = $"Viewing {Path.GetFileName(path)}: {pkg.Frames.Count} frames{anim}. Read-only; the live sim is untouched.";
    }

    private void ClosePackage()
    {
        if (_pkg == null) return;
        _pkg = null;
        _pkgFrames = null;
        _pkgFile = null;
        _pkgPhases = null;
        _phaseTracker.Reset();
        _timelineIndex = 0;
        _selectedCell = null;
        var g = _sim.Grid;
        if (g.Width > 0 && g.Height > 0 && (_framebuffer.Width != g.Width || _framebuffer.Height != g.Height))
        {
            _framebuffer = new SimFramebuffer(g.Width, g.Height);
            ResetView();
        }
        _field = new float[Math.Max(1, g.CellCount)];
        MarkAnim();
        GoLive();
        _pkgMessage = "Package closed: back to the live sim.";
    }

    /// <summary>Save / load row and, while a package is open, what it was recorded with.</summary>
    private void DrawPackageRow()
    {
        PollPackageTasks();
        ImGui.SetNextItemWidth(Math.Max(160, ImGui.GetContentRegionAvail().X - 250));
        ImGui.InputText("##pkgpath", ref _pkgPath, 512);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Package file (.sandpack). Save writes the live recording here; Load opens this file read-only.");
        ImGui.SameLine();
        ImGui.BeginDisabled(PackageBusy || ViewingPackage);
        if (ImGui.Button("Save package...")) StartSavePackage();
        ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("One file with the setup (model + commit, scene, settings, launches), every recorded frame exactly as recorded,\nthe Animation window's spec and the last exported MP4/GIF. Reads only; the sim keeps running.");
        ImGui.SameLine();
        ImGui.BeginDisabled(PackageBusy);
        if (ImGui.Button("Load package...")) StartLoadPackage();
        ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Open a package as a read-only recording: scrub it here, animate it in the Animation window.\nThe live sim is not stepped, loaded or changed; Close package returns to it.");
        if (_pkgMessage.Length > 0) ImGui.TextWrapped(_pkgMessage);

        if (_pkg is { } p)
        {
            var m = p.Manifest;
            var pink = new Vector4(1f, 0.47f, 0.86f, 1f);
            ImGui.TextColored(pink, $"PACKAGE (read-only): {Path.GetFileName(_pkgFile)}");
            ImGui.SameLine();
            if (ImGui.SmallButton("Close package")) { ClosePackage(); return; }
            string commit = m.ModelCommit is { Length: > 7 } c ? c[..7] : m.ModelCommit ?? "?";
            ImGui.Text($"Model: {m.ModelDisplayName ?? m.Model ?? "?"} @ {commit}{(m.ModelSource != null ? " (" + m.ModelSource + ")" : "")}");
            ImGui.Text($"Scene: {m.SceneKey ?? m.SceneId ?? "?"}   grid {p.Grid.Width} x {p.Grid.Height} @ {p.Grid.CellSizeM * 100:0.##} cm");
            ImGui.TextDisabled($"Saved {m.SavedUtc.ToLocalTime():yyyy-MM-dd HH:mm} by workbench {m.WorkbenchCommit ?? "?"}{(m.WorkbenchDirty == true ? " (uncommitted changes)" : "")}; " +
                               $"event frame step {m.Settings.EventFrameStepS * 1000:G4} ms, approach {m.Settings.ApproachCellsPerFrame:G3} cells/frame, impact span {(m.Settings.ImpactFineSpanS is double isp ? $"{isp * 1e3:G3} ms" : "n/a (older package)")}{(m.Settings.AdaptiveStep ? $", adaptive {m.Settings.AdaptiveFineStepS * 1000:G3} ms" : "")}");
            foreach (var l in m.Launches)
                ImGui.TextDisabled($"Launch: event {l.EventId} {l.Kind} '{l.Name}' at t = {l.SimTimeS:G6} s");
            if (!string.IsNullOrWhiteSpace(m.Note)) PlainTextDisabled("Note: " + m.Note);
            if (p.Journal != null)
            {
                PlainTextDisabled("Journal: " + p.Journal.Summary() + (p.FinalFrame != null ? $"; final state at t = {p.FinalFrame.SimTime:G6} s" : ""));
                ImGui.BeginDisabled(PackageBusy);
                if (ImGui.SmallButton("Replay in live sim")) StartReplayPackage();
                ImGui.EndDisabled();
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    PlainTooltip("Close the package and play its journal into the live sim: load the recorded model and scene, then apply every\n" +
                                 "step, brush stamp (Paint, Heat, Erase, Spark) and launch in the recorded order with the recorded step sizes.\n" +
                                 "The end state is compared with the package's final state. Pause stops the replay. The current live state is replaced.");
            }
            if (_session.Snapshot.Model?.Name is { } live && m.Model != null && !string.Equals(live, m.Model, StringComparison.OrdinalIgnoreCase))
                ImGui.TextDisabled($"(The live sim is running {live}; tooltips' units come from it.)");
        }
    }
}
