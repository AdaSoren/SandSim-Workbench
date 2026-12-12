using System;
using System.Collections.Generic;
using System.Linq;
using SandSim.Core.Harness;

namespace SandSim.Workbench.Animation;

/// <summary>What one output frame shows.</summary>
public readonly record struct AnimationFrameInfo(double VideoS, double SimTimeS, double Rate, bool Holding, FrameSample Sample);

/// <summary>
/// Draws animation frames on a <see cref="Canvas"/> from a resolved <see cref="AnimationClip"/>: the recorded cells
/// (held, nearest or blended), then the effects (trails, outlines, bodies, slow-motion tint) and the HUD (rate readout,
/// dial, warped scrub bar). Pure CPU and deterministic, so the in-app preview and the exported frames are identical.
/// One instance per thread (it caches rendered recorded frames).
/// </summary>
public sealed class AnimationRenderer
{
    private readonly AnimationClip _clip;
    private readonly IReadOnlyList<MaterialInfo> _materials;
    private readonly MaterialPhaseTable? _phases;
    private readonly Dictionary<int, byte[]> _gridCache = new();
    private readonly LinkedList<int> _lru = new();
    private const int CacheFrames = 6;
    private float[] _streak = Array.Empty<float>();
    private int[] _streakMat = Array.Empty<int>();
    private float[]? _vignette;
    private int _vigW, _vigH;
    private readonly Dictionary<int, Rgb> _palette = new();
    private readonly int _firstInClip;

    public AnimationClip Clip => _clip;

    public AnimationRenderer(AnimationClip clip, IReadOnlyList<MaterialInfo> materials, MaterialPhaseTable? phases = null)
    {
        _clip = clip;
        _materials = materials;
        _phases = phases;
        foreach (var m in materials) _palette[m.Id] = new Rgb(m.R, m.G, m.B);
        // The whole-ship crop leaves gas (air) out when the phases are known.
        if (clip.Phases == null && phases != null && clip.Spec.Render.Crop is CropMode.Ship or CropMode.ZoomToEvent) clip.Phases = phases;
        _firstInClip = Math.Max(0, clip.Sample(clip.StartSimS).A);
    }

    public static readonly Rgb Background = new(8, 8, 12);
    private static readonly Rgb SlowColour = new(110, 175, 255);
    private static readonly Rgb FastColour = new(255, 172, 64);
    private static readonly Rgb HoldColour = new(235, 120, 255);
    private static readonly Rgb Dim = new(165, 170, 185);
    private static readonly Rgb ProjectileColour = new(255, 170, 40);

    /// <summary>Readout colour for a rate: blue in slow motion, white near x1, amber when fast, violet on a hold.</summary>
    public static Rgb RateColour(double rate)
    {
        if (rate <= 0) return HoldColour;
        double l = Math.Log10(rate);
        return l < 0 ? Rgb.Lerp(Rgb.White, SlowColour, Math.Min(1, -l / 3)) : Rgb.Lerp(Rgb.White, FastColour, Math.Min(1, l / 1.5));
    }

    /// <summary>0 at x1 or faster, 1 at x0.001 or slower (and on holds): how strongly slow motion is signalled.</summary>
    public static double Slowness(double rate) => rate <= 0 ? 1 : Math.Clamp(-Math.Log10(rate) / 3, 0, 1);

    public AnimationFrameInfo Info(double videoS)
    {
        var c = _clip.Curve;
        double t = c.SimTimeAt(videoS);
        bool hold = c.IsHolding(videoS);
        double rate = hold ? 0 : c.RateAt(t);
        return new AnimationFrameInfo(videoS, t, rate, hold, _clip.Sample(t));
    }

    public void Render(double videoS, Canvas canvas)
    {
        var info = Info(videoS);
        var fx = _clip.Spec.Render.Effects;
        canvas.Clear(Background);
        if (_clip.Frames.Count == 0)
        {
            canvas.Text(20, 20, "No recorded frames: launch an event and play it first.", Math.Max(1, canvas.Height / 360), Rgb.White);
            return;
        }
        var map = new ViewMap(_clip, canvas, videoS);
        DrawCells(canvas, map, info, fx);
        if (fx.EventOutlines) DrawEventOutlines(canvas, map, info);
        double trailSim = fx.Trails ? Math.Max(0, info.Rate * fx.TrailShutterS) : 0;
        if (fx.Projectiles) DrawProjectiles(canvas, map, info.SimTimeS, trailSim);
        if (fx.Bodies) DrawBodies(canvas, map, info.SimTimeS, trailSim);
        if (fx.SlowMoTint) ApplySlowMoTint(canvas, Slowness(info.Rate) * Math.Clamp(fx.TintStrength, 0, 1));
        double u = canvas.Height / 720.0;
        if (fx.RateReadout || fx.Title) DrawReadout(canvas, info, u, fx);
        if (fx.Dial) DrawDial(canvas, info, u, fx);
        if (fx.ScrubBar) DrawScrubBar(canvas, info, u);
    }

    // ------------------------------------------------------------------ cells

    /// <summary>
    /// Where the crop lands on the canvas: the cells <see cref="CropX"/> .. (fractional for the moving camera) drawn from
    /// canvas pixel <see cref="OX"/>, <see cref="OY"/> at <see cref="Scale"/> pixels per cell, letterboxed and centred.
    /// </summary>
    private readonly struct ViewMap
    {
        public readonly double CropX, CropY, CropW, CropH;
        public readonly double Scale, OX, OY;
        public readonly GridInfo Grid;
        public ViewMap(AnimationClip clip, Canvas c, double videoS)
        {
            Grid = clip.Frames[^1].Grid;
            if (!clip.MovingCamera)
            {
                int x, y, w, h;
                (x, y, w, h) = clip.CropRect();
                (CropX, CropY, CropW, CropH) = (x, y, w, h);
                Scale = Math.Min((double)c.Width / CropW, (double)c.Height / CropH);
                OX = (c.Width - CropW * Scale) * 0.5;
                OY = (c.Height - CropH * Scale) * 0.5;
                return;
            }
            // Moving camera: the canvas shows the camera rectangle (letterboxed if the canvas aspect differs); only the part
            // inside the grid is drawn, the rest stays background.
            var cam = clip.CameraAt(videoS);
            if (!cam.IsValid) cam = new CameraRect(0, 0, Grid.Width, Grid.Height);
            Scale = Math.Min(c.Width / cam.W, c.Height / cam.H);
            double dw = c.Width / Scale, dh = c.Height / Scale;
            double dx = cam.CX - dw * 0.5, dy = cam.CY - dh * 0.5;
            double x0 = Math.Max(0, dx), y0 = Math.Max(0, dy);
            double x1 = Math.Min(Grid.Width, dx + dw), y1 = Math.Min(Grid.Height, dy + dh);
            if (!(x1 > x0) || !(y1 > y0)) { x0 = dx; y0 = dy; x1 = dx; y1 = dy; } // nothing of the grid in view
            (CropX, CropY, CropW, CropH) = (x0, y0, x1 - x0, y1 - y0);
            OX = (x0 - dx) * Scale;
            OY = (y0 - dy) * Scale;
        }
        public (double X, double Y) CellToScreen(double cx, double cy) => (OX + (cx - CropX) * Scale, OY + (cy - CropY) * Scale);
        public (double X, double Y) WorldToScreen(double wx, double wy)
        {
            var (cx, cy) = Grid.WorldToCell(wx, wy);
            return CellToScreen(cx, cy);
        }
    }

    private void DrawCells(Canvas canvas, ViewMap map, AnimationFrameInfo info, AnimationEffects fx)
    {
        var s = info.Sample;
        var fa = _clip.Frames[s.A];
        var g = fa.Grid;
        byte[] a = GridRgba(s.A);
        byte[]? b = s.B != s.A && s.Alpha > 0 && _clip.Frames[s.B].Grid.CellCount == g.CellCount ? GridRgba(s.B) : null;
        double alpha = b != null ? s.Alpha : 0;
        double trailSim = fx.Trails ? Math.Max(0, info.Rate * fx.TrailShutterS) : 0;
        bool streaks = trailSim > 0 && ComputeStreaks(info.SimTimeS, trailSim, alpha >= 0.5 && b != null ? s.B : s.A);

        int x0 = Math.Max(0, (int)Math.Floor(map.OX)), x1 = Math.Min(canvas.Width, (int)Math.Ceiling(map.OX + map.CropW * map.Scale));
        int y0 = Math.Max(0, (int)Math.Floor(map.OY)), y1 = Math.Min(canvas.Height, (int)Math.Ceiling(map.OY + map.CropH * map.Scale));
        // Integer part of the crop origin added separately, so integer crops map exactly as before.
        int ix = (int)Math.Floor(map.CropX), iy = (int)Math.Floor(map.CropY);
        double fcx = map.CropX - ix, fcy = map.CropY - iy;
        var cols = new int[Math.Max(0, x1 - x0)];
        for (int x = x0; x < x1; x++)
            cols[x - x0] = Math.Clamp(ix + (int)Math.Floor(fcx + (x + 0.5 - map.OX) / map.Scale), 0, g.Width - 1);
        var px = canvas.Pixels;
        int ia = (int)Math.Round(alpha * 256);
        for (int y = y0; y < y1; y++)
        {
            int cy = Math.Clamp(iy + (int)Math.Floor(fcy + (y + 0.5 - map.OY) / map.Scale), 0, g.Height - 1);
            int rowBase = cy * g.Width;
            int o = (y * canvas.Width + x0) * 4;
            for (int x = x0; x < x1; x++, o += 4)
            {
                int ci = rowBase + cols[x - x0];
                int k = ci * 4;
                int r = a[k], gg = a[k + 1], bb = a[k + 2];
                if (b != null)
                {
                    r += ((b[k] - r) * ia) >> 8;
                    gg += ((b[k + 1] - gg) * ia) >> 8;
                    bb += ((b[k + 2] - bb) * ia) >> 8;
                }
                if (streaks && _streak[ci] > 0)
                {
                    var sc = StreakColour(_streakMat[ci]);
                    float w = _streak[ci];
                    r += (int)((sc.R - r) * w); gg += (int)((sc.G - gg) * w); bb += (int)((sc.B - bb) * w);
                }
                px[o] = (byte)r; px[o + 1] = (byte)gg; px[o + 2] = (byte)bb; px[o + 3] = 255;
            }
        }
    }

    private Rgb StreakColour(int mat)
    {
        var c = _palette.TryGetValue(mat, out var m) ? m : new Rgb(200, 200, 200);
        return Rgb.Lerp(c, new Rgb(255, 236, 200), 0.45);
    }

    /// <summary>
    /// Fading streaks of transient matter (debris, spray, the projectile): cells filled in a recorded frame within the trail
    /// window that are empty now and were empty at the start of the clip. Grid-sized, newest strongest.
    /// </summary>
    private bool ComputeStreaks(double t, double trailSim, int current)
    {
        var frames = _clip.Frames;
        if (!frames[current].TryOverlay(OverlayKind.Material, out var now)) return false;
        if (!frames[_firstInClip].TryOverlay(OverlayKind.Material, out var first)) return false;
        int n = now.Length;
        if (_streak.Length != n) { _streak = new float[n]; _streakMat = new int[n]; }
        else Array.Clear(_streak);
        bool any = false;
        int used = 0;
        for (int k = current - 1; k >= 0 && used < 8; k--)
        {
            double age = (t - frames[k].SimTime) / trailSim;
            if (age > 1) break;
            if (age < 0) continue;
            if (!frames[k].TryOverlay(OverlayKind.Material, out var mk) || mk.Length != n || first.Length != n) continue;
            used++;
            float w = (float)(0.55 * (1 - age));
            for (int i = 0; i < n; i++)
            {
                float m = mk[i];
                if (m <= 0 || !(now[i] <= 0) || first[i] > 0) continue;
                if (w > _streak[i]) { _streak[i] = w; _streakMat[i] = (int)m; any = true; }
            }
        }
        return any;
    }

    private byte[] GridRgba(int index)
    {
        if (_gridCache.TryGetValue(index, out var hit))
        {
            _lru.Remove(index);
            _lru.AddFirst(index);
            return hit;
        }
        var f = _clip.Frames[index];
        var g = f.Grid;
        int n = g.CellCount;
        var rgba = new byte[n * 4];
        var r = _clip.Spec.Render;
        var kind = r.Overlay;
        if (CompositeViews.IsComposite(kind) && _phases != null && f.TryOverlay(OverlayKind.Material, out var mat))
        {
            f.Snapshot.Overlays.TryGetValue(OverlayKind.Pressure, out var p);
            f.Snapshot.Overlays.TryGetValue(OverlayKind.Density, out var d);
            f.Snapshot.Overlays.TryGetValue(OverlayKind.Temperature, out var tmp);
            var dd = p == null ? d : null;
            var cur = new CellPhase[n];
            CompositeViews.ComputePhases(_phases, mat, p ?? ReadOnlySpan<float>.Empty, dd ?? ReadOnlySpan<float>.Empty, cur, tmp ?? ReadOnlySpan<float>.Empty);
            CellPhase[]? prev = null;
            if (kind == OverlayKind.Phase && index > 0 && _clip.Frames[index - 1].TryOverlay(OverlayKind.Material, out var pm) && pm.Length == n)
            {
                var pf = _clip.Frames[index - 1].Snapshot.Overlays;
                pf.TryGetValue(OverlayKind.Pressure, out var pp);
                pf.TryGetValue(OverlayKind.Density, out var pd);
                pf.TryGetValue(OverlayKind.Temperature, out var pt);
                prev = new CellPhase[n];
                CompositeViews.ComputePhases(_phases, pm, pp ?? ReadOnlySpan<float>.Empty, pp == null ? pd ?? ReadOnlySpan<float>.Empty : ReadOnlySpan<float>.Empty, prev, pt ?? ReadOnlySpan<float>.Empty);
            }
            CompositeViews.Render(kind, g.Width, g.Height, mat, p ?? ReadOnlySpan<float>.Empty, dd ?? ReadOnlySpan<float>.Empty, cur, prev ?? ReadOnlySpan<CellPhase>.Empty, _materials, rgba, r.GasColour);
        }
        else
        {
            var src = CompositeViews.IsComposite(kind) ? OverlayKind.Material : kind;
            if (!f.TryOverlay(src, out var data) || data.Length < n) { src = OverlayKind.Material; f.TryOverlay(src, out data); }
            var (dmin, dmax, dlog) = OverlayColorizer.DefaultRange(src);
            if (src == OverlayKind.Dust && data != null && data.Length >= n && f.TryOverlay(OverlayKind.Material, out var under) && under.Length >= n)
            {
                // dust is see-through: material view underneath, dust blended over it
                OverlayColorizer.Render(OverlayKind.Material, under.AsSpan(0, n), _materials, 0, 1, false, rgba);
                OverlayColorizer.BlendDust(data.AsSpan(0, n), _materials, rgba);
            }
            else if (data != null && data.Length >= n)
                OverlayColorizer.Render(src, data.AsSpan(0, n), _materials, r.RangeMin ?? dmin, r.RangeMax ?? dmax, r.LogScale ?? dlog, rgba);
        }
        _gridCache[index] = rgba;
        _lru.AddFirst(index);
        while (_lru.Count > CacheFrames)
        {
            _gridCache.Remove(_lru.Last!.Value);
            _lru.RemoveLast();
        }
        return rgba;
    }

    // ------------------------------------------------------------ overlays

    private HashSet<int>? SelectedIds() => _clip.Spec.EventIds.Count == 0 ? null : new HashSet<int>(_clip.Spec.EventIds);

    private void DrawEventOutlines(Canvas c, ViewMap map, AnimationFrameInfo info)
    {
        var ids = SelectedIds();
        var f = _clip.Frames[info.Sample.Alpha >= 0.5 ? info.Sample.B : info.Sample.A];
        int scale = Math.Max(1, (int)Math.Round(c.Height / 720.0 * 1.6));
        var col = new Rgb(255, 80, 205);
        foreach (var r in f.Snapshot.Rects)
        {
            if (r.Kind != DebugRectKind.EventFrame) continue;
            if (ids != null && !ids.Contains(r.Id)) continue;
            var (ax, ay) = map.CellToScreen(r.X, r.Y);
            var (bx, by) = map.CellToScreen(r.X + r.W, r.Y + r.H);
            c.StrokeRect(ax, ay, bx, by, col, 0.55, Math.Max(1, scale * 0.75));
            c.Text(ax + 4, ay + 3, $"event {r.Id}", scale, col, 0.85);
        }
    }

    private void DrawProjectiles(Canvas c, ViewMap map, double t, double trailSim)
    {
        var ids = SelectedIds();
        foreach (var tr in _clip.Tracks)
        {
            if (ids != null && !ids.Contains(tr.EventId)) continue;
            if (t < tr.LaunchTimeS - 1e-12) continue;
            var (x, y, inFlight) = tr.PoseAt(t);
            if (!inFlight) continue;
            double size = Math.Max(tr.Spec.RadiusM * 2, Math.Max(tr.Spec.WidthM, 0)) / Math.Max(1e-12, map.Grid.CellSizeM) * map.Scale;
            if (trailSim > 0)
            {
                double from = Math.Max(tr.LaunchTimeS, t - trailSim);
                const int n = 16;
                for (int i = 0; i < n; i++)
                {
                    double t0 = from + (t - from) * i / n, t1 = from + (t - from) * (i + 1) / n;
                    var p0 = tr.PoseAt(t0); var p1 = tr.PoseAt(t1);
                    var (sx0, sy0) = map.WorldToScreen(p0.X, p0.Y);
                    var (sx1, sy1) = map.WorldToScreen(p1.X, p1.Y);
                    c.Line(sx0, sy0, sx1, sy1, ProjectileColour, 0.04 + 0.4 * (i + 1) / n, Math.Max(1.5, size * (0.15 + 0.45 * (i + 1) / n)));
                }
            }
            var outline = tr.OutlineAt(t);
            for (int i = 0; i < outline.Count; i++)
            {
                var (ax, ay) = map.WorldToScreen(outline[i].X, outline[i].Y);
                var (bx, by) = map.WorldToScreen(outline[(i + 1) % outline.Count].X, outline[(i + 1) % outline.Count].Y);
                c.Line(ax, ay, bx, by, ProjectileColour, 1, 1.5);
            }
        }
    }

    private void DrawBodies(Canvas c, ViewMap map, double t, double trailSim)
    {
        var now = _clip.BodiesAt(t);
        if (now.Count == 0) return;
        double u = c.Height / 720.0;
        if (trailSim > 0)
        {
            const int n = 10;
            double from = Math.Max(_clip.StartSimS, t - trailSim);
            var hist = new List<List<BodyState>>();
            for (int i = 0; i <= n; i++) hist.Add(_clip.BodiesAt(from + (t - from) * i / n));
            foreach (var b in now)
            {
                for (int i = 0; i < n; i++)
                {
                    int i0 = hist[i].FindIndex(q => q.Id == b.Id), i1 = hist[i + 1].FindIndex(q => q.Id == b.Id);
                    if (i0 < 0 || i1 < 0) continue;
                    var (ax, ay) = map.WorldToScreen(hist[i][i0].XM, hist[i][i0].YM);
                    var (bx, by) = map.WorldToScreen(hist[i + 1][i1].XM, hist[i + 1][i1].YM);
                    c.Line(ax, ay, bx, by, BodyColour(b.Kind), 0.06 + 0.5 * (i + 1) / n, Math.Max(1.5, 3 * u * (i + 1) / n));
                }
            }
        }
        int ts = Math.Max(1, (int)Math.Round(1.4 * u));
        foreach (var b in now)
        {
            var (x, y) = map.WorldToScreen(b.XM, b.YM);
            var col = BodyColour(b.Kind);
            c.Circle(x, y, 5 * u, col, 0.95, 1.5 * u);
            double sp = Math.Sqrt(b.VxMs * b.VxMs + b.VyMs * b.VyMs);
            if (sp > 1e-9)
            {
                double len = (12 + 40 * Math.Max(0, Math.Log10(sp))) * u;
                c.Line(x, y, x + b.VxMs / sp * len, y - b.VyMs / sp * len, col, 0.9, 1.5 * u);
            }
            c.Text(x + 7 * u, y + 3 * u, $"#{b.Id}", ts, col, 0.85);
        }
    }

    private static Rgb BodyColour(BodyKind k) => k switch
    {
        BodyKind.Projectile => ProjectileColour,
        BodyKind.Fragment => new Rgb(180, 180, 255),
        _ => new Rgb(120, 220, 255),
    };

    private void ApplySlowMoTint(Canvas c, double s)
    {
        if (s <= 0.002) return;
        if (_vignette == null || _vigW != c.Width || _vigH != c.Height)
        {
            _vigW = c.Width; _vigH = c.Height;
            _vignette = new float[c.Width * c.Height];
            double cx = c.Width * 0.5, cy = c.Height * 0.5;
            for (int y = 0; y < c.Height; y++)
                for (int x = 0; x < c.Width; x++)
                {
                    double dx = (x + 0.5 - cx) / cx, dy = (y + 0.5 - cy) / cy;
                    double r2 = dx * dx + dy * dy;
                    double e = Math.Clamp((r2 - 0.35) / (1.7 - 0.35), 0, 1);
                    _vignette[y * c.Width + x] = (float)(e * e * (3 - 2 * e));
                }
        }
        var p = c.Pixels;
        var tint = new Rgb(70, 120, 235);
        double tintW = 0.10 * s, vigW = 0.55 * s;
        for (int i = 0, o = 0; i < _vignette.Length; i++, o += 4)
        {
            double dark = 1 - vigW * _vignette[i];
            p[o] = (byte)Math.Clamp((p[o] + (tint.R - p[o]) * tintW) * dark, 0, 255);
            p[o + 1] = (byte)Math.Clamp((p[o + 1] + (tint.G - p[o + 1]) * tintW) * dark, 0, 255);
            p[o + 2] = (byte)Math.Clamp((p[o + 2] + (tint.B - p[o + 2]) * tintW) * dark, 0, 255);
        }
    }

    // ------------------------------------------------------------------ HUD

    private static int Px(double v) => Math.Max(1, (int)Math.Round(v));

    private void DrawReadout(Canvas c, AnimationFrameInfo info, double u, AnimationEffects fx)
    {
        int big = Px(4.4 * u), mid = Px(2.2 * u), small = Px(1.6 * u);
        double x = 18 * u, y = 16 * u;
        var spec = _clip.Spec;
        if (fx.Title)
        {
            string title = spec.Name + (spec.Model != null ? "   " + spec.Model : "") + (spec.Scene != null ? "  /  " + spec.Scene : "");
            c.Text(x, y, title, small, Dim, 0.9);
            y += Canvas.TextHeight(small) + 8 * u;
        }
        if (!fx.RateReadout) return;
        string rate = info.Holding ? "HOLD" : TimeCurve.FormatRate(info.Rate);
        string t = "t = " + TimeCurve.FormatSimTime(info.SimTimeS);
        string per = info.Holding ? "freeze frame" : "1 s of video = " + TimeCurve.FormatSimTime(info.Rate) + " of sim";
        int w = Math.Max(Canvas.TextWidth(rate, big), Math.Max(Canvas.TextWidth(t, mid), Canvas.TextWidth(per, small)));
        double h = Canvas.TextHeight(big) + Canvas.TextHeight(mid) + Canvas.TextHeight(small) + 26 * u;
        c.FillRect(x - 10 * u, y - 8 * u, x + w + 12 * u, y + h, new Rgb(0, 0, 0), 0.42);
        c.Text(x, y, rate, big, RateColour(info.Rate));
        y += Canvas.TextHeight(big) + 9 * u;
        c.Text(x, y, t, mid, Rgb.White);
        y += Canvas.TextHeight(mid) + 8 * u;
        c.Text(x, y, per, small, Dim);
    }

    private const double DialMinLog = -4, DialMaxLog = 2;
    private const double DialStartDeg = 135, DialSweepDeg = 270;
    /// <summary>Sim time per turn of the dial's long and short hands.</summary>
    public const double LongHandPeriodS = 0.01, ShortHandPeriodS = 1.0;

    private static double DialAngle(double rate)
    {
        double l = rate <= 0 ? DialMinLog : Math.Clamp(Math.Log10(rate), DialMinLog, DialMaxLog);
        return (DialStartDeg + (l - DialMinLog) / (DialMaxLog - DialMinLog) * DialSweepDeg) * Math.PI / 180;
    }

    private void DrawDial(Canvas c, AnimationFrameInfo info, double u, AnimationEffects fx)
    {
        double R = 72 * u;
        double cx = c.Width - R - 22 * u, cy = R + 22 * u;
        int small = Px(1.3 * u);
        c.FillCircle(cx, cy, R + 6 * u, new Rgb(0, 0, 0), 0.45);
        // Rate gauge ring, log scale x0.0001 .. x100, coloured slow → fast (one pass over the dial's box).
        {
            double r0 = R * 0.84, r1 = R;
            int x0 = Math.Max(0, (int)(cx - r1 - 1)), x1 = Math.Min(c.Width - 1, (int)(cx + r1 + 1));
            int y0 = Math.Max(0, (int)(cy - r1 - 1)), y1 = Math.Min(c.Height - 1, (int)(cy + r1 + 1));
            double start = DialStartDeg * Math.PI / 180, sweep = DialSweepDeg * Math.PI / 180;
            for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                {
                    double dx = x + 0.5 - cx, dy = y + 0.5 - cy, d = Math.Sqrt(dx * dx + dy * dy);
                    double cov = Math.Min(Math.Clamp(r1 + 0.5 - d, 0, 1), Math.Clamp(d - r0 + 0.5, 0, 1));
                    if (cov <= 0) continue;
                    double rel = Math.Atan2(dy, dx) - start;
                    rel -= Math.Floor(rel / (2 * Math.PI)) * 2 * Math.PI;
                    if (rel > sweep) continue;
                    double l = DialMinLog + rel / sweep * (DialMaxLog - DialMinLog);
                    c.Blend(x, y, RateColour(Math.Pow(10, l)), 0.55 * cov);
                }
        }
        for (int d = (int)DialMinLog; d <= (int)DialMaxLog; d++)
        {
            double a = DialAngle(Math.Pow(10, d));
            double ca = Math.Cos(a), sa = Math.Sin(a);
            c.Line(cx + ca * R * 0.78, cy + sa * R * 0.78, cx + ca * R * 1.02, cy + sa * R * 1.02, Rgb.White, d == 0 ? 0.95 : 0.6, d == 0 ? 2 * u : 1.2 * u);
        }
        string lab1 = "x1";
        double a1x = DialAngle(1);
        c.Text(cx + Math.Cos(a1x) * R * 0.62 - Canvas.TextWidth(lab1, small) / 2.0, cy + Math.Sin(a1x) * R * 0.62 - Canvas.TextHeight(small) / 2.0, lab1, small, Rgb.White, 0.8);
        c.Text(cx - R * 0.95, cy + R * 0.80, "slow", small, SlowColour, 0.9);
        c.Text(cx + R * 0.95 - Canvas.TextWidth("fast", small), cy + R * 0.80, "fast", small, FastColour, 0.9);
        // Rate marker on the ring.
        double ar = DialAngle(info.Rate);
        var rc = RateColour(info.Rate);
        c.Line(cx + Math.Cos(ar) * R * 0.70, cy + Math.Sin(ar) * R * 0.70, cx + Math.Cos(ar) * R * 1.04, cy + Math.Sin(ar) * R * 1.04, rc, 1, 3.2 * u);
        c.FillCircle(cx + Math.Cos(ar) * R * 0.92, cy + Math.Sin(ar) * R * 0.92, 4.5 * u, rc, 1);
        // Sim clock: hands turn with sim time (long hand 10 ms per turn, short hand 1 s per turn). Smeared by the shutter
        // when fast, so speed reads as blur; crisp and crawling in slow motion.
        double face = R * 0.6;
        c.Circle(cx, cy, face, new Rgb(200, 205, 220), 0.35, 1 * u);
        for (int i = 0; i < 12; i++)
        {
            double a = i * Math.PI / 6;
            c.Line(cx + Math.Cos(a) * face * 0.86, cy + Math.Sin(a) * face * 0.86, cx + Math.Cos(a) * face, cy + Math.Sin(a) * face, Dim, 0.6, 1 * u);
        }
        double shutterSim = info.Rate * fx.TrailShutterS;
        Hand(c, cx, cy, face * 0.92, 1.6 * u, info.SimTimeS, LongHandPeriodS, shutterSim, new Rgb(140, 220, 255));
        Hand(c, cx, cy, face * 0.58, 3.2 * u, info.SimTimeS, ShortHandPeriodS, shutterSim, Rgb.White);
        c.FillCircle(cx, cy, 3 * u, Rgb.White, 1);
        string legend = "hand: 10 ms/turn";
        c.Text(cx - Canvas.TextWidth(legend, small) / 2.0, cy + R + 10 * u, legend, small, Dim, 0.85);
    }

    private static void Hand(Canvas c, double cx, double cy, double len, double width, double t, double period, double shutterSim, Rgb col)
    {
        double turns = t / period;
        double a = -Math.PI / 2 + 2 * Math.PI * (turns - Math.Floor(turns));
        double swept = shutterSim / period * 2 * Math.PI;
        if (swept > 0.05)
        {
            if (swept >= 2 * Math.PI) c.FillCircle(cx, cy, len, col, 0.14);
            else c.FillSector(cx, cy, 0, len, a - swept, a, col, 0.22);
        }
        c.Line(cx, cy, cx + Math.Cos(a) * len, cy + Math.Sin(a) * len, col, 1, width);
    }

    /// <summary>A "nice" step (1, 2 or 5 × 10^k) near <paramref name="raw"/>.</summary>
    public static double NiceStep(double raw)
    {
        if (!(raw > 0) || !double.IsFinite(raw)) return 1;
        double p = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        double m = raw / p;
        return (m < 1.5 ? 1 : m < 3.5 ? 2 : m < 7.5 ? 5 : 10) * p;
    }

    private void DrawScrubBar(Canvas c, AnimationFrameInfo info, double u)
    {
        var curve = _clip.Curve;
        double D = Math.Max(1e-9, curve.DurationS);
        int small = Px(1.4 * u);
        double bx0 = 24 * u, bx1 = c.Width - 24 * u, bw = bx1 - bx0;
        double barH = 12 * u, by0 = c.Height - 40 * u, by1 = by0 + barH;
        c.FillRect(0, by0 - 34 * u, c.Width, c.Height, new Rgb(0, 0, 0), 0.5);
        // Bar coloured by the rate at each video time: you see where the clip is slow (blue) and fast (amber).
        for (int x = (int)bx0; x < (int)bx1; x++)
        {
            double v = (x + 0.5 - bx0) / bw * D;
            double r = curve.IsHolding(v) ? 0 : curve.RateAt(curve.SimTimeAt(v));
            c.FillRect(x, by0, x + 1, by1, RateColour(r), 0.8);
        }
        // Ticks at equal sim-time steps, placed at their video times: dense where fast, wide where slow.
        double range = curve.EndSimS - curve.StartSimS;
        double step = NiceStep(range / 40);
        if (range > 0)
        {
            long k0 = (long)Math.Ceiling(curve.StartSimS / step), k1 = (long)Math.Floor(curve.EndSimS / step);
            if (k1 - k0 < 2000)
            {
                double lastLabelX = double.NegativeInfinity;
                for (long k = k0; k <= k1; k++)
                {
                    double ts = k * step;
                    double x = bx0 + curve.VideoTimeAt(ts) / D * bw;
                    bool major = k % 5 == 0;
                    c.Line(x, by0 - (major ? 9 : 5) * u, x, by0 - 1, Rgb.White, major ? 0.85 : 0.5, 1);
                    if (major)
                    {
                        string lab = TimeCurve.FormatSimTime(ts);
                        double lw = Canvas.TextWidth(lab, small);
                        if (x - lw / 2 > lastLabelX + 8 * u && x + lw / 2 < bx1)
                        {
                            c.Text(x - lw / 2, by0 - 11 * u - Canvas.TextHeight(small), lab, small, Dim, 0.8);
                            lastLabelX = x + lw / 2;
                        }
                    }
                }
            }
        }
        // Event starts: the slow-motion events (yellow chevrons), every other event as a small grey tick.
        var slowIds = new HashSet<int>(_clip.SlowMoments.Select(m => m.EventId));
        foreach (var m in _clip.Moments)
        {
            if (m.StartS < curve.StartSimS || m.StartS > curve.EndSimS || slowIds.Contains(m.EventId)) continue;
            double x = bx0 + curve.VideoTimeAt(m.StartS) / D * bw;
            c.Line(x, by1 + 1, x, by1 + 4 * u, new Rgb(200, 200, 210), 0.6, 1);
        }
        foreach (var m in _clip.SlowMoments)
        {
            if (m.StartS < curve.StartSimS || m.StartS > curve.EndSimS) continue;
            double x = bx0 + curve.VideoTimeAt(m.StartS) / D * bw;
            var col = new Rgb(255, 220, 90);
            c.Line(x, by0, x, by1, col, 1, 2 * u);
            c.Line(x - 4 * u, by1 + 6 * u, x, by1 + 1, col, 1, 1.5 * u);
            c.Line(x + 4 * u, by1 + 6 * u, x, by1 + 1, col, 1, 1.5 * u);
        }
        // Playhead.
        double px = bx0 + Math.Clamp(info.VideoS / D, 0, 1) * bw;
        c.Line(px, by0 - 4 * u, px, by1 + 4 * u, Rgb.White, 1, 2.5 * u);
        c.FillCircle(px, by0 + barH / 2, 5 * u, Rgb.White, 1);
        double ty = by1 + 8 * u;
        string left = $"video {info.VideoS:0.0} / {D:0.0} s";
        c.Text(bx0, ty, left, small, Dim);
        string mid = "ticks every " + TimeCurve.FormatSimTime(step) + " of sim time";
        c.Text((c.Width - Canvas.TextWidth(mid, small)) / 2.0, ty, mid, small, Dim, 0.85);
        string right = TimeCurve.FormatSimTime(curve.StartSimS) + " → " + TimeCurve.FormatSimTime(curve.EndSimS);
        c.Text(bx1 - Canvas.TextWidth(right, small), ty, right, small, Dim);
    }
}
