# Memory investigator: memory starvation starts an investigation

Deskbar task 7274780a. Petre, 2026-12-05: "when there's a memory starvation, start a new investigation task that should
either fix the memory problem or tell me what to do through the manager". On the stopping question he picked B: the
investigator may stop processes a Claude session started, and asks him about anything else.

## Why

On 2026-12-05 memory sat at 96% and Deskbar held every task start ("Waits to start: machine busy"), this task's own start
included. Petre saw "python has 21 gigs" in Task Manager and asked why. The answer took one session about fifteen minutes
of reading process trees and logs: four Serena MCP servers, one per Claude session started in the main checkout, each
holding 6.8 GB because Serena's symbol cache had collected all 70 worktrees. Nothing in Deskbar noticed or said so; the busy
spell only held work back, which keeps a machine from getting worse but never makes it better.

Two earlier tasks dealt with what memory pressure does to sessions: "Memory at 94%: find what uses it, free it" (e04c1f94,
by hand) and "Wake a session when memory frees up" (c8277135, the low-memory carry-on in v2.6.166). This one deals with the
cause: when memory runs out, a session finds what holds it and either frees it or puts the choice in front of Petre.

## Goals

- A memory-caused busy spell, or Claude Code stopping a session's command for low memory, starts one investigation without
  anyone asking.
- The investigation's first line is a snapshot Deskbar measures itself: the processes holding the most memory, grouped,
  each tied to the Claude session (and its task) that started it. On 2026-12-05 that table alone would have named Serena.
- The investigator frees memory itself when the holder is a process a Claude session started and that has no window of its
  own: an MCP server, a build server, a test host, a stuck script.
- Anything else (the user's own apps, a fix to some tool's configuration, closing a whole session) reaches Petre as a
  question with buttons on the investigation's task, raised by the manager.

## Non-goals

- CPU-only busy spells. They hold work back as today and start nothing.
- Editing configuration or deleting files. Today's real fix was a line in Serena's config and a cache moved aside; the
  investigator proposes that kind of fix as an option, and when Petre picks it, adds a backlog task for a normal session.
- Knowing about Serena, VS Code or any particular program. The snapshot and the stop rule are generic.

## Anti-goals

- It must never stop a program Petre is using. A process with a visible top-level window is never stopped, wherever it
  came from.
- It must never become the next memory problem: one investigation at a time, a daily cap, a lean session with no MCP
  servers.
- It must never loop: stopping a process that a session restarts at once is noticed, not repeated.

## Approaches

1. **Investigate and ask only (A).** The session diagnoses and asks Petre, with the command to run. Safe, but on
   2026-12-05 it would have waited on Petre for the one action that mattered, while the machine stayed at 96%.
2. **Stop session-started processes through a Deskbar command (B, picked by Petre).** A new pipe command, `memory stop
   <pid>`, which Deskbar carries out only for a windowless process descended from a Claude Code process. The guard lives
   in Deskbar's code, so the session's permission list can allow the command without allowing `taskkill` in general.
   Claude Code's own permission check refused exactly that `taskkill` on 2026-12-05, rightly: a rule cannot say which
   processes.
3. **Deskbar stops things by itself, no session.** Cheap, but a process tree does not say whether a 6.8 GB process is a
   leak or a build doing its job; that judgement is why a session runs at all.

## How it fits what exists

It is a second investigator built on the first. The usage investigator (`UsageInvestigation.cs` in Core,
`UsageInvestigationActions.cs` in the App, design `2026-11-29-usage-watch-design.md` sections 4 to 6) already does every
step but the trigger and the snapshot: it adds a task in the Deskbar workspace assigned to Claude, writes a measured first
line, starts one session through `ClaudeSessions.StartInvestigator` (uncapped, not held by the busy spell), keeps a record
in state.json, applies a cooldown, stops the session while its question waits, and relays one alert to the manager through
`ManagerActions.Alert`. The memory investigator reuses that machinery, generalised where it is usage-specific, rather than
copying it.

## 1. The trips

- **Memory over the threshold.** The two-minute memory average crosses the memory busy threshold (90% by default). Today
  the cause exists only as words in `MachineLoadState.Why`, and `MachineLoad.Next` reports nothing at all while the hold
  is switched off, so the trip gets its own memory-over flag, computed from the samples whether the hold is on or off (my
  call: the hold and the investigation answer different questions, and `memory-investigations-per-day` set to 0 is the way
  to switch investigations off). CPU alone trips nothing. A spell that starts on CPU trips when memory crosses.
- **Low-memory stop.** `MemoryReap` finds that Claude Code stopped a session's command for low memory. This happened on
  2026-12-04 while the two-minute average stayed under 90%, so it is a trip of its own. It rides on what
  `BusyPauseTick` already reads (`ReapWaiting`, the latest session of each open Claude task), tripping once per stop (my
  call: a stop in a session with no task, or one rerun at once, is not caught; a scan of every transcript is not worth it
  while the memory average catches real starvation anyway).
- **By hand.** `memory investigate [<note>]` on the pipe, like `usage investigate`, for testing and for Petre.

## 2. The snapshot

Code, not model output, written as Deskbar's first line on the task before the session starts, so the session's first
`task show` finds it. Taken off the UI thread.

- Memory in use now, total, and the two-minute average that tripped.
- Groups by program: name, count and total private memory, largest first ("python.exe x16, 27.3 GB"), top 8.
- Top 12 processes by private memory: pid, name, private GB, age, command line cut to about 160 characters, and the owner:
  the Claude session found by walking the parent chain to a `claude.exe` process and reading `--session-id` or the
  `--resume` transcript path from its command line, with that session's Deskbar task id and title when Deskbar knows the
  session; "no Claude session" otherwise.
- Per Claude session, the total private memory of everything under it, top 5.
- For each process whether `memory stop` would accept it, so the session does not have to guess.

Per-process figures come from the process list with private bytes (`Process.PrivateMemorySize64`), and parents and command
lines from WMI `Win32_Process`. One query per trip; nothing is sampled while nothing trips.

`memory processes` on the pipe prints the same snapshot fresh, for the session to check after a stop.

## 3. The investigator session

As the usage investigator (section 4 of its design), with these differences:

- Folder `<state dir>\memory-investigator`, name "Deskbar memory investigator", model by setting `memory-investigator-model`,
  Sonnet by default. `--strict-mcp-config`, so it starts no MCP servers of its own.
- Allowed: the shim's `task show`, `task comment`, `task ask`, `task status-line`, `task done`, `task add`, `task close`,
  `memory processes`, `memory stop`, `memory alert`, `claude agents --json`, and read-only `Read`, `Glob` and `Grep`, because
  on 2026-12-05 the cause was found in a program's own logs (`~/.serena/logs`) and its cache folder in the repository, not
  in Deskbar's. My call on their reach: the user profile, plus the working folder of every Claude session that owns a
  holder in the snapshot (known at the trip, so the start arguments can name them), with Claude Code's credentials file
  and `.env` files denied. (Since 2026-12-25, Deskbar-reports #200, the reads reach any folder and the denied files are denied
  everywhere; `memory processes <pid>|<name>` stands in for the process queries its mode refuses.) No editing, no other Bash, no Agent tool, no web.
- The brief: read the snapshot; decide for each large holder whether it is working (a build, a test run of a live session)
  or idle and swollen; use logs and command lines to find why; stop what is session-started and idle with `memory stop`;
  run `memory processes` to confirm what came back; then one of the endings below.

### The endings

- **Freed it.** Memory is back under the calm threshold, or the holders it found are stopped. It writes a one-line finding
  as its status line and a short comment naming what it stopped and whose it was (session, task) and what that session
  lost, such as "its Serena tools until /mcp reconnects"; then `memory alert` with one line so the manager tells Petre; then
  `task done`. When the cause will come back (a cache that grows again, a server every new session starts), it also asks
  before it finishes, as in the next ending.
- **Needs Petre.** The holder is his own app, a whole session, or the fix is a change somewhere: `task ask` with what it
  found and at most three options, then `memory alert`. When Petre answers it may do exactly what he chose if that is a
  `memory stop`, closing a named session (`task close <id> --stop-claude`) or adding a backlog task with the findings
  (`task add`). Anything else it hands back. A session with no Deskbar task cannot be closed by these verbs, so for it the
  option is advice: Petre closes it himself (my call; such sessions are the exception, the 2026-12-05 ones all had tasks).
- **Nothing to do.** Memory fell back by itself before it looked: a one-line status, `task done`, no alert.

Deskbar stops the session once its question is up, as for the usage investigator.

## 4. `memory stop <pid>`

A pipe command accepted only from the open memory investigation's session. Deskbar stops the process and every process
under it when all of these hold, and refuses with the reason otherwise:

- the process is alive and is not Deskbar itself, not a `claude.exe` process (stopping a session is `task close
  --stop-claude`, a choice for Petre) and not one of the processes Windows needs (the session's own `conhost.exe`, system
  processes);
- one of its ancestors is a `claude.exe` process, the Claude Code CLI, whatever started that (the background daemon,
  VS Code's extension, a terminal);
- neither it nor anything under it owns a visible top-level window.

The answer names the memory freed, the owner session and task, and the processes stopped. Deskbar writes the same as a
line on the investigation's task and to the trace. A second stop of the same program for the same session within 30
minutes is refused with "it came back; ask the user", so a server a session restarts at once becomes a question, not a loop.

### Approved stops

Petre, 2026-12-05, picked this: his reply on the task unlocks two of the refusals, a process no Claude session started and
a server that came back. `memory stop <pid> --approved` is accepted only when the pid is named in the investigation's
latest question and Petre has replied on the task since that question was asked. Two rules stay hard whatever he answers:
a process that owns or has under it a visible window (he closes his own apps), and a `claude.exe` process (a whole
session goes through `task close --stop-claude`). The brief tells the investigator to name the pids in its question and to
use `--approved` only for what he chose.

## 5. Cooldown and limits

- One memory investigation at a time. A further trip while its task is open adds a Deskbar line with a short snapshot (memory
  now, top 3 groups) to that task and starts nothing.
- After it closes, no new one for 30 minutes.
- At most 4 a day (setting `memory-investigations-per-day`). Past that, a trip writes the snapshot on a task and starts no
  session.
- Memory and usage investigations keep separate records and separate caps; the generalised cooldown takes its gaps and cap
  as arguments.
- Amended 2026-12-17: a new memory alarm closes the earlier memory alarms still open from the last two days (the records are
  kept that long, UsageInvestigations.KeptFor), with a Deskbar line on each that names the alarm that took its place; the
  close shows in the status history as Deskbar's. Four kinds stay open: a pinned one (only the user closes those), a
  snoozed one (the user set it aside), one the user has replied to since its ask (closing would lose his answer), and one
  with a pull request (a session went on to real work, and a close would skip the unmerged-pull-request refusal). Their questions are stale by then, and five of them had stacked up in the task list. A
  trip that only adds a line to the open alarm closes nothing. The usage alarm is unchanged.

## 6. The manager

`memory alert` (stdin, accepted once per investigation from its session) goes through `ManagerActions.Alert` as the usage
alert does, worded "Deskbar wake. Memory alert: ...", with a link to the investigation's task. It is exempt from what keeps
the manager quiet, as the usage alert is. With no manager session running, nothing starts one; the investigation's
question is on the bar and marked urgent.

## 7. Cost

- While nothing trips: nothing new. The load samples already exist.
- A trip: one WMI query and a process list, well under a second.
- A session: a lean start (no MCP servers, no repository CLAUDE.md) and a handful of calls, about the usage investigator's
  $0.60 on Sonnet. Its own memory, about 300 to 500 MB for the Claude process, is taken from a machine that is already
  full, which is why there is one at a time.

## Left to the builder

- Generalising the usage investigator's record, cooldown, tick and alert so both use one implementation, or a parallel set
  of small types where generalising would bend the usage code: whichever keeps both readable.
- How the snapshot reads windows and parents (one WMI query plus `EnumWindows`, say) and where it lives (Deskbar.Windows,
  behind an interface Core can test against).
- Wording of the snapshot table and the brief, within the endings above.
- Tests: the trip rule, the cooldown, the stop guard (each refusal), the snapshot's grouping and owner lookup against a
  fake process list, the brief's allow list.
