using System.Collections.Immutable;
using System.Reactive;
using System.Reactive.Subjects;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// Owns the live TaskBoard and saves every change through ITaskStore. It is where the clock and new ids enter:
// TaskBoard stays pure and takes "now" and ids from here. Design: docs/superpowers/specs/2026-11-22-tasks-board-design.md.
// The timer build's ticking (Tick, the dwell, CameDue) is gone with the timers: nothing about a task changes with
// time alone any more, so there is nothing to tick.
//
// Everything runs on the UI thread (the bar, the window and the control pipe all dispatch there), so there is no
// locking.
//
// `filesRoot` is the state folder (beside tasks.json), where task-images\<task id>\ holds the pictures pasted into a
// task (docs/superpowers/specs/2026-11-24-task-images-design.md). It is what ExpandImages makes paths absolute against,
// for whatever a Claude session reads, and what Delete clears a task's pictures from. Null (tests, mostly) leaves image
// paths as stored and deletes no files.
public sealed class TaskService(ITaskStore store, Func<DateTimeOffset> now, Func<Guid>? newId = null, Action<string>? trace = null,
    string? filesRoot = null, TimeZoneInfo? zone = null)
{
    readonly Func<Guid> makeId = newId ?? Guid.NewGuid;

    // The zone a repeat's wall-clock schedule is read in (recurring tasks spec, task 0b78269e): the machine's own unless a
    // test fixes one, so "daily 09:00" means 09:00 where Petre sits.
    public TimeZoneInfo Zone { get; } = zone ?? TimeZoneInfo.Local;
    readonly Subject<Unit> changed = new();
    readonly Subject<(Guid TaskId, TaskComment Comment, bool StopsTurn)> commented = new();

    public TaskBoard Board { get; private set; } = TaskBoard.Empty;

    // WHO MOVED A STATUS, AND WHY (Deskbar task 7cbffc3d; Petre: "why did this task close? did I? ... it should be recorded
    // and shown on the task"). Commit stamps every status change it logs (TaskStatusLog.Logged) with the cause in effect:
    // the innermost one an entry point set with Because (the control pipe: a session's form, the manager or a command by
    // id; a session's hooks), else the user's when a click or key in Deskbar's own windows is being handled (UserActing,
    // which the app wires to WPF's input), else Deskbar's when one of its own rules is running (Automatically), else none,
    // which the line shows as no one rather than a guess. The UI never has to remember to say "it was him", which is what
    // would rot: there are dozens of buttons and menu items that move a status, and the next one added would forget.
    // Everything here runs on the UI thread (the pipe's requests are dispatched onto it), so a plain list is enough.
    readonly List<StatusCause> causes = [];

    /// <summary>
    /// Whether the user's own input (a click, a key) is being handled right now. The app sets it once at start to a check
    /// of WPF's input (TaskInputCause); tests and a copy with no windows leave it false.
    /// </summary>
    public Func<bool> UserActing { private get; set; } = () => false;

    /// <summary>
    /// Makes <paramref name="cause"/> the cause of every status change committed until the returned handle is disposed,
    /// over any cause already in effect. The control pipe and the hooks set one per request.
    /// </summary>
    public IDisposable Because(StatusCause cause)
    {
        causes.Add(cause);
        return System.Reactive.Disposables.Disposable.Create(() => causes.Remove(cause));
    }

    // Deskbar's own rules (a session that ended, a snooze that ran out, a deploy check that matched) run under this: Deskbar
    // is named only when nothing else is in effect, so the same rule run by a click or a command keeps that cause.
    internal T Automatically<T>(string? why, Func<T> act)
    {
        // Only an entry point's own cause outranks Deskbar here, not the user's input: a rule run by a timer during a pump
        // inside a click (COM calls pump the queue) is still Deskbar's.
        using var cause = causes.Count > 0 ? System.Reactive.Disposables.Disposable.Empty
            : Because(new StatusCause(StatusActor.Deskbar) { Why = why is null ? Maybe<string>.None : why });
        return act();
    }

    internal void Automatically(string? why, Action act) => Automatically<Unit>(why, () => { act(); return Unit.Default; });

    /// <summary>The cause Commit stamps a status change with now (see the comment on <c>causes</c>).</summary>
    public Maybe<StatusCause> CauseInEffect =>
        causes.Count > 0 ? causes[^1] : UserActing() ? new StatusCause(StatusActor.You) : Maybe<StatusCause>.None;

    // A reason read off a task's change itself, which says more than any caller could: a close that marked the task a
    // duplicate or fixed by another names that task. Linked, so the chat line opens it.
    Maybe<string> ReasonOf(TaskItem was, TaskItem now) =>
        now.Status != TaskStatus.Closed ? Maybe<string>.None
        : now.DuplicateOf.HasValue && now.DuplicateOf != was.DuplicateOf ? LinkedReason("as a duplicate of", now.DuplicateOf.Value)
        : now.FixedBy.HasValue && now.FixedBy != was.FixedBy ? LinkedReason("as fixed by", now.FixedBy.Value)
        : Maybe<string>.None;

    Maybe<string> LinkedReason(string words, Guid other) =>
        Board.Tasks.FirstOrDefault(t => t.Id == other) is { } task ? $"{words} {LinkTo(task)}" : $"{words} {other.ToString()[..8]}";

    /// <summary>Pulses after every change to the board, loaded or edited, so views refresh.</summary>
    public IObservable<Unit> Changed => changed;

    /// <summary>
    /// Why the last <see cref="Load"/> failed, in the store's words, or none. A failed load starts the board empty,
    /// and an empty list must not read as "nothing to do" when the truth is "could not read your tasks", so the
    /// task UI shows this until Petre dismisses it (<see cref="DismissLoadProblem"/>) or a later load works.
    /// </summary>
    public Maybe<string> LoadProblem { get; private set; } = Maybe<string>.None;

    /// <summary>Replaces the board with what the store holds. A store failure leaves the board empty.</summary>
    public Result Load()
    {
        var loaded = store.Load();
        Board = loaded.IsSuccess ? loaded.Value : TaskBoard.Empty;
        LoadProblem = loaded.IsSuccess ? Maybe<string>.None : loaded.Error;
        changed.OnNext(Unit.Default);
        return loaded.IsSuccess ? Result.Success() : Result.Failure(loaded.Error);
    }

    /// <summary>
    /// Petre has read the load problem: it stops being shown. No <see cref="Changed"/> pulse, because the board did
    /// not change; the view that offered the dismissal redraws itself after calling this.
    /// </summary>
    public void DismissLoadProblem() => LoadProblem = Maybe<string>.None;

    // One wrapper per TaskBoard change, with the clock and a new id supplied here. A refused change saves nothing.

    // `quadrant`: the flags the note is made with (Ruling 37), none by default.
    // `parent`: the task the note is a subtask of (subtasks spec), none for a plain note.
    // `description`: the brief a pipe caller wrote below the title (TaskText, Deskbar task b329f56a), none by default.
    public Result<TaskItem> AddNote(string title, Maybe<Guid> workspace, Quadrant quadrant = Quadrant.IV, Maybe<Guid> parent = default, string description = "") =>
        Made(at => Board.AddNote(title, workspace, at, makeId(), quadrant, parent), description);

    // A FREE TASK TO BE SORTED OUT (the add boxes' "Sort it out" target, `task add --sort-out`). It is AddNote's board path
    // with no workspace, and the SortingOut flag is set on the task BEFORE the board is committed: one save and one pulse,
    // so there is no window in which the task exists unflagged and triage could take it.
    public Result<TaskItem> AddSortOut(string title, Quadrant quadrant = Quadrant.IV, string description = "") =>
        Made(at => Board.AddNote(title, Maybe<Guid>.None, at, makeId(), quadrant).Map(made => FlaggedSortingOut(made.Board, made.Task)), description);

    // The same from an add box that holds pasted pictures (the bar's or the panel's "Sort it out" target): `describe` gets
    // the new task's id, because the pictures are filed under it, and answers the description, as the AddNote overload with
    // `describe` does. Flag, description and task are still one save and one pulse; a failed describe adds nothing.
    public Result<TaskItem> AddSortOut(string title, Quadrant quadrant, Func<Guid, Result<string>> describe)
    {
        var at = now();
        return Board.AddNote(title, Maybe<Guid>.None, at, makeId(), quadrant)
            .Map(made => FlaggedSortingOut(made.Board, made.Task))
            .Bind(added => describe(added.Task.Id)
                .Bind(description => added.Board.Describe(added.Task.Id, description, at))
                .Map(board => (Board: board, Task: board.Tasks.Single(t => t.Id == added.Task.Id))))
            .Tap(r => Commit(r.Board))
            .Map(r => r.Task);
    }

    // AN EXISTING TASK TO BE SORTED OUT (ClaudeTaskActions.StartSortOut, before it starts the sort-out session): flagged,
    // its ended session entries marked moved in the same save, so no poll between this and the new session's join can
    // read an old entry as the sort-out session gone (TaskBoard.SortOut has the why).
    public Result SortOut(Guid id) => ApplyIfChanged(Board.SortOut(id, now()));

    // The sort-out start failed: the flag goes unless a session is live on the task (TaskBoard.SortOutFailed).
    public Result SortOutFailed(Guid id) => ApplyIfChanged(Board.SortOutFailed(id, now()));

    static (TaskBoard Board, TaskItem Task) FlaggedSortingOut(TaskBoard board, TaskItem task) =>
        (new TaskBoard(board.Tasks.Select(t => t.Id == task.Id ? t with { SortingOut = true } : t).ToArray()), task with { SortingOut = true });

    // A NEW TASK AND ITS DESCRIPTION IN ONE SAVE (Deskbar task b329f56a). The pipe's task-making forms split their text
    // into a title and a description (TaskText); the description goes on the new task before the board is committed, so
    // nothing (the panel, the bar, another session's `task list`) ever sees the task without it, and one pulse is sent.
    // A blank description adds nothing. The one clock reading stamps both the task and its description.
    Result<TaskItem> Made(Func<DateTimeOffset, Result<(TaskBoard Board, TaskItem Task)>> make, string description)
    {
        var at = now();
        return make(at)
            .Bind(made => string.IsNullOrWhiteSpace(description)
                ? Result.Success(made)
                : made.Board.Describe(made.Task.Id, description, at).Map(board => (Board: board, Task: board.Tasks.Single(t => t.Id == made.Task.Id))))
            .Tap(r => Commit(r.Board))
            .Map(r => r.Task);
    }

    /// <summary>
    /// A note made with its description: the new-task window, or an add box with pictures pasted into it. <paramref name="describe"/>
    /// gets the new task's id, because the pictures are filed under it (task-images\&lt;task id&gt;\), and answers the
    /// description, or why the pictures could not be written. The note and its description are ONE save and one pulse, so
    /// nothing (the panel, the bar, a session's `task list`) ever sees the task without its pictures. A failed
    /// <paramref name="describe"/> adds nothing; cleaning up whatever it wrote is its own job (TaskImageFiles.Save is all or
    /// nothing).
    /// </summary>
    public Result<TaskItem> AddNote(string title, Maybe<Guid> workspace, Quadrant quadrant, Maybe<Guid> parent, Func<Guid, Result<string>> describe)
    {
        var at = now();
        return Board.AddNote(title, workspace, at, makeId(), quadrant, parent)
            .Bind(added => describe(added.Task.Id)
                .Bind(description => added.Board.Describe(added.Task.Id, description, at))
                .Map(board => (Board: board, Task: board.Tasks.Single(t => t.Id == added.Task.Id))))
            .Tap(r => Commit(r.Board))
            .Map(r => r.Task);
    }

    /// <summary>
    /// A note a session adds (`task later`, `task add --session`), related to the session's own task when it has one
    /// (TaskBoard.AddNoteFrom, task fa1e6a74).
    /// </summary>
    public Result<TaskItem> AddNoteFrom(string sessionId, string title, Maybe<Guid> workspace, Quadrant quadrant = Quadrant.IV, Maybe<Guid> parent = default,
        string description = "") =>
        Made(at => Board.AddNoteFrom(sessionId, title, workspace, at, makeId(), quadrant, parent), description);

    /// <summary>A session splits its work (`task subtask`, TaskBoard.AddSubtask), with its brief as the description.</summary>
    public Result<TaskItem> AddSubtask(string sessionId, string title, string description = "") =>
        Made(at => Board.AddSubtask(sessionId, title, at, makeId()), description);

    // The words a session was given before it made or joined its task belong to that task from here on, so they are
    // forgotten (SaidIn, Deskbar task dc117467): only words given since are handed over if the session later joins a task
    // another session holds.
    public Result<TaskItem> Create(string title, Maybe<Guid> workspace, TaskSession session, string description = "") =>
        Made(at => Board.Create(title, workspace, session, at, makeId()).Map(made => InPlaceOfDeleted(made, session.Id)), description)
            .Tap(_ => Forget(session.Id));

    // A sort-out session joining its task flags it again if the flag was lost (SortOutsFlagged).
    public Result Join(Guid id, TaskSession session) => Apply(Board.Join(id, session, now()).Map(SortOutsFlagged)).Tap(() => Forget(session.Id))
        .Tap(() => ForgetDeleted(session.Id));

    /// <summary>
    /// Whether a session's recorded folder is the sort-out session's (SortOutSession.FolderIn under the state directory;
    /// final review, I1). The app sets it once at start; the board itself does not know the state directory. The default
    /// knows no sort-out folder, so tests and copies without one never flag a task by its session's folder.
    /// </summary>
    public Func<string, bool> InSortOutFolder { private get; set; } = _ => false;

    // THE FOLDER IS THE SORT-OUT SESSION'S IDENTITY, THE FLAG THE BOARD'S VIEW OF IT (final review, I1). After a join, a
    // rejoin and every poll's Reconcile, a free open task with a live session from the sort-out folder is flagged again
    // (TaskBoard.WithSortOutSessionsFlagged), so a sort-out session that comes back after its flag was cleared (a reboot's
    // two missed polls, then the user's answer resuming it) is briefed and allowed its hand-off as it was before.
    TaskBoard SortOutsFlagged(TaskBoard board) => board.WithSortOutSessionsFlagged(InSortOutFolder, now());

    // --- a join onto a task another live session holds (Deskbar task dc117467) ------------------------------------------
    //
    // The user, 2026-12-04, after two sessions started on one task and both set to work on it: "when new session joins
    // another one, old session should consider the new task as additional context". So `task join` asks the board first
    // whether a DIFFERENT live session already holds the task (TaskBoard.Holder). When none does, it is the join it always
    // was. When one does, the joining session does not join:
    //   * the user's words it was given while it had no task (SaidIn) go into the task's thread as the
    //     user's own comment, with one line saying where they came from. A comment of the user's is what CommentWaker
    //     hands the task's session, by the roads it already has (the inbox of a running session, which a busy one reads
    //     at its next stop; a resume of one that stopped), so the holder takes them as added context without a road of
    //     its own;
    //   * with no such words (a session Deskbar itself started on a task already held: the double start of 2026-12-04),
    //     a folded line of Deskbar's says the session stood down, so the start is on record and asks nothing;
    //   * the newcomer goes on the task ended and marked (TaskBoard.HandOver), and the pipe tells it to stop rather than
    //     work on the task beside its holder (RemoteControl's `join`).
    // Pushed back on in the session that filed this task, and kept: a newcomer that handed its words over and then went on
    // working too would still be two sessions on one task, which is what went wrong.

    /// <summary>What a join onto a held task did instead (<see cref="JoinOrHandOver"/>): whose task it is, and whether
    /// the user's words went to it (false: there were none, and the session simply stood down).</summary>
    public sealed record HandedOver(TaskSession Holder, bool Carried);

    /// <summary>
    /// The `task join` of a session: a plain <see cref="Join"/> when no other live session holds the task, else the hand-over
    /// described above, whose outcome comes back. A closed task, or a refusal, fails as Join does. <paramref name="runs"/>
    /// says whether a session the board has live really runs (the pipe asks the latest `claude agents` list); none, every
    /// live session on the board counts.
    /// </summary>
    //
    // A SUBTASK OF A BATCH (TaskItem.Batch, Deskbar task efab8102) is held by its batch's session, whichever session that
    // is and whether or not it runs now: a session joining one stands down for it the same way, and the user's words it
    // was given go into the subtask's thread, which CommentWaker hands to the batch's session. A batch with no session yet
    // has no holder, and the board then refuses the join (TaskBoard.Join, BatchSubtaskRefusal). Nor has a join by the
    // batch's OWN session (review of the branch, finding 1): handed over, it would leave the batch (WithoutSessionElsewhere)
    // and the batch would lose the very session that builds it; refused, it stays where it is. The holder is a live
    // session of the batch's when it has one, else its newest.
    public Result<Maybe<HandedOver>> JoinOrHandOver(Guid id, TaskSession session, Func<TaskSession, bool>? runs = null) =>
        (Board.BatchOf(id) is { HasValue: true } batch
            ? batch.Value.Sessions.Any(s => s.Id == session.Id)
                ? Maybe<TaskSession>.None
                : batch.Value.Sessions.Where(s => !s.Replaced && !s.Moved).OrderBy(s => s.IsLive).ThenBy(s => s.Joined).TryLast()
            : Board.Holder(id, session.Id, runs ?? (_ => true))).Match(
            holder => HandOver(id, session, holder).Map(carried => Maybe.From(new HandedOver(holder, carried))),
            () => Join(id, session).Map(() => Maybe<HandedOver>.None));

    // The board first, so a refused hand-over writes nothing into the thread and keeps the words for another try; then
    // the words as the user's comment (announced, so CommentWaker delivers them), or the folded line when there are none.
    Result<bool> HandOver(Guid id, TaskSession session, TaskSession holder) =>
        Apply(Board.HandOver(id, session, now()))
            .Tap(() => ForgetDeleted(session.Id))
            .Map(() => TakeSaid(session.Id))
            .Bind(said => said.Count > 0
                ? Comment(id, Maybe<string>.None, HandOverComment(session.Id, holder.Id, said)).Map(() => true)
                : FoldedNote(id, StoodDownNote(session.Id, holder.Id)).Map(() => false));

    /// <summary>
    /// The comment that carries a newcomer's words to the task's holder: one italic line naming both sessions, then the
    /// words as the user gave them, oldest first, each cut at <see cref="SaidKeptChars"/>.
    /// </summary>
    public static string HandOverComment(string from, string holder, IReadOnlyList<string> said) =>
        $"*Given to Claude session {Short(from)}, which joined this task while session {Short(holder)} held it and handed these words over instead of starting on it:*\n\n"
        + string.Join("\n\n", said);

    /// <summary>Deskbar's folded line for a session that joined a held task with no words of the user's to hand over.</summary>
    public static string StoodDownNote(string from, string holder) =>
        $"Claude session {Short(from)} joined this task while session {Short(holder)} held it. It had no words of the user's to hand over, so it stood down and changed nothing.";

    static string Short(string sessionId) => sessionId.Length > 8 ? sessionId[..8] : sessionId;

    // THE USER'S WORDS PER SESSION, for the hand-over above. Every prompt the user typed in a session (RemoteControl.Prompted
    // passes only the user's own, and only while the session has no task: not Deskbar's start or deliveries, not Claude
    // Code's notices, not words about a task the session already works on) is kept here until the
    // session makes or joins a task (Forget) or hands them over (TakeSaid). In memory only, like `prompted` below: a
    // Deskbar restart between the prompt and the join forgets them, and the join then stands down with nothing to carry,
    // which its reply tells the session to say. At most SaidKept prompts, the newest, each cut at SaidKeptChars.
    ImmutableDictionary<string, ImmutableList<string>> said = ImmutableDictionary<string, ImmutableList<string>>.Empty;

    /// <summary>How many of a session's newest prompts are kept for a hand-over.</summary>
    public const int SaidKept = 3;

    /// <summary>How long one kept prompt may be; a longer one (a pasted log) is cut there and says so.</summary>
    public const int SaidKeptChars = 6000;

    /// <summary>The user gave this session these words (RemoteControl.Prompted): kept for a hand-over.</summary>
    public void SaidIn(string sessionId, string prompt)
    {
        var text = prompt.Trim();
        if (text.Length == 0) return;
        var kept = text.Length > SaidKeptChars ? text[..SaidKeptChars] + " … (cut)" : text;
        ImmutableInterlocked.Update(ref said, map => map.SetItem(sessionId,
            map.GetValueOrDefault(sessionId, ImmutableList<string>.Empty).Add(kept) is var all && all.Count > SaidKept
                ? all.RemoveRange(0, all.Count - SaidKept)
                : all));
    }

    /// <summary>The words kept for this session, oldest first (empty when none).</summary>
    public IReadOnlyList<string> Said(string sessionId) => said.GetValueOrDefault(sessionId, ImmutableList<string>.Empty);

    IReadOnlyList<string> TakeSaid(string sessionId)
    {
        var taken = Said(sessionId);
        Forget(sessionId);
        return taken;
    }

    void Forget(string sessionId) => ImmutableInterlocked.Update(ref said, map => map.Remove(sessionId));

    /// <summary>A session back on its own task, the task's status kept (TaskBoard.Rejoin, Ruling 34).</summary>
    public Result Rejoin(Guid id, TaskSession session) => Apply(Board.Rejoin(id, session, now()).Map(SortOutsFlagged))
        .Tap(() => ForgetDeleted(session.Id));

    /// <summary>
    /// A live session joining now, for the control pipe, which has no clock of its own: the Claude hooks and the
    /// session-facing `task` forms (RemoteControl.ClaudeHook.cs) make every session they hand to Join and Create here.
    /// </summary>
    public TaskSession NewSession(string id, string folder) => new(id, folder, now(), Maybe<DateTimeOffset>.None) { Host = HostOf(id) };

    // SESSIONS THAT RUN ON THE PAIRED SERVER (remote sessions step 4, plan docs/superpowers/plans/2026-12-10-remote-sessions-step4.md,
    // review V1). A hosted session's calls run here through the same handlers as a local one's, and several of them make a
    // fresh entry with NewSession: `task new`, `task join <other>`, the rejoin onto a closed task, the join copy. Each must
    // carry the server's id (TaskSession.Host), or the entry looks like this PC's own and the local sweeps end it for not
    // being listed here, or try to resume it here. So NewSession asks HostOf: a session the runner said runs on a server
    // (RunsOn, before it runs the session's first call), or one already on the board as hosted (after a restart, when the
    // runner's word is gone but the board kept the entry).
    ImmutableDictionary<string, Guid> remoteHosts = ImmutableDictionary<string, Guid>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The session moved to this PC (server-first placement PR 3b, "Restart on"): its entries on the task lose their server,
    /// and so does the note HostedCallRunner kept, so its next join here (its SessionStart) is this PC's, not the server's.
    /// </summary>
    public Result MovedHere(Guid taskId, string sessionId) => MovedTo(taskId, sessionId, Maybe<Guid>.None);

    /// <summary>
    /// The session moved to <paramref name="host"/> (a server, or none for this PC; review of PR 3b): its entries on the task
    /// and the runner's note name that machine from now on, set before its resume there is sent. So the old machine's
    /// late rows can neither end nor rejoin it, a comment is not resumed on the old machine, and the new machine's first
    /// calls are known as this task's (HostedCallRunner).
    /// </summary>
    public Result MovedTo(Guid taskId, string sessionId, Maybe<Guid> host)
    {
        ImmutableInterlocked.Update(ref remoteHosts, map => host.Match(server => map.SetItem(sessionId, server), () => map.Remove(sessionId)));
        return Board.SetHost(taskId, sessionId, host).Tap(CommitIfChanged).Bind(_ => Result.Success());
    }

    /// <summary>Says that the session with this id runs on the server with this id (HostedCallRunner, before each call).</summary>
    public void RunsOn(string sessionId, Guid server) => ImmutableInterlocked.Update(ref remoteHosts, map => map.SetItem(sessionId, server));

    /// <summary>The server a session runs on, when it is a hosted one; None for this PC's own sessions.</summary>
    public Maybe<Guid> HostOf(string sessionId) =>
        remoteHosts.TryGetValue(sessionId, out var server)
            ? server
            : Board.Tasks.SelectMany(t => t.Sessions).FirstOrDefault(s => s.Id == sessionId && s.Hosted) is { } hosted
                ? hosted.Host
                : Maybe<Guid>.None;

    // The same line again changes nothing, so it saves and pulses nothing (TaskBoard.SetStatusLine, review of PR B, M-3).
    // It is still heard (statusLinesHeard): a session answering Deskbar's ask with the line it already had ("still waiting
    // on CI") has answered, and StalledTasks must not hand its task to Petre for saying nothing (task 8710ac09).
    public Result SetStatusLine(Guid id, string text) =>
        ApplyIfChanged(Board.SetStatusLine(id, text, now()))
            .Tap(() => ImmutableInterlocked.Update(ref statusLinesHeard, heard => heard.SetItem(id, now())));

    // A session's own line (`task status-line`): set as SetStatusLine sets one, and remembered as the session's, so Deskbar's
    // lines about a start do not lose it (TaskBoard.SetSessionLine, Deskbar-reports #203).
    public Result SetSessionLine(Guid id, string text) =>
        ApplyIfChanged(Board.SetSessionLine(id, text, now()))
            .Tap(() => ImmutableInterlocked.Update(ref statusLinesHeard, heard => heard.SetItem(id, now())));

    // HostedStarts' line about a session on a server, or the session's own line where there is one (TaskBoard.SetHostedLine).
    // Heard as SetStatusLine is: the session just came up or ended, so StalledTasks counts its quiet from here.
    public Result SetHostedLine(Guid id, string text) =>
        ApplyIfChanged(Board.SetHostedLine(id, text, now()))
            .Tap(() => ImmutableInterlocked.Update(ref statusLinesHeard, heard => heard.SetItem(id, now())));

    // Deskbar's own rewording of a line, which neither moves UpdatedAt (TaskBoard.RewordStatusLine) nor counts as the
    // session being heard (statusLinesHeard is a session's answer to Deskbar's ask, and Deskbar's words are not one).
    public Result RewordStatusLine(Guid id, string text) => ApplyIfChanged(Board.RewordStatusLine(id, text));

    // `by`: who asked, a session's id or TaskComment.DeskbarAuthor; named, the question goes into the thread too (task
    // 968c2216, TaskBoard.Ask). Not announced on Commented: a question is not a comment of Petre's that wakes a session.
    // `options`: the answers offered with the question (AnswerOptions), checked by the board; a bad list refuses the ask.
    // `deploy`: the ask is a deploy hand-over, not a question (task a87891ca, `task ask --deploy`, TaskItem.QuestionIsDeploy).
    // A hand-over asked for an install this Deskbar already runs is settled at once (task 23b1f7de, RunningQuestions' THE
    // HAND-OVER THAT RACED THE UPDATE): GitHub's answers about this build are usually in by then, so Arrived, which
    // settles on a changed answer only, would never look at it.
    public Result Ask(Guid id, string question, Maybe<string> by = default, IReadOnlyList<string>? options = null, bool deploy = false) =>
        Apply(Board.Ask(id, CompactImages(question), now(), by.Map(asker => (asker, makeId())), options, deploy))
            .Tap(SettleRunningQuestions);

    // The open question reworded in place (task 28fd8550, TaskBoard.RewordQuestion): no new ask, so no new bubble, no move
    // to the top. A task no longer waiting on `from` saves and pulses nothing.
    public Result RewordQuestion(Guid id, string from, string to) => ApplyIfChanged(Board.RewordQuestion(id, from, to, now()));

    // A pull request the task's session opened (task e7aa49b1); one it already lists saves and pulses nothing.
    // Task 4d890f8c: a pull request newly on the task is announced after the save (PullRequestsAdded), so RunningChangeWatch
    // looks at it at once instead of at its next minute.
    public Result AddPullRequest(Guid id, PullRequestLink link)
    {
        var before = Board;
        var result = ApplyIfChanged(Board.AddPullRequest(id, link, now()));
        if (!ReferenceEquals(before, Board)) pullRequestsAdded.OnNext(Unit.Default);
        return result;
    }

    // A pull request taken off a task (`task pr <url> --remove`, Deskbar-reports #59). The watch builds its list from the
    // tasks on every poll, so once it is off no task asks about it and its nudges stop.
    public Result RemovePullRequest(Guid id, PullRequestLink link) => ApplyIfChanged(Board.RemovePullRequest(id, link, now()));

    readonly Subject<Unit> pullRequestsAdded = new();

    /// <summary>
    /// A pull request was newly recorded on a task (AddPullRequest: a session's `gh pr create` or `task pr`), after the
    /// save. RunningChangeWatch looks at once on it (task 4d890f8c), so the pull request's state and its repository's
    /// permission are known within seconds, before the session's next `task ask`.
    /// </summary>
    public IObservable<Unit> PullRequestsAdded => pullRequestsAdded;

    /// <summary>
    /// PR comment watch: the own pull requests of open, not Done tasks that have no watched thread yet become threads that
    /// only seed at their first look (TaskBoard.SeedOwnPullThreads). Called at start right after <see cref="Load"/> and
    /// again on every IssueWatchPoll tick, so a Done task reopened gets its thread back without a restart. Nothing to
    /// seed saves nothing, so the repeat calls cost no write.
    /// </summary>
    public void SeedOwnPullThreads() => CommitIfChanged(Board.SeedOwnPullThreads());

    /// <summary>
    /// Titles from before Deskbar task d7fe85a5 ("GH-12 ...") get the thread's full name (TaskBoard.NameThreadTitles). Called
    /// once at start, right after <see cref="Load"/>; a board with none left saves nothing.
    /// </summary>
    public void NameThreadTitles() => CommitIfChanged(Board.NameThreadTitles());

    // An issue on the task (Deskbar task 4c1efc97, TaskIssues): filed by its session or picked up; one it already lists
    // saves and pulses nothing.
    // `since` is TaskBoard.AddIssue's: for a Briefing issue TaskIssueWriter adopted (final review F4) it starts the issue
    // unlooked-at from that moment, so comments written before it wake nobody.
    public Result AddIssue(Guid id, IssueLink link, IssueSide side, DateTimeOffset? since = null) => ApplyIfChanged(Board.AddIssue(id, link, side, now(), since));

    /// <summary>Other people go on the task (TaskItem.People, Deskbar task 6808d744); saved only when one is new or newly named.</summary>
    public Result AddPeople(Guid id, IEnumerable<TaskPerson> people) => ApplyIfChanged(Board.AddPeople(id, people));

    /// <summary>
    /// A login's profile name goes on every task that names the login without one (the App's namer, App.TaskPeople.cs);
    /// saved only when a task took it.
    /// </summary>
    public void NamePerson(string login, string name) => CommitIfChanged(Board.NamePerson(login, name));

    // TaskIssueWriter (final review F4): a thread an older build recorded as Filed turned out to be the task's own
    // briefing, so it becomes Briefing (TaskBoard.ResideIssue). The side it has already saves and pulses nothing.
    public Result ResideIssue(Guid id, IssueLink link, IssueSide side) => ApplyIfChanged(Board.ResideIssue(id, link, side));

    /// <summary>
    /// The Claude inbox took a thread (ClaudeInbox, spec docs/superpowers/specs/2026-12-09-pr-comment-watch-design.md,
    /// "The flow" step 8): a new task titled as the thread, described with its link, who assigned it and the question
    /// (InboxRules.TakenDescription), on the placement's workspace, with the thread on it as picked up. AddIssue stamps
    /// Since with now, so the comment watch tells only what is said from here on: the body and the comments before the
    /// take are in the description already. The task is Claude's when the placement found a local clone to start a
    /// session in, else its person's (step 9: nothing can start, so it waits on their board). A thread taken again after
    /// its task closed is related to that task (<paramref name="relatedTo"/>), so the new one can be read with its history,
    /// and its Since is the close (<paramref name="since"/>) rather than now: the question that brought the thread back
    /// was written between the close and this take, and the description carries only the original request, so the comment
    /// watch's first look has to tell it to the new session.
    /// On a pull request taken again the newest question is also in the description (the inbox hands in the asker's
    /// newest comment as the body) and the comment watch tells it again from Since = ClosedAt: a known double, accepted.
    /// The board is saved once, then the first thread line (InboxRules.TakenLine) is written as a Deskbar line, which
    /// wakes nobody.
    /// <paramref name="reviews"/> (<see cref="TaskIssue.Reviews"/>, InboxRules.Reviews): the thread is a pull request of
    /// another login's, taken for review, so its side asks the owner with the asker marker.
    /// </summary>
    /// <paramref name="nameOf"/> (PersonNames.Of, Deskbar task a9ade916): a login's GitHub profile name, so the
    /// description and the first line name people as "Full Name (login)"; without it they show by login, as before.
    /// <paramref name="sharedId"/> (TaskIssueBody.SharedIdFor, Deskbar task 5af45e5c): the id of the task the thread's
    /// body comes from, on the colleague's PC, which the new task is made with so one task link opens it on both PCs; none
    /// makes a fresh id, as before. An id this board already holds is refused, never shared (see <see cref="Take"/>).
    public Result<TaskItem> TakeThread(InboxThread thread, string assigner, InboxPlace place, Maybe<Guid> relatedTo, Maybe<DateTimeOffset> since = default,
        bool reviews = false, Func<string, Maybe<string>>? nameOf = null, Maybe<Guid> sharedId = default, Maybe<string> me = default) =>
        Take(thread, InboxRules.TakenDescription(thread, assigner, nameOf), place.Workspace, place.Folder.HasValue ? Assignee.Claude : Assignee.Me,
            relatedTo, since, unclaimed: false, clicked: false,
            InboxRules.TakenLine(thread.Link, InboxRules.Person(assigner, nameOf?.Invoke(assigner) ?? Maybe<string>.None))
                + (place.NoClone is { } repo && place.Folder.HasValue ? " " + InboxRules.NoCloneLine(repo, place.Folder.Value) : ""),
            reviews, sharedId,
            // Deskbar task 6808d744: the author and the assigner are the task's people (TaskItem.People), this login left out.
            TaskPeople.OfTake(thread.Author, Maybe.From(assigner), me, nameOf));

    /// <summary>
    /// A click on the "Start a Deskbar task" button made this task (TaskFromThread, spec
    /// docs/superpowers/specs/2026-12-10-task-issue-design.md, "The button" step 3). The same take as <see cref="TakeThread"/>
    /// (one code path, <see cref="Take"/>), with three differences that come from nobody having started Claude on the
    /// thread yet: the task is always the person's (<see cref="Assignee.Me"/>, even when the placement found a clone, because a
    /// Claude assignee is something the session start or the stall rules could pick up, and a click starts nothing: only
    /// Start, pressed in Deskbar, may claim the thread and start a session); the description is the heading and the body, with
    /// no "assigned to your Claude by" sentence; and the first line says the task came from a click.
    /// <paramref name="unclaimed"/> sets <see cref="TaskItem.Unclaimed"/>: the thread was free for Claude to take (it carries
    /// the label and nobody else is assigned), which is what lets Start claim it later.
    /// The description opens with the same heading as the inbox's (InboxRules.ClickedDescription: the tracker key, the
    /// thread's number and its author by name through <paramref name="nameOf"/>), then the body.
    /// <paramref name="reviews"/> is <see cref="InboxRules.Reviews"/> for this login, and counts only on a thread that was
    /// <paramref name="unclaimed"/> (see the comment below).
    /// </summary>
    // A CLICK ON A THREAD ALREADY HANDED TO THIS LOGIN IS THE INBOX'S TAKE BY HAND (Deskbar task 6fa3e0a8). On 2026-12-14
    // another PC with the same gh login won the race for stock#773 (WEB-728, assigned to the user with the `claude` label
    // by its author, for review), so the user's own task for it was made by a click and then started. The click marked
    // the pull request Clicked, and every prompt line told the session "a pull request your user clicked to ask its owner
    // about: put your questions on the thread". It did exactly that: it questioned the author on the thread and never
    // gave the user a verdict, where the inbox's own take would have had it review the diff and ask the user approve or
    // request changes (SessionBriefing.ColleagueHint). So when the thread is free for Claude (ThreadFacts.FreeForClaude:
    // labelled and assigned to this login, alone or with others, or a team intake issue), which is exactly the case the inbox would have
    // taken, the take marks it as the inbox does: not Clicked, and Reviews when it is another login's pull request. A
    // click on anything else (someone else's pull request, nobody's request) is still the user asking its owner.
    // `sharedId`: as TakeThread's (Deskbar task 5af45e5c), the colleague's task id the new one is made with.
    public Result<TaskItem> TakeClicked(InboxThread thread, InboxPlace place, Maybe<Guid> relatedTo, bool unclaimed,
        Func<string, Maybe<string>>? nameOf = null, bool reviews = false, Maybe<Guid> sharedId = default, Maybe<string> me = default) =>
        Take(thread, InboxRules.ClickedDescription(thread, nameOf), place.Workspace, Assignee.Me,
            relatedTo, Maybe<DateTimeOffset>.None, unclaimed, clicked: !unclaimed,
            $"Made from a click on [{thread.Link.Label}]({thread.Link.Url}); press Start to start Claude on it.", reviews: unclaimed && reviews, sharedId,
            // Deskbar task 6808d744: the thread's author is the task's person (TaskItem.People), unless it is this login.
            TaskPeople.OfTake(thread.Author, Maybe<string>.None, me, nameOf));

    /// <summary>The service's clock, for callers that stamp what they hand in (TaskFromThread's thread) as the board is stamped.</summary>
    public DateTimeOffset CurrentTime() => now();

    /// <summary>
    /// Start claimed the thread of an unclaimed task (spec "The button", "Start"): the mark goes. Clearing what is already
    /// clear changes nothing and saves nothing.
    /// </summary>
    public Result Claimed(Guid id) => ApplyIfChanged(Board.SetUnclaimed(id, on: false));

    /// <summary>The line a start without a claim leaves on the task (<see cref="StartWithoutClaim{T}"/>).</summary>
    public const string StartedWithoutClaimLine = "Started without a claim: another Claude may be working on this thread.";

    /// <summary>
    /// The person chose "Start anyway" on an Unclaimed task (final review of PR 2, M12): the mark goes, so
    /// <paramref name="start"/> makes no claim, and once that start went the line <see cref="StartedWithoutClaimLine"/> is
    /// written. A start that is refused puts the mark back and writes nothing (its refusal is the caller's to show). A task
    /// that is not Unclaimed is refused, and so is one not on the board; neither runs <paramref name="start"/>.
    /// </summary>
    // WHY THERE IS A WAY PAST THE CLAIM (controller ruling M12; spec docs/superpowers/specs/2026-12-10-task-issue-design.md,
    // "The button"): a Start whose claim LOST leaves the task Unclaimed, and every later Start loses the same way, so the
    // task had no way out. The person's own click on the line menu's Start anyway is that way out, said on the task so the
    // risk is on record. Only the App's line menu calls this: the pipe's `task start --anyway` keeps refusing an Unclaimed
    // task, since a session must not override a claim another PC won.
    // WHY THE MARK GOES FIRST AND THE LINE LAST (re-review R3): every start refuses an Unclaimed task, so the mark has to be
    // off while `start` runs; but a start can still be refused (no single folder, the feature off), and then the task must
    // stay as it was, still waiting for its claim, with no line claiming a start that never happened.
    public Result<T> StartWithoutClaim<T>(Guid id, Func<Result<T>> start) =>
        Board.Tasks.TryFirst(t => t.Id == id)
            .ToResult($"No task with id {id}")
            .Ensure(task => task.Unclaimed, $"Task {TaskLink.Short(id)} is not waiting for a claim")
            .Bind(_ => ApplyIfChanged(Board.SetUnclaimed(id, on: false)))
            .Bind(() => start()
                .TapError(_ => ApplyIfChanged(Board.SetUnclaimed(id, on: true)))
                .Tap(_ => Note(id, StartedWithoutClaimLine)));

    // The one take behind TakeThread and TakeClicked: a new task titled as the thread, described as given, on the workspace,
    // with the thread on it as picked up, assigned, related when it was taken before, and its first thread line.
    // `sharedId` (Deskbar task 5af45e5c) is the id to make it with, the colleague's task's, so one task link names it on
    // both PCs; a fresh one when none is given or when this board already holds that id (the callers check, through
    // TaskIssueBody.SharedIdFor, but the board may have changed since, and two tasks with one id would break every lookup).
    Result<TaskItem> Take(InboxThread thread, string description, Maybe<Guid> workspace, Assignee assignee, Maybe<Guid> relatedTo,
        Maybe<DateTimeOffset> since, bool unclaimed, bool clicked, string line, bool reviews, Maybe<Guid> sharedId, IReadOnlyList<TaskPerson> people)
    {
        var at = now();
        var id = sharedId.Where(shared => Board.Tasks.All(t => t.Id != shared)).GetValueOrDefault(makeId);
        // The thread's name and its title ("stock PR #812 Prepared downloads", InboxRules.TaskTitle), so the board shows which
        // tasks came in from GitHub. A thread with no title still gets a task: its name alone ("briefs issue #3") stands in.
        var title = InboxRules.TaskTitle(thread);
        return Board.AddNote(title, workspace, at, id)
            .Bind(made => made.Board.Describe(made.Task.Id, description, at).Map(board => (Board: board, Id: made.Task.Id)))
            // `clicked` (TaskIssue.Clicked, final review of PR 2, I1): the click's take marks the thread as a click's, so a
            // pull request it put on the task asks its owner (the asker marker) instead of answering for it.
            // `reviews` (TaskIssue.Reviews, task 7e033766): another login's pull request the inbox took for review asks its
            // owner too, since the owner's own task answers for it with the author marker.
            .Bind(x => x.Board.AddIssue(x.Id, thread.Link, IssueSide.Picked, at, since.HasValue ? since.Value : null, clicked, reviews).Map(board => x with { Board = board }))
            .Bind(x => x.Board.Assign(x.Id, assignee, at).Map(board => x with { Board = board }))
            .Bind(x => relatedTo.HasValue ? x.Board.Relate(x.Id, relatedTo.Value, at).Map(board => x with { Board = board }) : Result.Success(x))
            .Bind(x => unclaimed ? x.Board.SetUnclaimed(x.Id, on: true).Map(board => x with { Board = board }) : Result.Success(x))
            .Bind(x => x.Board.AddPeople(x.Id, people).Map(board => x with { Board = board }))
            .Tap(x => Commit(x.Board))
            .Tap(x => Note(x.Id, line))
            .Map(x => Board.Tasks.Single(t => t.Id == x.Id));
    }

    // ONE LOOK AT AN ISSUE, APPLIED (IssueWatchPoll calls it with gh's answer; TaskIssues.Step holds the rules). The issue
    // as it now stands is remembered first, so a failure further on never makes the next look tell the same thing again.
    // Then each new comment from the other side becomes a Deskbar line in the thread (the person reads it where they read
    // everything else), and one quiet watch nudge wakes the task's session with all of it (CommentWaker, held for the pace
    // like the pull request nudges). The issue closing is told the same way, once. A task or issue no longer on the board
    // (deleted, or removed while the look was out) is skipped.
    //
    // Task a0b3ec76: the comments this task's own sessions posted on the thread (CommentsPosted) go into the step, so an
    // unmarked one under the shared login is not told back to them; those the look has now passed are forgotten.
    // `machine` is this PC's id (WorkspaceManager.MachineId), so an Unclaimed task's look leaves this PC's own claims out
    // (TaskIssues.Step, re-review R4).
    public void IssueLooked(Guid taskId, IssueLink link, IssueFacts facts, string me, Guid? machine = null)
    {
        if (Board.Tasks.FirstOrDefault(t => t.Id == taskId) is not { } looked || looked.Issues.FirstOrDefault(i => i.Link.Key == link.Key) is not { } issue) return;
        // Read before anything is written below: whether news on this thread may reopen the task (Deskbar task b33b9d9f).
        var wasClosed = !looked.IsOpen;
        var follows = Board.FollowsAfterClose(looked, issue);
        var key = PostedKey(taskId, link);
        // Final review of PR 2, M1: an Unclaimed task (click-made, waiting for Start) hears claims on its Picked thread.
        var unclaimed = Board.Tasks.First(t => t.Id == taskId).Unclaimed;
        // Deskbar-reports #136: this task's own asks on its own pull request count as posted even when the hook never said
        // so (TaskIssues.OwnAsks), unless another task on this board asks on the same thread with the asker marker. Only for
        // this look: the posted set itself still holds what the hook reported, and ForgetPosted below forgets from it.
        var othersAsk = Board.Tasks.Any(t => t.Id != taskId && t.Issues.Any(i => i.Link.Key == link.Key && TaskIssues.OwnMarker(i) == TaskIssues.AskerMarker));
        var asks = TaskIssues.OwnAsks(issue, facts, me, othersAsk);
        var known = posted.TryGetValue(key, out var ids) ? ids : null;
        var own = asks.Count == 0 ? known : (known ?? []).Union(asks).ToHashSet();
        var step = TaskIssues.Step(issue, facts, me, own, now(), unclaimed, machine);
        ForgetPosted(key, TaskIssues.Passed(step.Issue, facts));
        // On a closed task the look also learns where the thread stands, from which later news counts (TaskIssue.HeardClosed).
        ApplyIfChanged(Board.RememberIssue(taskId, wasClosed ? step.Issue with { HeardClosed = true } : step.Issue));
        // Deskbar task 6808d744: the author, the assignees and everyone who wrote on a thread with someone at its other end
        // are the task's people (TaskItem.People), this login taken off. Every look reads the whole thread, so the first
        // look after a start fills in older tasks too.
        if (TaskItem.IsWithOthers(issue)) ApplyIfChanged(Board.AddPeople(taskId, TaskPeople.OfLook(facts, me), me));
        // Deskbar task ea466083, review: the thread itself also says whether this side has written there. A comment under
        // this login ending with this side's marker counts as announced, which covers a task already in flight when this
        // shipped and a post the PostToolUse hook missed (output thrown away, a subtask's session), so the session is
        // not asked for an opening comment it already wrote. The look reads every comment (GitHubCli pages through them).
        if (!issue.Announced && facts.Comments.Any(c => c.Login.Equals(me, StringComparison.OrdinalIgnoreCase) && TaskIssues.HasMarker(c.Body, TaskIssues.OwnMarker(issue))))
            ApplyIfChanged(Board.IssueAnnounced(taskId, link));
        // A CLOSED TASK COMES BACK ON NEW ACTIVITY (Deskbar task b33b9d9f; the rule in Reawakens below). Reopened first, so
        // everything after this treats it as the open task it is again: the lines, and the nudge that starts its session.
        // Any other look at a closed task ends here, with the thread remembered and nothing written on the task.
        if (wasClosed)
        {
            if (!follows || !Reawakens(looked, issue, step, facts, me, now())) return;
            if (Board.Reawakened(taskId, ReawakenedLine(looked, link, step), now(), Zone) is not { IsSuccess: true } back) return;
            Apply(back);
            Note(taskId, TaskIssues.ReawakenedNote(link));
        }
        // Claude inbox (spec "The flow" step 6): a claim comment, the line another PC (or this one's inbox) posts when it
        // takes the thread, is one line on the asking task and never a nudge: it answers nothing, so a step whose only
        // news is claims ends here, before any wake or start.
        step.Claims.ToList().ForEach(c => Note(taskId, TaskIssues.ClaimNote(link, c)));
        // Deskbar-reports #143: a task waiting on others (TaskStatus.WaitingOnOthers) also hears a push to a pull request
        // with someone at its other end, which no other task hears (IssueStep.Moves).
        var waits = Board.Tasks.First(t => t.Id == taskId).Status == TaskStatus.WaitingOnOthers && TaskItem.IsWithOthers(issue);
        if (!step.Tells && !(waits && step.Pushed)) return;
        if (step.Reopened) Note(taskId, TaskIssues.ReopenedNote(link));
        step.NewComments.ToList().ForEach(c => Note(taskId, TaskIssues.Note(link, c)));
        if (step.ClosedReason.HasValue) Note(taskId, TaskIssues.ClosedNote(link, step.ClosedReason.Value, step.Merged));
        // Deskbar-reports #138: a picked pull request back in draft or unassigned from the user, or back again.
        if (step.Withdrew) Note(taskId, TaskIssues.WithdrawnNote(link, step));
        if (step.Returned) Note(taskId, TaskIssues.ReturnedNote(link));
        // Deskbar-reports #143: the other side's silent moves on a pull request.
        if (step.Readied) Note(taskId, TaskIssues.ReadiedNote(link));
        // Marked ready usually requests reviewers in the same breath (CODEOWNERS): one line for the one event.
        if (step.ReviewRequested && !step.Readied) Note(taskId, TaskIssues.ReviewRequestedNote(link, me));
        if (waits && step.Pushed) Note(taskId, TaskIssues.PushedNote(link));
        // Review of the first cut: on a Done task a withdrawal or return is only a line. The nudge below reaches a Done
        // task (ReachesDone) and would resume its finished session just to tell it to stop, or to review again work its
        // user already ruled on; the user reads the line and reopens the task if it matters.
        // WAITING ON OTHERS (Deskbar-reports #137, TaskStatus.WaitingOnOthers' comment). The other side's comment is what the
        // task waits for: it is In progress and Claude's again at once, so it leaves All's "Waiting on others" section before
        // its session has even started, and the nudge below wakes the session as it would any task. A thread with someone at
        // its other end closing with nothing new said is the end of the wait: the task is Done, and nobody is woken, since
        // its own side was finished already. A parent whose Done its open subtasks hold back stays waiting (MarkDone's
        // refusal), and so does a task with another open thread with someone: it still waits on that one.
        // Only a thread with someone at its other end ends the wait (review finding 1): a remark on the task's own pull
        // request (side Author) is not the colleague's answer, so it stays waiting and only the quiet nudge below goes out.
        // Any other look at a waiting task that brings no new comment from them (a close that does not end the wait, a
        // withdrawal) is only its lines, never a nudge (review finding 2): a nudge that starts a session would join it and
        // end the wait, and one with an outcome would hand it to the user as a question.
        // Deskbar-reports #143: on a pull request the other side can answer without a word, and that ends the wait too: it
        // marked the draft ready, asked for the user's review again, pushed, or took a withdrawn one out of draft (IssueStep.
        // MovedSilently). The report's case: a draft assigned to the user, put aside until its author marked it ready or
        // answered; a snooze until 09:00 brought it back with nothing changed. The session is then started as for a reply.
        var endsWait = waits && (step.NewComments.Count > 0 || step.MovedSilently);
        if (waits)
        {
            if (endsWait)
                ApplyIfChanged(Result.Success(Board.OthersAnswered(taskId,
                    step.NewComments.Count > 0 ? AnsweredLine(link, step.NewComments) : MovedLine(link, step), now())));
            else
            {
                if (step.ClosedReason.HasValue
                    && TaskBoard.OpenThreadsWithOthers(Board.Tasks.First(t => t.Id == taskId)).Count == 0
                    && Board.MarkDone(taskId, now(), Zone) is { IsSuccess: true } done)
                    Apply(done);
                return;
            }
        }
        var isDone = Board.Tasks.First(t => t.Id == taskId).Status == TaskStatus.Done;
        if (isDone && step.NewComments.Count == 0 && !step.ClosedReason.HasValue && !step.Reopened) return;
        // The other side finished (Deskbar task f1539add): said in the thread too, which is all a session STARTED for it
        // reads (review finding 1). Not on a Done task, where nothing is left to finish.
        var finishes = step.Finished && Board.Tasks.First(t => t.Id == taskId).Status != TaskStatus.Done;
        if (finishes) Note(taskId, TaskIssues.FinishedNote(link, step));
        // ReachesDone (review finding 1): a Done task still hears its issue, since the comment is remembered as seen now.
        // StartsNew (PR comment watch, spec "The flow" step 7): an asked, picked-up or filed thread's reply often comes
        // after its session ended, and a quiet nudge to a session that is not running is just missed, so the nudge asks
        // for a capped start of the session instead (read where nudges are delivered). A task's own pull request (Author)
        // does not: its comments are review remarks the session hears when it next runs, not a conversation it waits on.
        // Whole-branch review, Important 3: only a REPLY starts a session. A step that tells only a state change ("was
        // merged", "was closed", "was reopened") is news the session can hear when it next runs; starting a session for
        // it would spend a start on nothing to answer. A reply on a Done task still starts one (ReachesDone above).
        // THE OTHER SIDE FINISHED (Deskbar task f1539add, IssueStep.Finished): a Done comment, or the filed issue closed by
        // another login. Before this a bare close only wrote "was closed" and nudged a session that happened to run, so the
        // asker's task stayed in progress for ever (Lika's BackendAPITasks tasks). Now it starts a session as a reply does,
        // which reports the outcome and finishes the task, and carries the outcome (WatchNudge.Outcome) for CommentWaker
        // to hand the task to its user when no session can take it (FinishedWithoutSession). Not on a task already Done:
        // there the close is most likely its own session's last step, and nothing is left to finish.
        SendWatchNudge(new WatchNudge(taskId, (wasClosed ? TaskIssues.ReawakenedHint + "\n\n" : "") + TaskIssues.Nudge(link, step))
        {
            ReachesDone = true,
            // Deskbar-reports #138: a picked pull request withdrawn, or back out of draft, starts a session too, unlike a
            // bare close, because it changes what the task is asked to do: withdrawn, a question the session already put to
            // its user about the review must be taken back and the task shown as waiting for the author; out of draft, the
            // review is due again. A return by re-assignment alone does not: the inbox sees it as a new arrival and wakes
            // the task itself, and two wakes for one event would be paid twice. Never on a Done task (returned above).
            // Deskbar-reports #143: a pull request marked ready or asking for the user's review again starts one as leaving
            // draft after a withdrawal does (the review is due), and so does anything that ended a wait on others.
            StartsNew = step.Issue.Side != IssueSide.Author && (step.NewComments.Count > 0 || finishes || endsWait
                || ((step.Withdrew || step.ReturnedFromDraft || step.Readied || step.ReviewRequested) && !isDone)),
            Outcome = finishes ? TaskIssues.OutcomeLine(link, step) : null,
        });
    }

    // WHAT REOPENS A CLOSED TASK (Deskbar task b33b9d9f): on a thread GitHub still has open, something the other side said, or
    // a pull request marked ready or asking for the user's review. A thread closed by this look is finished: the usual
    // "Done from our side" comment and the close right after it bring nothing back. Nor does a push, a label or a bot.
    //
    // A comment the other side wrote just before the close counts too when no look had told it yet: the user closed the task
    // without having seen it. A comment under the user's own login counts only when written after the close, since writing
    // a last word on GitHub and then closing the task in Deskbar is one act, and must not bring the task straight back.
    //
    // THE FIRST LOOK AT A TASK AN OLDER BUILD CLOSED (TaskIssue.HeardClosed unset) mostly only learns where the thread stands,
    // or an update would bring back every task closed over the past months whose thread somebody wrote on since. A comment
    // of the last day (RecentAtUpdate) still counts, so a question asked while Deskbar was off for the update is not lost.
    static bool Reawakens(TaskItem closed, TaskIssue issue, IssueStep step, IssueFacts facts, string me, DateTimeOffset now) =>
        !facts.Closed
        && (issue.HeardClosed
            ? step.Readied || step.ReviewRequested || step.ReturnedFromDraft
                || step.NewComments.Any(c => !c.Login.Equals(me, StringComparison.OrdinalIgnoreCase) || c.Created is not { } at || at > InboxRules.ClosedAt(closed))
            : step.NewComments.Any(c => c.Created is { } at && at > InboxRules.ClosedAt(closed) && at > now - RecentAtUpdate));

    static readonly TimeSpan RecentAtUpdate = TimeSpan.FromDays(1);

    // The status line it comes back with. The usual lines promise that Claude picks it up; a task with no session to wake
    // says only what happened.
    static string ReawakenedLine(TaskItem closed, IssueLink link, IssueStep step) =>
        !TaskBoard.HasSessionToWake(closed) ? $"New on {link.Label} after you closed this"
        : step.NewComments.Count > 0 ? AnsweredLine(link, step.NewComments)
        : MovedLine(link, step);

    // THE OTHER SIDE FINISHED AND NO SESSION CAN TAKE IT (Deskbar task f1539add; CommentWaker calls it for a nudge carrying
    // WatchNudge.Outcome that it could not hand to a session: the task has none, none can be resumed and none could be
    // started). The task goes to its user, waiting on them, with the outcome as its status line and as the question, so
    // it shows in their list of things to look at instead of staying "in progress" with nobody working on it. Asked as
    // Deskbar (TaskComment.DeskbarAuthor), so the line goes into the thread too and wakes no session.
    //
    // NOT MARKED DONE (the decision on the task): a close can be "not planned", the asker may not agree it is finished,
    // and a task can hold more than this one thread; the user closes the task once they have read the outcome. A task
    // that is already Done, closed, or already waiting on the user (an open question of its own must not be replaced)
    // is left alone, and so is one already handed over with this outcome, settled or not (review finding 2: a kept nudge
    // is delivered again after a restart or a change of the task's sessions, and must not ask the same thing twice), and
    // one the user put on hold (review finding 7: the hold lives in the status line, which this would overwrite).
    public Result FinishedWithoutSession(Guid taskId, string outcome) =>
        Board.Tasks.TryFirst(t => t.Id == taskId)
            .ToResult($"No task with id {taskId}")
            .Ensure(t => t.IsOpen && t.Status is not (TaskStatus.Done or TaskStatus.WaitingOnYou), "The task is not one to hand over")
            .Ensure(t => !ReserveStop.IsHeld(t.StatusLine), "The task is on hold")
            .Ensure(t => !t.Comments.Any(c => c.Markdown.Contains(FinishedQuestion(outcome), StringComparison.Ordinal)), "The task was already handed over with this outcome")
            .Bind(_ => RewordStatusLine(taskId, outcome))
            .Bind(() => Ask(taskId, FinishedQuestion(outcome), TaskComment.DeskbarAuthor));

    /// <summary>The question a finished task is handed to its user with (FinishedWithoutSession).</summary>
    public static string FinishedQuestion(string outcome) =>
        $"{outcome}. No Claude session could start to wrap it up: read the thread, then close this task if nothing more is needed.";

    // COMMENTS A TASK'S OWN SESSIONS POSTED (task a0b3ec76, TaskIssues.FromOtherSide): per task and thread ("<task id:N>
    // <thread key>"), the ids of the comments its sessions posted with `gh issue comment` or `gh pr comment`, which the
    // PostToolUse hook read from the command's output (RemoteControl.PullRequestsOpened). An unmarked comment under this
    // machine's own login wakes the task's session unless it is one of these. Kept only until a look has passed them
    // (IssueLooked), so the set stays a handful of ids, and in memory only: the gap between the post and the next look
    // is a minute, and a restart inside it costs one wake of the session with its own comment, which it will recognise.
    // A comment one task's session posts is not posted by another task on the same thread: a business session and an
    // executor session on one PC under one login each hear the other's unmarked comments, which is the point.
    readonly Dictionary<string, HashSet<long>> posted = [];

    static string PostedKey(Guid taskId, IssueLink link) => $"{taskId:N} {link.Key}";

    /// <summary>
    /// The comments a session of this task just posted (task a0b3ec76): its own, never told back to it. Only those on a
    /// thread the task watches are kept (review finding 4), since no look would ever forget the others.
    /// </summary>
    public void CommentsPosted(Guid taskId, IReadOnlyList<PostedComment> comments) =>
        comments
            .Where(c => Board.Tasks.FirstOrDefault(t => t.Id == taskId)?.Issues.Any(i => i.Link.Key == c.Link.Key) == true)
            .ToList()
            .ForEach(c =>
        {
            var key = PostedKey(taskId, c.Link);
            if (!posted.TryGetValue(key, out var ids)) posted[key] = ids = [];
            ids.Add(c.Id);
            // Deskbar task ea466083: the task's session has now written on this thread, so its prompt line stops asking
            // for the opening comment on a colleague's issue (TaskIssue.Announced). Saved, unlike the ids above.
            ApplyIfChanged(Board.IssueAnnounced(taskId, c.Link));
        });

    // Drops the posted ids a look has passed (TaskIssues.Passed): Step only ever tells comments beyond its marks. Passed
    // names the ids themselves, since comments on lines of the code (task 384cf3ad) are numbered apart from comments.
    void ForgetPosted(string key, IReadOnlySet<long> passed)
    {
        if (!posted.TryGetValue(key, out var ids)) return;
        ids.RemoveWhere(passed.Contains);
        if (ids.Count == 0) posted.Remove(key);
    }

    // A deploy pull request for the task (task 1565789d, `task pr <url> --deploy`); one it already lists saves nothing.
    // REVIEW FINDING: a link moved over from the task's own pull requests whose end the session already heard (the minute
    // poll saw it merged or closed, or a settled question told it and marked it seen merged, SettleQuestion) is kept as
    // told at once, so the next poll does not tell the same merge a second time as a deploy merge.
    public Result AddDeployPullRequest(Guid id, PullRequestLink link)
    {
        // Or a settled question told it and recorded nothing (Deskbar-reports #217), which only toldBySettling remembers.
        var heard = toldBySettling.Contains((id, link.Key))
            || Board.Tasks.Any(t => t.Id == id && t.PullRequests.Any(p => p.Key == link.Key))
            && watch.Seen.TryGetValue(link.Key, out var seen) && seen != PullRequestState.Open;
        return ApplyIfChanged(Board.AddDeployPullRequest(id, link, now())
            .Map(board => heard ? board.DeployPullRequestsEnded(id, [link.Key]) : board));
    }

    /// <summary>
    /// The task's session cannot tell whether its change was deployed, and why (task 485ba96b, TaskBoard.MarkDeployUnknown).
    /// Tells no other session: nothing was deployed that they could wait on.
    /// </summary>
    public Result MarkDeployUnknown(Guid id, string reason) => ApplyIfChanged(Board.MarkDeployUnknown(id, reason, now()));

    // A deploy seen running (task 8470d176, phase 2: `task deployed` and "Mark deployed"); reporting it again saves and
    // pulses nothing (TaskBoard.MarkDeployed returns the same board).
    //
    // The report also reaches the sessions waiting on a deploy of the same repository (task 43765c61, DeployNotices):
    // each such task gets a Deskbar line in its thread and is announced on DeployNoticed, which the app's CommentWaker
    // hands to its Claude session on the roads a comment takes. Worked out here, where the report lands, against the
    // board before and after it and GitHub's answers (arrivals), so no poll and no stored state is needed.
    // A pull request a deploy report must not stamp (TaskBoard.MarkDeployed, Deskbar-reports #49): GitHub's last answer
    // says it closed without a merge, or that it is still open. OPEN counts only for the task's own pull requests, the
    // ones the running-change watch keeps asking about (RunningChanges.Watched), so that answer is fresh within a minute
    // or two. A deploy pull request's answer can be stale for the life of the process (DeployNotices, SHIPPED: the watch
    // stops asking once `task pr --deploy` moves it over), so for one only CLOSED, which is final, keeps it unstamped.
    // The same goes for a task that is no longer open: the watch asks only about open tasks, so an OPEN it heard before
    // the task closed may since have merged. And for a pull request whose last look failed, or any while gh cannot be
    // asked at all (unreachable, blind; review finding): a failed look keeps the old answer and the watch backs off for
    // 30 minutes after three, so during a REST outage an OPEN heard before it would refuse a deploy that really went out.
    // RunningChanges.StageOf reads a failed look as unknown for the same reason.
    bool Unmerged(TaskItem task, PullRequestLink link) =>
        arrivals.TryGetValue(link.Key, out var fact)
        && (fact.State == PullRequestState.Closed
            || (fact.State == PullRequestState.Open && task.IsOpen && !blind && !unreachable.Contains(link.Key)
                && RunningChanges.Watched(task).Any(w => w.Key == link.Key)));

    public Result MarkDeployed(Guid id, string note)
    {
        var before = Board;
        // The tasks this one's work fixes close with its deploy, in the same save (CloseFixed, Deskbar task 29187cc1).
        // Only when the report recorded something new: one that only settles a deploy hand-over must not say "stays open"
        // on every fixed task again (review finding).
        return ApplyIfChanged(Board.MarkDeployed(id, note, now(), Unmerged)
                .Map(marked => marked.Tasks.Single(t => t.Id == id).Deployed.Count == Board.Tasks.Single(t => t.Id == id).Deployed.Count
                    ? marked
                    : CloseFixed(marked, id, marked.FixesOf(id).Select(t => t.Id))))
            .Tap(() => Announce(before, id, arrivals));
    }

    // What a deploy report tells the rest of the board, after it is saved: the deploy recipe watch hears of every
    // repository it made deployed, and the waiting sessions get their DeployNotices. `facts` are GitHub's answers the
    // repositories are judged by (a recipe's match adds the pull requests its look confirmed merged).
    void Announce(TaskBoard before, Guid id, IReadOnlyDictionary<string, PullRequestArrival> facts)
    {
        var at = now();
        // A task with a live deploy recipe in a repository this report deployed is not noticed (DeployNotices.Waits);
        // its recipe is looked at on the watch's next tick instead, which wakes nobody (task 30a1e404).
        if (DeployNotices.Deployed(before, Board, id, facts, SelfChecked) is { Count: > 0 } deployed)
            deployReported.OnNext(new DeployReport(id, deployed));
        DeployNotices.NotToldRecently(DeployNotices.For(before, Board, id, facts, NeedsNoDeployReport), deployTold, at).ToList().ForEach(notice =>
        {
            deployTold = notice.Repositories.Aggregate(deployTold, (told, repository) => told.SetItem((notice.TaskId, repository), at));
            // The pull requests this deploy held are kept on the task, so no later report tells it about them again
            // (DeployNotices: TOLD ONCE PER PULL REQUEST, Deskbar task c5629563). Saved with the thread line just below.
            CommitIfChanged(Board.DeployNoticed(notice.TaskId, notice.Covered));
            Note(notice.TaskId, DeployNotices.ThreadLine(notice));
            deployNoticed.OnNext(notice);
        });
    }

    // When each task was last told about each repository's deploy (DeployNotices.Quiet). In memory only: a deploy
    // report needs the running Deskbar (it arrives through its pipe or its menu), so a restart loses nothing worth
    // keeping beyond, at worst, one repeated notice.
    ImmutableDictionary<(Guid Task, string Repository), DateTimeOffset> deployTold =
        ImmutableDictionary<(Guid Task, string Repository), DateTimeOffset>.Empty;

    // A pull request of the repository this build comes from: decided by the running build, never by a report.
    bool SelfChecked(PullRequestLink link) => runningBuild.HasValue && runningBuild.Value.Builds(link);

    // A pull request no session owes a deploy report for (Deskbar#1409): this build's own, decided by the running build, or
    // one in a merge-is-enough repository, whose merge ends the change (MergeIsEnough). What the deploy waits, notices and
    // a recipe's "still to deploy" leave out. The deploy report's own reach (DeployNotices.Deployed, in Announce) keeps
    // SelfChecked alone, so a report that does name such a pull request still hints the recipe watch as before.
    bool NeedsNoDeployReport(PullRequestLink link) => SelfChecked(link) || MergeIsEnough.Covers(MergeIsEnoughRepos(), link);

    /// <summary>
    /// The merge-is-enough repositories (AppState.MergeIsEnoughRepos, Deskbar#1409), read fresh on every use. The app sets
    /// it once at start to read state.json's setting; tests and a copy with no settings leave it empty.
    /// </summary>
    public Func<IReadOnlyList<string>> MergeIsEnoughRepos { get; set; } = () => [];

    /// <summary>The merge-is-enough repositories the task works in (MergeIsEnough.Of), for the texts that tell its session.</summary>
    public IReadOnlyList<string> MergeIsEnoughOf(TaskItem task, Maybe<string> folderRepo = default) =>
        MergeIsEnough.Of(task, MergeIsEnoughRepos(), folderRepo);

    /// <summary>
    /// <see cref="MergeIsEnoughOf(TaskItem, Maybe{string})"/> with the repository of <paramref name="folder"/>, a session's
    /// folder, read only when some repository has the switch and the folder's drive answers (InboxPlacement.Reachable): a
    /// hook waits on this, and a dead network drive would hold it for many seconds.
    /// </summary>
    public IReadOnlyList<string> MergeIsEnoughOf(TaskItem task, string folder) =>
        MergeIsEnoughRepos().Count == 0 ? []
        : MergeIsEnoughOf(task, FolderRepo(folder));

    /// <summary>
    /// Whether the task's whole change ends at its merge (MergeIsEnough.EndsAtMerge), with <paramref name="folder"/>'s
    /// repository as above: what refuses a `task ask --deploy` on it (report #128, task c10f6305).
    /// </summary>
    public bool EndsAtMerge(TaskItem task, string folder) =>
        MergeIsEnoughRepos() is { Count: > 0 } repos && MergeIsEnough.EndsAtMerge(task, repos, FolderRepo(folder));

    // The folder's origin, read only when its drive answers (see MergeIsEnoughOf above): a hook waits on this.
    static Maybe<string> FolderRepo(string folder) =>
        InboxPlacement.Reachable(folder) ? GitOrigin.OfFolder(folder) : Maybe<string>.None;

    readonly Subject<DeployNotice> deployNoticed = new();

    /// <summary>A waiting task told about a deploy another task reported (MarkDeployed), after its thread line is saved.</summary>
    public IObservable<DeployNotice> DeployNoticed => deployNoticed;

    /// <summary>
    /// Whether the noticed task still waits on a deploy of one of the notice's repositories (DeployNotices.WaitingOn): the
    /// app's CommentWaker asks just before delivery, so a notice that waited in its queue is dropped once moot.
    /// </summary>
    public bool StillWaitsOnDeploy(DeployNotice notice) =>
        Board.Tasks.FirstOrDefault(t => t.Id == notice.TaskId) is { } task
        && DeployNotices.WaitingOn(task, notice.Repositories, arrivals, NeedsNoDeployReport).Count > 0;

    /// <summary>The note "Mark deployed" on a line's menu records (TaskService.MarkDeployed).</summary>
    public const string MarkedByHand = "Marked deployed by hand";

    // DEPLOY RECIPES (Deskbar task 30a1e404, DeployRecipe.cs and DeployRecipes.cs; spec
    // docs/superpowers/specs/2026-11-29-deploy-recipes-design.md). A session hands Deskbar the page its app reports its
    // commit on, and DeployRecipeWatch checks the deploy every 5 minutes with no session. What happens here is the
    // board's half, with this service's clock and ids.
    //
    // NO WAKES WHILE A RECIPE IS LIVE. The point of a recipe is that its session costs nothing while the deploy is awaited,
    // so no road that wakes a session may lead to it: DeployWaits and StalledTasks leave the task out, DeployNotices does
    // not notice it (DeployReported tells the watch instead), a question Deskbar settles on it by a merge or the running
    // build sends no watch nudge (SettleQuestion, SettleRunning; a close, or a merge no task records, is told all the same,
    // since the recipe cannot act on it), and the thread lines below are Deskbar's own, which are
    // never announced on Commented. A match settles a deploy hand-over on the board (TaskBoard.RecipeDeployed) and, once
    // the recipe is no longer live, wakes the session ONCE to finish the task (Deskbar-reports #131, RecipeMatchedNow).

    /// <summary>
    /// The task's deploy is checked by Deskbar from now on (`task deploy-check`): the recipe is checked by
    /// DeployRecipes.Make against the task and the running build, put on the task (replacing any earlier one) and told in
    /// the thread. A refusal changes nothing. <paramref name="commits"/> are the `--commit`s the pages must hold too
    /// (Deskbar-reports #144).
    /// </summary>
    public Result SetDeployRecipe(Guid id, IReadOnlyList<string> urls, Maybe<string> repository, IReadOnlyList<string>? commits = null) =>
        Board.Tasks.TryFirst(t => t.Id == id).ToResult($"No task with id {id}")
            .Bind(task => DeployRecipes.Make(task, urls, repository, commits ?? [], runningBuild, now()))
            .Bind(recipe => Apply(Board.SetDeployRecipe(id, recipe, DeployRecipes.SetLine(recipe), recipe.SetAt, makeId())));

    /// <summary>
    /// The live recipe handed over at <paramref name="setAt"/> matched (DeployRecipeWatch), confirming the pull requests
    /// <paramref name="confirmed"/> (PullRequestLink.Key) running. Only those are reported deployed, with the evidence
    /// (TaskBoard.RecipeDeployed), and the deploy notices and the recipe watch's hint go out for their repository alone
    /// (review finding: MarkDeployed would stamp every unreported pull request of the task, in every repository). The task
    /// is finished, its deploy hand-over settled and the task marked done, only when its open question is a deploy
    /// hand-over or there is none (DeployRecipes.FinishesOnMatch) AND no merged pull request of it in any repository is
    /// still unreported after that (DeployRecipes.Unreported); otherwise the deploys and the thread line are all that
    /// change. A finished Claude task is not marked done here: its session is woken once to finish it (Deskbar-reports
    /// #131), since its description may hold a step after the deploy; a task with no session is marked done. A recipe that is no longer that live one changes nothing. A finished task's status
    /// line becomes what the pages showed (DeployRecipes.LiveLine, <paramref name="shown"/>), so a line that said it waits
    /// on the redeploy does not outlive the redeploy (Deskbar task c8383208).
    /// </summary>
    public void RecipeMatched(Guid id, DateTimeOffset setAt, string evidence, IReadOnlyList<string> confirmed,
        IReadOnlyList<string>? shown = null) =>
        Automatically("when the deploy check found it running", () => RecipeMatchedNow(id, setAt, evidence, confirmed, shown ?? []));

    void RecipeMatchedNow(Guid id, DateTimeOffset setAt, string evidence, IReadOnlyList<string> confirmed, IReadOnlyList<string> shown)
    {
        if (Board.Tasks.FirstOrDefault(t => t.Id == id) is not { IsOpen: true, HasLiveRecipe: true } task || task.DeployRecipe.Value.SetAt != setAt) return;
        var before = Board;
        var at = now();
        // GitHub's answers with the look's own: a confirmed pull request is merged, whatever the minute watch has heard.
        var facts = arrivals.ToImmutableDictionary().SetItems(confirmed.Select(key => KeyValuePair.Create(key, new PullRequestArrival(PullRequestState.Merged, false))));
        var stamped = Board.RecipeDeployed(id, confirmed, evidence, settle: false, at);
        var waiting = DeployRecipes.Unreported(stamped.Tasks.Single(t => t.Id == id), facts, NeedsNoDeployReport);
        // An evergreen task (Deskbar task 8e5b3ab2) is never finished by a match: the match is recorded on its thread, and its
        // session is not woken to run a task done it may not run.
        var finish = DeployRecipes.FinishesOnMatch(task) && waiting.Count == 0 && !task.Evergreen;
        // THE SESSION FINISHES THE TASK, NOT DESKBAR (Deskbar-reports #131). A match used to mark the task done itself, so a
        // step its description puts after the deploy and before done (answer the reporter, close their thread) never ran:
        // nothing woke the session. A Claude task's session is now woken once to finish it (DeployRecipes.FinishNudge); only
        // a task with no session at all is still marked done here, and so is a helper (review finding): CommentWaker drops
        // every message but its user's to a helper, so the nudge would vanish and the helper never finish.
        var wakes = finish && task.IsClaudes && !task.IsHelper;
        trace?.Invoke($"deploy recipes: {Line(Board, id)} matched: {evidence}");
        var recorded = Board.RecipeDeployed(id, confirmed, evidence, finish, at)
            .RecipeMatched(id, setAt, evidence, DeployRecipes.MatchedLine(evidence, finish, waiting, wakes), at, makeId());
        // The session's own line ("waits for the portal redeploy") is out of date the moment the page holds the merge, but
        // only a FINISHED task's line is replaced (review finding): an unfinished one may hold a line Deskbar reads as state
        // (a hold, a carry-on, a queued start) or one explaining the plain question it still waits on.
        var matched = finish ? recorded.RewordStatusLine(id, DeployRecipes.LiveLine(shown, waiting)).GetValueOrDefault(recorded) : recorded;
        // A recipe's match is a deploy report too: the tasks this one fixes close with it (CloseFixed, Deskbar task 29187cc1).
        Commit(CloseFixed(matched, id, matched.FixesOf(id).Select(t => t.Id)));
        Announce(before, id, facts);
        if (wakes) SettledByDeskbar(id);
        // The wake rides the watch's quiet road (CommentWaker), after the match is saved, so the recipe is no longer live and
        // NO WAKES above does not hold it. StartsNew: a session that ended while Deskbar checked is started again, since the
        // task waits on it to finish. Outcome: with no session to resume or start, the task goes to the user with what the
        // pages showed (FinishedWithoutSession) instead of sitting in progress for ever.
        if (wakes)
            watchNudges.OnNext(new WatchNudge(id, DeployRecipes.FinishNudge(evidence))
            {
                StartsNew = true,
                Outcome = DeployRecipes.LiveLine(shown, waiting),
                // A watch nudge leaves no thread line, and a session started anew reads only the thread: the line its
                // start writes carries what to do (review finding), not the issue watch's "for the reply on GitHub".
                StartedNewLine = DeployRecipes.StartedNewLine(evidence),
            });
        else if (finish) MarkDone(id).TapError(e => trace?.Invoke($"deploy recipes: {Line(Board, id)} could not be marked done: {e}"));
    }

    /// <summary>
    /// Deskbar stopped checking the live recipe handed over at <paramref name="setAt"/> (DeployRecipeWatch), for
    /// <paramref name="reason"/>: the recipe is marked Dropped with a thread line saying why, which `task show` returns, and
    /// the task waits on a deploy check again (DeployWaits). A recipe that is no longer that live one changes nothing.
    /// </summary>
    public void RecipeDropped(Guid id, DateTimeOffset setAt, string reason)
    {
        if (Board.Tasks.FirstOrDefault(t => t.Id == id) is not { IsOpen: true, HasLiveRecipe: true } task || task.DeployRecipe.Value.SetAt != setAt) return;
        trace?.Invoke($"deploy recipes: dropped the recipe of {Line(Board, id)}: {reason}");
        CommitIfChanged(Board.RecipeDropped(id, setAt, reason, DeployRecipes.DroppedLine(task.DeployRecipe.Value, reason), now(), makeId()));
    }

    // Whether the task has a live deploy recipe now: no watch nudge may wake its session (see NO WAKES above).
    bool RecipeLive(Guid id) => Board.Tasks.Any(t => t.Id == id && t.HasLiveRecipe);

    // A QUESTION DESKBAR SETTLED BY ITSELF HOLDS "CLOSE WHEN FINISHED" UNTIL THE TURN IT WAKES (Deskbar task 9995a18c,
    // review findings). The mark now outlives a question ("it shouldn't close if there's still a question"), and Deskbar
    // settles some questions with no turn of the session behind it: a merged pull request (SettleQuestion), the running
    // build (SettleRunning), a deploy check's match (RecipeMatchedNow). Each then wakes the session for its next step
    // (release, deploy, done), and until that turn runs the work is not finished. Without this hold, the end of a turn
    // that was already running when the merge landed, or the poll's safety net (ClaudeSessions.FinishedCloseTick), would
    // close the task and stop Claude before that step. Kept in memory only, like turnsStarted: a restart forgets it, and
    // the task then closes as it did before.
    ImmutableDictionary<Guid, DateTimeOffset> settledByDeskbar = ImmutableDictionary<Guid, DateTimeOffset>.Empty;

    void SettledByDeskbar(Guid id) => ImmutableInterlocked.Update(ref settledByDeskbar, map => map.SetItem(id, now()));

    /// <summary>
    /// Whether a question Deskbar settled by itself still waits for the turn it wakes (see settledByDeskbar): no live
    /// session of the task has started a turn since. Unbounded while the task's deploy check is live, since its match is
    /// what wakes the session; otherwise for <see cref="TaskItem.UnreadWaitLimit"/>, as an unread comment holds, so a wake
    /// that never turns into a turn cannot keep a marked task out of view for good.
    /// </summary>
    public bool AwaitsDeskbarWake(TaskItem task) =>
        settledByDeskbar.TryGetValue(task.Id, out var at)
        && !task.Sessions.Any(s => s.IsLive && turnsStarted.TryGetValue(s.Id, out var started) && started > at)
        && (task.HasLiveRecipe || now() - at < TaskItem.UnreadWaitLimit);

    readonly Subject<DeployReport> deployReported = new();

    /// <summary>
    /// A deploy report that made repositories deployed (DeployNotices.Deployed), after it is saved: DeployRecipeWatch looks
    /// at the live recipes of those repositories on its next tick (DeployRecipes.Hinted).
    /// </summary>
    public IObservable<DeployReport> DeployReported => deployReported;

    // A parent with an unfinished subtask is refused its Done (Deskbar task a23a93e4, SubtaskWait), and is marked as waiting
    // for its subtasks with the waiting line as its status line (TaskBoard.WaitForSubtasks), so Petre sees why it is still
    // in progress and neither StalledTasks nor the Stop hook's parked nudge wakes its quiet session. The refusal is still
    // the answer, so the session reads what is left and that it will be woken.
    public Result MarkDone(Guid id) =>
        Board.MarkDone(id, now(), Zone) is var done && done.IsFailure && SubtaskWait.HoldsDone(Board, id)
            ? Apply(Board.WaitForSubtasks(id, now())).Bind(() => Result.Failure(done.Error))
            : Apply(done);

    // A SESSION'S `task waiting` (Deskbar task 99d102ec, Deskbar-reports #137; TaskBoard.WaitOnOthers has the rules). The
    // task becomes Waiting on others with the session's words as its status line, and a Deskbar line names the threads it
    // waits on and what ends the wait, for the user reading the task and for a session started on it later. The line is
    // heard as the session's answer, as a status line is (statusLinesHeard), so StalledTasks does not ask it again.
    public Result WaitOnOthers(Guid id, string line) =>
        Apply(Board.WaitOnOthers(id, line, now()))
            .Tap(() => ImmutableInterlocked.Update(ref statusLinesHeard, heard => heard.SetItem(id, now())))
            .Tap(() => Note(id, WaitingNote(Board.Tasks.First(t => t.Id == id))));

    /// <summary>
    /// The status line of a task waiting on others whose other side has just answered (TaskBoard.OthersAnswered): who
    /// wrote, on which thread, until the session the nudge wakes writes its own.
    /// </summary>
    public static string AnsweredLine(IssueLink link, IReadOnlyList<IssueComment> comments) =>
        $"{string.Join(", ", comments.Select(c => c.Login).Distinct(StringComparer.OrdinalIgnoreCase))} answered on {link.Label}; Claude picks it up next.";

    /// <summary>
    /// The status line when the other side moved on a pull request without a comment and that ended a wait on others
    /// (Deskbar-reports #143, IssueStep.MovedSilently): what it did, then that Claude picks it up.
    /// </summary>
    public static string MovedLine(IssueLink link, IssueStep step) =>
        $"{link.Label} {(step.Readied || step.ReturnedFromDraft ? "is ready for review" : step.ReviewRequested ? "asks for your review" : step.Returned ? "is assigned to you again" : "has new commits")}; Claude picks it up next.";

    /// <summary>
    /// Deskbar's line when a task starts waiting on others: the threads it waits on, as links, and what ends the wait.
    /// </summary>
    public static string WaitingNote(TaskItem task) =>
        $"Waiting on others: {string.Join(", ", TaskBoard.OpenThreadsWithOthers(task).Select(i => $"[{i.Link.Label}]({i.Link.Url})"))}. "
        + "A comment from the other side brings it back to in progress and wakes its session, and so does a pull request being marked ready, asking for your review or getting new commits; the thread closing makes it done.";

    // `stoppingClaude`: past the refusal for a task Claude is still working on (TaskBoard.Close, task 37cd7081), for
    // "Stop Claude and close", which stops the sessions right after. `anyway`: past the refusal for a task that is not
    // finished (task 579f2e4c), for "Close anyway". Whether its work is merged comes from what GitHub said (Merged).
    public Result Close(Guid id, bool stoppingClaude = false, bool anyway = false) =>
        Apply(Board.Close(id, now(), stoppingClaude, anyway, Merged));

    /// <summary>
    /// Whether a plain close of the task is refused because it is not finished (TaskBoard.Unfinished, task 579f2e4c), with
    /// what GitHub said about its pull requests: the bar's and the window's ticks ask this before they close.
    /// </summary>
    //
    // A PARENT WITH AN OPEN SUBTASK IS REFUSED FOR THAT FIRST (TaskBoard.Close checks subtasks before anything else), so
    // it is not "refused because it is not finished": the tick must report "Close its open subtask first", not offer
    // "Close anyway", which the board would refuse in turn. Found on main, where the subtask refusal (task 452487b4) and
    // this rule merged the same morning and a waiting parent's tick opened the menu instead of naming its subtask.
    // Since task a718f630 only the subtasks a close would not carry along count here (TaskBoard.CloseHeldBy).
    public bool Unfinished(TaskItem task) => Board.CloseHeldByCount(task.Id) == 0 && TaskBoard.Unfinished(task, Merged(task));

    /// <summary>
    /// Whether the task's work is merged, for the close refusal (TaskBoard.Close, task 579f2e4c): it recorded at least one
    /// pull request, and every one that was not closed unmerged is merged by GitHub's word, or (none known) was reported
    /// deployed. One still open, or one the watch has not answered yet and nobody reported, is not merged.
    /// </summary>
    //
    // From the same answers the merged ring reads (RunningChanges), but not through DeliveryOf: that leaves a task back
    // from Done unmarked so an old pull request does not draw a disc on new work, and here an old merged pull request on a
    // reopened task still counts. The cost is one close on one tick that might have asked; the refusal is a guard against
    // a slip, not a lock. Unknown (gh missing, offline) is not merged, so on such a machine the tick asks: "Close anyway"
    // is one click further, where a guess the other way would let the slip through.
    public bool Merged(TaskItem task)
    {
        var shipped = RunningChanges.Watched(task)
            .Where(l => !(arrivals.TryGetValue(l.Key, out var fact) && fact.State == PullRequestState.Closed))
            .ToArray();
        return shipped.Length > 0 && shipped.All(l => arrivals.TryGetValue(l.Key, out var fact)
            ? fact.State == PullRequestState.Merged
            : task.Deployed.Any(d => d.Key == l.Key));
    }

    /// <summary>
    /// Whether an open task's work is finished as the machine-busy hold reads it (Deskbar task c200edf4, BusyPause's
    /// FINISHED TASKS): Done, or its work merged (Merged). What is left then is the wrap-up, which the busy machine does
    /// not hold. A task reopened for new work on top of a merged pull request reads as finished until its new pull request
    /// is recorded, as Merged reads it for the close refusal; the cost is one spell's builds not told to wait.
    /// </summary>
    public bool Finished(Guid id) =>
        Board.Tasks.FirstOrDefault(t => t.Id == id) is { IsOpen: true } task && (task.Status == TaskStatus.Done || Merged(task));

    public Result Reopen(Guid id) => Apply(Board.Reopen(id, now(), Zone));

    public Result SetStatus(Guid id, TaskStatus status) => Apply(Board.SetStatus(id, status, now(), Zone));

    // Ruling 57: Petre's hand-over from the tasks window or `task assign`; the same assignee saves and pulses nothing.
    public Result Assign(Guid id, Assignee assignee) => ApplyIfChanged(Board.Assign(id, assignee, now()));

    // `task subtask --no-start` (Deskbar task 54139aa1): pickup leaves the subtask for a start by hand.
    public Result LeaveForStartByHand(Guid id) => ApplyIfChanged(Board.LeaveForStartByHand(id));

    public Result Rename(Guid id, string title) => Apply(Board.Rename(id, title, now()));

    // Ruling 58: Petre's description and his own comments. The same text saves and pulses nothing.
    // Absolute picture paths a session or the manager wrote are stored relative again (CompactImages, task 98f5441f).
    public Result Describe(Guid id, string markdown) => ApplyIfChanged(Board.Describe(id, CompactImages(markdown), now()));

    // `task brief`: the session's context and decisions for the task's issue; the same text saves and pulses nothing.
    public Result SetBrief(Guid id, string text) => ApplyIfChanged(Board.SetBrief(id, text, now()));

    // TaskIssueWriter: what it last wrote to the task's own issue. No UpdatedAt, no thread line (TaskBoard.BriefingWritten);
    // the same record saves and pulses nothing.
    public Result BriefingWritten(Guid id, BriefingSync sync) => ApplyIfChanged(Board.BriefingWritten(id, sync));

    public Result EditComment(Guid commentId, string markdown) => ApplyIfChanged(Board.EditComment(commentId, CompactImages(markdown), now()));

    // Ruling 62: a session settles its own comment (bySession), Petre any (null). The state it has saves and pulses nothing.
    public Result SettleComment(Guid commentId, bool settle, string? bySession = null) => ApplyIfChanged(Board.SettleComment(commentId, settle, bySession, now()));

    public Result MoveTo(Guid id, Maybe<Guid> workspace) => Apply(Board.MoveTo(id, workspace, now()));

    /// <summary>
    /// The sort-out session hands its task off (`task hand-off`, TaskBoard.HandOff): moved to <paramref name="workspace"/>,
    /// the SortingOut flag cleared and the session detached, in one save. The task as it is now, or the board's refusal
    /// with nothing saved. Starting the repo session is the caller's next step (RemoteControl's hand-off arm).
    /// <paramref name="inSortOutFolder"/> tells the sort-out folder (TaskSessionCommands.SortOutFolder): only a session
    /// started there may hand off (TaskBoard.HandingOff).
    /// </summary>
    public Result<TaskItem> HandOff(string sessionId, Func<string, bool> inSortOutFolder, Guid workspace) =>
        // The task is named before the change (TaskBoard.HandingOff, the one HandOff acts on): once handed off, the session
        // is no longer live on it, so the session could not find it afterwards.
        Board.HandingOff(sessionId, inSortOutFolder)
            .Bind(task => Board.HandOff(sessionId, inSortOutFolder, workspace, now()).Tap(Commit).Map(board => board.Tasks.First(t => t.Id == task.Id)));

    /// <summary>
    /// The misfiled-task sweep (Deskbar tasks bfa53bb3 and 19b09bce): makes every move MisfiledTasks finds, each with a
    /// Deskbar line in the task's own chat saying from where and why, and "Move back to …" and "Keep it here" under it.
    /// Written straight onto the board, not through <see cref="Comment"/>, so no session is told of it: the task's work
    /// goes on as it was, only filed elsewhere. Nothing is saved when there is nothing to move, which is every sweep but
    /// the rare one that finds a task.
    /// </summary>
    // All of one sweep's moves are one change and one save (review finding 4 of bfa53bb3): the first sweep after this
    // shipped carries out every offer still unanswered at once, and a save and redraw per move would stall the UI thread.
    // A move the board refuses (the user moved the task between the look and the move) is skipped, not fatal: the others
    // still land, and the refused one is not found again once the task is where the user put it or marked.
    public Result MoveMisfiled(IReadOnlyList<WorkspaceHome> workspaces) =>
        MisfiledTasks.Moves(Board, workspaces) is { Count: > 0 } moves
            ? Apply(Result.Success(moves.Aggregate(Board, (board, move) =>
                board.MoveMisfiled(move, now(), makeId()).GetValueOrDefault(board))))
            : Result.Success();

    /// <summary>
    /// The user's answer to the line under a move (TaskComment.OffersMove): <paramref name="move"/> moves the task to the
    /// workspace the line names, called <paramref name="toName"/> in the line that records it; otherwise it stays where it
    /// is. The line names where the task came from when Deskbar has already moved it (TaskComment.MovedHere, "Move back
    /// to …"), or where it should go on an older build's offer ("Move to …"). Either way the line is settled, so its
    /// buttons go, and a settled Deskbar line under it says what was decided. "Keep it here" needs nothing more:
    /// TaskItem.MoveOffered already keeps the sweep from moving it again. Refused for a line already answered (a second
    /// page, a stale click), which then changes nothing.
    /// </summary>
    public Result AnswerMoveOffer(Guid commentId, bool move, string toName) =>
        Board.OpenMoveOffer(commentId).Bind(open =>
        {
            var at = now();
            var noteId = makeId();
            var back = open.Task.Comments.Any(c => c.Id == commentId && c.MovedHere);
            // Its subtasks move with it (review finding 1): they took its workspace only because they were made under it,
            // and they are never moved on their own. TaskBoard.MoveTo takes them, closed ones too (Deskbar task 1afff19c).
            return Apply((move
                    ? Board.MoveTo(open.Task.Id, open.To, at)
                    : Result.Success(Board))
                .Bind(board => board.SettleComment(commentId, true, null, at))
                .Bind(board => board.Comment(open.Task.Id, TaskComment.DeskbarAuthor,
                    move ? back ? $"Moved back to **{toName}**." : $"Moved to **{toName}**." : "Kept in this workspace.", at, noteId))
                .Bind(board => board.SettleComment(noteId, true, TaskComment.DeskbarAuthor, at)));
        });

    // A deleted task takes its pictures with it (closing keeps them: a closed task can be reopened). The board's delete
    // comes first, so a refused delete removes no files; a folder that cannot be removed (a viewer holding a file open)
    // is traced and left, and the delete still stands, because a stray folder is harmless and a task that will not
    // delete is not. The board frees the task's subtasks (subtasks spec), stamped now.
    public Result Delete(Guid id)
    {
        var gone = Board.Tasks.TryFirst(t => t.Id == id);
        return Apply(Board.Delete(id, now())).Tap(() => DeleteImages(id)).Tap(() => gone.Tap(RememberDeleted));
    }

    // A DELETED TASK'S SESSION GOES ON (Deskbar-reports #181, #183, #184). Deleting a task does not stop its session, and the
    // keeper then finds a live session no task knows and makes a task for it (Adopt), about two minutes later. That is a new
    // id under the session: the old one answered "No task with id" to the session, to its pull requests' links and to the
    // triage's suggestions already sent, and the new task's keep-warm seal was not the one in the session's briefing, so it
    // ignored every real round as a forgery. So the deleted task is remembered for each session that was on it, and the
    // next task made for that session takes its place (TaskBoard.InPlaceOf). Not for a session that had moved on to another
    // task before the delete, nor for one that joins another after it (ForgetDeleted): that work is not this one. A task the
    // session was on BEFORE the deleted one does not count, so being known to the board is no test here.
    // IN MEMORY ONLY: the task was deleted for good, so nothing of it goes back to disk but its id on the new task. A
    // restart between the delete and the adoption loses the link, and the session gets a task with an id of its own.
    ImmutableDictionary<string, TaskItem> deletedUnder = ImmutableDictionary<string, TaskItem>.Empty;

    void RememberDeleted(TaskItem gone)
    {
        var orphans = gone.Sessions.Where(s => !s.Moved).Select(s => s.Id).Distinct().ToArray();
        if (orphans.Length == 0) return;
        deletedUnder = deletedUnder.SetItems(orphans.Select(session => KeyValuePair.Create(session, gone)));
        // The one trace of a task that vanished under its session: the reports above had to be worked out without it.
        trace?.Invoke($"tasks: {gone.Id.ToString()[..8]} \"{gone.Title}\" was deleted under session {string.Join(", ", orphans)}");
    }

    void ForgetDeleted(string sessionId) => deletedUnder = deletedUnder.Remove(sessionId);

    // A task just made for the session, in place of the one deleted under it, if there was one.
    (TaskBoard Board, TaskItem Task) InPlaceOfDeleted((TaskBoard Board, TaskItem Task) made, string sessionId)
    {
        if (!deletedUnder.TryGetValue(sessionId, out var gone)) return made;
        deletedUnder = deletedUnder.Remove(sessionId);
        trace?.Invoke($"tasks: {made.Task.Id.ToString()[..8]} takes the place of deleted {gone.Id.ToString()[..8]} for session {sessionId}");
        return made.Board.InPlaceOf(made.Task, gone);
    }

    // Snoozing (task 6da8d7eb, TaskBoard.Snooze): the same time again, or waking a task that is awake, saves nothing.
    public Result Snooze(Guid id, DateTimeOffset until) => ApplyIfChanged(Board.Snooze(id, until, now()));

    public Result Wake(Guid id) => ApplyIfChanged(Board.Wake(id, now()));

    // Pinned to the top of the Inbox (task be98c892, TaskBoard.PinOnTop): pinning a pinned task saves nothing.
    public Result PinOnTop(Guid id, bool on) => ApplyIfChanged(Board.PinOnTop(id, on, now()));

    // A priority task (Deskbar task 861bbb5a, TaskBoard.SetPriority): its session runs past the queue's holds.
    public Result SetPriority(Guid id, bool on) => ApplyIfChanged(Board.SetPriority(id, on, now()));

    // A task's own workspace (Deskbar task 683b662c, TaskBoard.SetOwnWorkspace), recorded or cleared.
    public Result SetOwnWorkspace(Guid id, Maybe<Guid> workspace) => ApplyIfChanged(Board.SetOwnWorkspace(id, workspace));

    // The bar line's "own workspace" offer hidden for the task (Deskbar task 683b662c, TaskBoard.HideOwnWorkspaceOffer).
    public Result HideOwnWorkspaceOffer(Guid id) => ApplyIfChanged(Board.HideOwnWorkspaceOffer(id));

    // Evergreen (Deskbar task 8e5b3ab2, TaskBoard.SetEvergreen): the page's "Evergreen" checkbox, the line menu's item and
    // `task evergreen id on|off`. A Done task marked evergreen goes back In progress.
    public Result SetEvergreen(Guid id, bool on) => ApplyIfChanged(Board.SetEvergreen(id, on, now(), Zone));

    /// <summary>
    /// Petre opened the task's page (Deskbar task acca670c): its Opened time, which orders the Recent tab. Saved QUIETLY,
    /// without the Changed pulse: the caller (TasksBoard.OpenPage, ShowTask, OpenWindow) is in the middle of drawing that
    /// very open, and the pulse's inline Refresh was one redraw too many. Before the open had its thread expanded it closed
    /// the page again; after it, it drew the page's chat twice over and lost its scroll place (CI on Deskbar #1494). The
    /// caller's own redraw shows the new order; a window opened outside the panel shows it at the next pulse.
    /// </summary>
    public Result Opened(Guid id) => Board.Opened(id, now()).Tap(board =>
    {
        if (ReferenceEquals(board, Board)) return;
        Board = board;
        var saved = store.Save(Board);
        if (saved.IsFailure) trace?.Invoke($"tasks: save failed: {saved.Error}");
    });

    // Where the task's sessions start (server-first placement PR 3, TaskBoard.SetStartOn): a machine, a label, "here", or none.
    public Result SetStartOn(Guid id, Maybe<string> on) => ApplyIfChanged(Board.SetStartOn(id, on));

    // CLOSE WHEN FINISHED (Deskbar task 4283d685; TaskItem.CloseWhenFinished, TaskBoard.FinishedTurn). `turnRunning`: whether
    // a turn of the task's session runs now, which only the app knows (its hooks' and the session list's word). Pressed
    // while none runs, there is no turn end to wait for, so the task is settled at once, as the end of a turn would.
    // Stamped as his: he asked for the close, and the status log should say so rather than naming a hook or Deskbar.
    //
    // NOR WHILE A COMMENT OF HIS WAITS TO BE READ (Deskbar task 8a32d629). The button now shows on an idle task too, and
    // the natural moment to press it is right after sending the last message ("i want to close the task when it is done"),
    // before the session has taken it into a turn. Closing then would drop the very request he wanted finished, so a
    // comment still Held or Sent (TaskItem.CommentWaitsForClaude) counts as work under way: the task is marked and waits
    // for the turn that reads it.
    //
    // NOR WHILE THE TASK ASKS HIM SOMETHING (Deskbar task 9995a18c, "clicking close when done does nothing", on a task
    // whose merge ask waited for him). Settling then dropped the mark at once, since a task that asks is kept, not closed
    // (TaskBoard.SettledClose), so the press changed nothing he could see. Its work is not finished, it waits for his
    // answer: the mark stays, the button reads Keep open, his answer keeps it (TaskBoard.Comment), and the end of the turn
    // that answer starts closes the task.
    public Result SetCloseWhenFinished(Guid id, bool on, bool turnRunning) =>
        ApplyIfChanged(Board.SetCloseWhenFinished(id, on))
            .Tap(() =>
            {
                if (on && !turnRunning && !Board.Tasks.Any(t => t.Id == id && (t.CommentWaitsForClaude(now()) || t.AsksYou)))
                    AsHis(() => CommitIfChanged(Board.FinishedNow(id, now(), makeId(), Merged)));
            });

    /// <summary>
    /// Whether Deskbar itself asked the session to stop for now (the machine-busy pause, the usage reserve), so a turn it
    /// ends is not the end of its work and "Close when finished" waits for the turn after (TaskBoard.FinishedTurn). The app
    /// sets it once at start; tests and a copy with no sessions leave it false.
    /// </summary>
    public Func<string, bool> TurnPaused { private get; set; } = _ => false;

    /// <summary>
    /// Settles a marked task now (TaskBoard.FinishedNow): the app's poll, for a task whose turn is over and that nothing holds
    /// (ClaudeSessions.FinishedCloseTick). Saves only when something changed.
    /// </summary>
    public void SettleFinishedClose(Guid id) => AsHis(() => CommitIfChanged(Board.FinishedNow(id, now(), makeId(), Merged)));

    // The close a finished turn makes is his: he pressed the button. Outranks the hook's cause the Stop runs under.
    void AsHis(Action act)
    {
        using var cause = Because(new StatusCause(StatusActor.You) { Why = "Close when finished" });
        act();
    }

    // Recurring tasks (spec 2026-11-26-recurring-tasks-design.md, task 0b78269e): the board's rules, with this service's
    // clock and zone. A change that leaves the board as it was saves and pulses nothing.
    public Result SetRepeat(Guid id, TaskRepeat repeat) => ApplyIfChanged(Board.SetRepeat(id, repeat, now(), Zone));

    public Result ClearRepeat(Guid id) => ApplyIfChanged(Board.ClearRepeat(id, now()));

    public Result RunStarted(Guid id) => ApplyIfChanged(Board.RunStarted(id, now(), Zone));

    public Result Rescheduled(Guid id) => ApplyIfChanged(Board.Rescheduled(id, now(), Zone));

    /// <summary>
    /// Ends every snooze whose time has come (TaskBoard.WakeDue). The app calls it on a timer; nearly always nothing is
    /// due, and then it saves and pulses nothing.
    /// </summary>
    public void WakeDue()
    {
        var at = now();
        // Remembered before the board forgets it: TaskBoard.WakeDue clears SnoozedUntil (see snoozesEnded).
        snoozesEnded = snoozesEnded.SetItems(Board.Tasks
            .Where(t => t.SnoozedUntil.HasValue && t.SnoozedUntil.Value <= at)
            .Select(t => KeyValuePair.Create(t.Id, (End: t.SnoozedUntil.Value, Woken: at))));
        Automatically("when its snooze ran out", () => CommitIfChanged(Board.WakeDue(at)));
    }

    /// <summary>
    /// A project sweep's sleeps and wakes put on the board (Deskbar task c6dc34b6, ProjectSnoozes.Sweep, TaskBoard.SleepProjects).
    /// Run by the app's snooze sweep and right after each change to a project's snooze; nearly always nothing changes,
    /// and then it saves and pulses nothing.
    /// </summary>
    public void RemarkProjectSleepers(IReadOnlyList<TaskProject> projects) =>
        // TaskBoard.RemarkProjectSleepers: marks naming a project id that is gone move to the workspace's project now.
        Automatically("with its project's snooze", () => CommitIfChanged(Board.RemarkProjectSleepers(TaskProjects.ProjectOf(projects),
            projects.Select(p => p.Id).ToHashSet())));

    public void SleepProjects(IReadOnlyList<ProjectSleep> sleeps, IReadOnlyList<Guid> wakes) =>
        Automatically("with its project's snooze", () => CommitIfChanged(Board.SleepProjects(sleeps, wakes, now())));

    /// <summary>
    /// What the recurring-task sweep should do now (RecurringRuns.Plan; task 0b78269e). Read only: the caller supplies the
    /// two machine questions (what the last run is doing, does the folder exist) and applies what comes back, so this
    /// saves and pulses nothing.
    /// </summary>
    public IReadOnlyList<RunDecision> DueRuns(Func<TaskItem, RunPresence> presence, Func<string, bool> folderExists,
        Func<Guid, bool>? byUser = null) =>
        RecurringRuns.Plan(Board, now(), presence, folderExists, byUser);

    /// <summary>The clock this service stamps changes with, for a caller that works out a snooze's end from it.</summary>
    public DateTimeOffset Now => now();

    // WHETHER A DONE TASK'S CHANGE RUNS HERE YET (task 8470d176; the rules are in RunningChanges). What GitHub said about
    // the recorded pull requests lives here rather than on the board: it is a fact about THIS running build, not about
    // the task, so it is never saved (a restart into a newer build must ask again) and it never touches tasks.json.
    // RunningChangeWatch writes it (Arrived); the bar and the tasks panel read it per line (DeliveryOf) when they draw,
    // and they redraw on Changed, which Arrived pulses only when an answer changed. Worked out on every read rather
    // than kept per task, so a task that turns Done, or gains a pull request, is right at its next drawing with nothing
    // to recompute.
    Maybe<RunningBuild> runningBuild = Maybe<RunningBuild>.None;
    IReadOnlyDictionary<string, PullRequestArrival> arrivals = ImmutableDictionary<string, PullRequestArrival>.Empty;
    // The pull requests whose last look failed (task 8db4c78e): their tasks keep the full disc, where one still to be
    // asked draws the Checking ring (RunningChanges' header).
    ImmutableHashSet<string> unreachable = ImmutableHashSet<string>.Empty;
    // Whether the watch's last look failed for everything it asked: a machine that cannot ask GitHub (RunningChanges.Of).
    bool blind;

    /// <summary>Where a task's change stands against the running build (RunningChanges.Of); None until the watch has spoken.</summary>
    public TaskDelivery DeliveryOf(TaskItem task) =>
        runningBuild.Map(build => RunningChanges.Of(task, build, arrivals, unreachable, blind,
            // A merged pull request of a merge-is-enough repository runs as far as the ring cares (Deskbar#1409).
            MergeIsEnoughRepos() is { Count: > 0 } enough ? link => MergeIsEnough.Covers(enough, link) : null))
            .GetValueOrDefault(TaskDelivery.None);

    /// <summary>
    /// What Deskbar's GitHub watch last heard about one pull request (arrivals), or none when it has not heard of it
    /// (not asked yet, or every look failed). `task overview` prints it on each task's line (task c82d2d6c).
    /// </summary>
    public Maybe<PullRequestState> StateOf(PullRequestLink link) =>
        arrivals.TryGetValue(link.Key, out var arrival) ? arrival.State : Maybe<PullRequestState>.None;

    // Whether the signed-in gh user may push to (and so merge in) each repository, keyed by PullRequestLink.Repository
    // (task 4d890f8c, MergePermissions). Written by RunningChangeWatch, once per repository per run; in memory only, as
    // arrivals are, so a restart asks again. Read by rule 1 (PullRequestWatch, `task ask`) and rule 2 (Stalled); no view
    // draws it, so a change pulses nothing.
    ImmutableDictionary<string, bool> pushable = ImmutableDictionary<string, bool>.Empty;

    /// <summary>
    /// Whether GitHub says the user can merge in <paramref name="link"/>'s repository (task 4d890f8c): none until
    /// RunningChangeWatch has asked. Only a known false changes anything (MergePermissions).
    /// </summary>
    public Maybe<bool> CanMerge(PullRequestLink link) =>
        pushable.TryGetValue(link.Repository, out var push) ? push : Maybe<bool>.None;

    /// <summary>What GitHub said about the user's push access to <paramref name="link"/>'s repository (RunningChangeWatch).</summary>
    public void Permitted(PullRequestLink link, bool push) => pushable = pushable.SetItem(link.Repository, push);

    /// <summary>
    /// Whether "Mark deployed" belongs on the task's menu (task 8470d176, phase 2): its change is merged but not running
    /// (DeliveryStage.Merged), and at least one of its recorded pull requests is outside this build's repository and not
    /// reported yet, the only kind a report can fill. A Deskbar change waits for the running build, which no report
    /// overrides (RunningChanges' header), so the item would do nothing on one. False until the watch has spoken.
    /// </summary>
    public bool CanMarkDeployed(TaskItem task) =>
        runningBuild.HasValue
        // Unchecked too (task 485ba96b): the session could not tell, so the user's "Mark deployed" is how it gets known.
        && DeliveryOf(task).Stage is DeliveryStage.Merged or DeliveryStage.Unchecked
        // Not one in a merge-is-enough repository (Deskbar#1409): its merge already counts, so a report would change nothing.
        && task.PullRequests.Any(p => !NeedsNoDeployReport(p) && task.Deployed.All(d => d.Key != p.Key)
            // Merged by GitHub's word: an unreported one closed without a merge would be stamped and change nothing.
            && arrivals.TryGetValue(p.Key, out var arrival) && arrival.State == PullRequestState.Merged);

    /// <summary>
    /// What GitHub said about the recorded pull requests against <paramref name="build"/>, keyed by
    /// PullRequestLink.Key: the whole set known so far, replacing the last, with the keys whose last look failed
    /// (<paramref name="failed"/>, none when not given), and whether the last look failed for everything it asked
    /// (<paramref name="cannotAsk"/>). Pulses Changed only when something differs, so an unchanged look redraws nothing.
    /// </summary>
    public void Arrived(RunningBuild build, IReadOnlyDictionary<string, PullRequestArrival> facts, IEnumerable<string>? failed = null,
        bool cannotAsk = false)
    {
        var failing = (failed ?? []).ToImmutableHashSet();
        var same = runningBuild.HasValue && runningBuild.Value == build
            && facts.Count == arrivals.Count
            && facts.All(f => arrivals.TryGetValue(f.Key, out var known) && known == f.Value)
            && failing.SetEquals(unreachable)
            && cannotAsk == blind;
        // Fixed tasks whose hold has cleared close now (SweepFixed, Deskbar task 29187cc1), on every look, changed or not.
        SweepFixed();
        if (same) return;
        // When this build was first heard of (task fa22a198, RunningQuestions): the running-change watch starts with the
        // app and the build is fixed for the life of the process, so this is when Deskbar started, give or take a moment.
        // A question asked before it can have been about installing this very build.
        if (!runningBuild.HasValue || runningBuild.Value != build) runningSince = now();
        runningBuild = build;
        arrivals = facts.ToImmutableDictionary();
        unreachable = failing;
        blind = cannotAsk;
        changed.OnNext(Unit.Default);
        // The answer that fills a tick can also settle an "update Deskbar" question (task fa22a198): a change that now runs
        // in this Deskbar was the thing the user was asked to install.
        SettleRunningQuestions();
        // A merged pull request's body can name the other tasks it fixes (FixLinks, Deskbar task 29187cc1).
        LinkClaimedFixes(arrivals);
    }

    // The questions the running build answers, settled (RunningQuestions). Nothing before the build is known: Arrived
    // tells it, and until then no question can be checked against it.
    void SettleRunningQuestions()
    {
        if (runningBuild.HasNoValue) return;
        RunningQuestions.Settlements(Board, runningBuild.Value, arrivals, runningSince).ToList().ForEach(SettleRunning);
    }

    // When the running build was first heard of (Arrived); a question asked before it may be settled by it.
    DateTimeOffset runningSince;

    /// <summary>
    /// Deskbar settles a question the running build answers (RunningQuestions, task fa22a198): the thread says which
    /// version carries which pull requests, and the session is woken through the watch's nudges to report the deploy and
    /// finish. Saves and pulses only when the task still waited on that very question (TaskBoard.SettleQuestion).
    /// </summary>
    void SettleRunning(RunningSettlement settlement)
    {
        var settled = Board.SettleQuestion(settlement.TaskId, settlement.Question, settlement.Note, now(), makeId());
        if (ReferenceEquals(settled, Board)) return;
        trace?.Invoke($"running changes: settled the question of task {settlement.TaskId}: {settlement.Note}");
        Commit(settled);
        SettledByDeskbar(settlement.TaskId);
        // After the commit, as SettleQuestion does: the session reads a board that already shows the question settled.
        // Not while Deskbar checks the task's deploy itself (task 30a1e404, NO WAKES above): the recipe finishes it.
        if (!RecipeLive(settlement.TaskId)) watchNudges.OnNext(new WatchNudge(settlement.TaskId, settlement.Wake));
    }

    /// <summary>Makes a task a subtask of another, or (none) a plain task again (TaskBoard.SetParent).</summary>
    public Result SetParent(Guid id, Maybe<Guid> parent) => ApplyIfChanged(Board.SetParent(id, parent, now()));

    /// <summary>
    /// Makes a task a batch, or a plain parent again (TaskItem.Batch, TaskBoard.SetBatch, Deskbar task efab8102): made one,
    /// its subtasks' sessions stand down for its own session.
    /// </summary>
    public Result SetBatch(Guid id, bool on) => ApplyIfChanged(Board.SetBatch(id, on, now()));

    // Task links (docs/superpowers/specs/2026-11-25-task-links-design.md). A link that is already there, or one already
    // gone, saves and pulses nothing.

    /// <summary>
    /// Closes a task as a duplicate of another (TaskBoard.MarkDuplicate). `stoppingClaude` is the session's own form: the
    /// session asking is the one working, and it is done.
    /// </summary>
    // `lines`: whether the close is said in both chats (WithDuplicateLines). The triage passes false, as it writes its own
    // pair of lines with its reason (TaskTriage.NoteOnTask, NoteOnTarget), and two pairs would say the same thing twice.
    public Result MarkDuplicate(Guid id, Guid of, bool stoppingClaude = false, bool lines = true) =>
        ApplyIfChanged(Board.MarkDuplicate(id, of, now(), stoppingClaude).Map(marked => !lines || ReferenceEquals(marked, Board) ? marked : WithDuplicateLines(marked, id)))
            .Tap(() => { if (stoppingClaude) TellTheBuilder(id); });

    // THE CLOSE IS SAID IN BOTH CHATS (Deskbar task 3c6918f0, Petre on a duplicate's page: "those duplicates aren't
    // mentioned or showing on the issues, should be"). The links block sat only at the very top of each chat, out of sight
    // on a long one, and a reopen drops the link (TaskBoard.Unduplicated), so nothing on either page kept that the close had
    // happened. Now the close writes a Deskbar line into each chat, at the moment it happens and in the same save:
    // "Closed as a duplicate of <original>" on the duplicate, "<duplicate> was folded into this task" on the original, each
    // title a link that opens the other task (TaskLink.Web, which the chat opens in that task's own window, TasksBoard.OpenLink). The lines
    // are history, so a later reopen leaves them. Deskbar's author: an event line in the chat, no Edit, and a comment no
    // session is woken by. Only for a change: marking a task that already is a duplicate of the same original writes
    // nothing (MarkDuplicate returns the same board). The original is read back from the closed task, since MarkDuplicate
    // follows a chain of duplicates to the task that is not one. Should a line be refused, the close still stands without it.
    TaskBoard WithDuplicateLines(TaskBoard marked, Guid id)
    {
        var at = now();
        var lined = marked.Find(id.ToString()).Bind(folded => folded.DuplicateOf.ToResult("No original").Bind(of => marked.Find(of.ToString())
            .Bind(original => marked.Comment(folded.Id, TaskComment.DeskbarAuthor, $"Closed as a duplicate of {LinkTo(original)}", at, makeId())
                .Bind(board => board.Comment(original.Id, TaskComment.DeskbarAuthor, $"{LinkTo(folded)} was folded into this task", at, makeId())))));
        return lined.IsSuccess ? lined.Value : marked;
    }

    // A task as a markdown link in a chat line: its title's first line, with the brackets a link's text cannot hold
    // (MarkdownBlocks reads text up to the first "]") turned round ones, and its web address behind it.
    public static string LinkTo(TaskItem task) =>
        $"[{task.Title.Split('\n')[0].Trim().Replace('[', '(').Replace(']', ')')}]({TaskLink.Web(task.Id)})";

    // A NEW TASK FOLDED INTO WORK STILL BEING BUILT (Deskbar task c82d2d6c, design
    // docs/superpowers/specs/2026-11-28-fold-into-design.md, approach B; Petre: "add the new task to that one to avoid
    // overtesting and many small prs"). A session that closes its own task as a duplicate of a task another session is
    // still building has, in effect, handed that session more work, and nothing else would tell it: a duplicate is read
    // from the links block only at a session's start. So the original's session gets the duplicate's brief as a watch
    // nudge (quiet, on a comment's roads: inbox while it runs, a resume while it does not).
    // Only the session's own form does this (`stoppingClaude`): Petre's menu and `task duplicate` are his filing, and he
    // can say what he wants in a comment. And only while the original is being built: In progress, with a session, not a
    // recurring task between runs (a nudge there would start an unscheduled run, CommentWake's FreshRun). A task that
    // waits on Petre is left alone on purpose: he may be testing its pull request, and a nudge would have its session
    // push more commits under him. A backlog task he took over is not woken with work either (review of this change).
    // A duplicate of finished work stays what it always was, a close with a link. The original is read back from the
    // closed task, because MarkDuplicate follows a chain of duplicates to the task that is not one.
    void TellTheBuilder(Guid duplicate) =>
        Board.Tasks.TryFirst(t => t.Id == duplicate)
            .Bind(folded => folded.DuplicateOf.Bind(of => Board.Tasks.TryFirst(t => t.Id == of))
                .Where(original => original.Status == TaskStatus.InProgress && original.IsClaudes && !original.IsBetweenRuns)
                .Map(original => new WatchNudge(original.Id, SessionBriefing.FoldedIn(folded, ExpandImages))))
            .Tap(SendWatchNudge);

    // THE TRIAGE OF NEW TASKS (TaskTriage's header, Deskbar task d425527d). Added announces each task a change created,
    // after it is saved; the app's ClaudeSessions runs the triage call for the ones TaskTriage.Wanted takes and hands the
    // answer to ApplyTriage. What was done is kept IN MEMORY ONLY (Triaged), a day's worth at most, for the manager's next
    // wake (ManagerWakes reads it as it reads RedRuns): a restart loses only what the manager had not been told yet.
    readonly Subject<Guid> added = new();
    IReadOnlyList<TriageDecision> triaged = [];

    /// <summary>Each task a change created, announced after the change is saved (the board's load announces none).</summary>
    public IObservable<Guid> Added => added;

    /// <summary>What the triage of new tasks did lately, a day old at most, the newest 50 (ManagerWakes reads it).</summary>
    public IReadOnlyList<TriageDecision> Triaged => triaged;

    /// <summary>
    /// Applies a triage's answer to the task it was asked about, re-checked against the board as it is NOW (the call
    /// took seconds, and the user or a session may have moved either task meanwhile):
    ///   * nothing when the answer is "none", or either task is gone, the new task is finished or closed, the other is a
    ///     closed duplicate, or the new task got a parent;
    ///   * the other task is finished: whatever the verdict, the two are only linked as related;
    ///   * a session joined the task meanwhile: the answer goes to that session as a suggestion and nothing changes;
    ///   * a duplicate: the task is closed as one (its words reach the other task's session while that task is being
    ///     built, as a session's own `task duplicate-of` does);
    ///   * a subtask: the task is put under the other (a related link instead when the other is itself a subtask, since
    ///     subtasks go one level deep), and the other task's session, if it is building, is told;
    ///   * related: the two are linked.
    /// Each change leaves a Deskbar line in both chats (none in a finished task's). The decision is returned and kept for the manager.
    /// </summary>
    // `seen`: the task's UpdatedAt when the prompt was built. A task changed since (a description typed in, a flag set)
    // was judged on what it no longer says, so the answer is dropped (TaskTriage, "IT WAITS FOR THE TASK TO SETTLE").
    public Maybe<TriageDecision> ApplyTriage(Guid taskId, TriageVerdict verdict, DateTimeOffset? seen = null)
    {
        var task = Board.Tasks.TryFirst(t => t.Id == taskId);
        var target = verdict.Target.Bind(id => Board.Tasks.TryFirst(t => t.Id == id));
        if (verdict.Kind == TriageKind.None || task.HasNoValue || target.HasNoValue) return Maybe<TriageDecision>.None;
        var fresh = task.Value;
        var other = target.Value;
        // A finished target is fine (TaskTriage, "TASKS FINISHED LATELY ARE SHOWN TOO"): it can take a link, nothing more.
        if (other.Id == fresh.Id || (!TaskTriage.CanTake(other) && !TaskTriage.IsFinished(other)) || !fresh.IsOpen || fresh.Status == TaskStatus.Done
            || fresh.ParentId.HasValue || fresh.DuplicateOf.HasValue
            // A session's join makes the task Claude's and moves UpdatedAt, but that case is not dropped: its session gets
            // the answer as a suggestion below. Without a session, a task handed to Claude or changed since is dropped.
            || (!fresh.IsClaudes && (!fresh.Assignee.IsMe || (seen is { } at && fresh.UpdatedAt != at))))
        {
            trace?.Invoke($"tasks: the triage's answer for {Line(Board, fresh.Id)} is no longer applicable, dropped");
            return Maybe<TriageDecision>.None;
        }

        // A subtask goes one level deep (TaskBoard.SetParent): under a task that is a subtask itself it becomes a link. And
        // a task that has had sessions but is not being built now gets a link, never the new task's words, which nobody
        // would read (TaskTriage, "A TASK BEING WAITED ON IS LINKED, NOT FOLDED").
        // A finished task only ever takes a link (TaskTriage, "TASKS FINISHED LATELY ARE SHOWN TOO"): the prompt says so,
        // and this holds should the answer say otherwise, or should an open target have been finished while the call ran.
        var kind = verdict.Kind switch
        {
            TriageKind.Duplicate or TriageKind.Subtask when !TaskTriage.CanTake(other) => TriageKind.Related,
            TriageKind.Subtask when other.ParentId.HasValue => TriageKind.Related,
            TriageKind.Duplicate or TriageKind.Subtask when other.IsClaudes && !Building(other) => TriageKind.Related,
            // A task the user pinned while its triage ran only takes a link (Deskbar task 5fb35a17): a duplicate would
            // close it and a subtask would fold it under a parent, both taking it away from the top of his Inbox.
            TriageKind.Duplicate or TriageKind.Subtask when Board.Tasks.Any(t => t.Id == fresh.Id && t.PinnedOnTop) => TriageKind.Related,
            var k => k,
        };
        // Already related, either way: nothing to do, no lines, nothing for the manager.
        if (kind == TriageKind.Related && Board.RelatedOf(fresh.Id).Any(t => t.Id == other.Id)) return Maybe<TriageDecision>.None;

        if (fresh.IsClaudes)
        {
            trace?.Invoke($"tasks: a session joined {Line(Board, fresh.Id)} during its triage, the answer goes to it as a suggestion");
            SendWatchNudge(new WatchNudge(fresh.Id, TaskTriage.Suggestion(fresh, other, verdict with { Kind = kind })));
            return Keep(new TriageDecision(fresh.Id, kind, other.Id, verdict.Reason, Applied: false, now()));
        }

        var applied = kind switch
        {
            TriageKind.Duplicate => MarkDuplicate(fresh.Id, other.Id, lines: false).Tap(() => TellTheBuilderOfTriage(fresh.Id)),
            TriageKind.Subtask => SetParent(fresh.Id, Maybe.From(other.Id)).Tap(() => TellTheParent(fresh, other, verdict.Reason)),
            _ => Relate(fresh.Id, other.Id, quiet: true),
        };
        if (applied.IsFailure)
        {
            trace?.Invoke($"tasks: the triage's {kind} for {Line(Board, fresh.Id)} was refused: {applied.Error}");
            return Maybe<TriageDecision>.None;
        }
        trace?.Invoke($"tasks: the triage made {Line(Board, fresh.Id)} {TaskTriage.Phrase(kind)} {Line(Board, other.Id)}");
        Note(fresh.Id, TaskTriage.NoteOnTask(kind, other, verdict.Reason));
        // No line in a finished task's chat: the link shows on its page anyway, and a new comment would only stir a task
        // the user has put away (TaskTriage, "TASKS FINISHED LATELY ARE SHOWN TOO").
        if (TaskTriage.CanTake(other)) Note(other.Id, TaskTriage.NoteOnTarget(kind, fresh, verdict.Reason));
        return Keep(new TriageDecision(fresh.Id, kind, other.Id, verdict.Reason, Applied: true, now()));
    }

    // Keeps a decision for the manager: a day's worth at most, the newest 50 (as RedRuns).
    Maybe<TriageDecision> Keep(TriageDecision decision)
    {
        var since = now() - TimeSpan.FromDays(1);
        triaged = [.. triaged.Append(decision).Where(d => d.At > since).TakeLast(50)];
        return decision;
    }

    // TellTheBuilder's twin for a duplicate the triage closed: the same rules (only a task being built is told), with the
    // text saying who closed it.
    void TellTheBuilderOfTriage(Guid duplicate) =>
        Board.Tasks.TryFirst(t => t.Id == duplicate)
            .Bind(folded => folded.DuplicateOf.Bind(of => Board.Tasks.TryFirst(t => t.Id == of))
                .Where(Building)
                .Map(original => new WatchNudge(original.Id, SessionBriefing.FoldedIn(folded, ExpandImages, byTriage: true))))
            .Tap(SendWatchNudge);

    // A parent being built is told it has a new subtask, since that subtask now holds its done (SubtaskWait).
    void TellTheParent(TaskItem subtask, TaskItem parent, string reason)
    {
        if (Building(parent)) SendWatchNudge(new WatchNudge(parent.Id, TaskTriage.SubtaskAdded(subtask, reason, parent.Batch)));
    }

    // Being built: TellTheBuilder's rule (In progress, with a session, not a recurring task between runs).
    static bool Building(TaskItem task) => task.Status == TaskStatus.InProgress && task.IsClaudes && !task.IsBetweenRuns;

    // A RELATED LINK REACHES BOTH TASKS (Deskbar-reports #158). Task B's session ran `task relate A`, the manager posted
    // its overlap note on B only, and A's session, waiting 30 hours on the user's answer, was woken by that answer with no
    // word of B or B's open pull request. It built the same feature a second time. So a link that is new now:
    //   * writes a Deskbar line into BOTH chats, each naming the other task as a link (RelatedLines). The lines are the
    //     record a waiting session's next wake reads back (RelatedSince), and a Deskbar line wakes no session itself;
    //   * tells each task being built (Building) that did not make the link itself at once, by a watch nudge with the
    //     other task's title, status and pull requests (SessionBriefing.RelatedLinked). A task that waits on the user is
    //     not woken (as TellTheBuilder leaves one alone: he may be testing its pull request); its next wake carries the
    //     news instead (CommentWaker, SessionBriefing.Commented's `related`).
    // `actor`: the task whose own session made the link (`task relate` in a session), which needs no telling. None for
    // the user's menu and the remote `task relate <id> <other>` (the user or the manager), where both sides are told.
    // `quiet`: the triage, which writes its own pair of lines with its reason (TaskTriage.NoteOnTask, NoteOnTarget).
    public Result Relate(Guid id, Guid other, Maybe<Guid> actor = default, bool quiet = false)
    {
        var before = Board;
        return ApplyIfChanged(Board.Relate(id, other, now()).Map(related => quiet || ReferenceEquals(related, before) ? related : RelatedLines(related, id, other)))
            .Tap(() =>
            {
                if (quiet || ReferenceEquals(Board, before)) return;
                TellRelated(id, other, actor);
                TellRelated(other, id, actor);
            });
    }

    // The pair of lines a new related link writes, in one save with the link (as WithDuplicateLines). Should a line be
    // refused, the link still stands without it.
    TaskBoard RelatedLines(TaskBoard related, Guid id, Guid other)
    {
        var at = now();
        var lined = related.Find(id.ToString()).Bind(a => related.Find(other.ToString())
            .Bind(b => related.Comment(a.Id, TaskComment.DeskbarAuthor, $"{RelatedLineOpening}{LinkTo(b)}", at, makeId())
                .Bind(board => board.Comment(b.Id, TaskComment.DeskbarAuthor, $"{RelatedLineOpening}{LinkTo(a)}", at, makeId()))));
        return lined.IsSuccess ? lined.Value : related;
    }

    /// <summary>How a new related link's line opens in each task's chat; the other task's link follows it.</summary>
    public const string RelatedLineOpening = "Linked as related to ";

    // Tells `task`'s session of its new related task `other`, when `task` is being built and its own session did not make
    // the link.
    void TellRelated(Guid task, Guid other, Maybe<Guid> actor)
    {
        if (actor.HasValue && actor.Value == task) return;
        Board.Tasks.TryFirst(t => t.Id == task).Where(Building)
            .Bind(t => Board.Tasks.TryFirst(o => o.Id == other).Map(o => new WatchNudge(t.Id, SessionBriefing.RelatedLinked(o))))
            .Tap(SendWatchNudge);
    }

    /// <summary>
    /// The tasks linked to this one as related since its session's last turn (Deskbar-reports #158), for the wake a
    /// comment or an answer gives a session that has been waiting: each related task whose related line (RelatedLines,
    /// or the triage's note, both naming it by its link) Deskbar wrote into this task's chat after the session last
    /// wrote, set its status line or asked. Empty when there are none.
    /// </summary>
    // "The session's last turn" is the newest of: when one of the task's sessions last started a turn (turnsStarted, kept
    // in memory only), its sessions' own comments, the status changes a session made, and when it began waiting on the
    // user. The saved ones stand in after a restart has emptied turnsStarted. A session that has done none of these is
    // shown every related line in the chat, which is what a fresh reader of the thread would see. A task with no session
    // of its own (a batch's subtask, whose comments go to the batch's session) lists nothing: it has no turn to measure
    // from, and every comment would list every link again (review of this change).
    public IReadOnlyList<TaskItem> RelatedSince(Guid id) =>
        Board.Tasks.TryFirst(t => t.Id == id).Map(task =>
        {
            if (task.Sessions.Count == 0) return (IReadOnlyList<TaskItem>)[];
            var sessions = task.Sessions.Select(s => s.Id).ToHashSet();
            var since = task.Sessions.SelectMany(s => turnsStarted.TryGetValue(s.Id, out var started) ? [started] : Array.Empty<DateTimeOffset>())
                .Concat(task.Comments.Where(c => c.SessionId.HasValue && sessions.Contains(c.SessionId.Value)).Select(c => c.At))
                .Concat(task.StatusLog.Where(s => s.Session.HasValue).Select(s => s.At))
                .Concat(task.WaitingSince.ToList())
                .DefaultIfEmpty(DateTimeOffset.MinValue).Max();
            var lines = task.Comments.Where(c => c.ByDeskbar && c.At > since).Select(c => c.Markdown).ToArray();
            return (IReadOnlyList<TaskItem>)Board.RelatedOf(id).Where(r => lines.Any(l => l.Contains(TaskLink.Web(r.Id), StringComparison.Ordinal)
                // The triage's notes name the other task by its short id in brackets (TaskTriage.NoteOnTask, NoteOnTarget).
                || l.Contains($"({r.Id.ToString()[..8]})", StringComparison.Ordinal))).ToArray();
        }).GetValueOrDefault([]);

    public Result Unrelate(Guid id, Guid other) => ApplyIfChanged(Board.Unrelate(id, other, now()));

    // --- fixed by (Deskbar task 29187cc1) -----------------------------------------------------------------------------
    //
    // Petre, on a task another task's pull request had fixed, which sat open with no sign of it: "if this is fixed, it
    // should have been closed too" and "it needs to be linked at the top so i can see the task that fixed it. both tasks
    // should mention eachother". Three roads make the link (TaskItem.FixedBy): a session's `task fixes` or `task fixed-by`,
    // Petre's "Fixed by…", and a merged pull request whose body lists the task on a "Fixes" line (LinkClaimedFixes). Each
    // writes a line into BOTH chats, as a duplicate's close does, and both pages draw a band at the top (the panel's
    // FixedByBand and FixesBand). Once the fixer is reported deployed, each task it fixes inherits the report and closes
    // (CloseFixed), or says in its chat why it stays open.

    /// <summary>
    /// Records that <paramref name="by"/>'s work fixes <paramref name="id"/> (TaskBoard.MarkFixedBy), with a line in each
    /// chat. When the fixer is already reported deployed, the fixed task closes at once (CloseFixed): a link made after
    /// the deploy, by a session that noticed late or by the body of a pull request merged and deployed before Deskbar
    /// looked, must not leave it open waiting for a report that already came.
    /// </summary>
    public Result MarkFixedBy(Guid id, Guid by) =>
        ApplyIfChanged(Board.MarkFixedBy(id, by, now()).Map(marked => ReferenceEquals(marked, Board) ? marked : CloseFixed(WithFixLines(marked, id, by), by, [id])));

    /// <summary>Removes the fixed-by link from <paramref name="id"/> (TaskBoard.UnmarkFixedBy). The chat lines stay: they are history.</summary>
    public Result UnmarkFixedBy(Guid id) => ApplyIfChanged(Board.UnmarkFixedBy(id, now()));

    // "Fixed by <fixer>" on the fixed task, "Fixes <fixed>" on the fixer: Deskbar's author, so no session is woken, and in
    // the same save as the link. A line that cannot be written leaves the link standing without it.
    TaskBoard WithFixLines(TaskBoard marked, Guid id, Guid by)
    {
        var at = now();
        var lined = marked.Find(id.ToString()).Bind(fixedTask => marked.Find(by.ToString())
            .Bind(fixer => marked.Comment(fixedTask.Id, TaskComment.DeskbarAuthor, $"Fixed by {LinkTo(fixer)}", at, makeId())
                .Bind(board => board.Comment(fixer.Id, TaskComment.DeskbarAuthor, $"Fixes {LinkTo(fixedTask)}", at, makeId()))));
        return lined.IsSuccess ? lined.Value : marked;
    }

    // WHEN THE FIXER IS DEPLOYED, THE FIXED TASKS CLOSE (the task's third point; Petre: "if this is fixed, it should have
    // been closed too"). Each open task in `fixedIds` that names `fixerId` inherits the fixer's deploy reports (the same
    // evidence, TaskBoard.InheritDeploy) and closes, with a line saying so. It stays open, with a line saying why and no
    // report, when it still has work of its own: a question to Petre, a pull request of its own not reported deployed yet,
    // Claude working on it, or anything else Close refuses (an open subtask). Close is asked `anyway`: the deploy is the
    // proof the work is finished, which is what the not-finished refusal guards against.
    //
    // THE FIXER COUNTS AS DEPLOYED only when every pull request of its own is reported deployed, leaving out one GitHub
    // says was closed without a merge (FixerDeployed). Review finding: "any deploy report" closed a task the moment a
    // newer pull request of the fixer claimed it, citing an older pull request's deploy, before the fix itself ran.
    //
    // ONCE ONLY, BOTH WAYS. A task that already carries this fixer's "Closed:" line is never closed again: Petre reopened
    // it, so the fix did not hold, and Deskbar must not undo his reopen. A "stays open" line is written once per fixer and
    // reason, so repeated reports and the minute sweep (SweepFixed) never stack them. `quiet` (the sweep) writes no stays-
    // open line at all: it only closes what is now free to close.
    // Returns the board as it stands after every fixed task is dealt with.
    TaskBoard CloseFixed(TaskBoard board, Guid fixerId, IEnumerable<Guid> fixedIds, bool quiet = false)
    {
        var at = now();
        if (board.Tasks.TryFirst(t => t.Id == fixerId) is not { HasValue: true } found || !FixerDeployed(found.Value)) return board;
        var fixer = found.Value;
        var evidence = fixer.Deployed[^1].Note;
        TaskBoard Said(TaskBoard current, Guid fixedId, string reason) =>
            quiet || current.Tasks.Single(t => t.Id == fixedId).Comments.Any(c => c.ByDeskbar && Says(c.Markdown, "The fix in ", fixer, StaysOpenRest(evidence, reason)))
                ? current
                : current.Comment(fixedId, TaskComment.DeskbarAuthor, StaysOpenLine(fixer, evidence, reason), at, makeId()).GetValueOrDefault(current);
        return fixedIds.Aggregate(board, (current, fixedId) =>
            current.Tasks.TryFirst(t => t.Id == fixedId && t.IsOpen && t.FixedBy == fixerId) is not { HasValue: true } open
            || open.Value.Comments.Any(c => c.ByDeskbar && Says(c.Markdown, "Closed: the fix in ", fixer))
                ? current
                : StaysOpenBecause(open.Value) is { } reason
                    ? Said(current, fixedId, reason)
                    : current.InheritDeploy(fixedId, fixer.Deployed, at)
                        .Bind(inherited => inherited.Close(fixedId, at, anyway: true))
                        .Bind(closed => closed.Comment(fixedId, TaskComment.DeskbarAuthor, $"Closed: the fix in {LinkTo(fixer)} is deployed ({evidence})", at, makeId()))
                        .Match(closed => closed, refusal => Said(current, fixedId, refusal)));
    }

    static string StaysOpenLine(TaskItem fixer, string evidence, string reason) =>
        $"The fix in {LinkTo(fixer)}{StaysOpenRest(evidence, reason)}";

    static string StaysOpenRest(string evidence, string reason) => $" is deployed ({evidence}), but this task stays open: {reason}";

    // Whether a line Deskbar wrote is "<opening><link to this task><rest...>". The task is told by its id in the link and
    // never by its title: a renamed fixer (its session renames it, and NameThreadTitles renamed every "GH-12 ..." one at
    // once) must still be recognised, or a task Petre reopened would be closed again. LinkTo leaves no "]" in the title, so
    // the first "](" is where the address starts.
    static bool Says(string line, string opening, TaskItem task, string rest = "") =>
        line.StartsWith(opening + "[", StringComparison.Ordinal)
        && line.IndexOf("](", StringComparison.Ordinal) is >= 0 and var at
        && line.AsSpan(at).StartsWith($"]({TaskLink.Web(task.Id)}){rest}", StringComparison.Ordinal);

    // Whether the fixer's work runs where it is deployed: it has a deploy report, and every pull request of its own is
    // reported, except one GitHub said was closed without a merge (superseded, abandoned).
    bool FixerDeployed(TaskItem fixer) =>
        fixer.Deployed.Count > 0
        && fixer.PullRequests.Where(p => !ClosedUnmerged(p)).All(p => fixer.Deployed.Any(d => d.Key == p.Key));

    // A merged pull request of a merge-is-enough repository, not this build's own (Deskbar#1409, MergeIsEnough).
    bool EndedAtMerge(PullRequestLink link) =>
        !SelfChecked(link) && MergeIsEnough.Covers(MergeIsEnoughRepos(), link)
        && arrivals.TryGetValue(link.Key, out var fact) && fact.State == PullRequestState.Merged;

    // KNOWN LIMIT (Deskbar#1409): a FIXER whose change ends at its merge has no deploy report, so FixerDeployed stays false
    // and the tasks it fixes are not closed for it; they wait for the user, as before the switch.
    bool ClosedUnmerged(PullRequestLink link) => arrivals.TryGetValue(link.Key, out var fact) && fact.State == PullRequestState.Closed;

    // Why a fixed task does not close with its fixer's deploy, or null when nothing of its own holds it. A pull request of
    // its own closed without a merge holds nothing (review finding: one superseded by the fixer's would hold it for good).
    // A pinned task stays open (Deskbar task 5fb35a17, TaskBoard.PinnedCloseRefusal): he pinned it to keep it in front of
    // him, so the deploy only says so on its thread and he closes it himself.
    string? StaysOpenBecause(TaskItem task) =>
        task.PinnedOnTop ? "it is pinned to the top, so it closes when you close it (or once you unpin it)"
        : task.Question.HasValue ? "it still asks you something"
        // One of a merge-is-enough repository holds nothing once merged (Deskbar#1409): its merge ended it.
        : task.PullRequests.Any(p => !ClosedUnmerged(p) && task.Deployed.All(d => d.Key != p.Key) && !EndedAtMerge(p)) ? "a pull request of its own is not reported deployed yet"
        : TaskBoard.ClaudeStillWorking(task) ? "Claude is still working on it"
        : null;

    // THE SWEEP (review finding: "stays open" was never looked at again). A fixed task held by its question, its session
    // or its own pull request closes once that clears: Arrived runs this on every look of the running-change watch, once
    // a minute, before it decides whether anything else changed. It writes no stays-open line (CloseFixed's `quiet`), and
    // a chain closes link by link: C fixed by B fixed by A closes B with A's deploy and C with B's inherited one a minute later.
    void SweepFixed()
    {
        var swept = Board.Tasks.Where(t => t.IsOpen && t.FixedBy.HasValue).GroupBy(t => t.FixedBy.Value)
            .Aggregate(Board, (current, group) => CloseFixed(current, group.Key, group.Select(t => t.Id), quiet: true));
        if (!ReferenceEquals(swept, Board)) Commit(swept);
    }

    // THE FIXES A MERGED PULL REQUEST'S BODY CLAIMS (FixLinks, option A). Called from Arrived with GitHub's answers: each
    // merged pull request's claimed tasks are linked to the task that recorded it as its own work (the first such task,
    // oldest first; a task that recorded it is never linked to itself, nor any other task that recorded the same pull
    // request). A task already fixed by something is left as it is, and so is one whose chat already has Deskbar's "Fixed
    // by" line for this fixer while the link is gone (review finding): the body is read again at every Deskbar start
    // while the fixer stays open, and a link Petre changed or removed by hand must not come back from it. Ids that name no
    // task on this board (another machine's, or a typo) are skipped.
    void LinkClaimedFixes(IReadOnlyDictionary<string, PullRequestArrival> facts) =>
        facts.Where(f => f.Value.State == PullRequestState.Merged && f.Value.Fixes.Count > 0).ToList().ForEach(fact =>
        {
            var recorders = Board.Tasks.Where(t => t.PullRequests.Any(p => p.Key == fact.Key)).ToArray();
            if (recorders.Length == 0) return;
            var fixer = recorders.MinBy(t => t.Created)!;
            fact.Value.Fixes
                .Where(id => recorders.All(r => r.Id != id)
                    && Board.Tasks.TryFirst(t => t.Id == id) is { HasValue: true, Value: { FixedBy.HasNoValue: true } claimed }
                    && !claimed.Comments.Any(c => c.ByDeskbar && Says(c.Markdown, "Fixed by ", fixer)))
                .ToList()
                .ForEach(id => MarkFixedBy(id, fixer.Id));
        });

    // A deleted task's files go with it: its pictures (task-images\<id>) and, since voice notes, its kept recordings
    // (task-audio\<id>, TaskAudio). Each folder on its own, so one that cannot be removed does not keep the other.
    void DeleteImages(Guid id)
    {
        if (filesRoot is null) return;
        new[] { TaskImages.Folder, TaskAudio.Folder }.ToList().ForEach(kind =>
        {
            var folder = Path.Combine(filesRoot, kind, id.ToString());
            Result.Try(() => { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }, e => e.Message)
                .TapError(e => trace?.Invoke($"tasks: the {kind} of deleted task {id} were not removed: {e}"));
        });
    }

    /// <summary>
    /// The markdown with every image path of ours made absolute under the state folder, for a Claude session's Read
    /// tool (TaskImages.Expand); as stored when there is no state folder. Voice notes' recording lines are taken out
    /// first (TaskAudio.Strip): a session cannot hear them, the note's words are already text, and this is the one door
    /// every session-bound text goes through (`task list`, the briefings, a delivered comment, a fold-in nudge).
    /// </summary>
    public string ExpandImages(string markdown) =>
        filesRoot is null ? TaskAudio.Strip(markdown) : TaskImages.Expand(TaskAudio.Strip(markdown), filesRoot);

    /// <summary>
    /// ExpandImages run backwards (task 98f5441f): a picture line written with the absolute path a session was given,
    /// inside the state folder's task-images, is stored in the relative form, so the panel shows it as a thumbnail and
    /// the stored text stays right under another state folder (TaskImages.Compact). Applied to every description,
    /// comment, comment edit and question that comes in, whoever wrote it: the panel's own pastes are relative already
    /// and pass through unchanged. As given when there is no state folder.
    /// </summary>
    public string CompactImages(string markdown) => filesRoot is null ? markdown : TaskImages.Compact(markdown, filesRoot);

    /// <summary>Undo on a line just closed: back exactly as it was, status, question and place (TaskBoard.UndoClose).</summary>
    // `carried`: what CarriedSubtasks answered just before the close (task a718f630), so Undo brings those back too.
    public Result UndoClose(Guid id, TaskStatus was, Maybe<string> question, IReadOnlyList<TaskItem>? carried = null) =>
        Apply(Board.UndoClose(id, was, question, now(), Zone, carried));

    // The flags and the manual order (Task 12). A change that changes nothing (a flag set to what it is, a drop where
    // the task already was) saves and pulses nothing, so a click that went nowhere costs no redraw.

    public Result SetFlag(Guid id, TaskFlag flag, bool on) => ApplyIfChanged(Board.SetFlag(id, flag, on, now()));

    public Result Place(Guid id, Quadrant quadrant, TaskPlace place) => ApplyIfChanged(Board.Place(id, quadrant, place, now()));

    /// <summary>
    /// Links a task to a goal or (none) unlinks it; the goal it already has saves and pulses nothing. Checks nothing
    /// about the goal: GoalService.LinkTask is the one way the UI and the pipe link a task, and it checks the goal is
    /// open before it calls this (goals plan, "Calls this plan makes").
    /// </summary>
    public Result SetGoal(Guid id, Maybe<Guid> goal) => ApplyIfChanged(Board.SetGoal(id, goal, now()));

    /// <summary>A goal was deleted: its tasks are freed. Saves only when some task named it.</summary>
    public void DetachGoal(Guid goalId) => CommitIfChanged(Board.DetachGoal(goalId, now()));

    /// <summary>A line Deskbar itself writes into the thread (a resume, a stop, a failure), shown as "Deskbar".</summary>
    public Result Note(Guid id, string markdown) => Comment(id, TaskComment.DeskbarAuthor, markdown);

    /// <summary>
    /// A Deskbar line that is settled as it is written, so the task's chat shows it folded: there for the user to open,
    /// asking nothing of them. One save, so no one ever sees it unfolded.
    /// </summary>
    // For the outcome of a problem report a session filed on its own (Deskbar task 97354d8c, Reporting.SessionReport):
    // Petre wanted those filed "without user's involvement" and to "let them know if they want to know".
    public Result FoldedNote(Guid id, string markdown)
    {
        var commentId = makeId();
        return Apply(Board.Comment(id, TaskComment.DeskbarAuthor, markdown, now(), commentId)
            .Bind(board => board.SettleComment(commentId, true, TaskComment.DeskbarAuthor, now())));
    }

    // A COMMENT WAKES ITS SESSION (docs/superpowers/plans/2026-11-24-comment-wakes-session.md): Petre's own new comment
    // (no session) is announced on Commented once it is saved, and the app's CommentWaker hands it to the task's Claude
    // session. The manager's comment (TaskComment.ManagerAuthor) is announced too: it exists to hand a session work, and
    // the app's CommentWaker words it differently (SessionBriefing.Commented, byManager). `wakes` false is his form of
    // the command run from inside a Claude session (`task comment <id>` there carries --from-claude): stored as his,
    // announced to no one, so one session cannot wake another. A session's comment and Deskbar's own lines (Note) are
    // never announced.
    //
    // `stopsTurn` (task 060f6502): the user ticked "Stop Claude's turn and send now" under the comment box, which asks
    // for what Esc and then typing do in a terminal. It is not stored on the comment, only announced with it: the app's
    // CommentWaker stops the busy session's turn and resumes it with the comment. A comment queued again after a restart
    // goes the usual road, since the turn it was meant to stop is long over by then. Only the user's own comment carries it.
    //
    // `held` (Deskbar task 3fa342e8): he answered No to the reserve question, so the comment is posted with the Held mark
    // and announced like any other; the app's CommentWaker keeps it until the limits are back (HELD UNTIL THE LIMITS ARE
    // BACK there), and SendNow lets it go sooner. Only the user's own comment can be held.
    public Result Comment(Guid id, Maybe<string> sessionId, string markdown, bool wakes = true, bool stopsTurn = false, bool held = false)
    {
        var commentId = makeId();
        // `wakes` false is the --from-claude form: a session wrote it, so it is not his reply (TaskBoard.RepliedDown).
        return Apply(Board.Comment(id, sessionId, CompactImages(markdown), now(), commentId, reply: wakes, held: held && sessionId.HasNoValue))
            .Tap(() =>
            {
                if ((sessionId.HasValue && sessionId.Value != TaskComment.ManagerAuthor) || !wakes) return;
                Board.Tasks.SelectMany(t => t.Comments).TryFirst(c => c.Id == commentId)
                    .Tap(comment => commented.OnNext((id, comment, stopsTurn && sessionId.HasNoValue)));
            });
    }

    /// <summary>The user's own new comments and the manager's, each with its task's id, after they are saved (see Comment),
    /// and whether the user asked for the session's running turn to be stopped for it (StopsTurn, task 060f6502).</summary>
    public IObservable<(Guid TaskId, TaskComment Comment, bool StopsTurn)> Commented => commented;

    // HELD, SENT, READ (Deskbar task 3fa342e8, Petre: "each message i send should have a clear indication for whether it's
    // been sent and read by the session or not"). The app's CommentWaker reports each step of his comment's way here, and
    // the board keeps it on the comment (TaskComment.Delivery), so the page can draw it and a restart keeps it.

    /// <summary>
    /// Moves the user's own comments to <paramref name="mark"/>, only forward (TaskBoard.MarkComments). Saves, and redraws,
    /// only when one moved.
    /// </summary>
    public void MarkComments(IReadOnlyCollection<Guid> commentIds, CommentMark mark)
    {
        if (commentIds.Count > 0) CommitIfChanged(Board.MarkComments(commentIds, mark, now()));
    }

    /// <summary>
    /// Send now on a held comment (Deskbar task 3fa342e8): its Held mark goes, and <see cref="SentNow"/> tells the app's
    /// CommentWaker to let it go at once. Fails for a comment that is not held.
    /// </summary>
    public Result SendNow(Guid commentId) =>
        Unhold(commentId).Tap(() => sentNow.OnNext(commentId));

    /// <summary>
    /// The Held mark taken off his comment and nothing announced: the app's CommentWaker, for a held comment on a task no
    /// session can take any more, which nothing will send.
    /// </summary>
    public Result Unhold(Guid commentId) => Apply(Board.Unhold(commentId));

    readonly Subject<Guid> sentNow = new();

    /// <summary>Held comments he sent now (<see cref="SendNow"/>), by id, after the mark is gone.</summary>
    public IObservable<Guid> SentNow => sentNow;

    // STOP AND SEND ON WAITING COMMENTS (Deskbar task 7db38826; Petre: "i want a button that will force my messages to
    // claude, stop it", and "make that stop claude a button that will send the message and prioritize too"). The old tick
    // under the comment box (task 060f6502) stopped Claude's turn only for the comment it was posted with; a comment posted
    // without it sat "sent, not read yet" until the turn's next tool call or its end, and a turn can run for a quarter of
    // an hour (his screenshot: two such comments behind a 12-minute turn). This asks for the same stop afterwards: the
    // app's CommentWaker stops the session's turn (or restarts it when idle) and resumes it with everything it had not
    // read yet, the waiting comments included (CommentWaker.StopAndSendNow). Two doors: "Stop and send" beside such a
    // comment's mark (StopAndSend, by the comment) and the Stop and send button in the comment box pressed with the box
    // empty (StopAndSendWaiting, by the task). Refused for a closed task, and when none of his comments waits.
    /// <summary>
    /// Stops the task's Claude turn and has the session read his comments still marked "sent, not read yet" now
    /// (<see cref="StopsAndSends"/>). Fails on a closed task, or when none of his comments on it waits.
    /// </summary>
    public Result StopAndSendWaiting(Guid taskId) =>
        Board.Tasks.TryFirst(t => t.Id == taskId).ToResult("no such task")
            .Ensure(t => t.Status != TaskStatus.Closed, "the task is closed; reopen it first")
            .Ensure(t => t.Comments.Any(WaitsForClaude), "none of your messages on this task is waiting for Claude")
            .Bind(t => Result.Success().Tap(() => stopsAndSends.OnNext(t.Id)));

    /// <summary>
    /// "Stop and send" beside his comment marked "sent, not read yet": <see cref="StopAndSendWaiting"/> for its task. Fails
    /// for a comment that is not his or no longer waits.
    /// </summary>
    public Result StopAndSend(Guid commentId) =>
        Board.Tasks.TryFirst(t => t.Comments.Any(c => c.Id == commentId)).ToResult("no such comment")
            .Ensure(t => t.Comments.Any(c => c.Id == commentId && WaitsForClaude(c)), "that comment is not waiting for Claude any more")
            .Bind(t => StopAndSendWaiting(t.Id));

    /// <summary>Whether a comment is his and still waits for a session to read it (marked Sent).</summary>
    public static bool WaitsForClaude(TaskComment comment) =>
        comment.SessionId.HasNoValue && comment.Delivery.HasValue && comment.Delivery.Value.Mark == CommentMark.Sent;

    readonly Subject<Guid> stopsAndSends = new();

    /// <summary>Tasks whose waiting comments he asked to be read now (<see cref="StopAndSend"/>), by task id.</summary>
    public IObservable<Guid> StopsAndSends => stopsAndSends;

    /// <summary>
    /// A task's page asks whether its Sent comments have been taken yet (Deskbar task a34f181d): the page shows them waiting
    /// under the working line until they are Read, and the app's CommentWaker otherwise looks only on its 15-second list,
    /// long enough for Claude's answer to stream in above a comment it has already read. <see cref="ReadChecks"/> tells the
    /// waker, which looks at once (CommentWaker.Unread). Costs a file look per session of the task, nothing more.
    /// </summary>
    public void CheckRead(Guid taskId) => readChecks.OnNext(taskId);

    readonly Subject<Guid> readChecks = new();

    /// <summary>The tasks whose pages asked for a look at their Sent comments (<see cref="CheckRead"/>).</summary>
    public IObservable<Guid> ReadChecks => readChecks;

    // REEVALUATE (task 3dd07539; Petre asked for "a button on a task" that makes its Claude session look at the task again,
    // after a session kept its task waiting on him for a pull request already merged). The press is announced on
    // Reevaluations, and the app's CommentWaker hands its session SessionBriefing.Reevaluate on the roads a comment
    // takes, so an idle or ended session is reached too. A Deskbar line in the thread says it was asked, so the press has
    // a visible effect even before the session answers. Refused for a task no session has worked on (nobody to ask) and
    // for a closed one (history; Reopen comes first). Every caller, the button at the top of an open task, the bar's menu and
    // `task reevaluate <id>`, comes through here.
    // ONE RECHECK AT A TIME (Deskbar task 8514ef26, report #119): a press while the previous one is still on its way to the
    // session or its turn is still running is folded into it: no second thread line and no second delivery. Each press used
    // to queue its own request in CommentWaker's one-at-a-time queue, so presses made during the first recheck's turn
    // reached the session one per Stop: the session read "reevaluate your task" three times in a minute, each right after
    // ending its turn with nothing changed (presses repeat because a waiting task's line used to look the same while
    // rechecked, task d2ad43c0, which measured four presses in ten seconds). Succeeds, so the button and `task reevaluate`
    // report nothing wrong: the recheck the user asked for is under way. A press after that turn ended goes as before.
    // `fold` false always asks (review of the branch): ClaudeSessions.StartAnyway takes the task out of the keeper's resume
    // queue and clears its held line before asking, so a folded press there would leave a held task with nothing on its way.
    public Result Reevaluate(Guid id, bool fold = true) =>
        Board.Tasks.TryFirst(t => t.Id == id).ToResult("no such task")
            .Ensure(t => t.IsClaudes, "no Claude session has worked on this task, so there is no one to reevaluate it")
            .Ensure(t => t.Status != TaskStatus.Closed, "the task is closed; reopen it first")
            .Bind(t => fold && RecheckPending(t) ? Result.Success() : Note(t.Id, ReevaluateNote).Tap(() => Pressed(t.Id)));

    // Remembers the press this Deskbar made (RecheckPending), then announces it for CommentWaker.
    void Pressed(Guid id)
    {
        Board.Tasks.TryFirst(t => t.Id == id)
            .Bind(t => t.Comments.TryLast(c => c.ByDeskbar && c.Markdown == ReevaluateNote))
            .Tap(note => ImmutableInterlocked.Update(ref pressedThisRun, map => map.SetItem(id, note.Id)));
        reevaluations.OnNext(id);
    }

    // Whether the task's latest recheck press (its ReevaluateNote) is still pending: on its way, or its turn still running
    // (RepliedTasks.RecheckUnderWay, the same rule that shows the working mark on its line). "On its way" is told from the
    // board alone, since the app's TakingMessage is not here: no turn of the task's sessions has begun since the press and
    // Deskbar wrote no line after it (CommentWaker's "not asked" line for a press that reached no session). RecheckUnderWay
    // counts that only within RecheckWindow of the press, so a press whose delivery was lost unseen holds the next one back
    // for five minutes at most.
    // Review of the branch: a press from before this Deskbar started is never pending. The turn maps are in memory only and
    // CommentWaker does not keep a reevaluate request across a restart, so such a press would look "on its way" with
    // nothing queued. Told by the press's thread line, remembered per task as it is written (pressedThisRun), not by the
    // clock: reading the clock at construction would shift every test clock that moves on each read. Deskbar's lines after the press are told by their place in the thread, not by time, since the "not
    // asked" line can carry the press's own time. Only live sessions count: one that moved to another task works there.
    ImmutableDictionary<Guid, Guid> pressedThisRun = ImmutableDictionary<Guid, Guid>.Empty;

    bool RecheckPending(TaskItem task)
    {
        var press = task.Comments.Select((c, i) => (Comment: c, Index: i))
            .LastOrDefault(x => x.Comment.ByDeskbar && x.Comment.Markdown == ReevaluateNote);
        if (press.Comment is null || !(pressedThisRun.TryGetValue(task.Id, out var made) && made == press.Comment.Id)) return false;
        var pressed = press.Comment.At;
        var live = task with { Sessions = task.Sessions.Where(s => s.IsLive).ToArray() };
        bool OnItsWay(TaskItem t) =>
            !t.Sessions.Any(s => turnsStarted.TryGetValue(s.Id, out var started) && started >= pressed)
            && !task.Comments.Skip(press.Index + 1).Any(c => c.ByDeskbar);
        return RepliedTasks.RecheckUnderWay(live, turnsStarted, turnsEnded, OnItsWay, now()).HasValue;
    }

    /// <summary>The thread's line for a press of Reevaluate (Reevaluate).</summary>
    public const string ReevaluateNote = "Asked Claude to reevaluate the task.";

    readonly Subject<Guid> reevaluations = new();

    /// <summary>The tasks whose session is to reevaluate them (Reevaluate), each after its thread line is saved.</summary>
    public IObservable<Guid> Reevaluations => reevaluations;

    /// <summary>
    /// Petre sent a session a message. These two run on every prompt and every session end, nearly always with
    /// nothing to change, so they save and pulse only when the board really changed (TaskBoard returns the same
    /// board otherwise).
    /// </summary>
    public void Answered(string sessionId) => CommitIfChanged(Board.Answered(sessionId, now()));

    public void SessionEnded(string sessionId)
    {
        // The task the session was on, read before the end takes it off (TaskOf only knows live sessions).
        var task = Board.TaskOf(sessionId);
        Automatically("when its session ended", () => CommitIfChanged(Board.SessionEnded(sessionId, now())));
        // "Close when finished" (Deskbar task 4283d685): its last session gone with no turn end heard leaves no turn to
        // wait for, so the mark is settled now (TaskBoard.FinishedSessions). Not while Deskbar paused the session.
        if (task.TryGetValue(out var was) && !TurnPaused(sessionId))
            AsHis(() => CommitIfChanged(Board.FinishedSessions(was.Id, now(), makeId(), Merged)));
    }

    /// <summary>A removed worktree's sessions move to the repo (TaskBoard.Refolder); saves only when a session was there.</summary>
    public void Refolder(string fromFolder, string toFolder) => CommitIfChanged(Board.Refolder(fromFolder, toFolder, now()));

    /// <summary>
    /// The user ended a session of the task with End or End all sessions (Deskbar-reports #32, TaskBoard.EndedByUser):
    /// ended and marked so nothing wakes it on its own. Saves and pulses only when the board changed.
    /// </summary>
    public Result EndedByUser(Guid taskId, string sessionId) =>
        Board.EndedByUser(taskId, sessionId, now()).Tap(CommitIfChanged).Bind(_ => Result.Success());

    /// <summary>Records freshly computed task costs (task b0fd7957); saves only when one moved (TaskBoard.RecordCosts).</summary>
    public void RecordCosts(IReadOnlyList<(Guid Id, TaskCost Cost)> costs) => CommitIfChanged(Board.RecordCosts(costs));

    /// <summary>
    /// Deskbar settles a question whose pull requests are merged or closed (PullRequestWatch, task b7f987b4). Saves and
    /// pulses only when the task still waited on that very question (TaskBoard.SettleQuestion).
    /// Since task ede8dbe8 it also wakes the session through the watch's nudges with what happened, for every close and for
    /// each merge the minute poll does not cover (RepoWatch.Covers), since that poll tells its own merges and one merge must
    /// not be told twice.
    /// </summary>
    // IT RECORDS NO PULL REQUEST ON THE TASK (Deskbar-reports #217). It used to put every merged pull request of the
    // question that no other task recorded on this one, taking the question to be about the task's own work. A repeating
    // task that only lists the open pull requests waiting for the user's merge (task 9786c205) got 18 of them that way, one
    // batch per reminder: watched as their author, told to later runs as its own, and asked about in deploy checks. Nothing
    // here can tell a listed pull request from the task's own one opened some other way than `gh pr create`. The session
    // can, so the wake names each merge no task records and says how to record it (AskedPullRequests.WakeText). That is the
    // rule the ask's reply already follows (RemoteControl.DeployHint): a registration is never a guess from a text.
    public void SettleQuestion(Settlement settlement)
    {
        var settled = Board.SettleQuestion(settlement.TaskId, settlement.Question, settlement.Note, now(), makeId());
        if (ReferenceEquals(settled, Board)) return;
        var before = Board.Tasks.Single(t => t.Id == settlement.TaskId);

        // A pull request another task has recorded is that task's work, only mentioned here ("merge #600 so I can rebase"):
        // the session is told whose it is, not asked, and that task's poll still has to see the merge (review finding, task
        // ede8dbe8). Its deploy pull request counts the same.
        bool OthersOwn(PullRequestLink link) =>
            Board.Tasks.Any(t => t.Id != settlement.TaskId && AskedPullRequests.Records(t, link));

        // The merges no task records, this one included: only the session knows whether they are its work (see above).
        var unrecorded = settlement.Ended
            .Where(e => e.State == PullRequestState.Merged && !AskedPullRequests.Records(before, e.Link) && !OthersOwn(e.Link))
            .Select(e => e.Link)
            .ToArray();
        // The ones that are another task's work and not this one's: nothing about them is this session's to do.
        var others = settlement.Ended.Select(e => e.Link).Where(l => !AskedPullRequests.Records(before, l) && OthersOwn(l)).ToArray();
        // A close is always told here: the minute poll has no rule for a pull request closed without a merge (review
        // finding), so leaving a covered one to it would tell nobody. A merge is told here unless the poll covers it.
        var untold = settlement.Ended
            .Where(e => e.State != PullRequestState.Merged || !RepoWatch.Covers(watch, before, e.Link, now()))
            .ToArray();
        // A merge told here is remembered as seen merged unless another task records it, so the minute poll, back from a
        // spell of failed looks with the link still seen Open, does not tell it again as a new merge (review finding).
        // When another task records it, that task's poll still has to see the merge itself, so nothing is marked.
        // Through StoreWatch (review of Deskbar-reports #146/#152): watch-memory.json must drop the link too, or a restart
        // would bring it back as seen Open and the first poll would tell the merge a second time.
        StoreWatch(RepoWatch.SeenMerged(watch, untold.Where(e => e.State == PullRequestState.Merged && !OthersOwn(e.Link)).Select(e => e.Link)));
        Commit(settled);
        SettledByDeskbar(settlement.TaskId);
        // After the commit, as Watched does: the session reads a board that already shows the question settled.
        // Not a merge while Deskbar checks the task's deploy itself (task 30a1e404, NO WAKES above): the question is settled
        // on the board all the same, and the recipe reports the deploy and finishes the task once the merge runs.
        // Only the merges are held back (review finding): a pull request closed without a merge is news the recipe cannot
        // act on, and its session must hear it. So is a merge no task records: the recipe waits only for recorded ones.
        var told = RecipeLive(settlement.TaskId)
            ? untold.Where(e => e.State != PullRequestState.Merged || unrecorded.Contains(e.Link)).ToArray()
            : untold;
        toldBySettling = toldBySettling.Union(told.Select(e => (settlement.TaskId, e.Link.Key)));
        if (told.Length > 0)
            watchNudges.OnNext(new WatchNudge(settlement.TaskId, AskedPullRequests.WakeText(told, unrecorded, others)));
    }

    // The endings SettleQuestion told a task's session, by task and pull request key, so one the session then registers with
    // `task pr --deploy` is not told again as a deploy merge (AddDeployPullRequest). In memory only: after a restart the
    // worst case is hearing the same merge once more.
    ImmutableHashSet<(Guid TaskId, string Key)> toldBySettling = [];

    /// <summary>
    /// The Stop button ended the session's turn (task e58a63c4, TaskBoard.TurnStopped): remembers which turn, so no later
    /// resume tells the session to continue it. Saves only when it changed something.
    /// </summary>
    public void TurnStopped(string sessionId, string turnId) => CommitIfChanged(Board.TurnStopped(sessionId, turnId));

    /// <summary>/clear ended the session (Ruling 19, TaskBoard.SessionCleared). Saves only when it was on a task.</summary>
    public void SessionCleared(string sessionId) => CommitIfChanged(Board.SessionCleared(sessionId, now()));

    /// <summary>
    /// A session that started with source "clear": when a session was cleared in its folder within
    /// TaskBoard.ClearedWithin, it rejoins that task in the cleared one's place, status kept as a resumed session's is
    /// (TaskBoard.Rejoin). Returns the task it joined, or none.
    /// </summary>
    public Maybe<TaskItem> JoinAfterClear(string sessionId, string folder, Func<string, bool> inFolder) =>
        Board.ClearedTaskIn(inFolder, now()) is { HasValue: true } cleared && Rejoin(cleared.Value.Id, NewSession(sessionId, folder)).IsSuccess
            ? cleared
            : Maybe<TaskItem>.None;

    // --- which sessions a person is at (Ruling 17) ---
    //
    // `claude agents --json` lists a `claude -p` run as "interactive", so the list cannot tell a person's session from a
    // script's (measured 2026-11-23), and adopting a headless run would put a task on the board for every scripted call.
    // The hooks can: ClaudeHookEvent.Headless. So the hooks record every session they hear from as attended
    // (SessionStart or UserPromptSubmit with Headless false) and ClaudeSessions adopts only those. Kept in memory: a
    // session not heard from since Deskbar started is not adopted until its next prompt, the ruling's stated cost.
    // Written by the control pipe and read by the poll, both on the UI thread; the immutable set keeps a stray reader on
    // another thread safe anyway.

    ImmutableHashSet<string> attended = ImmutableHashSet<string>.Empty;

    /// <summary>A hook from this session said a person is at it (Ruling 17).</summary>
    public void HeardAttended(string sessionId) => ImmutableInterlocked.Update(ref attended, set => set.Add(sessionId));

    /// <summary>Whether a hook has said, since Deskbar started, that a person is at this session (Ruling 17).</summary>
    public bool WasAttended(string sessionId) => attended.Contains(sessionId);

    // SESSIONS ANOTHER SESSION STARTED, NOT YET ON A TASK (Deskbar task 2cac9192, Core's StartedSessions). The starter's
    // PostToolUse names a short id (SessionsStarted); the started session's own next hook, or the keeper's adoption
    // step, then makes its helper task (TakeStarted). Keyed by the short id, lower case, the first eight characters of
    // the session id. Kept in memory for StartedKept: a started session shows up within seconds (measured on the idle
    // probes), and one that has not after that is not coming. A Deskbar restart in between forgets it, and the session
    // is then adopted as before; that is the cost, and a rare one, since adoption waits two minutes anyway.
    // Written by the control pipe and read by the poll, both on the UI thread, as `attended` above.
    public sealed record StartedBy(Guid Task, string Session, string Name, DateTimeOffset At);

    /// <summary>How long a started session's starter is remembered while the session has no task yet.</summary>
    public static readonly TimeSpan StartedKept = TimeSpan.FromMinutes(30);

    ImmutableDictionary<string, StartedBy> started = ImmutableDictionary<string, StartedBy>.Empty;

    /// <summary>
    /// A session on <paramref name="starterSessionId"/>'s open task ran `claude --bg` and these sessions came of it
    /// (StartedSessions.In). Remembered until each shows up (TakeStarted) or StartedKept passes. A session with no open
    /// task starts no helper: there is no parent to put it under, and the keeper adopts it as before.
    /// </summary>
    public void SessionsStarted(string starterSessionId, IReadOnlyList<StartedSessions.Started> sessions)
    {
        if (sessions.Count == 0) return;
        Board.TaskOf(starterSessionId).Tap(task =>
        {
            var at = now();
            ImmutableInterlocked.Update(ref started, book => sessions.Aggregate(
                book.RemoveRange(book.Where(entry => at - entry.Value.At > StartedKept).Select(entry => entry.Key).ToArray()),
                (kept, session) => kept.SetItem(session.ShortId, new StartedBy(task.Id, starterSessionId, session.Name, at))));
            trace?.Invoke($"tasks: {Line(Board, task.Id)} started {string.Join(", ", sessions.Select(s => s.ShortId))} with claude --bg");
        });
    }

    /// <summary>Whether a session with no task yet was started by a session Deskbar heard (SessionsStarted), lately.</summary>
    public bool WasStarted(string sessionId) =>
        sessionId.Length >= 8 && started.TryGetValue(sessionId[..8].ToLowerInvariant(), out var by) && now() - by.At <= StartedKept;

    /// <summary>
    /// The helper task for a session another session started (TaskBoard.AddHelper), made the first time the session shows
    /// up with no task of its own: its own hook (<paramref name="name"/> empty, so the name the start printed titles it)
    /// or the keeper's list row. None when the session was not started by a session Deskbar heard, when it already has a
    /// task, or when the starter's task has closed meanwhile; the session is then left to the usual rules.
    /// </summary>
    public Maybe<TaskItem> TakeStarted(string sessionId, string folder, string name = "")
    {
        if (sessionId.Length < 8 || !started.TryGetValue(sessionId[..8].ToLowerInvariant(), out var by) || now() - by.At > StartedKept)
            return Maybe<TaskItem>.None;
        if (Board.Knows(sessionId))
        {
            ImmutableInterlocked.Update(ref started, book => book.Remove(sessionId[..8].ToLowerInvariant()));
            return Maybe<TaskItem>.None;
        }
        var title = new[] { by.Name, name }.FirstOrDefault(n => !string.IsNullOrWhiteSpace(n) && !SessionBriefing.IsDeskbarPrompt(n))
            ?? $"Started by {Board.Tasks.TryFirst(t => t.Id == by.Task).Map(t => t.Title).GetValueOrDefault("a session")}";
        var made = Made(at => Board.AddHelper(by.Task, by.Session, title, new TaskSession(sessionId, folder, at, Maybe<DateTimeOffset>.None), at, makeId()), "");
        ImmutableInterlocked.Update(ref started, book => book.Remove(sessionId[..8].ToLowerInvariant()));
        made.Tap(task => trace?.Invoke($"tasks: {Line(Board, task.Id)} is the helper of {Line(Board, by.Task)}, started by its session"));
        return made.IsSuccess ? made.Value : Maybe<TaskItem>.None;
    }

    /// <summary>
    /// The board follows Claude Code's list of live sessions (TaskBoard.Reconcile). Called on every poll, nearly always
    /// with nothing to change, so it saves and pulses only when a session really changed.
    /// </summary>
    public void Reconcile(IReadOnlyCollection<ClaudeAgent> live) =>
        Automatically(null, () => CommitIfChanged(HelpersEnded(SortOutsFlagged(Board.Reconcile(live, now())), live)));

    // A HELPER CLOSES ONCE ITS SESSION IS GONE (Deskbar task 2cac9192, TaskItem.IsHelper). Nobody else ends it: the keeper
    // leaves it alone (SessionKeeper.LeftAlone), so it neither resumes nor is handed to Petre, and without this it would
    // stay open under its parent for good and hold the parent's done (SubtaskWait). Gone means no session of it runs: not
    // listed, or listed without a process (a background session `claude stop` ended can stay in the list as a row with no
    // pid; ClaudeSessions.KeeperOwedSessions). ONLY ON THE SECOND SWEEP IN A ROW that finds it so (helpersMissed), as the
    // sort-out flag goes (TaskBoard.SortOutGoneTwice): the list is read off the UI thread, so a session that joined
    // during the read is missing from that one read. And not within StartedSettle of its newest session joining. Closed
    // with `anyway` and `stoppingClaude`: there is nothing left to finish, its starter (the one that cared) has its own
    // task, and a stopped row still listed leaves its session entry live, which the plain close would take for Claude
    // still at work.
    TaskBoard HelpersEnded(TaskBoard after, IReadOnlyCollection<ClaudeAgent> live)
    {
        var running = live.Where(agent => agent.HasProcess).Select(agent => agent.SessionId).ToHashSet();
        var missing = after.Tasks
            // A pinned helper stays (Deskbar task 5fb35a17, TaskBoard.PinnedCloseRefusal): only the user closes a pin.
            .Where(t => t is { IsHelper: true, IsOpen: true, PinnedOnTop: false } && t.Sessions.Count > 0
                && t.Sessions.All(s => !running.Contains(s.Id))
                && t.Sessions.Max(s => s.Joined) < now() - StartedSettle)
            .Select(t => t.Id)
            .ToImmutableHashSet();
        var gone = missing.Intersect(helpersMissed).ToArray();
        helpersMissed = missing.Except(gone);
        return gone.Aggregate(after, (board, id) => board.Close(id, now(), stoppingClaude: true, anyway: true)
            .Tap(_ => trace?.Invoke($"tasks: closed helper {Line(board, id)}, its session is gone"))
            .GetValueOrDefault(board));
    }

    // The helpers the last sweep found with no running session (HelpersEnded). On the UI thread with the poll.
    ImmutableHashSet<Guid> helpersMissed = ImmutableHashSet<Guid>.Empty;

    /// <summary>How long a helper's newest session must have been on it before its absence closes it (HelpersEnded):
    /// the list can trail a session that has just started by a poll or two.</summary>
    public static readonly TimeSpan StartedSettle = TimeSpan.FromMinutes(2);

    // When each session last had a prompt submitted (its UserPromptSubmit hook), for RepliedTasks (task 8bd18246): a prompt
    // after a task began waiting is Petre replying in the terminal. In memory only, like the attended set above; a session
    // that has gone keeps its entry, which costs a time per session until Deskbar restarts.
    ImmutableDictionary<string, DateTimeOffset> prompted = ImmutableDictionary<string, DateTimeOffset>.Empty;

    /// <summary>
    /// When each session last had a prompt of Petre's submitted, by session id: the tasks panel reads it to tell a question
    /// whose last word is his reply typed in the terminal (task 1500626c, RepliedTasks.LastWordIsYours).
    /// </summary>
    public ImmutableDictionary<string, DateTimeOffset> PromptTimes => prompted;

    /// <summary>A prompt was submitted in this session (RemoteControl.Prompted): remembered for RepliedTasks.</summary>
    public void Prompted(string sessionId)
    {
        var at = now();
        ImmutableInterlocked.Update(ref prompted, map => map.SetItem(sessionId, at));
        // His prompt is his reply to a question the session's task waits on: it drops below the questions he has not
        // answered yet (task e7c8fe57, TaskBoard.RepliedInSession). Saves only when a pin moved.
        CommitIfChanged(Board.RepliedInSession(sessionId, at));
    }

    // WHEN A SESSION WAS HANDED ONE OF PETRE'S COMMENTS (Deskbar task 85207bf6, "this is clearly working, but not to me;
    // chips don't follow progress immediately"). Measured on 2026-12-15 in the trace and the session's transcript: he
    // replied to a question at 17:33:50, the session resumed and the question was set aside; he wrote a second comment at
    // 17:34:02, which went into the running turn's mid-turn file; at 17:34:08 the session, nudged about the set-aside, put
    // the question back with `task ask --again`, having read only the first comment; at 17:34:09 the second comment was
    // handed to it and it worked on it until it asked anew at 17:34:21. For those twelve seconds the line wore the "?" of a
    // question waiting on him while Claude was busy on his words: his comment was older than the restored question
    // (RepliedTasks.AskedAt), and the prompt that carried it is Deskbar's delivery, which `prompted` leaves out on purpose
    // (it must not set a question aside, RepliedTasks.SetAside). So the time a prompt carrying his comment is submitted is
    // kept here, apart from `prompted`, and only the Inbox's "whose word is last" reads it (ReplyTimes,
    // RepliedTasks.LastWordIsYours): a draw-only rule that can never lose a question, since the session's next word (an
    // ask, a comment, the end of the turn that took the comment) makes the question the line's again. In memory only.
    ImmutableDictionary<string, DateTimeOffset> commentsTaken = ImmutableDictionary<string, DateTimeOffset>.Empty;

    /// <summary>
    /// A prompt carrying one of Petre's comments was submitted in this session (RemoteControl.Prompted, from
    /// SessionBriefing.CarriesUserComment): remembered for <see cref="ReplyTimes"/>.
    /// </summary>
    public void CommentTaken(string sessionId)
    {
        var at = now();
        ImmutableInterlocked.Update(ref commentsTaken, map => map.SetItem(sessionId, at));
    }

    /// <summary>
    /// When each session last got words of Petre's: a prompt he typed (<see cref="PromptTimes"/>) or the delivery of one of
    /// his comments (<see cref="CommentTaken"/>), whichever is later. What the Inbox, the bar's kind buttons and its run chip
    /// pass to RepliedTasks.LastWordIsYours (Deskbar task 85207bf6). RepliedTasks.SetAside keeps reading PromptTimes alone.
    /// </summary>
    public ImmutableDictionary<string, DateTimeOffset> ReplyTimes =>
        commentsTaken.Aggregate(prompted, (map, taken) =>
            map.TryGetValue(taken.Key, out var typed) && typed >= taken.Value ? map : map.SetItem(taken.Key, taken.Value));

    // When each session last had ANY prompt submitted, Deskbar's and Claude Code's own included (task 10b49554): a prompt
    // starts a turn, so the tasks panel shows the session working at once instead of waiting out the resume grace
    // (ClaudeActivity). In memory only, kept per session until Deskbar restarts, like `prompted` above.
    ImmutableDictionary<string, DateTimeOffset> turnsStarted = ImmutableDictionary<string, DateTimeOffset>.Empty;

    // The sessions whose current turn began with a Stop nudge their waiter delivered (task 8710ac09; RemoteControl.Nudge).
    // In memory only: a restart forgets it, and the worst that costs is one more nudge on one turn.
    ImmutableHashSet<string> turnsFromNudge = ImmutableHashSet<string>.Empty;

    // When each session was last handed a Stop nudge through its inbox (NudgeSent), for Stalled's grace.
    ImmutableDictionary<string, DateTimeOffset> nudgesSent = ImmutableDictionary<string, DateTimeOffset>.Empty;

    /// <summary>How long a session handed a Stop nudge counts as busy while its waiter wakes it (measured: under 2 s).</summary>
    public static readonly TimeSpan NudgeGrace = TimeSpan.FromSeconds(30);

    /// <summary>A Stop nudge went into the session's inbox now (RemoteControl.Nudge).</summary>
    public void NudgeSent(string sessionId)
    {
        var at = now();
        ImmutableInterlocked.Update(ref nudgesSent, map => map.SetItem(sessionId, at));
    }

    /// <summary>
    /// Records whether the turn a prompt starts in this session began with a Stop nudge. Called BEFORE <see cref="TurnStarted"/>
    /// marks that prompt (RemoteControl.TurnBegan), since it reads whether a turn was already running.
    /// </summary>
    /// <remarks>
    /// A notice of Claude Code's own (<paramref name="harnessNotice"/>, SessionBriefing.HarnessNoticeOnly: a subagent's
    /// hand-back, a background job's notice) arriving while the session's turn still runs belongs, for this mark, to the
    /// turn already going (Deskbar task 72929f75). It leaves that turn's mark alone, or a turn a nudge began would lose its
    /// mark to the hand-back and be nudged a second time at its Stop. TurnStarted still marks the prompt, so the panel and
    /// the cap see the session working as before. Everything else decides the mark as before: the user's own words, the
    /// Stop nudge itself, and Deskbar's other messages (a comment, a resume), which only ever begin a turn. Keeping the
    /// rule to Claude Code's notices matters because TurnRunning can read true for an idle session (see there): a comment
    /// that woke such a session must still clear a stale mark, or that turn would lose its nudge.
    /// </remarks>
    public void NudgedTurn(string sessionId, bool byNudge, bool harnessNotice = false)
    {
        if (!byNudge && harnessNotice && TurnRunning(sessionId)) return;
        ImmutableInterlocked.Update(ref turnsFromNudge, set => byNudge ? set.Add(sessionId) : set.Remove(sessionId));
    }

    /// <summary>
    /// Whether the session's turn is still running by its hooks' word: a prompt started one after its last Stop ended one
    /// (<see cref="TurnEnded"/>). False for a session neither map knows (after a restart), so such a prompt is read as
    /// starting a turn, as before. A Stop that ended no turn (Deskbar's own block, or a background subagent still running,
    /// RemoteControl.TurnOver) leaves it true, so a hand-back that arrives after such a Stop still counts as that turn's.
    /// An interrupted turn (Esc, a stop request, a refused permission) ends by its Interrupt hook (Claude Code 2.1.335 and
    /// later; RemoteControl.TurnInterrupted, task 5dd21d5c). It still stays true, wrongly, for a turn that got neither
    /// (a usage-limit cut-off, a killed process, an older Claude Code's interrupt), until the session's next Stop: only
    /// Claude Code's own notices are read through it (NudgedTurn).
    /// </summary>
    public bool TurnRunning(string sessionId) =>
        turnsStarted.TryGetValue(sessionId, out var started)
        && (!turnsEnded.TryGetValue(sessionId, out var ended) || ended < started);

    // When each session was last given work: a prompt of the user's or a message of Deskbar's that asks for some
    // (SessionBriefing.GivesWork). StalledTasks reads it (Deskbar task 94286255): "I wait on my own watcher" holds until
    // then. In memory only, like the asks it is compared with.
    ImmutableDictionary<string, DateTimeOffset> workGiven = ImmutableDictionary<string, DateTimeOffset>.Empty;

    /// <summary>A prompt that gives the session something to do was submitted in it (RemoteControl.TurnBegan).</summary>
    public void WorkGiven(string sessionId)
    {
        var at = now();
        ImmutableInterlocked.Update(ref workGiven, map => map.SetItem(sessionId, at));
    }

    // When each session last worked, for StalledTasks' streaks (A STREAK ENDS ON WORK in its header): the later of when it
    // was given work and when its last turn ended, if that turn took StalledTasks.WorkTurn or longer. The turn times come
    // from the hooks, which reach this PC for a session on the paired server too, and that one is never in the busy list,
    // so work it went on with by itself (its CI watch fired, it fixed the code) would otherwise not count.
    ImmutableDictionary<string, DateTimeOffset> WorkSince() =>
        workGiven.SetItems(turnsEnded
            .Where(pair => turnsStarted.TryGetValue(pair.Key, out var started) && pair.Value - started >= StalledTasks.WorkTurn
                && !(workGiven.TryGetValue(pair.Key, out var given) && given > pair.Value)));

    /// <summary>Whether the session's current turn began with a Stop nudge, so its Stop must not nudge again.</summary>
    public bool TurnFromNudge(string sessionId) => turnsFromNudge.Contains(sessionId);

    /// <summary>A prompt of any kind was submitted in this session (RemoteControl.TurnBegan, and again in Prompted): a turn started.</summary>
    public void TurnStarted(string sessionId)
    {
        var at = now();
        ImmutableInterlocked.Update(ref turnsStarted, map => map.SetItem(sessionId, at));
        // A task his message took from Done back to work is picked up now (TaskBoard.TurnStartedOn, Deskbar task
        // f1168835). Saves only when one carried the mark.
        CommitIfChanged(Board.TurnStartedOn(sessionId, at));
        turns.OnNext(sessionId);
    }

    // Pulses a session's id when its hooks say a turn started or ended (task 94b4a204), so what shows "Claude working" by
    // the hooks' word (ClaudeTaskActions.WorkingCount and SessionsOf, through ClaudeActivity.TurnBeganSinceList) redraws
    // then, not at the next session list up to 15 seconds later. On the UI thread, as the hooks' pipe calls are (header).
    readonly Subject<string> turns = new();

    /// <summary>A session's turn started or ended by its hooks (TurnStarted, TurnEnded).</summary>
    public IObservable<string> Turns => turns;

    // EACH SESSION'S PERMISSION MODE BY ITS HOOKS' WORD (Deskbar task 423db406): the permission_mode of its latest hook that
    // carried one, or the mode Deskbar itself just switched it to (ClaudeTaskActions.SwitchMode). In memory only: after a
    // restart the task's page falls back to the transcript's last word (ChatProgress.Mode), which Claude Code writes at
    // the start and end of each turn, until the session's next hook. The hooks are at least as fresh as the transcript:
    // both come at the same turn boundaries, and the hooks also between them (a permission request, a dialog).
    ImmutableDictionary<string, SessionMode> modes = ImmutableDictionary<string, SessionMode>.Empty;

    // Pulses a session's id when its mode changed, so the task's page redraws its mode pill then.
    readonly Subject<string> modeChanges = new();

    /// <summary>A session's hook, or Deskbar's own switch, says it is in this mode now.</summary>
    public void ModeHeard(string sessionId, SessionMode mode)
    {
        if (modes.TryGetValue(sessionId, out var known) && known == mode) return;
        ImmutableInterlocked.Update(ref modes, map => map.SetItem(sessionId, mode));
        modeChanges.OnNext(sessionId);
    }

    /// <summary>The session's mode by its hooks' word, or none when no hook has said since Deskbar started.</summary>
    public Maybe<SessionMode> ModeOf(string sessionId) => modes.TryGetValue(sessionId, out var mode) ? mode : Maybe<SessionMode>.None;

    /// <summary>A session's mode changed by its hooks' word or Deskbar's switch (ModeHeard).</summary>
    public IObservable<string> ModeChanges => modeChanges;

    // When each session's hooks last said a dialog opened in it (task 423db406): a permission request, Claude's multiple-choice
    // dialog, a question's Notification. A mode switch under way stops pressing Shift+Tab once one comes (ModeSwitch's header:
    // in a permission dialog Shift+Tab picks an answer). In memory only; read off the UI thread by the switch, hence immutable.
    ImmutableDictionary<string, DateTimeOffset> dialogsOpened = ImmutableDictionary<string, DateTimeOffset>.Empty;

    /// <summary>A session's hooks say a dialog opened in it now.</summary>
    public void DialogOpened(string sessionId)
    {
        var at = now();
        ImmutableInterlocked.Update(ref dialogsOpened, map => map.SetItem(sessionId, at));
    }

    /// <summary>Whether a dialog opened in the session at or after <paramref name="since"/>, by its hooks' word.</summary>
    public bool DialogOpenedSince(string sessionId, DateTimeOffset since) =>
        dialogsOpened.TryGetValue(sessionId, out var at) && at >= since;

    /// <summary>When each session last had a prompt of any kind (TurnStarted), for ClaudeActivity and ClaudeRunning.</summary>
    public IReadOnlyDictionary<string, DateTimeOffset> TurnsStarted => turnsStarted;

    // When each session's turn last ended, by its Stop hook (task 777a8519): with turnsStarted it tells the cap on running
    // sessions that a session `claude agents` still lists busy/working is only waiting on a background job of its own
    // (ClaudeRunning's header has the measurement). In memory only, kept per session until Deskbar restarts, like
    // turnsStarted; after a restart neither map knows the session and the list decides alone, as before.
    ImmutableDictionary<string, DateTimeOffset> turnsEnded = ImmutableDictionary<string, DateTimeOffset>.Empty;

    /// <summary>A session's turn ended: its Stop hook ran and Deskbar's reply let the stop through (RemoteControl.Answer),
    /// or its Interrupt hook ran (RemoteControl.TurnInterrupted, <paramref name="replied"/> false).</summary>
    /// <param name="replied">Whether the turn ended on a reply. False for an interrupted turn (task 5dd21d5c): Esc or a
    /// rewind before Claude said anything is no answer to a waiting task's question, so AnsweredInReply is not stored.</param>
    public void TurnEnded(string sessionId, bool replied = true)
    {
        var at = now();
        ImmutableInterlocked.Update(ref turnsEnded, map => map.SetItem(sessionId, at));
        // A turn that began after a waiting task's question was asked is the session's answer in its reply: stored on the
        // task so a Deskbar restart does not forget it (TaskBoard.AnsweredInReply, RepliedTasks.LastWordIsYours). Saves only
        // when such a task exists: a turn of a session whose task does not wait changes nothing. A session that keeps
        // working while its question is open (watching its pull request, say) saves once per turn it ends.
        if (replied && turnsStarted.TryGetValue(sessionId, out var started))
            CommitIfChanged(Board.AnsweredInReply(sessionId, started, at));
        // "Close when finished" (Deskbar task 4283d685): a turn that ended with a reply settles its task's mark. An
        // interrupted turn (Esc, a stop, Deskbar's reserve stop) is no finish, so the mark waits for a turn that is.
        // A turn that was running when Deskbar settled the task's question by itself is not the last either (Deskbar task
        // 9995a18c, AwaitsDeskbarWake): the wake that settle sent starts the turn whose end closes it. Kept marked, as a
        // paused turn is.
        if (replied)
        {
            var held = TurnPaused(sessionId) || Board.TaskOf(sessionId).Map(AwaitsDeskbarWake).GetValueOrDefault(false);
            AsHis(() => CommitIfChanged(Board.FinishedTurn(sessionId, at, held, makeId(), Merged)));
        }
        turns.OnNext(sessionId);
    }

    /// <summary>When each session's turn last ended (TurnEnded), for ClaudeRunning.</summary>
    public IReadOnlyDictionary<string, DateTimeOffset> TurnsEnded => turnsEnded;

    /// <summary>
    /// A session's transcript says its last turn ended at <paramref name="at"/> (ClaudeTranscript.TurnEndedAt), for a
    /// session whose hooks Deskbar has not heard since it started (Deskbar task d9e8af73): ClaudeSessions reads it once for
    /// each session `claude agents` lists working, so a restart does not count a session idling behind its own Monitor as
    /// running (ClaudeTranscript.TurnEndedAt has the measurement). Returns whether the mark was taken.
    /// </summary>
    /// <remarks>
    /// Only the mark: none of TurnEnded's own work (the answered-in-reply note, FinishedTurn), since that turn ended before
    /// this Deskbar ran and was dealt with, or not, then. Every reader of TurnsEnded still sees it, as it saw a Stop heard
    /// before a restart: "Close when finished"'s tick (ClaudeSessions.ReserveStop, FinishedCloseTick) may then settle a task
    /// still marked, after checking the pause and the waiting comment again, which is what a heard Stop would have done.
    /// Never over a hook's word: a session either map
    /// already knows is left alone, because a hook heard since the start is at least as fresh as the file, and the file
    /// was read off the UI thread, so a prompt may have come in meanwhile.
    /// </remarks>
    public bool TurnEndedBeforeStart(string sessionId, DateTimeOffset at)
    {
        if (turnsStarted.ContainsKey(sessionId) || turnsEnded.ContainsKey(sessionId)) return false;
        ImmutableInterlocked.Update(ref turnsEnded, map => map.ContainsKey(sessionId) ? map : map.SetItem(sessionId, at));
        turns.OnNext(sessionId);
        return true;
    }

    // The quiet clock of StalledTasks: when each watched Claude task last had a session working on it. In memory only;
    // after a restart StalledTasks measures from the task's UpdatedAt instead (see its header).
    ImmutableDictionary<Guid, DateTimeOffset> lastBusy = ImmutableDictionary<Guid, DateTimeOffset>.Empty;

    // ASK BEFORE HANDING BACK (task 8710ac09, StalledTasks' header): when each quiet task's session was asked whether it
    // waits on Petre, and when a session last set each task's status line (SetStatusLine), changed or not. In memory only:
    // a restart forgets an ask, and the session is simply asked again after its next 15 quiet minutes.
    ImmutableDictionary<Guid, DateTimeOffset> nudged = ImmutableDictionary<Guid, DateTimeOffset>.Empty;
    ImmutableDictionary<Guid, DateTimeOffset> statusLinesHeard = ImmutableDictionary<Guid, DateTimeOffset>.Empty;
    // Each Claude task's run of asks answered back to back (Deskbar task ac886ef1, StalledTasks' header): its next ask waits
    // twice as long as the last, up to StalledTasks.MaxAfter. In memory only: a restart starts every run over.
    ImmutableDictionary<Guid, AskStreak> askStreaks = ImmutableDictionary<Guid, AskStreak>.Empty;
    // THE ASK AFTER A SNOOZE SAYS WHEN THE SNOOZE ENDED (Deskbar task 7f745ad8, report #153). A session snoozed its task for
    // 2 hours three times on 2026-12-18, and each time the ask came 15 minutes after the snooze ended, as it should. But the
    // ask only said "no session has worked on it for 15 minutes", so the session took its snoozes for ignored and reported a
    // bug. So WakeDue keeps, per task, the end of the snooze that ran out and when it woke the task (which is then the
    // task's UpdatedAt), until anything newer is heard about the task (SnoozeEndedOf). In memory like the clocks above: a
    // restart between the end and the ask costs only that sentence.
    ImmutableDictionary<Guid, (DateTimeOffset End, DateTimeOffset Woken)> snoozesEnded =
        ImmutableDictionary<Guid, (DateTimeOffset End, DateTimeOffset Woken)>.Empty;

    // The end of the task's snooze, local, while nothing was written on the task since; null otherwise. A snooze past its
    // end that WakeDue has not cleared yet counts too: after the PC slept through the end, the poll can come first.
    DateTimeOffset? SnoozeEndedOf(Guid id)
    {
        var task = Board.Tasks.FirstOrDefault(t => t.Id == id);
        if (task is null) return null;
        if (task.SnoozedUntil.HasValue)
            return task.SnoozedUntil.Value <= now() ? TimeZoneInfo.ConvertTime(task.SnoozedUntil.Value, Zone) : null;
        return snoozesEnded.TryGetValue(id, out var snooze) && task.UpdatedAt <= snooze.Woken
            && !(statusLinesHeard.TryGetValue(id, out var said) && said > snooze.Woken)
                ? TimeZoneInfo.ConvertTime(snooze.End, Zone)
                : null;
    }

    readonly Subject<Guid> stalledNudges = new();

    /// <summary>
    /// The quiet tasks whose session is to be asked now whether it waits on Petre (StalledTasks), for the app's
    /// CommentWaker to deliver on a comment's roads with SessionBriefing.StalledNudge.
    /// </summary>
    public IObservable<Guid> StalledNudges => stalledNudges;

    /// <summary>The task's latest stalled ask, for its words (SessionBriefing.StalledNudge); null when none is remembered.</summary>
    public AskStreak? StalledAskOf(Guid id) => askStreaks.TryGetValue(id, out var ask) ? ask : null;

    /// <summary>
    /// Whether the task's session is still to be asked whether it waits on Petre: the ask stands (StalledNudges) and the task
    /// is still Claude's and In progress. CommentWaker asks just before it delivers an ask that waited for a slot (Deskbar
    /// task bb52a87a), so one the session answered meanwhile, or whose task moved on, is dropped and wakes nobody.
    /// </summary>
    // Not a snoozed one either (Deskbar task 8514ef26, report #120): an ask that waited for a slot while the session or the
    // user snoozed the task would otherwise still go, though StalledTasks never asks a snoozed task.
    public bool StillAsked(Guid id) =>
        nudged.ContainsKey(id)
        && Board.Tasks.Any(t => t.Id == id && t is { IsOpen: true, Status: TaskStatus.InProgress, IsSnoozed: false } && t.Assignee.IsClaude);

    // WAITING FOR A SLOT (Deskbar task bb52a87a): the tasks with one of Deskbar's own messages held in the app's CommentWaker
    // for a free slot under the usage pace, as it last reported them (WaitingForSlot). StalledTasks treats them as waiting
    // their turn, not as quiet, and the panel shows them under "Waiting for a slot". In memory only, like the held queue
    // itself: a restart empties both, and the quiet rule asks again from UpdatedAt.
    ImmutableHashSet<Guid> slotted = ImmutableHashSet<Guid>.Empty;

    /// <summary>
    /// CommentWaker reports which tasks have a message of Deskbar's waiting for a slot (Deskbar task bb52a87a, see
    /// `slotted`). A change pulses Changed, so the panel moves the task in or out of "Waiting for a slot"; the same set
    /// again does nothing.
    /// </summary>
    public void WaitingForSlot(IEnumerable<Guid> taskIds) => WaitingForSlot(taskIds, ImmutableDictionary<Guid, string>.Empty);

    /// <summary>
    /// The same report, with the held tasks whose wake the USAGE holds rather than a slot (Deskbar task a70d8864, see
    /// `usageHeld`): each with the words for what holds it ("week reserve until Fri 10:00"). A change of either pulses
    /// Changed, so the panel moves the task between "Waiting for a slot" and "Usage limit".
    /// </summary>
    public void WaitingForSlot(IEnumerable<Guid> taskIds, IReadOnlyDictionary<Guid, string> heldByUsage)
    {
        var next = taskIds.ToImmutableHashSet();
        // Only the tasks that wait at all can wait for the usage: a stray id would file a task under Usage limit that no
        // held message stands behind.
        var nextUsage = heldByUsage.Where(pair => next.Contains(pair.Key)).ToImmutableDictionary();
        if (next.SetEquals(slotted) && nextUsage.Count == usageHeld.Count
            && nextUsage.All(pair => usageHeld.TryGetValue(pair.Key, out var words) && words == pair.Value)) return;
        slotted = next;
        usageHeld = nextUsage;
        changed.OnNext(Unit.Default);
    }

    /// <summary>
    /// Whether a message of Deskbar's for the task waits in CommentWaker (WaitingForSlot), for a slot or for the usage. The
    /// stall rule and the keep-warm rounds read this: either way the task waits its turn, it has not gone quiet.
    /// </summary>
    public bool WaitsForSlot(Guid id) => slotted.Contains(id);

    // WAITING FOR THE USAGE, NOT A SLOT (Deskbar task a70d8864). Measured on 2026-12-15: the week at 99% held eight iam.ge
    // tasks' wakes (a merge's news, a stall ask) in CommentWaker, and the panel filed every one under "Waiting for a slot"
    // with "its wake waits for a free slot", which reads as Deskbar idling while nothing ran. What held them was the week
    // reserve, and no slot would free before its reset. (The pace's own sum counts as the usage too, as it does for a
    // queued start's line in InboxMarks.WaitsForLimit, though a slot frees there once a running session ends.) CommentWaker now says which of the tasks it reports wait because
    // the usage holds Deskbar's messages (ClaudeSessions.MessagesHeldByUsage, a usage reason by UsagePace.IsUsageReason)
    // or because their session went cold past the reserve's line (its ColdReason), with those words. The panel puts such a
    // task under Usage limit (InboxMarks.WaitsForLimit) and `task list` gives the words in waitsToStart. In memory only, as
    // `slotted` is.
    ImmutableDictionary<Guid, string> usageHeld = ImmutableDictionary<Guid, string>.Empty;

    /// <summary>
    /// Why the usage holds the task's waiting wake (see `usageHeld`): the pace's or the reserve's words; none when nothing of
    /// Deskbar's waits for the task, or it waits only for a slot.
    /// </summary>
    public Maybe<string> WakeHeldByUsage(Guid id) => usageHeld.TryGetValue(id, out var words) ? words : Maybe<string>.None;

    /// <summary>Whether a message of Deskbar's waits for the task because of the usage, not a slot (WakeHeldByUsage).</summary>
    public bool WakeWaitsForUsage(Guid id) => usageHeld.ContainsKey(id);

    // A COMMENT NOT PICKED UP (task 9174d637): per task, what the page's header says in place of "Claude is idle" while a
    // comment of the user's that its session took started no turn (the app's CommentWaker, NotPickedUp). In memory only,
    // like the hand-overs it describes.
    ImmutableDictionary<Guid, string> notPickedUp = ImmutableDictionary<Guid, string>.Empty;

    /// <summary>
    /// CommentWaker reports the header's words per task for comments not picked up (task 9174d637, see `notPickedUp`). A
    /// change pulses Changed, so an open page redraws its header; the same words again do nothing.
    /// </summary>
    public void NotPickedUp(IReadOnlyDictionary<Guid, string> words)
    {
        var next = words.ToImmutableDictionary();
        if (next.Count == notPickedUp.Count && next.All(pair => notPickedUp.TryGetValue(pair.Key, out var was) && was == pair.Value)) return;
        notPickedUp = next;
        changed.OnNext(Unit.Default);
    }

    /// <summary>What the task's header says while a comment of the user's was not picked up (NotPickedUp), if one was.</summary>
    public Maybe<string> NotPickedUpWords(Guid id) => notPickedUp.TryGetValue(id, out var words) ? words : Maybe<string>.None;

    // A QUESTION WAITING ON A DEPLOY IS CHECKED (task 6a4104c0, DeployWaits' header): when a check was last sent off per task,
    // in memory only. Which checks reached their session is the wake ledger's to say, across restarts (WakeEntries).
    ImmutableDictionary<Guid, DateTimeOffset> deployTried = ImmutableDictionary<Guid, DateTimeOffset>.Empty;
    readonly Subject<Guid> deployChecks = new();

    /// <summary>The wake ledger's entries (WakeLog.Entries), set by the app once: DeployWaits reads the deploy checks that went out.</summary>
    public Func<IReadOnlyList<WakeEntry>> WakeEntries { private get; set; } = () => [];

    /// <summary>
    /// The tasks waiting on the user for a deploy whose idle session is to be woken now to check it (DeployWaits), for the
    /// app's CommentWaker to deliver quietly with SessionBriefing.DeployCheck.
    /// </summary>
    public IObservable<Guid> DeployChecks => deployChecks;

    /// <summary>
    /// Whether the task still waits on a deploy its session can check (DeployWaits.WaitsOnDeploy): asked again just
    /// before delivery, so a check that waited behind another delivery is dropped once the question was answered.
    /// </summary>
    public bool StillWaitsOnDeployCheck(Guid id) =>
        Board.Tasks.FirstOrDefault(t => t.Id == id) is { } task && DeployWaits.WaitsOnDeploy(task, arrivals, NeedsNoDeployReport);

    // DESKBAR WATCHES THE PULL REQUESTS (Deskbar task c8e6967d, spec docs/superpowers/specs/2026-11-27-repo-watcher-design.md,
    // rules in RepoWatch). The watch's memory lives here, IN MEMORY ONLY and never saved: a restart starts from
    // RepoWatchState.Empty, so a pull request GitHub still cannot land is told again. The one exception is the list of
    // followed merges, saved to follows.json and taken back at start (RestoreFollows below, task 425d78cb): a merge in the
    // middle of being followed used to be left to its session, which had been told not to wait and so waited for nothing. RepoWatchPoll feeds Watched and Followed with the pure rules' answers; CommentWaker delivers WatchNudges.
    RepoWatchState watch = RepoWatchState.Empty;
    readonly Subject<WatchNudge> watchNudges = new();
    IReadOnlyList<RedRun> redRuns = [];

    /// <summary>The watch's memory: what it saw, which merges it follows and when each repository last answered.</summary>
    public RepoWatchState Watch => watch;

    // THE FOLLOWS OUTLIVE A RESTART (task 425d78cb, FollowsFile): the rest of the watch's memory stays in memory only, as
    // above, but a follow lost to a restart leaves its session waiting for a nudge nothing will send. In Deskbar's own
    // repository that is the common case: the merge's Release run publishes a release and Deskbar updates itself into it.
    readonly Subject<IReadOnlyList<FollowedMerge>> followsChanged = new();

    /// <summary>The followed merges each time the list changes (a merge followed, a follow ended): the app saves them.</summary>
    public IObservable<IReadOnlyList<FollowedMerge>> FollowsChanged => followsChanged;

    /// <summary>
    /// Takes back the follows saved before a restart (task 425d78cb): each one not already followed and whose task is on
    /// the board joins Following, so the next poll looks at its runs and wakes its session as if Deskbar had never stopped.
    /// A task gone or finished since is dropped by that poll (RepoWatch.Drop), and the three-hour limit counts from the merge.
    /// </summary>
    public void RestoreFollows(IReadOnlyList<FollowedMerge> follows) =>
        StoreWatch(watch with
        {
            Following = [.. watch.Following, .. follows
                .Where(m => Board.Tasks.Any(t => t.Id == m.TaskId))
                .Where(m => !watch.Following.Any(o => o.TaskId == m.TaskId && o.Link.Key == m.Link.Key))
                .DistinctBy(m => (m.TaskId, m.Link.Key))],
        });

    // THE RED MAINS OUTLIVE A RESTART TOO (task 53e2e06b, RedMainsFile): a red main in another repository stays red through
    // several of Deskbar's own updates, and losing it lost the tasks waiting for "main is green again".
    readonly Subject<IReadOnlyDictionary<string, RedMain>> redMainsChanged = new();

    /// <summary>The red mains each time one starts, changes (owner, waiting list, head) or ends: the app saves them.</summary>
    public IObservable<IReadOnlyDictionary<string, RedMain>> RedMainsChanged => redMainsChanged;

    /// <summary>
    /// Takes back the red mains saved before a restart (task 53e2e06b): each repository's joins RedMains unless the watch
    /// already has one there, and the next poll of that repository carries it (RepoWatch.MainStep), so its waiters hear
    /// when main is green and its owner is not told again.
    /// </summary>
    public void RestoreRedMains(IReadOnlyDictionary<string, RedMain> reds) =>
        StoreWatch(watch with
        {
            RedMains = reds.Where(kv => !watch.RedMains.ContainsKey(kv.Key)).Concat(watch.RedMains).ToDictionary(),
        });

    /// <summary>
    /// A task's session takes main's fix because its own merge broke main (Deskbar-reports #135, `task red-main take`,
    /// RepoWatch.TakeRedMain): stores the red main's new owner (saved through RedMainsChanged) and tells the previous owner
    /// to leave it; with <paramref name="share"/> (`task red-main share`, report #139) the task fixes a part alongside the
    /// owner instead, and the owner itself asks the others to fix their parts (report #171), only those whose pull requests
    /// are in <paramref name="pulls"/> when it names some. The text is the session's reply.
    /// </summary>
    public Result<string> TakeRedMain(Guid taskId, Maybe<string> repository, bool share = false, IReadOnlyCollection<int>? pulls = null) =>
        RepoWatch.TakeRedMain(watch, Board, taskId, repository, share, pulls)
            .Tap(taken => StoreWatch(taken.State))
            .Tap(taken => taken.Nudges.ToList().ForEach(watchNudges.OnNext))
            .Map(taken => taken.Text);

    // THE SIGHTINGS OF OPEN PULL REQUESTS OUTLIVE A RESTART TOO (Deskbar-reports #146 and #152, WatchMemoryFile,
    // RepoWatch.Memory.cs): "merged" is told only of a pull request seen Open before, and "the checks finished" only on a
    // head seen unfinished before, so a restart between the sighting and the event lost the nudge. Saved only when what
    // RepoWatch.Remembered keeps changes (a pull request joins or leaves flight, a push, checks starting or ending), so
    // the minute's poll by itself writes nothing.
    readonly Subject<IReadOnlyList<RememberedPull>> watchMemoryChanged = new();

    /// <summary>The open pull requests the watch has seen (RepoWatch.Remembered), each time that changes: the app saves them.</summary>
    public IObservable<IReadOnlyList<RememberedPull>> WatchMemoryChanged => watchMemoryChanged;

    /// <summary>
    /// Takes back the sightings saved before a restart (RepoWatch.Restored), before the first poll: a pull request that
    /// merged, or whose checks finished, while Deskbar was off is told by that poll as if Deskbar had never stopped.
    /// </summary>
    public void RestoreWatchMemory(IReadOnlyList<RememberedPull> pulls) => StoreWatch(RepoWatch.Restored(watch, Board, pulls, now()));

    /// <summary>
    /// Forgets the sightings of pull requests no longer in flight (RepoWatch.Pruned), at every tick of the repository
    /// watch: a task that comes back to flight later sees its pull request afresh, not news that ended long ago. Also
    /// saves the file when only the board changed (a task left flight), since StoreWatch compares with the last save.
    /// </summary>
    public void PruneWatch()
    {
        var pruned = RepoWatch.Pruned(watch, Board);
        if (!ReferenceEquals(pruned, watch)) StoreWatch(pruned);
        else SaveWatchMemoryIfChanged();
    }

    // What watch-memory.json holds now (the last RepoWatch.Remembered sent to WatchMemoryChanged). Compared with the
    // memory as it is, not with the memory before one change, so a change of the board alone is saved too (review
    // finding: a task leaving flight left its pull request in the file, and a restart brought it back).
    IReadOnlyList<RememberedPull> lastRemembered = [];

    void SaveWatchMemoryIfChanged()
    {
        var remembered = RepoWatch.Remembered(watch, Board);
        if (remembered.SequenceEqual(lastRemembered)) return;
        lastRemembered = remembered;
        watchMemoryChanged.OnNext(remembered);
    }

    /// <summary>The messages the watch sends to sessions. They leave no thread line, delivered or not.</summary>
    public IObservable<WatchNudge> WatchNudges => watchNudges;

    /// <summary>
    /// Sends a message to a task's session on the watch's quiet road (CommentWaker), from outside the repository watch:
    /// the app's ClaudeSessions wakes a session that stopped on a usage limit's wrap_up note this way (task e948b383).
    /// </summary>
    public void SendWatchNudge(WatchNudge nudge) => watchNudges.OnNext(nudge);

    /// <summary>The failed runs on followed merge commits that were not yet a day old, the newest 50 (ManagerWakes reads them).</summary>
    public IReadOnlyList<RedRun> RedRuns => redRuns;

    /// <summary>Takes one repository's poll: stores the new memory, then announces each nudge (after the state is stored).</summary>
    public void Watched(RepoWatchStep step)
    {
        StoreWatch(step.State);
        // The deploy pull requests whose merge or close this step tells (task 1565789d) are kept on their tasks first, and
        // saved, so neither the next poll nor a restart tells the session the same thing again.
        CommitIfChanged(step.DeployEnded
            .GroupBy(e => e.TaskId)
            .Aggregate(Board, (board, g) => board.DeployPullRequestsEnded(g.Key, g.Select(e => e.Key).ToArray())));
        step.Nudges.ToList().ForEach(watchNudges.OnNext);
        // Only after a poll's answer (RepoWatchStep.Polled), not the blind-spell steps applied before and after it.
        if (step.Polled) StartRedMainFixes();
    }

    // A RED MAIN NOBODY CAN OWN GETS A TASK, STARTED AT ONCE (Deskbar task adf1e10d; the rules and their reasons are in
    // RepoWatch.RedMainFixTask.cs). After each poll is stored: each red main FixTasksWanted names gets a Claude task, made
    // with its description in one save, and the watch's memory records it as that red main's fix task (awaited until its
    // session joins) before the start is announced, so the next poll never makes a second one. The app starts the
    // session quietly on RedMainFixStarts. A task that cannot be made is left for the next poll to try again.
    void StartRedMainFixes() =>
        RepoWatch.FixTasksWanted(watch, Board, now()).ToList().ForEach(wanted =>
            Made(at => Board.AddRedMainFix(wanted.Title, wanted.Anchor.Id, at, makeId()), wanted.Description)
                .Tap(made => StoreWatch(RepoWatch.WithFixTask(watch, wanted.Repository, made.Id)))
                .Tap(made => redMainFixStarts.OnNext(new RedMainFixStart(made, wanted.Folder))));

    readonly Subject<RedMainFixStart> redMainFixStarts = new();

    /// <summary>The fix tasks Deskbar made for red mains nobody could own (StartRedMainFixes); the app starts a session on each.</summary>
    public IObservable<RedMainFixStart> RedMainFixStarts => redMainFixStarts;

    /// <summary>Takes one look at a followed merge: stores the memory, keeps any red run (50 at most, a day old at most) and announces the nudges.</summary>
    public void Followed(FollowStep step)
    {
        StoreWatch(step.State);
        var since = now() - TimeSpan.FromDays(1);
        redRuns = [.. redRuns.Concat(step.Red).Where(r => r.At > since).TakeLast(50)];
        step.Nudges.ToList().ForEach(watchNudges.OnNext);
    }

    // A TASK'S PAGE NAMES THE RUN ITS SESSION WAITS FOR (task 6467ebcd, RepoWatch.RunWaitOf) in place of "Claude is idle".
    // The words come from the watch's memory, which is not the board, so a change to them pulses Changed here and an open
    // page redraws its header. Only a change in what some task's page would say: the watch answers every minute and
    // rebuilds its memory each time, so comparing the memory itself would redraw every page once a minute for nothing.
    void StoreWatch(RepoWatchState next)
    {
        var before = watch;
        watch = next;
        // The follows are saved apart from the rest of the memory (FollowsFile, task 425d78cb): told only when the list
        // itself changed, a merge followed or a follow ended, so the minute's looks write nothing.
        if (!before.Following.SequenceEqual(next.Following)) followsChanged.OnNext(next.Following);
        // The red mains likewise (RedMainsFile, task 53e2e06b): only when one started, changed or ended, never per minute.
        if (!SameRedMains(before.RedMains, next.RedMains)) redMainsChanged.OnNext(next.RedMains);
        // The sightings of open pull requests likewise (WatchMemoryFile, Deskbar-reports #146 and #152): only when what is
        // kept differs from the last save.
        SaveWatchMemoryIfChanged();
        var changedWait = before.Following.Concat(next.Following)
            .Select(m => m.TaskId)
            .Distinct()
            .Any(id => RunWaitOf(before, id) != RunWaitOf(next, id));
        // A red main's owner or the tasks told to wait for it changed (task ac76f81c, RedMainFixes): the Inbox moves the
        // owner's merge to Fixes red main, or back, and its line's count, so the board repaints as for a changed wait.
        // A repository's watch going blind or coming back (task a009b01f): the bar's line about it appears or goes.
        // A pull request turning green, or a green one merged or closed (Deskbar task 626a3527): the project line's merge
        // chip counts the green open ones (InboxProjects.GreenPulls), so the board repaints for it too.
        // A pull request red with main going running or green, or red again, and its fix's checks (Deskbar-reports #169,
        // RedMainWaits): the line's lead words and the page's band follow them.
        if (changedWait || RedFixesOf(before) != RedFixesOf(next) || BlindOf(before) != BlindOf(next)
            || RedMainWaits.SignatureOf(before) != RedMainWaits.SignatureOf(next)
            || InboxProjects.GreenKeys(before) != InboxProjects.GreenKeys(next)
            // A project line's red main chip (Deskbar task f4561130): a red main's new run, or its repository's watch
            // turning fresh or stale (InboxProjects.RedMainFreshFor), both read at this moment.
            || RedMainChipsChanged(before, next)) changed.OnNext(Unit.Default);
    }

    // Both sides read at one moment, so only a change in the watch itself, or a freshness crossing since the last look,
    // counts (StoreWatch runs on every answer, about once a minute while anything is in flight).
    bool RedMainChipsChanged(RepoWatchState before, RepoWatchState next)
    {
        var at = now();
        return InboxProjects.RedMainKeys(before, at) != InboxProjects.RedMainKeys(next, at);
    }

    // The blind repositories' spells as one comparable string (see StoreWatch). Their start and who was told: the bar's line
    // shows only past BlindAfter, which is when the first tasks are told, so a change of BlindTold is when it should appear.
    static string BlindOf(RepoWatchState state) =>
        string.Join(';', state.BlindTold.Keys.Order(StringComparer.Ordinal).Select(k => $"{k}:{state.FailingSince.GetValueOrDefault(k):O}"));

    /// <summary>
    /// The repositories whose pull request watch cannot read GitHub (RepoWatch.Blind, task a009b01f), with when its looks
    /// began failing: the bar says so while any is listed.
    /// </summary>
    public IReadOnlyList<(string Repository, DateTimeOffset Since)> BlindWatch => RepoWatch.Blind(watch, Board, now());

    static bool SameRedMains(IReadOnlyDictionary<string, RedMain> a, IReadOnlyDictionary<string, RedMain> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var other) && kv.Value == other);

    // The red mains' owners, the tasks sharing their fix (report #139) and who waits on each, as one comparable string
    // (see StoreWatch). The sharers count: a share moves the sharer's merge ask to Fixes red main.
    static string RedFixesOf(RepoWatchState state) =>
        string.Join(';', state.RedMains.OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => $"{kv.Key}:{kv.Value.Owner.Map(o => o.ToString()).GetValueOrDefault("")}:{string.Join(',', kv.Value.Sharers)}:{string.Join(',', kv.Value.Told.Select(t => t.TaskId).Distinct().Order())}"));

    // What a task's page says it waits for, as one comparable string (the words and the run's link), or null for none.
    static string? RunWaitOf(RepoWatchState state, Guid id) =>
        RepoWatch.RunWaitOf(state, id).Map(w => $"{w.Words}|{w.Run.Map(r => r.Url).GetValueOrDefault()}").GetValueOrDefault();

    /// <summary>What the task's session waits for while Deskbar follows its merge's runs (task 6467ebcd, RepoWatch.RunWaitOf).</summary>
    public Maybe<RunWait> RunWait(Guid id) => RepoWatch.RunWaitOf(watch, id);

    /// <summary>Whether Deskbar watches this task's pull request now (RepoWatch.Watched): the prompt line says so to the session.</summary>
    public bool IsWatched(TaskItem task) => RepoWatch.Watched(watch, task, now());

    // A SET-ASIDE QUESTION IS WRITTEN AFRESH, NOT PUT BACK AS IT WAS (task 0cac3082). Petre, 2026-11-26: "claude should
    // regenerate the message if it needs my attention when the task gets to waiting on me", and "previous messages are
    // not good enough". Seen on task f7ac687c: its question "merge 629 and deskbar-site 16" was set aside while the session
    // worked on his comment, the session stopped without asking again, and the quiet poll put the old text back twenty
    // minutes after deskbar-site 16 had merged, so the bar asked him to merge a pull request that was already in.
    //
    // So when RepliedTasks.Restore finds a set-aside question whose sessions are all quiet, Deskbar first asks the session
    // to look at the facts and ask again with what the user must do NOW (Regenerations, delivered by the app's
    // CommentWaker with SessionBriefing.Regenerate), and leaves the task In progress meanwhile. The old text comes back
    // only as a fallback: at once when no session can be reached (RegenerateUndelivered), or once RegenerateGrace has
    // passed with every session quiet again and still no `task ask` or `task answered`. A question is never lost, it is
    // only no longer put back without a look. In memory only: after a restart the session is simply asked once more.
    ImmutableDictionary<Guid, DateTimeOffset> regenerating = ImmutableDictionary<Guid, DateTimeOffset>.Empty;
    readonly Subject<Guid> regenerations = new();

    /// <summary>
    /// How long a session asked to write its set-aside question afresh has before the old text comes back anyway. Long
    /// enough for a resume to start and the session to show busy (a few seconds, measured for comments), short enough that
    /// a question nobody rewrites is not hidden for long.
    /// </summary>
    public static readonly TimeSpan RegenerateGrace = TimeSpan.FromMinutes(2);

    /// <summary>
    /// The tasks whose session is to write its set-aside question afresh now (see the comment on `regenerating`), for the
    /// app's CommentWaker to deliver on a comment's roads with SessionBriefing.Regenerate. Announced after the board is saved.
    /// </summary>
    public IObservable<Guid> Regenerations => regenerations;

    /// <summary>
    /// The request to write the question afresh could not reach any session of the task (CommentWake found none): nobody
    /// can rewrite it, so the question comes back to Petre now, as it stood, instead of after RegenerateGrace.
    /// </summary>
    /// <summary>
    /// Whether the task's session is still to write its set-aside question afresh: asked (Regenerations) and the question
    /// still set aside. A request that waited in the waker's queue past RegenerateGrace, or behind the session's own
    /// `task ask`, is no longer due, and the waker drops it rather than tell the session something no longer true.
    /// </summary>
    public bool IsRegenerating(Guid id) =>
        regenerating.ContainsKey(id)
        && Board.Tasks.Any(t => t.Id == id && t is { IsOpen: true, Status: TaskStatus.InProgress, QuestionSetAside.HasValue: true });

    public void RegenerateUndelivered(Guid id)
    {
        if (!regenerating.ContainsKey(id)) return;
        regenerating = regenerating.Remove(id);
        var next = Board.RestoreQuestion(id, now());
        if (ReferenceEquals(next, Board)) return;
        trace?.Invoke($"tasks: restored the set-aside question of {Line(next, id)}, no session could be asked to write it afresh");
        Commit(next);
    }

    /// <summary>
    /// The ask could not reach any session of the task (CommentWake found none to wake): nobody can answer, so the task
    /// comes to Petre now instead of after StalledTasks.Answer. Only a task still Claude's and still asked is moved.
    /// </summary>
    public void NudgeUndelivered(Guid id)
    {
        if (!nudged.ContainsKey(id)) return;
        nudged = nudged.Remove(id);
        // unreached (Deskbar task a72cc5e5): its status line says that no session can be reached, so the bar shows it.
        var next = Board.HandBack(id, now(), unreached: true);
        if (ReferenceEquals(next, Board)) return;
        trace?.Invoke($"tasks: handed back {Line(next, id)}, the ask could not reach any of its sessions");
        Commit(next);
    }

    /// <summary>
    /// Stalled tasks (StalledTasks; spec docs/superpowers/specs/2026-11-23-stalled-claude-tasks-design.md): called on
    /// every poll of Claude Code's session list with the ids of the sessions working now. A Claude task quiet for
    /// StalledTasks.After goes to Petre, a handed-back task whose session works again goes back to Claude. Saves and
    /// pulses only when a task changed hands, and traces each move.
    /// </summary>
    /// <param name="limitHeld">
    /// Sessions stopped on a usage limit that has not reset yet (StalledTasks.Step's parameter of the same name): their
    /// tasks wait for the limit and are neither asked nor handed back. Left out, none is.
    /// </param>
    /// <param name="holdAsks">The cap on running task sessions is reached: no stalled ask, no hand-back and no deploy check this poll (StalledTasks.Step, DeployWaits.Step).</param>
    /// <param name="askInTurn">The usage pace holds the slots: at the cap a quiet task is still asked, and the ask waits its turn for a slot (StalledTasks.Step).</param>
    /// <param name="holdDeployChecks">
    /// No deploy check this poll (DeployWaits.Step); none: as <paramref name="holdAsks"/>. Apart from it since Deskbar task
    /// c200edf4: the busy machine holds the asks but not the deploy checks, which only read a version page.
    /// </param>
    // turnHeld (task 5c939199): the sessions whose resume the keeper will make in turn, or that wait for the reserve's
    // carry-on; a went-quiet task whose latest session is one of them goes back to Claude (StalledTasks.Step).
    // ownJob (Deskbar task 8a915875): the sessions of polledBusy whose turn is over and that only wait on a background job
    // of their own. Only the stalled step reads them apart (asked after StalledTasks.AfterOwnJob); the other rules here still
    // see them busy, as before.
    // jobs (Deskbar task 94286255): the commands and Monitors each of those still has running (BackgroundWork.WaitJobs).
    public void Stalled(IReadOnlySet<string> polledBusy, IReadOnlySet<string> working, IReadOnlySet<string>? limitHeld = null, bool holdAsks = false,
        bool askInTurn = false, IReadOnlySet<string>? turnHeld = null, IReadOnlySet<string>? ownJob = null, bool? holdDeployChecks = null,
        IReadOnlyDictionary<string, IReadOnlySet<string>>? jobs = null)
    {
        // A session just handed a Stop nudge through its inbox (task 8710ac09, RemoteControl.Nudge) is idle for a second or
        // two until its waiter wakes it. Counted busy for NudgeGrace, so a poll in that gap does not take it for a session
        // that went quiet without settling its question and set off a second ask on top of the nudge (review of the branch).
        var since = now() - NudgeGrace;
        var justNudged = nudgesSent.Where(pair => pair.Value > since).Select(pair => pair.Key).ToHashSet();
        var busy = polledBusy.Union(justNudged).ToHashSet();
        // A session just nudged counts busy even if the list still shows its old turn over: the nudge is its next prompt.
        var waitingOnOwnJob = (ownJob ?? new HashSet<string>()).Where(id => !justNudged.Contains(id)).ToHashSet();
        // First the questions Deskbar set aside whose sessions are quiet again without having asked or settled them
        // (RepliedTasks.Restore, task 8bd18246). The session is asked once to write the question afresh (task 0cac3082, see
        // `regenerating`); only when that ask has had RegenerateGrace and the sessions are quiet again does the question
        // wait on Petre as it stood. A task that is no longer set aside (asked again, answered, done) is forgotten here.
        var quiet = RepliedTasks.Restore(Board, busy);
        regenerating = regenerating.RemoveRange(regenerating.Keys.Where(id =>
            !Board.Tasks.Any(t => t.Id == id && t is { IsOpen: true, Status: TaskStatus.InProgress, QuestionSetAside.HasValue: true })).ToArray());
        var toRegenerate = quiet.Where(id => !regenerating.ContainsKey(id)).ToArray();
        regenerating = regenerating.SetItems(toRegenerate.Select(id => KeyValuePair.Create(id, now())));
        toRegenerate.ToList().ForEach(id => trace?.Invoke($"tasks: asked the session of {Line(Board, id)} to write its set-aside question afresh"));
        quiet.Where(id => !toRegenerate.Contains(id) && now() - regenerating[id] >= RegenerateGrace).ToList().ForEach(id =>
        {
            regenerating = regenerating.Remove(id);
            var next = Board.RestoreQuestion(id, now());
            if (ReferenceEquals(next, Board)) return;
            trace?.Invoke($"tasks: restored the set-aside question of {Line(next, id)}, its session was asked to write it afresh and did not");
            Commit(next);
        });
        // Then the waiting tasks Claude works on again after Petre's reply (RepliedTasks.SetAside): set aside, they are In
        // progress and Claude's, so the stalled step below already sees them worked on and starts their clock.
        RepliedTasks.SetAside(Board, working, prompted).ToList().ForEach(found =>
        {
            var at = now();
            var next = Board.SetQuestionAside(found.TaskId, found.Question, RepliedTasks.Note(found.Question), at, makeId());
            if (ReferenceEquals(next, Board)) return;
            trace?.Invoke($"tasks: set the question of {Line(next, found.TaskId)} aside, its session works on it again after a reply");
            Commit(next);
        });
        // A task whose merge Deskbar follows is quiet on purpose and is neither asked nor handed back (Deskbar task c8e6967d).
        // The tasks whose wake waits for a slot (Deskbar task bb52a87a) wait their turn and are not quiet.
        // A Claude task in progress waiting for a merge the user cannot make (task 4d890f8c, MergePermissions.Awaits: its own
        // pull request known open, in a repository GitHub gives the user no push access to) is quiet on purpose too.
        var othersMerge = Board.Tasks
            .Where(t => t is { IsOpen: true, Status: TaskStatus.InProgress } && t.Assignee.IsClaude && MergePermissions.Awaits(t, StateOf, CanMerge))
            .Select(t => t.Id).ToHashSet();
        var step = StalledTasks.Step(Board, busy, working, lastBusy, now(), nudged, statusLinesHeard,
            Watch.Following.Select(m => m.TaskId).ToHashSet(), limitHeld, holdAsks, askInTurn, turnHeld, slotted, waitingOnOwnJob, othersMerge, askStreaks,
            jobs, WorkSince());
        // Deskbar task 7f745ad8: an ask that follows a snooze says when it ended. The ends something newer was heard after go.
        snoozesEnded = snoozesEnded.RemoveRange(snoozesEnded.Keys.Where(id => SnoozeEndedOf(id) is null).ToArray());
        step = step with { Streaks = step.Streaks.SetItems(step.Nudge.Select(id => KeyValuePair.Create(id, step.Streaks[id] with { SnoozeEnded = SnoozeEndedOf(id) }))) };
        lastBusy = step.LastBusy;
        // A task whose session is asked to write its set-aside question afresh is not ALSO asked whether it is stalled
        // (review of task 0cac3082): after a Deskbar restart the quiet clock starts from UpdatedAt, so a task set aside long
        // ago would get both requests in one poll. The regenerate request has its own fallback (RegenerateGrace).
        var asking = regenerating.Keys.ToHashSet();
        nudged = step.Nudged.RemoveRange(asking);
        // An ask that is not sent leaves no streak either: with no ask standing it would read as answered (Deskbar task 94286255).
        askStreaks = step.Streaks.RemoveRange(step.Nudge.Where(asking.Contains));
        step = step with { Nudge = step.Nudge.Where(id => !asking.Contains(id)).ToArray() };
        // Only the tasks still watched keep their heard time; the rest would only grow the map.
        statusLinesHeard = statusLinesHeard.RemoveRange(statusLinesHeard.Keys.Where(id => !step.Board.Tasks.Any(t => t.Id == id && t.IsOpen)).ToArray());
        step.Nudge.Select(id => (step.OnOwnJob.Contains(id)
                // Deskbar task 8a915875: its session ended its turn and only waits on a job of its own, so it had the hour.
                ? $"tasks: asked the session of {Line(step.Board, id)} whether it waits on you, its session ended its turn and waited on a job of its own for {step.Streaks[id].Waited.TotalMinutes:0} minutes"
                // Deskbar task ac886ef1: the wait doubles with each ask answered in a row, so the trace names the one it had.
                : step.Streaks.TryGetValue(id, out var run) && run.Count > 1
                    ? $"tasks: asked the session of {Line(step.Board, id)} whether it waits on you, no session worked on it for {run.Waited.TotalMinutes:0} minutes, ask {run.Count} in a row"
                    : $"tasks: asked the session of {Line(step.Board, id)} whether it waits on you, no session worked on it for {StalledTasks.After.TotalMinutes:0} minutes")
                + (step.Streaks[id].SnoozeEnded is null ? "" : $", its snooze ended at {step.Streaks[id].SnoozeEndedText}"))
            // Since Deskbar task bb52a87a every hand-back here follows an ask that went unanswered.
            .Concat(step.HandedBack.Select(id => $"tasks: handed back {Line(step.Board, id)}, its session did not answer the ask in {StalledTasks.Answer.TotalMinutes:0} minutes"))
            .Concat(step.TakenBack.Select(id => $"tasks: taken back {Line(step.Board, id)}, its session works on it again"))
            // Task 5c939199: a went-quiet task whose session the keeper resumes in turn waits with Claude, not with Petre.
            .Concat(step.WaitsItsTurn.Select(id => $"tasks: taken back {Line(step.Board, id)}, its session waits its turn to resume"))
            // Deskbar task bb52a87a: a went-quiet task whose session was never asked gets its one ask, in turn.
            .Concat(step.Unasked.Select(id => $"tasks: taken back {Line(step.Board, id)}, it was handed back before every hand-back carried its ask, so its session is asked once in turn"))
            .ToList().ForEach(line => trace?.Invoke(line));
        CommitIfChanged(step.Board);
        // Announced after the board is saved, so the waker reads the task as it stands.
        step.Nudge.ToList().ForEach(stalledNudges.OnNext);
        toRegenerate.ToList().ForEach(regenerations.OnNext);
        // Last, the waiting tasks whose question waits on a deploy (task 6a4104c0): their idle session is woken on
        // DeployWaits' schedule to check whether it runs yet. Read from the board as saved above; changes nothing on it.
        // Held at the cap and on a usage limit like the stalled ask above (DeployWaits' A SLOT IS HELD): a check now could
        // only wait unread in a session nothing resumes.
        var checks = DeployWaits.Step(step.Board, busy, arrivals, NeedsNoDeployReport, now(), DeployWaits.CheckedAt(WakeEntries()), deployTried, limitHeld, holdDeployChecks ?? holdAsks);
        deployTried = checks.Tried;
        checks.Nudge.ToList().ForEach(id =>
        {
            trace?.Invoke($"tasks: woke the session of {Line(step.Board, id)} to check the deploy its question waits on");
            deployChecks.OnNext(id);
        });
    }

    static string Line(TaskBoard board, Guid id) =>
        $"{id.ToString()[..8]} \"{board.Tasks.Single(t => t.Id == id).Title}\"";

    /// <summary>An unknown live session becomes a task (TaskBoard.AdoptSession); one that has a task is refused.</summary>
    public Result<TaskItem> Adopt(ClaudeAgent agent, Maybe<Guid> workspace) =>
        Board.AdoptSession(agent, workspace, now(), makeId()).Map(made => InPlaceOfDeleted(made, agent.SessionId))
            .Tap(r => Commit(r.Board)).Map(r => r.Task);

    /// <summary>Frees the tasks of workspaces that no longer exist. Saves only when something changed.</summary>
    public void Prune(IReadOnlySet<Guid> knownWorkspaces)
    {
        if (Board.Tasks.Any(t => t.WorkspaceId.HasValue && !knownWorkspaces.Contains(t.WorkspaceId.Value)))
            Commit(Board.Prune(knownWorkspaces, now()));
    }

    // --- helpers ---

    /// <summary>Takes a successful change, saves and pulses; passes a failure through untouched.</summary>
    Result Apply(Result<TaskBoard> change) => change.Tap(Commit);

    Result ApplyIfChanged(Result<TaskBoard> change) => change.Tap(CommitIfChanged);

    void CommitIfChanged(TaskBoard board)
    {
        if (!ReferenceEquals(board, Board)) Commit(board);
    }

    /// <summary>
    /// The in-memory board is the truth for this run, so it changes even when the save fails: a full disk must
    /// not make the bar lie about what Petre just did. The failure is traced, never thrown.
    /// </summary>
    void Commit(TaskBoard board)
    {
        var before = Board;
        // Every status this change moved goes into its task's status log here, the one place every change passes
        // through (TaskStatusLog.cs has why it is not done in TaskBoard's own paths).
        // With who did it and why (Deskbar task 7cbffc3d, CauseInEffect and ReasonOf above).
        Board = TaskStatusLog.Logged(Board, board, now(), CauseInEffect, ReasonOf);
        // Board, not `board`: the status log entry this change just wrote is part of what is saved. Saving `board` left
        // it out until the next change, so a crash in between lost it (found in Deskbar task 3575eca8).
        var saved = store.Save(Board);
        if (saved.IsFailure) trace?.Invoke($"tasks: save failed: {saved.Error}");
        changed.OnNext(Unit.Default);
        // A task this change created is announced for the triage of new tasks (Added, TaskTriage). Here, because every
        // way a task is created (the add boxes, `task add`, `task later`, `task new`, `task subtask`) comes through this
        // one place; TaskTriage.Wanted then picks the ones it looks at.
        var known = before.Tasks.Select(t => t.Id).ToHashSet();
        Board.Tasks.Where(t => !known.Contains(t.Id)).Select(t => t.Id).ToList().ForEach(added.OnNext);
        // THE LAST SUBTASK WAKES ITS PARENT (Deskbar task a23a93e4, SubtaskWait): a parent whose last unfinished subtask
        // turned Done or closed in this change has its session woken to look over the whole and finish it. Here, because
        // every way a subtask finishes (its session's `task done`, Petre's tick, a status set by hand, a deploy recipe's
        // finish) comes through this one place. On the watch's quiet road (CommentWaker), so it leaves no thread line,
        // waits its turn under the usage pace like Deskbar's other messages, and is dropped if the parent turned Done or
        // closed while it waited. After the save and the pulse, so the woken session reads the board as it now is.
        SubtaskWait.NowFinished(before, Board).ToList().ForEach(parent =>
        {
            trace?.Invoke($"tasks: every subtask of {Line(Board, parent.Id)} is finished, waking its session");
            watchNudges.OnNext(new WatchNudge(parent.Id, SubtaskWait.Nudge(Board, parent)) { Reason = WakeReason.SubtasksFinished });
        });
    }
}
