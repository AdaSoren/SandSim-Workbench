using System;
using System.IO;
using System.Reflection;
using System.Text.Json;
using SandSim.Core.Materials;

namespace SandSim.Core.Sim;

/// <summary>Solver constants from Data/sim.json (not material data).</summary>
public sealed class SimConfig
{
    public double SlabDepthM { get; set; } = 0.01;
    public int TileCells { get; set; } = 4;
    public int MaxRung { get; set; } = 4;
    public double ParticlesAcrossProjectile { get; set; } = 4;
    public double FineCorridorProjectileWidths { get; set; } = 2;
    public double FineCorridorMinM { get; set; } = 0.04;
    public int MaxLiveParticles { get; set; } = 250000;
    public int MaxEventSubSteps { get; set; } = 400000;
    public double Cfl { get; set; } = 0.4;
    public int BondIterations { get; set; } = 4;
    public double ContactFraction { get; set; } = 0.95;
    public double QuietSpeedMs { get; set; } = 0.02;
    public double SettleSpeedMs { get; set; } = 0.5;
    public double SettleFractionOfImpact { get; set; } = 0.01;
    public double FastBodySpeedMs { get; set; } = 20;
    public int ClusterCheckEvery { get; set; } = 16;
    public double AxialBondAreaFraction { get; set; } = 0.7;
    public double DiagonalBondAreaFraction { get; set; } = 0.3;
    public double PositionJitterFraction { get; set; } = 0.04;
    public double FrameMinIntervalS { get; set; } = 1e-7;
    public double FrameMaxIntervalS { get; set; } = 0.01;
    public int MaxFramesPerEvent { get; set; } = 240;
    /// <summary>Overlay memory one event's frames may hold (bytes); big crops get fewer frames.</summary>
    public long FrameBudgetBytes { get; set; } = 16L << 20;
    /// <summary>Dead particles are dropped between outer steps once the set holds at least this many and half are dead.</summary>
    public int CompactMinParticles { get; set; } = 20000;
    public double CompactDeadFraction { get; set; } = 0.5;
    public double AmbientRadiationK { get; set; } = 3;
    public double GasSolidHeatTransferWm2K { get; set; } = 10;
    /// <summary>Liquid against a solid wall (convection / nucleate boiling film), W/m^2 K.</summary>
    public double LiquidWallHtcWm2K { get; set; } = 1000;
    public double GasCfl { get; set; } = 0.4;
    /// <summary>Local time stepping: a gas tile may step up to 2^GasLtsLevels times longer than the finest one.</summary>
    public int GasLtsLevels { get; set; } = 4;
    public double GasSleepRelTol { get; set; } = 1e-7;
    /// <summary>A gas tile stays awake while any cell's velocity changes by more than this per sub-step (m/s).</summary>
    public double GasSleepSpeedTol { get; set; } = 1e-8;
    /// <summary>Two-stage (SSP-RK2) gas update instead of forward Euler.</summary>
    public bool GasRk2 { get; set; } = false;
    /// <summary>HLLC flux between gas states (else HLLE everywhere).</summary>
    public bool GasHllc { get; set; } = true;
    /// <summary>Low-Mach velocity reconstruction at faces (Thornber et al.).</summary>
    public bool GasLowMach { get; set; } = true;
    public double GasMinDensity { get; set; } = 1e-5;
    /// <summary>Zero G: open cells outside the intact ship farther than this from matter are an exterior sink (0: off).</summary>
    public double GasSinkDistanceM { get; set; } = 0.05;
    /// <summary>Zero G: gas thinner than this (kg/m^3) is removed after each gas step, booked as outflow (0: off).</summary>
    public double GasFloorDensity { get; set; } = 1e-3;
    public int ReplaySnapshotsKept { get; set; } = 4;
    /// <summary>Lumped gas nodes in zero G: calm connected gas volumes are held as one well-mixed state, not stepped.</summary>
    public bool GasLumping { get; set; } = true;
    /// <summary>Gas faster than this fraction of its sound speed is resolved.</summary>
    public double GasLumpMach { get; set; } = 0.15;
    /// <summary>Relative pressure difference (to a neighbour or to the node's mixed state) that is resolved, and how much
    /// hotter than them a hot spot must be to stay resolved (cells near ignition with both reactants always are).</summary>
    public double GasLumpPressureTol { get; set; } = 0.02;
    public double GasLumpTempTol { get; set; } = 0.5;
    /// <summary>Relative difference from the node's mixed pressure that is resolved (node-wide check). Looser than the
    /// neighbour test: sound ringing in a compartment (smooth, a few per cent) is mixed into the node; jumps between
    /// neighbouring cells (shocks, blast fronts, an opening) are still resolved at <see cref="GasLumpPressureTol"/>.</summary>
    public double GasLumpNodePressureTol { get; set; } = 0.25;
    /// <summary>Species mass-fraction difference that is resolved (layers of different gases are not mixed at once).</summary>
    public double GasLumpMixTol { get; set; } = 0.05;
    /// <summary>Resolved band around disturbed tiles, in tiles.</summary>
    public int GasLumpBandTiles { get; set; } = 1;
    /// <summary>Slow-layer bodies faster than this keep the gas around them resolved (drag).</summary>
    public double GasLumpBodySpeedMs { get; set; } = 30;
    /// <summary>A node that drained faster than a still volume can is resolved for this long (s).</summary>
    public double GasLumpHoldS { get; set; } = 0.05;
    /// <summary>Zero G: a tile disturbed only by flow, pressure, temperature or mixing is resolved for at most this long
    /// (then folded into its node), unless it is within GasOpeningTiles of an opening.</summary>
    public double GasResolveHoldS { get; set; } = 0.01;
    /// <summary>Zero G: a node whose openings imply interior flow faster than this Mach number (opened over much of its
    /// width, e.g. E4's bay roof) is resolved; smaller openings drain the node through the resolved patch at the opening.</summary>
    public double GasOpenSideMach { get; set; } = 0.5;
    /// <summary>Zero G: how long such an opened volume stays resolved (it vents in tens of ms) before it is folded.</summary>
    public double GasOpenSideHoldS { get; set; } = 0.2;
    public int GasOpeningTiles { get; set; } = 2;
    /// <summary>Event sub-steps a boiling particle stays a particle after its last hard contact.</summary>
    public int VapourHoldSteps { get; set; } = 8;
    /// <summary>Free molten droplets faster than this stay event particles (a spray) instead of becoming rigid bodies.</summary>
    public double DropletKeepSpeedMs { get; set; } = 1000;
    /// <summary>Liquid particles slower than this do not pull static matter outside the event into it.</summary>
    public double LiquidGrowSpeedMs { get; set; } = 2;
    /// <summary>All-liquid slow-layer bodies slower than this rejoin the static matter they touch (wet it).</summary>
    public double LiquidRejoinSpeedMs { get; set; } = 300;
    /// <summary>Longest laser sub-step (s).</summary>
    public double LaserStepS { get; set; } = 5e-4;
    /// <summary>Frame interval of laser and blast events while they run (s).</summary>
    public double SourceFrameIntervalS { get; set; } = 2e-3;
    /// <summary>Detonation energy per kg of products (TNT, 4.6 MJ/kg): sets the gas mass a blast adds.</summary>
    public double BlastProductsJPerKg { get; set; } = 4.6e6;
    /// <summary>A blast event stays running this long after its deposit (frames, wall checks).</summary>
    public double BlastWatchS { get; set; } = 0.05;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true,
    };

    public static SimConfig Parse(string json) => JsonSerializer.Deserialize<SimConfig>(json, Json) ?? new SimConfig();
}

/// <summary>Health formula weights from Data/health.json (brief D3).</summary>
public sealed class HealthConfig
{
    public double MassExponent { get; set; } = 1;
    public double BondExponent { get; set; } = 1;
    public double ContentsExponent { get; set; } = 1;
    public double HeatWeight { get; set; } = 0.5;
    public double DamageWeight { get; set; } = 0.5;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true,
    };

    public static HealthConfig Parse(string json) => JsonSerializer.Deserialize<HealthConfig>(json, Json) ?? new HealthConfig();
}

/// <summary>
/// Where the data files come from. Default: the Data folder next to SandSim.Core.dll (copied at build), else the
/// embedded copy. SANDSIM_DATA_DIR overrides the folder; a harness can also be built with explicit paths.
/// </summary>
public sealed class SimData
{
    public required MaterialTable Materials { get; init; }
    public required SimConfig Config { get; init; }
    public required HealthConfig Health { get; init; }
    public string ReactionsJson { get; init; } = "{\"reactions\":[]}";

    public static SimData LoadDefault(string? materialsPath = null, string? dataDir = null)
    {
        dataDir ??= Environment.GetEnvironmentVariable("SANDSIM_DATA_DIR");
        if (string.IsNullOrEmpty(dataDir))
        {
            string here = Path.Combine(Path.GetDirectoryName(typeof(SimData).Assembly.Location) ?? ".", "Data");
            if (File.Exists(Path.Combine(here, "materials.json"))) dataDir = here;
        }
        string Read(string file)
        {
            if (!string.IsNullOrEmpty(dataDir))
            {
                string p = Path.Combine(dataDir, file);
                if (File.Exists(p)) return File.ReadAllText(p);
            }
            return ReadEmbedded(file);
        }
        string matJson = materialsPath != null ? File.ReadAllText(materialsPath) : Read("materials.json");
        var mats = MaterialTable.Parse(matJson);
        return new SimData
        {
            Materials = mats,
            Config = SimConfig.Parse(Read("sim.json")),
            Health = HealthConfig.Parse(Read("health.json")),
            ReactionsJson = TryRead(Read, "reactions.json") ?? "{\"reactions\":[]}",
        };
    }

    private static string? TryRead(Func<string, string> read, string file)
    {
        try { return read(file); } catch (FileNotFoundException) { return null; }
    }

    private static string ReadEmbedded(string file)
    {
        var asm = Assembly.GetExecutingAssembly();
        using var s = asm.GetManifestResourceStream("SandSim.Core.Data." + file) ?? throw new FileNotFoundException("embedded data file missing", file);
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }
}
