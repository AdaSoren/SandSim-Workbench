using System;
using System.IO;
using SandSim.Core;
using Xunit;

namespace SandSim.Tests;

/// <summary>Round 2: materials are data, loaded from data/materials.json at startup (HANDOFF §7).</summary>
public class MaterialDataTests
{
    private const string Minimal = """
        { "schema": "grok-build-materials/1", "version": 7, "air": { "molarMass": 0.029, "cv": 718 },
          "materials": [
            { "id": 0, "name": "Vacuum", "phase": "empty", "color": "#000000" },
            { "id": 1, "name": "Copper", "phase": "solid", "structural": true, "color": "#C87533",
              "density": 8960, "meltingPoint": 1358, "boilingPoint": 2835, "heatCapacity": 385,
              "thermalConductivity": 400, "emissivity": 0.05, "bondStrength": 2.2e8, "youngsModulus": 1.1e11,
              "failureStrain": 0.3, "vapour": { "molarMass": 0.06355 } } ] }
        """;

    [Fact]
    public void DefaultTable_IsLoadedFromTheDataFile_AndMatchesTheAuthoringIds()
    {
        var t = MaterialTable.CreateDefault();
        Assert.NotNull(MaterialData.DefaultPath);
        Assert.EndsWith(Path.Combine("data", "materials.json"), MaterialData.DefaultPath);
        Assert.Equal(3, t.Version);
        Assert.Equal("Vacuum", t.NameOf(MaterialIds.Vacuum));
        Assert.Equal("Wall", t.NameOf(MaterialIds.Wall));
        Assert.Equal("Sand", t.NameOf(MaterialIds.Sand));
        Assert.Equal("Water", t.NameOf(MaterialIds.Water));
        Assert.Equal("Plastic", t.NameOf(MaterialIds.Plastic));
        Assert.Equal("Aluminium", t.NameOf(MaterialIds.Aluminium));
        Assert.Equal(7850f, t[MaterialIds.Wall].Density);
        Assert.Equal(150, t[MaterialIds.Wall].FailureStrainPermille);
        Assert.Equal(MaterialPhase.Powder, t[MaterialIds.Sand].Phase);
        Assert.Equal(Material.Rgba(214, 186, 112), t[MaterialIds.Sand].ColorRgba);
        var s = SpeciesTable.CreateDefault(t);
        Assert.Equal(1410f, s[SpeciesTable.VapourOf(MaterialIds.Water)].Cv);
        Assert.Equal((float)(1.5 * SpeciesTable.GasConstant / 0.05585), s[SpeciesTable.VapourOf(MaterialIds.Wall)].Cv); // monatomic default
    }

    [Fact]
    public void ANewMaterial_IsJustData()
    {
        var t = MaterialData.Parse(Minimal);
        Assert.Equal(2, t.Count);
        Assert.Equal(7, t.Version);
        Assert.Equal("Copper", t.NameOf(1));
        Assert.True(t[1].IsStructural);
        Assert.Equal(300, t[1].FailureStrainPermille);
        Assert.Equal(Material.Rgba(0xC8, 0x75, 0x33), t[1].ColorRgba);
        // A world on that table runs (sim reads the table, not names).
        var w = new World(1, 1, 0.01, t);
        SceneBuilder.FillRect(w, 10, 10, 20, 20, 1);
        Assert.Equal(100 * 8960 * 1e-4, ConservationAudit.Measure(w).Mass, 6);
    }

    [Theory]
    [InlineData("\"schema\": \"grok-build-materials/1\"", "\"schema\": \"other/2\"", "schema")]
    [InlineData("\"phase\": \"solid\"", "\"phase\": \"plasma\"", "unknown phase")]
    [InlineData("\"density\": 8960,", "", "density")]
    [InlineData("\"id\": 1,", "\"id\": 5,", "ids")]
    [InlineData(", \"vapour\": { \"molarMass\": 0.06355 }", "", "vapour")]
    [InlineData("\"color\": \"#C87533\"", "\"color\": \"orange\"", "color")]
    public void InvalidFiles_AreRejectedWithAReason(string from, string to, string reason)
    {
        Assert.Contains(from, Minimal);
        var e = Assert.ThrowsAny<Exception>(() => MaterialData.Parse(Minimal.Replace(from, to)));
        Assert.Contains(reason, e.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Load_ReadsAFile_AndNamesItInErrors()
    {
        string dir = Path.Combine(Path.GetTempPath(), "gb-materials-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string ok = Path.Combine(dir, "m.json"), bad = Path.Combine(dir, "bad.json");
            File.WriteAllText(ok, Minimal);
            File.WriteAllText(bad, Minimal.Replace("\"version\": 7", "\"version\": 7, \"schema\": 1"));
            Assert.Equal("Copper", MaterialData.Load(ok).NameOf(1));
            Assert.ThrowsAny<Exception>(() => MaterialData.Load(bad));
            Assert.Throws<FileNotFoundException>(() => MaterialData.Load(Path.Combine(dir, "missing.json")));
        }
        finally { Directory.Delete(dir, true); }
    }
}
