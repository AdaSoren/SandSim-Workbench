using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using SandSim.Core.Harness;
using SandSim.Core.Harness.Stub;
using SandSim.Workbench;
using Xunit;

namespace SandSim.Workbench.Tests;

// Plugin tests change AppContext.BaseDirectory while a plugin is live, so they don't run in parallel.
[CollectionDefinition("models", DisableParallelization = true)]
public sealed class ModelsCollection { }

internal static class Paths
{
    public static string Root => WorkbenchPaths.FindRepoRoot() ?? throw new InvalidOperationException("repo root not found");
    public static string Models => Path.Combine(Root, "models");
    public static IReadOnlyList<WorkbenchScene> Neutral => WorkbenchScene.LoadFolder(Path.Combine(Root, "scenes"));
    public static ModelCatalog Catalog => ModelCatalog.Discover(Models);

    public static void WaitUntil(Func<bool> cond, double timeoutS = 30, string? what = null)
    {
        var sw = Stopwatch.StartNew();
        while (!cond())
        {
            if (sw.Elapsed.TotalSeconds > timeoutS) throw new TimeoutException("timed out waiting for " + (what ?? "condition"));
            Thread.Sleep(5);
        }
    }
}

/// <summary>A stub whose Step blocks until the test opens a gate, and which logs calls in order.</summary>
internal sealed class GatedHarness : ISimHarness
{
    private readonly StubHarness _inner = new();
    public readonly ManualResetEventSlim Gate = new(true);
    public readonly List<string> Log = new();
    public int StepThreadId;
    public bool ThrowOnStep;
    public readonly List<double> StepDts = new();
    public readonly List<string> LaunchedJson = new();

    public string Name => "gated";
    public IReadOnlyList<SceneInfo> Scenes => _inner.Scenes;
    public void LoadScene(string sceneId) { lock (Log) Log.Add("load " + sceneId); _inner.LoadScene(sceneId); }
    public string? CurrentSceneId => _inner.CurrentSceneId;
    public GridInfo Grid => _inner.Grid;
    public double SimTime => _inner.SimTime;
    public double SuggestedDt => _inner.SuggestedDt;
    public StepResult Step(double dt)
    {
        StepThreadId = Environment.CurrentManagedThreadId;
        lock (Log) { Log.Add("step"); StepDts.Add(dt); }
        Gate.Wait();
        if (ThrowOnStep) throw new InvalidOperationException("boom from model code");
        return _inner.Step(dt);
    }
    public IReadOnlyList<MaterialInfo> Materials => _inner.Materials;
    public IReadOnlyList<OverlayKind> SupportedOverlays => _inner.SupportedOverlays;
    public OverlayInfo DescribeOverlay(OverlayKind kind) => _inner.DescribeOverlay(kind);
    /// <summary>Make every snapshot slow (a big scene): each Material overlay read sleeps this long.</summary>
    public int SlowMaterialReadMs;
    public bool ReadOverlay(OverlayKind kind, Span<float> dest)
    {
        if (kind == OverlayKind.Material && SlowMaterialReadMs > 0) Thread.Sleep(SlowMaterialReadMs);
        return _inner.ReadOverlay(kind, dest);
    }
    public void ReadDebugRects(List<DebugRect> dest) => _inner.ReadDebugRects(dest);
    public CellInfo InspectCell(int x, int y) => _inner.InspectCell(x, y);
    public int Paint(in PaintOp op) { lock (Log) Log.Add("paint"); return _inner.Paint(op); }
    public bool TryLaunchEvent(EventSpec spec, out int eventId, out string? error)
    {
        lock (Log) LaunchedJson.Add(SpecJson.Serialize<EventSpec>(spec));
        return _inner.TryLaunchEvent(spec, out eventId, out error);
    }
    /// <summary>
    /// Keep reporting an event as Running for this much sim time after the stub settles it (the stub ends a projectile
    /// event at contact; a real model keeps going through the impact). 0 = report what the stub says.
    /// </summary>
    public double LingerS;
    private readonly Dictionary<int, double> _settledAt = new();

    public IReadOnlyList<EventStatus> Events
    {
        get
        {
            var events = _inner.Events;
            if (LingerS <= 0) return events;
            var list = new List<EventStatus>(events.Count);
            foreach (var e in events)
            {
                if (e.State != EventState.Settled) { list.Add(e); continue; }
                if (!_settledAt.TryGetValue(e.Id, out double at)) _settledAt[e.Id] = at = _inner.SimTime;
                list.Add(_inner.SimTime < at + LingerS - 1e-12 ? e with { State = EventState.Running, TEnd = double.NaN, HasLastFrame = false } : e);
            }
            return list;
        }
    }
    public FrameSnapshot? GetEventFrame(int eventId, EventFrameWhich which) => _inner.GetEventFrame(eventId, which);
    public AuditTotals ReadAudit() => _inner.ReadAudit();
    public void ReadMetrics(IDictionary<string, double> dest) => _inner.ReadMetrics(dest);
    public void Dispose() => _inner.Dispose();
}
