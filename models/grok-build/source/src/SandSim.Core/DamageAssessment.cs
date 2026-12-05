using System;
using System.Collections.Generic;
using System.Linq;

namespace SandSim.Core;

/// <summary>
/// §9 damage assessment, a separate layer run at handoff (not in the inner loop). <see cref="DamageBaseline"/>
/// is captured at the first frame (initial counts, enclosed volumes and their pressures) and samples peak
/// temperatures while the event runs; <see cref="DamageAssessment.Assess"/> aggregates the raw per-component
/// metrics afterwards. It never decides whether a component still works.
/// </summary>
public sealed class DamageBaseline
{
    public sealed class Entry
    {
        public ushort ComponentId; public int ObjectId; public string Tag = "";
        public int Cells; public double Mass; public int Bonds;
        public double PeakTemperature;
        /// <summary>Lowest melting point among the component's materials, and its initial (ambient) max temperature (7b).</summary>
        public double MeltingPointK = double.PositiveInfinity, InitialTemperature;
        /// <summary>Coarse gas cells of the volume this component encloses (empty if none).</summary>
        public List<(int cx, int cy)> Enclosed = new();
        public double Pressure = double.NaN;
    }

    public Dictionary<ushort, Entry> Entries { get; } = new();

    /// <summary>
    /// Captures the first-frame state of every component that has cells. <paramref name="enclosedSeeds"/> names,
    /// per component, one empty fine cell inside the volume it encloses (a tank's interior); the volume is the
    /// flood fill of empty cells from there, and it must not reach the scene edge.
    /// </summary>
    public static DamageBaseline Capture(World world, IReadOnlyDictionary<ushort, (int x, int y)>? enclosedSeeds = null)
    {
        var b = new DamageBaseline();
        foreach (var (id, a) in DamageAssessment.GridTally(world))
        {
            var comp = world.Components[id];
            b.Entries[id] = new Entry { ComponentId = id, ObjectId = comp.ObjectId, Tag = comp.Tag, Cells = a.Cells, Mass = a.Mass, Bonds = a.Bonds, PeakTemperature = a.TMax, InitialTemperature = a.TMax };
        }
        foreach (var chunk in world.Chunks)
            for (int i = 0; i < Chunk.CellCount; i++)
                if (chunk.ComponentIds[i] != 0 && !chunk.Cells[i].IsEmpty && b.Entries.TryGetValue(chunk.ComponentIds[i], out var en))
                    en.MeltingPointK = Math.Min(en.MeltingPointK, world.Materials[chunk.Cells[i].MaterialId].MeltingPointK);
        if (enclosedSeeds != null)
            foreach (var (id, seed) in enclosedSeeds)
            {
                if (!b.Entries.TryGetValue(id, out var e)) continue;
                e.Enclosed = EnclosedCoarseCells(world, seed.x, seed.y);
                e.Pressure = DamageAssessment.MeanPressure(world, e.Enclosed);
            }
        return b;
    }

    /// <summary>Updates peak temperatures from the current cells (call every event step).</summary>
    public void Observe(World world)
    {
        foreach (var (id, a) in DamageAssessment.GridTally(world))
            if (Entries.TryGetValue(id, out var e) && a.TMax > e.PeakTemperature) e.PeakTemperature = a.TMax;
    }

    /// <summary>Samples peaks after every step of <paramref name="ev"/>.</summary>
    public void Watch(EventSolver ev, World world) => ev.Stepped += _ => Observe(world);

    private static List<(int, int)> EnclosedCoarseCells(World world, int sx, int sy)
    {
        if (!world.GetCell(sx, sy).IsEmpty) throw new ArgumentException("enclosed-volume seed must be an empty cell");
        var seen = new HashSet<(int, int)> { (sx, sy) };
        var q = new Queue<(int x, int y)>(); q.Enqueue((sx, sy));
        while (q.Count > 0)
        {
            var (x, y) = q.Dequeue();
            foreach (var (dx, dy) in DamageAssessment.Faces)
            {
                int nx = x + dx, ny = y + dy;
                if (!world.InBounds(nx, ny)) throw new ArgumentException("seed volume is not enclosed (reaches the scene edge)");
                if (world.GetCell(nx, ny).IsEmpty && seen.Add((nx, ny))) q.Enqueue((nx, ny));
            }
        }
        // Coarse cells at least half covered by the enclosed volume.
        int f = CoarseField.Factor;
        return seen.GroupBy(p => (p.Item1 / f, p.Item2 / f)).Where(g => g.Count() * 2 >= f * f).Select(g => g.Key).ToList();
    }
}

/// <summary>One row of the §9 report: raw metrics.</summary>
public sealed record ComponentDamage
{
    public ushort ComponentId { get; init; }
    public int ObjectId { get; init; }
    public string Tag { get; init; } = "";
    public int CellsInitial { get; init; }
    public int CellsRemaining { get; init; }
    public double FractionCellsLost { get; init; }
    public double MassInitial { get; init; }
    public double MassRemaining { get; init; }
    public double FractionMassLost { get; init; }
    /// <summary>Remaining mass that is in detached rigid shards (still counted as remaining, §9).</summary>
    public double MassDetached { get; init; }
    public int BondsInitial { get; init; }
    public int BondsBroken { get; init; }
    public double FractionBondsBroken { get; init; }
    public double TemperaturePeak { get; init; }
    public double TemperatureCurrentMax { get; init; }
    public double TemperatureCurrentMean { get; init; }
    public double FractionVacuumExposed { get; init; }
    /// <summary>NaN if the component encloses no volume.</summary>
    public double PressureInitial { get; init; } = double.NaN;
    public double PressureCurrent { get; init; } = double.NaN;
    /// <summary>7b: 0–1 weighted aggregate of the metrics above (<see cref="DamageWeights"/>). Not a verdict: the host
    /// maps it (or the raw metrics) to functional / reduced / destroyed with its own thresholds.</summary>
    public double DamageFraction { get; init; }
}

/// <summary>
/// 7b: weights of the damage-fraction aggregate. Data, not physics: load from JSON or construct. Each metric is
/// normalised to 0–1 first: cells / mass / bonds lost fractions as reported; heat = (peak − initial) /
/// (lowest melting point − initial), clamped; vacuum = exposed fraction; pressure = |p_now − p_initial| /
/// p_initial, clamped (only for components that enclose a volume; otherwise its weight drops out).
/// damage_fraction = Σ wᵢ·mᵢ / Σ wᵢ, and 1 for a component with no remaining cells.
/// </summary>
public sealed record DamageWeights
{
    public double CellsLost { get; init; } = 0.25;
    public double MassLost { get; init; } = 0.25;
    public double BondsBroken { get; init; } = 0.25;
    public double Heat { get; init; } = 0.10;
    public double VacuumExposure { get; init; } = 0.05;
    public double PressureChange { get; init; } = 0.10;

    public static DamageWeights Default { get; } = new();

    public static DamageWeights FromJson(string json)
        => System.Text.Json.JsonSerializer.Deserialize<DamageWeights>(json, new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })
           ?? throw new ArgumentException("empty damage weights");

    public string ToJson() => System.Text.Json.JsonSerializer.Serialize(this);

    public double Aggregate(ComponentDamage d, double heatMetric)
    {
        if (d.CellsRemaining == 0) return 1;
        double sum = CellsLost * d.FractionCellsLost + MassLost * d.FractionMassLost + BondsBroken * d.FractionBondsBroken
                   + Heat * heatMetric + VacuumExposure * d.FractionVacuumExposed;
        double w = CellsLost + MassLost + BondsBroken + Heat + VacuumExposure;
        if (!double.IsNaN(d.PressureInitial) && d.PressureInitial > 0)
        {
            sum += PressureChange * Math.Clamp(Math.Abs(d.PressureCurrent - d.PressureInitial) / d.PressureInitial, 0, 1);
            w += PressureChange;
        }
        return w > 0 ? Math.Clamp(sum / w, 0, 1) : 0;
    }
}

public sealed class DamageReport
{
    public int EventId { get; init; }
    public double T { get; init; }
    public List<ComponentDamage> Components { get; init; } = new();
    public ComponentDamage this[string tag] => Components.Single(c => c.Tag == tag);
}

public static class DamageAssessment
{
    /// <summary>Default gas pressure below which an empty cell counts as vacuum, Pa (1 % of an atmosphere: right
    /// after a breach the space around a hull holds thin vented gas, so a hard-vacuum threshold would report no
    /// exposure at all).</summary>
    public const double DefaultVacuumPressure = 1000.0;

    internal static readonly (int dx, int dy)[] Faces = { (1, 0), (-1, 0), (0, 1), (0, -1) };

    internal struct Acc { public int Cells, Bonds; public double Mass, TMax, Heat, HeatCap; }

    public static DamageReport Assess(World world, DamageBaseline baseline, int eventId, double t, double vacuumPressurePa = DefaultVacuumPressure, DamageWeights? weights = null)
    {
        baseline.Observe(world);
        var rows = new List<ComponentDamage>();
        var grid = GridTally(world);
        var shard = ShardTally(world);
        var exposure = Exposure(world, vacuumPressurePa);
        foreach (var e in baseline.Entries.Values.OrderBy(e => e.ComponentId))
        {
            grid.TryGetValue(e.ComponentId, out var g);
            shard.TryGetValue(e.ComponentId, out var s);
            int cells = g.Cells + s.Cells;
            double mass = g.Mass + s.Mass;
            int bonds = g.Bonds + s.Bonds;
            double heatCap = g.HeatCap + s.HeatCap;
            exposure.TryGetValue(e.ComponentId, out var ex);
            int broken = Math.Max(0, e.Bonds - bonds);
            var row = new ComponentDamage
            {
                ComponentId = e.ComponentId, ObjectId = e.ObjectId, Tag = e.Tag,
                CellsInitial = e.Cells, CellsRemaining = cells, FractionCellsLost = Frac(e.Cells - cells, e.Cells),
                MassInitial = e.Mass, MassRemaining = mass, FractionMassLost = Frac(e.Mass - mass, e.Mass), MassDetached = s.Mass,
                BondsInitial = e.Bonds, BondsBroken = broken, FractionBondsBroken = Frac(broken, e.Bonds),
                TemperaturePeak = e.PeakTemperature,
                TemperatureCurrentMax = cells > 0 ? Math.Max(g.TMax, s.TMax) : double.NaN,
                TemperatureCurrentMean = heatCap > 0 ? (g.Heat + s.Heat) / heatCap : double.NaN,
                FractionVacuumExposed = g.Cells > 0 ? (double)ex / g.Cells : 0,
                PressureInitial = e.Pressure,
                PressureCurrent = e.Enclosed.Count > 0 ? MeanPressure(world, e.Enclosed) : double.NaN,
            };
            double heat = e.MeltingPointK > e.InitialTemperature && !double.IsInfinity(e.MeltingPointK)
                ? Math.Clamp((e.PeakTemperature - e.InitialTemperature) / (e.MeltingPointK - e.InitialTemperature), 0, 1) : 0;
            rows.Add(row with { DamageFraction = (weights ?? DamageWeights.Default).Aggregate(row, heat) });
        }
        return new DamageReport { EventId = eventId, T = t, Components = rows };

        static double Frac(double part, double whole) => whole > 0 ? Math.Clamp(part / whole, 0, 1) : 0;
    }

    /// <summary>
    /// Round 2: the same report over a world with refined windows (<see cref="RefinedWindow"/>). Fine cells and
    /// bonds count 1/K² each (coarse-cell equivalents, so the fractions stay comparable with the baseline taken
    /// before refining); bonds removed by refining itself are added back (<see cref="RefinedWindow.BondOffsets"/>);
    /// an enclosed coarse gas cell inside a window reads the volume-weighted pressure of its fine gas cells.
    /// Integer counts in the rows are rounded equivalents; fractions use the exact sums.
    /// </summary>
    public static DamageReport Assess(World main, IReadOnlyList<RefinedWindow> windows, DamageBaseline baseline, int eventId, double t,
        double vacuumPressurePa = DefaultVacuumPressure, DamageWeights? weights = null)
    {
        if (windows.Count == 0) return Assess(main, baseline, eventId, t, vacuumPressurePa, weights);
        baseline.Observe(main);
        foreach (var w in windows) baseline.Observe(w.Fine);
        var sum = new Dictionary<ushort, (double cells, double mass, double bonds, double tmax, double heat, double heatCap, double gridCells, double exposed, double detached)>();
        void Add(World w, double weight, Dictionary<ushort, double>? bondOffsets)
        {
            var g = GridTally(w); var s = ShardTally(w); var ex = Exposure(w, vacuumPressurePa);
            foreach (var id in g.Keys.Union(s.Keys).Union(bondOffsets?.Keys ?? Enumerable.Empty<ushort>()))
            {
                g.TryGetValue(id, out var a); s.TryGetValue(id, out var b);
                var o = sum.GetValueOrDefault(id);
                o.cells += (a.Cells + b.Cells) * weight; o.mass += a.Mass + b.Mass; o.bonds += (a.Bonds + b.Bonds) * weight + (bondOffsets?.GetValueOrDefault(id) ?? 0);
                o.tmax = Math.Max(o.tmax, Math.Max(a.TMax, b.TMax)); o.heat += a.Heat + b.Heat; o.heatCap += a.HeatCap + b.HeatCap;
                o.gridCells += a.Cells * weight; o.exposed += ex.GetValueOrDefault(id) * weight; o.detached += b.Mass;
                sum[id] = o;
            }
        }
        Add(main, 1, null);
        foreach (var w in windows) Add(w.Fine, 1.0 / (w.K * w.K), w.BondOffsets);
        var rows = new List<ComponentDamage>();
        foreach (var e in baseline.Entries.Values.OrderBy(e => e.ComponentId))
        {
            var a = sum.GetValueOrDefault(e.ComponentId);
            double broken = Math.Max(0, e.Bonds - a.bonds);
            var row = new ComponentDamage
            {
                ComponentId = e.ComponentId, ObjectId = e.ObjectId, Tag = e.Tag,
                CellsInitial = e.Cells, CellsRemaining = (int)Math.Round(a.cells), FractionCellsLost = Frac(e.Cells - a.cells, e.Cells),
                MassInitial = e.Mass, MassRemaining = a.mass, FractionMassLost = Frac(e.Mass - a.mass, e.Mass), MassDetached = a.detached,
                BondsInitial = e.Bonds, BondsBroken = (int)Math.Round(broken), FractionBondsBroken = Frac(broken, e.Bonds),
                TemperaturePeak = e.PeakTemperature,
                TemperatureCurrentMax = a.cells > 0 ? a.tmax : double.NaN,
                TemperatureCurrentMean = a.heatCap > 0 ? a.heat / a.heatCap : double.NaN,
                FractionVacuumExposed = a.gridCells > 0 ? Math.Clamp(a.exposed / a.gridCells, 0, 1) : 0,
                PressureInitial = e.Pressure,
                PressureCurrent = e.Enclosed.Count > 0 ? MeanPressure(main, windows, e.Enclosed) : double.NaN,
            };
            double heat = e.MeltingPointK > e.InitialTemperature && !double.IsInfinity(e.MeltingPointK)
                ? Math.Clamp((e.PeakTemperature - e.InitialTemperature) / (e.MeltingPointK - e.InitialTemperature), 0, 1) : 0;
            rows.Add(row with { DamageFraction = (weights ?? DamageWeights.Default).Aggregate(row, heat) });
        }
        return new DamageReport { EventId = eventId, T = t, Components = rows };

        static double Frac(double part, double whole) => whole > 0 ? Math.Clamp(part / whole, 0, 1) : 0;
    }

    internal static double MeanPressure(World main, IReadOnlyList<RefinedWindow> windows, List<(int cx, int cy)> cells)
    {
        double pv = 0, v = 0;
        int f = CoarseField.Factor;
        foreach (var (cx, cy) in cells)
        {
            var win = windows.FirstOrDefault(w => w.Contains(cx * f, cy * f));
            if (win == null) { double vol = main.Gas.VolumeAt(cx, cy); pv += main.Gas.PressureAt(cx, cy) * vol; v += vol; continue; }
            for (int j = 0; j < win.K * win.K; j++)
            {
                int fgx = (cx * f - win.X0) * win.K / f + j % win.K, fgy = (cy * f - win.Y0) * win.K / f + j / win.K;
                double vol = win.Fine.Gas.OpenVolume(fgx, fgy);
                pv += win.Fine.Gas.PressureAt(fgx, fgy) * vol; v += vol;
            }
        }
        return v > 0 ? pv / v : double.NaN;
    }

    /// <summary>Per component, over grid cells: count, mass, owned bonds, max temperature, heat.</summary>
    internal static Dictionary<ushort, Acc> GridTally(World world)
    {
        var d = new Dictionary<ushort, Acc>();
        foreach (var chunk in world.Chunks)
            for (int i = 0; i < Chunk.CellCount; i++)
            {
                ushort id = chunk.ComponentIds[i];
                ref readonly var c = ref chunk.Cells[i];
                if (id == 0 || c.IsEmpty) continue;
                ref readonly var m = ref world.Materials[c.MaterialId];
                double cm = world.CellMass(c.MaterialId, chunk.Rung);
                d.TryGetValue(id, out var a);
                a.Cells++; a.Mass += cm; a.Bonds += System.Numerics.BitOperations.PopCount(chunk.Bonds[i]);
                a.TMax = Math.Max(a.TMax, c.Temperature); a.Heat += cm * m.HeatCapacity * c.Temperature; a.HeatCap += cm * m.HeatCapacity;
                d[id] = a;
            }
        return d;
    }

    /// <summary>Cells in detached rigid shards, per component. A shard is rigid and was cut out whole, so the
    /// bonds between its structural cells (8-neighbour, counted by the same owned directions as the grid) are
    /// intact.</summary>
    private static Dictionary<ushort, Acc> ShardTally(World world)
    {
        var d = new Dictionary<ushort, Acc>();
        if (!world.HasBodies) return d;
        double s = world.BaseCellSize, area = s * s;
        foreach (var sh in world.Bodies.Shards)
        {
            var c0 = sh.LocalCentres[0];
            var at = new Dictionary<(int, int), int>();
            for (int k = 0; k < sh.Cells.Length; k++)
                at[((int)Math.Round((sh.LocalCentres[k].X - c0.X) / s), (int)Math.Round((sh.LocalCentres[k].Y - c0.Y) / s))] = k;
            foreach (var ((x, y), k) in at)
            {
                ushort id = sh.ComponentIds[k];
                if (id == 0) continue;
                var c = sh.Cells[k];
                ref readonly var m = ref world.Materials[c.MaterialId];
                double cm = m.Density * area;
                d.TryGetValue(id, out var a);
                a.Cells++; a.Mass += cm; a.TMax = Math.Max(a.TMax, c.Temperature);
                a.Heat += cm * m.HeatCapacity * c.Temperature; a.HeatCap += cm * m.HeatCapacity;
                if (m.IsStructural)
                    for (int bit = 0; bit < BondDirs.Count; bit++)
                        if (at.TryGetValue((x + BondDirs.Dx[bit], y + BondDirs.Dy[bit]), out int j) && world.Materials[sh.Cells[j].MaterialId].IsStructural)
                            a.Bonds++;
                d[id] = a;
            }
        }
        return d;
    }

    /// <summary>Per component: grid cells with a face (4-neighbour) on vacuum (an empty cell whose gas is below
    /// <paramref name="vacuumPressurePa"/>, or the scene edge when it is open to vacuum).</summary>
    public static Dictionary<ushort, int> Exposure(World world, double vacuumPressurePa = DefaultVacuumPressure)
    {
        var d = new Dictionary<ushort, int>();
        int f = CoarseField.Factor;
        foreach (var chunk in world.Chunks)
            for (int i = 0; i < Chunk.CellCount; i++)
            {
                ushort id = chunk.ComponentIds[i];
                if (id == 0 || chunk.Cells[i].IsEmpty) continue;
                int x = chunk.ChunkX * Chunk.Size + (i & Chunk.Mask), y = chunk.ChunkY * Chunk.Size + (i >> Chunk.Shift);
                foreach (var (dx, dy) in Faces)
                {
                    int nx = x + dx, ny = y + dy;
                    bool vac = !world.InBounds(nx, ny)
                        ? world.Edge == SceneEdge.OpenToVacuum
                        : world.GetCell(nx, ny).IsEmpty && world.Gas.PressureAt(nx / f, ny / f) < vacuumPressurePa;
                    if (vac) { d[id] = d.GetValueOrDefault(id) + 1; break; }
                }
            }
        return d;
    }

    internal static double MeanPressure(World world, List<(int cx, int cy)> cells)
    {
        double pv = 0, v = 0;
        foreach (var (cx, cy) in cells)
        {
            double vol = world.Gas.VolumeAt(cx, cy);
            pv += world.Gas.PressureAt(cx, cy) * vol; v += vol;
        }
        return v > 0 ? pv / v : double.NaN;
    }
}
