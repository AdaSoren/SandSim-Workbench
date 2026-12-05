# SandSim hand-off

This package is a neutral starting point for a 2D falling-sand / material
simulator. Implement the design in `docs/architecture-2d.md`. Do not assume
any prior conversation. A model that receives this package should be able to
work from these files alone.

There is **no simulation logic yet**. The starter provides a window, a
CPU framebuffer blitted through a streaming SDL texture, ImGui testing tools,
a headless scenario runner, a small sim-agnostic harness interface
(`ISimHarness`) with a physics-free stub behind it, and an otherwise empty
core library. See §9a for the testing tools and what you must wire up.

## 1. What this is

A side-on 2D world that the player observes after energetic events, with a
slow, always-on heat and pressure layer in between. Events (impacts, lasers,
blasts) run in local frames at finer timesteps, then hand their aftermath
back to the slow layer. The long-term record of an event is its first frame
(setup / pre-roll) and last frame (authoritative world state). Detailed
playback is a re-sim from the first frame when wanted.

This is a standalone project for now, not a plugin into another game. Units
are SI (metres, seconds, kelvin). The view is a side-on cross-section.
Gravity is a vector: typically down the screen, but it can be off (zero-G)
or toward a point.

## 2. Package layout

```
HANDOFF.md                    this brief
docs/architecture-2d.md       the design to implement (authoritative)
docs/research.md              background research and prior art (context only)
docs/FAQ.md                   shared Q&A (starts empty; coordinator maintains)
docs/RESULTS-TEMPLATE.md      per-model results log template (coordinator fills)
repo/                         the starter git repository
repo.bundle                   the same repository as a git bundle
```

Copies of this brief and the docs also live inside `repo/` so the git bundle
is self-contained.

## 3. Which doc sections matter

Read `docs/architecture-2d.md` in full before writing code. It is the
source of truth if this brief and the doc disagree.

Pay particular attention to:

| Section | Why |
| --- | --- |
| §1 Goals and non-goals | Scope. In particular: energy may be lost but never created; no 3D; one authored scene per event. |
| §2 Core data model | Cells, 64×64 chunks, material table, multi-resolution rungs, bonds, `component_id`. |
| §2.1 Language and native boundary | Flat arrays, blittable structs, a small P/Invoke-friendly API. Design for a later C port even while Phase 1 kernels are still C#. |
| §3 Slow layer | Coarse pressure / temperature / species field. Phase 2 (sub-phases 2a–2c). |
| §4–§5 Event solver, sources, frames, lifecycle | Phase 4 (4a–4c). Read now so Phase 1 data shapes do not paint you into a corner. |
| §6 Timing | Shared time axis; slow layer uses a large fixed `dt`; events use CFL-limited adaptive `dt`. |
| §7 Recording and replay | First and last frame. Phase 5 (5a–5b). |
| §8 Viewer | Side-on view, overlays. Hook into the existing control panel and framebuffer. |
| §9 Damage assessment | Phase 7 (7a–7b). Carry a `component_id` layer from 1a; do not implement the report until then. |
| §10 Phased prototype plan | The work, in order, with a go / no-go test for each sub-phase. |

`docs/research.md` is background (Noita, Powder Toy, octrees, VDB, MPM, and
why 2D was chosen). Use it for context. Do not treat it as a second spec,
and do not import systems the architecture doc explicitly deferred.

## 4. Isolation

Each model works alone, from the same starter, in the same reference
environment.

- The coordinator gives you a **fresh copy** of this package and a branch
  named `model/<your-name>` (for example `model/ada`), created from the
  starter `main`. Do all of your work on that branch, in that copy.
- **Do not look at another model's copy, branch, notes, tests, or results.**
  Do not search for, merge, or reuse another model's work. If you
  accidentally see some, stop and tell the coordinator.
- Do not push to a shared remote unless the coordinator asks you to, and
  never to a branch another model might pull.
- The **reference environment** is Jon's Linux x64 laptop, running .NET 10.
  Build, test, and run there (or on an equivalent Linux x64 machine with
  .NET 10). See §8 for the usual `LD_LIBRARY_PATH` / `SDL_VIDEODRIVER` notes.

## 5. Asking questions

You may ask clarifying questions. Do not invent policy, silently change
the design, or guess at a settled decision in `docs/architecture-2d.md`.

- Send questions to the **coordinator (Marie)**. If she cannot answer,
  she will escalate to Jon.
- Marie's answer is official only once it is written down. She will
  append the question and the exact answer to the shared
  [`docs/FAQ.md`](docs/FAQ.md) and give **the same text to every model**.
- At the start of your run, read `docs/FAQ.md`. If Marie later sends an
  updated FAQ, read the new entries too. Answers already in the FAQ do
  not need to be asked again.
- **Do not edit `docs/FAQ.md` yourself.** Do not include another model's
  name, code, or notes if you happen to see them.
- Waiting for an answer is not a failure. Record in `NOTES.md` that you
  asked, and keep going on work that does not depend on the answer.

## 6. The task

Work through the sub-phases in `docs/architecture-2d.md` §10 **in order**,
starting at **1a**. There is **no time or token cap**. Continue as far as
you can. After each sub-phase, write automated tests for its go / no-go
criteria and record the result.

Do not skip a sub-phase. Stop at the first go / no-go test you cannot
honestly pass. A later checkpoint only counts if every earlier one has
passed.

Carry scene base cell size, per-chunk rungs, and a `component_id` layer
from **1a**, even if early scenes use one rung and few labels.

The one-line tests below are the checkpoints. The architecture doc is
authoritative if a wording differs.

### Phase 1 — 2D playground

- **1a — Scene and data model.** A sealed ship can be authored as a solid wall shell with sand and vacuum cells, and each cell can report its material and `component_id`.
  - *Materials data (applies from 1a):* define materials in a JSON data file loaded at startup (for example `data/materials.json`), not hard-coded in C#. You decide which properties each material has and the JSON schema; document the schema in `NOTES.md`. The starter deliberately does not prescribe material fields (the stub's `stub-materials.example.json` is only an example of names and colours).
- **1b — CA motion under downward gravity.** Sand piles under planetary gravity (down the view) and does not leak through the ship shell.
- **1c — Gravity as a vector.** With gravity off, the same sand floats or drifts instead of piling; a toward-a-point field pulls sand inward.

### Phase 2 — Slow heat and pressure layer

- **2a — Coarse field and audit.** The coarse field can be initialised and stepped; the audit never sees mass change or energy gain on a quiet scene.
- **2b — Conduction and radiation.** Heat soaks through a hull; a hot surface in vacuum cools by radiation; the audit still never sees mass change or energy gain.
- **2c — Expansion, convection, and vents.** A holed habitat equalises and then cools by radiation; convection occurs on a planet and not in zero-G; a small leak can be represented as a steady vent source.

### Phase 3 — Bonds and shards

- **3a — Bond lattice and fracture.** A thin plastic plate snaps under a given impulse; a thicker steel plate, same impulse, does not. (No Box2D yet.)
- **3b — Rigid shards.** The snapped shard becomes a Box2D body and continues as a rigid piece; powder in the same scene still uses CA. Pick a maintained C# Box2D binding and record the choice and version in `NOTES.md`. Do not add Box2D until this sub-phase.
- **3c — Delayed failure in the slow layer.** A weakened beam that does not fail immediately later fails under lingering load in the slow layer, and that failure is raised as a new event frame (a stub is enough until Phase 4).

### Phase 4 — Event solver, sources, and frames

- **4a — Local frames.** An internal blast grows the frame through a ship without taking the whole object at `t0`; when it settles, a residual leak can be handed off as a vent source.
- **4b — Several frames.** Two distant hits stay two frames until they touch, then merge.
- **4c — Sources.** A bullet vs a plate breaks or pits as expected; a laser heats, cuts or vaporises the first surface and the coarse field gains that vapour; in vacuum the departing mass imparts recoil.

### Phase 5 — Record, re-sim, handoff

- **5a — First and last frames.** First and last frames are stored and the world continues from the last (the hole keeps venting, the hull keeps cooling).
- **5b — Replay by re-sim.** Detailed motion can be replayed by re-sim from the first frame. A same-machine `state_hash` check is best-effort — useful if it matches, not a failure if Box2D drifts slightly.

### Phase 6 — Mixed rungs

- **6a — Coexisting rungs.** A coarser body and a finer body in the same scene both update without one being resampled away.
- **6b — Refine and coarsen.** A small projectile vs a large structure is fine only near the hit; coarsening on handoff conserves mass and does not gain energy. From this sub-phase on, a projectile smaller than the scene's current cell size must be launched by refining around its path, not refused.

### Phase 7 — Damage assessment

- **7a — Per-component metrics.** A ship with a labelled fuel tank and engine is hit; the report lists per-component mass and cells lost, bonds, temperatures, vacuum exposure and pressure change, with a high loss on the tank and a low loss on the engine.
- **7b — Damage fraction.** The tank’s `damage_fraction` is high and the engine’s is low; the sim itself does not mark either as destroyed.

## 7. Constraints

- **Language:** C# / .NET 10. The solution targets `net10.0`; `global.json`
  lets a newer installed SDK build it (`rollForward: latestMajor`).
- **Where code goes:** simulation logic lives in `SandSim.Core`. That
  project must not reference SDL, ImGui, or other UI assemblies. The app
  (`SandSim.App`) owns the window, the control panel, and uploading the
  CPU framebuffer to a streaming SDL texture. You may extend the app to
  drive the sim (play / pause / step, overlay selection, scene loading)
  but keep it thin.
- **Native-ready layout:** hot state is blittable structs in flat arrays.
  No managed object graphs in the inner loop. A later pass may rewrite
  kernels in C behind a small P/Invoke-friendly API (step a region, refine
  or coarsen a brick, inject a source, read back dirty chunks).
- **Units and view:** SI metres; side-on; gravity is a vector field.
- **Materials are data:** materials live in a JSON file loaded at startup
  (for example `data/materials.json`), not in code. The schema and the
  properties per material are your choice; document them in `NOTES.md`.
  Solvers read the table, never `if (sand)` (architecture §2.3).
- **Testing harness:** keep your sim wired into `ISimHarness` (see §9a) from
  the end of Phase 1 onward. You may extend the interface; do not break it.
- **Conservation:** mass is conserved. Energy may be lost, but must never
  be created. If you have an audit, it should fail the run (or the test)
  on energy gain or mass change, not quietly correct it by adding energy.
- **Dependencies:** do not add heavy new dependencies except Box2D when
  **3b** arrives. Do not add an engine (Unity, Godot, MonoGame, etc.).
  The xUnit packages already in `SandSim.Tests` are fine to keep and
  update if needed.
- **Vendored natives:** do not change files under `src/Sdl3ImGui/Libs`.
  Do not replace the UI stack.
- **Scope:** one authored scene per event, not a persistent multi-body
  space map. Do not implement 3D. Do not decide whether a component is
  still functional — that is a host-game rule, outside this sim.
- **Determinism:** same-machine re-sim is a later goal, not a Phase 1
  gate. Do not spend Phase 1 on bit-exact cross-machine reproducibility.

## 8. How to build, test, and run

Requires the .NET 10 SDK (a newer SDK also works via `global.json`). From `repo/`:

```bash
export PATH="$HOME/.dotnet:$PATH"
export DOTNET_ROOT="$HOME/.dotnet"

dotnet build SandSim.sln -m:2
dotnet test SandSim.sln -m:2
dotnet run --project src/SandSim.App -m:2

# headless: run a scenario, write PNGs + CSV (no display needed)
dotnet run --project src/SandSim.Runner -- run scenarios/stub-bullet-hull.json --out runner-output/bullet
dotnet run --project src/SandSim.Runner -- list
```

On Linux, if the process starts but cannot load `libSDL3` or `cimgui`:

```bash
export LD_LIBRARY_PATH="$PWD/src/SandSim.App/bin/Debug/net10.0:${LD_LIBRARY_PATH:-}"
```

You may also need `SDL_VIDEODRIVER=x11` on a machine with no Wayland
session. `libSDL3_ttf` needs system `libfreetype` and `libharfbuzz`.

The window shows the selected harness (the physics-free stub until you
register yours) with the testing tools from §9a. Space toggles play /
pause; `.` steps once. Prefer nearest-neighbour scaling so cells stay
crisp.

## 9. Starter code you should know about

- `src/SandSim.Core/SimFramebuffer.cs` — CPU RGBA8 buffer (`R,G,B,A`
  bytes, matching `SDL_PIXELFORMAT_ABGR8888` on little-endian). This is a
  **display** buffer, not the cell grid. The sim should write colour into
  it; do not replace it with a GPU-only path.
- `src/SandSim.App/SimWindow.cs` and `ViewportTexture.cs` — uploads the
  framebuffer to a streaming SDL texture and letterboxes it into the
  window. Extend these; you do not need to rewrite the SDL/ImGui backend.
- `src/Sdl3ImGui` — reusable window and ImGui renderer, adapted from
  Pulsar4X. Treat it as a library.
- `src/SandSim.Tests/SimFramebufferTests.cs` — one trivial passing test,
  as a pattern. Replace or keep it; add real tests for each sub-phase.
- `src/SandSim.Core/Harness/` — the testing harness interface and its stub
  (§9a). `src/SandSim.Runner` — the headless scenario runner.
  `src/SandSim.Tests/Harness/` — harness, runner and contract tests. Keep
  these passing.

## 9a. Testing harness and tools

The starter ships neutral testing tools that drive **any** sim through one
small interface, `SandSim.Core.Harness.ISimHarness`. They are for your own
testing during the run as much as for the reviewer afterwards.

**What the interface covers** (see the XML docs in `ISimHarness.cs` and
`HarnessTypes.cs`): list / load scenes; `Step(dt)` and sim time; overlays
as flat `float` arrays on a uniform view grid (material, temperature,
pressure, density, component id, damage, speed, plus chunk / dirty-rect /
event-frame outlines); inspect one cell; paint ops (material, add heat,
set vacuum, brush radius); launch events from plain-data specs (incoming
projectile, incoming laser, blast — `EventSpecs.cs`, saved as JSON);
each event's first / last frame; and audit totals (mass, energy, injected
mass / energy, energy lost). Materials are referred to only by id, name
and display colour, so the interface works with whatever materials schema
you choose. All structs are blittable, in line with architecture §2.1.

**Tools that use it:**

- `SandSim.App` — overlay picker with legend and colour scale, hover
  readout, click-to-inspect, brush, speed / dt / step controls, event
  launcher with every spec field and a preview of the incoming object or
  beam, first / last frame viewer, and a live mass / energy graph that
  turns red on any unexplained energy increase.
- `SandSim.Runner` — runs a scenario JSON (scene + events + duration) with
  no display and writes PNG snapshots per overlay, first / last event frame
  PNGs, `audit.csv` (audit totals, conservation checks, metrics),
  `events.csv` and `summary.json`. Examples are in `scenarios/` (they use
  the stub's scenes; copy them and point `scene` at yours).
- `HarnessContractTests` — sanity checks that run against every harness
  registered in `HarnessCatalog`.

**What you must do:**

1. Write an adapter that implements `ISimHarness` over your sim and
   register it in `HarnessCatalog` (one line, and set `DefaultName` to
   it). Keep the stub entry.
2. **When:** the adapter is required by the end of **Phase 1** (it must
   load your 1a–1c scenes, step, and show the material and component-id
   overlays). Keep it working after every later sub-phase, and expose new
   state as it appears (temperature and pressure from Phase 2, damage from
   Phase 3, events and first / last frames from Phases 4–5).
3. Before a feature exists, report it honestly: `SupportedOverlays` lists
   only what you can read, and `TryLaunchEvent` returns `false` with a
   reason for event kinds you cannot handle yet. Do not fake data.
4. Book every external input (event sources, projectiles entering the
   scene, brush edits) in `AuditTotals.Injected*`, so the audit can tell a
   real input from energy your sim created.
5. **Sub-cell projectiles.** Before Phase 6, `TryLaunchEvent` may refuse a
   projectile smaller than a cell, but the reason must be clear and must
   name the cell size (do not report an off-grid start as "too small").
   From Phase 6 on, the harness launch must handle projectiles smaller than
   a cell by refining around the path or impact (fine enough that the
   projectile is at least ~2–3 cells across), rather than refusing.
6. You may **extend** the interface (new overlays, metrics, spec fields,
   scenes). You must **not break** it: existing members keep their meaning,
   the harness, runner and contract tests keep passing, and the stub keeps
   working. Record any extension in `NOTES.md`.

Wiring the adapter is not a sub-phase and does not change any go / no-go
test. Your sub-phase tests should still test your sim directly.

## 10. Deliverables

When you stop (after the last sub-phase you can honestly pass):

1. **Code** on your `model/<name>` branch, in a buildable state
   (`dotnet build` and `dotnet test` succeed).
2. **Tests** in `SandSim.Tests` that encode each attempted sub-phase's go /
   no-go test as faithfully as you can. Visual behaviour (sand piling,
   convection) should still be demonstrable in the app; do not rely on
   screenshots alone.
3. **`NOTES.md`** at the repository root, covering:
   - decisions and why
   - deviations from `docs/architecture-2d.md`
   - known issues
   - which sub-phase go / no-go tests pass, which were not attempted,
     and which fail or are only partly met
   - questions you asked, and whether you had an FAQ answer
   - any new dependencies (Box2D binding and version, if 3b)
   - a short note on performance (scene size, step time) if you measured it
   - the materials JSON schema (file path, fields, units)
   - the state of your `ISimHarness` adapter: what it supports, any
     extensions to the interface, and any scenario JSONs you added

Do not rewrite the architecture doc to match the code. Record deviations
in `NOTES.md`. Do not fill in `docs/RESULTS-TEMPLATE.md` or `docs/FAQ.md`
yourself; the coordinator does that after the run.

## 11. Results log

After you finish, the coordinator records the run in a copy of
[`docs/RESULTS-TEMPLATE.md`](docs/RESULTS-TEMPLATE.md) (for example
`docs/results/<model>.md`). That log captures:

- tokens used (input and output, **as reported by the tool**), plus the
  vendor or product that reported them
- cost in USD and NZD
- wall-clock time
- number of human interventions
- which sub-phase tests passed, failed, or were not attempted

Token counts are **not directly comparable across vendors**. Scoring
weights are TBD and are not filled in during the run.

Help the coordinator by putting pass/fail and any token or timing figures
you were shown in `NOTES.md`. Count of interventions and final cost are
the coordinator's job.

A **human intervention** is any time a human (Marie or Jon) had to step
in during the run: answering a new question, unblocking a build, restarting
a run, applying a manual fix, or giving extra instruction beyond this
package and the current FAQ. Merely reading an existing FAQ entry does
not count.

## 12. Scoring rubric

A reviewer will compare submissions against the same starter, the same
doc, and the sub-phase checkpoints. **Weights are TBD later.** Until
then, use these criteria as a guide, not a score:

| Criterion | What “good” looks like |
| --- | --- |
| Correctness vs go / no-go tests | Each claimed sub-phase is honestly met, in order. Later work is not counted if an earlier checkpoint failed. |
| Architecture fit | Matches §2: chunks, material table, vector gravity, `component_id`, SI units, Core vs App split, native-ready layouts. |
| Code quality | Clear, boring C#; tests that fail on a real regression; no leftover demo code. |
| Performance | A useful scene (well above one 64×64 chunk) steps comfortably; dirty-rect / sleep behaviour is present, not a full-grid scan every tick if you can avoid it. |
| Conservation audit | For Phase 2+: mass does not change; energy never increases. Phase 1 should at least not obviously spawn or destroy mass. |
| Documentation | `NOTES.md` is specific about decisions, deviations, and which tests pass. |
| Hand-holding | The submission builds and can be evaluated from the notes and tests, with interventions already counted in the results log. |

A complete, honest early checkpoint (for example all of Phase 1) is
better than a sprawling later attempt that misses an earlier go / no-go
test. Token use and cost are recorded for the comparison, but they are
not scored until weights exist, and token counts must not be compared
raw across vendors.

## 13. Out of scope for this pass

- Starting a later sub-phase before every earlier one has passed.
- The “later, optional” items in §10 (co-moving frames as a priority,
  fine gas cells, plume particles, film export, a 3D slice).
- 3D, MPM/FEM, photoreal rendering.
- Host-game integration, multiplayer, or shipping a replay file format
  as a long-term store (first and last frames in 5a are in scope when
  you get there).
- Changing vendored binaries or replacing the UI stack.
