# SandSim results log

The coordinator fills in one copy of this template after each model
finishes (for example `docs/results/<model>.md`). Do not put one model's
results in another model's working copy. Scoring weights are TBD later.

Token counts are **as reported by the tool** and are **not directly
comparable across vendors**. Record the vendor or product that produced
the numbers.

Times are Pacific/Auckland unless noted.

## Run

| Field | Value |
| --- | --- |
| Model name / product | |
| Vendor | |
| Version or id (if known) | |
| Branch | `model/<name>` |
| Commit (final) | |
| Reference environment | Jon's Linux x64 laptop, .NET 10 |
| Operator / coordinator | Marie |
| Start (Pacific/Auckland) | |
| End (Pacific/Auckland) | |
| Wall-clock time | |
| Human interventions | (count) |
| FAQ entries used or added | (e.g. Q1, Q2) |
| Notes path | `NOTES.md` |

## Tokens and cost

| Field | Value |
| --- | --- |
| Tool or dashboard that reported tokens | |
| Input tokens | |
| Output tokens | |
| Other token categories (if reported) | |
| Total tokens (if reported) | |
| Cost (USD) | |
| Cost (NZD) | |
| FX rate and date (USD→NZD) | |
| Notes on what the counts include or omit | |

If the tool reports more than one total (for example cached vs billed
input), record each figure and say which is which. If no token or cost
figure was available, write “not reported” rather than leaving a blank
or inventing a number.

## Interventions

List each human intervention (Marie or Jon stepping in: a new clarifying
answer, an unblock, a restart, a manual fix, or extra instruction beyond
the package and the FAQ as it then stood). Reading an existing FAQ entry
does not count.

| # | When (Pacific/Auckland) | Who | What happened |
| --- | --- | --- | --- |
| 1 | | | |

## Sub-phase checkpoints

Use one of: `passed`, `failed`, `partial`, `not attempted`.
`partial` means some of the go / no-go was met and the rest was not;
say what in the notes column. A later `passed` does not count if an
earlier checkpoint is `failed` or `not attempted`.

| Sub-phase | Result | Automated test | Notes |
| --- | --- | --- | --- |
| 1a Scene and data model | | | |
| 1b CA motion under downward gravity | | | |
| 1c Gravity as a vector | | | |
| 2a Coarse field and audit | | | |
| 2b Conduction and radiation | | | |
| 2c Expansion, convection, and vents | | | |
| 3a Bond lattice and fracture | | | |
| 3b Rigid shards | | | |
| 3c Delayed failure in the slow layer | | | |
| 4a Local frames | | | |
| 4b Several frames | | | |
| 4c Sources | | | |
| 5a First and last frames | | | |
| 5b Replay by re-sim | | | |
| 6a Coexisting rungs | | | |
| 6b Refine and coarsen | | | |
| 7a Per-component metrics | | | |
| 7b Damage fraction | | | |

Last sub-phase honestly passed:

Stopped because:

## Scoring

Weights are TBD. Do not assign a numeric score in this log until a
weighting is agreed. Qualitative comments may go here.

## Coordinator comments
