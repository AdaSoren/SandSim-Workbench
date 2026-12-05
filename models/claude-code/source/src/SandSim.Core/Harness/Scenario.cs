using System;
using System.Collections.Generic;
using System.IO;

namespace SandSim.Core.Harness;

/// <summary>
/// A named, repeatable test: scene + events + duration + what to record.
/// Saved as JSON (camelCase); see examples under scenarios/.
/// </summary>
public sealed class Scenario
{
    public string Name { get; set; } = "scenario";
    public string Description { get; set; } = "";
    /// <summary>Harness name from HarnessCatalog. Null = the catalog default (or the runner's --harness).</summary>
    public string? Harness { get; set; }
    /// <summary>Scene id to load.</summary>
    public string Scene { get; set; } = "";
    /// <summary>Total sim time to run, s.</summary>
    public double DurationS { get; set; } = 1.0;
    /// <summary>Outer step the runner asks the sim for, s. Null = the sim's SuggestedDt.</summary>
    public double? StepDtS { get; set; }
    /// <summary>How often a CSV row is written, s. Null/0 = every outer step.</summary>
    public double? SampleIntervalS { get; set; }
    /// <summary>Sim times at which PNG snapshots are written. The final time is always added.</summary>
    public List<double> SnapshotTimesS { get; set; } = new();
    /// <summary>Overlays to write at each snapshot. Empty = every supported overlay.</summary>
    public List<OverlayKind> SnapshotOverlays { get; set; } = new();
    /// <summary>Fixed colour ranges per overlay so runs are comparable, e.g. "temperature": [250, 2000].</summary>
    public Dictionary<OverlayKind, double[]> Ranges { get; set; } = new();
    /// <summary>PNG pixels per cell. Null = auto (at least 512 px on the long side, max 8).</summary>
    public int? PngScale { get; set; }
    /// <summary>Also write first/last frame PNGs of each event (for these overlays; empty = Material and Temperature).</summary>
    public bool WriteEventFrames { get; set; } = true;
    /// <summary>Relative tolerance for unexplained energy gain / mass drift.</summary>
    public double AuditRelativeTolerance { get; set; } = 1e-6;
    /// <summary>Events, launched at their AtTimeS.</summary>
    public List<EventSpec> Events { get; set; } = new();

    public static Scenario Load(string path) => SpecJson.Deserialize<Scenario>(File.ReadAllText(path));

    public void Save(string path) => File.WriteAllText(path, SpecJson.Serialize(this));

    public string ToJson() => SpecJson.Serialize(this);
}

/// <summary>
/// Drives a harness through a scenario: launches events at their times and
/// splits steps so events and snapshot times are hit exactly. Shared by the
/// runner and the viewer.
/// </summary>
public sealed class ScenarioPlayer
{
    private readonly ISimHarness _sim;
    private readonly List<EventSpec> _pending;
    private readonly List<(EventSpec Spec, int Id, string? Error)> _launched = new();

    public ScenarioPlayer(ISimHarness sim, Scenario scenario, bool loadScene = true)
    {
        _sim = sim;
        Scenario = scenario;
        if (loadScene)
            sim.LoadScene(scenario.Scene);
        _pending = new List<EventSpec>(scenario.Events);
        _pending.Sort((a, b) => a.AtTimeS.CompareTo(b.AtTimeS));
        LaunchDue();
    }

    public Scenario Scenario { get; }
    public IReadOnlyList<(EventSpec Spec, int Id, string? Error)> Launched => _launched;
    public bool Finished => _sim.SimTime >= Scenario.DurationS - 1e-12;
    public double OuterDt => Scenario.StepDtS is > 0 ? Scenario.StepDtS.Value : _sim.SuggestedDt;

    /// <summary>Time of the next scheduled launch, or +inf.</summary>
    public double NextLaunchTime => _pending.Count > 0 ? _pending[0].AtTimeS : double.PositiveInfinity;

    /// <summary>
    /// Step once, by at most OuterDt and not past <paramref name="stopAt"/>, the
    /// next launch, or the scenario end. Then launch anything now due.
    /// </summary>
    public StepResult StepOnce(double stopAt = double.PositiveInfinity)
    {
        double t = _sim.SimTime;
        double target = Math.Min(Math.Min(t + OuterDt, stopAt), Math.Min(NextLaunchTime, Scenario.DurationS));
        double dt = target - t;
        StepResult r = default;
        if (dt > 1e-15)
            r = _sim.Step(dt);
        LaunchDue();
        return r;
    }

    private void LaunchDue()
    {
        while (_pending.Count > 0 && _pending[0].AtTimeS <= _sim.SimTime + 1e-12)
        {
            var spec = _pending[0];
            _pending.RemoveAt(0);
            _sim.TryLaunchEvent(spec, out int id, out string? err);
            _launched.Add((spec, id, err));
        }
    }
}
