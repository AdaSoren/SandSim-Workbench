using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SandSim.Core.Harness;
using SandSim.Workbench.Animation;

namespace SandSim.Workbench.Packages;

/// <summary>Sim settings that shape a recording.</summary>
public sealed class PackageSettings
{
    /// <summary>Outer step when no event is active (Play), s.</summary>
    public double StepDtS { get; set; }
    /// <summary>Outer step while an event is active, s.</summary>
    public double EventFrameStepS { get; set; }
    /// <summary>Projectile approach cap, cells per frame (0 = off).</summary>
    public double ApproachCellsPerFrame { get; set; }
    /// <summary>Fine steps kept for this long after a projectile's impact, s (0 = off: the pre-10-Dec behaviour). Absent in older packages.</summary>
    public double? ImpactFineSpanS { get; set; }
    /// <summary>Step growth per step when easing back to the event frame step after the impact span.</summary>
    public double? ImpactEaseFactor { get; set; }
    /// <summary>Set if the impact span was shortened to fit the timeline budget.</summary>
    public string? ImpactNote { get; set; }
    public double PlayToEndMaxSimS { get; set; }
    public bool AdaptiveStep { get; set; }
    public double AdaptiveFineStepS { get; set; }
    public double AdaptiveFineSpanS { get; set; }
    public double RecordAfterEventsS { get; set; }
    public double RecordAfterEventsStepS { get; set; }
    public int FrameBudget { get; set; }
    public long MemoryBudgetBytes { get; set; }
    /// <summary>How often the timeline dropped every other frame to stay in budget (0 = nothing dropped).</summary>
    public int Decimations { get; set; }
    /// <summary>Per-event outer steps set in the Event timeline, by event id.</summary>
    public Dictionary<int, double> EventSteps { get; set; } = new();
}

/// <summary>package.json-level description of a <see cref="SimPackage"/>.</summary>
public sealed class PackageManifest
{
    public const string KindName = "sandsim-package";
    public const int CurrentFormat = 1;

    public string Kind { get; set; } = KindName;
    public int Format { get; set; } = CurrentFormat;
    public DateTime SavedUtc { get; set; }
    public string? SavedBy { get; set; }
    public string? Note { get; set; }
    /// <summary>Workbench git commit (short) and whether its tree had uncommitted changes.</summary>
    public string? WorkbenchCommit { get; set; }
    public bool? WorkbenchDirty { get; set; }
    public string? Model { get; set; }
    public string? ModelDisplayName { get; set; }
    public string? ModelCommit { get; set; }
    /// <summary>"live" (built from the entrant's repo) or "frozen" (the snapshot in models/&lt;name&gt;/source), if known.</summary>
    public string? ModelSource { get; set; }
    public string? SceneKey { get; set; }
    public string? SceneId { get; set; }
    /// <summary>"official" (scene.json holds the SceneSpec), "neutral" (WorkbenchScene) or "native" (the model's own scene; only its id is known).</summary>
    public string? SceneSource { get; set; }
    public string? SceneFile { get; set; }
    /// <summary>Where scene.json came from when it isn't the exact spec the workbench loaded (e.g. a model-native scene's file in the frozen source).</summary>
    public string? SceneNote { get; set; }
    public string? ScenarioFile { get; set; }
    public PackageSettings Settings { get; set; } = new();
    public List<LaunchRecord> Launches { get; set; } = new();
    public GridInfo Grid { get; set; }
    public int FrameCount { get; set; }
    public double FirstSimTimeS { get; set; }
    public double LastSimTimeS { get; set; }
    /// <summary>"f32le-byteplanes": each overlay is float32 little-endian, split into 4 byte planes (all low bytes, then ...) before deflate.</summary>
    public string OverlayEncoding { get; set; } = "f32le-byteplanes";
    public List<OverlayKind> Overlays { get; set; } = new();
    public bool HasAnimation { get; set; }
    /// <summary>Exported videos stored in the package (animation/...).</summary>
    public List<string> Attachments { get; set; } = new();
    /// <summary>
    /// "journal.json" when the package holds the session journal (every step, brush stamp and launch since the scene
    /// was loaded, in order), else null (packages before 13 Dec 2026). Older workbenches ignore it and still load the
    /// package; <c>SandSim.Runner pack replay</c> plays it back.
    /// </summary>
    public string? JournalFile { get; set; }
    /// <summary>One line: what the journal holds (steps, brush stamps, strokes, launches).</summary>
    public string? JournalSummary { get; set; }
    /// <summary>"final/index.json" when the live state at save time is stored as one frame (final/), for checking a replay.</summary>
    public string? FinalFrameFile { get; set; }
    public double? FinalSimTimeS { get; set; }
}

/// <summary>Everything a package holds, in memory. Frames are immutable once loaded.</summary>
public sealed class SimPackage
{
    public const string Extension = ".sandpack";

    public PackageManifest Manifest { get; init; } = new();
    public IReadOnlyList<TimelineFrame> Frames { get; init; } = Array.Empty<TimelineFrame>();
    public IReadOnlyList<MaterialInfo> Materials { get; init; } = Array.Empty<MaterialInfo>();
    public IReadOnlyList<ProjectileTrack> Tracks { get; init; } = Array.Empty<ProjectileTrack>();
    public AnimationSpec? Animation { get; init; }
    /// <summary>The scene exactly as loaded (SceneSpec or WorkbenchScene JSON), null for a model-native scene.</summary>
    public string? SceneJson { get; init; }
    public string? ScenarioJson { get; init; }
    /// <summary>The outer steps as taken (steps.csv: sim_s, dt_s, substeps, min_dt_s, wall_s, events), or null.</summary>
    public string? StepsCsv { get; init; }
    /// <summary>The session journal (journal.json): what was done to the sim, in order, for replay. Null in older packages.</summary>
    public SessionJournal? Journal { get; init; }
    /// <summary>The live state when the package was saved (final/), or null. A replay of <see cref="Journal"/> should end here, bit for bit.</summary>
    public TimelineFrame? FinalFrame { get; init; }

    /// <summary>A session's step log as CSV.</summary>
    public static string StepLogCsv(IEnumerable<SimSession.StepLogEntry> log)
    {
        var sb = new StringBuilder("sim_s,dt_s,substeps,min_dt_s,wall_s,events\n");
        foreach (var e in log)
            sb.Append(FormattableString.Invariant($"{e.SimTimeS:R},{e.DtS:R},{e.SubSteps},{e.MinDtS:R},{e.WallS:G4},{e.Events}\n"));
        return sb.ToString();
    }
    /// <summary>Files to store under animation/ when saving: (name in the package, path on disk).</summary>
    public IReadOnlyList<(string Name, string Path)> AttachmentFiles { get; init; } = Array.Empty<(string, string)>();

    public GridInfo Grid => Frames.Count > 0 ? Frames[^1].Grid : Manifest.Grid;
    public int[] LaunchedEventIds => Manifest.Launches.Select(l => l.EventId).ToArray();

    internal static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        IncludeFields = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: true) },
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    // ------------------------------------------------------------------ from a session

    /// <summary>
    /// Capture a session's current recording and setup. Reads only published state (the timeline, the launch log, the
    /// scene entry, settings); never steps or changes the sim.
    /// </summary>
    /// <param name="state">The live state and journal (<see cref="SimSession.CaptureState"/>): stored as final/ and journal.json.
    /// Null = the journal as it is now and no final frame.</param>
    public static SimPackage FromSession(SimSession s, AnimationSpec? animation = null, IEnumerable<(string Name, string Path)>? attachments = null,
        double? stepDtS = null, string? note = null, SimSession.CapturedState? state = null)
    {
        var snap = s.Snapshot;
        var frames = s.Timeline.Published;
        var entry = snap.Model;
        var scene = s.CurrentScene;
        string? sceneJson = null, sceneSource = "native";
        if (scene?.Official != null) { sceneJson = scene.Official.ToJson(); sceneSource = "official"; }
        else if (scene?.Neutral != null) { sceneJson = JsonSerializer.Serialize(scene.Neutral, ModelManifest.Json); sceneSource = "neutral"; }
        string? sceneNote = null;
        if (sceneJson == null && NativeSceneFile(entry, snap.CurrentSceneId ?? scene?.Id) is { } nf)
        {
            sceneJson = File.ReadAllText(nf.Path);
            sceneNote = nf.Note;
        }
        var adaptive = s.AdaptiveStep;
        var settings = new PackageSettings
        {
            StepDtS = stepDtS ?? s.StepDt,
            EventFrameStepS = s.EventFrameStep,
            ApproachCellsPerFrame = s.ApproachCellsPerFrame,
            ImpactFineSpanS = s.ImpactFineSpanS,
            ImpactEaseFactor = s.ImpactEaseFactor,
            ImpactNote = s.ImpactNote,
            PlayToEndMaxSimS = s.PlayToEndMaxSimS,
            AdaptiveStep = adaptive.Enabled,
            AdaptiveFineStepS = adaptive.FineStepS,
            AdaptiveFineSpanS = adaptive.FineSpanS,
            RecordAfterEventsS = s.RecordAfterEventsS,
            RecordAfterEventsStepS = s.RecordAfterEventsStepS,
            FrameBudget = s.Timeline.FrameBudget,
            MemoryBudgetBytes = s.Timeline.MemoryBudgetBytes,
            Decimations = s.Timeline.Decimations,
        };
        foreach (var l in s.LaunchLog)
            if (s.GetEventFrameStep(l.EventId) is double st) settings.EventSteps[l.EventId] = st;
        var (commit, dirty) = WorkbenchInfo.Commit();
        var manifest = new PackageManifest
        {
            SavedUtc = DateTime.UtcNow,
            SavedBy = "SandSim Workbench",
            Note = note,
            WorkbenchCommit = commit,
            WorkbenchDirty = dirty,
            Model = entry?.Name,
            ModelDisplayName = entry?.DisplayName,
            ModelCommit = entry?.Build?.Commit ?? entry?.Manifest?.Commit,
            ModelSource = entry?.SourceMode ?? (entry?.IsBuiltIn == true ? "built-in" : null),
            SceneKey = snap.CurrentSceneKey ?? scene?.Key,
            SceneId = snap.CurrentSceneId ?? scene?.Id,
            SceneSource = sceneSource,
            SceneNote = sceneNote,
            Settings = settings,
            Launches = s.LaunchLog.ToList(),
            Grid = snap.Grid,
        };
        var journal = state?.Journal ?? s.JournalCopy();
        return new SimPackage
        {
            Journal = journal.HasActions ? journal : null,
            FinalFrame = state?.Frame,
            Manifest = manifest,
            Frames = frames,
            Materials = snap.Materials.ToArray(),
            Tracks = s.Tracks,
            Animation = animation?.Clone(),
            SceneJson = sceneJson,
            ScenarioJson = s.ScenarioJson,
            StepsCsv = StepLogCsv(s.StepLog),
            AttachmentFiles = (attachments ?? Array.Empty<(string, string)>()).Where(a => File.Exists(a.Path)).ToArray(),
        };
    }

    /// <summary>
    /// A model-native scene's own file: models/&lt;name&gt;/source/scenes/&lt;id&gt;.json next to the plugin. Only when the plugin
    /// was built from that frozen source (a live build's scene may differ); null otherwise.
    /// </summary>
    private static (string Path, string Note)? NativeSceneFile(ModelEntry? entry, string? sceneId)
    {
        if (entry?.PluginPath == null || string.IsNullOrEmpty(sceneId) || entry.Build is not { } b || b.IsLive) return null;
        try
        {
            for (var dir = new DirectoryInfo(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(entry.PluginPath))!); dir != null; dir = dir.Parent)
            {
                if (!File.Exists(System.IO.Path.Combine(dir.FullName, "model.json"))) continue;
                string f = System.IO.Path.Combine(dir.FullName, "source", "scenes", sceneId + ".json");
                return File.Exists(f) ? (f, $"model-native scene: models/{dir.Name}/source/scenes/{sceneId}.json from the frozen source the plugin was built from ({b.Commit?[..Math.Min(7, b.Commit.Length)]})") : null;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return null;
    }

    // ------------------------------------------------------------------ save

    /// <summary>Write the package (a zip) to <paramref name="path"/>, replacing it. Written to a temp file first, then moved.</summary>
    public void Save(string path, CompressionLevel level = CompressionLevel.Optimal)
    {
        string full = Path.GetFullPath(path);
        string? dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = full + ".tmp";
        var m = Manifest;
        m.Kind = PackageManifest.KindName;
        m.Format = PackageManifest.CurrentFormat;
        m.FrameCount = Frames.Count;
        if (Frames.Count > 0)
        {
            m.Grid = Frames[^1].Grid;
            m.FirstSimTimeS = Frames[0].SimTime;
            m.LastSimTimeS = Frames[^1].SimTime;
        }
        m.Overlays = Frames.SelectMany(f => f.Snapshot.Overlays.Keys).Distinct().OrderBy(k => (int)k).ToList();
        m.HasAnimation = Animation != null;
        m.SceneFile = SceneJson != null ? "scene.json" : null;
        m.ScenarioFile = ScenarioJson != null ? "scenario.json" : null;
        m.Attachments = AttachmentFiles.Select(a => "animation/" + Path.GetFileName(a.Name)).ToList();
        m.JournalFile = Journal != null ? "journal.json" : null;
        m.JournalSummary = Journal?.Summary();
        m.FinalFrameFile = FinalFrame != null ? "final/index.json" : null;
        m.FinalSimTimeS = FinalFrame?.SimTime;
        if (Frames.Count == 0 && FinalFrame != null)
        {
            m.Grid = FinalFrame.Grid;
            m.Overlays = FinalFrame.Snapshot.Overlays.Keys.OrderBy(k => (int)k).ToList();
        }

        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            WriteText(zip, "README.txt", Readme(m), level);
            WriteText(zip, "manifest.json", JsonSerializer.Serialize(m, Json), level);
            WriteText(zip, "materials.json", JsonSerializer.Serialize(Materials.Select(x => new MaterialRecord(x.Id, x.Name, x.ColorRgba)).ToList(), Json), level);
            WriteText(zip, "tracks.json", JsonSerializer.Serialize(Tracks.Select(TrackRecord.From).ToList(), Json), level);
            if (SceneJson != null) WriteText(zip, "scene.json", SceneJson, level);
            if (ScenarioJson != null) WriteText(zip, "scenario.json", ScenarioJson, level);
            if (StepsCsv != null) WriteText(zip, "steps.csv", StepsCsv, level);
            if (Animation != null) WriteText(zip, "animation/animation.json", Animation.ToJson(), level);
            foreach (var (name, file) in AttachmentFiles)
            {
                // Videos are already compressed.
                var e = zip.CreateEntry("animation/" + Path.GetFileName(name), CompressionLevel.NoCompression);
                using var es = e.Open();
                using var src = File.OpenRead(file);
                src.CopyTo(es);
            }
            if (Journal != null) WriteText(zip, "journal.json", Journal.ToJson(), level);
            var index = new List<FrameRecord>(Frames.Count);
            byte[] buf = Array.Empty<byte>();
            for (int i = 0; i < Frames.Count; i++)
                index.Add(WriteFrame(zip, $"frames/{i:00000}/", i, Frames[i], level, ref buf));
            WriteText(zip, "frames/index.json", JsonSerializer.Serialize(index, Json), level);
            if (FinalFrame != null)
                WriteText(zip, "final/index.json", JsonSerializer.Serialize(new List<FrameRecord> { WriteFrame(zip, "final/", 0, FinalFrame, level, ref buf) }, Json), level);
        }
        File.Move(tmp, full, overwrite: true);
    }

    /// <summary>One frame's overlays as prefix + overlay.f32 entries; returns its index record.</summary>
    private static FrameRecord WriteFrame(ZipArchive zip, string prefix, int i, TimelineFrame f, CompressionLevel level, ref byte[] buf)
    {
        var snap = f.Snapshot;
        var rec = new FrameRecord
        {
            Index = i, SimTimeS = f.SimTime, Kind = f.Kind, EventId = f.EventId, Bytes = f.Bytes, Grid = snap.Grid,
            Events = f.Events.ToList(), Rects = snap.Rects.ToList(), Bodies = snap.Bodies.ToList(), Health = snap.Health.ToList(),
        };
        foreach (var (kind, data) in snap.Overlays.OrderBy(kv => (int)kv.Key))
        {
            string name = prefix + OverlayFileName(kind);
            rec.Overlays.Add(new OverlayRecord(kind, name, data.Length));
            if (buf.Length < data.Length * 4) buf = new byte[data.Length * 4];
            ToBytePlanes(data, buf);
            var e = zip.CreateEntry(name, level);
            using var es = e.Open();
            es.Write(buf, 0, data.Length * 4);
        }
        return rec;
    }

    /// <summary>Frames listed in an index file, in index order.</summary>
    private static TimelineFrame[] ReadFrames(ZipArchive zip, List<FrameRecord> index)
    {
        var frames = new TimelineFrame[index.Count];
        byte[] buf = Array.Empty<byte>();
        FrameSnapshot? previous = null;
        foreach (var rec in index)
        {
            var snap = new FrameSnapshot(rec.SimTimeS, rec.Grid);
            foreach (var o in rec.Overlays)
            {
                var e = zip.GetEntry(o.File) ?? throw new InvalidDataException($"Missing {o.File}.");
                int bytes = o.Length * 4;
                if (buf.Length < bytes) buf = new byte[bytes];
                using (var s = e.Open()) s.ReadExactly(buf, 0, bytes);
                var data = new float[o.Length];
                FromBytePlanes(buf.AsSpan(0, bytes), data);
                snap.Overlays[o.Kind] = data;
            }
            snap.Rects.AddRange(rec.Rects);
            snap.Bodies.AddRange(rec.Bodies);
            snap.Health.AddRange(rec.Health);
            // Unchanged overlays (a ship at rest during an approach) are held once in memory, as the live timeline does.
            TimelineFrame.ShareUnchangedOverlays(snap, previous);
            previous = snap;
            if (rec.Index < 0 || rec.Index >= frames.Length) throw new InvalidDataException($"Bad frame index {rec.Index}.");
            frames[rec.Index] = new TimelineFrame { Snapshot = snap, Events = rec.Events.ToArray(), Kind = rec.Kind, EventId = rec.EventId, Bytes = rec.Bytes };
        }
        if (frames.Any(f => f == null)) throw new InvalidDataException("Frame index has gaps.");
        return frames;
    }

    private static void WriteText(ZipArchive zip, string name, string text, CompressionLevel level)
    {
        var e = zip.CreateEntry(name, level);
        using var s = e.Open();
        var bytes = new UTF8Encoding(false).GetBytes(text);
        s.Write(bytes, 0, bytes.Length);
    }

    public static string OverlayFileName(OverlayKind kind) => JsonNamingPolicy.CamelCase.ConvertName(kind.ToString()) + ".f32";

    /// <summary>float32 little-endian, split into byte planes (byte 0 of every value, then byte 1, ...) so deflate sees runs.</summary>
    public static void ToBytePlanes(ReadOnlySpan<float> values, Span<byte> dest)
    {
        int n = values.Length;
        for (int i = 0; i < n; i++)
        {
            uint u = BitConverter.SingleToUInt32Bits(values[i]);
            dest[i] = (byte)u;
            dest[n + i] = (byte)(u >> 8);
            dest[2 * n + i] = (byte)(u >> 16);
            dest[3 * n + i] = (byte)(u >> 24);
        }
    }

    public static void FromBytePlanes(ReadOnlySpan<byte> src, Span<float> values)
    {
        int n = values.Length;
        for (int i = 0; i < n; i++)
        {
            uint u = src[i] | ((uint)src[n + i] << 8) | ((uint)src[2 * n + i] << 16) | ((uint)src[3 * n + i] << 24);
            values[i] = BitConverter.UInt32BitsToSingle(u);
        }
    }

    private static string Readme(PackageManifest m)
    {
        var sb = new StringBuilder();
        sb.AppendLine("SandSim Workbench package");
        sb.AppendLine("=========================");
        sb.AppendLine();
        sb.AppendLine("A recorded event with everything needed to look at it again: the setup (model, scene, launches,");
        sb.AppendLine("settings), every Event timeline frame exactly as recorded, and the animation settings if any.");
        sb.AppendLine();
        sb.AppendLine($"Saved:     {m.SavedUtc:yyyy-MM-dd HH:mm:ss} UTC by {m.SavedBy} (workbench {m.WorkbenchCommit ?? "?"}{(m.WorkbenchDirty == true ? ", uncommitted changes" : "")})");
        sb.AppendLine($"Model:     {m.ModelDisplayName ?? m.Model ?? "?"} {(m.ModelCommit != null ? "@ " + m.ModelCommit[..Math.Min(7, m.ModelCommit.Length)] : "")} {(m.ModelSource != null ? "(" + m.ModelSource + ")" : "")}");
        sb.AppendLine($"Scene:     {m.SceneKey ?? m.SceneId ?? "?"} ({m.SceneSource}){(m.SceneFile != null ? "; scene.json" + (m.SceneNote != null ? " = " + m.SceneNote : "") : "; no scene file")}");
        sb.AppendLine($"Frames:    {m.FrameCount}, sim {m.FirstSimTimeS:G6} .. {m.LastSimTimeS:G6} s, grid {m.Grid.Width}x{m.Grid.Height} @ {m.Grid.CellSizeM * 100:0.###} cm");
        foreach (var l in m.Launches) sb.AppendLine($"Launch:    event {l.EventId} {l.Kind} '{l.Name}' at t = {l.SimTimeS:G6} s");
        if (!string.IsNullOrWhiteSpace(m.Note)) sb.AppendLine($"Note:      {m.Note}");
        sb.AppendLine();
        sb.AppendLine("Open it in the workbench: Event timeline > Load package... (read-only; the live sim is not touched).");
        sb.AppendLine("Headless: SandSim.Runner pack info|export <file>   (see docs/packages.md).");
        sb.AppendLine();
        sb.AppendLine("Layout (a zip):");
        sb.AppendLine("  manifest.json        format, versions, model, scene, settings, launches");
        sb.AppendLine("  scene.json           the scene as loaded (official SceneSpec or workbench scene), if not model-native");
        sb.AppendLine("  scenario.json        the scenario, if one was loaded");
        sb.AppendLine("  steps.csv            every outer step taken: sim time, dt, the model's sub-steps and smallest dt, event states");
        sb.AppendLine("  materials.json       material ids, names, colours");
        sb.AppendLine("  tracks.json          workbench projectile predictions");
        sb.AppendLine("  frames/index.json    per frame: sim time, kind (step / harness first / last), event statuses, rects, bodies, health");
        sb.AppendLine("  frames/NNNNN/*.f32   overlays: float32 little-endian split into 4 byte planes, one file per overlay");
        sb.AppendLine("  animation/           animation.json (the Animation window's spec) and exported videos, if any");
        sb.AppendLine("  journal.json         the session journal: every step (dt), brush stamp (tool, cell, radius, material, placement,");
        sb.AppendLine("                       dust, heat dT, spark K) and launch since the scene was loaded, in order, with sim times");
        sb.AppendLine("  final/               the live state when saved (one frame), to check a replay against");
        if (m.JournalSummary != null)
        {
            sb.AppendLine();
            sb.AppendLine($"Journal:   {m.JournalSummary}");
            sb.AppendLine("Replay:    SandSim.Runner pack replay <file> [--out replayed.sandpack] [--png-dir DIR]");
            sb.AppendLine("           (loads the model and scene, applies the journal, compares the end state with final/)");
        }
        return sb.ToString();
    }

    // ------------------------------------------------------------------ load

    /// <summary>Read a package. Throws <see cref="InvalidDataException"/> if it is not one or is newer than this workbench.</summary>
    public static SimPackage Load(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        var m = JsonSerializer.Deserialize<PackageManifest>(ReadText(zip, "manifest.json") ?? throw new InvalidDataException("Not a SandSim package (no manifest.json)."), Json)
                ?? throw new InvalidDataException("Empty manifest.");
        if (m.Kind != PackageManifest.KindName) throw new InvalidDataException($"Not a SandSim package (kind '{m.Kind}').");
        if (m.Format > PackageManifest.CurrentFormat) throw new InvalidDataException($"Package format {m.Format} is newer than this workbench ({PackageManifest.CurrentFormat}).");
        if (m.OverlayEncoding != "f32le-byteplanes") throw new InvalidDataException($"Unknown overlay encoding '{m.OverlayEncoding}'.");

        var mats = JsonSerializer.Deserialize<List<MaterialRecord>>(ReadText(zip, "materials.json") ?? "[]", Json) ?? new();
        var tracks = JsonSerializer.Deserialize<List<TrackRecord>>(ReadText(zip, "tracks.json") ?? "[]", Json) ?? new();
        var index = JsonSerializer.Deserialize<List<FrameRecord>>(ReadText(zip, "frames/index.json") ?? "[]", Json) ?? new();
        string? animJson = ReadText(zip, "animation/animation.json");

        var frames = ReadFrames(zip, index);
        // Newer entries, absent in older packages.
        string? journalJson = ReadText(zip, m.JournalFile ?? "journal.json");
        SessionJournal? journal;
        try { journal = journalJson != null ? SessionJournal.FromJson(journalJson) : null; }
        catch (Exception e) when (e is InvalidOperationException or JsonException) { throw new InvalidDataException("journal.json: " + e.Message, e); }
        TimelineFrame? final = null;
        if (ReadText(zip, m.FinalFrameFile ?? "final/index.json") is { } finalIndex)
            final = ReadFrames(zip, JsonSerializer.Deserialize<List<FrameRecord>>(finalIndex, Json) ?? new()).FirstOrDefault();
        return new SimPackage
        {
            Journal = journal,
            FinalFrame = final,
            Manifest = m,
            Frames = frames,
            Materials = mats.Select(x => new MaterialInfo(x.Id, x.Name, x.ColorRgba)).ToArray(),
            Tracks = tracks.Select(t => t.ToTrack()).ToArray(),
            Animation = animJson != null ? AnimationSpec.FromJson(animJson) : null,
            SceneJson = ReadText(zip, "scene.json"),
            ScenarioJson = ReadText(zip, "scenario.json"),
            StepsCsv = ReadText(zip, "steps.csv"),
        };
    }

    /// <summary>Copy a stored file (e.g. "animation/clip.mp4") out of a package. False if it isn't there.</summary>
    public static bool ExtractAttachment(string packagePath, string name, string destPath)
    {
        using var zip = ZipFile.OpenRead(packagePath);
        var e = zip.GetEntry(name);
        if (e == null) return false;
        string? dir = Path.GetDirectoryName(Path.GetFullPath(destPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        e.ExtractToFile(destPath, overwrite: true);
        return true;
    }

    /// <summary>Only the manifest (cheap: does not read frames).</summary>
    public static PackageManifest ReadManifest(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        return JsonSerializer.Deserialize<PackageManifest>(ReadText(zip, "manifest.json") ?? throw new InvalidDataException("Not a SandSim package (no manifest.json)."), Json)
               ?? throw new InvalidDataException("Empty manifest.");
    }

    private static string? ReadText(ZipArchive zip, string name)
    {
        var e = zip.GetEntry(name);
        if (e == null) return null;
        using var s = e.Open();
        using var r = new StreamReader(s, Encoding.UTF8);
        return r.ReadToEnd();
    }

    // ------------------------------------------------------------------ compare

    /// <summary>
    /// Differences between two recordings (frame count, sim times, kinds, event ids, events, overlays bit for bit,
    /// rects, bodies, health). Empty = identical. Stops after <paramref name="max"/> differences.
    /// </summary>
    public static List<string> Compare(IReadOnlyList<TimelineFrame> a, IReadOnlyList<TimelineFrame> b, int max = 20)
    {
        var d = new List<string>();
        void Add(string s) { if (d.Count < max) d.Add(s); }
        if (a.Count != b.Count) Add($"frame count {a.Count} vs {b.Count}");
        for (int i = 0; i < Math.Min(a.Count, b.Count) && d.Count < max; i++)
        {
            var x = a[i]; var y = b[i];
            if (BitConverter.DoubleToInt64Bits(x.SimTime) != BitConverter.DoubleToInt64Bits(y.SimTime)) Add($"frame {i}: sim time {x.SimTime:R} vs {y.SimTime:R}");
            if (x.Kind != y.Kind) Add($"frame {i}: kind {x.Kind} vs {y.Kind}");
            if (x.EventId != y.EventId) Add($"frame {i}: event id {x.EventId} vs {y.EventId}");
            if (!x.Grid.Equals(y.Grid)) Add($"frame {i}: grid differs");
            if (!x.Events.SequenceEqual(y.Events)) Add($"frame {i}: event statuses differ");
            if (!x.Snapshot.Rects.SequenceEqual(y.Snapshot.Rects)) Add($"frame {i}: rects differ");
            if (!x.Snapshot.Bodies.SequenceEqual(y.Snapshot.Bodies)) Add($"frame {i}: bodies differ");
            if (!x.Snapshot.Health.SequenceEqual(y.Snapshot.Health)) Add($"frame {i}: health differs");
            var kx = x.Snapshot.Overlays.Keys.OrderBy(k => (int)k).ToList();
            var ky = y.Snapshot.Overlays.Keys.OrderBy(k => (int)k).ToList();
            if (!kx.SequenceEqual(ky)) { Add($"frame {i}: overlays {string.Join(",", kx)} vs {string.Join(",", ky)}"); continue; }
            foreach (var k in kx)
            {
                var ox = x.Snapshot.Overlays[k]; var oy = y.Snapshot.Overlays[k];
                if (ox.Length != oy.Length) { Add($"frame {i}: {k} length {ox.Length} vs {oy.Length}"); continue; }
                var bx = System.Runtime.InteropServices.MemoryMarshal.AsBytes(ox.AsSpan());
                var by = System.Runtime.InteropServices.MemoryMarshal.AsBytes(oy.AsSpan());
                if (!bx.SequenceEqual(by)) Add($"frame {i}: {k} values differ");
            }
        }
        return d;
    }

    // ------------------------------------------------------------------ records

    private sealed record MaterialRecord(int Id, string Name, uint ColorRgba);

    private sealed record OverlayRecord(OverlayKind Kind, string File, int Length);

    private sealed class FrameRecord
    {
        public int Index { get; set; }
        public double SimTimeS { get; set; }
        public TimelineFrameKind Kind { get; set; }
        public int? EventId { get; set; }
        public long Bytes { get; set; }
        public GridInfo Grid { get; set; }
        public List<EventStatus> Events { get; set; } = new();
        public List<DebugRect> Rects { get; set; } = new();
        public List<BodyState> Bodies { get; set; } = new();
        public List<ComponentHealth> Health { get; set; } = new();
        public List<OverlayRecord> Overlays { get; set; } = new();
    }

    private sealed class TrackRecord
    {
        public int EventId { get; set; }
        public string Spec { get; set; } = "";
        public double LaunchTimeS { get; set; }
        public double StartXM { get; set; }
        public double StartYM { get; set; }
        public double VxMs { get; set; }
        public double VyMs { get; set; }
        public double ContactAfterS { get; set; }
        public double ExitAfterS { get; set; }
        public double CellSizeM { get; set; }

        public static TrackRecord From(ProjectileTrack t) => new()
        {
            EventId = t.EventId, Spec = SpecJson.Serialize<EventSpec>(t.Spec), LaunchTimeS = t.LaunchTimeS, StartXM = t.StartXM, StartYM = t.StartYM,
            VxMs = t.VxMs, VyMs = t.VyMs, ContactAfterS = t.ContactAfterS, ExitAfterS = t.ExitAfterS, CellSizeM = t.CellSizeM,
        };

        public ProjectileTrack ToTrack() => new()
        {
            EventId = EventId, Spec = (ProjectileSpec)SpecJson.Deserialize<EventSpec>(Spec), LaunchTimeS = LaunchTimeS, StartXM = StartXM, StartYM = StartYM,
            VxMs = VxMs, VyMs = VyMs, ContactAfterS = ContactAfterS, ExitAfterS = ExitAfterS, CellSizeM = CellSizeM,
        };
    }
}

/// <summary>The workbench's own git commit, found once from the folder the program runs in.</summary>
public static class WorkbenchInfo
{
    private static (string? Commit, bool? Dirty)? _cached;

    public static (string? Commit, bool? Dirty) Commit()
    {
        if (_cached is { } c) return c;
        string dir = AppContext.BaseDirectory;
        string? commit = Git(dir, "rev-parse --short HEAD");
        bool? dirty = null;
        if (commit != null)
        {
            string? status = Git(dir, "status --porcelain --untracked-files=no");
            dirty = status == null ? null : status.Length > 0;
        }
        _cached = (commit, dirty);
        return _cached.Value;
    }

    private static string? Git(string dir, string args)
    {
        try
        {
            var psi = new ProcessStartInfo("git", $"-C \"{dir}\" {args}") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            using var p = Process.Start(psi);
            if (p == null) return null;
            string o = p.StandardOutput.ReadToEnd().Trim();
            if (!p.WaitForExit(3000)) return null;
            return p.ExitCode == 0 ? o : null;
        }
        catch { return null; }
    }
}
