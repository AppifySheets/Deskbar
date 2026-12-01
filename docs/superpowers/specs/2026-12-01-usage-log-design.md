# Usage log

[Deskbar task 3206e543](https://deskbar.app/task#3206e543-0be4-4b56-bba8-3a6d43b3d5c7). Petre approved the
proposal and its [mockup](https://claude.ai/artifact/JLQfCRxF2wHPMhmjXKxWeb) on 2026-12-01 with "okay".

## The problem

"Usage and throttling needs to have a log, so I can clearly see what happened, when, why."

On 2026-11-30 two things on the bar could not be explained from the bar:

- Waiting tasks read "Waits to resume: usage held until 20:36". Petre asked "20:36? Why?" and guessed a compaction.
  The real cause was the usage alarm's hold. Fast burn tripped at 19:52 with 15.1 points in 15 minutes, stayed
  tripped until about 20:06, and every 30-second check moved the hold's end to 30 minutes after the last trip. Only the
  trace (off by default, and about 500 MB) said so.
- The footer read 14 running task sessions against a cap of 6. The manager had run `task start --anyway` 24 times at
  20:09 and 20:10. Nothing on the bar said that those sessions went past the pace on purpose.

Deskbar keeps several partial records already: the trace, `wakes.log` (wakes that went out), `keep-warm.json`
(rounds), the latest reading in `state.json` and the tasks' status lines, which are overwritten. None of them answers
"what happened to usage and throttling between 19:50 and 20:40, and why" in one place.

## What this builds

Two pull requests.

1. The log, `deskbar.cmd usage log`, the reasons on the bar, and starts past the pace counted apart. This document.
2. A Usage log window opened from the bar's usage line, as in the mockup. Designed in detail once PR 1's lines are
   real.

## The log

One file in the state folder, `usage.log`, always on (not behind `trace.on`), kept 14 days. One line per event,
tab-separated: the time (UTC, round trip), the kind, the task (`-` for none) and the text. The text is one plain
sentence that says what happened and why, with the task's title in it when there is a task. Titles are written at
record time so a line still reads right after the task is renamed or deleted.

The same pattern as `WakeLog`: kept in memory and in the file, appended as events come, rewritten without old lines
at start and about once a day, safe from any thread, and a file that cannot be written costs the record and never the
decision. Lines this build cannot read are skipped.

### What is recorded

| Kind | When | Text, for example |
| --- | --- | --- |
| `reading` | The meter reads a new five-hour or week figure: the whole percent moved, or the window reset | Read 26% of the five-hour window (resets 00:50), week 67%; reckoned 27.1% |
| `pace` | The pace or its mode changes (the line `CurrentPace` already traces) | Pace 2 to 1 of 6: 58 points left over 4.6 h at 10.0 points an hour a session affords 1.3 sessions |
| `alarm` | A usage alarm signal trips | Usage alarm: fast-burn, 15.1 points in 15 minutes |
| `hold` | The alarm's hold starts, takes another signal, moves its end by 5 minutes or more, ends by itself, or is let go | Hold moved to 20:36: fast-burn still tripped at 20:06; it lets go 30 minutes after the last trip |
| `waits` | A task gets one of Deskbar's waiting lines: waits to start, waits to resume, stopped at the reserve, told to carry on after it, held by you, stopped on the usage limit, paused while the machine is busy | Page header buttons waits: Waits to resume: usage held (fast-burn) until 20:36 |
| `goes` | That line leaves the task | Page header buttons goes after 41 min waiting (Waits to resume: usage held (fast-burn) until 20:36) |
| `message` | One of Deskbar's own messages is held for a slot, let go, or dropped while held | The manager's comment to Search number lookup waits for a slot (1 running, pace 1 of 6) |
| `anyway` | A task is started past the pace with Start anyway, from the menu or `task start --anyway` | Started anyway, past the pace (held: fast-burn): Chat live progress; its session is asked to carry on |
| `keep-warm` | A keep-warm ping goes, and when its cost is known | Kept 85% hold warm: 0.3 points (wrote 31K of 312K) |
| `compact` | A session is compacted before a resume | Compacted Subtask mark tiles before its resume, 412K to 38K tokens |
| `wake` | Every wake the wake ledger records | Woke Chat live progress: user-comment |

The `waits` and `goes` pair is read from the tasks' status lines on every session poll, not wired into each road
that writes them. Every road that holds a task back already writes one of a handful of Deskbar lines
(`ResumeQueuedLine`, `StartQueuedLine`, `ReserveStop.Line`, `ReserveStop.CarryOnLine`, `ReserveStop.HeldLine`,
`LimitLine`, `BusyPause`'s lines), so one diff per poll covers them all, including roads added later. A line that
changes only in its words (the pace's "allows 1 session now" becoming "allows 2") is not logged again: the pace
change is its own event. A line that changes kind (held by the alarm, then stopped at the reserve) is.

Why a task went is the wake that follows it: `goes` is followed by `wake` with the road's name.

### `deskbar.cmd usage log`

Prints the log, oldest first, in local time:

```
> deskbar.cmd usage log --since 1h
19:52:04  alarm      Usage alarm: fast-burn, 15.1 points in 15 minutes
19:52:04  hold       Hold on for fast-burn until 20:22; it lets go 30 minutes after the last trip, or now with usage-hold off
20:06:31  hold       Hold moved to 20:36: fast-burn still tripped
20:09:43  anyway     Started anyway, past the pace (held: fast-burn): Chat live progress; its session is asked to carry on
```

`--since` takes minutes, hours or days (`30m`, `2h`, `1d`); the default is 2 hours. `--task <id>` keeps one task's
lines. `--kind <kind>` keeps one kind. Listed in `ControlUsage` like every other command.

## Every time on the bar says why

The times the bar shows:

- The footer's "resets 00:50" is the window's reset, which the words already say.
- "Waits to resume: usage held until 20:36" did not say what holds it. It becomes "usage held (fast-burn) until
  20:36", naming the hold's signals. The bar's tooltip for the usage line already carries the full reason.
- "usage reserve until the 14:50 reset", "week reserve until Fri 03:00", "Stopped on the usage limit until 13:18" and
  keep-warm's "ping received · 20:00" already say what the time is.
- "At this rate the window runs out at HH:mm" already says why.

So the one change is the held line. The log carries the rest of the story: when the hold started, each time its end
moved and why.

## Starts past the pace, counted apart

`StartAnyway` (the menu's Start anyway and `task start --anyway`) remembers the task it started past the pace. While
that task's session runs, the footer's count splits it out: "8/6 +6 anyway" rather than "14/6", and the tooltip
names the tasks started anyway. They still take slots (the free-slot count is every running session), and the
tooltip says so: the split explains the number, it does not make those sessions free. The mark goes when the session ends its turn or the task closes. Petre's own clicks,
comments and starts are not counted apart: they have always been outside the cap, and the tooltip says so already.
Each start anyway is a line in the log (`anyway`), with what held the pace at that moment.

## Not in this PR

- The Usage log window (PR 2).
- Changing any decision. This PR only records and words them.

## Tests

Core tests for the log's line format, parse, prune, `--since` filter and every text helper; App-side logic is thin and
covered by the Core helpers it calls. The hold's "moved" rule (5 minutes or more) and the waits/goes diff are pure
functions in Core with their own tests.
