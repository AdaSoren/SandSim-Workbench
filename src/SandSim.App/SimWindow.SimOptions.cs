using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using ImGuiNET;
using SandSim.Workbench;

namespace SandSim.App;

// "Gas options" in the Sim panel: SimConfig options a model takes through SANDSIM_CFG (model.json "simOptions"), shown only
// for models that list them. Apply stores the choices in SimOptions and reloads the model and scene, since the sim reads
// SANDSIM_CFG when it is created. Other models never see these options (ModelCatalog.Load leaves them out).
public sealed partial class SimWindow
{
    private bool _optsInit;
    private bool _optGasPool = true, _optGasGather;
    private string _optGasPin = "";
    /// <summary>Screenshot hook: draw this option's tooltip as if hovered.</summary>
    private string? _optForceTooltip;
    private bool _optOpenNext;

    private static readonly Vector4 OptionsOnColour = new(1f, 0.8f, 0.3f, 1f);

    private void InitOptionControls()
    {
        _optGasPool = SimOptions.Get("GasPool") == "True";
        _optGasGather = SimOptions.Get("GasGather") == "True";
        _optGasPin = SimOptions.Get("GasPinCpus");
        _optsInit = true;
    }

    /// <summary>What Apply would set for this model ("Name=value", non-default, model's options only).</summary>
    private List<string> PendingOptions(ModelEntry model)
    {
        var list = new List<string>();
        void Add(string name, string value)
        {
            var def = SimOptions.Find(name)!;
            string v = def.Normalise(value);
            if (v.Length > 0 && v != def.DefaultValue && SimOptions.Supports(model.SimOptionNames, name)) list.Add(name + "=" + v);
        }
        Add("GasPool", _optGasPool ? "True" : "False");
        Add("GasGather", _optGasGather ? "True" : "False");
        Add("GasPinCpus", _optGasPin);
        return list;
    }

    private void ApplyOptionControls(ModelEntry model)
    {
        SimOptions.Set("GasPool", _optGasPool ? "True" : "False");
        SimOptions.Set("GasGather", _optGasGather ? "True" : "False");
        SimOptions.Set("GasPinCpus", _optGasPin);
        _optGasPin = SimOptions.Get("GasPinCpus"); // show the cleaned-up list
        _session.SwitchModel(model, keepScene: true);
    }

    /// <summary>Tooltip drawn as plain text (ImGui.SetTooltip is printf-style: the "%" in "5-9%" would be eaten).</summary>
    private static void PlainTooltip(string text)
    {
        ImGui.BeginTooltip();
        ImGui.TextUnformatted(text);
        ImGui.EndTooltip();
    }

    // ImGui.Text / TextDisabled / TextColored / TextWrapped are printf-style too: a "%" in the text (a percentage, a file
    // name) is read as a format directive and prints whatever is in memory (the garbled "Mass by material" table: "% of"
    // became %o). Text that can hold a "%" goes through these.
    private static void PlainText(string text) => ImGui.TextUnformatted(text);

    private static void PlainTextColored(Vector4 colour, string text)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, colour);
        ImGui.TextUnformatted(text);
        ImGui.PopStyleColor();
    }

    private static void PlainTextDisabled(string text) => PlainTextColored(ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled], text);

    private void OptionTooltip(string name)
    {
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled) || _optForceTooltip == name)
            PlainTooltip(SimOptions.Find(name)!.Tooltip);
    }

    private void DrawSimOptions()
    {
        var model = _sim.Model;
        if (model == null) return;
        var applied = _sim.ModelOptions;
        if (!model.HasSimOptions)
        {
            // Choices made for another model stay out of this one; say so rather than hide it.
            if (applied.Dropped.Count > 0)
            {
                ImGui.TextDisabled($"Gas options not used by this model: {string.Join("; ", applied.Dropped)}");
                if (ImGui.IsItemHovered()) PlainTooltip("This model has no such SimConfig options, so the workbench leaves them out of SANDSIM_CFG while it is loaded.\nThey still apply to models that have them (Claude Code v2 - gas leftovers).");
            }
            return;
        }
        if (!_optsInit) InitOptionControls();

        // The header shows what the loaded sim was created with, so it is visible even when collapsed.
        if (applied.Active.Count > 0) ImGui.PushStyleColor(ImGuiCol.Text, OptionsOnColour);
        if (_optOpenNext) { ImGui.SetNextItemOpen(true); _optOpenNext = false; }
        bool open = ImGui.CollapsingHeader($"Gas options: {applied.ActiveLabel}###gasoptions");
        if (applied.Active.Count > 0) ImGui.PopStyleColor();
        if (ImGui.IsItemHovered())
            PlainTooltip($"SimConfig options this model reads from SANDSIM_CFG when a scene is created.\nNow: SANDSIM_CFG={applied.Cfg ?? "(unset)"}\n"
                + "Set only while this model is loaded; other models never see them.");
        if (!open) return;

        ImGui.Indent();
        if (SimOptions.Supports(model.SimOptionNames, "GasPool"))
        {
            ImGui.Checkbox("Persistent gas workers (GasPool)", ref _optGasPool);
            OptionTooltip("GasPool");
        }
        if (SimOptions.Supports(model.SimOptionNames, "GasGather"))
        {
            ImGui.Checkbox("Gathered gas faces (GasGather)", ref _optGasGather);
            OptionTooltip("GasGather");
        }
        if (SimOptions.Supports(model.SimOptionNames, "GasPinCpus"))
        {
            ImGui.SetNextItemWidth(170);
            ImGui.InputTextWithHint("Pin gas threads to CPUs##GasPinCpus", "off (e.g. 0,2,4,6,8,10)", ref _optGasPin, 128);
            OptionTooltip("GasPinCpus");
            string suggestion = SimOptions.Find("GasPinCpus")!.Suggestion!;
            ImGui.SameLine();
            if (ImGui.SmallButton("laptop P-cores")) _optGasPin = suggestion;
            if (ImGui.IsItemHovered()) PlainTooltip($"Fill in {suggestion}: one hyperthread of each performance core on Jon's i7-13620H.");
            ImGui.SameLine();
            if (ImGui.SmallButton("off")) _optGasPin = "";
            if (ImGui.IsItemHovered()) PlainTooltip("No pinning (the default).");
            if (_optGasPin.Length > 0 && !_optGasPool)
                ImGui.TextColored(new Vector4(1f, 0.6f, 0.2f, 1f), "Pinning only acts with persistent gas workers on.");
        }

        var pending = PendingOptions(model);
        bool changed = !pending.SequenceEqual(applied.Active);
        if (!changed) ImGui.BeginDisabled();
        if (ImGui.Button("Apply (reload model + scene)")) ApplyOptionControls(model);
        if (!changed) ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            PlainTooltip("Reloads this model and the current scene so the sim is created with these options.\nThe sim state, launched events and an armed scenario are reset.");
        ImGui.SameLine();
        if (ImGui.Button("Defaults"))
        {
            _optGasPool = true; _optGasGather = false; _optGasPin = "";
        }
        if (changed) ImGui.TextColored(OptionsOnColour, "Not applied yet: " + (pending.Count == 0 ? "defaults" : string.Join("; ", pending)));
        ImGui.TextDisabled("Results are the same to the last bit with any of these; they only change speed.");
        ImGui.Unindent();
    }

    /// <summary>The active options as a short suffix for the Model combo preview.</summary>
    private string ModelOptionsSuffix() =>
        _sim.ModelOptions.Active.Count > 0 ? "  {" + string.Join("; ", _sim.ModelOptions.Active) + "}" : "";

    // SANDSIM_APP_SHOT_SCRIPT=options: open the Gas options, tick GasGather and fill the laptop pin list, apply (reload),
    // then show the GasGather tooltip and save the screenshot. Start the app on a model that has the options.
    private void ShotScriptOptions()
    {
        switch (_shotStage)
        {
            case 0 when _shotFrame > 10 && _sim.HasSim && _session.Busy == null && _session.PendingRequests == 0:
                if (_sim.Model is not { HasSimOptions: true } m)
                {
                    Console.Error.WriteLine("SANDSIM_APP_SHOT: the loaded model has no gas options; start with --model claude-v2-gas-leftovers.");
                    _shotNow = true; _shotStage = 3;
                    break;
                }
                _optOpenNext = true;
                _optGasGather = true;
                _optGasPin = SimOptions.Find("GasPinCpus")!.Suggestion!;
                ApplyOptionControls(m);
                _shotStage = 1;
                _shotFrame = 0;
                break;
            case 1 when _shotFrame > 20 && _session.Busy == null && _session.PendingRequests == 0 && _sim.ModelOptions.Active.Count > 0:
                _optForceTooltip = "GasGather";
                _showAnimation = false;     // keep the view clear for the check
                ImGui.SetWindowFocus("Sim"); // bring the Sim panel to the front (focus is not saved in imgui.ini)
                _shotStage = 2;
                _shotFrame = 0;
                break;
            case 2 when _shotFrame > 5:
                Console.WriteLine($"SANDSIM_APP_SHOT: {_sim.Model?.Name} loaded with SANDSIM_CFG={_sim.ModelOptions.Cfg ?? "(unset)"}; status: {_sim.Status}");
                _shotNow = true;
                _shotStage = 3;
                break;
            case 0 or 1 when _shotFrame > 3000:
                Console.Error.WriteLine("SANDSIM_APP_SHOT: timed out waiting for the reload; saving what is on screen.");
                _shotNow = true;
                _shotStage = 3;
                break;
        }
    }
}
