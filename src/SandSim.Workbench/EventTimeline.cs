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

    public static long EstimateBytes(FrameSnapshot snap, int eventCount)
    {
        long n = 128 + eventCount * 64 + snap.Rects.Count * 32 + snap.Bodies.Count * 96 + snap.Health.Count * 80;
        foreach (var kv in snap.Overlays)
            n += 16 + (long)kv.Value.Length * 4;
        return n;
    }
}

/// <summary>
/// Compact event recording, written only on the sim thread. The UI reads
/// <see cref="Published"/>, which is replaced as a whole after each change.
/// </summary>
public sealed class EventTimeline
{
    public const int DefaultFrameBudget = 400;
    public const long DefaultMemoryBudgetBytes = 256L * 1024 * 1024;
    /// <summary>Default outer step while an event is active, s. Matches Grok Build's event MaxDt and yields tens to hundreds of frames for a typical settle (0.02–0.25 s).</summary>
    public const double DefaultEventFrameStepS = 1e-3;

    private readonly object _gate = new();
    private readonly List<TimelineFrame> _frames = new();
    private TimelineFrame[] _published = Array.Empty<TimelineFrame>();
    private readonly HashSet<(TimelineFrameKind Kind, int EventId)> _harness = new();
    private long _bytes;
    private int _decimations;
    private bool _recording;

    public int FrameBudget { get; set; } = DefaultFrameBudget;
    public long MemoryBudgetBytes { get; set; } = DefaultMemoryBudgetBytes;

    /// <summary>Immutable snapshot of the current frames. Never mutated after publishing.</summary>
    public TimelineFrame[] Published => Volatile.Read(ref _published);

    public int Count { get { lock (_gate) return _frames.Count; } }
    public long BytesUsed { get { lock (_gate) return _bytes; } }
    public int Decimations { get { lock (_gate) return _decimations; } }
    public bool Recording { get { lock (_gate) return _recording; } set { lock (_gate) _recording = value; } }

    public void Clear()
    {
        lock (_gate)
        {
            _frames.Clear();
            _harness.Clear();
            _bytes = 0;
            _decimations = 0;
            _recording = false;
            Volatile.Write(ref _published, Array.Empty<TimelineFrame>());
        }
    }

    /// <summary>Capture the live harness (all supported overlays except ChunkDebug).</summary>
    public TimelineFrame CaptureStep(ISimHarness sim)
    {
        var snap = FrameSnapshot.Capture(sim);
        var ev = CopyEvents(sim);
        var frame = new TimelineFrame
        {
            Snapshot = snap,
            Events = ev,
            Kind = TimelineFrameKind.Step,
            Bytes = TimelineFrame.EstimateBytes(snap, ev.Length),
        };
        Add(frame);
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
        var snap = sim.GetEventFrame(e.Id, which);
        if (snap == null) return;
        var ev = CopyEvents(sim);
        var frame = new TimelineFrame
        {
            Snapshot = snap,
            Events = ev,
            Kind = kind,
            EventId = e.Id,
            Bytes = TimelineFrame.EstimateBytes(snap, ev.Length),
        };
        Add(frame, key);
    }

    private static EventStatus[] CopyEvents(ISimHarness sim)
    {
        var src = sim.Events;
        var a = new EventStatus[src.Count];
        for (int i = 0; i < a.Length; i++) a[i] = src[i];
        return a;
    }

    private void Add(TimelineFrame frame, (TimelineFrameKind Kind, int EventId)? harnessKey = null)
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
            _bytes += frame.Bytes;
            Trim();
            Volatile.Write(ref _published, _frames.ToArray());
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

    /// <summary>Drop every other unprotected frame until we are within budget. Always keeps the first and last frames and harness first/last.</summary>
    private void Trim()
    {
        int budget = Math.Max(4, FrameBudget);
        long mem = MemoryBudgetBytes > 0 ? MemoryBudgetBytes : DefaultMemoryBudgetBytes;
        while (_frames.Count > budget || _bytes > mem)
        {
            int dropped = 0;
            for (int i = _frames.Count - 2; i > 0; i--)
            {
                if (Protected(i)) continue;
                // Drop every other eligible interior frame this pass.
                if ((dropped & 1) == 1)
                {
                    _bytes -= _frames[i].Bytes;
                    _frames.RemoveAt(i);
                }
                dropped++;
            }
            if (dropped < 2)
                break; // nothing left to drop without touching protected frames
            _decimations++;
        }
    }

    private bool Protected(int i) =>
        i <= 0 || i >= _frames.Count - 1 || _frames[i].Kind != TimelineFrameKind.Step;
}
