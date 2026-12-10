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

    private void ShotScript()
    {
        if (_shotPath == null) return;
        _shotFrame++;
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
                break;
            case 2 when _shotFrame > 30:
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
                Console.WriteLine("SANDSIM_APP_SHOT: wrote " + _shotPath + "; " + _animMessage);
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
