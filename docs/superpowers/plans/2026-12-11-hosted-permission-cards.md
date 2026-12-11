# Remote sessions: a hosted session's permission cards and dialogs on this PC

[Deskbar task 32f3b70b](https://deskbar.app/task#32f3b70b-2ae5-4d4c-b06c-6d931a5c4591)

The "PR C" that `docs/superpowers/plans/2026-12-10-remote-sessions-step4.md` left under "Not in step 4". Step 4
(v2.6.201 and v2.6.202) carries a hosted session's hooks and task commands to the client, but its PermissionRequest
hook still registers on the server, whose Deskbar has no task for the session and answers nothing, so Claude Code's own
dialog waits on the server's terminal, where nobody looks. The spec (`2026-12-07-remote-sessions-design.md`, Session to
task) wants the card on the client's task page, and while the client is away, the question to wait for it.

One pull request.

## Revised after the review (R1 to R10)

A review of this plan against the code on 2026-12-11 changed these points; where they differ from the sections below,
these win.

- R1, frame size. The set is one frame and the link drops a frame over 1 MB. Each question's hook JSON is cut whenever
  it passes 64 KB (strings over 16 KB cut with the existing marker, which the card shows), and the set is filled oldest
  first up to 600 KB; a question that does not fit is left out and traced, and stays with the server's terminal.
- R2, the set is sequenced and re-sent. `HostedQuestions` carries `Seq`, rising per server process; the client ignores
  a set older than the last it applied on this connection. The server sends it on every change, every new connection,
  after every answer, and every 20 s while it relays any question. All sends go through one serial queue. On the client
  only Mirror, TakeCopy, Expire and ReleaseAll touch a copy: `Forget` (the client's own QuestionsSettledBy) and
  `Register` pass copies by, because the server's own Forget ends the question and the next set follows.
- R3, the server's Inbox look. The server's keeper releases every question when the Inbox look is off; relayed
  questions are left out of that release. `RelaysCards` needs `SupportsPermissionHook` too, or the server's
  PermissionRequest entry is the plain task script and no card comes.
- R4, rewording after a client restart. `OrphanedCardsGone` and `PlacedCardsGone` count a hosted session's dialog as
  still carded until a set from its server has been applied on the current connection, so a restart does not reword a
  page-led question to the terminal before the copies come back.
- R5, the Notification's detail and the mode. The server forwards every hosted PermissionRequest to the client as a
  hosted `claude-hook` call too (the reply is not waited for), so the client's existing `PromptDetailNoted` and
  `ModeHeard` run as for a local session's task-script entry. `HostedQuestions` does not call `NotePermission`.
- R6, refusals stay in place. A copy's click runs the same checks the desk runs locally (a dialog's answers covering
  every question, a plan's note, the suggestion's index, no Allow or Deny for a dialog) before the copy is taken, so a
  refused click keeps the card and the picks. A send that fails puts the copy back.
- R7, a dialog asked while this PC was away. Its PreToolUse and Notification were answered quietly on the server, so
  nothing placed its question. When Mirror adds a dialog or plan copy whose task has no question, its question is
  placed the way `DialogAsked` places a page-led one.
- R8, chimes. `QuestionChimes` leaves relayed questions out on the server.
- R9, the client's feature across a server restart: assumed listed until the client's first connection, as
  `clientKeepsOutbox` is.
- R10, a copy's card has no Pass (it would hand the question to a terminal nobody watches), and nothing of a relayed
  request is traced on either PC.

## What exists

- The permission hook script (`claude-permission-hook.cmd`) makes a slot folder under the state folder, calls
  `claude-permission --slot <name>` once with the hook JSON, gets a 128-bit code back, then polls the slot for
  `answer.txt` carrying "<code> <word>", and for a dialog, a plan or a picked suggestion fetches the answer line with
  `claude-permission --fetch` (PermissionDesk, RemoteControl.Permission). The code never leaves the server's memory and
  the hook script's environment. There is no pipe verb that answers: only a click in Deskbar's own window does.
- `claude-permission` is not proxied (step 4 plan, "Which calls are a hosted session's"). On the server,
  `RemoteControl.Registered` finds no task for a hosted session and answers nothing, so the terminal asks.
- A hosted session's other hooks (Stop, UserPromptSubmit, SessionStart, Notification, PreToolUse) are proxied to the
  client, so the server's `QuestionsSettledBy` never sees them, and the client's `CardDraws` says no card for a session
  that runs elsewhere (review V12 of step 4), so its AskUserQuestion question leads to the terminal.
- The server's PermissionKeeper reads the server's own `claude agents`, which lists a hosted session (it is a background
  session there), so the server's `Keep` already knows when a hosted session stops waiting on a prompt.

## The central choice: the server owns the question, the client shows a copy

The slot, the code and every rule that ends a question stay on the server, where the script runs. The client holds a
copy of each relayed question, draws it as a card, and sends back what the user clicked: the decision, never an answer
line or a code. The server turns the click into the slot's answer through the desk methods it already has (`Answer`,
`AnswerSuggestion`, `AnswerDialog`, `AnswerPlan`), so the line a dialog's script prints is built from the server's own
copy of the request, and the code is never on the wire.

Why not the other way round (the client registers, the server forwards the code): the code would cross the link and sit
in the client's memory for a script it cannot see, and every end of a question (the script's heartbeat, the server's
session list, the slot) would have to be relayed to the client to keep its copy honest. With the server owning it, the
client's copy is a view: wrong at worst for a moment, never able to answer a question the script no longer reads.

Not changed: the answer is still only a click in Deskbar's window. The link is the paired, authenticated channel
(LinkSecrets), and a click on the client is the user's click; no pipe verb on either PC answers.

## Messages (`LinkMessages.cs`), feature `hosted-permission`

Both sides list the feature (`RemoteLinkHost`'s identity). The server relays only to a client that listed it, the
client counts on cards only from a server that listed it.

- `HostedQuestion(Guid Id, Guid TaskId, string SessionId, string Hook, long HeldMs)`: one relayed question. Id is the
  server's name for it (a new Guid per registration, never the slot, which is a server path name); Hook is the
  PermissionRequest JSON, cut like a ProxyCall's (`HostedCallFallback.CutJson`, made reusable) when it is big; HeldMs is
  how long the server still offers it (a length, not a moment: the clocks need not agree).
- `HostedQuestions(ValueList<HostedQuestion> Questions)`, server to client: EVERY question the server relays now, sent
  whenever that set changes, on every new connection, and after every answer it handles. The client makes its copies
  match it. A whole set rather than added/removed events: one lost message cannot leave a card behind, and a client
  restart needs nothing more than the next connection.
- `HostedAnswer(Guid Id, string Kind, string? Decision, int Index, ValueList<HostedPick> Picks, string Note)`, client to
  server: a click. Kind is `decision` (Allow, Deny, AllowAuto, Pass), `suggestion` (Index), `dialog` (Picks: question and
  answer pairs), `plan` (Decision is the PlanDecision, Note).
- `HostedAnswered(Guid Id, string Error)`, server to client: sent only when the server could not apply an answer (the
  question had ended, or the server refused it). The client notes it on the task, so a click that did not count says so.
- `HostedRows` gains `RelaysCards` (init, default false): the server's permission setting is in effect, so its hook
  script registers questions at all. The client reads it from the latest rows: a server with the setting off sends no
  cards, and a page-led dialog question would point at a card that never comes.

## Server

1. `PermissionDesk.Pending` gains `RelayId` (`Guid?`). `Register(..., relayId)` sets it. `Relayed` lists the questions
   that have one; `SlotOfRelay(id)` finds one. `PermissionHandover.Entry` carries it, so a server restart puts the
   question back relayed (an older handover file reads as not relayed).
2. `RemoteControl.Registered`: a new branch before the task check, for a session the server hosts for a client that
   relays (`TaskSessionCommands.RelaysQuestions(sessionId)`, RemoteHosting: the session is on a hosted record and the
   client listed `hosted-permission` at its last connection). It registers when the server's permission setting is in
   effect (`ClaudePermissionsInEffect`; the Inbox look is the client's business), the hook is not headless, a dialog is
   one the card can draw (`DialogAsk.Of` or `PlanAsk.Of`, the same rule), and the slot is given: `Register(slot, asked,
   listed: hook.Background, mark: as now, relayId: new Guid)`, and answers the code as for a local question.
   Registered while the link is down too: the spec's "the session blocks until the client is back"; the server's
   terminal still shows its own dialog in parallel, as it always does.
3. `RemoteControl.ClaudeHook`: a hosted session's hook runs `QuestionsSettledBy` on the server before it is proxied, so
   Stop, the user's prompt, SessionEnd and a resume end the server's question as they end a local one. It touches only
   the server's desk, which holds nothing but relayed questions for a hosted session.
4. `HostedQuestionRelay` (App/Remote, new), built beside RemoteHosting with the desk:
   - On the desk's Changed, on each new connection of a client that listed the feature, and after each answer: builds
     the set (`HostedQuestionSet.Of(desk.Relayed, taskOf, now)` in Core, pure: the session's task from the hosted
     record, the cut hook JSON, the hold left; a question whose session is no longer on a record is left out) and sends
     it when it differs from the last one sent on this connection, or always on a new connection.
   - `FromClient.OfType<HostedAnswer>()` on the UI thread: finds the slot by RelayId and calls the desk method the kind
     names. A refusal sends `HostedAnswered` with the reason. The set follows either way.
   - Desk, sends and lookups on the UI thread; sends on the pool, a failure traced (the next change or connection
     sends the set again).

## Client

1. `PermissionDesk.Pending` gains `Host` (`Guid?`): a copy of a question the server with that id holds.
   - `Mirror(Guid host, IReadOnlyList<Copy>)` makes the host's copies match the list: adds the new ones (slot
     `relay-<id:N>`, never a slot name the script makes, so `Sweep`, `Resume` and `Delete` never touch one; `Listed`
     false and no mark, so `Keep` and `Settle` pass them by; `Until` from HeldMs), drops the missing ones, keeps the
     rest as they are. One card per session holds across both kinds: a copy replaces the session's older question.
   - `Quiet` passes copies by (no heartbeat file here: the server's own Quiet ends the question, and the set follows).
   - `HandOver` releases copies without handing them over (the next connection's set brings them back).
   - `TakeCopy(slot, answeredOnCard)` takes a copy off for a click, noting `answeredOnCard` for a dialog's or plan's
     answer as `HandedLine` does, so `CardsGone` does not reword its question in the moment before the set follows.
   - `Answer`, `AnswerSuggestion`, `AnswerDialog` and `AnswerPlan` refuse a copy ("answered through the server"):
     the board routes a copy's click before it reaches them, and nothing may write a slot for one.
2. `RemoteControl.HostedQuestions(Guid host, IReadOnlyList<HostedQuestion>)` (Core, so it is unit-tested with the rest of
   the permission rules): keeps the copies a card would show for a local question, by the client's rules (the
   permission setting in effect and the Inbox look on, the session on an open task and hosted by THIS server
   (`TaskService.HostOf`), the request parses, a dialog the card can draw), notes each new one for the Notification
   question's wording (`NotePermission`, transcript none), and calls `desk.Mirror`. Called on the UI thread.
3. `HostedQuestionMirror` (App/Remote, new): `FromServer.OfType<HostedQuestions>()` on the UI thread calls it.
   `FromServer.OfType<HostedAnswered>()` notes on the task "Your answer on this PC did not reach the session on <server>:
   <reason>". The link going down leaves the copies (a click then says the server is not connected, and the card stays);
   a new connection's set corrects them.
4. The board's four answer methods (`TasksBoard.Permission.cs`): for a copy (`Host` set), the mirror sends the
   `HostedAnswer` and the copy is taken off (`TakeCopy`); refused with "The server is not connected; the question waits
   for it." and the card left when the link is down. The plan's thread line is noted as for a local plan.
5. `CardDraws` and the dialog lead: a session that runs elsewhere has a card when its server relays cards
   (`TaskSessionCommands.CardsRelayed(sessionId)`: the session's host is the connected server, which listed the feature
   and whose latest rows say `RelaysCards`). Otherwise the question leads to the terminal, as now.

## Not in this change

- The window and workspace commands keep acting on the server's desktop: the step 4 plan decided that on purpose (a
  browser a hosted session opens is on the server, and only the server's Deskbar can place it).
- `claude-retry` (auto mode's refused call made again, task 686bc5c6) stays on the server, and the client still writes
  no refused-call marker for a hosted session. A refused call's card would need the retry relayed too.
- Mode switches the client presses into a session's terminal (`DialogOpened`, `ModeHeard` from the permission hook): the
  terminal is on the server.

## Tests

- Messages: round trips of the four, HostedRows' new field read from an older frame as false.
- `PermissionDesk`: relayed registration and lookup; handover with RelayId and an older entry without it; Mirror (add,
  drop, keep, one card per session against a local question); Quiet, Keep, Settle, Sweep and HandOver passing copies
  by; TakeCopy and answeredOnCard; the answer methods refusing a copy.
- `HostedQuestionSet`: a relayed question in, a local one out, one whose session left the record out, the cut, the hold.
- `RemoteControl`: the server branch (registers relayed with the setting on; quiet with it off, headless, an undrawable
  dialog, no slot, a client that does not relay); a hosted hook's Stop and prompt forgetting the server's question;
  `HostedQuestions` on the client (kept, refused by each rule, NotePermission); `CardDraws` with and without relay.
- The relay and the mirror are thin App wiring over these; the manual steps below cover them live.

## Manual steps (run live with the paired server)

- HP1: a task run on the server asks a Bash permission; its card shows on this PC's task page; Allow runs the command
  on the server.
- HP2: the same with Deny, and with a "Yes, and ..." suggestion.
- HP3: an AskUserQuestion: the task's question leads to the page, the card's Send answers the session.
- HP4: a plan (ExitPlanMode): approve from the card.
- HP5: answer one in the server's terminal instead: the card leaves this PC within a few seconds of the server noticing.
- HP6: sleep this PC while a session asks; wake it: the card is there and answers.
- HP7: restart Deskbar on this PC while a card shows: it comes back after the link reconnects.
