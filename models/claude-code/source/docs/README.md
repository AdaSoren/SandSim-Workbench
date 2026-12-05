# Design docs

These are copies of the package docs, included so this repository is usable on
its own (for example if you were given only the git bundle).

- [architecture-2d.md](architecture-2d.md) — the design to implement,
  including the sub-phase plan in §10.
- [research.md](research.md) — background research and prior art.
- [FAQ.md](FAQ.md) — shared Q&A. The coordinator (Marie) maintains this;
  models may read it but must not edit it.
- [RESULTS-TEMPLATE.md](RESULTS-TEMPLATE.md) — per-model results log
  template, filled in by the coordinator after a run.

Start with [`../HANDOFF.md`](../HANDOFF.md) if it is present, or
[`../../HANDOFF.md`](../../HANDOFF.md) if you are inside the hand-off package
folder layout (`sand-sim-handoff/repo`).

## Changelog

- **5 Dec 2026** — Starter retargeted to .NET 10 (`net10.0`, plus a root
  `global.json` with `rollForward: latestMajor`). Added neutral testing
  tools: the `ISimHarness` interface and a physics-free stub in
  `SandSim.Core/Harness`, ImGui tools in `SandSim.App`, the headless
  `SandSim.Runner`, example `scenarios/`, and harness / runner / contract
  tests. HANDOFF.md §9a now asks models to wire their sim into the
  interface by the end of Phase 1 and keep it working; they may extend it
  but not break it. Materials must be defined in a JSON data file loaded at
  startup (schema chosen by the model and documented in `NOTES.md`); the
  harness refers to materials only by id, name and colour. The phase plan
  and go / no-go tests are unchanged.
  Launcher defaults are applied when a scene loads (a missing reset had left
  projectiles starting off the grid, reported as "smaller than one cell").
  From Phase 6, a harness launch must refine around a sub-cell projectile
  rather than refusing it.
