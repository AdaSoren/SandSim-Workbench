using System;
using System.Linq;
using SandSim.Core.Harness;
using SandSim.Core.Sim;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Tests.Sim;

/// <summary>
/// 5a go / no-go: an event stores its first and last frames, and the world continues from the
/// last one (the hole keeps venting, the hull keeps cooling).
/// </summary>
public class Phase5aFrameStoreTests
{
    private readonly ITestOutputHelper _out;
    public Phase5aFrameStoreTests(ITestOutputHelper output) => _out = output;

    /// <summary>Hottest solid cell in a world-space box (hull around the blast).</summary>
    internal static double MaxSolidK(World w, Cell[] cells, double x0, double y0, double x1, double y1)
    {
        var (cx0, cy1) = w.WorldToCell(x0, y0);
        var (cx1, cy0) = w.WorldToCell(x1, y1);
        double t = 0;
        for (int y = Math.Max(0, cy0); y <= Math.Min(w.HeightCells - 1, cy1); y++)
            for (int x = Math.Max(0, cx0); x <= Math.Min(w.WidthCells - 1, cx1); x++)
            {
                ref readonly var c = ref cells[w.Index(x, y)];
                if (c.Material != 0) t = Math.Max(t, c.TemperatureK);
            }
        return t;
    }

    internal static (Simulation Sim, EventFrame F) Blast()
    {
        var sim = Phase2aGasFieldTests.Library.CreateSimulation("long-ship");
        for (int i = 0; i < 5; i++) sim.Step(0.1);
        var f = sim.Events.Explode(6.25, 6.3, 0.8, Phase4aFrameTests.BlastJ, 0.005);
        for (int i = 0; i < 500 && f.Status == EventFrameStatus.Running; i++) sim.Step(0.01);
        return (sim, f);
    }

    [Fact]
    public void FirstAndLastFramesAreStored_AndTheWorldContinuesFromTheLast()
    {
        var (sim, f) = Blast();
        var w = sim.World;
        Assert.Equal(EventFrameStatus.Settled, f.Status);
        var rec = Assert.IsType<EventRecording>(f.Recording);
        Assert.Same(rec, sim.Recordings[f.Id]);
        var first = rec.FirstFrame;
        var last = Assert.IsType<SimState>(rec.LastFrame);
        _out.WriteLine($"first t={first.SimTime:F2} s, last t={last.SimTime:F2} s ({rec.EndReason}), {rec.StepDts.Count} outer steps, "
            + $"{rec.Launches.Count} launch(es); state {last.Bytes / 1e6:F1} MB; hash {last.StateHash:X16}");

        // First frame: the world before the blast (the patch intact, no vent, nothing injected yet).
        Assert.Equal(0.5, first.SimTime, 9);
        Assert.Empty(first.Vents);
        Assert.True(first.InjectedEnergyJ < 1);
        Assert.Equal("explosion", Assert.Single(rec.Launches).Kind);
        // Last frame: the handoff state, the world right after the frame settled.
        Assert.Equal("VentHandoff", rec.EndReason);
        Assert.Single(last.Vents);
        Assert.Equal(w.SimTime, last.SimTime, 12);
        Assert.Equal(sim.CaptureState().StateHash, last.StateHash);
        Assert.True(first.Bonds.Zip(last.Bonds).Count(p => p.First != p.Second) >= 1, "the crack is in the last frame, not the first");

        // The world continues from the last frame: load it into a fresh copy of the scene.
        var resumed = Phase2aGasFieldTests.Library.CreateSimulation("long-ship");
        resumed.RestoreState(last);
        Assert.Equal(last.StateHash, resumed.CaptureState().StateHash);
        var rw = resumed.World;
        int cabin = resumed.Gas.NodeAt(rw.WorldToCell(10.0, 4.5).X, rw.WorldToCell(10.0, 4.5).Y);
        var vent = Assert.Single(resumed.Gas.Vents);
        double p0 = resumed.Gas.NodePressure(cabin), vented0 = vent.MassVentedKg;
        var (m0, _) = resumed.Totals();
        resumed.SlowDt = 1.0;
        sim.SlowDt = 1.0;
        for (int i = 0; i < 30; i++)
        {
            resumed.Step(1.0);
            sim.Step(1.0);
        }
        double p1 = resumed.Gas.NodePressure(cabin);
        _out.WriteLine($"resumed: cabin {p0:F0} -> {p1:F0} Pa in 30 s, vented {vent.MassVentedKg - vented0:G4} kg");
        _out.WriteLine($"original vs resumed after 30 s: hash {sim.CaptureState().StateHash:X16} vs {resumed.CaptureState().StateHash:X16}");
        Assert.True(p1 < p0 - 100, "the hole keeps venting");
        Assert.True(vent.MassVentedKg > vented0 + 1.0);
        Assert.Equal(m0, resumed.Totals().MassKg, 6);
        Assert.Equal(0, resumed.Audit.Violations);
        // Same machine, same steps: the resumed world tracks the original.
        Assert.Equal(sim.Gas.NodePressure(cabin), p1, 6);
        sim.Dispose(); resumed.Dispose();
    }

    [Fact]
    public void LaserHeatedHull_KeepsCoolingFromTheLastFrame()
    {
        var sim = Phase2aGasFieldTests.Library.CreateSimulation("long-ship");
        var w = sim.World;
        // 5 MW for 1 s onto the outside of the ceiling at x = 25 m: heats the hull, melts nothing.
        var f = sim.Events.FireLaser(25.0, 9.0, -90, 5e6, 0.1, 1.0);
        for (int i = 0; i < 300 && f.Status == EventFrameStatus.Running; i++) sim.Step(0.01);
        Assert.Equal(EventFrameStatus.Settled, f.Status);
        Assert.Equal(0, f.Lasers[0].CellsMelted);
        var last = Assert.IsType<SimState>(f.Recording!.LastFrame);
        double hot0 = MaxSolidK(w, last.Cells, 24.5, 7.2, 25.5, 7.6);
        Assert.True(MaxSolidK(w, f.Recording.FirstFrame.Cells, 24.5, 7.2, 25.5, 7.6) < 294, "first frame: cold hull");
        Assert.True(hot0 > 350, $"last frame: a hot spot ({hot0:F0} K)");

        var resumed = Phase2aGasFieldTests.Library.CreateSimulation("long-ship");
        resumed.RestoreState(last);
        resumed.SlowDt = 1.0;
        var rw = resumed.World;
        double prev = hot0;
        string trace = $"{hot0:F0}";
        for (int k = 0; k < 6; k++)
        {
            for (int i = 0; i < 5; i++) resumed.Step(1.0);
            double t = MaxSolidK(rw, rw.Cells, 24.5, 7.2, 25.5, 7.6);
            trace += $" -> {t:F0}";
            Assert.True(t < prev, $"the hot spot keeps cooling: {trace}");
            prev = t;
        }
        _out.WriteLine($"hull hot spot every 5 s after handoff: {trace} K; radiated {resumed.Thermal.LastRadiatedJ:G3} J in the last step");
        Assert.Equal(0, resumed.Audit.Violations);
        sim.Dispose(); resumed.Dispose();
    }

    [Fact]
    public void Harness_ExposesFirstAndLastFrames()
    {
        using var h = new SandSimHarness();
        h.LoadScene("plates");
        var beam = new LaserSpec { Name = "beam", OriginXM = 1.28, OriginYM = 1.2, DirectionDeg = -90, PowerW = 2e5, BeamWidthM = 0.02, PulseDurationS = 0.2 };
        Assert.True(h.TryLaunchEvent(beam, out int id, out string? err), err);
        var e = Assert.Single(h.Events);
        Assert.True(e.HasFirstFrame);
        Assert.False(e.HasLastFrame);
        Assert.Null(h.GetEventFrame(id, EventFrameWhich.Last));
        for (int i = 0; i < 40 && h.Events[0].State == EventState.Running; i++) h.Step(0.05);
        e = Assert.Single(h.Events);
        Assert.Equal(EventState.Settled, e.State);
        Assert.True(e.HasFirstFrame && e.HasLastFrame);
        var first = Assert.IsType<FrameSnapshot>(h.GetEventFrame(id, EventFrameWhich.First));
        var last = Assert.IsType<FrameSnapshot>(h.GetEventFrame(id, EventFrameWhich.Last));
        Assert.True(first.SimTime < last.SimTime);
        float hot(FrameSnapshot f) => f.Overlays[OverlayKind.Temperature].Where(t => !float.IsNaN(t)).Max();
        _out.WriteLine($"first t={first.SimTime:F2} max {hot(first):F0} K; last t={last.SimTime:F2} max {hot(last):F0} K");
        Assert.True(hot(last) > hot(first) + 50, "the heated spot is in the last frame only");
        Assert.True(h.SimTime >= last.SimTime, "rendering a stored frame leaves the live sim alone");
    }
}
