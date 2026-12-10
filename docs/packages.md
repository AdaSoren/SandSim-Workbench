# Packages (.sandpack)

A package is one file that holds a recorded event with everything needed to look at it again: the setup (model and
its commit, scene, sim settings, launches), every Event timeline frame exactly as recorded, and the Animation window's
spec plus any exported video. It answers "what did I fire, at what, with which build, and what did it look like"
without re-running the sim (the sims can't replay; see the Event timeline notes).

## In the app

**Event timeline window, top row:** a path box, **Save package...** and **Load package...**.

- **Save package...** writes the *live* recording to the path (`.sandpack` is added if missing). It stores:
  - the setup (model, scene, settings and launches);
  - every frame in the timeline;
  - the Animation window's spec, if one has been set up (a preset was chosen or there are keys);
  - the MP4/GIF from the last successful export, if there is one.

  Saving runs on a worker thread and only reads published state. The sim keeps running and is not paused.
- **Load package...** opens the file **read-only**:
  - The Event timeline shows the package's frames (scrub, Play, Step) and a pink `PACKAGE (read-only)` block. It lists the model with its commit and live/frozen, the scene and grid, when and by which workbench commit the package was saved, the frame-step settings, the launches, and the note.
  - The viewport shows the package's grid and materials (labelled `PACKAGE <file> (read-only)`).
  - If the package has an animation spec, the Animation window loads it and animates the package's frames. Export from there works as usual.
  - **Close package** returns to the live sim.
  - Loading never steps, loads, pauses or edits the live sim. Its own timeline is kept and comes back on Close. While a package is open, the recording settings (frame step, budget, Clear) are hidden because they belong to the live session.
- **Animation window, bottom:** **Save package...** does the same as the timeline button and uses the timeline's path box. While a package is open, the button is replaced by a note.

The default path is `/workspace/sand-sim-workbench-shots/packages/recording.sandpack` when that folder's parent exists. Otherwise it is `~/SandSimPackages/`.

## Headless (runner)

```
# Record a scene + launch spec and save a package (then reload it and check every frame matches)
SandSim.Runner pack make --model claude-code-v2 --scene ship-spaced --launch shot.json \
    --out /workspace/sand-sim-workbench-shots/packages/shot.sandpack [--note "text"] \
    [--anim anim.json] [--attach clip.mp4] [--max-sim 2] [--wall-cap 900] \
    [--frame-step S] [--fine S --fine-span S] [--after S] [--budget N] [--mem-mb MB] \
    [--png DIR [--overlays material,temperature,damage,speed] [--scale 2]]

# Manifest, settings, launches and the frame list
SandSim.Runner pack info shot.sandpack

# Are two recordings the same? (frame count, times, kinds, events, every overlay bit for bit)
SandSim.Runner pack diff a.sandpack b.sandpack

# Two frames of one package, overlay by overlay
SandSim.Runner pack same a.sandpack 1 48

# Contact sheet: rows = packages, columns = sim times (latest frame at or before each), cropped in world metres
SandSim.Runner pack sheet --pkg "old=a.sandpack" --pkg "new=b.sandpack" --times-us 72,120,200,400,1000 \
    --overlay damage --crop 1.6,3.4,3.4,5.0 --cell 200 --out sheet.png
# Game view with several gas colour modes: one row per package per mode (see gas-colours.md)
SandSim.Runner pack sheet --pkg "new=b.sandpack" --times-us 88,280,1112 --overlay game --gas heat,brightness,alpha \
    --crop 1.6,3.4,3.4,5.0 --cell 300 --out gas.png

# PNGs of a package's frames (+ frames.csv, animation.json and any stored videos)
SandSim.Runner pack export shot.sandpack --out DIR [--overlays material,temperature,damage,speed,game,phase] \
    [--gas heat|brightness|alpha[,...]] [--frames all|harness|ends|0,5,-1|3..9] [--scale 2]
# (game is written to DIR/game, DIR/game-brightness, DIR/game-alpha, one folder per gas mode)
```

- `pack make` uses the same SimSession path as the app. It loads the model and scene, launches the spec(s) and runs Play to end of event. Settings are the session defaults unless you pass flags, so a package made headless matches what the app records with untouched settings.
- `--launch` takes one event spec as saved by the Shot panel (`{"type":"projectile",...}`). `--scenario` takes the scene and events from a scenario file. Its events are launched in order at their `atTimeS`.
- With `--png DIR`, `pack make` writes PNGs from the live recording to `DIR/live` and from the reloaded package to `DIR/loaded`, then compares them byte for byte. The exit code is non-zero on any difference.
- PNGs use the same colouring as the rest of the runner (`OverlayColorizer` + `PngWriter`), one cell = `--scale` pixels. The files are `DIR/<overlay>/f00012.png`, numbered by timeline frame index.

## Format (version 1)

A zip. Text is UTF-8 JSON with camelCase names and enums as strings. NaN and Infinity are written as the strings `"NaN"` and `"Infinity"`.

| entry | contents |
|---|---|
| `README.txt` | Human summary: model, scene, frames, launches, note, layout. |
| `manifest.json` | `kind: "sandsim-package"` and `format: 1`; `savedUtc`, `savedBy`, `note`. Workbench `workbenchCommit` and `workbenchDirty`. Model: `model`, `modelDisplayName`, `modelCommit` (full SHA), `modelSource` (live or frozen). Scene: `sceneKey`, `sceneId`, `sceneSource` (official, neutral or native), `sceneFile`, `sceneNote`, `scenarioFile`. `settings`: step dt, event frame step, approach cells per frame, play-to-end cap, adaptive step, record-after, frame and memory budgets, decimations, per-event steps. `launches`: in order, each with event id, sim time, kind, name and the spec JSON exactly as launched. Recording: `grid`, `frameCount`, first and last sim time, `overlayEncoding`, `overlays`, `hasAnimation`, `attachments`. |
| `scene.json` | The scene as loaded. Official v2 scenes store the SceneSpec. Workbench scenes store the WorkbenchScene. Model-native scenes store the model's `source/scenes/<id>.json`, but only when the plugin was built from that frozen source (see `sceneNote`). |
| `scenario.json` | The scenario, if one was loaded in the app. |
| `steps.csv` | Every outer step: `sim_s, dt_s, substeps, min_dt_s, wall_s, events`. Packages from before 10 Dec have none. `settings` also holds `impactFineSpanS`, `impactEaseFactor` and `impactNote` (see docs/impact-frames.md). |
| `materials.json` | Id, name and colour for each material. |
| `tracks.json` | The workbench's projectile predictions (drawn as tracks). |
| `frames/index.json` | Per frame: index, `simTimeS`, `kind` (step, harnessFirst or harnessLast), `eventId`, `bytes`, `grid`, `events` (every EventStatus field), `rects`, `bodies`, `health`, and the overlay list (kind, file, length). |
| `frames/NNNNN/<overlay>.f32` | One overlay of one frame: float32 little-endian split into 4 byte planes (all low bytes, then all second bytes, ...), deflated. Bit-exact, NaN payloads included. |
| `animation/animation.json` | The Animation window's spec (same JSON as Save spec). |
| `animation/*.mp4`, `*.gif` | Exported videos, stored without recompression. |

The loader refuses files without the manifest, with a different `kind`, a newer `format`, or an unknown overlay encoding.
Frames are compared with `SimPackage.Compare`. It checks frame count, times (bitwise), kinds, event ids, grids, event statuses, rects, bodies, health and every overlay bit for bit.

Size: Jon's plastic BB on ship-spaced (600 x 210 cells, 9 overlays, 30 frames, 117 MB in memory) is 2.5 MB on disk.

## Questions for Jon

1. **Compression vs speed.** Overlays are deflated at "Optimal" (2.5 MB, 0.5 s for the sample). Very long recordings (1000+ frames of a big scene) might be a few hundred MB. Is that acceptable, or should the app offer a "smaller, lossy" option (e.g. float16 for Temperature/Pressure/Speed)? Default: lossless only.
2. **Which overlays.** Every overlay the timeline recorded is stored, including ChunkDebug and BodyId. Should the package drop debug-only overlays to save space? Default: keep everything, since "exactly as recorded" was the brief.
3. **Native scene files.** For model-native scenes the package stores `models/<name>/source/scenes/<id>.json`, but only when the plugin was built from that frozen source. For a live build, there is no scene file and only the id is stored. Should the build step copy the live scene JSON next to the plugin so packages can always include it? Default: id only for live builds.
4. **Reload into the sim.** A package has everything needed to *re-run* the shot: the model and commit, the scene, the launch specs and the settings. Do you want a "Re-run in live sim" button? It would load the scene and re-fire the launches at their times. The result would be a new recording to compare with the saved one. It is not added, because loading must never change the live sim.
5. **File dialog.** Save and load use a path box (as Scenario and Spec do), not a native file dialog. SDL3 has one. Should it be wired up? Default: path box.
6. **Model mismatch on load.** When the package's model isn't the live one, the package still renders using its own materials. Hover units come from the live model's overlay descriptions. Should a package also store the overlay descriptions (units, ranges)? Default: not stored; units are the same across the current models.
7. **Same shot, two set-ups.** `pack make` is repeatable: two runs of the sample shot were bit-identical (`pack diff`). An earlier ad-hoc replay of the same shot on the same frozen build agreed with it for 20 frames (t <= 9.07 ms).
   - In the replay, event 1 settled at 10.072 ms.
   - In the package, a fragment impact (event 2) starts at 10.072 ms and event 1 merges into it.

   The replay did a zero-length `Step(0, 0)` before launching and loaded the scene without the official scene list. One of these is the likely cause. Your app run (live build efa62bc) will differ again. Should the package also record such pre-launch actions? An "edits before launch" log would cover paints and steps too.
8. **Harness "last" frames.** In the sample, the step frame at 10.072 ms shows the bitten left crate and the pale band on the left wall. The "event 1 last" harness frame (11.05 ms) shows the hull undamaged. The package keeps both exactly, so the model's authors can look at them. This looks like the model's stored last frame not being the post-event state. It is a model question, and nothing in the workbench changes it. Should the Event timeline flag harness frames that differ sharply from the neighbouring step frame?
