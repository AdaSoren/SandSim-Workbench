using System;
using System.Linq;
using System.Threading;
using SandSim.Core.Harness;
using SandSim.Workbench;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Workbench.Tests;

/// <summary>The Paint tool's plain-words readouts (Tools panel).</summary>
public class BrushTextTests
{
    [Theory]
    [InlineData(PaintPlacement.Loose, CellPhase.Liquid, "loose liquid")]
    [InlineData(PaintPlacement.Loose, CellPhase.Solid, "loose grains")]
    [InlineData(PaintPlacement.Loose, CellPhase.Gas, "gas")]
    [InlineData(PaintPlacement.Solid, CellPhase.Solid, "solid structure")]
    [InlineData(PaintPlacement.Solid, CellPhase.Liquid, "liquid")]
    [InlineData(PaintPlacement.Dust, CellPhase.Solid, "dust in the air")]
    [InlineData(PaintPlacement.Loose, CellPhase.Vacuum, "vacuum")]
    public void Placement_is_described_in_plain_words(PaintPlacement p, CellPhase phase, string expected) =>
        Assert.Equal(expected, BrushText.DescribePlacement(p, phase));

    [Fact]
    public void Auto_readout_names_the_material_and_what_auto_does_with_it() =>
        Assert.Equal("Auto: rp1 -> loose liquid", BrushText.AutoReadout("rp1", PaintPlacement.Loose, CellPhase.Liquid));
}

/// <summary>
/// Jon's report: loose water and RP-1 brushed in mid-air over planet-city-atmosphere seemed to hang there. Through the
/// workbench session (queued paints, Play), with the claude-v2-c plugin: painted while paused the liquid stays put
/// (nothing steps); once playing it falls like a dropped body.
/// </summary>
[Collection("models")]
public class LooseLiquidSessionTests
{
    private readonly ITestOutputHelper _log;
    public LooseLiquidSessionTests(ITestOutputHelper log) { _log = log; }

    /// <summary>Cells and mean height (m) of one material in the snapshot's material field, columns x0..x1.</summary>
    private static (int cells, double yM) Column(SimSnapshot snap, int mat, int x0, int x1)
    {
        var g = snap.Grid;
        int n = 0; double sy = 0;
        for (int y = 0; y < g.Height; y++)
            for (int x = x0; x <= x1; x++)
                if ((int)snap.MaterialField[y * g.Width + x] == mat) { n++; sy += (g.Height - 1 - y + 0.5) * g.CellSizeM + g.OriginYM; }
        return (n, n > 0 ? sy / n : double.NaN);
    }

    [Theory]
    [InlineData("water")]
    [InlineData("rp1")]
    public void Loose_liquid_painted_in_mid_air_stays_while_paused_and_falls_at_g_while_playing(string material)
    {
        using var session = new SimSession(Paths.Catalog, Paths.Neutral, V2.Scenes);
        Assert.True(session.SwitchModel(session.Catalog.Find("claude-v2-c")!, keepScene: false).Wait(120000));
        Assert.True(session.LoadScene("v2:" + PlanetCityVariantSceneTests.Atmosphere).Wait(120000));
        Paths.WaitUntil(() => session.Snapshot.CurrentSceneId == PlanetCityVariantSceneTests.Atmosphere && session.Busy == null, timeoutS: 120);
        var snap0 = session.Snapshot;
        var mat = snap0.Materials.FirstOrDefault(m => m.Name == material);
        Assert.True(mat.Name == material, $"claude-v2-c has no {material}");
        var g = snap0.Grid;
        // 18 m above open ground (the surface is at 132 m), far from the city and the lake.
        int cx = (int)(100 / g.CellSizeM), cy = g.Height - 1 - (int)(150 / g.CellSizeM);
        int x0 = cx - 32, x1 = cx + 32;
        Assert.Equal(0, Column(snap0, mat.Id, x0, x1).cells);

        // Paused: the stroke is applied, then nothing moves (no steps run).
        Assert.False(session.Playing);
        Assert.True(session.Paint(PaintOp.Material(cx, cy, 2, mat.Id, placement: PaintPlacement.Loose)).Wait(60000));
        Paths.WaitUntil(() => Column(session.Snapshot, mat.Id, x0, x1).cells > 0, timeoutS: 30, what: "the stroke in the snapshot");
        var p0 = session.Snapshot;
        var (n0, y0) = Column(p0, mat.Id, x0, x1);
        Thread.Sleep(500);
        session.RequestPublish();
        Thread.Sleep(300);
        var p1 = session.Snapshot;
        Assert.Equal(p0.SimTime, p1.SimTime);
        Assert.Equal((n0, y0), Column(p1, mat.Id, x0, x1));
        _log.WriteLine($"{material}: {n0} cells at {y0:F3} m; paused 0.8 s wall: unchanged (sim time {p1.SimTime:G4} s)");

        // Playing at 1 sim s per wall s (the workbench default is 0.1: ten times slower on screen).
        double t0 = p1.SimTime;
        session.SimSpeed = 1.0;
        var wall = System.Diagnostics.Stopwatch.StartNew();
        session.Playing = true;
        Paths.WaitUntil(() => session.Snapshot.SimTime - t0 >= 0.6, timeoutS: 600, what: "0.6 s of sim time");
        session.Playing = false;
        var steps = session.StepLog.Where(s => s.SimTimeS >= t0 - 1e-12).ToArray();
        _log.WriteLine($"{material}: 0.6 s of sim time took {wall.Elapsed.TotalSeconds:F1} s of wall time at speed 1: {steps.Length} steps of " +
                       $"{session.StepDt:G3} s, {steps.Sum(s => s.WallS):F1} s of it in the model's Step, the rest redraws and audit " +
                       $"(one snapshot {session.LastPublishCostS * 1e3:F0} ms)");
        double auditS = session.Invoke("time ReadAudit", h =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (int k = 0; k < 5; k++) h!.ReadAudit();
            return sw.Elapsed.TotalSeconds / 5;
        }).Result;
        _log.WriteLine($"{material}: one ReadAudit (taken after every step for the audit trail) {auditS * 1e3:F0} ms");
        // Redraws are spaced by their cost (before: redrawn after every step, 196 of 221 s drawing).
        Assert.True(wall.Elapsed.TotalSeconds <= 5 * steps.Sum(s => s.WallS),
            $"only {steps.Sum(s => s.WallS):F1} of {wall.Elapsed.TotalSeconds:F1} s wall went to stepping");
        Paths.WaitUntil(() => session.Busy == null);
        session.RequestPublish();
        Thread.Sleep(200);
        var p2 = session.Snapshot;
        double t = p2.SimTime - t0;
        var (n2, y2) = Column(p2, mat.Id, x0, x1);
        double fell = y0 - y2, ideal = 0.5 * 9.81 * t * t;
        _log.WriteLine($"{material}: after {t:F3} s of play fell {fell:F3} m (free fall {ideal:F3} m), {n2} cells");
        Assert.Equal(n0, n2);
        Assert.True(Math.Abs(fell - ideal) <= 2 * g.CellSizeM + 1e-9, $"{material} fell {fell:F3} m in {t:F3} s, free fall {ideal:F3} m");
    }
}
