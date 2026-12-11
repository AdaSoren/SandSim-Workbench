using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using SandSim.Core.Harness;
using SandSim.Workbench;

namespace SandSim.Runner;

/// <summary>Headless helpers shared by the runner commands and tests.</summary>
public static class RunnerHost
{
    public static string? ScenesDirectory()
    {
        string? root = WorkbenchPaths.FindRepoRoot();
        return root != null ? Path.Combine(root, "scenes") : null;
    }

    private static IReadOnlyList<SceneSpec>? _official;
    /// <summary>The official metre-based v2 scenes found in the scenes folder.</summary>
    public static IReadOnlyList<SceneSpec> OfficialScenes()
    {
        if (_official != null) return _official;
        string? dir = ScenesDirectory();
        return _official = dir != null ? SceneFiles.LoadFolder(dir) : new List<SceneSpec>();
    }

    /// <summary>Load a scene by key or id (model, workbench or official v2). Returns the paint/native report for neutral and official scenes.</summary>
    public static SceneLoadReport? LoadScene(ISimHarness sim, ModelEntry entry, IReadOnlyList<WorkbenchScene> neutral, string keyOrId)
    {
        var scenes = SceneCatalog.Build(sim, entry, neutral, OfficialScenes());
        var scene = SceneCatalog.FindForScenario(scenes, keyOrId) ?? throw new ArgumentException($"{entry.DisplayName} has no scene '{keyOrId}'.");
        return SceneCatalog.Load(sim, entry, scene);
    }

    /// <summary>Load a model, step its default scene, unload it. Throws on failure.</summary>
    public static string Smoke(ModelCatalog catalog, ModelEntry entry, IReadOnlyList<WorkbenchScene> neutral, int steps)
    {
        var sw = Stopwatch.StartNew();
        using var m = catalog.Load(entry);
        var sim = m.Harness;
        double loadS = sw.Elapsed.TotalSeconds;
        var scenes = SceneCatalog.Build(sim, entry, neutral, OfficialScenes());
        double dt = sim.SuggestedDt > 0 ? sim.SuggestedDt : 1e-3;
        sw.Restart();
        for (int i = 0; i < steps; i++)
        {
            var r = sim.Step(dt);
            if (r.Status != StepStatus.Ok) throw new InvalidOperationException($"step {i} returned {r.Status}");
        }
        var a = sim.ReadAudit();
        int model = scenes.Count(s => s.Source == SceneSource.Model), wb = scenes.Count(s => s.Source == SceneSource.Workbench);
        return $"{entry.Name}: OK  harness '{sim.Name}' ({sim.GetType().Assembly.GetName().Name}), scene '{sim.CurrentSceneId}' {sim.Grid.Width}x{sim.Grid.Height}, "
             + $"{steps} x {dt:G3} s in {sw.Elapsed.TotalSeconds:F2} s (load {loadS:F2} s), t={sim.SimTime:G4} s, mass {a.MassKg:G6} kg; scenes: {model} model, {wb} workbench"
             + (entry.HasSimOptions ? $"; gas options: {m.Options.ActiveLabel}" : "")
             + (m.Options.Dropped.Count > 0 ? $"; left out (model lacks them): {string.Join("; ", m.Options.Dropped)}" : "");
    }
}
