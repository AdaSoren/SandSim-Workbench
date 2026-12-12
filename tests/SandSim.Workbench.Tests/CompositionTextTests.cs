using System;
using System.Linq;
using SandSim.Core.Harness;
using SandSim.Core.Harness.Stub;
using SandSim.Workbench;
using Xunit;

namespace SandSim.Workbench.Tests;

/// <summary>The Inspect tool's "Contents" table (CompositionText): rows, order, and the fallback when a model or a
/// recorded frame reports no composition.</summary>
public class CompositionTextTests
{
    private static CellComponentInfo P(string name, CellComponentKind kind, double kg, double f) => new(name, kind, kg, f);

    [Fact]
    public void No_composition_gives_no_rows()
    {
        Assert.Empty(CompositionText.Rows(null));
        Assert.Empty(CompositionText.Rows(Array.Empty<CellComponentInfo>()));
        Assert.Null(default(CellInfo).Composition);
    }

    [Fact]
    public void The_stub_model_reports_no_composition_so_inspect_is_unchanged()
    {
        using var stub = new StubHarness();
        var ci = stub.InspectCell(stub.Grid.Width / 2, stub.Grid.Height / 2);
        Assert.Null(ci.Composition);
        Assert.Empty(CompositionText.Rows(ci.Composition));
    }

    [Fact]
    public void Rows_are_heaviest_first_with_phase_mass_and_percent()
    {
        var comp = new[]
        {
            P("rp1", CellComponentKind.Gas, 2e-6, 0.002),
            P("rock_dust", CellComponentKind.Dust, 1e-4, 0.1),
            P("steel", CellComponentKind.Solid, 8.9e-4, 0.89),
            P("water", CellComponentKind.Liquid, 4.2e-9, 4.2e-6),
            P("lh2", CellComponentKind.Gas, 7.998e-6, 0.007998),
        };
        var rows = CompositionText.Rows(comp);
        Assert.Equal(new[] { "steel", "rock_dust", "lh2", "rp1", "water" }, rows.Select(r => r.Name));
        Assert.Equal(new[] { "solid", "dust", "gas", "gas", "liquid" }, rows.Select(r => r.Phase));
        Assert.Equal("0.00089", rows[0].Mass);
        Assert.Equal("89.0%", rows[0].Percent);
        Assert.Equal("10.0%", rows[1].Percent);
        Assert.Equal("0.8%", rows[2].Percent);
        Assert.Equal("0.2%", rows[3].Percent);
        Assert.Equal("4.2E-09", rows[4].Mass);
        Assert.Equal("0.00042%", rows[4].Percent);
        for (int k = 1; k < rows.Count; k++) Assert.True(rows[k - 1].MassKg >= rows[k].MassKg);
    }

    [Fact]
    public void Ties_sort_by_name_and_bad_masses_are_skipped()
    {
        var rows = CompositionText.Rows(new[]
        {
            P("oxygen", CellComponentKind.Gas, 1e-5, 0.5),
            P("nitrogen", CellComponentKind.Gas, 1e-5, 0.5),
            P("ghost", CellComponentKind.Gas, double.NaN, 0),
            P("nothing", CellComponentKind.Solid, 0, 0),
        });
        Assert.Equal(new[] { "nitrogen", "oxygen" }, rows.Select(r => r.Name));
        Assert.All(rows, r => Assert.Equal("50.0%", r.Percent));
    }

    [Theory]
    [InlineData(CellComponentKind.Solid, "solid")]
    [InlineData(CellComponentKind.Liquid, "liquid")]
    [InlineData(CellComponentKind.Gas, "gas")]
    [InlineData(CellComponentKind.Dust, "dust")]
    public void Phases_read_in_plain_words(CellComponentKind kind, string expected) =>
        Assert.Equal(expected, CompositionText.PhaseLabel(kind));

    [Theory]
    [InlineData(1.0, "100.0%")]
    [InlineData(0.0, "0.0%")]
    [InlineData(0.002, "0.2%")]
    [InlineData(0.00005, "0.005%")]
    [InlineData(double.NaN, "?")]
    public void Percent_format(double fraction, string expected) =>
        Assert.Equal(expected, CompositionText.FormatPercent(fraction));
}
