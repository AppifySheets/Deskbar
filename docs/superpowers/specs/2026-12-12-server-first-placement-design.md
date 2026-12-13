# Task sessions start on a server first, and this PC is the overflow

[Deskbar task 12bb31f2](https://deskbar.app/task#12bb31f2-d40a-476b-9fb1-9cd0531478c0)

Status: design, for the user to approve. Nothing is built.

## Why

Petre, 2026-12-12: "let's start all work on the remote and use this after it's exhausted on the
remote", "we need to monitor the remote server hardware usage as well", and the goal "so that this
machine is mostly not busy and handles my work, not claude's". He is on a plan with no five-hour
limit, so what runs out is hardware, not quota. And: "i'll add more pcs in the future", which may be
Linux VPSes ([Deskbar #1135](https://github.com/AppifySheets/Deskbar/pull/1135), the Linux host
design).

Today ([remote sessions design](2026-12-07-remote-sessions-design.md), steps 1 to 4 shipped):

- The client holds exactly one pairing (`link-pairing`, one `LinkClient`, one `IRemoteLink.Client`).
- A repo goes to the server only when `remote run-on` says so, per folder: `here` (the default),
  `server`, or `busy` (the server only while this PC's machine-busy hold holds).
- `server` waits for the link forever. A server that refuses because it is busy is asked again
  every two minutes; nothing ever goes to another machine or falls back here.
- The client learns that a server is busy only by being refused. No message carries load.
- The server applies its own busy hold to a hosted start but not its session cap.

## Goals

- Every task start goes to the least loaded server that has room. This PC takes a start only when
  no server can, and only while it is itself well under a stricter line, with a low cap.
- Several servers, each with its own link, status and load. Windows now, Linux later.
- Each server's load (CPU, memory, its Claude sessions and their memory) shows on this PC.
- A start that waits says which machine it waits on, and why.

## Non-goals

- Moving a running session. A session stays where it started; link drops are covered by step 4's
  outbox, so sessions already on a server keep running there.
- Redirecting Petre's own Claude sessions. Placement only acts on task starts Deskbar makes.
- Usage pacing per machine. With no five-hour limit the cap is about hardware, so it is per
  machine; the account-level reserve stays as it is.

## Design

### Several servers (PR 1)

- The client keeps a list of pairings: a new secret `link-pairings` holding `Pairing[]`. On first
  start the old single `link-pairing` is read into a one-entry list and deleted, so a paired PC
  stays paired.
- `RemoteLinkHost` runs one `LinkClient` per pairing, keyed by the server's id. `IRemoteLink`
  changes from one `Client` to `Servers` (a list of `ServerLink`: id, machine, status, last load),
  `FromServer` carries the server id with each message, and `ToServer` takes it.
- `remote pair <endpoint> <code>` adds a server, or replaces the pairing with the same server id
  (pairing the same machine again). `remote unpair <machine>` removes one; with exactly one
  server, `remote unpair` alone still works. `remote status` lists every server.
- Everything that today reads `link.Client` reads the server of the session it is about:
  `TaskSession.Host` already records it, and `HostedQuestionMirror` already compares against it.
  `HostedStarts` keys its entries by task and remembers the server each was sent to; `HostedRows`
  are kept per server.
- The server side stays one client per server (this PC); nothing there changes in PR 1.

With one server paired, PR 1 changes nothing anyone can see. That is its test.

### Host info and the load report (PR 2)

Shared with the Linux host design, which says whichever lands first builds the message.

- A new `LinkFeatures` entry, `host-load`, and no protocol bump: old peers skip the unknown message.
- `Welcome` gains an optional `HostInfo`: OS (`windows` or `linux`), machine name, Deskbar
  version. A server without the feature reads as Windows.
- The server sends `HostLoad` every 15 s with its `HostedRows`, and at once when its busy verdict
  changes:

  | Field | Meaning |
  | --- | --- |
  | `cpu` | percent, averaged over its busy window |
  | `memoryUsed`, `memoryTotal` | bytes |
  | `steal` | CPU steal percent, Linux only, else absent |
  | `claudeSessions` | running `claude` sessions, hosted and its own |
  | `claudeMemory` | their summed private memory, bytes |
  | `cap` | its session cap (`ClaudeMaxSessions`) |
  | `busy` | its own machine-busy verdict, the reason text, or absent |
  | `at` | when measured |

- The busy decision is the server's own, not recomputed on this PC. The server already samples
  every second and runs `MachineLoad` on its own settings, whose defaults are the same as this
  PC's; a 15 s report would give the client a coarser and later verdict on the same thresholds. A
  server's thresholds are changed on that server, as today.
- The server also refuses a hosted start once it runs `cap` sessions (today it checks only busy).
- Where it shows:
  - The bar's stats line gets one line per connected server under this PC's, same layout:
    machine name, CPU, memory used of total, Claude sessions and their memory. A busy server's
    line is tinted like this PC's busy state; an unreachable one says "unreachable since 14:20".
  - `remote status` prints each server's last load.
  - The exact look comes as a mockup before code, as every visual change here does.

### Placement (PR 3)

The per-folder setting gains words, and its default changes:

| Word | Meaning |
| --- | --- |
| `auto` | servers first, this PC as overflow. **The default for every repo with no setting** |
| `here` | always this PC, under today's gates (Deskbar's own repo, whose live tests need this desktop) |
| `server` | any server, never this PC: waits when none has room |
| `<machine>` | that server only, never this PC |
| `busy` | read as `auto`; kept so older settings still parse |

With no server paired, `auto` is `here` and nothing changes.

A start under `auto`, `server` or `<machine>`:

1. The candidates are the servers that are connected, offer `hosted-start`, report no busy verdict,
   run fewer sessions than their `cap`, and whose OS suits the repo (a repo that needs Windows
   never goes to a Linux host; the detection itself is the Linux task's, this only reads it).
2. The least loaded candidate wins: most free memory first (memory is what ran out on
   2026-12-06), lower CPU on a tie.
3. No candidate, under `auto`: the start runs here when overflow is on, this PC is under the
   overflow line (below) and runs fewer Claude sessions than the overflow cap. Otherwise it waits.
4. A waiting start is placed again every 15 s and whenever a link or load changes, so it goes to
   whichever machine frees up first.
5. A server that refuses the start (busy since its last report, a clone that failed) is skipped for
   that start for two minutes and the next candidate is tried, instead of asking the same server
   again.

The overflow line, new settings in Manage and as `remote overflow` commands:

- "Overflow to this PC": on by default. Off means a start under `auto` waits for a server.
- Overflow CPU and memory thresholds, measured over the busy hold's window. Unset, they are the
  busy hold's own thresholds; set, they can be stricter.
- Overflow cap on Claude sessions running here. Unset, it is this PC's session cap. It counts the
  sessions in a turn here and the local starts waiting for a slot.

Changed 2026-12-13 at Petre's word: overflow defaults to this PC's ordinary gates. He asked to
"start sessions that are held when there's availability and don't wait for the remote server to be
available", so under `auto` a start no server can take right now (down, busy, at its cap, no fresh
report) starts here whenever this PC's normal gates allow. The first design had stricter defaults
(50% CPU, 70% memory, 3 sessions). The settings stay, so this PC can be made stricter later.

The wait's status line names every machine: "Waits for a server: IT-PC094 is busy (CPU 92%),
this PC is over its overflow line (memory 74%)". A server link that is down reads "IT-PC094 is
unreachable".

A click on Start (the user's own) skips the wait: the best candidate if there is one, else this PC
at once, as a click passes the busy hold today.

Folders that cannot go to a server (no GitHub origin, uncommitted changes, unpushed commits) run
here, under the overflow cap but not the overflow line, with the reason in the status line, as
today. One change: untracked files no longer count as uncommitted (`git status --porcelain
--untracked-files=no`). The main checkout of this repo carries untracked scratch files, and they
would otherwise keep every task of a repo on this PC; the server does not need them anyway.

### Manage (PR 4, the old design's step 5)

- The remote section lists servers, one line each (status, load, Unpair), and an "Add a server"
  row with the endpoint and code boxes.
- The overflow settings sit beside the machine-busy settings.
- Per repo folder, where folders are mapped to workspaces: "Run sessions on: Any server, this PC
  last / This PC / Any server / IT-PC094 / ...".
- Mockup first.

### Restart on another machine (PR 3b)

Petre, 2026-12-13: "i want to be able to restart a task under a different server", for work that
only one machine's network reaches (a migration against a database only that PC sees). He approved
three calls: the move resumes the conversation, the work must be pushed first, and a question's Run
button runs on the session's machine.

Behaviour:

- `task restart <id> --on <machine|here>` and a "Restart on" submenu in the task's menus (every
  connected server that can take a move, and "This PC", minus the machine the session is on now).
- The session that moves is the task's latest one. Before anything stops, its folder must hold no
  uncommitted tracked changes and no unpushed commits, checked where the folder is (this PC's git
  for a session here, the server's for a hosted one). Otherwise the move is refused with the reason,
  and nothing is stopped.
- A session in a turn is refused ("stop it first, or wait for the turn to end"). An idle one is
  ended first, as End does, so two copies never run.
- The transcript goes along and the target starts `claude --bg --resume <id>` with a short message
  saying the session moved and its work was pushed from the other machine, so the conversation
  continues. A resume on a machine without the job's saved options may come up under a new id; that
  copy joins the task as any start's does.
- The task's `StartOn` is set to the target, so later sessions of the task start there too.
- Every direction works: here to a server, a server to here, one server to another.

On the link (no protocol bump; an older peer skips the new message types, LinkJson.ReadAny):

- `session-move`, listed by a server that takes the messages below.
- `TranscriptPut` (client to server): one chunk of the transcript, at most TranscriptMirror.Budget
  bytes, base64url, at an offset; `TranscriptPutDone` answers each with the length staged or an
  error, and the next chunk waits for it. The server stages it under its remote folder and, at the
  start, writes it into its own projects folder for the folder it prepared for the repo.
- `StartHosted` gains `Resume`, the session id to resume. Placement pins it to the target machine
  through the task's `StartOn`; it is sent, re-sent and joined like any hosted start.
- A new act kind, `leave`, on a hosted session: the server checks its own folder (tracked changes,
  no upstream, unpushed commits), refuses with the reason, or ends the session as End does.
- From a server to here, the transcript is the mirror this PC already keeps
  (%LOCALAPPDATA%\Deskbar\remote, remote sessions step 6), caught up once more after the session
  ended, then copied into this PC's projects folder for the session's folder here.

The Run button: when the task's latest session runs on a server, a ```` ``` ```` block's Run sends
`RunCommand` to that server (`remote-run`, listed by the server). The server runs it headless, in the
session's folder there, with the same scripts the local run writes (CommandRun), and streams
`RunOutput` chunks back, the last one with the exit code. The task gets the same reply a local run
posts. A server that is not connected, or an older one, refuses with the reason.

Edge cases:

- The target is not connected, or lacks `session-move`: refused before anything stops.
- The target refuses the start (busy, at its cap): the start waits for it, pinned, as a `<machine>`
  start does; the staged transcript stays there for it.
- The transcript did not all arrive: the move stops before the old session is replaced on the
  target, and says so; the old session is already ended and can be opened where it was.
- The folder here does not exist (a move back to this PC after the worktree was removed): refused.
- Size: a transcript of tens of MB goes in 384 KB chunks, one in flight at a time, so the link's
  1 MB frame limit is never near. Subagent transcripts do not move: `--resume` reads only the main one.

## Order of work

1. Pairing list (PR 1). No visible change with one server.
2. HostInfo, `HostLoad`, the server's cap refusal, and the load lines on the bar (PR 2, with a
   mockup of the lines first).
3. Placement: `auto` as the default, the candidate order, overflow settings and commands, the
   waiting line, untracked files (PR 3). This is the PR that changes behaviour, so its release notes
   say that every repo now starts on a server, and how to pin one here.
4. Manage controls (PR 4, mockup first).

Before PR 3 merges, this repo is pinned with `remote run-on E:\repos\TaskSpaces here` on this PC.

## Related

- [Deskbar task 5602b339](https://deskbar.app/task#5602b339-6495-46f6-bab0-935ad6ebe131) marks
  tasks that run on a server; its mark names the machine, which this design's server list feeds.
- [Deskbar #1135](https://github.com/AppifySheets/Deskbar/pull/1135), the Linux host: `HostInfo`
  and `HostLoad` are the shared message, and its needs-Windows mark is what placement reads.
