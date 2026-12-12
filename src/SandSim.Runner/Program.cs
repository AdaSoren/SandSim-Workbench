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
//   SandSim.Runner hold --model NAME --scene S [--seconds T] [--region NAME=x0,y0,x1,y1]... [--png DIR]   scene at rest: gas kept, solids moved, step time, memory
//   SandSim.Runner example <kind>       print an example spec (projectile | laser | blast) or scenario

if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
{
    Console.WriteLine("Usage:\n  SandSim.Runner run <scenario.json> [--out DIR] [--model NAME] [--fail-on-audit] [--counters [--counter-scope process|sim-thread]]\n  SandSim.Runner bench <scenario.json> [--scene S] [--model NAME] [--runs N] [--warmup N] [--seed N] [--threads N|off] [--parallel N] [--battle N] [--out DIR]\n  SandSim.Runner list\n  SandSim.Runner views [--model NAME] [--scene S] [--steps N] [--dt S] [--out DIR]   PNGs of the material, pressure, Game and Phase views\n  SandSim.Runner smoke [--model NAME] [--steps N]\n  SandSim.Runner hold --model NAME --scene S [--seconds T] [--dt S] [--every S] [--wall-cap S] [--region NAME=x0,y0,x1,y1]... [--metric KEY]... [--png DIR [--crop x0,y0,x1,y1] [--crop-scale N]]   scene at rest: gas kept per region (metres), solid cells moved, step time, memory\n  SandSim.Runner anim --model NAME (--scene S | --scenario FILE) [--spec anim.json] [--out DIR] [--name N] [--width W --height H --fps 30|60] [--target S] [--max-sim S] [--wall-cap S] [--fine S --fine-span S | --no-adaptive] [--budget N] [--mem-mb MB] [--after S] [--overlay K] [--gif] [--stills 0.2,0.5] [--preset auto|mover|constant] [--ref-speed M/S] [--still M/S] [--ramp VIDEO_S] [--mover-source auto|speed|bodies|displacement] [--mover-mapping log|inverse] [--interp blend|hold|nearest] [--ab mapping|interp] [--stills-sim S,S] [--crop full|event|ship|zoom|x,y,w,h|view:x,y,w,h] [--zoom-closeness K]\n  SandSim.Runner pack make --model NAME --scene S --launch spec.json [--scenario FILE] [--out file.sandpack] [--anim anim.json] [--attach video.mp4] [--max-sim S] [--wall-cap S] [--frame-step S] [--fine S --fine-span S] [--after S] [--budget N] [--mem-mb MB] [--note TEXT] [--png DIR] [--overlays K,K] [--scale N] [--approach-cells N] [--impact-span S (0 = off)] [--impact-ease F]\n  SandSim.Runner pack info <file.sandpack> [--journal]\n  SandSim.Runner pack anim <file.sandpack> [--spec anim.json] [--out DIR] [--name N] [--crop full|event|ship|zoom|x,y,w,h|view:x,y,w,h] [--zoom-closeness K] [--interp blend|hold|nearest] [--preset auto|mover|constant] [--width W --height H --fps F] [--stills F,F] [--stills-sim S,S]   render a package's recording as an animation (its stored spec unless --spec)\n  SandSim.Runner pack replay <file.sandpack> [--model NAME] [--out replayed.sandpack] [--png DIR] [--overlays K,K] [--scale N] [--mem-mb MB]   replay the session journal (steps, brush strokes, launches) and compare the end state with the package\n  SandSim.Runner pack export <file.sandpack> [--out DIR] [--overlays material,temperature,damage,speed] [--frames all|harness|ends|0,5,-1|3..9] [--scale N]\n  SandSim.Runner pack diff <a.sandpack> <b.sandpack>\n  SandSim.Runner pack sheet --pkg LABEL=a.sandpack [--pkg LABEL=b.sandpack] --times-us 64,72,120 [--overlay material] [--crop x0,y0,x1,y1] [--cell PX] --out sheet.png\n  SandSim.Runner example projectile|laser|blast|scenario\n\n--harness is accepted as an alias of --model. Models: stub plus models/*/model.json.\nAny command also takes " + SimOptions.ArgsHelp + ".");
    return 0;
}

// Gas options (any command): --gas-pool on|off, --gas-gather on|off, --gas-pin LIST|off. Applied through SANDSIM_CFG only
// while a model that lists them in model.json "simOptions" is loaded; other models never see them (SimOptions).
try { args = SimOptions.TakeArgs(args); }
catch (ArgumentException e) { Console.Error.WriteLine(e.Message); return 1; }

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
                CompositeViews.Render(OverlayKind.Game, g.Width, g.Height, mat, pr, de, cur, ReadOnlySpan<CellPhase>.Empty, sim.Materials, rgba, GasColourMode.Brightness);
                Save("game-brightness", rgba);
                CompositeViews.Render(OverlayKind.Game, g.Width, g.Height, mat, pr, de, cur, ReadOnlySpan<CellPhase>.Empty, sim.Materials, rgba, GasColourMode.Alpha);
                Save("game-alpha", rgba);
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
            if (entry.HasSimOptions)
                Console.WriteLine($"  gas options: {string.Join(", ", entry.SimOptionNames)}");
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

    case "hold":
    {
        // Scene at rest, no events: gas kept per region, solid cells moved, step wall time and memory (planet-city variants).
        double D(string s) => double.Parse(s, System.Globalization.CultureInfo.InvariantCulture);
        var o = new Hold.Options();
        o.Model = Opt("--model", "--harness") ?? o.Model;
        o.Scene = Opt("--scene") ?? o.Scene;
        if (Opt("--seconds") is string se) o.Seconds = D(se);
        if (Opt("--dt") is string dts) o.Dt = D(dts);
        if (Opt("--every") is string ev) o.ReportEveryS = D(ev);
        if (Opt("--wall-cap") is string wc) o.WallCapS = D(wc);
        o.PngDir = Opt("--png");
        if (Opt("--crop") is string cr) o.Crop = Hold.ParseRegion(cr);
        if (Opt("--crop-scale") is string cs) o.CropScale = int.Parse(cs);
        for (int i = 1; i < args.Length - 1; i++)
            if (args[i] == "--region") o.Regions.Add(Hold.ParseRegion(args[i + 1]));
            else if (args[i] == "--metric") o.Metrics.Add(args[i + 1]);
        try { Hold.Run(catalog, neutral, o, Console.WriteLine); }
        catch (Exception e) { Console.Error.WriteLine($"hold failed: {e.GetType().Name}: {e.Message}"); return 4; }
        return 0;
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

    case "anim":
    {
        // Record an event headless and render it as an animation (PNG sequence + MP4 [+ GIF] + stills).
        var o = new AnimCommand.Options();
        double D(string s) => double.Parse(s, System.Globalization.CultureInfo.InvariantCulture);
        o.Model = Opt("--model", "--harness") ?? o.Model;
        o.Scene = Opt("--scene");
        o.Scenario = Opt("--scenario");
        o.SpecPath = Opt("--spec");
        o.Out = Opt("--out") ?? o.Out;
        o.Name = Opt("--name") ?? o.Name;
        if (Opt("--width") is string w) o.Width = int.Parse(w);
        if (Opt("--height") is string h) o.Height = int.Parse(h);
        if (Opt("--fps") is string f) o.Fps = int.Parse(f);
        if (Opt("--target") is string tg) o.TargetS = D(tg);
        if (Opt("--max-sim") is string ms) o.MaxSimS = D(ms);
        if (Opt("--wall-cap") is string wc) o.WallCapS = D(wc);
        if (Opt("--frame-step") is string fs) o.FrameStepS = D(fs);
        if (Opt("--budget") is string bu) o.FrameBudget = int.Parse(bu);
        if (Opt("--mem-mb") is string mm) o.MemoryMb = int.Parse(mm);
        if (Opt("--after") is string af) o.AfterS = D(af);
        if (Opt("--fine") is string fi) o.FineStepS = D(fi);
        if (Opt("--fine-span") is string fsp) o.FineSpanS = D(fsp);
        if (Array.IndexOf(args, "--no-adaptive") > 0) { o.FineStepS = null; o.FineSpanS = null; }
        if (Opt("--speed") is string sp) o.Speed = D(sp);
        if (Opt("--tx") is string tx) o.TargetX = D(tx);
        if (Opt("--ty") is string ty) o.TargetY = D(ty);
        if (Opt("--dir") is string dr) o.DirDeg = D(dr);
        if (Opt("--overlay") is string ov) o.Overlay = Enum.Parse<OverlayKind>(ov, ignoreCase: true);
        if (Opt("--gas") is string gas) o.Gas = Enum.Parse<GasColourMode>(gas, ignoreCase: true);
        if (Opt("--stills") is string st) o.Stills = st.Split(',').Select(D).ToArray();
        o.Gif = Array.IndexOf(args, "--gif") > 0;
        if (Opt("--preset") is string pr) o.Preset = pr;
        if (Opt("--ref-speed") is string rsp) o.RefSpeedMs = D(rsp);
        if (Opt("--still") is string sti) o.StillSpeedMs = D(sti);
        if (Opt("--ramp") is string rmp) o.RampVideoS = D(rmp);
        if (Opt("--mover-source") is string msrc) o.MoverSource = msrc;
        if (Opt("--mover-mapping") is string mmap) o.MoverMapping = mmap;
        if (Opt("--interp") is string itp) o.Interp = itp;
        if (Opt("--ab") is string ab) o.Ab = ab;
        if (Opt("--stills-sim") is string ss) o.StillsSim = ss.Split(',').Select(D).ToArray();
        o.Crop = Opt("--crop");
        if (Opt("--zoom-closeness") is string zc) o.ZoomCloseness = D(zc);
        return AnimCommand.Run(catalog, neutral, o, Console.Out);
    }

    case "pack":
    {
        // Packages (.sandpack): make one headless, list one, or export its frames as PNGs.
        double D(string s) => double.Parse(s, System.Globalization.CultureInfo.InvariantCulture);
        string sub = args.Length > 1 ? args[1] : "";
        OverlayKind[] Overlays(string? s) => s == null ? PackCommand.DefaultOverlays
            : s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(k => Enum.Parse<OverlayKind>(k, ignoreCase: true)).ToArray();
        switch (sub)
        {
            case "make":
            {
                var o = new PackCommand.MakeOptions();
                o.Model = Opt("--model", "--harness") ?? o.Model;
                o.Scene = Opt("--scene");
                o.Scenario = Opt("--scenario");
                o.LaunchPath = Opt("--launch");
                o.Out = Opt("--out") ?? o.Out;
                o.AnimPath = Opt("--anim");
                for (int i = 1; i < args.Length - 1; i++) if (args[i] == "--attach") o.Attach.Add(args[i + 1]);
                if (Opt("--max-sim") is string ms) o.MaxSimS = D(ms);
                if (Opt("--wall-cap") is string wc) o.WallCapS = D(wc);
                if (Opt("--frame-step") is string fs) o.FrameStepS = D(fs);
                if (Opt("--fine") is string fi) o.FineStepS = D(fi);
                if (Opt("--fine-span") is string fsp) o.FineSpanS = D(fsp);
                if (Opt("--after") is string af) o.AfterS = D(af);
                if (Opt("--budget") is string bu) o.FrameBudget = int.Parse(bu);
                if (Opt("--mem-mb") is string mm) o.MemoryMb = int.Parse(mm);
                o.Note = Opt("--note");
                o.PngDir = Opt("--png");
                o.Overlays = Overlays(Opt("--overlays"));
                if (Opt("--scale") is string sc) o.Scale = int.Parse(sc);
                if (Opt("--impact-span") is string isp) o.ImpactSpanS = D(isp);
                if (Opt("--impact-ease") is string iea) o.ImpactEase = D(iea);
                if (Opt("--approach-cells") is string apc) o.ApproachCells = D(apc);
                return PackCommand.Make(catalog, neutral, o, Console.Out);
            }
            case "anim":
            {
                // pack anim <file> [--spec anim.json] [--out DIR] [--name N] [--crop ...] [--interp ...] [--preset ...] [--width W --height H --fps F] [--stills F,F] [--stills-sim S,S]
                if (args.Length < 3) { Console.Error.WriteLine("pack anim <file.sandpack> [--spec anim.json] [--out DIR] [--name N] [--crop full|event|ship|zoom|x,y,w,h|view:x,y,w,h] [--zoom-closeness K] [--interp blend|hold|nearest] [--preset auto|mover|constant] [--width W --height H --fps F] [--stills 0.2,0.5] [--stills-sim S,S]"); return 1; }
                var ao = new AnimCommand.Options { SpecPath = Opt("--spec"), Crop = Opt("--crop"), Interp = Opt("--interp"), Preset = Opt("--preset") };
                ao.Out = Opt("--out") ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(args[2]))!, Path.GetFileNameWithoutExtension(args[2]) + "-anim");
                ao.Name = Opt("--name") ?? "";
                int? aw = int.TryParse(Opt("--width"), out int awv) ? awv : null, ah = int.TryParse(Opt("--height"), out int ahv) ? ahv : null, af = int.TryParse(Opt("--fps"), out int afv) ? afv : null;
                if (Opt("--stills") is string ast) ao.Stills = ast.Split(',').Select(D).ToArray();
                if (Opt("--stills-sim") is string ass) ao.StillsSim = ass.Split(',').Select(D).ToArray();
                if (Opt("--zoom-closeness") is string azc) ao.ZoomCloseness = D(azc);
                return PackCommand.Anim(catalog, args[2], ao, aw, ah, af, Console.Out);
            }
            case "info":
                if (args.Length < 3) { Console.Error.WriteLine("pack info <file.sandpack> [--journal]"); return 1; }
                return PackCommand.Info(args[2], Console.Out, listJournal: args.Contains("--journal"));
            case "replay":
            {
                // pack replay <file> [--model NAME] [--out replayed.sandpack] [--png DIR] [--overlays K,K] [--scale N]
                if (args.Length < 3) { Console.Error.WriteLine("pack replay <file.sandpack> [--model NAME] [--out replayed.sandpack] [--png DIR] [--overlays material,temperature] [--scale N] [--mem-mb MB]"); return 1; }
                return PackCommand.Replay(catalog, neutral, args[2], Opt("--model", "--harness"), Opt("--out"), Opt("--png"), Overlays(Opt("--overlays")),
                    int.TryParse(Opt("--scale"), out int rsc) ? rsc : 1, Console.Out, int.TryParse(Opt("--mem-mb"), out int rmm) ? rmm : 0);
            }
            case "export":
            {
                if (args.Length < 3) { Console.Error.WriteLine("pack export <file.sandpack> --out DIR [--overlays material,temperature,game,phase,...] [--gas heat|brightness|alpha[,...]] [--frames all|harness|ends|0,5,-1|3..9] [--scale N]"); return 1; }
                var pkg = SandSim.Workbench.Packages.SimPackage.Load(args[2]);
                string outDir = Opt("--out") ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(args[2]))!, Path.GetFileNameWithoutExtension(args[2]) + "-frames");
                int scale = int.TryParse(Opt("--scale"), out int scv) ? scv : 2;
                var which = PackCommand.ParseFrames(Opt("--frames"), pkg.Frames);
                var pkPhases = PackCommand.PhasesFor(pkg, catalog);
                var gasModes = PackCommand.ParseGasModes(Opt("--gas"));
                if (gasModes.Count == 0) gasModes.Add(GasColourMode.Heat);
                var exportOverlays = Overlays(Opt("--overlays"));
                // Game is exported once per gas mode (game/, game-brightness/, game-alpha/); everything else once.
                PackCommand.ExportFrames(pkg.Frames, pkg.Materials, outDir, exportOverlays, which, scale, Console.Out, pkPhases, gasModes[0]);
                var gameOnly = exportOverlays.Where(k => k == OverlayKind.Game).ToList();
                foreach (var gm in gasModes.Skip(1))
                    if (gameOnly.Count > 0) PackCommand.ExportFrames(pkg.Frames, pkg.Materials, outDir, gameOnly, which, scale, Console.Out, pkPhases, gm);
                foreach (var name in pkg.Manifest.Attachments)
                    if (SandSim.Workbench.Packages.SimPackage.ExtractAttachment(args[2], name, Path.Combine(outDir, Path.GetFileName(name))))
                        Console.WriteLine($"extracted {name}");
                if (pkg.Animation != null) File.WriteAllText(Path.Combine(outDir, "animation.json"), pkg.Animation.ToJson());
                return 0;
            }
            case "sheet":
            {
                // pack sheet --pkg "label=file.sandpack" [--pkg ...] --times-us 64,72,... [--overlay material] [--crop x0,y0,x1,y1] [--cell 220] --out sheet.png
                var pk = new List<(string, string)>();
                for (int i = 2; i < args.Length - 1; i++)
                    if (args[i] == "--pkg") { var v = args[i + 1]; int eq = v.IndexOf('='); pk.Add(eq > 0 ? (v[..eq], v[(eq + 1)..]) : (Path.GetFileNameWithoutExtension(v), v)); }
                var times = (Opt("--times-us") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(t => D(t) * 1e-6).ToArray();
                var ov = Enum.Parse<OverlayKind>(Opt("--overlay") ?? "material", ignoreCase: true);
                (double, double, double, double)? crop = null;
                if (Opt("--crop") is string cr) { var c = cr.Split(',').Select(D).ToArray(); crop = (c[0], c[1], c[2], c[3]); }
                int cell = int.TryParse(Opt("--cell"), out int cv) ? cv : 220;
                // --gas heat,brightness,alpha: Game view gas colouring; several modes = one row per package per mode.
                return PackCommand.Sheet(pk, times, ov, crop, cell, Opt("--out") ?? "sheet.png", Console.Out, PackCommand.ParseGasModes(Opt("--gas")), catalog);
            }
            case "same":
            {
                // pack same <file> <i> <j>: compare two frames of one package, overlay by overlay (cells that differ, max |difference|).
                if (args.Length < 5) { Console.Error.WriteLine("pack same <file.sandpack> <frame i> <frame j>"); return 1; }
                var p = SandSim.Workbench.Packages.SimPackage.Load(args[2]);
                int fi = int.Parse(args[3]), fj = int.Parse(args[4]);
                var (a, b) = (p.Frames[fi], p.Frames[fj]);
                Console.WriteLine($"frame {fi}: t {a.SimTime:R} {a.KindLabel}; frame {fj}: t {b.SimTime:R} {b.KindLabel}");
                foreach (var k in a.Snapshot.Overlays.Keys.OrderBy(k => (int)k))
                {
                    if (!b.Snapshot.Overlays.TryGetValue(k, out var y)) { Console.WriteLine($"  {k}: only in frame {fi}"); continue; }
                    var x = a.Snapshot.Overlays[k];
                    int diff = 0; double max = 0;
                    for (int c = 0; c < Math.Min(x.Length, y.Length); c++)
                    {
                        if (BitConverter.SingleToInt32Bits(x[c]) == BitConverter.SingleToInt32Bits(y[c])) continue;
                        diff++;
                        double d = Math.Abs((double)x[c] - y[c]);
                        if (double.IsFinite(d)) max = Math.Max(max, d);
                    }
                    Console.WriteLine($"  {k}: {(diff == 0 ? "identical" : $"{diff} cells differ, max |diff| {max:G4}")}");
                }
                return 0;
            }
            case "diff":
            {
                if (args.Length < 4) { Console.Error.WriteLine("pack diff <a.sandpack> <b.sandpack>"); return 1; }
                var a = SandSim.Workbench.Packages.SimPackage.Load(args[2]);
                var b = SandSim.Workbench.Packages.SimPackage.Load(args[3]);
                var d = SandSim.Workbench.Packages.SimPackage.Compare(a.Frames, b.Frames, 40);
                Console.WriteLine(d.Count == 0 ? $"identical: {a.Frames.Count} frames, every overlay bit for bit" : $"{d.Count}{(d.Count == 40 ? "+" : "")} differences:");
                foreach (var line in d) Console.WriteLine("  " + line);
                return d.Count == 0 ? 0 : 5;
            }
            default:
                Console.Error.WriteLine("pack make|info|replay|export|diff (see --help)");
                return 1;
        }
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
            if (entry.HasSimOptions || m.Options.Dropped.Count > 0)
                Console.WriteLine($"  gas options: {m.Options.ActiveLabel}" + (m.Options.Dropped.Count > 0 ? $" (left out, {entry.Name} lacks them: {string.Join("; ", m.Options.Dropped)})" : ""));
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
