using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using SandSim.Core.Harness;

namespace SandSim.Workbench;

/// <summary>What a <see cref="JournalEntry"/> records.</summary>
public enum JournalKind
{
    /// <summary>One or more outer steps of the same dt (<see cref="JournalEntry.Count"/> of them, back to back).</summary>
    Step,
    /// <summary>One brush stamp (Paint, Heat, Erase or Spark) at one cell: a drag is one stamp per cell crossed.</summary>
    Brush,
    /// <summary>An event launched through the Launcher / Shot panel (the spec as launched).</summary>
    Launch,
    /// <summary>Play pressed (informational: the steps it took are the Step entries after it).</summary>
    Play,
    /// <summary>Pause pressed (informational).</summary>
    Pause,
}

/// <summary>The brush tool a stamp came from (the shared <see cref="PaintKind"/> plus the workbench's names).</summary>
public enum BrushTool { Paint, Heat, Erase, Spark, Other }

/// <summary>
/// One thing that happened to the live sim, in the order the sim thread did it. Steps, brush stamps and launches change
/// the state and are replayed; Play / Pause are markers. <see cref="StepIndex"/> is the number of outer steps taken
/// before this entry since the scene was loaded, <see cref="SimTimeS"/> the sim time when it was applied.
/// </summary>
public sealed class JournalEntry
{
    public JournalKind Kind { get; set; }
    /// <summary>Position in the journal (0, 1, 2, ...).</summary>
    public int Seq { get; set; }
    public long StepIndex { get; set; }
    public double SimTimeS { get; set; }
    /// <summary>Wall time since the scene was loaded, s (informational: replay does not depend on it).</summary>
    public double WallS { get; set; }

    // Step
    /// <summary>The dt the sim was stepped with (after the workbench's event caps), s.</summary>
    public double? DtS { get; set; }
    /// <summary>Back-to-back steps of exactly <see cref="DtS"/> (run-length; 1 for a single step).</summary>
    public int? Count { get; set; }

    // Brush
    public BrushTool? Tool { get; set; }
    /// <summary>Brush strokes: stamps of one mouse drag share a stroke number (0 = not from the mouse, e.g. a script).</summary>
    public int? Stroke { get; set; }
    public PaintKind? PaintKind { get; set; }
    public int? X { get; set; }
    public int? Y { get; set; }
    /// <summary>World position of the cell centre, m (informational).</summary>
    public double? XM { get; set; }
    public double? YM { get; set; }
    public int? RadiusCells { get; set; }
    public int? MaterialId { get; set; }
    public string? Material { get; set; }
    public int? ComponentId { get; set; }
    public PaintPlacement? Placement { get; set; }
    /// <summary>What Auto resolved to for this material, when the placement was Auto (informational).</summary>
    public PaintPlacement? Resolved { get; set; }
    public double? DustKgM3 { get; set; }
    /// <summary>Heat brush: temperature change, K.</summary>
    public double? HeatDeltaK { get; set; }
    /// <summary>Spark: spark temperature, K (0 = the sim's default).</summary>
    public double? SparkK { get; set; }
    /// <summary>Cells the stamp changed, as the sim reported.</summary>
    public int? Cells { get; set; }

    // Launch
    public int? EventId { get; set; }
    public string? SpecJson { get; set; }

    public static BrushTool ToolOf(PaintKind k) => k switch
    {
        Core.Harness.PaintKind.SetMaterial => BrushTool.Paint,
        Core.Harness.PaintKind.AddHeat => BrushTool.Heat,
        Core.Harness.PaintKind.SetVacuum => BrushTool.Erase,
        Core.Harness.PaintKind.Spark => BrushTool.Spark,
        _ => BrushTool.Other,
    };

    /// <summary>The stamp exactly as it was sent to the sim.</summary>
    public PaintOp ToPaintOp()
    {
        if (Kind != JournalKind.Brush || PaintKind is not { } pk) throw new InvalidOperationException($"journal entry {Seq} is not a brush stamp");
        return new PaintOp
        {
            Kind = pk, CenterX = X ?? 0, CenterY = Y ?? 0, RadiusCells = RadiusCells ?? 0, MaterialId = MaterialId ?? 0, ComponentId = ComponentId ?? 0,
            Placement = Placement ?? PaintPlacement.Solid, DustKgM3 = DustKgM3 ?? 0,
            DeltaTemperatureK = pk == Core.Harness.PaintKind.Spark ? SparkK ?? 0 : HeatDeltaK ?? 0,
        };
    }

    public JournalEntry Clone() => (JournalEntry)MemberwiseClone();
}

/// <summary>
/// Everything done to the live sim since its scene was loaded, in order: the session's "tape". Saved in a package as
/// journal.json; <see cref="SimSession.Replay"/> plays it back into a freshly loaded scene and, the models being
/// deterministic, gets the same state bit for bit. Thread-safe: the sim thread appends, anyone reads a copy.
/// </summary>
public sealed class SessionJournal
{
    public const string KindName = "sandsim-session-journal";
    public const int CurrentFormat = 1;

    public string Kind { get; set; } = KindName;
    public int Format { get; set; } = CurrentFormat;
    public string? Model { get; set; }
    /// <summary>Scene key as the workbench knows it (e.g. "wb:planet-city-atmosphere" or a model scene id).</summary>
    public string? SceneKey { get; set; }
    public string? SceneId { get; set; }
    /// <summary>The scenario loaded with the scene (it then drives the steps), or null.</summary>
    public string? ScenarioJson { get; set; }
    /// <summary>SANDSIM_CFG options the model was loaded with ("defaults" if none). Results only depend on those that change physics.</summary>
    public string? ModelOptions { get; set; }
    public GridInfo Grid { get; set; }
    public List<JournalEntry> Entries { get; set; } = new();

    [JsonIgnore] private readonly object _gate = new();
    [JsonIgnore] private long _steps;

    /// <summary>Outer steps recorded so far.</summary>
    [JsonIgnore] public long StepCount { get { lock (_gate) return _steps; } }

    /// <summary>Brush stamps recorded so far.</summary>
    [JsonIgnore] public int BrushCount { get { lock (_gate) return Entries.Count(e => e.Kind == JournalKind.Brush); } }

    /// <summary>True when there is something to replay (steps, stamps or launches).</summary>
    [JsonIgnore] public bool HasActions { get { lock (_gate) return Entries.Any(e => e.Kind is JournalKind.Step or JournalKind.Brush or JournalKind.Launch); } }

    /// <summary>Forget everything and start a new tape for a freshly loaded scene.</summary>
    public void Reset(string? model, string? sceneKey, string? sceneId, string? scenarioJson, string? modelOptions, GridInfo grid)
    {
        lock (_gate)
        {
            Entries.Clear();
            _steps = 0;
            Model = model; SceneKey = sceneKey; SceneId = sceneId; ScenarioJson = scenarioJson; ModelOptions = modelOptions; Grid = grid;
        }
    }

    public void SetScenario(string? json) { lock (_gate) ScenarioJson = json; }

    /// <summary>Record an outer step of <paramref name="dt"/> taken at <paramref name="simTimeBefore"/>. Consecutive equal steps merge.</summary>
    public void AddStep(double dt, double simTimeBefore, double wallS)
    {
        lock (_gate)
        {
            if (Entries.Count > 0 && Entries[^1] is { Kind: JournalKind.Step } last && last.DtS is double d
                && BitConverter.DoubleToInt64Bits(d) == BitConverter.DoubleToInt64Bits(dt))
                last.Count = (last.Count ?? 1) + 1;
            else
                Entries.Add(new JournalEntry { Kind = JournalKind.Step, Seq = Entries.Count, StepIndex = _steps, SimTimeS = simTimeBefore, WallS = wallS, DtS = dt, Count = 1 });
            _steps++;
        }
    }

    /// <summary>Record a brush stamp as applied. <paramref name="materialName"/> and <paramref name="resolved"/> are informational.</summary>
    public JournalEntry AddBrush(PaintOp op, int stroke, int cells, double simTimeS, double wallS, GridInfo grid, string? materialName, PaintPlacement? resolved)
    {
        var (xm, ym) = grid.CellCount > 0 ? grid.CellCentreToWorld(op.CenterX, op.CenterY) : (double.NaN, double.NaN);
        var e = new JournalEntry
        {
            Kind = JournalKind.Brush, SimTimeS = simTimeS, WallS = wallS,
            Tool = JournalEntry.ToolOf(op.Kind), Stroke = stroke, PaintKind = op.Kind, X = op.CenterX, Y = op.CenterY,
            XM = double.IsFinite(xm) ? xm : null, YM = double.IsFinite(ym) ? ym : null, RadiusCells = op.RadiusCells, Cells = cells,
        };
        switch (op.Kind)
        {
            case Core.Harness.PaintKind.SetMaterial:
                e.MaterialId = op.MaterialId; e.Material = materialName; e.ComponentId = op.ComponentId; e.Placement = op.Placement;
                e.Resolved = op.Placement == PaintPlacement.Auto ? resolved : null;
                e.DustKgM3 = op.DustKgM3;
                break;
            case Core.Harness.PaintKind.SetComponent: e.ComponentId = op.ComponentId; break;
            case Core.Harness.PaintKind.AddHeat: e.HeatDeltaK = op.DeltaTemperatureK; break;
            case Core.Harness.PaintKind.Spark: e.SparkK = op.DeltaTemperatureK; break;
        }
        Append(e);
        return e;
    }

    public void AddLaunch(int eventId, string specJson, double simTimeS, double wallS) =>
        Append(new JournalEntry { Kind = JournalKind.Launch, SimTimeS = simTimeS, WallS = wallS, EventId = eventId, SpecJson = specJson });

    /// <summary>Play / Pause markers (skipped when the last marker is the same).</summary>
    public void AddMarker(JournalKind kind, double simTimeS, double wallS)
    {
        lock (_gate)
        {
            var lastMarker = Entries.LastOrDefault(e => e.Kind is JournalKind.Play or JournalKind.Pause);
            if (lastMarker?.Kind == kind) return;
            if (lastMarker == null && kind == JournalKind.Pause) return;
        }
        Append(new JournalEntry { Kind = kind, SimTimeS = simTimeS, WallS = wallS });
    }

    private void Append(JournalEntry e)
    {
        lock (_gate)
        {
            e.Seq = Entries.Count;
            e.StepIndex = _steps;
            Entries.Add(e);
        }
    }

    /// <summary>A deep copy, safe to serialise or replay while the original keeps recording.</summary>
    public SessionJournal Copy()
    {
        lock (_gate)
        {
            var j = new SessionJournal
            {
                Kind = Kind, Format = Format, Model = Model, SceneKey = SceneKey, SceneId = SceneId, ScenarioJson = ScenarioJson,
                ModelOptions = ModelOptions, Grid = Grid, Entries = Entries.Select(e => e.Clone()).ToList(),
            };
            j._steps = _steps;
            return j;
        }
    }

    /// <summary>One line: what the tape holds.</summary>
    public string Summary()
    {
        lock (_gate)
        {
            long steps = Entries.Where(e => e.Kind == JournalKind.Step).Sum(e => (long)(e.Count ?? 1));
            double simEnd = Entries.Where(e => e.Kind == JournalKind.Step).Select(e => e.SimTimeS + (e.DtS ?? 0) * (e.Count ?? 1)).DefaultIfEmpty(0).Max();
            int brush = Entries.Count(e => e.Kind == JournalKind.Brush);
            int strokes = Entries.Where(e => e.Kind == JournalKind.Brush).Select(e => e.Stroke ?? 0).Distinct().Count();
            int launches = Entries.Count(e => e.Kind == JournalKind.Launch);
            var tools = Entries.Where(e => e.Kind == JournalKind.Brush).GroupBy(e => e.Tool ?? BrushTool.Other).Select(g => $"{g.Count()} {g.Key}");
            return FormattableString.Invariant($"{steps} steps to t = {simEnd:G6} s, {brush} brush stamps in {strokes} strokes ({string.Join(", ", tools)}), {launches} launches");
        }
    }

    // ------------------------------------------------------------------ JSON

    internal static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        IncludeFields = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: true) },
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>The header on its own lines, then one entry per line (readable, diff-able, and compresses well).</summary>
    public string ToJson()
    {
        var j = Copy();
        var sb = new System.Text.StringBuilder();
        sb.Append("{\n");
        void Prop(string name, object? v) => sb.Append("  \"").Append(name).Append("\": ").Append(JsonSerializer.Serialize(v, Json)).Append(",\n");
        Prop("kind", j.Kind); Prop("format", j.Format); Prop("model", j.Model); Prop("sceneKey", j.SceneKey); Prop("sceneId", j.SceneId);
        Prop("scenarioJson", j.ScenarioJson); Prop("modelOptions", j.ModelOptions); Prop("grid", j.Grid);
        sb.Append("  \"entries\": [\n");
        for (int i = 0; i < j.Entries.Count; i++)
            sb.Append("    ").Append(JsonSerializer.Serialize(j.Entries[i], Json)).Append(i + 1 < j.Entries.Count ? ",\n" : "\n");
        sb.Append("  ]\n}\n");
        return sb.ToString();
    }

    /// <summary>Parse journal.json. Throws <see cref="InvalidOperationException"/> for a newer or foreign file.</summary>
    public static SessionJournal FromJson(string json)
    {
        var j = JsonSerializer.Deserialize<SessionJournal>(json, Json) ?? throw new InvalidOperationException("empty journal");
        if (j.Kind != KindName) throw new InvalidOperationException($"not a session journal (kind '{j.Kind}')");
        if (j.Format > CurrentFormat) throw new InvalidOperationException($"journal format {j.Format} is newer than this workbench ({CurrentFormat})");
        for (int i = 0; i < j.Entries.Count; i++) j.Entries[i].Seq = i;
        j._steps = j.Entries.Where(e => e.Kind == JournalKind.Step).Sum(e => (long)(e.Count ?? 1));
        return j;
    }
}
