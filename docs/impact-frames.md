# Impact frames: recording the impact itself

Jon's 10 mm plastic BB at 10 km/s into ship-spaced (claude-code-v2) jumped from 72 us to 1.072 ms in the Event
timeline. The 72 us frame shows the BB in flight. The 1.072 ms frame already shows the gap full of plastic vapour.
The impact happened in between and was not recorded.

## Diagnosis

The outer step during an event is `min(event frame step = 1 ms, approach cap)`. The approach cap is
`2 cells x 4 cm / 10 000 m/s = 8 us`. It applied only until `predicted contact + 8 x cap`.

The contact prediction was wrong for this shot. `ProjectileTrack.Create` walks the flight in half-cell samples and
rasterises the projectile with `EventGeometry.CellsInPolygon`, which tests cell centres. A 1 cm BB on 4 cm cells
usually covers no cell centre. The first two samples found no cells, so the track recorded
**"left the scene after 2 us"** and **no contact** (`pack make` now prints this: `predicted contact after Infinity us,
exit after 2 us`). The approach cap therefore ended at `2 us + 8 x 8 us = 66 us`. The step that started at 64 us was
the last fine one, and everything after 72 us used the 1 ms event frame step. The real contact is at about 106 us,
so the impact and its first millisecond fell inside one 1 ms step.

The old dt sequence (outer steps):

| steps | start (us) | dt (us) | model sub-steps per step | event state |
|---|---|---|---|---|
| 0-8 | 0 .. 64 | 8 | 5-6 (min internal dt 2 us) | Pending |
| 9 .. | 72, 1072, 2072, ... | 1000 | ~2000 (min 0.2 us) | Running |

Two related points:
- **Pending vs Running.** It doesn't matter for the stepping: both count as active, so the caps apply either way.
  The model reports Pending in flight and Running from contact (the step 104 -> 112 us in the new run).
- **Sub-steps.** The model subdivides each outer step itself, at 5-6 sub-steps per 8 us in flight and 26-41 during
  the impact. A 1 ms outer step is 1500-2400 internal steps. The physics is resolved either way; only the recording
  (one frame per outer step) was coarse.

## Fix (workbench only, no model or physics changes)

1. **Sub-cell projectiles.** When the outline covers no cell centre, the track uses the cell under the projectile's
   centre. The BB's contact is now predicted at 106 us, and the model goes Running in the step 104 -> 112 us.
2. **Impact fine span.** From the predicted contact, the fine approach step continues for **Impact fine span**
   (default **0.25 ms**). After that, each step is 1.5x the last until it reaches the event frame step:
   `dt = fine + 0.5 x (time since the span ended)`, which grows geometrically. If no contact was predicted, the span
   starts when the model first reports the event past Pending.
3. **Budget.** At the moment of impact, the span is shortened if the timeline can't hold it. The limit is the frames
   left under the frame budget and the memory cap (at the size of the last frame), less the easing steps and a
   quarter of the budget kept back. It never goes below the original 8 fine steps. The cut is reported in
   `SimSession.ImpactNote`, in the Event timeline under the setting, in `pack make`'s output and in the package
   manifest. For Jon's shot (3.8 MB frames, 256 MB cap = 66 frames), 0.25 ms (32 frames) was cut to 0.176 ms
   (22 frames). With `--mem-mb 1024` a full 1 ms span (125 frames) fits.
4. **Setting.** **Impact fine span (ms)** sits in the Event timeline window under "Approach cells / frame".
   0 restores the original stepping rule: 8 fine steps past predicted contact, then the event frame step.
   - Packages store `impactFineSpanS`, `impactEaseFactor` and `impactNote` in `settings`, plus `steps.csv`, the
     outer-step log: sim time, dt, the model's sub-steps and smallest internal dt, wall time, event states.
   - Animation specs hold no stepping settings, so they are unchanged.
   - Runner: `pack make ... --impact-span S (0 = off) --impact-ease F --approach-cells N`.
5. **Runner tools used for the comparison.**
   - `pack sheet` makes contact sheets: one row per package, columns at sim times, with repeated frames outlined in red.
   - `pack same FILE i j` compares two frames of a package.

## Jon's shot, before and after (frozen claude-code-v2 @ ea78a40)

| | before (old stepping) | after (default 0.25 ms span) | after (1 ms span, 1 GB cap) |
|---|---|---|---|
| frames | 30 | 49 | 150 |
| frames after 72 us, up to 1.1 ms | 0 | 36 | ~125 |
| outer steps after contact | 1000 us each | 8 us x 23, then 11, 16.5, 24.8, 37.1, 55.7, 83.5, 125, 188, 282, 423 us | 8 us x 125, then easing |
| event 1 ends | merged into a fragment event 2 at 10.07 ms; event 2 settles at 16.07 ms | settles at 1.535 ms | settles at 1.703 ms |

Outputs are in `/workspace/sand-sim-workbench-shots/impact/`:
- **Packages:** `before-old-stepping.sandpack`, `after-impact-span.sandpack` and `after-1ms-span.sandpack`, plus
  `*-steps.csv` for the two new-code runs. The before run predates the step log.
- **Contact sheets:** `sheet-material.png`, `sheet-temperature.png`, `sheet-damage.png` and `sheet-speed.png`. Each has
  rows before / after / 1 ms span and columns from 72 us to 1.2 ms, cropped to x 1.6-3.4 m, y 3.4-5.0 m around the
  contact point (1.99, 4.16) m.
- **Per-frame PNGs:**
  - `after-default-frames/<overlay>/f000NN.png`: frames 12-48, from 88 us (just before contact) to 1.53 ms.
  - `before-old-frames/`: frames 9-12 of the old run.
  - `after-default-harness/`: the last step frame and the harness "event 1 last" frame.

What can now be seen developing:
- **104-136 us:** the BB reaches the 2 cm aluminium bumper and punches through. Damage first appears in the bumper at
  112 us and spreads over the next frames.
- **160-280 us:** a hot plastic plume (temperature, speed) forms behind the bumper and fills the 40 cm gap. In the
  old run this was the "space filled with plastic" that appeared all at once.
- **~280 us onward:** motion and damage reach the 4 cm inner hull. Speed shows a wave spreading along it. Damage marks
  appear on the inner wall from about 400 us, and the plume cools from its edges.

## The step size changes the outcome

Wherever the outer steps are the same, the results are bit-identical: frames 0-10 (to 72 us) of the old and new runs
match exactly (`pack diff`). After that, the outcome depends on the outer step:
- With 1 ms steps, event 1 runs to 10.07 ms, hands off to a fragment-impact event 2 and ends at 16.07 ms.
- With fine steps, event 1 settles at 1.5-1.7 ms and no event 2 appears.
- Two fine-step runs agree with each other closely: the plume and damage look the same, settling at 1.535 vs 1.703 ms.

Reading the frozen source, the event settles only when it has no particles and no bodies left, and that is checked
once per outer step (`Simulation.Events.cs` settling). The model also sub-steps per outer step. So the outer step is
part of this model's result, not only of the recording. This is reported, not changed; models are out of scope.

## The harness "last" frame that shows an undamaged hull

This is explained from the frozen source, read only. `SandSimHarness.GetEventFrame(Last)` returns
`BuildSnapshot(ev, ev.Frames[^1])`. `BuildSnapshot` starts from the event's **background, captured at launch**, and
pastes in the frame's crop. The crop (`EventCrop`) covers only where the event is active at that moment: its bodies,
its live particles and a source's box. The event settles exactly when it has no particles and no bodies, so the
recorded "last" frame has an empty crop and is just the launch-time background.

`pack same` confirms it in every run. The "event 1 last" frame equals the "event 1 first" frame except for the one
cell where the BB was stamped. Event 2's last frame equals its first bit for bit. The live step frames (the timeline's
step frames) show the real state, which is why the step at 10.072 ms shows the bitten crate and the wall band. This
is a model-side design choice (local frames); the workbench records both frames exactly.

## Questions for Jon

1. **Default span.** 0.25 ms fine plus easing gives the first ~1.4 ms after contact in about 35 frames for this shot.
   Should the default be longer (e.g. 1 ms) with a bigger default memory cap (frames of big scenes are ~4 MB)?
   Default kept: 0.25 ms, 256 MB.
2. **Memory cap.** For big scenes the cap, not the frame budget, limits the span. Should the timeline store only the
   changed region per frame (a diff against the previous frame)? That would allow many more fine frames. Not done.
3. **Easing factor.** 1.5x per step is fixed in the UI; the runner has `--impact-ease`. Expose it in the UI?
4. **Outer step changes the outcome** for claude-code-v2: settling is checked per outer step. Pass this to the model's
   authors? With finer steps the impact settles in ~1.6 ms instead of handing off to a 6 ms fragment event.
5. **Harness last frames.** Flag harness "last" frames that equal the launch background (as here) in the Event
   timeline, or hide them? Left as recorded.
6. **The "off" setting** restores the old stepping rule, but keeps the fixed contact prediction for sub-cell
   projectiles. A bug-for-bug "old" mode was not kept. OK?
