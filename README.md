# SandSim Workbench

One host for the sand-sim testing tools (ImGui app + headless runner) that loads each
model entrant as a plugin, so you can switch between them from the UI.

```
src/SandSim.Harness     shared testing contract (ISimHarness + data types) and the stub sim
src/SandSim.Workbench   plugin loading, scene catalogue, sim worker thread + snapshots (no UI)
src/SandSim.App         ImGui tools app (Model and Scene dropdowns, busy indicator)
src/SandSim.Runner      headless runner: run / list / smoke / example
src/Sdl3ImGui           SDL3 + ImGui backend (from the starter)
models/<name>/source    verbatim snapshot of an entrant's repo at the commit in model.json (never edited; the fallback; none for the two extra v2 versions)
models/<name>/live      gitignored: the entrant's branch tip exported by `git archive` at build time (see below)
models/<name>/model.json   how to load it, plus provenance (sourceRepo, branch, commit, scored commit)
models/<name>/plugin    workbench-owned build of the entrant's SandSim.Core as a plugin (+ optional shim/)
models/ModelPlugin.props   shared plugin build wiring
scenes/*.json           model-neutral workbench scenes (run on any model)
scenarios/<model>/      scenario files (events are in metres, so they are per model)
tests/                  workbench tests (plugin loading, scenes, threading)
```

## Build and run (.NET 10)

```
dotnet build SandSim.Workbench.sln
dotnet run --project src/SandSim.App [-- --model claude-code]
dotnet run --project src/SandSim.Runner -- list            # models, commits, scenes by source
dotnet run --project src/SandSim.Runner -- smoke           # load + step every model
dotnet run --project src/SandSim.Runner -- run scenarios/grok-build/grok-laser-plate.json [--model NAME]
dotnet test tests/SandSim.Workbench.Tests
dotnet test models/<name>/source/SandSim.sln               # an entrant's own tests, on its own code
```

Building the app, runner or tests also builds every `models/*/plugin/*.Plugin.csproj`.

## Models

`claude-code`, `claude-code-v2` (M6d), `claude-code-v2-float-trial` (branch `test/float-trial`),
`claude-v2-gas-leftovers` (branch `experiment/gas-leftovers-float`, M6h) and `grok-build`, plus the built-in stub.
The gas leftovers model also has **gas options** (GasPool, GasGather, GasPinCpus): the Sim panel's Gas options with
tooltips, or `--gas-pool on|off --gas-gather on|off --gas-pin LIST|off` on the runner and app. The workbench applies them
only to models that list them in model.json `simOptions`. See [docs/extra-versions.md](docs/extra-versions.md).

## How models are loaded

**Where the source comes from: live repo, else frozen snapshot.** Each `model.json` has `sourceRepo`
(a git checkout, relative to the workbench root, e.g. `../claude-code-v2`, or absolute) and `branch`. The
workbench is meant to sit next to the entrants' checkouts:

```
SandSim/
  workbench/  claude-code/  claude-code-v2/  grok-build/
```

When a plugin builds (`dotnet build`, which the app, runner and tests all trigger), `models/ModelPlugin.props`:

1. runs `git -C <sourceRepo> rev-parse <branch>` (the committed tip, never the working tree);
2. if that differs from `models/<name>/live/commit.txt`, exports it with `git archive` into
   `models/<name>/live/tree/` (gitignored) and records the commit. Unchanged tip: nothing is re-exported;
3. compiles the plugin from `live/tree`. If `sourceRepo` is unset or missing, the branch is missing, git isn't
   available, or you pass `-p:ModelLive=false`, it compiles the frozen `models/<name>/source` snapshot instead
   (the commit recorded in `model.json`, i.e. a fixed point for scoring);
4. writes `build.json` next to the plugin dll (`mode` live/frozen, the commit built, the repo, and why it fell back).

Only read-only git commands touch the entrant's repo (`rev-parse`, `archive`); nothing is written there, and
uncommitted edits in it are ignored until committed. So the workbench follows a model as it commits: rebuild to pick
up a new tip. The running app keeps the dll it loaded; restart it (or switch model after rebuilding) to see a new build.
`SandSim.Runner list` prints `live @ <commit>` or `frozen @ <commit>` per model with the repo; the app's Model
dropdown shows the same in brackets, and its tooltip says where the build came from.

- The plugin project compiles the entrant's own `src/SandSim.Core/**/*.cs` from the chosen tree,
  minus its copy of the testing contract (the pass-1 starter's `Harness/*.cs` files and the stub, and a Core-level
  `HarnessCatalog.cs`), and links against the shared `SandSim.Harness` instead. The entrant's files are not changed.
  The contract is additive: Grok Build's extensions (`DebugRectKind.RefinedWindow`,
  `CellInfo.RefineFactor`) live in the shared copy, and every entrant compiles against it.
  The v2 starter layout (Claude Code v2) already keeps the contract in its own `src/SandSim.Harness` project, so nothing
  needs excluding. Its json data lives in `src/SandSim.Core/Data` and is embedded as `SandSim.Core.Data.<file>` and also
  copied to `Data/`; the plugin csproj asks for that with `ModelEmbedDataRel` / `ModelEmbedLogicalPrefix`.
- Each plugin loads into its own collectible `AssemblyLoadContext`. Both entrants use the
  same assembly and namespace names (`SandSim.Core...`), so they can't share a context. Only
  `SandSim.Harness` is resolved from the host, so `ISimHarness` is one type everywhere.
- The adapter is created from `harnessType` in model.json (public parameterless constructor).
- While a plugin is live, `AppContext.BaseDirectory` points at its plugin folder, so the
  entrant finds its own `data/` (materials, scenes) the way it does in its own repo. For that
  reason, only one plugin is live at a time in the app. Switching disposes the old model and
  unloads its context.

## Adding the next entrant (e.g. Codex)

1. Snapshot their repo at the commit you are scoring:
   `mkdir -p models/codex/source && git -C <their repo> archive <commit> | tar -x -C models/codex/source`
2. Copy `models/claude-code/model.json` to `models/codex/model.json` and set `name`,
   `displayName`, `harnessName` (their `ISimHarness.Name`), `assembly` (e.g. `SandSim.Model.Codex`),
   `harnessType` (their adapter's full type name), `sourceRepo` (e.g. `../codex`, next to the workbench), `branch`,
   `commit` (the frozen snapshot), `scoredCommit`,
   and `canvasScene` (a mostly-empty scene of theirs for neutral scenes to paint on). List any workbench sim options
   their `SimConfig` takes through `SANDSIM_CFG` in `simOptions` (usually `[]`; see docs/extra-versions.md).
   Another branch of an existing entrant is added the same way, with its own name, `branch` and assembly name.
3. Copy `models/claude-code/plugin/ClaudeCode.Plugin.csproj` to
   `models/codex/plugin/Codex.Plugin.csproj`. Set `ModelName` and `AssemblyName`, then copy the
   `PackageReference`s and any special properties from their `src/SandSim.Core/SandSim.Core.csproj`.
4. `dotnet build SandSim.Workbench.sln`, then `dotnet run --project src/SandSim.Runner -- smoke --model codex`.
   Add the name to the `InlineData` in `tests/SandSim.Workbench.Tests`.
5. If their adapter doesn't fit the shared contract (they edited a `Harness/` file), first try an
   additive change in `src/SandSim.Harness`. If that isn't enough, put an adapter shim in
   `models/codex/plugin/shim/*.cs` (compiled into the plugin) and point `harnessType` at it.
   Never edit `source/` or `live/`. If their core isn't in `src/SandSim.Core`, set `ModelCoreRel` in the csproj.

## Scenes

The Scene dropdown has two groups, split by a separator line:

- **Model scenes**: the entrant's own scenes.
- **Workbench scenes**: scenes Marie wrote. There are two kinds:
  - *Any model*: `scenes/*.json`, drawn through `ISimHarness.Paint` onto the model's
    `canvasScene`. Coordinates are fractions of the grid and materials are name lists with
    fallbacks. A `margin` (default 0.25) shrinks and centres the object, leaving empty room
    for a projectile to start; metre sizes scale by the same factor. The shared contract
    cannot enlarge a model's grid, so this is the only way to add a border on a canvas scene.
    Only the shared contract is used, so there's no gas fill, no components or
    bonds beyond what the sim does with painted cells, and painted mass is booked as injected.
  - *This model only*: scenes inside an entrant's code that the workbench wrote, listed in
    `workbenchScenes` in model.json (Grok Build's `modular-ship`).
  - *Official v2 scenes*: metre-based files in `scenes/` (the same files the v2 starter ships).
    They show as `<id>  (official v2)`. A model that implements `TryLoadSceneSpec` loads them
    itself (native: gas fills, component tags, bonds, its own cell size). A model that does not
    (both pass-1 entrants) gets them *painted* onto its canvas scene, shrunk uniformly to fit with an
    empty border, with material fallbacks; gas, bonds and component tags are skipped and listed in the
    load report. That is enough to look at the geometry, not to benchmark: aim points in a scenario are in
    scene metres and do not map onto a shrunk canvas. The scene folder loader tells the two formats apart
    (`widthM` + `ops` = official).

## Phase for the Game / Phase views

Phase comes from the model's own `materials.json`: a `phase` per material (the pass-1 entrants), or, when a table has
`meltK` / `boilK` and no `phase` (Claude Code v2), from the cell's Temperature overlay (below melt solid, below boil
liquid, else gas; gas species such as nitrogen show up in the Material overlay as ordinary ids). Pass-1 models keep cryo
liquids at room temperature, so temperature is not used for them.

## Bodies and component health (v2)

Optional `ISimHarness` members (default interface members, so old entrants answer "not supported"):
`ReadBodies`, `Components`, `ReadComponentHealth`, plus `EventFrameCount` / `GetEventFrameAt` and
`BeginReplay`. The App shows them in the "Components + bodies" window (health bars, cells, mass, peak
temperature, vacuum exposure; body list) and as markers with a velocity arrow in the viewport. Timeline frames carry
bodies and health too, so scrubbing shows them at that moment.

## Bench

`SandSim.Runner bench <scenario.json> [--scene S] [--model NAME] [--runs N] [--warmup N] [--seed K] [--threads T|off] [--parallel N] [--battle N] [--out DIR]`
times launch to health-ready (Stopwatch around launch, stepping until every event settles, and the health
query) at seeded aim points from the scenario's `aim` window, and writes `bench.csv` and `bench.json`. Targets from the scenario's `targets` block are reported, never enforced.
`--threads` sets `SANDSIM_THREADS` (default 6, the P-core cap). The stub has no physics, so its numbers only prove the plumbing.
`scenarios/v2/` holds the official bench and acceptance scenarios.

## Cache counters (Linux)

The **Performance** window (and `SandSim.Runner run ... --counters`, which writes `counters.csv`) reads the CPU's hardware
counters around every sim step: cache misses, cache references, miss rate, cycles, instructions, misses per 1000
instructions. It uses Linux `perf_event_open`, is off by default, and shows why when counters are unavailable (other
OSes, containers, VMs). See `docs/cache-counters.md`.

## Threading

All model code runs on one dedicated sim thread (`SimSession`). The UI posts requests (load,
step, paint, launch, switch model, play to end of event), which run in order. It renders from the latest immutable
`SimSnapshot`: the overlay being viewed plus materials, debug rects, events, audit, metrics,
the selected cell's InspectCell, and the viewed event frame. The UI never calls model code and
never waits. While a request or step runs, the Sim panel shows **SIM BUSY** with its elapsed
time and the queue length. Model code can't be cancelled, so pause, overlay changes and brush
strokes take effect when the running step returns. A drag queues one stroke per cell crossed; strokes queued back to
back run as one batch (one audit sample per batch), the view is redrawn at most about 30 times a second while
strokes keep arriving (the state after the last stroke is always shown), and while playing the sim gets its step
between batches. While playing, redraws are spaced by at least twice what the last one cost, so on a big scene
(a planet-city snapshot takes about 0.35 s) the sim thread still spends most of its time stepping instead of
redrawing after every step. **Play to end of event** steps as fast as the
sim can go until every launched event is no longer Pending or Running (Settled, MergedInto or
Aborted means it has handed off), then pauses and reports the sim time taken. Pause cancels it
at the next step boundary. A configurable cap (default 30 s of additional sim time) stops it if
an event is still active. The button is disabled when no event is active. Quitting while the sim
is busy abandons the background thread.

The sim view zooms with the mouse wheel around the cursor (0.25× to 32×). Middle-drag pans;
right-drag pans too, except in the Aim tool, where right-click sets the launch direction.
The **Tools** panel has one tool picker, **Inspect | Paint | Heat | Erase | Spark | Aim**, and shows only the selected
tool's controls: Inspect the selected cell's readout; Paint a material list, *Place as* Auto / Solid / Loose / Dust
with a one-line readout of what Auto picks (e.g. "Auto: rp1 -> loose liquid"), the radius, and the dust amount
when placing dust; Heat its dT and radius; Erase (vacuum) the radius; Spark its radius and temperature; Aim the
launcher settings (also in the Event launcher window). Left-drag paints, heats, erases or sparks; Inspect selects
on click.
**Reset view** in the View panel fits the scene to the window again. The view resets when a
scene or model is loaded. In the Event Launcher, target X/Y are sliders over the scene extent
in metres, and start distance is a slider from 0 to the largest distance that keeps the start
point inside the scene along the incoming direction (Ctrl+click types an exact value).
The launcher shows the projectile's calculated mass (kg) and kinetic energy at the set speed,
updated as size, shape, material or speed change. Mass is estimated from the shape (or the
rasterised cells, when that is the model's convention) times the material density times the
out-of-plane depth the loaded model uses. None of the current models expose the mass they will
book; Grok Build uses a fixed 1 m depth, Claude uses World.SlabDepthM (1 m in every shipped
scene), and the stub uses StubHarness.SlabDepthM = 1 m and a fixed 1000 kg/m³. Density is
read from the plugin's materials.json — ISimHarness.Materials has name and colour only.
Mass, density and thickness overrides sit under a collapsed Overrides tree; checking Override
mass prefills the calculated value. Grok Build refuses those overrides; Claude ignores them.


**Projectiles.** Neither model reports a flying projectile through `ISimHarness`, and neither draws
one into an overlay while it is in an event: Claude Code keeps it as a point source / lattice
indenter (no cells until it lands), and Grok Build stamps its cells at the start but carries the
motion in an event lattice whose displacement isn't drawn, so the cells sit still until the body
breaks free as a shard. The workbench therefore draws its own **predicted** outline (orange, View
panel "Projectiles (predicted)") from the launch spec: a straight line from the start to first
contact with matter that was there before the launch (gravity ignored), in the live view and on
timeline frames. While a projectile is predicted in flight, and briefly after contact, the outer
step is capped so it moves at most **Approach cells / frame** (default 2) per frame. During an
event, Play takes whole fixed steps so results don't depend on UI frame timing. Launch copies the
spec on the UI thread. Default aim tries the middle row from the left, then the middle column
from above (horizontal plates), then other rows, and starts about 12 cells before contact. The
launcher warns when a scene has solid cells but the model reports zero bonds (Claude doesn't bond
painted cells, so on wb-* scenes a projectile passes through without breaking anything).
`SandSim.Runner probe --model M --scene S [--shape circle|rect --size --width --speed --dist F
--dir D --tx X --ty Y --steps N --play-to-end --then-play --after N --png FILE]` drives the same
session path headless. `SandSim.Runner hold --model M --scene S [--seconds T] [--region NAME=x0,y0,x1,y1]... [--png DIR]`
steps a scene at rest with no events and logs air mass kept per region, cells that changed, step time and memory
(used for the larger planet-city variants: atmosphere, dome and underground; see
[docs/planet-city-variants.md](docs/planet-city-variants.md)).

The **Event timeline** panel records a compact frame (every supported overlay, sim time, event
states) after each outer step while an event is active. Play and Play to end of event use a
smaller **Event frame step** (default 1 ms) during events so you get tens to hundreds of frames.
The sim's own first and last event frames are inserted at each end. A frame budget (default 400)
plus a memory cap (default a sixteenth of RAM, 256 MB to 1 GB) decimates interior frames if needed,
outside each projectile's approach and impact first; unchanged overlays are shared between frames;
the panel shows memory used. Scrub, play,
pause and step through the recording, switch overlays, and inspect cells from the saved data.
**Live** returns to the live sim; watching history never steps or reloads it. There is no
"Re-record event at finer step": `ISimHarness` has no replay or re-sim method (see the workbench
report).

## Animation export

The **Animation** window packages recorded events into a video with a warped time curve: slow motion at impacts,
fast through settling, with a rate readout, dial, warped scrub bar, trails and a slow-motion tint. It previews the
clip and exports a PNG sequence plus MP4 (and optionally a GIF) through ffmpeg; the spec saves and loads as JSON.
Framing: whole grid, around the events, manual cells, whole ship, current view, or *zoom to event* (a tracking
camera that zooms from the whole ship onto the incoming shot, follows the most energetic debris through the impact,
and eases back out once it settles; *Zoom closeness* sets how tight, x6 by default).
For denser recordings, the Event timeline has **Adaptive frame step** (finer frames at event starts) and **Keep
recording after events**, and the Events + frames window has a per-event step. Headless:
`SandSim.Runner anim --model M --scenario FILE --after 1 --out DIR`. See [docs/animation-export.md](docs/animation-export.md).
