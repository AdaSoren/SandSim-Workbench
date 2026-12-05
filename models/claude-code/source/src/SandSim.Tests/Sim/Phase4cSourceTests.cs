using System;
using System.Collections.Generic;
using System.Linq;
using SandSim.Core.Harness;
using SandSim.Core.Sim;
using Xunit;
using Xunit.Abstractions;

namespace SandSim.Tests.Sim;

public class Phase4cSourceTests
{
    private readonly ITestOutputHelper _out;
    public Phase4cSourceTests(ITestOutputHelper output) => _out = output;

    private static List<(double X, double Y)> Circle(double cx, double cy, double r)
        => Enumerable.Range(0, 24).Select(i => (cx + r * Math.Cos(i * Math.PI / 12), cy + r * Math.Sin(i * Math.PI / 12))).ToList();

    private (Simulation Sim, EventFrame F, ProjectileSource P) Shoot(double x, double y, double vx, double vy, double r = 0.01)
    {
        var sim = Phase2aGasFieldTests.Library.CreateSimulation("plates");
        var f = sim.Events.LaunchProjectile(Circle(x, y, r), x, y, vx, vy, "steel", out string? err);
        Assert.Null(err);
        var p = f!.Projectiles[0];
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 200 && f.Status == EventFrameStatus.Running; i++) sim.Step(0.005);
        _out.WriteLine($"{p.Outcome}; impact {p.ImpactSpeedMs:F0} m/s, exit {p.ExitSpeedMs:F1} m/s, peak force {p.PeakForceN:G3} N, contacts {p.Contacts}; {f}; wall {sw.ElapsedMilliseconds} ms");
        return (sim, f, p);
    }

    [Fact]
    public void Bullet_breaks_thin_plastic_and_pits_thick_steel()
    {
        // 2 cm steel slug at 500 m/s down onto the 2 cm plastic plate: straight through.
        var (s1, f1, p1) = Shoot(1.28, 1.1, 0, -500);
        Assert.Equal(EventFrameStatus.Settled, f1.Status);
        Assert.True(p1.Perforated, p1.Outcome);
        Assert.True(p1.ExitSpeedMs > 0 && p1.ExitSpeedMs < 500, $"exit {p1.ExitSpeedMs}");
        Assert.True(f1.BondsBroken > 0, "the plate broke");
        Assert.Equal(0, s1.Audit.Violations);

        // The same slug up into the 8 cm steel plate: stopped, a pit (bonds broken near the face), no hole.
        var (s2, f2, p2) = Shoot(1.28, 0.1, 0, 500);
        Assert.Equal(EventFrameStatus.Settled, f2.Status);
        Assert.False(p2.Perforated, p2.Outcome);
        Assert.StartsWith("pitted", p2.Outcome);
        Assert.Equal(0, s2.Audit.Violations);
        s1.Dispose(); s2.Dispose();
    }

    private static double SpeciesMass(Simulation sim, int species) => sim.Gas.TotalSpeciesMass(species);

    [Fact]
    public void Laser_heats_at_low_power_and_cuts_with_vapour_at_high_power()
    {
        var sim = Phase2aGasFieldTests.Library.CreateSimulation("plates");
        int plastic = sim.World.Materials.RequireId("plastic");
        int sp = sim.World.Materials[plastic].VaporSpecies;
        var (hx, hy) = sim.World.WorldToCell(1.28, 0.91);
        double t0 = sim.World.CellAt(hx, hy).TemperatureK;

        // 1 kW for 1 s: warms the first surface by a few kelvin, nothing melts.
        var f = sim.Events.FireLaser(1.28, 1.2, -90, 1000, 0.02, 1.0);
        for (int i = 0; i < 400 && f.Status == EventFrameStatus.Running; i++) sim.Step(0.01);
        var l = f.Lasers[0];
        _out.WriteLine($"low: absorbed {l.AbsorbedJ:F0} J, melted {l.CellsMelted}, vaporised {l.CellsVaporised}; {f}");
        Assert.True(l.AbsorbedJ > 0.85 * 1000 * 1.0 * 0.9 * 0.9, $"absorbed {l.AbsorbedJ}");
        Assert.Equal(0, l.CellsMelted);
        Assert.Equal(0, l.CellsVaporised);
        double warmest = 0;
        for (int y = hy - 1; y <= hy + 1; y++) for (int x = hx - 2; x <= hx + 2; x++) warmest = Math.Max(warmest, sim.World.CellAt(x, y).TemperatureK);
        Assert.True(warmest > t0 + 1, $"warmed {warmest - t0} K");
        Assert.Equal(0, sim.Audit.Violations);
        sim.Dispose();

        // 1 MW for 2 s: melts and vaporises through the 2 cm plastic plate; the field gains that vapour.
        sim = Phase2aGasFieldTests.Library.CreateSimulation("plates");
        double gas0 = SpeciesMass(sim, sp);
        f = sim.Events.FireLaser(1.28, 1.2, -90, 1e6, 0.02, 2.0);
        var swh = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 3200 && f.Status == EventFrameStatus.Running; i++) sim.Step(0.01);
        _out.WriteLine($"settled at {sim.World.SimTime:F2} s, wall {swh.ElapsedMilliseconds} ms");
        l = f.Lasers[0];
        double gained = SpeciesMass(sim, sp) - gas0;
        _out.WriteLine($"high: absorbed {l.AbsorbedJ:G3} J, melted {l.CellsMelted}, vaporised {l.CellsVaporised} ({l.VaporisedKg:G3} kg), vapour gained {gained:G3} kg; {f}");
        Assert.Equal(EventFrameStatus.Settled, f.Status);
        Assert.True(l.CellsVaporised >= 4, "both rays went through both cells");
        // A hole straight through the plate under the beam.
        Assert.Equal(0, sim.World.MaterialAt(hx, hy));
        Assert.Equal(0, sim.World.MaterialAt(hx, hy + 1));
        Assert.True(Math.Abs(gained - l.VaporisedKg) < 1e-6 * Math.Max(1, l.VaporisedKg) + 1e-9, $"vapour {gained} vs removed {l.VaporisedKg}");
        Assert.Equal(0, sim.Audit.Violations);
        sim.Dispose();
    }

    [Fact]
    public void Laser_ablation_in_vacuum_pushes_the_target_along_the_beam()
    {
        var sim = Phase2aGasFieldTests.Library.CreateSimulation("laser-target");
        var body = Assert.Single(sim.Bodies.Bodies);
        var (x0, _) = sim.Bodies.CentreOfMass(body);
        var f = sim.Events.FireLaser(0.1, 0.32, 0, 1e6, 0.02, 1.5);
        for (int i = 0; i < 400 && f.Status == EventFrameStatus.Running; i++) sim.Step(0.01);
        var l = f.Lasers[0];
        body = Assert.Single(sim.Bodies.Bodies);
        var (vx, vy) = sim.Bodies.Velocity(body);
        double p = body.MassKg * vx;
        _out.WriteLine($"vaporised {l.CellsVaporised} ({l.VaporisedKg:G3} kg), recoil {l.RecoilNs:G3} N·s, body p {p:G3} N·s, v ({vx:G3}, {vy:G3}), KE {l.RecoilKineticJ:G3} J; {f}");
        Assert.True(l.CellsVaporised > 0);
        Assert.True(l.RecoilNs > 0);
        Assert.True(vx > 0, "pushed along the beam (+x), away from the laser");
        Assert.True(Math.Abs(vy) < 0.2 * vx, $"mostly along the beam: vy {vy}");
        Assert.True(Math.Abs(p - l.RecoilNs) < 0.2 * l.RecoilNs, $"body momentum {p} vs recoil {l.RecoilNs}");
        // Keep flying: it moves on.
        for (int i = 0; i < 20; i++) sim.Step(0.01);
        Assert.True(sim.Bodies.CentreOfMass(Assert.Single(sim.Bodies.Bodies)).X > x0);
        Assert.Equal(0, sim.Audit.Violations);
        sim.Dispose();
    }

    [Fact]
    public void Harness_launches_projectile_and_laser_with_clean_audit()
    {
        using var h = new SandSimHarness();
        h.LoadScene("plates");
        var tracker = new AuditTracker();
        tracker.Record(h.ReadAudit());
        var bullet = new ProjectileSpec { Name = "slug", RadiusM = 0.01, Material = "steel", SpeedMs = 500, DirectionDeg = -90,
            Start = StartMode.DistanceBeforeTarget, TargetXM = 1.28, TargetYM = 0.92, StartDistanceM = 0.1 };
        Assert.True(h.TryLaunchEvent(bullet, out int pid, out string? err), err);
        var beam = new LaserSpec { Name = "beam", OriginXM = 0.6, OriginYM = 1.2, DirectionDeg = -90, PowerW = 1e4, BeamWidthM = 0.02, PulseDurationS = 0.2 };
        Assert.True(h.TryLaunchEvent(beam, out int lid, out err), err);
        for (int i = 0; i < 20; i++) { h.Step(0.05); tracker.Record(h.ReadAudit()); }
        Assert.Contains(h.Events, e => e.Id == pid || e.Id == lid);
        Assert.Equal(0, tracker.EnergyGainCount);
        Assert.Equal(0, tracker.MassDriftCount);
    }
}
