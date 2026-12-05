using System;
using System.Numerics;
using ImGuiNET;
using SandSim.Core;
using Sdl3ImGui;
using SDL3;

namespace SandSim.App;

/// <summary>
/// Grok Build's original viewer (model/grok-build, ed9ad45), kept unchanged apart from the class
/// name. Run with `--legacy`. Host window: blits a CPU framebuffer to the screen and shows an empty
/// ImGui control panel. Simulation logic belongs in <c>SandSim.Core</c>.
/// </summary>
public sealed class LegacySimWindow : SDL3Window
{
    // Placeholder overlay names from architecture-2d.md §8. Wiring them up is
    // part of the sim / viewer work, not this starter.
    private static readonly string[] OverlayNames =
    {
        "Material",
        "Temperature",
        "Pressure",
        "Stress / damage",
        "Velocity",
        "Vacuum vs gas",
        "Event-frame",
        "Component damage",
    };

    private World _world;
    private Scenes.ShipLayout _layout;
    private SlowLayer _slow = null!;
    private string? _auditError;
    private SimFramebuffer _framebuffer;
    private readonly ViewportTexture _viewport;

    private bool _playing;
    private int _overlayIndex;
    private int _gravityIndex;
    private static readonly string[] GravityNames = { "Down (9.81 m/s²)", "Off (zero-G)", "Toward ship centre" };
    private int _stepCount;
    private bool _stepRequested;
    private CellularAutomaton.StepStats _lastStats;

    public LegacySimWindow()
        : base("SandSim", 1280, 720)
    {
        _world = Scenes.PressurisedShip(out _layout);
        _framebuffer = new SimFramebuffer(_world.WidthInCells, _world.HeightInCells);
        _slow = new SlowLayer(_world);
        _viewport = new ViewportTexture(Renderer);
        Redraw();
    }

    public override void Update()
    {
        if (!_playing && !_stepRequested)
            return;
        _stepRequested = false;
        _lastStats = CellularAutomaton.Step(_world);
        try
        {
            _slow.Step();
        }
        catch (ConservationViolationException ex)
        {
            _auditError = ex.Message;
            _playing = false;
        }
        Redraw();
    }

    public override void Render()
    {
        _viewport.BlitToWindow(Width, Height);
        DrawControlPanel();
    }

    public override void HandleEvent(SDL.Event ev)
    {
        if (ImGui.GetIO().WantCaptureKeyboard)
            return;

        if ((SDL.EventType)ev.Type != SDL.EventType.KeyDown || ev.Key.Repeat)
            return;

        if (ev.Key.Key == SDL.Keycode.Space)
            _playing = !_playing;
        else if (ev.Key.Key == SDL.Keycode.Period)
            RequestStep();
    }

    public override void Dispose()
    {
        _viewport.Dispose();
        base.Dispose();
    }

    private void DrawControlPanel()
    {
        ImGui.SetNextWindowPos(new Vector2(16, 16), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new Vector2(340, 260), ImGuiCond.FirstUseEver);
        if (!ImGui.Begin("Controls"))
        {
            ImGui.End();
            return;
        }

        if (ImGui.Button("Play"))
            _playing = true;
        ImGui.SameLine();
        if (ImGui.Button("Pause"))
            _playing = false;
        ImGui.SameLine();
        if (ImGui.Button("Step"))
            RequestStep();

        ImGui.SameLine();
        if (ImGui.Button("Reset"))
            ResetScene();

        ImGui.SameLine();
        if (ImGui.Button("Punch hole"))
            PunchHole();

        ImGui.Separator();
        if (ImGui.Combo("Gravity", ref _gravityIndex, GravityNames, GravityNames.Length))
            ApplyGravity();
        if (ImGui.Combo("Overlay", ref _overlayIndex, OverlayNames, OverlayNames.Length))
            Redraw();

        ImGui.Separator();
        ImGui.Text($"State: {(_playing ? "playing" : "paused")}");
        ImGui.Text($"Framebuffer: {_framebuffer.Width}×{_framebuffer.Height}");
        ImGui.Text($"Overlay: {OverlayNames[_overlayIndex]} (drawn: Material, Temperature, Pressure, Vacuum vs gas)");
        ImGui.Text($"Steps requested: {_stepCount}");
        ImGui.Text($"Tick: {_world.Tick}  awake chunks: {_world.AwakeChunkCount}/{_world.Chunks.Count}");
        ImGui.Text($"Slow layer: t = {_slow.Time:F1} s (dt {_slow.Dt} s), mass {_slow.LastTotals.Mass:F2} kg, energy {_slow.LastTotals.Energy:E4} J");
        if (_auditError != null)
            ImGui.TextColored(new Vector4(1, 0.3f, 0.3f, 1), "Audit: " + _auditError);
        ImGui.Text($"Last step: visited {_lastStats.CellsVisited} cells, {_lastStats.Moves} moves");
        ImGui.TextWrapped("Scene: sealed ship (wall shell, sand, vacuum).");
        ImGui.TextDisabled("Space: play/pause    .: step");

        ImGui.End();
    }

    private void RequestStep()
    {
        _stepCount++;
        _stepRequested = true;
        _playing = false;
    }

    private void ResetScene()
    {
        _world = Scenes.PressurisedShip(out _layout);
        _slow = new SlowLayer(_world);
        _auditError = null;
        ApplyGravity();
        Redraw();
    }

    /// <summary>Opens a hole in the right hull wall; the scene edge becomes open space.</summary>
    private void PunchHole()
    {
        _world.Edge = SceneEdge.OpenToVacuum;
        for (int y = 88; y < 112; y++)
            for (int x = _layout.X1 - _layout.Thickness; x < _layout.X1; x++)
                _world.SetCell(x, y, MaterialIds.Vacuum);
        Redraw();
    }

    private void ApplyGravity()
    {
        double cs = _world.BaseCellSize;
        _world.Gravity = _gravityIndex switch
        {
            1 => GravityField.None,
            2 => GravityField.TowardPoint(
                new Vector2((float)((_layout.X0 + _layout.X1) * 0.5 * cs), (float)((_layout.Y0 + _layout.Y1) * 0.5 * cs)), 50f),
            _ => GravityField.Down(),
        };
        _world.MarkDirtyRect(0, 0, _world.WidthInCells - 1, _world.HeightInCells - 1);
    }

    private void Redraw()
    {
        OverlayRenderer.Render(_world, _framebuffer, (OverlayKind)_overlayIndex);
        _viewport.Upload(_framebuffer);
    }
}
