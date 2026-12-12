using System;
using System.Collections.Generic;
using System.Numerics;
using ImGuiNET;

namespace SandSim.App;

// Inside the namespace on purpose: these names win over same-named types a sim adds to SandSim.Core.
using SandSim.Core.Harness;
using SandSim.Workbench;

/// <summary>
/// The Tools panel: one tool picker (Inspect | Paint | Heat | Erase | Spark | Aim) and, under it, only the selected
/// tool's own controls and help.
/// </summary>
public sealed partial class SimWindow
{
    // Brush settings (Paint, Heat and Erase share the radius; Spark has its own).
    private int _brushMaterial = 1;
    private int _brushRadius = 3;
    private float _brushDeltaK = 100f;
    private int _brushPlace;             // 0 Auto, 1 Solid, 2 Loose, 3 Dust
    private float _brushDustKgM3 = 0.5f;
    private int _sparkRadius = 1;
    private float _sparkK = 1400f;
    private static readonly string[] PlaceNames = { "Auto", "Solid", "Loose", "Dust" };
    private static readonly PaintPlacement[] PlaceValues = { PaintPlacement.Auto, PaintPlacement.Solid, PaintPlacement.Loose, PaintPlacement.Dust };

    private static readonly string[] PlaceTips =
    {
        "Auto: the model picks: dust / soot / smoke materials as suspended dust, liquids and gases as they are,\neverything else as solid structure.",
        "Solid: bonded, anchored structure (a powder material still goes in as dust; a liquid or gas stays one).",
        "Loose: unbonded grains (powder, rubble) that fall and pile up; liquids and gases as they are.",
        "Dust: the material's dust hanging in the air of each cell (no pressure); it settles slowly.",
    };

    private static readonly (Tool Tool, string Name)[] ToolButtons =
    {
        (Tool.Inspect, "Inspect"), (Tool.Paint, "Paint"), (Tool.Heat, "Heat"),
        (Tool.Erase, "Erase"), (Tool.Spark, "Spark"), (Tool.Aim, "Aim"),
    };

    private static bool IsBrushTool(Tool t) => t is Tool.Paint or Tool.Heat or Tool.Erase;

    private void DrawToolsPanel()
    {
        ImGui.SetNextWindowPos(new Vector2(10, 660), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new Vector2(360, 290), ImGuiCond.FirstUseEver);
        if (!ImGui.Begin("Tools"))
        {
            ImGui.End();
            return;
        }
        DrawToolPicker();
        ImGui.Separator();
        switch (_tool)
        {
            case Tool.Inspect: DrawInspectTool(); break;
            case Tool.Paint: DrawPaintTool(); break;
            case Tool.Heat: DrawHeatTool(); break;
            case Tool.Erase: DrawEraseTool(); break;
            case Tool.Spark: DrawSparkTool(); break;
            case Tool.Aim: DrawLauncherBody(); break;
        }
        ImGui.Separator();
        ImGui.PushStyleColor(ImGuiCol.Text, ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled]);
        ImGui.TextWrapped(ToolHelp(_tool));
        ImGui.PopStyleColor();
        ImGui.End();
    }

    /// <summary>One row of tool buttons; the selected one is highlighted.</summary>
    private void DrawToolPicker()
    {
        var active = ImGui.GetStyle().Colors[(int)ImGuiCol.ButtonActive];
        for (int k = 0; k < ToolButtons.Length; k++)
        {
            var (tool, name) = ToolButtons[k];
            bool on = _tool == tool;
            if (on) ImGui.PushStyleColor(ImGuiCol.Button, active);
            if (ImGui.Button(name)) _tool = tool;
            if (on) ImGui.PopStyleColor();
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(ToolHelp(tool));
            if (k + 1 < ToolButtons.Length) ImGui.SameLine();
        }
    }

    /// <summary>What the tool does with the mouse (under its controls, and as the picker button's tooltip).</summary>
    private string ToolHelp(Tool tool) => tool switch
    {
        Tool.Inspect => "Inspect: click a cell to select it and read its values here. Hovering shows the current overlay value. " +
                        "Values come from the latest snapshot. Right- or middle-drag pans, the wheel zooms.",
        Tool.Paint => $"Paint: left-drag on the view to put in {BrushReadout(Tool.Paint)}. One stroke per cell crossed, " +
                      "booked as injected mass and energy in the audit. Strokes queue to the sim thread, so a busy sim applies them later. Right-drag pans.",
        Tool.Heat => $"Heat: left-drag to change the temperature of every cell in the brush by {_brushDeltaK:+0;-0} K (negative cools). " +
                     "Booked as injected energy. Right-drag pans.",
        Tool.Erase => "Erase: left-drag to empty the cells in the brush to vacuum (matter and gas). Booked as removed mass and energy. Right-drag pans.",
        Tool.Spark => "Spark: click or drag to strike a spark, a small hot spot at the spark temperature that lights fuel " +
                      "(dust clouds, fuel gas and vapour, wood) where there is oxygen. Booked as injected heat. Right-drag pans.",
        _ => "Aim: left-click = target / origin / centre, right-click = direction (a projectile comes FROM there). " +
             "Then Launch now. Middle-drag pans.",
    };

    // ------------------------------------------------------------------ per-tool controls

    private void DrawInspectTool()
    {
        if (_selectedCell is not { } c)
        {
            ImGui.TextDisabled("No cell selected.");
            return;
        }
        var hist = ViewedTimelineFrame;
        var g = hist?.Grid ?? _sim.Grid;
        if (c.X >= g.Width || c.Y >= g.Height) return;
        CellInfo ci;
        if (hist != null)
            ci = hist.Inspect(c.X, c.Y);
        else if (!_sim.TryInspect(c.X, c.Y, out ci))
        {
            ImGui.TextDisabled("Waiting for the sim thread to read this cell...");
            return;
        }
        if (hist != null)
            ImGui.TextDisabled("Recorded frame: values come from the overlays that were saved (speed is the speed overlay, not a vector).");
        var (wx, wy) = g.CellCentreToWorld(c.X, c.Y);
        ImGui.Text($"Cell ({ci.X}, {ci.Y})  world ({wx:G5}, {wy:G5}) m");
        ImGui.Text($"Material:   {MaterialName(ci.MaterialId)}");
        ImGui.Text($"Component:  {ci.ComponentId}    Body: {ci.BodyId}    Rung: {ci.Rung}x");
        ImGui.Text($"Event:      {ci.EventId}    Flags: 0x{ci.Flags:X}");
        ImGui.Text($"Temp:       {ci.TemperatureK:G6} K");
        ImGui.Text($"Pressure:   {ci.PressurePa:G6} Pa");
        ImGui.Text($"Density:    {ci.DensityKgM3:G6} kg/m^3");
        ImGui.Text($"Mass:       {ci.MassKg:G6} kg");
        ImGui.Text($"Damage:     {ci.Damage:G4}");
        ImGui.Text($"Velocity:   ({ci.VelocityXMs:G4}, {ci.VelocityYMs:G4}) m/s");
        DrawCellContents(ci.Composition);
    }

    /// <summary>The cell's contents, heaviest first (only when the model reports them; recorded frames do not).</summary>
    private static void DrawCellContents(IReadOnlyList<CellComponentInfo>? composition)
    {
        var rows = CompositionText.Rows(composition);
        if (rows.Count == 0) return;
        ImGui.Separator();
        ImGui.Text("Contents (share of cell mass)");
        if (!ImGui.BeginTable("cell-contents", 4, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.SizingStretchProp))
            return;
        ImGui.TableSetupColumn("species", ImGuiTableColumnFlags.WidthStretch, 1.6f);
        ImGui.TableSetupColumn("phase", ImGuiTableColumnFlags.WidthStretch, 0.8f);
        ImGui.TableSetupColumn("kg", ImGuiTableColumnFlags.WidthStretch, 1f);
        ImGui.TableSetupColumn("%", ImGuiTableColumnFlags.WidthStretch, 0.8f);
        ImGui.TableHeadersRow();
        foreach (var r in rows)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn(); ImGui.TextUnformatted(r.Name);
            ImGui.TableNextColumn(); ImGui.TextUnformatted(r.Phase);
            ImGui.TableNextColumn(); ImGui.TextUnformatted(r.Mass);
            ImGui.TableNextColumn(); ImGui.TextUnformatted(r.Percent);
        }
        ImGui.EndTable();
    }

    private void DrawPaintTool()
    {
        var names = MaterialNames();
        if (names.Length == 0)
            ImGui.TextDisabled("No materials: load a model first.");
        else
        {
            _brushMaterial = Math.Clamp(_brushMaterial, 0, names.Length - 1);
            ImGui.SetNextItemWidth(-1);
            ImGui.ListBox("##paint-material", ref _brushMaterial, names, names.Length, Math.Min(8, names.Length));
        }
        ImGui.Text("Place as");
        for (int k = 0; k < PlaceNames.Length; k++)
        {
            ImGui.SameLine();
            ImGui.RadioButton(PlaceNames[k], ref _brushPlace, k);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(PlaceTips[k]);
        }
        ImGui.TextDisabled(_sim.Materials.Count > 0
            ? BrushText.AutoReadout(BrushMaterialName(), AutoPlacement(), ViewPhases.BasePhase(BrushMaterialId()))
            : "Auto: no material");
        ImGui.SliderInt("Radius (cells)", ref _brushRadius, 0, 64);
        if (EffectivePlacement() == PaintPlacement.Dust)
            ImGui.DragFloat("Dust per stroke (kg/m^3)", ref _brushDustKgM3, 0.01f, 0.001f, 50f, "%.3f");
    }

    private void DrawHeatTool()
    {
        ImGui.DragFloat("Heat dT (K)", ref _brushDeltaK, 5f, -5000f, 50000f, "%.1f");
        ImGui.SliderInt("Radius (cells)", ref _brushRadius, 0, 64);
    }

    private void DrawEraseTool() => ImGui.SliderInt("Radius (cells)", ref _brushRadius, 0, 64);

    private void DrawSparkTool()
    {
        ImGui.SliderInt("Radius (cells)", ref _sparkRadius, 0, 8);
        ImGui.DragFloat("Spark temperature (K)", ref _sparkK, 10f, 800f, 4000f, "%.0f");
    }

    // ------------------------------------------------------------------ brush helpers

    private string[] MaterialNames()
    {
        var mats = _sim.Materials;
        var names = new string[mats.Count];
        for (int i = 0; i < names.Length; i++) names[i] = $"{mats[i].Id}: {mats[i].Name}";
        return names;
    }

    private int BrushMaterialIndex() => Math.Clamp(_brushMaterial, 0, Math.Max(0, _sim.Materials.Count - 1));

    private int BrushMaterialId() => _sim.Materials.Count > 0 ? _sim.Materials[BrushMaterialIndex()].Id : 0;

    private string BrushMaterialName() => _sim.Materials.Count > 0 ? _sim.Materials[BrushMaterialIndex()].Name : "?";

    /// <summary>What Auto picks for the selected material (resolved by the model, from the latest snapshot).</summary>
    private PaintPlacement AutoPlacement()
    {
        int k = BrushMaterialIndex();
        return k < _sim.AutoPlacement.Length ? _sim.AutoPlacement[k] : PaintPlacement.Solid;
    }

    /// <summary>The placement the next Paint stroke uses (Auto resolved).</summary>
    private PaintPlacement EffectivePlacement()
    {
        var p = PlaceValues[Math.Clamp(_brushPlace, 0, PlaceValues.Length - 1)];
        return p != PaintPlacement.Auto ? p : AutoPlacement();
    }

    /// <summary>Short text next to the brush circle: what a stroke of this tool does now.</summary>
    private string BrushReadout(Tool tool)
    {
        switch (tool)
        {
            case Tool.Spark: return $"spark {_sparkK:0} K, r {_sparkRadius}";
            case Tool.Paint:
            {
                var p = EffectivePlacement();
                string what = BrushText.DescribePlacement(p, ViewPhases.BasePhase(BrushMaterialId())) + (_brushPlace == 0 ? " (auto)" : "");
                return p == PaintPlacement.Dust ? $"{BrushMaterialName()}: {what}, {_brushDustKgM3:G3} kg/m^3" : $"{BrushMaterialName()}: {what}";
            }
            case Tool.Heat: return $"heat {_brushDeltaK:+0;-0} K";
            case Tool.Erase: return "erase (vacuum)";
            default: return "";
        }
    }

    // Stroke number for the session journal: the stamps of one mouse drag share it (a new press starts the next one).
    private int _strokeId;

    private int StrokeFor()
    {
        if (_lastBrushCell == null || ImGui.IsMouseClicked(ImGuiMouseButton.Left)) _strokeId++;
        return _strokeId;
    }

    private void ApplySpark(int x, int y) => _session.Paint(PaintOp.Spark(x, y, _sparkRadius, _sparkK), StrokeFor());

    /// <summary>One stroke of the Paint, Heat or Erase tool at cell (x, y).</summary>
    private void ApplyBrush(int x, int y)
    {
        PaintOp op = _tool switch
        {
            Tool.Paint => PaintOp.Material(x, y, _brushRadius, BrushMaterialId(), placement: PlaceValues[Math.Clamp(_brushPlace, 0, PlaceValues.Length - 1)]) with { DustKgM3 = _brushDustKgM3 },
            Tool.Heat => PaintOp.Heat(x, y, _brushRadius, _brushDeltaK),
            Tool.Erase => PaintOp.Vacuum(x, y, _brushRadius),
            _ => throw new InvalidOperationException($"{_tool} is not a brush tool"),
        };
        _session.Paint(op, StrokeFor()); // queued, and batched with the strokes around it; the audit sample arrives with the next snapshot
    }
}
