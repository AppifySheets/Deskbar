using System.Collections.Immutable;
using System.IO;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;

namespace Deskbar.App.Remote;

// THE CLIENT SENDS ITS COMMENTS, STOPS AND ENDS TO A HOSTED SESSION (remote sessions step 5, part A; design
// docs/superpowers/specs/2026-12-07-remote-sessions-design.md, "Task to session").
//
// Petre, on a task whose session ran on the server, under "comments do not reach it there yet": "shit, why not?". Until
// now a hosted session could talk to its task (step 4) and the task could not talk back. Now:
//   * CommentWaker asks Takes for a task's hosted session, and when it does, plans WakePlan.Server and hands the message
//     here (Comment) instead of writing CommentWake.HostedNote;
//   * Stop (ClaudeTaskActions.StopTurn) and End (ClaudeSessions.EndSession) hand theirs here too.
// Each becomes a HostedAct in a queue (HostedActQueue), saved to remote\acts.json so a restart of this PC keeps it, and goes
// to the server that runs the session as soon as that server is connected and offers LinkFeatures.HostedActs; again every
// minute until its HostedActDone comes back. The server picks the road (RemoteHosting.Act, HostedSessionActs), and the
// answer says which:
//   * a comment that went into the inbox is marked Sent, one that resumed the session Read, as CommentWaker marks its own;
//     a Sent one turns Read once the server's rows say the inbox is empty (HostedStarts.ReadOnServer, Deskbar task e27d08ab);
//   * a refusal is written on the task, so a comment never vanishes in silence;
//   * an end marks the task's entry ended by the user, as End does here.
// An act that has waited GiveUp (two days) for its server is dropped and said on the task.
//
// What Takes says: the session's server is still paired, and its latest rows still name the session (a server keeps a
// record a week after the session ended, HostedBook.KeepEndedRecord, so a comment then resumes it there), or no rows have come from it since this PC
// started (it may be asleep; the act waits). A connected server that does not offer HostedActs is an older Deskbar: Takes
// says no, and the waker writes HostedNote, which says to update it. A session that joined less than JoinGrace ago is taken
// even before the rows name it, since rows lag a fresh start and the server refuses a session it does not know anyway
// (Deskbar-reports #95). Stop and End answer the specific reason (Refusal), never HostedNote, which speaks of comments.
//
// Threads: everything on the UI thread (`ui`): the queue, the tasks, the link's messages observed there.
public sealed class HostedActSender : IDisposable
{
    static readonly TimeSpan Tick = TimeSpan.FromSeconds(15);

    readonly TaskService tasks;
    readonly IRemoteLink link;
    readonly HostedStarts starts;
    readonly IScheduler ui;
    readonly Action<string> trace;
    readonly string path;
    readonly CompositeDisposable subscriptions = new();
    readonly Action<WakeEntry> recordWake;
    HostedActQueue queue;

    public HostedActSender(TaskService tasks, IRemoteLink link, HostedStarts starts, string stateFolder, IScheduler ui, Action<string> trace,
        Action<WakeEntry>? recordWake = null)
    {
        // Part B: a message the server delivered goes in the wake ledger with its reason, as CommentWaker records its own, so
        // the busy pause sees its pause delivered (BusyCandidate.PauseDelivered) and its carry-on too.
        this.recordWake = recordWake ?? (_ => { });
        this.tasks = tasks;
        this.link = link;
        this.starts = starts;
        this.ui = ui;
        this.trace = trace;
        path = Path.Combine(stateFolder, "acts.json");
        queue = Load(path, trace);
        subscriptions.Add(link.FromServer.Of<HostedActDone>().ObserveOn(ui).Subscribe(m => Answered(m.Server, m.Message)));
        // On every change of the link (a server connecting) and every Tick: send what is due, drop what waited too long.
        subscriptions.Add(link.Changed.Select(_ => System.Reactive.Unit.Default)
            .Merge(Observable.Interval(Tick, ui).Select(_ => System.Reactive.Unit.Default))
            .ObserveOn(ui).Subscribe(_ => Pump()));
    }

    /// <summary>Whether a message, stop or end for this hosted session can go to its server (see the header).</summary>
    public bool Takes(TaskSession session) => Refusal(session).HasNoValue;

    /// <summary>
    /// Whether a comment for this hosted session still waits for its server's answer. The server may be compacting the session
    /// or resuming it with the comment, so a busy row then is that work, whatever its last Stop hook said (ClaudeTaskActions.InTurn).
    /// </summary>
    public bool CommentOnItsWay(string sessionId) => queue.Waits(sessionId, HostedActKind.Comment);

    // A session that joined this long ago or less goes to its server even when the server's latest rows do not name it yet
    // (Deskbar-reports #95): a session on IT-PC094 ran `task start --on IT-PC094` and `task end-sessions` straight after,
    // and the end was refused here because the rows, sent every few seconds, still predated the new session. The server
    // checks every act against its own book (RemoteHosting.Act) and answers a session it does not know with a refusal,
    // which lands on the task, so letting a new one through costs nothing.
    static readonly TimeSpan JoinGrace = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Why a message, stop or end for this hosted session cannot go to its server, none when it can (see the header). Each
    /// reason is its own sentence (Deskbar-reports #95): Stop and End used to answer CommentWake.HostedNote, which speaks of
    /// comments and says to update the other PC even when both run the same version and the server just had not listed
    /// the session yet.
    /// </summary>
    public Maybe<string> Refusal(TaskSession session) =>
        !session.Host.HasValue
            ? "This session does not run on another PC."
            : link.Servers.FirstOrDefault(s => s.Id == session.Host.Value) is not { } server
                ? "This session ran on a PC that is no longer paired with this one, so Deskbar cannot reach it."
                : server.Status.State == LinkState.Connected && !server.Status.PeerFeatures.Contains(LinkFeatures.HostedActs)
                    ? $"Deskbar on {MachineOf(server.Id)} is too old to take this; update it there."
                    : !starts.Knows(server.Id, session.Id).GetValueOrDefault(true) && ui.Now - session.Joined > JoinGrace
                        ? $"{MachineOf(server.Id)} no longer keeps a record of session {Short(session.Id)}, so it has ended there."
                        : Maybe<string>.None;

    /// <summary>
    /// A message for the hosted session (CommentWaker's WakePlan.Server): queued and sent. <paramref name="comments"/>: the
    /// user's comments it carries, marked once the server says where they went. <paramref name="stopsTurn"/>: the user
    /// ticked "Stop Claude's turn and send now" (HostedAct.StopsTurn, Deskbar task 65bc7021).
    /// </summary>
    public void Comment(Guid taskId, TaskSession session, string message, IReadOnlyCollection<Guid> comments,
        WakeReason reason = WakeReason.UserComment, Maybe<TimeSpan> turnAge = default, bool intoTurnOnly = false, bool stopsTurn = false)
    {
        // One deploy check at a time waits for a server that is away (HostedActQueue.DeployCheckWaits).
        if (reason == WakeReason.DeployCheck && queue.DeployCheckWaits(session.Id))
            trace($"hosted acts: a deploy check for {session.Id} not queued, one waits already");
        else if (intoTurnOnly) IntoTurn(taskId, session, message, reason, turnAge);
        else Queue(taskId, session, HostedActKind.Comment, message, comments, reason, turnAge, stopsTurn);
    }

    // A MESSAGE ONLY FOR THE TURN RUNNING NOW (a busy pause) IS NEVER QUEUED (review of the branch): queued while the server
    // is away and sent hours later, it would land in some later turn, or as a new turn, and wake a session that finished
    // on its own. So it goes now, to a connected server, once; the server refuses it if the turn has ended. Delivered, it
    // goes in the wake ledger, so the busy pause sees it landed (BusyCandidate.PauseDelivered).
    void IntoTurn(Guid taskId, TaskSession session, string message, WakeReason reason, Maybe<TimeSpan> turnAge)
    {
        if (!CanAsk(session) || turnAge.HasNoValue)
        {
            trace($"hosted acts: {reason} for {session.Id} dropped, its server is not connected or it is not in a turn");
            return;
        }
        Observable.FromAsync(() => Ask(taskId, session, HostedActKind.Comment, message, IntoTurnWithin,
                // Its wake by name too (HostedAct.Wake), so the server records it beside the session's transcript as
                // this PC records it below (after report Deskbar-reports #166).
                act => act with { TurnAgeMs = (long)turnAge.Value.TotalMilliseconds, IntoTurnOnly = true, Wake = WakeLedger.Name(reason) }))
            .ObserveOn(ui)
            .Subscribe(answer => answer.Match(
                _ => recordWake(new WakeEntry(ui.Now, session.Id, Maybe.From(taskId), reason, IntoTurn: true)),
                error => trace($"hosted acts: {reason} for {session.Id} not delivered: {error}")));
    }

    static readonly TimeSpan IntoTurnWithin = TimeSpan.FromSeconds(30);

    /// <summary>
    /// A message the server delivered for the session's next turn (Deskbar task 02a17107): the task, the session, when its
    /// act was queued, and how it went (into the inbox, or by a resume), for ClaudeSessions' landing check
    /// (ClaudeSessions.ExpectTurn). Set by the App; none, nothing watches it.
    /// </summary>
    public Action<Guid, string, DateTimeOffset, LandingRoad>? Landing { get; set; }

    // ---- the window on the task, opened again after the server's hidden attach bumped it (Deskbar task c5e26d86) ----
    //
    // A hosted session takes one `claude attach` at a time. Stop and a ticked comment (and a comment right after a Stop's
    // Esc) are carried out on the server through a hidden attach that presses a real Esc and types (Deskbar task e139c2a4,
    // HostedSessionActs.TypedAfterEsc); the roads that fall back to `claude stop` and a resume end the process the attach
    // runs on. Either way the SSH terminal Open Claude opened on this PC (ClaudeTaskActions.OpenHosted) is pushed off and
    // closes. On this PC's own sessions ClaudeSessions.Reopen opens such a window again; a hosted session is not listed
    // here, so nothing did. So the sender notes, as it queues the act, whether a window was open on the task (WindowOpen),
    // and once the server answers with a road that bumps it (Bumps), hands the task and session to ReopenWindow, which
    // waits for the old window to go and opens a new one.

    /// <summary>
    /// Whether a window Deskbar opened is open on the task now (ClaudeTaskActions.HasWindow). Set by the App; none: no act
    /// reopens anything, as before.
    /// </summary>
    public Func<Guid, bool>? WindowOpen { get; set; }

    /// <summary>
    /// Opens the window on the task's hosted session again (ClaudeTaskActions.ReopenHosted): the task and the session's id.
    /// Set by the App; none: nothing is reopened.
    /// </summary>
    public Action<Guid, string>? ReopenWindow { get; set; }

    // The sessions whose window was open when a stop or a comment for them was queued, by session id: when the latest
    // such act was queued, and whether an answer since went through the session's attach (Bumps). PER SESSION, NOT PER
    // ACT (review of the branch, finding 2): a Stop and a comment sent seconds apart each take the attach on the server,
    // and the comment may be queued after the Stop's bump closed the window, when WindowOpen says no. Kept per session,
    // the note carries over to it, and the window is reopened once, at the answer of the last act still waiting for the
    // session, so a reopened window is not pushed off again by the next act's hidden attach. In memory only: after a
    // restart of this app the window it would reopen is no concern of an act answered later. UI thread only.
    ImmutableDictionary<string, (DateTimeOffset Queued, bool Bumped)> windowOn = ImmutableDictionary<string, (DateTimeOffset, bool)>.Empty;

    // How long after the latest act was queued its answer still reopens the window. A stop or comment that waited for a
    // server that was away is answered long after the SSH window, which broke with the link, was given up on: opening one
    // then would be a window nobody asked for. The same two minutes a ticked comment keeps its tick (StopTickFor), written
    // out: StopTickFor is declared further down, and a static field read before its own initializer runs reads zero.
    static readonly TimeSpan ReopenFor = TimeSpan.FromMinutes(2);

    // The roads that went through the session's one attach: the hidden one's Esc and typing (Stopped by a real Esc,
    // EscapedForComment), or a `claude stop` and a resume that ended the process the attach ran on (the Stopped fallback,
    // StoppedForComment, RestartedForComment, and StoppedAndResumed: a plain comment right after a Stop's fallback, or
    // one for a session whose waiter lapsed, review finding 1). The server answers those only once the session runs
    // again (HostedSessionActs: RunAndFind before Stopped and StoppedAndResumed, the resume before the comment roads), so
    // a new attach finds it. Into the inbox (Inbox), a resume of a session that had no process (Resumed: no live attach
    // to bump), or End, touch no live attach or want none.
    static bool Bumps(string kind, string road) =>
        kind == HostedActKind.Stop && road == HostedActRoad.Stopped
        || kind == HostedActKind.Comment && road is HostedActRoad.EscapedForComment or HostedActRoad.StoppedForComment
            or HostedActRoad.RestartedForComment or HostedActRoad.StoppedAndResumed;

    static bool TakesAttach(string kind) => kind is HostedActKind.Stop or HostedActKind.Comment;

    // Notes the act's window (see above): a stop or a comment queued while a window is open on its task, or while the
    // session already has a note (an earlier act's answer, or its bump, may be under way).
    void NoteWindow(HostedAct act)
    {
        if (!TakesAttach(act.Kind)) return;
        var noted = windowOn.TryGetValue(act.SessionId, out var note);
        if (noted || WindowOpen?.Invoke(act.TaskId) == true)
            windowOn = windowOn.SetItem(act.SessionId, (ui.Now, noted && note.Bumped));
    }

    // The answer to a stop or comment of a noted session (see above). A road that went through the attach marks the note;
    // while another stop or comment for the session still waits, nothing more happens. At the last one, the note goes,
    // and the window is reopened when an answer bumped it and the latest act was queued recently enough.
    void ReopenAfter(PendingAct pending, HostedActDone done)
    {
        var id = pending.Act.SessionId;
        if (!TakesAttach(pending.Act.Kind) || !windowOn.TryGetValue(id, out var note)) return;
        var bumped = note.Bumped || done.Error is null && Bumps(pending.Act.Kind, done.Road);
        if (queue.Waits(id, HostedActKind.Stop) || queue.Waits(id, HostedActKind.Comment))
        {
            windowOn = windowOn.SetItem(id, (note.Queued, bumped));
            return;
        }
        windowOn = windowOn.Remove(id);
        if (!bumped) return;
        if (ui.Now - note.Queued > ReopenFor)
        {
            trace($"hosted acts: window on {id} not reopened, its last stop or comment was answered too late");
            return;
        }
        trace($"hosted acts: the attach of {id} was taken on its server ({pending.Act.Kind} {done.Road}), its window reopens");
        ReopenWindow?.Invoke(pending.Act.TaskId, id);
    }

    // The landing road for a Comment act's answer: the inbox is a hand-over, every road that resumed the session is a
    // resume; anything else (refused, or a road this build does not know) is not watched.
    static Maybe<LandingRoad> LandingRoadOf(string road) => road switch
    {
        HostedActRoad.Inbox => LandingRoad.Handover,
        HostedActRoad.Resumed or HostedActRoad.StoppedAndResumed or HostedActRoad.Restarted
            or HostedActRoad.StoppedForComment or HostedActRoad.RestartedForComment
            // Typed in after an Esc (Deskbar task e139c2a4): the words start a turn as a resume's would.
            or HostedActRoad.EscapedForComment => LandingRoad.Resume,
        _ => Maybe<LandingRoad>.None,
    };

    /// <summary>
    /// What the hosted session's screen waits on, read by its server (HostedActKind.Screen, Deskbar task 02a17107). Unknown
    /// when the server is not connected, does not list LinkFeatures.ReadScreen (an older one), or does not answer in time.
    /// Completes on the UI thread.
    /// </summary>
    public async Task<ScreenWait> ReadScreen(Guid taskId, TaskSession session)
    {
        if (!session.Host.HasValue || link.Servers.FirstOrDefault(s => s.Id == session.Host.Value) is not { } server
            || !server.Offers(LinkFeatures.ReadScreen))
            return ScreenWait.Unknown;
        var answer = await Ask(taskId, session, HostedActKind.Screen, "", ScreenWithin);
        if (answer.IsFailure) trace($"hosted acts: the screen of {session.Id} was not read: {answer.Error}");
        return answer.IsSuccess && answer.Value.Error is null ? ResumeLanding.FromRoad(answer.Value.Road) : ScreenWait.Unknown;
    }

    // `claude logs` on the server takes a few seconds at most; the link adds little.
    static readonly TimeSpan ScreenWithin = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The hosted session's screen as its server reads it, its last lines without escape codes (the Screen act's
    /// HostedActDone.Screen, Deskbar task a1580e20), so the client can ask the dialog on it on the task. A failure when the
    /// server is not connected, does not list LinkFeatures.ScreenPress (an older one: ReadScreen still says the one line),
    /// sends no screen, or does not answer in time. Call and complete on the UI thread.
    /// </summary>
    public async Task<Result<string>> ScreenText(Guid taskId, TaskSession session)
    {
        if (!PressesScreen(session)) return Result.Failure<string>("the server does not send the screen");
        var answer = await Ask(taskId, session, HostedActKind.Screen, "", ScreenWithin);
        if (answer.IsFailure) trace($"hosted acts: the screen of {session.Id} was not read: {answer.Error}");
        return answer.Bind(done => done.Screen is { } screen ? Result.Success(screen) : Result.Failure<string>("the server sent no screen"));
    }

    /// <summary>Whether the session's server answers the screen's text and presses answers (LinkFeatures.ScreenPress; connected now).</summary>
    public bool PressesScreen(TaskSession session) =>
        session.Host.HasValue && link.Servers.FirstOrDefault(s => s.Id == session.Host.Value) is { } server && server.Offers(LinkFeatures.ScreenPress);

    /// <summary>
    /// Where a hosted session's screen question is answered (Deskbar task a1580e20, ScreenQuestions): the server's machine
    /// name for the question's words, and a press that sends the ScreenPress act and answers the screen after it, or why the
    /// server did not press (ScreenQuestion.Gone as the server words it, when the dialog had changed). The press waits for
    /// the whole of the server's press (ScreenPresser.Longest). Its Press must be called on the UI thread, as Ask is.
    /// </summary>
    public ScreenSeat ScreenSeat(Guid taskId, TaskSession session) =>
        new(session.Id[..Math.Min(8, session.Id.Length)], Maybe.From(session.Host.HasValue ? MachineOf(session.Host.Value) : "the other PC"),
            async pick => (await Ask(taskId, session, HostedActKind.ScreenPress, pick.ActText(), ScreenPresser.Longest + ScreenWithin))
                .Map(done => done.Screen ?? ""),
            // The server's hidden attach pushes off the SSH window Open Claude opened here, as a Stop's does (Deskbar task
            // e326bbe7): ReopenHosted opens it again once the old one has gone.
            id => ReopenWindow?.Invoke(id, session.Id));

    /// <summary>
    /// Phone on a hosted session's line (Deskbar task c1c2d155): Remote Control turned on in it by its server
    /// (HostedSessionActs.RemoteControlOn), and the session's claude.ai link, or why not. A server that does not list
    /// LinkFeatures.RemoteControl (an older one) is refused here without asking. Call and complete on the UI thread.
    /// </summary>
    public async Task<Result<string>> RemoteControlOn(Guid taskId, TaskSession session)
    {
        if (!session.Host.HasValue || link.Servers.FirstOrDefault(s => s.Id == session.Host.Value) is not { } server)
            return Result.Failure<string>("the other PC is not connected");
        if (!server.Offers(LinkFeatures.RemoteControl))
            return Result.Failure<string>($"Deskbar on {MachineOf(session.Host.Value)} is older and cannot do it yet: it can once it has updated");
        var answer = await Ask(taskId, session, HostedActKind.RemoteControl, "", SessionRemoteControl.Longest);
        return answer.Bind(done => done.Link is { Length: > 0 } page ? Result.Success(page) : Result.Failure<string>("the other PC sent no link"));
    }

    /// <summary>
    /// Why a hosted session's model cannot be changed from here now (Deskbar task 86347515), for the pill's tooltip: its server
    /// is not connected, or does not list LinkFeatures.SwitchModel. None: it can be asked.
    /// </summary>
    public Maybe<string> ModelBlocked(TaskSession session) =>
        !session.Host.HasValue || link.Servers.FirstOrDefault(s => s.Id == session.Host.Value) is not { } server ? "the other PC is not connected"
        : server.Offers(LinkFeatures.SwitchModel) ? Maybe<string>.None
        : $"Deskbar on {MachineOf(session.Host.Value)} is older and cannot do it yet: it can once it has updated";

    /// <summary>
    /// The model menu for a hosted session (Deskbar task 86347515): its server puts it on the model
    /// (HostedSessionActs.SwitchModel), or why not. Call and complete on the UI thread.
    /// </summary>
    public async Task<Result> SwitchModel(Guid taskId, TaskSession session, ModelChoice model) =>
        ModelBlocked(session).TryGetValue(out var why)
            ? Result.Failure(why)
            : await Ask(taskId, session, HostedActKind.SwitchModel, model.Alias, ModelSwitch.Longest);

    /// <summary>The Stop button for a hosted session: its turn stopped on the server, the session kept idle.</summary>
    public Result Stop(Guid taskId, TaskSession session) => Once(taskId, session, HostedActKind.Stop);

    /// <summary>End for a hosted session: stopped and killed on the server, marked ended by the user here once it is.</summary>
    public Result End(Guid taskId, TaskSession session) => Once(taskId, session, HostedActKind.End);

    /// <summary>
    /// The person's answer to the MCP servers' question the hosted session waits on at its start (Deskbar task e0324eb0,
    /// McpQuestion): queued like a stop, once per session while one waits; the server saves it in its folder and respawns
    /// the session (HostedSessionActs.AnswerStart).
    /// </summary>
    public Result AnswerStart(Guid taskId, TaskSession session, McpAnswer answer)
    {
        if (!Takes(session) || !AnswersStart(session.Host.Value)) return Result.Failure(CommentWake.HostedNote);
        // A per-server pick only to a server that knows it (Deskbar task 8495fd3e): an older one would refuse its text.
        if (answer.Picks.HasValue && !AnswersPick(session.Host.Value))
            return Result.Failure($"{MachineOf(session.Host.Value)} runs an older Deskbar that cannot pick servers one by one. Use the question's buttons, or update Deskbar there.");
        if (queue.Waits(session.Id, HostedActKind.AnswerStart)) return Result.Success();
        Queue(taskId, session, HostedActKind.AnswerStart, answer.ActText(HostedActKind.AnswerUse, HostedActKind.AnswerWithout), []);
        return Result.Success();
    }

    /// <summary>Whether the server carries out the MCP servers' answer (LinkFeatures.AnswerStart; connected now).</summary>
    public bool AnswersStart(Guid server) =>
        link.Servers.FirstOrDefault(s => s.Id == server) is { } found && found.Offers(LinkFeatures.AnswerStart);

    /// <summary>
    /// Whether the server also takes a per-server pick and names the waiting servers on its rows (LinkFeatures.
    /// AnswerStartPick, Deskbar task 8495fd3e; connected now).
    /// </summary>
    public bool AnswersPick(Guid server) =>
        link.Servers.FirstOrDefault(s => s.Id == server) is { } found && found.Offers(LinkFeatures.AnswerStartPick);

    /// <summary>
    /// The server answered the MCP servers' act: the task, and whether it worked (McpQuestions.Carried, which lets the
    /// question be asked again after a failure). Set by the App.
    /// </summary>
    public Action<Guid, bool>? StartAnswered { get; set; }

    // A stop or an end is queued once per session while one waits (a second click adds nothing).
    Result Once(Guid taskId, TaskSession session, string kind)
    {
        if (Refusal(session).TryGetValue(out var why)) return Result.Failure(why);
        if (queue.Waits(session.Id, kind)) return Result.Success();
        Queue(taskId, session, kind, "", []);
        return Result.Success();
    }

    void Queue(Guid taskId, TaskSession session, string kind, string text, IReadOnlyCollection<Guid> comments,
        WakeReason reason = WakeReason.UserComment, Maybe<TimeSpan> turnAge = default, bool stopsTurn = false)
    {
        // The tick goes only to a server connected now (Deskbar task 65bc7021), and Send drops it from a resend after
        // StopTickFor. Sent later, the comment could stop a turn he never saw, so it goes unticked, as a comment replayed
        // after a restart here never carries it (CommentWaker.CommentDelivery).
        var act = new HostedAct(Guid.NewGuid(), taskId, session.Id, kind, text)
            { TurnAgeMs = turnAge.HasValue ? (long)turnAge.Value.TotalMilliseconds : null, StopsTurn = stopsTurn && Connected(session.Host.Value) };
        queue = queue.With(new PendingAct(act, session.Host.Value, comments.ToValueList(), ui.Now, ui.Now) { Reason = reason.ToString() });
        NoteWindow(act);
        Save();
        trace($"hosted acts: {kind} {act.Id:N} queued for {session.Id} of task {taskId} on {MachineOf(session.Host.Value)}");
        // Said on the task while the server is away, so a comment is not taken for lost. With the hand-over wired (Deskbar
        // task b7135fd2) the line says what happens if it stays away; one away long enough already continues here in the
        // Pump below, whose own line says so, so this one is left out then.
        // A session whose hand-over was refused (handOverRefused) waits for its server, and the line says only that.
        var handsOver = ContinueHere is not null && !handOverRefused.ContainsKey(session.Id) && !UserEndWaits(session.Id);
        if (!Connected(session.Host.Value) && kind == HostedActKind.Comment && comments.Count > 0
            && !(handsOver && queue.AwayTooLong(ui.Now, Connected, LastSeenOf).Any(p => p.Act.Id == act.Id)))
            tasks.Note(taskId, !handsOver
                ? $"{MachineOf(session.Host.Value)} is not connected; the comment goes as soon as it is."
                : $"{MachineOf(session.Host.Value)} is not connected; the comment goes as soon as it is, or Claude continues on this PC if it is still away in a few minutes.");
        Pump();
    }

    // Sends what is due to the servers that can take it, and says on their tasks what waited too long.
    void Pump()
    {
        var (kept, expired) = queue.Expire(ui.Now);
        if (expired.Count > 0)
        {
            queue = kept;
            Save();
            // A session whose last waiting act expired has no answer to reopen its window at (see windowOn).
            windowOn = windowOn.RemoveRange(expired.Select(p => p.Act.SessionId).Distinct()
                .Where(id => !queue.Waits(id, HostedActKind.Stop) && !queue.Waits(id, HostedActKind.Comment)));
            expired.ToList().ForEach(p => tasks.Note(p.Act.TaskId, p.Act.Kind == HostedActKind.End
                ? $"Session {Short(p.Act.SessionId)} on {MachineOf(p.Server)} was not ended there: it was not reachable for two days."
                : $"Not sent to Claude on {MachineOf(p.Server)}: it was not reachable for two days. Comment again to try once more."));
        }
        HandOver();
        var due = queue.Due(ui.Now, Connected);
        if (due.Count == 0) return;
        queue = queue.Sent(due.Select(p => p.Act.Id).ToList(), ui.Now);
        Save();
        due.ToList().ForEach(p => _ = Send(p));
    }

    // How long after it was queued a ticked comment still stops the turn when it is (re)sent (review of the branch,
    // finding 3): the link can drop right after the first send, and the resend after it comes back may be hours later.
    static readonly TimeSpan StopTickFor = TimeSpan.FromMinutes(2);

    async Task Send(PendingAct pending)
    {
        var ticked = pending.Act.StopsTurn && ui.Now - pending.Queued > StopTickFor ? pending.Act with { StopsTurn = false } : pending.Act;
        // The comment names its wake for the server's ledger (HostedAct.Wake, after report Deskbar-reports #166), read off
        // the pending act's Reason at each send rather than stored on the act: an act queued in acts.json by an older build
        // carries its Reason but no Wake, and still gets one here. A Stop, an End and the rest name none.
        var act = ticked with { Wake = WakeOf(pending) };
        var sent = await link.ToServer(pending.Server, act).ConfigureAwait(false);
        // Not sent: it is still queued, and goes again after Resend.
        if (sent.IsFailure) trace($"hosted acts: {pending.Act.Id:N} not sent: {sent.Error}");
    }

    // The ledger name of the wake a queued comment starts (HostedAct.Wake), from its Reason; none for any other kind (Once
    // queues a Stop or an End with the default reason, which is not a wake) or a Reason this build cannot read.
    static string? WakeOf(PendingAct pending) =>
        pending.Act.Kind == HostedActKind.Comment && Enum.TryParse<WakeReason>(pending.Reason, out var reason)
            ? WakeLedger.Name(reason)
            : null;

    // ---- a comment for a PC that stays away continues on this one (Deskbar task b7135fd2) ----

    /// <summary>
    /// Continues a hosted session on this PC with the comments that waited for its server (SessionMover.ContinueHere): the
    /// task, the session, its server and the messages as composed for it. A failure: refused before anything changed, and
    /// the comments wait for the server. Set by the App; none (the tests, an older wiring): comments wait as before.
    /// </summary>
    public Func<Guid, string, Guid, string, Result<Task<Result<string>>>>? ContinueHere { get; set; }

    // The sessions whose hand-over was refused, by session id, with when: tried again only after RetryHandOver, quietly,
    // so neither a pump every Tick nor the retries write the same refusal into the thread again (review finding 3). Kept
    // until a hand-over goes. UI thread only.
    ImmutableDictionary<string, DateTimeOffset> handOverRefused = ImmutableDictionary<string, DateTimeOffset>.Empty;
    static readonly TimeSpan RetryHandOver = TimeSpan.FromMinutes(30);

    // The End queued for a copy left on an away server (PendingAct.Reason): its answer only says the copy went.
    const string CopyLeftBehind = "CopyLeftBehind";

    // When this sender started: a server not heard since counts as away from then, not from a comment queued before a
    // restart of this PC (review finding 5), so a server gets AwayBeforeHere to connect after this PC starts.
    readonly DateTimeOffset started = DateTimeOffset.UtcNow;

    // His own End waiting for the server (review finding 7): he asked for the session to end, so it does not continue here.
    bool UserEndWaits(string sessionId) =>
        queue.Pending.Any(p => p.Act.SessionId == sessionId && p.Act.Kind == HostedActKind.End && p.Reason != CopyLeftBehind);

    // The comments whose server has been away AwayBeforeHere go to this PC instead, one hand-over per session carrying all
    // of its waiting comments. They leave the queue before the move begins, so a server that connects meanwhile cannot get
    // them too. The comments are marked Read once the session resumed here with them (they were its prompt); a move that
    // fails after it began says so on the task and leaves them unmarked, to comment again.
    void HandOver()
    {
        if (ContinueHere is null) return;
        queue.AwayTooLong(ui.Now, Connected, LastSeenOf)
            .GroupBy(p => (p.Act.TaskId, p.Act.SessionId, p.Server))
            .Where(g => !(handOverRefused.TryGetValue(g.Key.SessionId, out var at) && ui.Now - at < RetryHandOver))
            .Where(g => !UserEndWaits(g.Key.SessionId))
            .ToList()
            .ForEach(group =>
            {
                var acts = group.OrderBy(p => p.Queued).ToList();
                var machine = MachineOf(group.Key.Server);
                var began = ContinueHere(group.Key.TaskId, group.Key.SessionId, group.Key.Server, string.Join("\n\n", acts.Select(p => p.Act.Text)));
                if (began.IsFailure)
                {
                    var told = handOverRefused.ContainsKey(group.Key.SessionId);
                    handOverRefused = handOverRefused.SetItem(group.Key.SessionId, ui.Now);
                    trace($"hosted acts: {group.Key.SessionId} not continued here: {began.Error}");
                    if (!told)
                        tasks.Note(group.Key.TaskId, $"{machine} is still away, and Claude could not continue on this PC ({began.Error}). The comment goes once {machine} is back.");
                    return;
                }
                handOverRefused = handOverRefused.Remove(group.Key.SessionId);
                // Every other act for the session goes too (review finding 2): Deskbar's own messages and a stop were for the
                // copy there, which is ended once it is back, and a message would only resume it first.
                queue = queue.Without(queue.Pending.Where(p => p.Act.SessionId == group.Key.SessionId).Select(p => p.Act.Id).ToList());
                Save();
                // Its acts are gone, so no answer comes to reopen a window at (see windowOn); the session runs here now.
                windowOn = windowOn.Remove(group.Key.SessionId);
                trace($"hosted acts: {acts.Count} comment(s) for {group.Key.SessionId} handed to this PC, {machine} is away");
                began.Value.ToObservable().ObserveOn(ui).Subscribe(went => went.Match(
                    line =>
                    {
                        tasks.MarkComments(acts.SelectMany(p => p.Comments).ToList(), CommentMark.Read);
                        tasks.Note(group.Key.TaskId, line);
                        // The session's copy there, if that PC only slept: ended once it connects, as Stop's and End's acts wait.
                        EndCopy(group.Key.TaskId, group.Key.SessionId, group.Key.Server);
                    },
                    error =>
                    {
                        tasks.Note(group.Key.TaskId, $"{machine} is away, and Claude did not continue on this PC: {error}. Comment again to try once more.");
                        // A move that failed after the entry left the server (its resume, say) still leaves a copy there
                        // nothing else would end (review finding 6).
                        if (tasks.Board.Tasks.FirstOrDefault(t => t.Id == group.Key.TaskId)?.Sessions.LastOrDefault(s => s.Id == group.Key.SessionId) is { Hosted: false })
                            EndCopy(group.Key.TaskId, group.Key.SessionId, group.Key.Server);
                    }));
            });
    }

    // The copy of a session left on an away server: an End that waits for it, answered as a copy's (CopyLeftBehind).
    void EndCopy(Guid taskId, string sessionId, Guid server)
    {
        var act = new HostedAct(Guid.NewGuid(), taskId, sessionId, HostedActKind.End, "");
        queue = queue.With(new PendingAct(act, server, [], ui.Now, ui.Now) { Reason = CopyLeftBehind });
        Save();
        trace($"hosted acts: end {act.Id:N} queued for the copy of {sessionId} on {MachineOf(server)}");
    }

    // When the server was last heard while connected (kept across a dropped link), or when this sender started when it has
    // not been heard since (review finding 5).
    DateTimeOffset? LastSeenOf(Guid server) => link.Servers.FirstOrDefault(s => s.Id == server)?.LastSeen ?? started;

    // Connected and able to take acts.
    bool Connected(Guid server) =>
        link.Servers.FirstOrDefault(s => s.Id == server) is { } found && found.Offers(LinkFeatures.HostedActs);

    // ---- keep-warm rounds (part B): asked and answered, never queued ----

    // A round that waits for a sleeping server is no round: the cache it would keep is gone by then. So a keep-warm act goes
    // only to a connected server, is not saved, and its answer completes the caller's task directly. UI thread only.
    ImmutableDictionary<Guid, TaskCompletionSource<Result<HostedActDone>>> asked =
        ImmutableDictionary<Guid, TaskCompletionSource<Result<HostedActDone>>>.Empty;

    /// <summary>Whether a keep-warm round can go to this hosted session's server now: connected, and offering acts.</summary>
    public bool CanAsk(TaskSession session) => session.Host.HasValue && Connected(session.Host.Value);

    /// <summary>
    /// A keep-warm act (HostedActKind.KeepWarm or KeepWarmEnd) for a hosted session, answered by its server within
    /// <paramref name="within"/>, or a failure. Completes on the UI thread.
    /// </summary>
    public Task<Result<HostedActDone>> Ask(Guid taskId, TaskSession session, string kind, string text, TimeSpan within,
        Func<HostedAct, HostedAct>? shape = null)
    {
        if (!CanAsk(session)) return Task.FromResult(Result.Failure<HostedActDone>("the other PC is not connected"));
        var act = (shape ?? (a => a))(new HostedAct(Guid.NewGuid(), taskId, session.Id, kind, text));
        var answer = new TaskCompletionSource<Result<HostedActDone>>(TaskCreationOptions.RunContinuationsAsynchronously);
        asked = asked.SetItem(act.Id, answer);
        _ = link.ToServer(session.Host.Value, act).ContinueWith(sent =>
        {
            // A send that threw counts as one that failed, so the caller does not wait out the whole limit for nothing.
            if (sent.IsFaulted) answer.TrySetResult(Result.Failure<HostedActDone>($"not sent: {sent.Exception?.GetBaseException().Message}"));
            else if (sent.Result.IsFailure) answer.TrySetResult(Result.Failure<HostedActDone>($"not sent: {sent.Result.Error}"));
        }, TaskScheduler.Default);
        // Unanswered in time: failed, and forgotten. A late answer then finds nothing waiting and is dropped.
        Observable.Timer(within, ui).Subscribe(_ =>
        {
            asked = asked.Remove(act.Id);
            answer.TrySetResult(Result.Failure<HostedActDone>($"no answer from the other PC within {within.TotalSeconds:0} seconds"));
        });
        return answer.Task;
    }

    void Answered(Guid server, HostedActDone done)
    {
        if (asked.TryGetValue(done.Id, out var waiting))
        {
            asked = asked.Remove(done.Id);
            waiting.TrySetResult(done.Error is { } refused ? Result.Failure<HostedActDone>(refused) : Result.Success(done));
            return;
        }
        var (rest, act) = queue.Answered(done.Id);
        if (act.HasNoValue)
        {
            trace($"hosted acts: an answer to {done.Id:N} that nothing waits for, dropped");
            return;
        }
        queue = rest;
        Save();
        var pending = act.Value;
        var machine = MachineOf(server);
        var taskId = pending.Act.TaskId;
        trace($"hosted acts: {pending.Act.Kind} {done.Id:N} answered by {machine}: {done.Road} {done.Error}");
        if (pending.Act.Kind == HostedActKind.AnswerStart) StartAnswered?.Invoke(taskId, done.Error is null);
        ReopenAfter(pending, done);
        if (done.Error is { } error)
        {
            // Deskbar's own message refused (a pause for a turn that is over, say) is traced, not written on the task: only the
            // user's comment, Stop and End say so there.
            if (pending.Act.Kind == HostedActKind.Comment && pending.Comments.Count == 0) return;
            tasks.Note(taskId, pending.Act.Kind switch
            {
                HostedActKind.Stop => $"Claude's turn on {machine} was not stopped: {error}",
                HostedActKind.End => $"Session {Short(pending.Act.SessionId)} on {machine} was not ended: {error}",
                HostedActKind.AnswerStart => $"Your answer about the project's MCP servers was not carried out on {machine}: {error}",
                _ => $"Not sent to Claude on {machine}: {error}",
            });
            return;
        }
        switch (pending.Act.Kind)
        {
            case HostedActKind.Comment:
                // A MESSAGE FOR THE NEXT TURN IS WATCHED UNTIL THAT TURN STARTS (Deskbar task 02a17107): on 2026-12-14 four
                // red-main nudges went into the inboxes of four sessions on IT-PC094 whose screens sat on Claude Code's
                // account picker, and nothing said so for 26 minutes. A hand-over to the inbox or a resume with the message
                // is handed to ClaudeSessions' landing check (the session's hooks reach this PC), which asks the server for
                // the screen when no turn follows. Since the act was QUEUED: the turn can begin on the server before its
                // answer gets here. A message into a running turn (TurnAgeMs) starts nothing of its own and is not watched.
                // Before the comments are marked (Deskbar task ec5f971a): marking them redraws the task's page, and that draw
                // reads the watch (ClaudeSessions.AwaitsTurn) for the chat's working line.
                if (pending.Act.TurnAgeMs is null && LandingRoadOf(done.Road).TryGetValue(out var road))
                    Landing?.Invoke(taskId, pending.Act.SessionId, pending.Queued, road);
                // Into the inbox: sent, its waiter hands it over. By a resume: read, it was the resume's prompt.
                tasks.MarkComments(pending.Comments, done.Road == HostedActRoad.Inbox ? CommentMark.Sent : CommentMark.Read);
                StoppedForComment(taskId, pending, done, machine);
                if (Enum.TryParse<WakeReason>(pending.Reason, out var reason))
                    recordWake(new WakeEntry(ui.Now, pending.Act.SessionId, Maybe.From(taskId), reason, IntoTurn: pending.Act.TurnAgeMs.HasValue));
                break;
            // The server saved the answer for these servers and respawned the session (HostedSessionActs.AnswerStart).
            case HostedActKind.AnswerStart:
                tasks.Note(taskId, $"{machine} saved your answer for {done.Road} and started the session again.");
                break;
            case HostedActKind.Stop:
                // The turn it ended, as this PC's own Stop button saves it (TaskService.TurnStopped, task 1d876eae): the task's
                // page then ends that turn, which the transcript never does. An older server sends none.
                if (done.StoppedTurn is { Length: > 0 } turn) tasks.TurnStopped(pending.Act.SessionId, turn);
                tasks.Note(taskId, $"Claude's turn on {machine} was stopped. The session waits there for the next comment.");
                break;
            // The copy of a session that continued on this PC while its server was away (Deskbar task b7135fd2, HandOver):
            // its entry names this PC now, so the answer only says the copy there went, and the session here runs on.
            // Told by the act itself, not by HostOf (review finding 1): a late call of the copy, or another task's entry of
            // the same session, can make HostOf name the server again.
            case HostedActKind.End when pending.Reason == CopyLeftBehind:
                tasks.Note(taskId, $"The copy of session {Short(pending.Act.SessionId)} left on {machine} was ended there, now that {machine} is back. " +
                                   $"Any work it had not pushed is still in its folder there.");
                break;
            case HostedActKind.End:
                // A recurring task's run this End ended sleeps until its next run (TaskBoard.RunEndedByUser, Deskbar task
                // cc981378); the note says when, as ClaudeSessions.End's does.
                var wasRunning = tasks.Board.Tasks.FirstOrDefault(t => t.Id == taskId) is { Status: TaskStatus.InProgress };
                tasks.EndedByUser(taskId, pending.Act.SessionId)
                    .Tap(() => tasks.Note(taskId, wasRunning && tasks.Board.Tasks.FirstOrDefault(t => t.Id == taskId) is { IsBetweenRuns: true, NextRun.HasValue: true } repeating
                        ? $"Session {Short(pending.Act.SessionId)} on {machine} ended by you at {ui.Now.ToLocalTime():HH:mm}, which ends this run. The next run starts at {repeating.NextRun.Value.ToLocalTime():HH:mm}."
                        : $"Session {Short(pending.Act.SessionId)} on {machine} ended by you at {ui.Now.ToLocalTime():HH:mm}. Nothing wakes it again on its own."))
                    .TapError(e => trace($"hosted acts: {pending.Act.SessionId} ended on {machine} but not marked: {e}"));
                break;
        }
    }

    // STOP AND SEND ON THE OTHER PC (Deskbar task 65bc7021): the thread says what the tick did, with the lines a session of
    // this PC gets (CommentWaker's StoppedLine and the rest, named for the machine here). A resume that carried the unread
    // messages emptied the server's inbox, so the task's comments still marked Sent were read with it: marked Read, or they
    // would say "sent, not read yet" for good, since nothing else on this PC can see that inbox (CommentWaker.Unread).
    // A ticked comment that went into the inbox all the same was not stopped for: the server is older than the tick, or it
    // had resumed the session moments before. Said, so he knows the comment waits for the turn's next step.
    void StoppedForComment(Guid taskId, PendingAct pending, HostedActDone done, string machine)
    {
        if (!pending.Act.StopsTurn || pending.Comments.Count == 0) return;
        // Only comments marked Sent before this one was queued (review of the branch, finding 6): one sent into the inbox
        // after the server took it may be answered first, and is still unread there.
        if (done.WithUnread)
            tasks.MarkComments(tasks.Board.Tasks.Where(t => t.Id == taskId).SelectMany(t => t.Comments)
                .Where(c => c.Delivery is { HasValue: true } d && d.Value.Mark == CommentMark.Sent && d.Value.At <= pending.Queued)
                .Select(c => c.Id).ToList(), CommentMark.Read);
        var line = (done.Road, done.WithUnread) switch
        {
            (HostedActRoad.StoppedForComment, false) => $"Stopped Claude's turn on {machine} for your comment. The session reads it now.",
            (HostedActRoad.StoppedForComment, true) => $"Stopped Claude's turn on {machine} for your comment. The session reads it now, with the earlier messages it had not read yet.",
            (HostedActRoad.RestartedForComment, false) => $"Restarted the idle session on {machine} for your comment. It reads it now.",
            (HostedActRoad.RestartedForComment, true) => $"Restarted the idle session on {machine} for your comment. It reads it now, with the earlier messages it had not read yet.",
            // Deskbar task e139c2a4: Esc pressed and the comment typed, the session neither stopped nor restarted.
            (HostedActRoad.EscapedForComment, false) => $"Pressed Esc in Claude's session on {machine} and typed your comment. It reads it now.",
            (HostedActRoad.EscapedForComment, true) => $"Pressed Esc in Claude's session on {machine} and typed your comment. It reads it now, with the earlier messages it had not read yet.",
            // Neutral on purpose (finding 7): the server may be older than the tick, have resumed the session moments ago,
            // have had its stop refused, or the session runs in a window there that Deskbar cannot stop.
            (HostedActRoad.Inbox, _) => $"Claude on {machine} was not stopped for your comment, so it reads it the usual way, at its next step or when it next stops.",
            _ => null,
        };
        if (line is not null) tasks.Note(taskId, line);
    }

    static string Short(string sessionId) => sessionId[..Math.Min(8, sessionId.Length)];

    string MachineOf(Guid server) =>
        link.Servers.Find(server).Match(s => s.Status.PeerMachine ?? "the other PC", () => "the other PC");

    // ---- the file ----

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    static HostedActQueue Load(string path, Action<string> trace)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<HostedActQueue>(File.ReadAllText(path), Json) ?? HostedActQueue.Empty : HostedActQueue.Empty;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            trace($"hosted acts: {path} could not be read, starting empty: {e.Message}");
            return HostedActQueue.Empty;
        }
    }

    void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(queue, Json));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            trace($"hosted acts: {path} could not be written: {e.Message}");
        }
    }

    public void Dispose() => subscriptions.Dispose();
}
