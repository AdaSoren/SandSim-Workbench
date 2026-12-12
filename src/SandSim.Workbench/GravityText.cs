using System;
using System.Globalization;
using SandSim.Core.Harness;

namespace SandSim.Workbench;

/// <summary>Plain-English gravity readout of a scene: "gravity 9.81 m/s² down", "gravity off (0 g)",
/// "point gravity 9.81 m/s² toward (512, -6370000) m".</summary>
public static class GravityText
{
    public static string Describe(GravitySpec? g)
    {
        if (g == null) return "gravity unknown";
        var ci = CultureInfo.InvariantCulture;
        switch (g.Kind)
        {
            case GravityKind.Uniform:
            {
                double mag = Math.Sqrt(g.Ax * g.Ax + g.Ay * g.Ay);
                if (mag <= 0) return "gravity off (0 g)";
                return string.Format(ci, "gravity {0:0.###} m/s² {1} ({2:0.###} g)", mag, Direction(g.Ax, g.Ay), mag / 9.80665);
            }
            case GravityKind.Point:
                if (g.G <= 0) return "gravity off (0 g)";
                return string.Format(ci, "point gravity {0:0.###} m/s² at the surface ({1:0.###} g), toward centre ({2:G6}, {3:G6}) m",
                    g.G, g.G / 9.80665, g.XM, g.YM);
            default:
                return "gravity off (0 g)";
        }
    }

    /// <summary>"down", "up", "left", "right", or an angle for odd directions (world axes, +y up).</summary>
    public static string Direction(double ax, double ay)
    {
        double deg = Math.Atan2(ay, ax) * 180 / Math.PI; // 0 = right, 90 = up, -90 = down
        if (Math.Abs(deg + 90) < 0.5) return "down";
        if (Math.Abs(deg - 90) < 0.5) return "up";
        if (Math.Abs(deg) < 0.5) return "right";
        if (Math.Abs(Math.Abs(deg) - 180) < 0.5) return "left";
        return string.Format(CultureInfo.InvariantCulture, "toward {0:0.#}° (0° = right, 90° = up)", deg);
    }
}
