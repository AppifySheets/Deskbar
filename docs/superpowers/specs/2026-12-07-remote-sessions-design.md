# Claude sessions on a second Windows machine

[Deskbar task 2dbd0233](https://deskbar.app/task#2dbd0233-e8e0-4b34-98ce-e98bf159f992)

Status: design, for the user to approve. Nothing is built.

## Why

Two reasons, from two tasks that turned out to be one:

- Keep sessions warm. Keep-warm keeps a session's prompt cache alive with a tiny call before each
  hour runs out, but it runs on this PC, so a PC that sleeps or is switched off lets every cache go
  cold (it did at the 04:10 reset on 2026-11-29). A session on an always-on machine keeps its cache
  through the night.
- Free this PC. On 2026-12-06 this PC (64 GB) had 56 GB in use: 51 `claude.exe` took 21.6 GB and
  their helpers (dotnet builds, Serena's python, node MCP servers) about 18 GB more, so the
  machine-busy hold kept tasks back. A session that runs on the other machine takes its helpers
  with it.

The user's words, 2026-12-07: "i will authenticate sessions on another server and i want their ui
/ tasks to be on this computer". The server runs Windows 11 now; Linux is for later.

## Decided with the user

- The server is a separate Windows 11 machine. Deskbar is already installed there and keeps
  running as an ordinary Deskbar, with its own bar, workspaces and tray. One setting turns on its
  second job: running sessions for this PC.
- Claude Code is signed in on the server by the user. This PC never sends a Claude credential.
  The server's login may be the same subscription as this PC's or another one, and there may be
  several (see Usage).
- The design was approved on 2026-12-07.
- The two machines have different workspaces on purpose. Nothing syncs workspaces.
- Separate task lists. A task created on this PC stays on this PC's list, with this PC's
  workspace, even while its session runs on the server. The server's list holds only what the user
  starts while working on the server.
- Each repo gets its own clone on the server, under one root folder that is a Deskbar setting on
  the server ("Root folder for remote work"). This PC has the matching setting for the root its own
  repos sit under.

## Goals

- A task on this PC can have its session run on the server, and on this PC it looks and behaves
  like a local session: status line, questions, comments that wake it, done, pull requests, the
  chat and terminal tabs, costs, Open Claude.
- The server's sessions keep working while this PC sleeps. What they report waits on the server
  and reaches this PC when it wakes.
- Keep-warm, the usage reserve and the machine-busy hold for those sessions run on the server,
  against the server's own state.
- Linux later without redoing the protocol: the server role lives in `Deskbar.Core`-level code with
  no WPF in it, so a headless Linux host can reuse it.

## Non-goals

- Shared workspaces, a shared task list, or showing this PC's tasks on the server.
- Moving a running session between machines. A session runs where it started.
- Uncommitted work travelling. Work moves between the machines through git: pushed branches and
  pull requests.
- Remote windows on this PC (the 2026-11-22 "remote agent" idea). Only Claude sessions move.
- Cloud sessions or Remote Control as the transport: cloud sessions get no user hooks, and Remote
  Control keeps the process local.

## Anti-goals

- A session on the server that the user cannot see, answer or stop from this PC.
- Anything that opens the server to the internet. The link runs over a private network the user
  already controls.
- A start that silently runs on the wrong machine, or in a clone on the wrong branch.

## Approaches considered

1. **Deskbar on both machines, linked (picked).** This PC's Deskbar owns the task; the server's
   Deskbar starts and looks after the session there, with the hooks and inbox it already has, and
   relays what the session reports. Most of today's code runs unchanged on each side; the new code
   is the link and a "where does this session run" switch on this PC.
2. **This PC drives the server over SSH.** Every `claude` call (`--bg`, `agents`, `stop`,
   `attach`) runs through `ssh`, and the hooks call back over a tunnel. No second Deskbar role, but
   a process started over SSH has no desktop (no window tests, no browser), the hooks need this PC
   awake on every call, and keep-warm still dies with this PC. Rejected.
3. **Both Deskbars talk through a cloud relay** (the phone research's Cloudflare Worker). Useful
   when one end is a phone; here both ends are the user's machines on one private network, so the
   relay is a cost and a third party for nothing. Kept for the phone.

## Design

### Roles and the link

- A Deskbar has one role switch in Manage: "Run Claude sessions for another PC". On, it is the
  **server** for pairing purposes; this PC is the **client**. Both keep doing everything they do
  today.
- The two connect over a private network. Tailscale is the recommended one (no router changes,
  works off the LAN); a plain LAN also works. The server listens on one TCP port, bound to the
  private interface the user picks (default: the Tailscale address when there is one).
- The client always dials the server, never the other way. The server is the one that is always
  on; the client is the one that sleeps and moves networks.
- The connection is a WebSocket over TLS. The server makes a self-signed certificate on first use;
  pairing pins it on the client.
- **Pairing**: the server's Manage shows a one-time code and its address; the user types both into
  the client's Manage. The client sends the code, receives the server's certificate fingerprint and
  a long-lived client key, and stores them DPAPI-protected. The server stores the key's hash. One
  client per server for now; the format leaves room for more.
- While connected, both sides send a heartbeat every 20 s. Manage on each side shows the link:
  connected, last seen, version on the other side. A version mismatch in the protocol number
  refuses the link with a clear message instead of half-working.

### Where a session runs

- A task's session runs on this PC unless its folder is set to run on the server. The setting is
  per repo folder on this PC (Manage, where folders are mapped to workspaces): "Run sessions on:
  This PC / Server / Server when this PC is busy". Default: This PC.
- "Server when this PC is busy" hands the start to the server at the point where the machine-busy
  hold would hold it today.
- A task whose session already exists stays where it is. The choice is made at the session's
  start, and recorded on the task's session record (`TaskSession.Host`: local or the server's id).
- A start goes to the server only when the link is up. Otherwise it waits, and the task's status
  line says so ("Waits for the server"); a start the user clicks offers "Start here instead".

### Folders on the server

- The client's setting: "Root folder for my repos" (default `E:\repos` here). The server's
  setting: "Root folder for remote work".
- A task folder is sent as: its path relative to the client's root, the repo's GitHub address
  (`origin`), and the branch the client's checkout is on.
- The server looks for the clone at the same relative path under its root. If something else is
  there, or nothing, it looks under its root for any clone with that address. If there is none, it
  clones into the relative path. A folder outside the client's root is matched by address only and
  cloned under `<root>\<owner>\<repo>`.
- Before the start the server runs `git fetch` in the clone. Sessions make their own worktrees, as
  they do today, so the clone's own checkout is never worked in.
- The branch: when the client's folder is the repo's main checkout, the server session starts in
  its clone with the default branch fetched, exactly as a local session in the main checkout
  starts. When the client's folder is a worktree on another branch, that branch must be pushed: the
  server makes a worktree on it from `origin` and starts the session there. A branch with unpushed
  commits or uncommitted changes is refused for the server, and the start runs on this PC with the
  reason in the status line. (My call: the anti-goal is a session on the wrong branch, and git is
  the only thing that moves work between the machines.)
- A folder that is not a git repo cannot go to the server. The setting says so and refuses.
- On the first clone of a repo, the server copies the client's Claude project memory folder for it
  (`~/.claude/projects/<encoded path>/memory`) into the server's matching folder, so a repo's
  memory notes come along once. After that each machine keeps its own.

### Starting a session

- The client builds the start exactly as today (`ClaudeStart.Arguments`: model, autocompaction,
  title, first message), applies its own gates (cap, reserve) and sends `start` to the server with:
  the task id, title and brief, the folder triple above, the arguments, and the briefing text the
  SessionStart hook would give.
- The server makes the clone ready, runs `TrustBeforeStart` for the folder in its own
  `~/.claude.json`, starts `claude --bg ...` there, and records a **hosted session**: session id,
  the client's task id, a cached copy of the task (title, brief, status, open question, recent
  thread) and the briefing.
- The server applies its own machine-busy hold before starting. A held start stays queued on the
  server and the client's status line says why.

### Session to task (the hooks)

- On the server, sessions run with the server's own hooks and its own pipe, unchanged. The
  server's Deskbar sees that the session id belongs to a hosted session and handles it differently
  from its own tasks.
- **While the link is up, every hook call and task command of a hosted session is proxied to the
  client synchronously**, and the client runs its existing handler (`RemoteControl.ClaudeHook`,
  `RemoteControl.Permission`, the task commands, `DialogAsk`) as if the call had come in on its own
  pipe, with the session's folder translated back to the client's folder. All decision logic
  (the Stop hook's parked/set-aside/asked-in-chat checks, `task done` refusals, briefings) stays in
  one place. The hook timeouts allow for it: the proxy has its own budget, and a slow link falls
  back as below.
- **The task mirror.** The client sends the server the whole task record of every task with a
  hosted session (the same record `task show` prints, with its subtasks' states) on start and on
  every change. It is small, and it is what the server needs while the link is down.
- **While the link is down:**
  - Commands that change the task (`task status-line`, `ask`, `answered`, `comment`, `done`,
    `deployed`, `later`, `subtask`, `report`, the `gh pr create` and `gh issue create` hooks) are
    written to the server's **outbox** for that client and acknowledged "queued for the PC". The
    client applies them in order when the link returns, through the same handlers, and any refusal
    (`task done` with an unfinished subtask) comes back to the session as a comment.
  - Reads (`task show`, the session's own `task list`) and SessionStart are answered from the
    mirror and the cached briefing.
  - The Stop hook takes the plain path: no nudge, the session stops. The client's own checks run
    when it reconnects and wake the session if they would have nudged it.
  - Permission cards and the AskUserQuestion and plan dialogs wait: the request goes to the outbox
    and the session blocks until the client is back and the user answers on the task page, the
    same as a session waiting for an away user today. (My call: the user is at this PC to answer
    anyway.)
- Commands that make sense only on the client (window moves, `workspaces`, `windows`) answer "not
  available on the server" to a hosted session.
- Board automations that act on a task (stalled-task ask, ghost-session stop, stale cards, the
  usage alarm, subtask and batch starts, the memory investigator) stay on the client and act on
  hosted sessions through the session host. While this PC sleeps they wait; a subtask a hosted
  session files overnight is created and started when the client is back. (My call: only keep-warm,
  the reserve stop and the busy pause have a reason to run at night.)
- **Pictures.** A start or comment that references files in the client's `task-images` folder
  carries those files; the server stores them in its own `task-images` folder, rewrites the paths
  in the text, and its Read permission rule covers them as it does for local tasks.
- The outbox is a file per client in the server's state folder, append-only, each entry with a
  sequence number. The client acknowledges by sequence number; the server trims what was
  acknowledged. After a reconnect the client asks from its last acknowledged number, so nothing is
  lost or applied twice.

### Task to session (comments, wakes, stops)

- A comment the user writes on this PC goes to the server as `comment <session> <text>`. The
  server's own comment waker picks the road (inbox, resume, stop-then-resume) against its local
  session, exactly as it does for its own tasks today.
- Stop and end go across as `stop` and `end`; the server runs `claude stop` and its own process
  kill.
- While the link is down, the client keeps them in its own outbox, the mirror of the server's, and
  shows the comment as held until the server takes it.

### Session state on this PC

- The server already polls `claude agents --json` every 15 s. It sends the rows of hosted
  sessions to the client, tagged with the server's id.
- On the client, `ClaudeSessions` merges those rows with its local ones. Everything that acts on a
  session (resume, stop, compaction, keep-warm, reserve stop, the busy pause) goes through a
  session host: the local one runs `claude` here as today; the server one sends the request across
  and the server runs it there. Code that uses local process ids (`ClaudeProcess.Above`,
  `SessionProcesses`, `CommentInbox.Orphans`) only ever sees local sessions.
- Keep-warm, the reserve stop and the machine-busy pause for hosted sessions are decided on the
  server against its own clock and load, so they keep working while this PC sleeps. The client
  shows their effect; it does not decide them.

### Transcripts, chat and costs

- The server mirrors each hosted session's transcript to the client: `.jsonl` files only grow, so
  it sends what was appended since the client's last offset (subagent transcripts too).
- The client keeps the mirror under `%LOCALAPPDATA%\Deskbar\remote\<server id>\projects\...`, the
  same layout as `~/.claude/projects`. A transcript path resolver gives every reader (Inbox chat,
  terminal tab, `UsageReader`, reckoning, investigations) the mirror path for a hosted session, so
  the readers themselves do not change.

### Opening a session

- Open Claude on a hosted session opens a terminal on this PC that is attached to the session on
  the server. The first version runs `ssh <server> claude attach <short id>` in Windows Terminal,
  with the same title and workspace placement as a local attach.
- This needs a measurement first: whether `claude attach` from an SSH logon reaches a session that
  the server's Deskbar started in the desktop logon. If it does not, the server's Deskbar runs the
  attach in a pseudo-console and streams it over the link, and a small `deskbar ctl attach` console
  client shows it here. The spike decides which.

### Usage

- The server's Deskbar runs its own usage probe against its own login, and the client shows the
  server's meter beside its own.
- Keep-warm on the server needs to know which hosted sessions are worth keeping warm (a task asking
  the user, or work the cap holds); it reads that from the task mirror.
- The user's answer, 2026-12-07: the server "could be one or several subscriptions". So pacing is
  per Claude account, not per machine, and both cases below run in the same build.
- Each Deskbar reads which account its Claude Code is signed in to from `oauthAccount.accountUuid`
  in `~/.claude.json` (never the token), on every usage probe, and sends it with its meter over the
  link. A sign-in to another account shows up at the next probe.
  - Same account as this PC: one meter, two spenders. The client is the only one that paces it: a
    hosted session takes one of the client's cap slots, the client decides starts and the reserve
    stop on both machines, and the server only carries them out. While the PC sleeps the server
    keeps keep-warm only, and stops a hosted turn at the reserve on its own reading of the meter.
  - An account this PC is not signed in to: the server paces it on its own cap and reserve, as a
    local Deskbar does today, and the client's gate only checks the link and that the server has
    room.
  - The client shows one meter per account, labelled with the account's email, with the machines
    that spend from it.
- My call: "several subscriptions" is read as several servers, or a server whose login the user
  changes. One server running two logins at once (two Windows users, or a second Claude config
  folder) is out of scope until asked for; the per-account meter keeps it possible.

### Linux later

- The link, the outbox, the hosted-session records, the folder resolution and the transcript
  mirror go in `Deskbar.Core` (or a new library with no WPF), behind the same interfaces the
  Windows host uses. A Linux host is then a console program around them, with bash hook scripts
  instead of `.cmd`. Nothing in this design is built for Linux now.

## Order of work

Each step is its own pull request and leaves the app working:

1. **Spike, thrown away:** start a session in the server's desktop logon, then `ssh` in and try
   `claude attach` and `claude agents --json`. Decides the attach design and confirms `agents`
   works across logons.
2. **Link and settings:** the role switch, the two root folders, pairing, the TLS WebSocket, the
   heartbeat and the link status in Manage on both sides. No sessions yet.
3. **Starting on the server:** the per-folder "Run sessions on" setting, clone and fetch, the
   remote start, hosted-session records, the `agents` rows shown on the client.
4. **Hooks and the outbox:** task commands from hosted sessions reach the client's task, cached
   reads, the outbox and its replay after a reconnect.
5. **Comments, stop and end** across the link; keep-warm, reserve stop and busy pause running on
   the server.
6. **Transcript mirror:** the chat and terminal tabs and costs for hosted sessions.
7. **Open Claude** on a hosted session, as the spike decided.
8. **The server's usage meter** on the client, and the memory folder copy on first clone.

The smallest useful step is 2 to 4 together on one repo set to Server. Measure it overnight: with
this PC asleep, the hosted session's keep-warm wakes keep landing (they are in the server's log),
and in the morning its next turn shows a cache read, not a cache write, in the mirrored transcript.
Compare with a local session over the same night. For the memory reason, compare this PC's
committed memory and the machine-busy hold count on a day with the busy repos set to Server.

## Left to the builder

- The wire format of messages (JSON over the WebSocket is assumed), message names and the outbox
  file format.
- The port number default and how the interface picker lists addresses.
- How Manage lays out the new settings, within the existing style.
- Retry and backoff timings for the link.
- Test strategy, within the repo's rules: Core logic unit-tested; anything that touches real
  windows on a hidden desktop, never on the user's desktop.
