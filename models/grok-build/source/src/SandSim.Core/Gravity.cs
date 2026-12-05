using System;
using System.Numerics;

namespace SandSim.Core;

public enum GravityKind : byte
{
    None = 0,
    Uniform = 1,
    Point = 2,
}

/// <summary>
/// Gravity as a vector field (architecture §2). Never hard-code "down": solvers sample this.
/// Vectors are in view coordinates (+y is down the view), m/s².
/// </summary>
public readonly struct GravityField
{
    public GravityKind Kind { get; }
    /// <summary>Acceleration for <see cref="GravityKind.Uniform"/>.</summary>
    public Vector2 Acceleration { get; }
    /// <summary>Attracting point (metres) for <see cref="GravityKind.Point"/>.</summary>
    public Vector2 Point { get; }
    /// <summary>Gravitational parameter G·M (m³/s²) for <see cref="GravityKind.Point"/>.</summary>
    public float Mu { get; }

    private GravityField(GravityKind kind, Vector2 acceleration, Vector2 point = default, float mu = 0)
    {
        Kind = kind;
        Acceleration = acceleration;
        Point = point;
        Mu = mu;
    }

    /// <summary>Zero-G.</summary>
    public static GravityField None => default;

    /// <summary>Gravity toward a point (metres), a = μ / r² directed at the point.</summary>
    public static GravityField TowardPoint(Vector2 pointMetres, float mu)
        => new(GravityKind.Point, Vector2.Zero, pointMetres, mu);

    /// <summary>Planetary gravity down the view (standard 9.80665 m/s² by default).</summary>
    public static GravityField Down(float g = 9.80665f) => new(GravityKind.Uniform, new Vector2(0, g));

    public static GravityField Uniform(Vector2 acceleration) => new(GravityKind.Uniform, acceleration);

    /// <summary>Acceleration at a world position in metres.</summary>
    public Vector2 Sample(double xMetres, double yMetres)
    {
        switch (Kind)
        {
            case GravityKind.Uniform:
                return Acceleration;
            case GravityKind.Point:
            {
                var d = new Vector2((float)(Point.X - xMetres), (float)(Point.Y - yMetres));
                float r2 = d.LengthSquared();
                if (!(r2 > 1e-12f))
                    return Vector2.Zero; // at the point itself
                float r = MathF.Sqrt(r2);
                return d * (Mu / (r2 * r));
            }
            default:
                return Vector2.Zero;
        }
    }
}

/// <summary>The 8 grid directions in circular order, and quantisation of a vector onto them.</summary>
public static class GridDirections
{
    // Circular order starting at +x, turning toward +y (down the view).
    public static readonly int[] Dx = { 1, 1, 0, -1, -1, -1, 0, 1 };
    public static readonly int[] Dy = { 0, 1, 1, 1, 0, -1, -1, -1 };

    /// <summary>Index 0–7 of the grid direction nearest to v, or -1 if v is (effectively) zero.</summary>
    public static int Quantize(Vector2 v)
    {
        float len = v.Length();
        if (!(len > 1e-9f))
            return -1;
        double angle = Math.Atan2(v.Y, v.X); // +y down the view, so this turns clockwise on screen
        int idx = (int)Math.Round(angle / (Math.PI / 4));
        return ((idx % 8) + 8) % 8;
    }

    public static int Rotate(int dir, int steps) => ((dir + steps) % 8 + 8) % 8;
}
