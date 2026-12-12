using System;
using System.Collections.Generic;
using SandSim.Core.Harness;

namespace SandSim.Workbench;

/// <summary>
/// Immutable picture of the sim, published by the sim thread. The UI only ever
/// reads snapshots, so it never touches model code and never waits for it.
/// Arrays are fresh per snapshot and never written after publishing.
/// </summary>
public sealed class SimSnapshot
{
    public static readonly SimSnapshot Empty = new();

    /// <summary>Increments with every publish.</summary>
    public long Version { get; init; }
    /// <summary>Increments when a model or scene is (re)loaded, so the UI can reset per-scene state.</summary>
    public int LoadGeneration { get; init; }

    public ModelEntry? Model { get; init; }
    /// <summary>The workbench sim options (SANDSIM_CFG) the loaded model was created with.</summary>
    public SimOptionsApplied ModelOptions { get; init; } = SimOptionsApplied.None;
    public bool HasSim => Model != null;
    public string Name { get; init; } = "";
    public IReadOnlyList<SceneEntry> Scenes { get; init; } = Array.Empty<SceneEntry>();
    public string? CurrentSceneKey { get; init; }
    public string? CurrentSceneId { get; init; }
    public GridInfo Grid { get; init; }
    public double SimTime { get; init; }
    public double SuggestedDt { get; init; }
    public IReadOnlyList<MaterialInfo> Materials { get; init; } = Array.Empty<MaterialInfo>();
    public IReadOnlyList<OverlayKind> SupportedOverlays { get; init; } = Array.Empty<OverlayKind>();
    public IReadOnlyDictionary<OverlayKind, OverlayInfo> OverlayInfos { get; init; } = new Dictionary<OverlayKind, OverlayInfo>();

    /// <summary>Material ids as floats (always captured; used for picking and launcher defaults).</summary>
    public float[] MaterialField { get; init; } = Array.Empty<float>();
    /// <summary>The overlay the UI asked for when this was captured, and its data (null if unsupported).</summary>
    public OverlayKind FieldKind { get; init; }
    public float[]? Field { get; init; }
    /// <summary>Pressure overlay (Pa), captured only while the Game or Phase view is selected (null otherwise / unsupported).</summary>
    public float[]? GasPressureField { get; init; }
    /// <summary>Density overlay, captured only for the Game / Phase views when Pressure is unsupported.</summary>
    public float[]? GasDensityField { get; init; }
    /// <summary>Temperature overlay (K), captured for the Game / Phase views (v2-style material tables decide phase by temperature).</summary>
    public float[]? TemperatureField { get; init; }
    public IReadOnlyList<DebugRect> Rects { get; init; } = Array.Empty<DebugRect>();

    public IReadOnlyList<EventStatus> Events { get; init; } = Array.Empty<EventStatus>();
    public AuditTotals Audit { get; init; }
    /// <summary>Mass per material estimated from the view grid (Material + Density overlays), with the at-load baseline.</summary>
    public MaterialMassReport MaterialMass { get; init; } = MaterialMassReport.Unavailable;
    public IReadOnlyDictionary<string, double> Metrics { get; init; } = new Dictionary<string, double>();
    /// <summary>Rigid bodies the sim reports (empty if it does not implement ReadBodies).</summary>
    public IReadOnlyList<BodyState> Bodies { get; init; } = Array.Empty<BodyState>();
    /// <summary>Components of the loaded scene and their health (empty for sims without components).</summary>
    public IReadOnlyList<ComponentInfo> Components { get; init; } = Array.Empty<ComponentInfo>();
    public IReadOnlyList<ComponentHealth> Health { get; init; } = Array.Empty<ComponentHealth>();
    /// <summary>Brush: the placement PaintPlacement.Auto gives each material (index = position in Materials).</summary>
    public PaintPlacement[] AutoPlacement { get; init; } = Array.Empty<PaintPlacement>();
    /// <summary>View-grid cells (y * Width + x) glowing from a Spark paint (ISimHarness.ReadSparkCells).</summary>
    public int[] SparkCells { get; init; } = Array.Empty<int>();
    /// <summary>Gravity of the loaded scene (from the sim, else the official scene spec); null if unknown.</summary>
    public GravitySpec? Gravity { get; init; }
    public StepResult LastStep { get; init; }
    public double LastStepWallS { get; init; }
    /// <summary>Hardware counters (cache misses etc.) per sim step; <see cref="CounterStatus.Off"/> unless turned on.</summary>
    public CounterStatus Counters { get; init; } = CounterStatus.Off;

    /// <summary>InspectCell of the selected cell, captured on the sim thread.</summary>
    public (int X, int Y)? SelectedCell { get; init; }
    public CellInfo SelectedInfo { get; init; }

    /// <summary>Stored event frame the UI asked to view, if the sim has it.</summary>
    public (int Id, EventFrameWhich Which)? ViewedFrameKey { get; init; }
    public FrameSnapshot? ViewedFrame { get; init; }

    public string? ScenarioName { get; init; }
    public double ScenarioDurationS { get; init; }
    public bool ScenarioFinished { get; init; }

    public bool Playing { get; init; }
    /// <summary>True while the sim thread is running Play to end of event.</summary>
    public bool PlayToEndActive { get; init; }
    /// <summary>A launched event is still Pending or Running.</summary>
    public bool AnyEventActive
    {
        get
        {
            foreach (var e in Events)
                if (SimSession.IsEventActive(e.State)) return true;
            return false;
        }
    }
    public string Status { get; init; } = "";

    public OverlayInfo DescribeOverlay(OverlayKind kind) =>
        OverlayInfos.TryGetValue(kind, out var info) ? info : default;

    public bool TryInspect(int x, int y, out CellInfo info)
    {
        info = SelectedInfo;
        return SelectedCell is { } c && c.X == x && c.Y == y;
    }

    public bool IsSolid(int x, int y)
    {
        int i = y * Grid.Width + x;
        return i >= 0 && i < MaterialField.Length && x >= 0 && x < Grid.Width && MaterialField[i] != 0;
    }
}
