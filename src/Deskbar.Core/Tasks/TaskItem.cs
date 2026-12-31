using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// The task data model. Design and reasoning: docs/superpowers/specs/2026-11-22-tasks-board-design.md, sections
// "What Petre decided" and "Calls made after the builder check". This replaced the timer model of
// 2026-11-19-tasks-in-the-bar-design.md: there are no timers, no countdown and no due state any more. A task is a
// line in one list of what is happening, Petre's notes and Claude sessions' work alike.
//
// Everything here is an immutable record; TaskBoard holds the rules that change them.

/// <summary>
/// Where a task stands. Shown as "Backlog", "In progress", "Waiting on you", "Done" and "Closed".
/// <list type="bullet">
/// <item>Backlog: not started. Petre's notes start here.</item>
/// <item>InProgress: a Claude session has joined it.</item>
/// <item>WaitingOnYou: a session asked Petre something; his next message to that session moves it back.</item>
/// <item>Done: Claude finished it; it stays in the list until Petre closes it.</item>
/// <item>Closed: Petre closed it. Only Petre closes; closed tasks leave the lists but stay readable.</item>
/// </list>
/// <item>WaitingOnOthers: the task's own side is finished and a colleague has the next move on a GitHub thread on it
/// (Deskbar-reports #137). Out of view until they answer; see the comment below.</item>
/// Backlog is first on purpose: it is the enum's default, so a missing status in a file reads as Backlog.
/// </summary>
// WAITING ON OTHERS (Deskbar task 99d102ec, Deskbar-reports #137; mockup
// docs/superpowers/mockups/2026-12-18-waiting-on-others.html, the owner's pick B). A session answered a colleague's issue:
// its own work is finished, but the colleague still has to confirm or close the thread and may come back with more. Done
// read as "nothing left" and sat in Needs you asking him to close it; In progress read as "Claude is still working". This
// status says the ball is in their court:
//   * set by the session's `task waiting` (or by hand) only while the task has an open thread with someone at its other
//     end (TaskItem.IsWithOthers' sides), TaskBoard.WaitOnOthers;
//   * OUT OF VIEW LIKE A SNOOZE (TaskItem.IsOutOfView): no tab but All shows it, in a "Waiting on others" section at the
//     bottom of each workspace, right above Snoozed, and its own status chip lists it;
//   * the other side's comment puts it back to In progress (TaskBoard.OthersAnswered) and the issue watch's usual nudge
//     wakes the session; the thread closing makes it Done without waking anyone (TaskService.IssueLooked); his own comment
//     takes it back to work as it does a Done task (TaskBoard.ResumedByReply); a session joining it (a resume) makes it
//     In progress, as it does a Done task;
//   * finished on this side (IsSettled): no keep-warm rounds, no resume after a restart, its idle session may be stopped,
//     and closing it needs no "not finished" confirmation. A parent still waits for it, since the colleague may come back
//     with more work.
// Appended last, so no stored or traced number of the others moves (the store writes names anyway).
public enum TaskStatus { Backlog, InProgress, WaitingOnYou, Done, Closed, WaitingOnOthers }

// DONE WAITS ON PETRE TOO (task eefb986a, 2026-11-25, Petre: "tasks marked as done should be in the waiting on me
// section"). A Done task is finished work that sits until he closes it, so it is his next move just as a question is.
// Both statuses are pinned above Covey's quadrants, in the one block the bar and the tasks panel caption "Waiting on
// you": the questions first, then the Done tasks (TaskBoard.Pinned), each part a new one on top and otherwise in the
// order Petre drags it to (TaskItem.Pin; task f41d7857). A pinned task is out of its quadrant's manual order
// (TaskBoard.Group), so it keeps its Rank untouched and comes back to the same place in its quadrant when it goes back
// to In progress.

/// <summary>Which statuses are pinned above the quadrants, in the "Waiting on you" block (see the comment above).</summary>
public static class TaskStatusPinning
{
    /// <summary>Waiting on you and Done: the statuses that wait on Petre and sit in the pinned block on top.</summary>
    public static bool IsPinned(this TaskStatus status) => status is TaskStatus.WaitingOnYou or TaskStatus.Done;

    /// <summary>
    /// Whether nothing is left for Claude to do on the task now: Done, or Waiting on others (Deskbar-reports #137), whose
    /// own side is finished until the other side answers. The rules that only ask whether a session still has work (keep
    /// warm, the keeper's stop, "Claude is at work", the close's "not finished" check) ask this instead of Done alone.
    /// </summary>
    public static bool IsSettled(this TaskStatus status) => status is TaskStatus.Done or TaskStatus.WaitingOnOthers;
}

/// <summary>
/// A Claude Code session that has worked on a task: its session id, the folder it runs in (how its VS Code window is
/// found) and when it joined. <see cref="Ended"/> is set when the session ends; the task stays open regardless.
/// </summary>
public sealed record TaskSession(string Id, string Folder, DateTimeOffset Joined, Maybe<DateTimeOffset> Ended)
{
    public bool IsLive => Ended.HasNoValue;

    /// <summary>
    /// When the session first joined this task, kept when it rejoins (task b0fd7957): a rejoin replaces the entry and
    /// restamps <see cref="Joined"/>, and the task's cost needs both moments, or the calls it made on the task before
    /// joining another task in between would count for that other task (TaskCost.cs, "which calls are the task's"). None
    /// while the session has joined the task only once, so Joined says it. Set only by TaskBoard.WithSession.
    /// </summary>
    public Maybe<DateTimeOffset> FirstJoined { get; init; }

    /// <summary>
    /// When Petre ran /clear in this session (its SessionEnd hook said reason "clear"; Ruling 19 of the
    /// tasks-open-claude-sessions build). /clear starts a fresh conversation in the same window, so this one is over
    /// for good: SessionKeeper never resumes it, and a session that starts with source "clear" in the same folder
    /// within TaskBoard.ClearedWithin of this moment takes its place on the task. Whether /clear keeps the session id
    /// was not measured; if it does, that session's own SessionStart rejoins it as a fresh entry, which drops the mark.
    /// An init property like TaskItem's flags, so no constructor call has to say it; absent in a file means none.
    /// </summary>
    public Maybe<DateTimeOffset> ReplacedAt { get; init; }

    /// <summary>Whether /clear replaced this session (<see cref="ReplacedAt"/>).</summary>
    public bool Replaced => ReplacedAt.HasValue;

    /// <summary>
    /// The turn Petre last stopped with Deskbar's Stop button (task e58a63c4): the transcript id ("uuid") of the
    /// session's last user or assistant entry right after `claude stop` ended it (ClaudeTranscript.LastTurnId). While that
    /// entry is still the transcript's last, the turn counts as finished rather than cut off
    /// (ClaudeTranscript.WasCutOff with stopped turns), so no resume tells the session to carry on with the work he
    /// stopped: not the one right after the stop, and not the keeper's after a reboot, which is why it is kept in the
    /// file rather than in memory. Absent in a file means none. Set only by TaskBoard.TurnStopped.
    /// </summary>
    public Maybe<string> StoppedTurn { get; init; }

    /// <summary>
    /// When the user ended this session with End or End all sessions (Deskbar-reports #32: a task that went rogue on a
    /// colleague's machine collected eight sessions nothing could clear). Set only by TaskBoard.EndedByUser, together with
    /// <see cref="Ended"/>. While it is set nothing brings the session back on its own: the keeper does not resume it, a
    /// comment does not wake it (CommentWake), the poll does not revive it should Claude Code still list it, and keep-warm
    /// leaves it be. Opening it is the user's way back: the resume's SessionStart hook rejoins the task with a fresh
    /// entry, which carries no mark (TaskBoard.Rejoined). Absent in a file means none.
    /// </summary>
    public Maybe<DateTimeOffset> EndedByUserAt { get; init; }

    /// <summary>Whether the user ended this session (<see cref="EndedByUserAt"/>).</summary>
    public bool EndedByUser => EndedByUserAt.HasValue;

    /// <summary>
    /// When the session JOINED ANOTHER TASK and so left this one (Deskbar task 7aeaa377). Set only by
    /// TaskBoard.WithoutSessionElsewhere, together with <see cref="Ended"/>, and on load for an entry saved before the
    /// mark existed (TaskBoard.WithMovesMarked). The session goes on working, just not here: on 2026-12-02 a session
    /// joined the task "Plan: run Claude sessions on an always-on server" by mistake, rejoined its own task two minutes
    /// later and spent the day on ecom-briefs, and the plan task's page went on showing all of that ecom-briefs chat, took
    /// seven usage-reserve stops for it and offered to wake it with a comment. So a moved entry is the task's history, no
    /// longer its session: nothing picks it to resume, stop, keep warm, wake or open (each picker skips it as it skips
    /// <see cref="Replaced"/>), and the page's chat shows it only up to this moment (ClaudeChatSource.Choose). A rejoin
    /// replaces the entry with a fresh one (TaskBoard.Rejoined), which carries no mark. Absent in a file means none.
    /// </summary>
    public Maybe<DateTimeOffset> MovedAt { get; init; }

    /// <summary>Whether the session left this task for another one (<see cref="MovedAt"/>).</summary>
    public bool Moved => MovedAt.HasValue;

    /// <summary>
    /// The paired server's id when the session runs there, not on this PC (remote sessions step 3, plan
    /// docs/superpowers/plans/2026-12-10-remote-sessions-step3.md, PR C; HostedStarts in the app). Such a session is never
    /// in this PC's `claude agents` list, so every local sweep leaves it alone (<see cref="Hosted"/>): it is not ended for
    /// being unlisted, resumed, woken, asked about, kept warm, ended, stopped or attached to here; only a row from the
    /// server ends it. Absent in a file means this PC.
    /// </summary>
    public Maybe<Guid> Host { get; init; }

    /// <summary>Whether the session runs on the paired server (<see cref="Host"/>).</summary>
    public bool Hosted => Host.HasValue;
}

/// <summary>
/// One entry of a task's <see cref="TaskItem.StatusLog"/>: the task went from <see cref="From"/> to <see cref="To"/> at
/// <see cref="At"/>. Both ends are kept because a log that starts in the middle of a task's life (every task made before
/// logging began) has to say whether its first entry left an open status or a finished one: Done to Closed means the
/// task was already finished before the log saw it (TaskStats.FinishedAt).
/// </summary>
public sealed record StatusChange(DateTimeOffset At, TaskStatus From, TaskStatus To)
{
    // WHO AND WHY (Deskbar task 7cbffc3d; Petre: "why did this task close? did I? ... it should be recorded and shown on the
    // task"). Init properties, like the task's own flags, so an entry logged before they existed reads with none of them:
    // the chat line and `task show` then say what changed and when, and leave who out rather than guess.

    /// <summary>Who moved the status (TaskService's cause in effect at the change), or none when nothing named one.</summary>
    public Maybe<StatusActor> By { get; init; }

    /// <summary>The Claude session that did it, for <see cref="StatusActor.Claude"/>; none for anyone else.</summary>
    public Maybe<string> Session { get; init; }

    /// <summary>
    /// Why, as markdown that reads after the change's words ("as a duplicate of [title](link)", "when its session was
    /// resumed"), or none. Worked out from the change itself where it shows one (TaskService.ReasonOf), else the cause's.
    /// </summary>
    public Maybe<string> Why { get; init; }
}

/// <summary>Who moved a task's status (<see cref="StatusChange.By"/>).</summary>
public enum StatusActor
{
    /// <summary>The user, by a click or a key in Deskbar's own windows.</summary>
    You,
    /// <summary>A Claude session, by its own `task ... --session` form or its hooks.</summary>
    Claude,
    /// <summary>The manager session.</summary>
    Manager,
    /// <summary>
    /// A `deskbar task ...` command by id, without --session: the user at a terminal, a script, or a session acting on a
    /// task that is not its own. The pipe cannot tell these apart, so the line says "a command" rather than guess.
    /// </summary>
    Command,
    /// <summary>Deskbar's own rules: a session that ended, a snooze that ran out, a deploy check that matched.</summary>
    Deskbar,
}

/// <summary>
/// What TaskService stamps on every status change made while it is in effect (TaskService.Because): who, the session when
/// it is a Claude session's, and a reason when the caller knows one.
/// </summary>
public sealed record StatusCause(StatusActor By)
{
    public Maybe<string> Session { get; init; }
    public Maybe<string> Why { get; init; }
}

/// <summary>
/// One entry of a task's <see cref="TaskItem.Deployed"/> (task 8470d176, phase 2): the pull request whose
/// <see cref="PullRequestLink.Key"/> is <see cref="Key"/> was reported running where it is deployed, at
/// <see cref="At"/>, with <see cref="Note"/> saying how that was seen ("2026.11.25.39-3749d21 in the portal logs", or
/// "Marked deployed by hand"). Deskbar cannot see another app's deployment, so this record is the only way a Done task
/// in another repository gets its full tick (RunningChanges).
/// </summary>
public sealed record DeployedPullRequest(string Key, DateTimeOffset At, string Note);

/// <summary>
/// A task's <see cref="TaskItem.DeployUnknown"/> (task 485ba96b): at <see cref="At"/> its session said it cannot tell
/// whether the change was deployed, and <see cref="Reason"/> says what it has no access to ("no access to the Portainer
/// logs on contabo1").
/// </summary>
public sealed record DeployUnknownReport(DateTimeOffset At, string Reason);

/// <summary>
/// Where one of the user's own comments stands on its way to the task's Claude session (Deskbar task 3fa342e8, Petre:
/// "each message i send should have a clear indication for whether it's been sent and read by the session or not"). The
/// order is the way: a comment only ever moves forward (TaskBoard.MarkComment), so a late "sent" never undoes "read".
/// </summary>
public enum CommentMark
{
    /// <summary>
    /// Posted, not handed over: he answered No to the reserve question, so it waits until the limits are back
    /// (CommentWaker's HELD UNTIL THE LIMITS ARE BACK). The page offers Send now.
    /// </summary>
    Held,
    /// <summary>In the session's inbox or its mid-turn file: no reader has taken it yet.</summary>
    Sent,
    /// <summary>The session took it into its turn: its waiter or mail hook claimed it, or a resume or start carried it.</summary>
    Read,
}

/// <summary>A comment's <see cref="CommentMark"/> and when it got it (the page's "read 15:10").</summary>
public sealed record CommentDelivery(CommentMark Mark, DateTimeOffset At);

/// <summary>
/// One comment in a task's thread, as markdown. <see cref="SessionId"/> names the Claude session that wrote it;
/// none means Petre wrote it, <see cref="DeskbarAuthor"/> means Deskbar itself did (a resume, a stop, a failure), and <see cref="ManagerAuthor"/> means the manager session did.
/// </summary>
public sealed record TaskComment(Guid Id, Maybe<string> SessionId, DateTimeOffset At, string Markdown)
{
    /// <summary>
    /// The author id of Deskbar's own thread lines ("Resumed."). They used to be written with no
    /// author, which is Petre's, so the thread showed them as "you" with an Edit button (Petre's screenshot,
    /// 2026-11-24). A reserved value in the session id's place keeps the file format as it is: an old Deskbar reads
    /// such a line as a session's, which is closer to the truth than Petre's. Not a session id Claude Code can make:
    /// those are GUIDs.
    /// </summary>
    public const string DeskbarAuthor = "deskbar";

    /// <summary>Deskbar wrote it: no Edit (it is not Petre's), and no session can settle or own it.</summary>
    public bool ByDeskbar => SessionId.HasValue && SessionId.Value == DeskbarAuthor;

    /// <summary>
    /// The author id of the manager session's comments (docs/superpowers/specs/2026-11-25-manager-session-design.md).
    /// The manager's `task comment` runs inside a Claude session, so the client marks it --from-claude and it used to be
    /// stored as the user's, with nothing to tell the two apart. A reserved value in the session id's place, like
    /// <see cref="DeskbarAuthor"/>: it is not a GUID, so no real session can have it, and an old Deskbar reads it as a
    /// session's comment, which is nearer the truth than the user's.
    /// </summary>
    public const string ManagerAuthor = "manager";

    /// <summary>The manager session wrote it: not the user's (no Edit), not a task session's (it settles no question).</summary>
    public bool ByManager => SessionId.HasValue && SessionId.Value == ManagerAuthor;

    /// <summary>
    /// Whether <paramref name="session"/> is one of the reserved author ids above, which no real session has (Claude Code's
    /// ids are GUIDs). The pipe refuses them as a `--session` (RemoteControl.Task, task 942ed8f3): a session that typed
    /// `task join &lt;id&gt; --session manager` and then `task comment - --session manager` would otherwise write lines the
    /// thread shows as the manager's or Deskbar's own. Compared ignoring case, so "Manager" is refused too: it is no GUID
    /// either, and refusing it costs nothing.
    /// </summary>
    public static bool IsReservedAuthor(string session) =>
        string.Equals(session, DeskbarAuthor, StringComparison.OrdinalIgnoreCase)
        || string.Equals(session, ManagerAuthor, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Deskbar's line saying it set a question aside (RepliedTasks.Note), in today's wording or the longer one before
    /// task aa42794f. TaskBoard folds these once the question is settled or back on the line, when they say nothing new.
    /// </summary>
    public bool IsSetAsideNote =>
        ByDeskbar
        && (Markdown.StartsWith(RepliedTasks.NoteOpening, StringComparison.Ordinal)
            || Markdown.StartsWith(RepliedTasks.OldNoteOpening, StringComparison.Ordinal));

    /// <summary>A task's Claude session wrote it (not Deskbar, not the manager).</summary>
    public bool BySession => SessionId.HasValue && !ByDeskbar && !ByManager;

    /// <summary>
    /// A Claude session wrote it: a task's own session (<see cref="BySession"/>), or any session's `task comment` by id
    /// (<see cref="FromClaude"/>, stored with no session id). This is the AUTHOR shown on the task's page and in `task show`
    /// (Deskbar task 3615a3f9): an iam-problem-reports round posting a report onto another task's thread was drawn as the
    /// user's own blue "you" bubble, which read as a message he had never written. Only the label follows this; the logic
    /// that keys on a task's own session (questions, settling, waking) keeps using BySession.
    /// </summary>
    public bool ByClaude => BySession || FromClaude;

    // The openings of every line Deskbar has written into a thread (ClaudeSessions and ClaudeTaskActions). A file
    // saved before DeskbarAuthor existed has these with no author; Attributed gives them back to Deskbar on load.
    static readonly IReadOnlyList<string> DeskbarOpenings =
    [
        "Resumed by Deskbar at ",
        "Stopped by Deskbar at ",
        "Deskbar could not ",
        "Claude Code's list of sessions could not be read",
    ];

    /// <summary>
    /// This comment, with a line Deskbar wrote before <see cref="DeskbarAuthor"/> existed given back to Deskbar: no
    /// author, and it opens the way only Deskbar's lines open (or is the "was resumed, but Claude Code did not list it"
    /// line). Anything else comes back as it is.
    /// </summary>
    public TaskComment Attributed() =>
        SessionId.HasNoValue
        && (DeskbarOpenings.Any(opening => Markdown.StartsWith(opening, StringComparison.Ordinal))
            || (Markdown.StartsWith("Session ", StringComparison.Ordinal) && Markdown.Contains("was resumed, but Claude Code did not list it", StringComparison.Ordinal)))
            ? this with { SessionId = DeskbarAuthor }
            : this;

    /// <summary>
    /// When the comment was settled (Ruling 62), or none. A settled comment is kept, never deleted, and the tasks window
    /// folds it away behind one line. An init property like the task's flags: a comment saved before it existed is not
    /// settled. `task answered` settles the session's comments since its ask; a session settles one of its own, Petre any.
    /// </summary>
    public Maybe<DateTimeOffset> Settled { get; init; }

    /// <summary>
    /// This comment is a question asked of Petre (task 968c2216, Petre: "when asking a question, let that also be present
    /// in the chat"). TaskBoard.Ask writes the question into the thread as well as onto the line, so the thread reads as
    /// a conversation: the question, then his reply under it. Its author is whoever asked (a session, or Deskbar for its
    /// own asks). The tasks panel draws it in the question's orange and, while the line is open and the thread shows it,
    /// leaves the question off the line. An init property like <see cref="Settled"/>: a comment saved before it existed
    /// is not a question.
    /// </summary>
    public bool Asks { get; init; }

    /// <summary>
    /// A Claude session wrote it with `task comment --from-claude`, which stores it with no session id, so by id alone it
    /// reads as Petre's (see the summary above). Nothing may take it for his word: the memory stop guard
    /// (MemoryStops.Approved) counts only a comment that is neither a session's nor this. An init property like
    /// <see cref="Asks"/>: a comment saved before it existed is not marked.
    /// </summary>
    public bool FromClaude { get; init; }

    /// <summary>
    /// This is Deskbar's offer to move the task to another workspace (Deskbar task bfa53bb3, MisfiledTasks): the workspace
    /// the offer names. The task's page draws two buttons under it while it is unsettled, "Move to …" and "Keep it here",
    /// and either one settles it (TaskService.AnswerMoveOffer). It is no question: the task's status, assignee, session
    /// and any open question stay as they are, and no session is woken. An init property like <see cref="Asks"/>: a
    /// comment saved before it existed offers nothing.
    /// </summary>
    public Maybe<Guid> OffersMove { get; init; }

    /// <summary>
    /// Deskbar has already moved the task and this line says so (Deskbar task 19b09bce): <see cref="OffersMove"/> then
    /// names the workspace the task came FROM, and the page's buttons read "Move back to …" and "Keep it here". The first
    /// build asked before moving, and the user, seeing a pull-request nudge task sit in GPH with its offer unanswered, said
    /// it "should have been automatically moved". An init property like <see cref="Asks"/>: a comment saved before it
    /// existed is a plain offer, which the sweep then carries out (MisfiledTasks.Moves).
    /// </summary>
    public bool MovedHere { get; init; }

    /// <summary>
    /// Where the user's own comment stands on its way to the session (Deskbar task 3fa342e8): held, sent or read, with when.
    /// Only his comments get one, and only once Deskbar acted on it: a comment on a task no session works on, one written
    /// before marks existed, and every comment of a session's, the manager's or Deskbar's has none, and the page draws no
    /// mark for it. An init property like <see cref="Asks"/>.
    /// </summary>
    public Maybe<CommentDelivery> Delivery { get; init; }

    /// <summary>Whether it waits until the limits are back (<see cref="CommentMark.Held"/>).</summary>
    public bool Held => Delivery.HasValue && Delivery.Value.Mark == CommentMark.Held;
}

/// <summary>
/// One task. <see cref="WorkspaceId"/> is none for a free task. <see cref="StatusLine"/> is the short line a session
/// keeps current ("waiting for CI on #398"), "" when there is none. <see cref="Question"/> is what a session asked
/// Petre while the task is <see cref="TaskStatus.WaitingOnYou"/>. <see cref="UpdatedAt"/> moves on every change so a
/// later sync can tell which copy is newer. <see cref="Raised"/> is set when the task is made, when a session asks and
/// when the task becomes Done, and by nothing else; the pinned block is ordered by <see cref="Pin"/>, with Raised
/// breaking ties (the latest on top, the block's whole order before it could be dragged).
/// Everything below that block is ordered by the quadrant its two flags name and its <see cref="Rank"/> in it
/// (TaskOrder.cs), so a status line, a comment or a session ending never moves a line (spec, "The bar's order").
/// </summary>
public sealed record TaskItem(
    Guid Id,
    string Title,
    Maybe<Guid> WorkspaceId,
    TaskStatus Status,
    string StatusLine,
    Maybe<string> Question,
    DateTimeOffset Created,
    DateTimeOffset UpdatedAt,
    DateTimeOffset Raised,
    IReadOnlyList<TaskSession> Sessions,
    IReadOnlyList<TaskComment> Comments)
{
    // The two flags and the manual order (Task 12, Rulings 25 and 28). Init properties rather than more positional
    // parameters: every task made before they existed is "neither flag", and its rank is what TaskBoard gives it
    // (a new task) or what JsonTaskStore reads or derives (a loaded one), so no constructor call has to say them.

    /// <summary>Petre's "important" flag, the exclamation toggle on a line.</summary>
    public bool Important { get; init; }

    /// <summary>Petre's "urgent" flag, the clock toggle on a line.</summary>
    public bool Urgent { get; init; }

    /// <summary>
    /// The task's place in its quadrant's manual order: smaller is higher. Only the order of ranks within one quadrant
    /// means anything; the numbers themselves are arbitrary (TaskBoard.Place takes the middle of two neighbours).
    /// </summary>
    public double Rank { get; init; }

    /// <summary>
    /// The task's place in its part of the pinned "Waiting on you" block, the questions or the Done tasks (task f41d7857,
    /// Petre: "drag and drop of tasks waiting on me doesn't work ... it should"): smaller is higher, like
    /// <see cref="Rank"/>, and only the order of the pins within one part means anything. Joining a part (a session's
    /// ask, Claude's finish, a status set by hand) puts the task on top of it (TaskBoard.TopPin); a drag within the part
    /// (TaskBoard.PlacePinned) takes the middle of its new neighbours. Its quadrant rank is left alone meanwhile, so the
    /// task goes back to where it was in its quadrant once it is answered or put back to work. Two equal pins (tasks
    /// made in code, a file from before the field) fall back to the latest raised first, the block's order before it
    /// could be dragged.
    /// </summary>
    public double Pin { get; init; }

    /// <summary>
    /// The goal this task counts toward, weekly or monthly, or none (goals spec,
    /// docs/superpowers/specs/2026-11-22-goals-planner-design.md, "Tasks contribute"). An init property like the flags,
    /// so no constructor call has to say it. The link lives HERE, on the task, while the goals live in goals.json; a
    /// link naming a goal that no longer exists reads as no goal everywhere, and nothing prunes it (pruning on load
    /// would wipe every link the day goals.json fails to load). Only GoalService.LinkTask checks that the goal is open;
    /// TaskBoard.SetGoal checks nothing about goals, so the tasks code never depends on the goals code.
    /// </summary>
    public Maybe<Guid> GoalId { get; init; }

    /// <summary>
    /// The task this one is a subtask of, or none (subtasks spec, docs/superpowers/specs/2026-11-24-subtasks-design.md).
    /// One level only: TaskBoard.SetParent refuses a parent that is itself a subtask and a task that has subtasks, so a
    /// family is a parent and its children. Why it exists: a session joining a subtask is briefed on the parent, the
    /// siblings and their sessions (SessionBriefing.Family), so Petre can add one with only a title. An init property
    /// like GoalId, stored as an optional `parentId`; a link naming a task that no longer exists reads as no parent
    /// (TaskBoard.Family), and nothing prunes it on load, for the same reason GoalId is not pruned.
    /// </summary>
    public Maybe<Guid> ParentId { get; init; }

    /// <summary>
    /// Who the task is on (Ruling 57, Assignee.cs). An init property like the flags: a task made by Petre is his, which
    /// is the default; TaskBoard sets Claude where a session makes or takes a task, and JsonTaskStore derives it for a
    /// task saved before the field existed.
    /// </summary>
    public Assignee Assignee { get; init; } = Assignee.Me;

    /// <summary>
    /// Petre's own description of the task, markdown, "" for none (Ruling 58): the second line or block under the title.
    /// An init property like the flags, stored as an optional field. It is HIS: a Claude task's status line stays the
    /// session's and is never edited by him, and a session never writes this (TaskBoard.Describe is Petre's).
    /// </summary>
    public string Description { get; init; } = "";

    /// <summary>
    /// The words the user typed as the task's title before a rename replaced them, "" for none (task e487e2e6, the user:
    /// "it seems like my first message is counted as title ... I want to see my message as first message in the
    /// chat"). He starts a session by typing his whole request into the add box, which makes it the title; the session
    /// then gives the task a short title (`task rename`), and without this his words were gone from the task. Set once,
    /// by TaskBoard.Rename, from the title being replaced, and only on a task a session has joined: those words became
    /// a message once they were sent to Claude, where a rename of a plain note is only a fixed typo. Never overwritten
    /// by a later rename (the second title is the session's, not his). The page draws it as his first message above the
    /// description (TasksWindow.InboxPage, PageBody). It comes from the task's own title at rename time and never from a
    /// transcript, which Deskbar only reads. An init property like the flags, stored as an optional `firstWords`.
    /// </summary>
    public string FirstWords { get; init; } = "";

    /// <summary>
    /// When the task last BEGAN waiting on Petre (a session's ask, or a status set to Waiting by hand), or none. What
    /// `answered` settles a session's comments since: Raised cannot say it, since a status set by hand never moves it. A
    /// stored optional field; a file without it falls back to Raised.
    /// </summary>
    public Maybe<DateTimeOffset> WaitingSince { get; init; }

    /// <summary>
    /// When Deskbar handed this Claude task back to Petre because no session had worked on it for a while
    /// (StalledTasks; spec docs/superpowers/specs/2026-11-23-stalled-claude-tasks-design.md), or none. The mark is what
    /// tells such a task apart from one Petre assigned to himself: only a marked task goes back to Claude when its
    /// session works again (TaskBoard.TakeBack). Any other change of assignee or status clears it (TaskBoard.Change),
    /// and so does Petre assigning it himself (TaskBoard.Assign). A stored optional field, read tolerantly.
    /// </summary>
    public Maybe<DateTimeOffset> HandedBack { get; init; }

    /// <summary>
    /// Whether the hand-back (<see cref="HandedBack"/>) followed an ask its session left unanswered, or the ask could not
    /// reach any session (StalledTasks, Deskbar task bb52a87a). Set by TaskBoard.HandBack, which since that task is only
    /// ever reached after an ask, and cleared with the hand-back. A hand-back without it was made before then, when a quiet
    /// task at the cap under the usage pace came back with no ask at all: StalledTasks gives such a task's session the
    /// one ask it never had, once, which is why the mark is stored (a restart must not ask again). A stored optional flag.
    /// </summary>
    public bool HandBackAsked { get; init; }

    /// <summary>
    /// The task's session ran `task done` while a subtask was unfinished and was refused (Deskbar task a23a93e4,
    /// SubtaskWait): it waits for its subtasks on purpose. Kept apart from the status line, which the session may rewrite
    /// at any time, so StalledTasks and the Stop hook's parked nudge keep leaving it alone, and the last subtask leaving
    /// (finished, deleted or moved away) still wakes it. Cleared by its Done. A stored optional flag.
    /// </summary>
    public bool WaitsForSubtasks { get; init; }

    /// <summary>
    /// A BATCH (Deskbar task efab8102; Petre on 2026-11-28, on a batch of visual changes: "children shouldn't get their
    /// sessions", "so one session is attached to multiple changes"). This task's own session builds every subtask of it
    /// into its one piece of work, so a subtask of a batch has no session of its own: putting a task under a batch hands
    /// that task's sessions over to the batch (TaskBoard.SetParent and SetBatch move them to the subtask's
    /// <see cref="HandedOver"/>, where no resume, restart or wake reads them, and the keeper stops them once idle), no
    /// start or join takes one (TaskBoard.Join, ClaudeTaskActions.Start, `task subtask`), the user's comment on such a
    /// subtask goes to the batch's session (CommentWaker), and the batch's own `task done` finishes its subtasks with it
    /// (TaskBoard.MarkDone). Set and cleared with `task batch`; a subtask cannot be one, since subtasks go one level deep.
    /// A stored optional flag.
    /// </summary>
    public bool Batch { get; init; }

    /// <summary>
    /// Pickup leaves this task for a start by hand (Deskbar task 54139aa1, TaskPickup): `task subtask --no-start` sets it,
    /// since the briefing has a session add --no-start only when the user asked for the piece to wait. Any start (his
    /// click, `task start`, Start when there's room) still goes. A stored optional flag.
    /// </summary>
    public bool StartsByHand { get; init; }

    /// <summary>
    /// When a session of this task last ended a turn that began after the open question was asked, or none: the session's
    /// answer in its reply, which leaves no comment (RepliedTasks.LastWordIsYours, "THE SESSION'S WORD"; set by
    /// TaskBoard.AnsweredInReply when TaskService hears the turn end). Stored so a Deskbar restart does not forget it: the
    /// turn maps it is read from are memory only. Nothing clears it, as nothing needs to: a new ask moves the question's
    /// time (RepliedTasks.AskedAt) past it, and his next comment is later than it. A stored optional field, read tolerantly.
    /// </summary>
    public Maybe<DateTimeOffset> AnsweredInReply { get; init; }

    /// <summary>
    /// The question Deskbar set aside because Claude is working on the task again after Petre's reply (RepliedTasks,
    /// task 8bd18246), or none. While it is set the task is In progress and Claude's, so it is off the "Waiting on you"
    /// block; the session is asked at the end of its turn whether the question still holds (the Stop hook's
    /// SessionBriefing.SetAsideNudge): `task ask` asks again, `task answered` settles it, and either clears this. If no
    /// session of the task is busy any more and it did neither, the question is restored and the task waits again
    /// (RepliedTasks.Restore, TaskBoard.RestoreQuestion). Any status change away from In progress clears it
    /// (TaskBoard.Change), and so does Petre assigning the task (TaskBoard.Assign). A stored optional field, read tolerantly.
    /// </summary>
    public Maybe<string> QuestionSetAside { get; init; }

    /// <summary>
    /// The answers the session offered with the question the task waits on (AnswerOptions.cs; the inbox's answer buttons),
    /// in the order it gave them, or none. They belong to the OPEN question only: TaskBoard clears them whenever
    /// <see cref="Question"/> goes, whichever change took it (answered, done, a close, a status by hand, the user's reply
    /// setting the question aside), and a new ask brings its own or none, so a button never answers a question the user
    /// is no longer being asked. A question that comes back from being set aside (Restored) comes back without them: the
    /// user had already answered it once. An init property like the flags, stored as an optional `questionOptions` list
    /// of strings, left out of the file while empty; absent in a file means none.
    /// </summary>
    public IReadOnlyList<string> QuestionOptions { get; init; } = [];

    /// <summary>
    /// Whether the question is a DEPLOY HAND-OVER rather than a question (`task ask - --deploy`, task a87891ca): the change
    /// is merged and built and only the user's deploy is left ("Redeploy the portal stack in Portainer"), so there is
    /// nothing to answer. Petre, on an iam.ge task drawn as "Waits for your answer": "it's not a question. it should
    /// qualify as merged, built, waiting for deploy". The task still waits on him (Waiting on you, at the top with the
    /// questions), but the Inbox draws it as waiting for the deploy (InboxMark.WaitsForDeploy, DeployWait, task 1565789d)
    /// even before Deskbar has measured the merge, Deskbar's deploy check finds it by this flag (DeployWaits), and `task deployed` settles it
    /// (TaskBoard.MarkDeployed). It lives as long as the question or the question set aside: TaskBoard drops it once both
    /// are gone (HandOverKept), and every ask sets it afresh. Stored as an optional `questionIsDeploy`, written only when
    /// true; absent means a plain question.
    /// </summary>
    public bool QuestionIsDeploy { get; init; }

    /// <summary>Whether the task waits on the user for a deploy hand-over (<see cref="QuestionIsDeploy"/>), not a question.</summary>
    public bool AwaitsDeploy => Status == TaskStatus.WaitingOnYou && Question.HasValue && QuestionIsDeploy;

    /// <summary>
    /// This task with Deskbar's set-aside lines (TaskComment.IsSetAsideNote) folded, the way a settled comment is (Ruling
    /// 62: kept, behind one line), unless the task still holds a set-aside question. Petre, task aa42794f: "too much bla
    /// bla", over a thread with two set-aside lines and the merged line under them. A set-aside line matters only while
    /// its question is out of sight; once the question is back, answered, settled by a merge or dropped by done or a
    /// close, it is old news. TaskBoard applies this to every change and JsonTaskStore to every task it loads, so the
    /// lines already in tasks.json fold too. The fold time is UpdatedAt (the change's "now"; on load, the last change,
    /// which keeps a load repeatable). A task with nothing to fold comes back as this same instance.
    /// </summary>
    public TaskItem WithSetAsideNotesFolded() =>
        QuestionSetAside.HasNoValue && Comments.Any(c => c.IsSetAsideNote && c.Settled.HasNoValue)
            ? this with { Comments = Comments.Select(c => c.IsSetAsideNote && c.Settled.HasNoValue ? c with { Settled = UpdatedAt } : c).ToArray() }
            : this;

    /// <summary>
    /// Deskbar made this task for a live session no task knew (TaskBoard.AdoptSession; design
    /// docs/superpowers/specs/2026-11-23-tasks-open-claude-sessions-design.md, "Every live session has a task"). Kept so
    /// that when the session joins its own task a moment later (its SessionStart hook can come after the adoption), the
    /// task made for it can go, if nothing else was added to it (TaskBoard.WithoutSessionElsewhere). An init property like
    /// the flags: every other task, and every task in a file written before the mark existed, is not adopted.
    /// </summary>
    public bool Adopted { get; init; }

    /// <summary>
    /// When a snoozed task comes back, or none (task 6da8d7eb, 2026-11-25, Petre: "task should have a snooze button, which
    /// will hide it from view for a while"; TaskSnooze.cs holds the lengths). While set, the task is off the bar and off
    /// every view of the tasks panel but its "Snoozed" filter; it stays open, keeps its status, its flags and its place
    /// in its quadrant, and a session can still work on it. It comes back when the time is up (TaskBoard.WakeDue, which
    /// the app runs on a timer), when Petre wakes it (TaskBoard.Wake), or as soon as something happens that he should
    /// see: its status changes or it is raised (a session asks or marks it done), TaskBoard.Woken. An init property like
    /// the flags, stored as an optional `snoozedUntil`; absent in a file means awake.
    /// </summary>
    public Maybe<DateTimeOffset> SnoozedUntil { get; init; }

    /// <summary>
    /// The project whose snooze this task sleeps in, or none (Deskbar task c6dc34b6, Petre: "make orgs snoozable, along with
    /// all their tasks. i'd hide eurocredit, gepha on the weekends"; ProjectSnoozes.cs has the rules). Set together with
    /// <see cref="SnoozedUntil"/> by TaskBoard.SnoozeProject and only meaningful while the task is snoozed. What it
    /// changes: a task snoozed on its own wakes the moment a session asks or finishes (TaskBoard.Woken), but one asleep
    /// with its project stays hidden until the project wakes (Petre chose "Stays hidden until the org wakes" on the task),
    /// since the point of putting a whole org away for the weekend is not seeing it. Waking the project, its time running
    /// out, Petre waking the task itself or snoozing it on his own clears it.
    /// </summary>
    public Maybe<Guid> SleepsWithProject { get; init; }

    /// <summary>
    /// When Petre last opened the task's page, or none (Deskbar task acca670c, Petre: "in the recent tab, give me an order
    /// of items i interacted with, so the last one i interacted at the top"). Stamped by TaskBoard.Opened when a click opens
    /// the task (its Inbox line, a bar line, a task link, its own window), never by a session or a redraw. The Recent tab
    /// orders by his last touch (InboxRecent.TouchedAt): the latest of this, his own last comment and, for a task he added,
    /// when he added it. Changing it never moves UpdatedAt (opening a task changes nothing about the work, and moving it
    /// would cancel a standing stall ask). Stored as an optional `opened`; absent in a file means never opened.
    /// </summary>
    public Maybe<DateTimeOffset> Opened { get; init; }

    /// <summary>
    /// Whether Petre pinned the task to the top of the Inbox (task be98c892, "add pinned tasks, which will always show at
    /// the top of the inbox"). While set, the Inbox draws the task's line in a "Pinned" section above every tab's own
    /// lines, on every tab, whatever state the task is in (InboxTabs.Split); its mark still says that state. Nothing else
    /// about the task changes: status, flags, rank, place and sessions stay, so unpinning puts the line back exactly
    /// where it would have been. Not the same thing as <see cref="Pin"/>, which is the task's order inside the List's
    /// pinned block (waiting on you and Done); that block is the board's own, this pin is the user's. An init property
    /// like the flags, stored as an optional `pinnedOnTop` written only when true.
    /// </summary>
    public bool PinnedOnTop { get; init; }

    /// <summary>
    /// Whether a Claude session filed this task from its own work: `task later`, `task add --session` or `task subtask`
    /// (TaskBoard.AddNoteFrom and AddSubtask). Every other task counts as one Petre added: the add boxes, `task add` from
    /// his scripts or the manager session (which has no task and so no --session), and a session's `task new` for the
    /// request he typed into its terminal. What it is for: the Inbox's Recent tab (Deskbar task 21476d41, InboxRecent)
    /// lists the tasks HE added lately, and without this every subtask and follow-up a session files would push his own
    /// notes down that list. Set once, when the task is made, and never changed. An init property like the flags,
    /// stored as an optional `filedBySession` written only when true; a task saved before it existed reads as his.
    /// </summary>
    public bool FiledBySession { get; init; }

    /// <summary>
    /// The session id of the Claude session that started this task's session with `claude --bg`, or none (Deskbar task
    /// 2cac9192, Core's StartedSessions). Set only on a HELPER: the subtask Deskbar makes for such a started session under
    /// the starter's task. Deskbar never writes into a helper's session on its own (keep-warm, resume, compaction, the
    /// stalled ask and hand-back, Stop nudges and prompt lines all skip it), and it closes once its session ends. Set
    /// once, when the task is made, and never changed. Stored as an optional `startedBy` written only when set; a task
    /// saved before it existed reads as none.
    /// </summary>
    public Maybe<string> StartedBy { get; init; }

    /// <summary>Whether this is a helper task, whose session another session started (<see cref="StartedBy"/>).</summary>
    public bool IsHelper => StartedBy.HasValue;

    /// <summary>
    /// The task's context and decisions as its own session last wrote them with `task brief` (spec
    /// `docs/superpowers/specs/2026-12-10-task-issue-design.md`), or none. Each write replaces the last; it is rendered
    /// into the task's own GitHub issue by a later step. Stored as an optional `brief` written only when set.
    /// </summary>
    public Maybe<TaskBrief> Brief { get; init; }

    /// <summary>
    /// What Deskbar last wrote to the task's own GitHub issue (its Briefing thread), or none before the first write (spec
    /// `docs/superpowers/specs/2026-12-10-task-issue-design.md`, "Keeping it current"). TaskIssueWriter compares the task
    /// against it to tell whether the issue needs an edit, a rename or a close, and it survives a restart so an unchanged
    /// task is not written again. Only the writer sets it (TaskService.BriefingWritten), never moving UpdatedAt: a write
    /// to GitHub is not a change of the task's own. Stored as an optional `briefingSync` written only when set.
    /// </summary>
    public Maybe<BriefingSync> BriefingSync { get; init; }

    /// <summary>
    /// True while the task is a sort-out session: the short session an add box's "Sort it out" target starts to file the
    /// task into the right workspace and repo (spec `docs/superpowers/specs/2026-12-12-intake-session-design.md`). Default
    /// false. Stored as an optional `sortingOut` written only when true, so a task saved before it existed reads as false.
    /// </summary>
    public bool SortingOut { get; init; }

    /// <summary>
    /// Whether Petre made this a priority task (Deskbar task 861bbb5a, "ability to prioritize tasks, even if they're
    /// waiting on free resources or ai limits"): the "Priority" checkbox at the top of the task's page, the line menu's
    /// item and `task priority id on|off`, which a session runs only on his word. While set, the task's session starts,
    /// resumes and wakes past the holds that make every other task wait its turn: the start cap and the pace of the
    /// usage meter, the machine-busy hold and pause, the usage alarm and the 85% and week reserve. It still stops where
    /// a hold must win: his own hold by hand, Claude's own limit, a lost login, and the last 5% of either usage window,
    /// which he keeps for himself ("leave 5% and never go past that for ai reserve"; UsageReserve.PriorityFloor).
    /// It stays across restarts and every later wake until he unticks it or the task is closed: closing drops it
    /// (TaskBoard.Close, as the mockup Petre approved said), so a task reopened weeks later waits its turn; an Undo of the
    /// close does not bring it back, and the box is ticked again by hand.
    /// An init property like the flags, stored as an optional `priority` written only when true.
    /// </summary>
    public bool Priority { get; init; }

    /// <summary>
    /// The task's OWN WORKSPACE (Deskbar task 683b662c, layer 2 of 3 against crowded workspaces; Petre picked B from the
    /// mockup: "you ask, bar offers at 3"). Set by "Own workspace" on the task's line menu, the bar line's offer chip and
    /// `task own-workspace <id>` (TasksBoard.MakeOwnWorkspace in the app): a throwaway workspace right below the task's
    /// own workspace, in its group, named after the task, holding the task's page, its session's VS Code window and the
    /// windows its session moved. While it exists, the task's page opens there and a session's `deskbar move` aimed at
    /// the task's workspace lands there. When the task closes its windows go back to the task's workspace and the
    /// emptied throwaway goes (App.OwnWorkspaces). None for a task that has none. An id naming a workspace that is gone
    /// (emptied by hand, deleted) reads as none wherever it is used (OwnWorkspace.Live), and is cleared at the close.
    /// An init property, stored as an optional `ownWorkspace` written only when set.
    /// </summary>
    public Maybe<Guid> OwnWorkspace { get; init; }

    /// <summary>
    /// Whether Petre dismissed the bar line's "own workspace" offer for this task (Deskbar task 683b662c, the chip's x),
    /// or the task's own workspace went away while the task was open: either way the offer stays hidden for this task
    /// (OwnWorkspace.Offers), as the mockup he picked says. The menu item stays. Stored as an optional
    /// `ownWorkspaceOfferHidden` written only when true.
    /// </summary>
    public bool OwnWorkspaceOfferHidden { get; init; }

    /// <summary>
    /// Whether the task is evergreen (Deskbar task 8e5b3ab2, Petre: "evergreen tasks - they shouldn't close or offer me
    /// such an option"): a standing task the user keeps sending work to, like an hourly round, which is never finished.
    /// Set by the "Evergreen" checkbox at the top of its page, the line menu's item or `task evergreen id on|off` (a
    /// session may set it on a standing task of its own, Petre: "why not"). While set:
    /// <list type="bullet">
    /// <item>Done is refused, from its session's `task done` and from a status set by hand (TaskBoard.MarkDone, SetStatus):
    /// the session sets its status line and ends its turn, and the task stays In progress.</item>
    /// <item>"Close when finished" is refused and hidden, and so are the ticks and the done checkbox on the bar line and the
    /// page. Close stays in the line menu (Petre: "let it still be closeable from the menu"), the way to retire one.</item>
    /// <item>It never waits for its subtasks, and as a subtask it never holds its parent's Done (<see cref="NeverFinishes"/>,
    /// the path a repeating subtask already takes).</item>
    /// <item>Its quiet session is not nudged or asked after (the Stop hook's parked nudge, StalledTasks): resting In progress
    /// between messages is what it is for.</item>
    /// </list>
    /// Turning it off brings all of that back. Marking a Done task evergreen puts it back In progress. Closing keeps the mark,
    /// so an Undo of the close brings back an evergreen task.
    /// An init property like the flags, stored as an optional `evergreen` written only when true.
    /// </summary>
    public bool Evergreen { get; init; }

    /// <summary>
    /// Whether the task is a standing job that is never finished: a repeat (each run ends, the task does not) or an evergreen
    /// task (<see cref="Evergreen"/>). Such a subtask never holds its parent's Done (SubtaskWait.Unfinished), and such a
    /// parent never waits for its own subtasks (SubtaskWait.HoldsDone).
    /// </summary>
    public bool NeverFinishes => Repeat.HasValue || Evergreen;

    /// <summary>
    /// Whether the GitHub thread this task was made from (the "Start a Deskbar task" button, TaskFromThread; spec
    /// docs/superpowers/specs/2026-12-10-task-issue-design.md, "The button") was still free for Claude to take when the
    /// click made the task: it carried the label `claude` and either nobody was assigned (an issue) or this login was the only assignee. Start reads it to know it must claim
    /// the thread (assign this login) before the session starts, and clears it once it has (TaskService.Claimed).
    /// An init property like the flags, stored as an optional `unclaimed` written only when true.
    /// </summary>
    public bool Unclaimed { get; init; }

    /// <summary>
    /// Whether other people, or their Deskbars, are involved in the task (Deskbar task f196b3b9, Petre: "give tasks that
    /// have been initiated from github a distinct look, not a question, so that i know to prioritize them; they're from real
    /// people waiting on me; also, pin them and put them at the top", then: "not only initiated by others, but where there
    /// are other people or their deskbars involved, i want those tasks different colored, and pinned at the top"). True
    /// when a GitHub thread sits on the task on a side that has someone else at its other end:
    /// - Picked: a colleague's thread the task works on, from the two takes (TaskService.Take: the inbox's take of a
    ///   thread assigned to this login and the "Start a Deskbar task" click, the tasks titled "stock PR #812 ...") or from
    ///   `task issue <url>` (RemoteControl's ThreadSide).
    /// - Filed: an issue the task's session filed for a colleague, which their Deskbar picks up and works on.
    /// - Asked: a colleague's pull request the task asked a question on.
    /// Not Author (the task's own pull request, which every coding task has, so it would colour almost every line) and not
    /// Briefing (the task's own thread in the shared task space, which is this side's bookkeeping). A closed thread still
    /// counts: the people were involved, and the look ends only when the task itself closes (the closed list draws no ring,
    /// InboxTabs puts it among the matches). Computed, never stored, so a task from before this reads right too. Adding
    /// such a thread also pins an open task (TaskBoard.AddIssue).
    /// Never a thread in the problem-reports repository (<see cref="IsReportThread"/>), whatever its side.
    /// </summary>
    public bool WithOthers => Issues.Any(IsWithOthers);

    /// <summary>Whether an issue side has another person or their Deskbar at its other end (<see cref="WithOthers"/>).</summary>
    public static bool IsWithOthers(IssueSide side) => side is IssueSide.Picked or IssueSide.Filed or IssueSide.Asked;

    /// <summary>
    /// Whether this thread has another person or their Deskbar at its other end: its side says so
    /// (<see cref="IsWithOthers(IssueSide)"/>) and it is not a problem report (<see cref="IsReportThread"/>).
    /// </summary>
    public static bool IsWithOthers(IssueLink link, IssueSide side) => IsWithOthers(side) && !IsReportThread(link);

    /// <summary>
    /// The same test for a thread the task already lists, which also knows whether the thread is the briefing issue of
    /// another of the user's own tasks (<see cref="TaskIssue.OwnTask"/>): then nobody else is at its other end.
    /// </summary>
    // A THREAD OF ONE'S OWN OTHER TASK IS NOBODY ELSE'S (Deskbar task 67e79615, Petre on a finished task under "With others":
    // "is this waiting on others?"). Every task in a switched-on repository has its own briefing issue (TaskIssueWriter),
    // and a session that consults another task comments on that task's issue, which the PostToolUse hook records as Asked
    // (RemoteControl.ClaudeHook, PullRequestsOpened). The sign-in task did that on the store apps task's issue, so it was
    // pinned and, once done, lifted into "With others" ("a person or their Deskbar waits on it") with only the user's own
    // other task at the far end. Same cure as the problem reports above: the thread keeps its Asked side, so the watch
    // still wakes the session on a reply; only the "others" reading is dropped.
    public static bool IsWithOthers(TaskIssue issue) => IsWithOthers(issue.Link, issue.Side) && !issue.OwnTask;

    // A PROBLEM REPORT IS NOBODY ELSE'S THREAD (Deskbar task 8592d581, Petre on five finished report fixes under "With
    // others": "why with others?"). Every report, from "Report a problem…" or a session's `deskbar.cmd report`, reaches
    // GitHub through the relay as an issue in the PRIVATE repo AppifySheets/Deskbar-reports (ProblemReport.cs). Whoever
    // sent it never sees that repo and gets no reply there, and no Deskbar watches it for an answer: its only readers are
    // the developers' own sessions. The session fixing a report closes it with a `gh issue comment`, and the PostToolUse
    // hook (RemoteControl.ClaudeHook, PullRequestsOpened) puts any issue a task comments on as Asked, a side that
    // normally means a colleague waits. So every report fix was pinned on its first comment (TaskBoard.AddIssue) and,
    // once finished, lifted into "With others" ("a person or their Deskbar waits on it") with nobody waiting. The thread
    // keeps its Asked side, so the watch still tells the session about a reply; only the "others" reading is dropped.
    // Matched by owner and repository, case ignored, as GitHub's own names are.
    static bool IsReportThread(IssueLink link) =>
        link.Owner.Equals("AppifySheets", StringComparison.OrdinalIgnoreCase)
        && link.Repo.Equals("Deskbar-reports", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Who the other people on the task are (Deskbar task 6808d744, Petre: "with tasks coming in from other people, add a
    /// field for who those people are so that i can clearly see it in the title or elsewhere, in the inbox"), in the order
    /// they came, each once: the GitHub logins and profile names of a take's author and assigner, of the colleague an issue
    /// was filed for, and of everyone who wrote on a thread with someone at its other end. TaskPeople.cs has where each
    /// comes from and why this machine's own login is never one of them. The inbox line opens the title with them
    /// (TaskPeople.Label), the task window lists them in full. Stored as an optional `people` list; absent means none.
    /// </summary>
    public IReadOnlyList<TaskPerson> People { get; init; } = [];

    /// <summary>
    /// Where this task's sessions start (server-first placement PR 3, SessionPlacement in Core): a server's machine name, a
    /// server label, or "here", set by `task start <id> --on <where>`; none for the repo's `remote run-on` word. It
    /// outranks the repo's word, and a click on Start does not override it, since it is the person's own pin for this task.
    /// Every new session of the task reads it at its start, a restart's included; a session that already runs stays where
    /// it runs. An init property like the flags, stored as an optional `startOn`.
    /// </summary>
    public Maybe<string> StartOn { get; init; }

    /// <summary>Whether the task is snoozed (<see cref="SnoozedUntil"/>): hidden from the bar and the panel's usual views.</summary>
    public bool IsSnoozed => SnoozedUntil.HasValue;

    /// <summary>
    /// Whether Petre pressed "Close when finished" on the task (Deskbar task 4283d685, "add a button which will close the
    /// task after completing the last action, close, not done and remove the task from my view, unless it doesn't close
    /// for some reason, let's say it has a question, then show it again"). While set, the task is out of the bar and the
    /// panel's lists (<see cref="AwaitsFinishedClose"/>), and the end of its session's turn closes it
    /// (TaskBoard.FinishedTurn): Closed, not Done. A turn that ends on a question, or a close the board refuses, drops the
    /// mark instead and the task is back in view. His own comment, a reopen or a close by hand drop it too
    /// (TaskBoard.WithoutFinishedClose). An init property like the flags, stored as an optional `closeWhenFinished`
    /// written only when true.
    /// </summary>
    public bool CloseWhenFinished { get; init; }

    /// <summary>
    /// When the user's own message took this task from Done back to In progress (TaskBoard.ResumedByReply, Deskbar task
    /// f1168835), while no session has started a turn on it since; none otherwise. Read only while the task is In progress
    /// (<see cref="AwaitsPickUp"/>). While it holds, the comment's briefing tells the session the task had been done
    /// (SessionBriefing.Commented), the stall rule leaves the task alone (StalledTasks: the session may sit on an offline
    /// server or wait for the usage limits, and nothing is quiet that has not begun; for at most <see cref="PickUpFor"/>,
    /// so a task nothing ever picks up is asked and handed back as any other), and no deploy notice wakes it. Cleared by
    /// the session's next turn (TaskBoard.TurnStartedOn), by Done, by a close and by a status set by hand. Stored as an
    /// optional `reopenedByReply` time, written only when set.
    /// </summary>
    public Maybe<DateTimeOffset> ReopenedByReply { get; init; }

    /// <summary>In progress again on the user's message and waiting for its session to pick it up (<see cref="ReopenedByReply"/>).</summary>
    public bool AwaitsPickUp => ReopenedByReply.HasValue && Status == TaskStatus.InProgress;

    /// <summary>How long the stall rule leaves a task alone that waits for its session to pick it up (<see cref="AwaitsPickUp"/>).</summary>
    public static readonly TimeSpan PickUpFor = TimeSpan.FromHours(4);

    /// <summary>Waiting for its session to pick it up (<see cref="AwaitsPickUp"/>), and reopened less than <see cref="PickUpFor"/> ago.</summary>
    public bool AwaitsPickUpAt(DateTimeOffset now) => AwaitsPickUp && now - ReopenedByReply.Value < PickUpFor;

    /// <summary>
    /// Whether the task is out of view waiting for its finished-turn close (<see cref="CloseWhenFinished"/>): marked, still
    /// open, and not asking Petre anything. A task that asks while marked shows again at once, before its turn even ends,
    /// because a question is exactly the "doesn't close for some reason" he wants to see.
    /// <para>
    /// Only while a session of the task is live (Deskbar task 9995a18c, review finding 3): with none, no turn end is coming
    /// to close it, and a mark that outlives a question Deskbar settled by itself (a merged pull request, a deploy report)
    /// would otherwise hide the task for good. A session the next nudge resumes takes it out of view again.
    /// </para>
    /// </summary>
    public bool AwaitsFinishedClose => CloseWhenFinished && IsOpen && !AsksYou && HasLiveSession;

    /// <summary>
    /// Whether the task asks Petre something: waiting on him, a question set, or a question set aside while the session
    /// works on his reply (RepliedTasks), which it still has to settle with `task answered` or ask again.
    /// <para>
    /// "IT SHOULDN'T CLOSE IF THERE'S STILL A QUESTION" (Deskbar task 9995a18c, the user, after "clicking close when done
    /// does nothing" on a task whose merge ask waited for him). "Close when finished" never closes a task that asks: a
    /// press while it asks keeps the mark instead of settling at once (TaskService.SetCloseWhenFinished), his reply keeps it
    /// (TaskBoard.Comment), and a turn that ends while it asks keeps it too (TaskBoard.SettledClose). The first turn end
    /// with the question gone closes it.
    /// </para>
    /// </summary>
    public bool AsksYou => Status == TaskStatus.WaitingOnYou || Question.HasValue || QuestionSetAside.HasValue;

    /// <summary>
    /// Whether a comment of his still waits for Claude to read it (Deskbar task 8a32d629): held back until the limits are
    /// back, posted and not handed to a session yet (no delivery mark: CommentWaker marks it only once its delivery goes
    /// out, which can wait behind other deliveries for a minute or more, or for a typed "/skill" to come due), or sent to a
    /// session's inbox and not taken yet. "Close when finished" pressed then must not close at once, nor at the end of a
    /// turn that never saw the comment: the turn that reads it is the one to wait for (TaskService.SetCloseWhenFinished,
    /// TaskBoard.FinishedTurn, the app's FinishedCloseTick).
    /// <para>
    /// An unmarked or Sent comment counts only for <see cref="UnreadWaitLimit"/>. A mark that never comes, or never turns
    /// Read (a session that died with its inbox), would otherwise keep a marked task out of view for good, which is the
    /// failure the close's safety net exists to prevent. A Held comment counts however old it is: it is waiting on purpose,
    /// and the page offers Send now.
    /// </para>
    /// </summary>
    public bool CommentWaitsForClaude(DateTimeOffset now) =>
        Comments.Where(IsHisToDeliver).Any(c => c.Delivery.HasNoValue
            ? now - c.At < UnreadWaitLimit
            : c.Delivery.Value.Mark == CommentMark.Held
              || c.Delivery.Value.Mark == CommentMark.Sent && now - c.Delivery.Value.At < UnreadWaitLimit);

    /// <summary>
    /// <see cref="CommentWaitsForClaude"/>, or a comment of his a session took AFTER <paramref name="turnEnded"/>, the last
    /// turn end its hooks reported (Deskbar task 8a32d629, for the app's FinishedCloseTick). Read means the session's waiter
    /// claimed the comment, not that a turn began: a claim that started no turn (TasksWindow's NotPickedUp case) leaves the
    /// hooks' last word a turn end older than the claim, and the comment's turn still to come. Bounded as Sent is.
    /// </summary>
    public bool CommentAwaitsTurn(DateTimeOffset now, DateTimeOffset turnEnded) =>
        CommentWaitsForClaude(now)
        || Comments.Where(IsHisToDeliver).Any(c => c.Delivery is { HasValue: true } d && d.Value.Mark == CommentMark.Read
            && d.Value.At > turnEnded && now - d.Value.At < UnreadWaitLimit);

    // His own comment, the kind CommentWaker hands to Claude (TaskBoard.MarkComments marks only these).
    static bool IsHisToDeliver(TaskComment c) => c.SessionId.HasNoValue && !c.FromClaude;

    /// <summary>How long a comment marked Sent holds back a "Close when finished" (<see cref="CommentWaitsForClaude"/>).</summary>
    public static readonly TimeSpan UnreadWaitLimit = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Whether the bar and the panel's open views leave the task out: snoozed, waiting for its finished-turn close, or
    /// waiting on others (Deskbar-reports #137, the owner's pick B, "out of view, like a snooze": only its own status chip
    /// and All's "Waiting on others" section show it).
    /// </summary>
    public bool IsOutOfView => IsSnoozed || AwaitsFinishedClose || Status == TaskStatus.WaitingOnOthers;

    /// <summary>
    /// The schedule this task comes round on, with the model and folder its runs use, or none (task 0b78269e, recurring
    /// tasks; spec docs/superpowers/specs/2026-11-26-recurring-tasks-design.md, plan task 2). While set, Deskbar starts
    /// a Claude session on the task each time <see cref="NextRun"/> passes. An init property like the flags, stored as
    /// an optional `repeat`; absent in a file, or unreadable there, means the task does not repeat.
    /// </summary>
    public Maybe<TaskRepeat> Repeat { get; init; }

    /// <summary>
    /// When the next run is due, a UTC instant, or none (task 0b78269e). Always computed from a clock reading by the
    /// schedule (RepeatSchedule.Next), never caught up: it is kept on the task, not worked out on the fly, so a
    /// restart keeps the time the last start promised. Stored as an optional `nextRun`; a task with no repeat has none.
    /// </summary>
    public Maybe<DateTimeOffset> NextRun { get; init; }

    /// <summary>
    /// When a run of this repeating task last finished with `task done` (TaskBoard.MarkDone), or none. The status cannot
    /// say it while an earlier run's question is open: the task stays Waiting on you through that done (Deskbar-reports
    /// #216). Read through RecurringRuns.RunFinished, which checks that no newer run or question came after it. Stored as
    /// an optional `runDoneAt`.
    /// </summary>
    public Maybe<DateTimeOffset> RunDoneAt { get; init; }

    /// <summary>
    /// Whether the task is waiting for its next run (task 0b78269e): it repeats, is open, and sits in Backlog or Done,
    /// the two statuses a finished or not yet started run leaves it in. A run in progress (InProgress, WaitingOnYou) is
    /// not between runs, so the schedule skips an occurrence that falls while one is going rather than queueing it.
    /// </summary>
    public bool IsBetweenRuns => Repeat.HasValue && IsOpen && Status is TaskStatus.Backlog or TaskStatus.Done;

    /// <summary>
    /// Every status change the task has been through since status logging began, oldest first (task 521d2b07, the task
    /// stats; spec docs/superpowers/specs/2026-11-25-task-stats-design.md, "Where the history comes from"). Written in
    /// one place only, TaskService.Commit through TaskStatusLog.Logged, which compares the board before and after each
    /// change, so no path that moves a status can forget it. What it is for: the stats view's finish times and its
    /// open-tasks line. An init property like the flags, stored as an optional `statusLog`; a task from before it existed
    /// has none, and the stats fall back on Raised and UpdatedAt for it (TaskStats.FinishedAt).
    /// </summary>
    public IReadOnlyList<StatusChange> StatusLog { get; init; } = [];

    /// <summary>
    /// What the task's Claude sessions spent on it, in tokens and in dollars at API list prices (task b0fd7957, Petre: "i want
    /// to calculate tokens and prices per task ... so i do an analysis later"; see TaskCost.cs for what is counted). Written
    /// only by TaskBoard.RecordCosts from ClaudeSessions' transcript scan, never by the user, and it never shrinks: Claude
    /// Code deletes transcripts after 30 days, and then this is the only record left. None for a task no session worked on.
    /// Stored as an optional `cost`.
    /// </summary>
    public Maybe<TaskCost> Cost { get; init; }

    /// <summary>
    /// The GitHub pull requests a session working on this task opened, oldest first, each once (task e7aa49b1, Petre:
    /// "when a session creates a pr, add it to the task so that i can search by pr id in tasks"). Added by the session's
    /// PostToolUse hook when a `gh pr create` prints the new pull request's link (TaskPullRequests.Created), or by the
    /// session itself with `task pr &lt;url&gt; --session &lt;id&gt;`, through TaskBoard.AddPullRequest. What it is for: the
    /// tasks panel's search finds the task by the pull request's number (TaskSearch), in every section, closed included,
    /// and the task window lists them as links. An init property like the flags, stored as an optional `pullRequests`
    /// list of URLs; absent in a file means none.
    /// </summary>
    public IReadOnlyList<PullRequestLink> PullRequests { get; init; } = [];

    /// <summary>
    /// The GitHub issues on the task, oldest first, each once (Deskbar task 4c1efc97, TaskIssues): the shared task space
    /// where a business user's Claude and an executor's Claude talk for their people. One the task's session filed
    /// (`gh issue create`, seen by the PostToolUse hook) is on the filing side; one added with `task issue &lt;url&gt;` is
    /// on the picking-up side. Deskbar asks GitHub about each open one every minute (IssueWatchPoll), and each entry
    /// remembers the newest comment seen and whether it closed, so a restart neither replays nor loses a comment. Stored
    /// as an optional `issues` list; absent in a file means none.
    /// </summary>
    public IReadOnlyList<TaskIssue> Issues { get; init; } = [];

    /// <summary>
    /// The task's DEPLOY pull requests, oldest first, each once (task 1565789d). Petre, on an iam.ge task whose release
    /// build opened a pull request in the stacks repository that he had to merge before redeploying in Portainer: "we need
    /// to watch that pr as the deploy pr". Such a pull request is not the task's own work: the session did not open it
    /// (CI did, so the `gh pr create` hook never saw it), it lives in another repository, and its merge is the step BEFORE
    /// the deploy, not the deploy. So it is kept apart from <see cref="PullRequests"/>: the minute poll (RepoWatch) asks
    /// GitHub about it and tells the session once when it is merged or closed, even when it was merged already by the time
    /// it was registered, but never asks the session to rebase it, never follows its merge commit's runs, never counts it
    /// for the merged ring (RunningChanges), and its merge does not settle the question that links it, since that
    /// question usually goes on to ask for the redeploy (AskedPullRequests.Watched). It DOES count as the task's change
    /// for the deploy checks (task a193f19f, DeployNotices.Recorded): DeployWaits and the deploy notices wake the session
    /// once it has ended and is not reported deployed, as for a merged pull request of its own. Added by
    /// `task pr &lt;url&gt; --deploy`, through TaskBoard.AddDeployPullRequest; stored as an optional `deployPullRequests`
    /// list of URLs.
    /// </summary>
    public IReadOnlyList<PullRequestLink> DeployPullRequests { get; init; } = [];

    /// <summary>
    /// The keys (PullRequestLink.Key) of the <see cref="DeployPullRequests"/> whose merge or close the session has been
    /// told (task 1565789d). Saved, unlike the minute poll's memory, so a restart of Deskbar does not tell the session the
    /// same merge again: a told deploy pull request leaves the poll for good. Written by TaskBoard.DeployPullRequestsEnded;
    /// stored as an optional `deployPullRequestsEnded` list.
    /// </summary>
    public IReadOnlyList<string> DeployPullRequestsEnded { get; init; } = [];

    /// <summary>
    /// The keys (PullRequestLink.Key) of the task's merged pull requests whose deploy it has been told about (Deskbar task
    /// c5629563, DeployNotices: TOLD ONCE PER PULL REQUEST): a deploy another task reported at least DeployNotices.Margin
    /// after the merge, so it held the pull request. No later deploy report tells the task about these again. Saved, so a
    /// restart of Deskbar (several a day) does not tell every waiting session about the next deploy once more. Written by
    /// TaskBoard.DeployNoticed; stored as an optional `deployNoticed` list.
    /// </summary>
    public IReadOnlyList<string> DeployNoticed { get; init; } = [];

    /// <summary>
    /// The line a session last wrote, or none (Tasks.SessionLine, Deskbar-reports #203). It outlives the lines Deskbar writes
    /// over <see cref="StatusLine"/> while a start waits, and comes back once a session joins. Written by
    /// TaskBoard.SetSessionLine; stored as an optional `sessionLine`.
    /// </summary>
    public Maybe<SessionLine> SessionLine { get; init; }

    /// <summary>
    /// Whether the status line is one an earlier run left and the present session has not replaced or confirmed.
    /// </summary>
    public bool ShowsCarriedLine => SessionLine.HasValue && SessionLine.Value.Carried && StatusLine == SessionLine.Value.Text;

    /// <summary>
    /// The recorded pull requests reported running where their app is deployed, oldest first, each once (task 8470d176,
    /// phase 2; Petre: "it's not about deskbar only, but all other software tasks"). Deskbar checks its own repository by
    /// itself against the build it runs, but it cannot see another app's servers, so the session that did the work checks
    /// the deployed app's logs or health page for the version carrying the merge and reports it (`task deployed`), or
    /// Petre marks it by hand ("Mark deployed" on a line's menu). Written only by TaskBoard.MarkDeployed. What it is for:
    /// a Done task's tick stays a hollow ring until each of its pull requests outside this build's repository is here
    /// (RunningChanges.Of). An init property like PullRequests, stored as an optional `deployed` list; absent means none.
    /// </summary>
    public IReadOnlyList<DeployedPullRequest> Deployed { get; init; } = [];

    // THE SESSION CANNOT TELL WHETHER IT DEPLOYED (task 485ba96b, 2026-11-28). Petre: "if the task has no way of knowing if
    // it's been deployed, show a chip for not knowing, not a question mark, and state that the session has no access to
    // logs or whatever else it needs to identify whether deploy was successful". A session whose change runs somewhere it
    // cannot see (no logs, no health page, no deploy output it can reach) had two ways out, both wrong: ask "did it
    // deploy?", which drew the "?" bubble for a check rather than a decision, or report a deploy it never saw. Now it says
    // so (`task deployed - --unknown`, the reason on stdin), the task's delivery is DeliveryStage.Unchecked (a mark of its
    // own on every surface, with the reason as its words), and the session may finish with `task done`: the deploy step
    // is as settled as the session can make it. A later deploy report (the session's, or "Mark deployed") clears it.
    /// <summary>
    /// Why the task's session cannot tell whether its change was deployed, and when it said so, or none (task 485ba96b,
    /// the comment above). Written only by TaskBoard.MarkDeployUnknown and cleared by TaskBoard.MarkDeployed. Stored as the
    /// optional `deployUnknown` and `deployUnknownAt`; absent means none.
    /// </summary>
    public Maybe<DeployUnknownReport> DeployUnknown { get; init; }

    /// <summary>
    /// How Deskbar checks this task's deploy by itself, with no session, or none (Deskbar task 30a1e404, DeployRecipe.cs;
    /// spec docs/superpowers/specs/2026-11-29-deploy-recipes-design.md). Set by `task deploy-check` through
    /// TaskBoard.SetDeployRecipe (a second one replaces the first), and moved to Matched or Dropped only by
    /// DeployRecipeWatch through TaskBoard.RecipeMatched and RecipeDropped. Kept once matched or dropped, as the record.
    /// While it is live the task costs no session wake: DeployWaits, DeployNotices and StalledTasks leave it alone, and a
    /// question Deskbar settles on it wakes nobody (TaskService). Stored as an optional `deployRecipe` object.
    /// </summary>
    public Maybe<DeployRecipe> DeployRecipe { get; init; }

    /// <summary>Whether Deskbar checks this task's deploy itself right now (<see cref="DeployRecipe"/> is live).</summary>
    public bool HasLiveRecipe => DeployRecipe.HasValue && DeployRecipe.Value.IsLive;

    /// <summary>
    /// The task this one duplicates, or none (task links, docs/superpowers/specs/2026-11-25-task-links-design.md; Petre:
    /// "introduce a duplicate status in tasks"). Set only together with Closed, by TaskBoard.MarkDuplicate: a duplicate is
    /// a kind of close, so every rule about closed tasks holds for it unchanged, and the views say "Duplicate" where they
    /// would say "Closed" (<see cref="IsDuplicate"/>). Any change that opens the task again drops it (TaskBoard.Unmarked).
    /// An init property like ParentId, stored as an optional `duplicateOf`; a link naming a task that no longer exists
    /// reads as a plain close.
    /// </summary>
    public Maybe<Guid> DuplicateOf { get; init; }

    /// <summary>
    /// The tasks this one was linked to as related (task links spec; Petre: "also introduce related to"). Stored on the
    /// task the link was made FROM only, and read both ways by TaskBoard.RelatedOf, so a link never has two copies to
    /// disagree. An init property, stored as an optional `related` array; absent in a file means none.
    /// </summary>
    public IReadOnlyList<Guid> Related { get; init; } = [];

    /// <summary>
    /// The task whose work fixed this one, or none (Deskbar task 29187cc1, Petre on a task another task's pull request
    /// had fixed: "if this is fixed, it should have been closed too" and "both tasks should mention eachother"). Stored on
    /// the FIXED task only, and read the other way by TaskBoard.FixesOf, as Related is, so the link has one copy. Set by
    /// a session (`task fixes` from the fixing side, `task fixed-by` from the fixed one), by Petre's "Fixed by…", and by
    /// Deskbar when a merged pull request's body lists the task on a "Fixes" line (FixLinks). Unlike DuplicateOf it
    /// survives a reopen: it records what happened, and a fix that did not hold is still the task that tried. When the
    /// fixing task is reported deployed, this one is marked deployed with the same evidence and closed
    /// (TaskService.CloseFixed). An init property, stored as an optional `fixedBy`; absent in a file means none.
    /// </summary>
    public Maybe<Guid> FixedBy { get; init; }

    /// <summary>
    /// The sessions that joined this task while another running session held it, and handed the user's words to that
    /// session instead of working on it (Deskbar task dc117467, TaskBoard.HandOver). Each with its folder, Joined and
    /// Ended both the moment it stood down.
    ///
    /// KEPT APART FROM <see cref="Sessions"/> ON PURPOSE (review of the branch, finding 3). The first build kept them in
    /// Sessions, ended and marked; but a stood-down session is the task's NEWEST entry, and the keeper's resumes and limit
    /// restarts, keep-warm, Hold and the reserve stop all take the newest session before they filter, so the real holder
    /// dropped out of every one of them. Here no reader of Sessions sees them, and SessionStart, /clear and the poll find
    /// nothing to bring back. Their one reader is "is this session known?" (TaskBoard.Knows): a running session no task
    /// knows is adopted as a task of its own, which a stood-down session must not be. An init property, stored as an
    /// optional `handedOver` array; absent in a file means none.
    /// </summary>
    public IReadOnlyList<TaskSession> HandedOver { get; init; } = [];

    /// <summary>
    /// Deskbar has offered to move this task to the workspace its work belongs to (Deskbar task bfa53bb3, MisfiledTasks).
    /// The offer is made once per task and never again, whatever the user answered: "Keep it here" needs no record of its
    /// own, because this mark already keeps the offer from coming back. An init property, stored as an optional flag;
    /// absent in a file means never offered.
    /// </summary>
    public bool MoveOffered { get; init; }

    /// <summary>
    /// The ids of tasks that are gone and whose session works on this one now, the latest first (Deskbar-reports #181,
    /// #183, #184). Two things put one here: the user deleted a task while its session ran, and Deskbar (or the session)
    /// made this task for that session; or the placeholder Deskbar had made for a session went when it joined this task
    /// (TaskBoard.WithoutSessionElsewhere). TaskBoard.Find reads them, so an id a session, a link or a pull request still
    /// carries leads here instead of to "No task with id". An init property, stored as an optional `formerIds` array;
    /// absent in a file means none.
    /// </summary>
    public IReadOnlyList<Guid> FormerIds { get; init; } = [];

    /// <summary>
    /// The deleted task whose keep-warm seal this one carries, or none for its own (KeepWarmSeal). Set only on a task that
    /// took a deleted one's place: its session was briefed with that task's seal, and a round with any other seal is one
    /// it was told to ignore. An init property, stored as an optional `sealId`; absent in a file means its own.
    /// </summary>
    public Maybe<Guid> SealId { get; init; }

    /// <summary>The id the keep-warm seal is made from: the task's own, or the one it took over (<see cref="SealId"/>).</summary>
    public Guid SealedAs => SealId.GetValueOrDefault(Id);

    /// <summary>A closed task that duplicates another: the views call it "Duplicate", not "Closed".</summary>
    public bool IsDuplicate => Status == TaskStatus.Closed && DuplicateOf.HasValue;

    /// <summary>Covey's quadrant the two flags name (TaskOrder.cs).</summary>
    public Quadrant Quadrant => QuadrantOf.Flags(Important, Urgent);

    /// <summary>
    /// A task is Claude's when at least one session has worked on it. Derived, never stored: a session joining one of
    /// Petre's notes is exactly what makes it Claude's work (spec, "joining a note").
    /// </summary>
    public bool IsClaudes => Sessions.Count > 0;

    /// <summary>Every status but Closed: an open task belongs on the bar's list and the window's default view.</summary>
    public bool IsOpen => Status != TaskStatus.Closed;

    /// <summary>Whether a session is still running on it; a task whose sessions all ended says "no live session".</summary>
    public bool HasLiveSession => Sessions.Any(s => s.IsLive);
}
