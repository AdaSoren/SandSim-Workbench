using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace SandSim.Workbench;

public enum SimOptionKind { Bool, CpuList }

/// <summary>One SimConfig property a model can take through SANDSIM_CFG, as the workbench offers it.</summary>
public sealed record SimOptionDef(string Name, SimOptionKind Kind, string Label, string DefaultValue, string Tooltip, string? Suggestion = null)
{
    /// <summary>Normalise a value: bools to True/False, CPU lists to digits, commas and dashes only (a ';' or '=' would
    /// break SANDSIM_CFG parsing). Empty = the model's default.</summary>
    public string Normalise(string? value)
    {
        value = value?.Trim() ?? "";
        if (Kind == SimOptionKind.Bool)
            return value.Length == 0 ? "" : bool.TryParse(value, out bool b) ? (b ? "True" : "False")
                : value is "1" or "on" or "yes" ? "True" : value is "0" or "off" or "no" ? "False"
                : throw new ArgumentException($"{Name}: '{value}' is not true/false.");
        var sb = new StringBuilder(value.Length);
        foreach (char c in value) if (char.IsAsciiDigit(c) || c is ',' or '-') sb.Append(c);
        return sb.ToString().Trim(',');
    }
}

/// <summary>What SANDSIM_CFG was set to while one model was loaded.</summary>
public sealed record SimOptionsApplied(string? Cfg, IReadOnlyList<string> Active, IReadOnlyList<string> Dropped)
{
    public static readonly SimOptionsApplied None = new(null, Array.Empty<string>(), Array.Empty<string>());
    /// <summary>E.g. "GasGather=True; GasPinCpus=0,2,4,6,8,10", or "defaults".</summary>
    public string ActiveLabel => Active.Count == 0 ? "defaults" : string.Join("; ", Active);
}

/// <summary>
/// Workbench choices for model options that the sim reads from the SANDSIM_CFG environment variable
/// ("Name=value;Name=value", Simulation.ApplyEnvConfig in the v2 code). The variable is process-wide, and a model throws
/// "SANDSIM_CFG: no config &lt;name&gt;" for a property it doesn't have, so the workbench never leaves it set globally:
/// <see cref="ModelCatalog.Load"/> composes the value for the model being loaded (only the options its model.json lists in
/// "simOptions"), sets it for the life of that <see cref="LoadedModel"/>, and restores the previous value on unload.
/// Known options in an inherited SANDSIM_CFG are dropped for models that don't list them; anything else in it is passed on.
/// </summary>
public static class SimOptions
{
    public const string EnvVar = "SANDSIM_CFG";

    public static readonly IReadOnlyList<SimOptionDef> Known = new[]
    {
        new SimOptionDef("GasPool", SimOptionKind.Bool, "Persistent gas workers (GasPool)", "True",
            "Runs the gas step's parallel loops on threads that stay alive between steps (the sim thread plus SANDSIM_THREADS - 1)\n"
          + "instead of .NET's Parallel.ForEach, with two passes fused into one.\n"
          + "On by default in this branch: 8-40% faster on the gas-heavy bench rows at 6 threads, no change at 1 thread.\n"
          + "Same results either way. Turn it off to get the older M6d / float-trial gas path back.\n"
          + "CPU pinning only works with this on."),
        new SimOptionDef("GasGather", SimOptionKind.Bool, "Gathered gas faces (GasGather)", "False",
            "Gathered gas faces instead of the coloured scatter.\n"
          + "Normally the face pass works on tiles in 4 colours, so two threads never write the same cell; that costs 4 parallel\n"
          + "loops per stage. With this on, each face writes what it gives a cell into that cell's side slot (E, S, W, N), all\n"
          + "tiles run in one loop, and the apply pass adds up each cell's four slots in the same order as the scatter.\n"
          + "Results are the same to the last bit.\n"
          + "Why it is off: it measured slower on Jon's laptop, 5-9% at 6 threads and 8-16% at 1 thread. The extra writes and\n"
          + "reads of the side slots cost more than the colour barriers it saves, which are cheap with persistent gas workers.\n"
          + "It might pay on a machine with many more cores.\n"
          + "It quietly falls back to the scatter on grids it can't pack (tiles under 2 or over 63 cells, or more than 64 gas species)."),
        new SimOptionDef("GasPinCpus", SimOptionKind.CpuList, "Pin gas threads to CPUs (GasPinCpus)", "",
            "Ties each gas thread to one logical CPU, so the OS can't move it between cores, or onto an efficiency core,\n"
          + "in the middle of a gas step. Empty = no pinning (the default).\n"
          + "Only acts with Persistent gas workers on and SANDSIM_THREADS above 1 (the sim uses 6 when SANDSIM_THREADS is not set).\n"
          + "Only the gas threads are pinned; particles, health and node builds stay on the normal thread pool.\n"
          + "The list: CPU numbers and ranges, in order, e.g. 0,2,4,6,8,10 or 0-5,12-15. Gas thread k takes entry k; thread 0 is\n"
          + "the sim's own thread, pinned for the gas step only and set back afterwards. More threads than entries wrap round\n"
          + "(two threads then share a CPU). Numbers this machine doesn't have are ignored.\n"
          + "On Jon's laptop (i7-13620H) 0,2,4,6,8,10 puts 6 threads on one hyperthread of each performance core; the full\n"
          + "hardware order is 0,2,4,6,8,10,1,3,5,7,9,11,12-15 (12-15 are the efficiency cores).\n"
          + "Why it is off: at 6 threads it measured no gain here (-4% to +3% on most rows, one noisy row +42%).\n"
          + "It may help on a busier or bigger machine. Results are the same to the last bit, pinned or not.",
            Suggestion: "0,2,4,6,8,10"),
    };

    public static SimOptionDef? Find(string name) =>
        Known.FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase));

    private static readonly object Gate = new();
    private static readonly Dictionary<string, string> Chosen = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>SANDSIM_CFG as the process started (before any model load changed it).</summary>
    public static readonly string? StartupCfg = Environment.GetEnvironmentVariable(EnvVar);

    static SimOptions()
    {
        // Known options in the inherited variable become the starting choices, so the UI shows them and can turn them off.
        foreach (string kv in (StartupCfg ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] p = kv.Split('=', 2);
            var def = Find(p[0]);
            if (def == null) continue;
            try { string v = def.Normalise(p.Length > 1 ? p[1] : ""); if (v.Length > 0 && v != def.DefaultValue) Chosen[def.Name] = v; }
            catch (ArgumentException) { }
        }
    }

    /// <summary>Set (or clear, with null/empty or the default value) a workbench choice. Takes effect at the next model load.</summary>
    public static void Set(string name, string? value)
    {
        var def = Find(name) ?? throw new ArgumentException($"Unknown sim option '{name}'. Known: {string.Join(", ", Known.Select(k => k.Name))}.");
        string v = def.Normalise(value);
        lock (Gate)
        {
            if (v.Length == 0 || v == def.DefaultValue) Chosen.Remove(def.Name);
            else Chosen[def.Name] = v;
        }
    }

    /// <summary>The workbench's current choice for an option, or its default.</summary>
    public static string Get(string name)
    {
        var def = Find(name) ?? throw new ArgumentException($"Unknown sim option '{name}'.");
        lock (Gate) return Chosen.TryGetValue(def.Name, out string? v) ? v : def.DefaultValue;
    }

    public static void Clear() { lock (Gate) Chosen.Clear(); }

    /// <summary>Non-default choices, in <see cref="Known"/> order.</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> Choices
    {
        get { lock (Gate) return Known.Where(d => Chosen.ContainsKey(d.Name)).Select(d => KeyValuePair.Create(d.Name, Chosen[d.Name])).ToList(); }
    }

    /// <summary>Command-line flags (runner and app): --gas-pool on|off, --gas-gather on|off, --gas-pin LIST|off.</summary>
    public const string ArgsHelp = "--gas-pool on|off  --gas-gather on|off  --gas-pin LIST|off  (models with gas options only, e.g. claude-v2-gas-leftovers)";

    private static readonly (string Flag, string Name)[] Flags = { ("--gas-pool", "GasPool"), ("--gas-gather", "GasGather"), ("--gas-pin", "GasPinCpus") };

    /// <summary>Apply and remove the gas option flags from <paramref name="args"/>; returns the rest. Throws ArgumentException on a bad value.</summary>
    public static string[] TakeArgs(string[] args)
    {
        var rest = new List<string>(args.Length);
        for (int i = 0; i < args.Length; i++)
        {
            int f = Array.FindIndex(Flags, x => x.Flag == args[i]);
            if (f < 0) { rest.Add(args[i]); continue; }
            if (i + 1 >= args.Length) throw new ArgumentException($"{args[i]} needs a value.");
            string v = args[++i];
            if (Flags[f].Name == "GasPinCpus" && v is "off" or "none") v = "";
            Set(Flags[f].Name, v);
        }
        return rest.ToArray();
    }

    /// <summary>True when the model's model.json lists the option in "simOptions".</summary>
    public static bool Supports(IReadOnlyCollection<string>? supported, string name) =>
        supported != null && supported.Any(s => string.Equals(s, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// SANDSIM_CFG for a model that accepts <paramref name="supported"/>: <paramref name="inherited"/> (the value before the
    /// load) with every known option taken out (the workbench owns those; inherited ones were read into the choices at
    /// start-up), then the workbench's non-default choices for the options this model has. Anything else in
    /// <paramref name="inherited"/> is passed on untouched. Cfg is null when nothing is left.
    /// </summary>
    public static SimOptionsApplied Compose(IReadOnlyCollection<string>? supported, string? inherited)
    {
        var choices = Choices;
        var parts = new List<string>();
        var active = new List<string>();
        var dropped = new List<string>();
        foreach (string kv in (inherited ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Find(kv.Split('=')[0]) == null) parts.Add(kv); // not ours: pass on untouched
        }
        foreach (var (name, value) in choices)
        {
            string kv = name + "=" + value;
            if (!Supports(supported, name)) { dropped.Add(kv); continue; } // the model would throw "no config <name>"
            parts.Add(kv);
            active.Add(kv);
        }
        return new SimOptionsApplied(parts.Count > 0 ? string.Join(";", parts) : null, active, dropped);
    }
}
