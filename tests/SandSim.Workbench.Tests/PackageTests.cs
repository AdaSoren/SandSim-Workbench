using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using SandSim.Core.Harness;
using SandSim.Core.Harness.Stub;
using SandSim.Workbench;
using SandSim.Workbench.Animation;
using SandSim.Workbench.Packages;
using Xunit;

namespace SandSim.Workbench.Tests;

/// <summary>Package save/load: the recording comes back bit for bit, with and without an animation spec.</summary>
[Collection("models")]
public class PackageTests
{
    private static LaserSpec Pulse() => new()
    {
        Name = "pulse", OriginXM = 0.2, OriginYM = 0.64, DirectionDeg = 0, PowerW = 1e4, BeamWidthM = 0.01, PulseDurationS = 0.02,
    };

    private static SimSession Recorded()
    {
        var session = new SimSession(ModelCatalog.InProcess(("stub", () => new StubHarness())), Paths.Neutral);
        Assert.True(session.SwitchModel(session.Catalog.Entries[0], keepScene: false).Wait(10000));
        Paths.WaitUntil(() => session.Snapshot.HasSim, what: "load");
        session.EventFrameStep = 0.002;
        Assert.True(session.Launch(Pulse()).Result.Ok);
        Assert.Equal("settled", session.PlayToEndOfEvent(2).Result.Outcome);
        return session;
    }

    private static string TempFile() => Path.Combine(Path.GetTempPath(), "pkg-" + Guid.NewGuid().ToString("N") + SimPackage.Extension);

    [Fact]
    public void Byte_planes_round_trip_every_bit_pattern_including_nan_and_infinity()
    {
        var v = new[] { 0f, -0f, 1.5f, float.NaN, BitConverter.UInt32BitsToSingle(0x7fc12345), float.PositiveInfinity, float.NegativeInfinity, float.Epsilon, 3.4e38f };
        var bytes = new byte[v.Length * 4];
        SimPackage.ToBytePlanes(v, bytes);
        var back = new float[v.Length];
        SimPackage.FromBytePlanes(bytes, back);
        Assert.Equal(v.Select(BitConverter.SingleToUInt32Bits), back.Select(BitConverter.SingleToUInt32Bits));
    }

    [Fact]
    public void Recording_round_trips_exactly_without_an_animation()
    {
        using var session = Recorded();
        var frames = session.Timeline.Published;
        Assert.Contains(frames, f => f.Kind == TimelineFrameKind.HarnessFirst);
        Assert.Contains(frames, f => f.Kind == TimelineFrameKind.HarnessLast);
        string path = TempFile();
        try
        {
            var pkg = SimPackage.FromSession(session, note: "test");
            pkg.Save(path);
            var back = SimPackage.Load(path);
            Assert.Empty(SimPackage.Compare(frames, back.Frames));
            Assert.Null(back.Animation);
            Assert.False(back.Manifest.HasAnimation);
            Assert.Equal(frames.Length, back.Manifest.FrameCount);

            // Harness first/last frames keep their kind, event id, time and pixels.
            foreach (var kind in new[] { TimelineFrameKind.HarnessFirst, TimelineFrameKind.HarnessLast })
            {
                int i = Array.FindIndex(frames, f => f.Kind == kind);
                Assert.Equal(kind, back.Frames[i].Kind);
                Assert.Equal(frames[i].EventId, back.Frames[i].EventId);
                Assert.Equal(frames[i].SimTime, back.Frames[i].SimTime);
                Assert.Equal(frames[i].Snapshot.Overlays[OverlayKind.Material], back.Frames[i].Snapshot.Overlays[OverlayKind.Material]);
            }

            // Setup: model, scene, launches, settings, materials.
            var m = back.Manifest;
            Assert.Equal("stub", m.Model);
            Assert.Equal(session.Snapshot.CurrentSceneKey, m.SceneKey);
            var launch = Assert.Single(m.Launches);
            Assert.Equal("Laser", launch.Kind, ignoreCase: true);
            Assert.Equal("pulse", launch.Name);
            var spec = Assert.IsType<LaserSpec>(SpecJson.Deserialize<EventSpec>(launch.SpecJson));
            Assert.Equal(1e4, spec.PowerW);
            Assert.Equal(0.002, m.Settings.EventFrameStepS);
            Assert.Equal(session.Snapshot.Materials.Count, back.Materials.Count);
            Assert.Equal(session.Snapshot.Materials.ToArray(), back.Materials.ToArray());
            Assert.Equal(new[] { launch.EventId }, back.LaunchedEventIds);

            // The zip has the documented layout.
            using var zip = ZipFile.OpenRead(path);
            var names = zip.Entries.Select(e => e.FullName).ToHashSet();
            foreach (var n in new[] { "README.txt", "manifest.json", "materials.json", "tracks.json", "frames/index.json", "frames/00000/material.f32" })
                Assert.Contains(n, names);
            Assert.DoesNotContain("animation/animation.json", names);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Recording_and_animation_round_trip_and_render_the_same_pixels()
    {
        using var session = Recorded();
        var frames = session.Timeline.Published;
        var spec = new AnimationSpec { Name = "pkg anim", LeadS = 0.001 };
        spec.Render.Width = 160; spec.Render.Height = 90; spec.Render.Crop = CropMode.Full;
        var clip0 = new AnimationClip(spec, frames, session.Tracks);
        spec.Keys = AnimationPresets.Auto(clip0.Moments, clip0.StartSimS, clip0.EndSimS, new AutoPresetOptions { TargetDurationS = 4 });
        string path = TempFile();
        string video = Path.Combine(Path.GetTempPath(), "pkg-video-" + Guid.NewGuid().ToString("N") + ".mp4");
        File.WriteAllBytes(video, new byte[] { 0, 0, 0, 24, (byte)'f', (byte)'t', (byte)'y', (byte)'p' });
        string extracted = video + ".out";
        try
        {
            SimPackage.FromSession(session, spec, new[] { ("clip.mp4", video) }).Save(path);
            var back = SimPackage.Load(path);
            Assert.Empty(SimPackage.Compare(frames, back.Frames));
            Assert.NotNull(back.Animation);
            Assert.Equal(spec.ToJson(), back.Animation!.ToJson());
            Assert.True(back.Manifest.HasAnimation);
            Assert.Equal(new[] { "animation/clip.mp4" }, back.Manifest.Attachments);
            Assert.True(SimPackage.ExtractAttachment(path, "animation/clip.mp4", extracted));
            Assert.Equal(File.ReadAllBytes(video), File.ReadAllBytes(extracted));

            // Same spec + same frames = same pixels, from the live recording and from the package.
            var a = new Canvas(160, 90);
            new AnimationRenderer(new AnimationClip(spec, frames, session.Tracks), session.Snapshot.Materials).Render(1.0, a);
            var b = new Canvas(160, 90);
            new AnimationRenderer(new AnimationClip(back.Animation, back.Frames, back.Tracks), back.Materials.ToList()).Render(1.0, b);
            Assert.Equal(a.Pixels, b.Pixels);
        }
        finally
        {
            File.Delete(path); File.Delete(video); File.Delete(extracted);
        }
    }

    [Fact]
    public void Saving_does_not_step_or_change_the_session()
    {
        using var session = Recorded();
        double t = session.Snapshot.SimTime;
        int n = session.Timeline.Published.Length;
        string path = TempFile();
        try
        {
            SimPackage.FromSession(session).Save(path);
            SimPackage.Load(path);
            Assert.Equal(t, session.Snapshot.SimTime);
            Assert.Equal(n, session.Timeline.Published.Length);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Runner_export_writes_the_same_pngs_from_the_package_as_from_the_recording()
    {
        using var session = Recorded();
        var frames = session.Timeline.Published;
        string path = TempFile();
        string dir = Path.Combine(Path.GetTempPath(), "pkg-png-" + Guid.NewGuid().ToString("N"));
        try
        {
            SimPackage.FromSession(session).Save(path);
            var back = SimPackage.Load(path);
            var which = SandSim.Runner.PackCommand.ParseFrames("harness,0,-1", back.Frames);
            Assert.Contains(0, which);
            Assert.Contains(frames.Length - 1, which);
            Assert.Contains(Array.FindIndex(frames, f => f.Kind == TimelineFrameKind.HarnessLast), which);
            Assert.Equal(new[] { 2, 3, 4 }, SandSim.Runner.PackCommand.ParseFrames("2..4", back.Frames));
            var overlays = new[] { OverlayKind.Material, OverlayKind.Temperature };
            int a = SandSim.Runner.PackCommand.ExportFrames(frames, session.Snapshot.Materials, Path.Combine(dir, "live"), overlays, which, 1, TextWriter.Null);
            int b = SandSim.Runner.PackCommand.ExportFrames(back.Frames, back.Materials, Path.Combine(dir, "loaded"), overlays, which, 1, TextWriter.Null);
            Assert.True(a > 0);
            Assert.Equal(a, b);
            foreach (var f in Directory.GetFiles(Path.Combine(dir, "live"), "*.png", SearchOption.AllDirectories))
                Assert.Equal(File.ReadAllBytes(f), File.ReadAllBytes(Path.Combine(dir, "loaded", Path.GetRelativePath(Path.Combine(dir, "live"), f))));
        }
        finally
        {
            File.Delete(path);
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Rejects_files_that_are_not_packages()
    {
        string path = TempFile();
        try
        {
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Create)) zip.CreateEntry("hello.txt");
            Assert.Throws<InvalidDataException>(() => SimPackage.Load(path));
        }
        finally { File.Delete(path); }
    }
}
