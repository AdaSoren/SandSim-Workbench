# Event animation export

Package one event, or a series of events, into a video where time slows down and speeds up, and where you can see and
feel that it does. Recording happens in the Event timeline while the sim plays. The **Animation** window turns the
recording into a clip with a time curve, previews it, and exports PNG frames plus MP4 (and GIF if you want one).

```
src/SandSim.Workbench/Animation/
  TimeCurve.cs          rate keys -> video time <-> sim time (eased log-rate, holds), formatting
  AnimationSpec.cs      the JSON spec: events/range, keys, look (render + effects), output
  AnimationPresets.cs   EventMoment (where each event starts and ends) + the auto / constant presets
  AnimationClip.cs      a spec resolved against a recording: range, frame sampling, body interpolation, crop
  AnimationRenderer.cs  CPU renderer: cells, trails, outlines, bodies, slow-mo tint, HUD (readout, dial, scrub bar)
  Canvas.cs             anti-aliased software canvas + 5x7 bitmap font
  AnimationExporter.cs  parallel PNG render -> ffmpeg MP4 / GIF, plus animation.json and timing.csv
  AdaptiveFrameStep.cs  finer recording at event starts
src/SandSim.App/SimWindow.Animation.cs   the Animation window
src/SandSim.Runner/AnimCommand.cs        `SandSim.Runner anim`: record headless and export
```

## In the app

1. **Record.** Load a scene, aim, launch. In the **Event timeline** window, tick **Adaptive frame step** first if
   you want smooth slow motion at the impact (see "Recording density" below). Then press **Play to end of event**.
   The timeline records a frame after every outer step while an event is active.
2. **Open the Animation window.** It opens with the app, or use **Animate...** in the Event timeline window.
3. **Events and range.** Every event in the recording is listed with its launch, start and end. Tick the ones you
   want (none ticked = all of them). The clip runs from the first launch minus **Lead** to the last end plus
   **Tail**, clamped to what was recorded. **Explicit range** sets start and end by hand.
   *Start* is predicted contact for a projectile (the workbench's straight-line prediction), or the first recorded
   frame where the event is Running after being Pending. Otherwise it is T0.
4. **Time curve.** The rate is sim seconds per video second: x0.001 plays 1 ms of sim in one second of video, and x10
   plays 10 s.
   - **Auto: slow at event starts, fast between** (the default). The **slow rate** (x0.001) runs from **Slow from**
     (0.5 ms) before each start to **Slow for** (2 ms) after it. Then the rate ramps, eased over **Ramp to fast**
     (10 ms of sim), to the fast rate for settling and venting. Before the next event it ramps back down. Quiet
     stretches *between* events take about **Quiet gaps take** (0.75 s) of video. The settling after the last event
     plays at the fast rate. With **Target length** (10 s) set, the fast
     rate is solved so the clip lasts that long. The slow parts are never sped up to fit, so a clip can come out
     longer than the target.
     Slow motion goes to the events **you launched** by default, or to the first event if none was launched from
     this session (e.g. scenario events). On v2, the model spawns its own events: one slug on ship-modular made 40
     secondary "impact of body N" events for debris and crates within 1 s. Slowing down for each of those gave a
     206 s clip. **Slow down for every event** (`auto.slowFor: "all"`) restores that behaviour. Every event still shows
     on the scrub bar as a small tick.
   - **Fastest mover: slow while fast things fly**: the rate follows the fastest thing moving at each moment. It
     is slow while something fast is in the air and speeds up as things settle, even where no event starts. See
     [Fastest mover](#fastest-mover) below. **This is the default** (Jon, 10 Dec) when the recording has speed data
     (a Speed overlay, as on claude-code-v2, or bodies, as on the stub's projectiles). Without speed data the
     default stays Auto: the mover would only have the rough displacement estimate (question 21 is open). Once you
     pick a preset, edit a key or load a spec, your choice sticks. Saved spec files without a `preset` field still
     load as auto.
   - **Constant rate**: one rate for the whole clip.
   - **Manual keys**: editing any key switches to this. Each key has a sim time (ms), a rate, an optional **hold**
     (a freeze frame of that many video seconds) and an optional label. You can also use **Add key at playhead**,
     **Hold 1 s at playhead** and **Fit to length** (scales every rate by one factor; holds keep their length).
   - **Easing**: *smooth* (default) eases log(rate) between keys, so speed-ups and slow-downs feel like ramps with no
     kink at a key. *log-linear* is an exponential ramp. *step* makes hard cuts.
   - The plot shows log rate against video time, with keys as dots, event starts in yellow and the playhead in white.
     Click or drag it to scrub.
5. **Preview.** The image at the top comes from the same renderer as the export, at preview size, so it matches the
   export frame for frame. Use Play/Pause, |< and the scrub slider, with Loop on or off. Below the image you see the
   sim time, the rate, and which recorded frame(s) are being shown. An amber line warns when the recording has fewer
   frames per video second than the output fps at that point, so the preview is holding or blending.
6. **Look.**
   - **Overlay**: follows the View panel by default (Material, Temperature, Game, Phase, etc.).
   - **Between recorded frames**: *blend* (default) cross-fades cells and moves bodies smoothly between their
     recorded positions. *hold* shows exactly the last recorded frame. *nearest* snaps to the closest one.
     Blend never cross-fades across a launch or an impact (a launched event's launch or start / predicted contact, or
     an event going from Pending to active between two frames), nor across a gap more than 4x longer than the gaps
     either side: there it holds the earlier frame, so post-impact damage can't fade in before the projectile
     arrives. Where frames are dense this is one short gap and looks the same as before.
   - **Bodies**: a launched projectile's body marker (matched to its track by the body's event id) rides the
     predicted track while it flies, so it stays inside the yellow predicted outline; after contact it moves from the
     contact point to its next recorded position. Fragments and other bodies are drawn as recorded.
   - **Framing**: *around the events* (default) covers the event outlines, the projectile path and the cells that
     changed, plus a margin, grown to the output aspect. *whole ship* frames the ship's solid and liquid cells (gas
     such as air left out) at the start of the clip plus a 4% margin, grown to the output aspect (whole grid if there
     is no ship). *current view* takes what the main view shows now (pan and zoom) and stores it as a cell rectangle
     in the spec ("Capture current view" updates it), so packages and headless renders reproduce it. You can also
     pick *whole grid* or *manual* cells. Runner: `--crop full|event|ship|zoom|x,y,w,h|view:x,y,w,h` on `anim` and
     `pack anim`.
   - **Zoom to event** (`--crop zoom`, spec `"crop": "zoomToEvent"`) is a moving, tracking camera. It starts on the
     *whole ship* box, zooms in close while following the incoming shot, stays close through the impact while
     following the most energetic moving debris, and eases back out to the whole ship. The preview, the export and
     the runner all use the same camera: the track is computed once per clip from the recording, so scrubbing
     backwards, re-exporting and headless renders give exactly the same frames.
     - *Zoom closeness* (Look section, shown for zoom to event; spec `"zoomCloseness"`, runner `--zoom-closeness K`
       on `anim` and `pack anim`): how many times closer the close-up is than the whole-ship shot (close-up height =
       whole-ship height / K). Range x1.5 to x20, default **x6**. Specs without it, including ones saved before this
       option existed, load with x6; out-of-range values are clamped and nonsense (0, negative, NaN) gives x6. The
       close-up is never less than 16 cells high. On the Tynan, x6 shows the hit area and the hull interior around it.
     - *Target*: while a launched projectile is on its predicted flight, its predicted position (the same track the
       yellow outline and the body marker use, so it moves smoothly between sparse frames). Before the launch, its
       start point. After contact, the moving bodies (fragments, debris, loose bodies, interpolated between recorded
       frames): bodies slower than 1 m/s, outside the grid, or larger than a quarter of the ship are ignored; kinetic
       energy is ½ m v² (mass from the sim, else the cell count). The target is the energy-weighted centre of the
       bodies within half of the top energy (weight = KE − ½ top KE), so when two fragments trade the top rank the
       target slides between them instead of jumping. When nothing moves, the camera holds the last target: the
       impact point when the shot has just stopped, or the centre of the event outline for an event with no
       projectile (a blast).
     - *Smoothing*: the target track is sampled every 1/60 s of video and smoothed with a Gaussian (sigma 0.25 s of
       video). Because it is computed in advance the smoothing has no lag; it rounds sudden changes (such as the stop
       at contact) over about half a second, so the camera pans without jerks.
     - *Framing*: the size goes from the whole ship to the close-up in log space (a steady zoom). During the zoom the
       target's place in the frame moves from where it is in the whole-ship shot to the centre, so the camera dives
       onto the shot and never loses it. The camera always has the output aspect and is kept inside the grid: near an
       edge it is shifted in, never shrunk.
     - *Focus events*: the events you launched in the clip (else its first event), so a far-away secondary impact
       (such as a ricochet hitting the other end of the ship) does not pull the camera. Several launched events: in
       for the first contact, out after the last one settles.
     - *Timing* (video time, unchanged): zoom in from the launch to just before the predicted contact (fully in 15% of
       the approach, at most 0.3 s, before contact). The zoom in lasts at least 0.6 s, so a very short approach starts
       it before the launch; if the clip starts after the launch it zooms from the clip start, and if it starts at
       the contact it starts zoomed in. It holds at least 1 s after contact and until the events settle, then zooms
       out over 1.2 s, finishing by the end of the clip. If the clip ends too soon after contact for a zoom out
       (under 0.5 s), it ends zoomed in.
     - *No move*: with no event, or a close-up less than 1.25 times closer than the whole ship (a tiny grid), the
       camera stays on the whole ship; a clip under 0.3 s stays on the close-up at the impact point.
     - The Animation window shows the plan (zoom times and factor) under the Framing combo, with the zoom closeness
       and the ship margin; the runner logs it as `camera: zoom in ... (x6.00 tracking event 1)`.
   - **Effects** (each one can be switched off):
     - **Rate readout**: big "x0.001", the sim time, and "1 s of video = 1.000 ms of sim".
     - **Dial**: a log rate gauge from x0.0001 to x100 with a marker, plus a sim clock. The long hand turns once per
       10 ms of sim and the short hand once per 1 s. In slow motion the hands crawl; when fast they smear into a blur
       over the shutter.
     - **Scrub bar**: coloured by rate (blue is slow, amber is fast, violet is a hold), with ticks at equal sim-time
       steps placed at their video times. Ticks bunch up where the clip is fast and spread out where it is slow, so
       the spacing shows the warp. Event starts are marked in yellow.
     - **Trails**: bodies and the predicted projectile leave trails covering *rate × trail shutter* of sim time.
       Matter that was not there at the clip start (debris, spray) leaves fading streaks from earlier recorded
       frames. Trails are short and crisp in slow motion and long when fast.
     - **Slow-mo tint**: a cool tint and a vignette that strengthen below x1 and are fully on at x0.001 or on a hold.
     - **Event outlines**, **Bodies**, **Projectiles (predicted)**, **Title**.
7. **Export.** Pick the resolution (480p to 4K, or custom) and 30 or 60 fps, set the folder and name, and choose MP4,
   GIF and Keep PNG sequence. Then press **Export**. Rendering runs on worker threads, with a progress bar and
   Cancel. The folder gets:
   - `frames/frame_00000.png ...`: the PNG sequence;
   - `<name>.mp4`: H.264 (libx264, yuv420p, CRF 18, faststart), and `<name>.gif` (palette, 640 px wide by default);
   - `animation.json`: the spec as exported;
   - `timing.csv`: per output frame, the video time, sim time, rate, hold flag, the recorded frames used and the
     blend weight.
   ffmpeg is `/usr/bin/ffmpeg` if present, else `ffmpeg` on PATH, or `output.ffmpeg` in the spec. The default folder
   is `~/SandSimAnimations/<name>-<yyyyMMdd-HHmmss>/`.
8. **Save spec / Load spec** keeps everything above as JSON. With an **auto** or **mover** spec, loading it into a new recording
   regenerates the keys for that recording. With a **manual** spec, the keys are used as saved (they are in sim
   seconds, so they only make sense for a similar recording).

## Headless

```
dotnet run --project src/SandSim.Runner -- anim --model claude-code-v2 --scenario scenarios/v2/ship/k2-2-cargo-slug.json \
    --out ~/SandSimAnimations/demo --name demo --max-sim 1.0 --target 12 [--spec my-anim.json] [--fps 60] [--gif]
```

This loads the scene, launches the scenario's first event (or a default projectile with `--scene`), and plays to the
end of the event with adaptive recording (`--fine 5e-5 --fine-span 3e-3`; turn it off with `--no-adaptive`). It stops
at `--max-sim` seconds of sim or a `--wall-cap` of wall time. Then it exports and writes `still-N.png` at `--stills`
fractions of the clip.

Without `--preset` (and without `--spec`), the runner picks the same default as the app: `mover` when the recording
has speed data, else `auto`. It logs which one it picked. `--preset mover` forces the fastest-mover curve
(`--target` sets its target length too). It also takes `--ref-speed M/S`, `--still M/S`, `--ramp VIDEO_S`,
`--mover-source auto|speed|bodies|displacement` and `--mover-mapping log|inverse`. `--interp blend|hold|nearest`
sets how frames between recorded frames are drawn. `--stills-sim 0.0016,0.03` adds stills at those sim times
(`still-sim-N.png`), which are the same moments whatever the curve.

**A/B renders** (`--ab mapping` or `--ab interp`) record once and render the same recording twice, with one
setting changed, into `<out>/<A>/` and `<out>/<B>/`. Each gets its own MP4, stills and `mover-speed.csv`. The
runner then writes `<out>/<name>-ab-<what>.mp4`: both halves side by side at the same video time (960×540 each),
with a label strip above each half. Labels use the workbench's own font, so ffmpeg needs no `drawtext`. If one
side is shorter, it holds its last frame and its label says "(ended)". `mapping` compares `log` (A) with
`inverse`, i.e. constant screen speed (B). `interp` compares `blend` (A) with `hold` (B). The log line
says which data the speed came from. `mover-speed.csv` in the output folder lists, for each recorded frame, the sim
time, the measured speed and the resulting rate. `--preset` also overrides the preset of a `--spec` file.

UI check (dev): `xvfb-run -a dotnet run --project src/SandSim.App -- --model stub --shot out.png` launches a laser
pulse, plays it out, opens the Animation window at 40 % of the clip, reads the window back to `out.png` and exits.
This caught an ImGui assertion (`EnterReturnsTrue` on InputDouble) that unit tests can't reach.

## Spec JSON

```json
{
  "version": 1,
  "name": "hull hit",
  "eventIds": [1],                       // empty = all recorded events
  "startSimS": null, "endSimS": null,    // null = from the events
  "leadS": 0.001, "tailS": 0,
  "easing": "smooth",                    // smooth | logLinear | step
  "preset": "auto",                      // auto | mover | constant | manual (a file without it loads as auto)
  "auto": { "slowRate": 0.001, "fastRate": 0.1, "slowLeadS": 0.0005, "slowSpanS": 0.002,
            "rampS": 0.01, "gapVideoS": 0.75, "slowFor": "launched", "targetDurationS": 10 },
  "mover": { "mapping": "log",           // log | constantScreenSpeed
             "screenSpeedMs": 0,         // constantScreenSpeed only; 0 = slowRate × reference
             "slowRate": 0.001, "fastRate": 0.1, "referenceSpeedMs": 0, "stillSpeedMs": 0, "rampVideoS": 0.5,
             "minCells": 4, "topFraction": 0.005, "source": "auto", "cropOnly": true, "targetDurationS": 10 },
  "keys": [ { "simTimeS": 0.0123, "rate": 0.001, "holdS": 0.5, "label": "impact" }, { "simTimeS": 0.05, "rate": 2 } ],
  "render": { "overlay": "material", "width": 1280, "height": 720, "fps": 30, "interpolation": "blend",
              "crop": "event", "cropMargin": 0.35,
              "effects": { "rateReadout": true, "dial": true, "scrubBar": true, "trails": true, "trailShutterS": 0.25,
                           "slowMoTint": true, "tintStrength": 0.6, "title": true, "eventOutlines": true,
                           "bodies": true, "projectiles": true } },
  "output": { "folder": "", "mp4": true, "gif": false, "gifWidth": 640, "keepPngs": true, "crf": 18, "ffmpeg": "" }
}
```

Comments and trailing commas are accepted. Unknown fields are ignored. Bad values are clamped: keys with rate ≤ 0 are
dropped, sizes are made even (yuv420p needs that) and fps is capped at 120. A file with a newer `version` is refused.

How the time curve maps time: keys sit on the sim-time axis. Between keys, log(rate) is interpolated (eased), and
video time is ∫ dt / rate over sim time, plus holds. The integral is tabulated (96 Gauss-Legendre samples per key
segment) and inverted by binary search, so lookups are cheap. The tests check it against the closed form for a
log-linear ramp.

## Fastest mover

The **Fastest mover** preset (`"preset": "mover"`) sets the rate from how fast things are moving, frame by frame.
It sits next to Auto and Constant and does not change them.

1. **Measure: the fastest mover in each recorded frame**, inside the framed region (**Only inside the frame**, on
   by default, so debris that has left the shot doesn't keep the clip slow). The data source is chosen in this order
   (**Speed from**: auto), and the window shows which one was used:
   - **Speed overlay** (m/s per cell), if the recording has it. claude-code-v2 records it. Each frame's speed is the
     one reached by the k-th fastest moving cell, where k = max(**Min cells** (4), **Top %** (0.5 %) of the moving
     cells). That is the 99.5th percentile, but never fewer than 4 cells, so one bad cell can't make the clip
     slow. Cells at or below 1 m/s don't count as moving. Body velocities are added on top when the model reports
     bodies. Frames without the overlay are skipped.
   - **Body velocities**, if there is no Speed overlay but the model reports bodies (the stub does). The fastest
     body whose centre is in the frame counts. A body smaller than Min cells is ignored, but a body reported with
     0 cells (size unknown, as the stub's projectile is) counts.
   - **Cell displacement** (rough), if there is neither. Material changes between consecutive recorded frames: the
     typical run of changed cells along rows and along columns, whichever is smaller, divided by the frame gap.
     This undercounts small fast things (a run can't be longer than the mover) and counts melting or burning as
     motion. The UI shows it in amber.
   - None (one frame, nothing recorded): the clip plays at the fast rate.
   Speeds above 100 km/s are treated as bad data.
2. **Map speed to rate.** There are two mappings (**Mapping**, `mover.mapping`; A/B test requested by Jon, 10 Dec).
   The default is **log**:
   - **constant screen speed** (`"constantScreenSpeed"`, runner `inverse`): rate = screen speed / speed, clamped
     to [slowest, fastest]. Inside the clamp, rate × speed is the same for every speed, so the fastest mover
     always covers the same sim distance per second of video and crosses the picture at the same pace. Screen speed
     0 (default) means slowest rate × reference speed, so the reference speed plays at the slowest rate. With a
     **Target length**, the screen speed is solved instead, and the slowest and fastest rates stay as set. So,
     unlike log, a short target can make the impact itself play faster than the slowest rate. The still speed is
     not used.
   - **log**, described below, linearly in log-log. At or above the **Reference speed**, the rate is the **Slowest
   rate** (x0.001). At or below **Still below**, it is the **Fastest rate**. In between, log(rate) falls linearly
   with log(speed), so the mapping is monotonic and clamped. Reference speed 0 (default) means the launched
   projectile's speed, else 1000 m/s. Still below 0 (default) means reference / 20, i.e. 50 m/s for a 1 km/s
   slug. The first version used a fixed 1 m/s. On ship-modular (zero-G) that never let the clip speed up, because
   debris keeps flying at ~300 m/s for the whole second (see the demo below).
3. **Smooth** with **Ramp** (0.5 video seconds per ×10). The rate may change by at most one decade per that much
   *video* time, measured with the smoothed rates themselves. A backward pass starts slow motion early enough to be
   fully slow when the fast thing appears; a forward pass lets the rate climb back gradually afterwards. Smoothing
   only ever lowers the rate, so slow motion is never averaged away. The limit holds at every instant for
   log-linear easing; with the default smooth easing it can peak about 1.5× higher in the middle of a key segment.
4. **Keys**: one per recorded frame, with runs of equal rate thinned out. They are eased by the spec's easing like
   any other keys, so the rate plot, scrub bar, dial and export all use this curve. With **Target length** (10 s)
   set, the fastest rate is solved (bisection in log space) so the clip lasts that long. The slowest rate is never
   changed to fit. The keys are regenerated whenever the recording or a setting changes. Editing a key switches to
   manual.
5. **Rate plot**: with **Speed line** on, the measured speed is drawn as a faint blue line on its own log scale,
   between dotted *still* and *reference* guides, so you can see the rate answer the speed.

In the app, the measurement (the slow part: one pass over the Speed overlay per frame) is cached and redone only when
the range, the frame, the source or the outlier settings change. Rates, ramp and target only rebuild the keys.

## A/B renders, 10 Dec

Jon asked for A/B tests of the rate mapping (question 16) and of the interpolation (question 6). Both use the
ship-modular slug demo (claude-code-v2, `scenarios/v2/ship/k2-2-cargo-slug.json`, fastest mover, target 12 s,
1 s tail, 1280×720 at 30 fps). Each pair comes from one recording (`--ab`), so A and B show exactly the same sim
data.

```
dotnet run --project src/SandSim.Runner -- anim --model claude-code-v2 --scenario scenarios/v2/ship/k2-2-cargo-slug.json \
    --out /workspace/sand-sim-workbench-shots/anim-ab-mapping --name anim-demo-mover --preset mover --ab mapping \
    --max-sim 1.0 --after 1.0 --wall-cap 420 --target 12 --mem-mb 2048 --budget 900 --stills-sim 0.0016,0.03,0.4
# interpolation: --out .../anim-ab-interp --ab interp --mover-mapping log --stills-sim 0.001025,0.00131,0.00197,0.00412,0.0105
```

**Mapping** (`/workspace/sand-sim-workbench-shots/anim-ab-mapping/`: `log/`, `inverse/`,
`anim-demo-mover-ab-mapping.mp4`). Both clips are 12.00 s (361 frames).

| | A: log | B: constant screen speed |
|---|---|---|
| solved | fastest rate x770 (never reached: debris never drops below the 50 m/s still speed) | screen speed 25.5 m of sim per video s |
| impact (1.6 ms) | x0.0018, reached at 1.44 s of video | x0.026, reached at 0.07 s |
| 30 ms | x0.013, at 3.5 s | x0.045, at 0.65 s |
| 400 ms | x0.020, at 9.0 s | x0.049, at 5.0 s |

With the same 12 s, log spends its time on the impact: the first 30 ms take 3.5 s of video. Constant screen speed
spends it on the flying debris: the impact is over in a few frames, and the ~300 m/s debris crosses the hull at an
even pace for the rest of the clip. The pace stays steady because rate × speed is constant, but the penetration
itself is barely visible. Without a target, constant screen speed defaults to 1 m of sim per video second, which
puts the impact at x0.001 but makes this clip about 4 minutes long, because the debris is always at 300 m/s. The
matching stills are `still-sim-1..3.png` (same sim time in both) and `still-1..3.png` (same video time).

**Interpolation** (`/workspace/sand-sim-workbench-shots/anim-ab-interp/`: `blend/`, `hold/`,
`anim-demo-mover-ab-interp.mp4`). Same curve, both 12.00 s. The recording hit the 2 GB cap and was decimated
(272 frames kept), so right after impact recorded frames are about 0.3 ms of sim apart. At x0.0011–0.002 that is
0.15–0.3 s of video per recorded frame. In this gap:

- **hold** freezes the picture and then jumps: around 1.0–1.3 ms of sim, one recorded frame stays on screen for
  about 7 video frames;
- **blend** keeps moving: cells cross-fade and bodies glide between their recorded positions, but you see debris
  half-faded in before the recording has it.

Picked stills (same moments in both):

- `still-sim-2.png`, sim 1.31 ms, blend weight 0.67: blend shows the debris bodies (#1, #3, #4, #9) fanning out
  with velocity arrows; hold still shows the earlier frame, with the slug just entering the hull and no debris yet.
- `still-sim-4.png`, sim 4.12 ms, blend weight 0.50: blend already shows the slug's secondary impact on the
  shelf ("event 2", with its outline and path). Hold shows the earlier frame, where nothing has happened there
  yet.

Further out (≥ 10 ms) both look the same, because recorded frames are dense enough for the rate there.

## Recording density

Animations need frames, and the recording is the only source: `ISimHarness` has no re-sim, and `BeginReplay`
isn't implemented by the current models. So set the density **before** you play the event:

- **Event frame step** (Event timeline window, default 1 ms) caps the outer step while an event is active.
- **Adaptive frame step** (off by default; on in `SandSim.Runner anim`). The step is **fine** (default 0.1 ms in the
  app, 0.05 ms in the runner) for the first **span** (5 ms / 3 ms) after each event start. After that it grows in
  proportion to the time since the start, which puts frames evenly in log time, until it reaches the event frame step.
  The window shows an estimate: frames ≈ span/fine · (1 + ln(T/span)) while the step is growing. With the defaults
  that is about 250 frames for a 100 ms event.
- **Per-event step**: the *rec step (ms)* column in **Events + frames**. It replaces the event frame step for that
  event while it is active, and adaptive refinement still applies on top. With several events active, the smallest
  step wins.
- **Keep recording after events (s)** (Event timeline window, default 0): once the last active event settles,
  recording carries on for this much sim time, at most one frame every **every (ms)** (default 5 ms). This catches
  settling, venting and debris drifting. On the v2 models an event hands off to the slow layer within a few ms, and
  that is where most of the motion is. These frames come from Play or Step: *Play to end of event* stops when the
  events stop. In the Animation window, **Include the ... recorded after** extends Tail to cover them. In the runner
  it is `--after S`, which steps with dt growing in proportion to the time since the event ended (1 ms to 20 ms).
- The projectile approach cap (Approach cells / frame) still applies while a projectile is in flight.

Limits:

- **Memory.** A frame stores every supported overlay as float32: cells × overlays × 4 bytes. That is 1 MB for the stub's
  256×160 grid, several MB on the v2 ship scenes, and about 42 MB on `pulsar4x-tynan` (1983×617). An overlay that is
  bit-for-bit the same as the previous frame's (a ship at rest while the projectile approaches, component ids) is
  stored once. The memory cap defaults to a sixteenth of the machine's memory, between 256 MB and 1 GB (Event
  timeline panel: **Memory cap (MB)**); the frame budget defaults to 400 (up to 4000). Over either, interior frames
  are thinned: outside the approach/impact windows first (every other frame, as before), then evenly inside them.
  A window runs from each launch to 1 ms after the predicted contact, and the frames either side of the contact
  are never dropped. The window warns when the estimate for a 100 ms event goes over the cap. The runner has
  `--mem-mb` and `--budget`.
- **Finer steps cost sim time.** Every recorded frame is an outer step, and the model has to do its own sub-steps
  inside each one. A 0.05 ms step through a 1 s settle is 20 000 steps, and adaptive exists to avoid that.
- **No re-record.** You can't record an event again at a finer step after the fact. Set the density, reload, and
  launch again.
- **Blending is not physics.** Between recorded frames the cells cross-fade and bodies move in straight lines. At
  x0.001 and 30 fps you need a recorded frame every 33 µs of sim for one frame per video frame. The preview tells you
  where the recording is sparser than the video.

## Tests

`tests/SandSim.Workbench.Tests/AnimationTests.cs` covers:

- the time curve: constant rate, real time, the closed-form log-linear integral, monotone mapping and round trip,
  smooth easing with no kink, step easing, holds (middle, start and end), frame times, scale-to-duration, and the
  readout formats;
- spec JSON: round trip, hand-edit tolerance and defaults, the newer-version refusal;
- the presets: slow at the start and fast after, solving the target length, quiet gaps, constant rate;
- frame sampling: blend, hold, nearest, clamping;
- adaptive step: the cap, and the estimate against simulated stepping.

`FastestMoverTests.cs` covers the fastest-mover preset:

- the mapping: monotonic and clamped over nine decades of speed, linear in log-log, the ends and NaN;
- smoothing: only ever slower, fully slow while the fast thing flies, starts before it, back to fast far away, the
  log-rate slope per video second stays under the ramp limit, and 0 is the identity;
- keys and target length: the solved fastest rate hits the target and the slowest rate is kept;
- measurement: outlier cells and out-of-region cells ignored, the source order (Speed overlay, bodies,
  displacement, none) with its UI note, a requested source that wasn't recorded, and bodies off-grid, too small or
  of unknown size;
- the spec: mover round trip, older specs without `mover`, clamping hand edits;
- existing modes unchanged: `TimeCurve.RateAt` now uses binary search (the mover makes hundreds of keys), checked
  against the old linear scan on 300 random keys for all three easings.

`AnimationSessionTests.cs` runs the real session on the stub:

- adaptive recording gives fine frames first and coarse ones later;
- a per-event step replaces the global one;
- record, auto preset, render (deterministic), then export the PNGs, timing.csv and animation.json, and the MP4 with
  ffmpeg when `/usr/bin/ffmpeg` exists.

## Questions for Jon

1. **Default slow rate x0.001, from 0.5 ms before to 2 ms after each event start, ramping to fast over 10 ms of sim.**
   That suits km/s impacts on cm cells. Do you want the defaults to scale with the event instead (e.g. slow for 5 %
   of its duration), or by kind (laser, blast, projectile)?
2. **Target length 10 s by default, with the fast rate solved to fit.** Is a fixed length the right default, or would
   you rather pick a fixed fast rate (e.g. x0.1) and let the length fall out?
3. **"Event start" for a projectile = predicted contact (straight line, no gravity).** That is the moment worth
   slowing down for, but the prediction can be off for spinning, glancing or gravity-bent shots. Should the start be
   the first frame with damage or a new body instead?
4. **Rate convention**: "x0.001" means sim seconds per video second. Would you prefer it shown as "1000× slower" /
   "10× faster", or as "1 ms per second"? The readout shows both "x0.001" and "1 s of video = 1.000 ms of sim" for now.
5. **Dial**: the long hand is 10 ms per turn and the short hand 1 s per turn, fixed, so you can feel the change.
   Would you rather have hands that adapt to the clip (one turn per clip-length decade)?
6. **Interpolation default = blend.** Cross-fading cells is smooth, but it shows states the sim never had (ghosting).
   *Hold* is honest but steppy in deep slow motion. Which should be the default?
   **A/B test requested by Jon, 10 Dec.** See [A/B renders, 10 Dec](#ab-renders-10-dec). Blend stays the default
   until Jon picks.
7. **Particle streaks** only cover matter that was not there when the clip started (debris, spray, the projectile),
   so damaged structure doesn't smear. Do you also want streaks on moving structure (e.g. from the Speed overlay)?
8. **Export defaults**: 1280×720, 30 fps, H.264 CRF 18, PNGs kept, folder `~/SandSimAnimations/<name>-<time>`. Any
   preference: bigger default, 60 fps, delete PNGs, or a project folder?
9. **Recording density**: adaptive is *off* by default in the app (so recordings and play speed don't change behind
   your back) and *on* in the runner's anim command. Should it be on by default in the app too?
10. **Memory**: frames store every overlay. Would you accept storing only the overlays an animation needs (e.g.
    Material + Temperature + Pressure) to fit 3–5× more frames in the same 256 MB?
11. **Sound**: "felt" could also mean audio, e.g. a low rumble whose pitch follows the rate, or a whoosh on ramps.
    Worth adding to the MP4?
12. **Secondary events**: v2 sims spawn "impact of body N" events, and by default they get no slow motion of their
    own (only the events you launched do). Should big secondary impacts, e.g. above some speed or mass, get a short
    slow-down too? `EventStatus` carries no speed or mass, so that would need a contract addition or name parsing.
13. **Series of events**: quiet gaps between events are crossed in about 0.75 s. Would you rather they were cut out
    entirely (a jump cut with a "+2.3 s" card)?

### Fastest mover

14. **Reference speed = the launched projectile's speed** (else 1000 m/s) gets the slowest rate, x0.001. Is "as
    slow as the auto preset's impact" right, or should the projectile itself (at 1 km/s, 1 m per second of video
    at x0.001) be allowed to look faster than the debris?
15. **Still below = reference / 20** (50 m/s for a 1 km/s slug) gets the fastest rate. A fixed 1 m/s gave an 89 s
    clip on ship-modular, because zero-G debris never slows. Is a ratio to the projectile speed right, or would you
    rather the still speed came from the scene (e.g. lower with gravity, where things do settle)?
16. **Mapping linear in log-log** between still and reference. An alternative is rate ∝ 1/speed, i.e. a constant
    on-screen speed for the fastest mover, clamped to [slowest, fastest]. That keeps the fastest thing moving at the
    same pixels per second throughout, but it ties the slope to the slowest/fastest ratio. Do you prefer that?
    **A/B test requested by Jon, 10 Dec.** Both are now selectable (`mover.mapping`). See
    [A/B renders, 10 Dec](#ab-renders-10-dec). Log stays the default until Jon picks.
17. **Outliers**: the 99.5th percentile of the moving cells, but at least 4 cells, inside the frame. Is that enough
    to stop single-cell gas or spall from keeping the clip slow, or should it be mass-weighted (Density overlay)?
18. **Ramp 0.5 video s per ×10**: going from x0.001 to x0.1 takes about 1 s of video each way. Faster or slower?
19. **Target length 10 s** solves the fastest rate, same as auto. When the slow parts alone are longer than the target
    (a long fast flight), the clip comes out longer. Should the target also be allowed to raise the slowest rate?
20. ~~**Default preset** stays *auto*. Should *fastest mover* be the default for v2 models (which record Speed) and
    auto for the rest?~~ **Answered (Jon, 10 Dec): yes.** Fastest mover is now the default in the app and the
    runner when the recording has a Speed overlay or bodies; otherwise auto (see 21).
21. **Displacement fallback** is rough (still open: models without a Speed overlay or bodies keep auto as the default): it undercounts small fast things and counts melting as motion. For models
    without Speed or bodies, would you rather the mover preset refused and fell back to auto?

### A/B follow-up (10 Dec)

22. **Constant screen speed with a target length** solves the screen speed, so on ship-modular the impact plays at
    x0.026 and is over in about 0.1 s of video (see [A/B renders](#ab-renders-10-dec)). Should the slowest rate be a
    hard minimum duration instead, e.g. "always at least 1 s of video for the impact"? The rest would then be fitted
    to the target, as the log mapping does with its fastest rate.
23. **A/B renders share one recording**, and the recording was decimated to 272 frames by the 2 GB memory cap, which
    is what makes hold steppy right after the impact. Should the A/B (and the default runner run) record with a bigger
    cap or only the needed overlays (question 10), so hold is judged on a denser recording?
24. **Side-by-side layout**: 2 × 960×540 with a 40 px label strip (1920×580). Would you rather have them stacked
    top/bottom (the ship scenes are wide) or have the two halves at full 1280×720?
