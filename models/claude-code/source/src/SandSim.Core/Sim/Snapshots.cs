using System;
using System.Collections.Generic;

namespace SandSim.Core.Sim;

/// <summary>
/// A complete copy of the shared world (§7 world stamp): fine cells, bonds, component ids,
/// chunk state, the coarse gas field and its vents, rigid bodies (cells, pose, velocity),
/// creep damage, the solver clocks and random state, and the audit's books (injected, lost,
/// off-scene). Restoring it into a simulation of the same scene continues from exactly this
/// state. Running event frames are not part of it (they are captured before / after events).
/// </summary>
public sealed class SimState
{
    public double SimTime;
    public long StepIndex;
    public Cell[] Cells = Array.Empty<Cell>();
    public int[] ComponentIds = Array.Empty<int>();
    public byte[] Bonds = Array.Empty<byte>();
    public Chunk[] Chunks = Array.Empty<Chunk>();
    public GravityField Gravity = GravityField.None;
    public EdgeMode Edge;
    public double OffSceneMassKg, OffSceneEnergyJ, InjectedMassKg, InjectedEnergyJ, EnergyLostJ;
    public uint CaRandom;
    public byte CaStamp;
    public int GasNodes;
    public double[] GasMass = Array.Empty<double>();
    public double[] GasU = Array.Empty<double>();
    public double[] GasMtot = Array.Empty<double>(), GasRm = Array.Empty<double>(), GasCm = Array.Empty<double>();
    public List<VentSource> Vents = new();
    public bool[] ThermalNextActive = Array.Empty<bool>();
    public List<BodyState> Bodies = new();
    public int NextBodyId;
    public Dictionary<long, double> Creep = new();
    public List<LooseParticle> Loose = new();
    public double SlowAccum, SlowTime;
    public int SlowSteps;
    /// <summary>Material table version the state was baked with.</summary>
    public int MaterialsVersion;
    /// <summary>FNV-1a hash of the physical state (same-machine check, best effort).</summary>
    public ulong StateHash;

    /// <summary>Approximate memory held, bytes.</summary>
    public long Bytes => Cells.Length * 40L + ComponentIds.Length * 4L + Bonds.Length + GasMass.Length * 8L + GasU.Length * 8L
        + Bodies.Count * 256L;
}

/// <summary>A rigid body as stored in a <see cref="SimState"/>.</summary>
public sealed class BodyState
{
    public int Id;
    public BodyCell[] Cells = Array.Empty<BodyCell>();
    public int LocalW, LocalH;
    public int[] LocalMap = Array.Empty<int>();
    public double ComLx, ComLy, MassKg;
    public List<(double X, double Y)> Outline = new();
    public int[] Stamped = Array.Empty<int>();
    public int[] StampedK = Array.Empty<int>();
    public int CreatedFromEvent;
    public double X, Y, Angle, Vx, Vy, Omega;
}

/// <summary>A source launch, kept so a re-sim can repeat it at the same outer step.</summary>
public sealed class SourceLaunch
{
    /// <summary>Outer step index (<see cref="Simulation.StepIndex"/>) before which it was launched.</summary>
    public long StepIndex;
    public double T;
    public string Kind = "";
    public string Description = "";
    /// <summary>Repeats the launch on another simulation's event solver.</summary>
    public Func<EventSolver, EventFrame?> Repeat = _ => null;
}

/// <summary>
/// §7 recording of one event: the first frame (state at t0 plus the sources launched), the
/// outer steps taken until handoff, the merge log, and the last frame (state at handoff,
/// the authority for the world afterwards).
/// </summary>
public sealed class EventRecording
{
    public const int CurrentFormat = 1;
    public int FormatVersion = CurrentFormat;
    public int EventId;
    public double T0;
    public SimState FirstFrame = new();
    public List<SourceLaunch> Launches = new();
    /// <summary>dt of every outer step from the first frame to the last.</summary>
    public List<double> StepDts = new();
    public SimState? LastFrame;
    public double TEnd = double.NaN;
    /// <summary>Settled | MergedInto | Aborted.</summary>
    public string EndReason = "";
    public List<(double T, int AbsorbedId, int SurvivorId)> MergeLog = new();
    public List<int> MergedFrom = new();
    /// <summary>Set on a merged recording: the event whose recording carries on.</summary>
    public int MergedIntoId;
    /// <summary>
    /// False for slow-layer stub frames: they are raised and handed off inside one slow step,
    /// so their frames are mid-step states; there is no in-between motion to re-sim.
    /// </summary>
    public bool Replayable = true;
    public bool Open => LastFrame == null && MergedIntoId == 0;
    /// <summary>§9: per-component state at the first frame, peak temperatures while running, report at handoff.</summary>
    public Dictionary<int, ComponentScan> FirstScan = new();
    public Dictionary<int, double> PeakK = new();
    public DamageReport? Damage;
}

/// <summary>Result of re-simulating an event from its first frame.</summary>
public sealed class ReplayResult
{
    public Simulation Sim = null!;
    public ulong FinalHash;
    public bool HashMatches;
    public double TEnd;
    /// <summary>Optional states captured on the way (for scrubbing).</summary>
    public List<SimState> Keyframes = new();
}

internal static class StateHasher
{
    private const ulong Offset = 14695981039346656037UL, Prime = 1099511628211UL;

    public static ulong Add(ulong h, ulong v)
    {
        for (int i = 0; i < 8; i++) { h ^= (byte)(v >> (8 * i)); h *= Prime; }
        return h;
    }

    public static ulong Add(ulong h, double v) => Add(h, (ulong)BitConverter.DoubleToInt64Bits(v));

    public static ulong Hash(SimState s)
    {
        ulong h = Offset;
        h = Add(h, s.SimTime);
        foreach (ref readonly var c in s.Cells.AsSpan())
        {
            h = Add(h, (ulong)c.Material | ((ulong)c.Flags << 16) | ((ulong)(uint)c.BodyId << 32));
            if (c.Material != 0) { h = Add(h, c.TemperatureK); h = Add(h, (double)c.Damage); }
        }
        for (int i = 0; i < s.Bonds.Length; i++) if (s.Bonds[i] != 0) h = Add(h, ((ulong)i << 8) | s.Bonds[i]);
        foreach (var m in s.GasMass) h = Add(h, m);
        foreach (var u in s.GasU) h = Add(h, u);
        foreach (var b in s.Bodies)
        {
            h = Add(h, (ulong)b.Id);
            h = Add(h, b.X); h = Add(h, b.Y); h = Add(h, b.Angle); h = Add(h, b.Vx); h = Add(h, b.Vy);
        }
        return h;
    }
}
