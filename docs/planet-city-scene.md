# planet-city: multi-scale subdivision test scene

Jon's ask: "a city on a planet, the planet could be large blocks the city smaller, and our projectile smaller still.
see how well it handles that."

| File | What |
| --- | --- |
| `scenes/planet-city.json` | The scene, in the official v2 scene format (`widthM` + `ops`), so any model that implements `TryLoadSceneSpec` loads it natively. It shows in the Scene combo as `planet-city  (official v2)`. That label means the format, not that it is one of the official brief scenes. |
| `scenarios/v2/city/planet-city-small-hit.json` | Small hit: 6 cm steel slug at 7.8 km/s, 30° below horizontal, into tower B's 10 cm steel skin. 10 ms. |
| `scenarios/v2/city/planet-city-big-hit.json` | Cross-scale hit: 1 m × 10 cm steel rod at 7.8 km/s, 65° below horizontal, through tower A's roof and floors towards the ground. 20 ms. |
| `tests/SandSim.Workbench.Tests/PlanetCityTests.cs` | The scene validates and spans the scales. The scenarios aim inside it and force the finest rung. The stub and Claude Code v2 load it natively (Claude Code v2 also through the Scene catalogue). |

Run it: `SandSim.Runner run scenarios/v2/city/planet-city-small-hit.json --model claude-code-v2`, or pick
`planet-city (official v2)` in the app. The app zooms 0.25× to 32×. At 32× one 0.25 m base cell is 8 px on screen,
so you need to zoom right in to see the particles.

## Layout

160 m × 64 m grid, **0.25 m base cells** (640 × 256 = 163 840 cells; at load: 83 494 solid, 6 846 gas, 60 liquid).
Uniform gravity 9.81 m/s², exterior vacuum, 293 K. Materials are only from the v2 required list: rock, steel,
aluminium, ceramic, water and air.

```
 y=64 +--------------------------------------------------------------------------------------------+
      |                     B (steel skin 10 cm, 30 m)                                             |
      |        tank         #                                                                      |
 y=56 |      [A roof]       #           rod (big) \  65°                                           |
      |      A concrete     #   <- slug (small) -30°  hits B's left wall at y=50                   |
      |      24 m, 5 floors #                                                                      |
      |      air inside     #        C (6 m)      D (alu hall 8 m)     kiosks                      |
 y=32 |======street slab (x 20..112)=====================================================         |
      |  regolith topsoil (loose rock, 1 m)                                                        |
 y=31 |[ 5 m ][ 5 m ][ 5 m ][ 5 m ] ... crust course 2 (staggered 2.5 m), 0.25 m regolith joints   |
 y=26 |[ 5 m ][ 5 m ][ 5 m ][ 5 m ] ... crust course 1                                            |
 y=21 |[      20 m      ][      20 m      ] ... bedrock course 2 (staggered 10 m), 0.5 m joints    |
 y=11 |[      20 m      ][      20 m      ] ... bedrock course 1                                   |
 y=1  |================== bedrock base (1 m) ======================================================|
      +--------------------------------------------------------------------------------------------+
      x=0                       A: x 30..38     B: x 50..56    C: 66..74   D: 80..92   kiosks 100,104      x=160
```

| Layer / object | Size | In base cells (0.25 m) | Material, bond |
| --- | --- | --- | --- |
| Bedrock blocks | 19.5 × 9.5 m (20 m pitch), 2 courses | 78 × 38 | rock, structure |
| Crust blocks | 4.75 × 4.75 m (5 m pitch), 2 courses | 19 × 19 | rock, structure |
| Joints + topsoil | 0.5 m (bedrock), 0.25 m (crust), 1–1.25 m topsoil | 1–4 | rock, `none` (granular) |
| Tower A | 8 × 24 m, 0.25 m walls, floor slab every 4 m, ceramic windows, two 10 cm steel columns, 3 × 2 m steel water tank on the roof | walls 1 cell, columns 0.4 cell | rock / ceramic / steel / water, air 101 kPa |
| Tower B | 6 × 30 m, 10 cm steel skin and floors | skin 0.4 cell (sub-cell) | steel, air 101 kPa |
| Block C | 8 × 6 m, 0.5 m walls, one floor | 2-cell walls | rock, air |
| Block D | 12 × 8 m hall, 0.25 m aluminium walls, ceramic roof lights | 1-cell walls | aluminium / ceramic, air |
| Small slug | 6 cm diameter, 0.22 kg (1 cm slab), 6.8 MJ | 0.24 cell | steel |
| Big rod | 1 m × 10 cm, 7.85 kg, 240 MJ | 4 × 0.4 cells | steel |

**Size ratios.** Bedrock block (20 m) : crust block (5 m) : building (6–8 m wide, walls 0.1–0.25 m) : projectile
(6–10 cm) : finest particle (1.56 cm). That is 1280 : 320 : ~400 : 4–6 : 1 in finest cells, and four refinement
levels between the base cell and the finest particle (Claude Code v2: 2^rung particles per cell edge, rung 0–4).

**Workaround: the format has no coarse blocks.** A v2 scene has a single `cellSizeM` for the whole grid. A
"big block" cannot be one coarse cell. The planet blocks here are geometry: rects of bonded rock separated by
unbonded regolith joints, so they are mechanically separate blocks, but each is still made of 0.25 m base cells.
The coarse level is the base cell, chosen as coarse as the city allows (tower walls are one cell, tower B's skin is
sub-cell and loads as partial cells). Everything finer than that comes from the model's event refinement. A 20 m
block is 6 400 base cells, not one. A real quadtree at rest (coarse cells deep in the rock, fine cells in the city)
would need a format change (Question 3).

**Atmosphere: none outdoors.** Grid edges are open to vacuum in Claude Code v2 (outflow is booked), so an outdoor
atmosphere would drain out through the top and sides for the whole run. The planet is airless, and only the
buildings hold air (101 kPa). See Question 1. The larger variants in [planet-city-variants.md](planet-city-variants.md)
try an open atmosphere (and measure the drain), a dome and an underground cavern.

## Results

Runs used `SandSim.Runner run` (the headless scenario path) on the frozen snapshots (no sibling repos in this worktree):
Claude Code v2 at `ea78a40`. Each run was capped at about 10 minutes. Machine: this container. Output (summary.json,
audit.csv, overlay PNGs) is in `/workspace/sand-sim-workbench-shots/planet-city/runs/<model>/<variant>/`.

| Model | Loads? | Variant | Sim time reached | Wall | Finest cell (rung) | Peak particles | Particles at end | Bodies at end | Mass drift (audit) |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| Claude Code v2 | yes, native | small hit | 10 ms of 10 (event still running) | 4.4 s | 1.56 cm (4) | 1 366 | 452 | 18 | 2.9e-9 kg, 0 flags |
| Claude Code v2 | yes, native | big hit, full 20 ms | **did not finish**: killed at 11 min, no output | > 660 s | – | – | – | – | – |
| Claude Code v2 | yes, native | big hit, cut to 1 ms | 1 ms | 4.0 s | 1.56 cm (4) | 3 481 | 3 340 | 3 | 2.7e-9 kg, 0 flags |
| Claude Code v2 | yes, native | big hit, cut to 3 ms | 3 ms | 42 s | 1.56 cm (4) | 17 050 | 14 737 | 169 | 1.1e-8 kg, 0 flags |
| Claude Code v2 | yes, native | big hit, cut to 6 ms | 6 ms (event still running) | 166 s | 1.56 cm (4) | 33 764 | 7 766 | **4 444** | 2.6e-8 kg, 0 flags |
| Stub | yes, native | small hit | 10 ms | 0.33 s | none (stub has no refinement) | – | – | – | 0, 0 flags |
| Stub | yes, native | big hit | 20 ms | 0.47 s | none | – | – | – | 0, 0 flags |
| Claude Code (pass 1) | painted only | small hit | 10 ms, **launch refused** | – | – | – | – | – | 0 flags |
| Grok Build (pass 1) | painted only | small hit | 10 ms, **launch refused** | – | – | – | – | – | 0 flags |

The cut-down big-hit runs used copies of `planet-city-big-hit.json` with `durationS` 0.001 / 0.003 / 0.006, kept
outside the repo. Audit energy flags were 0 in every run.

Other numbers (Claude Code v2):
- Small hit: 0.44 kg vaporised (the slug is 0.22 kg), 304 bonds broken, peak view temperature 8 700 K, peak pressure
  1.7 GPa. A gas cloud of metal vapour and vented tower air about 30 m across by 10 ms.
- Big hit at 6 ms: 15.7 kg vaporised (the rod is 7.85 kg), 36 042 bonds broken, 75 MJ of the 240 MJ booked as lost
  energy, peak view temperature 44 700 K. Damage reaches y ≈ 45 m: the rod is used up going through the roof and
  floors 5 and 4. It has not reached the street, regolith or crust blocks by 6 ms, so the planet-block scale was
  never touched by refinement.
- Pass-1 models: no `TryLoadSceneSpec`, so the workbench paints the scene onto their canvas at **1 %** scale (160 m
  into 2.56 m, 1 cm cells). Claude Code: 5 757 cells, rock → sand, ceramic → steel. Grok Build: 3 533 cells,
  rock → Sand, steel and ceramic skipped (no match). No air on either. The launch is in scene metres, so it starts
  outside their 2.56 × 1.28 m grid and is refused. Expected (README: painting is for looking at geometry, not
  benchmarking); these models are not v2-capable.

Images: `runs/claude-code-v2/small-hit/snapshots/` and `events/`, `runs/claude-code-v2/big-hit-6ms/snapshots/`, and
the Game / Phase / material / pressure views at load in `/workspace/sand-sim-workbench-shots/planet-city/views/`.

## Subdivision problems seen (Claude Code v2)

1. **No coarse rest level below the base cell.** The base grid is uniform, so the 20 m blocks cost as much per square
   metre as the city. Refinement only goes finer than the base cell, only inside events, and never coarser.
2. **Rung cap limits the smallest projectile.** `maxRung` 4 gives 1/16 of a cell, so 1.56 cm on 0.25 m cells. The
   6 cm slug gets about 3.8 particles across (the model wants 4). A 1–2 cm projectile would be clamped to rung 4 and
   under-resolved (1–2 particles across). To go smaller you shrink the base cell for the whole 160 × 64 m grid
   (0.1 m cells = 1.02 M cells), which is what multi-scale should avoid.
3. **Cost grows much faster than sim time once things break up.** Big hit: 1 ms → 4 s, 3 ms → 42 s, 6 ms → 166 s.
   Over the same steps the rigid-body count went 3 → 169 → 4 444 while live particles fell after 3 ms (17 k → 7.8 k).
   So the time goes into fragment bodies handed off from the particle region, not into particles. The 250 000
   particle cap was never close (peak 33 764). The full 20 ms run did not finish in 11 minutes.
4. **No hand-back to base cells observed.** Neither hit settled inside its window (both events still `Running` at
   the end), so coarsening back to the base rung was not demonstrated on this scene. 452 particles were still live
   10 ms after the small hit.
5. **Sub-cell skins work.** Tower B's 10 cm skin in 0.25 m cells loads as partial cells, and the slug perforated it
   at the finest rung, as on `ship-spaced`.
6. **Vapour temperatures are unphysical** (8.7 kK small hit, 44.7 kK big hit, view max). The model's notes already
   cover no dissociation and the gas front clamp. They get worse at 240 MJ.
7. **Grid-only metrics miss the event.** `max_temperature_k` stays at 293 K while the view shows 44 kK. That metric
   reads only base-grid cells, not particles or gas.

Stub: loads and steps both hits, but it has no refinement, so it only proves the plumbing.

## Questions for Jon

1. Outdoor atmosphere: open grid edges drain it, so I made the planet airless with air only inside buildings. Do you
   want an atmosphere? That needs a closed or periodic edge option in the format or the model.
2. Gravity: I used uniform 9.81 m/s² (Earth-like but airless). Moon (1.62) or Mars (3.71) instead?
3. Coarse blocks: should the v2 scene format get per-region base cell sizes (e.g. a `cellSizeM` per op, or
   "coarse regions"), so the planet can really be big cells? That changes the format for every v2 model.
4. Do you want a finer variant (0.1 m cells, 1.02 M base cells) with a 2.5 cm slug, to see the cost of shrinking the
   whole grid instead of refining?
5. Is 7.8 km/s ("orbital") the speed you meant, or should these match the 15 km/s bench hits?
6. The big hit cannot run its 20 ms in 10 minutes on Claude Code v2. Should I keep 20 ms (it shows the cost
   problem) or cut the committed scenario to ~5 ms so it finishes?
7. Materials: "concrete" is `rock` (bonded) and "glass" is `ceramic`, because the v2 list has neither. OK?
8. The Scene combo labels this `(official v2)` because of its format. Should workbench-authored files in that format
   get their own label (e.g. `(v2 format, workbench)`)?
