using System;
using System.Collections.Generic;
using System.Threading;
using SandSim.Core.Harness;

namespace SandSim.Workbench;

public enum TimelineFrameKind
{
    /// <summary>Captured after an outer Step (or just after launch).</summary>
    Step = 0,
    HarnessFirst = 1,
    HarnessLast = 2,
}

/// <summary>One recorded moment. Arrays are immutable after construction.</summary>
public sealed class TimelineFrame
{
    public required FrameSnapshot Snapshot { get; init; }
    public required EventStatus[] Events { get; init; }
    public TimelineFrameKind Kind { get; init; }
    /// <summary>Set on harness first/last frames.</summary>
    public int? EventId { get; init; }
    public long Bytes { get; init; }
    public double SimTime => Snapshot.SimTime;
    public GridInfo Grid => Snapshot.Grid;

    public string KindLabel => Kind switch
    {
        TimelineFrameKind.HarnessFirst => EventId is int id ? $"event {id} first" : "first",
        TimelineFrameKind.HarnessLast => EventId is int id ? $"event {id} last" : "last",
        _ => "step",
    };

    public bool TryOverlay(OverlayKind kind, out float[] data)
    {
        if (kind == OverlayKind.ChunkDebug)
            kind = OverlayKind.Material;
        return Snapshot.Overlays.TryGetValue(kind, out data!);
    }

    /// <summary>Best-effort cell readout from recorded overlays (unknown fields stay 0 / default).</summary>
    public CellInfo Inspect(int x, int y)
    {
        var g = Grid;
        var c = new CellInfo { X = x, Y = y };
        if (x < 0 || y < 0 || x >= g.Width || y >= g.Height) return c;
        int i = y * g.Width + x;
        if (Get(OverlayKind.Material, i, out float m)) c.MaterialId = (int)m;
        if (Get(OverlayKind.ComponentId, i, out float co)) c.ComponentId = (int)co;
        if (Get(OverlayKind.Temperature, i, out float t) && float.IsFinite(t)) c.TemperatureK = t;
        if (Get(OverlayKind.Pressure, i, out float p) && float.IsFinite(p)) c.PressurePa = p;
        if (Get(OverlayKind.Density, i, out float d) && float.IsFinite(d)) c.DensityKgM3 = d;
        if (Get(OverlayKind.Damage, i, out float dmg) && float.IsFinite(dmg)) c.Damage = dmg;
        if (Get(OverlayKind.Speed, i, out float sp) && float.IsFinite(sp))
        {
            c.VelocityXMs = sp;
            c.VelocityYMs = 0;
        }
        return c;
    }

    private bool Get(OverlayKind kind, int i, out float v)
    {
        v = 0;
        return Snapshot.Overlays.TryGetValue(kind, out var a) && (uint)i < (uint)a.Length && float.IsFinite(v = a[i]);
    }

    /// <summary>Full size of a frame: its own overhead plus every overlay array (whether or not it is shared with a neighbour).</summary>
    public static long EstimateBytes(FrameSnapshot snap, int eventCount)
    {
        long n = OverheadBytes(snap, eventCount);
        foreach (var kv in snap.Overlays)
            n += OverlayBytes(kv.Value);
        return n;
    }

    /// <summary>Everything but the overlay arrays (events, outlines, bodies, health).</summary>
    public static long OverheadBytes(FrameSnapshot snap, int eventCount) =>
        128 + eventCount * 64 + snap.Rects.Count * 32 + snap.Bodies.Count * 96 + snap.Health.Count * 80;

    public static long OverlayBytes(float[] a) => 16 + (long)a.Length * 4;

    /// <summary>Memory held by a set of frames, each overlay array counted once however many frames share it.</summary>
    public static long DistinctBytes(IEnumerable<TimelineFrame> frames)
    {
        var seen = new HashSet<float[]>(ReferenceEqualityComparer.Instance);
        long n = 0;
        foreach (var f in frames)
        {
            n += OverheadBytes(f.Snapshot, f.Events.Length);
            foreach (var a in f.Snapshot.Overlays.Values)
                if (seen.Add(a)) n += OverlayBytes(a);
        }
        return n;
    }

    /// <summary>
    /// Point <paramref name="snap"/>'s overlays at <paramref name="previous"/>'s arrays where they are bit-for-bit identical, so
    /// unchanged fields (a ship at rest while a projectile approaches, component ids, dust) are stored once. Recorded frames are
    /// immutable, so sharing is safe. Returns the overlay bytes saved.
    /// </summary>
    public static long ShareUnchangedOverlays(FrameSnapshot snap, FrameSnapshot? previous)
    {
        if (previous == null) return 0;
        long saved = 0;
        List<(OverlayKind, float[])>? swap = null;
        foreach (var (kind, data) in snap.Overlays)
        {
            if (!previous.Overlays.TryGetValue(kind, out var old) || ReferenceEquals(old, data) || old.Length != data.Length) continue;
            if (!System.Runtime.InteropServices.MemoryMarshal.AsBytes(data.AsSpan()).SequenceEqual(System.Runtime.InteropServices.MemoryMarshal.AsBytes(old.AsSpan())))
                continue;
            (swap ??= new()).Add((kind, old));
            saved += OverlayBytes(old);
        }
        if (swap != null)
            foreach (var (kind, old) in swap) snap.Overlays[kind] = old;
        return saved;
    }
}

/// <summary>
/// A stretch of sim time the timeline keeps dense: from a launch to a little after its predicted contact (the approach and
/// the impact). <see cref="KeyS"/> is the contact (or the launch): the frames just before and just after it are never dropped.
/// </summary>
public readonly record struct TimelineFocus(int EventId, double StartS, double KeyS, double EndS)
{
    public bool Contains(double t) => t >= StartS - 1e-15 && t <= EndS + 1e-15;
}

/// <summary>
/// Compact event recording, written only on the sim thread. The UI reads
/// <see cref="Published"/>, which is replaced as a whole after each change.
/// </summary>
/// <remarks>
/// Memory: an overlay array that is bit-for-bit identical to the previous frame's is shared, not copied, and
/// <see cref="BytesUsed"/> counts each distinct array once. Over budget, interior step frames are thinned (every other one
/// per pass) outside the focus windows first (<see cref="AddFocus(int, double, double, double)"/>), then evenly inside them. The
/// first and last frames, harness first/last frames and the frames either side of each focus key (contact) are never
/// dropped; if those alone exceed the budget the timeline stays over it rather than lose them.
/// </remarks>
public sealed class EventTimeline
{
    public const int DefaultFrameBudget = 400;
    /// <summary>The fixed memory cap before Dec 2026 (and the floor of the automatic one). Packages that stored this value were recorded with the default.</summary>
    public const long LegacyMemoryBudgetBytes = 256L * 1024 * 1024;
    /// <summary>Ceiling of the automatic memory cap.</summary>
    public const long MaxAutoMemoryBudgetBytes = 1024L * 1024 * 1024;
    /// <summary>Default memory cap: a sixteenth of the memory available to the process, between 256 MB and 1 GB (the sim itself, GC slack and the rest of the machine need the remainder: a 1.5 GB cap got a Tynan replay killed on a 16 GB machine with full swap).</summary>
    public static readonly long DefaultMemoryBudgetBytes = AutoMemoryBudget(SafeAvailableBytes());
    /// <summary>Default outer step while an event is active, s. Matches Grok Build's event MaxDt and yields tens to hundreds of frames for a typical settle (0.02–0.25 s).</summary>
    public const double DefaultEventFrameStepS = 1e-3;
    /// <summary>How long after a predicted contact (or a launch without one) the focus window lasts, s.</summary>
    public const double DefaultImpactWindowAfterS = 1e-3;
    /// <summary>Frames outside the focus windows are thinned first until fewer than this many (or an eighth of the interior frames) remain.</summary>
    public const int MinOutsideFrames = 8;

    private readonly object _gate = new();
    private readonly List<TimelineFrame> _frames = new();
    private TimelineFrame[] _published = Array.Empty<TimelineFrame>();
    private readonly HashSet<(TimelineFrameKind Kind, int EventId)> _harness = new();
    private readonly List<TimelineFocus> _focus = new();
    private readonly Dictionary<float[], int> _arrayRefs = new(ReferenceEqualityComparer.Instance);
    private long _bytes;
    private long _sharedBytes;
    private int _decimations;
    private bool _recording;

    public int FrameBudget { get; set; } = DefaultFrameBudget;
    public long MemoryBudgetBytes { get; set; } = DefaultMemoryBudgetBytes;
    /// <summary>Length of a projectile's focus window after its predicted contact, s.</summary>
    public double ImpactWindowAfterS { get; set; } = DefaultImpactWindowAfterS;

    /// <summary>A sixteenth of <paramref name="availableBytes"/>, clamped to 256 MB .. 1 GB (256 MB when unknown).</summary>
    public static long AutoMemoryBudget(long availableBytes) =>
        availableBytes <= 0 ? LegacyMemoryBudgetBytes : Math.Clamp(availableBytes / 16, LegacyMemoryBudgetBytes, MaxAutoMemoryBudgetBytes);

    private static long SafeAvailableBytes()
    {
        try { return GC.GetGCMemoryInfo().TotalAvailableMemoryBytes; }
        catch (Exception) { return 0; }
    }

    /// <summary>Immutable snapshot of the current frames. Never mutated after publishing.</summary>
    public TimelineFrame[] Published => Volatile.Read(ref _published);

    public int Count { get { lock (_gate) return _frames.Count; } }
    /// <summary>Memory held by the frames, each shared overlay array counted once.</summary>
    public long BytesUsed { get { lock (_gate) return _bytes; } }
    /// <summary>Overlay bytes not stored because they were identical to the previous frame's (cumulative since <see cref="Clear"/>).</summary>
    public long SharedBytes { get { lock (_gate) return _sharedBytes; } }
    public int Decimations { get { lock (_gate) return _decimations; } }
    public bool Recording { get { lock (_gate) return _recording; } set { lock (_gate) _recording = value; } }
    public IReadOnlyList<TimelineFocus> Focus { get { lock (_gate) return _focus.ToArray(); } }

    public void Clear()
    {
        lock (_gate)
        {
            _frames.Clear();
            _harness.Clear();
            _focus.Clear();
            _arrayRefs.Clear();
            _bytes = 0;
            _sharedBytes = 0;
            _decimations = 0;
            _recording = false;
            Volatile.Write(ref _published, Array.Empty<TimelineFrame>());
        }
    }

    /// <summary>Keep the frames from <paramref name="startS"/> to <paramref name="endS"/> dense, and never drop the ones either side of <paramref name="keyS"/>.</summary>
    public void AddFocus(int eventId, double startS, double keyS, double endS)
    {
        if (!double.IsFinite(startS)) return;
        if (!double.IsFinite(keyS)) keyS = startS;
        if (!double.IsFinite(endS) || endS < keyS) endS = keyS;
        lock (_gate)
        {
            _focus.RemoveAll(f => f.EventId == eventId);
            _focus.Add(new TimelineFocus(eventId, startS, keyS, endS));
        }
    }

    /// <summary>Focus on a projectile's approach and impact: launch .. predicted contact + <see cref="ImpactWindowAfterS"/>.</summary>
    public void AddFocus(ProjectileTrack t)
    {
        double after = Math.Max(0, ImpactWindowAfterS);
        if (t.HitsSomething)
        {
            double contact = t.LaunchTimeS + t.ContactAfterS;
            AddFocus(t.EventId, t.LaunchTimeS, contact, contact + after);
        }
        else
        {
            double flight = double.IsFinite(t.FlightEndAfterS) ? t.FlightEndAfterS : 0;
            AddFocus(t.EventId, t.LaunchTimeS, t.LaunchTimeS, t.LaunchTimeS + flight + after);
        }
    }

    /// <summary>Capture the live harness (all supported overlays except ChunkDebug).</summary>
    public TimelineFrame CaptureStep(ISimHarness sim) => Append(FrameSnapshot.Capture(sim), CopyEvents(sim));

    /// <summary>Add a step frame at the end, sharing unchanged overlays with the previous frame. Used by <see cref="CaptureStep"/> and tests.</summary>
    public TimelineFrame Append(FrameSnapshot snap, EventStatus[] events)
    {
        TimelineFrame? prev;
        lock (_gate) prev = _frames.Count > 0 ? _frames[^1] : null;
        long saved = TimelineFrame.ShareUnchangedOverlays(snap, prev?.Snapshot);
        var frame = new TimelineFrame
        {
            Snapshot = snap,
            Events = events,
            Kind = TimelineFrameKind.Step,
            Bytes = TimelineFrame.EstimateBytes(snap, events.Length),
        };
        Add(frame, saved);
        return frame;
    }

    /// <summary>Attach any missing harness first/last frames for events that have them.</summary>
    public void CaptureHarnessEnds(ISimHarness sim)
    {
        foreach (var e in sim.Events)
        {
            if (e.HasFirstFrame) TryAddHarness(sim, e, EventFrameWhich.First, TimelineFrameKind.HarnessFirst);
            if (e.HasLastFrame && e.State is EventState.Settled or EventState.Aborted or EventState.MergedInto)
                TryAddHarness(sim, e, EventFrameWhich.Last, TimelineFrameKind.HarnessLast);
        }
    }

    public static CellInfo Inspect(TimelineFrame frame, int x, int y) => frame.Inspect(x, y);

    private void TryAddHarness(ISimHarness sim, EventStatus e, EventFrameWhich which, TimelineFrameKind kind)
    {
        var key = (kind, e.Id);
        lock (_gate)
        {
            if (_harness.Contains(key)) return;
        }
        var src = sim.GetEventFrame(e.Id, which);
        if (src == null) return;
        // Our own copy of the harness snapshot (same arrays) without the chunk-debug overlay: a recording never draws it
        // (TryOverlay maps it to Material) and it costs a full grid of floats.
        var snap = new FrameSnapshot(src.SimTime, src.Grid);
        foreach (var (k, data) in src.Overlays)
            if (k != OverlayKind.ChunkDebug) snap.Overlays[k] = data;
        snap.Rects.AddRange(src.Rects);
        snap.Bodies.AddRange(src.Bodies);
        snap.Health.AddRange(src.Health);
        TimelineFrame? before;
        lock (_gate)
        {
            int i = _frames.Count;
            while (i > 0 && _frames[i - 1].SimTime > snap.SimTime + 1e-15) i--;
            before = i > 0 ? _frames[i - 1] : null;
        }
        long saved = TimelineFrame.ShareUnchangedOverlays(snap, before?.Snapshot);
        var ev = CopyEvents(sim);
        var frame = new TimelineFrame
        {
            Snapshot = snap,
            Events = ev,
            Kind = kind,
            EventId = e.Id,
            Bytes = TimelineFrame.EstimateBytes(snap, ev.Length),
        };
        Add(frame, saved, key);
    }

    private static EventStatus[] CopyEvents(ISimHarness sim)
    {
        var src = sim.Events;
        var a = new EventStatus[src.Count];
        for (int i = 0; i < a.Length; i++) a[i] = src[i];
        return a;
    }

    private void Add(TimelineFrame frame, long sharedBytes, (TimelineFrameKind Kind, int EventId)? harnessKey = null)
    {
        lock (_gate)
        {
            if (harnessKey is { } k)
            {
                if (_harness.Contains(k)) return;
                _harness.Add(k);
                InsertByTime(frame);
            }
            else
            {
                _frames.Add(frame);
            }
            Account(frame, +1);
            _sharedBytes += sharedBytes;
            Trim();
            Volatile.Write(ref _published, _frames.ToArray());
        }
    }

    /// <summary>Add or remove a frame's memory: its overhead, and each overlay array when first referenced / last released.</summary>
    private void Account(TimelineFrame f, int sign)
    {
        _bytes += sign * TimelineFrame.OverheadBytes(f.Snapshot, f.Events.Length);
        foreach (var a in f.Snapshot.Overlays.Values)
        {
            _arrayRefs.TryGetValue(a, out int n);
            if (sign > 0)
            {
                if (n == 0) _bytes += TimelineFrame.OverlayBytes(a);
                _arrayRefs[a] = n + 1;
            }
            else if (n <= 1)
            {
                _arrayRefs.Remove(a);
                _bytes -= TimelineFrame.OverlayBytes(a);
            }
            else _arrayRefs[a] = n - 1;
        }
    }

    private void InsertByTime(TimelineFrame frame)
    {
        int i = _frames.Count;
        while (i > 0 && _frames[i - 1].SimTime > frame.SimTime + 1e-15) i--;
        // After existing frames at the same time (step first, then harness tags).
        while (i < _frames.Count && Math.Abs(_frames[i].SimTime - frame.SimTime) <= 1e-15
               && _frames[i].Kind <= frame.Kind) i++;
        _frames.Insert(i, frame);
    }

    private const int Free = 0, InFocus = 1, Kept = 2;

    /// <summary>
    /// Thin interior step frames until we are within budget: every other free frame per pass (outside the focus windows, the
    /// original decimation), and once those are down to <see cref="MinOutsideFrames"/> (or an eighth of the interior
    /// frames), focus-window frames one at a time where they are densest. Never drops the first and last frames, harness first/last, or the frames either side of a focus key. With no
    /// focus windows this is the original decimation.
    /// </summary>
    private void Trim()
    {
        int budget = Math.Max(4, FrameBudget);
        long mem = MemoryBudgetBytes > 0 ? MemoryBudgetBytes : DefaultMemoryBudgetBytes;
        while (_frames.Count > budget || _bytes > mem)
        {
            var tiers = new int[_frames.Count];
            int free = 0, focus = 0;
            for (int i = 0; i < tiers.Length; i++)
            {
                tiers[i] = Tier(i);
                if (tiers[i] == Free) free++;
                else if (tiers[i] == InFocus) focus++;
            }
            bool focusFirst = focus > 0 && free < Math.Max(MinOutsideFrames, (free + focus) / 8);
            bool dropped = focusFirst
                ? DropDensest(tiers) || DropEveryOther(tiers, Free)
                : DropEveryOther(tiers, Free) || DropDensest(tiers);
            if (!dropped)
                break; // only kept frames left: stay over budget rather than lose them
            _decimations++;
        }
    }

    /// <summary>
    /// Remove the focus-window frame whose neighbours are closest together in time, so the window thins evenly (repeated
    /// every-other passes would thin its oldest frames, the approach, far more than its newest). False if there is none.
    /// </summary>
    private bool DropDensest(int[] tiers)
    {
        int best = -1;
        double bestSpan = double.PositiveInfinity;
        for (int i = 1; i < _frames.Count - 1; i++)
        {
            if (tiers[i] != InFocus) continue;
            double span = _frames[i + 1].SimTime - _frames[i - 1].SimTime;
            if (span < bestSpan) { bestSpan = span; best = i; }
        }
        if (best < 0) return false;
        Account(_frames[best], -1);
        _frames.RemoveAt(best);
        return true;
    }

    /// <summary>Remove every other interior frame of one tier, newest first (as the original decimation did). False if fewer than two are eligible (nothing removed).</summary>
    private bool DropEveryOther(int[] tiers, int tier)
    {
        int eligible = 0;
        for (int i = _frames.Count - 2; i > 0; i--)
        {
            if (tiers[i] != tier) continue;
            if ((eligible & 1) == 1)
            {
                Account(_frames[i], -1);
                _frames.RemoveAt(i);
            }
            eligible++;
        }
        return eligible >= 2;
    }

    private int Tier(int i)
    {
        if (i <= 0 || i >= _frames.Count - 1 || _frames[i].Kind != TimelineFrameKind.Step) return Kept;
        double t = _frames[i].SimTime;
        bool inFocus = false;
        foreach (var w in _focus)
        {
            if (!w.Contains(t)) continue;
            inFocus = true;
            // The last frame before the key and the first at or after it.
            if (t < w.KeyS ? _frames[i + 1].SimTime >= w.KeyS : _frames[i - 1].SimTime < w.KeyS) return Kept;
        }
        return inFocus ? InFocus : Free;
    }
}

