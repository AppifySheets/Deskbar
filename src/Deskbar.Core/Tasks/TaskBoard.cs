using CSharpFunctionalExtensions;
using System.Runtime.CompilerServices;

namespace Deskbar.Core.Tasks;

// Every rule for changing tasks, as pure functions: a method returns a new board and never reads a clock (callers
// pass "now"), so the rules are tested without waiting. Each change stamps UpdatedAt = now on exactly the tasks it
// touched. Design: docs/superpowers/specs/2026-11-22-tasks-board-design.md ("What Petre decided", "Calls made after
// the builder check").
//
// The rules that shape this file, each from the spec:
//   * Only Petre closes. A session joins, keeps a status line, asks and marks Done; Close is Petre's, so it is the
//     one way to Closed (SetStatus refuses Closed and points at Close).
//   * A closed task takes none of a session's changes (join, status line, ask, done): Petre has closed it. One
//     exception (task 327e3cd0): the session that worked on it may join it again, which reopens it, so resuming a
//     session to carry on with a closed task does not make a duplicate. Renaming, moving, commenting and setting a
//     status by hand stay open to Petre.
//   * The order (Task 12, Rulings 24, 25 and 28; TaskOrder.cs): Waiting on you is pinned on top, and the Done tasks under
//     the questions (task eefb986a; TaskStatusPinning), each part a new one on top and otherwise in the order Petre
//     drags it to (Pin, task f41d7857). Below them
//     come Covey's quadrants I to IV, which the two flags name, each in Petre's manual order, the tasks' Rank. A new
//     task goes to the top of its quadrant, a Done task keeps its rank while pinned and goes back to that place when it
//     is resumed, a closed one leaves and a reopened one comes back at the top. Undo on a close is not a reopening: the line never left its place on
//     screen, so it keeps its rank (UndoClose).
//   * Raised moves when a task is made, when a session asks and when a task becomes Done, and on nothing else; Rank
//     moves only on Petre's drag, a flag, a reopening and a new task. So a status line, a comment or a session ending
//     never reorders the list.
//   * A session works on one task at a time. Joining or creating a task ends that session's live entry on any other
//     open task, so TaskOf and Answered can only ever mean the task it is on now (controller ruling 4, which the
//     hooks rely on).
//   * Answering moves that session's task from Waiting on you back to In progress and touches no other task. Since
//     Ruling 49 it runs only when the session says its question is settled (`task answered`), and since 2026-11-23 a
//     prompt no longer moves a Done task either: the session reopens it with Join when Petre's message is more work.
public sealed record TaskBoard(IReadOnlyList<TaskItem> Tasks)
{
    public static readonly TaskBoard Empty = new(Array.Empty<TaskItem>());

    /// <summary>The shortest id prefix <see cref="Find"/> accepts, so a typo cannot hit a task by luck.</summary>
    const int MinPrefix = 4;

    const string TaskIsClosed = "The task is closed.";
    const string TaskIsNotClosed = "The task is not closed.";
    const string UseClose = "Use close to close a task";
    const string NotPinned = "The task is neither waiting on you nor done";

    // --- making tasks ------------------------------------------------------------------------------

    /// <summary>
    /// One of Petre's notes: Backlog, no sessions. Every add is a new task, even with a title seen before. It takes the
    /// flags of <paramref name="quadrant"/> (Ruling 37: the add box's important and urgent toggles, or `task add
    /// --important --urgent`) and lands at the top of that quadrant; no flags, quadrant IV, is the default.
    ///
    /// With a <paramref name="parent"/> (subtasks spec) the note is that task's subtask: the parent must exist and must not
    /// be a subtask itself (one level). The note goes on the workspace it is GIVEN, none included (final review, finding
    /// 4: "none" picked on the add box's chip, or `--workspace none`, means none). The callers fill in the parent's
    /// workspace where nothing was chosen: the add boxes set their chip to it, `task add --parent` without --workspace
    /// looks it up, and AddSubtask passes it. A CLOSED parent is reopened (<see cref="WithParentReopened"/>): the new
    /// note is open work under it.
    /// </summary>
    public Result<(TaskBoard Board, TaskItem Task)> AddNote(string title, Maybe<Guid> workspace, DateTimeOffset now, Guid newId,
        Quadrant quadrant = Quadrant.IV, Maybe<Guid> parent = default) =>
        // The lambda's parameter is typed: Result<Maybe<T>> has a second Map that maps inside the Maybe.
        CleanTitle(title).Bind(clean => ParentFor(parent).Map((Maybe<TaskItem> up) => WithAppended(
            WithFlags(NewTask(newId, clean, workspace, TaskStatus.Backlog, [], now), quadrant)
                with { Rank = TopRank(quadrant, newId), ParentId = up.Map(p => p.Id) })))
            .Bind(added => added.Board.WithParentReopened(added.Task.Id, now).Map(board => (board, added.Task)));

    /// <summary>
    /// A task a session adds while it works (`task later`, `task add --session`), linked as related to the task the
    /// session is on (task fa1e6a74, Petre: "when adding tasks, include the source task as it related to this task").
    /// A GPH session left three follow-ups that said nothing about where they came from, so nobody could tell what
    /// they followed up. The link is stored on the NEW task, the one it is made from, and read both ways (RelatedOf), so
    /// the source task lists it too. No link when the session has no open task, or when the new task is a subtask of
    /// that very task (--parent), whose parent line already says it. One board, so one save.
    ///
    /// IT IS CLAUDE'S, NOT A NOTE (task 72358c2f, Petre: "when claude creates subtasks, they shouldn't be notes; notes are
    /// for me only"). A note is what Petre writes himself: the add boxes, or `task add` from his own scripts, which come
    /// through <see cref="AddNote"/>. Anything a session makes is work for Claude, so it is assigned to Claude, as
    /// <see cref="AddSubtask"/>'s is: it leaves the bar (which lists only his tasks), is offered to the next session on
    /// its workspace when it has one (<see cref="Offered"/>; one on no workspace only once a session has worked on it or
    /// its parent), and the Inbox lists it under the Claude tab's "Not started" until a session
    /// takes it up (InboxTabs.MarkOf). It still starts nothing by itself; `task subtask` is the form that starts one.
    /// </summary>
    public Result<(TaskBoard Board, TaskItem Task)> AddNoteFrom(string sessionId, string title, Maybe<Guid> workspace,
        DateTimeOffset now, Guid newId, Quadrant quadrant = Quadrant.IV, Maybe<Guid> parent = default) =>
        AddNote(title, workspace, now, newId, quadrant, parent)
            // Claude's, and filed by a session (TaskItem.FiledBySession): kept off the Inbox's Recent tab, which lists the
            // tasks Petre added himself (Deskbar task 21476d41).
            .Map(added => (added.Task with { Assignee = Assignee.Claude, FiledBySession = true }) is var claudes ? (Board: added.Board.Replaced(claudes), Task: claudes) : added)
            .Bind(added => TaskOf(sessionId)
            .Where(source => !(added.Task.ParentId.HasValue && added.Task.ParentId.Value == source.Id))
            .Match(
                source => added.Board.Relate(added.Task.Id, source.Id, now)
                    .Map(board => (board, board.Tasks.Single(t => t.Id == added.Task.Id))),
                () => Result.Success(added)));

    /// <summary>
    /// A task Deskbar files for a red main nobody could own (Deskbar task adf1e10d, RepoWatch.FixTasksWanted): Claude's
    /// and filed by Deskbar rather than by Petre (FiledBySession, so it stays off the Inbox's Recent tab), on the anchor
    /// task's workspace and related to it, so both tasks list the link. One board, so one save.
    /// </summary>
    public Result<(TaskBoard Board, TaskItem Task)> AddRedMainFix(string title, Guid anchor, DateTimeOffset now, Guid newId) =>
        Tasks.TryFirst(t => t.Id == anchor).ToResult($"There is no task {anchor}")
            .Bind(from => AddNote(title, from.WorkspaceId, now, newId))
            .Map(added => (added.Task with { Assignee = Assignee.Claude, FiledBySession = true }) is var claudes ? (Board: added.Board.Replaced(claudes), Task: claudes) : added)
            .Bind(added => added.Board.Relate(added.Task.Id, anchor, now).Map(board => (board, board.Tasks.Single(t => t.Id == added.Task.Id))));

    /// <summary>
    /// A session splits its work (`task subtask`): a Backlog subtask assigned to Claude, so the next session on the
    /// workspace is offered it (since task fa056b2f the pipe also starts a session on it at once, unless --no-start,
    /// RemoteControl.SessionSubtask). Its parent is the session's own task, or, when that is already a subtask, that task's
    /// parent, so the new one is a SIBLING (one level is the limit, and splitting your own piece is exactly when this is
    /// wanted). It takes the parent's workspace. The session does not join it and its own task is untouched. A session
    /// with no open task is refused.
    ///
    /// A SIBLING IS RELATED TO THE TASK IT WAS SPLIT FROM (Deskbar task 06900d4a, Petre: "starting a fresh task should
    /// always be linked with the current so i can see the link from both tasks"). A sibling's parent line names the shared
    /// parent, so without the link nothing on either task said one came out of the other. The link is stored on the new
    /// task and read both ways (RelatedOf), as AddNoteFrom's is. A child of the session's own task gets no link: its
    /// "Subtask of" line already ties the two together.
    /// </summary>
    public Result<(TaskBoard Board, TaskItem Task)> AddSubtask(string sessionId, string title, DateTimeOffset now, Guid newId) =>
        TaskOf(sessionId).ToResult($"Session {sessionId} has no open task")
            // The parent as "Add subtask…" finds it (resolved on the board, so a link naming nothing is no parent), and
            // the new task goes on that parent's workspace.
            .Map(own => (Own: own, Up: SubtaskParentFor(own.Id).GetValueOrDefault(own)))
            .Bind(from => AddNote(title, from.Up.WorkspaceId, now, newId, Quadrant.IV, from.Up.Id)
                // Filed by a session, as AddNoteFrom's is (TaskItem.FiledBySession, the Inbox's Recent tab).
                .Map(added => (added.Task with { Assignee = Assignee.Claude, FiledBySession = true }) is var claudes
                    ? (Board: added.Board.Replaced(claudes), Task: claudes)
                    : added)
                // Made under another task than the session's own, so a sibling: related to the session's task (above).
                .Bind(added => from.Up.Id == from.Own.Id
                    ? Result.Success(added)
                    : added.Board.Relate(added.Task.Id, from.Own.Id, now)
                        .Map(board => (board, board.Tasks.Single(t => t.Id == added.Task.Id)))));

    /// <summary>
    /// A task a session makes for its own work: In progress, with that session on it. The session leaves whatever
    /// other task it was live on (see the header).
    /// </summary>
    public Result<(TaskBoard Board, TaskItem Task)> Create(string title, Maybe<Guid> workspace, TaskSession session, DateTimeOffset now, Guid newId) =>
        CleanTitle(title).Map(clean =>
            WithoutSessionElsewhere(session.Id, newId, now)
                .WithAppended(NewTask(newId, clean, workspace, TaskStatus.InProgress, [session], now) with
                {
                    Rank = TopRank(Quadrant.IV, newId), Assignee = Assignee.Claude, FormerIds = IdsLeftBy(session.Id, newId),
                }));

    // --- what a session does -----------------------------------------------------------------------

    /// <summary>
    /// A session takes the task up: it becomes Claude's and In progress. A task already waiting on Petre keeps
    /// waiting, because the question is still unanswered. A session with that id already on the task (a resumed
    /// conversation keeps its id) is replaced, live again, rather than listed twice. The session leaves whatever other
    /// task it was live on (see the header); a refused join (a closed task) leaves it where it was.
    ///
    /// A CLOSED TASK THE SESSION ITSELF WORKED ON is reopened first (task 327e3cd0, <see cref="ReopenedForItsSession"/>),
    /// then joined as any other: the session carries on with the work the user closed, instead of making a duplicate.
    /// </summary>
    public Result<TaskBoard> Join(Guid id, TaskSession session, DateTimeOffset now) =>
        // A subtask of a batch takes no session of its own (TaskItem.Batch, Deskbar task efab8102): its batch's session builds
        // it. TaskService.JoinOrHandOver hands such a join to that session first; this refuses what reaches the board anyway.
        BatchOf(id) is { HasValue: true } batch ? Result.Failure<TaskBoard>(BatchSubtaskRefusal(id, batch.Value)) :
        // An alert about a held up run (RecurringRuns.WithoutAlert) and a start that failed are answered by a session joining.
        ReopenedForItsSession(id, session.Id, now).Bind(board => board.ChangeOpen(id, was => RunIsHere(was, now) is var t ? t with
        {
            Sessions = WithSession(t.Sessions, session),
            // A session that once stood down here (HandOver) and now joins works on the task: it is off that list.
            HandedOver = t.HandedOver.Any(s => s.Id == session.Id) ? t.HandedOver.Where(s => s.Id != session.Id).ToArray() : t.HandedOver,
            Status = t.Status == TaskStatus.WaitingOnYou ? t.Status : TaskStatus.InProgress,
            // Ruling 57: the session works on it now, so it is Claude's; a task still waiting on Petre stays his.
            Assignee = t.Status == TaskStatus.WaitingOnYou ? t.Assignee : Assignee.Claude,
            // The first sign a session is on the task says so at once (WorkingLine, Deskbar task 4d3c26c6), or gives back the
            // line an earlier session wrote, when a waiting start's line had covered it (Deskbar-reports #203).
            StatusLine = WorkingLine.OnJoin(t, session.Id).GetValueOrDefault(t.StatusLine),
            // That line is an earlier run's until this session writes one. Not when this session was on the task before (a
            // resume, a move to another PC) or another one works on it now: the line may be theirs, and stays as it was.
            SessionLine = t.Sessions.Any(s => s.Id == session.Id || s.IsLive) ? t.SessionLine : t.SessionLine.Map(line => line with { Carried = true }),
            UpdatedAt = now,
        } : was)).Map(joined => joined.WithoutSessionElsewhere(session.Id, id, now));

    // What a session joining settles on a recurring task (Deskbar task 91dbb922): Deskbar's own words about a run that did
    // not start, since one has. A question of a session's is still the user's to answer and stays.
    static TaskItem RunIsHere(TaskItem task, DateTimeOffset now) =>
        task is { Repeat.HasValue: true, Status: TaskStatus.WaitingOnYou } && RecurringRuns.IsRepeatQuestion(task.Question)
            ? task with { Status = TaskStatus.InProgress, Question = Maybe<string>.None, Assignee = Assignee.Claude }
            : RecurringRuns.WithoutAlert(task, now);

    // A TASK ANOTHER LIVE SESSION HOLDS (Deskbar task dc117467). On 2026-12-04 two sessions were started on one task
    // seconds apart, and both set to work on the same change. The user's ruling: "when new session joins another one, old
    // session should consider the new task as additional context". So a session joining an open task that a DIFFERENT
    // live session already works on does not join it: the session that holds it carries on, and the newcomer's words go
    // to it (TaskService.JoinOrHandOver, which writes them into the thread as the user's comment, so the comment road
    // delivers them). Holder answers who holds it, HandOver records the newcomer.

    /// <summary>
    /// The live session that already holds an open task, when that is a session other than <paramref name="sessionId"/>:
    /// the earliest joined (by FirstJoined: a rejoin or a resume restamps Joined, review finding 1) of the task's live
    /// sessions that /clear did not replace and that <paramref name="runs"/> says
    /// really run (Deskbar-reports #36: the board can keep a session live that no process runs, and a newcomer must not
    /// stand down for it). The joining session itself always counts as running. None for a closed task (a join there is
    /// refused or reopens it, as before), for a task with no other such session, and when the joining session is itself
    /// live on the task and joined it before every other one (it is the holder, running join again).
    /// </summary>
    public Maybe<TaskSession> Holder(Guid id, string sessionId, Func<TaskSession, bool> runs) =>
        Tasks.TryFirst(t => t.Id == id && t.IsOpen)
            .Bind(t => t.Sessions.Where(s => s.IsLive && !s.Replaced && !s.Moved && (s.Id == sessionId || runs(s)))
                .OrderBy(s => s.FirstJoined.GetValueOrDefault(s.Joined)).TryFirst())
            .Where(first => first.Id != sessionId);

    /// <summary>
    /// The session handed its words to the task's holder instead of joining (Deskbar task dc117467). It goes into the task's
    /// <see cref="TaskItem.HandedOver"/>, NOT its Sessions (why: that property's comment), so one session shows working on
    /// the task and no reader of Sessions ever picks it. An entry it already had in Sessions is taken out: Deskbar's own
    /// start records a session on its task before the session joins (ClaudeSessions.JoinStarted). And it leaves whatever
    /// other task it was live on, as a join does (WithoutSessionElsewhere), so a task Deskbar adopted for it while it was
    /// taskless goes too (review finding 7). A closed task refuses.
    /// </summary>
    public Result<TaskBoard> HandOver(Guid id, TaskSession session, DateTimeOffset now) =>
        ChangeOpen(id, t => t with
        {
            Sessions = t.Sessions.Where(s => s.Id != session.Id).ToArray(),
            HandedOver = t.HandedOver.Where(s => s.Id != session.Id).Append(session with { Joined = now, Ended = now }).ToArray(),
            UpdatedAt = now,
        }).Map(handed => handed.WithoutSessionElsewhere(session.Id, id, now));

    /// <summary>
    /// The open task a session last stood down on for its holder (<see cref="HandOver"/>), or none. The prompt hook reads it
    /// for a session with no task, so it hears where its work went instead of being asked to join or create one.
    /// </summary>
    public Maybe<TaskItem> StoodDownOn(string sessionId) =>
        Tasks.Where(t => t.IsOpen)
            .SelectMany(t => t.HandedOver.Where(s => s.Id == sessionId).Select(s => (Task: t, s.Joined)))
            .OrderByDescending(x => x.Joined)
            .Select(x => x.Task)
            .TryFirst();

    /// <summary>Whether a session stood down on this task for its holder (<see cref="HandOver"/>).</summary>
    public bool HandedOverOn(Guid id, string sessionId) =>
        Tasks.Any(t => t.Id == id && t.HandedOver.Any(s => s.Id == sessionId));

    /// <summary>
    /// Whether any task, closed ones included, knows the session: in its Sessions, or among those that stood down on it
    /// (<see cref="TaskItem.HandedOver"/>). A running session no task knows is adopted as a task of its own
    /// (<see cref="AdoptSession"/>, SessionKeeper's Adopt step).
    /// </summary>
    public bool Knows(string sessionId) =>
        Tasks.Any(t => t.Sessions.Any(s => s.Id == sessionId) || t.HandedOver.Any(s => s.Id == sessionId));

    // RESUMING A SESSION ON A CLOSED TASK REOPENS IT (task 327e3cd0). Petre closed a task, then resumed its session to keep
    // talking about the same subject; the hooks told the session its task was closed and new work needed a new task, so it
    // made a duplicate, and `task join` on the closed one answered "The task is closed.". Now a session that was on the
    // task (an entry under its id that /clear did not replace: a replaced session handed the task on, Ruling 19) gets the
    // closed task back through Reopen, which also brings back a closed parent and puts it at the top of its quadrant
    // (Ruling 25); Join then makes it In progress and Claude's. Any other session, and any task that is not closed, is left
    // to the join's usual rules, so a stranger joining a closed task is still refused.
    Result<TaskBoard> ReopenedForItsSession(Guid id, string sessionId, DateTimeOffset now) =>
        Tasks.FirstOrDefault(t => t.Id == id) is { Status: TaskStatus.Closed } task && WasItsSession(task, sessionId)
            ? Reopen(id, now)
            : this;

    static bool WasItsSession(TaskItem task, string sessionId) =>
        task.Sessions.Any(s => s.Id == sessionId && !s.Replaced);

    /// <summary>
    /// A session coming back to its OWN task (a resumed conversation keeps its id; RemoteControl's SessionStart finds
    /// the task by TaskBoard.LastTaskOf): live on it again, as <see cref="Join"/> makes it, but the task KEEPS ITS
    /// STATUS (Ruling 34). Resuming a session to look at it is not continuing the work; only the session itself moves
    /// the task on (<see cref="Join"/> for a Done one, <see cref="Answered"/> for a waiting one). A closed task refuses, and the session
    /// leaves any other open task it was live on, both as Join does.
    /// </summary>
    public Result<TaskBoard> Rejoin(Guid id, TaskSession session, DateTimeOffset now) =>
        // Nor does a resumed session come back to a subtask of a batch (Join, above).
        BatchOf(id) is { HasValue: true } batch ? Result.Failure<TaskBoard>(BatchSubtaskRefusal(id, batch.Value)) :
        ChangeOpen(id, t => t with { Sessions = WithSession(t.Sessions, session), UpdatedAt = now })
            .Map(joined => joined.WithoutSessionElsewhere(session.Id, id, now));

    /// <summary>
    /// The short line a session keeps current. Does not move <see cref="TaskItem.Raised"/>. The same line again returns
    /// this same board (review of PR B, M-3): every prompt's reminder asks a session to keep its line current, so it often
    /// sets what is already there, and that must not save the file or redraw the bar. A closed task still refuses.
    /// </summary>
    public Result<TaskBoard> SetStatusLine(Guid id, string text, DateTimeOffset now) =>
        (text ?? "").Trim() is var line && Tasks.FirstOrDefault(t => t.Id == id) is { IsOpen: true } task && task.StatusLine == line
            ? this
            : ChangeOpen(id, t => t with { StatusLine = line, UpdatedAt = now });

    /// <summary>
    /// The line a session wrote itself (`task status-line`): the status line, remembered as the session's
    /// (<see cref="TaskItem.SessionLine"/>), so Deskbar's own lines about a start do not lose it (Deskbar-reports #203). An
    /// empty one forgets it. The same line again returns this same board, except the first time a new session says it: the
    /// line is then that session's word too, no longer only carried over.
    /// </summary>
    public Result<TaskBoard> SetSessionLine(Guid id, string text, DateTimeOffset now) =>
        SetStatusLine(id, text, now).Bind(board =>
            ((text ?? "").Trim() is { Length: > 0 } line ? Maybe.From(new SessionLine(line)) : Maybe<SessionLine>.None) is var own
            && board.Tasks.First(t => t.Id == id).SessionLine == own
                ? Result.Success(board)
                : board.ChangeOpen(id, t => t with { SessionLine = own, UpdatedAt = now }));

    /// <summary>
    /// Deskbar's line about a session on a server (<paramref name="text"/>, "Running on ..." or "Ran on ... and ended"), or
    /// the line a session of the task wrote when there is one: that line may be what the next run reads its state from, so
    /// it comes back instead of being replaced (Deskbar-reports #203).
    /// </summary>
    public Result<TaskBoard> SetHostedLine(Guid id, string text, DateTimeOffset now) =>
        SetStatusLine(id, Tasks.FirstOrDefault(t => t.Id == id) is { SessionLine: { HasValue: true } own } ? own.Value.Text : text, now);

    /// <summary>
    /// A status line Deskbar rewords in place without the task counting as touched (task f60e7e6f, the reason a carry-on
    /// line carries, ClaudeSessions.NoteCarryOnWaits): UpdatedAt does not move. The order held wakes go in when a slot
    /// frees ends with UpdatedAt (SessionKeeper.QueueOrder), as do the Inbox line's age and the run chip's order, so a
    /// reason that changes whenever the pace or the queue does would otherwise move the task ahead of others that waited
    /// longer (review of the branch). The same line again returns this same board, as <see cref="SetStatusLine"/> does.
    /// </summary>
    public Result<TaskBoard> RewordStatusLine(Guid id, string text) =>
        (text ?? "").Trim() is var line && Tasks.FirstOrDefault(t => t.Id == id) is { IsOpen: true } task && task.StatusLine == line
            ? this
            : ChangeOpen(id, t => t with { StatusLine = line });

    /// <summary>
    /// A pull request a session opened for this task (task e7aa49b1, TaskItem.PullRequests): appended once, so the same
    /// link again (any spelling of it, PullRequestLink.Key) returns this same board and saves nothing. Only the list and
    /// UpdatedAt change: the line keeps its place and status, and Raised does not move, since opening a pull request asks
    /// nothing of Petre (the session's ask does that). A closed task takes it too, as a comment does: a session can still
    /// open a pull request for work Petre closed, and the search must find it.
    /// </summary>
    public Result<TaskBoard> AddPullRequest(Guid id, PullRequestLink link, DateTimeOffset now) =>
        // One already on the deploy list stays there only (task 1565789d, review finding): on both lists it would count
        // as the task's own work for the prompt line, the merged ring and deploy reports.
        Lookup(id).Map(task => task.PullRequests.Any(p => p.Key == link.Key) || task.DeployPullRequests.Any(p => p.Key == link.Key)
            ? this
            // A NEW PULL REQUEST ENDS "CANNOT TELL" (task 485ba96b, review finding): the session's report was about the
            // changes recorded then, and kept, it would put that reason on a later merge nobody has said anything about
            // (a "not done yet" round, a recurring task's next run). DeployUnknown is task-wide, so it goes.
            // PR COMMENT WATCH (docs/superpowers/specs/2026-12-09-pr-comment-watch-design.md, "Rules"): the task's own
            // pull request is also a watched thread, side Author, so a colleague's (or another session's) comment on it
            // reaches this task's session. It starts from now (Since): a pull request opened now has no comments to flood
            // with, and a reply that lands before the first look is still told. A thread already on the task under that
            // key (an asked one) keeps its role. A deploy pull request never gets here (the check above, and
            // AddDeployPullRequest adds none): deploy pull requests are not watched for comments.
            : Replaced(task with
            {
                PullRequests = [.. task.PullRequests, link],
                Issues = task.Issues.Any(i => i.Link.Key == link.Key) ? task.Issues : [.. task.Issues, OwnThread(link, now)],
                DeployUnknown = Maybe<DeployUnknownReport>.None,
                UpdatedAt = now,
            }));

    // A task's own pull request as a watched thread (PR comment watch): side Author, unlooked at, from `since` on. A null
    // `since` (SeedOwnPullThreads) makes the first look only learn where the comments stand.
    static TaskIssue OwnThread(PullRequestLink link, DateTimeOffset? since) =>
        new(new IssueLink(link.Owner, link.Repo, link.Number, IssueKind.PullRequest), IssueSide.Author, null, false, since);

    /// <summary>
    /// PR comment watch, run at start and again on every IssueWatchPoll tick: every open, not Done task's own pull
    /// requests that have no watched thread yet (recorded before this version, or a Done task reopened) get one, side Author, with neither LastComment nor Since, so the first look
    /// (TaskIssues.Step) only learns where their comments stand and wakes nobody with what was said long ago. Done and
    /// closed tasks are left alone: their pull requests are not watched for comments. Nothing to seed returns this same
    /// board, and UpdatedAt is left alone: seeding is not a change of the task's own.
    /// </summary>
    public TaskBoard SeedOwnPullThreads() =>
        Tasks.Where(t => t.IsOpen && t.Status != TaskStatus.Done)
            .Select(t => (Task: t, Unwatched: t.PullRequests.Where(p => t.Issues.All(i => i.Link.Key != p.Key)).ToArray()))
            .Where(x => x.Unwatched.Length > 0)
            .Aggregate(this, (board, x) => board.Replaced(x.Task with { Issues = [.. x.Task.Issues, .. x.Unwatched.Select(p => OwnThread(p, null))] }));

    /// <summary>
    /// Every title that still opens with the old mark of a thread on its task ("GH-12 Role for the registry") opens with the
    /// thread's name instead ("db-scripts issue #12 Role for the registry"; InboxRules.Renamed). Only a mark whose number is
    /// a thread on that task counts, since only the thread knows the repository and the kind. UpdatedAt and FirstWords are
    /// left alone: Deskbar's mark changed, not the task. Nothing to rename returns this same board.
    /// </summary>
    public TaskBoard NameThreadTitles() =>
        Tasks.Select(t => (Task: t, Title: t.Issues.Select(i => InboxRules.Renamed(i.Link, t.Title)).FirstOrDefault(title => title.HasValue)))
            .Where(x => x.Title.HasValue)
            .Aggregate(this, (board, x) => board.Replaced(x.Task with { Title = x.Title.Value }));

    /// <summary>
    /// An issue on this task (Deskbar task 4c1efc97, TaskItem.Issues): appended once, so the same issue again (in any
    /// spelling) returns this same board. Filed by the task's session, it starts at comment 0: it is new, and everything
    /// said on it from now on is news. Picked up, it starts unlooked-at: what was said before is in the description, so
    /// the first look only learns where the comments stand (TaskIssues.Step). A closed task takes it too, like a pull request.
    /// The pull request sides (PR comment watch) start as a picked-up issue does, unlooked at and from now on: an asked
    /// one counts the replies written after the question, and an own one (Author) has nothing older worth a wake.
    /// <paramref name="since"/> moves that start back for a side that is not Filed: the Claude inbox taking a thread again
    /// after its task closed passes the close, so the question that brought it back (written before this moment) is told.
    /// For a Briefing issue a given <paramref name="since"/> means the opposite of new: an issue TaskIssueWriter ADOPTED
    /// (found already open on GitHub, final review F4) may carry comments from before, so it starts unlooked-at from
    /// <paramref name="since"/> as a picked-up issue does, and its old comments wake nobody.
    /// <paramref name="clicked"/> marks a thread a click on the Start a Deskbar task button put on the task
    /// (<see cref="TaskIssue.Clicked"/>, TaskService.TakeClicked), which decides the marker a picked-up pull request writes,
    /// and <paramref name="reviews"/> marks another login's pull request the inbox took for review (<see cref="TaskIssue.Reviews"/>).
    /// </summary>
    public Result<TaskBoard> AddIssue(Guid id, IssueLink link, IssueSide side, DateTimeOffset now, DateTimeOffset? since = null, bool clicked = false,
        bool reviews = false) =>
        Lookup(id).Map(task => task.Issues.Any(i => i.Link.Key == link.Key)
            ? this
            // Marked after it went on (Deskbar task 67e79615): a thread that is another task's briefing issue is the user's own,
            // and a briefing issue arriving marks the threads other tasks hold on it. Nothing changes for any other thread.
            : Replaced(task with
            {
                Issues = [.. task.Issues, side is IssueSide.Filed || side is IssueSide.Briefing && since is null
                    ? new TaskIssue(link, side, 0, false, Clicked: clicked, Reviews: reviews)
                    : new TaskIssue(link, side, null, false, since ?? now, clicked, reviews)],
                UpdatedAt = now,
                // PINNED WHEN OTHERS COME IN (Deskbar task f196b3b9, "where there are other people or their deskbars
                // involved, i want those tasks different colored, and pinned at the top"): the first thread with someone
                // at its other end (TaskItem.IsWithOthers: a take, a filed issue, an asked pull request) pins an open task
                // to the top of the Inbox, where InboxTabs draws it in the "With others" section. Only on that thread's
                // arrival: a stored pin, so the user's Unpin holds and a later thread does not pin it again unless it is
                // the first such thread. A closed task takes the thread but no pin (PinOnTop refuses a closed one too).
                // A problem report's thread pins nothing (TaskItem.IsReportThread, Deskbar task 8592d581): nobody waits on it.
                // Nor the briefing issue of another of the user's own tasks (TaskIssue.OwnTask, Deskbar task 67e79615).
                PinnedOnTop = task.PinnedOnTop || task.IsOpen && TaskItem.IsWithOthers(link, side) && !BriefsAnother(id, link) && !task.WithOthers,
            }).WithOwnTaskThreadsMarked(link));

    /// <summary>
    /// The board with every thread that is ANOTHER task's briefing issue marked <see cref="TaskIssue.OwnTask"/> (Deskbar task
    /// 67e79615): the user's own other task is at its far end, so it does not make the task one "with others"
    /// (TaskItem.IsWithOthers). Run on load and after AddIssue. The same board when nothing changes; UpdatedAt is left alone,
    /// so a load is not an edit. A briefing entry itself is never marked: it is the task's own issue.
    /// </summary>
    // Run in full on load only; a change marks just the thread it touched (the overload below).
    public TaskBoard WithOwnTaskThreadsMarked() =>
        Tasks.SelectMany(t => t.Issues.Where(i => i.Side == IssueSide.Briefing).Select(i => (Task: t.Id, i.Link.Key))).ToLookup(b => b.Key, b => b.Task) is var briefings
        && Tasks.Any(t => t.Issues.Any(i => Unmarked(i, t.Id, briefings)))
            ? new TaskBoard(Tasks.Select(t => t.Issues.Any(i => Unmarked(i, t.Id, briefings))
                ? t with { Issues = t.Issues.Select(i => Unmarked(i, t.Id, briefings) ? i with { OwnTask = true } : i).ToArray() }
                : t).ToArray())
            : this;

    /// <summary>
    /// <see cref="WithOwnTaskThreadsMarked()"/> for the one thread a change touched, so AddIssue and ResideIssue do not walk
    /// every pair of threads on the board: only the entries under <paramref name="link"/>'s key can change.
    /// </summary>
    public TaskBoard WithOwnTaskThreadsMarked(IssueLink link) =>
        Tasks.Where(t => t.Issues.Any(i => i.Side == IssueSide.Briefing && i.Link.Key == link.Key)).Select(t => (Task: t.Id, link.Key)).ToLookup(b => b.Key, b => b.Task) is var briefings
        && briefings.Count > 0
        && Tasks.Any(t => t.Issues.Any(i => i.Link.Key == link.Key && Unmarked(i, t.Id, briefings)))
            ? new TaskBoard(Tasks.Select(t => t.Issues.Any(i => i.Link.Key == link.Key && Unmarked(i, t.Id, briefings))
                ? t with { Issues = t.Issues.Select(i => i.Link.Key == link.Key && Unmarked(i, t.Id, briefings) ? i with { OwnTask = true } : i).ToArray() }
                : t).ToArray())
            : this;

    // A thread not yet marked that some other task on the board holds as its briefing issue (briefings: the tasks holding
    // each key as their briefing, a lookup so the load's full pass is one hash probe per thread, not a scan).
    static bool Unmarked(TaskIssue issue, Guid task, ILookup<string, Guid> briefings) =>
        !issue.OwnTask && issue.Side != IssueSide.Briefing && briefings[issue.Link.Key].Any(owner => owner != task);

    // Whether another task on the board holds this thread as its briefing issue (the pin rule in AddIssue).
    bool BriefsAnother(Guid id, IssueLink link) =>
        Tasks.Any(t => t.Id != id && t.Issues.Any(i => i.Side == IssueSide.Briefing && i.Link.Key == link.Key));

    /// <summary>
    /// One of the task's issues takes another side (final review F4): TaskIssueWriter found that a thread an older build
    /// recorded as Filed is the task's own briefing (its trailing hidden marker names this task), so it becomes Briefing.
    /// AddIssue cannot do it: it is a no-op for a key the task already lists. The entry keeps its LastComment, Since and
    /// Closed, so the comment watch carries on where it was. A task without that issue fails; the side it has already
    /// returns this same board. UpdatedAt is left alone: a change of bookkeeping, not of the task's own.
    /// </summary>
    public Result<TaskBoard> ResideIssue(Guid id, IssueLink link, IssueSide side) =>
        Lookup(id).Bind(task => task.Issues.FirstOrDefault(i => i.Link.Key == link.Key) is not { } old
            ? Result.Failure<TaskBoard>($"Task {TaskLink.Short(id)} has no issue {link.Key}")
            : old.Side == side
                ? Result.Success(this)
                : Result.Success(Replaced(task with { Issues = task.Issues.Select(i => i.Link.Key == link.Key ? i with { Side = side } : i).ToArray() })
                    // A thread that just became a briefing issue makes the other tasks' threads on it the user's own (Deskbar task 67e79615).
                    .WithOwnTaskThreadsMarked(link)));

    /// <summary>
    /// What the issue watch learned about one of the task's issues (TaskIssues.Step's issue): stored in place of the
    /// entry with the same key. The same entry returns this same board, and UpdatedAt is left alone: a minute's look is
    /// not a change of the task's own.
    /// </summary>
    public Result<TaskBoard> RememberIssue(Guid id, TaskIssue issue) =>
        Lookup(id).Map(task => task.Issues.FirstOrDefault(i => i.Link.Key == issue.Link.Key) is not { } old || old == issue
            ? this
            : Replaced(task with { Issues = task.Issues.Select(i => i.Link.Key == issue.Link.Key ? issue : i).ToArray() }));

    /// <summary>
    /// A session of the task posted on this thread (Deskbar task ea466083, <see cref="TaskIssue.Announced"/>). A thread
    /// the task does not hold, or one already marked, returns this same board; UpdatedAt is left alone, as for a look.
    /// </summary>
    public Result<TaskBoard> IssueAnnounced(Guid id, IssueLink link) =>
        Lookup(id).Map(task => task.Issues.Any(i => i.Link.Key == link.Key && !i.Announced)
            ? Replaced(task with { Issues = task.Issues.Select(i => i.Link.Key == link.Key ? i with { Announced = true } : i).ToArray() })
            : this);

    /// <summary>
    /// What TaskIssueWriter last wrote to the task's own GitHub issue (TaskItem.BriefingSync, spec
    /// docs/superpowers/specs/2026-12-10-task-issue-design.md, "Keeping it current"). The same record returns this same
    /// board, and UpdatedAt is left alone: a write to GitHub is not a change of the task's own, and moving it would reorder
    /// nothing but would make every write look like news to whatever compares copies.
    /// </summary>
    public Result<TaskBoard> BriefingWritten(Guid id, BriefingSync sync) =>
        Lookup(id).Map(task => task.BriefingSync.HasValue && task.BriefingSync.Value == sync
            ? this
            : Replaced(task with { BriefingSync = sync }));

    /// <summary>
    /// A deploy pull request for this task (task 1565789d, TaskItem.DeployPullRequests): appended once, so the same link
    /// again returns this same board. One the task already records as its own work (PullRequests) moves over: the session
    /// says it is the deploy step, and as a code pull request the poll would ask the session to rebase a branch CI owns.
    /// Like AddPullRequest, only the lists and UpdatedAt change, and a closed task takes it too.
    /// </summary>
    public Result<TaskBoard> AddDeployPullRequest(Guid id, PullRequestLink link, DateTimeOffset now) =>
        Lookup(id).Map(task => task.DeployPullRequests.Any(p => p.Key == link.Key)
            ? this
            : Replaced(task with
            {
                DeployPullRequests = [.. task.DeployPullRequests, link],
                PullRequests = task.PullRequests.Where(p => p.Key != link.Key).ToArray(),
                // PR comment watch: a deploy pull request is not watched for comments, so one moved over from the task's
                // own work leaves its own-pull-request thread (side Author) behind. A thread in another role (the session
                // asked a question on it) stays: that question still wants its answer.
                Issues = task.Issues.Where(i => !(i.Link.Key == link.Key && i.Side == IssueSide.Author)).ToArray(),
                // A deploy pull request new to the task ends "cannot tell" as a new one in AddPullRequest does (task
                // 485ba96b); one moved over from the task's own work was already covered by the report.
                DeployUnknown = task.PullRequests.Any(p => p.Key == link.Key) ? task.DeployUnknown : Maybe<DeployUnknownReport>.None,
                UpdatedAt = now,
            }));

    /// <summary>
    /// A pull request taken off a task (Deskbar-reports #59: a colleague's pull request recorded by mistake kept the watch
    /// nudging the session about it, with no way to stop it). It leaves the task's own and deploy lists, the deploy list's
    /// "told" memory, and the own-pull-request comment thread (side Author) that AddPullRequest put on. A thread in another
    /// role stays: the session asked a question there, and that question still wants its answer. A task that does not
    /// list it fails, so a mistyped link is reported instead of silently doing nothing.
    /// </summary>
    public Result<TaskBoard> RemovePullRequest(Guid id, PullRequestLink link, DateTimeOffset now) =>
        Lookup(id).Bind(task => !task.PullRequests.Any(p => p.Key == link.Key) && !task.DeployPullRequests.Any(p => p.Key == link.Key)
            ? Result.Failure<TaskBoard>($"Task {TaskLink.Short(id)} has no pull request {link.Key}")
            : Result.Success(Replaced(task with
            {
                PullRequests = task.PullRequests.Where(p => p.Key != link.Key).ToArray(),
                DeployPullRequests = task.DeployPullRequests.Where(p => p.Key != link.Key).ToArray(),
                DeployPullRequestsEnded = task.DeployPullRequestsEnded.Where(k => k != link.Key).ToArray(),
                Issues = task.Issues.Where(i => !(i.Link.Key == link.Key && i.Side == IssueSide.Author)).ToArray(),
                UpdatedAt = now,
            })));

    /// <summary>
    /// The session was told that these deploy pull requests merged or closed (task 1565789d, RepoWatch.Poll): their keys
    /// are kept on the task so the poll leaves them alone from now on, across restarts too. Keys already kept, or not the
    /// task's deploy pull requests, change nothing; a task gone from the board is left as it is. UpdatedAt does not move:
    /// this is Deskbar's bookkeeping, nothing the user did or needs to see.
    /// </summary>
    public TaskBoard DeployPullRequestsEnded(Guid id, IReadOnlyList<string> keys) =>
        Lookup(id) is { IsSuccess: true } found
        && keys.Where(k => found.Value.DeployPullRequests.Any(p => p.Key == k) && !found.Value.DeployPullRequestsEnded.Contains(k))
            .Distinct().ToArray() is { Length: > 0 } fresh
            ? Replaced(found.Value with { DeployPullRequestsEnded = [.. found.Value.DeployPullRequestsEnded, .. fresh] })
            : this;

    /// <summary>
    /// The task was told about a deploy that held these merged pull requests (Deskbar task c5629563, DeployNotices): their
    /// keys are kept on the task so no later deploy report tells it about them again, across restarts too. Keys already
    /// kept change nothing; a task gone from the board is left as it is. UpdatedAt does not move: this is Deskbar's
    /// bookkeeping, nothing the user did or needs to see.
    /// </summary>
    public TaskBoard DeployNoticed(Guid id, IReadOnlyList<string> keys) =>
        Lookup(id) is { IsSuccess: true } found
        && keys.Where(k => !found.Value.DeployNoticed.Contains(k)).Distinct().ToArray() is { Length: > 0 } fresh
            ? Replaced(found.Value with { DeployNoticed = [.. found.Value.DeployNoticed, .. fresh] })
            : this;

    /// <summary>
    /// Freshly counted costs for these tasks (task b0fd7957, ClaudeSessions' transcript scan), laid over the recorded ones
    /// part by part (TaskCost.MergedWith): a session's part never shrinks, because a smaller count means a transcript went
    /// missing (Claude Code deletes them after 30 days), not that the task got cheaper. Tasks gone from the board are
    /// skipped; the board is returned unchanged when nothing moved, so nothing is saved. UpdatedAt does not move: this is
    /// Deskbar's bookkeeping, and it must not keep a closed task looking freshly changed.
    /// </summary>
    public TaskBoard RecordCosts(IReadOnlyList<(Guid Id, TaskCost Cost)> costs) =>
        costs.Aggregate(this, (board, entry) =>
            board.Lookup(entry.Id) is { IsSuccess: true } found
            && found.Value.Cost.Map(had => had.MergedWith(entry.Cost)).GetValueOrDefault(entry.Cost) is var merged
            && found.Value.Cost.Map(had => !had.SameAs(merged)).GetValueOrDefault(merged.Sessions.Count > 0)
                ? board.Replaced(found.Value with { Cost = merged })
                : board);

    /// <summary>Why `task deployed` and "Mark deployed" refuse a task with no recorded pull request.</summary>
    public const string NoPullRequestToDeploy = "task has no pull request recorded; add one with task pr";

    /// <summary>
    /// The task's change was seen running where its app is deployed (task 8470d176, phase 2; TaskItem.Deployed): every
    /// recorded pull request not reported yet is recorded with <paramref name="now"/> and the trimmed
    /// <paramref name="note"/>, the evidence ("2026.11.25.39-3749d21 in the portal logs", or "Marked deployed by hand").
    /// Refused with a blank note (the note is the claim's evidence, and a report without one says nothing) and on a task
    /// with no recorded pull request (there is nothing a deploy could be of). When every one is reported already it
    /// returns this same board, so a session reporting twice saves nothing. Only Deployed and UpdatedAt change: the line
    /// keeps its status and place, and Raised does not move, since a deploy asks nothing of Petre. The one exception is a
    /// task waiting on a deploy hand-over (TaskItem.AwaitsDeploy, task a87891ca): the report settles it (HandOverSettled),
    /// even when every pull request was already reported. Any status takes it,
    /// as AddPullRequest does: a deploy often follows a task Petre has already closed, and the record stays true.
    /// A pull request <paramref name="unmerged"/> names (GitHub says it is still open, or closed without a merge) is not
    /// stamped: nothing of it can be running (Deskbar-reports #49, see NOT MERGED, NOT DEPLOYED below). When those are all
    /// the report would have stamped and there is no hand-over to settle, it is refused with NotMergedToDeploy.
    /// </summary>
    //
    // NOT MERGED, NOT DEPLOYED (Deskbar-reports #49, 2026-12-12). A session ran `task deployed` on a task that recorded a
    // merged pull request of one repository and an OPEN one of another (mergedAt null), and
    // the report stamped both: "deployed" was recorded for a change nobody had merged. The readers already second-guess
    // such a stamp (RunningChanges.StageOf ignores a report on an open pull request, DeployNotices.Deployed counts only
    // merged ones), but the record itself was false, and `task show` and every reader added later trusted it. Now the
    // caller, which holds GitHub's answers (TaskService.MarkDeployed), names the pull requests it knows are not merged,
    // and those stay unreported; once one merges and goes out, the next report stamps it. Unknown (gh missing, not asked
    // yet) is not "not merged": the session looked at the running app, which is more than Deskbar can.
    public Result<TaskBoard> MarkDeployed(Guid id, string note, DateTimeOffset now, Func<TaskItem, PullRequestLink, bool>? unmerged = null) =>
        CleanText(note, "A deploy needs a note: where the deployed app was seen running the change (its logs, health page or deploy output)")
            // A task's deploy pull requests count too (task 1565789d, review finding): the deploy-merged nudge tells the
            // session to run `task deployed`, and a task whose only recorded pull request is its deploy one (its own work
            // had none, or `task pr --deploy` moved it over) would otherwise be refused.
            .Bind(text => Lookup(id).Bind(task => task.PullRequests.Concat(task.DeployPullRequests).ToArray() is not { Length: > 0 } recorded
                ? Result.Failure<TaskBoard>(NoPullRequestToDeploy)
                : recorded.Where(p => task.Deployed.All(d => d.Key != p.Key)).DistinctBy(p => p.Key).ToArray() is var unreported
                  && unreported.Where(p => unmerged?.Invoke(task, p) != true).ToArray() is var fresh
                  && (fresh.Length > 0 || task.AwaitsDeploy || HandOverAside(task))
                    ? Replaced(HandOverSettled(task with
                    {
                        Deployed = [.. task.Deployed, .. fresh.Select(p => new DeployedPullRequest(p.Key, now, text.Trim()))],
                        // A deploy seen settles "cannot tell" (task 485ba96b): the report is the answer the session lacked.
                        DeployUnknown = Maybe<DeployUnknownReport>.None,
                        UpdatedAt = now,
                    }, now))
                    // Every pull request it would have stamped is not merged (see NOT MERGED, NOT DEPLOYED above): saying
                    // nothing would let the session believe the deploy was recorded, so it is told which ones and why.
                    : unreported.Length > 0
                        ? Result.Failure<TaskBoard>(NotMergedToDeploy(unreported.Select(p => p.Label)))
                        : Result.Success(this)));

    /// <summary>
    /// Why `task deployed` records nothing when every pull request it would stamp is open or closed without a merge
    /// (Deskbar-reports #49): names them, and says what to do instead.
    /// </summary>
    public static string NotMergedToDeploy(IEnumerable<string> labels) =>
        $"Nothing recorded: {string.Join(", ", labels)} {(labels.Count() == 1 ? "is" : "are")} not merged as far as GitHub last told Deskbar (still open, or closed without a merge), so no deploy can carry it. "
        + "Report the deploy once it is merged and running; if it merged in the last minute or two, try again shortly. For a change nothing runs, finish with task done.";

    /// <summary>
    /// The task's session cannot tell whether its change was deployed (task 485ba96b, TaskItem.DeployUnknown):
    /// <paramref name="reason"/>, trimmed, says what it has no access to. Refused with a blank reason (the reason is the
    /// point: Petre asked that the task say what the session lacks), on a task with no recorded pull request (nothing to
    /// deploy, as MarkDeployed refuses), and on one whose every pull request is reported deployed already (it is known, so
    /// "cannot tell" would be false). A deploy hand-over is settled by it, as a deploy report settles one: the user made the
    /// deploy and the session cannot see its outcome, which is all the session can say. A second report replaces the first
    /// one's reason and time. Any status takes it, as MarkDeployed does. Raised does not move: it asks nothing of Petre.
    /// </summary>
    public Result<TaskBoard> MarkDeployUnknown(Guid id, string reason, DateTimeOffset now) =>
        CleanText(reason, "Say what you cannot reach to check the deploy (its logs, health page or deploy output), so the task can tell the user")
            .Bind(text => Lookup(id).Bind(task => task.PullRequests.Concat(task.DeployPullRequests).ToArray() is not { Length: > 0 } recorded
                ? Result.Failure<TaskBoard>(NoPullRequestToDeploy)
                : recorded.All(p => task.Deployed.Any(d => d.Key == p.Key))
                    ? Result.Failure<TaskBoard>(AlreadyReportedDeployed)
                    : Replaced(HandOverSettled(task with
                    {
                        DeployUnknown = new DeployUnknownReport(now, text.Trim()),
                        UpdatedAt = now,
                    }, now))));

    // DEPLOY RECIPES (Deskbar task 30a1e404, DeployRecipe.cs; spec docs/superpowers/specs/2026-11-29-deploy-recipes-design.md).
    // The recipe itself is checked by DeployRecipes.Make before it gets here; these three only put it on the task, each
    // with Deskbar's own line in the thread (TaskComment.DeskbarAuthor), which wakes no session: TaskService announces
    // only the user's and the manager's comments (TaskService.Comment). Raised does not move: nothing is asked of Petre.

    /// <summary>
    /// The task's deploy is checked by Deskbar from now on (`task deploy-check`): <paramref name="recipe"/> replaces any
    /// recipe the task had, and <paramref name="line"/> goes into the thread. Refused on a closed task, which the watch
    /// never looks at.
    /// </summary>
    public Result<TaskBoard> SetDeployRecipe(Guid id, DeployRecipe recipe, string line, DateTimeOffset now, Guid lineId) =>
        ChangeOpen(id, t => t with
        {
            DeployRecipe = recipe,
            Comments = [.. t.Comments, new TaskComment(lineId, TaskComment.DeskbarAuthor, now, line)],
            UpdatedAt = now,
        });

    /// <summary>
    /// The live recipe handed over at <paramref name="setAt"/> matched: its state becomes Matched with the evidence, and
    /// <paramref name="line"/> goes into the thread. A task whose recipe is no longer that live one (replaced, matched or
    /// dropped meanwhile, or the task closed) returns this same board, so a late look changes nothing.
    /// </summary>
    public TaskBoard RecipeMatched(Guid id, DateTimeOffset setAt, string evidence, string line, DateTimeOffset now, Guid lineId) =>
        RecipeEnded(id, setAt, new DeployRecipeState.Matched(now, evidence), line, now, lineId);

    /// <summary>
    /// Deskbar stopped checking the live recipe handed over at <paramref name="setAt"/>, for <paramref name="reason"/>: its
    /// state becomes Dropped, and <paramref name="line"/> goes into the thread. The same board for a recipe no longer live.
    /// </summary>
    public TaskBoard RecipeDropped(Guid id, DateTimeOffset setAt, string reason, string line, DateTimeOffset now, Guid lineId) =>
        RecipeEnded(id, setAt, new DeployRecipeState.Dropped(now, reason), line, now, lineId);

    /// <summary>
    /// The pull requests a recipe's match confirmed (<paramref name="keys"/>, PullRequestLink.Key) are reported deployed with
    /// <paramref name="note"/>, the evidence, and NOTHING ELSE is (review finding on the first build: MarkDeployed stamps
    /// every unreported pull request of the task, other repositories', open ones and deploy pull requests included, which a
    /// page of one repository says nothing about). Keys the task does not record, or already reported, are skipped. A
    /// "cannot tell" report goes, as a deploy seen ends it. With <paramref name="settle"/> a deploy hand-over is settled
    /// too, as a report settles it (HandOverSettled): TaskService asks for that only when nothing else waits on a deploy.
    /// The same board when nothing changes.
    /// </summary>
    public TaskBoard RecipeDeployed(Guid id, IReadOnlyList<string> keys, string note, bool settle, DateTimeOffset now) =>
        Tasks.FirstOrDefault(t => t.Id == id) is { } task
        // Its deploy pull requests too (Deskbar-reports #144): a match on the commit a deploy pull request pins confirms it.
        && task.PullRequests.Concat(task.DeployPullRequests)
            .Where(p => keys.Contains(p.Key) && task.Deployed.All(d => d.Key != p.Key)).DistinctBy(p => p.Key).ToArray() is var fresh
        && (fresh.Length > 0 || (settle && (task.AwaitsDeploy || HandOverAside(task))))
            ? Replaced((settle ? HandOverSettled(task, now) : task) with
            {
                Deployed = [.. task.Deployed, .. fresh.Select(p => new DeployedPullRequest(p.Key, now, note.Trim()))],
                DeployUnknown = fresh.Length > 0 ? Maybe<DeployUnknownReport>.None : task.DeployUnknown,
                UpdatedAt = now,
            })
            : this;

    TaskBoard RecipeEnded(Guid id, DateTimeOffset setAt, DeployRecipeState state, string line, DateTimeOffset now, Guid lineId) =>
        Tasks.FirstOrDefault(t => t.Id == id) is { IsOpen: true, HasLiveRecipe: true } task && task.DeployRecipe.Value.SetAt == setAt
            ? Replaced(task with
            {
                DeployRecipe = task.DeployRecipe.Value with { State = state },
                Comments = [.. task.Comments, new TaskComment(lineId, TaskComment.DeskbarAuthor, now, line)],
                UpdatedAt = now,
            })
            : this;

    /// <summary>Why MarkDeployUnknown refuses a task whose every pull request is reported deployed already.</summary>
    public const string AlreadyReportedDeployed = "Every pull request on this task is reported deployed already, so its deploy is known";

    // A DEPLOY REPORT SETTLES A DEPLOY HAND-OVER (task a87891ca, TaskItem.QuestionIsDeploy). The hand-over asked the user
    // for exactly this deploy, so once it is reported (by the session, or by the user's own "Mark deployed") nothing waits
    // on him: the task goes back to In progress and to Claude, as SettleQuestion does after a merge, and the session
    // finishes with `task done`. A report on a task waiting on a plain question changes only the deploy record, as
    // before: that question may be about something else. The hand-over's question comment is settled with it, the way a
    // merge settles a merge ask; no Deskbar line is added, since the deploy record already says what happened.
    //
    // A hand-over SET ASIDE while the session works after the user's reply ("redeployed, check it") is settled too
    // (review finding): the session verifies and reports, as its briefing says, without a `task answered`, and the
    // set-aside question would otherwise come back (RepliedTasks.Restore) on a deploy already recorded.
    static bool HandOverAside(TaskItem task) =>
        task is { IsOpen: true, Status: TaskStatus.InProgress, QuestionIsDeploy: true, QuestionSetAside.HasValue: true };

    static TaskItem HandOverSettled(TaskItem task, DateTimeOffset now) =>
        HandOverAside(task) ? task with { QuestionSetAside = Maybe<string>.None }
        : !task.AwaitsDeploy ? task : task with
        {
            Status = TaskStatus.InProgress, Question = Maybe<string>.None, Assignee = Assignee.Claude,
            Comments = task.Comments.Select(c => c.Asks && c.Settled.HasNoValue ? c with { Settled = now } : c).ToArray(),
        };

    /// <summary>
    /// A session needs a decision: the task waits on Petre, shows the question and moves to the top.
    /// <para>
    /// THE QUESTION IS IN THE CHAT TOO (task 968c2216, Petre: "when asking a question, let that also be present in the
    /// chat"). When the caller says who asked and gives the comment's id (<paramref name="written"/>: a session's id, or
    /// TaskComment.DeskbarAuthor for Deskbar's own asks), the question is also written into the thread as a comment
    /// marked <see cref="TaskComment.Asks"/>, so his reply sits under the question it answers. Once per question: the
    /// question the task already holds (waiting on it, or set aside), asked again by a session refreshing it, adds nothing
    /// while the thread's latest question comment still says it unsettled. Any other ask writes a new comment and settles
    /// the earlier unsettled question comments, which it replaces (review of the change: a question cleared by done, a
    /// status set by hand or a close and later asked again word for word must not reuse a bubble far up the thread).
    /// Without <paramref name="written"/> nothing is written, which is what the board's older callers (and their tests) expect.
    /// </para>
    /// </summary>
    //
    // THE ANSWER OPTIONS (AnswerOptions.cs) are the ask's own, stored with the question (TaskItem.QuestionOptions): an ask
    // that gives none leaves the question with none, even one that repeats a question already open with buttons, since
    // the latest ask is what the session offers now. They are checked first, so a bad list refuses the whole ask and
    // nothing is stored, not even the question. Every other way the question goes takes the options with it (OptionsKept).
    //
    // A DEPLOY HAND-OVER (task a87891ca, <paramref name="deploy"/>, `task ask - --deploy`) is asked the same way and only
    // marked (TaskItem.QuestionIsDeploy), like the options: each ask says afresh whether it is one, so a later plain
    // question never inherits the mark, and a hand-over asked again after being set aside keeps it only if the ask says so.
    public Result<TaskBoard> Ask(Guid id, string question, DateTimeOffset now, Maybe<(string By, Guid CommentId)> written = default,
        IReadOnlyList<string>? options = null, bool deploy = false) =>
        AnswerOptions.Check(options).Bind(given => CleanText(question, "An ask needs a question").Bind(q =>
            ChangeOpen(id, t => WithQuestionComment(t, IsSetAside(t, q.Trim())
                // The session asks again the very question Deskbar set aside (task 8bd18246): the question never stopped
                // holding, so it comes back as it was (Restored) rather than as a new one on top of the block.
                ? Restored(t, now) with { QuestionOptions = given, QuestionIsDeploy = deploy }
                : t with { Status = TaskStatus.WaitingOnYou, Question = q.Trim(), QuestionOptions = given, QuestionIsDeploy = deploy, Raised = now, UpdatedAt = now, Assignee = Assignee.Me, WaitingSince = now, Pin = TopPin(TaskStatus.WaitingOnYou, id) },
                q.Trim(), written, now))));

    /// <summary>
    /// The question the task waits on, reworded in place (task 28fd8550: a dialog question's card left the page, so its
    /// lead now names the terminal, DialogQuestion.ToTerminal). Only while the task still waits on exactly
    /// <paramref name="from"/>; the thread's unsettled question bubble with that text says <paramref name="to"/> as well.
    /// Nothing else moves: not the line's place, Raised, WaitingSince or the assignee, since nothing new was asked. Any
    /// other state returns this same board, which saves nothing.
    /// </summary>
    public Result<TaskBoard> RewordQuestion(Guid id, string from, string to, DateTimeOffset now) =>
        Tasks.FirstOrDefault(t => t.Id == id) is { IsOpen: true, Status: TaskStatus.WaitingOnYou, Question.HasValue: true } task
        && task.Question.Value == from && from != to
            ? ChangeOpen(id, t => t with
            {
                Question = to,
                UpdatedAt = now,
                Comments = [.. t.Comments.Select(c => c.Asks && c.Settled.HasNoValue && c.Markdown == from ? c with { Markdown = to } : c)],
            })
            : this;

    /// <summary>Why an answer button does nothing once its options are no longer the open question's (see <see cref="OptionText"/>).</summary>
    public const string OptionsChanged = "That question or its answers changed; nothing was sent. Look at the task again.";

    /// <summary>
    /// The text an answer button posts: option <paramref name="index"/> (0-based) of the question the task waits on now,
    /// exactly as the session gave it, or the reason there is none. THE BUTTON'S CLAIM IS CHECKED, not trusted:
    /// <paramref name="drawn"/> is the list the button was drawn from, and it must still equal the task's options, in
    /// order and to the letter. A session may ask again, or the user answer in another window, between the drawing and
    /// the click, and the click must then answer nothing rather than send "Merge it" to a question that no longer offers
    /// it. An index outside the list, a task with no open question or no options, and a closed task refuse the same way.
    /// Nothing changes here: the caller posts the text through the one road a typed comment takes (TasksBoard.Comment),
    /// so the session is woken and the question set aside exactly as for typed words.
    /// </summary>
    public Result<string> OptionText(Guid id, int index, IReadOnlyList<string> drawn) =>
        Lookup(id).Bind(task =>
            !task.IsOpen ? Result.Failure<string>(TaskIsClosed)
            : task.Question.HasNoValue || task.QuestionOptions.Count == 0 || !task.QuestionOptions.SequenceEqual(drawn ?? [], StringComparer.Ordinal)
                ? Result.Failure<string>(OptionsChanged)
            : index < 0 || index >= task.QuestionOptions.Count ? Result.Failure<string>($"There is no answer number {index + 1}; this question has {task.QuestionOptions.Count}.")
            : Result.Success(task.QuestionOptions[index]));

    // The asked task (`asked`, made from `before`) with its question written into the thread (see Ask).
    static TaskItem WithQuestionComment(TaskItem before, TaskItem asked, string question, Maybe<(string By, Guid CommentId)> written, DateTimeOffset now) =>
        written.HasNoValue || (StillHolds(before, question) && asked.Comments.LastOrDefault(c => c.Asks) is { Settled.HasValue: false } last && last.Markdown == question)
            ? asked
            : asked with
            {
                Comments = [.. asked.Comments.Select(c => c.Asks && c.Settled.HasNoValue ? c with { Settled = now } : c),
                    new TaskComment(written.Value.CommentId, written.Value.By, now, question) { Asks = true }],
            };

    // Whether the task held this question before the ask: waiting on it, or Deskbar set it aside.
    static bool StillHolds(TaskItem task, string question) =>
        (task.Status == TaskStatus.WaitingOnYou && task.Question.HasValue && task.Question.Value == question)
        || (task.QuestionSetAside.HasValue && task.QuestionSetAside.Value == question);

    static bool IsSetAside(TaskItem task, string question) =>
        task is { Status: TaskStatus.InProgress, QuestionSetAside.HasValue: true } && task.QuestionSetAside.Value == question;

    /// <summary>
    /// A question Deskbar set aside (TaskItem.QuestionSetAside, task 8bd18246) is Petre's again: the task waits on him with
    /// it, as it stood before. Its place in the waiting block (Pin) and WaitingSince are kept, so a pull request merged
    /// meanwhile still settles it (AskedPullRequests counts merges since WaitingSince) and `task answered` still settles the
    /// session's comments since the first ask. Raised moves to now: RepliedTasks counts replies only after it, so the
    /// reply that set the question aside cannot set it aside again.
    /// </summary>
    static TaskItem Restored(TaskItem task, DateTimeOffset now) =>
        task with
        {
            Status = TaskStatus.WaitingOnYou, Question = task.QuestionSetAside, QuestionSetAside = Maybe<string>.None,
            Assignee = Assignee.Me, Raised = now, UpdatedAt = now,
        };

    /// <summary>
    /// Restores a set-aside question once no session of the task is busy any more (RepliedTasks.Restore): the session
    /// stopped without asking again or settling it, perhaps because the set-aside landed after its Stop hook had already
    /// run. Anything but an open, In progress task with a set-aside question returns this same board.
    /// </summary>
    public TaskBoard RestoreQuestion(Guid id, DateTimeOffset now) =>
        Tasks.FirstOrDefault(t => t.Id == id) is { IsOpen: true, Status: TaskStatus.InProgress, QuestionSetAside.HasValue: true } task
            ? Replaced(Restored(task, now))
            : this;

    /// <summary>
    /// The session's question is settled (`task answered`). Its task, when Waiting on you or Done, goes back to In progress and drops
    /// the question. Anything else, or a session with no open task, returns this same board, so the caller can
    /// tell nothing changed by reference and skip the save.
    /// <para>
    /// A question Deskbar SET ASIDE while the session worked after Petre's reply (task 8bd18246, TaskItem.QuestionSetAside)
    /// is the session's to settle too: the task is already In progress and Claude's, so only the set-aside question goes,
    /// with the session's comments since the ask, as for a question still waiting.
    /// </para>
    /// </summary>
    public TaskBoard Answered(string sessionId, DateTimeOffset now) =>
        TaskOf(sessionId)
            .Where(t => t.Status is TaskStatus.WaitingOnYou or TaskStatus.Done || (t.Status == TaskStatus.InProgress && t.QuestionSetAside.HasValue))
            // RULING 62: answering a QUESTION settles the session's comments written since it was asked (a Done task resuming
            // was no question, so it settles none). Kept, not deleted.
            .Map(t => Replaced(t with
            {
                Status = TaskStatus.InProgress, Question = Maybe<string>.None, QuestionSetAside = Maybe<string>.None,
                UpdatedAt = now, Assignee = Assignee.Claude,
                Comments = t.Status == TaskStatus.Done ? t.Comments : SettledSinceAsk(t, sessionId, now),
            }))
            .GetValueOrDefault(this);

    /// <summary>
    /// Deskbar sets a waiting task's question ASIDE because Claude is working on the task again after Petre replied
    /// (RepliedTasks, task 8bd18246): the task goes back to In progress and to Claude, so it leaves the "Waiting on you"
    /// block while the session works, and the question is kept in <see cref="TaskItem.QuestionSetAside"/> for the session
    /// to settle or ask again at the end of its turn. Unlike <see cref="SettleQuestion"/> nothing is settled: the session's
    /// comments since the ask stay as they are, since the question may still hold. Deskbar's own line,
    /// <paramref name="note"/>, goes into the thread in the same change. Only the question that was read is set aside: a
    /// task no longer waiting, closed, or waiting on a different question returns this same board.
    /// </summary>
    public TaskBoard SetQuestionAside(Guid id, string question, string note, DateTimeOffset now, Guid noteId) =>
        Tasks.FirstOrDefault(t => t.Id == id) is { IsOpen: true, Status: TaskStatus.WaitingOnYou, Question: { HasValue: true } asked } task
        && asked.Value == question
            ? Replaced(task with
            {
                Status = TaskStatus.InProgress, Question = Maybe<string>.None, QuestionSetAside = question, UpdatedAt = now,
                Assignee = Assignee.Claude,
                Comments = [.. task.Comments, new TaskComment(noteId, TaskComment.DeskbarAuthor, now, note)],
            })
            : this;

    /// <summary>
    /// Deskbar settles a waiting task's question itself, because the pull requests it links are merged or closed
    /// (AskedPullRequests, task b7f987b4). What `task answered` does, by the task rather than by a session: the task goes
    /// back to In progress and to Claude, so it leaves the bar, the question goes, and the comments sessions wrote since
    /// the ask are settled (Ruling 62; any session's, since nothing records which one asked). Deskbar's own line,
    /// <paramref name="note"/>, goes into the thread in the same change, saying why.
    /// <para>
    /// Only the question that was read is settled: a task no longer waiting, closed, or waiting on a DIFFERENT question
    /// (the session asked again while GitHub was being asked) returns this same board, so the caller saves nothing.
    /// </para>
    /// </summary>
    public TaskBoard SettleQuestion(Guid id, string question, string note, DateTimeOffset now, Guid noteId) =>
        Tasks.FirstOrDefault(t => t.Id == id) is { IsOpen: true, Status: TaskStatus.WaitingOnYou, Question: { HasValue: true } asked } task
        && asked.Value == question
            ? Replaced(task with
            {
                Status = TaskStatus.InProgress, Question = Maybe<string>.None, UpdatedAt = now, Assignee = Assignee.Claude,
                Comments = task.Comments
                    // Every unsettled question comment too, whoever wrote it and whenever (task 968c2216): a question asked
                    // again keeps its first comment, older than WaitingSince, and Deskbar's own asks are included.
                    .Select(c => (c.Asks || (c.BySession && c.At >= task.WaitingSince.GetValueOrDefault(task.Raised))) && c.Settled.HasNoValue ? c with { Settled = now } : c)
                    .Append(new TaskComment(noteId, TaskComment.DeskbarAuthor, now, note))
                    .ToArray(),
            })
            : this;

    /// <summary>
    /// The session ended: it is marked ended on every task it is live on, and those tasks keep their status (a task
    /// whose sessions all ended stays open). No live session with that id returns this same board.
    /// A task still flagged <see cref="TaskItem.SortingOut"/> loses the flag here (sort-out session design, step 9): its
    /// sort-out session ended without handing it off (a hand-off clears the flag and detaches the session first, so its
    /// later end finds nothing live). The task stays free and open, triage sees it again, and the user can sort it out
    /// again. Left flagged, triage would skip it for good, waiting on a session that is gone.
    /// </summary>
    public TaskBoard SessionEnded(string sessionId, DateTimeOffset now) =>
        Tasks.Any(t => LiveOn(t, sessionId))
            ? new TaskBoard(Tasks.Select(t => LiveOn(t, sessionId)
                ? t with
                {
                    Sessions = t.Sessions.Select(s => s.Id == sessionId && s.IsLive ? s with { Ended = now } : s).ToArray(),
                    // "Working on it." said a session had the task (WorkingLine, task 4d3c26c6); once the last live one ends
                    // without setting a line of its own, it would say so of nothing, so it goes.
                    StatusLine = WorkingLine.Is(t.StatusLine) && !t.Sessions.Any(s => s.IsLive && s.Id != sessionId) ? "" : t.StatusLine,
                    UpdatedAt = now,
                    SortingOut = false,
                }
                : t).ToArray())
            : this;

    /// <summary>
    /// The sort-out session files its task (sort-out session design, step 7; `task hand-off`): the free task the session
    /// is live on goes to <paramref name="workspace"/>, loses the <see cref="TaskItem.SortingOut"/> flag, and the
    /// session's entry is ended and marked moved (<see cref="TaskSession.MovedAt"/>), the same mark a join elsewhere
    /// leaves (<see cref="WithoutSessionElsewhere"/>): history, no longer a session of the task.
    /// WHY DETACH IT: the sort-out session is still running when it calls this (it ends after the verb returns). Left live,
    /// it would be the task's holder (<see cref="Holder"/>), so TaskStart and ClaudeSessions.Start would refuse the repo
    /// session as "already held", and the repo session would stand down at its own join (TaskService.JoinOrHandOver).
    /// Who may hand off is <see cref="HandingOff"/>'s rule. The move goes through <see cref="MoveTo"/>, so it settles open
    /// move lines as a user's move does.
    /// </summary>
    public Result<TaskBoard> HandOff(string sessionId, Func<string, bool> inSortOutFolder, Guid workspace, DateTimeOffset now) =>
        HandingOff(sessionId, inSortOutFolder).Bind(t => MoveTo(t.Id, workspace, now).Map(moved => moved.SortedOut(t.Id, sessionId, now)));

    /// <summary>
    /// The task <see cref="HandOff"/> would hand off for this session, or its refusal.
    /// THE FOLDER IS THE IDENTITY, THE FLAG IS THE BOARD'S VIEW OF IT (final review, I1). A sort-out session is the
    /// session Deskbar started in the sort-out folder (SortOutSession.FolderIn), and <paramref name="inSortOutFolder"/>
    /// tells that folder by the session's recorded <see cref="TaskSession.Folder"/> (the board does not know the state
    /// directory). So the hand-off is allowed for a session live on an open task with NO workspace whose entry was made
    /// from the sort-out folder, whether or not the flag is still set: a reboot's two missed polls clear the flag while the
    /// session waits on the user's answer, and the session the answer resumes must still be able to finish. And it is
    /// refused for every other session, even on a flagged task: an ordinary session can never move its task and detach
    /// itself through this verb.
    /// A session live on no open task is told it has nothing to hand off, and to retry in a minute: right after a resume
    /// the poll may have ended its entry once before it is listed again (Reconcile's flicker), and the next poll revives it.
    /// </summary>
    public Result<TaskItem> HandingOff(string sessionId, Func<string, bool> inSortOutFolder) =>
        Tasks.TryFirst(t => t.IsOpen && LiveOn(t, sessionId))
            .ToResult($"Session {sessionId} is not live on any open task, so there is nothing to hand off. If it was only just started or resumed, Deskbar may not have seen it running yet: try again in a minute.")
            .Map(any => Tasks.TryFirst(t => t.IsOpen && SortedOutBy(t, sessionId, inSortOutFolder)).GetValueOrDefault(any))
            .Ensure(t => SortedOutBy(t, sessionId, inSortOutFolder),
                t => t.WorkspaceId.HasValue && t.Sessions.Any(s => s.Id == sessionId && s.IsLive && inSortOutFolder(s.Folder))
                    ? $"Task {t.Id.ToString()[..8]} is on a workspace already, so it has been filed; use task move to move a task."
                    : $"Task {t.Id.ToString()[..8]} is not being sorted out by this session; only the session Deskbar started in its sort-out folder hands a task off. Use task move to move a task.");

    // Whether the session is the sort-out session of this task (HandingOff): live on it from the sort-out folder, and the
    // task on no workspace yet. A hosted entry never ran here, so it is never this PC's sort-out session.
    static bool SortedOutBy(TaskItem task, string sessionId, Func<string, bool> inSortOutFolder) =>
        task.WorkspaceId.HasNoValue && task.Sessions.Any(s => s.Id == sessionId && s.IsLive && !s.Hosted && inSortOutFolder(s.Folder));

    /// <summary>
    /// Every open task on no workspace with a live session from the sort-out folder is flagged
    /// <see cref="TaskItem.SortingOut"/> again (final review, I1: the folder is the session's identity, the flag the
    /// board's view of it). Called by TaskService after a join, a rejoin and a poll's Reconcile, because those are where a
    /// sort-out session comes (back) onto its task: a reboot's two missed polls clear the flag (<see cref="Reconcile"/>)
    /// while the session waits on a question, and the answer resumes that very session. Without this the resumed session
    /// would be briefed as an ordinary one, triage would take the task, and nothing would mark it as being sorted out.
    /// A finished task (Done) is left alone, and so are entries already marked (moved, replaced, ended by the user), which
    /// are never live anyway. Nothing to flag returns this same board.
    /// </summary>
    public TaskBoard WithSortOutSessionsFlagged(Func<string, bool> inSortOutFolder, DateTimeOffset now) =>
        Tasks.Where(t => t.IsOpen && !t.SortingOut && t.Status != TaskStatus.Done && t.WorkspaceId.HasNoValue
                && t.Sessions.Any(s => s.IsLive && !s.Hosted && inSortOutFolder(s.Folder)))
            .Select(t => t.Id).ToHashSet() is { Count: > 0 } flagged
            ? new TaskBoard(Tasks.Select(t => flagged.Contains(t.Id) ? t with { SortingOut = true, UpdatedAt = now } : t).ToArray())
            : this;

    // THE SORT-OUT ENDS WITH A LINK (final review, I2). A task being sorted out that is closed as a duplicate, or made a
    // subtask, has been dealt with by that link, and its sort-out session stops. Its flag goes, and every entry of its own
    // that is live or not yet marked (the sort-out session's, and any earlier ended one) is ended and marked moved, as a
    // hand-off leaves the sort-out session's: history, never picked to resume, wake, keep warm or revive, so a comment on
    // the task later starts a fresh session, which is briefed as any task's, never as a sort-out session. A task not
    // flagged is returned as it is.
    static TaskItem WithSortOutSettled(TaskItem task, DateTimeOffset now) =>
        !task.SortingOut ? task : task with
        {
            SortingOut = false,
            Sessions = task.Sessions.Select(s =>
                s.IsLive && !s.Hosted ? s with { Ended = now, MovedAt = now }
                : StaleForSortOut(s) ? s with { MovedAt = now }
                : s).ToArray(),
            UpdatedAt = now,
        };

    /// <summary>
    /// The task is to be sorted out (sort-out session design; ClaudeTaskActions.StartSortOut, the add boxes' "Sort it out"
    /// and the line's "Sort it out again"): it is flagged <see cref="TaskItem.SortingOut"/>, and every ENDED entry of its
    /// own is marked moved (<see cref="TaskSession.MovedAt"/>), all in this one change.
    ///
    /// WHY THE OLD ENTRIES ARE MARKED (Task 4's review ruling). On "Sort it out again" the task's newest entry is usually
    /// the earlier sort-out session, ended and no longer listed. The new session takes seconds to join (ClaudeSessions
    /// joins it once `claude --bg` has answered and the list shows it), and every poll meanwhile would read that old entry
    /// to <see cref="SortOutGoneTwice"/> as the sort-out session gone twice and clear the flag the start just set. A moved
    /// entry is one SortOutGoneTwice already skips.
    /// WHY MOVED AND NOT REPLACED, though both are skipped there. Replaced is /clear's mark and means more than "skip me":
    /// a session starting with source "clear" in the same folder within <see cref="ClearedWithin"/> of it takes the task
    /// over (TaskService.JoinAfterClear), and the task page's chat drops a replaced entry altogether
    /// (ClaudeChatStream), so the earlier sort-out's questions and answers would vanish from it. Moved is what
    /// <see cref="HandOff"/> already leaves on a sort-out session's entry: history, shown up to that moment, never picked to
    /// resume, wake, keep warm or revive. That is right for every ended entry of a task being filed afresh: whatever runs on
    /// it next is the new sort-out session, then the session its hand-off starts.
    /// Live entries are left alone (one may be the sort-out session itself, asked to sort out again), and so are the ones
    /// already marked (moved, replaced, ended by the user) and a paired server's (hosted), which this PC's list never judges.
    ///
    /// Refused for a closed task, which takes no session. A task already flagged with nothing to mark returns this same
    /// board, so nothing is saved.
    /// </summary>
    public Result<TaskBoard> SortOut(Guid id, DateTimeOffset now) =>
        Lookup(id)
            .Ensure(task => task.IsOpen, TaskIsClosed)
            .Map(task => task.SortingOut && !task.Sessions.Any(StaleForSortOut)
                ? this
                : Replaced(task with
                {
                    SortingOut = true,
                    Sessions = task.Sessions.Select(s => StaleForSortOut(s) ? s with { MovedAt = now } : s).ToArray(),
                    UpdatedAt = now,
                }));

    // An ended entry no other mark covers yet (see SortOut).
    static bool StaleForSortOut(TaskSession s) => !s.IsLive && !s.Moved && !s.Replaced && !s.EndedByUser && !s.Hosted;

    /// <summary>
    /// The sort-out start failed (ClaudeTaskActions.StartSortOut: `claude --bg` refused, the folder could not be made):
    /// the flag goes, so triage is not left skipping, for good, a task no session will sort out. The task stays free and
    /// open, and the line's "Sort it out again" can try once more. A task with a live session keeps the flag: that session
    /// may be the sort-out session already (a second start answered with the one running), and its own end clears the
    /// flag as usual (<see cref="SessionEnded"/>, <see cref="Reconcile"/>). Nothing to clear returns this same board.
    /// The Moved marks <see cref="SortOut"/> put on the task's old entries are NOT undone. That is acceptable because every
    /// one of them was already ended when it was marked: the mark only stops Deskbar picking such an entry to resume, wake,
    /// keep warm or revive, and the task page still shows its chat. The cost is that a comment on the task starts a fresh
    /// session rather than resuming the latest old one; undoing the marks would need to remember which entries were
    /// marked, for no gain worth that.
    /// </summary>
    public Result<TaskBoard> SortOutFailed(Guid id, DateTimeOffset now) =>
        Lookup(id).Map(task => !task.SortingOut || task.Sessions.Any(s => s.IsLive)
            ? this
            : Replaced(task with { SortingOut = false, UpdatedAt = now }));

    // The second half of HandOff, on the board the move made: the flag goes and the sort-out session's live entry is
    // ended and marked moved.
    TaskBoard SortedOut(Guid taskId, string sessionId, DateTimeOffset now) =>
        Replaced(SortedOut(Tasks.First(t => t.Id == taskId), sessionId, now));

    static TaskItem SortedOut(TaskItem task, string sessionId, DateTimeOffset now) =>
        task with
        {
            SortingOut = false,
            Sessions = task.Sessions.Select(s => s.Id == sessionId && s.IsLive ? s with { Ended = now, MovedAt = now } : s).ToArray(),
            UpdatedAt = now,
        };

    /// <summary>
    /// A removed worktree's sessions move to <paramref name="toFolder"/> (the repo): every session whose recorded Folder
    /// is <paramref name="fromFolder"/> (compared by WorktreeOwnership.Key, so case and slashes do not matter) gets it.
    /// Why (task f3a15645): ClaudeSessions.Resumable looks at the session's joined folder, so a session started inside a
    /// worktree that the cleanup removes would stop being resumable and a comment would start afresh instead. Pointing it
    /// at the repo keeps it resumable. No session there returns this same board. A session with no folder ("", a hosted
    /// one) is never moved, and an empty <paramref name="fromFolder"/> moves nothing: its key "" would otherwise match
    /// every such session (report Deskbar-reports#164).
    /// </summary>
    public TaskBoard Refolder(string fromFolder, string toFolder, DateTimeOffset now) =>
        WorktreeOwnership.Key(fromFolder) is { Length: > 0 } key && Tasks.Any(t => t.Sessions.Any(s => WorktreeOwnership.Key(s.Folder) == key))
            ? new TaskBoard(Tasks.Select(t => t.Sessions.Any(s => WorktreeOwnership.Key(s.Folder) == key)
                ? t with
                {
                    Sessions = t.Sessions.Select(s => WorktreeOwnership.Key(s.Folder) == key ? s with { Folder = toFolder } : s).ToArray(),
                    UpdatedAt = now,
                }
                : t).ToArray())
            : this;

    /// <summary>
    /// The user ended the session with End or End all sessions (Deskbar-reports #32): its entry on task
    /// <paramref name="taskId"/> is ended now (if it was live) and marked <see cref="TaskSession.EndedByUserAt"/>, so
    /// nothing brings it back on its own (the mark's comment says what honours it). The task keeps its status. Only that
    /// task's entry: the same session on another task is that task's business. An unknown task or session is a failure;
    /// one already marked returns this same board.
    /// A task flagged <see cref="TaskItem.SortingOut"/> loses the flag, as in <see cref="SessionEnded"/>: the user stopped
    /// its sort-out session, so nothing is sorting it out any more (sort-out session design, step 9).
    /// </summary>
    /// <summary>
    /// The machine a session of the task runs on now (server-first placement PR 3b, "Restart on"): every entry of that
    /// session on the task gets <paramref name="host"/>, none for this PC. A join cannot say it: a rejoin keeps the host
    /// the entry had (Rejoined), which is right for every resume except one that moved the session off its server.
    /// </summary>
    public Result<TaskBoard> SetHost(Guid taskId, string sessionId, Maybe<Guid> host) =>
        Lookup(taskId)
            .Ensure(task => task.Sessions.Any(s => s.Id == sessionId), $"Session {sessionId} is not on this task.")
            .Map(task => task.Sessions.Any(s => s.Id == sessionId && s.Host != host)
                ? Replaced(task with { Sessions = task.Sessions.Select(s => s.Id == sessionId ? s with { Host = host } : s).ToArray() })
                : this);

    public Result<TaskBoard> EndedByUser(Guid taskId, string sessionId, DateTimeOffset now) =>
        Lookup(taskId)
            .Ensure(task => task.Sessions.Any(s => s.Id == sessionId), $"Session {sessionId} is not on this task.")
            .Map(task => task.Sessions.Any(s => s.Id == sessionId && !s.EndedByUser)
                ? RunEndedByUser(task with
                {
                    Sessions = task.Sessions.Select(s => s.Id == sessionId
                        ? s with { Ended = s.Ended.HasValue ? s.Ended : now, EndedByUserAt = now }
                        : s).ToArray(),
                    UpdatedAt = now,
                    SortingOut = false,
                }) is var ended && ended.Status != task.Status
                    // Only a run this End ended goes to sleep: a task already between runs that the user woke to look
                    // at stays awake when he ends a leftover session of it.
                    ? Replaced(ended).SleepUntilNextRun(taskId, now)
                    : Replaced(ended)
                : this);

    // ENDING THE LAST SESSION OF A RECURRING TASK'S RUN ENDS THE RUN, NOT THE REPEAT (Deskbar task cc981378, 2026-12-15).
    // The hourly overseer's session was ended by hand while its task stood In progress. Nothing resumes a session the user
    // ended, so the task sat In progress with no one on it: 25 minutes later the went-quiet check could reach no session
    // and handed it to the user as "No Claude session of this task can be reached", and the next occurrence was skipped
    // as "a run is already in progress", as every one after it would have been. Ending a run's sessions is the user
    // saying "this run is over"; ending the job is removing the repeat (ClearRepeat). So once no session of an In progress
    // recurring task can carry its run on (RecurringRuns.RunIsOver), the task goes back to Backlog, Claude's, and sleeps
    // until its next run (EndedByUser's SleepUntilNextRun), as a run that finished would. The thread, the status line
    // and the sessions stay, so the next run reads where this one stopped. A task waiting on the user keeps waiting:
    // its question is still his. Anything else comes back as it was. A task the went-quiet check had already handed back
    // (StalledTasks) loses that mark and its "no session can be reached" line here too: Replaced does not run Unmarked,
    // and the hand-back no longer says why the task is where it is.
    // An alert about the run (RecurringRuns.WithoutAlert) goes with it, or "end its session" would not clear what asked for it.
    static TaskItem RunEndedByUser(TaskItem task) =>
        task is { Repeat.HasValue: true, Status: TaskStatus.InProgress } && RecurringRuns.RunIsOver(task)
            ? task with
            {
                Status = TaskStatus.Backlog, Assignee = Assignee.Claude,
                HandedBack = Maybe<DateTimeOffset>.None, HandBackAsked = false,
                StatusLine = StalledTasks.WithoutUnreached(task.StatusLine),
            }
            : task.Repeat.HasValue && RecurringRuns.RunIsOver(task) ? RecurringRuns.WithoutAlert(task, task.UpdatedAt)
            : task;

    /// <summary>
    /// Petre stopped the session's turn with the Stop button (task e58a63c4): every entry of the session, on any task,
    /// remembers <paramref name="turnId"/> as its <see cref="TaskSession.StoppedTurn"/>, the id of the transcript's last
    /// turn once `claude stop` had ended it. No change to UpdatedAt: nothing about the task changed, only how a later
    /// resume reads the session's transcript. No entry of that id, or one that already holds that turn, returns this
    /// same board, so nothing is saved for nothing.
    /// </summary>
    public TaskBoard TurnStopped(string sessionId, string turnId) =>
        Tasks.Any(t => t.Sessions.Any(s => s.Id == sessionId && s.StoppedTurn != turnId))
            ? new TaskBoard(Tasks.Select(t => t.Sessions.Any(s => s.Id == sessionId && s.StoppedTurn != turnId)
                ? t with { Sessions = t.Sessions.Select(s => s.Id == sessionId ? s with { StoppedTurn = turnId } : s).ToArray() }
                : t).ToArray())
            : this;

    /// <summary>
    /// How long after a /clear a session starting with source "clear" in the same folder is taken for its successor
    /// (Ruling 19, <see cref="ClearedTaskIn"/>). The two hooks come from one keypress, so a minute is generous.
    /// </summary>
    public static readonly TimeSpan ClearedWithin = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Petre ran /clear in the session (its SessionEnd hook said reason "clear"; Ruling 19): every entry of it on an
    /// open task is marked replaced now (<see cref="TaskSession.ReplacedAt"/>) and ended if it was live, and those tasks
    /// keep their status. The conversation it held is over, so SessionKeeper never resumes it; the fresh one that
    /// follows joins the task through <see cref="ClearedTaskIn"/>. No entry of that id returns this same board.
    /// </summary>
    public TaskBoard SessionCleared(string sessionId, DateTimeOffset now) =>
        Tasks.Any(t => t.IsOpen && t.Sessions.Any(s => s.Id == sessionId))
            ? new TaskBoard(Tasks.Select(t => t.IsOpen && t.Sessions.Any(s => s.Id == sessionId)
                ? t with
                {
                    Sessions = t.Sessions.Select(s => s.Id == sessionId
                        ? s with { Ended = s.Ended.HasValue ? s.Ended : now, ReplacedAt = now }
                        : s).ToArray(),
                    UpdatedAt = now,
                }
                : t).ToArray())
            : this;

    /// <summary>
    /// The open task whose session was cleared (<see cref="SessionCleared"/>) within <see cref="ClearedWithin"/> before
    /// <paramref name="now"/> in a folder <paramref name="inFolder"/> accepts, the latest clear first: where a session
    /// that starts with source "clear" there belongs. The caller compares folders (RemoteControl normalises both sides,
    /// FolderPath.Same), so this needs no file system.
    /// </summary>
    public Maybe<TaskItem> ClearedTaskIn(Func<string, bool> inFolder, DateTimeOffset now) =>
        Tasks.Where(t => t.IsOpen)
            .SelectMany(t => t.Sessions
                .Where(s => s.ReplacedAt.HasValue && s.ReplacedAt.Value <= now && now - s.ReplacedAt.Value <= ClearedWithin && inFolder(s.Folder))
                .Select(s => (Task: t, At: s.ReplacedAt.Value)))
            .OrderByDescending(x => x.At)
            .Select(x => x.Task)
            .TryFirst();

    /// <summary>
    /// Makes the board agree with Claude Code's own list of live sessions (`claude agents --json`, ClaudeAgents), which
    /// is the truth: the SessionEnd hook is only a hint. It never arrives after a crash or a reboot, and a background
    /// session sends it at the end of every turn while the list still shows the session.
    ///   * END: every live session entry whose id the list does not show is marked ended now.
    ///   * REVIVE: for an id the list shows, the LATEST entry (by Joined, across all tasks) that had ended is live again.
    ///     Older entries of that id stay as they were, so one session is live on one task only. Never an entry the user
    ///     ended (TaskSession.EndedByUser, Deskbar-reports #32): a row Claude Code keeps listing after End, with no
    ///     process or one the kill missed, must not put the session back on the task he cleared.
    /// Only sessions change, never a task's status, and a task's UpdatedAt moves only when one of its sessions did, so a
    /// poll that finds nothing returns this same board and the caller saves nothing. Tasks without sessions (Petre's
    /// notes) are not touched. The caller must not pass an unreadable list as an empty one: an empty list here means
    /// every session is gone, and "cannot tell" ends nothing (global constraints), which is the caller's rule.
    /// </summary>
    public TaskBoard Reconcile(IReadOnlyCollection<ClaudeAgent> live, DateTimeOffset now)
    {
        var listed = live.Select(a => a.SessionId).ToHashSet();
        var latest = Tasks
            .SelectMany(t => t.Sessions.Select(s => (Task: t.Id, Session: s)))
            .Where(x => listed.Contains(x.Session.Id))
            .GroupBy(x => x.Session.Id)
            .Select(g => (Task: g.OrderByDescending(x => x.Session.Joined).First().Task, Session: g.Key))
            .ToHashSet();
        // A session on the paired server (TaskSession.Hosted, remote sessions step 3) is never in this PC's list: only the
        // server's row ends it (HostedStarts), never its absence here, and never while the link is down.
        var reconciled = Tasks.Select(t => (Old: t, Sessions: t.Sessions.Select(s =>
            s.Hosted ? s
            : listed.Contains(s.Id)
                // Not one its session left for another task (TaskSession.Moved, Deskbar task 7aeaa377): after a HandOver the
                // session has no entry on the task it works for, so the one it left would be its newest and come back live.
                ? (latest.Contains((t.Id, s.Id)) && s.Ended.HasValue && !s.EndedByUser && !s.Moved ? s with { Ended = Maybe<DateTimeOffset>.None } : s)
                : (s.IsLive ? s with { Ended = now } : s)).ToArray())).ToArray();
        // A task flagged SortingOut whose sort-out session is gone loses the flag (sort-out session design, step 9), as
        // SessionEnded clears it. WHY HERE: the sort-out session runs in the background, and a background session's own
        // SessionEnd hook is skipped (RemoteControl.Ended), so this sweep, not SessionEnded, is where its end reaches the
        // board. Without this the task would stay flagged, and skipped by triage, after its sort-out session was gone.
        // ONLY ON THE SECOND MISS IN A ROW (task review, Important finding): the list is read off the UI thread and applied
        // here as it was when the read started, so a session that joined during the read is unlisted, ended by this very
        // sweep, and revived by the next one (the flicker RemoteControl.Ended describes). Clearing on that first miss would
        // drop the flag for good while the sort-out session works on: triage would take the task and HandingOff would
        // refuse the hand-off. So the flag goes only when the session was ALREADY ended before this sweep (an earlier sweep
        // ended it) and is still unlisted now.
        var sortedOutGone = Tasks.Where(t => SortOutGoneTwice(t, listed)).Select(t => t.Id).ToHashSet();
        return reconciled.All(x => x.Sessions.SequenceEqual(x.Old.Sessions)) && sortedOutGone.Count == 0
            ? this
            : new TaskBoard(reconciled.Select(x => x.Sessions.SequenceEqual(x.Old.Sessions) && !sortedOutGone.Contains(x.Old.Id) ? x.Old : x.Old with
            {
                Sessions = x.Sessions, UpdatedAt = now,
                SortingOut = x.Old.SortingOut && !sortedOutGone.Contains(x.Old.Id),
            }).ToArray());
    }

    // A task still flagged SortingOut whose newest session entry was already ended before this sweep, by no other end
    // (moved, /clear, the user's End: those clear the flag themselves or are not the sort-out session's), and is still
    // missing from the list. A hosted entry is never judged by this PC's list. Read on the board BEFORE the sweep.
    static bool SortOutGoneTwice(TaskItem task, IReadOnlySet<string> listed) =>
        task.SortingOut
        && task.Sessions.Where(s => !s.Hosted).MaxBy(s => s.Joined) is { IsLive: false, Moved: false, Replaced: false, EndedByUser: false } newest
        && !listed.Contains(newest.Id);

    /// <summary>
    /// A live session Claude Code lists that no task knows (started in a terminal, or by another tool): it becomes a
    /// new In progress Claude task so it shows on the board. The title is the agent's name, else the last segment of
    /// its folder, else "Claude session". A session that already has a task, open or closed, is refused, so one session
    /// never makes two tasks (a closed one is Petre's decision to leave alone).
    /// </summary>
    public Result<(TaskBoard Board, TaskItem Task)> AdoptSession(ClaudeAgent agent, Maybe<Guid> workspace, DateTimeOffset now, Guid newId) =>
        Knows(agent.SessionId)
            ? Result.Failure<(TaskBoard, TaskItem)>($"Session {agent.SessionId} already has a task")
            : Create(AdoptedTitle(agent), workspace, new TaskSession(agent.SessionId, agent.Folder, now, Maybe<DateTimeOffset>.None), now, newId)
                // Marked, so it can go again if the session joins its own task after all (WithoutSessionElsewhere).
                .Map(made => (made.Board.Replaced(made.Task with { Adopted = true }), made.Task with { Adopted = true }));

    /// <summary>
    /// A session another session started with `claude --bg` becomes that session's HELPER (Deskbar task 2cac9192, Core's
    /// StartedSessions): an In progress Claude subtask of the starter's task, with the started session on it and
    /// <see cref="TaskItem.StartedBy"/> naming the starter. One level, as `task subtask` makes it: when the starter's task
    /// is itself a subtask, the helper goes under that task's parent (SubtaskParentFor). It takes the parent's
    /// workspace and reopens a Done parent, as any new subtask does. Refused when the started session already has a task
    /// (it joined one itself, or the keeper adopted it first) or the starter's task is no longer open.
    /// </summary>
    public Result<(TaskBoard Board, TaskItem Task)> AddHelper(Guid starterTask, string starterSessionId, string title, TaskSession session,
        DateTimeOffset now, Guid newId) =>
        Knows(session.Id)
            ? Result.Failure<(TaskBoard, TaskItem)>($"Session {session.Id} already has a task")
            : Tasks.TryFirst(t => t.Id == starterTask && t.IsOpen).ToResult($"Task {starterTask} is not open")
                .Map(own => SubtaskParentFor(own.Id).GetValueOrDefault(own))
                .Bind(up => Create(title, up.WorkspaceId, session, now, newId)
                    .Map(made => (made.Task with { ParentId = up.Id, StartedBy = starterSessionId, FiledBySession = true }) is var helper
                        ? (Board: made.Board.Replaced(helper), Task: helper)
                        : made))
                .Bind(added => added.Board.WithParentReopened(added.Task.Id, now).Map(board => (board, added.Task)));

    // A name Claude Code cut from one of Deskbar's own prompts (a copy of a resumed session is named after the resume
    // message) is no title (B4 of the limit-resume fix): the folder's name stands in.
    static string AdoptedTitle(ClaudeAgent agent) =>
        !string.IsNullOrWhiteSpace(agent.Name) && !SessionBriefing.IsDeskbarPrompt(agent.Name) ? agent.Name
        : agent.Folder.TrimEnd('\\', '/').Split('\\', '/').Last() is { Length: > 0 } folder ? folder
        : "Claude session";

    /// <summary>
    /// Claude's clear finish. The task stays in the list, waiting for Petre to close it. Becoming Done stamps
    /// <see cref="TaskItem.Raised"/>, which orders the Done group; a task already Done keeps its stamp.
    /// </summary>
    //
    // A RECURRING TASK'S DONE ENDS A RUN, NOT THE TASK (recurring tasks spec, task 0b78269e, Task 3). Done would pin it in
    // Petre's Done block and hand it to him, but a repeat is Claude's standing job: the run is over, so the task goes back
    // to Backlog (no Raised stamp and no Pin, so nothing is raised to him), stays Claude's, and sleeps until the next
    // occurrence, worked out from NOW (never caught up). <paramref name="zone"/> null means the machine's own zone.
    public Result<TaskBoard> MarkDone(Guid id, DateTimeOffset now, TimeZoneInfo? zone = null) =>
        Tasks.FirstOrDefault(t => t.Id == id) is { IsOpen: true, Repeat.HasValue: true } recurring
            // A QUESTION FROM AN EARLIER RUN STAYS (Deskbar task 91dbb922, RecurringRuns.QuestionOutlivesRun): the schedule goes
            // on while the user has not answered, so a later run's done must not take the question from them. RunDoneAt is then
            // the only trace of the done, since the status stays Waiting on you (RecurringRuns.RunFinished).
            ? ChangeOpen(id, was => RecurringRuns.QuestionOutlivesRun(was)
                ? was with { NextRun = recurring.Repeat.Value.Schedule.Next(now, zone ?? TimeZoneInfo.Local), RunDoneAt = now, UpdatedAt = now }
                : RecurringRuns.WithoutAlert(was, now) with
                {
                    Status = TaskStatus.Backlog,
                    Question = Maybe<string>.None,
                    Assignee = Assignee.Claude,
                    NextRun = recurring.Repeat.Value.Schedule.Next(now, zone ?? TimeZoneInfo.Local),
                    RunDoneAt = now,
                    UpdatedAt = now,
                })
                // A second step on purpose: Woken drops a snooze whenever the status changes in the SAME step, and this
                // step changed it, so the snooze goes on afterwards, where the status is already Backlog.
                .Map(board => board.SleepUntilNextRun(id, now))
            // AN EVERGREEN TASK IS NEVER DONE (Deskbar task 8e5b3ab2, TaskItem.Evergreen). Refused before the subtask wait, so
            // it never turns into "Finished. Waits for its open subtask". A repeat that is also evergreen took the branch
            // above: its done ends a run and the task stays open, which is what evergreen asks for anyway.
            : Tasks.FirstOrDefault(t => t.Id == id) is { IsOpen: true, Evergreen: true }
                ? Result.Failure<TaskBoard>(EvergreenNotDone)
            // A PARENT WAITS FOR ITS SUBTASKS (Deskbar task a23a93e4, SubtaskWait's header): while one of them is unfinished
            // (neither Done nor closed) the parent cannot be Done, and the refusal names what is left. TaskService.MarkDone
            // puts the waiting line on the task, and the last subtask to finish wakes the parent's session.
            : SubtaskWait.HoldsDone(this, id)
                ? Result.Failure<TaskBoard>(SubtaskWait.Refusal(SubtaskWait.Unfinished(this, id)))
                : ChangeOpen(id, t => BecameDone(t, now) with { Question = Maybe<string>.None, UpdatedAt = now, Assignee = Assignee.Me, WaitsForSubtasks = false })
                    // A BATCH FINISHES ITS SUBTASKS WITH IT (TaskItem.Batch, task efab8102): they were built in its session,
                    // so they turn Done with it in the same step (SubtaskWait.HoldsDone lets a batch through for this).
                    .Bind(board => board.WithBatchSubtasksDone(id, now));

    /// <summary>
    /// The task's Done was refused for an unfinished subtask (Deskbar task a23a93e4, SubtaskWait): it is marked as waiting
    /// for its subtasks (<see cref="TaskItem.WaitsForSubtasks"/>) and its status line says so, for Petre to read.
    /// </summary>
    public Result<TaskBoard> WaitForSubtasks(Guid id, DateTimeOffset now) =>
        ChangeOpen(id, t => t with { WaitsForSubtasks = true, StatusLine = SubtaskWait.Line, UpdatedAt = now });

    // --- what Petre does ---------------------------------------------------------------------------

    /// <summary>
    /// Petre closes the task: it leaves the lists. Closing a closed task is refused, and so is closing a parent while any
    /// of its subtasks is still open (task 842e1ba4, Petre: "closing a parent task shouldn't be possible if not all
    /// children are also closed"): the parent stands for the whole piece of work, so it cannot be ticked off while part
    /// of that work is still open. The refusal names what is left (<see cref="TaskViews.CloseSubtasksFirst(IReadOnlyList{string})"/>), and
    /// every way to close (the bar's tick and menu, the window's, `task close`) comes through here, so none can skip it.
    /// A Done subtask does not hold the close: it closes with the parent (task a718f630, <see cref="CloseHeldBy"/>). Nor
    /// does a recurring one: the close detaches it and it runs on as a task of its own (Deskbar task 58da81fe).
    /// </summary>
    //
    // CLAUDE STILL AT IT (task 37cd7081, 2026-11-25, Petre: "let's prohibit closing tasks that aren't yet done", then,
    // offered the choice, "live session, but offer stop"). Closing ends no session, so a task closed under a session
    // still working left that session running with nowhere to report: every one of its task commands is refused on a
    // closed task, and a PR it had in flight could finish or stall with no word on the task. So an open task that is
    // neither Done nor waiting on Petre and has a live session (<see cref="ClaudeStillWorking"/>) refuses too, with
    // <see cref="TaskViews.ClaudeStillWorkingRefusal"/>. Only that: Petre's own notes, and tasks whose sessions have
    // all ended, close as before, and a Done task closes whatever its session is doing (the keeper stops it once idle).
    // <paramref name="stoppingClaude"/> is the way past it, for "Stop Claude and close" (ClaudeTaskActions.StopAndClose
    // closes with it and then stops the sessions, and `task close --stop-claude`). It never skips the subtask rule.
    // A task WAITING ON PETRE is not Claude working (task 3cdd0a52, below on ClaudeStillWorking), but it is not finished
    // either, so it has its own refusal, the next paragraph.
    //
    // NOT FINISHED (task 579f2e4c, 2026-11-27, Petre with a screenshot of a waiting task he had just ticked off: "i
    // shouldn't be allowed to just close a task that's still ongoing / still has an active session or has a question,
    // that hasn't yet been merged"). Task 3cdd0a52 let a task waiting on him close on one tick, so a waiting task with a
    // question still open, a live session and nothing merged closed as easily as a note, and only the undo window saved
    // it. So an open task that is not Done, still asks something or has a live session, and whose work is not merged
    // (<see cref="Unfinished"/>) refuses a plain close too, with <see cref="TaskViews.UnfinishedRefusal"/>. Whether its
    // work is merged is not on the board: it is what GitHub said about the task's recorded pull requests, which
    // TaskService keeps (TaskService.Merged) and passes in as <paramref name="merged"/>. None given (the board on its own,
    // the tests) means nothing is known merged. A task whose pull requests have merged closes at once again, as 3cdd0a52
    // wanted for the installed change that started it. <paramref name="anyway"/> is the way past it, the ticks' "Close
    // anyway" and `task close --anyway`: a task given up on has to be closable somehow, and a hard refusal would leave no
    // way to drop one whose pull request will never merge. Stopping Claude passes it too, since that is also a close
    // Petre asked for in so many words. Neither ever skips the subtask rule.
    public Result<TaskBoard> Close(Guid id, DateTimeOffset now, bool stoppingClaude = false, bool anyway = false,
        Func<TaskItem, bool>? merged = null) =>
        // Only an OPEN task is checked for open subtasks, so closing a closed task still says it is closed.
        // The refusal names the open subtasks (task 452487b4): Petre met it on a parent whose subtask was out of sight
        // and read it as "it doesn't have a subtask", so the words say which task is in the way.
        // Only the subtasks a close would not carry along hold it back (CloseHeldBy, task a718f630).
        Tasks.FirstOrDefault(t => t.Id == id) is { IsOpen: true } && CloseHeldBy(id) is { Count: > 0 } held
            ? Result.Failure<TaskBoard>(TaskViews.CloseSubtasksFirst(held.Select(t => t.Title).ToArray()))
            // ClaudeStillWorking is false for a closed task, so closing a closed task still says it is closed.
            : !stoppingClaude && Tasks.FirstOrDefault(t => t.Id == id) is { } task && ClaudeStillWorking(task)
                ? Result.Failure<TaskBoard>(TaskViews.ClaudeStillWorkingRefusal)
                // Unfinished is false for a closed task too, for the same reason.
                : !stoppingClaude && !anyway && Tasks.FirstOrDefault(t => t.Id == id) is { } unfinished
                  && Unfinished(unfinished, merged?.Invoke(unfinished) ?? false)
                    ? Result.Failure<TaskBoard>(TaskViews.UnfinishedRefusal)
                    // Its Done subtasks close with it, in the same change (task a718f630, CarriedSubtasks); its recurring ones
                    // are detached in that change instead (Deskbar task 58da81fe).
                    // Closing drops the priority mark (Deskbar task 861bbb5a, TaskItem.Priority); an Undo does not put it back.
                    : ChangeOpen(id, t => t with
                    {
                        Status = TaskStatus.Closed, Question = Maybe<string>.None, UpdatedAt = now, Priority = false,
                        // A close ends whatever his message reopened (TaskItem.ReopenedByReply), so a later reopen starts clean.
                        ReopenedByReply = Maybe<DateTimeOffset>.None,
                    })
                        .Bind(board => board.WithCarriedClosed(CarriedSubtasks(id), now));

    /// <summary>
    /// Whether the task is not finished (see <see cref="Close"/>, task 579f2e4c): it is open and not Done, it still asks
    /// Petre something or has a live session, and its work is not <paramref name="merged"/>. A plain close refuses it,
    /// and the bar's and the window's ticks open the "Close anyway" menu instead. <see cref="ClaudeStillWorking"/> is
    /// asked first, so a task Claude is working on gets the stop menu, never this one.
    /// </summary>
    //
    // Only the question and a live session count as "still ongoing". Petre's notes have neither, and a task whose
    // sessions have all ended and asks nothing closes on one tick as before (task 37cd7081's ruling: "live session, but
    // offer stop", not every task short of Done). Done is finished whatever its pull requests say: a session marks Done
    // only after its merge and deploy (the briefing's order), or Petre did by hand.
    public static bool Unfinished(TaskItem task, bool merged) =>
        task.IsOpen && !task.Status.IsSettled() && !merged && (task.Question.HasValue || task.HasLiveSession);

    /// <summary>
    /// Whether closing the task would leave Claude working on it (see <see cref="Close"/>): it is open, neither Done nor
    /// waiting on Petre, and a session is live on it. The bar's and the window's ticks ask this first and offer "Stop
    /// Claude and close" instead.
    /// </summary>
    //
    // WAITING ON PETRE IS NOT CLAUDE WORKING (task 3cdd0a52, 2026-11-27, Petre with a screenshot: "done task is asking me
    // to close claude"). The task had asked him to install the release that carried its change; he installed it, its
    // mark filled in green, and the tick still said "Claude is still working on this task" and offered to stop it. A
    // task waiting on Petre has handed its turn to him: a reply from him sets the question aside and puts it back In
    // progress first, so while it waits Claude is not working on the task. What can still run is the end of the turn
    // that asked, or the session's own background job (a Monitor on a pull request or a release, which may wake it to
    // rebase while the question holds, RepliedTasks' header). Closing the task does not strand that one: the
    // keeper stops a Closed task's session once its turn is over, even while such a job runs (SessionKeeper, task
    // 607af1db). So the stop menu here only got in the way, and its words were wrong. This is also how the lists already
    // read it: TaskViews.AtWork leaves a waiting task out of the Claude working block.
    public static bool ClaudeStillWorking(TaskItem task) =>
        task.IsOpen && task.Status is not (TaskStatus.Done or TaskStatus.WaitingOnYou or TaskStatus.WaitingOnOthers) && task.HasLiveSession;

    /// <summary>
    /// A closed task comes back: In progress while a session is live on it, else Backlog, at the top of its quadrant
    /// (Ruling 25: it left the list, so it comes back the way a new task arrives). A subtask brings its closed parent
    /// back with it (<see cref="WithParentReopened"/>).
    /// </summary>
    //
    // A RECURRING TASK COMES BACK WITH ITS REPEAT (recurring tasks spec, Task 3): closing kept the repeat, so reopening
    // resumes it from now. Its next run is worked out from the reopening (a task closed for two days does not run the
    // runs it missed), it is Claude's again, and it sleeps until that run when it is between runs. Snoozed in a second
    // step, because Woken drops a snooze when the status changes in the same one.
    public Result<TaskBoard> Reopen(Guid id, DateTimeOffset now, TimeZoneInfo? zone = null) =>
        Tasks.FirstOrDefault(t => t.Id == id) is { IsOpen: true }
            ? Result.Failure<TaskBoard>(TaskIsNotClosed)
            : Change(id, t => Resumed(t, Reopened(t, now), now, zone))
                .Bind(board => board.WithParentReopened(id, now, zone))
                .Map(board => board.SleepUntilNextRun(id, now));

    // EVERY WAY OUT OF CLOSED RESUMES A REPEAT FROM NOW (recurring tasks spec, Task 3 review): Reopen, UndoClose, a status
    // set by hand and a parent brought back by its subtask all pass through here. Without it a recurring task reopened by
    // any route but Reopen kept the NextRun it had when it was closed, long past, and the sweep would have started a run
    // at once. `was` is the task before the change and `now` the task after it; a task that was already open, or has no
    // repeat, comes back as it is. The assignee goes to Claude only when it lands in Backlog or In progress (a status set
    // by hand to Waiting on you or Done is his). The caller then snoozes it in a second step (SleepUntilNextRun).
    static TaskItem Resumed(TaskItem was, TaskItem after, DateTimeOffset at, TimeZoneInfo? zone) =>
        was.IsOpen ? after
        // Finished work taken up again: its last line ("Merged, released") is over, so no later start brings it back
        // (TaskItem.SessionLine). A repeat keeps its line, which its next run may read (Deskbar-reports #203).
        : !after.Repeat.HasValue ? after with { SessionLine = Maybe<SessionLine>.None }
        : after with
        {
            NextRun = after.Repeat.Value.Schedule.Next(at, zone ?? TimeZoneInfo.Local),
            Assignee = after.Status is TaskStatus.Backlog or TaskStatus.InProgress ? Assignee.Claude : after.Assignee,
        };

    // What a reopening makes of a closed task, shared by Reopen and by a parent coming back with its subtask. The
    // assignee is derived from what the task is now (Ruling 57 review): a session still live on it is Claude's work in
    // progress, otherwise it is back in the backlog and his.
    TaskItem Reopened(TaskItem t, DateTimeOffset now) => OnTopIfClosed(t) with
    {
        Status = t.HasLiveSession ? TaskStatus.InProgress : TaskStatus.Backlog,
        Assignee = Assignee.DerivedFor(t.HasLiveSession, t.HasLiveSession ? TaskStatus.InProgress : TaskStatus.Backlog),
        UpdatedAt = now,
    };

    /// <summary>
    /// Undo on a line just closed (the bar's and the window's six seconds). UNDO MEANS EXACTLY UNDO (Ruling 31): the
    /// task comes back with the status it had before the close, <paramref name="was"/>, whatever it was (a note set to
    /// In progress by hand stays In progress), and a task that waited on Petre gets its <paramref name="question"/> back
    /// and goes back into the pinned block. Neither Raised nor the rank moves, so the line is exactly where it was: it
    /// never left the screen. A task that is not closed is refused, and so is Closed as the status to come back to. A
    /// subtask whose parent was closed in those six seconds brings the parent back (<see cref="WithParentReopened"/>).
    /// </summary>
    // A recurring task undone from a close resumes its repeat from now (Resumed), like every way out of Closed.
    // `carried`: the subtasks the close took along, as they were before it (CarriedSubtasks, task a718f630); see below.
    public Result<TaskBoard> UndoClose(Guid id, TaskStatus was, Maybe<string> question, DateTimeOffset now, TimeZoneInfo? zone = null,
        IReadOnlyList<TaskItem>? carried = null) =>
        Tasks.FirstOrDefault(t => t.Id == id) is { IsOpen: true } ? Result.Failure<TaskBoard>(TaskIsNotClosed)
        : was == TaskStatus.Closed ? Result.Failure<TaskBoard>("A closed task cannot come back closed")
        : Change(id, t => Resumed(t, t with
        {
            Status = was,
            Question = was == TaskStatus.WaitingOnYou ? question : Maybe<string>.None,
            UpdatedAt = now,
        }, now, zone))
            .Bind(board => board.WithParentReopened(id, now, zone))
            .Map(board => board.SleepUntilNextRun(id, now))
            .Bind(board => board.WithCarriedReopened(carried ?? [], now));

    // THE DONE SUBTASKS THE CLOSE TOOK COME BACK WITH IT (task a718f630). A parent's close closes its Done subtasks in the
    // same change (Close, WithCarriedClosed), so Undo, which is exactly undo (Ruling 31), brings them back too. Which ones
    // is not read off the board: the bar and the panel ask CarriedSubtasks just before the close and keep the answer with
    // the rest of what Undo gives back (their PendingClose). A first cut matched the closed subtasks' stamp against the
    // parent's, and the review found that broken on the common road: "Stop Claude and close" writes a note on the parent
    // right after its close, which restamps it, and a later change stamping a parent and a subtask closed earlier by hand
    // at once (a deleted workspace, a session that ends) would have brought back one the close never took.
    // Each comes back as it was before the close: its status (Done), and its snooze, which the close's change of status
    // dropped (Woken) and which the second change puts back now that the status no longer moves. One no longer closed, or
    // gone, is left alone.
    // A recurring subtask the close detached (LetGoByClose, Deskbar task 58da81fe) was never closed, so it is not reopened:
    // it goes back under the parent, but only while it is still open and still on its own. One he has closed, ended the
    // schedule of or put under another task since is his later decision, and Undo leaves it be. Back under a batch, its
    // sessions stand down for the batch's again, as SetParent does (a run may have started in the Undo window, while it was
    // a task of its own).
    Result<TaskBoard> WithCarriedReopened(IReadOnlyList<TaskItem> carried, DateTimeOffset now) =>
        carried.Aggregate(Result.Success(this), (board, was) => board.Bind(b =>
            LetGoByClose(was)
                ? b.Tasks.Any(t => t.Id == was.Id && t.IsOpen && t.ParentId.HasNoValue && t.Repeat.HasValue)
                    ? b.Change(was.Id, t => t with { ParentId = was.ParentId, UpdatedAt = now })
                        .Map(back => back.WithBatchSessionsStoodDown(was.ParentId.Value, now))
                    : Result.Success(b)
            : b.Tasks.Any(t => t.Id == was.Id && !t.IsOpen)
                ? b.Change(was.Id, t => t with { Status = was.Status, UpdatedAt = now })
                    // Back on its own terms (Deskbar task c6dc34b6): its project may have woken since it was closed.
                    .Bind(back => back.Change(was.Id, t => t with { SnoozedUntil = was.SnoozedUntil, SleepsWithProject = Maybe<Guid>.None }))
                : Result.Success(b)));

    /// <summary>
    /// Any status but Closed, by hand, from any status (a closed task set to Done is reopened as Done, at the top of
    /// its quadrant as <see cref="Reopen"/> brings it). Closed goes through <see cref="Close"/>, the one way to close.
    /// Leaving Waiting on you drops the question; setting it by hand does not move <see cref="TaskItem.Raised"/>, since
    /// no session asked anything. Becoming Done by hand stamps it, as <see cref="MarkDone"/> does. A closed subtask
    /// set to a status is open again, so its closed parent comes back too (<see cref="WithParentReopened"/>).
    /// </summary>
    public Result<TaskBoard> SetStatus(Guid id, TaskStatus status, DateTimeOffset now, TimeZoneInfo? zone = null) =>
        status == TaskStatus.Closed
            ? Result.Failure<TaskBoard>(UseClose)
            // Waiting on others by hand keeps the rule `task waiting` keeps (Deskbar-reports #137, WaitsOnWhom): an open
            // thread with someone at its other end, or nothing would ever bring the task back.
            : status == TaskStatus.WaitingOnOthers && Tasks.FirstOrDefault(t => t.Id == id) is { } waiting && OpenThreadsWithOthers(waiting).Count == 0
                ? Result.Failure<TaskBoard>(NoThreadWithOthers)
            // An evergreen task is never Done (TaskItem.Evergreen, Deskbar task 8e5b3ab2), by hand either: the menus no longer
            // offer it, and `task status` hears why.
            : status == TaskStatus.Done && Tasks.Any(t => t.Id == id && t.Evergreen)
                ? Result.Failure<TaskBoard>(EvergreenNotDone)
            : Change(id, t => Resumed(t, (status == TaskStatus.Done ? BecameDone(OnTopIfClosed(t), now) : OnTopIfClosed(t)) with
            {
                Status = status,
                Question = status == TaskStatus.WaitingOnYou ? t.Question : Maybe<string>.None,
                // The assignee follows the status set by hand (Ruling 57 review): waiting on him or done is his; leaving
                // either for in progress or the backlog derives it again (a Claude task goes back to Claude, a note stays
                // his); any other change of status leaves it alone.
                Assignee = status is TaskStatus.WaitingOnYou or TaskStatus.Done ? Assignee.Me
                    : t.Status is TaskStatus.WaitingOnYou or TaskStatus.Done ? Assignee.DerivedFor(t.IsClaudes, status)
                    : t.Assignee,
                // When it began waiting (Ruling 62 review): what `answered` settles comments since.
                WaitingSince = status == TaskStatus.WaitingOnYou && t.Status != TaskStatus.WaitingOnYou ? now : t.WaitingSince,
                // Joining a part of the pinned block (the questions, or the Done tasks) puts it on top of that part, as
                // an ask or Claude's finish does (task f41d7857); a task already there keeps its place.
                Pin = status.IsPinned() && t.Status != status ? TopPin(status, id) : t.Pin,
                // A status set by hand is his say over the task, so the mark of his reopening message goes
                // (TaskItem.ReopenedByReply, Deskbar task f1168835).
                ReopenedByReply = Maybe<DateTimeOffset>.None,
                Adopted = false,
                UpdatedAt = now,
            }, now, zone))
            // A recurring task leaving Closed resumes its repeat from now and sleeps (Resumed, SleepUntilNextRun); a task
            // that was already open is left as it is, so a status set by hand never puts a running one to sleep.
            .Bind(board => board.WithParentReopened(id, now, zone))
            .Map(board => Tasks.First(t => t.Id == id).IsOpen ? board : board.SleepUntilNextRun(id, now))
            // A batch the user sets Done finishes its subtasks as its session's Done does (TaskItem.Batch, task efab8102).
            .Bind(board => status == TaskStatus.Done ? board.WithBatchSubtasksDone(id, now) : Result.Success(board));

    // --- waiting on others (Deskbar task 99d102ec, Deskbar-reports #137; TaskStatus.WaitingOnOthers' comment) ----------

    /// <summary>The refusal when a task has no open thread with someone at its other end to wait on.</summary>
    public const string NoThreadWithOthers =
        "The task has no open GitHub thread with someone at its other end (a colleague's issue it picked up, one it filed for a colleague, or a colleague's pull request it asked on), so nothing would bring it back; mark it done or ask the user instead";

    /// <summary>The refusal when the task still asks the user something.</summary>
    public const string StillAsks = "The task still asks the user something; settle the question first (task answered)";

    /// <summary>
    /// The task's open threads that have someone else at their other end (TaskItem.IsWithOthers' sides: Picked, Filed,
    /// Asked), oldest first: what a task waiting on others waits on. A problem report's thread is none (Deskbar task 8592d581).
    /// </summary>
    public static IReadOnlyList<TaskIssue> OpenThreadsWithOthers(TaskItem task) =>
        task.Issues.Where(i => !i.Closed && TaskItem.IsWithOthers(i)).ToArray();

    /// <summary>
    /// A session's `task waiting` (Deskbar-reports #137): its own side of the task is finished and the other end of a thread
    /// has the next move. The task becomes Waiting on others with <paramref name="line"/> (what they have to do) as its
    /// status line, out of view until they answer (TaskItem.IsOutOfView). Refused for a closed task, a task that still asks
    /// the user something (its question would vanish with the status), and a task with no open thread with someone at its
    /// other end (<see cref="NoThreadWithOthers"/>), since only that thread's next comment or close brings it back.
    /// </summary>
    // The assignee stays as it is (Claude's, for a session's task): when the other side answers it is Claude's work again,
    // and nothing here is the user's move. Not pinned: the pinned block is for what waits on him. UpdatedAt orders the
    // Waiting on others list (TaskViews.WaitingOnOthers), so the latest to start waiting is on top.
    public Result<TaskBoard> WaitOnOthers(Guid id, string line, DateTimeOffset now) =>
        Tasks.FirstOrDefault(t => t.Id == id) is not { IsOpen: true } task ? Result.Failure<TaskBoard>($"No open task {id}")
        : task.Status == TaskStatus.WaitingOnYou || task.Question.HasValue ? Result.Failure<TaskBoard>(StillAsks)
        : OpenThreadsWithOthers(task).Count == 0 ? Result.Failure<TaskBoard>(NoThreadWithOthers)
        : CleanText(line, "Say on stdin what the other side has to do").Bind(clean => ChangeOpen(id, t => t with
        {
            Status = TaskStatus.WaitingOnOthers,
            StatusLine = clean,
            // Written by the session, so it is the line a later start gives back, not the one before it.
            SessionLine = new SessionLine(clean),
            QuestionSetAside = Maybe<string>.None,
            WaitsForSubtasks = false,
            ReopenedByReply = Maybe<DateTimeOffset>.None,
            UpdatedAt = now,
        }));

    /// <summary>
    /// The other side answered on a thread of a task waiting on others (TaskService.IssueLooked, Deskbar-reports #137): it
    /// is In progress and Claude's again, with <paramref name="line"/> as its status line until its session, which the issue
    /// watch's nudge wakes, writes its own. This same board for a task that is not waiting on others.
    /// </summary>
    public TaskBoard OthersAnswered(Guid id, string line, DateTimeOffset now) =>
        Tasks.FirstOrDefault(t => t.Id == id) is { IsOpen: true, Status: TaskStatus.WaitingOnOthers }
            ? ChangeOpen(id, t => t with
                {
                    Status = TaskStatus.InProgress,
                    Assignee = t.IsClaudes ? Assignee.Claude : t.Assignee,
                    StatusLine = line,
                    // What the session wrote before the answer no longer says where the task stands.
                    SessionLine = Maybe<SessionLine>.None,
                    UpdatedAt = now,
                }).GetValueOrDefault(this)
            : this;

    // --- a closed task whose thread goes on (Deskbar task b33b9d9f) -------------------------------------------------------
    //
    // Petre: "when i close a task and if its corresponding gh isn't yet closed, and if there's new activity on the issue
    // after i close the task, my task should reawaken, even from closed". Before this the issue watch dropped a task's
    // threads the moment it closed; only a thread assigned to him with the `claude` label was heard again, by the inbox,
    // which made a second task for it (InboxRules.Decide, TakeAgain).

    /// <summary>
    /// Whether the issue watch follows this thread of a closed task: one the task was made for or filed (Picked, Filed) that
    /// GitHub still had open at the last look. Not for a duplicate (its original has the work), a click-made task never
    /// started (the inbox still gives out its thread), a recurring task, or a thread that an open task, or one closed later,
    /// holds on the same side: one comment brings back one task. False for an open task.
    /// </summary>
    // Why only those two sides: they are the task's corresponding thread. Deskbar closes a task's own issue (Briefing) with
    // the task, and the user's own pull request (Author) goes unheard from Done on already. A thread the task only asked
    // something on (Asked) is somebody else's work: every remark there, between two colleagues or from the user's own session
    // whose pull request it is, would bring the closed task back.
    // A recurring task is closed to end its schedule, and reopening one starts a run and the schedule with it.
    // "The same side" is the same marker (TaskIssues.OwnMarker): one PC can hold both ends of a thread, the task that filed
    // an issue and the one that picked it up, and each hears the other's comments.
    public bool FollowsAfterClose(TaskItem task, TaskIssue issue) =>
        !task.IsOpen && !issue.Closed && (issue.Side is IssueSide.Picked or IssueSide.Filed) && TaskItem.IsWithOthers(issue)
        && !task.IsDuplicate && !task.Unclaimed && task.Repeat.HasNoValue
        && !Tasks.Any(other => other.Id != task.Id
            && other.Issues.Any(i => i.Link.Key == issue.Link.Key && TaskIssues.OwnMarker(i) == TaskIssues.OwnMarker(issue))
            && (other.IsOpen || !other.IsDuplicate && !other.Unclaimed && other.Repeat.HasNoValue && ClosedAfter(other, task)));

    // Which of two closed tasks closed last; two closed in one change (a parent and its subtasks) go by id, so one wins.
    static bool ClosedAfter(TaskItem one, TaskItem other) =>
        (InboxRules.ClosedAt(one), one.Id).CompareTo((InboxRules.ClosedAt(other), other.Id)) > 0;

    /// <summary>
    /// Whether new activity on this thread reopens the closed task (TaskService.IssueLooked): the watch follows it
    /// (<see cref="FollowsAfterClose"/>) and knows where it stood when the task closed (<see cref="TaskIssue.HeardClosed"/>).
    /// </summary>
    public bool HearsAfterClose(TaskItem task, IssueLink link) =>
        task.Issues.Any(i => i.Link.Key == link.Key && i.HeardClosed && FollowsAfterClose(task, i));

    /// <summary>
    /// Whether one of the task's sessions could be woken for news: none the user ended (End is his word that it stays
    /// ended, TaskSession.EndedByUser), none replaced or moved away.
    /// </summary>
    public static bool HasSessionToWake(TaskItem task) => task.Sessions.Any(s => !s.EndedByUser && !s.Replaced && !s.Moved);

    /// <summary>
    /// A closed task brought back by new activity on its thread: reopened as <see cref="Reopen"/> does it, with
    /// <paramref name="line"/> as its status line, and In progress and Claude's when it has a session to wake, as a task
    /// waiting on others becomes when they answer (<see cref="OthersAnswered"/>). Without one it is in the user's backlog.
    /// Refused for a task that is not closed.
    /// </summary>
    public Result<TaskBoard> Reawakened(Guid id, string line, DateTimeOffset now, TimeZoneInfo? zone = null) =>
        Reopen(id, now, zone).Bind(board => board.ChangeOpen(id, t => HasSessionToWake(t)
            ? t with { Status = TaskStatus.InProgress, Assignee = Assignee.Claude, StatusLine = line }
            : t with { StatusLine = line }));

    // --- the flags and the order (Task 12; TaskOrder.cs) -------------------------------------------

    /// <summary>
    /// A toggle on a line, or `task flag`: one flag on or off. The task goes to the top of the quadrant it lands in, as
    /// a new arrival there. A flag set to what it already is returns this same board. A task waiting on Petre takes
    /// its flags (it shows them) but stays pinned until answered; a closed task is refused.
    /// </summary>
    public Result<TaskBoard> SetFlag(Guid id, TaskFlag flag, bool on, DateTimeOffset now) =>
        Lookup(id).Bind(task => ToQuadrant(task, task.Quadrant.With(flag, on), now));

    // SetFlag's move: the task to the top of `quadrant`, both flags set to match; the same quadrant returns this same
    // board. A drag between quadrants (the Matrix's cells included) goes through Place instead, which takes a place.
    Result<TaskBoard> ToQuadrant(TaskItem task, Quadrant quadrant, DateTimeOffset now) =>
        !task.IsOpen ? Result.Failure<TaskBoard>(TaskIsClosed)
        : task.Quadrant == quadrant ? this
        : Replaced(WithFlags(task, quadrant) with { Rank = TopRank(quadrant, task.Id), UpdatedAt = now, Adopted = false });

    /// <summary>
    /// A drag, or `task order`: the task goes to <paramref name="place"/> in <paramref name="quadrant"/>, and dropping
    /// it in another quadrant than its own sets that quadrant's flags. It takes the middle of its new neighbours'
    /// ranks, so only the moved task changes; when the numbers between two neighbours run out (the same gap halved
    /// some fifty times) the quadrant is numbered afresh and every task whose rank changed is stamped. A drop where the
    /// task already is returns this same board. Refused: a closed task, and a place beside a task that is not in that
    /// quadrant's order.
    ///
    /// A task waiting on Petre or Done stays pinned above the quadrants until it is answered or closed (Ruling 25, task
    /// eefb986a), but it is no longer fixed there (task f41d7857, Petre: "drag and drop of tasks waiting on me doesn't
    /// work ... it should"). In its own quadrant the place is a place in its part of the pinned block
    /// (<see cref="PlacePinned"/>), which is what a drag on the bar or in the List and `task order` mean; in another
    /// quadrant (a drag to another cell of the Matrix) the task takes that quadrant's flags, as a toggle would, and stays
    /// pinned.
    /// </summary>
    public Result<TaskBoard> Place(Guid id, Quadrant quadrant, TaskPlace place, DateTimeOffset now) =>
        Lookup(id).Bind(task =>
            !task.IsOpen ? Result.Failure<TaskBoard>(TaskIsClosed)
            : task.Status.IsPinned()
                ? task.Quadrant == quadrant ? PlacePinned(id, place, now) : ToQuadrant(task, quadrant, now)
            : IndexFor(task, quadrant, place).Map(index => Placed(task, quadrant, index, now)));

    /// <summary>
    /// A drag within the pinned block (task f41d7857): the task goes to <paramref name="place"/> among the tasks of its
    /// own part of the block, the questions or the Done tasks (<see cref="PinnedPart"/>), whatever their quadrants. The
    /// questions stay above the Done tasks (task eefb986a), so neither part is dragged into the other. It takes the
    /// middle of its new neighbours' pins (<see cref="TaskItem.Pin"/>) as <see cref="Place"/> takes ranks, numbering
    /// the part afresh when they run out. Its flags and its rank are left alone, so once answered or put back to work
    /// it goes back to its place in its quadrant. A drop where it already is returns this same board. Refused: a closed
    /// task, a task that is not pinned, and a place beside a task outside its part.
    /// </summary>
    public Result<TaskBoard> PlacePinned(Guid id, TaskPlace place, DateTimeOffset now) =>
        Lookup(id).Bind(task =>
            !task.IsOpen ? Result.Failure<TaskBoard>(TaskIsClosed)
            : !task.Status.IsPinned() ? Result.Failure<TaskBoard>(NotPinned)
            : IndexIn(PinnedPart(task.Status), task, place,
                    task.Status == TaskStatus.Done ? "the done tasks on top" : "the tasks waiting on you")
                .Map(index => Repinned(task, index, now)));

    /// <summary>
    /// One quadrant's tasks in their manual order: open, not waiting on Petre and not Done (both are pinned above every
    /// quadrant, <see cref="Pinned"/>), smallest rank first. Two equal ranks (a hand-edited file) fall back to the newest raised first, then the id, so
    /// the order is always the same.
    /// </summary>
    public IReadOnlyList<TaskItem> Group(Quadrant quadrant) =>
        Tasks.Where(t => t.IsOpen && !t.Status.IsPinned() && t.Quadrant == quadrant)
            .OrderBy(t => t.Rank).ThenByDescending(t => t.Raised).ThenBy(t => t.Id)
            .ToArray();

    // A RENAME KEEPS THE FIRST TITLE OF A TASK A SESSION HAS JOINED (task e487e2e6, the user: "I want to see my message as
    // first message in the chat"). He starts a session by typing his whole request as the title; the session renames the
    // task to a few words, and the old title would be gone from everywhere. So the first rename of such a task copies the
    // title it replaces into FirstWords, once: a later rename (the second title is the session's) leaves it. A task with no
    // session is a note, and a rename of a note is a fixed typo, so it stores nothing. The words come from the task's own
    // title here and never from a transcript, which Deskbar only reads. An ADOPTED task (AdoptSession) has Deskbar's title,
    // the session's name or its folder, which he never typed, so it keeps nothing either.
    // Nor does a task of pictures alone (TaskImages.HasStandInTitle): "Picture" is Deskbar's stand-in, not his words.
    public Result<TaskBoard> Rename(Guid id, string title, DateTimeOffset now) =>
        CleanTitle(title).Bind(clean => Change(id, t => t with
        {
            Title = clean,
            UpdatedAt = now,
            Adopted = false,
            FirstWords = t.IsClaudes && !t.Adopted && t.FirstWords.Length == 0 && !TaskImages.HasStandInTitle(t.Title, t.Description)
                && !string.Equals(t.Title, clean, StringComparison.Ordinal) ? t.Title : t.FirstWords,
        }));

    // A move to another workspace settles every open move line on the task (Deskbar task 19b09bce, MisfiledTasks): the
    // user has put it where he wants it, so neither an older build's "Move to …" nor Deskbar's own "Move back to …" may
    // act on it afterwards, and their buttons go. A "move" to where it already is settles nothing.
    //
    // ITS SUBTASKS GO WITH IT (Deskbar task 1afff19c): the ones still filed where it was, open and closed, so a misfiled
    // task moved by hand leaves no subtask behind whose session folder the old workspace would go on guessing for its new
    // tasks (MisfiledTasks.ForeignFolders has the story). A subtask the user filed elsewhere himself stays there. Only the
    // workspace changes on a subtask: it was not worked on, so its last change and its chat stay as they were.
    public Result<TaskBoard> MoveTo(Guid id, Maybe<Guid> workspace, DateTimeOffset now) =>
        Lookup(id).Bind(before => Change(id, t => t with
            {
                WorkspaceId = workspace, UpdatedAt = now, Adopted = false,
                Comments = t.WorkspaceId.Equals(workspace)
                    ? t.Comments
                    : t.Comments.Select(c => c is { OffersMove.HasValue: true, Settled.HasValue: false } ? c with { Settled = now } : c).ToArray(),
            })
            .Bind(board => board.MoveSubtasks(id, before.WorkspaceId, workspace)));

    // The subtasks of <paramref name="parent"/> filed on <paramref name="from"/> move to <paramref name="to"/>, their
    // workspace alone (see MoveTo); the rest of each is untouched.
    Result<TaskBoard> MoveSubtasks(Guid parent, Maybe<Guid> from, Maybe<Guid> to) =>
        from.Equals(to)
            ? this
            : Tasks.Where(t => t.ParentId.HasValue && t.ParentId.Value == parent && t.WorkspaceId.Equals(from))
                .Select(t => t.Id).ToArray()
                .Aggregate(Result.Success(this), (moved, sub) => moved.Bind(b => b.Change(sub, t => t with { WorkspaceId = to })));

    /// <summary>
    /// Deskbar moves a task filed in the wrong workspace (Deskbar task 19b09bce, MisfiledTasks): the task and its open
    /// subtasks go to <c>move.To</c>, and a Deskbar line in its chat says from where and why, carrying the workspace it came
    /// from (TaskComment.OffersMove, with TaskComment.MovedHere) so the page offers "Move back to …". The task is marked
    /// (TaskItem.MoveOffered), so it is never moved again, and an older build's unanswered offer it carries out
    /// (<c>move.Offer</c>) is settled. Nothing else changes: no status, no assignee, no question, no session woken, and the
    /// task's last change stays what it was (the went-quiet check and the start queue read UpdatedAt, and a move is not work
    /// on the task). Refused when the task has left <c>move.From</c> since the sweep looked (the user moved it), or was
    /// already moved or offered with no offer left to carry out, so two sweeps that race cannot move it twice.
    /// </summary>
    public Result<TaskBoard> MoveMisfiled(MisfiledMove move, DateTimeOffset now, Guid newId) =>
        Lookup(move.TaskId)
            .Ensure(t => t.WorkspaceId.HasValue && t.WorkspaceId.Value == move.From, "The task is no longer where the move found it")
            .Ensure(t => move.Offer.HasValue || !t.MoveOffered, "This task was already moved or offered a move")
            .Bind(before => (move.Offer.HasValue
                    ? SettleComment(move.Offer.Value, true, TaskComment.DeskbarAuthor, now)
                    : Result.Success(this))
                .Bind(board => board.Comment(move.TaskId, TaskComment.DeskbarAuthor, move.Markdown, now, newId))
                .Bind(board => board.Change(move.TaskId, t => t with
                {
                    WorkspaceId = move.To,
                    MoveOffered = true,
                    Comments = t.Comments.Select(c => c.Id == newId ? c with { OffersMove = move.From, MovedHere = true } : c).ToArray(),
                    UpdatedAt = before.UpdatedAt,
                }))
                // Its subtasks go with it: they took its workspace only because they were made under it, and they are
                // never moved on their own (MisfiledTasks leaves subtasks alone). Closed ones too since Deskbar task
                // 1afff19c: one left behind kept its session folder in the old workspace's guesses (MoveTo). Their own
                // last change stays as it was.
                .Bind(board => board.MoveSubtasks(move.TaskId, move.From, move.To)));

    /// <summary>
    /// The offer in comment <paramref name="commentId"/>, while it is unsettled: the task it is on and the workspace it
    /// names. A settled offer has had its answer, so a second click (two pages open, a stale redraw) finds nothing.
    /// </summary>
    public Result<(TaskItem Task, Guid To)> OpenMoveOffer(Guid commentId) =>
        Tasks.SelectMany(t => t.Comments.Where(c => c.Id == commentId).Select(c => (Task: t, Comment: c))).TryFirst() is { HasValue: true } found
            ? found.Value.Comment is { OffersMove.HasValue: true, Settled.HasValue: false } offer
                ? (found.Value.Task, offer.OffersMove.Value)
                : Result.Failure<(TaskItem, Guid)>(found.Value.Comment.OffersMove.HasValue ? "This offer was already answered" : "That comment offers no move")
            : Result.Failure<(TaskItem, Guid)>($"No comment with id {commentId}");

    /// <summary>
    /// Petre hands a task to someone (Ruling 57), in the tasks window or by `task assign`. Any task, closed ones too (it
    /// stays readable history, as moving and commenting do). Only the assignee and UpdatedAt change, so the line keeps
    /// its place; the assignee it already has returns this same board.
    /// </summary>
    /// <summary>
    /// Marks a task to be left for a start by hand (TaskItem.StartsByHand, `task subtask --no-start`); already marked
    /// returns this same board.
    /// </summary>
    public Result<TaskBoard> LeaveForStartByHand(Guid id) =>
        Lookup(id).Map(task => task.StartsByHand ? this : Replaced(task with { StartsByHand = true }));

    public Result<TaskBoard> Assign(Guid id, Assignee assignee, DateTimeOffset now) =>
        // Handing it over is an edit only Petre makes, so it clears the adopted mark (Ruling 11b).
        // A handed-back task (StalledTasks) he assigns, even to himself, is his decision from now on, so the mark goes and a
        // busy session no longer takes it back.
        Lookup(id).Map(task => task.Assignee == assignee && task.HandedBack.HasNoValue
            ? this
            // A question Deskbar set aside (task 8bd18246) is the session's to settle only while the task is Claude's; once
            // Petre hands the task to anyone, it goes, so the Stop hook stops asking about it. The thread still quotes it.
            : Replaced(task with
            {
                Assignee = assignee, UpdatedAt = now, Adopted = false, HandedBack = Maybe<DateTimeOffset>.None, HandBackAsked = false,
                QuestionSetAside = assignee.IsClaude ? task.QuestionSetAside : Maybe<string>.None,
            }));

    /// <summary>
    /// A Claude task no session has worked on for a while comes back to Petre (StalledTasks; spec
    /// docs/superpowers/specs/2026-11-23-stalled-claude-tasks-design.md). It stays In progress, so the bar shows Claude's
    /// status line, and carries the mark that lets <see cref="TakeBack"/> return it. Only an open, In progress task with
    /// sessions that is Claude's is handed back; anything else returns this same board.
    /// </summary>
    // unreached (Deskbar task a72cc5e5): the ask could not reach ANY session of the task (TaskService.NudgeUndelivered), so
    // nothing will carry it on until someone starts Claude on it. The status line says so (StalledTasks.UnreachedLine),
    // keeping the old line after it, because the old one alone read on the bar as work under way.
    public TaskBoard HandBack(Guid id, DateTimeOffset now, bool unreached = false) =>
        Tasks.FirstOrDefault(t => t.Id == id) is { IsOpen: true, Status: TaskStatus.InProgress, IsClaudes: true } task && task.Assignee.IsClaude
            ? Replaced(task.QuestionSetAside.HasValue
                // A question Deskbar set aside while the session worked (task 8bd18246) that the session never settled nor
                // asked again: the session went quiet, so the question is Petre's again, as it stood (Restored). No
                // handed-back mark: the task waits, and a session's ask or answer moves it from there as from any question.
                // RepliedTasks.Restore normally does this on the first quiet poll; this is the fallback.
                ? Restored(task, now)
                // HandBackAsked (Deskbar task bb52a87a): every road here comes after an ask, unanswered or undeliverable.
                : task with
                {
                    Assignee = Assignee.Me, HandedBack = now, HandBackAsked = true, UpdatedAt = now,
                    StatusLine = unreached ? StalledTasks.UnreachedLine(task.StatusLine) : task.StatusLine,
                })
            : this;

    /// <summary>
    /// A handed-back task's session works on it again: it is Claude's again and the mark goes. Only a task that carries
    /// the mark and is still Petre's moves, so one he assigned to himself stays his; anything else returns this same board.
    /// </summary>
    // touch: false (task 5c939199) leaves UpdatedAt as it was, for a task taken back to wait its turn in the keeper's queue,
    // which is ordered by UpdatedAt (StalledTasks.Step).
    public TaskBoard TakeBack(Guid id, DateTimeOffset now, bool touch = true) =>
        Tasks.FirstOrDefault(t => t.Id == id) is { HandedBack.HasValue: true } task && task.Assignee.IsMe
            // A line that said no session could be reached (HandBack's `unreached`, Deskbar task a72cc5e5) is no longer
            // true: the old line comes back until the session writes its own.
            ? Replaced(task with
            {
                Assignee = Assignee.Claude, HandedBack = Maybe<DateTimeOffset>.None, HandBackAsked = false, UpdatedAt = touch ? now : task.UpdatedAt,
                StatusLine = StalledTasks.WithoutUnreached(task.StatusLine),
            })
            : this;

    // --- snoozing (task 6da8d7eb; TaskItem.SnoozedUntil, TaskSnooze.cs) -----------------------------------------------

    /// <summary>
    /// Petre snoozes a task until <paramref name="until"/>: it leaves the bar and the tasks panel's usual views until then.
    /// Nothing else about it changes (status, flags, rank, sessions), so it comes back exactly where it was. Snoozing again
    /// moves the time; the same time returns this same board. Refused: a closed task (it is out of view already) and a
    /// time that is not after <paramref name="now"/>. An edit only Petre makes, so it clears the adopted mark (Ruling 11b).
    ///
    /// A TASK WAITING ON PETRE CAN BE SNOOZED (Petre, 2026-11-25: "snooze should also be available on waiting on me; i may
    /// snooze something that's waiting"; the first build refused it). He has seen the question and decided it can wait:
    /// it leaves the pinned Waiting on you block, its chip's count and the bar, and keeps its status and its question, so
    /// it comes back still waiting, in the block at the place its ask gives it (its Raised is untouched). The session asking again, or the
    /// question being answered, wakes it at once (Woken), so a NEW question is never hidden.
    /// </summary>
    public Result<TaskBoard> Snooze(Guid id, DateTimeOffset until, DateTimeOffset now) =>
        until <= now ? Result.Failure<TaskBoard>("A snooze has to end later than now")
        : Lookup(id).Bind(task =>
            !task.IsOpen ? Result.Failure<TaskBoard>(TaskIsClosed)
            : Result.Success(WithSubtasksSnoozed(
                // Snoozed by hand, the task sleeps on its own terms from now on: out of its project's sleep (Deskbar task
                // c6dc34b6), so a new question wakes it again.
                task.SnoozedUntil.HasValue && task.SnoozedUntil.Value == until && !task.SleepsWithProject.HasValue ? this
                    : Replaced(task with { SnoozedUntil = until, SleepsWithProject = Maybe<Guid>.None, UpdatedAt = now, Adopted = false }),
                task, until, now)));

    // A SNOOZED PARENT TAKES ITS SUBTASKS INTO SLEEP (task 66c04c3c, Petre with a screenshot: three waiting subtasks of a
    // parent he had snoozed until Monday stayed in the Inbox). Snoozing a parent puts its family off, so each open subtask
    // sleeps until the same time: out of the Inbox, the bar, the chimes and the manager's relays, exactly as if he had
    // snoozed it himself. Before this only the "Subtasks" box unticked folded them (TaskViews.UnderSnoozedParent).
    //
    // Which subtasks follow: an awake one, one already asleep with the parent (its snooze ends when the parent's did, so a
    // parent snoozed longer or shorter takes it along), and one snoozed on its own to an EARLIER time. One snoozed on its
    // own past the parent's new time keeps its later time. Three kinds never follow:
    //   - a recurring subtask: its SnoozedUntil is its sleep between runs (NextRun), which a parent's snooze must not move;
    //   - a subtask in progress: a session is at work on it, and a snoozed task drops out of the stall watch and the run
    //     chip (StalledTasks, ClaudeRuns), so hiding it could let stopped work go unseen. It comes to him on its own
    //     terms anyway: when it asks or finishes, its status changes;
    //   - a Backlog subtask assigned to Claude: it is queued for pickup, and pickup never starts a snoozed task
    //     (TaskPickup.Eligible), so a sweep would quietly stall the family's queued work until the snooze ends.
    // Snoozing the parent again to the same time still sweeps its family, so a parent snoozed before this build takes
    // its subtasks along by being snoozed once more. Every subtask that is a NEW thing still wakes alone (Woken).
    // Waking the parent wakes the subtasks that slept with it: see WithSubtasksWoken.
    TaskBoard WithSubtasksSnoozed(TaskBoard snoozed, TaskItem parent, DateTimeOffset until, DateTimeOffset now)
    {
        var followers = snoozed.Tasks
            .Where(t => t.ParentId is { HasValue: true } p && p.Value == parent.Id && t.Id != parent.Id && t.IsOpen
                && !t.Repeat.HasValue && t.Status != TaskStatus.InProgress
                && !(t.Status == TaskStatus.Backlog && t.Assignee.IsClaude)
                && (!t.SnoozedUntil.HasValue
                    || (t.SnoozedUntil.Value < until)
                    || (parent.SnoozedUntil.HasValue && t.SnoozedUntil.Value == parent.SnoozedUntil.Value && t.SnoozedUntil.Value != until)))
            .Select(t => t.Id).ToHashSet();
        return followers.Count == 0 ? snoozed
            // A follower sleeps with its parent now, on the parent's terms, no longer with a project (Deskbar task c6dc34b6).
            : new TaskBoard(snoozed.Tasks.Select(t => followers.Contains(t.Id) ? t with { SnoozedUntil = until, SleepsWithProject = Maybe<Guid>.None, UpdatedAt = now } : t).ToArray());
    }

    // THE SUBTASKS THAT SLEPT WITH A PARENT WAKE WITH IT (task 66c04c3c). Whatever ends the parent's snooze, "Wake now",
    // a fresh question on it or a status change (Woken), its open subtasks still snoozed until the parent's old time wake
    // too: they went to sleep with it, so they come back with it. One snoozed on its own to another time keeps sleeping.
    // The timer needs none of this: WakeDue ends every snooze due at that time, the family's together. Applied by Change
    // and Replaced, the two ways a task is rewritten, as Woken is.
    TaskBoard WithSubtasksWoken(TaskItem was)
    {
        // The cheap test first: nearly every rewrite is of a task that was not snoozed, and those skip the scan.
        if (!was.SnoozedUntil.HasValue) return this;
        var after = Tasks.FirstOrDefault(t => t.Id == was.Id);
        if (after is null || after.IsSnoozed) return this;
        var slept = was.SnoozedUntil.Value;
        var risers = Tasks
            .Where(t => t.ParentId is { HasValue: true } p && p.Value == was.Id && t.Id != was.Id && t.IsOpen
                && !t.Repeat.HasValue && t.SnoozedUntil.HasValue && t.SnoozedUntil.Value == slept)
            .Select(t => t.Id).ToHashSet();
        return risers.Count == 0 ? this
            : new TaskBoard(Tasks.Select(t => risers.Contains(t.Id) ? t with { SnoozedUntil = Maybe<DateTimeOffset>.None, SleepsWithProject = Maybe<Guid>.None, UpdatedAt = after.UpdatedAt } : t).ToArray());
    }

    /// <summary>Petre wakes a snoozed task early ("Wake now"). A task that is not snoozed returns this same board.</summary>
    // A task between runs also gets NextRun = now (recurring tasks spec, Task 3): "Wake now" on a sleeping recurring task
    // means "run it now", and the next sweep starts a run for the occurrence that is due.
    public Result<TaskBoard> Wake(Guid id, DateTimeOffset now) =>
        Lookup(id).Map(task => task.IsBetweenRuns && task.NextRun != now
            ? Replaced(task with { SnoozedUntil = Maybe<DateTimeOffset>.None, SleepsWithProject = Maybe<Guid>.None, NextRun = now, UpdatedAt = now })
            : task.IsSnoozed ? Replaced(task with { SnoozedUntil = Maybe<DateTimeOffset>.None, SleepsWithProject = Maybe<Guid>.None, UpdatedAt = now }) : this);

    /// <summary>
    /// Every snooze whose time has come ends: the app's timer calls this, so a task comes back on its own. Nothing due
    /// returns this same board, so the caller saves nothing.
    /// </summary>
    public TaskBoard WakeDue(DateTimeOffset now) =>
        Tasks.Any(t => Due(t, now))
            ? new TaskBoard(Tasks.Select(t => Due(t, now) ? t with { SnoozedUntil = Maybe<DateTimeOffset>.None, SleepsWithProject = Maybe<Guid>.None, UpdatedAt = now } : t).ToArray())
            : this;

    static bool Due(TaskItem task, DateTimeOffset now) => task.SnoozedUntil.HasValue && task.SnoozedUntil.Value <= now;

    // --- a project's sleep (Deskbar task c6dc34b6; ProjectSnoozes.cs has the rules) -----------------------------------

    /// <summary>
    /// The sweep's sleeps and wakes applied (ProjectSnoozes.Sweep): each sleeping project's open tasks put to sleep with
    /// it (SnoozeProject), then each project that woke has the tasks that slept with it woken. Nothing to change returns
    /// this same board, so the caller saves nothing.
    /// </summary>
    public TaskBoard SleepProjects(IReadOnlyList<ProjectSleep> sleeps, IReadOnlyList<Guid> wakes, DateTimeOffset now) =>
        wakes.Aggregate(sleeps.Aggregate(this, (board, sleep) => board.SnoozeProject(sleep, now)), (board, project) => board.WakeProject(project, now));

    /// <summary>
    /// Every open task filed under the project's workspaces, created after <see cref="ProjectSleep.CreatedAfter"/>, goes to
    /// sleep until the project wakes, marked as sleeping with it (TaskItem.SleepsWithProject). Left alone: a recurring task
    /// (its snooze is its sleep between runs), one already asleep with the project until that time, and one Petre snoozed
    /// on his own to a LATER time (it keeps its own, as a subtask does under a parent, WithSubtasksSnoozed). Unlike a
    /// parent's snooze, a task in progress and a queued Claude task go to sleep too: the point is that the org is put away
    /// (the weekend), so its stall nudges and pickups wait for Monday as well.
    /// </summary>
    public TaskBoard SnoozeProject(ProjectSleep sleep, DateTimeOffset now)
    {
        var takes = Takes(sleep);
        return takes.Count == 0 ? this
            : new TaskBoard(Tasks.Select(t => takes.Contains(t.Id) ? t with { SnoozedUntil = sleep.Until, SleepsWithProject = sleep.Project, UpdatedAt = now } : t).ToArray());
    }

    /// <summary>The tasks SnoozeProject would put to sleep for <paramref name="sleep"/>, by id (the sweep moves its mark only when there are some).</summary>
    public IReadOnlySet<Guid> Takes(ProjectSleep sleep) =>
        Tasks
            .Where(t => t.IsOpen && !t.Repeat.HasValue && t.Created > sleep.CreatedAfter
                && t.WorkspaceId.Map(sleep.Workspaces.Contains).GetValueOrDefault(false)
                && !(t.SleepsWithProject.HasValue && t.SleepsWithProject.Value == sleep.Project && t.SnoozedUntil.HasValue && t.SnoozedUntil.Value == sleep.Until)
                && !(!t.SleepsWithProject.HasValue && t.SnoozedUntil.HasValue && t.SnoozedUntil.Value > sleep.Until))
            .Select(t => t.Id).ToHashSet();

    /// <summary>The project woke: every task still asleep with it wakes. None left returns this same board.</summary>
    public TaskBoard WakeProject(Guid project, DateTimeOffset now) =>
        Tasks.Any(t => SleepsWith(t, project))
            ? new TaskBoard(Tasks.Select(t => SleepsWith(t, project) ? t with { SnoozedUntil = Maybe<DateTimeOffset>.None, SleepsWithProject = Maybe<Guid>.None, UpdatedAt = now } : t).ToArray())
            : this;

    /// <summary>
    /// Tasks asleep with a project that no longer exists, moved to the project their workspace is in now (Deskbar task
    /// 715d31b6): projects are the bar's groups, so the upgrade from Settings' list, or a group ungrouped and made again,
    /// changes the id a task's TaskItem.SleepsWithProject names. Without this such a task would never be woken by its
    /// project's Wake (WakeProject looks for the new id), and the sweep's first pass would have to take every open task
    /// again, putting back to sleep the ones Petre woke by hand. A task whose workspace is in no project keeps its old
    /// mark and wakes when its own time runs out. None to move returns this same board.
    /// </summary>
    public TaskBoard RemarkProjectSleepers(Func<Guid, Maybe<Guid>> projectOf, IReadOnlySet<Guid> projects)
    {
        Maybe<Guid> NewMark(TaskItem t) =>
            t.SnoozedUntil.HasValue && t.SleepsWithProject.HasValue && !projects.Contains(t.SleepsWithProject.Value)
                ? t.WorkspaceId.Bind(projectOf)
                : Maybe<Guid>.None;
        return Tasks.Any(t => NewMark(t).HasValue)
            ? new TaskBoard(Tasks.Select(t => NewMark(t) is { HasValue: true } mark ? t with { SleepsWithProject = mark.Value } : t).ToArray())
            : this;
    }

    static bool SleepsWith(TaskItem task, Guid project) =>
        task.SnoozedUntil.HasValue && task.SleepsWithProject.HasValue && task.SleepsWithProject.Value == project;

    // --- pinned to the top of the Inbox (task be98c892; TaskItem.PinnedOnTop) ------------------------------------------
    //
    // A PINNED TASK NEVER CLOSES BY ITSELF (Deskbar task 5fb35a17, Petre: "pinned tasks should never hide out of the top,
    // or close by themselves"). A pin is his way of saying "keep this in front of me", so nothing but his own hand closes
    // one: the manager's close (ManagerSession.MayClose), a session's `task duplicate-of` on its own task
    // (RemoteControl.ClaudeHook), the close a deployed fix makes (TaskService.StaysOpenBecause) and the helper sweep
    // (TaskService.HelpersEnded), the triage's duplicate and subtask (TaskService's triage) and a parent's close carrying
    // its Done subtasks (CarriedByClose) all leave it open. Close itself is not refused, since it cannot tell his click from those
    // callers; each of them checks the pin. "Close when finished" still closes a pinned task: he pressed it on that task.

    /// <summary>What an automatic close of a pinned task answers (see the section's note).</summary>
    public const string PinnedCloseRefusal = "The task is pinned to the top of the Inbox, so only the user closes it. Ask the user.";

    /// <summary>
    /// Petre pins a task to the top of the Inbox, or unpins it. Only the mark changes, so an unpinned task is back exactly
    /// where it was. Pinning a pinned task (or unpinning one that is not) returns this same board, so nothing is saved.
    /// Refused: pinning a closed task, which no tab shows. Unpinning one is allowed, so a pin left on a task that was
    /// closed since can still be taken off (`task unpin`). An edit only Petre makes, so it clears the adopted mark
    /// (Ruling 11b), as a snooze does.
    /// UpdatedAt is left alone on purpose (review finding): a pin only changes where the line is drawn, not the work.
    /// Moving it would count as progress, so a stall ask already standing on the task would be cancelled
    /// (StalledTasks reads the last word against UpdatedAt) and a working or idle line's time would read "just now".
    /// <paramref name="now"/> stays in the signature with every other edit's, for when a pin gets a time of its own.
    /// </summary>
    public Result<TaskBoard> PinOnTop(Guid id, bool on, DateTimeOffset now) =>
        Lookup(id).Bind(task =>
            task.PinnedOnTop == on ? Result.Success(this)
            : on && !task.IsOpen ? Result.Failure<TaskBoard>(TaskIsClosed)
            : Result.Success(Replaced(task with { PinnedOnTop = on, Adopted = false })));

    // --- priority (Deskbar task 861bbb5a; TaskItem.Priority) -----------------------------------------------------------

    /// <summary>
    /// Petre makes a task a priority task, or an ordinary one again: its session then starts, resumes and wakes past
    /// the queue's holds (TaskItem.Priority says which). Setting what is already set returns this same board, so nothing
    /// is saved. Refused: marking a closed task, which has nothing left to start; clearing one is allowed, so a mark
    /// left on a task closed since can still be taken off. An edit only Petre makes (a session runs it on his word), so
    /// it clears the adopted mark (Ruling 11b), as a pin does. UpdatedAt is left alone for the pin's reason: the mark
    /// changes when the work may run, not the work, and moving it would cancel a standing stall ask.
    /// </summary>
    public Result<TaskBoard> SetPriority(Guid id, bool on, DateTimeOffset now) =>
        Lookup(id).Bind(task =>
            task.Priority == on ? Result.Success(this)
            : on && !task.IsOpen ? Result.Failure<TaskBoard>(TaskIsClosed)
            : Result.Success(Replaced(task with { Priority = on, Adopted = false })));

    // --- own workspace (Deskbar task 683b662c; TaskItem.OwnWorkspace) --------------------------------------------------------

    /// <summary>
    /// Records the task's own workspace, or clears it with None (TaskItem.OwnWorkspace). Setting what is already set
    /// returns this same board. Refused: giving a closed task one, which would have nothing to hold; clearing is always
    /// allowed, so the close's clean-up (App.OwnWorkspaces) can take it off a task closed since. UpdatedAt is left alone,
    /// as the priority mark leaves it: where the windows sit is not the work, and moving it would cancel a standing
    /// stall ask. Not an edit only Petre makes (the chip and `task own-workspace` both set it), so Adopted is kept.
    /// </summary>
    public Result<TaskBoard> SetOwnWorkspace(Guid id, Maybe<Guid> workspace) =>
        Lookup(id).Bind(task =>
            task.OwnWorkspace == workspace ? Result.Success(this)
            : workspace.HasValue && !task.IsOpen ? Result.Failure<TaskBoard>(TaskIsClosed)
            : Result.Success(Replaced(task with { OwnWorkspace = workspace })));

    /// <summary>
    /// Hides the bar line's "own workspace" offer for the task for good (TaskItem.OwnWorkspaceOfferHidden): the chip's x,
    /// and the close's clean-up when the task's own workspace went away by hand. Hiding a hidden one returns this board.
    /// </summary>
    public Result<TaskBoard> HideOwnWorkspaceOffer(Guid id) =>
        Lookup(id).Bind(task =>
            task.OwnWorkspaceOfferHidden ? Result.Success(this)
            : Result.Success(Replaced(task with { OwnWorkspaceOfferHidden = true })));

    // --- evergreen (Deskbar task 8e5b3ab2; TaskItem.Evergreen) ---------------------------------------------------------------

    /// <summary>
    /// The refusal of Done (and of "Close when finished") for an evergreen task, which its session reads from `task done`:
    /// what to do instead, so it does not try again.
    /// </summary>
    public const string EvergreenNotDone =
        "This task is evergreen: it is never done. Set its status line to where it stands and end your turn; it stays in "
        + "progress and the user's next message wakes you. The user closes it from its menu once it is over.";

    /// <summary>
    /// Makes a task evergreen, or an ordinary one again (TaskItem.Evergreen says what that means). Setting what is already
    /// set returns this same board, so nothing is saved. Refused: marking a closed task; clearing one is allowed, so a mark
    /// on a closed task can still be taken off. Turning it on also drops "Close when finished", which an evergreen task
    /// never reaches, and its wait for subtasks; a Done task goes back to In progress, Claude's again, at the top of the
    /// quadrant as a reopen puts it (SetStatus), since Done is what evergreen rules out. UpdatedAt is left alone otherwise,
    /// as for the priority mark: the mark changes how the task ends, not the work.
    /// </summary>
    public Result<TaskBoard> SetEvergreen(Guid id, bool on, DateTimeOffset now, TimeZoneInfo? zone = null) =>
        Lookup(id).Bind(task =>
            task.Evergreen == on ? Result.Success(this)
            : on && !task.IsOpen ? Result.Failure<TaskBoard>(TaskIsClosed)
            : on && task.Status == TaskStatus.Done
                // The status first, while the task is not evergreen yet (SetStatus refuses no In progress, but keeps the
                // order plain), then the mark.
                ? SetStatus(id, TaskStatus.InProgress, now, zone).Map(board => board.WithEvergreen(id, on))
            : Result.Success(WithEvergreen(id, on)));

    // The mark itself, with what it rules out dropped when it goes on.
    TaskBoard WithEvergreen(Guid id, bool on) =>
        Tasks.First(t => t.Id == id) is var task
            ? Replaced(on
                ? task with
                {
                    Evergreen = true,
                    CloseWhenFinished = false,
                    WaitsForSubtasks = false,
                    // The wait's own line goes with the wait: an evergreen task waits for no subtask.
                    StatusLine = task.StatusLine == SubtaskWait.Line ? "" : task.StatusLine,
                }
                : task with { Evergreen = false })
            : this;

    // --- his opens (Deskbar task acca670c; TaskItem.Opened) ---------------------------------------------------------------

    /// <summary>
    /// Petre opened the task's page (Deskbar task acca670c; TaskItem.Opened): the time is kept, which puts the task on top
    /// of the Inbox's Recent tab (InboxRecent.TouchedAt). A closed task is stamped too, since he did open it. Nothing else
    /// changes: not UpdatedAt, not the adopted mark, since opening a task reads it and edits nothing.
    /// </summary>
    public Result<TaskBoard> Opened(Guid id, DateTimeOffset now) =>
        Lookup(id).Map(task => task.Opened == Maybe.From(now) ? this : Replaced(task with { Opened = now }));

    // --- where its sessions start (server-first placement PR 3; TaskItem.StartOn) -------------------------------------------

    /// <summary>
    /// Pins where the task's sessions start, or clears the pin (none): `task start <id> --on <where>`. Setting what is already
    /// set returns this same board, so nothing is saved. Refused on a closed task, which starts nothing; clearing is allowed.
    /// UpdatedAt is left alone, as for the priority mark: the pin changes where the work runs, not the work.
    /// </summary>
    public Result<TaskBoard> SetStartOn(Guid id, Maybe<string> on) =>
        Lookup(id).Bind(task =>
            task.StartOn == on ? Result.Success(this)
            : on.HasValue && !task.IsOpen ? Result.Failure<TaskBoard>(TaskIsClosed)
            : Result.Success(Replaced(task with { StartOn = on })));

    // --- close when finished (Deskbar task 4283d685; TaskItem.CloseWhenFinished) -------------------------------------------
    //
    // Petre: "add a button which will close the task after completing the last action, close, not done and remove the task
    // from my view, unless it doesn't close for some reason, let's say it has a question, then show it again". The button
    // sets the mark (SetCloseWhenFinished), the mark takes the task out of view (TaskItem.AwaitsFinishedClose), and the end
    // of its session's turn settles it (FinishedTurn): a close, or the mark dropped with the task back in view. The mark
    // never outlives the task being open (FinishedCloseKept, run by every Change), so a task reopened later is not hidden.

    /// <summary>The thread line Deskbar writes when a finished turn could not close the task (FinishedTurn): the refusal follows.</summary>
    public const string FinishedCloseRefused = "Not closed when Claude finished: ";

    /// <summary>
    /// Petre presses "Close when finished" on the task, or "Keep open" to take it back. Setting what is already set
    /// returns this same board. Refused on a closed task, which has nothing left to finish; clearing is always allowed.
    /// UpdatedAt is left alone, as the priority mark leaves it: the mark changes when the task goes, not the work, and
    /// moving it would cancel a standing stall ask.
    /// </summary>
    public Result<TaskBoard> SetCloseWhenFinished(Guid id, bool on) =>
        Lookup(id).Bind(task =>
            task.CloseWhenFinished == on ? Result.Success(this)
            : on && !task.IsOpen ? Result.Failure<TaskBoard>(TaskIsClosed)
            // An evergreen task never finishes, so it never closes when finished (TaskItem.Evergreen, Deskbar task 8e5b3ab2).
            : on && task.Evergreen ? Result.Failure<TaskBoard>(EvergreenNotDone)
            : Result.Success(Replaced(task with { CloseWhenFinished = on })));

    /// <summary>
    /// A turn of <paramref name="sessionId"/> ended with a reply (its Stop hook went through, TaskService.TurnEnded): if the
    /// session's task carries "Close when finished", it is settled now. Returns this same board when there is nothing to do.
    /// <list type="bullet">
    /// <item><paramref name="paused"/>: Deskbar itself asked the session to stop for now (the machine-busy pause, the usage
    /// reserve), so the work is not finished and will go on after "carry on". The mark stays for the turn after.</item>
    /// <item>The task asks Petre something (TaskItem.AsksYou): the task is in view with its question, and nothing is
    /// closed. That is the "it has a question, then show it again" case. The mark stays (Deskbar task 9995a18c: "it
    /// shouldn't close if there's still a question"), so the first turn end after the question is gone closes it.</item>
    /// <item>Otherwise it closes, as "Stop Claude and close" does (the session is idle now, and the keeper stops a Closed
    /// task's session once its turn is over), past the "not finished" refusal because he asked for this close in so many
    /// words. Done counts as finished too: he asked for closed, not Done. A close the board still refuses (an open
    /// subtask) drops the mark and writes the refusal on the thread as Deskbar's line, so he sees why it came back.</item>
    /// </list>
    /// </summary>
    // A turn that ends with one of his comments still unread (Deskbar task 8a32d629, TaskItem.CommentWaitsForClaude) is not
    // the last: the comment starts the next one, and that turn's end settles the task. Kept marked, as a paused turn is.
    public TaskBoard FinishedTurn(string sessionId, DateTimeOffset now, bool paused, Guid lineId, Func<TaskItem, bool>? merged = null) =>
        TaskOf(sessionId) is { HasValue: true } found && found.Value is { CloseWhenFinished: true } task
            ? paused || task.CommentWaitsForClaude(now) ? this : SettledClose(task, now, lineId, merged)
            : this;

    /// <summary>
    /// The last live session of a marked task ended without a turn end Deskbar heard (a killed process, a closed window):
    /// there is no turn left to wait for, so it is settled as a finished turn would settle it. Called with the task's id
    /// after the board recorded the end (TaskService.SessionEnded). A task with a session still live waits for that one.
    /// </summary>
    public TaskBoard FinishedSessions(Guid taskId, DateTimeOffset now, Guid lineId, Func<TaskItem, bool>? merged = null) =>
        Tasks.FirstOrDefault(t => t.Id == taskId) is { HasLiveSession: false } ? FinishedNow(taskId, now, lineId, merged) : this;

    /// <summary>
    /// Settles a marked open task at once, with no turn to wait for: the button pressed while no turn of the task runs
    /// (TaskService.SetCloseWhenFinished), or its last session gone (<see cref="FinishedSessions"/>). This same board for a
    /// task without the mark.
    /// </summary>
    public TaskBoard FinishedNow(Guid taskId, DateTimeOffset now, Guid lineId, Func<TaskItem, bool>? merged = null) =>
        Tasks.FirstOrDefault(t => t.Id == taskId) is { CloseWhenFinished: true, IsOpen: true } task
            ? SettledClose(task, now, lineId, merged)
            : this;

    // The settling both of the above share: a task that asks stays as it is, in view with its question AND its mark
    // (Deskbar task 9995a18c, the user: "it shouldn't close if there's still a question"), so the first turn end after
    // the question is gone closes it and Keep open still takes the mark back. Dropping the mark here made the button seem
    // dead on a task that already asked: pressed with no turn running, it was set and dropped in the same step. Otherwise
    // it closes, and a refused close comes back with the refusal as Deskbar's thread line, the mark dropped.
    TaskBoard SettledClose(TaskItem task, DateTimeOffset now, Guid lineId, Func<TaskItem, bool>? merged)
    {
        var kept = Replaced(task with { CloseWhenFinished = false });
        return task.AsksYou ? this
            : Close(task.Id, now, stoppingClaude: true, anyway: true, merged).Match(
                closed => closed,
                refusal => kept.Comment(task.Id, Maybe.From(TaskComment.DeskbarAuthor), FinishedCloseRefused + refusal, now, lineId, reply: false)
                    .GetValueOrDefault(kept));
    }

    /// <summary>
    /// Sets or clears <see cref="TaskItem.Unclaimed"/> (task-issue button spec, "The button"). Setting what is already set
    /// returns this same board, so nothing is saved. UpdatedAt is left alone: the mark says something about GitHub, not
    /// about the work.
    /// </summary>
    public Result<TaskBoard> SetUnclaimed(Guid id, bool on) =>
        Lookup(id).Map(task => task.Unclaimed == on ? this : Replaced(task with { Unclaimed = on }));

    /// <summary>
    /// Other people go on the task (TaskItem.People, Deskbar task 6808d744): a new login is appended, a known one without a
    /// name takes the name it comes with (TaskPeople.With). The same board when nothing changed, so a look that only saw
    /// the same people again saves nothing.
    /// </summary>
    /// <paramref name="me"/>, when given, is this machine's own login: it is taken off the task's people too.
    public Result<TaskBoard> AddPeople(Guid id, IEnumerable<TaskPerson> people, string? me = null) =>
        Lookup(id).Map(task => TaskPeople.With(me is null ? task.People : TaskPeople.Without(task.People, me), people) is var merged
            && ReferenceEquals(merged, task.People)
            ? this
            : Replaced(task with { People = merged }));

    /// <summary>
    /// A login's profile name, learnt by the App's namer, goes on every task that has the login without a name
    /// (TaskPeople.Named). The same board when no task needed it.
    /// </summary>
    public TaskBoard NamePerson(string login, string name) =>
        Tasks.Where(t => !ReferenceEquals(TaskPeople.Named(t.People, login, name), t.People))
            .Aggregate(this, (board, task) => board.Replaced(task with { People = TaskPeople.Named(task.People, login, name) }));

    // --- recurring tasks (spec docs/superpowers/specs/2026-11-26-recurring-tasks-design.md, task 0b78269e, Task 3) ----------
    // A repeating task sleeps (snoozed) between runs and wakes by the same WakeDue timer as any snooze; NextRun is the
    // occurrence it sleeps until. Every NextRun is worked out from NOW, never caught up. Each rule that moves the status
    // and the snooze together applies the snooze in a SECOND step (SleepUntilNextRun) because Woken drops a snooze when
    // the status changes in the same step.

    /// <summary>
    /// A repeat is set (or replaced): the next run is worked out from now, the task becomes Claude's (a repeat means
    /// Claude runs it), and a task waiting on one of the two repeat questions (<see cref="RecurringRuns.IsRepeatQuestion"/>)
    /// goes back to Backlog without it, because setting the repeat again is the answer. A task between runs sleeps until
    /// the next run; one in progress or waiting keeps its status and is not snoozed. A closed task is refused.
    /// </summary>
    public Result<TaskBoard> SetRepeat(Guid id, TaskRepeat repeat, DateTimeOffset now, TimeZoneInfo zone) =>
        ChangeOpen(id, t => (t.Status == TaskStatus.WaitingOnYou && RecurringRuns.IsRepeatQuestion(t.Question)
                ? t with { Status = TaskStatus.Backlog, Question = Maybe<string>.None }
                // An alert about the old schedule says nothing about the new one (RecurringRuns.WithoutAlert).
                : RecurringRuns.WithoutAlert(t, now)) with
            {
                Repeat = repeat,
                NextRun = repeat.Schedule.Next(now, zone),
                Assignee = Assignee.Claude,
                UpdatedAt = now,
            })
            .Map(board => board.SleepUntilNextRun(id, now));

    /// <summary>
    /// The repeat ends. Between runs, or waiting on one of the repeat's own questions, the job is over and the task is
    /// Done. Otherwise a snooze equal to the old NextRun was the repeat's own and ends with it; a later snooze of
    /// Petre's is his and stays. A task without a repeat returns this same board.
    /// </summary>
    public Result<TaskBoard> ClearRepeat(Guid id, DateTimeOffset now) =>
        // An alert goes first (RecurringRuns.WithoutAlert): what is left says whether a run is going or the job is over.
        Lookup(id).Map(task => RecurringRuns.WithoutAlert(task, now)).Map(task => !task.Repeat.HasValue && !task.NextRun.HasValue ? this
            // REMOVING THE REPEAT FROM A TASK BETWEEN RUNS ENDS THE JOB (Task 3 review, round 2): the task is Done exactly as
            // a plain MarkDone makes it (Raised stamped, pinned, question cleared, Petre's), so SessionKeeper, which never
            // resumes a Done task, leaves the finished run's session down, and Petre closes it when he wants. Becoming Done
            // stamps Raised and Woken ends a snooze when Raised changes: that is fine here, because no snooze should
            // survive (the one the repeat made is going, and a sleeping Done task would hide its finish from him).
            // A TASK WAITING ON ONE OF ITS OWN REPEAT QUESTIONS ends the same way (task 0b78269e, final review, item 3).
            // The run that question is about never started, so no run is in flight, and the question asks Petre to set
            // the repeat again: with the repeat gone nothing can answer it any more, so it goes too and the job is Done.
            // AN EVERGREEN TASK IS NEVER DONE (Deskbar task 8e5b3ab2): its job does not end with the schedule, so it goes back
            // In progress and Claude's, with the repeat's snooze and question gone as below, and waits for the next message.
            : task.Evergreen && (task.IsBetweenRuns || (task.Status == TaskStatus.WaitingOnYou && RecurringRuns.IsRepeatQuestion(task.Question)))
                ? Replaced(task with
                {
                    Status = TaskStatus.InProgress,
                    Repeat = Maybe<TaskRepeat>.None,
                    NextRun = Maybe<DateTimeOffset>.None,
                    SnoozedUntil = Maybe<DateTimeOffset>.None,
                    Question = Maybe<string>.None,
                    Assignee = Assignee.Claude,
                    UpdatedAt = now,
                })
            : task.IsBetweenRuns || (task.Status == TaskStatus.WaitingOnYou && RecurringRuns.IsRepeatQuestion(task.Question))
                ? Replaced(BecameDone(task, now) with
                {
                    Repeat = Maybe<TaskRepeat>.None,
                    NextRun = Maybe<DateTimeOffset>.None,
                    SnoozedUntil = Maybe<DateTimeOffset>.None,
                    Question = Maybe<string>.None,
                    Assignee = Assignee.Me,
                    UpdatedAt = now,
                })
            // In progress, or waiting on any other question: only the schedule (and the snooze the repeat made) goes;
            // status, question and assignee stay.
            : Replaced(task with
            {
                Repeat = Maybe<TaskRepeat>.None,
                NextRun = Maybe<DateTimeOffset>.None,
                SnoozedUntil = task.SnoozedUntil.HasValue && task.NextRun.HasValue && task.SnoozedUntil.Value == task.NextRun.Value
                    ? Maybe<DateTimeOffset>.None
                    : task.SnoozedUntil,
                UpdatedAt = now,
            }));

    /// <summary>
    /// A run was started: the snooze ends and NextRun moves to the occurrence after it. The status is left to the new
    /// session's `task join`, which makes the task In progress.
    /// </summary>
    public Result<TaskBoard> RunStarted(Guid id, DateTimeOffset now, TimeZoneInfo zone) =>
        Lookup(id).Map(task => task.Repeat.HasValue
            ? Replaced(task with { SnoozedUntil = Maybe<DateTimeOffset>.None, NextRun = task.Repeat.Value.Schedule.Next(now, zone), UpdatedAt = now })
            : this);

    /// <summary>
    /// The next run is worked out again from now (an occurrence was skipped): the task sleeps until it only when it is
    /// between runs; one in progress or waiting gets the new NextRun and stays visible.
    /// </summary>
    public Result<TaskBoard> Rescheduled(Guid id, DateTimeOffset now, TimeZoneInfo zone) =>
        Lookup(id).Map(task => task.Repeat.HasValue
            ? Replaced(task with { NextRun = task.Repeat.Value.Schedule.Next(now, zone), UpdatedAt = now }).SleepUntilNextRun(id, now)
            : this);

    // The snooze that makes a task sleep between runs: until its NextRun, only while it IsBetweenRuns (open, Backlog or
    // Done, with a repeat). Anything else is returned unchanged.
    TaskBoard SleepUntilNextRun(Guid id, DateTimeOffset now) =>
        Tasks.FirstOrDefault(t => t.Id == id) is { IsBetweenRuns: true, NextRun.HasValue: true } task
            ? Replaced(task with { SnoozedUntil = task.NextRun, SleepsWithProject = Maybe<Guid>.None, UpdatedAt = now })
            : this;

    // A SNOOZE ENDS WHEN SOMETHING HAPPENS THAT PETRE SHOULD SEE: the task's status changed (a session joined his note, a
    // question was answered, he set it by hand, it was closed) or it was raised (a session asked, or it became Done).
    // A snooze hides what Petre has already seen and put off, never something new: a fresh question or a finish comes
    // back at once, even on a task he snoozed while it waited. A status line, a comment, a flag or a drag
    // leaves the snooze alone. Applied by Change and Replaced, the two ways a task is rewritten, so no rule can forget it.
    // ONE EXCEPTION: a task asleep with its project (Deskbar task c6dc34b6, TaskItem.SleepsWithProject). Petre put the whole
    // org away ("i'd hide eurocredit, gepha on the weekends") and chose that its tasks stay hidden until the org wakes; the
    // org's quiet line in the Inbox counts what waits on him meanwhile.
    // The project mark means something only while the task sleeps, so any rewrite that leaves it awake drops the mark here,
    // in the one place every rewrite passes (review of Deskbar task c6dc34b6): a stale mark would otherwise come back to
    // life when the task is later snoozed some other way.
    static TaskItem Woken(TaskItem was, TaskItem now)
    {
        var woken = now.IsSnoozed && !now.SleepsWithProject.HasValue && (now.Status != was.Status || now.Raised != was.Raised)
            ? now with { SnoozedUntil = Maybe<DateTimeOffset>.None }
            : now;
        return !woken.IsSnoozed && woken.SleepsWithProject.HasValue ? woken with { SleepsWithProject = Maybe<Guid>.None } : woken;
    }

    /// <summary>
    /// Deletes a task for good. Its subtasks stay and become plain tasks (their parent link goes, stamped), as
    /// DetachGoal frees a deleted goal's tasks, so no link is left naming nothing.
    /// </summary>
    // Task links (task links spec): every Related list naming it loses it, and a duplicate of it keeps its close but loses
    // the link, so no link is left naming nothing.
    public Result<TaskBoard> Delete(Guid id, DateTimeOffset now) =>
        Tasks.Any(t => t.Id == id)
            ? new TaskBoard(Tasks.Where(t => t.Id != id)
                .Select(t => t.ParentId == id ? t with { ParentId = Maybe<Guid>.None, UpdatedAt = now } : t)
                .Select(t => t.Related.Contains(id) ? t with { Related = t.Related.Where(r => r != id).ToArray(), UpdatedAt = now } : t)
                .Select(t => t.DuplicateOf == id ? t with { DuplicateOf = Maybe<Guid>.None, UpdatedAt = now } : t)
                // A task it fixed keeps whatever the fix did, but not a link naming nothing (Deskbar task 29187cc1).
                .Select(t => t.FixedBy == id ? t with { FixedBy = Maybe<Guid>.None, UpdatedAt = now } : t).ToArray())
            : Result.Failure<TaskBoard>(NoTask(id.ToString()));

    /// <summary>
    /// Adds a comment to the end of the thread, from a session or (<paramref name="sessionId"/> none) from Petre. A
    /// closed task takes comments too: it stays readable, and a note on why it closed belongs on it. Trailing
    /// whitespace and leading blank lines are dropped; leading spaces on the first line are kept, since markdown
    /// reads them (an indented code block).
    /// </summary>
    // `held` (Deskbar task 3fa342e8): his comment posted with No to the reserve question, which waits until the limits are
    // back; it is born with the Held mark (TaskComment.Delivery), so the page shows it held from the first draw, and a
    // restart before the limits are back queues it held again (CommentWaker.Replay). Only his own comment can be held.
    public Result<TaskBoard> Comment(Guid id, Maybe<string> sessionId, string markdown, DateTimeOffset now, Guid newId,
        bool reply = true, bool held = false) =>
        CleanText(markdown, "A comment needs text").Bind(_ => Change(id, t => t with
        {
            Comments = t.Comments.Append(new TaskComment(newId, sessionId, now, markdown.TrimEnd().TrimStart('\r', '\n'))
            {
                // `reply` false with no session is `task comment --from-claude`: stored as his, but a session wrote it,
                // and the mark says so (TaskComment.FromClaude).
                FromClaude = sessionId.HasNoValue && !reply,
                Delivery = held && sessionId.HasNoValue && reply ? new CommentDelivery(CommentMark.Held, now) : Maybe<CommentDelivery>.None,
            }).ToArray(),
            UpdatedAt = now,
            // Petre's comment is his edit (Ruling 11b, see WithoutSessionElsewhere); a session's leaves the mark.
            Adopted = t.Adopted && sessionId.HasValue,
            // Petre's comment on a task waiting on him is his reply: the question drops below the ones he has not
            // answered yet (RepliedDown). A session's comment, Deskbar's line or the manager's leaves the place alone,
            // and so does `task comment --from-claude` (reply false): stored as his, but a session wrote it.
            Pin = sessionId.HasNoValue && reply ? RepliedDown(t).Pin : t.Pin,
            // His own comment means he wants the work to go on (Deskbar task 4283d685): "Close when finished" is taken
            // back, and the task is in view again. A session's line, Deskbar's or the manager's leaves it.
            // EXCEPT HIS ANSWER TO A QUESTION (Deskbar task 9995a18c, "clicking close when done does nothing"): on a task
            // that asks him, the press waits for his answer (TaskService.SetCloseWhenFinished), so the answer is the very
            // comment the mark was set to outlive. It keeps the mark, and the turn the answer starts closes the task.
            CloseWhenFinished = t.CloseWhenFinished && !(sessionId.HasNoValue && reply && !t.AsksYou),
            // His message on a Done task of Claude's takes it back to work AT ONCE (ResumedByReply, Deskbar task f1168835).
            Status = ResumedByReply(t, sessionId, reply) ? TaskStatus.InProgress : t.Status,
            Assignee = ResumedByReply(t, sessionId, reply) ? Assignee.Claude : t.Assignee,
            StatusLine = ResumedByReply(t, sessionId, reply) ? ReopenedLine : t.StatusLine,
            // The finished work's last line is over, so no later start brings it back (TaskItem.SessionLine).
            SessionLine = ResumedByReply(t, sessionId, reply) ? Maybe<SessionLine>.None : t.SessionLine,
            ReopenedByReply = ResumedByReply(t, sessionId, reply) ? now : t.ReopenedByReply,
        }));

    // HIS MESSAGE ON A FINISHED TASK PUTS IT BACK TO WORK AT ONCE (Deskbar task f1168835, the user: "status should
    // immediately change to something other than closed when i message the task", with a screenshot of a Done task whose
    // two messages sat under "Finished. Check it and close" because its session ran on another PC that was offline, so the
    // comment was queued for it). Until now only the session moved a Done task back: its `task answered` (Answered) or a
    // join on resume. A hosted session on a sleeping server, a session held at the usage reserve, or one still starting
    // left the task looking finished for as long as that took, sometimes hours, though his message says it is not.
    // So his own waking comment (no session, `reply`: not the --from-claude form) on a Done task that a session has worked
    // on makes it In progress and Claude's, off the "Waiting on you" block, and marks it TaskItem.ReopenedByReply until the
    // session's next turn starts (TurnStartedOn). The mark is what keeps the rest honest (review of the branch):
    //   * the comment's briefing is composed from the saved task, so it would no longer see Done and the session would not
    //     hear that a "thanks" or an "is it out?" leaves the work finished; SessionBriefing.Commented says so by the mark;
    //   * the stall rule would watch an In progress task nobody has begun, ask a session that cannot be reached and hand it
    //     back; StalledTasks leaves a marked task alone, and once the session's turn starts the usual rules apply again;
    //   * the status line says what is true, that his message reopened it and Claude has not picked it up, not Deskbar's
    //     working line, which only a session's end would clear.
    // A note of his own he marked Done stays Done: no session ever worked on it (a session that only handed it on, Moved,
    // does not count), so no Claude takes the message. A recurring task between runs stays Done too: its comment starts a
    // fresh run (CommentWake.Plan, IsBetweenRuns), which In progress would turn into a resume of the last run's session. A
    // Closed task is left alone, as before: a comment there is a note on a closed thread, and a session that resumes for it
    // reopens the task itself when it joins (ReopenedForItsSession).
    static bool ResumedByReply(TaskItem task, Maybe<string> sessionId, bool reply) =>
        sessionId.HasNoValue && reply && task.Status.IsSettled() && task.Repeat.HasNoValue && task.Sessions.Any(s => !s.Moved);

    /// <summary>The status line of a Done task his message reopened (<see cref="ResumedByReply"/>), until its session writes its own.</summary>
    public const string ReopenedLine = "Your message reopened it; Claude picks it up next.";

    /// <summary>
    /// A turn started in session <paramref name="sessionId"/> (its hooks, TaskService.TurnStarted): every task it is on that
    /// his message reopened (<see cref="TaskItem.ReopenedByReply"/>) loses the mark, since the session has picked it up,
    /// and <see cref="ReopenedLine"/>, if it still stands, becomes Deskbar's working line, which the session's own line or
    /// its end replaces (WorkingLine, SessionEnded). Returns this same board when no task carries the mark for it, so the
    /// caller saves nothing on every other turn.
    /// </summary>
    public TaskBoard TurnStartedOn(string sessionId, DateTimeOffset now) =>
        Tasks.Any(t => PickedUp(t, sessionId))
            ? new TaskBoard(Tasks.Select(t => PickedUp(t, sessionId)
                ? t with
                {
                    ReopenedByReply = Maybe<DateTimeOffset>.None,
                    StatusLine = t.StatusLine == ReopenedLine ? WorkingLine.Line : t.StatusLine,
                    UpdatedAt = now,
                }
                : t).ToArray())
            : this;

    static bool PickedUp(TaskItem task, string sessionId) =>
        task.ReopenedByReply.HasValue && task.Sessions.Any(s => s.Id == sessionId);

    // HIS REPLY TAKES A QUESTION OFF THE TOP (task e7c8fe57, 2026-11-28, Petre: "when i answer a session and come back to
    // the list, that session should not be the top of the list anymore", with a screenshot of the Needs you list whose
    // top question he had just answered). A question leaves the waiting block only once its session works on the reply
    // for StalledTasks.BusyGrace (RepliedTasks, task 8bd18246), and until then it stayed first, so the list he came back
    // to still led with the one he had dealt with. Now his reply, a comment on the task (Comment) or a prompt in one of
    // its live sessions (RepliedInSession), moves it to the bottom of the questions straight away, below every question
    // still waiting for him. It stays a question there: nothing is settled (Ruling 49, the session decides), and the
    // set-aside follows as before once the session works on it. A later reply moves it down again, under the others he
    // answered since; a new ask puts it back on top (Ask's TopPin), since a new question is news to him.
    TaskItem RepliedDown(TaskItem task) =>
        task is { IsOpen: true, Status: TaskStatus.WaitingOnYou } ? task with { Pin = BottomPin(TaskStatus.WaitingOnYou, task.Id) } : task;

    /// <summary>
    /// Petre typed into a session's terminal (TaskService.Prompted): every open task waiting on him with that session
    /// live on it goes to the bottom of the questions (see RepliedDown). Returns this same board when no pin moves, so
    /// the caller saves nothing for a prompt in a session whose task does not wait.
    /// </summary>
    // Already below every other question means nothing to move (review of the change: a session live on two waiting
    // tasks would otherwise swap them on every prompt and save each time). Otherwise they go down in their own order.
    public TaskBoard RepliedInSession(string sessionId, DateTimeOffset now) =>
        PinnedPart(TaskStatus.WaitingOnYou) is var waiting
        && waiting.Where(t => LiveOn(t, sessionId)).ToArray() is var replied
        && waiting.Where(t => !LiveOn(t, sessionId)).Select(t => t.Pin).DefaultIfEmpty(double.MinValue).Max() is var others
        && replied.All(t => t.Pin > others)
            ? this
            : replied.Aggregate(this, (board, t) => board.Replaced(board.RepliedDown(t) with { UpdatedAt = now }));

    /// <summary>
    /// A session's turn ended (TaskService.TurnEnded): every open task waiting on him with a question and that session among
    /// its sessions stores <paramref name="at"/> as TaskItem.AnsweredInReply, if the turn began after the question was asked
    /// (<paramref name="turnStarted"/> after RepliedTasks.AskedAt). The turn that asked is not an answer, so it stores
    /// nothing. Only that field changes (no status, no place: the question keeps standing), and it returns this same board
    /// when no task qualifies, so the caller saves nothing for the turns of sessions whose task does not wait.
    /// </summary>
    // UpdatedAt stays as it was: a turn ending is not a change to the task, and the keeper's queue orders by UpdatedAt
    // (SessionKeeper), so a session that wakes every few minutes to watch its pull request must not move its task there.
    // Why it is stored: LastWordIsYours reads the session's turns from TaskService's memory, which a Deskbar restart empties,
    // and a session's answer in its reply leaves no comment. Without this a question the session had already answered drew
    // as "Claude is idle" after the restart, though the answer was his to read (seen 2026-11-30).
    public TaskBoard AnsweredInReply(string sessionId, DateTimeOffset turnStarted, DateTimeOffset at) =>
        Tasks.Any(t => AnswersIn(t, sessionId, turnStarted))
            ? new TaskBoard(Tasks.Select(t => AnswersIn(t, sessionId, turnStarted) ? t with { AnsweredInReply = at } : t).ToArray())
            : this;

    static bool AnswersIn(TaskItem task, string sessionId, DateTimeOffset turnStarted) =>
        task is { IsOpen: true, Status: TaskStatus.WaitingOnYou, Question.HasValue: true }
        && task.Sessions.Any(s => s.Id == sessionId)
        && turnStarted > RepliedTasks.AskedAt(task);

    // --- Petre's own words on a task (Ruling 58) ---------------------------------------------------------

    /// <summary>
    /// Petre's description of a task, markdown (empty or blank clears it). Only the description and UpdatedAt change, so
    /// the line keeps its place; the text it already has returns this same board. Never touches a Claude task's status
    /// line, which stays the session's. A closed task takes it too, as comments do.
    /// </summary>
    public Result<TaskBoard> Describe(Guid id, string markdown, DateTimeOffset now) =>
        Lookup(id).Map(task => (markdown ?? "").Trim() is var text && task.Description == text
            ? this
            // His description is his edit, so it clears the adopted mark (Ruling 11b).
            : Replaced(task with { Description = text, UpdatedAt = now, Adopted = false }));

    /// <summary>
    /// The session's "Context and decisions" text for the task (`task brief`, spec
    /// `docs/superpowers/specs/2026-12-10-task-issue-design.md`): it replaces the last one whole. The text is trimmed;
    /// empty is refused, and so is more than <see cref="TaskBrief.MaxLength"/> characters (the message names the limit and
    /// the length). The same text again returns this same board. Only Brief changes, so the line keeps its place.
    /// </summary>
    public Result<TaskBoard> SetBrief(Guid id, string text, DateTimeOffset now) =>
        Lookup(id).Bind(task => (text ?? "").Trim() is var brief && brief.Length == 0
            ? Result.Failure<TaskBoard>("A brief cannot be empty")
            : brief.Length > TaskBrief.MaxLength
                ? Result.Failure<TaskBoard>($"A brief is at most {TaskBrief.MaxLength:N0} characters; this one is {brief.Length:N0}")
                : task.Brief is { HasValue: true, Value.Text: var current } && current == brief
                    ? Result.Success(this)
                    : Result.Success(Replaced(task with { Brief = new TaskBrief(brief, now) })));

    /// <summary>
    /// A comment by full id or by a unique prefix of at least four characters, as <see cref="Find"/> does for tasks:
    /// `task comment-edit` names a comment this way.
    /// </summary>
    public Result<TaskComment> FindComment(string idOrPrefix) =>
        (idOrPrefix ?? "").Trim() is var text && text.Length >= MinPrefix
            ? Tasks.SelectMany(t => t.Comments).Where(c => c.Id.ToString().StartsWith(text, StringComparison.OrdinalIgnoreCase)).ToArray() switch
            {
                [var only] => only,
                [] => Result.Failure<TaskComment>($"No comment with id {text}"),
                _ => Result.Failure<TaskComment>($"'{text}' matches several comments")
            }
            : Result.Failure<TaskComment>($"No comment with id {text}");

    /// <summary>
    /// Petre rewrites one of HIS comments. A comment a session wrote is refused ("i should only be able to edit my own
    /// comments, not claude's"); so is an empty one. The thread keeps its order and the comment its time, so a late edit
    /// does not reorder anything; the same text returns this same board. A closed task's comments can be edited, since
    /// it stays readable and a note on why it closed belongs to it.
    /// </summary>
    public Result<TaskBoard> EditComment(Guid commentId, string markdown, DateTimeOffset now) =>
        Tasks.FirstOrDefault(t => t.Comments.Any(c => c.Id == commentId)) is not { } task ? Result.Failure<TaskBoard>($"No comment with id {commentId}")
        : task.Comments.First(c => c.Id == commentId) is { SessionId.HasValue: true } ? Result.Failure<TaskBoard>("Only your own comments can be edited")
        : CleanText(markdown, "A comment needs text").Map(_ => markdown.TrimEnd().TrimStart('\r', '\n') is var clean
            && task.Comments.First(c => c.Id == commentId).Markdown == clean
                ? this
                : Replaced(task with
                {
                    Comments = task.Comments.Select(c => c.Id == commentId ? c with { Markdown = clean } : c).ToArray(),
                    UpdatedAt = now,
                    // Only Petre edits a comment, so it is his edit (Ruling 11b); his comment already cleared the mark.
                    Adopted = false,
                }));

    /// <summary>
    /// Settles a comment, or (<paramref name="settle"/> false) brings it back (Ruling 62). <paramref name="bySession"/> is the
    /// session asking, none (null) for Petre: a session settles only its own comments, Petre any. The state it already
    /// has returns this same board; the settled time is "now" and the comment keeps its place in the thread.
    /// </summary>
    public Result<TaskBoard> SettleComment(Guid commentId, bool settle, string? bySession, DateTimeOffset now) =>
        Tasks.FirstOrDefault(t => t.Comments.Any(c => c.Id == commentId)) is not { } task ? Result.Failure<TaskBoard>($"No comment with id {commentId}")
        : task.Comments.First(c => c.Id == commentId) is var comment && bySession is not null && comment.SessionId.GetValueOrDefault() != bySession
            ? Result.Failure<TaskBoard>("A session can settle only its own comments")
        : comment.Settled.HasValue == settle ? this
        : Replaced(task with
        {
            Comments = task.Comments.Select(c => c.Id == commentId ? c with { Settled = settle ? now : Maybe<DateTimeOffset>.None } : c).ToArray(),
            UpdatedAt = now,
            // Petre settling a comment is his edit (Ruling 11b); a session settling its own leaves the mark, as its comment does.
            Adopted = task.Adopted && bySession is not null,
        });

    /// <summary>
    /// Moves the user's own comments among <paramref name="commentIds"/> to <paramref name="mark"/> (Deskbar task 3fa342e8,
    /// TaskComment.Delivery), stamped <paramref name="now"/>. Only forward, along Held, Sent, Read: a comment already at the
    /// mark or past it keeps what it has, so the waker can report "sent" after a resume already said "read" without undoing
    /// it. A comment of a session's, the manager's or Deskbar's is left alone, since the page marks only his. Returns this same
    /// board when nothing moves, so the caller saves nothing. UpdatedAt stays: a mark is the waker's bookkeeping, not a change
    /// to the task anyone made, and nothing that orders tasks by it should see one.
    /// </summary>
    public TaskBoard MarkComments(IReadOnlyCollection<Guid> commentIds, CommentMark mark, DateTimeOffset now) =>
        Tasks.Where(t => t.Comments.Any(c => commentIds.Contains(c.Id) && Moves(c, mark))).ToArray() is { Length: > 0 } touched
            ? touched.Aggregate(this, (board, task) => board.Replaced(task with
            {
                Comments = task.Comments.Select(c => commentIds.Contains(c.Id) && Moves(c, mark) ? c with { Delivery = new CommentDelivery(mark, now) } : c).ToArray(),
            }))
            : this;

    // Whether a mark moves this comment on: his own comment, with no mark yet or an earlier one.
    static bool Moves(TaskComment comment, CommentMark mark) =>
        comment.SessionId.HasNoValue && !comment.FromClaude
        && (comment.Delivery.HasNoValue || comment.Delivery.Value.Mark < mark);

    /// <summary>
    /// Takes the Held mark off his comment (Send now, Deskbar task 3fa342e8): it goes on as any comment of his would, and
    /// gets its Sent or Read mark from there. Fails for a comment that is not held, so a second click says so.
    /// </summary>
    public Result<TaskBoard> Unhold(Guid commentId) =>
        Tasks.FirstOrDefault(t => t.Comments.Any(c => c.Id == commentId)) is not { } task ? Result.Failure<TaskBoard>($"No comment with id {commentId}")
        : !task.Comments.First(c => c.Id == commentId).Held ? Result.Failure<TaskBoard>("That comment is not held; it has gone to the session already.")
        : Replaced(task with
        {
            Comments = task.Comments.Select(c => c.Id == commentId ? c with { Delivery = Maybe<CommentDelivery>.None } : c).ToArray(),
        });

    // The session's own unsettled comments written at or after the question was asked (WaitingSince, falling back to Raised for a
    // file saved before it existed): the ask's detail and the follow-ups while it was open.
    static IReadOnlyList<TaskComment> SettledSinceAsk(TaskItem task, string sessionId, DateTimeOffset now) =>
        // Every unsettled question comment goes too, whoever asked and whenever (task 968c2216): a question Deskbar asked,
        // or another session of the task, is answered all the same, and a question asked again keeps its first comment,
        // which is older than WaitingSince. An answered question folds away with the rest (Ruling 62).
        task.Comments.Select(c => (c.Asks || (c.SessionId.HasValue && c.SessionId.Value == sessionId && c.At >= task.WaitingSince.GetValueOrDefault(task.Raised))) && c.Settled.HasNoValue
            ? c with { Settled = now }
            : c).ToArray();

    // --- the goal a task counts toward (goals spec, "Tasks contribute") -----------------------------------

    /// <summary>
    /// Links the task to a goal, or (<paramref name="goal"/> none) unlinks it. Only the link and UpdatedAt change:
    /// attaching never moves a task's flags, rank, status or Raised, so its line stays where it is. A closed task takes
    /// it too, since it stays readable history. Nothing here checks the goal (GoalService.LinkTask does); the goal the
    /// task already has returns this same board.
    /// </summary>
    public Result<TaskBoard> SetGoal(Guid id, Maybe<Guid> goal, DateTimeOffset now) =>
        Lookup(id).Map(task => task.GoalId == goal ? this : Replaced(task with { GoalId = goal, UpdatedAt = now, Adopted = false }));

    /// <summary>
    /// A goal was deleted: every task that named it is freed and stamped; nothing else about them changes. No task
    /// naming it returns this same board.
    /// </summary>
    public TaskBoard DetachGoal(Guid goalId, DateTimeOffset now) =>
        Tasks.Any(t => t.GoalId == goalId)
            ? new TaskBoard(Tasks.Select(t => t.GoalId == goalId ? t with { GoalId = Maybe<Guid>.None, UpdatedAt = now } : t).ToArray())
            : this;

    /// <summary>A workspace that no longer exists frees its tasks; nothing else about them changes.</summary>
    public TaskBoard Prune(IReadOnlySet<Guid> knownWorkspaces, DateTimeOffset now) =>
        new(Tasks.Select(t => t.WorkspaceId.HasValue && !knownWorkspaces.Contains(t.WorkspaceId.Value)
            ? t with { WorkspaceId = Maybe<Guid>.None, UpdatedAt = now }
            : t).ToArray());

    // --- subtasks (docs/superpowers/specs/2026-11-24-subtasks-design.md) ---------------------------------
    //
    // One level: a family is a parent and its subtasks. A subtask cannot be a parent and a parent cannot become a
    // subtask, so the briefing and the breadcrumb never grow with depth. A closed parent is allowed for CLOSED subtasks
    // (its context is still worth reading), but never above an open one: see WithParentReopened. The link never moves a
    // line: Pile and Group do not read it.

    /// <summary>
    /// Makes <paramref name="id"/> a subtask of <paramref name="parent"/>, or (none) a plain task again. Refused: an
    /// unknown task or parent, the task itself, a parent that is a subtask, and a task that has subtasks of its own. The
    /// parent it already has, or clearing one it does not have, returns this same board. Only the link and UpdatedAt
    /// change, so the line keeps its place. Any task, closed ones too, as SetGoal does. An OPEN task put under a closed
    /// parent reopens that parent (<see cref="WithParentReopened"/>).
    /// </summary>
    public Result<TaskBoard> SetParent(Guid id, Maybe<Guid> parent, DateTimeOffset now) =>
        Lookup(id).Bind(task =>
            task.ParentId == parent ? Result.Success(this)
            : parent.HasValue && parent.Value == id ? Result.Failure<TaskBoard>("A task cannot be its own subtask")
            : parent.HasValue && Tasks.Any(t => t.ParentId == id)
                ? Result.Failure<TaskBoard>($"Task {Short(id)} has subtasks of its own, so it cannot become one")
            // A batch builds subtasks of its own (TaskItem.Batch, task efab8102), so even one with none yet is no subtask.
            : parent.HasValue && task.Batch
                ? Result.Failure<TaskBoard>($"Task {Short(id)} is a batch, so it cannot become a subtask; task batch {Short(id)} --off first")
            // Made a subtask while it is being sorted out: that link was the sort-out's answer (WithSortOutSettled).
            : ParentFor(parent).Map((Maybe<TaskItem> _) => Replaced((parent.HasValue ? WithSortOutSettled(task, now) : task) with { ParentId = parent, UpdatedAt = now, Adopted = false }))
                .Bind(board => board.WithParentReopened(id, now))
                // Under a batch the task's sessions stand down for the batch's session (TaskItem.Batch, task efab8102).
                .Map(board => parent.HasValue ? board.WithBatchSessionsStoodDown(parent.Value, now) : board));

    // THE PARENT COMES BACK WITH ITS WORK (task f47b18df, 2026-11-25, Petre: "reopen parent"). Closing a parent is
    // refused while a subtask is open (Close, task 842e1ba4), because the parent stands for the whole piece of work.
    // The same rule read the other way: an open subtask never sits under a closed parent. So whenever a change leaves
    // the task <paramref name="id"/> OPEN under a CLOSED parent, the parent is reopened in the same step, exactly as
    // Reopen brings a task back (In progress while a session is live on it, else Backlog, on top of its quadrant). The
    // other answer, refusing the change, was weighed and not taken: reopening a subtask is the clearer signal that the
    // work is not over, and a refusal would make Petre reopen the parent by hand first.
    // The changes that can land an open subtask there all call this: AddNote with a parent (and so AddSubtask),
    // SetParent, Reopen, UndoClose and SetStatus on a closed subtask. Anything else (a closed subtask, a plain task, a
    // parent already open) returns this same board. A board from before the rule that already holds an open subtask
    // under a closed parent is left as it is until one of those changes touches that subtask.
    // A recurring parent resumes its repeat from now and sleeps, like every way out of Closed (Resumed).
    Result<TaskBoard> WithParentReopened(Guid id, DateTimeOffset now, TimeZoneInfo? zone = null) =>
        Tasks.TryFirst(t => t.Id == id)
            .Where(t => t.IsOpen)
            .Bind(ParentOf)
            .Where(up => !up.IsOpen)
            .Map(up => Change(up.Id, t => Resumed(t, Reopened(t, now), now, zone)).Map(board => board.SleepUntilNextRun(up.Id, now)))
            .GetValueOrDefault(Result.Success(this));

    // --- batches (TaskItem.Batch, Deskbar task efab8102) ---------------------------------------------------------------
    //
    // ONE SESSION FOR A BATCH OF CHANGES. On 2026-11-28 a session gathered a set of visual changes as subtasks of one task
    // and built them together, as Petre asked; but each subtask kept the session it already had, and Deskbar went on
    // resuming them (one paused on a usage limit came back on its own after the reset, free to open a pull request of its
    // own beside the batch's). Petre: "children shouldn't get their sessions", "so one session is attached to multiple
    // changes". A batch is a parent whose own session builds every subtask, and the rules below keep its subtasks
    // sessionless: their sessions STAND DOWN for the batch the way a newcomer stands down for a task's holder (HandOver,
    // Deskbar task dc117467), into TaskItem.HandedOver, which no resume, restart, keep-warm or wake reads and whose idle
    // background sessions the keeper stops (SessionKeeper.StoodDownStops), the conversation kept. Their transcripts stay
    // on disk; only the task no longer points at them as its own. Plain subtasks (`task subtask`, the add box under a
    // line) keep a session each, as they always have: a batch is asked for, never assumed.

    /// <summary>
    /// The batch <paramref name="id"/> is a subtask of: its parent, when that parent exists and is a batch. None for a task
    /// that is not a subtask, or whose parent is a plain one.
    /// </summary>
    public Maybe<TaskItem> BatchOf(Guid id) =>
        Tasks.TryFirst(t => t.Id == id).Bind(t => t.ParentId).Bind(parent => Tasks.TryFirst(t => t.Id == parent && t.Batch));

    /// <summary>
    /// Makes the task a batch or a plain parent again (`task batch`). Made one, its open subtasks' sessions stand down for it
    /// at once (see the header). A subtask cannot be a batch, since a family is one level deep, and a closed task refuses;
    /// taking the mark off a closed one is let through, so a stale mark can still come off. The same value again returns
    /// this same board.
    /// </summary>
    public Result<TaskBoard> SetBatch(Guid id, bool on, DateTimeOffset now) =>
        Lookup(id).Bind(task =>
            task.Batch == on ? Result.Success(this)
            : on && task.ParentId.HasValue ? Result.Failure<TaskBoard>($"Task {Short(id)} is a subtask itself, so it cannot be a batch: subtasks go one level deep")
            : on && !task.IsOpen ? Result.Failure<TaskBoard>(TaskIsClosed)
            : Result.Success(Replaced(task with { Batch = on, UpdatedAt = now }).WithBatchSessionsStoodDown(id, now)));

    /// <summary>
    /// What a start, a join or `task subtask`'s session on a subtask of a batch is refused with: which batch builds it, and
    /// where to take the work instead.
    /// </summary>
    public static string BatchSubtaskRefusal(Guid id, TaskItem batch) =>
        $"Task {Short(id)} is a subtask of batch {Short(batch.Id)} \"{batch.Title}\", whose own session builds it, so it takes no session of its own. "
        + (batch.Sessions.Count > 0 ? "Work on it in that session" : "Start a session on the batch")
        + $", or move it out of the batch first (task parent {Short(id)} none).";

    // Every subtask of the batch `parent` with sessions hands them over (see the header): out of Sessions, into
    // HandedOver, each ended now if it was not already, so no reader of Sessions picks one again. A CLOSED subtask too
    // (review of the branch, finding 2): kept, its sessions would come back with it on a reopen, which nothing stands
    // down. This same board when `parent` is not a batch or no subtask has a session.
    TaskBoard WithBatchSessionsStoodDown(Guid parent, DateTimeOffset now) =>
        Tasks.Any(t => t.Id == parent && t.Batch) && Tasks.Any(t => t.ParentId == parent && t.Sessions.Count > 0)
            ? new TaskBoard(Tasks.Select(t => t.ParentId == parent && t.Sessions.Count > 0 ? StoodDownForBatch(t, now) : t).ToArray())
            : this;

    static TaskItem StoodDownForBatch(TaskItem task, DateTimeOffset now) =>
        task with
        {
            HandedOver = task.HandedOver.Where(h => task.Sessions.All(s => s.Id != h.Id))
                .Concat(task.Sessions.Select(s => s.Ended.HasValue ? s : s with { Ended = now }))
                .ToArray(),
            Sessions = [],
            UpdatedAt = now,
        };

    // A batch's open subtasks that are not Done yet turn Done with it (MarkDone, and SetStatus when the user sets it Done),
    // as their own session's Done would make them, waiting mark gone. Two are left alone: a recurring subtask, whose Done
    // ends a run, not the work (an evergreen one too, Deskbar task 8e5b3ab2: it is never Done, TaskItem.NeverFinishes); and
    // one waiting on the user, whose question the batch's Done does not answer (review of the branch), so it stays for the
    // user, and holds the batch's close until it is settled (CloseHeldBy).
    Result<TaskBoard> WithBatchSubtasksDone(Guid id, DateTimeOffset now) =>
        Tasks.Any(t => t.Id == id && t.Batch)
            ? Tasks.Where(t => t.ParentId == id && t.IsOpen && t.Status is not (TaskStatus.Done or TaskStatus.WaitingOnYou) && !t.NeverFinishes)
                .Select(t => t.Id)
                .ToArray()
                .Aggregate(Result.Success(this), (board, child) => board.Bind(b => b.ChangeOpen(child, t =>
                    BecameDone(t, now) with { Question = Maybe<string>.None, UpdatedAt = now, Assignee = Assignee.Me, WaitsForSubtasks = false })))
            : Result.Success(this);

    /// <summary>
    /// The task with its parent, siblings and subtasks (<see cref="TaskFamily"/>), or none for an unknown task and for
    /// a task with neither a parent that exists nor subtasks, so a caller prints nothing for a lone task.
    /// </summary>
    public Maybe<TaskFamily> Family(Guid id) =>
        Tasks.TryFirst(t => t.Id == id).Bind(task =>
            ParentOf(task) is var up && ChildrenOf(task.Id) is var children && (up.HasValue || children.Count > 0)
                ? Maybe.From(new TaskFamily(task, up,
                    up.Map(p => (IReadOnlyList<TaskItem>)ChildrenOf(p.Id).Where(t => t.Id != id).ToArray())
                        .GetValueOrDefault(Array.Empty<TaskItem>()),
                    children))
                : Maybe<TaskFamily>.None);

    /// <summary>
    /// The task "Add subtask…" on a line puts the new task under: the line's own task, or its parent when the line is a
    /// subtask, so the new one is a sibling (one level, as `task subtask` does). None for an unknown line.
    /// </summary>
    public Maybe<TaskItem> SubtaskParentFor(Guid lineId) =>
        Tasks.TryFirst(t => t.Id == lineId).Map(t => ParentOf(t).GetValueOrDefault(t));

    /// <summary>
    /// The tasks a drag can drop <paramref name="id"/> into as their subtask (drag to nest): open tasks that are not
    /// subtasks, not the task itself, those on its own workspace first, each part in the pile's order. Empty for a task
    /// that has subtasks of its own (one level) and for an unknown task.
    /// </summary>
    public IReadOnlyList<TaskItem> ParentCandidates(Guid id) =>
        Tasks.TryFirst(t => t.Id == id) is { HasValue: true } own && !Tasks.Any(t => t.ParentId == id)
            ? Pile().Where(t => t.Id != id && t.ParentId.HasNoValue)
                .OrderBy(t => !t.WorkspaceId.Equals(own.Value.WorkspaceId))
                .ToArray()
            : [];

    /// <summary>The parent a task names, when it is still on the board: what a subtask's line names in front of its title.</summary>
    public Maybe<TaskItem> ParentOf(TaskItem task) => task.ParentId.Bind(p => Tasks.TryFirst(t => t.Id == p));

    /// <summary>
    /// How many OPEN subtasks a task has, the count its line shows ("· 2 subtasks", Petre's pick A). Closed ones are
    /// history and do not count (subtasks spec, "Calls Claude made").
    /// </summary>
    public int OpenSubtaskCount(Guid id) => Tasks.Count(t => t.ParentId == id && t.IsOpen);

    /// <summary>The titles of a task's open subtasks, in board order: what Close's refusal names (task 452487b4).</summary>
    public IReadOnlyList<string> OpenSubtaskTitles(Guid id) =>
        OpenSubtasks(id).Select(t => t.Title).ToArray();

    /// <summary>
    /// A task's open subtasks, in board order (task 2106492b): the ones that stand between it and its close. The same
    /// set Close's refusal names, so a task's page can show them by the refusal, at its top, where they are seen.
    /// </summary>
    public IReadOnlyList<TaskItem> OpenSubtasks(Guid id) =>
        Tasks.Where(t => t.ParentId == id && t.IsOpen).ToArray();

    // --- a parent's close takes its done subtasks along (Deskbar task a718f630) -----------------------------------------
    //
    // Petre, 2026-12-04, with a screenshot of a parent whose only subtask had a Done tick and whose own tick said "Close its
    // open subtask first": "closing a parent should close all children if they're all done". The close refusal (task
    // 842e1ba4) counted every OPEN subtask, and a Done subtask is open until he closes it, so a finished family had to be
    // closed bottom up, one tick per subtask, for nothing: a Done subtask's work is in (SubtaskWait's header, "finished
    // means Done or closed"). Now a close of the parent closes those subtasks with it, and only the ones whose work is
    // not in still hold the close back.
    //
    // What a close carries along (CarriedByClose): an open subtask that is Done, is not recurring (closing a recurring
    // task ends its schedule, his call to make on that task, not a side effect of tidying its parent), and has nothing
    // holding ITS close back in turn, so a Done subtask over an unfinished one of its own stays, and is named. Every other
    // open subtask holds the close (CloseHeldBy): the set the refusal names and every tick, menu and page counts. The
    // carried ones close in the same change as the parent, and Undo brings exactly them back (UndoClose).
    // A carried subtask's own live session is treated as any closed task's: SessionKeeper stops it once idle. A Done
    // task's work is in, and closing a Done task by hand did the same before this.
    //
    // A RECURRING SUBTASK NEITHER HOLDS NOR IS CARRIED: IT IS LET GO (Deskbar task 58da81fe). Since Deskbar task 10ba2fd2
    // (SubtaskWait) a recurring subtask does not hold its parent's Done, because it never finishes: between runs it goes
    // back to the backlog. Counted here, it held the close just as long, so a parent whose only open subtask was recurring
    // said "Close its open subtask first" until the schedule was ended or the subtask moved out by hand. Closing it with
    // the parent stays wrong (closing a recurring task ends its schedule, his call on that task). Leaving it under the
    // closed parent was weighed and not taken: the board keeps "an open subtask never sits under a closed parent"
    // (WithParentReopened), and SetStatus, Reopen and SetParent all reopen a closed parent the moment they touch an open
    // subtask, so the next status set on the recurring task would have brought the closed parent back. So the parent's
    // close DETACHES it (LetGoByClose): in the same change its ParentId is cleared and it goes on running on its own clock
    // as a task of its own, open as it was. It is in CarriedSubtasks with the closed ones, so Undo, handed that list,
    // puts it back under the parent (WithCarriedReopened). Pinned or not makes no difference: nothing closes it.
    // Only BETWEEN RUNS (Backlog, or Done before the runner sends it back): a run in flight (In progress) or one asking
    // him something (Waiting on you) is that subtask's work going on now, so it still holds the close like any open
    // subtask, and its question stays under the parent he is looking at.

    /// <summary>
    /// The open subtasks that hold the task's close back (task a718f630): every open subtask a close would not take
    /// along (see <see cref="CarriedByClose"/>), in board order. Close's refusal names these, and every tick, menu and
    /// page counts these rather than every open subtask, so none of them can disagree with the refusal.
    /// </summary>
    public IReadOnlyList<TaskItem> CloseHeldBy(Guid id) =>
        OpenSubtasks(id).Where(sub => !CarriedByClose(sub) && !LetGoByClose(sub)).ToArray();

    /// <summary>How many open subtasks hold the task's close back (<see cref="CloseHeldBy"/>); 0 lets it close.</summary>
    public int CloseHeldByCount(Guid id) => CloseHeldBy(id).Count;

    // A Done, non-recurring subtask with nothing holding its own close: a close of its parent closes it too.
    // Not a pinned one (Deskbar task 5fb35a17, PinnedCloseRefusal): a pin is closed only by the user's own close of that
    // task, so it holds its parent's close like any open subtask, and the refusal names it.
    bool CarriedByClose(TaskItem sub) =>
        sub.Status == TaskStatus.Done && !sub.Repeat.HasValue && !sub.PinnedOnTop && CloseHeldBy(sub.Id).Count == 0;

    // A recurring open subtask between runs: a close of its parent detaches it rather than closing it (see the section's
    // note, Deskbar task 58da81fe). Families are one level deep, so it has no subtasks of its own to weigh.
    static bool LetGoByClose(TaskItem sub) => sub.Repeat.HasValue && sub.Status is TaskStatus.Backlog or TaskStatus.Done;

    /// <summary>
    /// Every open subtask a close of the task would take with it, each before its own subtasks, as they are now; none
    /// while anything holds the close back (<see cref="CloseHeldBy"/>), since then the close is refused. The bar and the
    /// panel keep this answer, asked just before the close, for <see cref="UndoClose"/>. A recurring one is among them
    /// although the close only detaches it (Deskbar task 58da81fe, LetGoByClose), so Undo puts it back under the parent.
    /// </summary>
    public IReadOnlyList<TaskItem> CarriedSubtasks(Guid id) =>
        CloseHeldByCount(id) > 0 ? [] : OpenSubtasks(id).SelectMany(sub => CarriedSubtasks(sub.Id).Prepend(sub)).ToArray();

    // The close of each carried subtask, stamped with the parent's close (`now`). A recurring one is detached instead, open
    // and otherwise untouched, its schedule running on (LetGoByClose, Deskbar task 58da81fe).
    Result<TaskBoard> WithCarriedClosed(IReadOnlyList<TaskItem> carried, DateTimeOffset now) =>
        carried.Aggregate(Result.Success(this), (board, sub) => board.Bind(b =>
            LetGoByClose(sub)
                ? b.ChangeOpen(sub.Id, t => t with { ParentId = Maybe<Guid>.None, UpdatedAt = now })
                : b.ChangeOpen(sub.Id, t => t with { Status = TaskStatus.Closed, Question = Maybe<string>.None, UpdatedAt = now, Priority = false })));

    // A task's subtasks: open ones in the pile's order, then closed ones latest closed first (closing stamps UpdatedAt),
    // the same orders `task list` and `task list --closed` print them in.
    IReadOnlyList<TaskItem> ChildrenOf(Guid id) =>
        Pile().Where(t => t.ParentId == id)
            .Concat(Tasks.Where(t => t.ParentId == id && !t.IsOpen).OrderByDescending(t => t.UpdatedAt))
            .ToArray();

    // The parent a new subtask or a SetParent names, checked: it exists and is not itself a subtask. None is fine.
    Result<Maybe<TaskItem>> ParentFor(Maybe<Guid> parent) =>
        parent.HasNoValue ? Result.Success(Maybe<TaskItem>.None)
        : Lookup(parent.Value).Bind(p => p.ParentId.HasValue
            ? Result.Failure<Maybe<TaskItem>>($"Subtasks go one level deep: {Short(p.Id)} is already a subtask")
            : Result.Success(Maybe.From(p)));

    static string Short(Guid id) => id.ToString()[..8];

    // --- task links: duplicate of, related to (docs/superpowers/specs/2026-11-25-task-links-design.md) ------------------
    //
    // A duplicate is a kind of close: MarkDuplicate closes through Close's own rules and sets TaskItem.DuplicateOf with it,
    // and any change that opens the task again drops the link (Unmarked). Related links are stored on the task they were
    // made from and read both ways (RelatedOf). Neither moves a line: Pile and Group do not read them.

    // How far MarkDuplicate follows a chain of duplicates to the original. A chain only forms when an original is itself
    // closed as a duplicate later; the bound keeps a loop in a hand-edited file from hanging the board.
    const int ChainLimit = 16;

    /// <summary>
    /// Closes <paramref name="id"/> as a duplicate of <paramref name="of"/>. The target is followed to its original when it
    /// is itself a duplicate, so every duplicate names a task that is not one. Refused: an unknown task or target, the task
    /// itself (also when the chain leads back to it), and whatever <see cref="Close"/> refuses (open subtasks; Claude still
    /// working, unless <paramref name="stoppingClaude"/>, which the session's own form passes: it is the one working, and
    /// it is done). A task already closed as a duplicate of the same original is the same board; a closed task can be
    /// marked too (it becomes a duplicate, still closed, stamped).
    /// </summary>
    public Result<TaskBoard> MarkDuplicate(Guid id, Guid of, DateTimeOffset now, bool stoppingClaude = false) =>
        Lookup(id).Bind(task => Lookup(of).Bind(target => OriginalOf(target)).Bind(original =>
            original.Id == id ? Result.Failure<TaskBoard>("A task cannot be a duplicate of itself")
            : task.DuplicateOf == original.Id && !task.IsOpen ? Result.Success(this)
            // `anyway`: marking a duplicate is a deliberate close, never the slip of a tick that the not-finished refusal
            // guards against (task 579f2e4c), and neither the panel's "Duplicate of" nor `task duplicate` has a way past it.
            : (task.IsOpen ? Close(id, now, stoppingClaude, anyway: true) : Result.Success(this))
                // Closed as a duplicate while it is being sorted out: that was the sort-out's answer (WithSortOutSettled).
                .Map(closed => closed.Replaced(WithSortOutSettled(closed.Tasks.First(t => t.Id == id), now) with { DuplicateOf = original.Id, UpdatedAt = now }))));

    // The task a duplicate chain ends at: the target itself when it duplicates nothing that still exists.
    Result<TaskItem> OriginalOf(TaskItem target) =>
        Enumerable.Range(0, ChainLimit).Aggregate(Result.Success(target), (found, _) => found.Bind(t =>
            t.IsDuplicate && Tasks.TryFirst(x => x.Id == t.DuplicateOf.Value) is { HasValue: true } next ? Result.Success(next.Value) : found));

    /// <summary>
    /// Every duplicate by the task its chain ends at (Deskbar task 5fcddb3a, the Inbox's Recent tab: his touch of a
    /// duplicate counts for the task the work goes on in). A task folded into B before B was itself folded into C still
    /// names B, so the chain is followed here, as <see cref="MarkDuplicate"/> follows it. The tasks are indexed once, since
    /// the Inbox asks at every redraw.
    /// </summary>
    public ILookup<Guid, TaskItem> DuplicatesByOriginal()
    {
        var byId = Tasks.ToDictionary(t => t.Id);
        Guid EndOf(TaskItem duplicate) =>
            Enumerable.Range(0, ChainLimit).Aggregate(duplicate, (t, _) =>
                t.IsDuplicate && byId.TryGetValue(t.DuplicateOf.Value, out var next) ? next : t).Id;
        return Tasks.Where(t => t.IsDuplicate).ToLookup(EndOf);
    }

    /// <summary>
    /// Links two tasks as related. Refused: an unknown task, and a task with itself. A link that exists either way returns
    /// this same board. Only the link and UpdatedAt change on the task it is made from, so no line moves; closed tasks
    /// take it too, since they stay readable history.
    /// </summary>
    public Result<TaskBoard> Relate(Guid id, Guid other, DateTimeOffset now) =>
        Lookup(id).Bind(task => Lookup(other).Bind(o =>
            o.Id == id ? Result.Failure<TaskBoard>("A task cannot be related to itself")
            : AreRelated(id, other) ? Result.Success(this)
            : Result.Success(Replaced(task with { Related = task.Related.Append(other).ToArray(), UpdatedAt = now, Adopted = false }))));

    /// <summary>
    /// Removes the link between two tasks, whichever of them it was made from (both, if a hand-edited file has it twice).
    /// Two unlinked tasks are the same board; an unknown task is refused.
    /// </summary>
    public Result<TaskBoard> Unrelate(Guid id, Guid other, DateTimeOffset now) =>
        Lookup(id).Bind(_ => Lookup(other)).Map(_ =>
            !AreRelated(id, other) ? this
            : new TaskBoard(Tasks.Select(t =>
                (t.Id == id && t.Related.Contains(other)) || (t.Id == other && t.Related.Contains(id))
                    ? t with { Related = t.Related.Where(r => r != id && r != other).ToArray(), UpdatedAt = now }
                    : t).ToArray()));

    bool AreRelated(Guid a, Guid b) =>
        Tasks.Any(t => (t.Id == a && t.Related.Contains(b)) || (t.Id == b && t.Related.Contains(a)));

    /// <summary>
    /// The tasks related to <paramref name="id"/>, both ways and each once: open ones in the pile's order, then closed ones
    /// latest closed first, as subtasks are listed. A link naming a task no longer on the board is skipped.
    /// </summary>
    public IReadOnlyList<TaskItem> RelatedOf(Guid id) =>
        Tasks.TryFirst(t => t.Id == id) is { HasValue: true } own
            ? Listed(Tasks.Where(t => t.Id != id && (own.Value.Related.Contains(t.Id) || t.Related.Contains(id))))
            : [];

    /// <summary>The task a duplicate names, when it is still on the board.</summary>
    public Maybe<TaskItem> DuplicateTarget(TaskItem task) =>
        task.IsDuplicate ? Tasks.TryFirst(t => t.Id == task.DuplicateOf.Value) : Maybe<TaskItem>.None;

    /// <summary>The closed duplicates of <paramref name="id"/>, latest closed first.</summary>
    public IReadOnlyList<TaskItem> DuplicatesOf(Guid id) =>
        Tasks.Where(t => t.IsDuplicate && t.DuplicateOf.Value == id).OrderByDescending(t => t.UpdatedAt).ToArray();

    // --- fixed by (Deskbar task 29187cc1) -----------------------------------------------------------------------------
    //
    // One task's work fixes another: Petre, on a task a pull request of ANOTHER task had fixed, which sat open with no
    // sign of the fix: "if this is fixed, it should have been closed too" and "it needs to be linked at the top so i can
    // see the task that fixed it. both tasks should mention eachother". The link lives on the fixed task
    // (TaskItem.FixedBy) and is read the other way by FixesOf, as Related is, so it has one copy. TaskService writes the
    // chat lines and closes the fixed tasks once the fixer is reported deployed (CloseFixed); the board only keeps the link.

    /// <summary>
    /// Records that <paramref name="by"/>'s work fixes <paramref name="id"/>. Refused: an unknown task or fixer, the task
    /// itself, and a fixer that is itself fixed by <paramref name="id"/> (two tasks each fixing the other is a slip, not a
    /// fact). The same link again is this same board; a different fixer replaces the old one, the newer word winning, as
    /// a session that names another fixer knows better than the one before. Only the link and UpdatedAt change, so no
    /// line moves; closed tasks take it too.
    /// </summary>
    public Result<TaskBoard> MarkFixedBy(Guid id, Guid by, DateTimeOffset now) =>
        Lookup(id).Bind(task => Lookup(by).Bind(fixer =>
            fixer.Id == id ? Result.Failure<TaskBoard>("A task cannot be fixed by itself")
            : fixer.FixedBy == id ? Result.Failure<TaskBoard>($"Task {Short(fixer.Id)} is already fixed by {Short(id)}, so it cannot fix it")
            : task.FixedBy == fixer.Id ? Result.Success(this)
            : Result.Success(Replaced(task with { FixedBy = fixer.Id, UpdatedAt = now }))));

    /// <summary>
    /// Removes the fixed-by link from <paramref name="id"/>. A task fixed by nothing is the same board; an unknown task is
    /// refused.
    /// </summary>
    public Result<TaskBoard> UnmarkFixedBy(Guid id, DateTimeOffset now) =>
        Lookup(id).Map(task => task.FixedBy.HasNoValue ? this : Replaced(task with { FixedBy = Maybe<Guid>.None, UpdatedAt = now }));

    /// <summary>The task whose work fixed <paramref name="task"/>, when it names one still on the board.</summary>
    public Maybe<TaskItem> FixedByTarget(TaskItem task) =>
        task.FixedBy.HasValue ? Tasks.TryFirst(t => t.Id == task.FixedBy.Value) : Maybe<TaskItem>.None;

    /// <summary>
    /// The tasks <paramref name="id"/>'s work fixes, open ones first in the pile's order, then closed ones latest closed
    /// first, as related tasks are listed.
    /// </summary>
    public IReadOnlyList<TaskItem> FixesOf(Guid id) => Listed(Tasks.Where(t => t.Id != id && t.FixedBy == id));

    /// <summary>
    /// A fixed task inherits its fixer's deploy (TaskService.CloseFixed): each of <paramref name="evidence"/>'s reports
    /// (the fixer's pull requests, with the fixer's own time and note) that the task does not hold yet is added to its
    /// TaskItem.Deployed. Unlike MarkDeployed it asks for no pull request of the task's own: the fixed task usually has
    /// none, since another task's pull request did its work, and the report is the fixer's word, already given. Nothing
    /// new is this same board; an unknown task is refused.
    /// </summary>
    public Result<TaskBoard> InheritDeploy(Guid id, IReadOnlyList<DeployedPullRequest> evidence, DateTimeOffset now) =>
        Lookup(id).Map(task => evidence.Where(e => task.Deployed.All(d => d.Key != e.Key)).DistinctBy(e => e.Key).ToArray() is { Length: > 0 } fresh
            ? Replaced(task with { Deployed = [.. task.Deployed, .. fresh], DeployUnknown = Maybe<DeployUnknownReport>.None, UpdatedAt = now })
            : this);

    /// <summary>
    /// Everything linked to a task (<see cref="TaskLinks"/>), or none for an unknown task and for one with no links, so a
    /// caller prints nothing for an unlinked task.
    /// </summary>
    public Maybe<TaskLinks> Links(Guid id) =>
        Tasks.TryFirst(t => t.Id == id).Bind(task =>
            new TaskLinks(task, DuplicateTarget(task), DuplicatesOf(id), RelatedOf(id)) { FixedBy = FixedByTarget(task), Fixes = FixesOf(id) } is var links
            && !links.IsEmpty
                ? Maybe.From(links)
                : Maybe<TaskLinks>.None);

    // EVERY LINKED TASK AT ONCE (Deskbar task 2a1368dd, "deskbar is sluggish, why?"). The Inbox marks each line with
    // whether its task has any link (InboxLine.HasLinks), and asked Links(id) per line for it: four scans of the whole
    // board per line, and two of them (RelatedOf, FixesOf) went through Listed, which sorts the whole pile. With 2,441 tasks
    // on Petre's board and the Inbox split twice or three times per redraw, that was 2.5 of every 30 seconds of the UI
    // thread, measured with dotnet-trace on 2026-12-20. This answers the same question for every task in one pass.

    /// <summary>
    /// The ids of the tasks <see cref="Links"/> answers for: the board's tasks with at least one link of any kind, by the
    /// same tests, worked out in one pass over the board. A task id here gives a Links with something in it; any other
    /// board task gives none.
    /// </summary>
    public IReadOnlySet<Guid> LinkedIds()
    {
        var onBoard = Tasks.Select(t => t.Id).ToHashSet();
        // Each link marks both of its ends where Links would list it at each end, so the conditions mirror
        // DuplicateTarget/DuplicatesOf, RelatedOf (both ways) and FixedByTarget/FixesOf one for one.
        return Tasks.SelectMany(t =>
                (t.IsDuplicate
                    // t names a target still on the board (DuplicateTarget), and the target lists t (DuplicatesOf).
                    ? (onBoard.Contains(t.DuplicateOf.Value) ? new[] { t.Id, t.DuplicateOf.Value } : [t.DuplicateOf.Value])
                    : [])
                // RelatedOf(t) lists r when r is another task on the board; RelatedOf(r) lists t (on the board) when r is not t.
                .Concat(t.Related.Where(r => r != t.Id).SelectMany(r => onBoard.Contains(r) ? new[] { t.Id, r } : [r]))
                // FixedByTarget(t) when the fixer is on the board; FixesOf(fixer) lists t when t is not the fixer.
                .Concat(t.FixedBy.HasValue
                    ? (onBoard.Contains(t.FixedBy.Value) ? [t.Id] : Array.Empty<Guid>())
                        .Concat(t.FixedBy.Value != t.Id ? [t.FixedBy.Value] : Array.Empty<Guid>())
                    : []))
            .Where(onBoard.Contains)
            .ToHashSet();
    }

    // UNDER WAY BESIDE A TASK (Deskbar task b696b252, 2026-12-18). Two iam.ge tasks made 17 minutes apart asked for the
    // same pill wording in different words; nothing linked them, each session built its own pull request on the same five
    // lines, and the second one conflicted in the merge loop. The briefing already told the second session to look through
    // `task list` for the same work, and the skill tells it when to fold; it skipped the look. So Deskbar now does the
    // look for it: the `task join` reply lists the other tasks whose sessions are building in the same workspace, with
    // their pull requests, and the session only has to read the list before it writes code (SessionBriefing.UnderWay).

    /// <summary>How many tasks <see cref="UnderWayBeside"/> lists at most: the newest, which are the likeliest overlap.</summary>
    public const int UnderWayList = 12;

    /// <summary>
    /// The tasks under way beside <paramref name="id"/>: in its workspace, in progress or waiting on the user (a pull request
    /// waiting on the merge is the case that conflicted), with a live session or a pull request of their own (a task whose sessions all ended, such as one the joining session just
    /// left, is not being built), newest first, at
    /// most <see cref="UnderWayList"/>. Left out: the task itself, its family and its links (the join reply lists those
    /// already), duplicates, and repeating tasks (standing jobs, not a change being built). Empty for an unknown task and
    /// for one in no workspace, since then nothing says which tasks share its code.
    /// </summary>
    public IReadOnlyList<TaskItem> UnderWayBeside(Guid id) =>
        Tasks.TryFirst(t => t.Id == id) is { HasValue: true } own && own.Value.WorkspaceId.HasValue
            ? Family(id).Map(f => f.Parent.ToList().Concat(f.Siblings).Concat(f.Subtasks))
                .GetValueOrDefault(Enumerable.Empty<TaskItem>())
                .Concat(Links(id).Map(l => l.DuplicateOf.ToList().Concat(l.Duplicates).Concat(l.Related).Concat(l.FixedBy.ToList()).Concat(l.Fixes))
                    .GetValueOrDefault(Enumerable.Empty<TaskItem>()))
                .Select(t => t.Id).ToHashSet() is var around
                ? Tasks.Where(t => t.Id != id
                        && !around.Contains(t.Id)
                        && t.WorkspaceId.Equals(own.Value.WorkspaceId)
                        && t.Status is TaskStatus.InProgress or TaskStatus.WaitingOnYou
                        && t.Repeat.HasNoValue
                        && (t.HasLiveSession || t.PullRequests.Count > 0))
                    .OrderByDescending(t => t.Created)
                    .Take(UnderWayList)
                    .ToArray()
                : []
            : [];

    /// <summary>
    /// The tasks a picker offers for linking <paramref name="id"/> (the panel's "Duplicate of…" and "Related to…"): every
    /// task but itself whose title holds each of the typed words (any case), open ones first in the pile's order, then
    /// closed ones latest closed first. <paramref name="duplicate"/> leaves out duplicates (a task is a duplicate of an
    /// original); otherwise tasks already related are left out. Empty words match everything.
    /// </summary>
    public IReadOnlyList<TaskItem> LinkCandidates(Guid id, string typed, bool duplicate) =>
        (typed ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) is var words
            ? Listed(Tasks.Where(t => t.Id != id
                && (duplicate ? !t.IsDuplicate : !AreRelated(id, t.Id))
                && words.All(w => t.Title.Contains(w, StringComparison.OrdinalIgnoreCase))))
            : [];

    // Open tasks in the pile's order, then closed ones latest closed first: how linked tasks are listed everywhere.
    // Nothing to list skips the pile, which sorts every task on the board: most tasks have no related task and fix none, and
    // RelatedOf and FixesOf are asked for every row of every redraw (Deskbar task 2a1368dd; LinkedIds has the measurement).
    IReadOnlyList<TaskItem> Listed(IEnumerable<TaskItem> tasks) =>
        tasks.ToArray() is { Length: > 0 } all
            ? all.Select(t => t.Id).ToHashSet() is var ids
                ? Pile().Where(p => ids.Contains(p.Id))
                    .Concat(all.Where(t => !t.IsOpen).OrderByDescending(t => t.UpdatedAt))
                    .ToArray()
                : []
            : [];

    // --- reading -----------------------------------------------------------------------------------

    /// <summary>
    /// The open task a session works on: one with that session live on it, the latest joined if there are several.
    /// None once the task is closed or the session has ended.
    /// </summary>
    public Maybe<TaskItem> TaskOf(string sessionId) =>
        sessionId is not null && LiveTaskIndex.GetValue(Tasks, LiveTasksBySession).TryGetValue(sessionId, out var task) ? task : Maybe<TaskItem>.None;

    // TASKOF IS LOOKED UP IN AN INDEX (Deskbar task 92d09116, "investigate memory usage"). The Inbox and the bar ask it for
    // every line they draw (a session's permission card, its mark, its section), and each ask scanned every task and every
    // session, so one redraw cost lines x tasks; on 2.6.201 it was the busiest allocating frame of the app's own code. The
    // index is built once per board and read by every later ask on that board.
    //
    // Kept OUTSIDE the record, keyed by the Tasks list itself: a field would be copied by `with` (a board made from another
    // with new Tasks would read the old board's index) and would take part in the record's equality. A board never changes
    // its list (every change returns a new board with a new list), so the list is the board's identity here, and the
    // ConditionalWeakTable lets the index go when the list does.
    static readonly ConditionalWeakTable<IReadOnlyList<TaskItem>, IReadOnlyDictionary<string, TaskItem>> LiveTaskIndex = new();

    // Each session id's task as TaskOf picked it before: the open task with that session live on it, the latest joined
    // when there are several, and on a tie the first in the board's order (the stable OrderByDescending it replaces kept
    // the earlier one, so a later entry takes the slot only when it joined strictly later).
    static IReadOnlyDictionary<string, TaskItem> LiveTasksBySession(IReadOnlyList<TaskItem> tasks) =>
        tasks.Where(t => t.IsOpen)
            .SelectMany(t => t.Sessions.Where(s => s.IsLive && s.Id is not null).Select(s => (s.Id, Task: t, s.Joined)))
            .Aggregate(new Dictionary<string, (TaskItem Task, DateTimeOffset Joined)>(), (latest, entry) =>
            {
                if (!latest.TryGetValue(entry.Id, out var held) || entry.Joined > held.Joined)
                    latest[entry.Id] = (entry.Task, entry.Joined);
                return latest;
            })
            .ToDictionary(kv => kv.Key, kv => kv.Value.Task);

    /// <summary>
    /// The open task a session last worked on, live or ended: how a resumed session (Claude Code keeps its id) finds
    /// its task again after SessionEnd marked it ended (review focus 4 of plan Task 8). The latest joined wins.
    /// </summary>
    public Maybe<TaskItem> LastTaskOf(string sessionId) =>
        Tasks.Where(t => t.IsOpen)
            .SelectMany(t => t.Sessions.Where(s => s.Id == sessionId).Select(s => (Task: t, s.Joined)))
            .OrderByDescending(x => x.Joined)
            .Select(x => x.Task)
            .TryFirst();

    /// <summary>
    /// The open task whose entry for this session the poll would bring back live the moment `claude agents` lists the
    /// session again (<see cref="Reconcile"/>): the session's NEWEST entry on any task, ended, on a task still open, and
    /// ended by nothing that keeps it ended (the user's End, a move to another task, a /clear). None otherwise, and none
    /// while the session is live anywhere. RemoteControl.Prompted uses it to put a session that is plainly running (it just
    /// got a prompt) back on its task at once, instead of waiting for the next poll (Deskbar-reports #165).
    /// </summary>
    public Maybe<TaskItem> LapsedTaskOf(string sessionId) =>
        Tasks.SelectMany(t => t.Sessions.Where(s => s.Id == sessionId).Select(s => (Task: t, Session: s)))
            .OrderByDescending(x => x.Session.Joined)
            .TryFirst()
            .Where(x => x.Task.IsOpen && !x.Session.IsLive && !x.Session.EndedByUser && !x.Session.Moved && !x.Session.Replaced)
            .Map(x => x.Task);

    /// <summary>
    /// The workspace of the open task a session works on, found by the session's SHORT id (its first eight characters):
    /// a hidden session's process names only that (LaunchedBy.BackgroundSession), and a window it opens goes to this
    /// workspace (task e671709b). Live entries first, then the latest joined, as <see cref="TaskOf"/> and
    /// <see cref="LastTaskOf"/> pick; an ended entry still counts, because a running process is better evidence than a
    /// missed hook. None for a free task, a closed one, or a session on no task: the window then stays where it opened.
    /// </summary>
    public Maybe<Guid> WorkspaceOfSession(string shortId) =>
        shortId.Length == 0
            ? Maybe<Guid>.None
            : Tasks.Where(t => t.IsOpen)
                .SelectMany(t => t.Sessions.Where(s => s.Id.StartsWith(shortId, StringComparison.OrdinalIgnoreCase))
                    .Select(s => (Task: t, s.IsLive, s.Joined)))
                .OrderByDescending(x => x.IsLive)
                .ThenByDescending(x => x.Joined)
                .Select(x => x.Task.WorkspaceId)
                .TryFirst()
                .Bind(workspace => workspace);

    /// <summary>
    /// The task a session was on last, live or ended, when the user has closed it: what a RESUMED session's SessionStart
    /// reopens and joins (task 327e3cd0, RemoteControl.SessionStarted). None when the session's latest entry is on an open
    /// task (it joined another since, which LastTaskOf rejoins), and an entry /clear replaced does not count (Ruling 19).
    /// </summary>
    public Maybe<TaskItem> ClosedLastTaskOf(string sessionId) =>
        Tasks.SelectMany(t => t.Sessions.Where(s => s.Id == sessionId && !s.Replaced).Select(s => (Task: t, s.Joined)))
            .OrderByDescending(x => x.Joined)
            // Two joins in the same instant: the open task wins, since reopening is only for a session with nothing open.
            .ThenByDescending(x => x.Task.IsOpen)
            .Select(x => x.Task)
            .TryFirst()
            .Where(t => t.Status == TaskStatus.Closed);

    /// <summary>
    /// The closed task a session is still live on: Petre closed the task under it (closing ends no session). Its next
    /// prompt is told so, and that it can reopen it with `task join` if the prompt continues that work (task 327e3cd0) or
    /// start a new task for anything else; joining or creating ends its live entries on open tasks only, so this keeps
    /// answering, and TaskOf answers first once the session has an open task.
    /// </summary>
    public Maybe<TaskItem> ClosedTaskOf(string sessionId) =>
        Tasks.Where(t => t.Status == TaskStatus.Closed)
            .SelectMany(t => t.Sessions.Where(s => s.IsLive && s.Id == sessionId).Select(s => (Task: t, s.Joined)))
            .OrderByDescending(x => x.Joined)
            .Select(x => x.Task)
            .TryFirst();

    /// <summary>
    /// What a session starting on <paramref name="workspace"/> is offered to join, in the pile's order: the open
    /// tasks on that workspace that are assigned to Claude (Ruling 57; "Assign to Me" withdraws the offer, as the review asked: the
    /// assignee alone decides), plus the open Claude tasks on no workspace that are still Claude's. A note of Petre's that stays his
    /// is not offered, and neither are his notes on no workspace (errands; spec, "What a session is offered").
    ///
    /// A free subtask that is Claude's is offered too when its parent has had sessions (subtasks spec, after the builder
    /// check): a session that split a task on no workspace (`task subtask`) made it, and without this no session would
    /// ever be offered it.
    /// </summary>
    public IReadOnlyList<TaskItem> Offered(Maybe<Guid> workspace) =>
        // A subtask of a batch is never offered: its batch's session builds it, and no other may join it (TaskItem.Batch).
        Pile().Where(t => BatchOf(t.Id).HasNoValue).Where(t => t.WorkspaceId.HasValue
            ? workspace.HasValue && t.WorkspaceId.Value == workspace.Value && t.Assignee.IsClaude
            : t.Assignee.IsClaude && (t.IsClaudes || ParentOf(t).Map(p => p.IsClaudes).GetValueOrDefault(false))).ToArray();

    /// <summary>
    /// The open tasks in the order the bar shows them (Ruling 25): the pinned block first (<see cref="Pinned"/>: the
    /// questions, then the Done tasks), whatever their flags; then Covey's quadrants I, II, III and IV, each in its
    /// manual order (<see cref="Group"/>). Nothing here reads UpdatedAt, so a status line, a comment or a session ending
    /// cannot move a line. Closed tasks are left out.
    /// </summary>
    /// <param name="hollow">Whether a Done task's tick is the hollow ring (see <see cref="Pinned"/>); none keeps the pin order.</param>
    public IReadOnlyList<TaskItem> Pile(Func<TaskItem, bool>? hollow = null) =>
        Pinned(hollow).Concat(Enum.GetValues<Quadrant>().SelectMany(Group)).ToArray();

    /// <summary>
    /// The pinned "Waiting on you" block (task eefb986a, TaskStatusPinning): the tasks waiting on Petre's answer first,
    /// then the Done tasks waiting for him to close them, each part in its own order (<see cref="PinnedPart"/>: a new
    /// one on top, then where he drags it, task f41d7857). A question goes above a Done task because a session is
    /// stopped on it, while a Done task only waits for a look and a close.
    /// </summary>
    /// <param name="hollow">
    /// Whether a Done task's tick is drawn as the hollow ring, its change not running yet (task 8470d176,
    /// TaskDelivery.Shipping). Given, the Done part shows the full discs first and the rings after them (see
    /// <see cref="FullDiscsFirst"/>); none keeps the pin order alone.
    /// </param>
    public IReadOnlyList<TaskItem> Pinned(Func<TaskItem, bool>? hollow = null) =>
        PinnedPart(TaskStatus.WaitingOnYou).Concat(FullDiscsFirst(PinnedPart(TaskStatus.Done), hollow)).ToArray();

    // FULL DISCS FIRST, THEN HOLLOW RINGS (task a1debf34, 2026-11-26, Petre: "show full circles first, then hollow ones",
    // with a screenshot of the Done tasks under the questions, rings and discs mixed). A full disc is a change that runs
    // here, ready to try and close; a ring still waits on a merge or a deploy and needs nothing from him yet, so the ones
    // he can act on go on top. Whether a tick is a ring is a fact about the running build (TaskService.DeliveryOf), not
    // about the task, so the board does not know it and the caller that draws hands it in.
    //
    // OrderBy is a stable sort, so each half keeps the pin order (a new one on top, then where he drags it). The pins are
    // left as they are: a drag still places a task beside its neighbour in PinnedPart, and a task dragged across the line
    // between the halves keeps its new pin but is drawn back in its own half until its tick changes. A ring that fills
    // moves up into the discs at its pin's place among them.
    static IEnumerable<TaskItem> FullDiscsFirst(IReadOnlyList<TaskItem> done, Func<TaskItem, bool>? hollow) =>
        hollow is null ? done : done.OrderBy(hollow);

    /// <summary>
    /// One part of the pinned block in its order: the tasks of <paramref name="status"/> (Waiting on you, or Done),
    /// smallest <see cref="TaskItem.Pin"/> first, then the latest raised first (pins that tie: tasks made in code, a file
    /// from before pins), then the id, so the order is always the same. Snoozed ones are in it; each surface leaves them
    /// out as it leaves them out elsewhere. Any other status has no part and gives an empty list.
    /// </summary>
    public IReadOnlyList<TaskItem> PinnedPart(TaskStatus status) =>
        status.IsPinned()
            ? Tasks.Where(t => t.Status == status).OrderBy(t => t.Pin).ThenByDescending(t => t.Raised).ThenBy(t => t.Id).ToArray()
            : [];

    /// <summary>
    /// A task's 1-based place in its quadrant's order, as `task list` prints it and `task order &lt;n&gt;` takes it;
    /// none for a task waiting on Petre or Done (pinned above the quadrants, <see cref="Pinned"/>) or closed.
    /// </summary>
    public Maybe<int> PositionOf(Guid id) =>
        Tasks.TryFirst(t => t.Id == id)
            .Bind(task => Group(task.Quadrant).Select((t, i) => (t.Id, Position: i + 1)).TryFirst(x => x.Id == id))
            .Map(x => x.Position);

    /// <summary>
    /// Looks a task up by full id or by a unique prefix of at least four characters. An id no task has now leads to the
    /// task that took its place (<see cref="TaskItem.FormerIds"/>); a task's own id always wins over a former one.
    /// </summary>
    public Result<TaskItem> Find(string idOrPrefix) =>
        (idOrPrefix ?? "").Trim() is var text && text.Length >= MinPrefix
            ? Matching(t => Names(t.Id, text)) is { Count: > 0 } own ? Only(own, text)
                : Only(Matching(t => t.FormerIds.Any(id => Names(id, text))), text)
            : Result.Failure<TaskItem>(NoTask(text));

    /// <summary>
    /// The id a session's task goes by now, for an id a paired server still files the session under (HostedStarts.Rows):
    /// that id while a task has it, else the task that took its place with this session on it, else the id as given.
    /// </summary>
    public Guid NowCalled(Guid id, string? sessionId) =>
        Tasks.Any(t => t.Id == id) ? id
        : Tasks.TryFirst(t => t.FormerIds.Contains(id) && t.Sessions.Any(s => s.Id == sessionId)).Match(t => t.Id, () => id);

    IReadOnlyList<TaskItem> Matching(Func<TaskItem, bool> named) => Tasks.Where(named).ToArray();

    static bool Names(Guid id, string prefix) => id.ToString().StartsWith(prefix, StringComparison.OrdinalIgnoreCase);

    static Result<TaskItem> Only(IReadOnlyList<TaskItem> found, string text) =>
        found switch
        {
            [var only] => only,
            [] => Result.Failure<TaskItem>(NoTask(text)),
            _ => Result.Failure<TaskItem>($"'{text}' matches several tasks")
        };

    // --- helpers -----------------------------------------------------------------------------------

    static Result<string> CleanTitle(string title) =>
        string.IsNullOrWhiteSpace(title) ? Result.Failure<string>("A task needs a title") : title.Trim();

    static Result<string> CleanText(string text, string refusal) =>
        string.IsNullOrWhiteSpace(text) ? Result.Failure<string>(refusal) : text;

    static string NoTask(string id) => $"{NoTaskText} {id}";

    // The start of every "no such task" refusal. Public so a caller that only sees the refusal's text, the task link
    // client reading the pipe's reply (TaskLinkCommandLine), can tell "this board has no such task" from other refusals.
    public const string NoTaskText = "No task with id";

    static bool LiveOn(TaskItem task, string sessionId) => task.Sessions.Any(s => s.Id == sessionId && s.IsLive);

    static TaskItem NewTask(Guid id, string title, Maybe<Guid> workspace, TaskStatus status, IReadOnlyList<TaskSession> sessions, DateTimeOffset now) =>
        new(id, title, workspace, status, "", Maybe<string>.None, now, now, now, sessions, Array.Empty<TaskComment>());

    /// <summary>
    /// The session in place of one with the same id, or added at the end. In place of one, it keeps when the session first
    /// joined (TaskSession.FirstJoined, task b0fd7957) whenever the new entry joins later than that.
    /// </summary>
    static IReadOnlyList<TaskSession> WithSession(IReadOnlyList<TaskSession> sessions, TaskSession session) =>
        sessions.Any(s => s.Id == session.Id)
            ? sessions.Select(s => s.Id == session.Id ? Rejoined(s, session) : s).ToArray()
            : sessions.Append(session).ToArray();

    /// It keeps the turn the Stop button ended too (TaskSession.StoppedTurn, task e58a63c4), unless the new entry names one:
    /// every resume rejoins through the SessionStart hook with a fresh entry, and the transcript still ends on that stopped
    /// prompt, so dropping it here would have the NEXT resume (a reboot's) read the turn as cut off and say "continue".
    /// Keeping it is safe once the session moves on, because the cut-off rule compares it with the last turn only.
    static TaskSession Rejoined(TaskSession had, TaskSession session) =>
        (had.FirstJoined.GetValueOrDefault(had.Joined) is var first && first < session.Joined
            ? session with { FirstJoined = first }
            : session) with { StoppedTurn = session.StoppedTurn.Or(had.StoppedTurn), Host = session.Host.Or(had.Host) };

    /// <summary>
    /// Done, with Raised stamped and on top of the pinned block's Done tasks (task f41d7857) when it was not Done before;
    /// an already Done task keeps its stamp and its place.
    /// </summary>
    TaskItem BecameDone(TaskItem task, DateTimeOffset now) =>
        task.Status == TaskStatus.Done ? task
        // Done again: whatever his message reopened is finished (TaskItem.ReopenedByReply).
        : task with { Status = TaskStatus.Done, Raised = now, Pin = TopPin(TaskStatus.Done, task.Id), ReopenedByReply = Maybe<DateTimeOffset>.None };

    Result<TaskItem> Lookup(Guid id) =>
        Tasks.TryFirst(t => t.Id == id).ToResult(NoTask(id.ToString()));

    static TaskItem WithFlags(TaskItem task, Quadrant quadrant) =>
        task with { Important = quadrant.IsImportant(), Urgent = quadrant.IsUrgent() };

    /// <summary>
    /// The rank that puts a task on top of <paramref name="quadrant"/>'s order: one above the highest of the others
    /// there (<paramref name="except"/> is the task being placed, so it is not its own neighbour), or 0 in an empty
    /// quadrant.
    /// </summary>
    double TopRank(Quadrant quadrant, Guid except) =>
        Group(quadrant).Where(t => t.Id != except).Select(t => t.Rank).DefaultIfEmpty(1).Min() - 1;

    /// <summary>
    /// The pin that puts a task on top of the pinned block's part for <paramref name="status"/> (the questions, or the
    /// Done tasks): one above the smallest of the other pins there (<paramref name="except"/> is the task joining it), or
    /// 0 in an empty part.
    /// </summary>
    double TopPin(TaskStatus status, Guid except) =>
        PinnedPart(status).Where(t => t.Id != except).Select(t => t.Pin).DefaultIfEmpty(1).Min() - 1;

    /// <summary>
    /// The pin that puts a task at the bottom of the pinned block's part for <paramref name="status"/>: one below the
    /// largest of the other pins there, or 0 in an empty part (task e7c8fe57, RepliedDown).
    /// </summary>
    double BottomPin(TaskStatus status, Guid except) =>
        PinnedPart(status).Where(t => t.Id != except).Select(t => t.Pin).DefaultIfEmpty(-1).Max() + 1;

    /// <summary>A closed task coming back goes to the top of its quadrant (Ruling 25); an open one keeps its place.</summary>
    TaskItem OnTopIfClosed(TaskItem task) => task.IsOpen ? task : task with { Rank = TopRank(task.Quadrant, task.Id) };

    /// <summary>
    /// Where <paramref name="place"/> puts <paramref name="task"/> among the other tasks of <paramref name="quadrant"/>:
    /// an index into that order with the task itself left out. Placing a task beside itself is its own place.
    /// </summary>
    Result<int> IndexFor(TaskItem task, Quadrant quadrant, TaskPlace place) =>
        IndexIn(Group(quadrant), task, place, $"quadrant {quadrant.Numeral()}'s order");

    /// <summary>
    /// Where <paramref name="place"/> puts <paramref name="task"/> in <paramref name="order"/> (a quadrant's, or the
    /// Waiting on you block's), named <paramref name="what"/> in a refusal: an index with the task itself left out.
    /// </summary>
    static Result<int> IndexIn(IReadOnlyList<TaskItem> order, TaskItem task, TaskPlace place, string what)
    {
        var others = order.Where(t => t.Id != task.Id).Select(t => t.Id).ToList();
        var own = order.Select(t => t.Id).ToList().IndexOf(task.Id);
        Result<int> Beside(Guid neighbour, int after) =>
            neighbour == task.Id && own >= 0 ? own
            : others.IndexOf(neighbour) is var i and >= 0 ? i + after
            : Result.Failure<int>($"Task {neighbour} is not in {what}");
        return place switch
        {
            TaskPlace.TopPlace => 0,
            TaskPlace.EndPlace => others.Count,
            TaskPlace.AtPlace at => Math.Clamp(at.Position - 1, 0, others.Count),
            TaskPlace.BeforePlace before => Beside(before.Task, 0),
            TaskPlace.AfterPlace after => Beside(after.Task, 1),
            _ => Result.Failure<int>("Unknown place"),
        };
    }

    /// <summary>
    /// The task at <paramref name="index"/> of <paramref name="quadrant"/>'s order, with that quadrant's flags. Takes
    /// the middle of the new neighbours' ranks (one past the end neighbour at either end), so nothing else changes.
    /// When that middle is not strictly between them (doubles run out after some fifty halvings of one gap, or two
    /// ranks were equal), the quadrant is numbered 0, 1, 2 ... afresh in its new order, stamping each task whose rank
    /// moved. A task left where it already was returns this same board.
    /// </summary>
    TaskBoard Placed(TaskItem task, Quadrant quadrant, int index, DateTimeOffset now)
    {
        var group = Group(quadrant);
        if (task.Quadrant == quadrant && group.Select(t => t.Id).ToList().IndexOf(task.Id) == index) return this;
        var others = group.Where(t => t.Id != task.Id).ToArray();
        return Reordered(others, index, WithFlags(task, quadrant) with { UpdatedAt = now }, t => t.Rank, (t, rank) => t with { Rank = rank }, now);
    }

    /// <summary>
    /// The pinned task at <paramref name="index"/> of its part of the pinned block, by its pin, as <see cref="Placed"/>
    /// does it by rank (task f41d7857). A task left where it already was returns this same board.
    /// </summary>
    TaskBoard Repinned(TaskItem task, int index, DateTimeOffset now)
    {
        var block = PinnedPart(task.Status);
        if (block.Select(t => t.Id).ToList().IndexOf(task.Id) == index) return this;
        var others = block.Where(t => t.Id != task.Id).ToArray();
        return Reordered(others, index, task with { UpdatedAt = now }, t => t.Pin, (t, pin) => t with { Pin = pin }, now);
    }

    /// <summary>
    /// <paramref name="moved"/> at <paramref name="index"/> among <paramref name="others"/>, an order kept by one number
    /// on each task (<paramref name="key"/>, written back by <paramref name="with"/>: a quadrant's ranks, the pinned
    /// block's pins). It takes the middle of its new neighbours' numbers (one past the end neighbour at either end), so
    /// nothing else changes. When that middle is not strictly between them (doubles run out after some fifty halvings
    /// of one gap, or two numbers were equal), the order is numbered 0, 1, 2 ... afresh, stamping each task whose
    /// number moved.
    /// </summary>
    TaskBoard Reordered(IReadOnlyList<TaskItem> others, int index, TaskItem moved, Func<TaskItem, double> key,
        Func<TaskItem, double, TaskItem> with, DateTimeOffset now)
    {
        double? above = index > 0 ? key(others[index - 1]) : null;
        double? below = index < others.Count ? key(others[index]) : null;
        var middle = (above, below) switch
        {
            ({ } a, { } b) => (a + b) / 2,
            ({ } a, null) => a + 1,
            (null, { } b) => b - 1,
            _ => key(moved),
        };
        var fits = (above is not { } lo || lo < middle) && (below is not { } hi || middle < hi);
        if (fits) return Replaced(with(moved, middle));

        var numbers = others.Take(index).Append(moved).Concat(others.Skip(index))
            .Select((t, i) => (t.Id, Number: (double)i))
            .ToDictionary(x => x.Id, x => x.Number);
        return new TaskBoard(Tasks.Select(t =>
            t.Id == moved.Id ? with(moved, numbers[t.Id])
            : numbers.TryGetValue(t.Id, out var renumbered) && renumbered != key(t) ? with(t, renumbered) with { UpdatedAt = now }
            : t).ToArray());
    }

    /// <summary>
    /// Ends the session's live entry on every open task but <paramref name="except"/>, stamping those tasks. Closed
    /// tasks are left alone: SessionEnded still closes the entry there when the session really ends.
    /// An ADOPTED task (<see cref="TaskItem.Adopted"/>) that this session was all of, with no comment on it, is deleted
    /// instead (Ruling 11): Deskbar made it for a session that had no task yet, the session has now joined its own, and
    /// what is left would be an empty duplicate line. Anything added to it (another session, a comment) keeps it, and so
    /// does any edit only Petre makes (Ruling 11b): Rename, MoveTo, SetFlag, SetGoal, SetStatus, Assign, Describe, his own
    /// Comment, EditComment and his SettleComment clear the mark for good. A drag within the order (Place) does not; it
    /// says nothing about wanting the task. A session settling its own comment does not either.
    /// </summary>
    TaskBoard WithoutSessionElsewhere(string sessionId, Guid except, DateTimeOffset now) =>
        new(Tasks
            // Final review, finding 1: an adopted task that has subtasks stays. A subtask is something added to it, and
            // dropping the parent would leave its subtasks naming nothing and lose the context they are briefed from.
            .Where(t => !GoesWith(t, sessionId, except))
            // The placeholder's id leads to the task its session joined (TaskItem.FormerIds). Create adds them itself: its
            // task is not on the board yet here.
            .Select(t => t.Id == except && IdsLeftBy(sessionId, except) is { Count: > 0 } left
                ? t with { FormerIds = left.Concat(t.FormerIds).Where(id => id != t.Id).Distinct().ToArray() }
                : t)
            .Select(t => t.Id != except && t.IsOpen && LiveOn(t, sessionId)
                ? t with
                {
                    // Marked moved too (TaskSession.MovedAt, Deskbar task 7aeaa377): the session works on, on the task it
                    // joined, so this task's pickers pass it over and its page shows it only up to now.
                    Sessions = t.Sessions.Select(s => s.Id == sessionId && s.IsLive ? s with { Ended = now, MovedAt = now } : s).ToArray(),
                    UpdatedAt = now,
                }
                : t).ToArray());

    /// <summary>
    /// The board with every entry that a session LEFT FOR ANOTHER TASK before <see cref="TaskSession.MovedAt"/> existed
    /// marked moved (Deskbar task 7aeaa377), for the store's load. An entry counts when it is on an open task (the tasks
    /// <see cref="WithoutSessionElsewhere"/> marks), has ended, carries no other end mark (moved, /clear, the user's End),
    /// and the same session has a LATER join on another task: joining another task is the only way an entry is ended
    /// while its session goes on, and a later rejoin here would have restamped this entry's Joined past the other one.
    /// It is marked moved at the moment it ended. Nothing else changes, UpdatedAt included, so a load is not an edit.
    /// </summary>
    public TaskBoard WithMovesMarked() =>
        Tasks.SelectMany(t => t.Sessions.Select(s => (Task: t.Id, s.Id, s.Joined))).ToArray() is var joins
            ? new TaskBoard(Tasks.Select(t => t.IsOpen && t.Sessions.Any(s => LeftForLater(s, t.Id, joins))
                ? t with { Sessions = t.Sessions.Select(s => LeftForLater(s, t.Id, joins) ? s with { MovedAt = s.Ended } : s).ToArray() }
                : t).ToArray())
            : this;

    // An ended entry, with no end mark of its own, whose session joined another task after it joined this one.
    static bool LeftForLater(TaskSession session, Guid task, IReadOnlyList<(Guid Task, string Id, DateTimeOffset Joined)> joins) =>
        session is { IsLive: false, Moved: false, Replaced: false, EndedByUser: false }
        && joins.Any(j => j.Id == session.Id && j.Task != task && j.Joined > session.Joined);

    // WHERE A SESSION THAT LEFT A TASK WENT (Deskbar task 3dba7cb0). On 2026-12-07 the plan task's page said only "This session
    // moved on to another task" under eleven comments of Petre's, with no reply and no hint where one was: the session
    // (0c2a2109) had answered them on its own task, "Claude sessions on the server", and nothing came back to the page he
    // wrote on. So the page and the thread name and link the task the session works on now. These two lookups say which.

    /// <summary>
    /// The task a session went to after it left <paramref name="taskId"/> (<see cref="TaskSession.MovedAt"/>): of the other
    /// tasks that session joined AFTER it joined this one, the one it joined last, so a session that moved on twice is
    /// found where it is now. None when its entry here did not move, or the task it went to is no longer on the board.
    /// </summary>
    public Maybe<TaskItem> MovedTo(Guid taskId, string sessionId) =>
        Tasks.TryFirst(t => t.Id == taskId)
            .Bind(task => task.Sessions.Where(s => s.Id == sessionId && s.Moved).OrderByDescending(s => s.Joined).TryFirst())
            // A HANDED-OVER join counts too (TaskBoard.HandOver, task dc117467): a session that joined a task another live
            // session holds is kept in HandedOver, not Sessions, with Joined = the hand-over, and its entry here is still
            // marked moved (review of the branch, finding 1).
            .Bind(left => Tasks.Where(t => t.Id != taskId)
                .SelectMany(t => t.Sessions.Concat(t.HandedOver).Where(s => s.Id == sessionId && s.Joined > left.Joined).Select(s => (Task: t, s.Joined)))
                .OrderByDescending(x => x.Joined).TryFirst()
                .Map(x => x.Task));

    /// <summary>
    /// Where the task's LATEST session went, when that session left it for another task (<see cref="MovedTo"/>): what a
    /// comment or a Reevaluate press on a task with no session of its own left says (CommentWaker). None when the task's
    /// newest entry (a /clear's replaced one aside) is still its own, so a task that has had a session of its own since
    /// the move is never told its session moved on.
    /// </summary>
    public Maybe<TaskItem> MovedOnTo(Guid taskId) =>
        Tasks.TryFirst(t => t.Id == taskId)
            .Bind(task => task.Sessions.Where(s => !s.Replaced).OrderByDescending(s => s.Joined).TryFirst())
            .Bind(latest => latest.Moved ? MovedTo(taskId, latest.Id) : Maybe<TaskItem>.None);

    // Whether the session's move to `except` deletes this task: the placeholder Deskbar made for it (WithoutSessionElsewhere).
    bool GoesWith(TaskItem task, string sessionId, Guid except) =>
        task.Id != except && task.IsOpen && LiveOn(task, sessionId) && OnlyAdoptedFor(task, sessionId) && !Tasks.Any(c => c.ParentId == task.Id);

    // The ids that would name nothing once the session is on `except`: those placeholders' own and the ones they replaced.
    IReadOnlyList<Guid> IdsLeftBy(string sessionId, Guid except) =>
        Tasks.Where(t => GoesWith(t, sessionId, except)).SelectMany(t => t.FormerIds.Prepend(t.Id)).Distinct().ToArray();

    /// <summary>
    /// The task as the one that took a deleted task's place for its session (TaskService.Delete): the deleted id, and the
    /// ids that task had before, lead to it, and it carries the seal the session was briefed with.
    /// </summary>
    public (TaskBoard Board, TaskItem Task) InPlaceOf(TaskItem task, TaskItem deleted)
    {
        var heir = task with
        {
            FormerIds = task.FormerIds.Concat(deleted.FormerIds.Prepend(deleted.Id)).Distinct().ToArray(),
            SealId = deleted.SealedAs,
        };
        return (Replaced(heir), heir);
    }

    // The task holds nothing but this session: adopted for it, no other session, no comment.
    static bool OnlyAdoptedFor(TaskItem task, string sessionId) =>
        task.Adopted && task.Sessions.All(s => s.Id == sessionId) && task.Comments.Count == 0;

    (TaskBoard Board, TaskItem Task) WithAppended(TaskItem task) => (new TaskBoard(Tasks.Append(task).ToArray()), task);

    // Both ways a task changes end in TaskItem.WithSetAsideNotesFolded (task aa42794f): a "Set aside while Claude works
    // on your reply" line folds the moment its task no longer holds a set-aside question, whichever change cleared it
    // (Restored, Answered, SettleQuestion, an ask of a different question, done, a close, an assign).
    // Both also end in WithSubtasksWoken (task 66c04c3c): a parent whose snooze ended takes the subtasks that slept with it.
    TaskBoard Replaced(TaskItem updated) =>
        Tasks.FirstOrDefault(t => t.Id == updated.Id) is { } was
            ? new TaskBoard(Tasks.Select(t => t.Id == updated.Id ? Woken(t, OptionsKept(updated).WithSetAsideNotesFolded()) : t).ToArray()).WithSubtasksWoken(was)
            : new TaskBoard(Tasks.ToArray());

    Result<TaskBoard> Change(Guid id, Func<TaskItem, TaskItem> change) =>
        Tasks.FirstOrDefault(t => t.Id == id) is { } was
            ? new TaskBoard(Tasks.Select(t => t.Id == id ? Woken(t, OptionsKept(Unmarked(t, change(t))).WithSetAsideNotesFolded()) : t).ToArray()).WithSubtasksWoken(was)
            : Result.Failure<TaskBoard>(NoTask(id.ToString()));

    // THE ANSWER OPTIONS LIVE AS LONG AS THEIR QUESTION (TaskItem.QuestionOptions), and this is the one place that says so:
    // both ways a task changes end here, so whichever change takes the question (answered, settled by a merge, set aside
    // by the user's reply, done, a close, a status set by hand, an undo of a close) takes the options with it, and no
    // change has to remember them. Only Ask sets them, together with the question, so a new question never inherits the
    // last one's. A task without options comes back as this same instance.
    static TaskItem OptionsKept(TaskItem task) =>
        HandOverKept(task.Question.HasNoValue && task.QuestionOptions.Count > 0 ? task with { QuestionOptions = [] } : task);

    // THE DEPLOY HAND-OVER MARK (TaskItem.QuestionIsDeploy, task a87891ca) lives as long as its question, here for the
    // same reason as the options above, with one difference: it survives the question being SET ASIDE (RepliedTasks),
    // because the set-aside question comes back as it was (Restored), still a hand-over. Only a task with neither a
    // question nor a set-aside one drops it. A task without the mark comes back as this same instance.
    static TaskItem HandOverKept(TaskItem task) =>
        task.QuestionIsDeploy && task.Question.HasNoValue && task.QuestionSetAside.HasNoValue ? task with { QuestionIsDeploy = false } : task;

    // The handed-back mark (StalledTasks) means "Deskbar gave this to Petre because it went quiet". Once anything else
    // moves the assignee or the status (an ask, done, close, a status by hand, a session joining), that is no longer why
    // the task is where it is, so the mark goes. A status line or a comment moves neither and keeps it. HandBack and
    // TakeBack do not come through here: they set the mark themselves.
    //
    // The same for a question Deskbar set aside (TaskItem.QuestionSetAside, task 8bd18246): it belongs to the In progress
    // stretch while the session works after Petre's reply. An ask, done, a status by hand or a close moves the task on, and
    // the old question no longer stands for anything, so it goes.
    //
    // A status line that says no session could be reached (HandBack's `unreached`, Deskbar task a72cc5e5) goes with the
    // mark, the old line coming back (StalledTasks.WithoutUnreached), unless the change wrote a line of its own: a session
    // that joined, an ask or done has reached the task, so the line would no longer be true.
    static TaskItem Unmarked(TaskItem was, TaskItem now) =>
        ThreadsHeardClosed(was, FinishedCloseKept(Unduplicated(SetAsideKept(now.HandedBack.HasValue && (now.Assignee != was.Assignee || now.Status != was.Status)
            ? now with
            {
                HandedBack = Maybe<DateTimeOffset>.None, HandBackAsked = false,
                StatusLine = now.StatusLine == was.StatusLine ? StalledTasks.WithoutUnreached(now.StatusLine) : now.StatusLine,
            }
            : now))));

    // A task that closes goes on hearing its threads (TaskIssue.HeardClosed, Deskbar task b33b9d9f). Set here, where every
    // close passes (Close, a subtask closed with its parent, a duplicate), so no way of closing forgets it.
    static TaskItem ThreadsHeardClosed(TaskItem was, TaskItem now) =>
        was.IsOpen && !now.IsOpen && now.Issues.Any(i => !i.HeardClosed)
            ? now with { Issues = now.Issues.Select(i => i with { HeardClosed = true }).ToArray() }
            : now;

    // "Close when finished" (TaskItem.CloseWhenFinished, Deskbar task 4283d685) belongs to an open task: once a change
    // closes the task, by the finished turn or by hand, the mark goes, so a reopen or an undo never brings back a task
    // that is still hidden.
    static TaskItem FinishedCloseKept(TaskItem task) =>
        task.CloseWhenFinished && !task.IsOpen ? task with { CloseWhenFinished = false } : task;

    static TaskItem SetAsideKept(TaskItem task) =>
        task.QuestionSetAside.HasValue && (task.Status != TaskStatus.InProgress || !task.IsOpen)
            ? task with { QuestionSetAside = Maybe<string>.None }
            : task;

    // The duplicate link (task links spec) goes the same way for its own reason: it is a kind of close, so once a change
    // leaves the task open again (Reopen, UndoClose, a status by hand, a session joining), it was not a duplicate after all.
    static TaskItem Unduplicated(TaskItem task) =>
        task.IsOpen && task.DuplicateOf.HasValue ? task with { DuplicateOf = Maybe<Guid>.None } : task;

    /// <summary><see cref="Change"/> for the changes a closed task refuses (see the header).</summary>
    Result<TaskBoard> ChangeOpen(Guid id, Func<TaskItem, TaskItem> change) =>
        Tasks.FirstOrDefault(t => t.Id == id) is { IsOpen: false }
            ? Result.Failure<TaskBoard>(TaskIsClosed)
            : Change(id, change);
}
