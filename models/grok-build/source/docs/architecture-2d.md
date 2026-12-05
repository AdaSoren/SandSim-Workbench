# 2D architecture: falling-sand material sim

**Date:** 26 November 2026 (Pacific/Auckland); §10 sub-phases 27 November 2026
**Status:** Draft from settled decisions
**Companion:** [research.md](research.md) (sources, 3D feasibility, prior art)

The player observes a 2D world after energetic events, and may watch ongoing heat and gas flow. Events (impacts, lasers, blasts) run in local frames at high resolution. Each event stores a first frame (setup / pre-roll start) and a last frame (handoff). Detailed playback is a re-sim from the first frame when wanted. A slow, always-on thermal and pressure layer runs on the aftermath, and is the boundary condition around active frames.

**Stack and scope (settled 26 Nov 2026).** C# for the overall system. Hot paths (cell update loops, event-solver kernels) may later move to C or another native language, so the data layout and API are designed for a clean native boundary from day one (§2.1). The view is a side-on cross-section; gravity typically appears as “down” but remains a vector field. Units are SI (metres, seconds, kelvin). Early tests use sub-metre cells; per-object cell size is first-class. One authored scene per event — a standalone project for now, later a subsystem of a larger game (Pulsar4X). The host game’s UI and rendering integration is TBD and is not designed here.

---

## 1. Goals and non-goals

**Goals**

- A 2D material world that is easy to read: every cell is visible; heat, pressure and stress are overlays.
- Persistent heat and gas flow after events, including vacuum, zero-G, and planetary gravity.
- Energetic events as energy or momentum sources: collisions, lasers, explosions. New weapon types are new source types, not new solvers.
- Material strength (steel vs aluminium vs plastic, etc.) via breakable bonds. Detached fragments become Box2D rigid bodies.
- Multi-resolution cells so a small thing can smash into a large thing.
- Events start *before* contact, in a local frame that can grow. Several frames may run at once and merge if they touch. On settle, the result (and any steady vent) is handed back to the slow layer.
- One shared sim-time axis. Store each event’s first and last frame. Long-term detailed playback is a re-sim from the first frame. Same-machine reproducibility is a goal, not a hard requirement.
- After an event, a damage-assessment layer reports per-component metrics and a damage fraction. The sim does not decide functionality.
- Mass is conserved. Energy may be lost, but never created.

**Non-goals (now)**

- The player is not *in* the world; this is not a 60 fps action sim.
- Live planet-scale fine grids.
- Full MPM / FEM in the main loop.
- Stored high-detail frame caches as the long-term replay format (a short-term keyframe cache is optional, for instant scrubbing only).
- Cross-machine bit-exact determinism. In multiplayer the host owns the replay (§7).
- Fine gas cells or plume particles (later visual extra).
- Photoreal rendering.
- Shipping 3D. A later option is “simulate in 3D, show a movable 2D slice.” Do not build that first.
- A persistent sparse map of many bodies in space. One authored scene per event.
- Integrating into a host game’s UI or renderer. That work is TBD.
- Functional verdicts for components (working / reduced capacity / destroyed). Those thresholds are host-game rules, outside the sim.

---

## 2. Core data model

One shared world state. Two solvers write to it: the slow layer and the event solver. A separate damage-assessment layer reads the aftermath and does not feed back into the physics.

```mermaid
flowchart LR
    subgraph World["Shared world state"]
      Fine["Fine chunks<br/>material, bonds, T, component_id"]
      Coarse["Coarse sparse field<br/>P, T, species mix"]
      Bodies["Rigid bodies"]
      Grav["Gravity field"]
    end
    Slow["Slow layer<br/>fixed dt 0.1–1 s"]
    Event["Event solver<br/>adaptive CFL"]
    Rec["Recording<br/>first + last frame"]
    Dmg["Damage assessment"]
    View["Viewer<br/>re-sim + overlays"]
    Slow <--> World
    Event <--> World
    Event --> Rec
    Rec --> Dmg
    Rec --> View
    Dmg --> View
    World --> View
```

**Units.** SI: length in metres, time in seconds, temperature in kelvin. Early tests use sub-metre cells. Each scene sets a **base cell size**; objects and chunks use **power-of-two rungs** relative to that base (1×, 2×, 4×, …). Per-object cell size is first-class — a small projectile and a large hull may share a scene at different rungs (§2.4).

**Gravity** is a vector field, sampled per chunk or per coarse cell: none, down, or toward a point. Never hard-code “down.” In the side-on view it will typically *appear* as down.

**Vacuum** is an empty fine cell. Empty cells do not conduct. They have no background pressure. The coarse gas field expands into them. Solids radiate from faces that touch vacuum.

**Conservation (hard).** Mass is conserved. Energy may be lost (numerical dissipation is OK) but must never be created. A per-step mass and energy audit asserts no mass change, and no net energy gain, beyond a tight tolerance. This covers CA steps, the coarse field, phase changes, refine / coarsen, and handoff.

### 2.1 Language and native boundary

C# owns the overall system: scene authoring, viewer, recording I/O, and orchestration of the two layers. Heavy-lifting parts — cell update loops and event-solver kernels — are likely to be rewritten in C or another performant language later. Design for that now, even if Phase 1 kernels are still C#:

- Hot state is **blittable structs in flat arrays** (cells, chunks, coarse fields). No managed object graphs in the inner loop.
- A **minimal P/Invoke-friendly API**: step a region, refine or coarsen a brick, inject a source, read back dirty chunks. C# owns lifetime and I/O; native code borrows buffers.
- Layouts and the recording format stay **language-neutral**: explicit sizes, alignments, and endianness.
- Same-machine reproducibility is a **goal**, not a gate on the native rewrite. Cross-machine bit-exact match is not required (§6, §7).

### 2.2 Cells and chunks

The live sim is a sparse map of fixed-size **chunks** (64×64, Noita-style), not a quadtree. Chunks are the unit of storage, dirty tracking, sleep, I/O, event-frame growth, and recording.

Each chunk holds:

- A 64×64 block of fine cells (or a coarser block if this chunk is at a coarser rung — see §2.4).
- A dirty rectangle of cells that still need work. Settled chunks sleep and cost almost nothing.
- A rung and a world-space origin.
- A **component-id layer**: a `component_id` per cell, stored on the cell or (preferred) a parallel array with the same indexing, so the CA need not touch it. `0` = unassigned.

A fine cell is small:

| Field | Notes |
|---|---|
| `material_id` | Index into the material table. `0` = empty / vacuum. |
| `temperature` | Kelvin. |
| `flags` | Structural, on-fire, etc. |
| `body_id` | Non-zero if this cell belongs to a rigid shard. |
| `damage` | Bond / integrity, only for structural cells. |
| `component_id` | Scene sub-component, or `0`. Prefer a parallel layer (§2.6). Physics ignores this id. |

Do not put a full stress tensor on every grain of powder. Loose materials are a cellular automaton; bonds live on structural materials only. Gas is not a fine-cell material in this version (§2.3, §3).

### 2.3 Material table

Data-driven. No `if (sand)` in the solvers. Suggested parameters:

- Density, default phase (solid / powder / liquid / gas).
- Melting and boiling points.
- Heat capacity, thermal conductivity, emissivity.
- Bond strength (and, later, tensile vs shear if needed).
- `structural` flag: participates in the bond lattice.
- Optional extras as they are needed: friction / topple, flammability, opacity to a laser wavelength.

Phase changes are first-class: heat a cell past `T_melt` / `T_boil` and it changes phase, taking latent heat with it. A **vaporised cell becomes empty**. Its mass and energy are added to the coarse gas field as that material’s **vapour species**.

### 2.4 Multi-resolution

Objects may mix sizes, so cell size is first-class per object (and per chunk), not a single global fine grid.

- Each scene declares a **base cell size** in metres (early tests: sub-metre).
- Chunks and objects choose a **rung**: a power-of-two multiple of that base. A bullet might live at 1×, a ship hull at 8× or 16×.
- The live sim is still a sparse map of fixed-size chunks, each tagged with its rung and world origin. Not a deep tree as the live structure. Trees (or a 2D VDB-like cache) are fine for storage and for stamping results back.
- During an event, refine the region of interest toward the finest rung involved (or finer if needed), splitting coarse cells into fine ones. When it settles, coarsen regions that are again uniform and quiet. Mass must be conserved across that split and merge; energy may decrease but must not increase. Preserve `component_id` (avoid coarsening a mixed-id block into one cell).

### 2.5 Structure and rigid shards

Structural cells have breakable bonds to their neighbours. Bond strength comes from the material table. Our bond system is the fracture solver. When bonds fail:

1. Recompute contiguous bonded groups on the remaining structural cells.
2. Each group that is no longer anchored, or that has broken off, becomes a **rigid body**. Convert the fragment to a polygon with **marching squares** (Noita-style) and hand it to **Box2D** (MIT, C# bindings) for debris motion. Box2D is the first-pass rigid solver; we can adapt or fork it if needed. The cells store a `body_id` and a local coordinate; the body has pose, velocity, and spin.
3. Heavily fragmented or pulverised material can fall back to the CA (powder / debris cells) instead of a rigid body.

The event solver does this often. The slow layer does not run fracture itself; it only does occasional bond-stress checks and may spawn a small event if something snaps (§3).

### 2.6 Scene components

Scene objects (a ship, a station) are authored as a set of **sub-components** (fuel tanks, engines, and so on). This is a labelling of cells, not a physics type.

```
Component
    id
    object_id                    // parent scene object
    tag                          // "fuel_tank_port", "engine_main" — opaque to the sim
    initial_cell_count
    initial_mass
    initial_bond_count           // structural bonds at first-frame / scene start
```

The sim does not know or care what a fuel tank *does*. After an event (and on demand after a long soak), a separate damage-assessment layer reads cells, bonds, and the coarse field and emits a report (§9).

---

## 3. Slow layer

Always on. Cheap. This is the “hours after the hole was punched” sim.

- **Grid:** a **coarse field only** for gas: pressure, temperature, and a gas species mix (mass per species) per coarse cell, plus fine-cell temperatures where solids need to soak or radiate. The field exists only where there is gas, a heated solid, or a useful gradient. Do not fill empty space with air. Fine gas cells and plume particles are a later visual extra, not part of the first solver.
- **Timestep:** fixed and large, about **0.1–1 s**. That is far above an explicit fine-grid diffusion CFL, which is why this layer is coarse, and why diffusion should be implicit or sub-cycled rather than a single explicit fine-cell step.
- **Catch-up:** if the viewer looks away, or an event occupies a region for a while, this layer may run in bursts to catch sim time up.
- **What it does:** conduction through matter; no conduction across vacuum; radiation from solid–vacuum faces (Stefan–Boltzmann is enough to start, `q = εσT⁴`); coarse-field transport and expansion into vacuum; pressure forces where the field meets solids; **steady vent sources** inherited from a settled event (for example a small leak in a pressurised tank).
- **Delayed failure:** occasional bond-stress checks (thermal softening, weakened members). If something would snap, spawn a small new event frame and let the event solver handle the fracture.
- **What it does not do:** impacts, beams, shocks, or the fracture step itself.

Each event frame is a **local region around the event, not the whole object**. Several frames may run at once (§4.1). The slow layer **keeps running outside all of them** and is the **boundary condition** at each edge (pressure, temperature, species, and any adjacent solid state). The event solver owns each interior.

---

## 4. Event solver and source types

A local, high-resolution, adaptive-timestep solve over a **frame** around the event — not the whole of a large participant. Gas inside a frame is still the coarse field, which may be sub-cycled in time. The solver shares the world data model; it just ticks much faster and may refine more.

An **energetic event** is not “a collision type” and “a laser type” with separate physics. It is the same solver, driven by **sources** that dump energy and/or momentum into cells over a short window.

| Source | What it deposits | Typical effects |
|---|---|---|
| **Collision** | Momentum and kinetic energy where bodies meet | Shocks, bond breaking, fracture, ejecta |
| **Laser** | Heat along a ray, mostly at the first surface | Melt, vaporise (cell → empty, mass/energy into the coarse vapour species), ablation recoil; absorption and blooming can wait |
| **Explosion** | Heat plus a pressure spike in a region | Blast, rupture, venting |
| **Future weapons** | A new source definition | No new solver |

**Participants.** An event is a list, not a pair. Each participant is either:

- a **body**: position, velocity, spin, and its own cell grid (materials, temperature, bonds, component ids); or
- an **energy source**: type, pose / direction, power, duration, and any beam or blast parameters.

### 4.1 Event frames: growth and merge

A **frame** is the set of chunks the event solver currently owns for one event.

**Growth.** Start from the pre-roll neighbourhood, not from the whole object. At each step (or on a short cadence), claim any neighbouring chunk that activity has reached or is about to reach: a shock or stress front, a temperature or pressure jump, a rigid-body / debris AABB, or a beam path — plus a one-chunk halo so the CFL region is not on the boundary. Newly claimed chunks are taken over from the slow layer and refined if needed; the slow layer remains the boundary condition on the new perimeter. There is no object-sized cap. An explosive shell detonating inside a ship may grow the frame through the interior as the blast spreads; chunks the disturbance never reaches stay in the slow layer.

**Multiple frames.** Several frames may run at once. Typical cases: two hits on opposite sides of a hull, or debris that has left one frame and is about to strike a distant object. A new frame opens on the usual pre-roll trigger (§5). The slow layer runs in the gaps between frames. Quiet debris that has left a frame can coast in the slow layer as a Box2D body until a new contact is predicted — that opens a **new** frame, rather than growing the old one without bound.

**Merge.** If two frames’ chunk sets **overlap or touch** (adjacent including diagonally), they merge into one:

- The window becomes the union of chunks, plus a shared halo.
- Participants, sources, and in-flight bodies are unioned. Newly covered material is ingested.
- The earlier `t0` (or the larger frame, if times are equal) continues; the other is recorded as merged-into.
- Use the stricter of the two CFL policies.
- For recording: keep both original first frames, write a merge record (`t`, the two ids, the combined window), and later a single last frame for the survivor. A re-sim plays both until merge time, then one solver.
- The slow layer’s boundary condition updates to the new perimeter.

---

## 5. Event lifecycle

Start from **time**, not distance. A bullet covers a couple of metres in microseconds; an asteroid covers them slowly. A practical trigger: start when the fastest participant is within a few of its own lengths of a target, *or* a few fine timesteps away — whichever is later enough that heating, shocks, and debris paths can settle in before contact.

```mermaid
stateDiagram-v2
    [*] --> Watch: slow layer ticking
    Watch --> Triggered: closest approach within T_preroll
    Triggered --> Preroll: snapshot first frame in a local window
    Preroll --> Running: refine, adaptive CFL
    Running --> Running: grow, ingest, or merge
    Running --> Settling: no break, melt, or vapour for N steps
    Settling --> Handoff: last frame plus optional vent source
    Handoff --> Watch: slow layer resumes or catches up
```

1. **Trigger.** Something in the world (or a scripted setup) predicts contact or a beam-on time. Open an event frame with start time `t0`.
2. **Pre-roll.** Snapshot the local window — participants and sources at `t0`, *before* contact. Store this as the event’s **first frame**. Refine the window. The slow layer yields the interior and becomes the boundary condition.
3. **Run.** Adaptive CFL steps (§6). Sources inject energy and momentum. Bonds break, shards become Box2D bodies, the coarse gas field and solid temperatures are updated. Grow, ingest, or merge as in §4.1.
4. **Settle.** Start with: **no bond breaking, melting, or vaporising for N steps**. Tune N by experiment. Finished sources (laser off, impulse over) drop out first. An ongoing **low-damage flow** (a small leak in a pressurised tank, a residual vent) is *not* a reason to keep the fine solver running: hand it to the slow layer as a **steady vent source**.
5. **Handoff.** Stamp the **last frame** into the shared world (this stamp is the authority for world state, §7). Coarsen where it is safe. Pass any vent sources to the slow layer. Run the damage-assessment layer on the aftermath (§9). The slow layer continues the soak, vent, and radiate, and may later spawn a small new frame if a weakened member fails.

---

## 6. Timing

One shared sim-time axis for the world, the slow layer, events, and the viewer.

**CFL** sizes a step so nothing travels more than about one cell: `dt ≈ dx / v_max`. Use it in the event solver. If a region is refined, `dx` is smaller and `dt` shrinks with it. Different regions of the same event may step at different rates (fine cells near the impact, coarser cells around it). As the event calms, `v_max` falls and `dt` grows again. Prefer that the choice of `dt` be a **pure function of state**, which helps same-machine re-sim.

- **Slow layer:** fixed `dt` in the 0.1–1 s range. Not CFL-sized for shocks; it must not be asked to carry them.
- **Event solver:** adaptive, CFL-sized, possibly sub-cycled per region. A 1 km/s body on 1 cm cells needs ~10 µs steps; a slow approach on 1 m cells can take much larger ones. Simultaneous frames may step on different local `dt`s until they merge.
- **Playback:** re-sim from the stored first frame, displayed at any rate (§7). An optional short-term keyframe cache avoids re-simming from `t0` on every scrub.

Do not tie ticks to “one pixel per tick” alone (speeds become quantised, the timeline gets messy). Do not use a single fixed `dt` for events (fast objects tunnel).

**Reproducibility** is covered in §7: same-machine match is a goal, not a hard requirement; cross-machine bit-exact determinism is not required.

A **co-moving event frame** (barycentre of the participants) would keep absolute cruise velocity out of the CFL budget. It is a **nice-to-have, low priority**. Implement it early only if it is cheap; otherwise leave it for later.

---

## 7. Recording and replay

Store each event’s **first frame** (setup / pre-roll start) and **last frame** (handoff state). The last frame is the authority for the world after the event. Detailed playback, later, is a **re-sim from the first frame**, not a stored high-detail movie.

```
MaterialTable                    // versioned; a re-sim should use the same parameters
GravityField                     // none | down | point mass

Participant
    id, kind                     // Body | Source
    pose, velocity, omega        // at snapshot time
    chunks                       // body: sparse fine cells (material, T, damage, body_id, component_id)
    source                       // type, power, direction, duration, beam/blast params

EventSetup                       // first frame
    event_id, t0
    participants[]
    seeds
    timestep_policy
    window_origin

EventHandoff                     // last frame; authority for world state
    t_end, end_reason            // Settled | VentHandoff | MergedInto | Aborted | ...
    world_stamp                  // materials, coarse field, bodies, vent sources, component ids
    state_hash                   // optional; useful for same-machine checks
    merged_from[]                // event ids absorbed, if any

EventRecording
    format_version
    first_frame                  // EventSetup
    last_frame                   // EventHandoff
    merge_log[]                  // t, absorbed_id, surviving_id, window
    keyframe_cache[]             // optional, short-term, not the archival format
    damage_report                // §9, written at handoff
```

Practical rules:

- Always store the **first and last frames**. The world is updated from the last frame, even if a later re-sim would drift.
- A re-sim from the first frame (following any merge log) is the long-term way to get detailed in-between playback. Same-machine reproducibility is a goal: a second run on the same machine *should* usually match, but it is **best effort**, not a pass/fail contract.
- **Cross-machine bit-exact match is not required.** In multiplayer the **host owns the replay**: it sends replay data (at least first + last frame, plus any short-term cache it has) to clients. A client that wants a re-sim asks the host to run it and send the result. Clients do not have to reproduce the host’s bits.
- A **short-term keyframe cache** is optional, for instant scrubbing of a recent event. It can be discarded; first and last frames are kept.
- Version the material table. A setup should be replayed against the parameters it was baked with.

The slow layer does not need a cinematic recording. Optionally keep coarse-field snapshots at a low rate so a long soak can be scrubbed, or just run it forward.

---

## 8. Viewer and visualisation

2D is the product because it is readable. The view is a **side-on cross-section**; gravity typically appears as down the screen, but the field can still be off or toward a point. The viewer is an interactive after-action tool, not a film exporter (a film export can come later). Host-game UI and rendering integration is TBD.

- Replay an event by re-sim from its first frame, or from a short-term keyframe cache if one is present. Play at 1× or any slow-motion factor. Camera pan / zoom. Multiplayer uses host-provided data (§7).
- Base view: material colours, plus Box2D / marching-squares outlines for rigid shards. Optional overlay of component bounds / ids.
- Toggle overlays: **temperature**, **pressure**, **stress / damage**, **velocity**, **vacuum vs gas**, **event-frame** outlines, and post-event **component damage** from the report. Consistent colour scale, legend, and a numeric readout under the cursor.
- During the slow layer, the same overlays apply to the live world. If the layer is catching up, show sim time vs wall time clearly.
- Optional later: a movable slice if a 3D sim exists. Not needed in 2D.

---

## 9. Damage assessment

A separate layer, run at handoff (and on demand after a long soak). It does not run inside the inner loop and does not decide whether a component still works.

It aggregates, per `component_id`, at least:

- Cells and mass remaining vs the component’s initial counts; fraction of cells / mass lost (including vaporised cells that became empty).
- Bonds intact vs broken; fraction of bonds broken.
- Peak temperature during the event, and current temperature (max and mass-weighted mean over remaining cells).
- Exposure to vacuum (fraction of remaining cells with a face on vacuum) and pressure loss (for example, a volume that was pressurised at first frame and has now equalised).

It then emits a **damage fraction** per component (`0–1`) from a **configurable** weighted aggregate of those metrics. The weights are data, not hard-coded physics. The host game maps the fraction and/or the raw metrics through its own thresholds to **functional / reduced capacity / destroyed**. That mapping is outside the sim.

```
ComponentDamage
    component_id, object_id
    cells_initial, cells_remaining, fraction_cells_lost
    mass_initial, mass_remaining, fraction_mass_lost
    bonds_initial, bonds_broken, fraction_bonds_broken
    temperature_peak, temperature_current_max, temperature_current_mean
    fraction_vacuum_exposed
    pressure_initial, pressure_current      // if the component enclosed a volume
    damage_fraction                         // 0-1, configurable aggregate; not a verdict

DamageReport
    event_id, t
    components[]                            // one row per component that existed at first frame
```

A component with no remaining cells is `damage_fraction = 1`. Detached but intact fragments still count as remaining mass for that component unless the host decides otherwise later; the report can also note mass that is no longer structurally attached.

---

## 10. Phased prototype plan

Build in this order, in C#, against the native-friendly layouts in §2.1. Each **sub-phase** has its own concrete go / no-go test and is a comparison checkpoint. Do not skip sub-phases. Carry scene base cell size, per-chunk rungs, and a `component_id` layer from **1a**, even if early scenes use one rung and few labels. Do not start mixed-rung events or setup-replay until the layers beneath feel right.

Sub-phases were split on 27 November 2026 so work can be compared at several checkpoints. The original phase goals are unchanged; they are now the sum of their sub-phases.

### Phase 1 — 2D playground

**1a — Scene and data model.** An authored side-on scene; 64×64 fine chunks; material table (wall, sand, liquid, vacuum); SI metres, sub-metre cells; `component_id` layer present (including `0` = unassigned). No CA motion required yet.
*Go / no-go:* a sealed ship can be authored as a solid wall shell with sand and vacuum cells, and each cell can report its material and `component_id`.

**1b — CA motion under downward gravity.** Cellular-automaton motion only, with dirty rects; gravity is “down the view.”
*Go / no-go:* sand piles under planetary gravity (down the view) and does not leak through the ship shell.

**1c — Gravity as a vector.** Gravity can be down, off, or toward a point.
*Go / no-go:* with gravity off, the same sand floats or drifts instead of piling; a toward-a-point field pulls sand inward.

### Phase 2 — Slow heat and pressure layer

**2a — Coarse field and audit.** Coarse sparse field with pressure, temperature, and species mix; large fixed `dt`; mass/energy audit on each step.
*Go / no-go:* the coarse field can be initialised and stepped; the audit never sees mass change or energy gain on a quiet scene.

**2b — Conduction and radiation.** Heat conduction through materials, plus a first-pass radiation term.
*Go / no-go:* heat soaks through a hull; a hot surface in vacuum cools by radiation; the audit still never sees mass change or energy gain.

**2c — Expansion, convection, and vents.** Expansion into vacuum; gravity-aware gas (convection); burst catch-up; a residual leak can be a steady vent source.
*Go / no-go:* a holed habitat equalises and then cools by radiation; convection occurs on a planet and not in zero-G; a small leak can be represented as a steady vent source.

### Phase 3 — Bonds and shards

**3a — Bond lattice and fracture.** Bond lattice on structural materials; fracture in our bond system. No Box2D yet. Powder stays CA.
*Go / no-go:* a thin plastic plate snaps under a given impulse; a thicker steel plate, same impulse, does not.

**3b — Rigid shards.** Marching squares → Box2D (MIT, first pass; fork later if needed) for detached chunks; powder stays CA. Do not add Box2D until this sub-phase.
*Go / no-go:* the snapped shard becomes a Box2D body and continues as a rigid piece; powder in the same scene still uses CA.

**3c — Delayed failure in the slow layer.** Slow-layer bond-stress checks that can spawn a small new event frame (a stub frame is enough until Phase 4).
*Go / no-go:* a weakened beam that does not fail immediately later fails under lingering load in the slow layer, and that failure is raised as a new event frame.

### Phase 4 — Event solver, sources, and frames

**4a — Local frames.** Pre-roll by time; a local frame that grows into neighbouring chunks, with the slow layer as the boundary condition; adaptive CFL; settle after N quiet steps, or hand off a residual leak as a vent source.
*Go / no-go:* an internal blast grows the frame through a ship without taking the whole object at `t0`; when it settles, a residual leak can be handed off as a vent source.

**4b — Several frames.** Several frames at once; overlap or touch merges them.
*Go / no-go:* two distant hits stay two frames until they touch, then merge.

**4c — Sources.** Collision and laser sources (an explosion source can follow immediately); vaporise-to-empty with mass and energy added as a vapour species; vacuum recoil.
*Go / no-go:* a bullet vs a plate breaks or pits as expected; a laser heats, cuts or vaporises the first surface and the coarse field gains that vapour; in vacuum the departing mass imparts recoil.

### Phase 5 — Record, re-sim, handoff

**5a — First and last frames.** Store first and last frames (plus an optional hash and a short-term cache). The world always takes the last frame.
*Go / no-go:* first and last frames are stored and the world continues from the last (the hole keeps venting, the hull keeps cooling).

**5b — Replay by re-sim.** Replay detailed motion by re-sim from the first frame when wanted.
*Go / no-go:* detailed motion can be replayed by re-sim from the first frame. A same-machine `state_hash` check is **best-effort** — useful if it matches, not a sub-phase failure if Box2D drifts slightly.

### Phase 6 — Mixed rungs

**6a — Coexisting rungs.** Participants at different power-of-two rungs in one scene, and both can be stepped.
*Go / no-go:* a coarser body and a finer body in the same scene both update without one being resampled away.

**6b — Refine and coarsen.** Refine around the event and coarsen on handoff, with mass conserved and no energy gain.
*Go / no-go:* a small projectile vs a large structure is fine only near the hit; coarsening on handoff conserves mass and does not gain energy.

### Phase 7 — Damage assessment

**7a — Per-component metrics.** After handoff, aggregate raw per-component metrics (§9).
*Go / no-go:* a ship with a labelled fuel tank and engine is hit; the report lists per-component mass and cells lost, bonds, temperatures, vacuum exposure and pressure change, with a high loss on the tank and a low loss on the engine.

**7b — Damage fraction.** A configurable 0–1 `damage_fraction` from a weighted aggregate of those metrics. The sim does not decide functionality.
*Go / no-go:* the tank’s `damage_fraction` is high and the engine’s is low; the sim itself does not mark either as destroyed.

**Later, optional.** Co-moving event frame (do it earlier if it turns out cheap); fine gas cells or plume particles as a visual extra; film export; a movable 2D slice over a small 3D event bake. Not on the path to a first useful viewer.

---

*End of draft. Decisions in this document are as of 26 November 2026; §10 sub-phases as of 27 November 2026 (Pacific/Auckland).*
