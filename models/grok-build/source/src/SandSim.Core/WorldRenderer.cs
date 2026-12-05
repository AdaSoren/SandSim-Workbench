using System;

namespace SandSim.Core;

/// <summary>Writes material colours into a display framebuffer (nearest cell per pixel, 1:1 at the origin).</summary>
public static class WorldRenderer
{
    public static void RenderMaterials(World world, SimFramebuffer fb)
    {
        var materials = world.Materials.AsSpan();
        byte[] px = fb.Pixels;
        int w = Math.Min(fb.Width, world.WidthInCells);
        int h = Math.Min(fb.Height, world.HeightInCells);
        fb.Clear(0, 0, 0);
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                uint c = materials[world.GetMaterial(x, y)].ColorRgba;
                int i = (y * fb.Width + x) * 4;
                px[i + 0] = (byte)c;
                px[i + 1] = (byte)(c >> 8);
                px[i + 2] = (byte)(c >> 16);
                px[i + 3] = (byte)(c >> 24);
            }
        }
        if (!world.HasBodies) return;
        // Rigid shards: each cell drawn at its transformed centre; outline vertices highlighted.
        double inv = 1.0 / world.BaseCellSize;
        foreach (var shard in world.Bodies.Shards)
        {
            for (int k = 0; k < shard.Cells.Length; k++)
            {
                var p = shard.ToWorld(shard.LocalCentres[k]);
                int x = (int)Math.Floor(p.X * inv), y = (int)Math.Floor(p.Y * inv);
                if ((uint)x >= (uint)w || (uint)y >= (uint)h) continue;
                uint c = materials[shard.Cells[k].MaterialId].ColorRgba;
                int i = (y * fb.Width + x) * 4;
                px[i + 0] = (byte)c; px[i + 1] = (byte)(c >> 8); px[i + 2] = (byte)(c >> 16); px[i + 3] = 255;
            }
            foreach (var loop in shard.Outline)
                foreach (var v in loop)
                {
                    var p = shard.ToWorld(v);
                    int x = (int)Math.Floor(p.X * inv), y = (int)Math.Floor(p.Y * inv);
                    if ((uint)x >= (uint)w || (uint)y >= (uint)h) continue;
                    int i = (y * fb.Width + x) * 4;
                    px[i + 0] = 255; px[i + 1] = 80; px[i + 2] = 200; px[i + 3] = 255;
                }
        }
    }
}

/// <summary>Scalar overlays drawn over the material view (architecture §8).</summary>
public enum OverlayKind
{
    Material = 0,
    Temperature = 1,
    Pressure = 2,
    VacuumVsGas = 5,
}

public static class OverlayRenderer
{
    /// <summary>
    /// Draws the overlay: gas cells are tinted by the coarse value on a fixed scale (blue → red),
    /// solids by their fine temperature for the temperature overlay. Scales: temperature 200–1200 K,
    /// pressure 0–2 atm. Vacuum stays dark.
    /// </summary>
    public static void Render(World world, SimFramebuffer fb, OverlayKind kind)
    {
        WorldRenderer.RenderMaterials(world, fb);
        if (kind != OverlayKind.Temperature && kind != OverlayKind.Pressure && kind != OverlayKind.VacuumVsGas)
            return; // other overlays arrive with later phases
        var gas = world.Gas;
        byte[] px = fb.Pixels;
        int w = Math.Min(fb.Width, world.WidthInCells), h = Math.Min(fb.Height, world.HeightInCells);
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            int cx = x / CoarseField.Factor, cy = y / CoarseField.Factor;
            var cell = world.GetCell(x, y);
            double t;
            if (kind == OverlayKind.Temperature)
                t = cell.IsEmpty
                    ? (gas.MassAt(cx, cy) > 0 ? (gas.TemperatureAt(cx, cy) - 200) / 1000 : double.NaN)
                    : (cell.Temperature - 200) / 1000;
            else if (kind == OverlayKind.Pressure)
                t = cell.IsEmpty && gas.MassAt(cx, cy) > 0 ? gas.PressureAt(cx, cy) / (2 * Scenes.OneAtmosphere) : double.NaN;
            else
                t = cell.IsEmpty ? (gas.MassAt(cx, cy) > 0 ? 1 : 0) : double.NaN;
            if (double.IsNaN(t)) continue;
            t = Math.Clamp(t, 0, 1);
            int i = (y * fb.Width + x) * 4;
            px[i + 0] = (byte)(40 + 215 * t);
            px[i + 1] = (byte)(40 + 80 * (1 - Math.Abs(2 * t - 1)));
            px[i + 2] = (byte)(40 + 215 * (1 - t));
        }
    }

    /// <summary>Overlay readout under a cell, for the viewer.</summary>
    public static string Readout(World world, int x, int y)
    {
        if (!world.InBounds(x, y)) return "";
        var c = world.GetCell(x, y);
        int cx = x / CoarseField.Factor, cy = y / CoarseField.Factor;
        var g = world.Gas;
        return $"({x},{y}) {world.Materials.NameOf(c.MaterialId)} comp {world.GetComponentId(x, y)} " +
               (c.IsEmpty
                   ? $"gas {g.PressureAt(cx, cy):F0} Pa {g.TemperatureAt(cx, cy):F1} K"
                   : $"T {c.Temperature:F1} K");
    }
}
