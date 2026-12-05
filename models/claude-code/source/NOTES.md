# SandSim — NOTES (model/claude-code)

Model: Claude Opus 5.5 (`claude-opus-5-5`) via Claude Code. Token / cost figures were
not shown to me during the run; the coordinator has them.

## Sub-phase results

| Sub-phase | Result | Tests |
| --- | --- | --- |
| 1a Scene and data model | **PASS** | `src/SandSim.Tests/Sim/Phase1aSceneTests.cs` |
| 1b CA motion under downward gravity | **PASS** | `src/SandSim.Tests/Sim/Phase1bCaTests.cs` |
| 1c Gravity as a vector | **PASS** | `src/SandSim.Tests/Sim/Phase1cGravityTests.cs` |
| 2a Coarse field and audit | **PASS** | `src/SandSim.Tests/Sim/Phase2aGasFieldTests.cs` |
| 2b Conduction and radiation | **PASS** | `src/SandSim.Tests/Sim/Phase2bThermalTests.cs` |
| 2c Expansion, convection and vents | **PASS** | `src/SandSim.Tests/Sim/Phase2cFlowTests.cs` |
| 3a Bond lattice and fracture | **PASS** | `src/SandSim.Tests/Sim/Phase3aFractureTests.cs` |
| 3b Rigid shards (Box2D) | **PASS** | `src/SandSim.Tests/Sim/Phase3bRigidShardTests.cs` |
| 3c Delayed failure in the slow layer | **PASS** | `src/SandSim.Tests/Sim/Phase3cDelayedFailureTests.cs` |
| 4a Local frames | **PASS** | `src/SandSim.Tests/Sim/Phase4aFrameTests.cs` |
| 4b Several frames | **PASS** | `src/SandSim.Tests/Sim/Phase4bMergeTests.cs` |
| 4c Projectile and laser sources | **PASS** | `src/SandSim.Tests/Sim/Phase4cSourceTests.cs` |
| 5a First and last frames | **PASS** | `src/SandSim.Tests/Sim/Phase5aFrameStoreTests.cs` |
| 5b Replay by re-sim | **PASS** | `src/SandSim.Tests/Sim/Phase5bReplayTests.cs` |
| 6a Coexisting rungs | **PASS** | `src/SandSim.Tests/Sim/Phase6aRungTests.cs` |
| 6b Refine and coarsen | **PASS** | `src/SandSim.Tests/Sim/Phase6bRefineTests.cs` |
| 7a Per-component metrics | **PASS** | `src/SandSim.Tests/Sim/Phase7aDamageReportTests.cs` |
| 7b Damage fraction | **PASS** | `src/SandSim.Tests/Sim/Phase7bDamageFractionTests.cs` |

## Build / run

```bash
export PATH=$HOME/.dotnet:$PATH DOTNET_ROOT=$HOME/.dotnet
dotnet build SandSim.sln -m:2
dotnet test SandSim.sln -m:2
```

## Code layout

- `data/materials.json` — material table (data, loaded at startup).
- `data/scenes/*.json` — authored scenes (and their variants).
- `src/SandSim.Core/Sim/` — the sim. No UI references.
  - `Materials.cs` — `Material` (blittable row), `MaterialTable` (JSON loader), `DataPaths`.
  - `World.cs` — `Cell`, `Chunk`, `World` (flat chunked cell arrays + component layer, audit totals).
  - `Gravity.cs` — `GravityField` (none / uniform / point) with acceleration and matching potential.
  - `SceneLoader.cs` — scene JSON schema and rasteriser (`SceneLibrary`).
  - `CaSolver.cs` — powder / liquid cellular automaton (dirty rects, sleep, vector gravity).
  - `GasField.cs` — the slow layer's coarse gas field (nodes, faces, transport).
  - `ThermalSolver.cs` — conduction, cell↔gas exchange, radiation (slow layer).
  - `FractureSolver.cs` — bond lattice as a dynamic mass–spring lattice (our fracture solver).
  - `RigidBodies.cs` — detached shards as Box2D bodies (shadow cells, statics, energy guard).
  - `SlowStructure.cs` — slow-layer static load, creep and heat weakening; `EventFrame` (stub).
  - `EventSolver.cs` — event frames (chunk sets), explosion source, growth, wall loading, settle and handoff.
  - `ConservationAudit.cs` — per-step mass / energy audit that fails the run.
  - `Simulation.cs` — orchestrates solvers on one sim-time axis (CA + fixed-dt slow layer).
  - `SandSimHarness.cs` — the `ISimHarness` adapter (registered as `sandsim`, the default).

## Decisions

- **Chunks.** The scene is a grid of 64×64-base-cell chunks. Every chunk covers the same
  footprint; a chunk at rung r stores (64/r)² cells of size r·base. Cells of all chunks live
  in one flat `Cell[]` (4096 slots per chunk, row stride 64) and the `component_id` layer is
  a parallel `int[]` with the same indexing (§2.2, §2.1). Chunk headers (`Chunk`) are
  blittable and hold the rung, awake flag and dirty rects. All chunks inside the scene bounds
  are allocated (the scene is bounded; "sparse" is realised by sleeping, not by holes).
- **Cell.** `Cell` is a blittable struct: temperature (K, double), velocity (m/s, world
  frame), sub-cell offset, body id, damage, material id (ushort), flags, a solver stamp.
- **Coordinates.** Grid cells (0,0) top-left, y down (same as the harness view grid).
  World metres +y up, origin bottom-left. Scene files use world metres.
- **Mass per cell** = density × (rung·base)² × slab depth (scene `slabDepthM`, default 1 m).
- **Energy in the audit** = Σ m·c·T (sensible heat from 0 K) + ½mv² + m·φ(gravity potential),
  plus the off-scene store. Gravitational potential is counted so falling sand cannot look
  like energy creation, and so the audit is honest about it.

### CA (1b)

- Each powder / liquid cell carries a velocity and a sub-cell offset (centre of mass inside
  the cell). Per sub-step: v += a·dt, offset += v·dt/dx; when the offset leaves the cell the
  cell moves one cell (into vacuum, or by swapping with a lighter liquid). Blocked velocity
  components are dropped (inelastic). A cell resting against something in the gravity
  direction slides to a free diagonal (powder → 45° angle of repose) or sideways (liquid).
  Movement is never "one pixel per tick": speed comes from velocity × dt, and sub-steps are
  CFL-limited (≤ 0.5 cell per sub-step, ≤ 10 ms).
- **No corner cutting:** a diagonal move needs one of the two side cells free, so a 1-cell
  staircase wall holds sand (tested).
- **Energy never created by motion:** every cell update compares ½mv² + m·φ before and after;
  a loss is added to the cell as heat (so the total is conserved, and a settled pile is very
  slightly warmer), a gain is removed by slowing the cell or refusing the move.
- **Scan order:** awake chunks lowest potential first; within a chunk, rows (or columns)
  from the downhill side, x direction alternating randomly. A per-sub-step stamp stops a
  moved cell being updated twice. RNG is a seeded xorshift (deterministic on one machine).
- **Dirty rects / sleep:** each chunk keeps a dirty rect for this sub-step and accumulates
  one for the next; only changed cells mark their 3×3 neighbourhood. A settled pile sleeps
  (0 awake chunks, tested).
- Component ids travel with moving cells (the CA swaps the parallel layer too) so labelled
  cargo stays labelled.
- **Chain update:** if a movable cell that has not been updated this sub-step is in the way,
  it is updated first (depth ≤ 128), so a falling column or a drifting block moves as a
  train whatever the scan order. A blocked cell keeps at most the speed of a same-direction
  mover ahead of it (inelastic).
- **Slides keep the offset:** a slide moves the grain one whole cell and keeps its sub-cell
  offset, so the step is a clean cell-to-cell drop in potential.
- **Curved fields:** powder may also step 90° off the quantised gravity direction, but only
  if that lowers its potential by ≥ 0.2·|a|·dx (a friction threshold). Under uniform gravity
  that never happens, so piles stand at 45°; under a point field it lets corners roll in.
- Cells in chunks at a rung other than 1 are not moved by the CA yet, and moves into such
  chunks are blocked (mixed rungs are Phase 6).

### Gravity (1c)

- `GravityField` (blittable): `None`, `Uniform(ax, ay)` (`Down(g)` = (0, −g)), and
  `Point(px, py, strength, referenceRadius, softening)` — a softened inverse-square
  (Plummer) attractor with `strength` m/s² at `referenceRadius`. Each mode has a potential
  with a = −∇φ (tested numerically), which the audit uses.
- Sampled per cell at the cell's centre of mass. The CA quantises the local direction to the
  nearest of 8 neighbours only for "what is down" (resting / sliding); motion itself uses the
  continuous vector.
- Changing gravity at run time (`Simulation.SetGravity`) books the change in potential
  energy as injected energy.
- Zero-G: sand at rest stays exactly where it is (floats); pushed sand drifts as a block
  and stops inelastically at the wall (tested). Point field: the sand gathers into a mound
  around the point (mean distance 1.78 → 0.96 m in the test scene). Because the pile has a
  45° repose angle it is an octagonal mound that may sit somewhat off-centre, not a perfect
  disc.

### Slow layer: coarse gas field (2a)

- **Nodes, not a coarse grid.** The scene is cut into blocks of `gasBlockSize`² base cells
  (default 8×8 = 0.4 m at 5 cm). Inside each block every 4-connected region of empty fine
  cells is one coarse node. So a coarse node never straddles a wall, and gas cannot leak
  through a hull of any thickness, including a 1-cell one (tested). Each node stores the
  mass of each gas species and an internal energy U. The gas is ideal:
  T = U / Σ m·cv and p = Σ m·R_s · T / V.
- **Species**: the `gases` list in materials.json (air), then one vapour species per material
  (`<name>-vapour`, for vaporisation later).
- **Sparse**: a node with no gas is vacuum (p < 1 Pa is treated as vacuum). No air fills
  empty space unless a scene puts it there (`gas` fills in the scene JSON).
- **Transport**: across each face, gas flows from high to low *effective* pressure,
  p_a − p_b − ρ̄(φ_b − φ_a). The hydrostatic correction means gravity stratifies the gas, and
  density differences drive circulation. Rate = A·Δp/c (acoustic impedance). A limiter never
  goes past half the equalising mass. Moved mass carries its share of U, and the change in
  its gravitational potential is paid from (or added to) U, so U + Σ m·φ is conserved exactly.
  Free expansion keeps T (Joule expansion).
- **Timestep**: the slow layer runs at a fixed `SlowDt` (default 0.1 s; tested at 0.1, 0.5
  and 1 s). Gas transport is sub-cycled at an acoustic CFL step (0.25·block/c, ≈0.3 ms),
  and stops early once every face is within 0.01 Pa of balance, so a quiet field costs
  ~1 sub-step per slow step. `Simulation.Step(dt)` accumulates time and runs as many slow
  steps as are due (burst catch-up), so the slow layer lags sim time by < SlowDt.
- **Topology changes** (CA moves, paint) bump `World.LayoutVersion`; the field rebuilds its
  nodes and remaps the gas by overlapping fine cells. Mass and energy are conserved, and
  potential-energy differences go through U. Gas whose whole region fills with solid goes
  to a neighbouring node, or failing that to an audited "trapped" store.
- **Open edge** (FAQ Q2): nodes on the scene border have faces to off-scene vacuum. Gas that
  leaves goes into `World.OffSceneMassKg / OffSceneEnergyJ` (internal + potential energy),
  which the audit counts.

### Heat (2b)

- **Conduction** between 4-neighbour non-empty fine cells (solids, powder, liquid):
  G = k_harmonic · depth per face. Explicit, sub-cycled under 0.8·dx²/(4α_max) of the
  materials present (steel ≈ 43 ms, copper ≈ 4 ms). Each face's heat is taken from one
  cell and given to the other, so conduction is exactly conservative. Empty cells never
  conduct.
- **Cell ↔ gas**: h·A·ΔT per face onto a gas node (h = 10 W/m²K, a constant natural-convection
  value), limited so it can't overshoot the two temperatures.
- **Radiation**: εσT⁴ per face onto vacuum: an empty cell whose node has no gas
  (p < 1 Pa), or an open scene edge. Integrated exactly within a sub-step,
  T ← (T⁻³ + 3kΔt)^(−1/3), so it can't undershoot. Space is at 0 K, so radiation only
  removes energy, and the loss is booked in `EnergyLostJ`. No surface-to-surface exchange (FAQ Q3).
- **Sleep**: a chunk is visited only if it changed temperature last step (> 1e-6 K), the CA
  touched it, or it neighbours such a chunk.
- Tested against analytic answers: a 1-cell plate in vacuum follows the Stefan–Boltzmann
  T(t) to 1%. An insulated copper rod follows the Fourier series for a step (±5%; measured
  well inside). Radiated energy equals the drop in total energy.

### Expansion, convection, vents (2c)

- **Flux law**: orifice flow, A·min(√(2ρ|Δp|), ρc): Bernoulli at small Δp, choked at large
  Δp. Edges and vents use the same law.
- **Small regions merged**: open regions smaller than 16 cells (a hole through a wall, a
  pocket in a pile) are merged into the face-connected neighbour region they share the most
  faces with. A merged node is still one connected open region, so it never crosses a wall.
- **Convective exchange** (a convective-adjustment parameterisation): the gas has no
  momentum, so the pressure flux alone can't produce buoyant overturning; the never-overshoot
  limiter throttles circulation driven by ~1 Pa. Across each face whose lower node (along the
  local gravity vector) has a higher R·T (lighter at equal pressure) than the node above,
  equal masses are swapped at ρ·A·v·0.5 with v = √(g·L·Δθ/θ). Equal-mass swaps conserve every
  node's mass, U and Σm·φ exactly. With gravity off it does nothing, so a heater in zero-G
  just warms the gas next to it, while on a planet it drives a plume to the ceiling (tested:
  top-of-box gas +8.3 K on a planet vs −0.002 K in zero-G after 60 s).
- **Steady vents** (`VentSource`, scene `vents`): a leak smaller than a cell, given as area +
  discharge coefficient at a point, venting to the off-scene vacuum or into another
  compartment. A vent drains its whole compartment (the nodes connected to it) in proportion
  to their mass, at the orifice rate of the vent node, using the exact exponential decay per
  slow step. So any dt is stable, and the slow layer doesn't have to resolve the flow inside
  the compartment. A 10 cm² choked leak matches p₀·e^(−t/τ), τ = V/(Cd·A·c), to < 0.1% (tested).
- **Holed habitat**: blows down to < 0.02% of 1 atm in 120 s with all the gas in the
  off-scene store. Then the hull cools monotonically by radiation, now also from its inner
  faces (FAQ Q3), radiating 2× what the sealed habitat does (tested).
- **Burst catch-up**: one `Step(5 s)` runs 50 slow steps (tested equal to 50 × 0.1 s).

### Bonds and fracture (3a)

- **Lattice**: `World.Bonds` (byte per cell, same indexing as cells). Each cell owns its
  bonds to the right, down, down-right and down-left neighbours, so a structural cell has
  up to 8 bonds. At scene build, neighbouring structural cells of the **same scene object**
  are bonded (a tank welded into a hull is bonded; two objects that merely touch are not).
  Breaking a bond adds 1/8 damage to each cell (Damage overlay). Painted cells are not
  bonded. `CellFlags.Anchored` (scene shape `anchored: true`) holds a cell fixed.
- **Fracture solver** (`FractureSolver`, no Box2D): the structural cells of a region become
  a dynamic mass–spring lattice. Node mass = cell mass. Axial springs k = E·depth, diagonal
  springs E·depth/2. A dashpot of 5% critical damping sits on each bond. The step is
  explicit, at 0.3·dx/√(E/ρ). A bond breaks when its strain exceeds σ_bond/E in tension (4×
  that in compression). Two-material bonds use the series modulus and the weaker strength.
  New material field `youngsModulusPa`.
- **Energy**: an impulse's kinetic energy is returned to the caller, which books it as
  injected. All mechanical energy — dashpot dissipation, energy stored in a bond when it
  snaps, and whatever is still ringing at the end — becomes heat in the lattice cells, and
  the total deposited equals the injected energy exactly (tested, and the audit passes).
  Lattice displacements are dropped at the end (cells keep their grid positions; detached
  pieces move as rigid bodies from 3b). The dynamic lattice ignores gravity for its
  millisecond-scale solve.
- **Test (scene `plates`, 1 cm cells, 2.2 m plates anchored 10 cm at each end)**: the same
  300 N·s impulse, straight down at mid-span over a 6 cm radius. The 2 cm plastic plate:
  42 bonds break and it splits into 6 pieces, with the supports no longer joined. The 8 cm
  steel plate: peak strain 0.39 of failure, 0 bonds broken. At 40 N·s the plastic plate
  holds (its snap threshold is ~160 N·s).

### Rigid shards (3b)

- **Dependency: Box2D.NET 3.1.654** (NuGet `Box2D.NET`, by ikpil,
  https://github.com/ikpil/Box2D.NET, MIT). It is a pure C# port of Box2D v3.1, so there
  is no native library to ship. It is maintained (v3.1 line, 2025 releases). It is
  referenced only by `SandSim.Core` and is also recorded in `THIRD_PARTY.md`.
- **Detaching** (`Simulation.DetachShards(region)`, called after a fracture solve): the
  structural cells are split into bond-connected groups. Every group with no anchored cell
  leaves the grid. If an object has no anchors at all, its largest group stays as authored
  free-standing structure. A group under 4 cells (`MinShardCells`) becomes **debris**:
  `CellFlags.Debris`, same material, moved by the CA as powder (§2.5 item 3).
- **Body** (`RigidBody`): owns its cells in a local grid (material, temperature, component
  id, damage, internal bonds). These cells are authoritative for mass and heat.
  - The Box2D collision shape is an exact greedy rectangle decomposition of the cells, with
    shape density ρ·slab depth, so the Box2D mass equals the cell mass.
  - A marching-squares outline (`Outline`, local metres about the centre of mass) is kept
    for display.
  - The body origin is the centre of mass.
  - The shard starts at rest: the fracture solver already turned all the impulse's energy
    into heat.
- **Shadow cells**: each step the body is stamped back into the grid (inverse-transform
  sampling of the grid cells under the body), as the body's material with `BodyId`.
  - The CA, the gas field and the fracture solver see shadows as solid.
  - Powder or liquid under a new stamp is pushed to the nearest empty cell. Any lift is
    paid from body kinetic energy, then heat.
  - The audit skips shadows and counts each body from its own cells:
    Σ m·c·T + Σ m·φ(cell) + ½mv² + ½Iω².
  - The slow layer may heat or cool shadows (conduction, gas exchange, radiation).
    `SyncShadowHeat` folds the summed change back into the body cells. This is exact
    because every shadow has the full capacity of its body cell.
- **Statics**: all non-body solid cells, merged into rectangles, form one static Box2D body.
  It is rebuilt when `World.SolidVersion` changes. Powder and liquid are not colliders.
- **Energy guard**: Box2D steps are at most 1/120 s (4 sub-steps). Restitution is off.
  - After each step the total body mechanical energy (KE + per-cell potential) is
    compared with the value before the step. Any gain is removed from the velocities, and
    any loss becomes heat in the body cells.
  - Uniform gravity is passed to Box2D. Point gravity is applied as a force at the centre
    of mass.
- **Test (`plates-planet`: the 3a plates under 9.81 m/s² plus a 20×20 sand block on the
  steel plate)**:
  - The 3a impulse snaps the plastic plate. Two 6-cell middle pieces become Box2D bodies,
    and two single cells become debris.
  - The shard falls 0.52 m at a peak of 3.1 m/s (free-fall bound 3.2 m/s). It comes to
    rest on the steel plate (centre at 0.390 m = plate top + half thickness), keeping its
    cells, local shape and internal bonds.
  - Meanwhile the sand stays CA (never a body), slumps and keeps every cell.
  - The audit stays clean (max balance 3.7e-6 J on 2.4e8 J).
  - A second test checks that detaching conserves mass and energy and that a 2-cell sliver
    becomes falling debris.

### Delayed failure in the slow layer (3c)

- **Static load** (`SlowStructure`, run in every slow step after heat): each bond-connected
  structure with an anchored cell is solved for small-displacement equilibrium of its bond
  lattice under gravity on every cell.
  - It uses the same springs as the 3a fracture lattice (`FractureSolver.SolveStaticRatios`):
    Jacobi-preconditioned CG, anchored cells fixed, capped at 4 000 iterations.
  - It re-solves only when bonds, the solid layout or gravity change. The 1 600-cell beam
    takes ~1 000 iterations and ~150 ms.
  - Unanchored structures have no static solution and are skipped.
- **Effective strength** of a bond = σ·(1−D)·f(T).
  - f(T) falls linearly from 1 at 293 K to 0 at the melting point (weaker side of the bond).
  - D is creep damage. A bond at stress ratio r above the material's `creepThreshold` r0
    gains damage at dD/dt = (1/τ)·((r−r0)/(1−r0))^n, a creep-rupture law with τ =
    `creepTimeS` and n = `creepExponent` (material data).
  - Creep shows as cell damage (½·D).
- **Failure**: when a bond's effective ratio reaches 1, the slow layer raises an
  **`EventFrame`** (cause `delayed-failure`) around it, with a 4-cell halo. In Phase 3c this
  is a stub frame. Inside it:
  - the failing bonds break, then the crack grows quasi-statically: re-solve, break the most
    overloaded bonds touching the crack, repeat (≤ 100 rounds);
  - detached pieces go to `DetachShards` and become rigid bodies;
  - the frame then closes as `Settled`. `Simulation.Frames` lists the frames, and the
    `FrameRaised` event fires.
- **Energy**: the static solve moves nothing and books nothing. The lattice's elastic energy
  is not in the audited total, so a slow-layer break neither creates nor removes audited
  energy, and a falling arm draws on its own potential energy.
- **Test (`beam`)**: a 1 m × 5 cm plastic cantilever with its root bolted, a notch leaving a
  2 cm ligament at the root, and an 825 kg steel weight under its tip.
  - The initial peak stress ratio is 0.77 at the notch. That is above the plastic's creep
    threshold (0.35) and below failure, so the beam holds.
  - The ligament creeps, and at t = 379 s it fails in the slow layer. One stub frame
    (11×11 cells around the notch) breaks 7 bonds in 5 rounds.
  - The arm and weight (1 472 cells, 875 kg) become one Box2D body and fall to the floor.
    The bolted root stays in the grid. Mass is conserved and the audit stays clean.
  - Controls: the un-notched beam peaks at a ratio of 0.21 and never creeps over 25 min.
    The same notched beam warmed to 320 K (87% strength) fails at 106 s instead of 379 s.
- Creep values (data, game-scale; real polymer creep rupture takes hours to years):
  - plastic: r0 0.35, τ 600 s, n 4
  - aluminium and copper: 0.5, 7 200 s, 5
  - steel: 0.6, 36 000 s, 6

### Event frames (4a)

- **Frame** = a set of chunks owned by the event solver (`EventFrame.Chunks`), with `t0`,
  sources, a growth log, and the event steps and dt range.
  - `GasField.SetOwnedChunks` marks the gas nodes of owned chunks. The slow layer skips
    every face, open edge, vent and convective exchange that touches an owned node.
  - The event solver steps exactly those faces (`GasField.StepOwned`). The slow-layer node
    across a boundary face is the boundary condition, and the flux through it is still
    conservative.
  - Gas inside a frame is the same coarse field, sub-cycled (§4).
  - Conduction and radiation stay in the slow layer everywhere (they are slow processes);
    see "Deviations".
- **Explosion source** (`Simulation.Events.Explode`, harness `BlastSpec`): heat into the gas
  nodes within the radius over the release window, booked as injected.
- **Pre-roll**: the chunks the source covers plus a one-chunk halo.
- **Adaptive CFL**: dt = 0.5 · block / c_max over the owned gas, a pure function of state.
  In the test it runs 3 µs–0.6 ms; the wall lattice runs at its own 3 µs step inside each
  event step.
- **Growth**: after each event step, a face between an owned node and a slow-layer node
  with |Δp| > 1 kPa claims the far chunk plus a one-chunk halo.
- **Wall loading**: structural cells within 2.5 m of the source form a persistent dynamic
  lattice (the 3a solver, advanced without wrap-up between steps). Cells bonded to
  structure outside the lattice are held fixed.
  - Each event step, the gas overpressure (relative to the pressure when the chunk was
    claimed) on every gas-facing cell face is applied as an impulse.
  - The kinetic energy it adds is taken from the internal energy of the node that pushed
    hardest; if the wall pushes back, that energy is returned. Energy moves between the
    gas and the wall, never appears.
  - Pending lattice energy is counted in the audit while the frame runs.
  - Pieces that break free stop taking load. At settle, their bulk momentum becomes the
    rigid body's velocity (½MV² leaves the lattice as body kinetic energy); everything
    else becomes heat.
- **Settle**: when the sources are finished, no bond has broken, no chunk was claimed, and
  no face inside the frame has had |Δp| > 5 kPa for 0.25 s of event time (cap 30 s).
- **Handoff**:
  - the lattice wraps up (heat);
  - detached pieces become Box2D bodies with their momentum;
  - **through-cracks become steady vents**. A crack is a path along broken axial bonds,
    through corners no intact diagonal bond crosses, that joins two gas compartments. Its
    area is 1 mm opening × slab depth. It is handed to `GasField.Vents` (to off-scene if
    the far compartment reaches an open edge).
- **Test (`long-ship`, 960×192 cells at 5 cm, 45 chunks, zero-G, open edges)**: a 4.5 MJ
  blast (≈1 kg TNT) 1 m under the forward ceiling.
  - At `t0` the frame holds 12 of 45 chunks. It grows 12 → 18 → 24 chunks in 0.2 s,
    through the doorway at x = 18 m.
  - The far end of the sealed aft compartment is never claimed, and its pressure is
    unchanged.
  - Peak pressure is 7.4 bar; 2 775 event steps run, with dt from 3.2 µs to 0.58 ms.
  - One bond, the patch's last ligament, breaks, giving a through-crack and no free pieces.
    It is handed off as a 10 cm² vent to space.
  - The slow layer then keeps venting the cabin: ~0.2 kg/s, 119 → 95 kPa over the next
    minutes.
  - The audit is clean, and the 4.5 MJ is booked as injected.
  - Control: a 1.5 MJ blast reaches 18 chunks and breaks nothing, so no vent.
  - The wall part costs ~5 s of wall time per run.
- **Several frames and merge (4b)**: any number of frames run at once on one event step.
  - The CFL step is taken over all owned gas, so the stricter policy always applies.
  - A frame's walls are driven by one lattice per source; a cell belongs to at most one
    lattice.
  - After every event step (and when a frame opens), running frames whose chunk sets
    overlap or touch (8-neighbour) merge:
    - The earlier `t0` survives, or the larger frame if `t0` is equal.
    - Chunks, sources, lattices and diagnostics are unioned. The union already carries
      each frame's halo, so no extra halo is added.
    - The other frame becomes `Merged`, with `MergedIntoId` set and its merge time as its
      end.
    - The survivor writes a merge record (`Merges`: t, the two ids, combined chunk count)
      and lists the absorbed ids (`MergedIds`).
    - A chunk claimed by a second frame keeps the reference pressure the first frame took.
  - The harness reports merged events as `MergedInto` with the survivor's id.
  - First and last frames for the re-sim come in 5a.
  - **Test**: 2 MJ blasts at x = 6 m and x = 28 m, 0.02 s apart.
    - They open as two 12-chunk frames that do not touch, and grow separately for 8 outer
      steps (A 12 → 18, B 12 → 18).
    - Running frames are never left touching.
    - They merge at t = 0.10 s into the earlier frame A (33 chunks, both sources).
    - The merged frame then settles as one, and the audit is clean.
  - Control: 1 MJ blasts in the forward compartment and behind the sealed aft bulkhead.
    They never touch, never merge, and settle as two frames with disjoint chunks.
- **Sources: projectile and laser (4c)**, in `Sim/EventSources.cs`.
  - **Projectile**:
    - A rigid set of cells (outline → cells), with its mass from the cells. Its mass and
      kinetic energy are booked as injected at launch.
    - It flies ballistically, with the event step limited to a fraction of a cell per step.
    - On first contact with a structural solid, a fracture lattice is built around the
      impact point (scale `ImpactLatticeScale` × projectile size, edges fixed). The
      projectile becomes a penalty-contact rigid indenter (compression only) on every
      lattice node in its corridor. Its KE goes into the lattice.
    - Release happens when it has travelled through the target thickness and still moves
      forward (perforated), or when it moves backward (pitted if bonds broke, else
      bounced). Its remaining KE leaves the lattice with it, capped at what the lattice
      holds.
    - At settle, free pieces ≥ `MinShardCells` keep their bulk momentum as rigid bodies.
      KE lost in merging lattice pieces into bodies becomes heat in the bodies. Smaller
      pieces become debris.
    - A projectile still in flight (or one that left the scene) lands as a Box2D body if it
      is inside the grid. Otherwise it is booked as gone off-scene.
    - In 4c, sub-cell projectiles were refused by the harness. Since 6b they launch (point
      flight, sub-cell impact lattice; see 6b).
  - **Laser**:
    - Parallel rays (one per cell of beam width) march to the first non-empty cell.
    - Absorbed power = P·share·absorptivity, where absorptivity is the spec's hint or the
      material's emissivity. It is booked as injected; the reflected part never enters.
    - Heat goes into the grid cell or the body cell.
    - Past `meltK` a structural cell loses its bonds (cut).
    - Past `boilK + (Lf + Lv)/c` the cell vaporises. It becomes empty, and its mass and
      energy (incl. potential and any body KE it carried) go to the coarse gas node as the
      material's vapour species.
    - **Recoil**: into vacuum (node pressure < 100 Pa) vapour from a body cell leaves at
      its sound speed back along the beam. The impulse m·v_e goes to the body along the
      beam, and the body's KE gain is taken out of the vapour's internal energy (never
      created).
  - **Tests**:
    - 2 cm steel slug at 500 m/s on the `plates` scene:
      - through the 2 cm plastic plate: perforated, exit 320 m/s, 17 bonds broken;
      - into the 8 cm steel plate: pitted, 27 bonds broken, bounces back at 13 m/s.
    - Laser on the plastic plate:
      - 1 kW for 1 s: 900 J absorbed, warms the surface, nothing melts;
      - 1 MW for 2 s: 4 cells melt and vaporise (a 2-cell hole through the plate). The
        field's plastic-vapour mass rises by exactly the 0.48 kg removed.
    - `laser-target` (free 10 cm plastic block in vacuum): 1 MW for 1.5 s vaporises 2
      cells. The block gets 348 N·s along the beam (29.6 m/s, vy = 0); body momentum
      equals the recoil booked.
    - Harness launch of a projectile and a laser together.
    - Audit clean in all of them.
- **Box2D world pool**: Box2D keeps worlds in a static pool (`B2_MAX_WORLDS`). Every
  `Simulation` used to create a world, and once 4a added more simulations, a parallel test
  run corrupted a 3c body. Worlds are now created on the first body, creation and
  destruction are serialised, and `Simulation` / the harness dispose them.

### Recording: first and last frames (5a)

- `SimState` (`Sim/Snapshots.cs`) is a full copy of the shared world (§7 world stamp):
  - cells, bonds, component ids and chunk state;
  - gas node masses, energies and aggregates, plus vents;
  - rigid bodies (cells, pose, velocity, spin, shadow stamps);
  - creep damage, the thermal active set, the CA random state and the slow-layer clock;
  - the audit books (injected, lost, off-scene) and the material-table version;
  - an FNV-1a `StateHash`.
- `Simulation.CaptureState` takes one. `RestoreState` makes a simulation of the same scene
  exactly that state:
  - gas nodes are rebuilt from the cells and must come out the same;
  - bodies are recreated in Box2D;
  - the audit restarts from the restored books;
  - it refuses a different material version, and refuses while a frame is running.
- **First frame**: every launch (explosion, laser, projectile) captures the world *before*
  its source acts. Each frame gets an `EventRecording` with:
  - the first frame;
  - the launch (kind, description, and a delegate that repeats it on another solver);
  - the dt of every outer step until handoff;
  - the merge log and merged ids.
  On a merge the absorbed frame's launches move into the survivor's recording, and the
  absorbed recording ends `MergedInto`.
- **Last frame**: captured at the end of the outer step in which the frame settled. End
  reason is `Settled` or `VentHandoff`. It is the authority for the world afterwards.
- The event solver works in place on the shared world, so there is no separate copy to
  stamp back. The world at handoff *is* the last frame (the test checks the hashes are
  equal). Restoring it into a fresh copy of the scene continues bit-identically.
- Slow-layer stub frames (3c) record mid-slow-step first / last states and are marked not
  replayable. Their cascade is quasi-static, with no motion in between.
- Harness: `EventStatus.HasFirstFrame / HasLastFrame` are set.
  - `GetEventFrame` renders a stored state through the normal overlay code on a scratch
    copy of the scene, and caches it.
  - A merged event's last frame is its survivor's.
  - `GetRecording(id)` exposes the recording.
- Cost: one `long-ship` state is ~8.5 MB, captured per launch and per settle. States are
  kept in memory for the session; there is no file format yet.
- **Tests**:
  - The 4.5 MJ `long-ship` blast stores a first frame at t = 0.5 s (patch intact, no
    vent, nothing injected) and a last frame at 0.96 s (`VentHandoff`, crack and vent
    present, hash equal to the live world).
    - Restoring the last frame into a fresh `long-ship` and running 30 s: the cabin goes
      122.9 → 108.0 kPa, and 6.3 kg leaves through the crack.
    - The resumed world's hash equals the original's after the same 30 s.
  - A 5 MW × 1 s laser on the ship's ceiling leaves a 448 K hot spot in the last frame (the
    first frame is cold). Restored into a fresh sim, it keeps cooling: 448 → 441 → … →
    412 K over 30 s.
  - Harness: first and last frames of a laser event are exposed and rendered, and the last
    shows the heated spot.

### Replay by re-sim (5b)

- `Simulation.Resim(recording, newSim, keyframeEvery, onStep)` replays an event:
  - makes a fresh simulation of the scene and restores the first frame;
  - repeats every launch (the merge log included: absorbed frames' launches carry their
    outer-step index) before the outer step it came before;
  - takes the recorded outer steps.
  `onStep` sees every intermediate state, so playback can run at any rate. Optional
  keyframes (full `SimState`s every n steps) form a short-term scrub cache. At the end the
  state hash is compared with the last frame's: `HashMatches` is reported, not a gate.
- Not replayable, with a reason:
  - slow-layer stub frames (no in-between motion);
  - an event launched while another, non-touching frame was mid-flight (that frame's
    internal state is not in a world state). Launching *into* a running frame merges it,
    and the survivor's recording replays both.
- **Tests**, all with same-machine hashes matching (Box2D included):
  - The 4.5 MJ blast re-simmed from its first frame reproduces:
    - the same bonds, vent, peak pressure (7.4 bar) and event-step count (2 775);
    - the decay of the pressure under the blast per outer step (215 → 130 kPa), which
      neither stored frame shows.
  - The 4b pair of blasts re-simmed from the survivor's first frame launches B at its
    step and merges at the same t = 0.100 s.
  - The laser-recoil block re-simmed reproduces its 29.6 m/s and its flight path step by
    step.

### Coexisting rungs (6a)

- Storage has been rung-aware since 1a. A rung-r chunk stores (64/r)² cells, `Index(x, y)`
  maps any base cell to the cell covering it, and mass is `CellMass(material, r)`. 6a
  makes the solvers step those cells instead of skipping them:
  - **CA**:
    - Each chunk is scanned on its own lattice: anchors every r base cells, with the dirty
      rectangle snapped to it.
    - A cell's moves, probes, chain updates, corner checks and slides use steps of r base
      cells. Its CFL, mass, centre of mass and potential use its size r·dx. Offsets are in
      its own cell units.
    - A move into a chunk of another rung is blocked (a wall to it). Crossing would need
      resampling (6b).
    - `World.MassCentre` is now rung-aware (it was wrong for coarse cells, which only the
      audit's PE term used). `MarkDirtyAround` wakes the coarse neighbourhood and the ring
      of base cells around a coarse cell.
  - **Heat**:
    - Faces are visited per base-cell edge. A segment between cells of sizes a and b (base
      cells) has conductance depth / (a/(2k₁) + b/(2k₂)): series half-cells, which is the
      old harmonic mean when a = b = 1. A coarse cell's r segments add up to its face.
    - Gas exchange and radiation are per base-edge area. Radiation is applied once per cell
      from its count of vacuum edges, with the coarse cell's capacity.
  - **Gas**: nodes were already built from base cells via `MaterialAt`, so coarse solid
    cells shape the gas field as their base-cell footprint.
  - **Bonds**: lattices live on rung-1 cells only. Coarse structural cells are unbonded and
    static (they do not fracture).
- Scene `two-rungs` (`data/scenes/6-two-rungs.json`):
  - base 1 cm; the left 2×2 chunks are at rung 4 (4 cm cells), the rest at rung 1;
  - a 32×24 cm sand block in each half;
  - a 500 K coarse steel slab against a 293 K fine one across the rung boundary.
- **Tests**:
  - Both sand blocks (48 coarse cells vs 768 fine cells, same 122.88 kg) fall and come to
    rest on the floor in 1.5 s (0.92 → 0.06 / 0.08 m).
  - Cell counts at each rung and every chunk's rung are unchanged (nothing resampled).
  - Heat flows from the coarse slab into the fine one.
  - Mass is exact, no energy is created, and the audit is clean.
  - Heat into the fine slab in 10 s: 1.19 MJ, against a semi-infinite 1-D estimate of 1.94
    MJ. The 4 cm cells resolve the 1 cm diffusion length coarsely, so it is low but within
    the test's 0.5–1.5× band.

### Refine and coarsen (6b)

- `Resampling.Refine(w, chunk, rung)` splits each coarse cell into finer cells:
  - Material, temperature, flags, damage, component id and velocity are kept; offsets are
    cleared.
  - Potential energy changed by moving mass to the new cell centres is balanced against the
    cells' heat (gain paid from heat, loss to heat).
  - Fine structural cells of one object are then bonded to each other and to fine
    neighbours (`World.BondRegion`), as intact material.
- `Resampling.Coarsen(w, chunk, rung)` merges blocks only if *every* block of the chunk is
  uniform and quiet:
  - all empty, or one material, component and flag set;
  - undamaged, with all internal bonds intact;
  - no rigid-body shadow, and speed ≤ 1 mm/s.
  Mass is exact: a block of one material is the coarse cell's mass. The temperature is the
  mean, so thermal energy is exact. PE change and leftover KE go to heat (negative = paid
  from heat), so energy is never gained. Otherwise nothing changes and the reason is
  returned.
- Neither runs on a chunk overlapped by a rigid body.
- **Below the base cell** (projectiles under ~2 cells across):
  - Launch:
    - The projectile flies as a point with its true mass: outline area × slab depth ×
      density.
    - Its path is refined to the base as above.
  - Impact: a **sub-cell lattice** (`FractureSolver(world, x, y, R, s)`):
    - Each rung-1 structural cell in a disk is split into s × s nodes. s is a power of two,
      chosen so the pellet is ≥ 3 nodes across (max 64).
    - The disk is ≥ 8 pellet radii and covers the target's thickness (up to 4 cells).
      Nodes next to material outside the disk are held.
    - Springs inside a cell are intact; springs across a face exist only if the world bond
      does.
    - Dynamics, indenter, energy bookkeeping and the CFL (on dx/s) are the same code as the
      ordinary lattice. Geometry now runs on integer node coordinates times the node
      spacing; s = 1 is bit-for-bit the old lattice.
  - Back to the world:
    - A cell face's world bond breaks once half of that face's springs (3s − 2) have
      broken.
    - Broken inner springs become the cell's `Damage`.
    - All heat goes to the parent cells.
    - The lattice rings down to heat as soon as the pellet leaves. It is not stepped at
      nanosecond steps until the frame settles; that cost 80 ms of wall time per event
      step before this fix.
  - Outcomes:
    - Perforation of a wall between two gas volumes adds a **hole vent** (the pellet's
      width × slab depth) from the higher pressure side.
    - A pellet whose speed falls below 10⁻³ of impact, or whose front leaves the patch
      inside solid, is **embedded**: its last KE becomes heat in that cell.
    - A pellet at rest in the scene at settle is a **loose particle** (mass, heat,
      position), counted by the audit and stored in `SimState`; one off the grid goes to
      the off-scene store.
- **Launch by refining**: `LaunchProjectile` marches the straight path to the first thing
  it meets. It refines to rung 1 every coarse chunk:
  - within the projectile's half-width plus a cell of the path;
  - within the impact-lattice radius of the hit.
  The frame keeps chunk → old rung.
- **Handoff**: at settle each refined chunk tries to coarsen back. Damaged, mixed or moving
  chunks (or ones with a body) stay fine, with the reason in `EventFrame.KeptFine`.
- Coarse structure carries no bonds, but it is intact material:
  - the crack-leak search treats a pair involving a coarse cell as joined;
  - bonded groups (shards, slow-layer structures) contain rung-1 cells only, so a coarse
    wall is never "detached" into debris.
- Scene schema: `defaultRung` sets every chunk's rung (before `chunkRungs`).
- Scene `coarse-wall`: 10.24 × 5.12 m, base 1 cm, every chunk at rung 4 (4 cm cells), a
  24 cm steel wall at x = 6 m, vacuum.
- **Tests**:
  - A 2 cm steel slug (4 cells of 1 cm, smaller than the current 4 cm cells) at 500 m/s
    refines 3 of 128 chunks: the path and the hit. The rest of the wall and the scene stay
    at 4 cm.
    - It pits the wall (23 bonds, bounces at 13 m/s, lands as a body).
    - At handoff 2 chunks coarsen back to 4 cm; the pitted chunk stays fine ("damaged
      cells").
    - Mass is exact through refine, event and coarsen. The energy balance is −6 µJ (none
      gained), and the audit is clean.
  - Refine-then-coarsen of a chunk with sand and steel under point gravity: mass exact,
    energy never up.
  - Through the harness, the same slug launches (refines) and the audit tracker sees no
    gain or drift. The harness no longer refuses sub-cell projectiles; the 1b harness test,
    which asserted the pre-Phase-6 refusal, now asserts a 2 mm pellet launches on the
    5 cm `sealed-ship`.
  - A 1 mm-radius steel pellet (1/5 of the base cell, 1/20 of the current 4 cm cell) at
    1 km/s on `coarse-wall`:
    - it refines 2 chunks, then hits a 1/16-cell lattice (0.62 mm nodes, 3 604 nodes);
    - it pits the wall (5.7 mm deep, 62 sub-springs broken, no whole-cell bond, hit-cell
      damage 0.03) and rebounds at 4 m/s;
    - it ends as a loose particle, with the audit clean.
  - A 2.5 mm-radius pellet at 3 km/s through the 2 cm plastic hull of `tank-ship`:
    - it perforates (exit 116 m/s), leaving a 50 cm² hole vent (5 mm × 1 m slab);
    - the cabin falls 101 → 27 kPa over 30 s.
    - A 1 mm pellet at 2 km/s instead embeds 10.3 mm deep, a plausible calibre-scaled
      depth for this model.

### Damage assessment (7a, 7b)

- `Sim/DamageAssessment.cs` is a separate layer and never changes the world.
- `DamageAssessment.Scan` aggregates per `component_id`, in base-cell footprints so any rung
  counts alike, over grid cells and rigid-body cells. Detached fragments still count as
  remaining, and their mass is reported separately. It collects:
  - cells and mass;
  - intact bonds;
  - max and mass-weighted mean temperature;
  - cells with a face on vacuum (gas < 100 Pa, no gas, or an open scene edge);
  - the highest gas pressure the component touches, and where.
- The first-frame scan (taken before a launch acts) also decides whether the component
  **encloses** that gas: a flood fill from it, with only the component's own cells as
  walls, cannot reach the scene edge. So a tank or pressure hull encloses its volume, but
  a block standing in a cabin does not.
- Each recording keeps the first-frame scan, plus peak temperatures updated every outer
  step while it runs. At handoff it writes a `DamageReport` (§9 `ComponentDamage` rows for
  every component present at the first frame):
  - cells and mass initial / remaining / lost fraction (vaporised cells count as lost);
  - bonds initial / broken / fraction;
  - peak, current max and current mean temperature;
  - vacuum-exposed fraction (initial and now);
  - pressure initial and current (only if enclosed);
  - `damage_fraction`.
- `Simulation.AssessDamage(id)` recomputes the report on demand, e.g. after a long soak.
- `damage_fraction` = clamp(Σ wᵢ·mᵢ, 0, 1), or 1 if nothing remains. Weights are data
  (`data/damage.json`, version 1): mass lost 1.0, bonds broken 0.5, over-temperature 0.3,
  vacuum exposure (increase) 0.2, pressure loss 0.5. The metrics are:
  - over-temperature = (peak − start) / (melt − start) of the component's mass-weighted
    melting point;
  - pressure loss = 1 − p_now / p_first, for enclosed volumes only.
  There is no "destroyed" flag anywhere: the host maps fractions or raw metrics to
  functional / reduced / destroyed.
- Harness: `GetDamageReport(id, now)`. Metrics `damage_fraction_<tag>` and
  `mass_lost_fraction_<tag>` come from the latest report, for the runner CSV.
- Scene `tank-ship` (`data/scenes/7-tank-ship.json`): 3.84 × 1.92 m at 1 cm, in space.
  - A 2 cm plastic hull around a 1 atm cabin.
  - A 30 cm plastic `fuel_tank` with a 2 cm wall, holding air at +6 atm (only `air`
    exists as a gas species, so the "fuel" is pressurised air).
  - A steel `engine` block near the stern.
- **Hit**: a 10 MW, 10 cm laser from outside for 3 s through the bow hull and the tank.
  80 cells vaporise and 78 melt; the frame settles after ~100 k event steps (~19 s wall).
- **7a test**, report at handoff:
  - `fuel_tank`: 17.9 % mass lost, 19.1 % bonds broken, peak 1 478 K, 709 → 4.5 kPa.
  - `engine`: nothing lost, peak 294 K, encloses no volume.
  - `hull`: 2.1 % lost, peak 1 500 K, cabin 101 → 4.3 kPa.
- **7b test**:
  - damage_fraction: tank 1.00, engine 0.00, hull 0.81.
  - Nothing is marked destroyed. The engine's cells are all present, and the tank's
    remaining wall stays in the world.
  - Reweighting (mass only) changes the fraction, not the world (the state hash is
    unchanged).
  - After a 10 s soak, re-assessed on demand: engine 0.02 (the cabin is now vacuum, so
    more of it is exposed).

### Audit (2a)

`ConservationAudit` runs after every CA step and every slow step (`Simulation.Step`).
Mass must equal baseline + injected (relative tolerance 1e-9). Energy + knowingly lost
energy must not exceed baseline + injected, either since load or within one step. A
violation throws `ConservationViolationException`, so the audit fails the run rather than
correcting it (tested by injecting unbooked heat / mass). The harness turns it into
`StepStatus.Failed` (message in `SandSimHarness.LastError`). Energy = fine cells
(m·c·T + ½mv² + m·φ) + gas (U + m·φ) + off-scene store.

## Materials JSON schema (`data/materials.json`)

Top level: `{ "version": int, "materials": [ ... ] }`. Material id = index in the list;
entry 0 must be `phase: "empty"` (vacuum) and only entry 0 may be empty.

| Field | Type / units | Notes |
| --- | --- | --- |
| `name` | string | unique, case-insensitive; tools and specs refer to materials by name |
| `color` | `#RRGGBB` or `#RRGGBBAA` | display colour |
| `phase` | `empty` \| `solid` \| `powder` \| `liquid` | default phase; solvers branch on phase, never on name |
| `structural` | bool | takes part in the bond lattice (solids only) |
| `densityKgM3` | kg/m³ | required (>0) for non-empty; powder = bulk density |
| `specificHeatJKgK` | J/(kg·K) | required (>0) for non-empty |
| `conductivityWmK` | W/(m·K) | |
| `emissivity` | 0–1 | |
| `meltK`, `boilK` | K | default +∞ |
| `latentFusionJKg`, `latentVaporJKg` | J/kg | |
| `bondStrengthPa` | Pa | tensile bond strength, structural only (required > 0 if structural) |
| `youngsModulusPa` | Pa | bond stiffness of the lattice (required > 0 if structural) |
| `creepThreshold` | 0–1 | stress ratio above which bonds creep (3c, default 0.5) |
| `creepTimeS` | s | creep-rupture time scale τ (default +∞ = no creep) |
| `creepExponent` | – | creep-rupture exponent n (default 4) |
| `molarMassKgMol` | kg/mol | for the vapour species when vaporised (default 0.03) |
| `vaporCvJKgK` | J/(kg·K) | cv of the vapour species (default 1.5·R/M, monatomic) |

Top-level `gases`: `[{ name, molarMassKgMol, cvJKgK, conductivityWmK }]` — gas species
of the coarse field (currently `air`).

## Scene JSON schema (`data/scenes/*.json`)

`id`, `description`, `cellSizeM` (base cell, m), `widthCells`, `heightCells`, `slabDepthM`,
`ambientK`, `edge` (`closed` | `open`, FAQ Q2), `gravity`
(`{mode: none|down|uniform|point, strengthMs2, ax, ay, x, y, referenceRadiusM, softeningM}`),
`components` (`{id ≥ 1, objectId, tag}`), `chunkRungs` (`{cx, cy, rung}`), `shapes`
(drawn in order: `rect {x,y,w,h}`, `shell {x,y,w,h,thicknessM}` (outline only),
`circle {cx,cy,r}`; each with `material`, `component`, optional `temperatureK`, optional
`anchored`), and
`variants` (same scene with a different `gravity` / `edge`, listed as its own scene id).

Also `gasBlockSize` (coarse block, base cells, divides 64) and `gas`
(`[{species, x, y, w, h, pressurePa, temperatureK}]`, fills open cells in the rectangle).
Variants may also override `gas` and add `extraShapes`.

Scenes: `hot-plate` (2b demo), `sealed-ship` (gravity down), `sealed-ship-zero-g`, `sealed-ship-point`,
`habitat` (air at 1 atm, sand floor, open edge), `habitat-zero-g`, `habitat-holed`,
`habitat-leak` (10 cm² vent), `convection-box` (heater in air), `convection-box-zero-g`,
`plates` (3a: thin plastic and thick steel plate on anchored supports, 1 cm cells),
`plates-planet` (3b: the same under gravity with a sand block on the steel plate), `beam`
(3c: a notched plastic cantilever with a steel weight under its tip), `beam-intact` (3c control),
`long-ship` (4a: a 44 m ship with a doorway bulkhead, a sealed aft compartment and an old
pit in the forward ceiling bridged by a plastic patch), `laser-target` (4c: a free 10 cm
plastic block in vacuum, zero-G). Components may set `rigidBody: true` (with optional
`vx`, `vy`) to start as a Box2D body. Scenario
`scenarios/sandsim/long-ship-blast.json` runs the 4a blast through the runner.
Scene files are prefixed with the phase number so the app opens on the sealed ship.

## ISimHarness adapter

`SandSim.Core.Sim.SandSimHarness`, registered in `HarnessCatalog` as `sandsim` and made the
default (the stub is kept). Supports: every scene in `data/scenes` (variants listed as their
own ids); `Step` (CA sub-steps, reports sub-step count and min dt); overlays Material,
Temperature, Density, ComponentId, Speed, ChunkDebug (with chunk, awake/sleeping and
dirty-rect outlines); `InspectCell`; `Paint` (set material / add heat / vacuum, all booked
as injected mass and energy); `ReadAudit` (mass and energy incl. gravitational potential and
the off-scene store); metrics `awake_chunks`, `ca_substeps`, `ca_moves`, `off_scene_mass_kg`, `gas_nodes`,
`gas_substeps`, `gas_mass_kg`, `gas_mass_<species>_kg`, `audit_violations`,
`thermal_active_chunks`, `thermal_substeps`, `energy_radiated_j`, `max_cell_temperature_k`,
`vent_mass_kg`, `vent_rate_kg_s`. Overlays now also include Pressure, plus gas temperature,
density and flow speed in empty cells.
`TryLaunchEvent` handles blast (4a), projectile and laser (4c); sub-cell projectiles launch via the 6b sub-cell lattice (only an off-grid start is refused). No interface changes.

Scenario JSONs for my sim are in `scenarios/sandsim/` (a sub-folder so the starter test that
requires every top-level scenario to have events still holds): `ship-sand-down.json`,
`ship-sand-zero-g.json`, `ship-sand-point.json`, `habitat-quiet.json`, `hot-plate.json`,
`habitat-holed.json`, `habitat-leak.json`, `convection-box.json`,
`convection-box-zero-g.json`.

The app was checked headless only (`SDL_VIDEODRIVER=offscreen`, ran 8 s without errors).

## Performance

- `habitat` quiet (320×192, 930 gas nodes): 10 s sim in 1.15 s wall (gas settles to
  hydrostatic rest in ~1.8 s and then costs one sub-step per slow step; before that 344
  acoustic sub-steps per 0.1 s slow step).
- `habitat-leak` (320×192, ~930 gas nodes, venting): ~2 ms per sim-second in Release
  (one 1 s slow step: 1–4 gas sub-steps, 1 thermal sub-step; the 5 cm steel diffusion limit
  is ~43 s). The runner takes longer in Debug with per-second PNG/CSV sampling.
- Test suite: ~75 s, mostly the 120 s holed-habitat blow-down (acoustic gas sub-steps while
  gas is moving).
- Fracture lattice: 8 cm steel plate, 1 760 nodes / 6 358 bonds, 25 ms of event time =
  42 000 CFL steps (0.6 µs) in ~3.9 s; 2 cm plastic plate in 0.2 s. SandSim.Core is
  built with `<Optimize>true</Optimize>` even in Debug so tests run at a useful speed.
- `hot-plate` (192×128): 600 s of sim at 1 s slow steps (24 thermal sub-steps each) in 4.2 s wall.
- `sealed-ship` (320×192 cells, 15 chunks, 1 800 sand cells): 6 s of sim time (60 outer
  steps, ~600 CA sub-steps) in ~0.56 s wall including PNG output, Debug build. Once the
  pile settles all chunks sleep.

## Deviations from the architecture doc

- Event frames own the gas in their chunks, but conduction and radiation keep running in the
  slow layer over the whole world (they are far slower than an event). The wall lattice is
  built once, around the source; walls the frame reaches later are loaded only through the
  gas, not cracked.

- Coarse gas cells are connected open regions per 8×8 block ("nodes"), not plain square
  coarse cells, so that the coarse field respects walls thinner than a coarse cell.
- The gas has no momentum. Flow is a pressure-relaxation flux (rate A·Δp/c with a
  hydrostatic correction), not an Euler solver. That is enough for venting, equalisation and
  buoyancy-driven circulation in the slow layer; shocks belong to the event solver (§3).

## Known issues

- Phase changes happen only under a laser (4c): melt breaks bonds, and vaporisation needs
  boil + both latent heats. Heating past melting by other means (conduction, gas) just
  makes a cell hot, and there is no liquid metal / plastic phase.
- Sources (4c):
  - Laser recoil gives the body momentum, but the vapour carries none (the gas has no
    momentum), so total momentum is not conserved; energy is.
  - Projectiles do not spin (`SpinRadS` is ignored), and their mass comes from their cells
    (`MassKg` / `DensityKgM3` overrides are ignored).
  - The projectile is rigid and does not deform or erode.
  - A pierced thin plate's plug usually becomes debris (fewer than `MinShardCells` cells),
    so it does not fly off as a body.
  - A laser frame with lots of vapour in a closed box stays "active" while the vapour
    sloshes. The 1 MW cut settles only at 12 s sim time (~30 s wall).
- Gas–gas heat conduction between nodes is not modelled. Heat moves through the gas only
  with the gas itself (advection) and via the cell↔gas exchange.
- Space is a 0 K sink and there is no radiative exchange between surfaces (FAQ Q3).
- Mixed rungs (6a, 6b):
  - CA cells never cross into a chunk of another rung.
  - Coarse structural cells carry no bonds, so there is no fracture and there are no rigid
    shards at coarse rungs until refined.
  - Bodies (Box2D) are built from rung-1 cells. A body that later flies over a coarse
    chunk stamps its shadow into whole coarse cells (coarser gas / CA blocking there).
  - Only projectiles refine at launch. Lasers and blasts work on whatever rung they meet
    (laser vaporisation of a coarse cell takes the whole coarse cell).
  - Below the base cell only the impact is refined (sub-cell lattice). The world keeps base
    cells, so a sub-cell hole is a vent and cell damage, not missing material: no mass
    leaves the target. Sub-cell lattices are not loaded by gas, and are rung down when
    their pellet leaves (no later ringing). Penetration deeper than the patch (≥ 8 radii,
    the target thickness up to 4 cells) is not resolved: the pellet embeds there.
- **Big-hole blow-down is ~10× slower than reality** (time constant ≈ 13 s for a 20 cm hole
  in the 76 m³ habitat, vs ≈ 1.5 s from the orifice law). The explicit gas sub-steps are
  limited to ≤ 1/(2·degree) of pairwise equalisation per sub-step for stability, and that
  limiter, not the flux law, sets the throughput across the cabin. Fine for the slow layer;
  the fast part of a breach belongs to the event solver (Phase 4). A semi-implicit pressure
  solve would fix it.
- The gas has no momentum (no jets, no sound). Buoyancy is a parameterisation (above).
  A perfectly horizontal, perfectly uniform unstable layer would overturn only through the
  convective exchange, not through an instability growing from noise.
- A vent only flows outward from its point (it is a leak, not a valve).
- Event frames (4a):
  - The coarse gas has no momentum, so a blast spreads as a fast pressure relaxation, not
    a shock. Wall loading is therefore quasi-static rather than a sharp spike. A wall
    cracks only where it is weak (the test uses an old pit with a plastic patch).
  - The crack opening for a handed-off vent is an assumption (1 mm), not computed.
  - Breaking a seam in a thick hull under bending stalls: the inner fibres are in
    compression, so cracks arrest after a few bonds.
- Slow-layer structure (3c):
  - The static solve loads structures with gravity only. Powder or bodies resting on a
    structure do not load it, and there is no thermal stress.
  - The cascade inside a stub frame is quasi-static (no dynamics) until the Phase 4 event
    solver.
  - Elastic strain energy is not in the audit (cells do not move).
- Rigid shards (3b):
  - Bodies do not collide with powder or liquid. A body sinking into a sand pile pushes
    the grains aside (energy-safe) instead of resting on them.
  - A shard starts at rest after a fracture: the impulse's momentum was converted to heat
    by the lattice solve, so a punched-out piece drops rather than flying off.
  - Bodies never re-join the grid, and they are not fractured further.
  - The gas field is rebuilt whenever a body moves, because it changes the solid layout.
    That is fine for a few shards; many moving shards in a pressurised cabin will be slow.

- Recording / replay (5a, 5b):
  - Launches are kept as in-memory delegates, and states are in-memory objects. There is
    no on-disk recording format yet, so recordings live for the session only.
  - A full world state per launch and per settle (8.5 MB on `long-ship`) is affordable for
    a few events, not for hundreds. A windowed state (frame chunks plus participants, as
    §7 sketches) would cut it.
  - Keyframes are full states too.

## Questions

- None asked. FAQ Q1–Q3 read at start.
- **6b, smaller than a cell**: HANDOFF §9.5 says a projectile smaller than *a cell* is
  launched by refining, so that it is ~2–3 cells across, not refused. Storage cannot go below
  the base rung (a dense chunk grid).
  - My choice is two levels:
    - coarse rungs are refined to the base along the path;
    - below the base cell, the impact meets a *sub-cell lattice*: a local node patch at
      dx/s, not new world cells (see 6b).
  - The world keeps base cells, so damage below a cell shows as cell damage, heat, broken
    whole-cell bonds where a face mostly failed, and a hole vent of the pellet's width.
  - No projectile is refused for size any more. Only an off-grid start is refused, naming
    the cell size.
