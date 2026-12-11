using System;
using System.Linq;
using SandSim.Core.Harness;
using SandSim.Workbench;
using Xunit;

namespace SandSim.Workbench.Tests;

/// <summary>Gas options reach SANDSIM_CFG only for models that list them, and never break the others.</summary>
[Collection("models")] // SANDSIM_CFG and SimOptions are process-wide
public class SimOptionsTests : IDisposable
{
    private readonly string? _envBefore = Environment.GetEnvironmentVariable(SimOptions.EnvVar);

    public SimOptionsTests() => SimOptions.Clear();

    public void Dispose()
    {
        SimOptions.Clear();
        Environment.SetEnvironmentVariable(SimOptions.EnvVar, _envBefore);
    }

    private static readonly string[] Gas = { "GasPool", "GasGather", "GasPinCpus" };

    [Fact]
    public void Compose_keeps_options_away_from_models_that_lack_them_and_passes_other_settings_on()
    {
        SimOptions.Set("GasGather", "true");
        SimOptions.Set("GasPinCpus", " 0,2,4;x=6 ");    // ';' and '=' would break SANDSIM_CFG: cleaned to digits, commas, dashes
        Assert.Equal("0,2,46", SimOptions.Get("GasPinCpus"));
        SimOptions.Set("GasPinCpus", "0,2,4,6,8,10");
        SimOptions.Set("GasPool", "True");                // the default: not written

        var v2 = SimOptions.Compose(Array.Empty<string>(), "HighFidelity;GasGather=False");
        Assert.Equal("HighFidelity", v2.Cfg);             // known options always come out of an inherited value
        Assert.Equal(new[] { "GasGather=True", "GasPinCpus=0,2,4,6,8,10" }, v2.Dropped);
        Assert.Empty(v2.Active);

        var gas = SimOptions.Compose(Gas, "HighFidelity;GasGather=False");
        Assert.Equal("HighFidelity;GasGather=True;GasPinCpus=0,2,4,6,8,10", gas.Cfg);
        Assert.Equal("GasGather=True; GasPinCpus=0,2,4,6,8,10", gas.ActiveLabel);

        SimOptions.Clear();
        Assert.Null(SimOptions.Compose(Gas, null).Cfg);
        Assert.Equal("defaults", SimOptions.Compose(Gas, null).ActiveLabel);
        Assert.Throws<ArgumentException>(() => SimOptions.Set("GasGather", "maybe"));
        Assert.Throws<ArgumentException>(() => SimOptions.Set("NoSuchOption", "1"));
    }

    [Fact]
    public void Command_line_flags_set_the_options_and_are_removed()
    {
        var rest = SimOptions.TakeArgs(new[] { "smoke", "--gas-gather", "on", "--model", "x", "--gas-pin", "0-5", "--gas-pool", "off" });
        Assert.Equal(new[] { "smoke", "--model", "x" }, rest);
        Assert.Equal("True", SimOptions.Get("GasGather"));
        Assert.Equal("0-5", SimOptions.Get("GasPinCpus"));
        Assert.Equal("False", SimOptions.Get("GasPool"));
        SimOptions.TakeArgs(new[] { "--gas-pin", "off" });
        Assert.Equal("", SimOptions.Get("GasPinCpus"));
    }

    [Fact]
    public void Only_the_gas_leftovers_model_lists_the_gas_options()
    {
        var cat = Paths.Catalog;
        Assert.Equal(Gas, cat.Find("claude-v2-gas-leftovers")!.SimOptionNames);
        foreach (string name in new[] { "stub", "claude-code", "claude-code-v2", "claude-code-v2-float-trial", "grok-build" })
            Assert.False(cat.Find(name)!.HasSimOptions, name);
    }

    [Fact]
    public void Gas_leftovers_gets_the_options_while_loaded_and_the_variable_is_restored_after()
    {
        Environment.SetEnvironmentVariable(SimOptions.EnvVar, null);
        SimOptions.Set("GasGather", "True");
        SimOptions.Set("GasPinCpus", "0,2,4,6,8,10");
        var cat = Paths.Catalog;
        using (var m = cat.Load(cat.Find("claude-v2-gas-leftovers")!))
        {
            Assert.Equal("GasGather=True;GasPinCpus=0,2,4,6,8,10", Environment.GetEnvironmentVariable(SimOptions.EnvVar));
            Assert.Equal(m.Options.Cfg, Environment.GetEnvironmentVariable(SimOptions.EnvVar));
            var sim = m.Harness;
            Assert.True(sim.TryLoadSceneSpec(V2.Scenes.Single(s => s.Id == "habitat"), out string? err), err); // gas-filled
            for (int i = 0; i < 3; i++) Assert.Equal(StepStatus.Ok, sim.Step(sim.SuggestedDt).Status);
        }
        Assert.Null(Environment.GetEnvironmentVariable(SimOptions.EnvVar));
    }

    [Theory]
    [InlineData("claude-code")]
    [InlineData("claude-code-v2")]
    [InlineData("claude-code-v2-float-trial")]
    [InlineData("grok-build")]
    public void Models_without_the_options_load_and_run_with_them_chosen(string model)
    {
        Environment.SetEnvironmentVariable(SimOptions.EnvVar, "GasGather=True"); // as if exported in the shell
        SimOptions.Set("GasGather", "True");
        SimOptions.Set("GasPinCpus", "0,2,4,6,8,10");
        SimOptions.Set("GasPool", "False");
        var cat = Paths.Catalog;
        var entry = cat.Find(model)!;
        using (var m = cat.Load(entry))
        {
            Assert.Null(Environment.GetEnvironmentVariable(SimOptions.EnvVar));
            Assert.Equal(3, m.Options.Dropped.Count);
            var sim = m.Harness;
            var scenes = SceneCatalog.Build(sim, entry, Paths.Neutral, V2.Scenes);
            SceneCatalog.Load(sim, entry, SceneCatalog.Find(scenes, "v2:habitat")!);
            Assert.Equal(StepStatus.Ok, sim.Step(sim.SuggestedDt).Status);
        }
        Assert.Equal("GasGather=True", Environment.GetEnvironmentVariable(SimOptions.EnvVar));
    }

    [Fact]
    public void Without_the_filter_an_older_v2_model_refuses_a_gas_option()
    {
        // Why the filter exists: the M6d model's Simulation throws "SANDSIM_CFG: no config GasGather".
        var cat = Paths.Catalog;
        using var m = cat.Load(cat.Find("claude-code-v2")!);
        Environment.SetEnvironmentVariable(SimOptions.EnvVar, "GasGather=True");
        bool ok;
        string? err = null;
        try { ok = m.Harness.TryLoadSceneSpec(V2.Scenes.Single(s => s.Id == "habitat"), out err); }
        catch (Exception e) { ok = false; err = e.Message; }
        Environment.SetEnvironmentVariable(SimOptions.EnvVar, null);
        Assert.False(ok);
        Assert.Contains("GasGather", err);
    }
}
