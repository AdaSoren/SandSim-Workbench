using System;
using System.Linq;
using SandSim.Core;
using Xunit;

namespace SandSim.Tests;

/// <summary>4b go / no-go: two distant hits stay two frames until they touch, then merge.</summary>
public class Phase4bSeveralFramesTests
{
    private static (World world, EventSolver a, EventSolver b, EventRunner run) TwoHits(double energy, double t0B)
    {
        var world = Scenes.LongShip(out _);
        Func<int, int, bool> anchored = (x, y) => world.GetMaterial(x, y) == MaterialIds.Wall;
        // Hit A near the left end, hit B near the right end, ~21 m apart.
        var a = EventSolver.Open(world, 0, 44, 92, anchored, "hit A");
        a.Sources.Add(new ExplosionSource { Cx = 5, Cy = 11, Radius = 1, Energy = energy, Duration = 1e-3 });
        var b = EventSolver.Open(world, t0B, 467, 92, anchored, "hit B");
        b.Sources.Add(new ExplosionSource { Cx = 58, Cy = 11, Radius = 1, Energy = energy, Duration = 1e-3 });
        var run = new EventRunner();
        run.Add(a); run.Add(b);
        return (world, a, b, run);
    }

    [Fact]
    public void TwoDistantHits_StayTwoFramesUntilTheyTouch_ThenMerge()
    {
        var (world, a, b, run) = TwoHits(1e6, 0.002);
        b.Settings.Cfl = 0.3; // the stricter CFL policy must carry over
        var start = ConservationAudit.Measure(world);
        Assert.False(a.Touches(b));

        // Step until the first merge, checking the two frames never touched while separate.
        while (world.Events.Merges.Count == 0 && run.Running.Count > 0)
        {
            Assert.False(run.Running.Count == 2 && run.Running[0].Touches(run.Running[1]));
            run.Step();
        }
        Assert.True(run.History.Count(h => h.frames == 2) >= 20, "two frames should run separately for a while");
        var merge = Assert.Single(world.Events.Merges);
        Assert.True(merge.Time > 0.002, $"merged at {merge.Time} s");

        // The earlier t0 (A) survives; B is recorded as merged into it; the window is the union plus halo.
        Assert.Equal(a.Frame.Id, merge.SurvivorId);
        Assert.Equal(b.Frame.Id, merge.AbsorbedId);
        Assert.Equal(EventFrameState.Closed, b.Frame.State);
        Assert.Equal(a.Frame.Id, b.Frame.MergedInto);
        Assert.All(b.Frame.Chunks, c => Assert.Contains(c, a.Frame.Chunks));
        Assert.Contains(b.Sources[0], a.Sources);
        Assert.Equal(0.3, a.Settings.Cfl);
        Assert.Same(a, Assert.Single(run.Running));

        Assert.True(run.RunUntilAllSettled());
        Assert.Equal(EventFrameState.Closed, a.Frame.State);
        Assert.Single(world.Events.Merges);
        var end = ConservationAudit.Measure(world);
        Assert.Equal(start.Mass, end.Mass, 6);
        Assert.Equal(2e6, world.Events.InjectedEnergy, 3);
        Assert.True(end.Energy <= start.Energy + world.Events.InjectedEnergy + 1e-9 * start.Energy);
    }

    [Fact]
    public void TwoSmallDistantHits_NeverTouch_StayTwoFrames()
    {
        var (world, a, b, run) = TwoHits(2e5, 0);
        Assert.True(run.RunUntilAllSettled());
        Assert.Empty(world.Events.Merges);
        Assert.Equal(2, run.Finished.Count);
        Assert.All(run.History, h => Assert.True(h.frames == 2 || h.frames <= 1));
        Assert.False(a.Touches(b));
        Assert.Null(a.Frame.MergedInto);
        Assert.Null(b.Frame.MergedInto);
        Assert.True(a.Frame.Chunks.Count > a.Frame.InitialChunkCount && b.Frame.Chunks.Count > b.Frame.InitialChunkCount);
    }
}
