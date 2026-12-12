using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using SandSim.Core.Harness;
using SandSim.Workbench;
using Xunit;

namespace SandSim.Workbench.Tests;

[Collection("models")]
public class SimSessionTests
{
    private static (SimSession Session, GatedHarness Sim) Gated()
    {
        var sim = new GatedHarness();
        var session = new SimSession(ModelCatalog.InProcess(("gated", () => sim)), Paths.Neutral);
        Assert.True(session.SwitchModel(session.Catalog.Entries[0], keepScene: false).Wait(10000));
        Paths.WaitUntil(() => session.Snapshot.HasSim, what: "first snapshot");
        return (session, sim);
    }

    [Fact]
    public void Ui_reads_snapshots_and_queues_requests_while_a_step_blocks()
    {
        var (session, sim) = Gated();
        using var owned = session;
        double dt = sim.SuggestedDt;
        sim.Gate.Reset();
        var step1 = session.Step(dt);
        Paths.WaitUntil(() => session.Busy != null, what: "busy");

        // The UI side never waits: snapshot, busy and settings return at once while model code is stuck.
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 100; i++)
        {
            var snap = session.Snapshot;
            Assert.Equal(0.0, snap.SimTime);
            Assert.NotEmpty(snap.MaterialField);
            session.Playing = false;
            session.Overlay = i % 2 == 0 ? OverlayKind.Temperature : OverlayKind.Material;
            _ = session.Busy;
        }
        Assert.True(sw.ElapsedMilliseconds < 500, $"UI-side calls took {sw.ElapsedMilliseconds} ms");
        Assert.NotEqual(Environment.CurrentManagedThreadId, sim.StepThreadId);
        var busy = session.Busy!.Value;
        Assert.Contains("Step", busy.Label);
        Thread.Sleep(30);
        Assert.True(session.Busy!.Value.Elapsed > busy.Elapsed);

        // Requests made meanwhile queue up and run in order once the step returns.
        var paint = session.Paint(PaintOp.Material(10, 10, 2, 1)); // steel into vacuum
        var step2 = session.Step(dt);
        Assert.Equal(2, session.PendingRequests);
        Assert.False(step1.IsCompleted);
        sim.Gate.Set();
        Assert.True(step2.Wait(10000));
        Assert.True(step1.Result && step2.Result);
        Assert.True(paint.Result > 0);
        lock (sim.Log)
        {
            int s1 = sim.Log.IndexOf("step"), p = sim.Log.IndexOf("paint"), s2 = sim.Log.LastIndexOf("step");
            Assert.True(s1 < p && p < s2, string.Join(",", sim.Log));
        }
        Paths.WaitUntil(() => session.Busy == null && session.Snapshot.SimTime >= 2 * dt - 1e-12, what: "final snapshot");
        Assert.Equal(0, session.PendingRequests);
    }

    /// <summary>
    /// A drag queues one paint per cell crossed. Strokes queued back to back run as one batch: one audit sample and
    /// one redraw for the batch, not one each, and every stroke still lands, in order, with the final state published.
    /// </summary>
    [Fact]
    public void Brush_strokes_queued_together_run_as_one_batch_with_one_audit_sample_and_redraw()
    {
        var (session, sim) = Gated();
        using var owned = session;
        int cursor = 0;
        var audit = new System.Collections.Generic.List<AuditTotals>();
        session.DrainAudit(ref cursor, audit);
        audit.Clear();
        long batches0 = session.PaintBatches;

        sim.Gate.Reset();
        var step = session.Step(sim.SuggestedDt);
        Paths.WaitUntil(() => session.Busy != null, what: "busy");
        var g = session.Snapshot.Grid;
        var paints = new System.Collections.Generic.List<System.Threading.Tasks.Task<int>>();
        for (int k = 0; k < 50; k++) paints.Add(session.Paint(PaintOp.Material(5 + k % 20, 5 + k / 20, 1, 1)));
        var after = session.Step(sim.SuggestedDt);
        long v0 = session.Snapshot.Version;
        sim.Gate.Set();
        Assert.True(after.Wait(10000));
        Assert.True(step.Result && after.Result);
        Assert.All(paints, p => Assert.True(p.IsCompletedSuccessfully));
        Assert.True(paints.Sum(p => p.Result) > 0);
        Paths.WaitUntil(() => session.Busy == null && session.PendingRequests == 0);

        long batches = session.PaintBatches - batches0;
        Assert.InRange(batches, 1, 3);
        lock (sim.Log)
        {
            int s1 = sim.Log.IndexOf("step"), s2 = sim.Log.LastIndexOf("step");
            int p0 = sim.Log.IndexOf("paint"), p1 = sim.Log.LastIndexOf("paint");
            Assert.True(s1 < p0 && p1 < s2, string.Join(",", sim.Log)); // order kept: step, 50 paints, step
            Assert.Equal(50, sim.Log.FindAll(x => x == "paint").Count);
        }
        session.DrainAudit(ref cursor, audit);
        Assert.Equal(2 + batches, audit.Count); // one per step, one per paint batch
        // A few redraws (after the first step, the batch, the last step), not one per stroke.
        Assert.True(session.Snapshot.Version - v0 <= 6, $"{session.Snapshot.Version - v0} snapshots for 50 strokes");
        // The published state has every stroke in it.
        var mat = session.Snapshot.MaterialField;
        Assert.Equal(1f, mat[(5 + 49 / 20) * g.Width + 5 + 49 % 20]);
    }

    [Fact]
    public void The_last_stroke_of_a_drag_is_published_promptly_while_paused()
    {
        var (session, sim) = Gated();
        using var owned = session;
        session.PublishInterval = TimeSpan.FromMilliseconds(200);
        // Strokes arriving faster than the publish interval: the redraw waits for the interval, then shows the last one.
        for (int k = 0; k < 10; k++)
        {
            Assert.True(session.Paint(PaintOp.Material(5 + k, 8, 0, 1)).Wait(10000));
            Thread.Sleep(10);
        }
        var g = session.Snapshot.Grid;
        Paths.WaitUntil(() => session.Snapshot.MaterialField[8 * g.Width + 14] == 1f, timeoutS: 2, what: "the last stroke in the snapshot");
    }

    /// <summary>
    /// A snapshot slower than the publish interval (planet-city: ~350 ms) must not be taken after every step while
    /// playing: redraws are spaced by twice their cost, so the sim thread spends most of its time stepping.
    /// </summary>
    [Fact]
    public void Slow_snapshots_are_spaced_so_play_keeps_stepping()
    {
        var (session, sim) = Gated();
        using var owned = session;
        sim.SlowMaterialReadMs = 60;
        session.SimSpeed = 1000; // as fast as the sim can go
        session.StepDt = sim.SuggestedDt;
        long v0 = session.Snapshot.Version;
        int steps0; lock (sim.Log) steps0 = sim.StepDts.Count;
        session.Playing = true;
        Thread.Sleep(1500);
        session.Playing = false;
        Paths.WaitUntil(() => session.Busy == null);
        long snaps = session.Snapshot.Version - v0;
        int steps; lock (sim.Log) steps = sim.StepDts.Count - steps0;
        // 1.5 s at >= 180 ms per redraw cycle: at most ~9 redraws (+ the first and last), and many steps between them.
        Assert.True(snaps <= 12, $"{snaps} snapshots in 1.5 s at 60 ms each");
        Assert.True(steps > 5 * snaps, $"{steps} steps for {snaps} snapshots");
        Assert.InRange(session.LastPublishCostS, 0.05, 1.0);
    }

    [Fact]
    public void Published_arrays_are_never_mutated_by_later_steps()
    {
        var (session, sim) = Gated();
        using var owned = session;
        var before = session.Snapshot;
        var copy = before.MaterialField.ToArray();
        Assert.True(session.Paint(PaintOp.Material(10, 10, 6, 1)).Wait(10000));
        Assert.True(session.Step(sim.SuggestedDt).Wait(10000));
        // The paint's redraw may be folded into the step's (brush redraws are held to one per publish interval).
        Paths.WaitUntil(() => session.Snapshot.Version > before.Version && session.Snapshot.SimTime >= sim.SuggestedDt - 1e-12);
        Assert.Equal(copy, before.MaterialField);
        Assert.NotSame(before.MaterialField, session.Snapshot.MaterialField);
        Assert.NotEqual(copy, session.Snapshot.MaterialField);
    }

    [Fact]
    public void Inspect_and_overlay_come_from_the_sim_thread_via_the_snapshot()
    {
        var (session, sim) = Gated();
        using var owned = session;
        var g = session.Snapshot.Grid;
        int x = g.Width / 2, y = g.Height - 3;
        session.SelectedCell = (x, y);
        session.Overlay = OverlayKind.Temperature;
        Paths.WaitUntil(() => session.Snapshot.SelectedCell == (x, y) && session.Snapshot.FieldKind == OverlayKind.Temperature);
        var snap = session.Snapshot;
        Assert.True(snap.TryInspect(x, y, out var info));
        Assert.Equal(x, info.X);
        Assert.Equal((int)snap.MaterialField[y * g.Width + x], info.MaterialId);
        Assert.NotNull(snap.Field);
        Assert.False(snap.TryInspect(x + 1, y, out _));
    }

    [Fact]
    public void Play_advances_time_on_the_worker_and_pause_stops_it()
    {
        var (session, sim) = Gated();
        using var owned = session;
        session.SimSpeed = 1.0;
        session.StepDt = sim.SuggestedDt;
        session.Playing = true;
        Paths.WaitUntil(() => session.Snapshot.SimTime > 0, what: "play");
        session.Playing = false;
        Paths.WaitUntil(() => session.Busy == null);
        session.RequestPublish();
        Thread.Sleep(100);
        double t = session.Snapshot.SimTime;
        Thread.Sleep(200);
        Assert.Equal(t, session.Snapshot.SimTime);
    }

    [Fact]
    public void Exceptions_from_model_code_stop_play_and_the_session_keeps_working()
    {
        var (session, sim) = Gated();
        using var owned = session;
        sim.ThrowOnStep = true;
        var t = session.Step(sim.SuggestedDt);
        Assert.Throws<AggregateException>(() => t.Wait(10000));
        Paths.WaitUntil(() => session.Snapshot.Status.Contains("boom"));
        sim.ThrowOnStep = false;
        Assert.True(session.Step(sim.SuggestedDt).Result);
    }

    [Fact]
    public void Switching_models_reloads_the_current_scene_when_the_new_model_has_it()
    {
        using var session = new SimSession(Paths.Catalog, Paths.Neutral);
        var cat = session.Catalog;
        Assert.True(session.SwitchModel(cat.Find("stub")!, false).Wait(30000));
        Assert.True(session.LoadScene("wb:wb-plate").Wait(30000));
        Assert.True(session.SwitchModel(cat.Find("grok-build")!).Wait(60000));
        Paths.WaitUntil(() => session.Snapshot.Model?.Name == "grok-build");
        Assert.Equal("wb:wb-plate", session.Snapshot.CurrentSceneKey);

        Assert.True(session.LoadScene("hull-section").Wait(60000));
        Assert.True(session.SwitchModel(cat.Find("claude-code")!).Wait(60000));
        Paths.WaitUntil(() => session.Snapshot.Model?.Name == "claude-code");
        var snap = session.Snapshot;
        Assert.NotEqual("hull-section", snap.CurrentSceneKey);
        Assert.Contains("isn't in Claude Code", snap.Status);
        Assert.Contains(snap.Scenes, s => s.Source == SceneSource.Model);
        Assert.Contains(snap.Scenes, s => s.Source == SceneSource.Workbench);
    }
}
