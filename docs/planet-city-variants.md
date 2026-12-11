# planet-city variants: atmosphere, dome, underground

Jon's ask: "can you do a much larger scene, same city is fine, but more planet, and an atmosphere. then do the same
with a dome with atmosphere inside it, and another with an underground city."

| File | What |
| --- | --- |
| `scenes/planet-city-atmosphere.json` | The city on the surface of a much larger planet, with open-air atmosphere above the ground. The air drains out through the grid edges (see "Atmosphere drain"). |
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

- **Dome**: a full ceramic disc of radius 53 m, then a vacuum disc of radius 52 m, both centred at street level
  (x 326, y 132). The planet ops come next and overwrite the lower half, which leaves a 1 m half-ring. Two 1 × 6 m
  ceramic footings take its feet down through the topsoil into the crust. The air is one gas strip per cell row,
  clipped to the inside of the ring, so no air lands outside the dome.
- **Cavern**: a bonded rock block (the lining) the size of the cavern plus 2 m, with an elliptical top drawn as one
  rect per cell row. The hall (a vacuum rect) and the elliptical vault (one vacuum rect per row) are carved out of
  it. Then the air strips, then the city. The lining is needed because the planet's joints are unbonded regolith,
  which slides at 45°: without the lining, joint regolith exposed in the walls and roof would pour into the cavern.

## The three variants

### planet-city-atmosphere

The city on the surface at y 132. Air fills everything above the ground, 124 m of sky (1.27 M gas cells, 94.8 t per
metre of depth). The pressure is 101 325 Pa at the ground and 99 870 Pa at the top edge (y 256).

**Atmosphere drain (the limitation).** The grid edges are open to vacuum in the v2 models (outflow is booked), and
the format has no closed or periodic edge. So this atmosphere starts leaving through the top and side edges at the
first step. Measured on claude-v2-gas-leftovers, half the air is gone after about 0.45 s and over 90 % after
1.5 s (see "Atmosphere drain" below). The buildings are sealed, so they keep their own air.

### planet-city-dome

A 1 m ceramic half-ring, inner radius 52 m (span 104 m, 52 m high), centred on the city. Its feet go 6 m into the
ground. The farthest building point is tower A's top-left roof corner, 43 m from the dome centre (tower B's top corner is
34 m away), so the dome clears every building by at least 9 m. Air inside: 66 340 gas cells, about 5.0 t per metre. Vacuum outside and above.

### planet-city-underground

A cavern 104 m wide, with vertical walls rising 34 m above the street (y 52 to 86) and a 10 m elliptical vault above
them (apex at y 96). It is lined with 2 m of bonded rock (floor, walls and vault), and the street slab lies on the
lining floor. Above the vault apex are 36 m of solid ground up to the surface at y 132: the 2 m lining, 3 m of
bedrock, the 6 crust courses (30 m) and 1 m of topsoil. Air fills the cavern, hydrostatic from 101 325 Pa at the street. There is
vacuum above the surface and 50 m of planet below the cavern.

## Results

Measured with `SandSim.Runner hold` (no events, scene at rest) on this laptop (16 cores, 16 GB, about 5 GB free;
other work running), one run at a time. claude-v2-gas-leftovers is the live build of `experiment/gas-leftovers-float`
(ad9bb6f, default gas options). claude-code-v2 is the live build of M6d. "Step" is one outer step. At dt 1 ms, a
3 s run is 3 000 steps.

| Scene | Model | Load | RSS after load | Step wall (dt) | Peak RSS (3 s) | At rest after 3 s |
| --- | --- | --- | --- | --- | --- | --- |
| planet-city (reference, 640 × 256 cells) | gas leftovers | 0.2 s | 73 MB | 8 ms (1 ms) | 115 MB (0.2 s) | – |
| planet-city-dome | gas leftovers | 0.6 s | 310 MB | **70 ms** (1 ms) | 2.05 GB | air 100.0 % (66 340 cells, 4 983 kg/m), 0 solid cells changed, audit mass unchanged |
| planet-city-dome | Claude Code v2 | 0.6 s | 352 MB | **72 ms** (1 ms) | 3.05 GB | the same |
| planet-city-underground | gas leftovers | 0.6 s | 294 MB | **67 ms** (1 ms) | 1.93 GB | air 100.0 % (68 062 cells, 5 113 kg/m), 0 solid cells changed, audit mass unchanged |
| planet-city-underground | Claude Code v2 | 0.6 s | 333 MB | **74 ms** (1 ms) | 3.01 GB | the same |
| planet-city-atmosphere | gas leftovers | 0.7 s | 323 MB | **0.93 s** (1 ms), 5–11 s (10 ms) | 0.88 GB (2.5 s) | draining, see below; 0 solid cells changed |
| planet-city-atmosphere | Claude Code v2 | 0.8 s | 384 MB | 8.6–12 s (10 ms) | 0.99 GB (0.5 s) | draining at the same rate |

- **Dome and cavern hold.** Over 3 s on both models, neither the dome nor the cavern lining moved a cell. The air
  mass inside stayed at 100.0 %, with no gas outside the dome or above the surface. The v2 models anchor
  undamaged structure where it stands and only check weakened structure for load, so a structure that is intact at
  load stands at rest by design. The real test of the arches would be a hit (see Questions).
- **Speed.** The dome and cavern run at about 14 outer steps per second, roughly 70× slower than real time: 3 s of
  sim took 3.5 minutes. That is about 9× the per-step cost of planet-city for 16× the cells, because most of the
  rock and the sealed air sleep. The atmosphere is about 13× slower again, at roughly 15 minutes of wall time per
  sim second. Its 1.27 M air cells are all moving (they are draining), so none of them sleep. On the 2× test grid
  (320 × 128 m, 0.34 M air cells) it ran at 0.23 s per 1 ms step, 4× faster.
- **Memory.** RSS grows while the scene steps at rest and levels off after about 2 s: 2 GB (gas leftovers) and 3 GB
  (Claude Code v2) for the dome and cavern. After 3 s on Claude Code v2, 1.27 GB of the managed heap was still
  live after a full collect (about 0.4 GB at load). No event was running, so this is model state, not event frames.
  It fits in this laptop's free memory one scene at a time, but not alongside other heavy jobs (see Questions).
- **Size decision.** I kept the suggested 640 × 256 m. The dome and cavern are workable at that size. The
  atmosphere is slow at any size, because its cost is the draining air, and halving both dimensions does not change
  how it behaves (see the drain table). All three variants stay the same size.

Images (not committed): `runner-output/planet-city-variants/<scene>-<model>/`. Each folder has the material,
pressure and Game views, full scene and cropped to the city, at load and at the end of the run.

### Atmosphere drain

Air left in the atmosphere scene (claude-v2-gas-leftovers, dt 10 ms; dt 1 ms gives the same numbers to 4 digits).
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
no scene-only way to keep an open atmosphere in place, because the format has no closed or periodic edge.


## Running them

- In the app, pick `planet-city-atmosphere  (official v2)` (or `-dome`, `-underground`) with a v2 model.
- Headless, at rest:
  `SandSim.Runner hold --model claude-v2-gas-leftovers --scene planet-city-dome --seconds 2 --every 0.25 --region dome=273,132,379,186 --png DIR --crop 260,110,392,190`
  (regions and crop are in scene metres; `--dt 0.01` gives the same air numbers as the model's 1 ms step, but with
  fewer outer steps).
- Hits: the planet-city scenarios aim at planet-city coordinates. To use them on a variant, add (260, 100) to the
  target (260, 20 underground) and change `scene`. No scenarios ship for the variants.

## Questions for Jon

1. **Open atmosphere.** It drains in about a second, whatever the headroom. Should I keep it as is (an honest
   demonstration of the open edges), seal it with a lid and side walls (it would hold, but then it is a box, not a
   sky), or is it time for a closed or periodic edge option in the format and the models?
2. **Size.** 640 × 256 m runs at about 70 ms per step for the dome and cavern, and the RSS reaches 2–3 GB. Keep it,
   or go down to 320 × 128 m (2× planet-city, about 4× cheaper) so it feels quicker in the app?
3. **Load tests.** The v2 models treat undamaged structure as anchored, so "holds at rest" is guaranteed by design.
   Do you want scenarios that hit the dome and the cavern roof to see whether they fail realistically?
4. **Memory growth at rest.** On Claude Code v2 the live heap grows from about 0.4 GB to 1.3 GB over 3 s with no
   event running. Worth a look on the model branches?
