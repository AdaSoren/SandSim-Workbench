# SandSim starter

A blank 2D falling-sand / material-sim host for a model-comparison exercise.
The window, Dear ImGui, and SDL3 2D renderer come from a reusable library
adapted from Pulsar4X. There is **no simulation yet** — that is the work
described in the hand-off brief.

Start at [`HANDOFF.md`](HANDOFF.md). The design to implement is
[`docs/architecture-2d.md`](docs/architecture-2d.md). Background research is
[`docs/research.md`](docs/research.md). Shared Q&A lives in
[`docs/FAQ.md`](docs/FAQ.md); the results log template is
[`docs/RESULTS-TEMPLATE.md`](docs/RESULTS-TEMPLATE.md). If this repository
sits inside the hand-off package, the same files also exist at `../HANDOFF.md`
and `../docs/`.

## Layout

- `src/SandSim.Core` — simulation logic (empty aside from a CPU framebuffer).
  No SDL or ImGui references. Keep sim code here.
- `src/SandSim.App` — executable: streams the framebuffer to a nearest-neighbour
  SDL texture and shows the ImGui testing tools (sim controls, overlays and
  legend, inspect, brush, event launcher with preview, first / last frame
  viewer, live audit graph). See HANDOFF.md §9a.
- `src/SandSim.Core/Harness` — `ISimHarness`, the sim-agnostic interface the
  testing tools drive, plus event specs, scenarios, the audit tracker, overlay
  colours, and a physics-free stub (`Harness/Stub`).
- `src/SandSim.Runner` — headless scenario runner (PNG snapshots + CSV).
- `src/SandSim.Tests` — xUnit tests against Core: harness, runner, and
  contract tests that run against every registered harness. Add tests for
  each sub-phase's go / no-go criteria.
- `scenarios/` — example scenario JSONs for the stub.
- `src/Sdl3ImGui` — reusable SDL3 window + ImGui platform/renderer backend.
  Leave the vendored natives in `src/Sdl3ImGui/Libs` alone.

## Build, test, and run

Requires the .NET 10 SDK (`global.json` rolls forward to a newer installed SDK).

```bash
export PATH="$HOME/.dotnet:$PATH"
export DOTNET_ROOT="$HOME/.dotnet"

dotnet build SandSim.sln -m:2
dotnet test SandSim.sln -m:2
dotnet run --project src/SandSim.App -m:2
dotnet run --project src/SandSim.Runner -- run scenarios/stub-bullet-hull.json --out runner-output/bullet
```

On Linux, if the process starts but cannot load `libSDL3` or `cimgui`, point
the loader at the build output (the Sdl3ImGui project already copies natives
there):

```bash
export LD_LIBRARY_PATH="$PWD/src/SandSim.App/bin/Debug/net10.0:${LD_LIBRARY_PATH:-}"
```

On a box with no Wayland session, you may also need `SDL_VIDEODRIVER=x11`.
`libSDL3_ttf` needs system `libfreetype` and `libharfbuzz` even though the
app uses ImGui's built-in font (the window initializes TTF the same way
Pulsar does).

Keyboard shortcuts: Space toggles play / pause, `.` steps once.

## Packages and versions

The UI stack vendors assemblies and natives rather than NuGet references,
except for the test project's xUnit packages.

| Component | Version | Location |
| --- | --- | --- |
| ImGui.NET | 1.92.7.1 (Dear ImGui 1.92.7) | `src/Sdl3ImGui/Libs/ImGui.NET.dll` |
| cimgui | 1.92.7 | `Libs/linux-x64/cimgui.so`, `Libs/win-x64/cimgui.dll` |
| SDL3-CS | 3.4.2.0 (`3.4.2+45c4585e…`) | `src/Sdl3ImGui/Libs/SDL3-CS.dll` |
| libSDL3 | 3.5.0 (`SDL-3.5.0-32cf5fe`) | `Libs/linux-x64/libSDL3.so*`, `Libs/win-x64/SDL3.dll` |
| libSDL3_image | 3.5.0 (`libSDL3_image.so.0.5.0`) | linux-x64 / win-x64 |
| libSDL3_ttf | 3.3.0 (`libSDL3_ttf.so.0.3.0`) | linux-x64 / win-x64 |
| OpenGL binding | none | SDL3 2D renderer is used instead |
| xunit (tests only) | 2.9.2 | NuGet |
| PNG / JSON (runner) | BCL only (`System.IO.Compression`, `System.Text.Json`) | no package |

The renderer is SDL's 2D renderer (`SDL_CreateWindowAndRenderer` +
`SDL_RenderGeometry`), not a raw OpenGL / Silk.NET / OpenTK backend.

Linux `.so` soname aliases in `Libs/linux-x64` are git symlinks to the real
file. Windows natives are under `Libs/win-x64`. macOS natives are not included.

## Provenance of the UI library

`src/Sdl3ImGui` is adapted from Pulsar4X at combo12
`c28fb72a4b3dd19d70de75bc5837f0ce5778b107`, namespace changed from
`Pulsar4X.Client` to `Sdl3ImGui`. See the comments in those files and
[THIRD_PARTY.md](THIRD_PARTY.md). Do not change the vendored libraries.

## License

MIT, same as Pulsar4X. See [LICENSE](LICENSE),
[licenses/Pulsar4X.LICENSE](licenses/Pulsar4X.LICENSE), and
[THIRD_PARTY.md](THIRD_PARTY.md).
