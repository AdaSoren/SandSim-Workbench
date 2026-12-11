# Extra sim versions and gas options

## Models in the Model dropdown

| name (`--model`) | display name | sourceRepo | branch | built at (Dec 2026) |
|---|---|---|---|---|
| `stub` | Stub (no physics) | built in | | |
| `claude-code` | Claude Code | `../claude-code` | `model/claude-code` | aba0a6a |
| `claude-code-v2` | Claude Code v2 | `../claude-code-v2` | `model/claude-code-v2` | efa62bc (M6d) |
| `claude-code-v2-float-trial` | Claude Code v2 - float trial | `../claude-code-v2` | `test/float-trial` | fa9e921 |
| `claude-v2-gas-leftovers` | Claude Code v2 - gas leftovers (float, M6h, ambient boundary) | `../claude-v2-gas-leftovers` | `feature/ambient-boundary` | f26675a (M6h + ambient-air boundary) |
| `grok-build` | Grok Build | `../grok-build` | `tools/grok-build` | 27363a0 |

All of these build live from their branch tip (see README "How models are loaded"). Rebuild to pick up new commits, and
`dotnet run --project src/SandSim.Runner -- list` shows the commit each one was built from.

- **float trial**: single precision on top of M6d (simulation in float, contact-normal edge fix, node totals and audit
  ledgers kept double).
- **gas leftovers**: the gas leftovers on top of the float trial, up to M6h: persistent gas workers, gathered gas faces
  and CPU pinning (the options below), plus jam lift. Since 12 Dec it builds from `feature/ambient-boundary` (M6h plus
  the ambient-air boundary for `"boundary": "ambient"` scenes; see docs/planet-city-variants.md).
- `experiment/gas-leftovers` is not a separate model. It points at efa62bc, the same commit as `model/claude-code-v2`.

The two new models have no frozen snapshot under `models/<name>/source` (unlike the scored entrants), so they need their
repo next to the workbench. To add one: `git -C ../claude-code-v2 archive <commit> | tar -x -C models/<name>/source`.

All three v2 versions report the harness name `sandsim-v2`, so the `scenarios/v2/` files run on any of them with `--model`.
A bare `sandsim-v2` still resolves to `claude-code-v2`.

## Gas options (gas leftovers only)

The M6e+ sim reads three `SimConfig` settings from the `SANDSIM_CFG` environment variable (`Name=value;Name=value`) when
it creates a simulation (every scene load):

| option | default | what it does |
|---|---|---|
| `GasPool` | on | Runs the gas step's parallel loops on persistent worker threads instead of `Parallel.ForEach`. 8-40% faster on the gas rows at 6 threads, same results. Off gives the M6d / float-trial gas path back. Pinning needs it on. |
| `GasGather` | off | Gathered gas faces: each face writes into per-cell side slots and every tile runs in one loop, instead of 4 colour passes. Same results to the last bit. Off because it measured 5-9% slower at 6 threads (8-16% at 1). Falls back to the scatter on grids it can't pack. |
| `GasPinCpus` | empty (off) | Pins each gas thread to one logical CPU, in list order (`0,2,4,6,8,10` puts 6 threads on one hyperthread of each P-core of the i7-13620H; the full order is `0,2,4,6,8,10,1,3,5,7,9,11,12-15`). Only acts with `GasPool` on and `SANDSIM_THREADS` > 1 (the sim's default is 6). Off because it showed no gain here. Same results. |

**App**: Sim panel, **Gas options** (under the Model dropdown, shown only for models that have them). Each control has
a hover tooltip with the full explanation. **Apply (reload model + scene)** reloads the model and the current scene so the
new sim picks the options up; this resets the sim state, launched events and any armed scenario. The header shows what
the loaded sim was created with (e.g. `Gas options: GasGather=True; GasPinCpus=0,2,4,6,8,10`, yellow when not
default), and so does the Model dropdown preview. The status line also reports them after each load.

**Runner and app command line**: `--gas-pool on|off`, `--gas-gather on|off`, `--gas-pin LIST|off`, on any runner command:

```
dotnet run --project src/SandSim.Runner -- run scenarios/v2/accept/g4-blast-habitat.json --model claude-v2-gas-leftovers --gas-gather on --gas-pin 0,2,4,6,8,10
dotnet run --project src/SandSim.Runner -- smoke --gas-gather on        # other models report "left out"
dotnet run --project src/SandSim.App -- --model claude-v2-gas-leftovers --gas-pin 0,2,4,6,8,10
```

`bench --threads N` sets `SANDSIM_THREADS`, which pinning depends on.

### How the options are kept away from the other models

`SANDSIM_CFG` is shared by the whole process, and the older models (claude-code-v2 M6d, the float trial, claude-code,
grok-build) throw `SANDSIM_CFG: no config <name>` for a setting they don't have. So the workbench never leaves the variable
set globally:

- A model lists the options it has in `model.json`: `"simOptions": ["GasPool", "GasGather", "GasPinCpus"]`. Only
  claude-v2-gas-leftovers does.
- `ModelCatalog.Load` builds `SANDSIM_CFG` for the model it is loading, using only the options that model lists. It
  keeps the value for as long as the model is loaded and puts the previous value back on unload, the same way it
  handles `AppContext.BaseDirectory`.
- If you start the app or runner with `SANDSIM_CFG` already set (for example `GasGather=True`), the gas options in it
  become the starting choices, so the panel shows them and can turn them off. They are taken out of the variable for
  models that lack them. Other settings in it (e.g. `HighFidelity`) are passed through unchanged.
- The app shows a grey note under the Model dropdown when a chosen option was left out for the loaded model. `smoke`
  and `run` print the same thing.

Tests: `tests/SandSim.Workbench.Tests/SimOptionsTests.cs` (including a check that M6d really does refuse `GasGather`
without the filter). Screenshot check: `dotnet run --project src/SandSim.App -- --model claude-v2-gas-leftovers --shot
runner-output/gas-options-panel.png --shot-script options`.
