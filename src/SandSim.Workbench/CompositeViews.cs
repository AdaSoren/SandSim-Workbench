using System.Collections.Generic;
using System;
using SandSim.Core.Harness;

namespace SandSim.Workbench;

/// <summary>
/// The two workbench-only views, OverlayKind.Game and OverlayKind.Phase. Both are built from the
/// Material overlay plus the gas Pressure (or Density) overlay; models
/// don't implement them.
/// </summary>
public static class CompositeViews
{
    public static bool IsComposite(OverlayKind k) => k is OverlayKind.Game or OverlayKind.Phase;

    /// <summary>Overlay the session should read from the model for a requested view.</summary>
    public static OverlayKind ModelOverlayFor(OverlayKind requested) => IsComposite(requested) ? OverlayKind.Material : requested;

    /// <summary>Phase-change highlight colour.</summary>
    public static readonly (byte R, byte G, byte B) Changed = (255, 40, 220);
    /// <summary>Faint gas dot colour in the Phase view.</summary>
    public static readonly (byte R, byte G, byte B) GasDot = (120, 140, 180);
    private static readonly (byte R, byte G, byte B) LiquidTint = (70, 130, 255);

    /// <summary>Per-cell phase for every cell (length width × height).</summary>
    public static void ComputePhases(MaterialPhaseTable phases, ReadOnlySpan<float> material, ReadOnlySpan<float> pressure,
        ReadOnlySpan<float> density, Span<CellPhase> dest, ReadOnlySpan<float> temperature = default)
    {
        for (int i = 0; i < dest.Length; i++)
        {
            float m = i < material.Length ? material[i] : 0;
            float p = i < pressure.Length ? pressure[i] : float.NaN;
            float d = i < density.Length ? density[i] : float.NaN;
            float t = i < temperature.Length ? temperature[i] : float.NaN;
            dest[i] = phases.PhaseOf(m, p, d, t);
        }
    }

    /// <summary>
    /// Render Game or Phase into <paramref name="rgba"/> (width × height × 4).
    /// <paramref name="previousPhases"/> (Phase view only) is the phase map of the previous step; cells whose phase
    /// differs are highlighted. Null = no previous step, nothing highlighted.
    /// </summary>
    public static void Render(OverlayKind kind, int width, int height, ReadOnlySpan<float> material, ReadOnlySpan<float> pressure,
        ReadOnlySpan<float> density, ReadOnlySpan<CellPhase> phases, ReadOnlySpan<CellPhase> previousPhases,
        IReadOnlyList<MaterialInfo> materials, Span<byte> rgba, GasColourMode gasMode = GasColourMode.Heat)
    {
        int n = width * height;
        if (rgba.Length < n * 4) throw new ArgumentException("RGBA buffer too small.", nameof(rgba));
        var palette = new (byte r, byte g, byte b)[Math.Max(1, MaxId(materials) + 1)];
        Array.Fill(palette, ((byte)255, (byte)0, (byte)255));
        foreach (var m in materials)
            if (m.Id >= 0 && m.Id < palette.Length) palette[m.Id] = (m.R, m.G, m.B);
        var bg = palette.Length > 0 ? palette[0] : ((byte)0, (byte)0, (byte)0);
        if (bg.Item1 == 0 && bg.Item2 == 0 && bg.Item3 == 0) bg = (6, 6, 10);

        var (pMin, pMax, pLog) = OverlayColorizer.DefaultRange(OverlayKind.Pressure);
        bool havePressure = pressure.Length >= n;
        var (dMin, dMax, dLog) = OverlayColorizer.DefaultRange(OverlayKind.Density);
        bool compare = kind == OverlayKind.Phase && previousPhases.Length >= n && phases.Length >= n;

        for (int i = 0; i < n; i++)
        {
            int x = i % width, y = i / width;
            int id = i < material.Length && !float.IsNaN(material[i]) && material[i] > 0 ? (int)material[i] : 0;
            var mc = id < palette.Length ? palette[id] : OverlayColorizer.CategoryColor(id);
            CellPhase ph = i < phases.Length ? phases[i] : CellPhase.Vacuum;
            (byte r, byte g, byte b) c;

            if (kind == OverlayKind.Game)
            {
                switch (ph)
                {
                    case CellPhase.Solid:
                        c = mc;
                        break;
                    case CellPhase.Liquid:
                        c = Mix(mc, (255, 255, 255), 0.25);
                        break;
                    case CellPhase.Gas:
                        double t = havePressure && MaterialPhaseTable.IsGas(pressure[i])
                            ? OverlayColorizer.Normalise(pressure[i], pMin, pMax, pLog)
                            : i < density.Length && float.IsFinite(density[i]) ? OverlayColorizer.Normalise(density[i], dMin, dMax, dLog) : 0;
                        c = GasColour(gasMode, mc, bg, t);
                        break;
                    default:
                        c = bg;
                        break;
                }
            }
            else
            {
                switch (ph)
                {
                    case CellPhase.Solid:
                        c = mc;
                        break;
                    case CellPhase.Liquid:
                        c = Mix(Mix(mc, (255, 255, 255), 0.2), LiquidTint, 0.35);
                        break;
                    case CellPhase.Gas:
                        // Sparse dots on a fixed lattice: no solid fill, no shimmer between frames.
                        c = (x % 3 == 1 && y % 3 == 1) ? GasDot : bg;
                        break;
                    default:
                        c = bg;
                        break;
                }
                if (compare && previousPhases[i] != ph)
                {
                    c = IsBoundary(previousPhases, phases, width, height, x, y) ? Changed : Mix(c, Changed, 0.45);
                }
            }
            int o = i * 4;
            rgba[o] = c.r; rgba[o + 1] = c.g; rgba[o + 2] = c.b; rgba[o + 3] = 255;
        }
    }

    /// <summary>A changed cell on the edge of a changed region (some 4-neighbour unchanged or off-grid).</summary>
    private static bool IsBoundary(ReadOnlySpan<CellPhase> prev, ReadOnlySpan<CellPhase> cur, int w, int h, int x, int y)
    {
        return Unchanged(prev, cur, w, h, x - 1, y) || Unchanged(prev, cur, w, h, x + 1, y)
            || Unchanged(prev, cur, w, h, x, y - 1) || Unchanged(prev, cur, w, h, x, y + 1);
    }

    private static bool Unchanged(ReadOnlySpan<CellPhase> prev, ReadOnlySpan<CellPhase> cur, int w, int h, int x, int y)
    {
        if ((uint)x >= (uint)w || (uint)y >= (uint)h) return true;
        int i = y * w + x;
        return prev[i] == cur[i];
    }

    /// <summary>Lowest brightness (Brightness mode) or opacity (Alpha mode) of the faintest gas, so thin gas stays visible.</summary>
    public const double GasFloor = 0.15;

    /// <summary>
    /// Game-view colour of one gas cell. <paramref name="material"/> is the cell's material colour (for a gas-only cell
    /// the model's Material overlay gives the dominant gas species); <paramref name="t"/> is the 0..1 amount
    /// (normalised pressure, or density when there is no gas pressure).
    /// </summary>
    public static (byte r, byte g, byte b) GasColour(GasColourMode mode, (byte r, byte g, byte b) material, (byte r, byte g, byte b) background, double t)
    {
        t = double.IsFinite(t) ? Math.Clamp(t, 0, 1) : 0;
        switch (mode)
        {
            case GasColourMode.Brightness:
            {
                var hue = FullBrightness(material);
                double v = GasFloor + (1 - GasFloor) * t;
                return ((byte)Math.Round(hue.r * v), (byte)Math.Round(hue.g * v), (byte)Math.Round(hue.b * v));
            }
            case GasColourMode.Alpha:
                return Mix(background, FullBrightness(material), GasFloor + (1 - GasFloor) * t);
            default:
                // Pressure-view ramp, kept a little translucent over the background so solids stand out.
                return Mix(background, OverlayColorizer.Ramp(0.12 + 0.88 * t), 0.8);
        }
    }

    /// <summary>The colour scaled so its brightest channel is 255 (same hue and saturation, full HSV value). Black stays grey.</summary>
    public static (byte r, byte g, byte b) FullBrightness((byte r, byte g, byte b) c)
    {
        int max = Math.Max(c.r, Math.Max(c.g, c.b));
        if (max == 0) return (160, 160, 160);
        double k = 255.0 / max;
        return ((byte)Math.Round(c.r * k), (byte)Math.Round(c.g * k), (byte)Math.Round(c.b * k));
    }

    private static int MaxId(IReadOnlyList<MaterialInfo> materials)
    {
        int n = 0;
        foreach (var m in materials) n = Math.Max(n, m.Id);
        return n;
    }

    private static (byte r, byte g, byte b) Mix((byte r, byte g, byte b) a, (byte r, byte g, byte b) b, double t) =>
        ((byte)Math.Round(a.r + (b.r - a.r) * t), (byte)Math.Round(a.g + (b.g - a.g) * t), (byte)Math.Round(a.b + (b.b - a.b) * t));
}

/// <summary>How the Game view colours gas cells.</summary>
public enum GasColourMode
{
    /// <summary>Pressure heat ramp (the original look; material ignored).</summary>
    Heat = 0,
    /// <summary>Material hue; brightness (HSV value) follows pressure / density.</summary>
    Brightness = 1,
    /// <summary>Material hue at full brightness; opacity over the background follows pressure / density.</summary>
    Alpha = 2,
}

/// <summary>
/// Remembers the phase map of the previously displayed step so the Phase view can highlight changes.
/// Keyed by the displayed frame (live snapshot version, timeline index or stored event frame), so redraws of
/// the same frame keep the same comparison.
/// </summary>
public sealed class PhaseChangeTracker
{
    private CellPhase[] _prev = Array.Empty<CellPhase>();
    private CellPhase[] _cur = Array.Empty<CellPhase>();
    private (int Generation, string Frame)? _prevKey, _curKey;

    public ReadOnlySpan<CellPhase> Current => _cur;
    public ReadOnlySpan<CellPhase> Previous => _prevKey == null ? ReadOnlySpan<CellPhase>.Empty : _prev;

    public void Reset()
    {
        _prevKey = _curKey = null;
    }

    /// <summary>Record the phases of the frame identified by <paramref name="key"/>.</summary>
    public void Update(int generation, string frame, ReadOnlySpan<CellPhase> phases)
    {
        var key = (generation, frame);
        if (_curKey == key)
        {
            if (_cur.Length != phases.Length) { _cur = phases.ToArray(); _prevKey = null; }
            else phases.CopyTo(_cur);
            return;
        }
        if (_curKey is { } ck && ck.Generation == generation && _cur.Length == phases.Length)
        {
            (_prev, _cur) = (_cur, _prev.Length == phases.Length ? _prev : new CellPhase[phases.Length]);
            _prevKey = ck;
        }
        else
        {
            _prevKey = null;
            if (_cur.Length != phases.Length) _cur = new CellPhase[phases.Length];
        }
        phases.CopyTo(_cur);
        _curKey = key;
    }
}
