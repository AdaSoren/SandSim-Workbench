using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using SandSim.Core.Harness;

namespace SandSim.Workbench.Animation;

/// <summary>How a video frame between two recorded frames is drawn.</summary>
public enum FrameInterpolation
{
    /// <summary>Show the latest recorded frame at or before the sim time (honest: you see exactly what was recorded).</summary>
    Hold = 0,
    /// <summary>Cross-fade the two recorded frames around the sim time; bodies move smoothly between their recorded positions. Default.</summary>
    Blend = 1,
    /// <summary>Show whichever recorded frame is nearest in sim time.</summary>
    Nearest = 2,
}

/// <summary>Which part of the grid is framed.</summary>
public enum CropMode
{
    /// <summary>The whole view grid.</summary>
    Full = 0,
    /// <summary>The union of the event-frame outlines, predicted projectile paths and changed cells over the clip, plus a margin. Default.</summary>
    Event = 1,
    /// <summary><see cref="AnimationRenderOptions.CropX"/> .. in cells.</summary>
    Manual = 2,
    /// <summary>The bounding box of the ship (non-empty, non-gas cells at the start of the clip) plus a margin, fitted to the output aspect. Whole grid if there is none.</summary>
    Ship = 3,
    /// <summary>The main view's pan and zoom when it was captured, stored as <see cref="AnimationRenderOptions.CropX"/> .. in cells (like manual).</summary>
    View = 4,
    /// <summary>
    /// Moving camera: starts on the whole ship, zooms in (<see cref="AnimationRenderOptions.ZoomCloseness"/> times closer)
    /// following the incoming shot, then tracks the most energetic moving bodies through the impact, and eases back out to
    /// the whole ship once things settle (see <see cref="AnimationClip.Zoom"/>). JSON "zoomToEvent".
    /// </summary>
    ZoomToEvent = 5,
}

/// <summary>What is drawn on top of the cells. Every effect can be switched off.</summary>
public sealed class AnimationEffects
{
    /// <summary>Big rate readout ("x0.001") and sim time, top left.</summary>
    public bool RateReadout { get; set; } = true;
    /// <summary>Dial: log-scale rate gauge with a needle, plus a sweep hand that turns with sim time.</summary>
    public bool Dial { get; set; } = true;
    /// <summary>Scrub bar along the bottom: ticks at equal sim-time steps placed at their video times, so the spacing shows the warp.</summary>
    public bool ScrubBar { get; set; } = true;
    /// <summary>Motion trails for bodies and projectiles and fading streaks for moving cells, scaled by the current rate.</summary>
    public bool Trails { get; set; } = true;
    /// <summary>Trail length in video seconds of "shutter": the trail covers rate × this much sim time.</summary>
    public double TrailShutterS { get; set; } = 0.25;
    /// <summary>Subtle vignette and cool tint while in slow motion (below x1), stronger the slower.</summary>
    public bool SlowMoTint { get; set; } = true;
    /// <summary>0..1 strength of the slow-motion vignette/tint.</summary>
    public double TintStrength { get; set; } = 0.6;
    /// <summary>Title line (spec name, model, scene) at top right.</summary>
    public bool Title { get; set; } = true;
    /// <summary>Event labels and the event-frame outline.</summary>
    public bool EventOutlines { get; set; } = true;
    /// <summary>Body markers with velocity arrows (when the model reports bodies).</summary>
    public bool Bodies { get; set; } = true;
    /// <summary>The workbench's predicted projectile outline.</summary>
    public bool Projectiles { get; set; } = true;
}

public sealed class AnimationRenderOptions
{
    /// <summary>View to render (any overlay, or the workbench Game / Phase views).</summary>
    public OverlayKind Overlay { get; set; } = OverlayKind.Material;
    /// <summary>Game view only: how gas is coloured (heat ramp, or material hue by brightness / by alpha).</summary>
    public GasColourMode GasColour { get; set; } = GasColourMode.Heat;
    public int Width { get; set; } = 1280;
    public int Height { get; set; } = 720;
    /// <summary>Output frames per second: 30 or 60 (anything 1..120 works).</summary>
    public int Fps { get; set; } = 30;
    public FrameInterpolation Interpolation { get; set; } = FrameInterpolation.Blend;
    public CropMode Crop { get; set; } = CropMode.Event;
    /// <summary>Margin around the event crop, as a fraction of the crop size (min 8 cells).</summary>
    public double CropMargin { get; set; } = 0.35;
    /// <summary>Margin around the whole-ship crop, as a fraction of the ship's size (min 8 cells).</summary>
    public double ShipMargin { get; set; } = 0.04;
    /// <summary>
    /// "Zoom closeness" for <see cref="CropMode.ZoomToEvent"/>: how many times closer the close-up is than the whole-ship
    /// shot (close-up height = whole-ship height / this). 1.5 (barely in) .. 20 (very tight); default
    /// <see cref="DefaultZoomCloseness"/>. Specs without it (older ones) get the default.
    /// </summary>
    public double ZoomCloseness { get; set; } = DefaultZoomCloseness;

    public const double DefaultZoomCloseness = 6;
    public const double MinZoomCloseness = 1.5;
    public const double MaxZoomCloseness = 20;

    /// <summary>A closeness clamped to <see cref="MinZoomCloseness"/> .. <see cref="MaxZoomCloseness"/>; NaN, ∞ or ≤ 0 → the default.</summary>
    public static double ClampCloseness(double k) =>
        double.IsFinite(k) && k > 0 ? Math.Clamp(k, MinZoomCloseness, MaxZoomCloseness) : DefaultZoomCloseness;
    public int CropX { get; set; }
    public int CropY { get; set; }
    public int CropW { get; set; }
    public int CropH { get; set; }
    /// <summary>Continuous-overlay colour range; null = the overlay's default range.</summary>
    public double? RangeMin { get; set; }
    public double? RangeMax { get; set; }
    public bool? LogScale { get; set; }
    public AnimationEffects Effects { get; set; } = new();

    /// <summary>
    /// Cells visible in a viewport: the grid is drawn into <paramref name="destX"/>, <paramref name="destY"/>,
    /// <paramref name="destW"/> x <paramref name="destH"/> window pixels (zoom and pan included) and the window shows
    /// 0..<paramref name="viewW"/> x 0..<paramref name="viewH"/>. Clamped to the grid; whole grid if nothing is visible.
    /// </summary>
    public static (int X, int Y, int W, int H) VisibleCells(double destX, double destY, double destW, double destH, double viewW, double viewH, int gridW, int gridH)
    {
        if (!(destW > 0) || !(destH > 0) || gridW <= 0 || gridH <= 0) return (0, 0, Math.Max(1, gridW), Math.Max(1, gridH));
        double cx0 = (0 - destX) / destW * gridW, cx1 = (viewW - destX) / destW * gridW;
        double cy0 = (0 - destY) / destH * gridH, cy1 = (viewH - destY) / destH * gridH;
        int x0 = Math.Clamp((int)Math.Floor(cx0 + 1e-9), 0, gridW - 1), x1 = Math.Clamp((int)Math.Ceiling(cx1 - 1e-9), 1, gridW);
        int y0 = Math.Clamp((int)Math.Floor(cy0 + 1e-9), 0, gridH - 1), y1 = Math.Clamp((int)Math.Ceiling(cy1 - 1e-9), 1, gridH);
        if (x1 <= x0 || y1 <= y0) return (0, 0, gridW, gridH);
        return (x0, y0, x1 - x0, y1 - y0);
    }

    /// <summary>Frame the "current view": <see cref="CropMode.View"/> with the given cell rectangle stored like a manual crop.</summary>
    public void CaptureView((int X, int Y, int W, int H) cells)
    {
        Crop = CropMode.View;
        (CropX, CropY, CropW, CropH) = cells;
    }

    /// <summary>
    /// Parse a crop option: "full", "event", "ship", "zoom" (zoom to event), "x,y,w,h" (manual cells) or "view:x,y,w,h" (a captured view).
    /// Returns false on anything else.
    /// </summary>
    public bool TryApplyCrop(string text)
    {
        string t = text.Trim().ToLowerInvariant();
        switch (t)
        {
            case "full": case "grid": case "whole-grid": Crop = CropMode.Full; return true;
            case "event": case "events": Crop = CropMode.Event; return true;
            case "ship": case "whole-ship": Crop = CropMode.Ship; return true;
            case "zoom": case "zoom-to-event": case "zoomtoevent": case "zoom-event": Crop = CropMode.ZoomToEvent; return true;
        }
        bool view = t.StartsWith("view:", StringComparison.Ordinal);
        var parts = (view ? t[5..] : t).Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != 4) return false;
        var v = new int[4];
        for (int i = 0; i < 4; i++)
            if (!int.TryParse(parts[i], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out v[i])) return false;
        if (v[2] <= 0 || v[3] <= 0) return false;
        Crop = view ? CropMode.View : CropMode.Manual;
        (CropX, CropY, CropW, CropH) = (v[0], v[1], v[2], v[3]);
        return true;
    }
}

public sealed class AnimationOutputOptions
{
    /// <summary>Folder for the PNG sequence and the videos. Empty = &lt;home&gt;/SandSimAnimations/&lt;name&gt;-&lt;timestamp&gt;.</summary>
    public string Folder { get; set; } = "";
    public bool Mp4 { get; set; } = true;
    public bool Gif { get; set; }
    /// <summary>GIF width in pixels (height follows the aspect); GIFs at full HD are huge.</summary>
    public int GifWidth { get; set; } = 640;
    /// <summary>Keep the PNG sequence after the video is made.</summary>
    public bool KeepPngs { get; set; } = true;
    /// <summary>x264 constant rate factor (lower = better, 18 is visually lossless-ish).</summary>
    public int Crf { get; set; } = 18;
    /// <summary>ffmpeg executable. Empty = /usr/bin/ffmpeg if present, else "ffmpeg" on PATH.</summary>
    public string Ffmpeg { get; set; } = "";
}

/// <summary>Settings for the "auto" preset (see <see cref="AnimationPresets.Auto"/>). Stored in the spec so it can be re-applied.</summary>
public sealed class AutoPresetOptions
{
    /// <summary>Rate around each event start (impact). 0.001 = 1 ms of sim per video second.</summary>
    public double SlowRate { get; set; } = 0.001;
    /// <summary>Rate through settling / venting and between events (unless <see cref="TargetDurationS"/> picks it).</summary>
    public double FastRate { get; set; } = 0.1;
    /// <summary>Slow motion starts this long (sim) before each event start.</summary>
    public double SlowLeadS { get; set; } = 0.0005;
    /// <summary>...and stays at the slow rate this long (sim) after it.</summary>
    public double SlowSpanS { get; set; } = 0.002;
    /// <summary>Sim time over which the rate ramps (eased) from slow to fast.</summary>
    public double RampS { get; set; } = 0.01;
    /// <summary>Gaps between events with no event active are crossed in at most this many video seconds (the rate rises above fast if needed). The settling after the last event plays at the fast rate.</summary>
    public double GapVideoS { get; set; } = 0.75;
    /// <summary>
    /// Which events get slow motion: "launched" (default) = the ones you launched (not the secondary impacts a sim spawns
    /// from debris, which on v2 can be dozens); falls back to the first event when none is known. "all" = every chosen event.
    /// </summary>
    public string SlowFor { get; set; } = "launched";
    /// <summary>If &gt; 0, the fast rate is solved so the clip lasts this long (video seconds). 0 = use <see cref="FastRate"/>.</summary>
    public double TargetDurationS { get; set; } = 10;
}

/// <summary>
/// An animation of one event or a series of events: which events (or a sim-time range), the time curve (rate keys),
/// how to render, and where to write. Saved and loaded as JSON (<see cref="Save"/>, <see cref="Load"/>).
/// </summary>
public sealed class AnimationSpec
{
    public const int CurrentVersion = 1;

    public int Version { get; set; } = CurrentVersion;
    public string Name { get; set; } = "event";
    /// <summary>Events to show; empty = every recorded event.</summary>
    public List<int> EventIds { get; set; } = new();
    /// <summary>Explicit sim-time range. Null = from the events: first launch minus <see cref="LeadS"/> to last settle plus <see cref="TailS"/>, clamped to the recording.</summary>
    public double? StartSimS { get; set; }
    public double? EndSimS { get; set; }
    public double LeadS { get; set; } = 0.001;
    public double TailS { get; set; }
    public RateEasing Easing { get; set; } = RateEasing.Smooth;
    /// <summary>Preset that made the keys: "auto", "mover" (fastest mover), "constant", or "manual" (keys edited by hand).</summary>
    public string Preset { get; set; } = "auto";
    public AutoPresetOptions Auto { get; set; } = new();
    /// <summary>Settings for the "mover" preset (rate follows the fastest mover).</summary>
    public MoverPresetOptions Mover { get; set; } = new();
    public List<RateKey> Keys { get; set; } = new();
    public AnimationRenderOptions Render { get; set; } = new();
    public AnimationOutputOptions Output { get; set; } = new();
    /// <summary>Informational: model and scene the recording came from (shown in the title line).</summary>
    public string? Model { get; set; }
    public string? Scene { get; set; }

    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: true) },
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public static AnimationSpec FromJson(string json)
    {
        var spec = JsonSerializer.Deserialize<AnimationSpec>(json, Json) ?? throw new InvalidDataException("Empty animation spec.");
        if (spec.Version > CurrentVersion)
            throw new InvalidDataException($"Animation spec version {spec.Version} is newer than this workbench ({CurrentVersion}).");
        spec.Normalise();
        return spec;
    }

    public void Save(string path)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(path, ToJson());
    }

    public static AnimationSpec Load(string path) => FromJson(File.ReadAllText(path));

    public AnimationSpec Clone() => FromJson(ToJson());

    /// <summary>Clamp what a hand-edited file could get wrong; never throws.</summary>
    public void Normalise()
    {
        Name = string.IsNullOrWhiteSpace(Name) ? "event" : Name.Trim();
        EventIds ??= new();
        Keys ??= new();
        Keys.RemoveAll(k => k == null || !double.IsFinite(k.SimTimeS) || !(k.Rate > 0) || !double.IsFinite(k.Rate));
        foreach (var k in Keys) { k.Rate = Math.Clamp(k.Rate, TimeCurve.MinRate, TimeCurve.MaxRate); if (!(k.HoldS >= 0) || !double.IsFinite(k.HoldS)) k.HoldS = 0; }
        Keys.Sort((a, b) => a.SimTimeS.CompareTo(b.SimTimeS));
        Auto ??= new();
        Mover ??= new();
        Mover.Source = string.IsNullOrWhiteSpace(Mover.Source) ? "auto" : Mover.Source.Trim().ToLowerInvariant();
        if (!(Mover.StillSpeedMs >= 0) || !double.IsFinite(Mover.StillSpeedMs)) Mover.StillSpeedMs = 0; // 0 = automatic
        if (!(Mover.ReferenceSpeedMs >= 0) || !double.IsFinite(Mover.ReferenceSpeedMs)) Mover.ReferenceSpeedMs = 0;
        if (!(Mover.ScreenSpeedMs >= 0) || !double.IsFinite(Mover.ScreenSpeedMs)) Mover.ScreenSpeedMs = 0;
        if (!Enum.IsDefined(Mover.Mapping)) Mover.Mapping = MoverMapping.Log;
        if (!(Mover.RampVideoS >= 0) || !double.IsFinite(Mover.RampVideoS)) Mover.RampVideoS = 0;
        if (!(Mover.TopFraction >= 0) || !double.IsFinite(Mover.TopFraction)) Mover.TopFraction = 0;
        Mover.TopFraction = Math.Min(Mover.TopFraction, 1);
        Mover.MinCells = Math.Max(1, Mover.MinCells);
        if (!(Mover.TargetDurationS >= 0) || !double.IsFinite(Mover.TargetDurationS)) Mover.TargetDurationS = 0;
        Render ??= new();
        Render.Effects ??= new();
        Output ??= new();
        Render.Width = Math.Clamp(Render.Width, 16, 7680) & ~1; // even sizes: yuv420p needs them
        Render.Height = Math.Clamp(Render.Height, 16, 4320) & ~1;
        Render.Fps = Math.Clamp(Render.Fps, 1, 120);
        if (!Enum.IsDefined(Render.Crop)) Render.Crop = CropMode.Event;
        if (!(Render.ShipMargin >= 0) || !double.IsFinite(Render.ShipMargin)) Render.ShipMargin = 0.04;
        Render.ZoomCloseness = AnimationRenderOptions.ClampCloseness(Render.ZoomCloseness);
        if (!(LeadS >= 0)) LeadS = 0;
        if (!(TailS >= 0)) TailS = 0;
    }

    /// <summary>The curve for a resolved range.</summary>
    public TimeCurve BuildCurve(double startSimS, double endSimS) => new(startSimS, endSimS, Keys, Easing);

    /// <summary>Folder to export into (the configured one, or a fresh default under the home folder).</summary>
    public string ResolveOutputFolder(DateTime now)
    {
        if (!string.IsNullOrWhiteSpace(Output.Folder)) return Output.Folder;
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(home)) home = Path.GetTempPath();
        return Path.Combine(home, "SandSimAnimations", $"{SafeFileName(Name)}-{now:yyyyMMdd-HHmmss}");
    }

    public static string SafeFileName(string s)
    {
        var bad = Path.GetInvalidFileNameChars();
        var chars = s.Select(c => bad.Contains(c) || char.IsWhiteSpace(c) ? '-' : c).ToArray();
        string r = new string(chars).Trim('-');
        return r.Length == 0 ? "animation" : r;
    }
}
