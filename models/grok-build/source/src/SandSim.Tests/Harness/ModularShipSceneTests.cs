using System.Linq;
using SandSim.Core;
using SandSim.Core.Harness;
using SandSim.Core.Harness.GrokBuild;
using Xunit;

namespace SandSim.Tests.Harness;

/// <summary>Post-run tools work (not part of Grok Build's scored run): the "modular-ship" scene and its materials.</summary>
public class ModularShipSceneTests
{
    [Fact]
    public void NewMaterials_ParseFromTheDataFile_WithSensibleSiValues()
    {
        var t = MaterialTable.CreateDefault();
        Assert.Equal("Titanium", t.NameOf(MaterialIds.Titanium));
        Assert.Equal("Composite", t.NameOf(MaterialIds.Composite));
        Assert.Equal("Insulation", t.NameOf(MaterialIds.Insulation));
        Assert.Equal("Copper", t.NameOf(MaterialIds.Copper));
        Assert.Equal("Niobium", t.NameOf(MaterialIds.Niobium));
        Assert.Equal("Strap", t.NameOf(MaterialIds.Strap));
        Assert.Equal("LOX", t.NameOf(MaterialIds.Lox));
        Assert.Equal("LH2", t.NameOf(MaterialIds.Lh2));
        Assert.Equal(MaterialPhase.Liquid, t[MaterialIds.Lox].Phase);
        Assert.Equal(MaterialPhase.Liquid, t[MaterialIds.Lh2].Phase);
        Assert.InRange(t[MaterialIds.Lox].BoilingPointK, 90f, 90.5f);
        Assert.InRange(t[MaterialIds.Lh2].BoilingPointK, 20f, 20.5f);
        Assert.InRange(t[MaterialIds.Lox].Density, 1100f, 1200f);
        Assert.InRange(t[MaterialIds.Lh2].Density, 70f, 71.5f);
        Assert.True(t[MaterialIds.Strap].IsStructural);
        // the strap is the weakest structural link of the restraint (bond = the weaker cell)
        Assert.True(t[MaterialIds.Strap].BondStrength < t[MaterialIds.Composite].BondStrength);
        Assert.True(t[MaterialIds.Strap].BondStrength < t[MaterialIds.Aluminium].BondStrength);
        Assert.True(t[MaterialIds.Copper].ThermalConductivity > 300f);
        Assert.True(t[MaterialIds.Titanium].ThermalConductivity < 10f);
        var s = SpeciesTable.CreateDefault(t);
        Assert.Equal(0.032f, s[SpeciesTable.VapourOf(MaterialIds.Lox)].MolarMass);
        Assert.Equal(0.002016f, s[SpeciesTable.VapourOf(MaterialIds.Lh2)].MolarMass);
    }

    [Fact]
    public void ModularShip_Loads_WithFourSections_AndAnAuditCleanSlowStep()
    {
        using var sim = new GrokBuildHarness();
        Assert.Contains(sim.Scenes, s => s.Id == "modular-ship");
        sim.LoadScene("modular-ship");
        var w = sim.World;
        Assert.Equal(576, w.WidthInCells);
        Assert.Equal(192, w.HeightInCells);
        // every new material is present in the scene
        foreach (ushort m in new[] { MaterialIds.Titanium, MaterialIds.Composite, MaterialIds.Insulation, MaterialIds.Copper,
                     MaterialIds.Niobium, MaterialIds.Strap, MaterialIds.Lox, MaterialIds.Lh2, MaterialIds.Water, MaterialIds.Plastic })
            Assert.True(w.CountMaterial(m) > 0, $"material {w.Materials.NameOf(m)} missing from the ship");
        // crates are bonded to the structure only through their straps
        var tags = w.Components.All.Select(c => c.Tag).ToHashSet();
        foreach (var tag in new[] { "shell_mixed", "shell_cargo", "shell_cryo", "shell_thruster", "crate_composite", "crate_steel",
                     "straps_composite_crate", "lox_tank", "lh2_tank", "chamber_liner" })
            Assert.Contains(tag, tags);
        // gas: no coarse cell may bridge two disconnected open regions where there is gas. The only split cells are
        // the steel crate's thin straps running through coarse cells in the (vacuum) cargo hold, x cells 130..256.
        foreach (var (cx, cy) in w.Gas.FindSplitCells())
            Assert.True(cx * 8 >= 130 && cx * 8 < 256, $"split coarse cell ({cx},{cy}) outside the vacuum cargo hold");

        var a0 = sim.ReadAudit();
        for (int i = 0; i < 4; i++) Assert.Equal(StepStatus.Ok, sim.Step(0.05).Status);
        var a1 = sim.ReadAudit();
        Assert.True(a1.EnergyJ <= a0.EnergyJ * (1 + 1e-9) + a1.InjectedEnergyJ, "energy created in a quiet slow step");
        Assert.True(System.Math.Abs(a1.MassKg - a0.MassKg) <= 1e-9 * a0.MassKg, "mass drift");
    }

    [Fact]
    public void ModularShip_CrateIsHeldOnlyByStraps()
    {
        var w = ShipScene.Build();
        // cut the crate's straps in the data and check that nothing else bonds it to the ship
        int crateBondsToOutside = 0;
        for (int y = 112; y < 148; y++)
            for (int x = 150; x < 186; x++)
                for (int b = 0; b < BondDirs.Count; b++)
                {
                    if (!w.HasBond(x, y, b)) continue;
                    int nx = x + BondDirs.Dx[b], ny = y + BondDirs.Dy[b];
                    bool inside = nx >= 150 && nx < 186 && ny >= 112 && ny < 148;
                    if (!inside && w.GetMaterial(nx, ny) != MaterialIds.Strap) crateBondsToOutside++;
                }
        Assert.Equal(0, crateBondsToOutside);
    }
}
