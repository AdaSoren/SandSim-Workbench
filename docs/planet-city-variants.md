# planet-city variants: atmosphere, dome, underground

Jon's ask: "can you do a much larger scene, same city is fine, but more planet, and an atmosphere. then do the same
with a dome with atmosphere inside it, and another with an underground city."

| File | What |
| --- | --- |
| `scenes/planet-city-atmosphere.json` | The city on the surface of a much larger planet, with open-air atmosphere above the ground. It uses the ambient-air boundary (`"boundary": "ambient"`), so the air holds at rest on claude-v2-gas-leftovers; older models load it with vacuum edges and the air drains out (see "Ambient-air boundary"). |
| `scenes/planet-city-dome.json` | The same planet and city under a ceramic dome holding air. Vacuum outside. |
| `scenes/planet-city-underground.json` | The same planet with the city in a lined cavern full of air, 34 m under the surface. Vacuum above. |
| `tools/planet_city_variants.py` | Generator. It reads `scenes/planet-city.json` and writes all three files. Run `python3 tools/planet_city_variants.py` to regenerate, or add `--check` to confirm the committed files match its output. |
| `tests/SandSim.Workbench.Tests/PlanetCityVariantTests.cs` | Tests: each scene validates, has the same planet, has planet-city's city ops shifted by a constant offset, and has air only where expected. The dome and cavern are checked sealed (a flood fill from the grid edge reaches no gas cell). The stub, Claude Code v2 and the gas-leftovers model all load each scene natively, and the air is still there after one step. |
| `src/SandSim.Runner/Hold.cs` | `SandSim.Runner hold`: loads a scene at rest and steps it with no events. It logs gas cells and air mass per region, cells whose material changed, step wall time and memory, and can save PNGs. All measurements below came from this command. |

Like planet-city, these files use the official v2 scene format, so they appear in the Scene combo as
`planet-city-atmosphere  (official v2)` and so on. They are workbench scenes, not official brief scenes. They load
natively on the v2 models: Claude Code v2, the float trial and gas leftovers.

## Shared layout

**Grid 640 m × 256 m, 0.25 m base cells: 2560 × 1024 = 2 621 440 cells**, 16 times planet-city (4× wider, 4× taller).
Uniform gravity 9.81 m/s², exterior vacuum, 293 K. The base cell is unchanged, so the city has the same detail.

**Planet** (the same in all three; the generator checks that it reproduces planet-city's blocks when run at 160 m width):

| Layer | y (m) | Pattern |
| --- | --- | --- |
| Topsoil | 131 – 132 | loose regolith (rock, bond `none`) |
| Crust, 6 courses | 101 – 131 | 4.75 × 4.75 m blocks on a 5 m pitch, 0.25 m regolith joints, alternate courses staggered 2.5 m |
| Bedrock, 10 courses | 1 – 101 | 19.5 × 9.5 m blocks on a 20 m pitch, 0.5 m joints, alternate courses staggered 10 m |
| Bedrock base | 0 – 1 | bonded rock |

That is 132 m of planet (planet-city: 32 m), 320 bedrock and 768 crust blocks. In planet-city the ground is 32 m deep
and the city spans 92 m of a 160 m grid. Here the planet is about 4× deeper and the city covers about a seventh of
the width.

**City**: planet-city's street slab and every op after it (towers A and B, the water tank, blocks C and D, the kiosks
and the air inside the buildings), copied unchanged except for a shift of **dx = 260 m** (a multiple of both block
pitches, so the city sits on the blocks as before). The shift in y is **dy = 100 m** on the surface (atmosphere,
dome) and **dy = 20 m** in the cavern. The street runs from x 280 to 372, with its centre at x 326.

**Air** is ideal-gas air at 293 K with an isothermal hydrostatic profile, p = 101 325 Pa × exp(−h / H) where
H = R T / g = 8.57 km. Each 0.25 m cell row is its own gas strip, so the profile is exact per row (1.4 % lower at the
top of the atmosphere, 0.6 % at the top of the dome). The city's building air ops come after the strips and are
unchanged, so building interiors are at 101 325 Pa at every height, as in planet-city.

### How the shapes are made (format limits)

The format has rect, shell, disc and gas ops only. Later ops overwrite earlier ones, and a gas op fills only cells
that hold no material at that point (it replaces gas already there). So:

- **Dome**: a full ceramic disc of radius 68 m, then a vacuum disc of radius 67 m, both centred at street level
  (x 311, y 132). The planet ops come next and overwrite the lower half, which leaves a 1 m half-ring. Two 1 × 6 m
  ceramic footings take its feet down through the topsoil into the crust. The air is one gas strip per cell row,
  clipped to the inside of the ring, so no air lands outside the dome.
- **Cavern**: a bonded rock block (the lining) the size of the cavern plus 2 m, with an elliptical top drawn as one
  rect per cell row. The hall (a vacuum rect) and the elliptical vault (one vacuum rect per row) are carved out of
  it. Then the air strips, then the city. The lining is needed because the planet's joints are unbonded regolith,
  which slides at 45°: without the lining, joint regolith exposed in the walls and roof would pour into the cavern.
- **Lake** (atmosphere and dome): a bonded rock bed 0.5 m thick drawn one rect per cell row (the basin shape widened
  by 0.5 m). Inside it the basin is carved out row by row (vacuum rects), then filled with water (bond none) up to
  0.5 m below the rim. The two rows above the water get hydrostatic air strips. The bed is there for the same reason
  as the cavern lining: loose topsoil and joint regolith would slump into the water.

## The three variants

### planet-city-atmosphere

The city on the surface at y 132. Air fills everything above the ground, 124 m of sky (1.27 M gas cells, 94.8 t per
metre of depth). The pressure is 101 325 Pa at the ground and 99 870 Pa at the top edge (y 256).

**Ambient-air boundary ("walls made of air").** The scene has `"boundary": "ambient"`: beyond the grid edges the air
continues at each edge cell's load state, so the open atmosphere neither drains nor moves at rest, while blasts,
gas, debris and projectiles still leave through the edges. Below the ground the edges are closed to gas (the ground
continues). See "Ambient-air boundary" below. Before this option the edges were vacuum and the air drained out in
about a second (kept below as "Atmosphere drain (before the ambient boundary)"); models without the option still
do that.

### planet-city-dome

A 1 m ceramic half-ring, inner radius 67 m (span 134 m, 67 m high), centred 15 m left of the city (x 311) so the
lake fits inside it. Its feet go 6 m into the ground; the right wall is 6 m from the city's edge, as before. (Since
the sandbox-fixes-and-fuels work, now on main; until then the dome had an inner radius of 52 m and was centred on the city, and the
air and speed figures below are for that dome.) Vacuum outside and above.

### The lake (atmosphere and dome)

A basin left of the city, rim at x 250 to 272 m (22 m wide), 3.5 m deep. Its sides slope about 1 in 1.6 down to an
11 m flat floor. It is lined with a 0.5 m bonded rock bed, and liquid water at 293 K fills it to 0.5 m below the
rim, with air above. The basin is 8 m from the street. The claude-v2-c model loads the air touching the water
already saturated with water vapour, so the lake does not evaporate at rest. Dry air over water would take its
vapour in the first step, and that pressure kick keeps the whole atmosphere awake. Generated by
`tools/planet_city_variants.py` (LAKE_* constants).

### planet-city-underground

A cavern 104 m wide, with vertical walls rising 34 m above the street (y 52 to 86) and a 10 m elliptical vault above
them (apex at y 96). It is lined with 2 m of bonded rock (floor, walls and vault), and the street slab lies on the
lining floor. Above the vault apex are 36 m of solid ground up to the surface at y 132: the 2 m lining, 3 m of
bedrock, the 6 crust courses (30 m) and 1 m of topsoil. Air fills the cavern, hydrostatic from 101 325 Pa at the street. There is
vacuum above the surface and 50 m of planet below the cavern.

## Ambient-air boundary

Jon: "for the planet-city-atmosphere box it in, can we have walls made of air so things will flow/cross, but air/gas
won't leak out?" A solid wall would stop debris and projectiles and reflect blast waves, so the edges are made of
air instead.

**Scene field.** An optional top-level field in the v2 scene format, next to `exterior`:

```json
  "exterior": "vacuum",
  "boundary": "ambient",
```

Absent (every other scene) or `"exterior"`: as before, everything beyond the grid edges is the `exterior` material
(vacuum). `"ambient"`: ambient air beyond the edges. Any other value fails validation. It is a new field rather than
a new `exterior` value because `exterior` is checked as a material name and every model reads it as one. Code:
`SceneSpec.Boundary` / `SceneSpec.AmbientBoundary` in `src/SandSim.Harness/SceneSpec.cs` (the same file as in the
model repo), and `ISimHarness.SupportsAmbientBoundary` (default `false`).

**What it does (claude-v2-gas-leftovers, `feature/ambient-boundary`).** Every grid-edge face gets a ghost cell, fixed
at load from the edge cell inside it:
- *Air* where the edge cell held gas: that air at rest, at the edge cell's pressure, temperature and composition,
  so a hydrostatic atmosphere meets a hydrostatic exterior. The face flux is a Riemann problem between the cell
  and still ambient air: waves and gas go out (no solid-wall reflection), and a low or high pressure at the edge
  is refilled from, or vented to, the ambient.
- *Ground* where the edge cell held matter (the planet below y 132): the ground continues, so gas cannot pass.
- *Vacuum* where the edge cell was empty: open to vacuum, as before.

Matter is not affected. Projectiles, debris and particles that leave the grid leave the scene, booked as outflow,
exactly as before. Mass and energy crossing an ambient face in either direction are booked as boundary exchange
(the injected mass and energy of the audit, the same ledgers as the vacuum edge), so the audit balances. Two extra
steps make an open atmosphere sleep, in ambient scenes under gravity only: at load the open-air rows are levelled
into the solver's exact discrete hydrostatic balance (5.5 Pa at most here; 495 rows), and the gas sleep test
ignores rounding-level changes (1e-6 of the pressure impulse). The thermal step no longer radiates heat to space
out through an ambient edge. Details in the model's NOTES ("Ambient-air boundary").

**Older models.** Claude Code, Claude Code v2, the float trial, Grok Build and the stub ignore the field: they load
the scene as before, with vacuum edges, and the air drains out as in the table below. The workbench adds the load
warning "this model has no ambient-air boundary: the grid edges are vacuum, so open air drains out" (app status
line, `SandSim.Runner hold`). Tested: an ambient scene loads and steps on every model
(`tests/SandSim.Workbench.Tests/AmbientBoundaryTests.cs`).

## Results

Measured with `SandSim.Runner hold` (no events, scene at rest) on this laptop (16 cores, 16 GB, about 5 GB free;
other work running), one run at a time. claude-v2-gas-leftovers is the live build of `experiment/gas-leftovers-float`
(ad9bb6f, default gas options), except the row marked "ambient", which is the live build of `feature/ambient-boundary`
(f26675a, 12 Dec, about 9 GB free). claude-code-v2 is the live build of M6d. "Step" is one outer step. At dt 1 ms,
a 3 s run is 3 000 steps.

| Scene | Model | Load | RSS after load | Step wall (dt) | Peak RSS (3 s) | At rest after 3 s |
| --- | --- | --- | --- | --- | --- | --- |
| planet-city (reference, 640 × 256 cells) | gas leftovers | 0.2 s | 73 MB | 8 ms (1 ms) | 115 MB (0.2 s) | – |
| planet-city-dome | gas leftovers | 0.6 s | 310 MB | **70 ms** (1 ms) | 2.05 GB | air 100.0 % (66 340 cells, 4 983 kg/m), 0 solid cells changed, audit mass unchanged |
| planet-city-dome | Claude Code v2 | 0.6 s | 352 MB | **72 ms** (1 ms) | 3.05 GB | the same |
| planet-city-underground | gas leftovers | 0.6 s | 294 MB | **67 ms** (1 ms) | 1.93 GB | air 100.0 % (68 062 cells, 5 113 kg/m), 0 solid cells changed, audit mass unchanged |
| planet-city-underground | Claude Code v2 | 0.6 s | 333 MB | **74 ms** (1 ms) | 3.01 GB | the same |
| planet-city-atmosphere, **ambient** | gas leftovers (f26675a) | 0.7 s | 325 MB | **44 ms** (1 ms; 42–49 ms per 0.5 s) | 2.16 GB | **air 100.0 %** (1 268 126 cells, 94.8 t/m; ground band, top band and tower B 100.0 %), 0 condensed cells changed, audit mass unchanged; 298–448 gas tiles awake (building interiors), the sky asleep |
| planet-city-atmosphere, vacuum edges (before) | gas leftovers (ad9bb6f) | 0.7 s | 323 MB | **0.93 s** (1 ms), 5–11 s (10 ms) | 0.88 GB (2.5 s) | draining, see below; 0 solid cells changed |
| planet-city-atmosphere | Claude Code v2 | 0.8 s | 384 MB | 8.6–12 s (10 ms) | 0.99 GB (0.5 s) | draining at the same rate |

- **Dome and cavern hold.** Over 3 s on both models, neither the dome nor the cavern lining moved a cell. The air
  mass inside stayed at 100.0 %, with no gas outside the dome or above the surface. The v2 models anchor
  undamaged structure where it stands and only check weakened structure for load, so a structure that is intact at
  load stands at rest by design. The real test of the arches would be a hit (see Questions).
- **Atmosphere with ambient edges.** 3 s at 1 ms took 133 s of step wall time (mean 44 ms per step, max 1.26 s),
  21× faster than the draining version (0.93 s per step) and about 1.6× as fast as the dome and cavern were on
  ad9bb6f. (18b6307 ran it at 36 ms per step; f26675a steps tiles next to the sleeping sky at the finest
  time-step level, see below, which costs about 8 ms here.) The open sky sleeps. What stays awake (346–448 of 80 000 gas tiles) is the air inside the buildings: the
  city's air ops set 101 325 Pa at every height, which is not hydrostatic, so it keeps moving a little inside
  the sealed rooms. Memory grows as before at rest: 2.16 GB peak RSS, 0.87 GB live after a full collect at 3 s.
- **Blast noise in a sleeping sky (found and fixed).** The first edge-blast pictures (18b6307) showed a diamond of
  kPa noise running ahead of the blast wave at 2.5–3 km/s. Cause: with local time stepping, a coarse gas tile put
  its whole interval's flux into a sleeping neighbour at once, and each tile that woke next to the front did it
  again. Fixed in f26675a (ambient scenes only): a tile next to sleeping gas steps at the finest level. In the
  model test the disturbance 2.5 ms after a 200 kJ blast now reaches 3.58 m, the same as with the sky kept awake
  (8.7 m before). Pictures: `edge-blast/` (fixed) and `edge-blast-18b6307/` (before), `pressure_t0.025s.png`.
- **Speed (before the ambient boundary).** The dome and cavern run at about 14 outer steps per second, roughly 70× slower than real time: 3 s of
  sim took 3.5 minutes. That is about 9× the per-step cost of planet-city for 16× the cells, because most of the
  rock and the sealed air sleep. The atmosphere is about 13× slower again, at roughly 15 minutes of wall time per
  sim second. Its 1.27 M air cells are all moving (they are draining), so none of them sleep. On the 2× test grid
  (320 × 128 m, 0.34 M air cells) it ran at 0.23 s per 1 ms step, 4× faster.
- **Memory.** RSS grows while the scene steps at rest and levels off after about 2 s: 2 GB (gas leftovers) and 3 GB
  (Claude Code v2) for the dome and cavern. After 3 s on Claude Code v2, 1.27 GB of the managed heap was still
  live after a full collect (about 0.4 GB at load). No event was running, so this is model state, not event frames.
  It fits in this laptop's free memory one scene at a time, but not alongside other heavy jobs (see Questions).
- **Size decision.** I kept the suggested 640 × 256 m (Jon, 12 Dec: keep it for now). The dome and cavern are
  workable at that size, and with the ambient boundary so is the atmosphere.
- **Dome and cavern sleep (finding, not changed).** The ambient work showed that air layered by gravity never went to
  sleep in the v2 models: the gravity terms cancel only to float rounding, above the gas sleep tolerance. The fix
  (levelling at load, a rounding floor for the sleep test) is switched on for ambient scenes only, so the dome and
  cavern are unchanged and their air stays awake (see Questions).

Images (not committed): `runner-output/planet-city-variants/<scene>-<model>/`. Each folder has the material,
pressure and Game views, full scene and cropped to the city, at load and at the end of the run. The ambient run:
`runner-output/ambient-boundary/hold-atmosphere-gas-leftovers/`, its log next to it, and a blast near the right edge
in `runner-output/ambient-boundary/edge-blast/` (the 18b6307 runs are kept next to them with that suffix).

### Atmosphere drain (before the ambient boundary)

What happens with vacuum edges: the atmosphere scene before it had `"boundary": "ambient"`, and on any model that
does not support the field. Air left in the atmosphere scene (claude-v2-gas-leftovers, dt 10 ms; dt 1 ms gives the same numbers to 4 digits).
Mass is the ideal-gas sum p / (R T) over the gas cells, per metre of depth. "Ground 20 m" is the band from y 132 to
152 across the whole width, buildings included. Claude Code v2 matched gas leftovers to 0.1 % at every report up to
0.5 s.

| Sim time | All gas (incl. buildings) | Mean p, all gas cells | Ground 20 m | Top 20 m (y 236–256) | Tower B / block D interiors | Wall per 10 ms step |
| --- | --- | --- | --- | --- | --- | --- |
| 0 | 94.8 t/m (100 %) | 100.6 kPa | 100 % | 100 % | 100 % | – |
| 0.25 s | 70.0 % | 63.0 kPa | 90.9 % | 41.5 % | 100 % | 8.9 s |
| 0.5 s | 44.4 % | 33.0 kPa | 50.0 % | 35.4 % | 100 % | 11.3 s |
| 0.75 s | 24.9 % | 14.8 kPa | 26.7 % | 23.9 % | 100 % | 10.0 s |
| 1.0 s | 15.4 % | 7.7 kPa | 17.5 % | 13.6 % | 100 % | 8.6 s |
| 1.5 s | 7.1 % | 2.8 kPa | 10.0 % | 5.4 % | 100 % | 7.4 s |
| 2.0 s | 3.6 % | 1.3 kPa | 6.0 % | 2.6 % | 100 % | 6.3 s |
| 2.5 s | 2.0 % (outdoor air about 1.5 %) | 0.8 kPa | 4.3 % | 1.3 % | 100 % | 5.3 s |

250 steps took 32 minutes (1 949 s of step wall time), with a peak RSS of 0.88 GB.

The outflow is supersonic at the top and side edges, and a rarefaction runs down into the column at the speed of
sound (343 m/s, so it crosses 124 m of sky in about 0.4 s). Half the air is gone after about 0.45 s and over 90 %
after 1.5 s. The sealed buildings keep their air. With more headroom the column takes longer to empty, but only in
proportion to the headroom: on the 2× grid (66 m of sky), 12.2 % was gone after 50 ms, against 6.4 % here. There is
no scene-only way to keep an open atmosphere in place with vacuum edges; that is what the ambient boundary is for.


## Running them

- In the app, pick `planet-city-atmosphere  (official v2)` (or `-dome`, `-underground`) with a v2 model.
- Headless, at rest:
  `SandSim.Runner hold --model claude-v2-gas-leftovers --scene planet-city-dome --seconds 2 --every 0.25 --region dome=273,132,379,186 --png DIR --crop 260,110,392,190`
  (regions and crop are in scene metres; `--dt 0.01` gives the same air numbers as the model's 1 ms step, but with
  fewer outer steps). `--metric KEY` (repeatable) adds model metrics to each report row, e.g. `gas_active_tiles`,
  `ambient_rows_levelled`, `ambient_level_max_dp_pa` on gas leftovers.
- The atmosphere at rest, as measured above:
  `SandSim.Runner hold --model claude-v2-gas-leftovers --scene planet-city-atmosphere --seconds 3 --every 0.5 --region ground20=0,132,640,152 --region top20=0,236,640,256 --region towerB=310,132,316,162`
- Hits: the planet-city scenarios aim at planet-city coordinates. To use them on a variant, add (260, 100) to the
  target (260, 20 underground) and change `scene`. No scenarios ship for the variants.

## Questions for Jon

1. ~~Open atmosphere~~: answered (12 Dec), the ambient-air boundary above.
2. ~~Size~~: answered (12 Dec), kept at 640 × 256 m for now.
3. **Load tests.** The v2 models treat undamaged structure as anchored, so "holds at rest" is guaranteed by design.
   Do you want scenarios that hit the dome and the cavern roof to see whether they fail realistically?
4. **Memory growth at rest.** On Claude Code v2 the live heap grows from about 0.4 GB to 1.3 GB over 3 s with no
   event running. Worth a look on the model branches?
