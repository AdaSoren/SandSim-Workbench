using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using SandSim.Core.Harness;
using SandSim.Workbench;
using Xunit;

namespace SandSim.Workbench.Tests;

[Collection("models")]
public class PluginLoadingTests
{
    [Fact]
    public void Catalog_lists_stub_and_both_entrants_with_recorded_commits()
    {
        var cat = Paths.Catalog;
        Assert.Equal(ModelCatalog.StubName, cat.Entries[0].Name);
        foreach (string name in new[] { "grok-build", "claude-code" })
        {
            var e = cat.Find(name);
            Assert.NotNull(e);
            Assert.Null(e!.Problem);
            Assert.True(File.Exists(e.PluginPath));
            Assert.Matches("^[0-9a-f]{40}$", e.Manifest!.Commit!);
            Assert.True(Directory.Exists(Path.Combine(Paths.Models, name, "source", "src", "SandSim.Core")));
            // The shared contract is never copied next to a plugin, so the host's copy is the only one.
            Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(e.PluginPath)!, "SandSim.Harness.dll")));
        }
        Assert.Same(cat.Find("grok-build"), cat.Find("Grok Build"));
        Assert.Same(cat.Find("claude-code"), cat.Find("sandsim")); // harness name alias used by scenario files
    }

    [Theory]
    [InlineData("grok-build", "grok-build")]
    [InlineData("claude-code", "sandsim")]
    [InlineData("claude-code-v2-float-trial", "sandsim-v2")]
    [InlineData("claude-v2-gas-leftovers", "sandsim-v2")]
    public void Entrant_loads_in_its_own_collectible_context_and_steps(string model, string harnessName)
    {
        var cat = Paths.Catalog;
        using var m = cat.Load(cat.Find(model)!);
        var sim = m.Harness;
        Assert.Equal(harnessName, sim.Name);
        var ctx = AssemblyLoadContext.GetLoadContext(sim.GetType().Assembly);
        Assert.NotNull(ctx);
        Assert.NotSame(AssemblyLoadContext.Default, ctx);
        Assert.True(ctx!.IsCollectible);
        Assert.Same(m.Context, ctx);
        // ISimHarness comes from the default context; the plugin context never loads its own copy.
        Assert.Same(AssemblyLoadContext.Default, AssemblyLoadContext.GetLoadContext(typeof(ISimHarness).Assembly));
        Assert.DoesNotContain(ctx.Assemblies, a => a.GetName().Name == "SandSim.Harness");

        Assert.NotEmpty(sim.Scenes);
        Assert.True(sim.Grid.CellCount > 0);
        double t0 = sim.SimTime, dt = sim.SuggestedDt > 0 ? sim.SuggestedDt : 1e-3;
        for (int i = 0; i < 2; i++) Assert.Equal(StepStatus.Ok, sim.Step(dt).Status);
        Assert.True(sim.SimTime > t0);
        Assert.True(double.IsFinite(sim.ReadAudit().EnergyJ));
    }

    [Fact]
    public void Both_entrants_load_side_by_side_without_type_clashes()
    {
        var cat = Paths.Catalog;
        var grok = cat.Load(cat.Find("grok-build")!);
        var claude = cat.Load(cat.Find("claude-code")!);
        try
        {
            Assert.NotSame(grok.Context, claude.Context);
            // Both ship a SandSim.Core namespace; each context only sees its own.
            Assert.Contains(grok.Context!.Assemblies, a => a.GetType("SandSim.Core.Harness.GrokBuild.GrokBuildHarness") != null);
            Assert.DoesNotContain(claude.Context!.Assemblies, a => a.GetType("SandSim.Core.Harness.GrokBuild.GrokBuildHarness") != null);
            Assert.Equal(StepStatus.Ok, grok.Harness.Step(grok.Harness.SuggestedDt).Status);
            Assert.Equal(StepStatus.Ok, claude.Harness.Step(claude.Harness.SuggestedDt).Status);
        }
        finally
        {
            claude.Dispose(); // reverse order: each restores the base directory it found
            grok.Dispose();
        }
    }

    [Fact]
    public void Unloading_a_model_releases_its_context()
    {
        var weak = LoadStepUnload("grok-build");
        for (int i = 0; i < 20 && weak.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.False(weak.IsAlive, "plugin context still alive after unload");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference LoadStepUnload(string name)
    {
        var cat = Paths.Catalog;
        var m = cat.Load(cat.Find(name)!);
        m.Harness.Step(m.Harness.SuggestedDt);
        return m.Unload()!;
    }

    [Fact]
    public void Base_directory_points_at_the_plugin_while_loaded_and_is_restored_after()
    {
        string before = AppContext.BaseDirectory;
        var cat = Paths.Catalog;
        var entry = cat.Find("claude-code")!;
        using (var m = cat.Load(entry))
            Assert.Equal(Path.GetDirectoryName(entry.PluginPath) + Path.DirectorySeparatorChar, AppContext.BaseDirectory);
        Assert.Equal(before, AppContext.BaseDirectory);
    }
}
