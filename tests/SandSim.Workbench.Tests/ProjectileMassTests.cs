using System;
using System.Collections.Generic;
using System.IO;
using SandSim.Core.Harness;
using SandSim.Core.Harness.Stub;
using SandSim.Workbench;
using Xunit;

namespace SandSim.Workbench.Tests;

public class ProjectileMassTests
{
    static readonly GridInfo Grid = new(200, 100, 0.01); // 1 cm cells, 2 × 1 m
    const double Steel = 7850;

    static ProjectileSpec Circle(double radiusM, string material = "steel", double speed = 100, double x = 1, double y = 0.5) => new()
    {
        Name = "p",
        Shape = ProjectileShape.Circle,
        RadiusM = radiusM,
        Material = material,
        SpeedMs = speed,
        Start = StartMode.Position,
        StartXM = x,
        StartYM = y,
    };

    [Fact]
    public void Stub_uses_fixed_density_and_one_metre_depth_times_area()
    {
        var p = Circle(0.05, material: "wall");
        var est = ProjectileMass.Estimate(p, Grid, ProjectileMassTables.Stub());
        double area = Math.PI * 0.05 * 0.05;
        Assert.Equal(area * StubHarness.StubDensityKgM3 * StubHarness.SlabDepthM, est.MassKg!.Value, 6);
        Assert.Equal(0.5 * est.MassKg.Value * 100 * 100, est.KineticEnergyJ!.Value, 6);
        Assert.True(est.Estimated);
        Assert.Equal(StubHarness.StubDensityKgM3, est.DensityKgM3);
        Assert.Equal(1, est.DepthM);
        Assert.False(est.UsedCellCount);
    }

    [Fact]
    public void Grok_style_large_circle_uses_cell_count_times_density_times_one_metre()
    {
        var tables = ProjectileMassTables.Create(
            "grok-build", 1, "1 m implicit", prefersCellCount: true,
            densities: new Dictionary<string, double> { ["wall"] = Steel },
            steelIsWall: true, massOverride: ProjectileMassOverrideKind.Refuse);
        Assert.True(tables.TryDensity("steel", out double rho));
        Assert.Equal(Steel, rho);

        var p = Circle(0.05); // 10 cm across, 1 cm cells — well above two cells
        var placed = EventGeometry.Place(p, Grid);
        Assert.True(placed.Cells.Count >= 2, "expected a rasterised projectile");
        var est = ProjectileMass.Estimate(p, Grid, tables);
        double expect = placed.Cells.Count * 0.01 * 0.01 * 1 * Steel;
        Assert.Equal(expect, est.MassKg!.Value, 6);
        Assert.True(est.UsedCellCount);
        Assert.Equal(placed.Cells.Count, est.CellCount);
        Assert.True(est.Estimated);
        Assert.Equal(0.5 * expect * 100 * 100, est.KineticEnergyJ!.Value, 6);
        Assert.Equal(ProjectileMassOverrideKind.Refuse, tables.MassOverride);
    }

    [Fact]
    public void Claude_style_subcell_projectile_uses_geometric_area()
    {
        var tables = ProjectileMassTables.Create(
            "claude-code", 1, "World.SlabDepthM = 1 m", prefersCellCount: true,
            densities: new Dictionary<string, double> { ["steel"] = Steel },
            massOverride: ProjectileMassOverrideKind.Ignore);
        var p = Circle(0.004); // 8 mm across, smaller than one 1 cm cell
        var est = ProjectileMass.Estimate(p, Grid, tables);
        double area = Math.PI * 0.004 * 0.004;
        Assert.Equal(area * Steel * 1, est.MassKg!.Value, 6);
        Assert.False(est.UsedCellCount);
        Assert.Contains("sub-cell", est.Note, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Unknown_material_has_no_mass_and_explains_unreadable_density()
    {
        var tables = ProjectileMassTables.Create(
            "mystery", 1, "assumed 1 m", prefersCellCount: false,
            densities: new Dictionary<string, double>(),
            densityNote: "No materials.json next to the plugin; the workbench can't read this model's material density.");
        var est = ProjectileMass.Estimate(Circle(0.05, "unobtanium"), Grid, tables);
        Assert.Null(est.MassKg);
        Assert.Null(est.KineticEnergyJ);
        Assert.Contains("can't read", est.Note, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Entrant_materials_files_supply_density_and_known_depth()
    {
        var cat = Paths.Catalog;
        var grok = cat.Find("grok-build");
        var claude = cat.Find("claude-code");
        Assert.NotNull(grok);
        Assert.NotNull(claude);

        var gt = ProjectileMassTables.For(grok, "hull-section");
        Assert.Equal(1, gt.DepthM);
        Assert.Contains("1 m", gt.DepthConvention, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ProjectileMassOverrideKind.Refuse, gt.MassOverride);
        Assert.True(gt.TryDensity("steel", out double gs) && gs == Steel);
        Assert.True(gt.TryDensity("wall", out double gw) && gw == Steel);
        Assert.True(gt.DensitiesReadable);

        var ct = ProjectileMassTables.For(claude, "4-laser-target");
        Assert.Equal(1, ct.DepthM);
        Assert.Contains("SlabDepthM", ct.DepthConvention, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ProjectileMassOverrideKind.Ignore, ct.MassOverride);
        Assert.True(ct.TryDensity("steel", out double cs) && cs == Steel);
        Assert.True(ct.DensitiesReadable);

        Assert.Equal(ProjectileMassOverrideKind.Honour, ProjectileMassTables.Stub().MassOverride);
        Assert.Equal(1, ProjectileMassTables.Stub().DepthM);
    }
}
