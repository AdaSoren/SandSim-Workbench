# Game view gas colours: heat, brightness, alpha

Jon: "the game view also shows both the nitrogen and plastic as a deep orange, we might want to change that".
The Game view drew every gas cell with the Pressure view's heat ramp, so the material was ignored. Air at 1 atm and
plastic vapour at 1 atm got the same orange.

## Modes

| Mode | Gas cell colour | Amount shown by |
|---|---|---|
| **heat** (default, unchanged) | Pressure heat ramp, 80% over the background | ramp position |
| **brightness** | gas material's hue at full HSV value × `v` | `v = 0.15 + 0.85·t` |
| **alpha** | gas material's hue at full value, blended over the background with opacity `a` | `a = 0.15 + 0.85·t` |

- `t` is the same 0..1 amount the heat ramp uses: gas pressure on the Pressure overlay's default range (1 Pa to 10 MPa,
  log scale), or density (0.01 to 20 000 kg/m³, log) where there is no pressure overlay. 1 atm gives t ≈ 0.71.
- "Full HSV value" means the material colour scaled up so its brightest channel is 255. Hue and saturation stay the
  same, so a dark material colour (nitrogen's grey-blue) is not lost. A pure-black gas colour is drawn mid-grey.
- The 0.15 floor keeps the thinnest gas visible.
- Solids, liquids and vacuum look the same in all three modes.

Code: `CompositeViews.GasColour`, `GasColourMode` (src/SandSim.Workbench/CompositeViews.cs).

## Which species data is used

The harness exposes no per-species overlay. There are only Material, Temperature, Pressure, Density, ComponentId,
Damage, Speed and BodyId, so a mass-weighted species mix is not possible from the workbench side.
For a gas-only cell, Claude Code v2 writes the **dominant gas species** to the Material overlay. That is the species
with the largest per-species density in the cell (`DominantGas` in Simulation.Frames.cs; read only, not changed).
Both material modes use that species' material colour. A cell with any condensed mass shows the condensed material
and its own phase. Gas sharing that cell is not drawn.

## Where to find it

- **App:** View panel → pick **Game** → a **Gas colour** combo appears above the Materials list (heat (pressure
  ramp) / material, brightness / material, alpha). It has a tooltip, and the text under the legend describes the current mode.
- **Animation window:** with "Use the main view's overlay" ticked it follows the View panel. Otherwise it gets its own
  **Gas colour** combo under Overlay when the overlay is Game.
- **Animation spec:** `render.gasColour` = `heat` | `brightness` | `alpha`. Specs saved before this change have no
  such field and load as heat. Packages store the spec, so a package's animation keeps its mode.
- **Runner:**
  - `anim ... --gas alpha` overrides the spec.
  - `pack export ... --overlays game --gas heat,brightness,alpha` writes one folder per mode.
  - `pack sheet ... --overlay game --gas heat,brightness,alpha` writes one row per package per mode.
  - `views` now also writes `_game-brightness.png` and `_game-alpha.png`.
- **App screenshot hook:** `--shot-package FILE --shot-frame N --shot-gas alpha`.

## What the comparison images show

Under `/workspace/sand-sim-workbench-shots/gascolour/`:

- `side-by-side-contact.png`: the plastic BB shot with the new impact stepping (`impact/after-impact-span.sandpack`).
  Contact crop x 1.6..3.4 m, y 3.4..5.0 m. Rows: heat / brightness / alpha. Columns: 88 µs (before impact),
  280 µs (vapour coming through the hole) and 1.112 ms (vapour spread through the gap).
- `side-by-side-original-package.png`: the same for the original package
  (`packages/plasticBB-ship-spaced-claude-code-v2.sandpack`) at 72 µs and 1.072 ms.
- `frames/{game,game-brightness,game-alpha,material,pressure}/f000NN.png`: whole-grid frames 12, 36, 42 and 46 of the
  new package.
- `app-game-alpha.png` and `app-game-brightness.png`: the app showing the package in each mode, with the selector.

In heat mode the 1 atm nitrogen cabins and the plastic vapour are the same orange. In both material modes the cabins
are nitrogen grey-blue and the vapour in the gap is plastic pale yellow. The colour changes inside the plume (white/grey
near the hole, yellow further out) show where the dominant species changes.

**Brightness and alpha look almost the same here.** The background is near-black (6, 6, 10), and blending towards a
colour over black is the same as scaling its brightness. The formulas only differ by that small background tint.
In a 2D grid nothing else lies behind a gas cell, so alpha can only differ visibly over a non-black backdrop.

## Questions for Jon

1. **Default mode:** heat is still the default, as asked. Should the Game view default to one of the material modes
   now that nitrogen and plastic vapour can be told apart?
2. **Brightness vs alpha are near-identical on our black background.** Should alpha blend over something else (a dim
   checker, a light backdrop colour, a starfield or hull image in a real game), or do we drop one mode? Until there is
   a backdrop, brightness is the simpler one to keep.
3. **Amount scale:** both modes use the Pressure view's range (1 Pa to 10 MPa, log), so 1 atm cabin air is drawn at
   about 76% brightness/opacity. Would you rather 1 atm be "full", or the cabins drawn faint so vapour plumes stand out
   (e.g. a range of 1 Pa to 1 atm, or density instead of pressure)?
4. **Floor:** the faintest gas is drawn at 15% brightness/opacity. Higher or lower?
5. **Species mix:** only the dominant species is available. Is it worth adding a per-species overlay (or a "second
   species" fraction) to the harness, so mixed cells can be blended by mass? That would be a harness/model change, so I
   left it out.
6. **Full-value hue:** gas colours are scaled up to full value before dimming, so nitrogen's dark grey-blue reads as a
   light grey-blue at high pressure. Should the material's own colour be the maximum instead, so gas is never brighter
   than its material swatch?
7. **Gas in condensed cells:** a cell holding any condensed mass shows that material, never the gas sharing it. Is
   that fine for the game look?
