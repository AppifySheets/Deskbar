using System.Text.Json;
using System.Text.Json.Serialization;
using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Remote;

// Constants both ends of the link agree on. A version mismatch refuses the link (see Refused).
public static class LinkProtocol
{
    // 2 since step 3 of remote sessions: the link carries app messages after Welcome, a reader
    // skips message types it does not know, and Hello/Welcome name the features each side has.
    // Later steps add messages and features without another bump; 1 could only ping.
    public const int Version = 2;

    // The only path the server upgrades; anything else is not a Deskbar client.
    public const string Path = "/deskbar-link";
}

// Everything the two PCs say to each other over the WebSocket, one JSON text frame per message.
// The "type" property names the record, so the reader knows which one to build.
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(PairRequest), "pair")]
[JsonDerivedType(typeof(PairGranted), "paired")]
[JsonDerivedType(typeof(Hello), "hello")]
[JsonDerivedType(typeof(Welcome), "welcome")]
[JsonDerivedType(typeof(Refused), "refused")]
[JsonDerivedType(typeof(Ping), "ping")]
[JsonDerivedType(typeof(StartHosted), "start-hosted")]
[JsonDerivedType(typeof(HostedRows), "hosted-rows")]
[JsonDerivedType(typeof(ProxyCall), "proxy-call")]
[JsonDerivedType(typeof(ProxyReply), "proxy-reply")]
[JsonDerivedType(typeof(HostedTask), "hosted-task")]
[JsonDerivedType(typeof(OutboxFrom), "outbox-from")]
[JsonDerivedType(typeof(OutboxEntries), "outbox-entries")]
[JsonDerivedType(typeof(HostedQuestions), "hosted-questions")]
[JsonDerivedType(typeof(HostedAnswer), "hosted-answer")]
[JsonDerivedType(typeof(HostedAnswered), "hosted-answered")]
[JsonDerivedType(typeof(HostedAct), "hosted-act")]
[JsonDerivedType(typeof(HostedActDone), "hosted-act-done")]
[JsonDerivedType(typeof(HostLoad), "host-load")]
[JsonDerivedType(typeof(TranscriptWant), "transcript-want")]
[JsonDerivedType(typeof(TranscriptParts), "transcript-parts")]
[JsonDerivedType(typeof(TranscriptPut), "transcript-put")]
[JsonDerivedType(typeof(TranscriptPutDone), "transcript-put-done")]
[JsonDerivedType(typeof(WorkWant), "work-want")]
[JsonDerivedType(typeof(WorkPart), "work-part")]
[JsonDerivedType(typeof(RunCommand), "run-command")]
[JsonDerivedType(typeof(RunOutput), "run-output")]
[JsonDerivedType(typeof(RunStop), "run-stop")]
[JsonDerivedType(typeof(TaskPicturePut), "task-picture-put")]
[JsonDerivedType(typeof(TaskPicturePutDone), "task-picture-put-done")]
[JsonDerivedType(typeof(TaskPictureHeld), "task-picture-held")]
public abstract record LinkMessage;

// Client to server, first contact: proves the pairing code without sending it.
// Nonce is base64 of 16 random bytes the client drew for this one attempt; Proof is base64 of
// PairingProof.Client (the code over "client", the certificate fingerprint the client saw and Nonce).
public sealed record PairRequest(int Protocol, string Proof, string Nonce, string Machine, string AppVersion) : LinkMessage;

// Server to client, pairing accepted. ClientKey is base64 of 32 random bytes the client keeps for later Hellos.
// ServerProof is base64 of PairingProof.Server: the code over "server", the server's fingerprint, the
// client's Nonce and every other field of this grant. The client checks it before it stores anything,
// so a machine that answers the dial without knowing the code cannot get itself pinned.
public sealed record PairGranted(Guid ServerId, string Machine, string AppVersion, string ClientKey, string ServerProof) : LinkMessage;

// Client to server on every later connection, authenticated by the key from PairGranted.
// Features: what this client can do beyond the protocol (LinkFeatures), so a newer side can tell
// what an older one understands without a protocol bump. An init property, not a constructor
// parameter, so a message without it still reads (as none).
public sealed record Hello(int Protocol, string ClientKey, string Machine, string AppVersion) : LinkMessage
{
    public ValueList<string> Features { get; init; } = [];
}

// Server to client, Hello accepted. Features as in Hello, for the server.
// Host: what kind of machine the server is (LinkFeatures.HostInfo, server-first placement PR 2). An init property and
// nullable, so a Welcome from a server that predates it still reads (as null), and the client takes such a server for
// Windows, the only kind of server that existed before it.
public sealed record Welcome(Guid ServerId, string Machine, string AppVersion) : LinkMessage
{
    public ValueList<string> Features { get; init; } = [];
    public HostInfo? Host { get; init; }
}

// What a server says about itself in its Welcome (docs/superpowers/specs/2026-12-12-server-first-placement-design.md, "Host
// info and the load report (PR 2)", and the Linux host design's "The protocol: HostInfo and the load report"). Os is one of
// HostOs. Machine and AppVersion repeat Welcome's own fields so the record can be kept on its own once the link is down.
// Labels are words the person gives a server to steer placement (PR 3 adds the setting); empty until then.
public sealed record HostInfo(string Os, string Machine, string AppVersion, ValueList<string> Labels)
{
    // How a client opens a terminal on one of this server's sessions over SSH (remote sessions step 7, SshAttach): the
    // account an SSH client logs in as (SshAttach.ThisLogin, DOMAIN\user for a domain account), and the full path of
    // claude.exe here, which an SSH logon cannot find on its own (the spike's item 6: no user PATH over SSH). Init
    // properties and nullable, so a Welcome from an older server still reads (as null) and the client falls back to SSH's
    // default login and a bare `claude`.
    public string? Login { get; init; }
    public string? Claude { get; init; }

    // The names of the environment variables a session started on this server inherits (BuildNeeds.NamesHere), never their
    // values, so a client can tell whether the server can restore a repository's private packages before it moves a session
    // there by itself (Deskbar-reports #173). Null from an older server, which BuildNeeds.WhyNot reads as "does not say".
    // Left out of the JSON while null: a written null would read back as an empty list (ValueListConverterFactory), which
    // says "has none" instead.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ValueList<string>? EnvironmentNames { get; init; }
}

public static class HostOs
{
    public const string Windows = "windows";
    public const string Linux = "linux";

    // This process's OS as HostInfo names it. The link's code runs on the two only.
    public static string Current => OperatingSystem.IsWindows() ? Windows : Linux;
}

// Either direction, the link is turned down. Reason is one of:
// protocol, key, code, expired, locked, used, busy, message (the first message was unreadable or
// not one that may come first), store (the server could not save the new client key).
public sealed record Refused(string Reason, int Protocol, string Machine) : LinkMessage;

// Heartbeat, sent every 20 s by both sides while connected.
public sealed record Ping(DateTimeOffset At) : LinkMessage;

// ---- hosted sessions (remote sessions step 3, plan PR B) ----

// Where a task's folder is, said so the server can find or make its own clone: the path under the
// client's root folder for repos (null when the folder is outside it), the repo's origin URL, and
// for a worktree folder the name of the branch on origin it tracks (null for the main checkout,
// which starts on the default branch).
public sealed record HostedFolder(string? Relative, string Origin, string? Branch)
{
    // A FRESH START FROM THE CLIENT'S MAIN CHECKOUT (task 12bb31f2, SessionHosting.StartFolder): Branch is origin's default
    // branch, and the server starts the session in a detached worktree of its own for the task, at origin's copy of that
    // branch (HostedClones.ForFreshStart), so several fresh starts of one repo run side by side instead of queueing for
    // the one shared remote-<branch> worktree. An init property so a start from an older client reads as false; an older
    // server ignores it and starts in the shared worktree, as it did before.
    public bool Fresh { get; init; }
}

// Client to server: run this task's session there. Idempotent by TaskId: the client sends it again
// until a HostedRows row for the task comes back, and the server answers a repeat for a start it
// already has by changing nothing. Arguments are the `claude` arguments the client built
// (ClaudeStart.Arguments), Briefing the SessionStart briefing, TaskRecord the task as `task show`
// prints it; the last two are carried now so step 4 needs no new message.
public sealed record StartHosted(Guid TaskId, string Title, HostedFolder Folder, ValueList<string> Arguments, string Briefing, string TaskRecord)
    : LinkMessage
{
    // RESTART ON ANOTHER MACHINE (server-first placement PR 3b, LinkFeatures.SessionMove): the id of the session this start
    // resumes, whose transcript the client has sent ahead (TranscriptPut). The server writes that transcript into its own
    // projects folder for the folder it prepared, then runs the Arguments, which are `--bg --resume <id> <message>`. Null
    // for an ordinary start. An init property so a start from an older client still reads (as null); the client sends a
    // resume only to a server that listed session-move, so an older server never gets one.
    public string? Resume { get; init; }

    // A MOVE THAT CARRIES ITS WORK (Deskbar task 203b7362, LinkFeatures.WorkCarry): the client sent the session's packed work
    // ahead (TranscriptPut with Work), and the server applies it in the folder it prepared (WorkCarry.Apply) before the
    // resume runs, or refuses the start with the reason. Sent true only to a server that listed work-carry.
    public bool CarriesWork { get; init; }

    // THE CLIENT'S CLAUDE ACCOUNTS (Deskbar task db1f200c, ClaudeAccounts.CarriedLogins): every login the client knows, as
    // "login:<accountUuid>:<organizationUuid>", uuids only and never a token. The server approves the moves between these
    // and its own accounts in its .claude.json before the session runs, so a session started as one of the client's
    // accounts carries on as the server's instead of stopping on "This session belongs to another account". Filled in at
    // each send (HostedStarts.Send), never saved with a waiting start. An init property: an older client sends none and an
    // older server ignores it, both as before. Never null, for the same reason as HostedRow.McpPending.
    public ValueList<string> Logins { get; init; } = [];
}

// One hosted session as the server knows it. State is one of HostedState. ShortId once `claude --bg`
// printed it, SessionId once `claude agents` listed it. Problem says why a start was refused or failed.
// Since: when the state last changed.
public sealed record HostedRow(Guid TaskId, string State, string? ShortId, string? SessionId, bool Busy, string? Problem, DateTimeOffset Since)
{
    // Step 5, part B: the facts keep-warm judges by (HostedWarmth). An older server's rows have none, and keep-warm then
    // leaves the session alone, as it did before.
    public HostedWarmth? Warmth { get; init; }

    // Deskbar task 16e20e78: for an ended session, why it ended, as its background job recorded it (HostedOutcome). An
    // older server's rows have none, and the client says only that it ended, as it did before.
    public HostedOutcome? Outcome { get; init; }

    // Deskbar task e27d08ab ("why still not read - it is working on the remote, doesn't show locally"): for a running
    // session, whether words still wait in its inbox or mid-turn file on the server (CommentInbox.Waiting there). A comment
    // the server put into that inbox is marked Sent on the client, and only the server can see the session's waiter take
    // it, so without this it read "sent, not read yet" for good while the session worked on it. False lets the client turn
    // the task's Sent comments Read (HostedStarts.ReadOnServer). An older server sends none, and they stay Sent as before.
    public bool? Unread { get; init; }

    // Deskbar task 8495fd3e: for a running session that waits at its start (HostedBook.WaitingProblem), the servers of its
    // folder's .mcp.json that no settings file there decides yet (McpApprovalFile.Pending), so the client's task page can
    // draw a checkbox per server (TasksWindow.McpCard). Empty from an older server, for any other row, or when the folder's
    // files could not be read: the client then offers only the question's two buttons, as before. Never null: a null
    // ValueList is written as [] and read back empty (ValueListConverter), so a row without names would not come back
    // equal to itself off the wire (the Release run of Deskbar #1311 failed on exactly that).
    public ValueList<string> McpPending { get; init; } = [];

    // Deskbar task a1580e20: for a running session, whether `claude agents` lists it with status "waiting" (a dialog or a
    // permission prompt mid-turn, ClaudeAgent.Waiting), so the client's waiting watch can read the screen of a hosted
    // session that waits on a dialog no hook heard (ClaudeSessions.CheckWaiting there, ScreenQuestions). Sent by a server
    // that lists LinkFeatures.ScreenPress; null from an older one, or for any other row, which the client reads as not waiting.
    public bool? Waiting { get; init; }
}

// Server to client after every poll of `claude agents`: every hosted session the server has a record
// of, ended and refused ones included, so the client can tell "ended" from "not sent".
public sealed record HostedRows(ValueList<HostedRow> Rows) : LinkMessage
{
    // The server's permission card is in effect (its permission setting on, and its Claude Code new enough for the hook),
    // so its hook script registers a hosted session's questions and relays them (HostedQuestions). The client reads it
    // from the latest rows: a server that relays nothing must not get a page-led dialog question that points at a card
    // which never comes (plan docs/superpowers/plans/2026-12-11-hosted-permission-cards.md, R3). An older server's rows
    // have no such field and read as false.
    public bool RelaysCards { get; init; }

    // Step 5, part B: the server's own load, as its machine-busy hold reads it, so the client pauses hosted sessions while
    // THE SERVER is busy (Petre: "busy pause decided on the server"). An older server's rows have none: no pause.
    public HostedLoad? Load { get; init; }

    // THE SERVER'S CLAUDE ACCOUNTS (Deskbar task ca4f20b4, the other half of StartHosted.Logins): every login the server
    // knows, as "login:<accountUuid>:<organizationUuid>", uuids only and never a token. A session started on a server
    // belongs to the server's account; moved back to the client, or on to another server, the target may never have seen
    // that account and the session stopped on "This session belongs to another account". The client keeps these
    // (ClaudeAccountSwitch.ApproveCarried), approves the moves between them and its own, again right before a move resumes
    // a session here (SessionMover.ToHere), and carries them on its starts to other servers (ClaudeAccountSwitch.Logins).
    // An init property: an older server sends none and an older client ignores them, both as before. Never null, for the
    // same reason as HostedRow.McpPending.
    public ValueList<string> Logins { get; init; } = [];
}

// The server's machine-busy state (ClaudeSessions.MachineBusy on the server, judged by its own settings). BusyForMs: how long
// its busy spell has lasted, none while it is calm or its setting is off. A length, never a moment: the two PCs' clocks need
// not agree. Why: the spell's reason (the CPU or memory averages). Measuring: its Deskbar has not yet measured a whole window
// since it started, so "calm" is not yet known and carry-ons wait (MachineLoadState.Measuring).
public sealed record HostedLoad(long? BusyForMs, string Why, bool Measuring);

// What keep-warm on the client needs to judge a hosted session (remote sessions step 5, part B; Petre's pick B: "this PC
// decides"), read by the server from the session's transcript, which exists only there: the last billed call (none when the
// transcript has none), how long its cache lives, and why a round must not go now (KeepWarm.Blocked's reasons: a turn cut
// off, an API error, a usage limit's note, unfinished subagents), none when nothing blocks it. Sent on every HostedRow the server can read it for.
public sealed record HostedWarmth(UsageCall? Last, long CacheLifeMs, string? Blocked)
{
    // How long before the rows were sent the last call was, by the server's clock (review of the branch): Last.At is the
    // server's moment, and the two PCs' clocks need not agree, so the client rebuilds Last.At from this on arrival
    // (HostedStarts.Rows). None from a server that sends none: Last.At is then used as it came.
    public long? LastAgoMs { get; init; }

    // The id of the last turn when an Esc ended it (ClaudeTranscript.InterruptedTurn, Deskbar-reports #209), empty when its
    // marker has none; null when it ended any other way, and from a server that sends none. Not a Blocked reason: Deskbar's
    // own Hold and Stop can leave the same marker, and only the client knows those turns (KeepWarm.Interrupted).
    public string? InterruptedTurn { get; init; }

    [JsonIgnore] public TimeSpan CacheLife => TimeSpan.FromMilliseconds(CacheLifeMs);
}

// ---- the hosted session's calls (remote sessions step 4, plan PR A) ----

// Server to client: a hook call or a task command that a hosted session made on the server, for the client to run
// against its own task as if it had come in on its own pipe. Id names the call, so the reply can find its ticket and a
// repeat of the same call (PR B's outbox) is answered without running twice. TaskId is the client's task the session
// was started for; SessionId is Claude's session id, the same on both machines. Args are the pipe arguments as the
// session's own Deskbar got them (the client translates the server's folders to its own). BudgetMs: how long the server
// waits for the answer before it answers the session itself; the client drops a call it could not start within that
// long of receiving it (its answer would go nowhere, and the session was told the command may have to be checked). A
// length of time, never a moment: the two PCs' clocks need not agree (review of PR A, finding 1).
public sealed record ProxyCall(Guid Id, Guid TaskId, string SessionId, ValueList<string> Args, long BudgetMs) : LinkMessage
{
    [JsonIgnore] public TimeSpan Budget => TimeSpan.FromMilliseconds(BudgetMs);
}

// Client to server: what running a ProxyCall answered, exit code and output as the pipe would have returned them.
public sealed record ProxyReply(Guid Id, int ExitCode, string Output) : LinkMessage
{
    // The wake the answer starts in the session, by its ledger name (WakeLedger.Name, "parked"), when the call was a Stop
    // hook the client answered with a nudge (ControlReply.Wake); null otherwise. Report Deskbar-reports #166: the client
    // records that wake in its own ledger, but the session's transcript is on the server, so the server records it too,
    // stamped as the answer arrives (RemoteHosting), before the session can read it. An init property and a name, not the
    // enum: a reply from a client that predates it reads as none, and a name this server does not know is skipped.
    public string? Wake { get; init; }
}

// ---- the PC asleep (remote sessions step 4, plan PR B) ----

// Client to server: the task a hosted session works for, as `task show` prints it here, sent whenever it changes and
// again after every reconnect. The server keeps the last one, and answers the session's reads from it while this PC is
// away (HostedAway).
public sealed record HostedTask(Guid TaskId, string Record) : LinkMessage;

// Client to server: "I have applied every outbox entry up to AfterSeq; send me the ones after it." Sent after each
// Welcome and after each batch it applied. The server drops the acknowledged entries and sends the rest.
public sealed record OutboxFrom(long AfterSeq) : LinkMessage;

// One call a hosted session made while this PC could not take it, kept by the server in order. Kind is one of
// OutboxKind (only a call to run as it is, so far).
public sealed record OutboxEntry(long Seq, string Kind, ProxyCall Call, DateTimeOffset At);

// One kind so far; the field is on the wire so a later kind (a dialog's answer, say) needs no new message.
public static class OutboxKind
{
    public const string Call = "call";
}

// Server to client: outbox entries in seq order, a batch at a time (HostedOutbox.Batch keeps a message well under the
// link's frame limit).
public sealed record OutboxEntries(ValueList<OutboxEntry> Entries) : LinkMessage;

// ---- a hosted session's permission questions (plan docs/superpowers/plans/2026-12-11-hosted-permission-cards.md) ----
//
// The server keeps the question: the slot its hook script polls, the code the answer must carry, and every rule that ends
// it. The client shows a copy as a card on the task's page and sends back the click, never a code or an answer line; the
// server turns the click into the slot's answer through its own PermissionDesk, from its own copy of the request.

// One question the server relays. Id is the server's name for it (a fresh Guid per registration: the slot is a name of the
// server's folder and the code never leaves it). Hook is the PermissionRequest JSON, cut when it is big (HostedQuestionSet,
// R1), so a card can show a marked cut text. HeldMs: how long the server still offers it, a length and not a moment,
// because the two PCs' clocks need not agree.
public sealed record HostedQuestion(Guid Id, Guid TaskId, string SessionId, string Hook, long HeldMs);

// Server to client: EVERY question the server relays now, the whole set, so one lost message cannot leave a card behind
// and a client restart needs only the next set. Seq rises with every set one server process sends; the client ignores a
// set older than the last it applied on the current connection (sends run on the pool and may pass each other, R2).
public sealed record HostedQuestions(long Seq, ValueList<HostedQuestion> Questions) : LinkMessage;

// One pick of a multiple-choice dialog: the question's text and the answer chosen (DialogAsk.AnswerLine's input).
public sealed record HostedPick(string Question, string Answer);

// Client to server: the user's click on a copy. Kind is one of HostedAnswerKind. Decision: a PermissionDecision's name for
// "decision", a PlanDecision's for "plan". Index: the suggestion's for "suggestion". Picks: a dialog's answers. Note: the
// plan's note. The server applies it through the PermissionDesk method of that kind, which builds the line from its own
// request, so nothing the client sends can become the hook's output except through those methods' own rules.
public sealed record HostedAnswer(Guid Id, string Kind, string Decision, int Index, ValueList<HostedPick> Picks, string Note) : LinkMessage;

public static class HostedAnswerKind
{
    public const string Decision = "decision";
    public const string Suggestion = "suggestion";
    public const string Dialog = "dialog";
    public const string Plan = "plan";
}

// Server to client: an answer the server could not apply (the question had ended, or its rules refused it). Sent only on
// a refusal; the client notes it on the task, so a click that did not count says so.
public sealed record HostedAnswered(Guid Id, string Error) : LinkMessage;

// ---- the client acts on a hosted session (remote sessions step 5, part A) ----
//
// Until step 5 the link carried only what a hosted session said to its task (step 4) and never the other way: a comment on
// the task said "comments do not reach it there yet" (CommentWake.HostedNote), and Stop and End refused. Now the client
// sends what it wants done to the session, and the SERVER picks the road with its own comment waker's rules (inbox, resume,
// stop then resume) against its own `claude agents` list, because only the server can see the session's process, waiter
// and transcript.

// Client to server: do Kind (HostedActKind) to the hosted session SessionId of the client's task TaskId. Text is the message
// for a comment, as the client's waker composed it; empty for a stop or an end. Id names the act: the client sends it again
// until a HostedActDone with that Id comes back (the link may drop either message), and the server answers a repeat it has
// already carried out with the first answer instead of doing it twice (HostedActs.Seen on the server).
public sealed record HostedAct(Guid Id, Guid TaskId, string SessionId, string Kind, string Text) : LinkMessage
{
    // Step 5, part B: a message for the turn the session is in now (a busy pause, or a comment the user wrote while it
    // works), with how long ago that turn began as this PC saw it from the session's hooks. The server puts it into the
    // session's mid-turn file, which its mail hook hands over after the next tool call, and refuses it once the turn is
    // over. None: a message for the session's next turn, as in part A.
    public long? TurnAgeMs { get; init; }

    // Only for that turn (a busy pause): refused once the turn is over, never left for the next one. Without it (a comment
    // the user wrote while the session works) a turn that ended meanwhile takes the message by the usual road (review).
    public bool IntoTurnOnly { get; init; }

    // The user ticked "Stop Claude's turn and send now" under the comment box (Deskbar task 65bc7021, after task 060f6502
    // built the tick for sessions of this PC). The server stops the session's turn, or restarts it when idle, and resumes it
    // with everything its inbox still held and then this message (HostedSessionActs.StopAndSend), instead of leaving the
    // message for the turn's next tool call or its end. A server older than this field ignores it and takes the usual
    // road, which the client then says on the task (HostedActSender.Answered).
    public bool StopsTurn { get; init; }

    // The wake a Comment starts in the session, by its ledger name (WakeLedger.Name: "user-comment", "watch-nudge",
    // "stall-ask" and the rest), from the client's PendingAct.Reason; null for every other kind. After report
    // Deskbar-reports #166, which moved the Stop nudge's wake (ProxyReply.Wake): the client records each delivered comment in
    // ITS ledger once HostedActDone comes back, but the session's transcript is written on the server, whose usage digest,
    // audit and alarm read that server's transcripts against that server's ledger, so they took every such turn for typing.
    // The server records this wake for the session and task when it delivers the act (RemoteHosting.Act), stamped on its
    // own clock as the act arrives, before the turn it starts (or, for one put into the inbox while a resume of the session
    // was under way, once that resume has begun its turn: Deskbar task 9edfdc92). A name, not the enum, and an init property: an act from an
    // older client reads as none, and a name the server does not know is skipped with a trace line.
    public string? Wake { get; init; }
}

// Server to client: what became of a HostedAct. Road is one of HostedActRoad when it was carried out; Error says why not,
// and is then the line the client writes on the task.
public sealed record HostedActDone(Guid Id, string Road, string? Error) : LinkMessage
{
    // A stop and send (HostedActRoad.StoppedForComment or RestartedForComment) that carried messages the session had not
    // read yet: the client then marks every comment of the task still Sent as Read, since the server's inbox is empty now.
    public bool WithUnread { get; init; }

    // A keep-warm round's end (HostedActKind.KeepWarmEnd, part B): the call the round's reply made, read from the session's
    // transcript on the server, so the client measures the round as it measures its own. None when no reply was found.
    public UsageCall? Reply { get; init; }

    // A leave act sent with HostedActKind.CarryWork (Deskbar task 203b7362): the work the server packed from the session's
    // folder instead of refusing, which the client then fetches (WorkWant). None when the folder held nothing to carry.
    public CarriedWork? Carried { get; init; }

    // A Stop (HostedActKind.Stop) that went through: the transcript id of the turn it ended, read on the server once
    // `claude stop` had returned (task 1d876eae). The client saves it as the session's TaskSession.StoppedTurn, as its own
    // Stop button does, so the task's page ends that turn: the transcript never does, and the page went on saying
    // "Working · running ..." under an idle session. Null from an older server, or when the transcript had no such entry.
    public string? StoppedTurn { get; init; }

    // Deskbar task a1580e20: the session's screen as `claude logs` shows it on the server, its last lines with the escape
    // codes taken out (ScreenDialog.ForWire). On a Screen act, the screen read; on a ScreenPress act that went through, the
    // screen after the press, so the client asks at once about a dialog that followed (the account picker's confirm). Only
    // from a server that lists LinkFeatures.ScreenPress; null otherwise.
    public string? Screen { get; init; }

    // Deskbar task c1c2d155: on a RemoteControl act that went through, the session's page on claude.ai, which the client
    // writes on the task for the person to open on a phone. Null on any other act, and from an older server.
    public string? Link { get; init; }

    // Deskbar-reports #140: on a leave act (or an End) sent with HostedActKind.TakeUnread, a copy of the words still waiting
    // unread in the session's inbox or mid-turn file on the server when it was ended there, oldest first, cut at
    // SessionMove.UnreadLimit; the client puts them in the resume message on the machine the session goes to. The server
    // keeps them until HostedActKind.ForgetUnread. Null when nothing waited, and from an older server.
    public string? Unread { get; init; }
}

public static class HostedActKind
{
    // A message for the session: the user's comment, or one of Deskbar's own (a watch nudge, a deploy check).
    public const string Comment = "comment";
    // Stop the session's turn now (`claude stop`), as Stop on the task's page does for a session of this PC.
    public const string Stop = "stop";
    // End the session for good: stopped and its process killed, as End does here (ClaudeSessions.End.cs).
    public const string End = "end";
    // Part B: a keep-warm round the client judged due. Text is the round's message (SessionBriefing.KeepWarm). The server
    // picks the road with KeepWarm.RoadOf against its own list, waiter and inbox, and remembers when the round went.
    public const string KeepWarm = "keep-warm";
    // Part B: the round is over (its Stop hook reached the client, or it timed out). The server takes back an unread round
    // message, reads the reply's call, and stops a session it resumed for the round unless Text is KeepRunning or real work
    // reached the session meanwhile (a message in its inbox).
    public const string KeepWarmEnd = "keep-warm-end";
    // KeepWarmEnd's Text when the client saw real work reach the session during the round (a turn of its own, a wake).
    public const string KeepRunning = "keep-running";
    // Server-first placement PR 3b: the session moves to another machine. The server checks its own folder (no uncommitted
    // tracked changes, an upstream, nothing unpushed) and refuses with the reason, or ends the session as End does. Only
    // sent to a server that listed LinkFeatures.SessionMove; an older one would answer that it does not know the act.
    public const string Leave = "leave";
    // Deskbar task 203b7362: a leave act's Text when the session's work may come along. Instead of refusing a folder with
    // work origin lacks, the server packs that work (WorkWant serves it) and ends the session; it still refuses what a move
    // cannot carry (work in two folders, a folder git cannot read). Sent only to a server that listed LinkFeatures.WorkCarry.
    public const string CarryWork = "carry-work";
    // Deskbar task e0324eb0: the person's answer to the question about the project's MCP servers that the session waits on
    // at its start (McpQuestion). Text is AnswerUse or AnswerWithout, or since task 8495fd3e a per-server pick
    // (McpAnswer.ActText, only to a server that lists LinkFeatures.AnswerStartPick). The server answers in its own folder
    // (McpApprovalFile.Answer) and respawns the session (`claude respawn`). A server older than this answers that it does
    // not know the act, which the task's thread then says.
    public const string AnswerStart = "answer-start";
    public const string AnswerUse = "use";
    public const string AnswerWithout = "without";
    // Deskbar task 02a17107: read what the session's screen waits on (`claude logs <short id>` on the server). A message the
    // server handed to the session's waiter started no turn within ResumeLanding.Wait, and the client's rows show the
    // session running but not busy: the client asks this to say on the task WHY (Claude Code's account picker, another
    // picker, or nothing recognised). The answer's Road is ResumeLanding.RoadOf(ScreenWait). Sent only to a server that
    // lists LinkFeatures.ReadScreen; for an older one the client says the general line without asking.
    public const string Screen = "screen";
    // Deskbar task a1580e20: press an answer in the dialog on the session's screen (ScreenQuestions on the client, the
    // person's click on the task's answer button). Text is ScreenPick.ActText: the option picked and the dialog's options,
    // so the server presses only while the same dialog is up (ScreenPresser there). Done: the road is Pressed and Screen
    // the screen after it; refused with the reason, ScreenQuestion.Gone when the dialog had changed and nothing was
    // pressed. Sent only to a server that lists LinkFeatures.ScreenPress.
    public const string ScreenPress = "screen-press";
    // Deskbar task c1c2d155: turn Remote Control on in the session, so the person carries on from the Claude app on a
    // phone or at claude.ai/code. The server types /remote-control into a hidden attach (SessionRemoteControl) unless the
    // job's state.json already names a bridge; done, the road is RemoteControlOn and HostedActDone.Link the session's
    // claude.ai page. Sent only to a server that lists LinkFeatures.RemoteControl.
    public const string RemoteControl = "remote-control";
    // Deskbar task 86347515: put the running session on another model, for that session only (ModelSwitch there, through a
    // hidden attach). Text is the alias (ModelChoice.Alias: "opus", "sonnet"). Done: the road is ModelSwitched; the page reads
    // the new name from the session's mirrored transcript. Sent only to a server that lists LinkFeatures.SwitchModel.
    public const string SwitchModel = "switch-model";
    // Deskbar-reports #140, #141 and #142: the session asked to move to another machine once its turn ends (`task restart
    // --after-turn`), and the client queued the move. The server marks it as leaving (CommentInbox.MarkLeaving), so the
    // Stop's waiter there does not wake it with words that reached its inbox before the queue: they wait for the leave
    // act, which hands them back (HostedActDone.Unread). Done: the road is Held. Sent only to a server that lists
    // LinkFeatures.HoldForMove; an older one is not asked, and the move then waits for any turn those words start.
    public const string HoldForMove = "hold-for-move";
    // HoldForMove's Text for its two other uses: Release, the queued move is off (dropped, refused or failed), so the mark
    // goes and the session's waiter hands its inbox over again; Forget, the move went and the session resumed on the other
    // machine with a copy of its unread words (HostedActDone.Unread), so the copy left here goes, or a later move back
    // would deliver it twice.
    public const string ReleaseHold = "release";
    public const string ForgetUnread = "forget";
    // A leave act's (or a HereAnyway End's) Text when the client wants a COPY of the session's unread words with the
    // answer (HostedActDone.Unread). The words stay in the inbox there until the client says ForgetUnread, so a move that
    // fails after the leave (no transcript, no upload, no answer) loses none. An older server ignores the Text of an End.
    public const string TakeUnread = "take-unread";
}

public static class HostedActRoad
{
    // Into the session's inbox, which its live waiter hands it within seconds (or its next turn reads).
    public const string Inbox = "inbox";
    // The session was not running and was resumed with the message as its prompt.
    public const string Resumed = "resumed";
    // The session was stopped (a lapsed waiter, or nothing else could reach it) and resumed with the message.
    public const string StoppedAndResumed = "stopped-and-resumed";
    // The user's comment ticked "Stop Claude's turn and send now" (HostedAct.StopsTurn, Deskbar task 65bc7021): the turn
    // the session was in was stopped, or the idle session restarted, and resumed with the comment at once.
    public const string StoppedForComment = "stopped-for-comment";
    public const string RestartedForComment = "restarted-for-comment";
    // Esc pressed in a hidden attach and the comment typed in (Deskbar task e139c2a4): the session was neither stopped nor
    // resumed, and its terminal and background jobs live on.
    public const string EscapedForComment = "escaped-for-comment";
    // A stop or an end went through.
    public const string Stopped = "stopped";
    public const string Ended = "ended";
    // Part B: a keep-warm round went through a stop and a resume (no live waiter, or listed without a process).
    public const string Restarted = "restarted";
    // Part B: a keep-warm round ended (HostedActDone.Reply carries the reply's call, if found).
    public const string RoundEnded = "round-ended";
    // Deskbar task a1580e20: the answer picked was pressed in the dialog, and the dialog went away (HostedActKind.ScreenPress).
    public const string Pressed = "pressed";
    // Deskbar task c1c2d155: Remote Control is on in the session (HostedActKind.RemoteControl), HostedActDone.Link its page.
    public const string RemoteControlOn = "remote-control-on";
    // Deskbar task 86347515: the session runs on the model asked for (HostedActKind.SwitchModel).
    public const string ModelSwitched = "model-switched";
    // HostedActKind.HoldForMove carried out: the session is marked as leaving (Deskbar-reports #140).
    public const string Held = "held";
    // Refused: the server did nothing (Error says why).
    public const string None = "none";
}

// ---- the server's load (server-first placement PR 2) ----

// Server to client, every 15 s while connected and at once when its busy verdict changes (HostLoadReporter), sent only to a
// client that listed LinkFeatures.HostLoad. Cpu and Disk are percents (0..100) averaged over the readings since the last
// report; MemoryUsed and MemoryTotal are bytes. Steal is the CPU steal percent where the OS reports one (a Linux VPS), else
// null. ClaudeSessions counts the running `claude` sessions on the server, its own and hosted ones, and ClaudeMemory sums
// the private memory of every `claude` process there (ClaudeProcesses). ClaudeWorking counts the sessions in a turn, the
// number the cap is about (ClaudeRunning.Count): idle sessions waiting for an answer take no slot. An init property so a
// report from a build before it still reads (as 0). Cap is the server's session cap
// (ClaudeMaxSessions). Busy is the server's own machine-busy verdict, its reason in words, or null when not busy: the
// client never recomputes it, because the server samples every second and a 15 s report would give a coarser and later
// verdict on the same thresholds. At is when the server measured it, on the server's clock.
public sealed record HostLoad(
    double Cpu,
    long MemoryUsed,
    long MemoryTotal,
    double Disk,
    double? Steal,
    int ClaudeSessions,
    long ClaudeMemory,
    int Cap,
    string? Busy,
    DateTimeOffset At) : LinkMessage
{
    public int ClaudeWorking { get; init; }
}

// ---- a hosted session's transcript, mirrored on the client (remote sessions step 6, TranscriptMirror) ----
//
// The client asks; the server answers with what was appended since. A pull, not a push: the client knows what it holds (its
// files' lengths), so a lost message, a reconnect or a client restart costs one more ask and never a gap or a doubled line.

// One transcript file and how many bytes of it the client holds. File is the server's path under its projects folder, with
// "/" between the parts (TranscriptMirror.IsSafe): "<project>/<session>.jsonl", or a subagent's
// "<project>/<session>/subagents/<name>.jsonl", or a Workflow agent's
// "<project>/<session>/subagents/workflows/<run id>/<name>.jsonl", or the record of its compactions' calls,
// "<project>/<session>/subagents/model-calls/<name>.jsonl.record".
public sealed record TranscriptHave(string File, long Length);

// Client to server: send me what session SessionId of my task TaskId wrote past Have. A file the client does not list it
// holds none of. Ask names this ask, and the answer carries it back, so an answer to an older ask that arrives late is not
// taken for the newer one's (review of step 6, finding 2). The client keeps one ask per session in flight and asks again at
// once while the answer says More.
public sealed record TranscriptWant(Guid Ask, Guid TaskId, string SessionId, ValueList<TranscriptHave> Have) : LinkMessage
{
    // The client takes Workflow agents' files (Deskbar task fa05e53b). An older client does not say it, and the server then
    // leaves them out: that client refuses the names, and one refused name holds off the session's whole mirror.
    public bool Workflows { get; init; }

    // The client takes the record of Claude Code's own calls (Deskbar task ee8fa37d), said apart from Workflows for the same
    // reason: a client of the release between the two takes those and refuses this.
    public bool ModelCalls { get; init; }
}

// Bytes of one file starting at Offset, as base64url (RFC 4648 section 5: "-" and "_" for "+" and "/"). Not plain base64:
// the link's JSON writes each "+" as six characters, and a transcript in Georgian, say, made an answer outgrow the frame
// limit, which drops the link and repeats on every reconnect (review of step 6, finding 1). Offset is the length the client said it held, or 0 when the server's file
// is shorter than that (the file was replaced): the client then starts the file again.
public sealed record TranscriptPart(string File, long Offset, string Data);

// Server to client, the answer to one TranscriptWant: the parts (main transcript first), More when the server held some back
// to keep the message under the frame limit, Error when it would not answer (no record of the session, an unreadable file).
public sealed record TranscriptParts(Guid Ask, Guid TaskId, string SessionId, ValueList<TranscriptPart> Parts, bool More, string? Error) : LinkMessage;

// ---- restart on another machine (server-first placement PR 3b, LinkFeatures.SessionMove) ----
//
// A session moves by its transcript: the client sends it to the target server in chunks, one at a time, each answered,
// and then a StartHosted with Resume starts `claude --bg --resume` there. Moving from a server back to this PC needs no
// message of its own: the transcript is the mirror the client already keeps (TranscriptWant), and the server's half is the
// leave act (HostedActKind.Leave).

// Client to server: bytes of session SessionId's main transcript, for task TaskId, at Offset, as base64url (TranscriptMirror.
// Encode), at most TranscriptMirror.Budget bytes before encoding so a frame stays well under the link's limit. Move names
// the whole transfer, so an answer to an older move's chunk is not taken for this one's. Offset 0 starts the staged file
// again; any other offset must be where the staged file ends. Last marks the final chunk.
public sealed record TranscriptPut(Guid Move, Guid TaskId, string SessionId, long Offset, string Data, bool Last) : LinkMessage
{
    // Deskbar task 203b7362: these are the bytes of the session's packed work (WorkCarry), not its transcript, staged beside
    // it until the start (StartHosted.CarriesWork). Sent only to a server that listed LinkFeatures.WorkCarry.
    public bool Work { get; init; }
}

// ---- a move carries its work (Deskbar task 203b7362, LinkFeatures.WorkCarry) ----
//
// The work a session leaves on a server comes to the client by asking (as the transcript mirror does): the leave act packs
// it on the server, and the client asks for it a part at a time from Offset, each part answered before the next ask. To
// another server it then goes as TranscriptPut with Work set; to this PC it is applied in the session's folder here.

// Client to server: the bytes of the work packed when session SessionId of task TaskId left, from Offset.
public sealed record WorkWant(Guid Ask, Guid TaskId, string SessionId, long Offset) : LinkMessage;

// Server to client: the answer to one WorkWant, at most TranscriptMirror.Budget bytes as base64url, Last when the package
// ends there (the server then lets its copy go), Error when it has none (nothing packed, or the leave was another one).
public sealed record WorkPart(Guid Ask, long Offset, string Data, bool Last, string? Error) : LinkMessage;

// Server to client: the answer to one TranscriptPut, the staged file's length after it, or Error when it was not written
// (a name it refused, an offset that would leave a gap, a disk error). The client sends the next chunk only after this.
public sealed record TranscriptPutDone(Guid Move, long Length, string? Error) : LinkMessage;

// ---- a question's Run button on the session's machine (server-first placement PR 3b, LinkFeatures.RemoteRun) ----

// Client to server: run Command in Shell (a CommandShell's name) for task TaskId, in the folder the server's hosted session
// SessionId works in, headless. Id names the run; every RunOutput carries it back.
// Private (Deskbar-reports #82): the fence said `private`, so the server keeps no output file and sends no output, only the
// exit code. Optional with a default, so an older client's message still reads. A private run goes only to a server that
// listed LinkFeatures.PrivateRun; the client drops any output that comes back for one all the same (RemoteRunSender).
// Attended (Deskbar task 3cd9ec44, LinkFeatures.AttendedRun): run it over SSH. The server writes the scripts but starts
// nothing; its first RunOutput carries Attend, the command line the client's SSH terminal runs there, and the rest of the
// run goes as any other, read from the wrapper's files.
public sealed record RunCommand(Guid Id, Guid TaskId, string SessionId, string Shell, string Command, bool Private = false, bool Attended = false) : LinkMessage;

// Server to client: output of run Id as it came (Text, maybe empty), in order by Seq from 0. The last one carries ExitCode;
// Error, on a last one, says why the command never ran (no record of the session, a script that could not be written).
// Attend: for an Attended run, the command line its SSH terminal runs on the server; on one piece only, the first.
public sealed record RunOutput(Guid Id, long Seq, string Text, int? ExitCode, string? Error, string? Attend = null) : LinkMessage;

// Client to server (Deskbar-reports #129, LinkFeatures.RunStop): the user pressed Stop on run Id on the task's page. The
// server ends the run, which kills the wrapper and everything it started (HostedCommandRuns' finally), and answers with a
// last RunOutput whose Error says it was stopped. A run the server does not know (it has ended already) is left alone.
// Sent only to a server that listed RunStop; an older one would never end the run, so the page offers no Stop for it.
public sealed record RunStop(Guid Id) : LinkMessage;

// ---- task pictures for a hosted session (remote sessions design, "Pictures"; LinkFeatures.TaskPictures) ----
//
// A picture pasted into a task lives in the client's task-images folder. Before the client sends a message whose text names
// one (HostedPictures.CarriedTexts), it sends the picture to the server in chunks, one at a time, each answered, and the
// server puts it under its own task-images and rewrites the client's paths in those messages to its own (HostedPictures).
// Client to server: bytes of the picture Relative ("task-images/<task id>/<name>.png", TaskImages.IsOurs) at Offset, as
// base64url (TranscriptMirror.Encode), at most TranscriptMirror.Budget bytes before encoding. Put names the transfer, so an
// answer to an older one's chunk is not taken for this one's. ClientFolder is the client's state folder, the prefix of the
// absolute paths the client's texts give, which the server rewrites. Offset 0 starts the picture again; any other must be
// where the staged bytes end. Last marks the final chunk, after which the picture is in place.
public sealed record TaskPicturePut(Guid Put, string Relative, string ClientFolder, long Offset, string Data, bool Last) : LinkMessage;

// Server to client: the answer to one TaskPicturePut, the staged length after it, or Error when it was not written (a path
// it refused, an offset that would leave a gap, a disk error). The client sends the next chunk only after this.
public sealed record TaskPicturePutDone(Guid Put, long Length, string? Error) : LinkMessage;

// Client to server, only to a server that listed LinkFeatures.TaskPictureCheck: does it hold the picture Relative already,
// Length bytes whose SHA-256 is Sha256 (lowercase hex)? Asked before any bytes are sent, so a reconnect does not send every
// picture again (Deskbar task 3c74b7be: on 2026-12-13 a client re-sent hundreds of megabytes after each reconnect, and the
// link dropped while it did). The server answers with a TaskPicturePutDone for the same Put: Length equal to the one asked
// and no Error when its copy is that picture, anything else when it is not (the client then sends it in chunks). ClientFolder
// is the client's state folder, as in TaskPicturePut, so a server that holds every picture still knows the prefix to rewrite.
public sealed record TaskPictureHeld(Guid Put, string Relative, string ClientFolder, long Length, string Sha256) : LinkMessage;

public static class HostedState
{
    public const string Starting = "starting";
    public const string Running = "running";
    public const string Ended = "ended";
    public const string Refused = "refused";
}

// The names of optional abilities exchanged in Hello and Welcome. A side sends a message that
// depends on a feature only when the other side listed it.
public static class LinkFeatures
{
    // The server takes StartHosted and sends HostedRows. Listed only while its role is on.
    public const string HostedStart = "hosted-start";

    // The client runs ProxyCall and answers ProxyReply (step 4). Listed by the client; the server proxies a hosted
    // session's calls only to a client that listed it, and answers them itself otherwise.
    public const string HostedProxy = "hosted-proxy";

    // The client keeps the server's outbox: it sends HostedTask and OutboxFrom and applies OutboxEntries (step 4, PR B).
    // Without it the server answers a hosted session's calls that cannot go as PR A did, queueing nothing.
    public const string HostedOutbox = "hosted-outbox";

    // A hosted session's permission questions cross the link (plan 2026-12-11-hosted-permission-cards): listed by both
    // sides. The server relays questions only to a client that listed it, and the client counts on cards only from a
    // server that listed it (and whose rows say RelaysCards).
    public const string HostedPermission = "hosted-permission";

    // The server carries out HostedAct (comments, stop and end for a hosted session) and answers HostedActDone (step 5,
    // part A). The client sends an act only to a server that listed it; to an older server it says so on the task.
    public const string HostedActs = "hosted-acts";

    // The server's Welcome carries HostInfo. Listed by the server; a server without it reads as Windows.
    public const string HostInfo = "host-info";

    // The client takes HostLoad. Listed by both (both ends run the same build), read by the server: it sends the load
    // report only to a client that listed it, so an older client never has to skip it.
    public const string HostLoad = "host-load";
    // The server answers TranscriptWant with TranscriptParts (step 6, TranscriptMirror). The client asks only a server that
    // listed it; an older server's hosted sessions show no steps on this PC, as before.
    public const string TranscriptMirror = "transcript-mirror";

    // Server-first placement PR 3b: the server takes TranscriptPut, StartHosted.Resume and the leave act, so a task's session
    // can be restarted on it or moved off it. Listed by the server; the client offers it as a target only then.
    public const string SessionMove = "session-move";

    // Deskbar task e0324eb0: the server carries out HostedActKind.AnswerStart (the answer to the MCP servers' question a
    // hosted session waits on at its start). Listed by the server; the client asks that question on a task only for a
    // server that listed it, and leaves an older server's waiting session to its own terminal as before.
    public const string AnswerStart = "answer-start";

    // Deskbar task 8495fd3e: the server also takes a per-server pick in HostedActKind.AnswerStart (McpAnswer.Only, Text
    // McpAnswer.PickPrefix and a name per line) and sends the waiting servers' names on its rows (HostedRow.McpPending).
    // The client draws the checkbox card only for a server that lists it; an older one would refuse the pick's text.
    public const string AnswerStartPick = "answer-start-pick";

    // Server-first placement PR 3b: the server runs RunCommand for its hosted sessions and streams RunOutput back. Listed by
    // the server; without it the Run button of a hosted session's question says the server cannot run commands yet.
    public const string RemoteRun = "remote-run";

    // Task 12bb31f2: the server reads HostedFolder.Fresh and starts such a start in a detached worktree of the task's own,
    // reuses it on a re-start, and removes it once its record is gone. Listed by the server; the client sends Fresh only to
    // a server that listed it (HostedStarts.Send), and an older server gets the start without it, so it starts in the
    // shared remote-<branch> worktree as it always did.
    public const string FreshStart = "fresh-start";

    // Task pictures for a hosted session (remote sessions design, "Pictures"): the server takes TaskPicturePut and rewrites
    // the client's task-images paths in StartHosted, HostedAct, HostedTask and ProxyReply to its own copies. Listed by the
    // server; the client carries pictures only to a server that listed it, and an older server's sessions get the client's
    // paths as before.
    public const string TaskPictures = "task-pictures";

    // Deskbar task 3c74b7be: the server answers TaskPictureHeld, so the client asks before it sends a picture's bytes and
    // sends only the ones the server lacks. Listed by the server; an older server is sent every picture again after each
    // reconnect, as before.
    public const string TaskPictureCheck = "task-picture-check";

    // Deskbar-reports #82: the server reads RunCommand.Private and keeps a private run's output to itself (no output.txt,
    // no RunOutput text). Listed by the server; the client sends a private run only to a server that listed it, since an
    // older one would write the secret to its disk and send it over the link.
    public const string PrivateRun = "private-run";

    // Deskbar task 3cd9ec44: the server reads RunCommand.Attended, writes the run's scripts without starting them and
    // answers with RunOutput.Attend. Listed by the server; the client offers Run over SSH only through a server that listed
    // it, since an older one would run the command headless instead.
    public const string AttendedRun = "attended-run";

    // Deskbar-reports #129: the server takes RunStop and ends that run with its whole process tree. Listed by the server;
    // the client offers Stop on a hosted session's run on the task's page only for a server that listed it.
    public const string RunStop = "run-stop";

    // Deskbar task 203b7362: a move carries the work it would leave behind. The server packs it on a leave act sent with
    // HostedActKind.CarryWork and serves it (WorkWant), stages it from TranscriptPut.Work, and applies it for a start with
    // StartHosted.CarriesWork. Listed by the server; to or from an older one a move refuses such work as before.
    public const string WorkCarry = "work-carry";

    // Deskbar task 02a17107: the server answers HostedActKind.Screen with what the session's screen waits on. Listed by the
    // server; the client asks only a server that listed it, and for an older one says the general "started no turn" line.
    public const string ReadScreen = "read-screen";

    // Deskbar task a1580e20: a dialog only the screen shows is asked on the task of a hosted session too, and answered from
    // it. The server answers the Screen act with the screen's text (HostedActDone.Screen), carries out
    // HostedActKind.ScreenPress, and says on its rows which sessions wait on a dialog (HostedRow.Waiting). Listed by the
    // server; for an older one the client says the one line about the screen it said before, and asks nothing.
    public const string ScreenPress = "screen-press";

    // Deskbar task c1c2d155: the server carries out HostedActKind.RemoteControl and answers with the session's claude.ai
    // link (HostedActDone.Link). Listed by the server; for an older one the task window says it cannot, and asks nothing.
    public const string RemoteControl = "remote-control";

    // Deskbar task 86347515: the server carries out HostedActKind.SwitchModel. Listed by the server; for an older one the
    // page still shows the model, and its pill says why it cannot be changed.
    public const string SwitchModel = "switch-model";

    // Deskbar-reports #140, #141 and #142: the server holds a session's waiter for a queued move (HostedActKind.HoldForMove)
    // and hands the session's unread words back with its leave (HostedActDone.Unread). Listed by the server.
    public const string HoldForMove = "hold-for-move";
}

// JSON in and out. Read never throws: a bad frame from the other PC is an expected situation.
public static class LinkJson
{
    // The two Respect* switches make the reader as strict as the records: every constructor
    // parameter must be present (RespectRequiredConstructorParameters) and a non-nullable string
    // may not be null (RespectNullableAnnotations). Without them {"type":"hello"} read as a
    // successful Hello full of nulls, and a hostile frame got past the reader into code that
    // assumes the fields are there. Now it is the same "unreadable message" failure as garbage.
    static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
    };

    // Serialized as the base type so the "type" discriminator is written, and written first.
    public static string Write(LinkMessage m) => JsonSerializer.Serialize<LinkMessage>(m, Options);

    // Bad JSON, an unknown "type" (NotSupportedException) and a literal null all become the same failure.
    public static Result<LinkMessage> Read(string json)
    {
        try
        {
            return Maybe.From(JsonSerializer.Deserialize<LinkMessage>(json, Options))
                .ToResult("unreadable message");
        }
        catch (Exception e) when (e is JsonException or NotSupportedException or ArgumentNullException)
        {
            return Result.Failure<LinkMessage>("unreadable message");
        }
    }

    // Like Read, but a well-formed message of a type this build does not know is not a failure: it
    // is None, and the conversation skips it. That is what lets a newer peer add messages without
    // breaking an older one. Garbage, a known type with missing fields, and a frame that is not an
    // object with a string "type" stay failures, which end the conversation as before.
    public static Result<Maybe<LinkMessage>> ReadAny(string json) =>
        TypeOf(json) is { HasValue: true } type && !Known.Contains(type.Value)
            ? Result.Success(Maybe<LinkMessage>.None)
            : Read(json).Map(Maybe.From);

    // Every "type" this build can read, from the JsonDerivedType attributes on LinkMessage, so a
    // message added there is known here without a second list to keep in step.
    static readonly IReadOnlySet<string> Known = typeof(LinkMessage)
        .GetCustomAttributes(typeof(JsonDerivedTypeAttribute), false)
        .Cast<JsonDerivedTypeAttribute>()
        .Select(a => a.TypeDiscriminator as string)
        .OfType<string>()
        .ToHashSet(StringComparer.Ordinal);

    // The "type" of a JSON object, or None when the frame is not an object with a string "type".
    static Maybe<string> TypeOf(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("type", out var t)
                && t.ValueKind == JsonValueKind.String
                ? Maybe.From(t.GetString()!)
                : Maybe<string>.None;
        }
        catch (Exception e) when (e is JsonException or ArgumentNullException)
        {
            return Maybe<string>.None;
        }
    }

    // The "protocol" number of a frame, read without building the message. The server looks at it
    // before anything else: a peer on another protocol may send messages that no longer parse here,
    // and it should still be told "protocol" (which the person can act on) instead of "unreadable".
    // None when the frame is not a JSON object or carries no whole-number "protocol".
    public static Maybe<int> PeekProtocol(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("protocol", out var p)
                && p.ValueKind == JsonValueKind.Number
                && p.TryGetInt32(out var n)
                ? Maybe.From(n)
                : Maybe<int>.None;
        }
        catch (Exception e) when (e is JsonException or ArgumentNullException)
        {
            return Maybe<int>.None;
        }
    }
}
