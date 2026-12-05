using System;
using System.Collections.Generic;

namespace SandSim.Core.Harness;

/// <summary>
/// The small, sim-agnostic surface the testing tools (SandSim.App viewer,
/// SandSim.Runner, harness tests) drive. Each model's sim implements this in
/// an adapter. The adapter may extend the interface (new overlays, new
/// metrics) but must not break existing members.
///
/// Rules of the contract:
/// - All units SI. Coordinates and array layout are described in HarnessTypes.cs.
/// - Flat arrays are row-major, Width * Height, top-left origin.
/// - Materials are referred to by id and name only (see MaterialInfo); the sim
///   owns its own material properties and materials file schema.
/// - Paint ops and event sources are external inputs. Their mass and energy
///   must be added to AuditTotals.Injected*, so the tools can tell a real
///   input from energy the sim created by mistake.
/// - Methods are called from one thread, between steps.
/// </summary>
public interface ISimHarness : IDisposable
{
    /// <summary>Short name of the sim, e.g. "stub".</summary>
    string Name { get; }

    IReadOnlyList<SceneInfo> Scenes { get; }

    /// <summary>Load (or reload) a scene by id. Resets sim time to 0 and the audit.</summary>
    void LoadScene(string sceneId);

    /// <summary>Id of the loaded scene, or null.</summary>
    string? CurrentSceneId { get; }

    /// <summary>View-grid geometry of the loaded scene.</summary>
    GridInfo Grid { get; }

    /// <summary>Shared sim-time axis, seconds since the scene was loaded.</summary>
    double SimTime { get; }

    /// <summary>A sensible outer step for tools to request (e.g. the slow-layer dt). Seconds.</summary>
    double SuggestedDt { get; }

    /// <summary>
    /// Advance sim time by <paramref name="dt"/> seconds. The sim takes whatever
    /// internal sub-steps it needs (CFL, slow layer) and should land on
    /// SimTime + dt.
    /// </summary>
    StepResult Step(double dt);

    /// <summary>Material ids, names and display colours. Id 0 should be vacuum.</summary>
    IReadOnlyList<MaterialInfo> Materials { get; }

    IReadOnlyList<OverlayKind> SupportedOverlays { get; }

    OverlayInfo DescribeOverlay(OverlayKind kind);

    /// <summary>
    /// Copy one overlay into <paramref name="dest"/> (length Grid.CellCount).
    /// Categorical overlays write integer ids as floats. Returns false if the
    /// overlay is not supported. ChunkDebug writes the material ids.
    /// </summary>
    bool ReadOverlay(OverlayKind kind, Span<float> dest);

    /// <summary>Append chunk, dirty-rect and event-frame outlines (view-grid cells).</summary>
    void ReadDebugRects(List<DebugRect> dest);

    /// <summary>Everything about one view-grid cell.</summary>
    CellInfo InspectCell(int x, int y);

    /// <summary>Apply a brush edit. Returns the number of cells changed.</summary>
    int Paint(in PaintOp op);

    /// <summary>
    /// Launch an event now (at SimTime). Returns false with a reason if the
    /// sim cannot (yet) handle that kind of spec. The spec is plain data; see
    /// EventSpecs.cs and EventGeometry.cs for how to read it.
    /// </summary>
    bool TryLaunchEvent(EventSpec spec, out int eventId, out string? error);

    /// <summary>All events launched since the scene was loaded.</summary>
    IReadOnlyList<EventStatus> Events { get; }

    /// <summary>
    /// The stored first or last frame of an event rendered as overlays, or
    /// null if the sim has not stored it (yet).
    /// </summary>
    FrameSnapshot? GetEventFrame(int eventId, EventFrameWhich which);

    /// <summary>Current conservation audit totals.</summary>
    AuditTotals ReadAudit();

    /// <summary>
    /// Optional extra numeric metrics for the runner CSV (e.g. max temperature,
    /// vaporised mass, broken bonds, rigid bodies). Keys should be stable
    /// snake_case names. May add nothing.
    /// </summary>
    void ReadMetrics(IDictionary<string, double> dest);
}

/// <summary>An event's first or last frame as overlay arrays on the view grid.</summary>
public sealed class FrameSnapshot
{
    public FrameSnapshot(double simTime, GridInfo grid)
    {
        SimTime = simTime;
        Grid = grid;
    }

    public double SimTime { get; }
    public GridInfo Grid { get; }

    /// <summary>Overlay arrays (length Grid.CellCount each). Include at least Material.</summary>
    public Dictionary<OverlayKind, float[]> Overlays { get; } = new();

    /// <summary>Optional outlines (event window, chunks) at that time.</summary>
    public List<DebugRect> Rects { get; } = new();

    /// <summary>Capture every supported overlay of a harness right now.</summary>
    public static FrameSnapshot Capture(ISimHarness sim)
    {
        var snap = new FrameSnapshot(sim.SimTime, sim.Grid);
        foreach (OverlayKind kind in sim.SupportedOverlays)
        {
            if (kind == OverlayKind.ChunkDebug)
                continue;
            var data = new float[sim.Grid.CellCount];
            if (sim.ReadOverlay(kind, data))
                snap.Overlays[kind] = data;
        }
        sim.ReadDebugRects(snap.Rects);
        return snap;
    }
}
