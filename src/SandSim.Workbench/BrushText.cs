using SandSim.Core.Harness;

namespace SandSim.Workbench;

/// <summary>Plain words for the Paint tool's readouts (Tools panel).</summary>
public static class BrushText
{
    /// <summary>What a placement does with a material of the given phase, e.g. "loose liquid".</summary>
    public static string DescribePlacement(PaintPlacement placement, CellPhase phase) => placement switch
    {
        PaintPlacement.Dust => "dust in the air",
        PaintPlacement.Solid => phase switch
        {
            CellPhase.Liquid => "liquid",
            CellPhase.Gas => "gas",
            CellPhase.Vacuum => "vacuum",
            _ => "solid structure",
        },
        PaintPlacement.Loose => phase switch
        {
            CellPhase.Liquid => "loose liquid",
            CellPhase.Gas => "gas",
            CellPhase.Vacuum => "vacuum",
            _ => "loose grains",
        },
        _ => "?",
    };

    /// <summary>The one-line Auto readout under "Place as", e.g. "Auto: rp1 -> loose liquid".</summary>
    public static string AutoReadout(string materialName, PaintPlacement autoPlacement, CellPhase phase) =>
        $"Auto: {materialName} -> {DescribePlacement(autoPlacement, phase)}";
}
