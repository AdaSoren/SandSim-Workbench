using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SandSim.Core.Harness;
using SandSim.Runner;
using SandSim.Workbench;

// SandSim.Runner (workbench): headless scenario runner over any model plugin. No display needed.
//
//   SandSim.Runner run <scenario.json> [--out DIR] [--model NAME] [--fail-on-audit] [--counters [--counter-scope process|sim-thread]]
//                        --counters: hardware cache-miss counters per step -> counters.csv (Linux only; see docs/cache-counters.md)
//   SandSim.Runner bench <scenario.json> [--scene S] [--model NAME] [--runs N] [--warmup N] [--seed N] [--threads N|off]
//                        [--parallel N] [--battle N] [--out DIR]     time launch-to-health-ready at seeded aim points
//   SandSim.Runner list                 models, their commits, and their scenes by source
//   SandSim.Runner smoke [--model NAME] [--steps N]   load each model (or one) and step its first scene
//   SandSim.Runner example <kind>       print an example spec (projectile | laser | blast) or scenario

if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
{
    Console.WriteLine("Usage:\n  SandSim.Runner run <scenario.json> [--out DIR] [--model NAME] [--fail-on-audit] [--counters [--counter-scope process|sim-thread]]\n  SandSim.Runner bench <scenario.json> [--scene S] [--model NAME] [--runs N] [--warmup N] [--seed N] [--threads N|off] [--parallel N] [--battle N] [--out DIR]\n  SandSim.Runner list\n  SandSim.Runner views [--model NAME] [--scene S] [--steps N] [--dt S] [--out DIR]   PNGs of the material, pressure, Game and Phase views\n  SandSim.Runner smoke [--model NAME] [--steps N]\n  SandSim.Runner example projectile|laser|blast|scenario\n\n--harness is accepted as an alias of --model. Models: stub plus models/*/model.json.");
    return 0;
}

var catalog = ModelCatalog.Discover();
var neutral = WorkbenchScene.LoadFolder(RunnerHost.ScenesDirectory());

string? Opt(string name, string? alias = null)
{
    for (int i = 1; i < args.Length - 1; i++)
        if (args[i] == name || (alias != null && args[i] == alias)) return args[i + 1];
    return null;
}

switch (args[0])
{
    case "views":
    {
        // Headless check of the workbench-only Game / Phase views: writes material, pressure, game, phase PNGs.
        string model = Opt("--model", "--harness") ?? ModelCatalog.StubName;
        string scene = Opt("--scene") ?? "";
        string outDir = Opt("--out") ?? "/workspace/sand-sim-workbench-shots";
        int steps = int.Parse(Opt("--steps") ?? "0");
        double dt = double.Parse(Opt("--dt") ?? "0", System.Globalization.CultureInfo.InvariantCulture);
        var entry = catalog.Find(model);
        if (entry == null) { Console.Error.WriteLine($"Unknown model '{model}'."); return 1; }
        using var m = catalog.Load(entry);
        if (scene.Length > 0) RunnerHost.LoadScene(m.Harness, entry, neutral, scene);
        var sim = m.Harness;
        if (dt <= 0) dt = sim.SuggestedDt > 0 ? sim.SuggestedDt : 1e-3;
        var phases = MaterialPhaseTable.For(entry, sim.Materials);
        Directory.CreateDirectory(outDir);
        var g = sim.Grid;
        int n = g.CellCount;
        float[] Read(OverlayKind k)
        {
            var buf = new float[n];
            if (!sim.SupportedOverlays.Contains(k) || !sim.ReadOverlay(k, buf)) Array.Fill(buf, float.NaN);
            return buf;
        }
        CellPhase[]? prev = null;
        int scale = Math.Clamp((int)Math.Ceiling(768.0 / Math.Max(g.Width, g.Height)), 1, 8);
        for (int step = 0; step <= steps; step++)
        {
            if (step > 0) sim.Step(dt);
            bool keep = step == steps || (steps > 0 && step == steps - 1);
            if (!keep) continue; // keep only the last two steps (previous + current) for the phase-change highlight
            var mat = Read(OverlayKind.Material);
            var pr = Read(OverlayKind.Pressure);
            var de = sim.SupportedOverlays.Contains(OverlayKind.Pressure) ? Array.Empty<float>() : Read(OverlayKind.Density);
            var cur = new CellPhase[n];
            var tk = phases.UsesTemperature ? Read(OverlayKind.Temperature) : Array.Empty<float>();
            CompositeViews.ComputePhases(phases, mat, pr, de, cur, tk);
            var counts = new int[4];
            foreach (var c in cur) counts[(int)c]++;
            int changed = 0;
            if (prev != null) for (int i = 0; i < n; i++) if (prev[i] != cur[i]) changed++;
            string tag = $"{entry.Name}_{(scene.Length > 0 ? scene.Replace(':', '-').Replace('/', '-') : sim.CurrentSceneId)}_step{step}";
            Console.WriteLine($"{tag}: t={sim.SimTime:G6}s grid {g.Width}x{g.Height}; vacuum {counts[0]}, solid {counts[1]}, liquid {counts[2]}, gas {counts[3]}; phase-changed cells {changed}");
            if (step == steps)
            {
                void Save(string name, byte[] rgba) => PngWriter.Write(Path.Combine(outDir, $"{tag}_{name}.png"), OverlayColorizer.Upscale(rgba, g.Width, g.Height, scale), g.Width * scale, g.Height * scale);
                var rgba = new byte[n * 4];
                OverlayColorizer.Render(OverlayKind.Material, mat, sim.Materials, 0, 1, false, rgba);
                Save("material", rgba);
                var (pmin, pmax, plog) = OverlayColorizer.DefaultRange(OverlayKind.Pressure);
                OverlayColorizer.Render(OverlayKind.Pressure, pr, sim.Materials, pmin, pmax, plog, rgba);
                Save("pressure", rgba);
                CompositeViews.Render(OverlayKind.Game, g.Width, g.Height, mat, pr, de, cur, ReadOnlySpan<CellPhase>.Empty, sim.Materials, rgba);
                Save("game", rgba);
                CompositeViews.Render(OverlayKind.Phase, g.Width, g.Height, mat, pr, de, cur, prev ?? ReadOnlySpan<CellPhase>.Empty, sim.Materials, rgba);
                Save("phase", rgba);
            }
            prev = cur;
        }
        return 0;
    }

    case "list":
        foreach (var entry in catalog.Entries)
        {
            Console.WriteLine($"{entry.Name}  [{entry.DisplayName}{(entry.SourceLabel != null ? " " + entry.SourceLabel : "")}]{(entry.Problem != null ? "  UNAVAILABLE: " + entry.Problem : "")}");
            if (entry.Build is { } bi)
                Console.WriteLine(bi.IsLive ? $"  built from {bi.Repo} branch {bi.Branch}, tip {bi.Commit}"
                    : $"  built from the frozen snapshot {bi.Commit}" + (string.IsNullOrEmpty(bi.FallbackReason) ? "" : $" (live not used: {bi.FallbackReason})"));
            if (entry.Problem != null) continue;
            using var m = catalog.Load(entry);
            var scenes = SceneCatalog.Build(m.Harness, entry, neutral, RunnerHost.OfficialScenes());
            foreach (var group in new[] { SceneSource.Model, SceneSource.Workbench })
            {
                Console.WriteLine(group == SceneSource.Model ? "  Model scenes:" : "  Workbench scenes:");
                foreach (var s in scenes)
                    if (s.Source == group) Console.WriteLine($"    {s.Key}: {s.Description}");
            }
        }
        return 0;

    case "smoke":
    {
        int steps = int.TryParse(Opt("--steps"), out int n) ? n : 3;
        string? only = Opt("--model", "--harness");
        int failures = 0;
        foreach (var entry in catalog.Entries)
        {
            if (only != null && !entry.Matches(only)) continue;
            try
            {
                var r = RunnerHost.Smoke(catalog, entry, neutral, steps);
                Console.WriteLine(r);
            }
            catch (Exception e)
            {
                failures++;
                Console.WriteLine($"{entry.Name}: FAILED {e.GetType().Name}: {e.Message}");
            }
        }
        return failures == 0 ? 0 : 4;
    }

    case "probe":
    {
        var o = new Probe.Options();
        o.Model = Opt("--model", "--harness") ?? o.Model;
        o.Scene = Opt("--scene") ?? o.Scene;
        o.Shape = Opt("--shape") ?? o.Shape;
        double D(string s) => double.Parse(s, System.Globalization.CultureInfo.InvariantCulture);
        if (Opt("--size") is string sz) o.Size = D(sz);
        if (Opt("--width") is string wd) o.Width = D(wd);
        if (Opt("--speed") is string sp) o.Speed = D(sp);
        if (Opt("--dist") is string di) o.DistFraction = D(di);
        if (Opt("--steps") is string st) o.Steps = int.Parse(st);
        if (Opt("--repeat") is string rp) o.Repeat = int.Parse(rp);
        if (Opt("--frame-step") is string fs) o.FrameStep = D(fs);
        o.Png = Opt("--png");
        if (Opt("--dir") is string dr) o.DirDeg = D(dr);
        if (Opt("--tx") is string txs) o.TargetX = D(txs);
        if (Opt("--ty") is string tys) o.TargetY = D(tys);
        o.PlayToEnd = Array.IndexOf(args, "--play-to-end") > 0;
        o.ThenPlay = Array.IndexOf(args, "--then-play") > 0;
        if (Opt("--after") is string af) o.After = int.Parse(af);
        Console.Write(Probe.Run(catalog, neutral, o));
        return 0;
    }

    case "bench":
    {
        string? scenarioPath = Opt("--scenario") ?? (args.Length > 1 && !args[1].StartsWith("--") ? args[1] : null);
        if (scenarioPath == null) { Console.Error.WriteLine("bench needs a scenario: bench <scenario.json> or bench --scenario FILE [--scene S]."); return 1; }
        var scenario = Scenario.Load(scenarioPath);
        if (Opt("--scene") is string sceneOverride) scenario.Scene = sceneOverride;
        string want = Opt("--model", "--harness") ?? scenario.Harness ?? ModelCatalog.StubName;
        var entry = catalog.Find(want);
        if (entry == null) { Console.Error.WriteLine($"Unknown model '{want}'."); return 1; }
        int I(string name, int def) => int.TryParse(Opt(name), out int v) ? v : def;
        string? thr = Opt("--threads");
        int? threads = thr == "off" ? null : int.TryParse(thr, out int tv) ? tv : 6;
        string outDir = Opt("--out") ?? Path.Combine("bench-output", entry.Name, scenario.Name);
        var loaded = new List<LoadedModel>();
        try
        {
            var opts = new BenchOptions
            {
                Factory = () => { var m = catalog.Load(entry); loaded.Add(m); return m.Harness; },
                LoadScene = (sim, scene) => RunnerHost.LoadScene(sim, entry, neutral, scene),
                Scenario = scenario,
                Runs = I("--runs", 30), Warmup = I("--warmup", 3), Seed = I("--seed", 1), Threads = threads,
                Parallel = I("--parallel", 0), Battle = I("--battle", 0),
                OutDir = outDir, ModelLabel = entry.DisplayName + (entry.SourceLabel != null ? " " + entry.SourceLabel : ""),
                Log = Console.WriteLine,
            };
            var summary = BenchRunner.Run(opts);
            Console.Write(BenchRunner.Format(summary));
            Console.WriteLine($"  wrote {Path.Combine(outDir, "bench.csv")} and bench.json");
            return summary.Failures > 0 ? 3 : 0;
        }
        finally { foreach (var m in loaded) { try { m.Unload(); } catch { } } }
    }

    case "example":
        string kind = args.Length > 1 ? args[1] : "scenario";
        Console.WriteLine(kind switch
        {
            "projectile" => SpecJson.Serialize<EventSpec>(new ProjectileSpec { Name = "bullet" }),
            "laser" => SpecJson.Serialize<EventSpec>(new LaserSpec { Name = "laser" }),
            "blast" => SpecJson.Serialize<EventSpec>(new BlastSpec { Name = "blast" }),
            _ => new Scenario { Name = "example", Scene = "stub-hull", Events = { new ProjectileSpec { Name = "bullet" } } }.ToJson(),
        });
        return 0;

    case "run":
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("run needs a scenario path.");
            return 1;
        }
        string path = args[1];
        string? outDir = null, model = null;
        bool failOnAudit = false;
        CounterOptions? counterOpts = null;
        for (int i = 2; i < args.Length; i++)
        {
            if (args[i] == "--out" && i + 1 < args.Length) outDir = args[++i];
            else if (args[i] is "--model" or "--harness" && i + 1 < args.Length) model = args[++i];
            else if (args[i] == "--fail-on-audit") failOnAudit = true;
            else if (args[i] == "--counters") counterOpts ??= new CounterOptions();
            else if (args[i] == "--counter-scope" && i + 1 < args.Length)
            {
                string sc = args[++i];
                if (sc is not ("process" or "sim-thread")) { Console.Error.WriteLine("--counter-scope is process or sim-thread."); return 1; }
                counterOpts = (counterOpts ?? new CounterOptions()) with { Scope = sc == "process" ? CounterScope.Process : CounterScope.SimThread };
            }
            else { Console.Error.WriteLine($"Unknown argument '{args[i]}'."); return 1; }
        }
        var scenario = Scenario.Load(path);
        string want = model ?? scenario.Harness ?? ModelCatalog.StubName;
        var entry = catalog.Find(want);
        if (entry == null) { Console.Error.WriteLine($"Unknown model '{want}'."); return 1; }
        outDir ??= Path.Combine("runner-output", entry.Name, scenario.Name);
        using (var m = catalog.Load(entry))
        {
            var report = RunnerHost.LoadScene(m.Harness, entry, neutral, scenario.Scene);
            if (report != null) Console.WriteLine("  " + report);
            using var counters = counterOpts.HasValue ? new StepCounterRecorder() : null;
            if (counterOpts is { } co) counters!.Configure(true, co); // opened on this thread, which also steps
            var summary = ScenarioRunner.Run(m.Harness, scenario, outDir, Console.WriteLine, loadScene: false, counters: counters);
            foreach (var e in summary.LaunchErrors)
                Console.WriteLine("  launch error: " + e);
            if (summary.StepFailed) return 3;
            return failOnAudit && !summary.AuditOk ? 2 : 0;
        }
    }

    default:
        Console.Error.WriteLine($"Unknown command '{args[0]}'. Try --help.");
        return 1;
}
