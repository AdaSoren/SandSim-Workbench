using System.IO;
using System;
using System.Numerics;
using ImGuiNET;

namespace SandSim.App;

// Inside the namespace on purpose: these names win over same-named types a sim adds to SandSim.Core.
using SandSim.Core.Harness;
using SandSim.Workbench;

public sealed partial class SimWindow
{
    // Brush settings.
    private int _brushMode;              // 0 material, 1 heat, 2 vacuum
    private int _brushMaterial = 1;
    private int _brushRadius = 3;
    private float _brushDeltaK = 100f;
    private int _brushPlace;             // 0 Auto, 1 Solid, 2 Loose, 3 Dust
    private float _brushDustKgM3 = 0.5f;
    private int _sparkRadius = 1;
    private float _sparkK = 1400f;
    private static readonly string[] PlaceNames = { "Auto", "Solid", "Loose", "Dust" };
    private static readonly PaintPlacement[] PlaceValues = { PaintPlacement.Auto, PaintPlacement.Solid, PaintPlacement.Loose, PaintPlacement.Dust };

    // ------------------------------------------------------- overlay + legend

    private void ResetRangeToDefault()
    {
        var info = _sim.DescribeOverlay(_overlay);
        if (info.SuggestedMax > info.SuggestedMin)
        {
            _rangeMin = info.SuggestedMin;
            _rangeMax = info.SuggestedMax;
            _useLog = info.LogScale;
        }
        else
        {
            (_rangeMin, _rangeMax, _useLog) = OverlayColorizer.DefaultRange(_overlay);
        }
    }

    private void DrawOverlayPanel()
    {
        ImGui.SetNextWindowPos(new Vector2(10, 350), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new Vector2(360, 300), ImGuiCond.FirstUseEver);
        if (!ImGui.Begin("View"))
        {
            ImGui.End();
            return;
        }

        foreach (var k in AllOverlays)
        {
            bool avail = IsOverlayAvailable(k);
            if (!avail) ImGui.BeginDisabled();
            if (ImGui.RadioButton(k.ToString(), _overlay == k) && avail)
            {
                _overlay = k;
                ResetRangeToDefault();
            }
            if (!avail) ImGui.EndDisabled();
            if (k != AllOverlays[^1] && ((int)k % 3) != 2) ImGui.SameLine();
        }
        ImGui.Separator();
        ImGui.Checkbox("Chunks", ref _showChunks);
        ImGui.SameLine();
        ImGui.Checkbox("Dirty rects", ref _showDirty);
        ImGui.SameLine();
        ImGui.Checkbox("Event frames", ref _showFrames);
        ImGui.Checkbox("Projectiles (predicted)", ref _showProjectiles);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Neither model reports a flying projectile through ISimHarness or draws it into an overlay,\nso the workbench draws the straight-line flight it predicts from the launch spec, up to first contact.\nAfter contact, look at the cells (Grok shows the body once it breaks free; Claude shows the result when the event settles).");
        if (ImGui.Button("Reset view")) ResetView();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Fit the scene to the window (zoom 1, no pan).");
        ImGui.SameLine();
        ImGui.TextDisabled($"Zoom {_viewZoom:0.##}×");
        ImGui.TextDisabled("Wheel zooms at the cursor. Middle-drag pans; right-drag pans too, except in the Aim tool.");
        ImGui.Separator();

        var info = _sim.DescribeOverlay(_overlay);
        if (_overlay is OverlayKind.Game or OverlayKind.Phase)
        {
            if (_overlay == OverlayKind.Game)
            {
                int gm = (int)_gasColour;
                ImGui.SetNextItemWidth(170);
                if (ImGui.Combo("Gas colour", ref gm, GasColourNames, GasColourNames.Length)) _gasColour = (GasColourMode)gm;
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("Heat: the Pressure view's ramp (material ignored).\nBrightness: the gas material's hue, darker for thin gas, full brightness at high pressure.\nAlpha: the gas material's hue at full brightness, more see-through for thin gas.\nThe gas material is the dominant species in the cell (the model's Material overlay); no per-species fractions are exposed.\nOver the near-black background, brightness and alpha come out almost the same.");
                ImGui.Separator();
            }
            ImGui.Text("Materials");
            var phases = ViewPhases;
            foreach (var m in ViewMaterials)
            {
                ImGui.ColorButton($"##mat{m.Id}", new Vector4(m.R / 255f, m.G / 255f, m.B / 255f, 1f), ImGuiColorEditFlags.NoTooltip, new Vector2(14, 14));
                ImGui.SameLine();
                string ph = phases.BasePhase(m.Id).ToString().ToLowerInvariant();
                ImGui.Text($"{m.Id}: {m.Name}  ({ph}{(phases.KnownFromFile(m.Id) ? "" : ", guessed")})");
            }
            ImGui.Separator();
            if (_overlay == OverlayKind.Game)
            {
                ImGui.TextWrapped(_gasColour switch
                {
                    GasColourMode.Brightness => "Game view: solids in material colours, liquids a little lighter, gas in its material's hue with brightness following pressure (density where there is no pressure).",
                    GasColourMode.Alpha => "Game view: solids in material colours, liquids a little lighter, gas in its material's hue at full brightness, opacity over the background following pressure (density where there is no pressure).",
                    _ => "Game view: solids in material colours, liquids a little lighter, gas as pressure-view shading over the background (empty cells with gas above 1 Pa).",
                });
            }
            else
            {
                ImGui.TextWrapped("Phase view: solids at full material colour, liquids tinted blue, gas as faint dots. Magenta marks cells whose phase changed since the previous step (bright on the edge of a changed region).");
                var ch = CompositeViews.Changed;
                ImGui.TextColored(new Vector4(ch.R / 255f, ch.G / 255f, ch.B / 255f, 1), "■ phase changed");
            }
            ImGui.TextDisabled(phases.SourceFile != null ? $"Phases from {Path.GetFileName(phases.SourceFile)} ({(_pkg != null ? _pkg.Manifest.ModelDisplayName : _sim.Model?.DisplayName)})" :"No materials.json: phases guessed from material names.");
            ImGui.TextDisabled("Phase = the material's phase (materials.json); empty cells count as gas when they hold gas above 1 Pa.");
        }
        else if (_overlay is OverlayKind.Material or OverlayKind.ChunkDebug)
        {
            ImGui.Text("Materials");
            foreach (var m in ViewMaterials)
            {
                ImGui.ColorButton($"##mat{m.Id}", new Vector4(m.R / 255f, m.G / 255f, m.B / 255f, 1f), ImGuiColorEditFlags.NoTooltip, new Vector2(14, 14));
                ImGui.SameLine();
                ImGui.Text($"{m.Id}: {m.Name}");
            }
            if (_overlay == OverlayKind.ChunkDebug)
            {
                foreach (var kind in new[] { DebugRectKind.ChunkAwake, DebugRectKind.ChunkSleeping, DebugRectKind.DirtyRect, DebugRectKind.EventFrame })
                {
                    var (r, g, b) = OverlayColorizer.RectColor(kind);
                    ImGui.TextColored(new Vector4(r / 255f, g / 255f, b / 255f, 1), "■ " + kind);
                }
            }
        }
        else if (_overlay == OverlayKind.ComponentId)
        {
            ImGui.TextWrapped("Each component_id gets a stable colour; 0 (unassigned) is grey. Hover a cell for its id.");
        }
        else
        {
            ImGui.Checkbox("Auto range", ref _autoRange);
            ImGui.SameLine();
            ImGui.Checkbox("Log scale", ref _useLog);
            ImGui.SameLine();
            if (ImGui.SmallButton("Default")) { _autoRange = false; ResetRangeToDefault(); }
            ImGui.InputDouble("Min", ref _rangeMin, 0, 0, "%.5g");
            ImGui.InputDouble("Max", ref _rangeMax, 0, 0, "%.5g");
            DrawColourBar(info.Units);
        }
        ImGui.End();
    }

    private void DrawColourBar(string units)
    {
        var dl = ImGui.GetWindowDrawList();
        var p = ImGui.GetCursorScreenPos();
        float w = Math.Max(100, ImGui.GetContentRegionAvail().X - 10), h = 16;
        const int segs = 64;
        for (int i = 0; i < segs; i++)
        {
            var (r, g, b) = OverlayColorizer.Ramp((i + 0.5) / segs, _overlay == OverlayKind.Damage);
            dl.AddRectFilled(new Vector2(p.X + w * i / segs, p.Y), new Vector2(p.X + w * (i + 1) / segs + 1, p.Y + h), Col(r, g, b));
        }
        var nd = OverlayColorizer.NoData;
        ImGui.Dummy(new Vector2(w, h));
        string Lab(double t) => $"{OverlayColorizer.Denormalise(t, _rangeMin, _rangeMax, _useLog):G3}";
        ImGui.Text($"{Lab(0)}");
        ImGui.SameLine(w * 0.45f);
        ImGui.Text(Lab(0.5));
        ImGui.SameLine(Math.Max(w - 50, 0));
        ImGui.Text(Lab(1));
        ImGui.ColorButton("##nodata", new Vector4(nd.R / 255f, nd.G / 255f, nd.B / 255f, 1), ImGuiColorEditFlags.NoTooltip, new Vector2(14, 14));
        ImGui.SameLine();
        ImGui.Text($"no data / vacuum      units: {units}");
    }

    // ------------------------------------------------------ inspect + brush

    private void DrawInspectPanel()
    {
        ImGui.SetNextWindowPos(new Vector2(10, 660), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new Vector2(360, 290), ImGuiCond.FirstUseEver);
        if (!ImGui.Begin("Tools"))
        {
            ImGui.End();
            return;
        }
        int t = (int)_tool;
        ImGui.RadioButton("Inspect", ref t, 0); ImGui.SameLine();
        ImGui.RadioButton("Brush", ref t, 1); ImGui.SameLine();
        ImGui.RadioButton("Aim launcher", ref t, 2); ImGui.SameLine();
        ImGui.RadioButton("Spark", ref t, 3);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Click or drag to strike a spark: a small hot spot (spark temperature) that lights fuel\n(dust clouds, fuel gas and vapour, wood) where there is oxygen. Booked as injected heat.");
        _tool = (Tool)t;

        if (ImGui.BeginTabBar("tools"))
        {
            if (ImGui.BeginTabItem("Inspect"))
            {
                if (_selectedCell is { } c)
                {
                    var g = ViewedTimelineFrame?.Grid ?? _sim.Grid;
                    if (c.X < g.Width && c.Y < g.Height)
                    {
                        CellInfo ci;
                        var hist = ViewedTimelineFrame;
                        if (hist != null)
                            ci = hist.Inspect(c.X, c.Y);
                        else if (!_sim.TryInspect(c.X, c.Y, out ci))
                        {
                            ImGui.TextDisabled("Waiting for the sim thread to read this cell...");
                            ImGui.EndTabItem();
                            ImGui.EndTabBar();
                            ImGui.End();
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
                    }
                }
                else
                {
                    ImGui.TextWrapped("Pick the Inspect tool and click a cell. Hovering shows the current overlay value. Values come from the latest snapshot.");
                }
                ImGui.EndTabItem();
            }
            if (ImGui.BeginTabItem("Brush"))
            {
                ImGui.RadioButton("Material", ref _brushMode, 0); ImGui.SameLine();
                ImGui.RadioButton("Add heat", ref _brushMode, 1); ImGui.SameLine();
                ImGui.RadioButton("Vacuum", ref _brushMode, 2);
                var names = MaterialNames();
                if (names.Length > 0)
                {
                    _brushMaterial = Math.Clamp(_brushMaterial, 0, names.Length - 1);
                    ImGui.Combo("Paint material", ref _brushMaterial, names, names.Length);
                }
                if (_brushMode == 0)
                {
                    ImGui.SetNextItemWidth(120);
                    ImGui.Combo("Placement", ref _brushPlace, PlaceNames, PlaceNames.Length);
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip("Auto: dust / soot / smoke materials as suspended dust, liquids and gases as they are,\neverything else as solid structure.\nSolid: bonded, anchored structure (a powder material still goes in as dust).\nLoose: unbonded grains (powder, rubble) that fall and pile up; liquids and gases as they are.\nDust: the material's dust hanging in the air of each cell (no pressure); it settles slowly.");
                    ImGui.SameLine();
                    ImGui.TextDisabled("-> " + BrushReadout());
                    if (EffectivePlacement() == PaintPlacement.Dust)
                        ImGui.DragFloat("Dust per stroke (kg/m^3)", ref _brushDustKgM3, 0.01f, 0.001f, 50f, "%.3f");
                }
                ImGui.SliderInt("Radius (cells)", ref _brushRadius, 0, 64);
                ImGui.DragFloat("Heat dT (K)", ref _brushDeltaK, 5f, -5000f, 50000f, "%.1f");
                ImGui.Separator();
                ImGui.Text("Spark tool");
                ImGui.SliderInt("Spark radius (cells)", ref _sparkRadius, 0, 8);
                ImGui.DragFloat("Spark temperature (K)", ref _sparkK, 10f, 800f, 4000f, "%.0f");
                ImGui.TextWrapped("Select the Brush tool, then left-drag on the view. Brush edits are booked as injected mass/energy in the audit. Strokes are queued to the sim thread, so a busy sim applies them later.");
                ImGui.EndTabItem();
            }
            ImGui.EndTabBar();
        }
        ImGui.End();
    }

    private string[] MaterialNames()
    {
        var mats = _sim.Materials;
        var names = new string[mats.Count];
        for (int i = 0; i < names.Length; i++) names[i] = $"{mats[i].Id}: {mats[i].Name}";
        return names;
    }

    private int BrushMaterialId() => _sim.Materials.Count > 0 ? _sim.Materials[Math.Clamp(_brushMaterial, 0, _sim.Materials.Count - 1)].Id : 0;

    /// <summary>The placement the next material stroke uses (Auto resolved by the model, from the latest snapshot).</summary>
    private PaintPlacement EffectivePlacement()
    {
        var p = PlaceValues[Math.Clamp(_brushPlace, 0, PlaceValues.Length - 1)];
        if (p != PaintPlacement.Auto) return p;
        int k = Math.Clamp(_brushMaterial, 0, Math.Max(0, _sim.Materials.Count - 1));
        return k < _sim.AutoPlacement.Length ? _sim.AutoPlacement[k] : PaintPlacement.Solid;
    }

    /// <summary>Short text next to the brush: what a stroke does now.</summary>
    private string BrushReadout()
    {
        if (_tool == Tool.Spark) return $"spark {_sparkK:0} K, r {_sparkRadius}";
        switch (_brushMode)
        {
            case 0:
            {
                string name = _sim.Materials.Count > 0 ? _sim.Materials[Math.Clamp(_brushMaterial, 0, _sim.Materials.Count - 1)].Name : "?";
                var p = EffectivePlacement();
                string mode = p.ToString().ToLowerInvariant() + (_brushPlace == 0 ? " (auto)" : "");
                return p == PaintPlacement.Dust ? $"{name}: {mode}, {_brushDustKgM3:G3} kg/m^3" : $"{name}: {mode}";
            }
            case 1: return $"heat {_brushDeltaK:+0;-0} K";
            default: return "vacuum";
        }
    }

    private void ApplySpark(int x, int y) => _session.Paint(PaintOp.Spark(x, y, _sparkRadius, _sparkK));

    private void ApplyBrush(int x, int y)
    {
        PaintOp op = _brushMode switch
        {
            0 => PaintOp.Material(x, y, _brushRadius, BrushMaterialId(), placement: PlaceValues[Math.Clamp(_brushPlace, 0, PlaceValues.Length - 1)]) with { DustKgM3 = _brushDustKgM3 },
            1 => PaintOp.Heat(x, y, _brushRadius, _brushDeltaK),
            _ => PaintOp.Vacuum(x, y, _brushRadius),
        };
        _session.Paint(op); // queued; the audit sample arrives with the next snapshot
    }

    // --------------------------------------------------------- events panel

    private void DrawEventsPanel()
    {
        ImGui.SetNextWindowPos(new Vector2(1230, 520), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new Vector2(360, 200), ImGuiCond.FirstUseEver);
        if (!ImGui.Begin("Events + frames"))
        {
            ImGui.End();
            return;
        }
        if (_viewEventId > 0)
        {
            ImGui.TextColored(new Vector4(1, 0.5f, 0.9f, 1), $"Viewing event {_viewEventId} {_viewWhich} frame");
            ImGui.SameLine();
            if (ImGui.SmallButton("Back to live")) _viewEventId = 0;
        }
        if (ImGui.BeginTable("events", 6, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY))
        {
            ImGui.TableSetupColumn("id");
            ImGui.TableSetupColumn("kind / name");
            ImGui.TableSetupColumn("state");
            ImGui.TableSetupColumn("t0 .. tEnd (s)");
            ImGui.TableSetupColumn("frames");
            ImGui.TableSetupColumn("rec step (ms)");
            ImGui.TableHeadersRow();
            foreach (var e in _sim.Events)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn(); ImGui.Text(e.Id.ToString());
                ImGui.TableNextColumn(); ImGui.Text($"{e.Kind} {e.Name}");
                ImGui.TableNextColumn(); ImGui.Text(e.State == EventState.MergedInto ? $"merged->{e.MergedIntoId}" : e.State.ToString());
                ImGui.TableNextColumn(); ImGui.Text($"{e.T0:G4} .. {(double.IsNaN(e.TEnd) ? "" : e.TEnd.ToString("G4"))}");
                ImGui.TableNextColumn();
                if (!e.HasFirstFrame) ImGui.BeginDisabled();
                if (ImGui.SmallButton($"first##{e.Id}")) { _viewEventId = e.Id; _viewWhich = EventFrameWhich.First; _playing = false; }
                if (!e.HasFirstFrame) ImGui.EndDisabled();
                ImGui.SameLine();
                if (!e.HasLastFrame) ImGui.BeginDisabled();
                if (ImGui.SmallButton($"last##{e.Id}")) { _viewEventId = e.Id; _viewWhich = EventFrameWhich.Last; _playing = false; }
                if (!e.HasLastFrame) ImGui.EndDisabled();
                ImGui.TableNextColumn();
                double own = (_session.GetEventFrameStep(e.Id) ?? 0) * 1e3;
                ImGui.SetNextItemWidth(-1);
                if (ImGui.InputDouble($"##step{e.Id}", ref own, 0, 0, "%.4g"))
                    _session.SetEventFrameStep(e.Id, own * 1e-3);
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("Recording step for this event while it is active (replaces the Event frame step; adaptive refinement still applies). 0 = default.\nOnly affects frames recorded from now on: there is no re-record.");
            }
            ImGui.EndTable();
        }
        ImGui.End();
    }

    // ---------------------------------------------------------- audit graph

    private void DrawAuditPanel()
    {
        ImGui.SetNextWindowPos(new Vector2(1230, 730), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new Vector2(360, 220), ImGuiCond.FirstUseEver);
        if (!ImGui.Begin("Audit"))
        {
            ImGui.End();
            return;
        }
        var samples = _audit.Samples;
        if (samples.Count == 0)
        {
            ImGui.End();
            return;
        }
        var last = samples[^1];
        ImGui.Text($"Mass   {last.Totals.MassKg:G8} kg   (injected {last.Totals.InjectedMassKg:G4})");
        ImGui.Text($"Energy {last.Totals.EnergyJ:G8} J   (injected {last.Totals.InjectedEnergyJ:G4}, lost {last.Totals.EnergyLostJ:G4})");
        if (_audit.EnergyGainCount > 0)
            ImGui.TextColored(new Vector4(1, 0.25f, 0.25f, 1), $"ENERGY CREATED: {_audit.EnergyGainCount} samples, first at t={_audit.FirstEnergyGainTime:G6} s, max {_audit.MaxUnexplainedEnergyJ:G4} J");
        else
            ImGui.TextColored(new Vector4(0.4f, 1, 0.5f, 1), $"No energy gain. Unexplained energy {last.UnexplainedEnergyJ:G4} J (<= 0 is loss)");
        if (_audit.MassDriftCount > 0)
            ImGui.TextColored(new Vector4(1, 0.6f, 0.2f, 1), $"MASS DRIFT: {_audit.MassDriftCount} samples, max |drift| {_audit.MaxAbsMassDriftKg:G4} kg");

        float w = Math.Max(100, ImGui.GetContentRegionAvail().X);
        DrawSeries("Energy - (E0 + injected) [J]", w, 60, i => samples[i].UnexplainedEnergyJ, i => samples[i].EnergyGainFlag, samples.Count);
        DrawSeries("Mass drift [kg]", w, 40, i => samples[i].MassDriftKg, i => samples[i].MassDriftFlag, samples.Count);
        if (ImGui.SmallButton("Clear graph")) { _audit.Reset(); _audit.Record(_sim.Audit); }
        DrawMaterialMassTable();
        ImGui.End();
    }

    /// <summary>
    /// Collapsible "Mass by material" table: each material's view-grid mass at load/reset next to now, and the change.
    /// Read from the published snapshot (computed on the sim thread), so it never blocks the UI.
    /// </summary>
    private void DrawMaterialMassTable()
    {
        if (!ImGui.CollapsingHeader("Mass by material", ImGuiTreeNodeFlags.DefaultOpen))
            return;
        var r = _sim.MaterialMass;
        if (!r.Available)
        {
            ImGui.TextDisabled(string.IsNullOrEmpty(r.Note) ? "Not available." : r.Note);
            return;
        }
        if (ImGui.BeginTable("mass-by-material", 5, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.ScrollY,
                new Vector2(0, Math.Min(260, 24 * (r.Rows.Count + 2) + 8))))
        {
            ImGui.TableSetupColumn("material");
            ImGui.TableSetupColumn("at load/reset (kg)");
            ImGui.TableSetupColumn("now (kg)");
            ImGui.TableSetupColumn("change (kg)");
            ImGui.TableSetupColumn("change %");
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableHeadersRow();
            foreach (var row in r.Rows)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn(); ImGui.Text(row.Name);
                ImGui.TableNextColumn(); ImGui.Text($"{row.AtLoadKg:G5}");
                ImGui.TableNextColumn(); ImGui.Text($"{row.NowKg:G5}");
                ImGui.TableNextColumn();
                double d = row.ChangeKg;
                if (Math.Abs(d) > 1e-9 * Math.Max(1, Math.Abs(row.AtLoadKg)))
                    ImGui.TextColored(d > 0 ? new Vector4(1f, 0.8f, 0.35f, 1f) : new Vector4(0.6f, 0.8f, 1f, 1f), $"{d:+0.####;-0.####;0}");
                else
                    ImGui.TextDisabled("0");
                ImGui.TableNextColumn();
                if (double.IsNaN(row.ChangePercent))
                    ImGui.TextDisabled(row.NowKg > 0 ? "new" : "");
                else if (Math.Abs(row.ChangePercent) >= 0.005)
                    ImGui.Text($"{row.ChangePercent:+0.##;-0.##;0}%");
                else
                    ImGui.TextDisabled("0%");
            }
            ImGui.EndTable();
        }
        ImGui.Text($"View-grid sum {r.GridTotalNowKg:G6} kg   audit total {r.AuditMassNowKg:G6} kg");
        double cov = r.CoverageNow;
        if (double.IsFinite(cov) && Math.Abs(cov - 1) > 0.005)
            ImGui.TextColored(new Vector4(1f, 0.7f, 0.3f, 1f), $"View grid accounts for {cov * 100:0.#}% of the audit total (rest is off the view grid or not drawn into it).");
        string depth = double.IsFinite(r.SlabDepthM) ? $"slab depth {r.SlabDepthM:G3} m (calibrated at load)" : "slab depth unknown";
        ImGui.TextDisabled($"{depth}; t = {r.SimTimeS:G4} s");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Each view cell's mass = Density overlay × cell area × slab depth, counted under the material the model shows for that cell.\n" +
                             "Gas or spray sharing a cell with another material is counted as that cell's material.\n" +
                             "Bodies and event particles count only if the model draws them into the view-grid overlays.\n" +
                             "Recomputed on the sim thread at most every 0.5 s.");
    }

    private void DrawSeries(string label, float w, float h, Func<int, double> value, Func<int, bool> flagged, int count)
    {
        ImGui.Text(label);
        var dl = ImGui.GetWindowDrawList();
        var p = ImGui.GetCursorScreenPos();
        dl.AddRectFilled(p, p + new Vector2(w, h), Col(20, 20, 26));
        double mn = 0, mx = 0;
        for (int i = 0; i < count; i++) { double v = value(i); if (double.IsFinite(v)) { mn = Math.Min(mn, v); mx = Math.Max(mx, v); } }
        if (mx - mn < 1e-30) { mx += 1; mn -= 1; }
        float Y(double v) => p.Y + h - (float)((v - mn) / (mx - mn)) * h;
        dl.AddLine(new Vector2(p.X, Y(0)), new Vector2(p.X + w, Y(0)), Col(80, 80, 90));
        for (int i = 1; i < count; i++)
        {
            float x0 = p.X + w * (i - 1) / Math.Max(1, count - 1), x1 = p.X + w * i / Math.Max(1, count - 1);
            uint c = flagged(i) ? Col(255, 60, 60) : Col(90, 220, 120);
            dl.AddLine(new Vector2(x0, Y(value(i - 1))), new Vector2(x1, Y(value(i))), c, flagged(i) ? 2.5f : 1.2f);
        }
        dl.AddText(p + new Vector2(3, 1), Col(160, 160, 170), $"{mx:G3}");
        dl.AddText(p + new Vector2(3, h - 14), Col(160, 160, 170), $"{mn:G3}");
        ImGui.Dummy(new Vector2(w, h));
    }


    /// <summary>Adaptive frame step controls, a frame-count estimate, and what fits in the memory cap.</summary>
    private void DrawRecordingDensity(TimelineFrame[] frames, EventTimeline tl)
    {
        bool changed = ImGui.Checkbox("Adaptive frame step", ref _adaptiveOn);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Finer frames at each event start (predicted contact for projectiles): the fine step for the fine span, then the step grows\n" +
                             "in proportion to the time since the start (frames evenly spaced in log time) up to the event frame step.\n" +
                             "This is what slow-at-the-impact animations want. Per-event steps are set in the Events + frames window.");
        if (_adaptiveOn)
        {
            ImGui.SameLine();
            ImGui.SetNextItemWidth(80);
            changed |= ImGui.InputDouble("fine (ms)", ref _adaptiveFineMs, 0, 0, "%.3g");
            ImGui.SameLine();
            ImGui.SetNextItemWidth(80);
            changed |= ImGui.InputDouble("for (ms)", ref _adaptiveSpanMs, 0, 0, "%.3g");
            if (_adaptiveFineMs <= 0) _adaptiveFineMs = 0.1;
            if (_adaptiveSpanMs < _adaptiveFineMs) _adaptiveSpanMs = _adaptiveFineMs;
        }
        ImGui.SetNextItemWidth(90);
        ImGui.InputDouble("Keep recording after events (s)", ref _recordAfterS, 0, 0, "%.3g");
        if (_recordAfterS < 0) _recordAfterS = 0;
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("After the last active event settles, keep recording this much sim time (settling, venting, debris drifting),\n" +
                             "at most one frame per 'every' ms. Frames come from Play / Step; Play to end of event stops when the events do.");
        if (_recordAfterS > 0)
        {
            ImGui.SameLine();
            ImGui.SetNextItemWidth(70);
            ImGui.InputDouble("every (ms)", ref _recordAfterEveryMs, 0, 0, "%.3g");
            if (_recordAfterEveryMs < 0) _recordAfterEveryMs = 0;
        }
        _session.RecordAfterEventsS = _recordAfterS;
        _session.RecordAfterEventsStepS = _recordAfterEveryMs * 1e-3;
        var want = new SandSim.Workbench.Animation.AdaptiveFrameStep(_adaptiveOn, _adaptiveFineMs * 1e-3, _adaptiveSpanMs * 1e-3);
        if (changed || _session.AdaptiveStep != want) _session.AdaptiveStep = want;

        // Estimate for a typical settle, and the memory cap in frames at this scene's frame size.
        long perFrame = frames.Length > 0 ? frames[^1].Bytes : 0;
        double est100 = want.EstimateFrames(0.1, _eventFrameStep), est1 = want.EstimateFrames(1.0, _eventFrameStep);
        string fit = perFrame > 0 ? $"; {tl.MemoryBudgetBytes / perFrame} frames of {perFrame / (1024.0 * 1024.0):0.0} MB fit in the memory cap" : "";
        ImGui.TextDisabled($"~{est100:0} frames per 100 ms event, {est1:0} per 1 s{fit}.");
        int cap = perFrame > 0 ? (int)Math.Min(_timelineBudget, tl.MemoryBudgetBytes / perFrame) : _timelineBudget;
        if (est100 > cap)
            ImGui.TextColored(new Vector4(1f, 0.75f, 0.3f, 1f), $"A 100 ms event would exceed the {cap}-frame limit: interior frames get decimated (every other one, fine and coarse alike).");
    }

    private void DrawTimelinePanel()
    {
        ImGui.SetNextWindowPos(new Vector2(380, 10), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new Vector2(520, 240), ImGuiCond.FirstUseEver);
        if (!ImGui.Begin("Event timeline"))
        {
            ImGui.End();
            return;
        }

        DrawPackageRow();
        ImGui.Separator();
        var frames = TimelineFrames;
        var tl = _session.Timeline;
        if (ViewingPackage)
        {
            // A loaded package: its frames only; the recording settings below belong to the live session.
            ImGui.Text($"{frames.Length} frames, {System.Linq.Enumerable.Sum(frames, f => f.Bytes) / (1024.0 * 1024.0):F1} MB in memory");
            if (_pkg!.Manifest.Settings.Decimations > 0) ImGui.TextDisabled($"Decimated {_pkg.Manifest.Settings.Decimations} time(s) when recorded.");
            if (ImGui.SmallButton("Animate...")) _showAnimation = true;
            DrawTimelineScrubber(frames, package: true);
            ImGui.End();
            return;
        }
        long bytes = tl.BytesUsed;
        string mem = bytes >= 1 << 20 ? $"{bytes / (1024.0 * 1024.0):F1} MB" : $"{bytes / 1024.0:F0} KB";
        string cap = EventTimeline.DefaultMemoryBudgetBytes >= 1 << 20
            ? $"{tl.MemoryBudgetBytes / (1024.0 * 1024.0):F0} MB"
            : $"{tl.MemoryBudgetBytes / 1024.0:F0} KB";
        if (tl.Recording)
            ImGui.TextColored(new Vector4(1f, 0.75f, 0.2f, 1f), $"Recording...  {frames.Length} frames, {mem} / {cap}");
        else
            ImGui.Text($"{frames.Length} frames, {mem} / {cap}  (budget {_timelineBudget} frames)");
        if (tl.Decimations > 0)
            ImGui.TextDisabled($"Decimated {tl.Decimations} time(s) to stay within the cap.");

        ImGui.InputDouble("Event frame step (s)", ref _eventFrameStep, 0, 0, "%.4g");
        if (_eventFrameStep <= 0) _eventFrameStep = EventTimeline.DefaultEventFrameStepS;
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("While an event is active, Play and Play to end of event step by at most this much sim time (default 1 ms) so the timeline can record in-between frames.");
        ImGui.SliderFloat("Approach cells / frame", ref _approachCells, 0f, 10f, "%.1f");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("While a launched projectile is predicted in flight (and through its impact), cap the step so it moves at most this many cells per frame. 0 = off.");
        ImGui.SetNextItemWidth(90);
        ImGui.InputDouble("Impact fine span (ms)", ref _impactSpanMs, 0, 0, "%.3g");
        if (_impactSpanMs < 0) _impactSpanMs = 0;
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Keep the fine approach step for this long after a projectile hits (the impact, the vapour and debris spreading),\n" +
                             "then ease back to the event frame step (each step 1.5x the last). 0 = the old behaviour: 8 fine steps past contact, then the event frame step.\n" +
                             "Shortened automatically if the frame or memory budget can't hold it (a note appears below).");
        if (_session.ImpactNote is { } note) ImGui.TextColored(new Vector4(1f, 0.75f, 0.3f, 1f), note);
        ImGui.SliderInt("Frame budget", ref _timelineBudget, 20, 4000, "%d frames");
        if (_timelineBudget < 4) _timelineBudget = 4;
        tl.FrameBudget = _timelineBudget;
        DrawRecordingDensity(frames, tl);
        if (ImGui.SmallButton("Animate...")) _showAnimation = true;
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Open the Animation window: package the recorded events into a clip with slow and fast motion, preview and export it.");

        if (frames.Length == 0)
        {
            ImGui.TextWrapped("No frames yet. Launch an event and press Play or Play to end of event. The first and last frames stored by the sim are added at each end.");
            ImGui.TextDisabled("Re-record at a finer step is not offered: ISimHarness has no replay or re-sim method. Both models keep first/last frames internally, but those types are not on the shared contract.");
            ImGui.End();
            return;
        }
        DrawTimelineScrubber(frames, package: false);
        ImGui.End();
    }

    private void DrawTimelineScrubber(TimelineFrame[] frames, bool package)
    {
        if (frames.Length == 0) { ImGui.TextDisabled("The package has no frames."); return; }
        int last = frames.Length - 1;
        int idx = Math.Clamp(_timelineIndex, 0, last);
        if (ImGui.SliderInt("Scrub", ref idx, 0, last, $"frame %d / {last}"))
        {
            _timelineIndex = idx;
            _viewingTimeline = true;
            _timelinePlaying = false;
            _viewEventId = 0;
        }
        else if (_viewingTimeline)
            _timelineIndex = idx;

        var f = frames[Math.Clamp(_timelineIndex, 0, last)];
        ImGui.Text($"t = {f.SimTime:G6} s   {f.KindLabel}   {f.Snapshot.Overlays.Count} overlays");

        if (ImGui.Button(_viewingTimeline && _timelinePlaying ? "Pause" : "Play"))
        {
            _viewingTimeline = true;
            _viewEventId = 0;
            _timelinePlaying = !(_viewingTimeline && _timelinePlaying);
            if (_timelinePlaying && _timelineIndex >= last) _timelineIndex = 0;
            _timelinePlayAcc = 0;
        }
        ImGui.SameLine();
        if (ImGui.Button("< Step"))
        {
            _viewingTimeline = true;
            _timelinePlaying = false;
            _viewEventId = 0;
            _timelineIndex = Math.Max(0, Math.Clamp(_timelineIndex, 0, last) - 1);
        }
        ImGui.SameLine();
        if (ImGui.Button("Step >"))
        {
            _viewingTimeline = true;
            _timelinePlaying = false;
            _viewEventId = 0;
            _timelineIndex = Math.Min(last, Math.Clamp(_timelineIndex, 0, last) + 1);
        }
        if (!package)
        {
            ImGui.SameLine();
            if (ImGui.Button("Live"))
                GoLive();
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Return to the live sim. Scrubbing never steps, loads or pauses the sim.");
            ImGui.SameLine();
            if (ImGui.Button("Clear"))
            {
                _session.Timeline.Clear();
                GoLive();
            }
        }

        ImGui.SliderFloat("Playback (frames/s)", ref _timelineFps, 1f, 60f, "%.0f");

        if (ImGui.BeginTable("tl-events", 4, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
        {
            ImGui.TableSetupColumn("id", ImGuiTableColumnFlags.WidthFixed, 36);
            ImGui.TableSetupColumn("kind / name");
            ImGui.TableSetupColumn("state");
            ImGui.TableSetupColumn("t0 .. tEnd");
            ImGui.TableHeadersRow();
            foreach (var e in f.Events)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn(); ImGui.Text(e.Id.ToString());
                ImGui.TableNextColumn(); ImGui.Text($"{e.Kind} {e.Name}");
                ImGui.TableNextColumn(); ImGui.Text(e.State.ToString());
                ImGui.TableNextColumn(); ImGui.Text($"{e.T0:G4} .. {(double.IsNaN(e.TEnd) ? "" : e.TEnd.ToString("G4"))}");
            }
            ImGui.EndTable();
        }
    }
}
