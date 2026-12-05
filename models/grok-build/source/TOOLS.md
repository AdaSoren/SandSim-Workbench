# Testing tools on Grok Build (branch tools/grok-build)

Branched from `model/grok-build` at ed9ad45 (that branch is untouched). This branch adds the neutral
testing harness from the handoff starter (`src/SandSim.Core/Harness`, `src/SandSim.Runner`, the tools app,
harness tests), retargets everything to .NET 10 (`global.json` rolls forward to the newest SDK), and adds an
adapter so the tools drive Grok Build's own sim. **No sim logic was changed.**

## Run

```bash
dotnet test SandSim.sln                       # 56 original tests + 32 harness/adapter tests
dotnet run --project src/SandSim.App          # tools app, harness "grok-build" by default
dotnet run --project src/SandSim.App -- --legacy   # Grok Build's original viewer, unchanged
dotnet run --project src/SandSim.Runner -- run scenarios/grok-bullet-hull.json --out runner-output/bullet
```

Scenarios: `scenarios/grok-bullet-hull.json`, `grok-laser-plate.json`, `grok-blast-habitat.json`
(the `stub-*.json` ones drive the stub harness).

## Adapter (`src/SandSim.Core/Harness/GrokBuild/`)

| Harness | Grok Build |
|---|---|
| View grid | the fine cell grid (rung 0), same x/y indices; harness metres are y-up, the sim's y-down |
| `Step(dt)` | `EventRunner.Step` until every running frame reaches the target; then `SlowLayer.CatchUp` (dt 0.1 s, audited; a `ConservationViolationException` returns `Failed` with `LastError`); `CellularAutomaton.Step` at 60 Hz while no frame runs |
| Projectile | outline rasterised at its start cell centres, stamped cell by cell with `EventSolver.AddProjectile` (bottom-to-top, right-to-left so bonds form), velocity v + ω×r per cell, own component. Material by name; `steel` = `wall`. Must be structural. Mass = material density × cell area × 1 m: `massKg`/`densityKgM3`/`thicknessM` overrides are refused |
| Laser | one `LaserSource` per cell across `beamWidthM`, power split evenly (W per metre depth); `continuous` = 1e9 s. The sim absorbs by material emissivity, so `absorptivityHint` and `wavelengthNm` are ignored |
| Blast | `ExplosionSource` on the coarse gas grid: centre coarse cell, radius = round(R / 8 cells) (min 1), duration ≥ 0.1 ms |
| Events | `EventSolver.Open(..., record: true)` with the scene's anchors and settle settings; state from the runner and `Recording.LastFrame.EndReason`; merges reported as `MergedInto`; a frame that hits `MaxSteps` is handed off like `RunUntilSettled` does (→ `Aborted`) |
| First / last frames | `WorldSnapshot.Read(FirstFrame.World)` (+ projectile cells stamped for display) and that plus `WorldSnapshot.Apply(LastFrame.Stamp)` |
| Overlays | material, temperature (cells; gas temperature in empty cells holding gas), pressure (gas, per 8×8 coarse cell), density, component id, damage (`Damage/65535`), speed (rigid shards only: lattice velocities are internal), chunk debug. Shards drawn at their pose |
| Debug rects | chunks awake / sleeping, next-step dirty rect, running event-frame chunks |
| Audit | `ConservationAudit.Measure`; injected = the sim's source counter (`world.Events.InjectedEnergy`) + projectile mass, heat and kinetic energy + brush edits; lost = slow-layer radiation |
| Metrics | gas / vapour / vented / off-scene mass, bonds, shards (count, mass, KE), frames, steps, and per-component `damage_*`, `bonds_broken_frac_*`, `cells_lost_frac_*`, `pressure_pa_*` from `DamageAssessment.Assess` against a baseline taken before the first event |
| Brush | material / vacuum / heat; cells owned by a running frame are skipped; bonds rebuilt after structural paint |

Scenes: `sealed-ship` (+ `-zero-g`, `-point-gravity`), `pressurised-ship`, `long-ship`, `hull-section`
(new: 1 cm cells, 2 cm aluminium cabin with air), `laser-plate` and `bullet-plate` (the 4c test setups).

## Launcher defaults (tools app)

At startup the Event launcher now calls `LauncherDefaults.Apply` for the loaded
scene (this was previously only done after "Load / reset scene"). A leftover
target of (0, 0) m with a 1 m start distance put the projectile at (−1, 0) m,
off the grid; the adapter rasterised zero cells and wrongly said "Projectile is
smaller than one cell". A 0.3 × 0.1 m body at a valid start always launched.
The refusal message now says "outside the scene" in that case, and the launcher
warns in the preview before you press Launch.

## Known limits

- Rigid shards are stepped only inside events, so after a frame hands off they stay where they are.
- Lattice velocities and RungScene mixed-rung worlds are not exposed.
- Materials (and their vapour species) are loaded from `data/materials.json` at startup (round 2; schema in
  NOTES.md "R2.1"). Override with `$SANDSIM_MATERIALS`.
- Sub-cell projectiles (round 2): a projectile less than 2 cells across is launched by refining a window
  around its path (start to first hit, plus a margin) by K = 2..16, the smallest power of two that makes it
  at least 3 fine cells across (refused, with the reason, if it is under 2 fine cells even at 16x). The
  window is a separate fine `World` (`RefinedWindow`) that the adapter steps with its own events, slow layer
  and CA; gas is coupled across its edge every slow step (exact mass, audited); it merges back when it is
  quiet and uniform again. The view grid stays at the scene cell size: overlays are downsampled (materials,
  components: any matter in the block shows, as the mode of its non-empty fine cells; max for T/damage/speed, mean for pressure/density), `InspectCell` reports `RefineFactor`,
  and `ReadDebugRects` shows the window (`DebugRectKind.RefinedWindow`). Limits: the lattice is clamped at
  the window edge (no stress or heat conduction across it), lasers and blasts into a window are refused,
  the brush skips window cells, and overlapping windows must share one K.

## Modular ship scene (post-run tools work, not part of Grok Build's scored run)

Scene `modular-ship` (`Harness/GrokBuild/ShipScene.cs`): 11.5 x 3.8 m at 2 cm cells (9 x 3 chunks), zero-G, open edge.
Four aluminium-shelled sections (4 cm skin and bulkheads): mixed-materials cabin (air, 1 atm; steel frame, plastic
panels, titanium plate and block, composite deck, foam lining, water in a plastic tank), vacuum cargo hold (0.72 m
composite crate on one floor strap and one ceiling strap; 0.48 m steel crate as a control with a floor strap and a
side strap), cryo section (LOX and LH2 tanks in 8 cm foam jackets on titanium struts, 150 kPa vapour ullage), and
a thruster (copper-lined chamber, niobium jacket, stepped nozzle, 3 MPa / 3300 K steam in the chamber).
Events anchor only the outer aluminium skin (top, bottom, forward wall). New materials (`data/materials.json`, table
version left at 3): Titanium, Composite, Insulation, Copper, Niobium, Strap (nylon), LOX, LH2.
Scenarios in `scenarios/ship/`: `ship-overview`, `ship-cargo-straps`, `ship-cryo`, `ship-thruster-blast` (Release runner, 1 s to 12 min each; kept in a subfolder so `Runner_RunsEveryExampleScenarioInRepo` does not run them).
Tests: `ModularShipSceneTests` (3).
