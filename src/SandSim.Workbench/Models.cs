using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using SandSim.Core.Harness;
using SandSim.Core.Harness.Stub;

namespace SandSim.Workbench;

/// <summary>models/&lt;name&gt;/model.json: how to find and create one entrant's adapter.</summary>
public sealed class ModelManifest
{
    public string Name { get; set; } = "";
    public string DisplayName { get; set; } = "";
    /// <summary>ISimHarness.Name the adapter reports (scenario files may use it in "harness").</summary>
    public string? HarnessName { get; set; }
    /// <summary>Plugin assembly name (no .dll).</summary>
    public string Assembly { get; set; } = "";
    /// <summary>Full type name of the entrant's ISimHarness adapter (public, parameterless constructor).</summary>
    public string HarnessType { get; set; } = "";
    /// <summary>Path of the entrant's git checkout, relative to the workbench root (or absolute). When it exists and has
    /// <see cref="Branch"/>, the plugin is built from that branch tip ("live"); otherwise from models/&lt;name&gt;/source ("frozen").</summary>
    public string? SourceRepo { get; set; }
    public string? Branch { get; set; }
    /// <summary>Commit the snapshot under models/&lt;name&gt;/source was exported from.</summary>
    public string? Commit { get; set; }
    /// <summary>Last commit of the entrant's scored run (may be older than Commit when post-run tools work was added).</summary>
    public string? ScoredCommit { get; set; }
    /// <summary>Model scene used as the blank canvas for model-neutral workbench scenes.</summary>
    public string? CanvasScene { get; set; }
    /// <summary>Ids of scenes inside the entrant's code that were authored by the workbench (listed under Workbench scenes).</summary>
    public List<string> WorkbenchScenes { get; set; } = new();
    /// <summary>SimConfig properties this model accepts through SANDSIM_CFG that the workbench offers (see <see cref="Workbench.SimOptions"/>).
    /// Empty: the workbench keeps its options away from the model.</summary>
    public List<string> SimOptions { get; set; } = new();
    public string? Notes { get; set; }

    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static ModelManifest Load(string path) =>
        JsonSerializer.Deserialize<ModelManifest>(File.ReadAllText(path), Json) ?? throw new InvalidDataException(path);
}

/// <summary>build.json, written next to the plugin dll by the plugin build: which source it was actually built from.</summary>
public sealed class ModelBuildInfo
{
    /// <summary>"live" (entrant repo branch tip, exported with git archive) or "frozen" (models/&lt;name&gt;/source).</summary>
    public string Mode { get; set; } = "";
    public string? Commit { get; set; }
    public string? Branch { get; set; }
    public string? Repo { get; set; }
    /// <summary>Why a frozen build was used even though a sourceRepo was set, or empty.</summary>
    public string? FallbackReason { get; set; }
    public bool IsLive => string.Equals(Mode, "live", StringComparison.OrdinalIgnoreCase);

    public static ModelBuildInfo? TryLoad(string? pluginPath)
    {
        if (pluginPath == null) return null;
        string p = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(pluginPath))!, "build.json");
        try { return File.Exists(p) ? JsonSerializer.Deserialize<ModelBuildInfo>(File.ReadAllText(p), ModelManifest.Json) : null; }
        catch { return null; }
    }
}

/// <summary>One model the workbench can load: the built-in stub, or an entrant plugin.</summary>
public sealed class ModelEntry
{
    internal ModelEntry(string name, string displayName, ModelManifest? manifest, string? pluginPath, string? problem, Func<ISimHarness>? factory = null)
    {
        Factory = factory;
        Name = name;
        DisplayName = displayName;
        Manifest = manifest;
        PluginPath = pluginPath;
        Problem = problem;
        Build = ModelBuildInfo.TryLoad(pluginPath);
    }

    /// <summary>What the built plugin was compiled from (live repo tip or frozen snapshot), or null if unknown.</summary>
    public ModelBuildInfo? Build { get; }

    public string Name { get; }
    public string DisplayName { get; }
    public ModelManifest? Manifest { get; }
    /// <summary>Built plugin dll, or null for the built-in stub.</summary>
    public string? PluginPath { get; }
    /// <summary>Why the plugin can't be loaded (e.g. not built yet), or null.</summary>
    public string? Problem { get; }
    /// <summary>In-process factory (built-in stub, tests, embedding), or null for plugins.</summary>
    internal Func<ISimHarness>? Factory { get; }
    public bool IsBuiltIn => Manifest == null;
    /// <summary>Workbench sim options (SANDSIM_CFG names) this model has; empty for most models.</summary>
    public IReadOnlyList<string> SimOptionNames => Manifest?.SimOptions ?? (IReadOnlyList<string>)Array.Empty<string>();
    public bool HasSimOptions => SimOptionNames.Count > 0;
    public IReadOnlyList<string> WorkbenchSceneIds => Manifest?.WorkbenchScenes ?? (IReadOnlyList<string>)Array.Empty<string>();
    public string? CanvasScene => Manifest?.CanvasScene ?? (IsBuiltIn ? "stub-hull" : null);
    /// <summary>The commit the plugin was built from (live tip or snapshot); the recorded snapshot commit if there is no build info.</summary>
    public string? ShortCommit => (Build?.Commit is { Length: >= 7 } b ? b : Manifest?.Commit) is { Length: >= 7 } c ? c[..7] : null;
    /// <summary>"live" or "frozen" when known.</summary>
    public string? SourceMode => Build?.Mode is { Length: > 0 } m ? m : null;
    /// <summary>E.g. "live @ ea78a40" or "frozen @ aba0a6a"; null for the stub.</summary>
    public string? SourceLabel => ShortCommit == null ? null : (SourceMode != null ? SourceMode + " @ " : "") + ShortCommit;

    public bool Matches(string name) =>
        string.Equals(Name, name, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(DisplayName, name, StringComparison.OrdinalIgnoreCase) ||
        (Manifest?.HarnessName != null && string.Equals(Manifest.HarnessName, name, StringComparison.OrdinalIgnoreCase));

    public override string ToString() => DisplayName;
}

/// <summary>
/// Collectible load context for one entrant. Every entrant ships assemblies and
/// namespaces with the same names (SandSim.Core...), so each gets its own context.
/// Only the shared contract (SandSim.Harness) is resolved from the host, so the
/// host and the plugin agree on ISimHarness and its data types.
/// </summary>
public sealed class ModelLoadContext : AssemblyLoadContext
{
    public static readonly IReadOnlySet<string> SharedAssemblies = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        typeof(ISimHarness).Assembly.GetName().Name!,
    };

    private readonly AssemblyDependencyResolver _resolver;

    public ModelLoadContext(string pluginPath, string name)
        : base("model:" + name, isCollectible: true)
    {
        _resolver = new AssemblyDependencyResolver(pluginPath);
    }

    protected override Assembly? Load(AssemblyName name)
    {
        if (name.Name != null && SharedAssemblies.Contains(name.Name))
            return null; // default context: the host's copy
        string? path = _resolver.ResolveAssemblyToPath(name);
        return path != null ? LoadFromAssemblyPath(path) : null;
    }

    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
    {
        string? path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
        return path != null ? LoadUnmanagedDllFromPath(path) : IntPtr.Zero;
    }
}

/// <summary>A created harness plus the context it lives in. Dispose to release and unload.</summary>
public sealed class LoadedModel : IDisposable
{
    private ModelLoadContext? _context;
    private readonly object? _previousBaseDir;
    private readonly string? _previousCfg;
    private bool _disposed;

    internal LoadedModel(ModelEntry entry, ISimHarness harness, ModelLoadContext? context, object? previousBaseDir,
        SimOptionsApplied? options = null, string? previousCfg = null)
    {
        Entry = entry;
        Harness = harness;
        _context = context;
        _previousBaseDir = previousBaseDir;
        Options = options ?? SimOptionsApplied.None;
        _previousCfg = previousCfg;
    }

    public ModelEntry Entry { get; }
    /// <summary>SANDSIM_CFG as set for this model while it is loaded (the previous value comes back on unload).</summary>
    public SimOptionsApplied Options { get; }
    public ISimHarness Harness { get; private set; }
    public AssemblyLoadContext? Context => _context;

    /// <summary>
    /// Dispose the harness and start unloading its context. Returns a weak
    /// reference to the context (null for the built-in stub) so tests can
    /// check it was collected. Unloading is best-effort: anything still
    /// holding a model object keeps the context alive.
    /// </summary>
    public WeakReference? Unload()
    {
        if (_disposed) return null;
        _disposed = true;
        try { Harness.Dispose(); }
        finally
        {
            Harness = null!;
            if (_context != null)
            {
                AppContext.SetData(ModelCatalog.BaseDirectoryKey, _previousBaseDir);
                Environment.SetEnvironmentVariable(SimOptions.EnvVar, _previousCfg);
            }
        }
        if (_context == null) return null;
        var weak = new WeakReference(_context);
        _context.Unload();
        _context = null;
        return weak;
    }

    public void Dispose() => Unload();
}

/// <summary>
/// The models the workbench knows: the built-in stub plus every
/// models/&lt;name&gt;/model.json with a built plugin.
/// </summary>
public sealed class ModelCatalog
{
    internal const string BaseDirectoryKey = "APP_CONTEXT_BASE_DIRECTORY";
    public const string StubName = "stub";

    private ModelCatalog(string? modelsDir, List<ModelEntry> entries)
    {
        ModelsDirectory = modelsDir;
        Entries = entries;
    }

    public string? ModelsDirectory { get; }
    public IReadOnlyList<ModelEntry> Entries { get; }

    public ModelEntry? Find(string? name) =>
        string.IsNullOrWhiteSpace(name) ? null : Entries.FirstOrDefault(e => e.Matches(name!));

    /// <summary>
    /// Scan for models. <paramref name="modelsDir"/> defaults to $SANDSIM_MODELS_DIR,
    /// else the first models/ folder holding a model.json found walking up from the app.
    /// </summary>
    public static ModelCatalog Discover(string? modelsDir = null, string? configuration = null)
    {
        modelsDir ??= Environment.GetEnvironmentVariable("SANDSIM_MODELS_DIR");
        modelsDir ??= FindModelsDirectory(WorkbenchPaths.HostBaseDirectory);
        configuration ??= WorkbenchPaths.BuildConfiguration;

        var entries = new List<ModelEntry> { new(StubName, "Stub (no physics)", null, null, null, () => new StubHarness()) };
        if (modelsDir != null && Directory.Exists(modelsDir))
        {
            foreach (string dir in Directory.GetDirectories(modelsDir).OrderBy(d => d, StringComparer.Ordinal))
            {
                string manifestPath = Path.Combine(dir, "model.json");
                if (!File.Exists(manifestPath)) continue;
                ModelManifest m;
                try { m = ModelManifest.Load(manifestPath); }
                catch (Exception e)
                {
                    entries.Add(new ModelEntry(Path.GetFileName(dir), Path.GetFileName(dir), null, null, $"bad model.json: {e.Message}"));
                    continue;
                }
                if (string.IsNullOrEmpty(m.Name)) m.Name = Path.GetFileName(dir);
                if (string.IsNullOrEmpty(m.DisplayName)) m.DisplayName = m.Name;
                string? plugin = FindPlugin(dir, m.Assembly, configuration);
                string? problem = plugin == null ? $"plugin {m.Assembly}.dll not built (dotnet build models/{m.Name}/plugin)" : null;
                entries.Add(new ModelEntry(m.Name, m.DisplayName, m, plugin, problem));
            }
        }
        return new ModelCatalog(modelsDir, entries);
    }

    /// <summary>A catalogue of in-process harness factories (tests, embedding). No plugins, no stub unless listed.</summary>
    public static ModelCatalog InProcess(params (string Name, Func<ISimHarness> Create)[] models) =>
        new(null, models.Select(m => new ModelEntry(m.Name, m.Name, null, null, null, m.Create)).ToList());

    private static string? FindModelsDirectory(string start)
    {
        for (var d = new DirectoryInfo(start); d != null; d = d.Parent)
        {
            string candidate = Path.Combine(d.FullName, "models");
            if (Directory.Exists(candidate) && Directory.EnumerateFiles(candidate, "model.json", SearchOption.AllDirectories).Any())
                return candidate;
        }
        return null;
    }

    private static string? FindPlugin(string modelDir, string assembly, string configuration)
    {
        string bin = Path.Combine(modelDir, "plugin", "bin");
        foreach (string cfg in new[] { configuration, "Release", "Debug" }.Distinct())
        {
            string p = Path.Combine(bin, cfg, "net10.0", assembly + ".dll");
            if (File.Exists(p)) return p;
        }
        return null;
    }

    /// <summary>
    /// Create the model's harness. Plugins load into a fresh collectible context.
    /// While a plugin is loaded, AppContext.BaseDirectory points at its folder so
    /// the entrant finds its own data/ (materials, scenes) the way it does in its
    /// own repo. Only one plugin should be live at a time for that reason.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public LoadedModel Load(ModelEntry entry)
    {
        if (entry.Factory != null)
            return new LoadedModel(entry, entry.Factory(), null, null);
        if (entry.PluginPath == null)
            throw new InvalidOperationException(entry.Problem ?? $"{entry.Name}: no plugin");

        var m = entry.Manifest!;
        object? previous = AppContext.GetData(BaseDirectoryKey);
        string pluginDir = Path.GetDirectoryName(Path.GetFullPath(entry.PluginPath))! + Path.DirectorySeparatorChar;
        var context = new ModelLoadContext(entry.PluginPath, entry.Name);
        AppContext.SetData(BaseDirectoryKey, pluginDir);
        // SANDSIM_CFG is read by the model's Simulation constructor (every scene load), so it stays set for this model
        // until unload. Only options the model lists go in: an unknown name makes the model throw "no config <name>".
        string? previousCfg = Environment.GetEnvironmentVariable(SimOptions.EnvVar);
        var options = SimOptions.Compose(entry.SimOptionNames, previousCfg);
        Environment.SetEnvironmentVariable(SimOptions.EnvVar, options.Cfg);
        try
        {
            Assembly asm = context.LoadFromAssemblyPath(Path.GetFullPath(entry.PluginPath));
            Type type = asm.GetType(m.HarnessType, throwOnError: false)
                ?? throw new TypeLoadException($"{entry.Name}: type '{m.HarnessType}' not found in {m.Assembly}");
            if (!typeof(ISimHarness).IsAssignableFrom(type))
                throw new InvalidCastException($"{entry.Name}: {m.HarnessType} does not implement the shared ISimHarness (does the plugin carry its own SandSim.Harness copy?)");
            var harness = (ISimHarness)Activator.CreateInstance(type)!;
            return new LoadedModel(entry, harness, context, previous, options, previousCfg);
        }
        catch (TargetInvocationException tie) when (tie.InnerException != null)
        {
            AppContext.SetData(BaseDirectoryKey, previous);
            Environment.SetEnvironmentVariable(SimOptions.EnvVar, previousCfg);
            context.Unload();
            throw new InvalidOperationException($"{entry.DisplayName}: adapter constructor failed: {tie.InnerException.Message}", tie.InnerException);
        }
        catch
        {
            AppContext.SetData(BaseDirectoryKey, previous);
            Environment.SetEnvironmentVariable(SimOptions.EnvVar, previousCfg);
            context.Unload();
            throw;
        }
    }
}

public static class WorkbenchPaths
{
    /// <summary>The host's own app folder, captured before any plugin changes AppContext.BaseDirectory.</summary>
    public static readonly string HostBaseDirectory = AppContext.BaseDirectory;

    public static string BuildConfiguration =>
#if DEBUG
        "Debug";
#else
        "Release";
#endif

    /// <summary>Workbench repo root (folder with SandSim.Workbench.sln), or null.</summary>
    public static string? FindRepoRoot(string? start = null)
    {
        for (var d = new DirectoryInfo(start ?? HostBaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "SandSim.Workbench.sln"))) return d.FullName;
        return null;
    }
}
