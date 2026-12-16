using System.Collections.Immutable;
using System.Reactive.Linq;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// A MESSAGE THAT NEVER BECOMES A TURN (Deskbar task 9a55bc0f for resumes, task 02a17107 for hand-overs to a live waiter;
// the nights that asked for them and the rules are in Core's ResumeLanding).
//
// This half does the bookkeeping:
//   * ExpectLanding, from ResumeRecorded: a successful resume that carried a prompt (a click's cut-off continue, a
//     message, the keeper's limit or cut-off continue: ResumeRecorded's `prompted`) is remembered with its task and the
//     moment it was ISSUED. A bare resume starts no turn by design and is not watched; nor is keep-warm's round, which
//     never comes through here and is kept out of the list anyway (KeepWarmView).
//   * ExpectTurn, from CommentWaker (Deskbar's own message into the inbox of an idle session with a live waiter) and
//     from HostedActSender (a message the server says it put into a hosted session's inbox, or resumed it with):
//     remembered the same way,
//     with the moment the message was handed over, or for a hosted one queued (a turn after that counts), and the moment
//     the watch began (the act's answer can come long after it was queued; Wait runs from the answer).
//   * CheckLanding, from every good list (Heard), judged as of when the list was READ (askedAt; a list can reach the UI
//     thread minutes late, see AgentsRead): a remembered message is forgotten as landed once any of its task's sessions
//     has started or ended a turn since (tasks.TurnsStarted, TurnsEnded; any session, because a resume often comes up as
//     a copy under a new id; a hosted session's hooks reach this PC too, RemoteHosting carries them). Past
//     ResumeLanding.Wait, it is forgotten either way:
//       - a session of this PC: when the rows of the task's sessions show none working and one running but idle or on a
//         dialog (ResumeLanding.Stuck), that row's screen is read off the UI thread with `claude logs <short id>` and the
//         task gets ResumeLanding.Note;
//       - a hosted session (TaskSession.Hosted): when its server's latest rows show it running, not busy and not waiting at
//         its start (HostedLanding.Stuck), the server is asked to read the screen (HostedLanding.Screen, the Screen act)
//         and the task gets the note naming that server;
//       - otherwise (ended, or working with its hook lost) without a word.
// In memory only: a Deskbar restart forgets what it was waiting for, as it forgets the keeper's grace.
public sealed partial class ClaudeSessions
{
    // One message expected to start a turn: its task, since when a turn counts as its own (`Since`), when the watch began
    // (`Watched`, which ResumeLanding.Wait runs from), and how it went. UI thread only.
    sealed record Landing(Guid TaskId, DateTimeOffset Since, DateTimeOffset Watched, LandingRoad Road);

    // The messages not seen to start a turn yet, by the id of the session they went to.
    ImmutableDictionary<string, Landing> landing = ImmutableDictionary<string, Landing>.Empty;

    /// <summary>
    /// What a hosted session's landing check needs from the paired servers (Deskbar task 02a17107), set by the App: whether
    /// the server's latest rows show the session stuck (running, not busy, not waiting at its start), the server's machine
    /// name, and the screen as the server reads it (Unknown when it cannot be read, or the server is too old to). None, a
    /// hosted session's message is never judged, as before.
    /// </summary>
    public HostedLanding? HostedLandingCheck { get; set; }

    /// <summary>
    /// Puts a dialog read off a session's screen on its task as a question with its answers as buttons (Deskbar task
    /// bf518019, ScreenQuestions.Ask): task, session id, short id, folder, the dialog. False when it was not asked, and the
    /// caller then says what it said before. None, no dialog is ever asked.
    /// </summary>
    public Func<Guid, string, string, string, ScreenDialog, bool>? ScreenAsk { get; set; }

    /// <summary>
    /// Puts a dialog read off the screen of a session a paired server hosts on its task (Deskbar task a1580e20,
    /// ScreenQuestions.AskOn with the server's seat): task, the task's record of the session, the dialog. False when it was
    /// not asked. None, a hosted session's dialog is never asked, and its landing check says the one line as before.
    /// </summary>
    public Func<Guid, TaskSession, ScreenDialog, bool>? HostedScreenAsk { get; set; }

    /// <summary>Whether the task's screen question for that session is up now (ScreenQuestions.Asking). None, never.</summary>
    public Func<Guid, string, bool>? ScreenAsking { get; set; }

    /// <summary>
    /// Whether a session's waiting is explained by a card Deskbar already shows (a permission, dialog or plan question its
    /// hook handed over, PermissionDesk.Asks), so the waiting watch leaves it alone. None, nothing is.
    /// </summary>
    public Func<string, bool>? PromptCarded { get; set; }

    // Remembers a resume that carried a prompt, so CheckLanding can tell whether its turn started.
    void ExpectLanding(Guid taskId, string sessionId, DateTimeOffset issuedAt) =>
        landing = landing.SetItem(sessionId, new Landing(taskId, issuedAt, issuedAt, LandingRoad.Resume));

    /// <summary>
    /// A message went to a session to start its next turn by a road this PC's resume does not record (Deskbar task
    /// 02a17107): into the inbox of a session whose live waiter hands it over (CommentWaker), or into a hosted session's
    /// inbox or resume (HostedActSender, by the server's answer). CheckLanding says on the task when no turn starts within
    /// ResumeLanding.Wait. <paramref name="since"/>: when the message was handed over (for a hosted session, when its act
    /// was queued), so a turn begun before this call still counts. The wait runs from now. A message already watched for
    /// the session keeps its watch: the first one's line is the one that says what happened. UI thread only.
    /// </summary>
    public void ExpectTurn(Guid taskId, string sessionId, DateTimeOffset since, LandingRoad road)
    {
        if (landing.ContainsKey(sessionId)) return;
        landing = landing.SetItem(sessionId, new Landing(taskId, since, scheduler.Now, road));
    }

    /// <summary>
    /// Whether a message went to this session within <see cref="AwaitsTurnFor"/> and no turn of it has been seen yet (Deskbar
    /// task ec5f971a): the chat's working line of a hosted session says "Working" from the server's answer on, the moment
    /// the message is there, rather than from the server's next rows or the hooks' first word, seconds later. Bounded, so a
    /// message that starts nothing does not keep the line up until the landing check judges it. UI thread only.
    /// </summary>
    public bool AwaitsTurn(string sessionId) =>
        landing.TryGetValue(sessionId, out var watch) && scheduler.Now - watch.Watched < AwaitsTurnFor;

    /// <summary>How long a delivered message counts its session at work before any turn is seen (AwaitsTurn).</summary>
    public static readonly TimeSpan AwaitsTurnFor = TimeSpan.FromSeconds(30);

    // From Heard, on the UI thread, with the list just read and when it was read (see the header).
    void CheckLanding(IReadOnlyCollection<ClaudeAgent> listed, DateTimeOffset readAt)
    {
        if (landing.IsEmpty) return;
        var started = tasks.TurnsStarted;
        var ended = tasks.TurnsEnded;
        var judged = landing
            .Select(pair => (SessionId: pair.Key, Watch: pair.Value, Sessions: SessionsOf(pair.Value.TaskId, pair.Key)))
            .Select(item => (item.SessionId, item.Watch, item.Sessions,
                Landed: ResumeLanding.Landed(item.Watch.Since, item.Sessions.SelectMany(id =>
                    (started.TryGetValue(id, out var s) ? new[] { s } : []).Concat(ended.TryGetValue(id, out var e) ? new[] { e } : [])))))
            .Where(item => item.Landed || ResumeLanding.Due(item.Watch.Watched, readAt))
            .ToList();
        landing = landing.RemoveRange(judged.Select(item => item.SessionId));
        var notLanded = judged.Where(item => !item.Landed).ToList();
        // A hosted session is judged by its server's rows, and its screen is read there (see the header).
        notLanded.Select(item => (item.SessionId, item.Watch, Hosted: HostedSessionOf(item.Watch.TaskId, item.SessionId)))
            .Where(item => item.Hosted.HasValue)
            .ToList()
            .ForEach(item => JudgeHosted(item.SessionId, item.Watch, item.Hosted.Value));
        notLanded.Where(item => HostedSessionOf(item.Watch.TaskId, item.SessionId).HasNoValue)
            .Select(item => (item.SessionId, item.Watch, Row: ResumeLanding.Stuck(listed.Where(agent => item.Sessions.Contains(agent.SessionId)).ToList())))
            .Where(item => item.Row.HasValue)
            .ToList()
            .ForEach(item => ReportNotLanded(item.Watch, item.SessionId, item.Row.Value));
    }

    // The ids of the task's sessions on the board now, with the resumed one (a copy the resume started is joined to the
    // task by the poll after it, NoteCopy, so within ResumeLanding.Wait it is among them).
    IReadOnlySet<string> SessionsOf(Guid taskId, string resumedId) =>
        tasks.Board.Tasks.Where(task => task.Id == taskId).SelectMany(task => task.Sessions).Select(session => session.Id)
            .Append(resumedId).ToHashSet(StringComparer.Ordinal);

    // The task's record of the session when it runs on a paired server, none for a session of this PC.
    Maybe<TaskSession> HostedSessionOf(Guid taskId, string sessionId) =>
        tasks.Board.Tasks.Where(task => task.Id == taskId).SelectMany(task => task.Sessions)
            .TryFirst(session => session.Id == sessionId && session.Hosted);

    // Reads the stuck row's screen off the UI thread and says on the task what it waits on. A screen that cannot be read
    // still gets the general line: the point is that the user hears the message has not arrived.
    void ReportNotLanded(Landing watch, string sessionId, ClaudeAgent row)
    {
        var shortId = row.ShortId.GetValueOrDefault(row.SessionId[..Math.Min(8, row.SessionId.Length)]);
        OffThread(() => cli.Run(["logs", shortId], null, ReadTimeout))
            .TakeUntil(stopping)
            .Subscribe(
                screen =>
                {
                    var wait = screen.IsSuccess ? ResumeLanding.ScreenQuestion(screen.Value) : ScreenWait.Unknown;
                    trace?.Invoke($"claude sessions: {watch.Road} to {sessionId} (task {watch.TaskId}) started no turn in {ResumeLanding.Wait.TotalMinutes:0} min; {row.SessionId} listed {(row.Waiting ? "waiting" : "idle")}, screen: {wait}{(screen.IsFailure ? $" (not read: {screen.Error})" : "")}");
                    // A dialog on the screen goes on the task with its answers (task bf518019); the line is said only when
                    // there is none, or it could not be asked.
                    if (screen.IsSuccess && AskedOnTask(watch.TaskId, row, screen.Value)) return;
                    Say(watch.TaskId, ResumeLanding.Note(wait, watch.Road, Maybe<string>.None));
                },
                error =>
                {
                    trace?.Invoke($"claude sessions: {watch.Road} to {sessionId} (task {watch.TaskId}) started no turn; screen not read: {error.Message}");
                    Say(watch.TaskId, ResumeLanding.Note(ScreenWait.Unknown, watch.Road, Maybe<string>.None));
                });
    }

    // A hosted session's message that started no turn: said only when its server's rows show it stuck, with the screen the
    // server read (Unknown when it could not). A server that sends the screen's text (LinkFeatures.ScreenPress, task
    // a1580e20) lets a dialog on it be asked on the task with its answers instead (HostedScreenAsk); the line is said only
    // when there is none, or it could not be asked. Back on the UI thread (ObserveOn) before anything touches the task.
    void JudgeHosted(string sessionId, Landing watch, TaskSession session)
    {
        if (HostedLandingCheck is not { } check || !check.Stuck(session))
        {
            trace?.Invoke($"claude sessions: {watch.Road} to hosted {sessionId} (task {watch.TaskId}) started no turn here, but its server's rows do not show it stuck; nothing said");
            return;
        }
        var machine = check.Machine(session);
        Observable.FromAsync(() => HostedScreenOf(check, watch.TaskId, session))
            .ObserveOn(scheduler)
            .TakeUntil(stopping)
            .Subscribe(
                screen =>
                {
                    var wait = screen.Text.Map(ResumeLanding.ScreenQuestion).GetValueOrDefault(screen.Wait);
                    trace?.Invoke($"claude sessions: {watch.Road} to hosted {sessionId} (task {watch.TaskId}) started no turn in {ResumeLanding.Wait.TotalMinutes:0} min; on {machine}, screen: {wait}");
                    if (screen.Text.TryGetValue(out var text) && AskedOnTask(watch.TaskId, session, text)) return;
                    Say(watch.TaskId, ResumeLanding.Note(wait, watch.Road, machine));
                },
                error =>
                {
                    trace?.Invoke($"claude sessions: {watch.Road} to hosted {sessionId} (task {watch.TaskId}) started no turn; screen not read on {machine}: {error.Message}");
                    Say(watch.TaskId, ResumeLanding.Note(ScreenWait.Unknown, watch.Road, machine));
                });
    }

    // A hosted session's screen as its server reads it: the text from a server that sends it (task a1580e20), otherwise only
    // what it waits on, as an older server answers (task 02a17107). A server that sends text but could not read the screen
    // this time gives Unknown, without a second ask.
    static async Task<(Maybe<string> Text, ScreenWait Wait)> HostedScreenOf(HostedLanding check, Guid taskId, TaskSession session)
    {
        if (!check.SendsScreen(session)) return (Maybe<string>.None, await check.Screen(taskId, session));
        var text = await check.ScreenText(taskId, session);
        return (text.IsSuccess ? Maybe.From(text.Value) : Maybe<string>.None, ScreenWait.Unknown);
    }

    // The dialog on a hosted session's screen, asked on its task (HostedScreenAsk). False when the screen shows none, or it
    // was not asked.
    bool AskedOnTask(Guid taskId, TaskSession session, string screen) =>
        HostedScreenAsk is { } ask && ScreenDialog.Of(screen).TryGetValue(out var dialog) && ask(taskId, session, dialog);

    // The dialog on a stuck row's screen, asked on its task (ScreenAsk). False when the screen shows none, or it was not asked.
    bool AskedOnTask(Guid taskId, ClaudeAgent row, string screen) =>
        ScreenAsk is { } ask && row.ShortId.TryGetValue(out var shortId)
        && ScreenDialog.Of(screen).TryGetValue(out var dialog)
        && ask(taskId, row.SessionId, shortId, row.Folder, dialog);

    /// <summary>`claude logs` of a session of this PC, read off the UI thread (ScreenQuestions reads it around every press).</summary>
    public Task<Result<string>> ReadScreenText(string shortId) => Task.Run(() => cli.Run(["logs", shortId], null, ReadTimeout));

    // THE WAITING WATCH (task bf518019). A message's landing check only looks when Deskbar sent something; a session that
    // stops on a dialog mid-turn, or on one nobody sent a message past, would sit there unseen. So every list also looks at
    // the background rows of this PC that wait (status "waiting": a dialog or a permission prompt) and belong to an open
    // task: once one has waited WaitingWatch without a break, with no card of Deskbar's explaining it (PromptCarded) and no
    // screen question up for it, its screen is read, and a dialog there is asked on the task. While it keeps waiting with
    // no question up (the task waited on another question then, or a press failed, LookAgain), it is read again every
    // LookAgainAfter. A row that stops waiting is forgotten, and its next wait is a new stretch.

    /// <summary>How long a background session may wait on a dialog before its screen is read (task bf518019).</summary>
    public static readonly TimeSpan WaitingWatch = TimeSpan.FromMinutes(2);

    /// <summary>How often a session that keeps waiting with no question up has its screen read again.</summary>
    public static readonly TimeSpan LookAgainAfter = TimeSpan.FromMinutes(5);

    // Since when each waiting row has waited, by session id; and when its screen was last read this stretch.
    ImmutableDictionary<string, DateTimeOffset> waitingSince = ImmutableDictionary<string, DateTimeOffset>.Empty;
    ImmutableDictionary<string, DateTimeOffset> waitingLooked = ImmutableDictionary<string, DateTimeOffset>.Empty;

    /// <summary>A screen question was settled without its dialog answered: the waiting watch reads that screen at its next list.</summary>
    public void LookAgain(string sessionId) => waitingLooked = waitingLooked.Remove(sessionId);

    // From Heard, on the UI thread, with the list just read and when it was read. Since Deskbar task a1580e20 it covers the
    // sessions a paired server hosts for this PC's open tasks too: their server's rows say which wait on a dialog
    // (HostedRow.Waiting, HostedLanding.WaitsOnDialog), timed by this PC's lists like its own; the screen is read there
    // (the Screen act) and a dialog on it asked on the task (HostedScreenAsk). The server's own watch never sees them: they
    // belong to no task of its own.
    void CheckWaiting(IReadOnlyCollection<ClaudeAgent> listed, DateTimeOffset readAt)
    {
        if (ScreenAsk is null) return;
        var waiting = listed.Where(agent => agent is { Waiting: true, Background: true, HasProcess: true } && agent.ShortId.HasValue).ToList();
        var hosted = HostedLandingCheck is { } check && HostedScreenAsk is not null
            ? tasks.Board.Tasks.Where(task => task.IsOpen)
                .SelectMany(task => task.Sessions.Where(session => session is { Hosted: true, IsLive: true } && check.WaitsOnDialog(session))
                    .Select(session => (TaskId: task.Id, Session: session)))
                // A session joined to two open tasks is read once (review of the branch), for the first.
                .DistinctBy(item => item.Session.Id)
                .ToList()
            : [];
        var ids = waiting.Select(agent => agent.SessionId).Concat(hosted.Select(item => item.Session.Id)).ToHashSet(StringComparer.Ordinal);
        waitingSince = waitingSince.RemoveRange(waitingSince.Keys.Where(id => !ids.Contains(id)).ToList())
            .AddRange(ids.Where(id => !waitingSince.ContainsKey(id)).Select(id => KeyValuePair.Create(id, readAt)));
        waitingLooked = waitingLooked.RemoveRange(waitingLooked.Keys.Where(id => !ids.Contains(id)).ToList());
        waiting
            .Where(agent => Due(agent.SessionId, readAt))
            .Select(agent => (Agent: agent, Task: tasks.Board.Tasks.TryFirst(task => task.IsOpen && task.Sessions.Any(session => session.Id == agent.SessionId && !session.Hosted))))
            .Where(item => item.Task.HasValue && ScreenAsking?.Invoke(item.Task.Value.Id, item.Agent.SessionId) != true)
            .ToList()
            .ForEach(item => LookAtWaiting(item.Task.Value.Id, item.Agent, readAt));
        hosted
            .Where(item => Due(item.Session.Id, readAt) && ScreenAsking?.Invoke(item.TaskId, item.Session.Id) != true)
            .ToList()
            .ForEach(item => LookAtHosted(item.TaskId, item.Session, readAt));
    }

    // Whether a waiting session's screen is read now: it has waited WaitingWatch, was not read within LookAgainAfter, and no
    // card of Deskbar's explains its wait.
    bool Due(string sessionId, DateTimeOffset readAt) =>
        readAt - waitingSince[sessionId] >= WaitingWatch
        && (!waitingLooked.TryGetValue(sessionId, out var looked) || readAt - looked >= LookAgainAfter)
        && PromptCarded?.Invoke(sessionId) != true;

    // A hosted session that has waited: its server reads the screen (only a server that sends the text: WaitsOnDialog is
    // true only on its rows), and a dialog there is asked on the task. Back on the UI thread before the ask.
    void LookAtHosted(Guid taskId, TaskSession session, DateTimeOffset readAt)
    {
        waitingLooked = waitingLooked.SetItem(session.Id, readAt);
        if (HostedLandingCheck is not { } check) return;
        Observable.FromAsync(() => check.ScreenText(taskId, session))
            .ObserveOn(scheduler)
            .TakeUntil(stopping)
            .Subscribe(
                screen =>
                {
                    var asked = screen.IsSuccess && AskedOnTask(taskId, session, screen.Value);
                    trace?.Invoke($"claude sessions: hosted {session.Id} (task {taskId}) has waited {WaitingWatch.TotalMinutes:0} min on {check.Machine(session)}; {(asked ? "its dialog is asked on the task" : screen.IsSuccess ? "no dialog asked from its screen" : $"screen not read: {screen.Error}")}");
                },
                error => trace?.Invoke($"claude sessions: hosted {session.Id} (task {taskId}) has waited; screen not read: {error.Message}"));
    }

    void LookAtWaiting(Guid taskId, ClaudeAgent row, DateTimeOffset readAt)
    {
        waitingLooked = waitingLooked.SetItem(row.SessionId, readAt);
        OffThread(() => cli.Run(["logs", row.ShortId.Value], null, ReadTimeout))
            .TakeUntil(stopping)
            .Subscribe(
                screen =>
                {
                    var asked = screen.IsSuccess && AskedOnTask(taskId, row, screen.Value);
                    trace?.Invoke($"claude sessions: {row.SessionId} (task {taskId}) has waited {WaitingWatch.TotalMinutes:0} min; {(asked ? "its dialog is asked on the task" : screen.IsSuccess ? "no dialog asked from its screen" : $"screen not read: {screen.Error}")}");
                },
                error => trace?.Invoke($"claude sessions: {row.SessionId} (task {taskId}) has waited; screen not read: {error.Message}"));
    }

    /// <summary>
    /// The screen of a session of this PC, as `claude logs` shows it, read off the UI thread: what the Screen act answers
    /// for a hosted session on this server (HostedSessionActs, Deskbar task 02a17107). Unknown when it cannot be read.
    /// </summary>
    public async Task<ScreenWait> ReadScreen(string shortId)
    {
        var screen = await Task.Run(() => cli.Run(["logs", shortId], null, ReadTimeout)).ConfigureAwait(false);
        return screen.IsSuccess ? ResumeLanding.ScreenQuestion(screen.Value) : ScreenWait.Unknown;
    }
}

/// <summary>
/// What ClaudeSessions' landing check asks of the paired servers for a hosted session (Deskbar task 02a17107; see
/// ClaudeSessions.Landing.cs): whether the server's latest rows show it stuck, the server's machine name, and its screen.
/// </summary>
public sealed record HostedLanding(
    Func<TaskSession, bool> Stuck,
    Func<TaskSession, string> Machine,
    Func<Guid, TaskSession, Task<ScreenWait>> Screen)
{
    /// <summary>
    /// Whether the session's server sends the screen's text and presses answers (LinkFeatures.ScreenPress, Deskbar task
    /// a1580e20). None, no server does, and only Screen is asked.
    /// </summary>
    public Func<TaskSession, bool> SendsScreen { get; init; } = _ => false;

    /// <summary>The screen's text as the server reads it (HostedActSender.ScreenText); asked only when SendsScreen.</summary>
    public Func<Guid, TaskSession, Task<Result<string>>> ScreenText { get; init; } =
        (_, _) => Task.FromResult(Result.Failure<string>("the server does not send the screen"));

    /// <summary>Whether the server's latest rows say the session waits on a dialog mid-turn (HostedRow.Waiting).</summary>
    public Func<TaskSession, bool> WaitsOnDialog { get; init; } = _ => false;
}
