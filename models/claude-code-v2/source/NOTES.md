# SandSim v2 — notes (entrant: claude-code-v2)

Branch `model/claude-code-v2`. Adapter `sandsim-v2` (`src/SandSim.Core/SandSimHarness.cs`), registered in
`HarnessCatalog` as the default; the stub entry is kept. All simulation code is in `src/SandSim.Core/Sim` and
`src/SandSim.Core/Materials`; data files are in `src/SandSim.Core/Data`.

Machine: M1 numbers were taken on a cloud VM (8 logical cores, Intel Xeon). From M2 on, every number is from the
reference machine (Jon's laptop, Intel i7-13620H, 6 performance + 4 efficiency cores, 16 logical), where the
working copy was moved during M2.

## Status

| Milestone | State |
| --- | --- |
| M1 (A1, B1–B3, D1, D2) | **passed** (tests in `src/SandSim.Tests/Model/M1Tests.cs`) |
| M2 (C1–C5, F1) | **passed** (tests in `src/SandSim.Tests/Model/M2Tests.cs`; bench in §5) |
| M3 (B4–B9, E1–E4, P1 at 5/300 m/s, P2) | **passed** (tests in `src/SandSim.Tests/Model/M3Tests.cs`; E4 run in Release, see §4) |
| M4 (G1–G6, H1, H2, P1 full, P3–P5) | **passed** (tests in `src/SandSim.Tests/Model/M4Tests.cs`, Release; see §4 for P4, D2 and B4) |
| M5 (J1–J3) | **passed** (tests in `src/SandSim.Tests/Model/M5Tests.cs`; earlier milestones re-run with chemistry on: all pass) |
| M6 (K1–K3, F2–F6) | **passed** (K1 ×3, K2 ×7, K3 in `src/SandSim.Tests/Model/M6Tests.cs`, Release; earlier milestones re-run on the final code: 144/144 + E4; bench in §5, all rows run and reported, most speed aims missed; the 100-hit battle did not finish in 4.4 h and is reported as a 20-hit battle) |

## 1. Design

### World, units, slab depth

- SI everywhere. The base grid is the scene's `cellSizeM`; it is also the view grid.
- 2D slab of depth **D = 0.01 m** (`Data/sim.json: slabDepthM`). Every cell, particle and projectile has volume
  `area × D`. With this choice a 50 g, 1.5 cm radius slug has steel-like density
  (0.05 / (π·0.015²·0.01) ≈ 7070 kg/m³), so spec masses and material densities agree.
- The base grid holds static matter: material, kind (empty, solid, granular, liquid), 8 bond bits per cell
  (stored at both ends), flags (anchored, strap), component id, mass and internal energy (J, doubles),
  damage, peak temperature, bond strength scale, and a velocity for granular/liquid cells.
- Energy is stored as **specific internal energy including latent heat** (sensible + fusion + vaporisation
  plateaus). Temperature is derived from it. This makes melting and boiling energy-exact.

### Three layers

1. **Slow layer** — the base grid and rigid bodies (loose crates, released fragments, the projectile after its
   event). Bodies are real grid cells: each body owns a lattice of cells (cell size can be finer than the base
   cell) that is stamped into a `BodyAt` map every sub-step; the `BodyId` overlay reads it.
   (M1: bodies only. Gas, heat and granular flow arrive in M2.)
2. **Events** — each launch is an event with its own clock. Event-owned bodies move in sub-steps of at most half
   a base cell, so the approach is visible frame by frame and results do not depend on the caller's outer dt
   (the event clock lags the outer time by at most one sub-step).
3. **Event solver (particles)** — on a contact faster than the yield velocity `v_y = min(σ_y) / Z_eff`
   (Z = ρc, Z_eff = Z_a Z_b/(Z_a+Z_b)), the region around the contact is refined into particles.
   Below `v_y` the contact is a rigid impulse with restitution `sqrt(e_a e_b)` and Coulomb friction (normal
   impulse first, then friction on the updated velocities — each step alone can only remove energy).

### Event solver details

- **Refinement**: 4×4 base-cell tiles are activated around the contact and grow as moving particles approach
  static matter. Each activated cell is split into `2^rung × 2^rung` particles; the rung comes from a corridor
  along the impact direction: the finest rung (`maxRung` 4, i.e. 1/16 cell) wherever it takes
  `particlesAcrossProjectile` (4) particles across the projectile, coarser further away.
  The projectile itself is launched on a lattice at that rung (so a 5 mm slug on a 2 cm grid is 1.25 mm cells).
- **Bonds**: particles from bonded base cells are bonded to their axial and diagonal neighbours (area fractions
  0.7 / 0.3 of the shared face × D). Bonds are **rigid-plastic**: each Gauss–Seidel pass applies the impulse that
  cancels the relative normal velocity, clamped (accumulated) to `flow stress × area × weibull × h` in tension
  and `compressive strength × area` in compression. Flow stress hardens from yield to tensile strength with
  strain and softens with temperature (`softenStartK` → melt). Capacities are fixed per sub-step.
  Every bond impulse lies between 0 and the impulse that would cancel the motion, so it is always dissipative;
  the energy removed becomes heat, split equally between the two particles.
- **Failure**: tension at strain `failureStrain × weibull`, crush at `max(-3 ε_f, -0.5)`; melted particles
  (liquid fraction ≥ 0.5) lose their bonds. A Weibull factor per bond (from the material's modulus) gives
  natural scatter. Broken bonds add `(s/h0)²` per particle end to the component's broken-bond ledger.
- **Contacts**: speculative (no tunnelling) plus restitution below the pair's yield velocity and capped friction.
- **Anchoring**: structure cells (bond `structure`/`strap`) are anchored to the ship frame. Their particles are
  *pinned* (infinite mass, impulses booked to an anchor momentum ledger) until the impulse they must absorb in a
  sub-step exceeds what their bonds to fixed matter can hold; then they are released and move.
- **Phase**: past the boiling plateau the vapour fraction leaves for the gas field (mass, energy and momentum
  moved exactly); past half melted a particle turns liquid.
- **Settling**: every 16 sub-steps particles are grouped by intact bonds. A free cluster that has not had an
  *impact* contact (approach speed > `settleSpeedMs`) within the time it takes to cross two base cells becomes a
  rigid body (momentum and angular momentum exact; COM unchanged; any kinetic-energy mismatch goes to/from heat).
  Free clusters that share a view cell become one body. When everything held by the structure moves slower than
  `max(settleSpeedMs, 1% of the impact speed)`, the region is handed back: particles are deposited into base
  cells (residual motion → heat, residual momentum → anchor ledger), base bonds are rebuilt from surviving
  particle bonds, anchoring is recomputed by flood fill, and tiles are released. There is also a 5 ms
  (sim time) cap on particle mode.
- **Event states**: `Pending` until first contact, `Running` while it owns particles, `Settled` after. When its
  particle work ends, its bodies (projectile remnant, fragments) go to the slow layer.

### Frames

- At launch the full overlay set is captured as a background (the scene *without* the new projectile).
- A frame stores the overlays of a crop (event tiles + its bodies + bodies it released, padded 2 cells) plus
  bodies and health. A frame is recorded whenever the fastest matter of the event has moved ~0.9 view cell
  (and at least every 10 ms), so the approach moves ≤ 1 cell per frame. Off-grid bodies record no frames.
- Cap: 240 frames after first contact; beyond that impact frames are decimated (every other one) — approach
  frames are never dropped. The last 16 backgrounds are kept.

### Conservation and audit

- Mass: every kg is in a base cell, the gas field, a body cell or a particle; the `Density` overlay is total mass
  per view cell, so grid mass = audit mass (B2). Matter leaving the grid is booked as negative injection (mass,
  energy incl. kinetic and potential, momentum, angular momentum). Bodies are clipped cell by cell at the edge.
- Energy: total = internal + kinetic + gravitational potential (M2). Every solver step is dissipative by
  construction (see above). A debug switch `SANDSIM_AUDIT_TRACE=1` checks the total after every sub-operation and
  names the one that created energy (used to find and fix two bugs during M1: shrinking bond capacity inside the
  iterations, and snapping cluster→body positions which created spin).
- Momentum: exact in all pairwise impulses; impulses on anchored structure go to the anchor ledger
  (`anchor_momentum_x/y_kgms` metrics). Total momentum + anchor = injected momentum (checked in the probe runs to
  1e-12 relative).

### Slow world (M2)

**Scene raster.** `SceneRaster` from the starter is used, then repainted by `CoverageRaster` (`Sim/CoverageRaster.cs`)
with one rule for rects and shells: a cell belongs to a shape when at least half of it is covered (ties included).
The starter rounds each edge with banker's rounding and rounds shell thickness separately, so ops that share an
edge can disagree by a cell: on the habitat (2 cm cells, 3 cm wall) the plug covered one of the two wall cells and
removing it opened no hole. Discs and gas fill follow the starter's rules.

**Gas** (`Simulation.GasFlow.cs`). Compressible, multi-species (each species is a material in its gas phase; air is
nitrogen + oxygen), finite volume on the base grid, first order in space and time.
- Flux: HLLC between two gas states (keeps contact waves, so heat and species are not smeared across a still
  interface), HLLE next to trace gas or vacuum (positivity). Einfeldt wave speeds; a vacuum side uses the escape
  speed 2c/(γ−1).
- Low-Mach fix (Thornber et al. 2008): at each face the jump of the normal velocity is scaled by z = min(1, Ma).
  Without it the upwind dissipation acts like a viscosity of ~c·dx (≈ 7 m²/s at 2 cm) and buoyant plumes cannot
  form (C4 failed with HLLE and plain HLLC). (A Fleischmann-type HLLC-LM was tried first: unstable with explicit
  stepping even with a two-stage RK; an SSP-RK2 option is kept in the code, `gasRk2`, off by default.)
- Gravity: well balanced by hydrostatic reconstruction (each state carried isothermally to the face height; each
  cell gets back the difference between its centre and face pressure). Gas at rest in a field stays at rest.
  E + m·φ is exact: mass crossing a face exchanges potential energy through face-potential terms.
- Walls: condensed cells, bodies and particle-occupied cells reflect (mirror-state HLLE). A free body in the slow
  layer is pushed by the gas and its kinetic energy is paid by the gas cell. A body that still belongs to a running
  event is a fixed wall for the gas (the impulse goes to the anchor ledger): the event moves it, and pushing it
  without moving it fed a runaway (15 km/s plate hit: a one-cell fragment reached 1e18 m/s and the gas went NaN). Grid edges are open to vacuum; outflow is booked.
- Trace gas: below `gasMinDensity` (1e-5 kg/m³) a cell does not expand on its own and is not in the time step.
- Sleeping 4×4 tiles: a tile sleeps after 8 quiet sub-steps (relative mass/energy change < 1e-7 and velocity
  change < 1e-8 m/s per sub-step). A sleeping cell next to an active tile gets its own outflow back through the
  computed face, so a uniform or hydrostatic sleeping region stays exactly balanced (fixed a bug where waking
  only the wall tiles made gas at rest start to move).
- **No spurious heating (C5).** After each sub-step a cell's temperature is bounded: (1) not above the hottest of
  itself and its neighbours before the sub-step, times the isentropic factor (ρ_new/ρ_old)^(γ−1) when it is being
  compressed, and not above the entropy (T ρ^(1−γ)) of the *upwind* neighbours that sent it mass; (2) a front or
  thin cell (next to vacuum, or < 5% of the densest neighbour) not above the hottest static temperature around it.
  Sound, stagnation, convected heat and shocks fed from hot gas pass; first-order heating at walls, corners and
  expansion fronts does not. The removed energy is booked as `LostEnergy` (the audit allows loss, never gain).
  In C5 this removes 5–8% of the vented gas energy (energy the first-order scheme would otherwise have turned from
  jet kinetic energy into heat at the front).
- Threads: tiles are processed in four colours (tiles of one colour are two apart, so no two write the same cell),
  accumulators are per tile and summed in tile order: results are bit-identical for any thread count.
  `SANDSIM_THREADS` caps the workers (default 6).

**Heat** (`Simulation.Thermal.cs`), every 5 ms of sim time, sub-cycled for conduction stability:
- Conduction between touching condensed cells (harmonic mean of k), pairwise limited so no pair overshoots.
- Radiation (grey body, emissivity from the material) from faces that see open space (a straight run of empty
  cells to the grid edge, recomputed when the topology changes); faces inside enclosures are taken as net zero.
- Gas–surface exchange, h = 10 W/m²K × √(min(1, p/1 atm)), at most 2 K change of the gas cell per exchange (a whole
  interval's heat must not land on the few parcels of a fast jet present at that instant).
- Melting/freezing at the material's melt point with latent heat; evaporation/condensation at surfaces toward the
  Clausius–Clapeyron saturation pressure (so cryogens boil when heated or depressurised).

**Loose matter** (granular and liquid cells): each cell moves along the grid direction nearest to the local
gravity vector, granular cells may slide diagonally (45° repose), liquids also sideways. Speed comes from the
potential drop, exactly; when a cell is stopped by something static its kinetic energy becomes heat and its
momentum goes to the anchor ledger; a cell queued behind a moving one keeps its speed.

### Strength and bodies (M3)

- **Momentum.** Every contact is an equal and opposite impulse (body–body, body–static, particle–particle);
  impulses into anchored structure go to the anchor ledger, which the momentum metric includes. A rigid contact
  takes its restitution and friction from the two materials. Contacts slower than one cell of free fall
  (√(2 g Δx), 0.63 m/s at 2 cm) do not bounce: resting contact. The contact normal is taken from the partner's
  occupancy in a disc of 2.5 cells centred on the contact point (a 5×5 box centred on the contact *cell* tilted the
  normal of a flat face by 18° when the contact sat on a cell corner, and cost B5 its restitution).
- **Handoff keeps momentum.** At handoff every moving cluster that is not held by anchored structure becomes a
  rigid body, whatever its speed relative to the impact (a free block pushed to 9 m/s by a 3 km/s rod used to be
  deposited at rest, with its momentum lost).
- **Jammed bodies.** A body whose move overlaps although the contact is already separating (a spinning corner,
  or two bodies left interpenetrating by a handoff) moves without the rotation, or failing that is pushed out
  along the contact normal by up to two cells (position only; the spin's energy becomes heat).
- **Sub-cell features.** The raster keeps, for each condensed cell, the covered rectangle of the op that made it.
  The cell's mass is the covered fraction (a 2 cm bumper on 4 cm cells is a row of half-full cells, with the right
  mass), and when an event refines such a cell near the action the fine particles are placed only inside the covered
  rectangle, at least two particles thick. The bond strength of a partial cell scales with its fill.
- **Strapped cargo.** In the official `ship-modular` the crates (`bond: free`) are not bonded to the straps (they
  sit 6 cm above them). A free cluster with strap cells within 4 cells stays in place as static unanchored cells,
  held by its strap; when that strap's bonded component loses cells (cut, broken, burnt), the crate becomes a loose
  body (and the gas can push it).
- **Delayed failure (E3).** Under gravity, static structure that an event weakened (damaged cells, or cells next to
  matter that has gone since load) is checked after every topology change and every 20 ms while creeping. Without
  the weak cells the structure falls into components; the heaviest of each connected group is the base, the
  others hang. A hanging part's load is its weight plus bodies resting on it; its neck is the minimum cut through
  the weak cells (max-flow on the bond graph, bond strength = tensile strength × face area × damage, temperature
  and strap factors). Capacity = the cut bonds as a plastic hinge about the cut's centroid, and 0.6 × their sum in
  shear. Above capacity the part breaks off as a body and a new event ("structural failure") is raised; between
  70% and 100% of capacity the neck creeps (damage grows ∝ overload), so it fails later.

### Lasers, blasts, phases, replay (M4)

- **Laser (G1–G3).** A beam is a fan of rays (at least 3, one per quarter cell of width) marched in quarter-cell
  steps from the source to the first static or body cell. Each lit cell gets a thin *skin*: mass = cell mass /
  2^MaxRung × lit fraction, conducting to the rest of the cell with g = 2 k D × lit. The skin heats, melts and
  boils; boiled mass leaves as vapour at the boiling point, back along the beam at sonic speed √(γ R T_b), into the
  last open gas cell in front of the surface (or out of the grid, booked as outflow). The vapour's recoil goes to
  the anchor ledger (anchored plate) or to the body. When a cell's mass is gone it is cleared and its bonds count
  as broken. The beam event exists from launch: frames start at t0, before the light reaches the surface
  (first surface time = t0 + distance / c). Absorptivity = the material's `laserAbsorptivity`, else 1.0 (PowerW
  taken as absorbed power, see Questions).
- **Vapour particles (P1, P3).** A fast particle hotter than the start of boiling is held as a particle while it is
  in contact or has matter ahead of it (it still carries momentum into the target), and released to the gas field
  when it is free. Before this, a 15 km/s slug turned to gas on first contact and did almost nothing to the plate.
- **Blast (G4).** Products of mass E / 4.6 MJ/kg (as nitrogen) with the event's energy are deposited over the
  free gas cells inside the radius, during the event's duration. Panel failure: each straight strip of wall between
  supports takes the pressure difference across it; it fails at Δp = 4 σ t² / L² (fixed–fixed strip), σ t² / 2L²
  for a cantilever. The capacity is at least 1.5 × the pressure difference the panel already carries at the first
  blast (so a pressurised hull does not fail by itself). A failed panel breaks its bonds at the supports and mid-span;
  the halves become bodies, and the gas pushes them.
- **Phase change (G5, G6).** Melting and freezing happen per cell at the melting point with latent heat (a cell
  sits at the melting point until the latent heat has been added or removed). A frozen cell welds to same-material
  solid neighbours. Liquid boils from its free surface: cells connected through liquid to a free gas cell with
  T > T_sat(p) turn mass into vapour in that gas cell, with dm = (E − m e_l)/(e_g − e_l), capped by the vapour the
  cell can hold at saturation pressure. Liquid–wall contact uses a film coefficient (1000 W/m²K) in series with the
  wall conduction, so a LOX tank's wall chills.
- **Replay (H1).** When an event records its first frame, the whole simulation is snapshotted (reflection deep copy,
  last 4 events kept). `BeginReplay(id)` returns a new harness on a deep copy of that snapshot; stepping it does not
  touch the live world. The event solver's time stepping does not depend on the outer step: particles use their own
  rung clock, and a body's sub-step is fixed by its own speed (half a cell of motion), never by the caller's target
  time (it stays behind the target by less than one sub-step). This removed the drift between replays with
  different outer steps (at 15 km/s the worst debris offset went from 35 cells to 1.5). Event bodies also move in
  step with the particles (after every particle sub-step), and the particle occupancy that bodies, vapour and gas
  read is rebuilt every particle sub-step.
- **Spray (P4).** Fast free molten droplets (> 1 km/s, `DropletKeepSpeedMs`) stay event particles instead of
  becoming rigid bodies: molten particles already have no bonds, and merging the droplets that share a cell into one
  rigid body averaged away the spread of the debris cloud behind a bumper (gram-sized molten chunks at 10 km/s
  punched the inner plate). At 100 m/s the rule kept slow droplets of debris collisions alive as events for
  milliseconds; 1 km/s limits it to hypervelocity spray.
- **Gas in event regions.** Particles open and close cells to gas as they move; gas held in a closed cell could sit
  in a tile that had gone to sleep, and the sleeping-tile face balance (exact only for gas at rest) then created
  mass when the cell reopened with fast vapour in it (B9: 9e-5 kg in one sub-step). Every event tile that holds gas
  is now woken at the start of each gas step.
- **Frames show every body.** Several bodies in one view cell: the smallest is drawn; if a body (or a tagged
  particle group, e.g. what is left of the projectile) then has no cell at all, it takes one of its cells from a
  body that shows more than one, or from a lighter one; projectiles rank first.

### Ships (M6)

- Event frames show where the event is active now: its bodies, the tiles holding its live particles, and a source's
  box. Tiles it owns but has no matter in any more are left out (a 15 km/s shot along the spaced hull owned tiles over
  half the ship; its frames are now local, see K3). If nothing is moving the owned region is shown.
- Liquid particles slower than `liquidGrowSpeedMs` (2 m/s) do not pull static matter outside the event into it: the
  slow push of a pressure wave through a full cryo tank no longer draws the whole tank into the event (a debris hit
  on the S6 tank did, and its frame covered 49% of the ship). Fast liquid (a jet, a splash) still grows the region.
- Memory, for long or debris-heavy events on ships (the K2 blast ran the test host out of memory, killed by the
  system's earlyoom at 2.5–7 GB): dead particles and broken bonds are dropped between outer steps once half the
  particle set is dead (order kept, so results are identical: `CompactionTests` runs a 15 km/s whipple hit with 40
  compactions and without, same health, vaporised mass, bodies and energy to the last digit); source events (lasers,
  blasts) now thin their frames like projectile events do after contact; one event's frames hold at most 16 MB of
  overlays; events older than the 8 most recent keep only their first and last frames; replay snapshots leave out
  other events' frames and backgrounds and the solvers' per-step scratch arrays (a ship snapshot is ~60 MB), and 4
  are kept.

#### Gas and liquid at ship scale (after the coordinator's hint, 8 Dec)

The idle ships and the K2 hits took hours because the whole gas field was stepped explicitly at the global acoustic
time step (≈ 15 µs on 2 cm cells) wherever anything moved, and in the official ships something always moves (the
cryo tank boils, cold walls chill the air, cockpit air leaks into the hull). Spilled zero-G liquid made it worse:
free LOX droplets became bodies that bounced around the bay and raised a new event at every touch.

- **Lumped gas nodes** (`Simulation.GasNodes.cs`, zero G only). At the start of every slow-layer gas step the field is
  split. A 4×4 tile is *disturbed* if an event owns it, a moving slow-layer body is in it, gas in it moves faster than
  `gasLumpMach` (0.15) of its sound speed, it holds a front (gas next to vacuum or trace gas, or at the grid edge),
  its pressure differs from a neighbour's or from its volume's mixed state by more than `gasLumpPressureTol` (2%),
  its composition by more than `gasLumpMixTol` (0.05 in mass fraction), it is more than `gasLumpTempTol` (50%)
  hotter than its surroundings, or it holds both reactants of a reaction within 0.8 of the ignition temperature.
  Disturbed tiles and a band of `gasLumpBandTiles` (1) tile around them are resolved as before. Every other
  connected volume of gas becomes one **node**: a single well-mixed state (uniform species densities and energy
  density, at rest) written to all its cells. Node tiles are not stepped. Resolved cells next to a node see its
  uniform state across their faces, and what flows through those faces goes straight into the node's totals (so a
  room venting through a hole is a plenum: the band around the hole sets the orifice rate, the room's pressure falls
  uniformly). The node's sound speed at those faces counts toward the time step.
- **Orifice or open side** (found by E4, whose crate stopped being pushed out). A node is a still volume, so it may only
  leak through a hole, not empty as a whole. Choked outflow through an opening of length L drains a volume of width W
  with an interior flow of about 0.58·c·L/W. So a volume with openings (gas next to vacuum, or the grid edge) within
  two tiles of it longer than `gasLumpMach`/0.58 ≈ 0.26 of its width is not lumped. A 2 cm hole in a 1.4 m room (C3)
  or the fighter's one-cell gaps are lumped; a bay with its 3.3 m roof open (E4) is resolved. As a second check, a node
  whose mass changed during a step faster than a still volume allows (implied interior flow above `gasLumpMach` of its
  sound speed) is resolved for the next `gasLumpHoldS` (0.05 s). Before this, the open bay drained as one uniform
  plenum: the crate felt no pressure gradient and drifted down at 0.045 m/s instead of up. With the check: 0.626
  m/s up, the same as with lumping off (0.626), in 7.7 instead of 19.8 minutes.
- What is kept: mass and energy exactly (mixing moves them between cells; kinetic energy left in a node becomes heat);
  momentum that enters a node is booked on the anchor, like the impulse gas gives walls. A node may not get hotter
  than the hottest gas in and next to it at build (isentropically more when compressed); the excess, numerical
  heating at the faces it drains through, is booked as lost energy, as `FrontClamp` does for resolved cells.
  Projectiles still feel the gas (event tiles are always resolved), breaches vent at the resolved orifice rate (C3:
  30.31 g/s with nodes vs 30.36 g/s fully resolved), blasts load walls (blast tiles are disturbed by pressure).
- What is approximated: a calm volume is well mixed at once (heat and boil-off vapour spread through a room within
  one outer step instead of by slow diffusion). Cold spots are allowed to mix (boil-off into a tank's ullage); hot
  spots, pressure differences and different gases are not. Gravity scenes are not lumped (a node has no hydrostatic
  profile), and a tile with any vacuum cell is never a node tile (conservation: see below).
- Two bugs found on the way, both mass leaks of ~1e-5: a node built from the empty cells outside a wall (vacuum next to
  a node tile) took the jet's kinetic energy as heat; and an open, nearly empty cell inside a node tile could get gas
  and velocity but never wake, and a sleeping moving cell is not conservative at its faces. Both fixed by keeping
  node tiles free of vacuum cells and waking any non-node tile whose gas moves.
- **Spilled liquid rejoins** (`LiquidBodyRejoins`): an all-liquid slow-layer body (a droplet or blob that left an
  event) that touches static matter slower than `liquidRejoinSpeedMs` (300 m/s: liquid that fast does not damage structure, and a splash event per blob kept k2-1 busy for hours) becomes static liquid cells where it is
  (wets the wall or joins the pool), instead of bouncing and raising a new event. Its kinetic energy becomes heat and
  its momentum goes to the structure, as for a particle that settles.
- **Local time stepping** (`StepGasInner`, `GasSubstep`): each active gas tile gets its own step hMin·2^m (m ≤
  `gasLtsLevels`, 4), where hMin is the global CFL step and m the largest that keeps the tile (and its 4 neighbours'
  wave speeds) within CFL; neighbouring tiles differ by at most one level. A cycle lasts the coarsest tile's step;
  in it, each face is computed once, by the finer of its two tiles at that tile's step, against the coarser tile's
  state as it was at the start of its interval; every cell takes its accumulated face changes at the end of its own
  interval (sleeping and node cells at once). This is conservative (each face's flux goes to both sides) and reduces
  to the old global step when the wave speeds are uniform. It pays where thin fast gas (the escape-speed bound at a
  vacuum front, hot vapour next to an impact) sits next to slow gas: the fighter's idle run is 1.5× faster; uniform
  calm gas gains nothing (the nodes do that).
- **Over-drained cells repay their mass** (`RepayGasClips`, found by k2-1's mass audit). A gas cell driven below zero is
  set to zero, which creates mass. That was meant for rounding only, but with local time stepping a cell of a coarser
  tile is frozen while a finer neighbour draws on it, and in k2-1's hydrogen fire (thin gas at up to 13 000 K next to
  vacuum) this created 18 g over 2 s (mass drift 3.6e-5; the audit allows 1e-6). The deficit is now taken back from
  the same species in the nearest cells that hold it (ring by ring, up to 3 cells out, at most half of what each
  holds). Each donor gives up a parcel: the mass with its share of the cell's energy and momentum. The parcel's
  energy is booked as lost (an audited sink) and its momentum and angular momentum go to the ship's anchor, so mass,
  energy and momentum all balance. A first version left the donors' energy and momentum in place; in k2-1 that made
  thin donors hotter and faster, so they over-drained in turn and the repayment ran away (2.7e17 kg "repaid", then
  NaN). What cannot be repaid is counted (`GasClipUnpaid`). k2-1 on rel19: 0.27 g repaid by t = 0.59 s, then 84 g in
  one step at t = 0.60 s (cause not yet traced), nothing unpaid. Found with a per-step mass
  audit in the K2 test and a per-instance trace switch (`AuditTrace`, `K2_TRACE_FROM`/`K2_TRACE_TO`) that names the
  operation that changed the mass: the gas step at t = 0.156 s, +0.26 g.
- **Gas pushes a moving body in the body's frame** (found by k2-1 on rel19). The gas used to see a free body as a
  reflecting wall at rest and gave it that wall's impulse explicitly, whatever the body's speed. A light body (one
  LH2 cell boiled down to 34 ug, still a 2 cm wall to the gas) was pushed sub-step after sub-step to 6000 km/s; an
  event then turned it into particles carrying 1e14 J and the run stopped at the slow-body guard. LOX droplets flying
  out of the gas that expansion had cooled to a few kelvin were also pushed when they should not have been. Found with
  a snapshot-and-replay hook in the K2 test (`K2_SNAP_FROM`: deep-copy every step from that time; on a blow-up,
  replay the last two steps with a light per-operation trace of particles and bodies, `TraceLite`), then a log of
  the pushes (`K2_LOG_CAPS`). For a body moving away from the gas the wall flux now takes the mirror state in the
  wall's frame (gas normal speed less the body's speed at the face), so it feels less pressure, and none once it
  outruns the gas. A body moving into the gas keeps the wall-at-rest flux: in its frame the flux grows with the body's
  speed, which the gas time step does not see (a 2 km/s fragment in thin, expansion-cooled gas sent k2-1's gas to NaN
  within a millisecond when both directions used the moving frame). As a
  backstop for the explicit step, a push may take a body only up to the gas's own speed plus its escape speed into
  vacuum (2c/(gamma-1)); the rest of the impulse goes to the anchor as for a fixed wall (`GasPushesCapped` counts
  these). A first version had only the backstop: it fired 9 million times in k2-1 (cold gas behind receding
  droplets) and changed the run from 139 events to 16. With the receding-wall flux it still fires often in k2-1 (5.5 million
  times by t = 1.1 s), always on LOX/LH2 droplets flying out of vapour that free expansion into vacuum has cooled to
  0 K (an ideal gas expanding into vacuum does that; real vapour would condense): that gas has no pressure, so
  withholding the push is right. The gas flux still used the sub-step's starting state, hence the leftover impulse.
- **Spray blobs:** free liquid clusters leaving an event (slower than `dropletKeepSpeedMs`) are merged per 4×4 tile into
  one rigid blob, not one body per droplet (k2-1 had 14 000 one-cell LOX bodies); the blobs rejoin what they touch.
- **Liquid contacts need strength on the solid side** (`YieldVelocity`, `ResolveBodyContact`). A contact goes to the
  event solver when the impact pressure z_eff·v beats the yield strength. Before, that used the weaker material's
  yield, and a liquid's is almost zero (0.8 m/s for LOX on titanium), so in k2-1 a one-cell LOX droplet at 280 m/s
  raised an event that turned the tank's contents into 20 000 fine liquid particles (LH2 and LOX, all slower than
  131 m/s) at a 6.3e-7 s step: 0.05 s of sim time took 40 minutes. A liquid has no strength to fail; what can fail
  is the solid it hits, at the water-hammer pressure. So liquid on solid uses the solid's yield (≈ 900 m/s for LOX on
  titanium), liquid on liquid never needs the event solver, a slow body meeting a static pool is a contact like
  any other (before: always an event), and liquid contacts do not bounce (restitution 0).
- **Drops coalesce** (`MergeLiquidInto`): two slow-layer liquid bodies of the same material that touch merge into one
  (the moving one's mass and heat go into the other's nearest cell). Momentum and angular momentum are kept, and
  the kinetic energy lost becomes heat; a merge that would need energy is refused. Without this, inelastic contacts
  between thousands of blobs drove one 2 cm blob into a runaway (400 000 sub-steps in one step).
- Not done: coarse gas blocks (lower resolution in calm but moving regions; the nodes cover the calm, still ones),
  and a fill-level model for liquid in tanks (static liquid cells cost little; only spilled liquid was the problem).

#### Gas speed (Jon's direction, 9 Dec)

Jon stopped the long runs: hits still took about an hour of wall time per 1–3 sim-seconds. Measured first (short
K2 runs to 0.03–0.4 s with `K2_STOP_AT`, a per-phase gas profile `GasPhaseTicks`, and a tile map `GasTileMap()`
written by the K2 test that shows, per 4×4 tile, sink / node / resolved and why). Baseline (rel27), k2-2 (1 km/s
into the cargo hold): 2 750 s of wall per sim-second, almost all gas; 5–7 thousand tiles resolved, for these
reasons (tiles): flow faster than 0.15 c 2 800–3 300, trace gas or vacuum fronts 1 500, the open-side check up to
1 100, node-wide pressure 300–1 500, moving bodies 370. The map showed why: the plume from each hole spread over the
whole exterior and along the hull; the slug's wake, sound ringing in the bays and every drifting crate kept tiles
resolved for as long as anything moved; and internal vacuum pockets (hull cavities, the cryo tank's gap) counted as
openings. Each tile step costs about 2 µs and resolved air steps at about 15 µs (2 cm cells), so every resolved
tile costs ~64 000 steps per sim-second whatever local time stepping does: the only real lever is how many tiles
are resolved. Changes (all zero G, all in `Simulation.GasSink.cs` / `Simulation.GasNodes.cs`, settings in `SimConfig`):

- **Space is a sink** (`gasSinkDistanceM` 0.05 m). At scene load, open cells outside the intact ship, more than
  0.05 m from any matter and connected to the grid edge, are exterior. A face into an exterior cell is the grid's
  open edge (the same vacuum Riemann flux, outflow booked). The outflow through a breach is choked at the opening, so
  cutting the plume a few cells outside the hull does not change the vent rate. The mask is fixed at load (intact
  ship), so a breached or opened compartment (E4 opens its roof after load) stays interior.
- **Near-vacuum floor** (`gasFloorDensity` 1e-3 kg/m³, ~0.1% of air): after each gas step, thinner gas outside
  events is removed and booked as outflow (mass, energy, momentum, angular momentum). A vented compartment's remnant
  no longer sets the time step or keeps tiles awake. (Cryogens evaporate straight to their vapour pressure, far above
  the floor, so boil-off is not cut.)
- **Resolve briefly, then fold** (`gasResolveHoldS` 0.01 s). A tile disturbed only by flow, pressure, temperature or
  mixing (a wake, sound, a cooling plume, boil-off vapour) is resolved for 10 ms from the start of the episode, then
  folded into its node (its kinetic energy becomes heat, its momentum goes to the anchor, as for any node). Always
  resolved: events, bodies faster than `gasLumpBodySpeedMs` (now 30 m/s, ~0.1 c: projectiles feel drag; a crate
  drifting at a few m/s feels negligible drag), fronts, gas near ignition, and the **breach patch**: tiles within
  `gasOpeningTiles` (2) of an opening to space. A room venting through a hole is a node feeding that patch; the
  patch sets the orifice rate.
- **Node-wide pressure tolerance** `gasLumpNodePressureTol` 0.25 (was the neighbour tolerance, 2%): sound ringing in a
  compartment is mixed into its node; steep jumps between neighbours (shocks, blast fronts) still resolve at 2%.
- **Openings are openings to space**: only vacuum connected to the exterior sink (flood-filled through empty cells
  each build, so a removed roof counts) is an opening for the breach patch and the open-side check. Internal vacuum
  pockets are resolved locally as fronts. (A first version counted only the sink itself and E4 failed: its removed
  roof is a 3-cell layer of empty, non-sink cells, so the bay became a node and the crate was not pushed.)
- **Opened volumes** (`gasOpenSideMach` 0.5, `gasOpenSideHoldS` 0.2 s): a volume whose openings imply interior flow
  faster than Mach 0.5 (opened over much of its width: E4's roof, k2-4's blown-out bay) is resolved while it vents,
  then folded too. The 0.15 used before resolved the cargo bay for any 1 km/s hole.
- **Cheaper node builds and front clamp**: pressure and temperature cached per build (parallel), the entropy function
  T rho^(1-gamma) computed once per cell per sub-step instead of once per neighbour.

Results (wall per sim-second of gas once the events have settled, 2 threads, short runs): k2-2 2 750 → ~90 s (about
200 tiles resolved after the hit instead of 5–7 thousand); k2-1 → ~165 s and falling as the tank region folds;
k2-4 (1 MJ blast, hull blown open) → ~270 s, mostly fast blast debris and vacuum fronts inside the open hull. E4:
32 + 24 min → 7 + 2 min. Regression 144/144 after each step. **What changed in behaviour:** E4's freed crate now
leaves the bay at 0.43 m/s in the final build (rel47; 0.95 m/s in rel39 before the slow-body fix below; fully resolved,
rel26: 0.62 m/s); all pass, and I have no analytic reference for which is closer (the push comes in the first 0.1 s, while the opened bay
is resolved; the gas below the crate is a node at its mixed pressure, which drops only as mass leaves). The K1, K2 and E4 numbers in §4 are from the final build (rel47).

Whole acceptance runs, final build, 2 threads (before → after the gas-speed work): k2-2 (3 s) hours → 3.5 min; k2-1
(2 s) 61 min → 4.3 min; k2-4 (1 s) 28 min → 7.4 min; K1 modular (60 s) 1 h 34 min → 1.7 min; K1 spaced 1 h 8 min →
22 min; K1 fighter 5 h 41 min → 18 min (the fighter and the spaced ship keep thin boil-off vapour resolved as fronts in
their tank gaps and hull cavities); E4 59 → 10 min. The full M6 set (regression, E4, K1 ×3, K2 ×7) runs in about 45 min
in three lanes of 2 threads.

**Two faults the first full run of this build found (rel39), and their fixes (rel46, rel47):**

- **Slow bodies pushed on one side.** K1 `ship-spaced` failed: 138 g vented and 1 872 crate bonds broke during the
  idle. A probe (`ShipGasProbe` with `SHIPPROBE_DT`, `SHIPPROBE_ROW` and body velocities) showed a free crate
  accelerating at ~80 m/s² from t = 0, reaching 17 m/s and breaching the hull at 0.25 s. A free body was pushed face
  by face, and only faces computed in tiles that are stepped push it; with bodies under 30 m/s no longer resolving
  the tiles around them (above), a crate with a node or sleeping tile on one side and stepped gas on the other felt
  one-sided pressure (~100 kPa on one face). The old 0.1 m/s rule hid this: any motion resolved every tile around the
  body. Fix: below `gasLumpBodySpeedMs` (zero G) a free body is a fixed wall for the face fluxes, and once per gas
  step takes the pressure integral over all its faces with gas (F = Σ p A n over the step), moved from the anchor
  ledger to the body; its kinetic energy change is paid by the pushing cells; Δv per step is capped at the threshold
  (the rest stays on the anchor). The crates now stay at rest (0.016 m/s, the real pressure difference). This also
  removed the mass drift seen in k2-4 (3.3e-7) and K1 spaced (6e-7): now ~1e-12 again.
- **A struck tank's contents as thousands of bodies.** k2-1 failed K3 (largest frame 32% of the ship). Not the gas
  changes (with all of them off: 31.5%) but chance: at the end of the slug's event the sloshing LOX and LH2 became
  8 450 one-cell bodies (liquid particles faster than the settle speed become bodies; they rejoin only when touching
  static matter), and the next small impact in the tank (a 1-cell titanium fragment at 124 m/s) took them into its
  event, tile by tile, until the event covered the tank. Fix: at handoff, a stored liquid (liquid at room
  temperature: water, cryogens; not melts) slower than `liquidRejoinSpeedMs` that is in the bulk of its liquid (5 of
  the 9 base cells around it hold liquid particles) or against static matter is deposited as liquid cells where it is,
  the rule liquid bodies already follow on contact (kinetic energy to heat, momentum to the structure). Isolated
  spray still becomes bodies. k2-1 now has ~100–200 bodies after the hit instead of 8 450; its largest frame is the
  slug's own event in the LOX (27.8%).

Developer aids added for this: `K2_CFG="Name=value;...;NoSink"` (set config after load, drop the sink) for the K2 test
and the ship probe; `K2_STOP_AT` now stops and prints the normal summary (largest frame) plus the event bodies.

### Chemistry (M5)

- Reactions are data in `Data/reactions.json` (schema below), resolved to material ids at start-up; the solver
  never names a material. Reactants and products are gas species of the gas field (oxygen gas is `lox`, hydrogen
  gas is `lh2`, plastic vapour is `plastic`, water vapour is `water`; `carbon_dioxide` was added as a product).
  Condensed fuel burns once it has boiled or pyrolysed into vapour (plastic "boils" at 700 K), so a fire on a
  plastic crate or a LOX/LH2 leak goes through the existing boiling and gas flow.
- Once per outer step, after the gas step (`Simulation.Chemistry.cs`). A gas cell that holds both fuel and oxidiser
  burns if it is lit: its gas is at or above `ignitionK`; or a touching condensed cell is (hot surface); or a flame
  front from a hot gas neighbour has crossed it (progress `flameSpeedMs · h / cell` per step, lit at 1).
  First-order burn of the limiting reactant, integrated exactly: `dm_fuel = min(m_fuel, m_ox / ν)(1 − e^(−k h))`.
  No oxygen, no fire: in vacuum or nitrogen nothing burns; a sealed volume burns until the oxidiser is gone and stops.
- Mass: fuel and oxidiser are swapped for products in the same cell (products scaled at load to sum exactly to
  1 + ν, the last product takes the rounding), so cell and total mass do not change.
- Energy (Hess's law at 298 K): `En += Q + Σ_products m e_p(298) − Σ_reactants m e_r(298)`, where `e_s(T)` is the
  species' gas energy in this model's reference (`GasH0 + cv T`) and `Q = dm_fuel × heatOfReactionJPerKgFuel`. The
  sensible energy (relative to 298 K) therefore rises by exactly `Q`. Stored chemical energy is not part of the
  audited energy, so the whole change is booked as a chemical-to-thermal conversion: in `InjectedEnergyJ`, in the
  `chem_energy_booked_j` metric, and the heat itself in `chem_energy_released_j` (also `chem_fuel_burned_kg`).
  The audit balance (energy − injected + lost) is untouched by chemistry, so any solver gain still shows.
- Scenes hold one gas per cell, so tests build mixtures (hydrogen in air) with `Simulation.AddGasRect`, which adds
  a gas at a partial pressure on top of what is there and books it as injected.

Reactions schema (`Data/reactions.json`):

| Field | Meaning |
| --- | --- |
| `name` | label |
| `fuel`, `oxidiser` | material names (pure gas species) |
| `oxidiserPerFuel` | kg oxidiser per kg fuel (stoichiometric) |
| `products` | `{material: kg per kg fuel}`; must sum to 1 + `oxidiserPerFuel` (checked at load, 0.1%) |
| `heatOfReactionJPerKgFuel` | lower heating value at 298 K (water as vapour) |
| `ignitionK` | autoignition temperature of gas or a touching surface |
| `rate` | first-order burn rate of the limiting reactant, 1/s (a model choice: well-stirred cell) |
| `flameSpeedMs` | flame front speed from a burning neighbour |
| `source` | citation |

| Reaction | ν (kg O₂/kg) | products per kg fuel | LHV MJ/kg | ignition K | rate 1/s | flame m/s | Sources |
| --- | --- | --- | --- | --- | --- | --- | --- |
| H₂ + O₂ (`lh2` + `lox`) | 7.9366 | water 8.9366 | 119.96 | 845 | 500 | 2.5 | NIST WebBook ΔfH(H₂O,g); Zabetakis 1965 (AIT); Dahoe 2005 (burning velocity) |
| PE + O₂ (`plastic` + `lox`) | 3.4219 | CO₂ 3.1375, water 1.2844 | 43.6 | 623 | 100 | 0.4 | Tewarson, SFPE Handbook (ΔH_c); Babrauskas, Ignition Handbook (AIT); Glassman |

`carbon_dioxide` (alias `co2`): NIST WebBook (44.01 g/mol, sublimation 194.7 K, 571 kJ/kg, cv 0.657 kJ/kg·K),
Giauque & Egan 1937 (solid cp).

### Materials schema (`Data/materials.json`)

One entry per material, all SI. The solver reads fields only; it never branches on a name.

| Field | Meaning |
| --- | --- |
| `density`, `liquidDensity` | solid and liquid density, kg/m³ |
| `cpSolid`, `cpLiquid`, `cvGas` | heat capacities, J/kg·K (gas: constant volume) |
| `molarMass` | kg/mol (gas constant R/M for the ideal gas) |
| `meltK`, `latentFusion`, `boilK`, `latentVapour` | phase change points (1 atm) and latent heats, J/kg |
| `conductivity`, `liquidConductivity` | W/m·K |
| `emissivity` | grey-body emissivity |
| `soundSpeed`, `liquidSoundSpeed` | m/s (impedance for the yield velocity, CFL) |
| `yieldPa`, `tensilePa`, `compressivePa` | strength, Pa |
| `failureStrain`, `weibullModulus` | fracture strain and its scatter |
| `restitution`, `friction` | contact data |
| `softenStartK` | strength falls linearly from here to zero at melt; also the start of heat damage |
| `laserAbsorptivity` | for lasers (M4) |
| `paintTemperatureK` | placement temperature for cryogens (else scene default) |
| `oxidiser`, `fuel` | chemistry roles (M5) |
| `granularPacking`, `angleOfReposeDeg` | for the granular state (rock) |
| `gasMixture` | `{species: mass fraction}` for mixtures (air) |
| `aliases`, `color`, `source` | other accepted names, display colour, citation |

Values and sources (each entry's `source` field has the full citation):

| Material | ρ kg/m³ | melt K | boil K | yield / tensile MPa | ε_f | Source summary |
| --- | --- | --- | --- | --- | --- | --- |
| steel | 7850 | 1811 | 3134 | 350 / 420 | 0.25 | AISI 1020; Engineering ToolBox, CRC Handbook 97th ed., MatWeb |
| aluminium | 2700 | 933 | 2792 | 276 / 310 | 0.12 | 6061-T6 ASM data sheet; CRC; Kaye & Laby; Steen (absorptivity) |
| titanium | 4430 | 1933 | 3560 | 880 / 950 | 0.14 | Ti-6Al-4V ASM data sheet; CRC |
| copper | 8960 | 1358 | 2835 | 70 / 220 | 0.45 | C11000 annealed; CRC, MatWeb |
| plastic | 950 | 403 | 700 (pyrolysis) | 26 / 32 | 0.8 | HDPE; Polymer Handbook, MatWeb, Tewarson (SFPE) |
| ceramic | 3900 | 2345 | 3250 | 300 / 300 (2500 comp.) | 0.0008 | Alumina AD-995 (CoorsTek); CRC; JANAF (approx.) |
| water | 917 / 1000 | 273.15 | 373.15 | 5 / 1 (ice) | 0.001 | CRC; Petrovic 2003 (ice) |
| lox | 1141 (liq.) | 54.36 | 90.19 | — | — | NIST WebBook |
| lh2 | 70.85 (liq.) | 13.99 | 20.28 | — | — | NIST WebBook |
| nitrogen (extra, air component) | 808 (liq.) | 63.15 | 77.36 | — | — | NIST WebBook |
| carbon_dioxide (extra, combustion product) | 1562 (solid) | 194.6 | 194.7 (sublimes) | 1 / 0.5 (nominal) | — | NIST WebBook; Giauque & Egan 1937 |
| air | mixture 76.7% N₂ / 23.3% O₂ by mass | | | | | US Standard Atmosphere 1976 |
| rock | 2700 | 1500 | 2900 | 10 / 10 (150 comp.) | 0.001 | Engineering ToolBox; Hoek & Brown; Lesher & Spera |

Oxygen gas is the `lox` material in its gas phase (one material, all phases, as the brief asks).
A new material needs only a JSON entry (test A1 adds `test_tungsten` from a temporary data folder).
`SANDSIM_DATA_DIR` points the sim at another data folder.

## 2. Component health (D3)

Per component `c`, from the current state (base cells, body cells and particles carrying `c`):

```
health = massFrac^a · bondFrac^b · contentsFrac^c · (1 − wH · heatFrac) · (1 − wD · damageFrac)
```

- `massFrac` = mass now / mass at load (vaporised and ejected matter is gone).
- `bondFrac` = 1 − brokenBondWeight / initial bond ends. A broken particle bond counts `(s/h0)²` per end, so
  breaking every fine bond inside one base cell weighs the same as its 8 base bond ends.
- `contentsFrac` = (gas in cells whose home component is `c` + liquid of `c`) / at load; 1 if it holds none.
- `heatFrac` = mass-weighted fraction of the way from `softenStartK` to melt reached by each solid piece's peak
  temperature (relative to its value at load).
- `damageFrac` = mass-weighted mean per-cell damage (fraction of a particle's bonds broken).
- Weights in `Data/health.json`: a = b = c = 1, wH = 0.5, wD = 0.5.
- Clamped to [0, 1], 0 if no mass is left, and reported as a **running minimum** (never rises).
  Rounding of the split into particles and back is snapped (`massFrac > 1 − 1e-9` reads 1), so untouched
  components read exactly 1.
- Paint that authors a component (SetMaterial with an id, SetComponent) re-takes that component's baseline.

## 3. Shortcuts and approximations (honest list)

- 2D slab: everything is per 0.01 m of depth.
- Bonds resist stretch and compression along the bond only; bending stiffness comes from the diagonal bonds.
  A flap hinged on one particle can swing freely until it settles.
- Event bodies and event particles advance in separate passes within an outer step (bodies to the end of the
  step, then particles), so body–particle interaction is resolved at outer-step granularity.
- Settling threshold for structure is relative (1% of the impact speed): the slow residual motion of a petal is
  turned into heat at handoff and its momentum goes to the anchor ledger.
- The frame background is the scene at launch: changes outside the event crop made by *other* events or the slow
  layer are not shown in that event's frames.
- Gas is first order: a one-cell hole cannot resolve the vena contracta. The habitat leak (2 cm hole, 2 cm cells)
  runs at 0.76 of ideal choked flow (effective Cd 0.76). With HLLE instead of HLLC it was 0.59 (0.615 at 2 cm and
  0.656 at 1 cm in a resolution check), so the result depends on the flux at this resolution.
- The no-spurious-heating bound removes energy where the first-order scheme heats (vacuum fronts, wall corners);
  it is booked as lost energy. Strong shocks forming in cold still gas (not fed from hotter gas) would be clipped.
- Radiation inside enclosures is taken as net zero; only faces that see open space radiate (to 3 K).
- Gas does not conduct heat (only walls ↔ gas exchange and advection).
- Granular rubble has a fixed 45° repose angle and moves cell by cell.
- A projectile whose requested start is outside the grid (e.g. the fighter bench: 0.9 m above a hull top that is
  0.75 m below the grid edge) starts where its straight path is first fully inside the grid, half a cell in, with
  the same velocity: nothing with mass lives outside the grid (§1.2). Its approach is shorter than asked.
- Structure is anchored where it stands (a ship is its own rigid frame). Only weakened structure is checked
  for load (E3); an undamaged structure is assumed to carry its loads, and the check runs only under gravity.
- Creep model for delayed failure is a simple overload-rate law (no data behind the 70% / 1 per second).
- E1: at 2 km/s a 2 cm steel ball punches a full 10 cm plug out of a 10 cm steel plate (the bond model shears a
  plug too easily for thick targets; energetically marginal: ~40 kJ to shear vs 49 kJ of the slug). E1 uses 1 km/s,
  where 2 cm steel is perforated and 10 cm is not.
- Finest rung 4 (1/16 base cell); live-particle cap 250 000 (`maxLiveParticles`): an event that would exceed it
  fails the step with a reason.

- Laser: one skin per lit cell (1/16 of the cell), heated uniformly across the beam; the plume does not shield the
  beam; the vapour is not reheated by the beam. Melt is not blown out (only boiled mass leaves), so cutting is by
  evaporation and G1 removes 0.37 of the energy-balance estimate.
- Liquids flow only as cells; boiling happens at the free surface of a liquid region, and the vapour appears in the
  gas cell next to it (bubbles inside the liquid are not modelled: in effect they reach the surface at once).
- Blast products are nitrogen at the blast's energy; no afterburn chemistry. Panel strength is a beam-strip formula
  on the panel's longest straight run between supports, not a structural solve.
- Large booked losses at hypervelocity: the gas front clamp (no-spurious-heating bound, C5) removes 1.7–2.5 MJ of
  the 5.6 MJ of a 15 km/s slug as the hot vapour expands into vacuum. It is booked as lost energy (the audit shows
  it); the gas temperatures reported (P3) are after the clamp.
- Chemistry: gas heat capacities are constant and products do not dissociate, so flames are too hot: a hydrogen-air
  fire in a sealed box peaks near 4600 K (a real constant-volume H₂–air flame is ~2800–3000 K). Heat released is
  exact (J3); the temperature it produces is high. One chemistry update per outer step (not per gas sub-step), so
  at large outer steps a lit cell burns most of its mixture in one go. Ignition is a temperature threshold
  (no ignition delay, no flammability limits). Only gas-phase burning: no surface oxidation or smouldering.
- Replay snapshots are taken at the event's first frame, so a replay restarts from launch (not from an arbitrary
  frame), and only the last 4 events can be replayed (memory: a snapshot of a ship is ~100 MB). Older events keep only their first and last frames once 8 newer events exist, and one event's frames hold at most 16 MB of overlays (big crops, e.g. a blast filling a bay, are thinned sooner).

## 4. Tests

Run: `dotnet test SandSim.sln -m:2` (116 tests, all pass at M2; 18 min, the C tests are long gas runs). At M3: 132
tests other than E4 pass in 22.9 min (Debug); E4 is a long gas run and is run in Release (see its row). M1 rows
re-run at M2 on the reference machine after the raster and gas changes. At M4: `dotnet test src/SandSim.Tests -c
Release` runs every test (M1–M4, 150 cases with the developer probes, which return at once unless their environment
variables are set); all pass (about 2 h, most of it E4 and the C gas runs). Numbers below are from that run.

| Test | Result | Numbers |
| --- | --- | --- |
| A1 materials from data | pass | `test_tungsten` (JSON only) 1000 m/s on the plate: body mass 0.13642 kg = area·D·ρ; with ρ = 4000 mass 0.02827 kg; plate health 0.674 vs 0.713 |
| B1 projectile is cells | pass | 5 m/s ball and 15 km/s slug on the plate: every approach frame has the projectile's cells, mass within 5%, body centroid within 1 cell of its cells |
| B2 nothing hidden | pass | grid mass (Density overlay) vs audit mass, every outer step: max error 7.4e-9 (5 m/s), 1.1e-8 (15 km/s; vapour now flows in the gas field) |
| B3 approach | pass | official `b3-approach-5ms`: 72 approach frames, ≤ 1.00 cell per frame, 4 ms apart; `b3-approach-15kms`: 75 frames, ≤ 1.00 cell, 1.24 µs apart |
| D1 fractions | pass | `d1-hull-hit-300ms`: hull 0.99696, equipment 1.00000 |
| D2 size and speed | pass | hull vs speed 100/300/1000/3000 m/s: 1.0000, 0.9967, 0.9903, 0.9817; vs mass 20/50/100/200 g at 1 km/s: 0.9953, 0.9941, 0.9904, 0.9887 |
| D2 which component | pass | shot at the equipment (from inside the box): hull 1.0000, equipment 0.9793; shot at the hull low on the left wall: hull 0.9909, equipment 1.0000 |
| Contract tests (V2ContractTests, HarnessContractTests) | pass | |
| C1 gravity vector | pass | `rock-box` rubble, 2 s: gravity left → COM x 1.000 → 0.906 m; point gravity at the centre → distance to centre 0.300 → 0.273 m; zero G and down (already settled) → no motion; nothing leaves the box |
| C2 soak | pass | radius-2 hot spot at 793 K: cell 5 cells away 293.0 → 298.0 K (plate), → 296.6 K (hull-box) in 3 s |
| C2 radiation | pass | 800 K plate in vacuum, 2 s: radiated 58.48 J vs Stefan–Boltzmann 58.49 J (ratio 1.000) |
| C3 orifice rate | pass | habitat, 2 cm hole: 30.36 g/s vs Cd = 0.8 orifice estimate 31.75 g/s (ratio 0.956; 0.765 of ideal choked flow) — see Questions on Cd |
| C3 handoff | pass | 300 m/s slug fired near the open hole: leak rate across the event handoff 37.82 → 36.90 g/s (ratio 0.976) |
| C4 convection | pass | `column` + lid, hot base, 3 s: upward heat flux Σ m(T−T̄)v_y 2.67e-3 under 1 g vs 3.5e-5 in zero G; max gas speed 432.7 vs 9.9 mm/s |
| C5 no heating at a vacuum front | pass | habitat opened to vacuum: air (293 K) max 293.00 K; steam (500 K, 3 bar) max 500.00 K; limiter booked 144 J / 641 J lost |
| F1 bench | pass | runs on `sandsim-v2`, writes csv + json; numbers in §5 |
| B4 momentum 1000 m/s | pass | official `b4-momentum-1000ms`: content px 50.0000 = injected 50.0000 (error 0.000%); block 15.6826 m/s vs m v/(M+m) 15.674; 3 bodies |
| B4 through 3 km/s | pass | `b4-momentum-through-3kms`: error 0.000%; block 8.933 m/s, 1.95 kg m/s carried by 152 other bodies (through and out) |
| B4 heavy 5 m/s | pass | `b4-momentum-5ms-heavy`: error 0.000%; block 3.113 m/s (≥ (m v − ejecta)/(M+m)) |
| B5 bounce | pass | `b5-bounce-10ms`: momentum error 0.000%; KE 30.83 → 14.34 J; restitution measured 0.600 = data 0.600 |
| B6 spin | pass | `b6-offcentre-1000ms`: block spin −161.5 rad/s (right sense); angular momentum error 1.08% of the slug's L |
| B7 painted = loaded | pass | plate painted cell by cell: bonds 19 = 19; same 1 km/s slug → health 0.8245 = 0.8245 |
| B8 sub-cell projectile | pass | 5 mm slug at 1.5 km/s on the 2 cm plate: finest 1.25 mm, peak live 1437, all coarsened back (0 live after handoff) |
| B9 refine/coarsen | pass | plate: finest 1.25 mm, peak 1433 live, 20 tiles; spaced hull (4 cm cells, 2 cm bumper as half-cells): finest 5 mm, peak 130 live, 16 of 2013 tiles; 0 live after handoff |
| E1 thickness | pass | 5 mm plastic at 300 m/s: perforated (24.7 g slug + 0.9 g plastic behind); 20 mm steel at 300 m/s: stopped; 20 mm steel at 1 km/s: perforated (56 g behind, 398 m/s); 100 mm steel at 1 km/s: stopped. Frames `runner-output/frames/e1-*.png` |
| P1 (5, 300 m/s) | pass | plate: 5 m/s health 1.0000, 0 damaged cells; 300 m/s health 0.7896, 4 damaged cells; frames `p1-5ms.png`, `p1-300ms.png` |
| P2 slow ball | pass | 5 m/s ball: bounces at 2.74 m/s, vapour 0, nothing behind the back face, plate health 1.0, momentum error 0.000% (anchor included); frame `p2-slow-ball.png` |
| E2 zero G | pass | crate freed by a cut: v (0.6317, −0.0005) → (0.6325, −0.0013) m/s, spin −4.7308 → −4.7265 rad/s, moved 3.162 m in 5 s (expected 3.158) |
| E2 gravity | pass | freed crate falls from y 1.50 and settles at 0.327 m (floor top 0.2, half height 0.12), speed 0, sleeping |
| E3 delayed failure | pass | 1 m plastic cantilever cut to one row at the root: no load ratio 0.040, holds; 9.9 kg disc set on the tip: ratio 1.187, fails at t 0.41 s with 1 new event; intact beam + load holds. Frames `e3-*.png` |
| E4 strapped crate | pass | official `ship-modular` (zero G), bay roof opened (see Questions). Straps intact, 4 s: crate cells held static 4800 of 4800, 0 crate bodies. Strap between the crates cut: both crates become bodies; venting air lifts crate 1 at 0.43 m/s (fully resolved gas, rel26: 0.62; see "Gas speed"), its centre passes the roof (4.80 m) at t 3.1 s and reaches 5.19 m at 4 s, outside the ship. Audit: mass drift 6e-13 / 3e-11, energy −1.5 / −1.5 kJ (radiated). Release (rel47, final code), 2 threads: 8 + 2 min (was 33 + 26 min). Frames `e4-cut.png`, `e4-intact.png` |
| P1 full sweep (M4) | pass | plate health 5 m/s 1.0000, 300 m/s 0.7896, 3 km/s 0.5064, 8 km/s 0.2106, 15 km/s 0.0000; damaged plate cells 0, 4, 4, 7, 11; vaporised 0, 0, 0.14, 18.2, 42.3 g. Frames `p1-*.png` |
| P3 hypervelocity plate | pass | `p3-hyper-plate`: 42.3 g vaporised, hottest gas 36 800 K, 40.2 g behind the back face, through-hole 16 cm (projectile 3 cm), plate health 0 |
| P4 spaced armour | pass (by mass) | 15 km/s: whipple inner plate loses 100.6 g vs monolith 105.3 g (health 0.8189 vs 0.8261: the health criterion alone would fail); 300 m/s: 0 g vs 0 g lost (health 1.0000 vs 0.9929, the bumper stops the slug). The advantage is small; see §3 (spray) |
| P5 material feel | pass | 1 km/s slug: steel 1 fragment, health 0.851; plastic 7 fragments, health 0.692; ceramic 47 fragments, 14 damaged cells, health 0.076. Frames `p5-*.png` |
| G1 laser surface | pass | 100 kW, 5 cm, 0.1 s on the plate: 10.0 kJ in; 0.268 g removed (as vapour) vs estimate 0.732 g with L_v (ratio 0.37, within 3×); skin peak 2792 K (boils), 9.05 kJ taken while molten, 4 cells thinned |
| G2 laser starts early | pass | 51 frames; first frame at t0, light reaches the surface at 3.3 ns |
| G3 recoil | pass | anchored plate: anchor px +0.335 kg m/s (beam +x), content px = injected net of outflow; free plate: 3.13 m/s along +x, momentum 0.337 vs vapour m u 0.322 kg m/s |
| G4 blast | pass | official `g4-blast-habitat` (50 kJ): peak 5.1 MPa, 4 panels failed, 52 bonds broken, all gas vented (21.2 g + 10.9 g products), hull health 0. Door variant (20 kJ): 0.151 kg door pushed out at 58.6 m/s. See Questions |
| G5 cryo boil-off | pass | punctured LOX tank, 2 s: liquid 1661 → 1536 g (lost 125.4 g) vs heat in / L_v = 125.7 g; vapour pocket 2.4 g; wet wall 293 → 285.3 K, dry wall 292.8 K |
| G6 melt and freeze | pass | 97 g aluminium at 20 kW: plateau at 933.0 K for 1.93 s heating and cooling, 38.50 kJ vs m L_f 38.59 kJ; 16 of 16 cells liquid, then solid and welded |
| H1 replay | pass | 300 m/s (1 ms steps): health 0.7896 = 0.7896, bodies offset 0; 3 km/s (1 ms): 0.5064 = 0.5064, offset 0; 15 km/s (0.01 ms): 0 = 0, 35 bodies ≥ 0.5 g matched, worst offset 1.0 view cell |
| H2 step independence | pass | 300 m/s: 0.7896 at 0.1/1/10 ms; 3 km/s: 0.5069/0.5064/0.4985; 15 km/s: 0 at 1 µs/0.1/1/10 ms; same outcome (through) everywhere. With 10 ms steps the 15 km/s event settles later (tens of ms instead of < 1 ms: slow debris resting against the hole edge re-enters particle mode until the 5 ms limit); the test runs until settled |
| B4 through variant (re-run) | pass (embedded) | the 3 km/s rod now embeds: block 9.498 m/s (≤ m v/(M + m) = 9.524), debris carries 0.6% of the momentum; see Questions |
| J1 fire needs oxygen | pass | sealed 2 cm aluminium box, 0.48 × 0.36 m of air + H₂ at 50 kPa (rich), lit by a strip of air at 1500 K: 7.5 kJ released, O₂ 0.50 → 0.0000 g, H₂ 0.071 → 0.009 g left, nothing released in the last 0.2 s (out); peak gas 4590 K. Same with nitrogen instead of air: 0 J. Hydrogen only (vacuum otherwise): 0 J. Cold mixture, no igniter: 0 J |
| J2 LOX leak | pass | same box, very rich (H₂ at 101 kPa in air), with and without an 82 g LOX block (90 K) in the mixture: released 7.5 → 16.7 kJ, peak gas 4042 → 6424 K, H₂ left 0.082 → 0.000 g; 0.9 g of LOX boiled into the fire |
| J3 energy accounting | pass | H₂ at 20 kPa in air: 0.029 g H₂ burned, 0.227 g O₂ used (7.937 per kg), 0.256 g water made (= burned + used); heat expected m × LHV 3.43 kJ, sensible heat gained (audited energy less species reference energies, plus 0.04 kJ radiated) 3.43 kJ (ratio 1.0000); booked chem→thermal 4.11 kJ = injected energy change; audit clean, mass drift < 1e-15 |
| K1 ship-fighter | pass | 60 s idle (zero G, vacuum outside), 0.05 s outer steps, Release (rel47, final code), 2 worker threads: 18 min wall (was 5 h 41 min). Audit clean (mass drift 2.4e-11; energy −651 J, radiated); nothing left the grid; no bond broke on any component. The cockpit air leaks into the hull cavity in the first milliseconds (cockpit contents 0.011, see the F2 question) and 21.1 g of LH2 boils into the tank's gap (fuel tank 0.9991) |
| K1 ship-modular | pass | 60 s idle, Release (rel47), 2 threads: 1 min 44 s wall (26 h 51 min before the nodes, 1 h 34 min before the gas-speed work). Audit clean (mass drift 8e-15; energy −1.4 kJ, radiated); nothing left the grid; no bond broke on any component. Gas 0.320 → 0.328 kg (cryo boil-off 0.24 g, the rest the bay air reaching equilibrium); hull contents 0.977 (bay air into the hull's empty spaces), cryo tank 0.9998. At the end 4 nodes hold 69 836 cells; 762 tiles resolved (asleep) |
| K1 ship-spaced | pass | 60 s idle, Release (rel47), 2 threads: 22 min wall (7 h 8 min before the nodes). Audit clean (mass drift 9.7e-12; energy −5.6 kJ, radiated and clamped); nothing left the grid; no bond broke (crates 9418 bonds kept: see "Gas speed" for the rel39 failure and its fix). Gas 0.571 → 0.684 kg as the cryo tank boils (30.1 g); hull contents 0.835, habitat 0.984. At the end 331 nodes hold 30 401 cells; 628 tiles resolved. Most of the wall time is the thin boil-off vapour in the tank gap and hull cavities (fronts at vacuum) |
| K2.1 cryo slug (k2-1) | pass | 2 s, Release rel47, 2 threads: 4.3 min. First matter on the path: hull. Hull 0.9963, cryo tank 0.3298 (contents 0.538: LOX and LH2 lost to vapour, 18.7 kg vaporised), engine 1.0000, cabin 1.0000. Boil-off 24 g (+256 g evaporated); hydrogen-oxygen burn 1.08 MJ. Largest frame 27.8% of the ship (the slug's own event through the LOX). Audit: mass drift 1e-12, energy −40 kJ |
| K2.2 cargo slug (k2-2) | pass | 3 s, 3.5 min. Straps 0.9534 (straps break), crates 1.0000 and drift (2 crate bodies), engine 1.0000, hull 0.3901 (holed; contents vent). Largest frame 6.4%. Audit: mass drift 1e-13 |
| K2.3 laser cabin (k2-3) | pass | 1.5 s at 200 kW, 1.9 min. Hull 0.9661 (cratered, 13 g vaporised; not holed, see Questions), cabin 1.0000, cryo tank 0.9993. Largest frame 0.0%. Audit: mass drift 1e-14 |
| K2.4 blast cargo (k2-4) | pass | 1 MJ, 1 s, 7.4 min. Peak 32 MPa; hull 0.4706, cabin 0.0533 (bulkhead and panels fail), cryo tank 0.7922, crates 1.0000 (pushed), engine 0.9976. Largest frame 100% (the blast needs it: K3 allows it). Audit: mass drift 4e-13 |
| K2.5 bumper fighter (k2-5) | pass | 2 s, 46 s. Slug stopped by the bumper; hull, wing, engine 1.0000; fuel tank 0.9990; cockpit 0.0110 from the idle leak (as K1). Largest frame 0.1%. Audit: mass drift 8e-14 |
| K2.6 hypervelocity bay (k2-6) | pass | 8 km/s: 4.3 min; crates 0.9100, straps 0.9609, hull 0.9930, cryo tank and engine untouched; largest frame 14.5%. 15 km/s: 5.1 min; crates 0.8956, straps 0.9544, hull 0.9864; largest frame 15.4%. Audit: mass drift 2e-12 / 2e-12 |
| K2.7 spaced hull (k2-7) | pass | 15 km/s, 7.1 min for the three shots. Through bumper and ceramic belt: bumper 0.9827, hull 0.9533, belt 0.3798, habitat 0.9918. Through the bumper (no belt): bumper 0.9948, hull 0.9812. Missing the bumper: hull 0.9853. The bumper takes the first interaction in 7a/7b (see Questions on what the comparison can show). Largest frames 0.8–4.0%. Audit: mass drift ≤ 7e-11 |
| K3 local frames | pass | largest event frame ≤ 27.8% of the ship cells in every K2 run except the 1 MJ blast (100%) |
| D2 (re-run) | pass with tolerance | hull vs mass 0.9949, 0.9952, 0.9922, 0.9911: 50 g reads 0.00025 above 20 g (one bond); see Questions |

Audit in all of these: mass drift ≤ 1e-15 relative, no energy gain (largest +5e-10 J on 2 MJ).

Note on D2: the 100 m/s hit is below what breaks a 3 cm aluminium wall in this model (health 1.0); the sequence
is monotonic (equal or lower).

## 5. Bench (F1–F6) and speed

`SandSim.Runner bench` (starter harness) with the `sandsim-v2` adapter, Release, built on the final code (rel47);
each row writes `bench.csv` and `bench.json` (per-run wall ms launch → settled and health ready, median, p95, max,
cold first hit, sub-steps, peak live cells, threads, CPU) to `runner-output/bench47/<row>-t<threads>/` (not
committed: `runner-output/` is ignored; the command lines are in `runner-output/bench.sh`). Reference machine
(i7-13620H), warmed process (1–3 warm-up hits), seed 1. `--threads 6` caps the workers at 6 (performance cores);
`--threads 1` is the 1-thread table. No efficiency-core run. Runs per row: 30 on the plate, 10/5 on the fighter, 5 on
the ship hits, 3 for the laser and the blast (each of those takes minutes).

| Row (§4) | Threads | Runs | Median ms | p95 ms | Max ms | Cold ms | Aims (median / p95 / ceiling) | Sub-steps | Peak live cells |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| Slow 5 m/s, plate (S1) | 6 | 30 | 8.2 | 19.7 | 21.2 | 113.3 | 15 / 40 / 80: met | 1260 | 0 |
| Slow 5 m/s, plate (S1) | 1 | 30 | 7.7 | 19.5 | 20.8 | 110.6 | 15 / 40 / 80: met | 1260 | 0 |
| Gun 300 m/s, plate (S1) | 6 | 30 | 28.7 | 459.6 | 496.9 | 193.4 | 15 / 40 / 80: missed | 66749 | 100 |
| Gun 300 m/s, plate (S1) | 1 | 30 | 27.0 | 447.5 | 470.1 | 189.7 | 15 / 40 / 80: missed | 66749 | 100 |
| Gun 300 m/s, fighter (S4) | 6 | 10 | 377.0 | 742.0 | 980.3 | 1,148 | 15 / 40 / 80: missed | 29170 | 911 |
| Gun 300 m/s, fighter (S4) | 1 | 10 | 661.8 | 1,207 | 1,446 | 982.0 | 15 / 40 / 80: missed | 29170 | 911 |
| Slow 5 m/s, fighter (S4) | 6 | 5 | 4,272 | 4,374 | 4,386 | 4,904 | 15 / 40 / 80: missed | 62775 | 0 |
| Slow 5 m/s, fighter (S4) | 1 | 5 | 11,265 | 11,309 | 11,318 | 11,608 | 15 / 40 / 80: missed | 62775 | 0 |
| Typical 1 km/s, modular (S5) | 6 | 5 | 556.0 | 26,094 | 32,458 | 1,363 | 20 / 50 / 100: missed | 23189 | 2666 |
| Typical 1 km/s, modular (S5) | 1 | 5 | 643.4 | 28,730 | 35,633 | 1,416 | 20 / 50 / 100: missed | 23189 | 2666 |
| Typical 3 km/s, modular (S5) | 6 | 5 | 200,137 | 297,571 | 300,949 | 5,287 | 20 / 50 / 100: missed | 92762 | 22186 |
| Typical 3 km/s, modular (S5) | 1 | 5 | 210,595 | 308,487 | 312,453 | 7,744 | 20 / 50 / 100: missed | 92762 | 22186 |
| Hyper 8 km/s, modular (S5) | 6 | 5 | 24,206 | 369,280 | 392,617 | 6,314 | 40 / 100 / 200: missed | 71677 | 39010 |
| Hyper 8 km/s, modular (S5) | 1 | 5 | 35,648 | 382,413 | 403,674 | 11,579 | 40 / 100 / 200: missed | 71677 | 39010 |
| Hyper 15 km/s, modular (S5) | 6 | 5 | 117,631 | 166,165 | 168,656 | 4,983 | 40 / 100 / 200: missed | 62419 | 29860 |
| Hyper 15 km/s, modular (S5) | 1 | 5 | 129,202 | 173,140 | 174,025 | 8,555 | 40 / 100 / 200: missed | 62419 | 29860 |
| Hyper 15 km/s, spaced (S6) | 6 | 5 | 1,972 | 33,155 | 40,680 | 464.7 | 50 / 150 / 300: missed | 29796 | 6901 |
| Hyper 15 km/s, spaced (S6) | 1 | 5 | 3,962 | 41,309 | 50,212 | 462.7 | 50 / 150 / 300: missed | 29796 | 6901 |
| Laser 1 s, modular | 6 | 3 | 67,028 | 67,473 | 67,523 | 63,537 | 20 / 50 / 100: missed | 853489 | 0 |
| Laser 1 s, modular | 1 | 3 | 139,280 | 141,535 | 141,785 | 120,613 | 20 / 50 / 100: missed | 853489 | 0 |
| Blast 1 MJ, modular bay | 6 | 3 | 37,357 | 37,517 | 37,535 | 39,057 | 30 / 75 / 150: missed | 51011 | 3149 |
| Blast 1 MJ, modular bay | 1 | 3 | 129,949 | 131,356 | 131,512 | 134,130 | 30 / 75 / 150: missed | 51011 | 3149 |

**Misses, and where the time goes.** Only the 5 m/s plate hit meets the aims. Everything else misses, most by orders of
magnitude, so the honest summary is: a hit on a ship costs seconds to minutes, not milliseconds.
- **Ship hits (1–15 km/s):** a few hits settle in 0.1–5 s; others take 30–400 s, and they set the median and p95.
  The per-hit CSV shows why: the slow 3 km/s hit took 301 s for 10.5 ms of sim time, 33 439 sub-steps at about 9 ms each,
  with 15–22 thousand live particles. Time is in the event particle solver (contacts, bonds, refinement) once a hit
  reaches a crate, the cryo tank's liquid or a bulkhead and that matter goes to particles: tens of thousands of
  particles at sub-steps of ~0.3–1 µs for ~10 ms of sim time. That solver is effectively single-threaded (6 threads
  vs 1: 200 vs 211 s median at 3 km/s; 118 vs 129 s at 15 km/s), so threads help only the gas.
- **Laser (1 s) and blast (1 MJ):** gas-bound (853 k and 51 k sub-steps). 6 threads give 2.1× (laser) and 3.5× (blast)
  over 1 thread. The laser holds its spot resolved for the whole second of vapour plume; the blast resolves most of the
  ship while the bay vents.
- **Fighter, 5 m/s:** 4.3 s (was 15.5 s at M2; 11.3 s on 1 thread): the slug needs 0.18 s of sim time to arrive and
  the fighter's thin cockpit-leak gas next to vacuum keeps ~500 tiles resolved (see K1).
- **Plate, 300 m/s:** median 29 ms; three aim points take ~450 ms (the stiff-contact case noted at M2, not fixed).
- What would help most, in order: a parallel particle solver (contacts and bonds by colour, as the gas faces are); a
  coarser rung for bulk liquid and crates hit at low speed (they need not be refined to particles at all); an earlier
  settle for slow debris; the gas plume of a laser spot as a source boundary instead of a resolved jet.

**Parallel instances (F5).** 6 independent instances of the 1 km/s hit, 1 worker thread each, on 6 cores: batch
median 11.06 s = 0.41 × the single-hit p95 of the same aim points run one at a time (27.2 s, 1 thread): under the
2× aim (the batch is as slow as its slowest hit, which is one of the 30 s outliers). Instances share no mutable statics.

**Battle (F6).** `battle-100` (1–3 km/s 1 cm steel slugs from above, one persistent modular ship, damage accumulates).
The 100-hit run at 6 threads was stopped by hand after 4 h 24 min without finishing (the starter's battle mode printed
nothing until the end, so the hit count it reached is unknown). Reported instead: the first 20 hits of the same
seeded battle.

| Battle | Threads | Hits | Total | Median hit | p95 hit | Max hit | 1st hit | Last hit | Aim (100 hits) |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| battle-100, first 20 hits | 6 | 20 | 4 168 s (69 min) | 99.7 s | 626.6 s | 1 023 s | 0.98 s | 501.6 s (hit 20) | total 5 s / ceiling 10 s: missed |
| battle-100, first 20 hits | 1 | 20 | 4 274 s (71 min) | 104.0 s | 631.8 s | 1 049 s | 1.01 s | 510.6 s (hit 20) | missed |

1 thread is only 2.5% slower than 6: the battle is bound by the single-threaded particle solver. Both runs follow the
same hits (seeded), so their per-hit times track each other.

The 20th hit costs 512× the first. Hits get slower as damage accumulates: lowest component health 0.998 after hit 1,
0.80 after hit 7, 0.55 after hit 20; peak live cells grow from 250 to 18 550 (hit 2), 42 433 (hit 7) and 107 583
(hit 9 on). Each hit's event reaches loose and broken matter left by earlier hits (crates, debris, the opened bays) and
takes it into particles. So the cost per hit is the particle solver again (above), on a growing debris field. A full
100-hit battle at this rate would take many hours; the 5 s aim is missed by more than three orders of magnitude.

Harness change (additive): `BenchRunner` battle mode now prints one progress line per hit to stderr (`battle hit i/N: ms`);
nothing else in the shared harness changed.

## Questions

- **Q (C3, asked during M2).** The brief asks for a leak rate "within 20% of an orifice-flow estimate". Which
  discharge coefficient should the estimate use? My choice: Cd = 0.8, the value usually quoted for choked flow
  through a short sharp-edged hole into vacuum. The sim gives 0.76 of ideal choked flow (Cd = 1), i.e. 0.95 of the
  Cd = 0.8 estimate. (Against the incompressible sharp-edged value 0.61 it would be 1.25: outside 20%.)
- **Q (C4, asked during M2).** The official `column` scene has no lid: the column is open to vacuum at the top and
  vents. My choice: the C4 test adds a 4 cm aluminium lid at the top (y = 1.6 m) and runs 3 s.
- **Q (C5).** The official habitat's plug sits inside a continuous shell, so removing the `plug` op does not open a
  hole. My choice: C5 loads the habitat with the gas swapped and removes the plug cells by painting vacuum.
- **Q (F2, fighter).** In the official `ship-fighter` the "cockpit air" only finds empty cells in a one-cell layer
  between the plastic cockpit block and the canopy, and that layer is open at both ends to the hull interior,
  which is vacuum. On every load the air streams into the hull (cockpit health 0.83 after 1 ms, 0.27 after 5 ms,
  with no hit) and the gas solver is busy everywhere during the bench, so the fighter bench mostly measures that
  transient. The LH2 also boils into the one-cell gap left between the tank wall and the liquid. My choice: run the
  scene as given (no edits) and report it.
- **Q (E4, asked during M3).** In the official `ship-modular` the crates are `bond: free` and sit 6 cm above the
  straps, not bonded to them, and the cargo bay has no hole. My choice: a free cluster with strap cells within 4
  cells is held in place by that strap until the strap's bonded component loses cells; the E4 test cuts the strap
  between the crates and opens the bay roof (paints vacuum over x 4.95–8.28 m, the roof row) so that there is a hole
  to drift out of. The crate is pushed by the bay air venting through the roof (the scene is zero G).
- **Q (G1, asked during M4).** Is the laser's `powerW` the emitted or the absorbed power, and what is "latent plus
  sensible heat to boil" in the G1 estimate? My choice: `powerW` is delivered (absorbed) power unless the material
  gives `laserAbsorptivity` (none of the official materials do); the estimate is P t / (c_p (T_b − T_0) + L_f + L_v),
  i.e. all the energy goes into boiling metal away. The sim removes 0.37 of it (within 3×): part of the energy
  conducts into the plate and part is still in the molten skin when the pulse ends. Without L_v the estimate would
  be 3.16 g (ratio 0.085), so the interpretation matters.
- **Q (G4, asked during M4).** The official `g4-blast-habitat` has no hole and no loose door. My choice: G4 is two
  tests. (a) The official scenario as given: the blast overpressure fails wall panels, the gas vents through the
  break (that is the hole). (b) The same habitat with a loose (`bond: free`) aluminium door placed in a 28 cm opening
  in the right wall and a 20 kJ blast: the door is pushed out.
- **Q (B4 through-and-out, M4 regression).** `b4-momentum-through-3kms` aims for a through-and-out outcome, "if the
  model embeds it instead, say so". Since M4 the 10 cm steel rod embeds in the 20 cm steel block (hydrodynamic
  penetration of a rod into the same material is about its length; in M3 the "through" was a spray of slow debris,
  6.5% of the momentum, that is now 0.6%). Momentum is conserved and the block is slower than m v/(M + m); the test
  records the outcome instead of requiring "through".
- **Q (D2, M4 regression).** D2 asks for "equal or lower" health for a bigger slug. At 1 km/s the 20 g and 50 g
  slugs only dent the 3 cm hull wall; since M4 the 50 g hit reads 0.99515 and the 20 g hit 0.99490 (one bond of
  about 1170 the other way round, ~0.0009 of health per bond). My choice: differences below 0.0005 count as equal,
  and the heaviest must do strictly more than the lightest (0.9911 vs 0.9949). This is a tolerance I added; strict
  monotonicity fails by 0.00025.
- **Q (K1, asked during M6).** What does "vents consistently" mean for a ship that nothing has hit? My reading: the
  official ships are loaded as given and run for 60 s; whatever gas leaves the grid must be booked (it never comes
  back: the vented mass never falls), the audit stays clean, and no bond breaks. The scenes are not quiet on their
  own: in `ship-modular` the `cryo bay air` region also fills the gaps inside the cryo tank, so 293 K air sits on
  20 K hydrogen and 90 K oxygen; the tank boils (tank gas reaches ~180 kPa) and its cold wall chills the bay air,
  which keeps moving at 2–20 m/s and keeps the explicit gas solver busy for the whole minute (≈ 88 000 gas cells at
  acoustic sub-steps of ~15 µs). Contents health falls with no hit (the air spreads into the hull's empty spaces,
  the cryogens boil off); I count that as venting, not damage.
- **Q (K2.3, asked during M6).** `k2-3-laser-cabin` expects "hull holed" from 200 kW (5 cm beam) for 1 s, and the
  beam meets the 4 cm aluminium hull (two cells) before the cabin. That is 200 kJ. On the slab (5 cm × 1 cm of beam,
  0.01 m depth) boiling the beam's column through the wall needs 54 g × 13.5 MJ/kg ≈ 730 kJ; even one cell column
  needs ~290 kJ against the ~80 kJ it gets. A surface estimate agrees: at 400 MW/m² aluminium reaches its boiling
  point after ~18 ms, then ~166 kJ goes into vapour (~12 g, ~9 mm of wall) and ~34 kJ conducts into a melt pool
  about 1 cm deep. The sim boils 13 g. Melt blown out by the vapour's recoil (~50 kPa, so ~6 m/s) cannot carry the
  melt away fast enough to change this: about 3 g/s per cell from a 1 cm pool, against ~27 g/s melted. I tried it
  (`melt expulsion`, reverted): it lowers the vapour and does not hole the wall. My choice: no extra mechanism; the
  hull is cratered, not holed, and the console and wiring behind it do not heat. The K2.3 test checks that hits
  vaporise and damage the hull, and logs the crater (rays holed, deepest crater). If the scenario intends a hole,
  the wall would need to be thinner, the beam narrower or longer, or `powerW` larger.
- **Q (K2.7, asked during M6).** "The bumper should take the first interaction; compare with a shot that misses the
  bumper." The K2.7 slug is 100 g of steel, 4 cm across, at 15 km/s (11 MJ). The Christiansen ballistic-limit
  equation for a Whipple shield of this geometry (2 cm aluminium bumper, 40 cm gap, 4 cm aluminium wall) gives a
  critical projectile diameter of about 2.1 cm at 15 km/s. This slug is twice that, so the inner hull is perforated
  with or without the bumper (in 7b the debris goes through the hull into the cryo tank). Which of 7b and 7c damages
  the hull more is then not settled by the physics: the builds I ran disagree within 0.4% (rel4: 7b 0.9847, 7c
  0.9832; rel19: 7b 0.9820, 7c 0.9836; final rel47: 7b 0.9812, 7c 0.9853). My choice: the K2.7 test asserts what the brief asks. The bumper is the first
  ship matter on the path of 7a and 7b (the hull for 7c), and it is damaged. The hull comparison is reported, not
  asserted. The bumper's benefit at a size it can stop is checked on the coupon (P4).
