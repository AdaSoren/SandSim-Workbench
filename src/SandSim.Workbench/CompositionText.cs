using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SandSim.Core.Harness;

namespace SandSim.Workbench;

/// <summary>One display row of the Inspect tool's "Contents" table.</summary>
public readonly record struct CompositionRow(string Name, string Phase, string Mass, string Percent, double MassKg);

/// <summary>Plain-words rows for a cell's contents (CellInfo.Composition) in the Inspect tool (Tools panel).</summary>
public static class CompositionText
{
    /// <summary>Rows heaviest first (ties by name). Empty when the model reports no composition (null: older models,
    /// recorded frames) or an empty one; entries with a non-finite or non-positive mass are skipped.</summary>
    public static IReadOnlyList<CompositionRow> Rows(IReadOnlyList<CellComponentInfo>? composition)
    {
        if (composition == null || composition.Count == 0) return Array.Empty<CompositionRow>();
        return composition
            .Where(p => double.IsFinite(p.MassKg) && p.MassKg > 0)
            .OrderByDescending(p => p.MassKg).ThenBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => new CompositionRow(p.Name, PhaseLabel(p.Kind), FormatMass(p.MassKg), FormatPercent(p.Fraction), p.MassKg))
            .ToList();
    }

    public static string PhaseLabel(CellComponentKind kind) => kind switch
    {
        CellComponentKind.Solid => "solid",
        CellComponentKind.Liquid => "liquid",
        CellComponentKind.Gas => "gas",
        CellComponentKind.Dust => "dust",
        _ => "?",
    };

    /// <summary>Mass in kg, 3 significant figures ("0.0123", "4.56e-07").</summary>
    public static string FormatMass(double kg) => kg.ToString("G3", CultureInfo.InvariantCulture);

    /// <summary>Share of the cell's mass: one decimal ("99.6%"), two significant figures below 0.1% ("0.0042%").</summary>
    public static string FormatPercent(double fraction)
    {
        if (!double.IsFinite(fraction)) return "?";
        double pct = fraction * 100;
        return pct >= 0.1 || pct <= 0
            ? pct.ToString("F1", CultureInfo.InvariantCulture) + "%"
            : pct.ToString("G2", CultureInfo.InvariantCulture) + "%";
    }
}
