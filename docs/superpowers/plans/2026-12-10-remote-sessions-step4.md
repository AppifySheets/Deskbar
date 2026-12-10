# Remote sessions, step 4: the hosted session reports to its task

[Deskbar task ffe77577](https://deskbar.app/task#ffe77577-bfc8-460f-af2f-146f5348c7ef)

Builds step 4 of `docs/superpowers/specs/2026-12-07-remote-sessions-design.md` ("Session to task
(the hooks)") on top of step 3 (`docs/superpowers/plans/2026-12-10-remote-sessions-step3.md`,
shipped in v2.6.200). Two pull requests, stacked, each leaving the app working.

## What exists

- The link carries app messages both ways (`IRemoteLink.ToServer/ToClient/FromServer/FromClient`),
  with no request/reply correlation. Observers fire on pool threads and must hand off at once.
  Unknown message types are skipped; the peer's features are in `LinkStatus.PeerFeatures`.
- The server's `RemoteHosting.HostedFor(sessionId, folder)` says whether a session is hosted: by
  session id or short id in `hosted.json`, or by folder while its `claude --bg` is still launching.
- Two gates in `RemoteControl` use it. `ClaudeHook` answers every hook of a hosted session with
  `Quiet`; `Task` refuses every `task ... --session <hosted>` command ("step 4 connects it").
- Every pipe request runs `RemoteControl.Execute(args)` on the UI thread. The pipe has ONE server
  instance on purpose (`ControlPipeServer` header), so a request that waits holds every other
  caller. Hook calls connect within 500 ms and want their reply within 5 s.
- On the client, `HostedStarts` joins the session to its task only when `HostedRows` carries the
  session id, up to one 15 s poll after the start. The session's `SessionStart` hook fires before.
- `StartHosted.Briefing` and `.TaskRecord` exist and are sent empty.

Revised after a review on 2026-12-10; its points are cited as (V1) to (V14).

## The central choice: the pipe never waits for the link

A proxied call cannot be awaited inside the pipe's one instance: a 300 ms round trip would make
every local hook that arrives meanwhile miss its 500 ms connect, and a client PC that dropped off
without closing the socket (up to a minute before the heartbeat notices) would stall the pipe for
the whole budget on every hosted hook. The review confirmed the single instance and the 500 ms
connect (`ControlPipeServer.cs:89`, `ControlClient.cs:36`).

So a hosted call is answered at once with a ticket, and the waiting happens in the caller's own
process:

- The server's gate returns `ControlReply(Pending = 4, "<ticket> <budget ms>")` and sends the call
  across.
- `ControlClient.RunAsync` (every shim, hook script and the Store's `deskbar-cli` go through it;
  checked) sees `Pending` and asks `proxy-wait <ticket>` every 150 ms until it gets a final reply
  or its deadline (the budget from the reply plus 2 s) passes. A `NotRunning` mid-poll (the pipe
  was busy past the connect wait) means poll again, never the answer (V8). RunAsync never returns
  4: at its deadline it returns "The PC that owns this task did not answer in time; the command may
  still reach the task, so check with `task show` before repeating it."
- The server resolves every ticket by its budget: the client's reply, or the fallback when the
  budget runs out first. Budgets: 3 s for hooks (they want 5 s), 20 s for everything else. An
  unknown ticket (the server restarted) answers at once, exit 1, with the same "check before
  repeating" words (V8).
- `proxy-wait` is answered in the pipe handler before the dispatcher, from `HostedCalls` (pure,
  locked), and writes no trace line, so polling costs the UI thread nothing (V9). It gets its own
  timeout predicate in `ControlArguments`, not `IsClaudeHook`, which also drives stdin and
  `HookReply` (V9).
- Client and server are the same exe on the server PC, so a `Pending` reaches an older client only
  across an update restart; the hook scripts end in `exit /b 0`, so the loss is one hook's output.

Rejected: raising the pipe's instance count (the header explains why there is one) and answering
everything from an outbox without waiting (the design keeps the Stop hook's nudges, `task done`
refusals and fresh `task show` answers on the client, in one place).

## Which calls are a hosted session's

The session id decides, never the folder alone (V3, V10):

- Claude Code sets `CLAUDE_CODE_SESSION_ID` in the Bash tool's environment (measured, 2.1.341, the
  version on both PCs; a subagent carries its parent's id, which is the right answer here). The
  pipe client appends `--caller-session <id>` to `task` and `report` when it is set, after the
  existing `--from`. `RemoteControl.Execute` strips it before dispatch, so no handler sees it. An
  older running Deskbar does not strip it and misreads those commands; that only happens across an
  update, while a newer exe answers the shim for an app that has not restarted yet (accepted).
- The server's gate takes the session from `--caller-session`, else (an older client) `--session`,
  never the named session over the caller's own (a session on the server, the manager most of all,
  naming a hosted session must not act as it); for a hook, the hook JSON's `session_id`, and asks `RemoteHosting.HostedCall(sessionId)`: the client's task id when
  the session id or its short-id prefix is on a hosted record.
- The launch window (the hook can come before `claude --bg` has printed the short id): a call whose
  folder is the one launching (one launch per repo at a time already, under the repo lock in
  `RemoteHosting.Run`) gets a ticket that is held, not sent, until the short id is on the record.
  Then it is sent if its session id matches and resolved `Quiet` if not (the person's own session
  in that clone loses that one hook, as today). It is never joined on a folder match (V3).
- Proxied: `claude-hook`, every `task` form and `report`. Not proxied: `claude-wait`,
  `claude-mail`, `claude-retry` and `claude-permission` (they stay as now; permission cards are a
  later task), and the window and workspace commands, which act on the server's desktop where the
  session's windows are. That last one departs from the design's "not available on the server"
  (spec, Session to task): a browser a hosted session opens is on the server, and only the server's
  Deskbar can place it.

## PR A: hooks and task commands reach the client's task

1. Messages (`LinkMessages.cs`), feature `hosted-proxy`:
   - `ProxyCall(Guid Id, Guid TaskId, string SessionId, ValueList<string> Args, DateTimeOffset
     Deadline)`, server to client.
   - `ProxyReply(Guid Id, int ExitCode, string Output)`, client to server.
   - A call whose frame would pass 512 KB has every JSON string value in its hook JSON over 32 KB
     cut to 32 KB with a marker (`tool_response`, `last_assistant_message`, a long prompt); one still
     over goes to the fallback. The link drops the connection on a frame over 1 MB (V7).
2. Server, `HostedCalls` (Core, pure, unit-tested): the open tickets, each with its call, its
   deadline, whether it is held for the launch window, and its reply once one comes.
   `Open(call, deadline, held)`, `Confirmed(sessionId)` / `Unconfirmed`, `Replied(ProxyReply)`,
   `Poll(ticket, now)`: none while it waits, the fallback past the deadline, the reply once there,
   "unknown" for a ticket it never had. Tickets are dropped a minute after they resolve. A reply
   for an unknown or resolved ticket is traced and dropped.
3. Server gates (`RemoteControl`): one gate at the top of `Execute`, after `--caller-session` is
   stripped and after `ClaudeHook`'s `OrphanedWaiterRetired` tap, which must keep running on the
   server because `claude-wait` stays there (V12). For a hosted call with the link up and
   `hosted-proxy` in the peer's features: open a ticket, send the `ProxyCall` from the UI thread
   without awaiting it (a failed send resolves the ticket to the fallback), return `Pending`.
   Otherwise the fallback at once. Fallback in PR A: hooks get `Quiet` (today's answer); anything
   else gets the "may still reach the task, check before repeating" answer (V8). PR B replaces it.
4. Client, `HostedCallRunner` (App/Remote): `FromServer.OfType<ProxyCall>()`.
   - One serial gate for every `RemoteControl.Execute`: the pipe handler and the runner both wait
     on one `SemaphoreSlim(1)` off the UI thread, then run on the dispatcher. Without it a runner
     call could run inside a pipe call while COM pumps the queue (V2; the rebuild trap in
     CLAUDE.md).
   - Refuses a call that arrives after its `Deadline` (the server has already answered it), with a
     trace (V8).
   - Accepts a call when its session id is (a) on any task with `Host == link.Client.PeerId`, or
     (b) named running by the paired server's latest `HostedRows` for that task, or (c) the task has
     a waiting `HostedStarts` entry and the id is on no task as a local session. (b) covers a client
     restart that lost its in-memory entries (V11). Otherwise exit 1, "not a session this PC sent
     to <server>".
   - Hosted context (V1): the runner tells `TaskService` "session X runs on server Y" before it
     executes (a session-to-host map, kept while the session is live), and `TaskService.NewSession`
     stamps `Host` from it, so `task new`, `task join <other>`, the join copy and the rejoin onto a
     closed task all make hosted entries. Acceptance is then by session id across tasks.
   - (c) joins the session to the task first (`HostedStarts.JoinEarly`, the same join a running row
     makes), so the session's own SessionStart briefs it as the task's session.
   - Translates the arguments: `--from` and the hook JSON's `cwd` become the task session's folder on
     this PC; the hook JSON's `transcript_path` is cleared (a server path; the mirror is step 6).
   - In the hosted context the client treats the session as having no permission card (no
     "answer on the page" for AskUserQuestion, whose terminal is on the server) and writes no
     refused-call marker, which the server's `claude-retry` would never see (V12).
   - Runs `Execute` and sends `ProxyReply`. Executed call ids are kept with their replies (PR B
     makes this durable), and a repeat id gets the stored reply without running again.
5. `HostedStarts.Rows`: a live hosted session counts as named when a starting or running row for its
   task carries no session id yet; without this the early join is ended by the next rows.
6. Tests: `HostedCalls` (pending, held then confirmed, held then not, reply, deadline fallback, late
   reply dropped, unknown ticket, pruning); the gate (proxied, link down, no feature, not hosted,
   the verbs left alone, `--caller-session` stripped, the orphan tap still runs); `ControlClient`
   polling on `Pending`, a `NotRunning` mid-poll, the deadline answer, never exit 4 (Windows tests,
   fake pipe, no window); argument translation; runner acceptance (a, b, c, refused, late) and the
   early join; `NewSession` stamping in the hosted context; the rows' naming rule; message round
   trips; the frame cut.

## PR B: the PC asleep, the mirror and the outbox

As built, three points differ from the list below. The SessionStart answer while the PC is away is made
from the mirrored task (HostedAway.Briefing), not from a briefing carried in StartHosted, which stays
empty: the mirror is fresher and needs no second copy of the briefing logic. Only a hook is held on its
launching folder; a task command from that folder belongs to the person's own session and runs on the
server. And the outbox keeps one file for the one paired client, as pairing allows only one.

The review of PR B changed four more. A Stop while the PC is away is answered quietly and not queued:
the Stop hook's checks read the session's transcript, which stays on the server, and its blink and
turn's end would land hours late. Reads other than `task show` and `task link` say the PC is away rather
than queue. Entries older than three days are dropped unapplied, so a client that never takes the outbox
does not get week-old reports the day it updates. And the server sends what waits on every connection
and every half minute, so the outbox never depends on one acknowledgement getting through.

1. Mirror. The client sends `HostedTask(Guid TaskId, string Record)` (the `task show` text) for every
   task with a live hosted session or a waiting start: whenever that text changes (compared with
   the last sent), and all of them after each reconnect. `StartHosted` carries the record and the
   briefing a new session of that task would get. The server keeps both on the hosted record.
2. Outbox, server side (`HostedOutbox`, Core): `remote\outbox.jsonl`, one line per entry
   `{seq, id, taskId, sessionId, args, at}`, appended and flushed before the session is answered.
   The next seq is kept in its own file and never derived from the lines left, so a trim that
   empties the file and a restart do not start it again at 1 (V5).
   - Fallback answers, replacing PR A's. Commands that change the task (every text verb, `answered`,
     `done`, `later`, `subtask`, `relate`, `report` and the other writes) are queued and answer
     "Queued for <PC>: it reaches the task when that PC is back." Reads (`show`, `list`, `link`)
     answer from the mirror. Hooks: SessionStart answers with the cached briefing; PostToolUse for
     `gh pr create` and `gh issue create` is queued (it attaches to the task); Stop queues a
     `stop-check` entry, not the raw hook, and answers `Quiet`; UserPromptSubmit, Notification and
     the rest are not queued, because replaying them hours later would stamp a prompt and a reply at
     the replay time (V13).
   - Order (V4): while the outbox holds entries the client has not acknowledged, new calls from that
     client's sessions are queued too, even with the link up, so a live `answered` can never run
     before a queued `ask` from the outage.
   - A call whose budget ran out with the link up is queued with its own id.
3. Replay. `OutboxFrom(long AfterSeq)` (client to server, after each Welcome and after each entry it
   applies) and `OutboxEntries(ValueList<OutboxEntry>)` (server to client, batched by size under
   256 KB, and pushed when an entry is appended while connected). The client applies entries in
   seq order through the runner (same acceptance and hosted context). After each entry it writes
   `remote\applied.json`: the last applied seq per server and the ids of every call it ran, live or
   replayed, until the server's trim passes them (V6). A replayed id it already ran is skipped. The
   server trims entries at or below an acknowledged seq.
   - A queued command the client refuses (`task done` with an open subtask) becomes a comment on the
     task, "While this PC was away the session's `<command>` was refused: <reason>".
   - A `stop-check` runs the Stop hook's checks; when they would have nudged, the nudge goes on the
     task as a comment (step 5 carries comments to the session).
4. Tests: outbox append, trim, the seq after an emptying trim and a restart, order; the fallback
   table (verb x link state x unacknowledged entries); mirror change detection; replay idempotency by
   seq and by call id across a restart; refusal to comment; stop-check.

## Not in step 4

- Permission cards and the AskUserQuestion and plan dialogs for hosted sessions: the card is
  registered on the PC, but the answer is a file the server's hook script polls, so it needs its own
  relay. Until then a hosted session that needs a permission waits at Claude Code's own prompt on
  the server, as it does today, and shows as waiting on the PC. A PR C or a later task, after A and
  B are tried live.
- Comments, stop and end across the link, keep-warm on the server, the Manage control (step 5);
  transcripts (6); Open Claude (7); the server's meter and the memory copy (8). Pictures in a hosted
  task's text are not carried yet.
