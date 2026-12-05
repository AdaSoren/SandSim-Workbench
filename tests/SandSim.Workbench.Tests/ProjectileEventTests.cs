using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using SandSim.Core.Harness;
using SandSim.Workbench;
using Xunit;

namespace SandSim.Workbench.Tests;

/// <summary>Workbench-side fixes from the 6 Dec projectile investigation.</summary>
[Collection("models")]
public class ProjectileEventTests
{
    static (SimSession Session, GatedHarness Sim) Gated(string scene = "stub-plate")
    {
        var sim = new GatedHarness();
        var session = new SimSession(ModelCatalog.InProcess(("gated", () => sim)), Paths.Neutral);
        Assert.True(session.SwitchModel(session.Catalog.Entries[0], keepScene: false).Wait(10000));
        Assert.True(session.LoadScene(scene).Wait(10000));
        Paths.WaitUntil(() => session.Snapshot.HasSim && session.Snapshot.CurrentSceneId == scene, what: "scene snapshot");
        return (session, sim);
    }

    static ProjectileSpec Aimed(SimSnapshot snap)
    {
        var p = new ProjectileSpec { Name = "t" };
        LauncherDefaults.Apply(p, new LaserSpec(), new BlastSpec(), snap.Grid, snap.IsSolid);
        return p;
    }

    [Fact]
    public void Launch_uses_a_copy_so_later_ui_edits_and_the_sim_thread_never_share_the_spec()
    {
        var (session, sim) = Gated();
        using var owned = session;
        var p = Aimed(session.Snapshot);
        p.SpeedMs = 321;
        sim.Gate.Reset();
        var step = session.Step(session.StepDt);            // the sim thread is busy in model code
        Paths.WaitUntil(() => session.Busy != null, what: "busy");
        var launch = session.Launch(p);                      // queued behind it
        p.SpeedMs = 999;                                     // the UI keeps editing its object
        p.Material = "edited";
        sim.Gate.Set();
        Assert.True(launch.Wait(10000));
        Assert.True(step.Result);
        var sent = SpecJson.Deserialize<EventSpec>(sim.LaunchedJson.Single()) as ProjectileSpec;
        Assert.NotNull(sent);
        Assert.Equal(321, sent!.SpeedMs);
        Assert.NotEqual("edited", sent.Material);
        Assert.Equal(0, p.AtTimeS);                          // the sim thread didn't write to the caller's object
    }

    [Fact]
    public void Track_predicts_contact_and_ignores_cells_the_sim_stamps_for_the_projectile()
    {
        var g = new GridInfo(100, 20, 0.01);
        // A wall at x = 60..61; the projectile's own stamped cells (x 20..25) must not count.
        Func<int, int, bool> solidBefore = (x, y) => x is 60 or 61;
        var p = new ProjectileSpec { Shape = ProjectileShape.Circle, RadiusM = 0.03, SpeedMs = 100, DirectionDeg = 0, Start = StartMode.Position, StartXM = 0.23, StartYM = 0.10 };
        var t = ProjectileTrack.Create(7, p, 1.0, g, solidBefore);
        // Front of the disc at 0.26 m, wall face at 0.60 m: about 0.34 m / 100 m/s = 3.4 ms (to within half a cell).
        Assert.InRange(t.ContactAfterS, 0.0033, 0.0035);
        var (x, _, inFlight) = t.PoseAt(1.002);
        Assert.True(inFlight);
        Assert.Equal(0.43, x, 6);
        Assert.False(t.PoseAt(1.010).InFlight);
        Assert.Equal(0.0002, t.StepCap(1.0)!.Value, 9);     // 2 cells of 1 cm at 100 m/s
        Assert.Null(t.StepCap(2.0));                         // long after contact: no cap

        var miss = ProjectileTrack.Create(8, p, 0, g, (_, _) => false);
        Assert.False(miss.HitsSomething);
        Assert.True(double.IsFinite(miss.ExitAfterS));
    }

    [Fact]
    public void Steps_during_a_projectile_approach_are_capped_to_a_couple_of_cells()
    {
        var (session, sim) = Gated();
        using var owned = session;
        var snap = session.Snapshot;
        var p = Aimed(snap);
        p.SpeedMs = 500;
        var r = session.Launch(p).Result;
        Assert.True(r.Ok, r.Error);
        Assert.Single(session.Tracks);
        session.EventFrameStep = 1e-3;
        Assert.True(session.Step(0.01).Result);
        double cap = 2 * snap.Grid.CellSizeM / 500;
        lock (sim.Log) Assert.Equal(cap, sim.StepDts[^1], 12);

        session.ApproachCellsPerFrame = 0;                  // off: back to the event frame step
        if (session.Snapshot.AnyEventActive)
        {
            Assert.True(session.Step(0.01).Result);
            lock (sim.Log) Assert.Equal(1e-3, sim.StepDts[^1], 12);
        }
        Assert.True(session.LoadScene("stub-plate").Wait(10000));
        Assert.Empty(session.Tracks);                         // tracks are per scene load
    }

    [Fact]
    public void Play_takes_whole_fixed_steps_while_an_event_is_active()
    {
        var (session, sim) = Gated();
        using var owned = session;
        var p = Aimed(session.Snapshot);
        p.SpeedMs = 2;                                        // ~0.1 s of flight: active for the whole test
        Assert.True(session.Launch(p).Result.Ok);
        Assert.True(session.Snapshot.AnyEventActive || sim.Events.Any(e => SimSession.IsEventActive(e.State)));
        lock (sim.Log) sim.StepDts.Clear();
        session.ApproachCellsPerFrame = 0;
        session.EventFrameStep = 2e-3;
        session.SimSpeed = 0.05;                              // slow, so partial steps would show up
        session.Playing = true;
        Thread.Sleep(400);
        session.Playing = false;
        Paths.WaitUntil(() => session.Busy == null && session.PendingRequests == 0, what: "idle");
        double[] dts;
        lock (sim.Log) dts = sim.StepDts.ToArray();
        Assert.NotEmpty(dts);
        Assert.True(session.Snapshot.AnyEventActive, "the event should still be in flight");
        Assert.All(dts, d => Assert.Equal(2e-3, d, 12));
    }

    [Fact]
    public void Default_aim_finds_horizontal_plates_from_above_and_keeps_walls_from_the_left()
    {
        var g = new GridInfo(200, 100, 0.01);
        var p = new ProjectileSpec();
        // Horizontal plates at rows 20..21 and 70..77, nothing on the middle row.
        LauncherDefaults.Apply(p, new LaserSpec(), new BlastSpec(), g, (x, y) => x >= 10 && x < 190 && (y is >= 20 and <= 21 || y is >= 70 and <= 77));
        Assert.Equal(-90, p.DirectionDeg);
        Assert.True(g.TryWorldToCellIndex(p.TargetXM, p.TargetYM, out int tx, out int ty));
        Assert.Equal(20, ty);
        Assert.Equal(100, tx);
        var (sx, sy) = EventGeometry.ProjectileStart(p);
        Assert.True(sy > p.TargetYM && g.TryWorldToCellIndex(sx, sy + p.RadiusM, out _, out _));

        var q = new ProjectileSpec();
        LauncherDefaults.Apply(q, new LaserSpec(), new BlastSpec(), g, (x, y) => x is 120 or 121);
        Assert.Equal(0, q.DirectionDeg);
        Assert.True(g.TryWorldToCellIndex(q.TargetXM, q.TargetYM, out int wx, out _));
        Assert.Equal(120, wx);
    }

    [Fact]
    public void Unbonded_structure_warning_needs_solid_cells_and_zero_bonds()
    {
        var solid = new float[] { 0, 3, 0 };
        Assert.NotNull(StructureWarnings.Unbonded(new Dictionary<string, double> { ["bonds_intact"] = 0 }, solid));
        Assert.Null(StructureWarnings.Unbonded(new Dictionary<string, double> { ["bonds"] = 471 }, solid));
        Assert.Null(StructureWarnings.Unbonded(new Dictionary<string, double> { ["bonds_intact"] = 0 }, new float[3]));
        Assert.Null(StructureWarnings.Unbonded(new Dictionary<string, double>(), solid));
    }

    [Fact]
    public void Identical_launches_through_the_session_give_identical_results_on_grok_build()
    {
        var cat = Paths.Catalog;
        var entry = cat.Find("grok-build")!;
        float[] Run()
        {
            using var s = new SimSession(cat, Paths.Neutral);
            Assert.True(s.SwitchModel(entry, keepScene: false).Wait(60000));
            Assert.True(s.LoadScene("bullet-plate").Wait(60000));
            Paths.WaitUntil(() => s.Snapshot.CurrentSceneId == "bullet-plate", what: "scene");
            var p = Aimed(s.Snapshot);
            Assert.True(s.Launch(p).Result.Ok);
            Assert.True(s.Step(s.StepDt, 12).Wait(120000));
            var mat = new float[s.Snapshot.Grid.CellCount];
            Assert.True(s.Invoke("read", h => h!.ReadOverlay(OverlayKind.Material, mat)).Result);
            return mat;
        }
        Assert.Equal(Run(), Run());
    }
}
