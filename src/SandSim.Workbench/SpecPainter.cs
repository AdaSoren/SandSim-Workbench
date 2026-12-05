using System;
using System.Collections.Generic;
using System.Linq;
using SandSim.Core.Harness;

namespace SandSim.Workbench;

/// <summary>
/// Fallback for sims that cannot load a metre-based scene themselves: rasterise the official scene at a coarser cell
/// size and paint it onto the sim's blank canvas scene. The whole scene is shrunk uniformly to fit the canvas (with an
/// empty border), so geometry is right but small; materials are matched by name with fallbacks. Gas fills, component
/// tags and bonds cannot be painted and are listed in the report. This lets old entrants show the new scenes, nothing more.
/// </summary>
public static class SpecPainter
{
    /// <summary>
    /// Stand-ins for a model that predates the fixed list (the workbench uses these only to PAINT an official
    /// scene onto an older model's canvas, and reports every substitution). Best first.
    /// </summary>
    public static IReadOnlyList<string> PaintFallbacks(string canonical) => canonical.ToLowerInvariant() switch
    {
        "steel" => new[] { "steel" },
        "aluminium" => new[] { "aluminium", "aluminum", "steel" },
        "titanium" => new[] { "titanium", "steel", "aluminium" },
        "copper" => new[] { "copper", "steel" },
        "plastic" => new[] { "plastic", "composite", "sand" },
        "ceramic" => new[] { "ceramic", "glass", "steel" },
        "water" => new[] { "water", "ice" },
        "lox" => new[] { "lox", "liquid_oxygen", "water" },
        "lh2" => new[] { "lh2", "liquid_hydrogen", "hydrogen", "water" },
        "rock" => new[] { "rock", "sand", "regolith", "steel" },
        _ => new[] { canonical },
    };

    public static SceneLoadReport Apply(ISimHarness sim, SceneSpec spec, string canvasSceneId, double margin = WorkbenchScene.DefaultMargin)
    {
        var report = new SceneLoadReport { CanvasScene = canvasSceneId };
        sim.LoadScene(canvasSceneId);
        var g = sim.Grid;
        var mat = new float[g.CellCount];
        if (sim.ReadOverlay(OverlayKind.Material, mat))
            for (int i = 0; i < mat.Length; i++)
                if (mat[i] != 0) report.CellsPainted += sim.Paint(PaintOp.Vacuum(i % g.Width, i / g.Width, 0));

        margin = Math.Clamp(margin, 0, 0.45);
        double availW = g.Width * (1 - 2 * margin), availH = g.Height * (1 - 2 * margin);
        // Raster cell count at the canvas cell size would be spec.WidthM / g.CellSizeM; shrink to fit.
        double needW = spec.WidthM / g.CellSizeM, needH = spec.HeightM / g.CellSizeM;
        double shrink = Math.Min(1.0, Math.Min(availW / needW, availH / needH));
        double rasterCell = g.CellSizeM / shrink;
        var raster = SceneRaster.Rasterize(spec, rasterCell);
        int offX = (g.Width - raster.Width) / 2, offY = (g.Height - raster.Height) / 2;
        if (shrink < 0.999) report.Substitutions.Add($"scene scaled to {shrink * 100:F0}% to fit the canvas");

        var ids = new int?[raster.Palette.Count];
        for (int k = 0; k < ids.Length; k++)
        {
            if (k == 0 && raster.Palette[0] == "vacuum") continue;
            ids[k] = WorkbenchScene.MatchMaterial(sim.Materials, PaintFallbacks(raster.Palette[k]));
            if (ids[k] == null) { report.Warnings.Add($"model has none of [{string.Join(", ", PaintFallbacks(raster.Palette[k]))}] for '{raster.Palette[k]}'; skipped"); continue; }
            string got = sim.Materials.First(m => m.Id == ids[k]).Name;
            if (!string.Equals(got, raster.Palette[k], StringComparison.OrdinalIgnoreCase))
                report.Substitutions.Add($"{raster.Palette[k]} -> {got}");
        }
        for (int y = 0; y < raster.Height; y++)
            for (int x = 0; x < raster.Width; x++)
            {
                int i = raster.Index(x, y);
                int pal = raster.Material[i];
                if (pal == 0 || ids[pal] is not int id) continue;
                int gx = offX + x, gy = offY + y;
                if (gx < 0 || gy < 0 || gx >= g.Width || gy >= g.Height) continue;
                report.CellsPainted += sim.Paint(PaintOp.Material(gx, gy, 0, id, raster.Component[i]));
            }
        if (raster.GasSpecies.Any(s => s >= 0)) report.Warnings.Add("gas fills (air in bays) not painted");
        if (spec.Components.Count > 0) report.Warnings.Add("component tags set on a best-effort basis (sim may ignore them)");
        report.Warnings.Add("bonds, gravity and cell size are the canvas scene's, not the scene file's");
        return report;
    }
}
