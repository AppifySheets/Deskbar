# Pace Claude sessions to the usage limit

Date: 2026-11-29. [Deskbar task 10bde425](https://deskbar.app/task#10bde425-aae2-4674-acbd-e3ef1fe061bf). Related:
task a5ec9e35 (show the current usage limits), a7604100 (what used 64% of the window), ebe5e4c6 (limit resume one by
one), 57d6d241 (`task costs --since`), c454d19a (cap by CPU), and the shipped cap from task 04cbf521
([Deskbar #742](https://github.com/AppifySheets/Deskbar/pull/742)).

## Why

Petre's words: "be mindful of the usage limits with each session. design a plan that will account for the limits and
throttle sessions based on it".

Today the only brake is `ClaudeMaxSessions`, a fixed number of sessions in flight (Petre runs it at 5). It knows
nothing about the limit itself, so it cannot tell a cheap hour from an expensive one. Two measured cases:

- 2026-11-28: the five-hour window was used up three times within minutes (task 04cbf521).
- 2026-11-29: the machine came on at 10:00 local, after the 04:10 reset, and 62% of the new window went in 18 minutes
  across 33 sessions (task a7604100). 21 limit resumes cost 40% of the window, and their first calls alone, cold-cache
  reloads of 100K to 495K tokens each, cost a third of it inside six minutes. 15 of those sessions reloaded, found
  little to do and stopped.

A fixed cap of 5 would have slowed that morning but not stopped it: the cap refills the moment a turn ends, and five big
reloads at once are several percent of the window each time. What is missing is a brake that reads how much of the
window is left and how long until it resets, and admits work at a rate that lasts until then.

## What exists to build on

Measured in the code on 2026-11-29 (`f8401021`), and checked by a second reader:

- `ClaudeSessions.Cap`, `FreeSlots()` and `AtCap()` gate the keeper's resumes (`Issue`), queued starts (`Start` with
  `capped=true`, released by `ReleaseStarts`), wrap_up and held wakes (`WakeNoteStops`), the stalled ask
  (`holdAsks: AtCap()`), and CommentWaker deliveries not written by the user (`ToInbox` puts them in the session's
  inbox instead of resuming it while `atCap()`). Subtask starts, `task start` and recurring runs come through
  `Start(capped=true)` too.
- The cap leaks in three places today, and the pace has to close them or it is not a brake:
  - The inbox is not a hold. An idle session with a live waiter reads its inbox at once and starts a turn, and
    CommentWaker knows it (it records the session as woken). So at the cap, watch nudges, deploy checks, deploy notices
    and the Stop hook's set-aside and parked nudges still start turns.
  - The manager's event wakes (`ManagerActions.Wake`) are Deskbar's own, not Petre's, yet they ignore the cap and the
    manager is not counted.
  - `task go` and `task open-session` come through the pipe, so a session or the manager can call them, and they reach
    `ResumeNow` uncapped. A limit-stopped session resumed that way pays a full reload.
- Uncapped on purpose: Petre's clicked starts (`StartUncapped`), his own comments and Reevaluate presses.
- `ClaudeRunning.Count` counts sessions listed busy with a process and with no Stop after their last prompt, plus
  anything Deskbar woke within `SessionKeeper.Grace`. The manager is left out.
- `UsageLimitProbe` runs one tiny Haiku request (`claude -p --model haiku ... --output-format json`, about 3,800 tokens,
  $0.0006) every 5 minutes, only while a limit-stopped session waits for a proof of lift. It is a yes or no test: its
  output while the limit holds was never measured, and the reset times Deskbar knows come from the transcripts' limit
  errors.
- `ClaudeUsage` and `UsageReader` parse billed calls from transcripts incrementally, and `ClaudePrices` prices them, but
  `ScanCostsIfDue` reads only the sessions of tasks that are due, every 5 minutes, and saves tasks.json each time. The
  manager and sessions with no task are not read.

## Where the numbers come from

Measured today, 11:37 local: the same probe run with `--output-format stream-json --verbose` prints a
`rate_limit_event` line before its result:

```json
{"type":"rate_limit_event","rate_limit_info":{"status":"allowed","resetsAt":1795954200,"rateLimitType":"five_hour",
 "unifiedWindows":{"five_hour":{"utilization":0.06,"resetsAt":1795954200,"status":"allowed"},
                   "seven_day":{"utilization":0.01,"resetsAt":1796425200,"status":"allowed"}}}}
```

That is the real meter for both windows: 6% of the five-hour window used, resetting at 16:10, and 1% of the week,
resetting Sat 5 Dec 03:00. It counts everything on the account, including claude.ai chat and other machines, which no
transcript on this PC can see. Its resolution is one percent. What it prints while the limit holds is not measured yet;
step 1 measures it on the next limit hit.

The other source, `rate_limits` in the status line command's input, costs nothing but would mean Deskbar owning the
`statusLine` entry in `~/.claude/settings.json`, which holds Petre's own PowerShell line, and the docs do not say
whether it runs for background sessions. Not used; it can replace the probe later.

Between readings Deskbar dead-reckons from transcripts. It learns how many API-equivalent dollars make one percent of
the window (k) from readings at least 30 minutes and 5 points apart, since a 1% resolution makes shorter spans
meaningless. The figures on hand say k is about $1.84 a percent: the window before this morning's hit 100% at $184.31,
and this morning's 62% was $114.65. Each reading resets the estimate, so drift from usage elsewhere lasts one interval
at most.

## The design

### 1. The usage meter

`UsageLimitProbe` switches to `stream-json`. Its output is then one JSON object per line, so `Answered` is rewritten to
find the `result` line instead of parsing the whole output as one document; otherwise it would always say the limit
holds. One request then serves the lift proof and the meter. A new `UsageMeter` (Core, pure) holds the latest reading
per window (utilization, resets at, read at) and the dead-reckoned estimate on top of it.

When it reads:

- at Deskbar's start, before anything is admitted;
- whenever work waits (a queued start, resume or nudge) and the last reading is more than 3 minutes old;
- every 10 minutes while any Claude session runs, the manager included;
- every 3 minutes while the five-hour window is above 60%, or the estimate has moved 5 points since the last reading;
- right after a window's reset time passes;
- and still every 5 minutes while a limit-stopped session waits for a lift, as today, whether or not anything runs.

When nothing runs and nothing waits, it does not read. That is at most about 150 readings on a busy day, about $0.09
of Haiku.

The probe is itself listed by `claude agents` as a busy interactive session. `ClaudeRunning` leaves it out by the
session id the probe's own output names, so it never takes a slot.

`deskbar.cmd usage` prints both windows, the estimate, k, the burn rate and the pace (below), with the reason for the
pace in words. Every reading and every change of pace writes a trace line when `trace.on` is set.

The meter is also what task a5ec9e35 asked to see. That session proposed one faint line above the bar's task footer:

```
5h 44% · resets 16:10 · pace 3 of 5        week 7%
```

This design uses the same line and adds the pace to it.

### 2. Dead reckoning

The estimate needs every call on the machine, so it gets its own light sum: `UsageReader` over every transcript
touched in the current window, the manager's and untasked sessions' included, every 30 seconds while sessions run. It
keeps the dollars in memory only. It does not save tasks.json or redraw the board, which stays on the 5-minute task
cost scan.

Built in step 2 with one change, measured on 2026-11-29 over that day's 61 readings: k is learned in API dollars
WITHOUT cache reads. The meter barely counts reads (a fit put them at 0.02 points a million tokens, while 553M of them
were a third of the day's plain dollars), and the unit then fits at 0.84 points a dollar with R² 0.91 against 0.52 and
0.90 for plain dollars. Per dollar Opus and Fable agree (0.88 and 0.84); per written token they do not. So the default
k is about $1.18 a point, and section 6's `reload$` for a warm session (a cache read) is close to nothing on the meter.
The reasoning and the table are in `UsageReckoning`'s header.

### 3. The pace: a cap that follows the window

`ClaudeMaxSessions` stays as the ceiling Petre sets. Under it Deskbar computes an effective cap, the number of sessions
the window can afford to keep busy until it resets, and every gate listed above reads the effective cap instead of the
setting.

The sum, recomputed once a minute:

```
left     = 100 - reserve - used - reloads already admitted but not yet seen in a reading
hours    = max(0.5, time until the five-hour window resets)
perBusy  = max(floor, percent per hour one busy session spends)
afford   = left / (perBusy * hours)
pace     = left <= 0 ? 0 : clamp(round(afford), 1, ClaudeMaxSessions)
```

So the window is spent evenly to its reset: early in a window, a few sessions at a time; near the end, more. `hours`
never goes under half an hour, because turns admitted in the last minutes spend into the next window. The pace stays at
1 or more while any budget is left, so a small remainder still lets one session work; the reserve is the hard stop.

`perBusy` is the five-hour window's burn over the last hour divided by the average number of busy sessions over that
hour, the manager and Petre's own sessions included in both, since both spend from the meter. It has a floor, so an
hour where only claude.ai chat was spending does not divide by nearly zero. Until there is an hour of data it uses a
default measured in step 0. While the pace holds, the warm-first order (section 5) admits cheaper sessions, which biases
`perBusy` low; the hour-long span and the floor limit that, and step 0 checks how much.

The weekly window is paced differently, because the machine does not run around the clock and spreading the week
evenly over 168 hours would be about twice too strict. It is a pace line: while weekly use is no more than the elapsed
share of the week plus 10 points, it does not bind. Above the line, the pace is halved; inside the weekly reserve, it is
0.

Guards against a nervous number:

- The pace only decides who may start next. It never stops a running turn, never interrupts a session and never resumes
  one to make it stop; a turn cut short wastes the context it already paid for.
  **Overridden inside the reserve (task 543e147b, 2026-11-29).** After the five-hour window ran from 75% to 99% between
  two readings, and later reached 56% within 33 minutes of a reset with 8 sessions busy, Petre asked for a hard stop at
  85% ("we need to stop at 85, one way or another") and picked option a: once the pace is inside a reserve (five-hour or
  weekly), Deskbar stops the running turn of every background task session with `claude stop`, unless the session's
  latest wake in the current window was his own (a comment, a click, Reevaluate). The session is left ended, keep-warm
  counts it as held work so its cache can stay warm, the keeper leaves it alone, and once the reserve is over it is told
  to carry on, paced like Deskbar's other deliveries. Interactive sessions and the manager are never stopped. Above the
  reserve the guard stands as written. Code: `ReserveStop` in Core, `ClaudeSessions.ReserveStop.cs` in the app.
- It moves down at once but up by at most one per minute, so a reading that jumps back does not release a crowd.
- A stale reading (older than 15 minutes while work waits) does not raise the pace: Deskbar holds the last pace and
  reads first. This matters after a restart, where the last reading may be from the night before.
- Only when no reading has ever arrived on this account (not a subscriber, or the event carries no `unifiedWindows`)
  does the pace fall back to `ClaudeMaxSessions`, today's behaviour, and `deskbar.cmd usage` says so. A probe that fails
  for a while keeps the last pace, at most 1, until it reads again.

### 4. Closing the leaks

The pace is only a brake if every automatic turn waits for it.

- A delivery not written by Petre (a watch nudge, deploy check, deploy notice, stalled ask, manager comment, set-aside
  or parked nudge) that would start a turn needs a slot, the same as a resume. Without one it waits in Deskbar, in the
  keeper's queue order, and is delivered when a slot opens. It no longer goes into an inbox that a live waiter reads at
  once. This also closes the same leak in today's plain cap.
- The manager's event wakes wait while the five-hour window is inside its reserve, unless the wake is Petre's own
  message to the manager. They do not take a slot otherwise, so the manager stays responsive; its spend still shows in
  the meter and lowers the pace for everything else.
- `task go` and `task open-session` sent by a session or the manager (a pipe call carrying a session id) go through the
  pace. Petre's clicks on the same actions stay uncapped.
- A comment from Petre on a recurring task between runs starts its fresh run uncapped, like his other comments. Today
  it goes through the capped start.
- The stalled ask was held at the cap only briefly. Under a pace that can hold for hours, a quiet task whose session
  cannot get a slot is handed straight back to Petre instead of waiting to ask its session. The hand-back costs nothing.

### 5. The reserve: room kept for Petre

The reserve, 15% of the five-hour window by default, is never spent by Deskbar's automatic work. Once
`used >= 100 - reserve`, the pace is 0. Petre's own starts, comments, Reevaluate presses and messages to the manager
still go through, so he can always get his own work done in the last 15%. The weekly window gets its own reserve, 10%
by default.

### 6. What a wake costs, and who goes first

The expensive moment is a cold reload: the first call after a session's cache expired rewrites its whole context at the
cache-write price. `UsageReader` already has each session's calls; it needs to keep, per session, the last call's
prompt size (`Input + Written + Read`) and time, and the cache lifetime of the last call that wrote to the cache (a call
that only read from it says nothing about the lifetime). Then:

```
cold     = now - lastCall.At > cache lifetime (5 min or 1 h)
reload$  = cold ? prompt * write price : prompt * read price
reload%  = reload$ / k
```

With today's prices in `ClaudePrices`, a 300K Opus 5.5 reload at the 1-hour write price ($8 a million) is $2.40, about
1.3% of the window; the same on Fable 5.2 is $4.80, about 2.6%. Two rules use the estimate:

- The reload spread: cold reloads Deskbar admits may add up to at most 10% of the window per 15 minutes, about seven
  big Opus reloads. This morning's 21 resumes would have spread over about 50 minutes instead of six.
- The queue order: `SessionKeeper.QueueOrder` keeps its order (waiting on you, in progress, backlog; important first),
  and then a warm session goes before a cold one and a small context before a big one, both ahead of the
  most-recently-updated tiebreak, which would otherwise decide everything. Starts of new tasks have no context to reload
  and go first.

An admitted reload counts against `left` at once, until a reading covers it, so a burst cannot outrun the meter.

### 7. What Petre sees

- The bar's usage line shows the pace as "pace 3 of 5". When the pace holds work back it adds the count, "4 wait", and
  its tooltip says why ("at this rate the window runs out at 14:20, before its 16:10 reset").
- A queued task's status line says why it waits: "Waits to start: usage pace" or "Waits to resume: usage pace", next to
  today's "Waits to start" for the plain cap.
- Manage, beside the max sessions box: "Pace sessions to the usage limit" (on by default) and the two reserves.
- Pipe commands, each with its ControlUsage line: `usage`, `usage-pace on|off`, `usage-reserve <percent>` and
  `usage-reserve-week <percent>`.

## What this does not do

- It does not compact sessions before a resume. That is option A from task a7604100, still open there; the reload
  spread is the cheaper half of the same saving.
- It does not cap Petre's own clicks and comments. The reserve is what protects them.
- It does not change which sessions the keeper resumes. Task ebe5e4c6 (skip a resume whose task waits on the user or has
  nothing left) is separate and stacks with this.
- It does not throttle by CPU (task c454d19a).

## What is my call

Decided here, each open to change:

1. Even pace to the reset, not a threshold rule (full cap until 70%, then shrink). A threshold rule still lets the first
   hour burn the window, which is exactly this morning's failure. The cost of even pace is that a backlog after a reset
   clears over hours instead of minutes. The alternative, clearing it in 18 minutes and then waiting four and a half
   hours for the next reset, finishes later.
2. A 15% reserve for Petre in the five-hour window and 10% in the week.
3. Petre's own actions stay uncapped, even inside the reserve.
4. The manager does not take a slot, but its automatic wakes stop inside the reserve.
5. The weekly window is paced by a pace line, not the even sum. At 1% today it will rarely bind.
6. The probe is the source, at most about $0.09 a day, rather than taking over the status line.
7. The meter line from task a5ec9e35 ships in the first pull request of this work, since the pace needs the meter
   anyway. a5ec9e35 is then done by it.

## The plan

Each step is one pull request off main, in this order. Steps 1 and 2 change no behaviour, so they ship while step 0
measures.

0. Measure the defaults (no code beyond the trace lines of steps 1 and 2). Over three windows, log readings against
   transcript dollars to check that k is stable within about 20% from window to window and across models, and log
   `perBusy` per window, held and unheld. If k is not stable, dead reckoning is dropped and the probe reads every 3
   minutes while sessions run. The numbers become the defaults of step 3.
1. The meter. `UsageLimitProbe` on `stream-json` with `Answered` rewritten for it, `UsageMeter` with the reading
   schedule, the probe left out of `ClaudeRunning`, `deskbar.cmd usage`, the trace lines, the last reading kept in
   state.json, and the bar's usage line without the pace. Measures the refused event on the next limit hit. Closes task
   a5ec9e35.
2. Dead reckoning. The 30-second sum over every transcript of the window, k learned per window, the burn rate,
   `perBusy`, and per session the last call's prompt size and the last cache write's lifetime.
3. The pace and the leaks. The effective cap behind `ClaudeSessions.Cap`, the reserves, the guards and the fallback,
   held deliveries instead of the inbox, the manager's reserve stop, the pipe's `task go` and `task open-session`
   through the pace, the recurring comment fix, the stalled hand-back, "usage pace" in the queued status lines, the
   Manage boxes and pipe commands, and "pace 3 of 5" on the bar.
4. Reload cost. The reload spread and the warm-first, small-first queue order.

Tests are on the pure parts in Core: parsing the event and the NDJSON result (including a refused one and one with no
`unifiedWindows`), the reading schedule, the pace sum with its clamps and guards (reset passed, `perBusy` at its floor,
a remainder under one session, a stale reading after a restart), the weekly pace line, the reload estimate and the
queue order. One live check per pull request against the running build, listed in
`docs/superpowers/notes/manual-test-script.md`.
