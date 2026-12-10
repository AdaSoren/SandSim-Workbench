using System;
using System.IO;
using System.Linq;
using SandSim.Core.Harness;
using SandSim.Core.Harness.Stub;
using SandSim.Workbench;
using SandSim.Workbench.Animation;
using Xunit;

namespace SandSim.Workbench.Tests;

/// <summary>Recording density, rendering and export through the real session on the stub model.</summary>
[Collection("models")]
public class AnimationSessionTests
{
    private static LaserSpec Pulse(double durationS) => new()
    {
        Name = "pulse",
        OriginXM = 0.2,
        OriginYM = 0.64,
        DirectionDeg = 0,
        PowerW = 1e4,
        BeamWidthM = 0.01,
        PulseDurationS = durationS,
    };

    private static SimSession StubSession()
    {
        var session = new SimSession(ModelCatalog.InProcess(("stub", () => new StubHarness())), Paths.Neutral);
        Assert.True(session.SwitchModel(session.Catalog.Entries[0], keepScene: false).Wait(10000));
        Paths.WaitUntil(() => session.Snapshot.HasSim, what: "load");
        session.EventFrameStep = 0.001;
        return session;
    }

    private static TimelineFrame[] Record(SimSession session, double pulseS)
    {
        Assert.True(session.Launch(Pulse(pulseS)).Result.Ok);
        Assert.Equal("settled", session.PlayToEndOfEvent(2).Result.Outcome);
        return session.Timeline.Published;
    }

    [Fact]
    public void Adaptive_step_records_fine_frames_at_the_start_and_coarse_later()
    {
        using var session = StubSession();
        session.AdaptiveStep = new AdaptiveFrameStep(true, FineStepS: 1e-4, FineSpanS: 2e-3);
        var frames = Record(session, 0.05).Where(f => f.Kind == TimelineFrameKind.Step).ToArray();
        var gaps = frames.Zip(frames.Skip(1), (a, b) => b.SimTime - a.SimTime).Where(g => g > 1e-12).ToArray();
        Assert.True(gaps.Length > 20, $"{gaps.Length} gaps");
        Assert.True(gaps.Take(5).Max() <= 1.01e-4, $"first gaps {string.Join(",", gaps.Take(5))}");
        Assert.True(gaps[^2] > 5e-4, $"late gap {gaps[^2]}");
        // Estimate within a reasonable margin of what was recorded.
        double est = session.AdaptiveStep.EstimateFrames(0.05, 1e-3);
        Assert.InRange(frames.Length, est * 0.8, est * 1.25 + 4);
    }

    [Fact]
    public void Per_event_step_replaces_the_global_step_for_that_event()
    {
        using var session = StubSession();
        // The stub numbers events from 1 after a scene load.
        session.SetEventFrameStep(1, 0.005);
        Assert.Equal(0.005, session.GetEventFrameStep(1));
        var frames = Record(session, 0.05);
        int steps = frames.Count(f => f.Kind == TimelineFrameKind.Step);
        Assert.InRange(steps, 8, 16); // ~10 steps of 5 ms instead of ~50 of 1 ms
        session.SetEventFrameStep(1, 0);
        Assert.Null(session.GetEventFrameStep(1));
    }

    [Fact]
    public void Keeps_recording_for_a_while_after_the_events_settle()
    {
        using var session = StubSession();
        session.RecordAfterEventsS = 0.05;
        session.RecordAfterEventsStepS = 0.01;
        var during = Record(session, 0.03);
        double end = during[^1].SimTime;
        Assert.True(session.Timeline.Recording, "should still be recording the tail");
        Assert.True(session.Step(0.002, 40).Result); // 80 ms of plain steps
        var frames = session.Timeline.Published;
        var tail = frames.Where(f => f.SimTime > end + 1e-12).ToArray();
        // One frame per 10 ms over the 50 ms tail, plus the last one.
        Assert.InRange(tail.Length, 5, 7);
        Assert.True(tail[^1].SimTime <= end + 0.05 + 0.002 + 1e-9, $"tail ends at {tail[^1].SimTime - end}");
        Assert.False(session.Timeline.Recording);
        int n = frames.Length;
        Assert.True(session.Step(0.002, 5).Result);
        Assert.Equal(n, session.Timeline.Published.Length); // nothing more once the tail is done
    }

    [Fact]
    public void Fastest_mover_preset_on_a_stub_recording_falls_back_and_hits_the_target()
    {
        using var session = StubSession();
        var frames = Record(session, 0.03);
        var spec = new AnimationSpec { Name = "stub mover", Preset = "mover", LeadS = 0.001 };
        spec.Mover.TargetDurationS = 6;
        var probe = new AnimationClip(spec, frames, session.Tracks);
        var mv = FastestMover.ForClip(probe);
        // The stub records no Speed overlay; a laser makes no bodies: the rough displacement fallback, said so.
        Assert.NotEqual(MoverSource.SpeedOverlay, mv.Track.Source);
        Assert.False(string.IsNullOrEmpty(mv.Track.Note));
        Assert.NotEmpty(mv.Keys);
        spec.Keys = mv.Keys;
        var clip = new AnimationClip(spec, frames, session.Tracks);
        Assert.True(clip.Curve.DurationS > 0);
        if (mv.FastRate > spec.Mover.SlowRate * 1.0001) Assert.Equal(6, clip.Curve.DurationS, 1);
        // Spec with the regenerated keys survives a save/load round trip.
        var back = AnimationSpec.FromJson(spec.ToJson());
        Assert.Equal("mover", back.Preset);
        Assert.Equal(spec.Keys.Count, back.Keys.Count);
    }

    [Fact]
    public void Clip_renders_and_exports_a_png_sequence_and_mp4()
    {
        using var session = StubSession();
        var frames = Record(session, 0.03);
        var spec = new AnimationSpec { Name = "stub pulse", LeadS = 0.001 };
        spec.Render.Width = 192; spec.Render.Height = 108; spec.Render.Fps = 30;
        spec.Render.Crop = CropMode.Full;
        var clip0 = new AnimationClip(spec, frames, session.Tracks);
        Assert.Single(clip0.Moments);
        spec.Keys = AnimationPresets.Auto(clip0.Moments, clip0.StartSimS, clip0.EndSimS, new AutoPresetOptions { TargetDurationS = 8 });
        var clip = new AnimationClip(spec, frames, session.Tracks);
        Assert.Equal(8, clip.Curve.DurationS, 1);
        Assert.True(clip.EndSimS > clip.StartSimS);

        var mats = session.Snapshot.Materials;
        var r = new AnimationRenderer(clip, mats);
        var canvas = new Canvas(192, 108);
        r.Render(0.5, canvas);
        int lit = 0;
        for (int i = 0; i < canvas.Pixels.Length; i += 4)
            if (canvas.Pixels[i] + canvas.Pixels[i + 1] + canvas.Pixels[i + 2] > 60) lit++;
        Assert.True(lit > 500, $"only {lit} lit pixels");
        var info = r.Info(0.1);
        Assert.True(info.Rate > 0 && info.SimTimeS >= clip.StartSimS);

        // Same spec renders the same pixels (deterministic: preview == export).
        var again = new Canvas(192, 108);
        new AnimationRenderer(clip, mats).Render(0.5, again);
        Assert.Equal(canvas.Pixels, again.Pixels);

        string dir = Path.Combine(Path.GetTempPath(), "anim-export-" + Guid.NewGuid().ToString("N"));
        try
        {
            bool ffmpeg = File.Exists("/usr/bin/ffmpeg");
            spec.Output.Mp4 = ffmpeg;
            var result = AnimationExporter.Run(clip, mats, null, dir);
            Assert.True(result.Ok, result.ToString());
            int n = clip.Curve.FrameCount(30);
            Assert.Equal(n, result.FrameCount);
            Assert.Equal(n, Directory.GetFiles(Path.Combine(dir, "frames"), "frame_*.png").Length);
            var png = File.ReadAllBytes(Path.Combine(dir, "frames", AnimationExporter.FrameFileName(0)));
            Assert.Equal(new byte[] { 137, 80, 78, 71 }, png.Take(4).ToArray());
            Assert.Equal(n + 1, File.ReadAllLines(Path.Combine(dir, "timing.csv")).Length);
            Assert.Equal(spec.ToJson(), AnimationSpec.Load(Path.Combine(dir, "animation.json")).ToJson());
            if (ffmpeg)
            {
                Assert.NotNull(result.Mp4Path);
                Assert.True(new FileInfo(result.Mp4Path!).Length > 1000);
            }
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
}
