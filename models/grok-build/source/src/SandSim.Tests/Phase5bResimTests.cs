using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using SandSim.Core;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Tests;

/// <summary>5a: first and last frames are stored and the world continues from the last (the hole keeps venting,
/// the hull keeps cooling). 5b: detailed motion can be replayed by re-sim from the first frame (state_hash
/// match is best effort).</summary>
public class Phase5bResimTests
{
    private readonly ITestOutputHelper _out;
    public Phase5bResimTests(ITestOutputHelper output) => _out = output;

    internal static (World world, EventSolver ev) RecordedBlast()
    {
        var world = Scenes.LongShip(out _);
        foreach (var chunk in world.Chunks)
            for (int i = 0; i < Chunk.CellCount; i++)
                if (chunk.Cells[i].MaterialId == MaterialIds.Wall) chunk.Cells[i].Temperature = 360; // warm hull
        var ev = EventSolver.Open(world, 0, 44, 92, AnchorSpec.ByMaterial(MaterialIds.Wall), "internal blast", record: true);
        ev.Sources.Add(new ExplosionSource { Cx = 5, Cy = 11, Radius = 1, Energy = 5e6, Duration = 1e-3 });
        return (world, ev);
    }

    [Fact]
    public void Blast_DetailedMotionReplaysByResimFromFirstFrame()
    {
        var (world, ev) = RecordedBlast();
        var probes = new[] { (5, 11), (20, 11), (40, 11), (60, 11) };
        var original = new List<double[]>();
        Action<EventSolver, World> sample = (s, w) =>
            original.Add(new[] { s.Time, s.Frame.Chunks.Count }.Concat(probes.Select(p => w.Gas.PressureAt(p.Item1, p.Item2))).ToArray());
        while (!ev.Settled && ev.Steps < ev.Settings.MaxSteps) { ev.Step(); sample(ev, world); }
        ev.Handoff();

        var replay = new List<double[]>();
        World? rw = null;
        var re = ev.Recording!.Resim(out rw, s => replay.Add(new[] { s.Time, s.Frame.Chunks.Count }
            .Concat(probes.Select(p => rw!.Gas.PressureAt(p.Item1, p.Item2))).ToArray()));

        // Detailed motion (blast pressure history at probes, frame growth) matches step by step.
        Assert.Equal(original.Count, replay.Count);
        for (int i = 0; i < original.Count; i++)
            for (int k = 0; k < original[i].Length; k++)
                Assert.Equal(original[i][k], replay[i][k], 6);
        Assert.Equal(ev.BrokenBonds, re.BrokenBonds);
        bool hashMatch = re.Recording!.LastFrame!.StateHash == ev.Recording.LastFrame!.StateHash;
        _out.WriteLine($"blast re-sim: {replay.Count} steps, same-machine state_hash match: {hashMatch}");
    }

    [Fact]
    public void Bullet_DetailedMotionReplaysByResimFromFirstFrame()
    {
        var world = new World(4, 2, 0.01, MaterialTable.CreateDefault());
        SceneBuilder.FillRect(world, 0, 0, 256, 128, MaterialIds.Vacuum);
        var plate = world.Components.Add(1, "plate");
        var bullet = world.Components.Add(2, "bullet");
        SceneBuilder.FillRect(world, 120, 40, 122, 88, MaterialIds.Aluminium, plate.Id);
        world.BuildBonds(0, 0, 256, 128);
        var ev = EventSolver.Open(world, 0, 120, 64, AnchorSpec.ByRects(MaterialIds.Aluminium, (0, 0, 256, 44), (0, 84, 256, 128)), "bullet", record: true);
        ev.Settings.SettleSteps = 20; ev.Settings.SettleTime = 1e-3; ev.Settings.MaxDt = 1e-4;
        ev.AddProjectile(MaterialIds.Wall, 110, 62, 3, 3, new Vector2(300, 0), bullet.Id);
        var track = new List<(int shards, int broken, Vector2 bulletPos)>();
        Func<EventSolver, (int, int, Vector2)> probe = s =>
        {
            var b = s.Shards.FirstOrDefault(x => x.ComponentIds.Contains(bullet.Id));
            return (s.Shards.Count, s.BrokenBonds, b == null ? default : b.Position);
        };
        while (!ev.Settled && ev.Steps < ev.Settings.MaxSteps) { ev.Step(); track.Add(probe(ev)); }
        ev.Handoff();
        Assert.Contains(track, t => t.bulletPos != default); // the slug left as a body mid-event

        var replay = new List<(int, int, Vector2)>();
        var re = ev.Recording!.Resim(out _, s => replay.Add(probe(s)));
        Assert.Equal(track.Count, replay.Count);
        for (int i = 0; i < track.Count; i++)
        {
            Assert.Equal(track[i].shards, replay[i].Item1);
            Assert.Equal(track[i].broken, replay[i].Item2);
            Assert.True(Vector2.Distance(track[i].bulletPos, replay[i].Item3) < 1e-3f, $"step {i}: {track[i].bulletPos} vs {replay[i].Item3}");
        }
        bool hashMatch = re.Recording!.LastFrame!.StateHash == ev.Recording.LastFrame!.StateHash;
        _out.WriteLine($"bullet re-sim: {replay.Count} steps, same-machine state_hash match: {hashMatch}");
    }
}
