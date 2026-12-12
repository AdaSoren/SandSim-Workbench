using System;
using System.Collections.Generic;
using System.Diagnostics;
using SandSim.Core.Harness;

namespace SandSim.Workbench;

/// <summary>One row of the Audit panel's mass-by-material table.</summary>
public readonly record struct MaterialMassRow(int MaterialId, string Name, double AtLoadKg, double NowKg)
{
    public double ChangeKg => NowKg - AtLoadKg;
    /// <summary>Change relative to the mass at load, in percent. NaN when there was none at load (the UI shows "new").</summary>
    public double ChangePercent => AtLoadKg > 0 ? 100.0 * (NowKg - AtLoadKg) / AtLoadKg : double.NaN;
}

/// <summary>
/// Mass per material, estimated by the workbench from what the shared contract exposes: the Material and Density
/// overlays of the view grid. A view cell's mass is density × cellSize² × slab depth, counted under the material id
/// the model shows for that cell. Bodies and event particles are included only if the model draws them into those
/// overlays (Claude Code v2 does; it rasterises bodies and particles into the view grid).
///
/// The slab depth is not on the contract and differs between models (1 m for the pass-1 models, 0.01 m for Claude
/// Code v2), so it is calibrated once per scene load: depth = audit mass at load / Σ density × cellSize². Later
/// estimates reuse that depth, so mass that is in the audit but not on the view grid (off-scene stores, bodies the
/// model does not draw) shows up as the view-grid sum falling short of the audit total.
/// </summary>
public sealed record MaterialMassReport
{
    public static readonly MaterialMassReport Unavailable = new() { Available = false, Note = "this model has no Density overlay, so mass per material can't be estimated" };

    public bool Available { get; init; }
    public string Note { get; init; } = "";
    public int LoadGeneration { get; init; }
    /// <summary>Sim time the "now" column was computed at.</summary>
    public double SimTimeS { get; init; }
    /// <summary>Slab depth calibrated at load (m). NaN if it could not be calibrated.</summary>
    public double SlabDepthM { get; init; } = double.NaN;
    /// <summary>Rows for every material with mass at load or now, sorted by name. Includes a row for "other" ids.</summary>
    public IReadOnlyList<MaterialMassRow> Rows { get; init; } = Array.Empty<MaterialMassRow>();
    /// <summary>Sum of the view-grid estimate over all materials, now (kg).</summary>
    public double GridTotalNowKg { get; init; }
    /// <summary>Sum of the view-grid estimate over all materials, at load (kg).</summary>
    public double GridTotalAtLoadKg { get; init; }
    /// <summary>The sim's audit total mass now (kg), for comparison with <see cref="GridTotalNowKg"/>.</summary>
    public double AuditMassNowKg { get; init; }
    public double AuditMassAtLoadKg { get; init; }
    /// <summary>Wall time the estimate took on the sim thread (ms).</summary>
    public double ComputeMs { get; init; }

    /// <summary>View-grid sum / audit total, now. 1 = the view grid accounts for all audited mass.</summary>
    public double CoverageNow => AuditMassNowKg > 0 ? GridTotalNowKg / AuditMassNowKg : double.NaN;
}

/// <summary>
/// The Audit panel's "Mass by material" cells as plain strings. They are drawn with ImGui.TextUnformatted: the printf-
/// style ImGui.Text read the "%" of "+1.5%" and "...% of the audit" as format directives and printed stray memory over
/// the table (the garbled rows Jon saw).
/// </summary>
public static class MaterialMassText
{
    public readonly record struct Cells(string Name, string AtLoad, string Now, string Change, int ChangeSign, string Percent, bool PercentDim);

    public static Cells Row(MaterialMassRow row)
    {
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        double d = row.ChangeKg;
        bool changed = Math.Abs(d) > 1e-9 * Math.Max(1, Math.Abs(row.AtLoadKg));
        string change = changed ? d.ToString("+0.####;-0.####;0", ci) : "0";
        string pct; bool dim;
        if (double.IsNaN(row.ChangePercent)) { pct = row.NowKg > 0 ? "new" : ""; dim = true; }
        else if (Math.Abs(row.ChangePercent) >= 0.005) { pct = row.ChangePercent.ToString("+0.##;-0.##;0", ci) + "%"; dim = false; }
        else { pct = "0%"; dim = true; }
        return new Cells(row.Name, row.AtLoadKg.ToString("G5", ci), row.NowKg.ToString("G5", ci), change, changed ? Math.Sign(d) : 0, pct, dim);
    }

    /// <summary>The line under the table when the view grid holds noticeably more or less than the audit total, else null.</summary>
    public static string? CoverageWarning(MaterialMassReport r)
    {
        double cov = r.CoverageNow;
        if (!double.IsFinite(cov) || Math.Abs(cov - 1) <= 0.005) return null;
        return FormattableString.Invariant($"View grid accounts for {cov * 100:0.#}% of the audit total (rest is off the view grid or not drawn into it).");
    }
}

/// <summary>Computes <see cref="MaterialMassReport"/>s and keeps the per-load baseline. Sim thread only.</summary>
public sealed class MaterialMassTracker
{
    /// <summary>Recompute at most this often (wall time) while publishing, unless the sim time changed and the interval passed.</summary>
    public TimeSpan MinInterval { get; set; } = TimeSpan.FromMilliseconds(500);

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _lastComputeWallS = double.NegativeInfinity;
    private int _generation = -1;
    private float[] _density = Array.Empty<float>();
    private double[] _baseline = Array.Empty<double>();
    private double _depth = double.NaN;
    private double _baselineGridTotal;
    private double _baselineAudit;
    private MaterialMassReport _last = MaterialMassReport.Unavailable;
    private bool _baselineTaken;

    public MaterialMassReport Last => _last;

    /// <summary>
    /// Update from the live harness. <paramref name="material"/> is the Material overlay already read for this
    /// snapshot. Returns the latest report (recomputed or the previous one if throttled).
    /// </summary>
    public MaterialMassReport Update(ISimHarness sim, float[] material, GridInfo grid, AuditTotals audit, int loadGeneration, IReadOnlyList<MaterialInfo> materials) =>
        Update(sim, material, grid, () => audit, loadGeneration, materials);

    /// <summary>As above; <paramref name="audit"/> is called only when the report is recomputed (it may scan the whole grid).</summary>
    public MaterialMassReport Update(ISimHarness sim, float[] material, GridInfo grid, Func<AuditTotals> audit, int loadGeneration, IReadOnlyList<MaterialInfo> materials)
    {
        bool newLoad = loadGeneration != _generation;
        double now = _clock.Elapsed.TotalSeconds;
        if (!newLoad && now - _lastComputeWallS < MinInterval.TotalSeconds && _last.Available)
            return _last;
        if (!newLoad && !_baselineTaken)
            return _last; // density unsupported for this load; don't keep retrying
        return Compute(sim, material, grid, audit(), loadGeneration, materials, newLoad, now);
    }

    private MaterialMassReport Compute(ISimHarness sim, float[] material, GridInfo grid, AuditTotals audit, int loadGeneration, IReadOnlyList<MaterialInfo> materials, bool newLoad, double now)
    {

        int n = Math.Max(0, grid.CellCount);
        if (material.Length < n) n = material.Length;
        if (_density.Length < n) _density = new float[n];
        var sw = Stopwatch.StartNew();
        bool ok = false;
        bool listed = false;
        foreach (var k in sim.SupportedOverlays) if (k == OverlayKind.Density) { listed = true; break; }
        if (listed)
        {
            try { ok = sim.ReadOverlay(OverlayKind.Density, _density); }
            catch { ok = false; }
        }

        if (newLoad)
        {
            _generation = loadGeneration;
            _baselineTaken = false;
        }
        if (!ok)
        {
            _baselineTaken = false;
            _last = MaterialMassReport.Unavailable with { LoadGeneration = loadGeneration };
            _lastComputeWallS = now;
            return _last;
        }

        double area = grid.CellSizeM * grid.CellSizeM;
        int maxId = 0;
        foreach (var m in materials) maxId = Math.Max(maxId, m.Id);
        for (int i = 0; i < n; i++) { int id = (int)MathF.Round(material[i]); if (id > maxId) maxId = id; }
        var sums = new double[maxId + 1];
        double unitDepthSum = 0; // Σ density × area, i.e. mass per metre of depth
        for (int i = 0; i < n; i++)
        {
            float d = _density[i];
            if (!(d > 0) || !float.IsFinite(d)) continue;
            int id = (int)MathF.Round(material[i]);
            if ((uint)id >= (uint)sums.Length) continue;
            double v = d * area;
            unitDepthSum += v;
            sums[id] += v;
        }

        if (!_baselineTaken)
        {
            // Calibrate the slab depth from the audit at load.
            _depth = unitDepthSum > 0 && audit.MassKg > 0 ? audit.MassKg / unitDepthSum : double.NaN;
            _baseline = new double[sums.Length];
            for (int k = 0; k < sums.Length; k++) _baseline[k] = sums[k];
            _baselineGridTotal = unitDepthSum;
            _baselineAudit = audit.MassKg;
            _baselineTaken = true;
        }

        double depth = _depth;
        bool depthOk = double.IsFinite(depth) && depth > 0;
        double scale = depthOk ? depth : 1.0;
        double baseScale = depthOk ? depth : (_baselineGridTotal > 0 && _baselineAudit > 0 ? _baselineAudit / _baselineGridTotal : 1.0);

        var names = new Dictionary<int, string>();
        foreach (var m in materials) names[m.Id] = m.Name;
        var rows = new List<MaterialMassRow>();
        int slots = Math.Max(sums.Length, _baseline.Length);
        for (int k = 0; k < slots; k++)
        {
            double atLoad = (k < _baseline.Length ? _baseline[k] : 0) * baseScale;
            double cur = (k < sums.Length ? sums[k] : 0) * scale;
            if (atLoad <= 0 && cur <= 0) continue;
            string name = names.TryGetValue(k, out var nm) && !string.IsNullOrEmpty(nm) ? nm : k == 0 ? "vacuum / empty" : $"material {k}";
            rows.Add(new MaterialMassRow(k, name, atLoad, cur));
        }
        rows.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

        _last = new MaterialMassReport
        {
            Available = true,
            LoadGeneration = loadGeneration,
            SimTimeS = audit.SimTimeS,
            SlabDepthM = depth,
            Rows = rows,
            GridTotalNowKg = unitDepthSum * scale,
            GridTotalAtLoadKg = _baselineGridTotal * baseScale,
            AuditMassNowKg = audit.MassKg,
            AuditMassAtLoadKg = _baselineAudit,
            ComputeMs = sw.Elapsed.TotalMilliseconds,
            Note = depthOk
                ? "view grid (density × cell volume); bodies and particles only if the model draws them into the view grid"
                : "view grid; slab depth could not be calibrated, kg are per metre of depth",
        };
        _lastComputeWallS = now;
        return _last;
    }

}
