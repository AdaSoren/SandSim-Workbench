using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SandSim.Core.Harness;

namespace SandSim.Workbench;

/// <summary>
/// Owns the loaded model and runs ALL model code on one dedicated sim thread
/// (the contract says harness methods are called from one thread). The UI posts
/// requests, which run in order, and reads <see cref="Snapshot"/>, which the sim
/// thread replaces after every request and at most every PublishInterval while
/// playing. Nothing on the UI side ever waits for the sim.
///
/// Model code can't be cancelled: a step or event that takes minutes holds the
/// sim thread for minutes. Requests made meanwhile queue up behind it.
/// </summary>
public sealed class SimSession : IDisposable
{
    private readonly ModelCatalog _catalog;
    private readonly IReadOnlyList<WorkbenchScene> _neutralScenes;
    private readonly IReadOnlyList<SceneSpec> _officialScenes;
    private readonly ConcurrentQueue<Request> _queue = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _thread;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly object _auditLock = new();
    private readonly List<AuditTotals> _auditLog = new();
    private volatile bool _stop;

    // Sim-thread state.
    private LoadedModel? _model;
    private List<SceneEntry> _scenes = new();
    private string? _sceneKey;
    private ScenarioPlayer? _scenario;
    private StepResult _lastStep;
    private double _lastStepWall;
    private int _loadGeneration;
    private long _version;
    private string _status = "";
    private (int Id, EventFrameWhich Which, int EventCount)? _frameCacheKey;
    private FrameSnapshot? _frameCache;
    private readonly MaterialMassTracker _materialMass = new();
    private readonly StepCounterRecorder _counters;

    // Hardware counter settings (UI writes, sim thread applies; opening happens on the sim thread).
    private volatile bool _countersEnabled;
    private volatile int _counterScope;
    private volatile bool _countersOnlyDuringSteps;
    private volatile bool _countersClear;

    // Shared settings (UI writes, sim thread reads).
    private volatile bool _playing;
    private volatile bool _playToEnd;
    private double _playToEndMaxSimS = DefaultPlayToEndMaxSimS;
    private double _simSpeed = 0.1, _stepDt = 0.01;
    private double _eventFrameStep = EventTimeline.DefaultEventFrameStepS;
    private readonly EventTimeline _timeline = new();
    private volatile int _overlay;
    private (int X, int Y)? _selected;
    private (int Id, EventFrameWhich Which)? _viewFrame;
    private volatile bool _publishRequested;
    private int _pending;

    // Busy indicator.
    private long _busySinceTicks;       // 0 = idle
    private volatile string _busyLabel = "";

    private SimSnapshot _snapshot = SimSnapshot.Empty;
    private readonly List<ProjectileTrack> _tracks = new();
    private double _approachCellsPerFrame = 2;

    // Session journal (every step, brush stamp and launch since the scene was loaded; see SessionJournal).
    private readonly SessionJournal _journal = new();
    private double _loadWallS;
    private bool _journalWasPlaying;

    // Audit sampling (sim thread). _mutations counts state changes; the cached sample is current when its count matches.
    private long _mutations;
    private AuditTotals _lastAudit;
    private long _lastAuditMutation = -1;
    private double _lastAuditWallS = double.NegativeInfinity;
    private bool _auditOwed;
    private double _auditIntervalS;
    private long _auditScans, _auditSkipped;
    private double _auditCostS;

    public SimSession(ModelCatalog catalog, IReadOnlyList<WorkbenchScene>? neutralScenes = null, IReadOnlyList<SceneSpec>? officialScenes = null,
        Func<CounterOptions, IStepCounterSource>? counterSource = null)
    {
        _catalog = catalog;
        _counters = new StepCounterRecorder(counterSource);
        _neutralScenes = neutralScenes ?? Array.Empty<WorkbenchScene>();
        _officialScenes = officialScenes ?? Array.Empty<SceneSpec>();
        _thread = new Thread(Loop, 64 * 1024 * 1024) { IsBackground = true, Name = "sim" };
        _thread.Start();
    }

    public ModelCatalog Catalog => _catalog;
    public TimeSpan PublishInterval { get; set; } = TimeSpan.FromMilliseconds(33);

    /// <summary>Wall time the last snapshot took to capture, seconds (hundreds of ms on a planet-city scene).</summary>
    public double LastPublishCostS => Volatile.Read(ref _publishCostS);
    private double _publishCostS;

    /// <summary>
    /// Least wall time between the end of one timed redraw (Play, Play to end, brush strokes) and the start of the next:
    /// <see cref="PublishInterval"/>, or twice the last snapshot's cost if that is longer, so redraws take at most about
    /// a third of the sim thread. Without this a scene whose snapshot costs more than the interval was redrawn after
    /// every step and spent most of its time drawing (planet-city-atmosphere: 196 of 221 s).
    /// </summary>
    private double PublishGap => Math.Max(PublishInterval.TotalSeconds, 2 * LastPublishCostS);

    private void TimedPublish()
    {
        long t0 = Stopwatch.GetTimestamp();
        Publish();
        Volatile.Write(ref _publishCostS, Stopwatch.GetElapsedTime(t0).TotalSeconds);
    }

    /// <summary>Where the last snapshot's time went, ms: Material overlay, audit + mass-by-material, the view overlay(s), metrics, total.</summary>
    public readonly record struct PublishParts(double MaterialMs, double MassTableMs, double FieldMs, double MetricsMs, double TotalMs);

    /// <summary>Breakdown of the last snapshot (sim thread writes, anyone reads).</summary>
    public PublishParts LastPublishParts => _publishParts;
    private volatile PublishPartsBox? _publishPartsBox;
    private PublishParts _publishParts { get => _publishPartsBox?.Value ?? default; set => _publishPartsBox = new PublishPartsBox(value); }
    private sealed record PublishPartsBox(PublishParts Value);

    /// <summary>Latest published snapshot. Never blocks.</summary>
    public SimSnapshot Snapshot => Volatile.Read(ref _snapshot);

    /// <summary>Requests waiting behind the one that is running.</summary>
    public int PendingRequests => Volatile.Read(ref _pending);

    /// <summary>What the sim thread is doing right now, or null when idle.</summary>
    public (string Label, TimeSpan Elapsed)? Busy
    {
        get
        {
            long since = Interlocked.Read(ref _busySinceTicks);
            if (since == 0) return null;
            return (_busyLabel, TimeSpan.FromTicks(Math.Max(0, _clock.Elapsed.Ticks - since)));
        }
    }

    /// <summary>Maximum additional sim time <see cref="PlayToEndOfEvent"/> will run, seconds. Default 30.</summary>
    public const double DefaultPlayToEndMaxSimS = 30;

    /// <summary>
    /// An event is still in flight: launched but not yet touching anything
    /// (<see cref="EventState.Pending"/>), or in progress (<see cref="EventState.Running"/>).
    /// Settled, merged-into and aborted events have handed off.
    /// </summary>
    public static bool IsEventActive(EventState state) => state is EventState.Pending or EventState.Running;

    public static bool HasActiveEvent(IEnumerable<EventStatus> events)
    {
        foreach (var e in events)
            if (IsEventActive(e.State)) return true;
        return false;
    }

    public bool Playing
    {
        get => _playing;
        set
        {
            _playing = value;
            // Pause cancels play-to-end at the next step boundary (the running step itself can't be interrupted).
            if (!value) _playToEnd = false;
            _wake.Set();
        }
    }

    /// <summary>True while <see cref="PlayToEndOfEvent"/> is stepping.</summary>
    public bool PlayToEndActive => _playToEnd;

    public double PlayToEndMaxSimS
    {
        get => Volatile.Read(ref _playToEndMaxSimS);
        set => Volatile.Write(ref _playToEndMaxSimS, Math.Max(1e-9, value));
    }

    /// <summary>Outer step used while an event is active (Play, Play to end, or Step). Default 1 ms.</summary>
    public double EventFrameStep
    {
        get => Volatile.Read(ref _eventFrameStep);
        set => Volatile.Write(ref _eventFrameStep, Math.Max(1e-9, value));
    }

    /// <summary>
    /// While a launched projectile is predicted to be in flight (and just after contact), the outer
    /// step is also capped so it moves at most this many cells per frame. 0 turns the cap off.
    /// Default 2.
    /// </summary>
    public double ApproachCellsPerFrame
    {
        get => Volatile.Read(ref _approachCellsPerFrame);
        set => Volatile.Write(ref _approachCellsPerFrame, Math.Max(0, value));
    }

    /// <summary>Event recording. Written on the sim thread; read <see cref="EventTimeline.Published"/> from the UI.</summary>
    public EventTimeline Timeline => _timeline;

    public double SimSpeed { get => Volatile.Read(ref _simSpeed); set => Volatile.Write(ref _simSpeed, Math.Max(1e-12, value)); }
    public double StepDt { get => Volatile.Read(ref _stepDt); set => Volatile.Write(ref _stepDt, Math.Max(1e-9, value)); }

    /// <summary>Overlay captured into snapshots. Changing it asks for a fresh snapshot.</summary>
    public OverlayKind Overlay
    {
        get => (OverlayKind)_overlay;
        set { if (_overlay != (int)value) { _overlay = (int)value; RequestPublish(); } }
    }

    public (int X, int Y)? SelectedCell
    {
        get { lock (_auditLock) return _selected; }
        set { lock (_auditLock) _selected = value; RequestPublish(); }
    }

    public (int Id, EventFrameWhich Which)? ViewFrame
    {
        get { lock (_auditLock) return _viewFrame; }
        set { lock (_auditLock) _viewFrame = value; RequestPublish(); }
    }

    /// <summary>
    /// Read hardware counters (cache misses etc.) around every sim step. Off by default. The counters are opened
    /// on the sim thread at the next step or publish; see docs/cache-counters.md.
    /// </summary>
    public bool CountersEnabled { get => _countersEnabled; set { _countersEnabled = value; RequestPublish(); } }

    public CounterScope CounterScope { get => (CounterScope)_counterScope; set { _counterScope = (int)value; RequestPublish(); } }

    /// <summary>Switch the counters on only while a step runs (running totals then cover steps only).</summary>
    public bool CountersOnlyDuringSteps { get => _countersOnlyDuringSteps; set { _countersOnlyDuringSteps = value; RequestPublish(); } }

    /// <summary>Forget the per-step counter history at the next sim-thread turn.</summary>
    public void ClearCounterHistory() { _countersClear = true; RequestPublish(); }

    private void ApplyCounterSettings()
    {
        _counters.Configure(_countersEnabled, new CounterOptions((CounterScope)_counterScope, _countersOnlyDuringSteps));
        if (_countersClear) { _countersClear = false; _counters.ClearHistory(); }
    }

    public void RequestPublish()
    {
        _publishRequested = true;
        _wake.Set();
    }

    /// <summary>
    /// Least wall time between automatic audit scans while playing (Play or Play to end), seconds. The scan
    /// (<see cref="ISimHarness.ReadAudit"/>) reads the whole grid: ~10-40 ms on planet-city, more than a step there.
    /// 0 (the default, and what the runner and tests use) = a sample after every step and brush batch, as before.
    /// When set, steps and brush batches while playing take a sample only once the interval has passed; a sample is
    /// always taken when play stops, after single steps, launches and scene loads, and on <see cref="RefreshAudit"/>.
    /// The audit's totals are cumulative, so a skipped sample loses nothing: the next one accounts for everything.
    /// </summary>
    public double AuditIntervalWhilePlayingS { get => Volatile.Read(ref _auditIntervalS); set => Volatile.Write(ref _auditIntervalS, Math.Max(0, value)); }

    /// <summary>Audit scans run (ReadAudit calls by the session) and automatic samples skipped by the interval.</summary>
    public (long Scans, long Skipped) AuditCounts => (Interlocked.Read(ref _auditScans), Interlocked.Read(ref _auditSkipped));

    /// <summary>Wall time of the last audit scan, seconds.</summary>
    public double LastAuditCostS => Volatile.Read(ref _auditCostS);

    /// <summary>Take an audit sample now (the Audit panel's Refresh). Queued behind running work like any request.</summary>
    public Task RefreshAudit() => Invoke("Audit", _ => { if (_model != null) RecordAudit(); return 0; });

    /// <summary>Audit totals recorded since <paramref name="cursor"/> (every step, paint, launch).</summary>
    public int DrainAudit(ref int cursor, List<AuditTotals> dest)
    {
        lock (_auditLock)
        {
            if (cursor > _auditLog.Count) cursor = 0;
            int n = _auditLog.Count - cursor;
            for (int i = cursor; i < _auditLog.Count; i++) dest.Add(_auditLog[i]);
            cursor = _auditLog.Count;
            return n;
        }
    }

    // ------------------------------------------------------------ requests

    /// <summary>Run <paramref name="work"/> on the sim thread after everything already queued.</summary>
    public Task<T> Invoke<T>(string label, Func<ISimHarness?, T> work)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(label, () =>
        {
            _mutations++; // arbitrary work may change the sim: the next audit read scans afresh
            try { tcs.SetResult(work(_model?.Harness)); }
            catch (Exception e) { tcs.SetException(e); throw; }
        });
        return tcs.Task;
    }

    public Task SwitchModel(ModelEntry entry, bool keepScene = true) =>
        Invoke($"Loading model {entry.DisplayName}", _ => { DoSwitchModel(entry, keepScene ? _sceneKey : null); return 0; });

    public Task LoadScene(string keyOrId) =>
        Invoke($"Loading scene {keyOrId}", _ => { DoLoadScene(keyOrId); return 0; });

    /// <summary>Load a scenario's scene and arm its events. Switches model first if the scenario names one.</summary>
    public Task LoadScenario(Scenario scenario) =>
        Invoke($"Loading scenario {scenario.Name}", _ =>
        {
            if (scenario.Harness != null && (_model == null || !_model.Entry.Matches(scenario.Harness)))
            {
                var entry = _catalog.Find(scenario.Harness) ?? throw new InvalidOperationException($"Scenario wants model '{scenario.Harness}', which the workbench doesn't have.");
                DoSwitchModel(entry, null);
            }
            DoLoadScene(scenario.Scene, forScenario: true);
            _scenario = new ScenarioPlayer(RequireSim(), scenario, loadScene: false);
            _scenarioJson = scenario.ToJson();
            _journal.SetScenario(_scenarioJson);
            if (scenario.StepDtS is > 0) StepDt = scenario.StepDtS.Value;
            _status = $"Scenario '{scenario.Name}' loaded: {scenario.Events.Count} events over {scenario.DurationS:G4} s.";
            return 0;
        });

    /// <summary>Queue <paramref name="count"/> steps of dt (through the scenario if one is armed).</summary>
    public Task<bool> Step(double dt, int count = 1) =>
        Invoke(count == 1 ? $"Step {dt:G4} s" : $"Step {count} x {dt:G4} s", _ =>
        {
            for (int i = 0; i < count; i++)
            {
                if (count > 1) _busyLabel = $"Step {i + 1}/{count} x {dt:G4} s";
                if (!DoStep(dt)) return false;
                if (i + 1 < count) Publish();
            }
            return true;
        });

    /// <summary>
    /// Queue a brush stroke. Strokes that arrive together (a mouse drag queues one per cell crossed) run as one batch:
    /// one audit sample after the batch, and the snapshot is redrawn at most every <see cref="PublishInterval"/> while
    /// strokes keep coming (while playing, at most every <see cref="PublishGap"/>, so steps still run); the state after
    /// the last stroke is always published. The task completes once its batch has been applied and audited.
    /// Every stamp goes into the <see cref="JournalCopy">session journal</see> as it is applied; <paramref name="stroke"/>
    /// groups the stamps of one mouse drag (0 = none).
    /// </summary>
    public Task<int> Paint(PaintOp op, int stroke = 0)
    {
        var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        int n = 0;
        Interlocked.Increment(ref _pending);
        _queue.Enqueue(new Request("Paint", () =>
        {
            try { n = DoPaint(op, stroke); }
            catch (Exception e) { tcs.TrySetException(e); throw; }
        }, IsPaint: true, Complete: () => tcs.TrySetResult(n)));
        _wake.Set();
        return tcs.Task;
    }

    /// <summary>Apply one stamp and journal it. Sim thread.</summary>
    private int DoPaint(PaintOp op, int stroke)
    {
        var sim = RequireSim();
        double t = sim.SimTime;
        _mutations++;
        int n = sim.Paint(op);
        string? name = null;
        PaintPlacement? resolved = null;
        if (op.Kind == PaintKind.SetMaterial)
        {
            foreach (var m in sim.Materials) if (m.Id == op.MaterialId) { name = m.Name; break; }
            if (op.Placement == PaintPlacement.Auto)
                try { resolved = sim.ResolvePlacement(op.MaterialId, PaintPlacement.Auto); } catch { resolved = null; }
        }
        _journal.AddBrush(op, stroke, n, t, WallSinceLoad, sim.Grid, name, resolved);
        return n;
    }

    private double WallSinceLoad => _clock.Elapsed.TotalSeconds - _loadWallS;

    /// <summary>A copy of the session journal: everything done to the sim since its scene was loaded (see <see cref="SessionJournal"/>).</summary>
    public SessionJournal JournalCopy() => _journal.Copy();

    /// <summary>Brush stamps journalled since the scene was loaded.</summary>
    public int JournalBrushCount => _journal.BrushCount;

    /// <summary>Paint batches run so far (each drains the strokes queued back to back). For tests and the status line.</summary>
    public long PaintBatches => Interlocked.Read(ref _paintBatches);
    private long _paintBatches;

    public Task<(bool Ok, int Id, string? Error)> Launch(EventSpec spec)
    {
        // Copy on the caller's thread: the UI keeps editing its own object, and the sim thread
        // (which may get to this request later) never reads or writes the caller's instance.
        spec = SpecJson.Deserialize<EventSpec>(SpecJson.Serialize<EventSpec>(spec));
        return Invoke($"Launching {spec.Kind} '{spec.Name}'", _ => DoLaunch(spec));
    }

    /// <summary>Launch on the sim thread: track, launch log, journal, timeline. <paramref name="spec"/> is the session's own copy.</summary>
    private (bool Ok, int Id, string? Error) DoLaunch(EventSpec spec)
    {
        {
            var sim = RequireSim();
            _mutations++;
            spec.AtTimeS = sim.SimTime;
            var g = sim.Grid;
            float[]? matBefore = null;
            if (spec is ProjectileSpec && g.CellCount > 0)
            {
                matBefore = new float[g.CellCount];
                if (!sim.ReadOverlay(OverlayKind.Material, matBefore)) matBefore = null;
            }
            bool ok = sim.TryLaunchEvent(spec, out int id, out string? err);
            RecordAudit();
            if (ok && spec is ProjectileSpec ps)
            {
                var before = matBefore;
                var track = ProjectileTrack.Create(id, ps, sim.SimTime, g,
                    (x, y) => before != null && x >= 0 && y >= 0 && x < g.Width && y < g.Height && before[y * g.Width + x] != 0);
                lock (_tracks)
                    _tracks.Add(track);
                // Keep the approach and impact dense when the timeline has to be thinned.
                _timeline.AddFocus(track);
            }
            else if (ok)
                _timeline.AddFocus(id, sim.SimTime, sim.SimTime, sim.SimTime + _timeline.ImpactWindowAfterS);
            if (ok)
            {
                string json = SpecJson.Serialize<EventSpec>(spec);
                lock (_launched)
                {
                    _launched.Add(id);
                    _launchLog.Add(new LaunchRecord(id, spec.AtTimeS, spec.Kind.ToString(), spec.Name, json));
                }
                _journal.AddLaunch(id, json, spec.AtTimeS, WallSinceLoad);
                _timeline.Recording = true;
                _timeline.CaptureStep(sim);
                _timeline.CaptureHarnessEnds(sim);
            }
            _status = ok ? $"Launched {spec.Kind} as event {id} at t={sim.SimTime:G6} s." : "Sim refused: " + (string.IsNullOrWhiteSpace(err) ? "(no reason given)" : err);
            return (ok, id, err);
        }
    }

    /// <summary>How a <see cref="Replay"/> went.</summary>
    public sealed record ReplayResult(bool Ok, long Steps, int Stamps, int Launches, double SimTimeS, double WallS, IReadOnlyList<string> Notes);

    /// <summary>
    /// Play a session journal back into the live sim: switch to its model if another is loaded (and the catalog has it),
    /// load its scene (or scenario) afresh, then apply its steps, brush stamps and launches in their recorded order with
    /// the recorded dts (the workbench's event caps are not applied again: the dts are already the capped ones). The
    /// models are deterministic, so the final state is the recorded session's, bit for bit, given the same model build
    /// and sim options. The replay is journalled like a live session, so it can be saved again. Runs on the sim thread
    /// as one request (redrawn every <see cref="PublishGap"/>); Pause stops it at the next step.
    /// </summary>
    public Task<ReplayResult> Replay(SessionJournal journal, Action<string>? progress = null)
    {
        var j = journal.Copy();
        return Invoke("Replay", _ => DoReplay(j, progress));
    }

    private ReplayResult DoReplay(SessionJournal j, Action<string>? progress)
    {
        var wall = Stopwatch.StartNew();
        var notes = new List<string>();
        if (j.Model != null && (_model == null || !_model.Entry.Matches(j.Model)))
        {
            var entry = _catalog.Find(j.Model);
            if (entry != null) DoSwitchModel(entry, null);
            else notes.Add($"model '{j.Model}' is not installed: replaying into {_model?.Entry.Name ?? "nothing"}");
        }
        var sim = RequireSim();
        if (j.ScenarioJson != null)
        {
            var sc = SpecJson.Deserialize<Scenario>(j.ScenarioJson);
            DoLoadScene(sc.Scene, forScenario: true);
            _scenario = new ScenarioPlayer(sim, sc, loadScene: false);
            _scenarioJson = sc.ToJson();
            _journal.SetScenario(_scenarioJson);
        }
        else DoLoadScene(j.SceneKey ?? j.SceneId ?? throw new InvalidOperationException("the journal names no scene"));
        sim = RequireSim();
        if (!sim.Grid.Equals(j.Grid) && j.Grid.CellCount > 0) notes.Add($"grid differs: recorded {j.Grid.Width}x{j.Grid.Height}, now {sim.Grid.Width}x{sim.Grid.Height}");
        string opts = _model!.Options.ActiveLabel;
        if (j.ModelOptions != null && j.ModelOptions != opts) notes.Add($"sim options differ: recorded '{j.ModelOptions}', now '{opts}'");

        long steps = 0, total = j.Entries.Where(e => e.Kind == JournalKind.Step).Sum(e => (long)(e.Count ?? 1));
        int stamps = 0, launches = 0;
        long lastPublish = _clock.Elapsed.Ticks;
        _playing = false;
        _playToEnd = true; // Pause (Playing = false) clears it: stops the replay at the next step
        bool ok = true;
        try
        {
            foreach (var e in j.Entries)
            {
                if (!_playToEnd) { notes.Add($"paused at entry {e.Seq} (t = {sim.SimTime:G6} s)"); ok = false; break; }
                switch (e.Kind)
                {
                    case JournalKind.Step:
                        for (int k = 0; k < (e.Count ?? 1) && ok; k++)
                        {
                            _busyLabel = $"Replay: step {steps + 1} / {total}, t = {sim.SimTime:G6} s";
                            if (!DoStep(e.DtS ?? 0, exact: true)) { notes.Add($"step {steps} failed at t = {sim.SimTime:G6} s"); ok = false; }
                            steps++;
                            if (!_playToEnd) break;
                            if (_clock.Elapsed.Ticks - lastPublish >= TimeSpan.FromSeconds(PublishGap).Ticks)
                            {
                                TimedPublish();
                                lastPublish = _clock.Elapsed.Ticks;
                                progress?.Invoke(_busyLabel);
                            }
                        }
                        break;
                    case JournalKind.Brush:
                        DoPaint(e.ToPaintOp(), e.Stroke ?? 0);
                        stamps++;
                        break;
                    case JournalKind.Launch:
                        var spec = SpecJson.Deserialize<EventSpec>(e.SpecJson ?? throw new InvalidOperationException($"launch entry {e.Seq} has no spec"));
                        var (lok, id, err) = DoLaunch(spec);
                        launches++;
                        if (!lok) notes.Add($"launch at entry {e.Seq} refused: {err}");
                        else if (e.EventId is int rid && rid != id) notes.Add($"launch at entry {e.Seq} got event id {id}, recorded {rid}");
                        break;
                    case JournalKind.Play:
                    case JournalKind.Pause:
                        _journal.AddMarker(e.Kind, sim.SimTime, WallSinceLoad);
                        break;
                }
                if (!ok) break;
            }
        }
        finally { _playToEnd = false; _playing = false; }
        if (_model != null) RecordAudit();
        _status = $"Replay {(ok ? "done" : "stopped")}: {steps} steps, {stamps} brush stamps, {launches} launches to t = {sim.SimTime:G6} s in {wall.Elapsed.TotalSeconds:F1} s." +
                  (notes.Count > 0 ? " " + string.Join("; ", notes) : "");
        return new ReplayResult(ok, steps, stamps, launches, sim.SimTime, wall.Elapsed.TotalSeconds, notes);
    }

    /// <summary>The live state as one frame (every overlay the model has, not added to the timeline) and the journal that led to it.</summary>
    public sealed record CapturedState(TimelineFrame Frame, SessionJournal Journal);

    /// <summary>
    /// Capture the live state and a copy of the journal at the same moment (one sim-thread request, so they agree even
    /// while playing): what Save package stores as final/ and journal.json.
    /// </summary>
    public Task<CapturedState> CaptureState() => Invoke("Capture state", _ =>
    {
        var sim = RequireSim();
        var snap = FrameSnapshot.Capture(sim);
        var ev = sim.Events.ToArray();
        var frame = new TimelineFrame { Snapshot = snap, Events = ev, Kind = TimelineFrameKind.Step, Bytes = TimelineFrame.EstimateBytes(snap, ev.Length) };
        return new CapturedState(frame, _journal.Copy());
    });

    private readonly HashSet<int> _launched = new();
    private readonly List<LaunchRecord> _launchLog = new();
    private volatile SceneEntry? _sceneEntry;
    private volatile string? _scenarioJson;

    /// <summary>Launches through <see cref="Launch"/> since the scene was loaded, in order, with the spec as launched (JSON).</summary>
    public LaunchRecord[] LaunchLog { get { lock (_launched) return _launchLog.ToArray(); } }

    /// <summary>The scene entry last loaded (its authored JSON is in <see cref="SceneEntry.Official"/> / <see cref="SceneEntry.Neutral"/>).</summary>
    public SceneEntry? CurrentScene => _sceneEntry;

    /// <summary>The scenario loaded with the current scene, as JSON (its events are launched by the scenario, not by <see cref="Launch"/>). Null if none.</summary>
    public string? ScenarioJson => _scenarioJson;

    /// <summary>
    /// Ids of events launched through <see cref="Launch"/> since the scene was loaded (as opposed to events the sim
    /// spawns itself, e.g. v2 secondary impacts of debris bodies, or scenario events).
    /// </summary>
    public int[] LaunchedEventIds { get { lock (_launched) return _launched.ToArray(); } }

    /// <summary>Projectiles launched since the scene was loaded (workbench prediction, not sim data).</summary>
    public ProjectileTrack[] Tracks { get { lock (_tracks) return _tracks.ToArray(); } }

    /// <summary>
    /// Step as fast as the sim can go until no launched event is still
    /// <see cref="EventState.Pending"/> or <see cref="EventState.Running"/>,
    /// then pause and publish. If none is active, does nothing.
    /// Stops at <paramref name="maxSimS"/> additional sim time (default
    /// <see cref="PlayToEndMaxSimS"/>, 30 s) or when <see cref="Playing"/>
    /// is set to false (Pause), at the next step boundary. Model code in the
    /// current step can't be cancelled.
    /// </summary>
    public Task<PlayToEndResult> PlayToEndOfEvent(double? maxSimS = null)
    {
        double cap = maxSimS ?? PlayToEndMaxSimS;
        if (cap <= 0) cap = DefaultPlayToEndMaxSimS;
        return Invoke("Play to end of event", _ => DoPlayToEnd(cap));
    }

    private PlayToEndResult DoPlayToEnd(double maxSimS)
    {
        var sim = RequireSim();
        if (!HasActiveEvent(sim.Events))
        {
            _status = "Play to end of event: no event is active.";
            var none = new PlayToEndResult("none", 0, 0, false);
            Publish();
            return none;
        }

        _playing = false;
        _playToEnd = true;
        double t0 = sim.SimTime;
        var wall = Stopwatch.StartNew();
        string outcome = "settled";
        long lastPublish = _clock.Elapsed.Ticks;
        try
        {
            while (_playToEnd)
            {
                if (!HasActiveEvent(sim.Events))
                {
                    outcome = "settled";
                    break;
                }
                double elapsed = sim.SimTime - t0;
                if (elapsed >= maxSimS - 1e-15)
                {
                    outcome = "cap";
                    break;
                }
                double dt = Math.Min(EventAwareDt(StepDt, sim), maxSimS - elapsed);
                if (dt <= 1e-15)
                {
                    outcome = "cap";
                    break;
                }
                _busyLabel = $"Play to end of event: {elapsed + dt:G4} / {maxSimS:G4} s sim";
                if (!DoStep(dt))
                {
                    outcome = "failed";
                    break;
                }
                if (_clock.Elapsed.Ticks - lastPublish >= TimeSpan.FromSeconds(PublishGap).Ticks)
                {
                    TimedPublish();
                    lastPublish = _clock.Elapsed.Ticks;
                }
            }
            if (outcome != "failed")
            {
                if (!HasActiveEvent(sim.Events)) outcome = "settled";
                else if (!_playToEnd) outcome = "pause";
                else outcome = "cap";
            }
        }
        finally
        {
            _playToEnd = false;
            _playing = false;
        }

        double simElapsed = sim.SimTime - t0;
        bool still = HasActiveEvent(sim.Events);
        _status = outcome switch
        {
            "settled" => $"Play to end of event: events settled after {simElapsed:G4} s sim time ({wall.Elapsed.TotalSeconds:F1} s wall).",
            "cap" => $"Play to end of event: stopped at the {maxSimS:G4} s sim-time cap after {simElapsed:G4} s sim time; an event is still active.",
            "pause" => $"Play to end of event: paused after {simElapsed:G4} s sim time.",
            _ => _status,
        };
        var result = new PlayToEndResult(outcome, simElapsed, wall.Elapsed.TotalSeconds, still);
        Publish(); // so the Task and Snapshot agree as soon as the caller gets the result
        return result;
    }

    private void Enqueue(string label, Action action)
    {
        Interlocked.Increment(ref _pending);
        _queue.Enqueue(new Request(label, action));
        _wake.Set();
    }

    private sealed record Request(string Label, Action Action, bool IsPaint = false, Action? Complete = null);

    /// <summary>
    /// Run <paramref name="first"/> (a paint) and every paint queued straight after it, for at most one publish interval,
    /// then take one audit sample and complete their tasks. Returns how many ran.
    /// </summary>
    private int RunPaintBatch(Request first)
    {
        var done = new List<Request> { first };
        long t0 = _clock.Elapsed.Ticks;
        RunBusy(first.Label, first.Action);
        while (_clock.Elapsed.Ticks - t0 < PublishInterval.Ticks
               && _queue.TryPeek(out var next) && next.IsPaint && _queue.TryDequeue(out next))
        {
            Interlocked.Decrement(ref _pending);
            RunBusy(next.Label, next.Action);
            done.Add(next);
        }
        if (_model != null) RunBusy("Paint", AutoAudit);
        Interlocked.Increment(ref _paintBatches);
        foreach (var r in done) r.Complete?.Invoke();
        return done.Count;
    }

    // ------------------------------------------------------------ sim thread

    private void Loop()
    {
        double owed = 0, lastWall = _clock.Elapsed.TotalSeconds, lastPublish = 0;
        // Brush strokes: batched (RunPaintBatch), and their redraw is held to one per PublishGap while a drag keeps
        // sending them. paintDirty = painted since the last publish; it is published as soon as the gap is up.
        // lastPublish is when the last publish ENDED, so a slow publish (a big scene) can't run back to back with itself.
        bool paintDirty = false;
        void PublishNow() { TimedPublish(); lastPublish = _clock.Elapsed.TotalSeconds; paintDirty = false; }
        while (!_stop)
        {
            bool playingNow = _playing;
            if (playingNow != _journalWasPlaying)
            {
                _journalWasPlaying = playingNow;
                if (_model != null) _journal.AddMarker(playingNow ? JournalKind.Play : JournalKind.Pause, SafeSimTime(_model.Harness), WallSinceLoad);
                // Paused: redraw once, so the snapshot (and its audit) is the paused state, not the last redraw during play.
                if (!playingNow) _publishRequested = true;
            }
            // Play stopped with audit samples skipped by the interval: take one now, so a paused sim always shows a current audit.
            if (_auditOwed && !_playing && !_playToEnd && _model != null)
            {
                RunBusy("Audit", RecordAudit);
                _publishRequested = true;
            }
            if (_queue.TryDequeue(out var req))
            {
                Interlocked.Decrement(ref _pending);
                if (!req.IsPaint)
                {
                    RunBusy(req.Label, req.Action);
                    PublishNow();
                    lastWall = _clock.Elapsed.TotalSeconds;
                    continue;
                }
                RunPaintBatch(req);
                paintDirty = true;
                // No continue: while playing, the sim gets its step between batches (a long drag doesn't stall it).
            }

            double now = _clock.Elapsed.TotalSeconds;
            // Paused, nothing else needs the thread: brush redraws only wait out the interval. Playing, they leave room for steps.
            double paintGap = _playing ? PublishGap : PublishInterval.TotalSeconds;
            if (paintDirty && now - lastPublish >= paintGap) { PublishNow(); now = _clock.Elapsed.TotalSeconds; }
            if (_playing && _model != null)
            {
                double speed = SimSpeed, dt = EventAwareDt(StepDt, _model.Harness);
                owed = Math.Min(owed + speed * (now - lastWall), dt * 4);
                lastWall = now;
                // During an event take whole steps of dt so the step sequence (and so the result)
                // doesn't depend on UI frame timing. Otherwise small partial steps keep slow speeds smooth.
                bool fixedSteps = HasActiveEvent(_model.Harness.Events);
                double minChunk = fixedSteps ? dt : Math.Min(dt, speed * 0.016);
                if (owed >= minChunk - 1e-15 && owed > 1e-15)
                {
                    double step = fixedSteps ? dt : Math.Min(dt, owed);
                    owed -= step;
                    bool ok = false;
                    RunBusy($"Playing: step {step:G4} s", () => ok = DoStep(step));
                    if (!ok) _playing = false;
                    double after = _clock.Elapsed.TotalSeconds;
                    if (!ok || _publishRequested || after - lastPublish >= PublishGap) PublishNow();
                    continue;
                }
                if (_publishRequested) PublishNow();
                if (!_queue.IsEmpty) continue;
                _wake.WaitOne(2);
            }
            else
            {
                owed = 0;
                lastWall = now;
                if (_publishRequested) { PublishNow(); continue; }
                if (!_queue.IsEmpty) continue;
                // Strokes not yet shown: wake when their redraw is due (or sooner, for the next stroke).
                int waitMs = paintDirty ? Math.Clamp((int)Math.Ceiling((lastPublish + paintGap - now) * 1000), 1, 100) : 100;
                _wake.WaitOne(waitMs);
            }
        }
    }

    private void RunBusy(string label, Action action)
    {
        _busyLabel = label;
        Interlocked.Exchange(ref _busySinceTicks, Math.Max(1, _clock.Elapsed.Ticks));
        try { action(); }
        catch (Exception e)
        {
            _playing = false;
            _playToEnd = false;
            _status = $"{label} failed: {e.GetType().Name}: {e.Message}";
        }
        finally { Interlocked.Exchange(ref _busySinceTicks, 0); }
    }

    private ISimHarness RequireSim() => _model?.Harness ?? throw new InvalidOperationException("No model loaded.");

    /// <summary>
    /// While an event is in flight, take no more than the event frame step so the timeline can record it: the
    /// per-event step if one is set for that event, else <see cref="EventFrameStep"/>, refined by
    /// <see cref="AdaptiveStep"/> near each event's start. The smallest over the active events wins.
    /// </summary>
    private double EventAwareDt(double dt, ISimHarness sim)
    {
        if (!HasActiveEvent(sim.Events)) return dt;
        double eventCap = EventStepCap(sim.Events, sim.SimTime);
        dt = Math.Min(dt, eventCap);
        if (ApproachCellsPerFrame > 0 && ApproachCap(sim.SimTime, double.IsFinite(eventCap) ? eventCap : EventFrameStep) is double cap) dt = Math.Min(dt, cap);
        return dt;
    }

    /// <summary>The recording step cap for the active events at <paramref name="simTime"/> (∞ when none is active).</summary>
    public double EventStepCap(IEnumerable<EventStatus> events, double simTime)
    {
        double global = EventFrameStep, best = double.PositiveInfinity;
        var adaptive = AdaptiveStep;
        foreach (var e in events)
        {
            if (!IsEventActive(e.State)) continue;
            double step = _eventSteps.TryGetValue(e.Id, out double own) && own > 0 ? own : global;
            if (adaptive.Enabled)
                step = adaptive.Cap(simTime - EventStartForDensity(e), step);
            best = Math.Min(best, step);
        }
        return best;
    }

    /// <summary>Where an event "starts" for adaptive density: predicted contact for a projectile, else T0.</summary>
    private double EventStartForDensity(EventStatus e)
    {
        lock (_tracks)
            foreach (var t in _tracks)
                if (t.EventId == e.Id && t.HitsSomething) return t.LaunchTimeS + t.ContactAfterS;
        return double.IsFinite(e.T0) ? e.T0 : 0;
    }

    private double _recordTailUntil = double.NegativeInfinity, _lastTailCapture;
    private double _recordAfterS, _recordAfterStepS = 0.005;

    /// <summary>
    /// Keep recording timeline frames for this much sim time after the last active event settles (settling, venting,
    /// debris drifting: what the slow layer does once the event has handed off). 0 = stop when the events stop (default).
    /// Frames come from whatever steps run (Play, Step); see <see cref="RecordAfterEventsStepS"/>.
    /// </summary>
    public double RecordAfterEventsS { get => Volatile.Read(ref _recordAfterS); set => Volatile.Write(ref _recordAfterS, Math.Max(0, value)); }

    /// <summary>Minimum sim time between frames recorded after the events (default 5 ms), so a fast Play doesn't flood the budget.</summary>
    public double RecordAfterEventsStepS { get => Volatile.Read(ref _recordAfterStepS); set => Volatile.Write(ref _recordAfterStepS, Math.Max(0, value)); }

    private readonly ConcurrentDictionary<int, double> _eventSteps = new();
    private Animation.AdaptiveFrameStep _adaptive = Animation.AdaptiveFrameStep.Off;

    /// <summary>Adaptive recording density (finer frames at event starts). Off by default.</summary>
    public Animation.AdaptiveFrameStep AdaptiveStep
    {
        get => Volatile.Read(ref _adaptive);
        set => Volatile.Write(ref _adaptive, value ?? Animation.AdaptiveFrameStep.Off);
    }

    /// <summary>Per-event frame step (replaces <see cref="EventFrameStep"/> for that event). 0 or less clears it.</summary>
    public void SetEventFrameStep(int eventId, double stepS)
    {
        if (stepS > 0) _eventSteps[eventId] = Math.Max(1e-9, stepS);
        else _eventSteps.TryRemove(eventId, out _);
    }

    /// <summary>Per-event frame step if one is set.</summary>
    public double? GetEventFrameStep(int eventId) => _eventSteps.TryGetValue(eventId, out double s) ? s : null;

    private double _impactSpanS = ImpactStepping.DefaultSpanS, _impactEase = ImpactStepping.DefaultEaseFactor;
    private readonly Dictionary<int, double> _observedImpact = new();   // event id -> sim time it was first seen past Pending
    private readonly Dictionary<int, double> _impactSpanUsed = new();   // event id -> fine span actually used (budget-clamped)
    private readonly List<StepLogEntry> _stepLog = new();
    private volatile string? _impactNote;

    /// <summary>
    /// Fine steps after a projectile's impact: keep the approach-sized step (<see cref="ApproachCellsPerFrame"/>) for
    /// this much sim time from contact, then ease back to the event frame step (each step <see cref="ImpactEaseFactor"/>
    /// times the last). 0 = the original behaviour (8 fine steps past predicted contact, then the event frame step).
    /// Default 0.25 ms. Shortened at contact if the timeline's frame or memory budget can't hold it.
    /// </summary>
    public double ImpactFineSpanS { get => Volatile.Read(ref _impactSpanS); set => Volatile.Write(ref _impactSpanS, Math.Max(0, value)); }

    /// <summary>Growth factor per step while easing from the fine step back to the event frame step (default 1.5; ≤ 1 = jump straight back).</summary>
    public double ImpactEaseFactor { get => Volatile.Read(ref _impactEase); set => Volatile.Write(ref _impactEase, value); }

    /// <summary>Set when a fine impact span was shortened to fit the timeline budget (what and why), else null.</summary>
    public string? ImpactNote => _impactNote;

    /// <summary>One outer step as taken: start time, dt, the model's sub-steps and smallest internal dt, wall time, event states after.</summary>
    public readonly record struct StepLogEntry(double SimTimeS, double DtS, int SubSteps, double MinDtS, double WallS, string Events);

    /// <summary>Outer steps since the last scene load (at most 20 000).</summary>
    public StepLogEntry[] StepLog { get { lock (_stepLog) return _stepLog.ToArray(); } }

    /// <summary>The fine span used for an event's impact (after any budget clamp), once its impact has been reached.</summary>
    public double? ImpactSpanUsed(int eventId) { lock (_tracks) return _impactSpanUsed.TryGetValue(eventId, out double s) ? s : null; }

    private double? ApproachCap(double simTime, double maxStepS)
    {
        double span = ImpactFineSpanS, cells = ApproachCellsPerFrame;
        lock (_tracks)
        {
            double? best = null;
            foreach (var t in _tracks)
            {
                double? observed = _observedImpact.TryGetValue(t.EventId, out double o) ? o : null;
                double s = span;
                if (span > 0 && t.FineStep(cells) is double fine && simTime >= t.ImpactTimeS(observed) - 1e-15)
                {
                    if (!_impactSpanUsed.TryGetValue(t.EventId, out s))
                    {
                        s = BudgetedSpan(t.EventId, span, fine, maxStepS);
                        _impactSpanUsed[t.EventId] = s;
                    }
                }
                var p = new ImpactStepping(cells, s, ImpactEaseFactor, maxStepS);
                if (t.StepCap(simTime, p, observed) is double c) best = best is double b ? Math.Min(b, c) : c;
            }
            return best;
        }
    }

    /// <summary>
    /// The fine span the timeline can afford at the moment of impact: frames left under the frame and memory budgets
    /// (at the size of the last frame), less the easing steps and a quarter of the budget kept for the rest of the
    /// event. Never fewer than 8 fine steps (the original margin).
    /// </summary>
    private double BudgetedSpan(int eventId, double span, double fine, double maxStepS)
    {
        var tl = _timeline;
        var pub = tl.Published;
        long perFrame = pub.Length > 0 ? Math.Max(1, pub[^1].Bytes) : 0;
        int limit = perFrame > 0 ? (int)Math.Min(tl.FrameBudget, tl.MemoryBudgetBytes / perFrame) : tl.FrameBudget;
        double ease = ImpactEaseFactor;
        int easing = ease > 1 && maxStepS > fine ? (int)Math.Ceiling(Math.Log(maxStepS / fine) / Math.Log(ease)) : 0;
        int free = limit - tl.Count - easing - limit / 4;
        int wanted = (int)Math.Ceiling(span / fine);
        if (wanted <= free) { _impactNote = null; return span; }
        int allowed = Math.Max(8, free);
        _impactNote = $"Event {eventId}: impact fine span cut from {span * 1e3:G3} ms ({wanted} frames) to {allowed * fine * 1e3:G3} ms ({allowed} frames) to stay within the timeline budget " +
                      $"({limit} frames of {perFrame / (1024.0 * 1024.0):0.0} MB). Raise the frame budget or memory cap for more.";
        return allowed * fine;
    }

    /// <summary>Step log, and the first time each event is seen past Pending (the impact, if contact wasn't predicted).</summary>
    private void NoteStep(ISimHarness sim, double dt)
    {
        var events = sim.Events;
        if (_lastStep.AdvancedS > 0) dt = _lastStep.AdvancedS;
        double start = sim.SimTime - dt;
        var sb = new System.Text.StringBuilder();
        lock (_tracks)
            foreach (var e in events)
            {
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(e.Id).Append(':').Append(e.State);
                if (e.State != EventState.Pending && !_observedImpact.ContainsKey(e.Id)) _observedImpact[e.Id] = Math.Max(0, start);
            }
        lock (_stepLog)
            if (_stepLog.Count < 20000)
                _stepLog.Add(new StepLogEntry(start, dt, _lastStep.SubSteps, _lastStep.MinDtS, _lastStepWall, sb.ToString()));
    }

    /// <param name="exact">Replay: step exactly <paramref name="dt"/> (it is already the capped dt the session took).</param>
    private bool DoStep(double dt, bool exact = false)
    {
        var sim = RequireSim();
        bool before = HasActiveEvent(sim.Events);
        if (before && !exact) dt = EventAwareDt(dt, sim);
        ApplyCounterSettings();
        _counters.BeforeStep();
        double tBefore = sim.SimTime;
        _mutations++;
        long t0 = Stopwatch.GetTimestamp();
        try
        {
            _lastStep = _scenario != null && !_scenario.Finished ? _scenario.StepOnce(sim.SimTime + dt) : sim.Step(dt);
        }
        finally
        {
            _lastStepWall = Stopwatch.GetElapsedTime(t0).TotalSeconds;
            _counters.AfterStep(_lastStepWall, SafeSimTime(sim));
            _journal.AddStep(dt, tBefore, WallSinceLoad);
        }
        AutoAudit();
        NoteStep(sim, dt);
        bool after = HasActiveEvent(sim.Events);
        double tail = RecordAfterEventsS;
        if (before && !after) { _recordTailUntil = tail > 0 ? sim.SimTime + tail : double.NegativeInfinity; _lastTailCapture = sim.SimTime; }
        bool inTail = !before && !after && sim.SimTime <= _recordTailUntil + 1e-12;
        if (before || after)
        {
            _timeline.Recording = after || _recordTailUntil > sim.SimTime;
            _timeline.CaptureStep(sim);
            _timeline.CaptureHarnessEnds(sim);
        }
        else if (inTail)
        {
            // Settling / venting after the events: keep recording, at most one frame per RecordAfterEventsStepS.
            bool last = sim.SimTime >= _recordTailUntil - 1e-12;
            if (last || sim.SimTime - _lastTailCapture >= RecordAfterEventsStepS - 1e-12)
            {
                _timeline.CaptureStep(sim);
                _lastTailCapture = sim.SimTime;
            }
            _timeline.Recording = !last;
            if (last) _recordTailUntil = double.NegativeInfinity;
        }
        else if (_timeline.Recording)
        {
            _timeline.CaptureStep(sim);
            _timeline.CaptureHarnessEnds(sim);
            _timeline.Recording = false;
        }
        if (_lastStep.Status != StepStatus.Ok)
        {
            _status = $"Step failed at t={sim.SimTime:G6} s ({_lastStep.Status}).";
            return false;
        }
        return true;
    }

    private static double SafeSimTime(ISimHarness sim)
    {
        try { return sim.SimTime; } catch { return double.NaN; }
    }

    /// <summary>Scan the audit now and log the sample. Sim thread.</summary>
    private void RecordAudit()
    {
        long t0 = Stopwatch.GetTimestamp();
        var a = RequireSim().ReadAudit();
        Volatile.Write(ref _auditCostS, Stopwatch.GetElapsedTime(t0).TotalSeconds);
        Interlocked.Increment(ref _auditScans);
        _lastAudit = a;
        _lastAuditMutation = _mutations;
        _lastAuditWallS = _clock.Elapsed.TotalSeconds;
        _auditOwed = false;
        lock (_auditLock) _auditLog.Add(a);
    }

    /// <summary>
    /// The sample after a step or brush batch: always, unless playing with <see cref="AuditIntervalWhilePlayingS"/> set and
    /// the last scan was less than that long ago (then it is owed, and taken when play stops). Sim thread.
    /// </summary>
    private void AutoAudit()
    {
        double interval = AuditIntervalWhilePlayingS;
        bool auto = _playing || _playToEnd;
        if (interval > 0 && auto && _clock.Elapsed.TotalSeconds - _lastAuditWallS < interval)
        {
            _auditOwed = true;
            Interlocked.Increment(ref _auditSkipped);
            return;
        }
        RecordAudit();
    }

    /// <summary>The audit as of now: the last sample if nothing changed since, else a new scan (logged). Sim thread.</summary>
    private AuditTotals CurrentAudit()
    {
        if (_lastAuditMutation == _mutations) return _lastAudit;
        RecordAudit();
        return _lastAudit;
    }

    /// <summary>The audit a snapshot shows: current, except while playing with the interval set (then the last sample, which carries its own sim time).</summary>
    private AuditTotals PublishAudit()
    {
        bool throttled = AuditIntervalWhilePlayingS > 0 && (_playing || _playToEnd) && _lastAuditMutation >= 0;
        return throttled ? _lastAudit : CurrentAudit();
    }

    private void DoSwitchModel(ModelEntry entry, string? keepSceneKey)
    {
        _playing = false;
        _scenario = null;
        _frameCache = null;
        _frameCacheKey = null;
        if (_model != null)
        {
            _busyLabel = $"Unloading {_model.Entry.DisplayName}";
            _model.Unload();
            _model = null;
            _scenes = new List<SceneEntry>();
        }
        _busyLabel = $"Loading model {entry.DisplayName}";
        try
        {
            _model = _catalog.Load(entry);
        }
        catch (Exception e)
        {
            _status = $"Couldn't load {entry.DisplayName}: {e.Message}";
            _loadGeneration++;
            _sceneKey = null;
            return;
        }
        var sim = _model.Harness;
        _scenes = SceneCatalog.Build(sim, entry, _neutralScenes, _officialScenes);
        string? note = null;
        SceneEntry? target = keepSceneKey != null ? SceneCatalog.Find(_scenes, keepSceneKey) : null;
        if (keepSceneKey != null && target == null)
            note = $"Scene '{keepSceneKey}' isn't in {entry.DisplayName}.";
        target ??= (sim.CurrentSceneId != null ? SceneCatalog.Find(_scenes, sim.CurrentSceneId) : null) ?? _scenes.FirstOrDefault();
        if (target != null)
        {
            bool alreadyLoaded = target.Neutral == null && target.Official == null && sim.CurrentSceneId == target.Id;
            if (!alreadyLoaded) DoLoadScene(target.Key);
            else { _sceneKey = target.Key; _sceneEntry = target; AfterLoad(null); }
        }
        else AfterLoad(null);
        string commit = entry.SourceLabel != null ? $" [{entry.SourceLabel}]" : "";
        var opts = _model.Options;
        string optNote = entry.HasSimOptions ? $" Sim options: {opts.ActiveLabel}." : "";
        if (opts.Dropped.Count > 0) optNote += $" Not applied (this model doesn't have them): {string.Join("; ", opts.Dropped)}.";
        _status = $"Loaded {entry.DisplayName}{commit}.{optNote} " + (note != null ? note + " " : "") + _status;
    }

    private void DoLoadScene(string keyOrId, bool forScenario = false)
    {
        var sim = RequireSim();
        var entry = (forScenario ? SceneCatalog.FindForScenario(_scenes, keyOrId) : SceneCatalog.Find(_scenes, keyOrId)) ?? throw new InvalidOperationException($"{_model!.Entry.DisplayName} has no scene '{keyOrId}'.");
        _scenario = null;
        _busyLabel = $"Loading scene {entry.Id}";
        var report = SceneCatalog.Load(sim, _model!.Entry, entry);
        _sceneKey = entry.Key;
        _sceneEntry = entry;
        AfterLoad(report);
    }

    private void AfterLoad(SceneLoadReport? report)
    {
        var sim = RequireSim();
        _loadGeneration++;
        _lastStep = default;
        _frameCache = null;
        _frameCacheKey = null;
        lock (_auditLock) _auditLog.Clear();
        _timeline.Clear();
        lock (_tracks) { _tracks.Clear(); _observedImpact.Clear(); _impactSpanUsed.Clear(); }
        lock (_stepLog) _stepLog.Clear();
        _impactNote = null;
        lock (_launched) { _launched.Clear(); _launchLog.Clear(); }
        _scenarioJson = null;
        _eventSteps.Clear(); // event ids start again in a fresh scene
        _recordTailUntil = double.NegativeInfinity;
        _loadWallS = _clock.Elapsed.TotalSeconds;
        _journal.Reset(_model?.Entry.Name, _sceneKey, sim.CurrentSceneId, null, _model?.Options.ActiveLabel, sim.Grid);
        _journalWasPlaying = false;
        _mutations++;
        _auditOwed = false;
        RecordAudit();
        if (sim.SuggestedDt > 0) StepDt = sim.SuggestedDt;
        _status = report != null ? $"Scene loaded: {report}." : $"Scene '{_sceneKey}' loaded.";
    }

    /// <summary>Capture a snapshot from the harness. Sim thread only.</summary>
    private void Publish()
    {
        _publishRequested = false;
        ApplyCounterSettings();
        var counters = _counters.Status();
        var sim = _model?.Harness;
        if (sim == null)
        {
            Volatile.Write(ref _snapshot, new SimSnapshot { Version = ++_version, LoadGeneration = _loadGeneration, Status = _status, Playing = _playing, PlayToEndActive = _playToEnd, Counters = counters });
            return;
        }
        try
        {
            var g = sim.Grid;
            var supported = sim.SupportedOverlays.ToArray();
            var infos = new Dictionary<OverlayKind, OverlayInfo>();
            foreach (var k in supported) infos[k] = sim.DescribeOverlay(k);

            long pt0 = Stopwatch.GetTimestamp();
            var mat = new float[Math.Max(0, g.CellCount)];
            if (!sim.ReadOverlay(OverlayKind.Material, mat)) Array.Fill(mat, 0f);
            long pt1 = Stopwatch.GetTimestamp();
            // Mass by material for the Audit panel (throttled inside the tracker; it reads the Density overlay itself, and
            // the audit only when it recomputes). The audit is the last sample when nothing changed since (no re-scan).
            var audit = PublishAudit();
            var materialMass = _materialMass.Update(sim, mat, g, CurrentAudit, _loadGeneration, sim.Materials);
            long pt2 = Stopwatch.GetTimestamp();
            var kind = (OverlayKind)_overlay;
            float[]? field;
            float[]? gasP = null, gasD = null, gasT = null;
            if (CompositeViews.IsComposite(kind))
            {
                field = mat;
                float[]? Read(OverlayKind k)
                {
                    if (Array.IndexOf(supported, k) < 0) return null;
                    var buf = new float[mat.Length];
                    return sim.ReadOverlay(k, buf) ? buf : null;
                }
                gasP = Read(OverlayKind.Pressure);
                if (gasP == null) gasD = Read(OverlayKind.Density);
                gasT = Read(OverlayKind.Temperature);
            }
            else if (kind == OverlayKind.Material) field = mat;
            else
            {
                field = new float[mat.Length];
                if (!sim.ReadOverlay(kind, field)) field = null;
            }
            long pt3 = Stopwatch.GetTimestamp();
            var rects = new List<DebugRect>();
            sim.ReadDebugRects(rects);
            var events = sim.Events.ToArray();
            var metrics = new Dictionary<string, double>();
            sim.ReadMetrics(metrics);
            long pt4 = Stopwatch.GetTimestamp();
            var bodies = new List<BodyState>();
            if (!sim.ReadBodies(bodies)) bodies.Clear();
            var health = new List<ComponentHealth>();
            if (!sim.ReadComponentHealth(health)) health.Clear();
            // Brush: what Auto means for each material; spark cells still glowing; the scene gravity.
            var autoPlace = new PaintPlacement[sim.Materials.Count];
            for (int k = 0; k < autoPlace.Length; k++) autoPlace[k] = sim.ResolvePlacement(sim.Materials[k].Id, PaintPlacement.Auto);
            var sparks = new List<int>();
            if (!sim.ReadSparkCells(sparks)) sparks.Clear();
            var gravity = sim.Gravity ?? _officialScenes.FirstOrDefault(x => x.Id == sim.CurrentSceneId)?.Gravity;

            (int X, int Y)? sel;
            (int Id, EventFrameWhich Which)? view;
            lock (_auditLock) { sel = _selected; view = _viewFrame; }
            CellInfo info = default;
            if (sel is { } c && c.X >= 0 && c.Y >= 0 && c.X < g.Width && c.Y < g.Height) info = sim.InspectCell(c.X, c.Y);
            else sel = null;

            FrameSnapshot? frame = null;
            if (view is { } v)
            {
                var key = (v.Id, v.Which, events.Length);
                if (_frameCacheKey != key || _frameCache == null)
                {
                    _frameCache = sim.GetEventFrame(v.Id, v.Which);
                    _frameCacheKey = key;
                }
                frame = _frameCache;
            }

            static double Ms(long a, long b) => (b - a) * 1000.0 / Stopwatch.Frequency;
            _publishParts = new PublishParts(Ms(pt0, pt1), Ms(pt1, pt2), Ms(pt2, pt3), Ms(pt3, pt4), Ms(pt0, Stopwatch.GetTimestamp()));
            Volatile.Write(ref _snapshot, new SimSnapshot
            {
                Version = ++_version,
                LoadGeneration = _loadGeneration,
                Model = _model!.Entry,
                ModelOptions = _model.Options,
                Name = sim.Name,
                Scenes = _scenes,
                CurrentSceneKey = _sceneKey,
                CurrentSceneId = sim.CurrentSceneId,
                Grid = g,
                SimTime = sim.SimTime,
                SuggestedDt = sim.SuggestedDt,
                Materials = sim.Materials.ToArray(),
                SupportedOverlays = supported,
                OverlayInfos = infos,
                MaterialField = mat,
                FieldKind = kind,
                Field = field,
                GasPressureField = gasP,
                GasDensityField = gasD,
                TemperatureField = gasT,
                Rects = rects,
                Events = events,
                Audit = audit,
                MaterialMass = materialMass,
                Metrics = metrics,
                Bodies = bodies,
                Components = sim.Components.ToArray(),
                Health = health,
                AutoPlacement = autoPlace,
                SparkCells = sparks.ToArray(),
                Gravity = gravity,
                LastStep = _lastStep,
                LastStepWallS = _lastStepWall,
                Counters = counters,
                SelectedCell = sel,
                SelectedInfo = info,
                ViewedFrameKey = view,
                ViewedFrame = frame,
                ScenarioName = _scenario?.Scenario.Name,
                ScenarioDurationS = _scenario?.Scenario.DurationS ?? 0,
                ScenarioFinished = _scenario?.Finished ?? false,
                Playing = _playing,
                PlayToEndActive = _playToEnd,
                Status = _status,
            });
        }
        catch (Exception e)
        {
            _playing = false;
            _status = $"Snapshot failed: {e.GetType().Name}: {e.Message}";
            Volatile.Write(ref _snapshot, new SimSnapshot { Version = ++_version, LoadGeneration = _loadGeneration, Status = _status, Model = _model?.Entry, PlayToEndActive = _playToEnd, Counters = counters });
        }
    }

    /// <summary>
    /// Stop the sim thread. If model code is still running it can't be interrupted:
    /// the thread is a background thread, so it is abandoned when the process exits.
    /// </summary>
    public void Dispose()
    {
        _stop = true;
        _playing = false;
        _wake.Set();
        if (_thread.Join(TimeSpan.FromSeconds(2)))
        {
            _model?.Unload();
            _model = null;
            _counters.Dispose();
        }
        _wake.Dispose();
    }
}

/// <summary>How <see cref="SimSession.PlayToEndOfEvent"/> stopped.</summary>
/// <param name="Outcome">settled, cap, pause, none (no event was active), or failed.</param>
public readonly record struct PlayToEndResult(string Outcome, double SimElapsedS, double WallS, bool EventsStillActive);
