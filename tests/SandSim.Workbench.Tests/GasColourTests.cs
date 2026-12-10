using System;
using SandSim.Core.Harness;
using SandSim.Workbench;
using SandSim.Workbench.Animation;
using Xunit;

namespace SandSim.Workbench.Tests;

/// <summary>Game view gas colour modes (heat ramp, material by brightness, material by alpha). Synthetic grids, no model.</summary>
public class GasColourTests
{
    // 0 vacuum, 1 steel (solid), 10 nitrogen (grey-blue gas), 11 plastic (pale yellow; its vapour is a gas cell).
    private static readonly MaterialInfo[] Mats =
    {
        new(0, "vacuum", MaterialInfo.Pack(0, 0, 0)),
        new(1, "steel", MaterialInfo.Pack(150, 150, 160)),
        new(10, "nitrogen", MaterialInfo.Pack(80, 88, 100)),
        new(11, "plastic", MaterialInfo.Pack(216, 210, 160)),
    };

    /// <summary>Render one row of cells: (material, phase, pressure Pa).</summary>
    private static byte[] Row(GasColourMode? mode, MaterialInfo[] mats, params (int Mat, CellPhase Phase, float P)[] cells)
    {
        int n = cells.Length;
        var mat = new float[n]; var p = new float[n]; var ph = new CellPhase[n];
        for (int i = 0; i < n; i++) { mat[i] = cells[i].Mat; p[i] = cells[i].P; ph[i] = cells[i].Phase; }
        var rgba = new byte[n * 4];
        if (mode is GasColourMode m)
            CompositeViews.Render(OverlayKind.Game, n, 1, mat, p, ReadOnlySpan<float>.Empty, ph, ReadOnlySpan<CellPhase>.Empty, mats, rgba, m);
        else
            CompositeViews.Render(OverlayKind.Game, n, 1, mat, p, ReadOnlySpan<float>.Empty, ph, ReadOnlySpan<CellPhase>.Empty, mats, rgba);
        return rgba;
    }

    private static (int R, int G, int B) Px(byte[] rgba, int i) => (rgba[i * 4], rgba[i * 4 + 1], rgba[i * 4 + 2]);

    private static readonly (int, CellPhase, float)[] Mixed =
    {
        (1, CellPhase.Solid, 0f),
        (10, CellPhase.Gas, 101325f),
        (11, CellPhase.Gas, 101325f),
        (10, CellPhase.Gas, 100f),
        (10, CellPhase.Gas, 1e7f),
        (0, CellPhase.Vacuum, 0f),
    };

    [Fact]
    public void Heat_is_the_default_and_ignores_the_gas_material()
    {
        var def = Row(null, Mats, Mixed);
        var heat = Row(GasColourMode.Heat, Mats, Mixed);
        Assert.Equal(def, heat);
        // Nitrogen and plastic vapour at the same pressure: same colour (Jon's "both deep orange").
        Assert.Equal(Px(heat, 1), Px(heat, 2));
    }

    [Theory]
    [InlineData(GasColourMode.Brightness)]
    [InlineData(GasColourMode.Alpha)]
    public void Material_modes_tell_gases_apart_and_follow_pressure(GasColourMode mode)
    {
        var c = Row(mode, Mats, Mixed);
        var heat = Row(GasColourMode.Heat, Mats, Mixed);
        // Solids and vacuum are untouched by the gas mode.
        Assert.Equal(Px(heat, 0), Px(c, 0));
        Assert.Equal(Px(heat, 5), Px(c, 5));
        // Different species at the same pressure get different colours.
        Assert.NotEqual(Px(c, 1), Px(c, 2));
        // Low pressure < 1 atm < 10 MPa in brightness (sum of channels).
        int Sum((int R, int G, int B) x) => x.R + x.G + x.B;
        Assert.True(Sum(Px(c, 3)) < Sum(Px(c, 1)));
        Assert.True(Sum(Px(c, 1)) < Sum(Px(c, 4)));
        // At the top of the range the gas shows its material hue at full brightness.
        var full = CompositeViews.FullBrightness((80, 88, 100));
        Assert.Equal((full.r, full.g, full.b), ((byte)Px(c, 4).R, (byte)Px(c, 4).G, (byte)Px(c, 4).B));
        // Nitrogen keeps its hue: blue is the largest channel, red the smallest.
        var n2 = Px(c, 1);
        Assert.True(n2.B > n2.G && n2.G > n2.R, $"nitrogen {n2}");
    }

    [Fact]
    public void Brightness_scales_the_value_and_alpha_blends_over_the_background()
    {
        var mat = ((byte)216, (byte)210, (byte)160);
        var hue = CompositeViews.FullBrightness(mat);
        Assert.Equal(255, Math.Max(hue.r, Math.Max(hue.g, hue.b)));
        var bg = ((byte)100, (byte)100, (byte)100);
        var b0 = CompositeViews.GasColour(GasColourMode.Brightness, mat, bg, 0);
        var a0 = CompositeViews.GasColour(GasColourMode.Alpha, mat, bg, 0);
        // Brightness ignores the background: faintest gas = hue × floor.
        Assert.Equal((byte)Math.Round(hue.r * CompositeViews.GasFloor), b0.r);
        // Alpha: faintest gas is mostly background.
        Assert.Equal((byte)Math.Round(100 + (hue.r - 100) * CompositeViews.GasFloor), a0.r);
        Assert.Equal(CompositeViews.GasColour(GasColourMode.Brightness, mat, bg, 1), CompositeViews.GasColour(GasColourMode.Alpha, mat, bg, 1));
        // Over a black background the two modes are the same colour.
        var black = ((byte)0, (byte)0, (byte)0);
        for (double t = 0; t <= 1; t += 0.125)
            Assert.Equal(CompositeViews.GasColour(GasColourMode.Brightness, mat, black, t), CompositeViews.GasColour(GasColourMode.Alpha, mat, black, t));
        // NaN amount = faintest, not garbage.
        Assert.Equal(b0, CompositeViews.GasColour(GasColourMode.Brightness, mat, bg, double.NaN));
    }

    [Fact]
    public void Black_gas_material_is_drawn_grey_not_invisible()
    {
        Assert.Equal(((byte)160, (byte)160, (byte)160), CompositeViews.FullBrightness((0, 0, 0)));
        var c = CompositeViews.GasColour(GasColourMode.Brightness, (0, 0, 0), (6, 6, 10), 1);
        Assert.True(c.r > 100);
    }

    [Fact]
    public void Density_drives_the_amount_when_there_is_no_pressure()
    {
        var mat = new float[] { 11, 11 };
        var dens = new float[] { 0.05f, 50f };
        var ph = new[] { CellPhase.Gas, CellPhase.Gas };
        var rgba = new byte[8];
        CompositeViews.Render(OverlayKind.Game, 2, 1, mat, ReadOnlySpan<float>.Empty, dens, ph, ReadOnlySpan<CellPhase>.Empty, Mats, rgba, GasColourMode.Brightness);
        Assert.True(rgba[4] > rgba[0], "denser gas should be brighter");
    }

    [Fact]
    public void Spec_saves_the_gas_colour_and_old_specs_load_as_heat()
    {
        var s = new AnimationSpec();
        Assert.Equal(GasColourMode.Heat, s.Render.GasColour);
        s.Render.Overlay = OverlayKind.Game;
        s.Render.GasColour = GasColourMode.Alpha;
        string json = s.ToJson();
        Assert.Contains("\"gasColour\": \"alpha\"", json);
        var back = AnimationSpec.FromJson(json);
        Assert.Equal(GasColourMode.Alpha, back.Render.GasColour);
        Assert.Equal(GasColourMode.Brightness, AnimationSpec.FromJson(json.Replace("\"alpha\"", "\"brightness\"")).Render.GasColour);
        var old = AnimationSpec.FromJson(json.Replace("\"gasColour\": \"alpha\",", ""));
        Assert.Equal(GasColourMode.Heat, old.Render.GasColour);
    }
}
