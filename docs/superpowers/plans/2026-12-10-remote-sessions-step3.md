# Remote sessions, step 3: starting on the server

[Deskbar task 925c4b3e](https://deskbar.app/task#925c4b3e-3418-4b58-b215-c3e1ef5f4304)

Builds step 3 of `docs/superpowers/specs/2026-12-07-remote-sessions-design.md` on top of step 2
(the link, shipped in v2.6.185) and the spike in
`docs/superpowers/notes/2026-12-10-remote-sessions-ssh-spike.md`. Three pull requests, stacked,
each leaving the app working. Revised after a review on 2026-12-10; the review's points are cited
as (R1) to (R12).

## What exists

- The link is one-way: after `Hello`/`Welcome` both sides only exchange `Ping`. `LinkWire.Converse`
  reads each message and throws its body away. There is no send API on an open link, and only the
  heartbeat loop sends, so nothing serialises two senders. A v1 reader fails on an unknown message
  type, and a failed read ends the conversation.
- `AppState.ReposFolder` (client root) and `AppState.RemoteWorkRoot` (server root) exist, with Manage
  boxes and the `remote root` command. `AppState.RemoteServer` is the role switch.
- A local start reaches `ClaudeSessions.Launch` from `Start`, `ReleaseStarts`, pickup, Start anyway
  and the uncapped click (R1). `LaunchOnce` builds `ClaudeStart.Arguments`, runs `claude`,
  `Launched` reads the short id, `Found` waits for the row and `JoinStarted` joins it.
- `TaskSession` has no host. No per-folder "Run sessions on" setting exists.

## Decisions taken from the review

- The start is idempotent and keyed by the task id, not a request with a reply (R2). The client
  sends `StartHosted` and re-sends it until the server's `HostedRows` carries that task. The server
  records the start before it runs anything and answers a repeat with the existing record. That
  removes request/reply correlation from the link altogether.
- One protocol bump, now, to a protocol that tolerates what it does not know (R6): version 2 skips
  message types it cannot read instead of dropping the link, and Hello/Welcome carry a feature list,
  so steps 4 to 8 add messages and features without another lockstep bump. A client refused with
  "protocol" keeps redialing at the slow interval, so it reconnects by itself once the other PC
  updates.
- Nothing user-facing ships before a hosted session can be answered and stopped (R11). Until step 5
  the "Run sessions on" setting has no Manage control; only the control command sets it, and its
  help says it is a preview.

## PR A: the link carries messages

Core only, no user-visible change.

1. `LinkChannel` (new) wraps one open WebSocket: `Send(LinkMessage, ct) : Task<Result>` behind a
   `SemaphoreSlim(1)`, because the heartbeat and the app now both send and a WebSocket allows one
   send at a time. `Close()` makes later sends fail at once.
2. `LinkJson.Read` tells an unknown `type` apart from a malformed frame (`LinkRead.Unknown` vs a
   failure). `Converse` skips unknown types; a malformed frame still ends the conversation.
3. `LinkWire.Converse(LinkChannel, LinkTimings, Action heard, Action<LinkMessage> received, ct)`:
   every frame counts as heard; every message except `Ping` goes to `received`. The heartbeat sends
   through the channel. `received` is called on the receive loop, so subscribers must hand off at
   once (R7); the contract says so in a comment.
4. The channel is published only after the opening exchange (R5): the server builds it, sends
   `Welcome` through it, then makes it the one app sends use; the client builds it before it sets
   Connected. A replaced or dropped connection closes its channel.
5. `LinkServer` and `LinkClient` expose `IObservable<LinkMessage> Received` (raised outside every
   lock) and `Send(LinkMessage) : Task<Result>` that fails with "not connected" without a channel.
6. `LinkProtocol.Version` goes to 2. `Hello` and `Welcome` gain `string[] Features`. A client
   refused with "protocol" redials at `RetryMax` instead of stopping (R6).
7. Frames: the first frame of a connection keeps the 64 KB limit; frames after `Welcome` may be up to
   1 MB (R8), for a start that carries a long brief.
8. `RemoteLinkHost` owns host-level subjects for received messages, re-wired each time it rebuilds
   the server or client (R7), and exposes `ToServer(LinkMessage)`, `ToClient(LinkMessage)`,
   `FromServer`, `FromClient` through `IRemoteLink`. They raise on pool threads; consumers
   `ObserveOn` the dispatcher and never `Invoke` (IRemoteLink.cs comment).
9. Tests: channel send serialisation and send after close; Read's unknown-type result; Converse
   skips an unknown type and keeps the link; loopback: an app message each way, features exchanged,
   a v1 Hello refused by v2, the protocol refusal keeps the client dialing.

## PR B: the server hosts sessions

1. Messages:
   - `StartHosted(Guid TaskId, string Title, HostedFolder Folder, string[] Arguments, string
     Briefing, string TaskRecord)`, client to server. The briefing and the task record are carried
     now so step 4 needs no new message (R6). `HostedFolder(string? Relative, string Origin, string?
     Branch)`: the path under the client's root (null outside it), the `origin` URL, the upstream
     branch name for a worktree folder (null for the main checkout).
   - `HostedRows(HostedRow[] Rows)`, server to client after every poll, carrying every record (R12):
     `HostedRow(Guid TaskId, string State, string? ShortId, string? SessionId, bool Busy, string?
     Problem, DateTimeOffset Since)` with State one of starting, running, ended, refused.
2. Core, pure and unit-tested:
   - `HostedClones.Resolve(root, HostedFolder, clones by origin) : HostedPlan`: same relative path
     if its origin matches; else any clone under the root with that origin; else clone into the
     relative path, or `<root>\<owner>\<repo>` outside the client's root. Origins compare normalised
     (`https://github.com/o/r(.git)` and `git@github.com:o/r` are one).
   - `HostedSessions`: records `HostedSession(Guid TaskId, string State, string? ShortId, string?
     SessionId, string Folder, string Title, string? Problem, DateTimeOffset Since)` in
     `remote\hosted.json` under the state folder, written atomically.
3. App, server side (`RemoteHosting`):
   - `StartHosted` is handled only when `RemoteServer` is on, `RemoteWorkRoot` is set and Claude
     tasks are on (R12); otherwise the record is written as refused with the reason.
   - A repeat for a task that has a starting or running record changes nothing; the next rows
     answer it (R2). An ended or refused record is replaced by a new start.
   - The record is written as starting before any work. Git work is serialised per origin (R2):
     `git clone` when needed, `git fetch`, and for a branch a worktree from `origin/<branch>` under
     the clone's `.claude\worktrees`. A reused worktree is fast-forwarded and must be clean and not
     hold another running hosted session (R10); otherwise a new worktree name is used.
   - Trusts the folder, runs `claude` with the client's arguments there, reads the short id, records
     the session as running, and the next poll fills in the session id.
   - The server's own busy hold refuses the start with its reason (recorded as refused); the client
     re-sends it later. Queueing on the server is left for step 5.
   - Hosted sessions are identified by their recorded short id and session id, never by folder
     (R4). The server's keeper does not adopt them, the SessionStart and Stop hooks give them the
     neutral answer, and the server's pipe refuses task commands from them with "this session
     belongs to a task on <client>; step 4 connects it". Step 4 replaces both with the proxy.
   - Records of sessions ended for more than a day are dropped.
4. Tests: `HostedClones.Resolve` cases, origin normalisation, `HostedSessions` round trip and dedupe
   rules, message round trips, the hook and keeper exclusions.

## PR C: the client sends starts to the server

1. Setting: `AppState.SessionHosts : ImmutableDictionary<string, SessionHost>` keyed by the repo key
   of `MisfiledTasks.FolderKey`/`RepoOf`, case-insensitive, so a worktree folder finds its repo's
   setting (R9). `SessionHost { ThisPc, Server, ServerWhenBusy }`, missing means ThisPc. Set only by
   `remote run-on <folder> here|server|busy` (preview, R11); listed in `ControlUsage`.
2. `TaskSession.Host : Maybe<Guid>` (init, the server's id).
3. The host decision sits in `Launch`, the one place every start passes (R1):
   - Host Server, or ServerWhenBusy while `BusyHold()` holds: the start leaves the local queue for a
     separate `serverStarts` list keyed by task id, and the cap's busy pace does not apply to it.
   - The folder triple: relative path from `ReposFolder`, `origin` URL, and for a worktree its
     upstream branch name. Refused for the server, and started here with the reason in the status
     line: no upstream (R10), uncommitted changes, commits not on the upstream, not a git repo.
   - Each poll, every `serverStarts` entry is sent while the link is up; its task's status line says
     "Waits for the server" while it is down. A row for the task removes the entry: running joins
     the session with `Host` set, refused puts the reason in the status line and the start waits
     for the next pass.
   - A clicked start while the link is down offers "Start here instead" (design, Where a session
     runs), which drops the entry and launches locally.
4. Hosted rows on the client are their own stream, not merged into `Live`. Every local sweep that
   reads `Live` skips sessions with a `Host` (R3), each named and tested:
   `TaskBoard.Reconcile` (a hosted session is ended only by a row that says ended, and never while
   the link is down), `SessionKeeper.Plan` (no resume), `CommentWaker` (a comment on a hosted task
   is held with a thread line until step 5), the stalled ask, keep-warm, end and stop, and the
   clicked start's attach (no local terminal). The tasks panel shows a hosted session's state from
   its row.
5. Tests: the folder triple and refusal rules, the setting key for a worktree, the host decision
   table (setting x link x busy hold), join from a row, and one test per sweep exclusion.

## Not in step 3

Hooks proxy and outbox (step 4); comments, stop and end across the link, keep-warm on the server,
and the Manage control for "Run sessions on" (step 5); transcripts (step 6); Open Claude by SSH
attach (step 7); the server's meter and the memory copy (step 8).
