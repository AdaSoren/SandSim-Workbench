using System;
using System.Linq;
using System.Runtime.InteropServices;
using ImGuiNET;
using SandSim.Workbench;
using SandSim.Workbench.Animation;
using SDL3;

namespace SandSim.App;

using SandSim.Core.Harness;

// Dev / CI hook: SANDSIM_APP_SHOT=<file.png> (or --shot <file.png>) reads the rendered window back after a short scripted run and exits.
// SANDSIM_APP_SHOT_SCRIPT=anim (default) launches a laser pulse on the loaded scene, plays it to the end, opens the
// Animation window at 40 % of the clip, then saves the screenshot. Used to check the UI under Xvfb; not for users.
public sealed partial class SimWindow
{
    private string? _shotPath = Environment.GetEnvironmentVariable("SANDSIM_APP_SHOT");

    /// <summary>Same as SANDSIM_APP_SHOT (the app's --shot FILE argument).</summary>
    public string? ShotPath { get => _shotPath; set => _shotPath = value; }
    /// <summary>Time-curve preset the scripted run selects in the Animation window (the app's --shot-preset), null = leave as is.</summary>
    public string? ShotPreset { get; set; }
    private int _shotFrame;
    private int _shotStage;
    private bool _shotNow;

    // SANDSIM_APP_SHOT_SCRIPT=package with SANDSIM_APP_SHOT_PACKAGE=<file.sandpack> [SANDSIM_APP_SHOT_FRAME=N]: load the
    // package through Load package..., scrub to frame N (default: the last), open the Animation window, screenshot, and
    // report whether the live sim's time and timeline changed (they must not).
    // SANDSIM_APP_SHOT_SAVE=<file.sandpack> with the anim script: Save package... after the run, before the screenshot.
    private string _shotScript = Environment.GetEnvironmentVariable("SANDSIM_APP_SHOT_SCRIPT") ?? "anim";
    private string? _shotSave = Environment.GetEnvironmentVariable("SANDSIM_APP_SHOT_SAVE");
    private string? _shotPackage = Environment.GetEnvironmentVariable("SANDSIM_APP_SHOT_PACKAGE");
    private int? _shotPkgFrame = int.TryParse(Environment.GetEnvironmentVariable("SANDSIM_APP_SHOT_FRAME"), out int sf) ? sf : null;

    /// <summary>--shot-script: anim (default), package, or options (Gas options panel, see SimWindow.SimOptions.cs).</summary>
    public string ShotScriptName { get => _shotScript; set => _shotScript = value; }
    /// <summary>--shot-save: Save package... to this file during the anim script.</summary>
    public string? ShotSave { get => _shotSave; set => _shotSave = value; }
    /// <summary>--shot-package: run the package script on this file instead of the anim script.</summary>
    public string? ShotPackage { get => _shotPackage; set { _shotPackage = value; if (value != null) _shotScript = "package"; } }
    /// <summary>--shot-frame: package frame to show (default the last).</summary>
    public int? ShotFrame { get => _shotPkgFrame; set => _shotPkgFrame = value; }
    /// <summary>--shot-gas: with --shot-package, switch the main view to Game with this gas colour mode.</summary>
    public GasColourMode? ShotGas { get => _shotGas; set => _shotGas = value; }
    private GasColourMode? _shotGas;
    private double _shotLiveT;
    private int _shotLiveFrames;

    private void ShotScriptPackage()
    {
        switch (_shotStage)
        {
            case 0 when _shotFrame > 10 && _sim.HasSim && _session.Busy == null && _session.PendingRequests == 0:
                _shotLiveT = _sim.SimTime;
                _shotLiveFrames = _session.Timeline.Published.Length;
                _pkgPath = _shotPackage ?? _pkgPath;
                StartLoadPackage();
                _shotStage = 1;
                _shotFrame = 0;
                break;
            case 1 when _pkg != null:
            {
                int n = TimelineFrames.Length;
                _timelineIndex = _shotPkgFrame is int f ? Math.Clamp(f, 0, n - 1) : n - 1;
                if (_shotGas is GasColourMode gm) { _overlay = OverlayKind.Game; _gasColour = gm; }
                _showAnimation = true;
                _shotStage = 2;
                _shotFrame = 0;
                break;
            }
            case 1 when _pkgLoad == null && _pkg == null && _shotFrame > 5:
                Console.Error.WriteLine("SANDSIM_APP_SHOT: package did not load: " + _pkgMessage);
                _shotNow = true;
                _shotStage = 3;
                break;
            case 2 when _shotFrame > 40:
                Console.WriteLine($"SANDSIM_APP_SHOT: package frame {_timelineIndex}/{TimelineFrames.Length - 1} t = {TimelineFrames[_timelineIndex].SimTime:R} s {TimelineFrames[_timelineIndex].KindLabel}; " +
                                  $"live sim t {_shotLiveT:R} -> {_sim.SimTime:R} s, live timeline {_shotLiveFrames} -> {_session.Timeline.Published.Length} frames " +
                                  $"({(_sim.SimTime == _shotLiveT && _session.Timeline.Published.Length == _shotLiveFrames ? "unchanged" : "CHANGED")}); {_pkgMessage}");
                _shotNow = true;
                _shotStage = 3;
                break;
        }
    }

    private void ShotScript()
    {
        if (_shotPath == null) return;
        _shotFrame++;
        if (_shotScript == "package") { ShotScriptPackage(); return; }
        if (_shotScript == "options") { ShotScriptOptions(); return; }
        switch (_shotStage)
        {
            case 0 when _shotFrame > 10 && _sim.HasSim && _session.Busy == null && _session.PendingRequests == 0:
            {
                var g = _sim.Grid;
                var spec = new LaserSpec
                {
                    Name = "pulse",
                    OriginXM = g.OriginXM + g.WidthM * 0.1,
                    OriginYM = g.OriginYM + g.HeightM * 0.5,
                    DirectionDeg = 0,
                    PowerW = 1e5,
                    BeamWidthM = Math.Max(0.01, g.CellSizeM * 2),
                    PulseDurationS = 0.02,
                };
                _adaptiveOn = true;
                _recordAfterS = 0.02;
                _ = _session.Launch(spec).ContinueWith(_ => _session.PlayToEndOfEvent(1));
                _shotStage = 1;
                _shotFrame = 0;
                break;
            }
            case 1 when _shotFrame > 20 && !_sim.AnyEventActive && !_session.PlayToEndActive && _session.Busy == null && TimelineFrames.Length > 3:
                _showAnimation = true;
                _anim.Name = "ui-check";
                if (ShotPreset != null) { _anim.Preset = ShotPreset; _animPresetChosen = true; }
                MarkAnim();
                _shotStage = 2;
                _shotFrame = 0;
                break;
            case 2 when _shotFrame == 5:
                if (_animClip != null) _animVideoT = _animClip.Curve.DurationS * 0.4;
                if (_shotSave != null) { _pkgPath = _shotSave; StartSavePackage(); }
                break;
            case 2 when _shotFrame > 30 && !PackageBusy:
                _shotNow = true;
                _shotStage = 3;
                break;
            case 0 or 1 when _shotFrame > 3000:
                Console.Error.WriteLine("SANDSIM_APP_SHOT: timed out waiting for the scripted run; saving what is on screen.");
                _shotNow = true;
                _shotStage = 3;
                break;
        }
    }

    public override void EndFrame()
    {
        ImGui.EndFrame();
        ImGui.Render();
        ImGuiRenderer.RenderDrawData(ImGui.GetDrawData());
        if (_shotNow && _shotPath != null)
        {
            _shotNow = false;
            try
            {
                SaveWindowPng(_shotPath);
                Console.WriteLine("SANDSIM_APP_SHOT: wrote " + _shotPath + "; " + _animMessage + (_pkgMessage.Length > 0 ? "; " + _pkgMessage : ""));
            }
            catch (Exception e) { Console.Error.WriteLine("SANDSIM_APP_SHOT failed: " + e.Message); }
            IsAlive = false;
        }
        SDL.RenderPresent(Renderer);
    }

    /// <summary>Read the rendered window back (before present) and save it as PNG.</summary>
    private void SaveWindowPng(string path)
    {
        nint surf = SDL.RenderReadPixels(Renderer, null);
        if (surf == 0) throw new InvalidOperationException("RenderReadPixels: " + SDL.GetError());
        nint conv = SDL.ConvertSurface(surf, SDL.PixelFormat.ABGR8888);
        SDL.DestroySurface(surf);
        if (conv == 0) throw new InvalidOperationException("ConvertSurface: " + SDL.GetError());
        try
        {
            var s = Marshal.PtrToStructure<SDL.Surface>(conv);
            int w = s.Width, h = s.Height;
            var rgba = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
                Marshal.Copy(s.Pixels + y * s.Pitch, rgba, y * w * 4, w * 4);
            for (int i = 3; i < rgba.Length; i += 4) rgba[i] = 255;
            var dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);
            PngEncoder.Write(path, rgba, w, h, System.IO.Compression.CompressionLevel.Optimal);
        }
        finally { SDL.DestroySurface(conv); }
    }
}
