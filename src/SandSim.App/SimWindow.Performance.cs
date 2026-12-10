using System;
using System.Numerics;
using ImGuiNET;
using SandSim.Workbench;

namespace SandSim.App;

/// <summary>"Performance" window: hardware cache-miss counters per sim step (Linux perf_event_open). See docs/cache-counters.md.</summary>
public sealed partial class SimWindow
{
    private static readonly string[] CounterScopeNames = { "Whole process", "Sim thread (+ threads it starts)" };

    private void DrawPerformancePanel()
    {
        ImGui.SetNextWindowPos(new Vector2(10, 420), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new Vector2(400, 470), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowCollapsed(true, ImGuiCond.FirstUseEver);
        if (!ImGui.Begin("Performance"))
        {
            ImGui.End();
            return;
        }

        bool on = _session.CountersEnabled;
        if (ImGui.Checkbox("Count cache misses per step", ref on)) _session.CountersEnabled = on;
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Reads the CPU's hardware counters (Linux perf_event_open) just before and just after every sim step.\nOff by default: each read is a few hundred system calls in whole-process mode.");

        int scope = (int)_session.CounterScope;
        ImGui.SetNextItemWidth(230);
        if (ImGui.Combo("Threads", ref scope, CounterScopeNames, CounterScopeNames.Length)) _session.CounterScope = (CounterScope)scope;
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Whole process: every thread, so the UI and render threads are counted too while a step runs.\nSim thread: only the sim thread and threads it starts afterwards; pool threads that already exist are missed.");
        bool gate = _session.CountersOnlyDuringSteps;
        if (ImGui.Checkbox("Counters on only during steps", ref gate)) _session.CountersOnlyDuringSteps = gate;
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Switches the counters on right before each step and off right after.\nPer-step numbers are the same window either way; this mainly keeps idle time out of the kernel's bookkeeping.");

        var c = _sim.Counters;
        ImGui.Separator();
        if (!c.Enabled)
        {
            ImGui.TextDisabled("Counting is off.");
            ImGui.End();
            return;
        }
        if (!c.Available)
        {
            ImGui.TextColored(new Vector4(1f, 0.6f, 0.2f, 1f), "Hardware counters unavailable:");
            ImGui.TextWrapped(c.Reason ?? "no reason given.");
            ImGui.End();
            return;
        }
        ImGui.TextDisabled(c.Description);
        if (c.Reason != null) ImGui.TextColored(new Vector4(1f, 0.6f, 0.2f, 1f), c.Reason);

        if (c.Last is { } last)
        {
            var v = last.Counts;
            ImGui.Text($"Last step (#{last.Index}, {last.WallS * 1000:F2} ms wall{(last.Multiplexed ? ", multiplexed: estimate" : "")})");
            if (ImGui.BeginTable("lastStepCounters", 2, ImGuiTableFlags.SizingFixedFit))
            {
                void Row(string name, string value)
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn(); ImGui.TextDisabled(name);
                    ImGui.TableNextColumn(); ImGui.Text(value);
                }
                Row("Cache misses", CounterFormat.Count(v.CacheMisses));
                Row("Cache references", CounterFormat.Count(v.CacheReferences));
                Row("Miss rate", CounterFormat.Percent(v.MissRate));
                Row("Misses / 1000 instr", CounterFormat.Number(v.MissesPerKiloInstructions));
                Row("Cycles", CounterFormat.Count(v.Cycles));
                Row("Instructions", CounterFormat.Count(v.Instructions));
                Row("Instr / cycle", CounterFormat.Number(v.InstructionsPerCycle));
                Row("Counter overhead", $"{last.OverheadS * 1e6:F0} us");
                ImGui.EndTable();
            }
        }
        else ImGui.TextDisabled("No step measured yet. Step or play the sim.");

        var h = c.History;
        if (h.Length > 1)
        {
            float w = Math.Max(100, ImGui.GetContentRegionAvail().X);
            DrawCounterPlot($"Cache misses per step (last {h.Length})", w, 60, i => h[i].Counts.CacheMisses is long m ? m : double.NaN, h.Length, false);
            DrawCounterPlot("Miss rate per step (%)", w, 50, i => h[i].Counts.MissRate is double r ? r * 100 : double.NaN, h.Length, true);
            CounterValues sum = CounterValues.Zero;
            double wall = 0;
            foreach (var s in h) { sum = sum.Plus(s.Counts); wall += s.WallS; }
            ImGui.Text($"Over these {h.Length} steps: {CounterFormat.Count(sum.CacheMisses is long sm ? sm / h.Length : null)} misses/step, " +
                       $"miss rate {CounterFormat.Percent(sum.MissRate)}, {CounterFormat.Number(sum.MissesPerKiloInstructions)} per 1k instr");
        }
        ImGui.TextDisabled($"Since counting started: {c.Steps} steps, {CounterFormat.Count(c.Totals.CacheMisses)} misses ({CounterFormat.Percent(c.Totals.MissRate)})");
        if (ImGui.SmallButton("Clear history")) _session.ClearCounterHistory();
        if (_session.CounterScope == CounterScope.Process)
            ImGui.TextDisabled("Whole process: UI and render threads that run during a step are counted too.");
        ImGui.End();
    }

    /// <summary>Line plot that skips missing (NaN) points. Y axis from 0 (or 0..100 for percentages).</summary>
    private void DrawCounterPlot(string label, float w, float h, Func<int, double> value, int count, bool percent)
    {
        ImGui.Text(label);
        var dl = ImGui.GetWindowDrawList();
        var p = ImGui.GetCursorScreenPos();
        dl.AddRectFilled(p, p + new Vector2(w, h), Col(20, 20, 26));
        double mx = percent ? 100 : 0;
        if (!percent)
            for (int i = 0; i < count; i++) { double v = value(i); if (double.IsFinite(v)) mx = Math.Max(mx, v); }
        if (mx <= 0) mx = 1;
        float Y(double v) => p.Y + h - (float)(Math.Clamp(v / mx, 0, 1) * h);
        for (int i = 1; i < count; i++)
        {
            double a = value(i - 1), b = value(i);
            if (!double.IsFinite(a) || !double.IsFinite(b)) continue;
            float x0 = p.X + w * (i - 1) / Math.Max(1, count - 1), x1 = p.X + w * i / Math.Max(1, count - 1);
            dl.AddLine(new Vector2(x0, Y(a)), new Vector2(x1, Y(b)), Col(110, 180, 255), 1.2f);
        }
        dl.AddText(p + new Vector2(3, 1), Col(160, 160, 170), percent ? "100%" : CounterFormat.Count((long)mx));
        dl.AddText(p + new Vector2(3, h - 14), Col(160, 160, 170), "0");
        ImGui.Dummy(new Vector2(w, h));
    }
}
