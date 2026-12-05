using System;

namespace SandSim.Core.Sim;

/// <summary>Thrown when the audit sees mass change or energy gain (§2: hard conservation).</summary>
public sealed class ConservationViolationException : Exception
{
    public ConservationViolationException(string message) : base(message) { }
}

/// <summary>
/// Per-step mass and energy audit. Mass must stay equal to the baseline plus
/// injected mass; energy plus knowingly lost energy (radiation) must never
/// exceed the baseline plus injected energy, cumulatively or within one step.
/// A violation is recorded and, by default, thrown: the audit fails the run,
/// it never corrects the state.
/// </summary>
public sealed class ConservationAudit
{
    private bool _hasBaseline;
    private double _m0, _e0, _prevBalance;

    /// <summary>Relative tolerance against the scene's total energy / mass (float rounding only).</summary>
    public double RelativeTolerance { get; set; } = 1e-9;
    public double AbsoluteEnergyToleranceJ { get; set; } = 1e-3;
    public double AbsoluteMassToleranceKg { get; set; } = 1e-9;
    public bool ThrowOnViolation { get; set; } = true;

    public int Checks { get; private set; }
    public int Violations { get; private set; }
    public string? FirstViolation { get; private set; }
    /// <summary>Mass - (baseline + injected), kg.</summary>
    public double LastMassDriftKg { get; private set; }
    /// <summary>(Energy + lost) - (baseline + injected), J. Must not be positive.</summary>
    public double LastEnergyBalanceJ { get; private set; }
    public double MaxEnergyBalanceJ { get; private set; } = double.NegativeInfinity;
    public double MaxAbsMassDriftKg { get; private set; }

    public void Reset()
    {
        _hasBaseline = false;
        Checks = 0;
        Violations = 0;
        FirstViolation = null;
        MaxEnergyBalanceJ = double.NegativeInfinity;
        MaxAbsMassDriftKg = 0;
    }

    /// <summary>Check the totals. <paramref name="where"/> names the step for the message.</summary>
    public void Check(double massKg, double energyJ, double injectedMassKg, double injectedEnergyJ, double lostEnergyJ, double simTime, string where)
    {
        if (!_hasBaseline)
        {
            _m0 = massKg - injectedMassKg;
            _e0 = energyJ + lostEnergyJ - injectedEnergyJ;
            _hasBaseline = true;
            _prevBalance = 0;
        }
        Checks++;
        double drift = massKg - (_m0 + injectedMassKg);
        double balance = energyJ + lostEnergyJ - (_e0 + injectedEnergyJ);
        double eTol = Math.Max(AbsoluteEnergyToleranceJ, RelativeTolerance * (Math.Abs(_e0) + Math.Abs(injectedEnergyJ) + Math.Abs(lostEnergyJ)));
        double mTol = Math.Max(AbsoluteMassToleranceKg, RelativeTolerance * (Math.Abs(_m0) + Math.Abs(injectedMassKg)));
        LastMassDriftKg = drift;
        LastEnergyBalanceJ = balance;
        MaxEnergyBalanceJ = Math.Max(MaxEnergyBalanceJ, balance);
        MaxAbsMassDriftKg = Math.Max(MaxAbsMassDriftKg, Math.Abs(drift));
        string? problem = null;
        if (Math.Abs(drift) > mTol)
            problem = $"mass changed by {drift:G6} kg (tolerance {mTol:G3})";
        else if (balance > eTol)
            problem = $"energy gained {balance:G6} J since load (tolerance {eTol:G3})";
        else if (balance - _prevBalance > eTol)
            problem = $"energy gained {balance - _prevBalance:G6} J in one step (tolerance {eTol:G3})";
        _prevBalance = balance;
        if (problem == null) return;
        Violations++;
        string msg = $"Conservation audit failed at t={simTime:G6} s after {where}: {problem}";
        FirstViolation ??= msg;
        if (ThrowOnViolation)
            throw new ConservationViolationException(msg);
    }
}
