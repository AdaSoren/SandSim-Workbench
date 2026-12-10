using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SandSim.Core.Harness;

namespace SandSim.Workbench.Animation;

/// <summary>Live progress of an export (written by the export task, read by the UI).</summary>
public sealed class ExportProgress
{
    private volatile string _phase = "idle";
    private int _done, _total;
    public string Phase { get => _phase; set => _phase = value; }
    public int Done => Volatile.Read(ref _done);
    public int Total { get => Volatile.Read(ref _total); set => Volatile.Write(ref _total, value); }
    internal void Tick() => Interlocked.Increment(ref _done);
    internal void Reset(int total) { Volatile.Write(ref _done, 0); Total = total; }
    public double Fraction => Total > 0 ? Math.Clamp((double)Done / Total, 0, 1) : 0;
}

public sealed class ExportResult
{
    public string Folder { get; init; } = "";
    public string FramesFolder { get; init; } = "";
    public int FrameCount { get; init; }
    public double DurationS { get; init; }
    public string? Mp4Path { get; set; }
    public string? GifPath { get; set; }
    public List<string> Problems { get; } = new();
    public bool Cancelled { get; set; }
    public TimeSpan Elapsed { get; set; }
    public bool Ok => !Cancelled && Problems.Count == 0;
    public override string ToString() =>
        Cancelled ? "Export cancelled." :
        $"{FrameCount} frames ({DurationS:0.0} s) in {Folder}" + (Mp4Path != null ? $"; MP4 {Path.GetFileName(Mp4Path)}" : "") + (GifPath != null ? $"; GIF {Path.GetFileName(GifPath)}" : "")
        + (Problems.Count > 0 ? "; problems: " + string.Join("; ", Problems) : "") + $" ({Elapsed.TotalSeconds:0.0} s)";
}

/// <summary>
/// Renders every output frame of a clip offscreen (<see cref="AnimationRenderer"/>, so overlays are included) to a PNG
/// sequence, then encodes MP4 (libx264, yuv420p) and optionally GIF with ffmpeg. Also writes the spec and a per-frame
/// timing table (video time, sim time, rate, recorded frames used) next to the video.
/// </summary>
public static class AnimationExporter
{
    public const string FramePattern = "frame_%05d.png";

    public static string FrameFileName(int i) => $"frame_{i:00000}.png";

    /// <summary>ffmpeg to use: the configured one, else /usr/bin/ffmpeg if present, else "ffmpeg" from PATH.</summary>
    public static string ResolveFfmpeg(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured)) return configured;
        return File.Exists("/usr/bin/ffmpeg") ? "/usr/bin/ffmpeg" : "ffmpeg";
    }

    public static Task<ExportResult> RunAsync(AnimationClip clip, IReadOnlyList<MaterialInfo> materials, MaterialPhaseTable? phases,
        string folder, ExportProgress progress, CancellationToken ct = default) =>
        Task.Run(() => Run(clip, materials, phases, folder, progress, ct), CancellationToken.None);

    public static ExportResult Run(AnimationClip clip, IReadOnlyList<MaterialInfo> materials, MaterialPhaseTable? phases,
        string folder, ExportProgress? progress = null, CancellationToken ct = default)
    {
        progress ??= new ExportProgress();
        var wall = Stopwatch.StartNew();
        var spec = clip.Spec;
        var r = spec.Render;
        int fps = Math.Clamp(r.Fps, 1, 120);
        int n = clip.Curve.FrameCount(fps);
        string frames = Path.Combine(folder, "frames");
        Directory.CreateDirectory(frames);
        foreach (var old in Directory.EnumerateFiles(frames, "frame_*.png")) File.Delete(old);
        var result = new ExportResult { Folder = folder, FramesFolder = frames, FrameCount = n, DurationS = clip.Curve.DurationS };

        spec.Save(Path.Combine(folder, "animation.json"));
        WriteTiming(clip, fps, n, Path.Combine(folder, "timing.csv"));

        clip.CropRect(); // computed once here, before the workers share the clip
        progress.Phase = "rendering frames";
        progress.Reset(n);
        int workers = Math.Clamp(Environment.ProcessorCount - 1, 1, 6);
        int chunk = (n + workers - 1) / workers;
        try
        {
            Parallel.For(0, workers, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = workers }, w =>
            {
                var renderer = new AnimationRenderer(clip, materials, phases);
                var canvas = new Canvas(r.Width, r.Height);
                int from = w * chunk, to = Math.Min(n, from + chunk);
                for (int i = from; i < to; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    renderer.Render(i / (double)fps, canvas);
                    PngEncoder.Write(Path.Combine(frames, FrameFileName(i)), canvas.Pixels, canvas.Width, canvas.Height);
                    progress.Tick();
                }
            });
        }
        catch (OperationCanceledException)
        {
            result.Cancelled = true;
            progress.Phase = "cancelled";
            result.Elapsed = wall.Elapsed;
            return result;
        }

        string ffmpeg = ResolveFfmpeg(spec.Output.Ffmpeg);
        string baseName = AnimationSpec.SafeFileName(spec.Name);
        if (spec.Output.Mp4)
        {
            progress.Phase = "encoding MP4";
            string mp4 = Path.Combine(folder, baseName + ".mp4");
            var err = RunFfmpeg(ffmpeg, folder, ct,
                "-y", "-hide_banner", "-loglevel", "error", "-framerate", fps.ToString(CultureInfo.InvariantCulture),
                "-i", Path.Combine("frames", FramePattern), "-c:v", "libx264", "-pix_fmt", "yuv420p",
                "-crf", Math.Clamp(spec.Output.Crf, 0, 51).ToString(CultureInfo.InvariantCulture), "-preset", "medium",
                "-movflags", "+faststart", mp4);
            if (err == null) result.Mp4Path = mp4; else result.Problems.Add("MP4: " + err);
        }
        if (spec.Output.Gif && !ct.IsCancellationRequested)
        {
            progress.Phase = "encoding GIF";
            string gif = Path.Combine(folder, baseName + ".gif");
            int gw = Math.Clamp(spec.Output.GifWidth, 64, r.Width) & ~1;
            int gfps = Math.Min(fps, 25);
            var err = RunFfmpeg(ffmpeg, folder, ct,
                "-y", "-hide_banner", "-loglevel", "error", "-framerate", fps.ToString(CultureInfo.InvariantCulture),
                "-i", Path.Combine("frames", FramePattern),
                "-vf", $"fps={gfps},scale={gw}:-1:flags=lanczos,split[s0][s1];[s0]palettegen=stats_mode=diff[p];[s1][p]paletteuse=dither=bayer:bayer_scale=4",
                gif);
            if (err == null) result.GifPath = gif; else result.Problems.Add("GIF: " + err);
        }
        if (ct.IsCancellationRequested) result.Cancelled = true;
        if (!spec.Output.KeepPngs && (result.Mp4Path != null || result.GifPath != null) && !result.Cancelled)
        {
            try { Directory.Delete(frames, recursive: true); }
            catch (Exception e) { result.Problems.Add("could not delete PNGs: " + e.Message); }
        }
        progress.Phase = result.Cancelled ? "cancelled" : result.Problems.Count > 0 ? "finished with problems" : "done";
        result.Elapsed = wall.Elapsed;
        return result;
    }

    /// <summary>
    /// A/B comparison video: both clips rendered at the same video time, side by side (each half
    /// <paramref name="halfW"/> × <paramref name="halfH"/>), with a label strip above each half. Frames go to
    /// &lt;folder&gt;/ab-frames, the video to &lt;folder&gt;/&lt;name&gt;.mp4. If the clips differ in length, the shorter one holds
    /// its last frame (the strip says "ended"). Labels are drawn with the canvas font, so ffmpeg needs no drawtext.
    /// </summary>
    public static ExportResult RunSideBySide(AnimationClip a, string labelA, AnimationClip b, string labelB,
        IReadOnlyList<MaterialInfo> materials, MaterialPhaseTable? phases, string folder, string name, int halfW = 960, int halfH = 540,
        ExportProgress? progress = null, CancellationToken ct = default)
    {
        progress ??= new ExportProgress();
        var wall = Stopwatch.StartNew();
        halfW &= ~1; halfH &= ~1;
        const int strip = 40;
        int fps = Math.Clamp(a.Spec.Render.Fps, 1, 120);
        int n = Math.Max(a.Curve.FrameCount(fps), b.Curve.FrameCount(fps));
        string frames = Path.Combine(folder, "ab-frames");
        Directory.CreateDirectory(frames);
        foreach (var old in Directory.EnumerateFiles(frames, "frame_*.png")) File.Delete(old);
        var result = new ExportResult { Folder = folder, FramesFolder = frames, FrameCount = n, DurationS = n / (double)fps };
        a.CropRect(); b.CropRect();
        progress.Phase = "rendering A/B frames";
        progress.Reset(n);
        int workers = Math.Clamp(Environment.ProcessorCount - 1, 1, 6);
        int chunk = (n + workers - 1) / workers;
        Parallel.For(0, workers, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = workers }, w =>
        {
            var ra = new AnimationRenderer(a, materials, phases);
            var rb = new AnimationRenderer(b, materials, phases);
            var ca = new Canvas(halfW, halfH);
            var cb = new Canvas(halfW, halfH);
            var full = new Canvas(2 * halfW, halfH + strip);
            int from = w * chunk, to = Math.Min(n, from + chunk);
            for (int i = from; i < to; i++)
            {
                double v = i / (double)fps;
                ra.Render(Math.Min(v, a.Curve.DurationS), ca);
                rb.Render(Math.Min(v, b.Curve.DurationS), cb);
                full.Clear(new Rgb(12, 12, 16));
                for (int y = 0; y < halfH; y++)
                    for (int x = 0; x < halfW; x++)
                    {
                        full.Set(x, y + strip, ca.Get(x, y));
                        full.Set(x + halfW, y + strip, cb.Get(x, y));
                    }
                full.FillRect(halfW - 1, 0, halfW + 1, halfH + strip, new Rgb(200, 200, 210));
                Label(full, 0, labelA, v > a.Curve.DurationS + 1e-9);
                Label(full, halfW, labelB, v > b.Curve.DurationS + 1e-9);
                PngEncoder.Write(Path.Combine(frames, FrameFileName(i)), full.Pixels, full.Width, full.Height);
                progress.Tick();
            }

            void Label(Canvas c, int x0, string text, bool ended)
            {
                string s = ended ? text + "  (ended)" : text;
                int scale = 3;
                int tw = Canvas.TextWidth(s, scale);
                c.Text(x0 + (halfW - tw) / 2.0, (strip - Canvas.TextHeight(scale)) / 2.0, s, scale, new Rgb(240, 240, 250));
            }
        });
        string ffmpeg = ResolveFfmpeg(a.Spec.Output.Ffmpeg);
        string mp4 = Path.Combine(folder, AnimationSpec.SafeFileName(name) + ".mp4");
        progress.Phase = "encoding A/B MP4";
        var err = RunFfmpeg(ffmpeg, folder, ct,
            "-y", "-hide_banner", "-loglevel", "error", "-framerate", fps.ToString(CultureInfo.InvariantCulture),
            "-i", Path.Combine("ab-frames", FramePattern), "-c:v", "libx264", "-pix_fmt", "yuv420p",
            "-crf", Math.Clamp(a.Spec.Output.Crf, 0, 51).ToString(CultureInfo.InvariantCulture), "-preset", "medium",
            "-movflags", "+faststart", mp4);
        if (err == null) result.Mp4Path = mp4; else result.Problems.Add("MP4: " + err);
        progress.Phase = result.Problems.Count > 0 ? "finished with problems" : "done";
        result.Elapsed = wall.Elapsed;
        return result;
    }

    /// <summary>Per-frame table: frame, video_s, sim_s, rate, holding, recorded frame A/B and blend weight.</summary>
    public static void WriteTiming(AnimationClip clip, int fps, int n, string path)
    {
        var sb = new StringBuilder("frame,video_s,sim_s,rate,holding,recorded_a,recorded_b,blend\n");
        var ci = CultureInfo.InvariantCulture;
        for (int i = 0; i < n; i++)
        {
            double v = i / (double)fps;
            double t = clip.Curve.SimTimeAt(v);
            bool hold = clip.Curve.IsHolding(v);
            double rate = hold ? 0 : clip.Curve.RateAt(t);
            var s = clip.Sample(t);
            sb.Append(i).Append(',').Append(v.ToString("0.####", ci)).Append(',').Append(t.ToString("R", ci)).Append(',')
              .Append(rate.ToString("G6", ci)).Append(',').Append(hold ? 1 : 0).Append(',').Append(s.A).Append(',').Append(s.B).Append(',')
              .Append(s.Alpha.ToString("0.###", ci)).Append('\n');
        }
        File.WriteAllText(path, sb.ToString());
    }

    /// <summary>Run ffmpeg in <paramref name="workDir"/>. Returns null on success, else a short error.</summary>
    public static string? RunFfmpeg(string ffmpeg, string workDir, CancellationToken ct, params string[] args)
    {
        var psi = new ProcessStartInfo(ffmpeg)
        {
            WorkingDirectory = workDir,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Process? p;
        try { p = Process.Start(psi); }
        catch (Exception e) { return $"could not start {ffmpeg}: {e.Message}"; }
        if (p == null) return $"could not start {ffmpeg}";
        using (p)
        {
            var stderr = p.StandardError.ReadToEndAsync();
            var stdout = p.StandardOutput.ReadToEndAsync();
            while (!p.WaitForExit(200))
            {
                if (ct.IsCancellationRequested)
                {
                    try { p.Kill(entireProcessTree: true); } catch { }
                    return "cancelled";
                }
            }
            p.WaitForExit();
            if (p.ExitCode == 0) return null;
            string e = stderr.Result.Trim();
            if (e.Length > 400) e = e[^400..];
            return $"ffmpeg exit {p.ExitCode}: {e}";
        }
    }
}
