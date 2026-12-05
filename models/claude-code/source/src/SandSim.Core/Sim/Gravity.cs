using System;
using System.Runtime.InteropServices;

namespace SandSim.Core.Sim;

public enum GravityMode
{
    /// <summary>Zero-G.</summary>
    None = 0,
    /// <summary>Uniform acceleration (Ax, Ay). "Down the view" is (0, -g).</summary>
    Uniform = 1,
    /// <summary>Toward a point mass at (Px, Py), softened inverse-square (Plummer).</summary>
    Point = 2,
}

/// <summary>
/// Gravity as a vector field (never hard-coded "down"). Blittable. Provides
/// the acceleration and a matching potential so the audit can count
/// gravitational potential energy exactly.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 8)]
public readonly struct GravityField
{
    public readonly GravityMode Mode;
    /// <summary>Uniform: acceleration, m/s^2 (world frame, +y up).</summary>
    public readonly double Ax, Ay;
    /// <summary>Point: position of the attracting point, world metres.</summary>
    public readonly double Px, Py;
    /// <summary>Point: gravitational parameter G*M, m^3/s^2.</summary>
    public readonly double Mu;
    /// <summary>Point: softening length, m (keeps the field finite at the point).</summary>
    public readonly double SofteningM;

    private GravityField(GravityMode mode, double ax, double ay, double px, double py, double mu, double soft)
    {
        Mode = mode; Ax = ax; Ay = ay; Px = px; Py = py; Mu = mu; SofteningM = soft;
    }

    public static GravityField None => default;

    public static GravityField Uniform(double ax, double ay) => new(GravityMode.Uniform, ax, ay, 0, 0, 0, 0);

    /// <summary>Planetary gravity straight down the view.</summary>
    public static GravityField Down(double g = 9.81) => Uniform(0, -g);

    /// <summary>
    /// A point attractor with acceleration <paramref name="strengthMs2"/> at
    /// distance <paramref name="referenceRadiusM"/> (inverse-square beyond the softening length).
    /// </summary>
    public static GravityField Point(double px, double py, double strengthMs2, double referenceRadiusM, double softeningM)
    {
        double mu = strengthMs2 * referenceRadiusM * referenceRadiusM;
        return new GravityField(GravityMode.Point, 0, 0, px, py, mu, Math.Max(softeningM, 1e-6));
    }

    /// <summary>Acceleration at world point (x, y), m/s^2.</summary>
    public (double X, double Y) Acceleration(double x, double y)
    {
        switch (Mode)
        {
            case GravityMode.Uniform:
                return (Ax, Ay);
            case GravityMode.Point:
                double dx = x - Px, dy = y - Py;
                double r2 = dx * dx + dy * dy + SofteningM * SofteningM;
                double k = -Mu / (r2 * Math.Sqrt(r2));
                return (k * dx, k * dy);
            default:
                return (0, 0);
        }
    }

    /// <summary>Potential per unit mass at (x, y), J/kg, with a = -grad(potential).</summary>
    public double Potential(double x, double y)
    {
        switch (Mode)
        {
            case GravityMode.Uniform:
                return -(Ax * x + Ay * y);
            case GravityMode.Point:
                double dx = x - Px, dy = y - Py;
                return -Mu / Math.Sqrt(dx * dx + dy * dy + SofteningM * SofteningM);
            default:
                return 0;
        }
    }

    public override string ToString() => Mode switch
    {
        GravityMode.Uniform => $"uniform ({Ax:G3}, {Ay:G3}) m/s^2",
        GravityMode.Point => $"point at ({Px:G3}, {Py:G3}) m, mu {Mu:G3}",
        _ => "none",
    };
}
