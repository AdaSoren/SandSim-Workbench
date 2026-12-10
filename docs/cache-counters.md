# Cache-miss counters (proof of concept)

The workbench can read the CPU's hardware performance counters around every sim step and show, per step, how many
cache misses the step caused. It is a proof of concept for a similar readout in Pulsar4X's performance window.
Use it to check whether a model's data layout (for example the gas code's) is cache-friendly.

**Linux only.** Counting is off by default.

## Where to find it

- **App:** the **Performance** window (starts collapsed). Tick *Count cache misses per step*. While it is on, the Sim
  panel also shows the last step's misses under "Last step".
- **Runner:** `SandSim.Runner run <scenario.json> --counters [--counter-scope process|sim-thread]` writes
  `counters.csv` (one row per outer step) next to `audit.csv`, adds the totals to `summary.json`
  (`countersEnabled`, `countersAvailable`, `countersReason`, `counterTotals`), and prints totals and per-step means.
  When counters are unavailable, the run carries on and prints the reason.

## What the numbers mean

The kernel's four generic hardware events are counted. Only user-space work is counted (`exclude_kernel`), because
that is all `perf_event_paranoid = 2` allows.

| Number | Meaning |
|---|---|
| Cache misses | `PERF_COUNT_HW_CACHE_MISSES`. On Intel this is **last-level cache** (L3) misses: memory reads that had to go to DRAM. L1/L2 misses that hit L3 are not counted here. |
| Cache references | `PERF_COUNT_HW_CACHE_REFERENCES`: last-level cache lookups, on Intel. |
| Miss rate | misses / references. Sequential access over a big array is usually well under 60% (Jon's 256 MB sequential walk: 2.30 M / 4.22 M = 54.5%). Random access is much higher (random walk: 40.5 M / 54.1 M = 74.8%). A low rate with very few references can also just mean the data fits in L2. |
| Cycles, instructions | Core cycles and instructions retired during the step. |
| Misses / 1000 instr (MPKI) | Misses per thousand instructions. This compares across steps of different sizes better than raw misses. Rough guide: under 1 is cache-friendly; 10 or more means the code is mostly waiting on memory. |
| IPC | Instructions per cycle. A memory-bound loop sits well under 1; a compute-bound loop on a P-core reaches 2 to 4. |
| Counter overhead | Wall time spent reading (and switching) the counters around the step. It is not included in the step's wall time. |
| multiplexed | The kernel had more events than hardware counters and time-shared them during the step. The count is then scaled up by enabled/running time (the same estimate `perf stat` gives). |

**Per step** means just the model's `Step` call (or the scenario player's step, which may also launch scheduled
events). Audit reads, snapshots and timeline capture are outside the window.

## How it works

`src/SandSim.Workbench/PerfCounters.cs`:

- `LinuxPerfCounters.Open` calls `perf_event_open` (syscall 298 on x64, 241 on arm64, through libc `syscall`) once
  per event, per thread, and per core type. Settings: `pid` = the thread, `cpu = -1`, `inherit = 1`, `exclude_kernel`,
  `exclude_hv`, and `read_format` = value + time enabled + time running.
- **Whole-process scope** lists `/proc/self/task` and opens a counter on every thread that exists at that moment, with
  `inherit` set. Threads started later are counted by their creator's counter. With `pid = 0` alone, only the opening
  thread and its future children would be counted. The UI thread and existing thread-pool workers would be missed, which
  is probably why counts without inherit looked far too low.
- **Sim-thread scope** opens with `pid = 0` on the sim thread (`inherit` set). It counts the sim thread and threads it
  starts afterwards. Thread-pool workers that already existed are **not** counted, so a model that uses
  `Parallel.For` is under-counted in this mode. Use whole-process scope for such models.
- **Hybrid CPUs (Jon's i7-13620H):** a generic hardware event without a PMU type only counts while the thread runs on
  one core type. When `/sys/bus/event_source/devices/cpu_core` and `cpu_atom` exist, each event is opened once per
  PMU (the PMU type goes in config bits 32-63, the kernel's "extended type") and the two are summed. So a thread is
  counted on P-cores and E-cores. If the kernel refuses the extended type, the plain event is used instead. The
  Performance window shows which PMUs are in use. Nothing is pinned to a CPU (`cpu = -1`), because opening per core was
  unreliable on that chip.
- Each read gets `(value, time_enabled, time_running)` per file descriptor. The difference between two reads is scaled
  by Δenabled/Δrunning when the counter was multiplexed, then summed over threads and PMUs.
- Anything that fails (not Linux, unknown CPU architecture, libc missing, `ENOENT`, `EACCES`/`EPERM`, `ENOSYS`,
  too many files, ...) produces an `UnavailableCounterSource` with a plain-words reason. Nothing throws into the UI.
  If only some events open (some VMs expose cycles and instructions but not cache events), the missing ones show
  as `n/a` with a note.

`src/SandSim.Workbench/StepCounters.cs`:

- `StepCounterRecorder` reads the counters immediately before and after each step. It keeps the last step, a rolling
  history of 200 steps (for the plots) and running totals. It is used by `SimSession` (sim thread) and by the runner.
  It opens the counters on the thread that steps, which matters for sim-thread scope.
- *Counters on only during steps* enables the counters (ioctl `PERF_EVENT_IOC_ENABLE`) right before each step and
  disables them right after. The per-step numbers cover the same window either way. The option only keeps idle time
  out of the counters (running totals, multiplexing bookkeeping). It costs one ioctl per file descriptor per switch.
- `CounterFormat` formats counts, percentages and the CSV rows.

### What is included in a step's count

- **Whole process (default):** everything every thread did in user space while the step ran. That includes the UI and
  render threads drawing frames meanwhile, and the GC. For long steps the UI's share is small. For tiny steps it can
  dominate. In the Runner there is no UI, so the counts are close to the model's own.
- **Sim thread:** the sim thread and the threads it starts, without the UI. Pre-existing pool workers are missed, so
  this scope suits single-threaded models.

### Cost

In whole-process scope the app has roughly 30-50 threads. With 4 events and 2 PMUs that is a few hundred file
descriptors, and each read is that many `read` calls. I expect a few hundred microseconds extra per step, but this is
untested, since no counters were available while writing it. The window shows the measured overhead. That cost is why counting is off by default.

## Limitations

- **Linux only.** Windows has no equivalent a normal program can call: per-process PMU access there goes through ETW
  kernel sessions or a kernel driver (Intel VTune, AMD uProf), both of which need admin rights. macOS has only the
  private `kperf` framework, which needs root. On those systems the window shows "unavailable" with the reason.
- **Containers and VMs** usually don't expose the PMU, and `perf_event_open` fails with `ENOENT`. The machine this was
  written on is one of these, so real numbers were never seen during development. Only the unavailable path and the
  maths were exercised (with a fake counter source in the tests).
- `perf_event_paranoid` above 2 (some distros ship 3 or 4) blocks counting. The reason text says which setting to
  change.
- The generic cache events are last-level cache only. Per-level counts (L1d misses, for instance) need
  `PERF_TYPE_HW_CACHE` events, which are not wired up.
- Model threads started by a thread that had no counter (a race between listing threads and opening counters) are
  missed. Toggling counting off and on re-lists the threads.

## Tests

`tests/SandSim.Workbench.Tests/CacheCounterTests.cs` covers: miss rate, MPKI and IPC maths (including missing
counters and zero denominators); parsing the 24-byte read and multiplex scaling; the `perf_event_attr` bytes; formatting
and CSV; the recorder (deltas per step, 200-step roll-over, enable/disable gating, reopen on option change, and a
throwing source becoming unavailable); `SimSession` with a fake source; the runner's `counters.csv`; and the real
`LinuxPerfCounters.Open`. That last test accepts either outcome: unavailable with a reason (here) or real counts (Jon's
laptop). No test needs hardware counters.

## Questions for Jon

1. **Off by default.** I made counting opt-in because whole-process reads cost a few hundred microseconds per step.
   Should it be on by default in the workbench, or remember the last setting?
2. **Whole process vs sim thread.** The default scope is whole process (it matches your Python test and catches model
   worker threads), but it includes the UI's own misses. Would you rather default to sim thread, or have a third mode
   that counts only the sim thread plus the model's worker threads? That mode needs the models to name their threads.
3. **Hybrid split.** P-core and E-core counts are summed. Do you want them shown separately? They are already read
   separately, so that is a small change. It would show whether the gas code's misses land on E-cores.
4. **Last-level only.** The generic events count L3 misses. Do you also want L1d misses (`PERF_TYPE_HW_CACHE`,
   L1D/read/miss)? That needs two more counters per thread.
5. **History length.** The rolling history is 200 steps. Is that enough, or should it follow the Event timeline's frames?
6. **Runner scope.** `--counters` is on `run` only. Should `bench` log counters per run too? It would add columns to
   `bench.csv`.
7. **Per-substep or per-phase numbers.** To find out *which part* of a step (the gas pass, rigid bodies, ...) misses,
   the model would have to call into a counter hook around its own phases. That means a small optional
   `ISimHarness` extension. Is that worth doing for Pulsar4X, or are per-step numbers enough?
8. **Please run it once on your laptop** (`SandSim.Runner run scenarios/stub/stub-bullet-hull.json --counters`, then a
   real model scenario). Check that the extended PMU type opens on your kernel: the description should read
   `PMU cpu_core+cpu_atom`. If it says `PMU cpu`, the kernel refused it and only one core type is counted.
