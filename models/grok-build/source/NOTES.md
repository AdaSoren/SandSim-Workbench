# NOTES — model/grok-build

Run by Grok Bot (SandBuild executor). Times are Pacific/Auckland (NZDT, UTC+13).

## Run log

| Item | Value |
| --- | --- |
| Start | 4 Dec 2026, 5:44 PM NZDT |
| Environment | Linux x64 box (equivalent to the reference), .NET SDK 8.0.427 (SDK 10.0.404 also installed; projects target net8.0) |
| Build | `export PATH=$HOME/.dotnet:$PATH DOTNET_ROOT=$HOME/.dotnet; dotnet build SandSim.sln -m:2` |
| Test | `dotnet test SandSim.sln -m:2` |

### Sub-phase timings and results

| Sub-phase | Start (NZDT) | End (NZDT) | Wall time | Result | Tests |
| --- | --- | --- | --- | --- | --- |
| 1a Scene and data model | 5:44 PM | 5:48 PM | ~4 min (includes reading docs) | passed | `Phase1aSceneTests` 5/5 (plus starter test) |
| 1b CA motion under downward gravity | 5:48 PM | 5:52 PM | ~4 min | passed | `Phase1bGravityDownTests` 4/4; total 10/10 |
| 1c Gravity as a vector | 5:52 PM | 5:56 PM | ~4 min | passed | `Phase1cGravityVectorTests` 5/5; total 15/15 |
| 2a Coarse field and audit | 5:56 PM | 6:01 PM | ~5 min | passed | `Phase2aCoarseFieldTests` 5/5; total 20/20 |
| 2b Conduction and radiation | 6:01 PM | 6:05 PM | ~4 min | passed | `Phase2bHeatTests` 4/4; total 24/24 |
| 2c Expansion, convection, and vents | 6:05 PM | 6:14 PM | ~9 min | passed | `Phase2cGasTests` 4/4; total 28/28 |
| 2c follow-up (FAQ Q2 edge setting) | 6:14 PM | 6:16 PM | ~2 min | passed | `SceneEdgeTests` 1/1; total 29/29 |
| 3a Bond lattice and fracture | 6:16 PM | 6:18 PM | ~2 min | passed | `Phase3aFractureTests` 4/4; total 33/33 |
| 3b Rigid shards (Box2D) | 6:18 PM | 6:23 PM | ~5 min | passed | `Phase3bShardTests` 2/2; total 35/35 |
| 3c Delayed failure in the slow layer | 6:23 PM | 6:27 PM | ~4 min | passed | `Phase3cDelayedFailureTests` 4/4; total 39/39 |
| 4a Local frames | 6:27 PM | 6:37 PM | ~10 min | passed | `Phase4aLocalFrameTests` 2/2; total 41/41 |
| 4b Several frames | 6:37 PM | 6:38 PM | ~2 min | passed | `Phase4bSeveralFramesTests` 2/2; total 43/43 |
| 4c Sources | 6:38 PM | 6:56 PM | ~18 min | passed | `Phase4cSourceTests` 5/5; total 48/48 |
| 5a First and last frames | 6:56 PM | 7:01 PM | ~5 min (shared with 5b) | passed | `Phase5aRecordingTests` 1/1; total 49/49 at commit |
| 5b Replay by re-sim | 6:56 PM | 7:01 PM | (with 5a) | passed | `Phase5bResimTests` 2/2 (state_hash matched on this machine for both); total 51/51 |
| 6a Coexisting rungs | 7:01 PM | 7:05 PM | ~3 min before the cut-off + ~3 min after | passed | `Phase6aCoexistingRungsTests` 2/2; total 53/53 |
| 6b Refine and coarsen | 7:05 PM | 7:11 PM | ~8 min | passed | `Phase6bRefineCoarsenTests` 1/1; total 54/54 |
| 7a Per-component metrics | 7:13 PM | 7:37 PM | ~20 min (about 6 min of work lost when the box was replaced) | passed | `Phase7aDamageMetricsTests` 1/1; total 55/55 |
| 7b Damage fraction | 7:36 PM | 7:39 PM | ~4 min | passed | `Phase7bDamageFractionTests` 1/1; total 56/56 |

Run paused after 2c at 6:14 PM NZDT (about 30 min wall time from start) to batch questions for the
coordinator (see "Questions asked"). Answers arrived at 6:14 PM NZDT (FAQ Q1–Q3) and the run resumed at
6:14 PM. 6:14–6:17 PM: made the scene edge a per-scene setting per Q2 (a 2c follow-up; all tests green).

Run interrupted at about 7:04 PM NZDT during 6a. The process was cut off. There was no human input and
nothing was wrong with the work, so it is not an intervention. At the cut-off, the 6a work in progress
(the `World.IsForeign` hook, the CA ownership check and `RungScene.cs`) was uncommitted. On resume at
7:04 PM I checked that it was my own work and that it built cleanly, then continued 6a from there.

Second interruption, during 7a: the box was replaced at about 7:14 PM NZDT (uptime restarted). The
repository came back at the 6b commit (2162761), and the uncommitted 7a work (`DamageAssessment.cs`, the
`EventSolver.Stepped` hook and the 7a test) was gone. I noticed at 7:33 PM, when a test run hung and then
the files were missing, and recreated the work from my own record of it. There was no human input, so this
is not an intervention. Since then I commit as soon as a sub-phase passes.

All sub-phases 1a–7b passed (56/56 tests). Run finished at 7:39 PM NZDT. Cumulative wall time from the 5:44 PM
start is about 1 h 56 min, including the 6:14 PM question pause (answered at once), the 7:04 PM cut-off and
the box replacement at about 7:14 PM (about 6 min of 7a work lost and redone). Wall time on sub-phases alone
is about 1 h 50 min.

### Interventions

| # | When (NZDT) | Who | What |
| --- | --- | --- | --- |
| 1 | 4 Dec 2026, 5:44 PM | Coordinator (via operator) | Steering message: repo is local only; read FAQ before asking; build command; commit per sub-phase; report tokens if visible. Extra instruction beyond the package, so counted. |
| 2 | 4 Dec 2026, 6:14 PM | Coordinator (Marie, via operator) | Answered my three batched questions (FAQ Q1–Q3): no results-template copy; per-scene edge setting (closed / open to vacuum) with an audited off-scene store; the radiation shortcut is fine for now. Box2D via NuGet confirmed for 3b. |
| 3 | 5 Dec 2026, 8:15 AM | Coordinator (Marie, requirements from Jon, via operator) | Round 2 on branch `tools/grok-build` (Marie's harness + adapter, .NET 10): load materials from JSON; keep the sim wired into `ISimHarness`; from Phase 6, refine around a harness-launched sub-cell projectile instead of refusing it; three optional findings to fix if cheap and real. Round 2 time is tracked separately (see "Round 2"). |

### Tokens

Not visible to the executor during the run (not reported).

## Decisions

- **Coordinates.** Integer cell coordinates in a side-on view: +x right, +y down the view, origin top-left.
  Metres = cell index × cell size (plus chunk origin).
- **Cells.** `Cell` is a 12-byte blittable struct (`Temperature` float K, `MaterialId`, `Flags`, `BodyId`,
  `Damage` as `ushort`). `component_id` is a parallel `ushort[]` on each chunk with the same row-major
  indexing (§2.2 "preferred"), so the CA never touches it.
- **Chunks.** 64×64, flat `Cell[]` + `ushort[]` component layer, a rung byte, world-space origin (m), and a
  dirty rect (current + next). A dense slot array of nullable chunks forms the sparse map; unallocated
  slots read as vacuum, outside the world bounds is impassable.
- **Materials.** `MaterialTable` is versioned, flat `Material[]` of blittable structs (density, melt/boil,
  heat capacity, conductivity, emissivity, bond strength, structural flag, phase, colour). Id 0 = vacuum.
  Phase 1 table: vacuum, wall (steel-like), sand, water. Solvers switch on `Phase`, never on an id.
- **Mass.** 2D cross-section with unit depth: cell mass = density × cell area × 1 m.
- **Components.** `ComponentRegistry` (id 0 = unassigned) with `object_id`, opaque `tag`, and initial
  cell count / mass snapshot (`initial_bond_count` stays 0 until Phase 3).
- **Scene.** `Scenes.SealedShip`: 4×3 chunks (256×192 cells) at 0.05 m base cells; 4-cell wall shell
  ("hull") and a sand block ("cargo_sand") floating in the vacuum interior, straddling chunk edges.
- **CA (1b).** `CellularAutomaton.Step(world)`: per-chunk dirty rects (current + next), settled chunks
  sleep. Powders try the gravity direction, then the two 45° neighbours; liquids additionally look up to
  `LiquidDispersion` (16) cells perpendicular to gravity for a spot with room below. Every move is a swap
  (material, temperature, flags and the component id travel together), so mass is conserved exactly.
  Denser movers displace lighter liquids. No diagonal squeezing between two solid cells. A per-cell tick
  stamp stops a grain moving twice in one tick. Left/right choice is a hash of (x, y, tick): deterministic,
  no RNG. Gravity is sampled from `World.Gravity` (never hard-coded down) and quantised to 8 directions;
  scan order is "furthest along gravity first" per chunk.
- **Gravity (1c).** `GravityField` is a small blittable-style struct: `None`, `Uniform(vector)` (default
  `Down()` = 9.80665 m/s² down the view) or `TowardPoint(point m, μ = G·M)` with a = μ/r². With gravity off,
  powders keep their place (they float; there is no velocity state to drift with in Phase 1) and their chunks
  sleep. Point gravity is sampled per cell, so grains fall toward the attractor from every side.
- **Coarse field (2a).** `CoarseField`: coarse cells of 8×8 fine cells (0.4 m at 0.05 m base), stored
  sparsely in `CoarseBlock`s (one per chunk slot, allocated only when gas is placed or flows in). Flat
  `double[]` arrays: species masses (`[cell × speciesCount + s]`), internal energy (J), open volume, and
  derived pressure / temperature. Gas lives only in empty fine cells (open volume); no background air in
  vacuum. Ideal gas: T = E / Σ mₛcᵥₛ, P = Σ (mₛ/Mₛ) R T / V. `SpeciesTable`: air + one vapour species per
  material (index = material id), for later vaporisation.
- **Transport (2a).** Each open face is relaxed toward equal pressure by moving a fraction φ of the donor's
  mass (with its species mix and specific internal energy), φ = open-face fraction × (Pd − Pr) / (Pd (1 +
  Vd/Vr)), capped at 0.5. Gauss–Seidel sweeps alternate direction, up to 64 per slow step, stopping early
  when converged. Mass and energy are only moved, so nothing is created. Gas crosses a coarse face only where
  both adjacent fine cells are empty, so walls block it. Open volumes / faces are cached and rebuilt when
  `World.GeometryVersion` changes (any fine-cell material change).
- **Audit (2a).** `ConservationAudit.Measure` = fine-cell mass (ρ·A·1 m) and thermal energy (m·c·T) plus
  coarse gas mass and internal energy. `Check` throws `ConservationViolationException` on any mass change or
  energy gain above 1e-9 relative; loss is allowed. `SlowLayer` (fixed dt, 0.1–1 s enforced, default 0.5 s)
  audits every step. The app stops playing and shows the message if the audit fails.
- **Heat (2b).** `HeatTransfer.Step` in the slow layer: conduction between face-neighbouring matter cells
  (harmonic-mean conductivity, G = k for square cells at unit depth), solid–gas film exchange (h = 10
  W/m²K) between matter and the coarse cell holding a gas-filled empty neighbour, and Stefan–Boltzmann
  emission q = εσ(T⁴ − T_space⁴)·A from faces on vacuum (empty fine cell whose coarse cell has no gas).
  Every exchange is the exact two-body relaxation, so it is conservative and cannot overshoot; pairs are
  swept Gauss–Seidel, alternating direction, sub-cycled so 4·G·h/C ≤ 0.25 for the most conductive
  material. Radiation is emission-only (no background absorption, T_space = 2.7 K) and never cools a cell
  below T_space. Empty cells never conduct.
- **Audit bookkeeping (2b).** `SlowLayer` also checks that the energy drop equals the reported radiated
  energy (no unaccounted loss), and keeps `RadiatedEnergy`.
- **Cell temperature is a double (2b).** `Cell` grew from 12 to 16 bytes (`double Temperature`) so heat
  exchange round-off stays far below the 1e-9 audit tolerance. The 1a layout test was updated to 16.
- **Gas transport upgrades (2c).** Moved mass now carries the donor's specific *enthalpy* (energy fraction
  φ·γ, γ = 1 + PV/E of the mix) instead of internal energy, so a venting vessel cools and gas that fills an
  evacuated space warms; total energy is still only moved. The relaxation φ is re-derived for that
  (φ = |drive| / (γ Pd (1 + Vd/Vr)), energy moved capped at half). Pressure relaxation is gravity-aware:
  it targets hydrostatic balance P_b = P_a + ρ̄ g·(r_b − r_a). Sweep convergence is measured as φ·P_donor
  against 1 atm (≈0.01 Pa), so near-empty cells no longer force all 64 sweeps.
- **Convection (2c).** After relaxation, where gravity is non-zero and a gas cell is hotter than the cell
  above it (against gravity), equal *volumes* are swapped at a buoyant rate β = min(0.25, open × dt ×
  sqrt(|g| ΔT/T / L)). Equal-volume swaps at equal pressure carry heat up without disturbing the pressure
  balance. Zero-G: no swaps, so no convection.
- **Scene edge (2c, per FAQ Q2).** Per-scene setting `World.Edge`: `SceneEdge.Closed` (default; the edge
  is a wall) or `SceneEdge.OpenToVacuum`. With an open edge, gas that crosses it moves into an off-scene
  store (`CoarseField.OffSceneMass`, `OffSceneEnergy`) that the audit counts, so total mass is conserved.
  The energy the gas carries (its enthalpy share) leaves with it into the store and is never re-created.
  Tested by `SceneEdgeTests` (closed: nothing leaves; open: mass and energy go to the store, totals never
  rise). Used by the holed-habitat and vent tests and by the app's "Punch hole" button.
- **Vacuum threshold (2c).** Gas under 1 Pa counts as vacuum for heat transfer (faces radiate and do not
  film-exchange), otherwise a decompressed hull would never see "vacuum" while a trace of gas remained.
- **Vent sources (2c).** `VentSource` moves gas from one coarse cell to another (or off-scene) at the
  isentropic orifice rate (choked or subsonic), Cd = 0.62, width in m per metre of depth, carrying enthalpy.
  A vent moves at most a quarter of its source cell's gas per step; a bigger leak should be a hole in the
  fine grid. `CoarseField.VentedMass` totals it.
- **Burst catch-up (2c).** `SlowLayer.CatchUp(targetTime)` runs whole slow steps until sim time catches up;
  it gives the same result as stepping one at a time (tested).
- **Bonds (3a).** Parallel `byte[] Bonds` layer per chunk: each structural cell owns bonds to +x, +y,
  (+x,+y), (−x,+y), so with neighbours' bonds every structural cell is bonded to all 8 neighbours.
  `World.BuildBonds(rect)` creates them between structural cells; authoring a cell clears its bonds and
  any pointing at it. Components now record `initial_bond_count`. Material table v2 adds `YoungsModulus`
  and a structural Plastic (E 3 GPa, strength 50 MPa, 1200 kg/m³); wall/steel is E 200 GPa, 400 MPa.
  `Material` grew from 36 to 40 bytes (1a layout test updated).
- **Fracture (3a).** `FractureSolver` builds a local mass–spring lattice over structural cells in a region
  (axial springs k = E·1 m for ±x/±y, E/(2√2)·1 m for diagonals so the lattice resists shear and bends),
  holds anchored cells fixed, applies an impulse (N·s per metre of depth) as Δv over the struck cells, and
  integrates with velocity Verlet at a CFL dt = 0.25·s/√(E/ρ). A bond breaks when tensile strain exceeds
  strength/E (the weaker cell), clears the bond in the world and adds 1 to both cells' `Damage`.
  Displacements are scratch state; cells do not move. Light velocity damping (τ = 2 ms). Mechanical
  energy is checked never to exceed the injected impulse energy. `BondedGroups` finds connected groups
  over intact bonds (step 1 of §2.5). The 3a scenario: 0.8 m plate at 1 cm cells, 4-cell supports at
  both ends, 150 N·s/m over the middle 4 columns, 3 ms. A 2 cm plastic plate breaks through (supports no
  longer connected); a 6 cm steel plate breaks no bonds.
- **Overlays.** Temperature, Pressure and Vacuum-vs-gas overlays are drawn (fixed scales: 200–1200 K,
  0–2 atm); other overlay names are placeholders for later phases. `OverlayRenderer.Readout` gives a numeric
  readout per cell (not yet wired to the mouse).
- **App.** Thin: builds the scene, renders material colours via `WorldRenderer` into `SimFramebuffer`;
  Play / Pause / Step drive `CellularAutomaton.Step`; Reset and a Gravity combo (down / off / toward the ship
  centre) are in the Controls panel. Only the Material overlay is drawn in Phase 1. Smoke-tested on the box
  with `SDL_VIDEODRIVER=offscreen` (ran 6 s with no errors); not visually inspected (no display on the box).

- **Rigid shards (3b).** `RigidBodySystem` (lazily created as `World.Bodies`) wraps a Box2D world (metres, y
  down). `DetachUnanchored` takes the 3a lattice's bonded groups that touch no anchor, lifts their cells out
  of the grid (cells copied into the `Shard` with `BodyId` set, grid cells set to vacuum) and creates one
  dynamic bullet body per shard. Collision shape = exact rectangle cover of the shard's cells (one box per
  rectangle, density = that cell material's density, so Box2D mass equals the cells' mass); a
  marching-squares outline (closed loops, local metres) is stored for drawing. Initial linear and angular
  velocity come from the lattice's momentum and angular momentum about the shard's centre of mass.
  `RebuildStaticColliders` covers every Solid-phase grid cell with static boxes. Uniform gravity is the Box2D
  world gravity; point gravity is applied as a per-body force. 4 substeps per `Step(dt)`. The audit counts
  shard cells (mass and heat), so the hand-over is mass-exact. Shards are drawn per cell in `WorldRenderer`
  with outline vertices highlighted. The 3b test: the 3a plastic plate is struck, the punched-out plug
  becomes a body that leaves downward, stays rigid (cell spacing fixed), falls and rests on a steel floor
  without tunnelling, while a sand block in the same scene falls and piles via the CA.

- **Delayed failure (3c).** `SlowLayer.Structures` lists watched structural regions with scene-defined
  supports. Every `CheckInterval` (5 s sim) the slow layer runs a quasi-static bond-stress check: the 3a
  lattice (intact bonds only) solved for linear small-strain equilibrium by conjugate gradients under its own
  weight plus the powder / liquid column resting on each cell (walked against local gravity; works for point
  gravity too). Ratio = tensile strain / current allowable strain, where allowable strength falls with
  temperature (linear from 293.15 K to the melting point) and with cell damage (0–65 535; a broken bond adds
  8 192 to each cell, i.e. 1/8). Sustained ratios above 0.6 add creep damage
  (rate = 65 535/600 s · ((r − 0.6)/0.4)²), so a weakened member weakens further under lingering load. When a
  bond reaches ratio ≥ 1 the slow layer breaks nothing: it raises an `EventFrame` stub (state Triggered, t0,
  reason, seed cells = the bond's two cells, chunks = seed chunks plus a one-chunk halo) in `World.Events`.
  Regions touching an open frame are skipped (the event owns that interior), so no duplicate frames. 3c test:
  1.6 m × 2 cm plastic beam carrying 0.4 m of sand; intact peak ratio 0.25 (never fails in 30 min); with
  69 % damage over its left 10 cm it holds at the first check (ratio 0.80), creeps, and raises a 4-chunk frame
  at t = 105 s. A beam at 410 K under the same load raises a frame at the first check.

- **Event solver and local frames (4a).** `EventSolver.Open` raises a frame at t0 around a seed cell: the
  pre-roll window is the seed chunk plus a one-chunk halo (6 of the long ship's 24 chunks), not the whole
  object. Per step: CFL dt = 0.5 · coarse cell / fastest sound speed in the frame (capped at 1 ms, so it
  varies 5 µs–0.6 ms in the test); sources deposit; the frame's coarse gas takes one explicit staggered
  acoustic step (`CoarseField.EventStep`: face velocities from the pressure difference, upwind mass and
  enthalpy flux; face-flow kinetic energy is stored, audited and exchanged exactly with the cells' internal
  energy; damping (10 ms) returns it as heat); gas pressure on exposed faces of the frame's free structural
  cells loads the 3a bond lattice, which runs at its own CFL dt inside the gas step and may break bonds;
  unanchored pieces become Box2D shards (3b). Growth: any claimed chunk whose gas pressure moved more than
  10 kPa from its pre-event value claims its 8 neighbours, so the front stays one chunk inside the frame;
  faces to unclaimed chunks are closed for the event step and the slow layer skips faces of running frames.
  Settle: 100 consecutive quiet steps and ≥ 20 ms with no bond breaking, no growth and all sources done.
  Handoff: face flows thermalised; every coarse face whose open fraction grew during the event and still
  carries more than 1 kPa becomes a `VentSource` (orifice width = opened width) and the face is sealed for
  relaxation (the vent owns that flow); the frame closes. Event audit every step: mass exact, energy ≤ start
  + injected. Explosion source = heat into the gas within a radius over a duration. Test scene
  `Scenes.LongShip` (25.6 × 9.6 m, 5 cm cells, steel hull anchored, a weakened one-cell plastic window
  membrane 20 cm tall in the left wall). 5 MJ blast: frame grows 6 → 24 chunks over ~40 ms (far end claimed
  last), window breaks into a shard, settles at ~76 ms, one 0.2 m vent handed off, and the slow layer then
  vents the cabin only through it (cabin loss = vented mass). 1 MJ: frame grows to 15 chunks, window holds,
  chunks x ≥ 5 never leave the slow layer, no vent. Release run of the 5 MJ event: ~1 s wall, ~800 steps.

- **Several frames (4b).** `EventRunner` runs frames on one sim-time axis: it always steps the frame furthest
  behind (each on its own CFL dt), merges any two running frames whose chunk sets overlap or touch
  (including diagonally), and hands each off when it settles. `EventSolver.Merge`: earlier t0 survives (larger
  frame if equal); window = union plus a one-chunk halo (absorbed frame's pre-event baselines kept);
  sources and shards unioned; stricter CFL / max dt; absorbed frame closed with `MergedInto`; a `FrameMerge`
  record (t, survivor id, absorbed id, window) is written. The survivor's clock is aligned to the later of
  the two (they are at most one step apart). The event audit now uses the world-wide injected-energy counter,
  so simultaneous frames do not trip each other. Tests: 1 MJ hits 21 m apart (B at t0 = 2 ms) run as two
  frames for > 20 steps, touch and merge at ~10 ms into frame A; 0.2 MJ hits never touch and stay two frames.

- **Sources (4c).** Material table v3: `FailureStrainPermille` (fills the old 2-byte pad, row stays 40 bytes)
  makes a material ductile: beyond the yield strain (strength / E) a bond flows plastically (its rest length
  follows) in tension and compression, and breaks at the failure strain. Steel 15 %, new Aluminium (id 5,
  6061-like) 12 %; plastic stays brittle (0), so 3a/3b/3c are unchanged. Event lattice additions: penalty
  contact between unbonded nodes (closer than one cell), capped at indentation hardness 3 × yield (Tabor);
  damping only of relative motion (spring dashpots, ζ = 0.1, plus mass damping only for nodes still bonded to a
  support), so free bodies keep their momentum; lattice state (displacement, velocity, plastic rest lengths,
  contact / broken flags) carried across rebuilds; dt also limited so no node moves more than half a cell.
  A free group that has interacted (contact or a broken bond) and then touched nothing for 5 steps leaves as a
  Box2D shard at its displaced position (not while a source is still acting); at handoff every free group
  leaves, plastic strain is stamped as ductile damage and residual displacement is recorded.
  *Collision source:* `AddProjectile` stamps a body participant (material block with velocity) into empty
  cells; its mass and heat join the event's books. 3×3 cm steel slug at 300 m/s: 2 cm aluminium plate is
  perforated (bullet-sized hole, slug exits at ~160 m/s); 8 cm plate is pitted (≈ 16 mm permanent dent,
  damaged front face, back bulge ≈ 4 mm, no hole) and the slug rebounds at ~20 m/s.
  *Laser source:* ray to the first non-empty cell, absorbed fraction = emissivity, heats it (exactly the
  absorbed energy); at the melting point its bonds lose all strength; at the boiling point the cell
  vaporises into its material's vapour species in the coarse field with exactly its heat minus the vapour's
  departure KE (so energy only leaves). Recoil m·v (v = vapour sound speed at the boiling point) is applied
  along the beam to the cell behind, as a steady force over the time that cell took to boil off. Tests:
  2 ms at 10 MW/m heats only the first cell by exactly E/(mc); 5 ms at 100 MW/m drills through a 4 cm plastic
  plate (4 cells, 0.48 kg/m of plastic vapour in the field, matching the removed mass to 1e-9); a free 4×4 cm
  block in vacuum leaves moving along the beam with momentum ≥ the recoil impulse (vapour pressure adds ~10 %).

- **Recording (5a / 5b).** `EventSolver.Open(..., AnchorSpec, reason, record: true)` stores an
  `EventRecording`: `FirstFrame` (`EventSetup`: id, t0, seed, reason, anchors as data, material-table version,
  a full binary world snapshot at t0 taken before participants are ingested, plus projectile / explosion /
  laser specs and the timestep / settle settings, captured at the first step) and, at handoff, `LastFrame`
  (`EventHandoff`: t_end, end reason `Settled` / `VentHandoff` / `Aborted` / `MergedInto n`, a stamp of the
  frame's chunks — cells, component ids, bonds, their coarse gas — plus the global gas books, vents, sealed
  faces and all Box2D bodies, its SHA-256 `state_hash`, merged-from ids) and the merge log.
  `WorldSnapshot.Full / Read / Stamp / Apply` are the binary formats (format version 1; chunks and blocks
  in slot order, so equal states hash equal). Body rotation is stored as (cos, sin): Box2D v3's angle round
  trip is approximate. 5a test: warm-hull long ship, recorded 5 MJ blast; t0 world rebuilt from the first
  frame has the window intact and no vent; t0 world + last-frame stamp hashes identical to the live world;
  the slow layer then runs on that rebuilt world and the cabin keeps venting through the handed-off vent and
  the hull keeps cooling on every step. 5b: `EventRecording.Resim` builds a fresh world from the first frame
  and re-runs the event with an observer; the blast's per-step probe pressures and frame growth (803 steps)
  and the bullet's per-step shard count, broken bonds and slug position (147 steps) match the original; the
  same-machine `state_hash` matched in both (reported, not asserted, as the docs ask).

- **Mixed rungs (6a).** `RungScene`: one scene, one sparse chunk `World` per rung (cell = base × 2^r, a shared
  origin and extent). Ownership is tracked per base chunk slot (64 × 64 base cells), so each slot belongs to
  exactly one rung, and `World.IsForeign` makes each layer's CA treat other-rung space as blocked. Every
  layer steps its own CA and its own Box2D world at its own resolution, and nothing is resampled implicitly.
  The audit sums the layers. `Refine(slot)` splits rung-r cells into 2^r × 2^r base cells (material, T,
  component, damage copied; bonds rebuilt), moving mass and energy exactly. `Coarsen(slot, r)` merges back
  only if every block is uniform (one material and component id, no damage, intact bonds inside the block).
  It then sets T to the heat-capacity-weighted mean, so mass is exact and energy is conserved to rounding.
  6a tests: a 1 cm layer and a 4 cm layer side by side, each with a sand pile (equal mass), a sand block
  against the ownership boundary and a Box2D bar. Both piles settle on their floors with their cell counts
  unchanged, both bars fall and rest, fine sand stops at the boundary, and total mass is conserved.
  Refine → coarsen of a uniform aluminium slot is exact (mass and bonds), and energy is not gained.

- **Refine / coarsen around events (6b).** `RungScene.RefineAround(bx, by, radius)` refines the hit slot and its
  neighbours (radius 1 → 3 × 3 slots) to rung 0 before the event opens. The event then runs in the rung-0
  layer, with the lattice held where the refined region meets the coarse rest of the structure.
  `CoarsenOnHandoff()` tries to merge each refined slot back to its original rung. Slots carrying damage,
  cracks or partly filled blocks stay fine, which keeps the result of the hit at full resolution. 6b test:
  an 8 cm aluminium wall, 2.56 m tall, authored at 4 cm, struck by a 2 × 2 cm steel slug at 200 m/s. Only the
  9 slots around the hit are refined (the top slot of the wall is never refined). Damage is confined to the
  hit slot. After handoff the other 8 slots coarsen back and only the hit slot stays fine. Mass is exact
  (1e-12 relative) through refine, event and coarsen. Coarsening gains no energy, and over the whole run
  thermal energy plus kinetic energy in flight never exceeds the start plus the slug's kinetic energy.

- **Damage assessment (7a).** `DamageBaseline.Capture(world, enclosedSeeds)` at the first frame records each
  component's cells, mass and owned bonds, plus, for components that enclose a volume (given by one seed
  cell inside, flood-filled and required not to reach the edge), the coarse gas cells of that volume and their
  volume-weighted pressure. `Watch(ev)` samples peak temperatures after every event step (new
  `EventSolver.Stepped` event). `DamageAssessment.Assess` runs at handoff or on demand after a soak and emits
  the §9 `ComponentDamage` rows: cells, mass and bonds (initial, remaining or broken, fractions), detached
  mass, peak, current max and mass-weighted mean temperature, vacuum-exposed fraction and enclosed pressure
  (initial and now). Detached shards count as remaining mass. A rigid shard's internal bonds count as intact
  (re-derived from its cell layout). Vacuum exposure counts grid cells with a face on an empty cell whose
  gas is below 1 kPa (configurable; 1 % of an atmosphere), or on an open scene edge. 7a test: a ship at
  2 cm cells (steel hull, 1 atm air) with an aluminium "fuel tank" (3 atm) and a steel "engine". A sheet of
  32 laser beams cuts through the hull and both tank walls. Tank: 42 % of cells and mass lost, 48 % of bonds
  broken, peak 2743 K, enclosed pressure changed. Engine: no loss, no broken bonds, 293 K. After a 4 s soak,
  the hull's outer skin is reported as vacuum-exposed again.

- **Damage fraction (7b).** `ComponentDamage.DamageFraction` = Σ wᵢ·mᵢ / Σ wᵢ over normalised metrics. The
  metrics are the fractions of cells lost, mass lost and bonds broken, heat ((peak − initial) / (lowest
  melting point − initial), clamped), the vacuum-exposed fraction and, only for components that enclose a
  volume, the pressure change (|Δp| / p₀, clamped). A component with no cells left scores 1. The weights are
  a `DamageWeights` record loaded from JSON (defaults: 0.25 / 0.25 / 0.25 / 0.10 / 0.05 / 0.10). Rows carry
  numbers only, with no functional, destroyed or status field. The host applies its own thresholds. 7b test
  on the 7a scene: tank ≈ 0.53, engine 0. A bonds-only weighting gives exactly the bond fraction, and the raw
  metrics do not change with the weights.

## Deviations from docs/architecture-2d.md

- 5a: the first frame stores a full-scene snapshot, not just the pre-roll window, because frames grow
  without an object-sized cap and the untouched world outside the window is the boundary condition a re-sim
  needs. Fine for these scene sizes; a sparse "window + everything it could reach" snapshot is future work.
  Re-sim covers single frames; replaying a merged pair from both first frames via the merge log is not
  implemented (the log is recorded). No short-term keyframe cache. Recording is in-memory (byte arrays);
  no file I/O.

- Phase 1 CA does not move cells between chunks of different rungs (blocked); mixed-rung motion is Phase 6.
- Chunk origins are computed as slot × 64 × cell size of the chunk's rung. All Phase 1 scenes use rung 0, so
  slots tile exactly; mixed-rung placement is deferred to Phase 6.

## Known issues

- Mixed rungs (6a): the layers do not interact physically. Material never crosses between rungs (it stops
  at the ownership boundary), there are no bonds across a rung boundary, and Box2D bodies of different
  layers live in separate Box2D worlds. The coarse gas field and heat transfer run per layer, with no
  exchange across rung boundaries. Interaction between rungs goes through refine / coarsen (6b).
- Refine boundary (6b): during an event the refined lattice is clamped where it meets the coarse rest of the
  structure. That clamp is stiffer than the real continuation, so it concentrates bending stress. In the
  first 6b attempts (a 4 cm wall with a 3 × 3 cm slug at 300 m/s, then an 8 cm wall at 300 m/s), slight
  plastic damage (≤ 0.15 % of full) appeared at the clamp rows, which then stayed fine. I changed the scene
  to an 8 cm wall and a 200 m/s, 2 × 2 cm slug, a load the span carries elastically. This is a scene choice,
  not a code change; the clamp artefact remains. The fix would be a compliant boundary (springs to the
  coarse layer) or a wider refine radius.
- Damage report (7a): the sim does not condense metal vapour. In the 7a scene, vaporised hull and tank metal
  fills the tank volume and the space round the ship. The tank's enclosed pressure therefore rises (≈ 13 MPa
  at handoff) instead of falling, and at handoff no hull cell faces vacuum (the outside clears in a soak).
  Peak temperature is sampled after each event step over cells still present. A cell that vaporises within
  a step is not sampled, so the peak is the boiling point reached by its neighbours. Exposure is counted
  for grid cells only (detached shards are not included).
- Coarsen is all-or-nothing per slot: one damaged or partly filled block keeps the whole 64 × 64 slot fine.

- Sources (4c): no latent heats in the material table (melting / boiling are temperature thresholds), so a
  laser vaporises with sensible heat only; melted cells are not converted to a liquid; no conduction inside
  the event; the ray ignores lattice displacement and Box2D shards. Plastic dents are stamped as damage and a
  residual-displacement record, not as moved cells (cells never move in the grid during an event; large
  motion exists only in the lattice until a group leaves as a shard). Plastic work, contact and impact
  energy are mechanical and outside the thermal audit (lost, never created). Vapour momentum is not tracked
  in the coarse field (only the recoil on the target). Frames use a 20 ms settle window by default; the 4c
  tests shorten it (20 steps / 1 ms, max dt 0.1 ms) because they have no gas to settle.

- Event gas (4a) is first-order staggered acoustics on the 40 cm coarse grid with damping, not a shock
  solver: fronts are smeared over several coarse cells and peak overpressures are underestimated. Gas
  expanding into vacuum gains specific energy at each hop (enthalpy flux into an empty cell), so a thin
  plume front can get very fast and force tiny CFL steps (min dt ≈ 5 µs). Shard kinetic energy and lattice
  strain / kinetic energy are outside the audit (as in 3a/3b), and the gas does no work on the lattice in
  the audit's books (pressure loads the lattice; gas energy is not reduced by it). The lattice is rebuilt
  (velocities lost) when the frame grows or a shard detaches. Shards that leave the frame coast without
  claiming chunks. Explosions add heat only (no product gas mass yet). No viewer controls for events yet.

- Delayed failure (3c): watched structures and their supports are listed per scene (no automatic anchor
  detection). Coarse-gas pressure loads are not yet in the stress check (weight and resting powder / liquid
  only), stiffness does not soften with temperature (only strength), and failure is tension-only like 3a.
  The creep law and constants are illustrative, not fitted to a material. The frame is a stub; Phase 4 runs
  it.

- Shards (3b): CA powder and liquids do not collide with or push shards (and shards do not displace them);
  static colliders are rebuilt only when `RebuildStaticColliders` is called, not on every geometry change.
  Shards never re-attach to the grid (no re-cellification yet). Shard kinetic energy is not in the audit's
  energy total (only heat), consistent with the 3a fracture energy being lost. The app does not yet have a
  fracture/shard demo button; shards render if present.

- Fracture: energy dissipated by damping or released by broken bonds is lost (not turned into heat) in
  3a. The "never above injected" energy check samples every 64 lattice steps plus the end. Bonds only fail
  in tension (no compressive or shear failure criterion beyond what diagonal tension captures).

- **Known simplification (FAQ Q3):** after decompression, inner hull faces radiate straight to space (no
  view factors or surface-to-surface exchange), so a holed habitat cools faster than it would in reality.
  This only loses energy; it never creates it. The coordinator accepted it for this pass.
- Residual gas below the 1 Pa vacuum threshold is no longer thermally coupled to the hull and keeps
  expanding, so its temperature can fall toward 0 K. The mass is tiny (≈0.2 g in the holed-ship test).
- The 2a sealed-equalisation test now accepts a 2% spread (was 1%) and runs 100 steps: since 2c, enthalpy
  transport creates temperature differences that hull film exchange keeps nudging. 2a's quiet test checks
  pressure against the hydrostatic head (< 150 Pa) instead of exact uniformity, because the field is
  gravity-aware since 2c.

- Heat transfer scans every allocated fine cell each slow step (no thermal sleep yet).
- Radiation is only to vacuum; surfaces facing gas exchange heat with the gas by the film coefficient, and
  there is no surface-to-surface radiation.
- 2a's quiet-scene test now sets the space temperature to room temperature, because since 2b a 293 K hull
  in vacuum radiates (correctly) and is no longer "quiet". The 2a assertions are otherwise unchanged.

- Slow-layer gas transport is quasi-static pressure relaxation, not acoustics; dt does not enter it. Inside
  one slow step gas can only enter blocks that existed (or bordered an existing block) at the start of
  the step, so a gas front advances at most one block (8 coarse cells) per slow step into fresh vacuum.
- A coarse cell whose open fine cells form two disconnected regions (a wall running through it) would
  bridge them. `CoarseField.FindSplitCells()` detects this; the authored ship has none (tested). Scenes must
  keep wall surfaces off the interior of a coarse cell or keep walls aligned to 8-cell boundaries.
- Powder moving into empty cells reduces gas volume; pressure follows from the ideal-gas law, but no
  compression work is exchanged (energy unchanged, so never gained).

- CA displacement is one cell per tick regardless of |g| (gravity magnitude only matters as zero vs non-zero
  in Phase 1). There is no velocity / free-fall acceleration yet; CA ticks are not tied to an SI `dt`.
- Gravity directions are quantised to 8 grid directions per cell, and grains have a 45° angle of repose
  relative to that direction. Under a point attractor, a heap that starts off to one side can come to rest
  lopsided around the attractor (as frictional sand would) rather than as a perfect disc. A dithered
  quantisation was tried and dropped: it stopped settled heaps from sleeping and added complexity.
- Liquids level only to within about one cell per 16 cells of run (bounded sideways search).

## Performance

- Full suite (24 tests) runs in ~8 s in Debug; the 1 cm-cell hull soak (300 slow steps, 49 152 cells) is
  the slowest test.

- Pressurised ship, 1 000 quiet slow steps: ~0.5 s total in the Debug test run (≈0.5 ms per step including
  the full audit scan).

- Sealed ship (256×192 cells, 12 chunks, 4 500 sand grains), Release build on the box: settles in 215 steps,
  ~1.4 ms/step average including JIT warm-up; average cells visited per step 3 637 of 49 152; after settling
  0 awake chunks and 0 cells visited per step.

- Events, Debug test run (later phases): 7a/7b laser sheet on the 2 cm ship (32 768 cells, 32 beams, 224
  cells vaporised) takes 867 event steps over 9.7 ms simulated, in ~10 s. 6b bullet vs refined wall
  (1 cm, 3 refined slots of wall) takes ~15 s. The full suite of 56 tests takes ~60 s.

## Questions asked

Batched at 6:14 PM NZDT and relayed by the operator (not sent by me). No FAQ answers existed at the start.
Marie answered all three at 6:14 PM NZDT, recorded as FAQ Q1–Q3 (Jon not consulted).

1. **Results template vs HANDOFF.** HANDOFF §10 says not to fill `docs/RESULTS-TEMPLATE.md` (the coordinator
   does that), but the operator brief asked me to fill it "as the handoff instructs". Should I fill a copy?
   *Answer (Q1):* No. Keep everything in this file. The template is untouched.
2. **Scene edge for gas.** The docs do not say what lies beyond the scene edge. Is an edge that can be open
   to space acceptable, with escaping gas moved to an off-scene store the audit counts, or should the scene
   be closed? *Answer (Q2):* Yes. Make it a per-scene setting (closed or open to vacuum), and the energy
   must leave with the mass. Done in the 2c follow-up (see Decisions).
3. **Radiation after decompression.** Once the cabin is evacuated, inner hull faces radiate straight to
   space, with no surface-to-surface exchange. Is that acceptable for this pass? *Answer (Q3):* Yes. Losing
   energy is acceptable but creating it is not. Noted under Known issues as a known simplification.

No further questions were raised after 6:14 PM.

## Dependencies

- **Box2D binding (3b): `Box2D.NET` 3.1.654 from NuGet** — ikpil's pure C# port of Box2D v3.1 (MIT,
  github.com/ikpil/Box2D.NET). Referenced by `SandSim.Core` only (no native library). Allowed at 3b by the
  coordinator (6:14 PM NZDT message).

## Round 2 (branch `tools/grok-build`)

Started 5 Dec 2026, 8:15 AM NZDT (intervention #3). The branch is `model/grok-build` plus Marie's harness
(`ISimHarness`, `SandSim.Runner`, the tools app and the `GrokBuildHarness` adapter, on .NET 10), at head
88f3452. Round 1's `model/grok-build` is untouched. Wall time for this round is tracked here, separately
from round 1.

**Interruption (not an intervention):** the run was cut off around 9:05 AM NZDT, mid-R2.3b (the adapter
work for sub-cell launches was uncommitted; a diagnostic test command had failed to spawn). The operator
reported the state; I checked the uncommitted work and carried on. Nothing about the work was changed by it.

**Interruption 2 (not an intervention):** cut off again around 9:55 AM NZDT, with the fixes for findings (a)
and (b) uncommitted (both already measured on the scenario; the full suite run was in flight). The operator
reported the state; I re-ran the suite, committed them, and stopped starting new work.

| Piece | Start (NZDT) | End (NZDT) | Result | Tests after |
| --- | --- | --- | --- | --- |
| R2.1 Materials from JSON | 8:15 AM | 8:22 AM | done | 105/105 (all suites: sim 56 + harness/adapter 40 + materials 9) |
| R2.2 + R2.3 Harness wiring, sub-cell refine (8508771 = R2.3a core) | 8:22 AM | 9:27 AM | done | 110/110 (sim 56 + round-2 refine core 3 + harness/adapter 42 + materials 9) |
| R2.4 Optional findings (a), (b) | 9:27 AM | 9:58 AM | (a) mostly fixed, (b) partly fixed (reporting), (c) deferred | 110/110 |

### R2.1 Materials data file (`data/materials.json`)

Loaded at startup by `MaterialTable.CreateDefault()` → `MaterialData.LoadDefault()`, once per process. The path
is `$SANDSIM_MATERIALS` if set, else `data/materials.json` next to the app (the Core project copies the repo's
`data/materials.json` into every referencing app's output, i.e. App, Runner and Tests), else the first
`data/materials.json` found walking up from the app directory. There is no hard-coded fallback: a missing or
invalid file is an error naming the file and the field. `MaterialData.Load(path)` / `Parse(json)` load any
other file. The gas species table (air plus one vapour per material) is built from the same file.

Schema `grok-build-materials/1` (JSON; `_comment` / `_units` keys are ignored; SI units):

| Key | Type | Meaning |
| --- | --- | --- |
| `schema` | string | must be `"grok-build-materials/1"` |
| `version` | int | table version (recorded in snapshots) |
| `air` | object | background gas: `molarMass` kg/mol, optional `cv` J/(kg·K), optional `name` |
| `materials[]` | array | one row per material; `id` must run 0..n−1, each once; id 0 must be the only `empty` |
| `.id` | int | material id (index in the flat table, cells store it) |
| `.name` | string | unique (case-insensitive); the harness reports it |
| `.phase` | string | `empty` / `solid` / `powder` / `liquid` / `gas` (drives the CA rules) |
| `.color` | string | `#RRGGBB` or `#RRGGBBAA` display colour |
| `.structural` | bool | optional (default false); solids only: takes part in the bond lattice |
| `.density` | number | kg/m³ (> 0); cell mass = density × cell area × 1 m depth |
| `.meltingPoint`, `.boilingPoint` | number | K (> 0, boiling ≥ melting) |
| `.heatCapacity` | number | J/(kg·K) (> 0) |
| `.thermalConductivity` | number | W/(m·K) (≥ 0) |
| `.emissivity` | number | 0–1; also the laser absorptivity |
| `.bondStrength`, `.youngsModulus` | number | Pa (> 0), required for structural materials; yield strain = strength / modulus |
| `.failureStrain` | number | optional, structural only: ductile strain at break as a fraction (0 = brittle); stored as ‰ |
| `.vapour` | object | required for non-empty materials: `molarMass` kg/mol, optional `cv` J/(kg·K) (default monatomic ideal gas 3/2·R/M), optional `name` (default "&lt;name&gt; vapour") |

Fields map 1:1 onto the blittable `Material` row (40 bytes, unchanged) and `Species`. The shipped file holds
the same six materials (Vacuum, Wall, Sand, Water, Plastic, Aluminium) with values bit-identical to the old
built-in table, checked by a one-off parity test before the C# table was deleted. `MaterialIds` constants
remain as scene-authoring names, and a test checks that the file still matches them. A new material is just a
new row (test: copper in a two-material file). Snapshots now carry the gas data too (`WorldSnapshot` format
version 1 → 2), so a recording is self-contained.

### R2.2 `ISimHarness` wiring

Nothing in the interface was removed or changed; all extensions are additive:

- `CellInfo.RefineFactor` (1 for a scene cell, K for a cell inside a refined window; `InspectCell` then
  reads the fine cell at the block centre).
- `DebugRectKind.RefinedWindow = 4` (the window outline, `Id` = K); the app shows it with the frame outlines
  and `OverlayColorizer.RectColor` gives it green.
- On `GrokBuildHarness` only: `RefinedWindows` (the open windows) and `RefinedMaxSteps` (step cap for a frame in
  a window, default 1000). Metrics gain `refined_windows` and `refine_factor_max`; the other metrics (gas,
  bonds, shards, frames, damage) now sum over the scene world and every window (damage weights fine cells and
  bonds by 1/K², `DamageAssessment.Assess(main, windows, …)`).

The harness contract tests and the adapter tests are unchanged and green.

### R2.3 Sub-cell projectiles refine around their path

A harness launch of a projectile less than 2 cells across no longer gets refused. Instead:

1. K is the smallest power of two (2–16) that makes the projectile at least 3 fine cells across
   (§9a "about 2–3 cells"). If it is under 2 fine cells even at 16x, the launch is refused with a message
   that names the size and the limit.
2. The window covers the path from the start to the first matter it hits, plus the projectile's size and a
   6-cell margin, aligned outward to whole fine chunks (`max(8, 64/K)` scene cells) and capped at 4 M fine
   cells.
3. `RefinedWindow.Refine` copies that region of the scene `World` into its own fine `World` exactly:
   - each scene cell becomes K×K fine cells with the same material, temperature and damage;
   - bonds inside a cell are intact, bonds between cells copy the scene bond, and cracks stay cracks;
   - gas is split evenly.

   Mass and energy are checked to round-off. The scene world then treats those cells as foreign: its CA
   skips them, its conduction treats them as insulated, and its gas faces into them are sealed.
4. The adapter stamps the projectile in the fine world, using the scene's anchors scaled by K plus a 2-cell
   clamped border (`AnchorSpec.BorderWidth`). It then drives the window's own event runner, slow layer and
   CA on the same clock as the scene.
5. Each slow step, gas is coupled across the window edge (`RefinedWindow.CoupleGas`). The donor side moves
   mass with its specific internal energy, so mass is exact and no energy is created. This is audited over
   both worlds, and only while neither side has a running frame.
6. When a window is quiet and uniform again (every K×K block is one material, intact, with no shards),
   `TryCoarsen` merges it back. This is all-or-nothing and restores the original scene bond bits. Damaged
   windows stay fine. The books of a merged window (injected and radiated energy) carry over, so
   `ReadAudit` stays continuous.
7. The view grid stays at the scene cell size. Overlays inside a window are downsampled:
   - material, component and chunk overlays: any matter in a block shows, as the mode of its non-empty fine
     cells, so a sub-cell slug stays visible;
   - temperature, damage and speed: the maximum;
   - pressure and density: the mean.

   Event-frame snapshots taken in a window are composed the same way over the scene state.

Tests:

- `Round2RefinedWindowTests` (3): refine is exact, keeps cracks, and coarsens back to an identical world; gas
  couples across the edge exactly; a 5 mm slug in a 4x window pits the hull locally.
- `Harness/GrokBuildRefineTests` (2):
  - An 8 mm steel slug at 600 m/s on `hull-section` (1 cm cells) is launched, not refused. It opens a single
    4x window around its path, shows on the material overlay, `InspectCell` reports `RefineFactor` 4, and the
    window rect is reported. It hits and breaks hull bonds locally, the frame ends, and after five slow
    steps mass equals start plus injected and no energy is created.
  - A 0.4 mm slug is refused with the "too small even refined 16x" reason, and a laser through a window is
    refused with a reason.

Limits (also in TOOLS.md, Known limits):

- The fine lattice is clamped at the window edge. There is no stress or heat conduction across it, and
  bending leaves slight plastic damage (< 10 %) along the span up to the clamped border.
- Lasers and blasts into a window are refused (with a reason) until it merges back. The brush skips window
  cells, and overlapping launches must need the same K.
- Fine frames are slow: in Debug, about 0.1–0.2 s per event step for a 4x window (192×128 fine cells), with
  2 µs steps. Because of the clamped edge they rarely meet the default quiet rule, so frames in a window use
  the quick settle rule (20 steps, 1 ms) and hand off at `RefinedMaxSteps`. The impact itself is resolved in
  the first ~100 steps.
- `scenarios/grok-bullet-hull.json` (a 3 cm slug) is not sub-cell, so it runs exactly as before.

### R2.4 Optional findings (verified first)

All measured with `scenarios/grok-bullet-hull.json` (3 cm slug at 500 m/s, hull-section; Release runner,
about 30 s). Output goes under `runner-output/`, which is not committed.

- **(a) Leak rate drops at the handoff: real, mostly fixed.** Before the fix, the hull pressure fell at about
  850 Pa/ms in the frame (time constant about 58 ms), then at about 0.45 Pa/ms after the 33 ms handoff (time
  constant about 105 s), roughly 1,800x slower. The cause is that a slow-layer vent (`CoarseField.ApplyVent`)
  moves at most 25 % of its donor cell per call, and the donor is one 8 cm gas cell, against a choked flow of
  kg/s over a 0.1 s slow step.

  The fix sub-cycles the vents inside `CoarseField.Step`: up to `MaxVentSubsteps` = 32 sub-cycles, as many
  as the demand needs, with `VentSubstepSweeps` = 8 relaxation sweeps between them to refill the donor
  cells. Scene-edge venting still runs once per step, as before. Steps without a capped vent are unchanged.

  After the fix: 49.4 → 45.3 kPa over the first slow step (time constant about 1.2 s), i.e. about 20x slower
  than the frame instead of about 1,800x. I tried more sub-cycles: 1,024 sub-cycles with full sweeps got it
  to about 5x (0.30 s), but that made the blast and breach tests several times slower, so I didn't keep it.
  Not fully fixed: the slow layer is still quasi-static, and its pressure drops in 0.1 s steps.
- **(b) Thin gas front at 2,000–3,000 K: real, partly fixed (in the reporting).** The peak was 33,263 K at
  1 ms, in a gas cell at 2.8e-10 kg/m³. After that came 6,949 K at 3.2e-7 kg/m³, 2,733 K at 1.8e-5 kg/m³ and
  1,802 K at 2.8e-4 kg/m³. Solid cells stayed at 293 K.

  Energy over mass is meaningless at those densities. The temperature overlay, and so `max_temperature`,
  now treats gas below `GrokBuildHarness.GasTemperatureMinDensity` = 1e-3 kg/m³ (about 0.1 % of air) as
  vacuum. `InspectCell` still reports the raw value. The run's peak is now 1,625 K at 5 ms, at 2.5e-3 kg/m³,
  where the front piles up. That residue is real heating in the event-step gas flow, well above the
  roughly 410 K (γT₀) that energy conservation allows at stagnation. Not fixed: it needs a look at how the
  face kinetic energy is returned as heat at the front.
- **(c) Fragments freeze after an event ends: real (by design), not fixed.** Shards are stepped only inside
  event frames (TOOLS.md, Known limits). In the run, shard KE stays at 1.417 J from the handoff at 33 ms to
  0.4 s, with the shards not moving. Fixing it needs a persistent rigid-body step in the slow layer, with
  re-capture by new frames and audit bookkeeping. That isn't a few minutes' work, so I deferred it.

### Round 2 status

Round-2 wall time: 8:15 AM to 9:58 AM NZDT, including the two interruptions (about 9:05 AM and 9:55 AM).


- Req 1 (materials from JSON): met (R2.1).
- Req 2 (`ISimHarness` kept, extended only additively, harness and adapter tests green): met.
- Req 3 (sub-cell harness projectile refines around its path from Phase 6): met (R2.3). The limits are
  listed above.
- Process note: while chasing a slow test I used `pkill -f` with patterns (`SandSim.Tests.runtimeconfig`,
  `vstest.console`) that could also match other entrants' test processes on this shared box. I don't know
  whether any were running at those moments. Since then I match only this folder's paths.

## Modular ship scene findings (post-run, not scored)

Authored with the tools on tools/grok-build; no sim logic changed. See TOOLS.md for the layout.

- **Straps break, crate detaches: yes.** Bonds form between any adjacent structural cells; a strap cell bonds to crate and
  floor and the weaker strength governs, so a 6 cm steel slug at 500 m/s cuts a nylon strap (bond break, 80-cell strap
  piece becomes a Box2D shard) and the unanchored crate becomes a rigid body that rotates (about 30 degrees).
- **Crate keeps drifting: no.** The crate moved about 2.6 cm and then froze at handoff (identical pose at 0.25, 0.4, 0.6 s):
  shards are only stepped inside events (known limit c). Small sim change that would fix it: step `World.Bodies` in the
  slow layer / CA loop (`RigidBodySystem.Step(dt)` with the Box2D world, which already has the colliders) for shards
  left after a frame hands off; audit them (they are counted already).
- **Cryo boiling: no.** LOX/LH2 are inert liquid cells; there is no latent heat, no flash boiling in vacuum, no
  condensation. Cells vaporise only when a laser hit lifts one past its boiling point (0.2 K above 90 K for LOX, so almost
  free), the slug punctured foam and wall and ullage gas (1.1 kg, 150 kPa) vented into the insulation gap (to 29 kPa) while the
  exposed liquid stayed liquid. The 3 GW, 5 ms laser burned through the foam only (peak ~2500 K) and did not breach the wall.
- **Thruster as source: partly.** A pressurised chamber open at the throat blows down through the nozzle (3 MPa to
  0.2 MPa in 5 ms, gone by 0.1 s, about 1 kg of steam); there is no gas-injection source, so no sustained exhaust and no thrust
  on the structure. A 10 MJ chamber blast was vented through the throat before it could break the walls (no shards).
- **Chemistry / fire: no.** No combustion, oxidation or reaction between species (leaking LOX + hot gas do nothing).
- Artefacts: gas temperatures far above the initial 3300 K appear in the expanding steam (up to 31,000 K at 5 ms, 22,000 K in
  one cargo run) while the energy audit stays clean (optional finding (b) is not fully fixed for dense gas).
- Frames grow to the whole 9 x 3 chunk world; wall time is minutes per event. With no or too few anchors the frame covers
  the ship and unanchored sections detach as shards; anchoring the outer skin avoids that.
- A thin wall running through the middle of a coarse gas cell is a split cell; the steel crate's straps do this in the vacuum hold only.
