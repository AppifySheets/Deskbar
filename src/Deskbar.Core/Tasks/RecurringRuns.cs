using System.Globalization;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// Recurring tasks (task 0b78269e, spec docs/superpowers/specs/2026-11-26-recurring-tasks-design.md). A repeating task
// starts a quiet Claude session each time its NextRun passes. This file holds what the board and the sweep both need to
// agree on: the two questions a task asks when a run cannot start (and how to recognise them, so setting the repeat
// again can answer them), and the note left on the thread when a run is skipped. Task 4 adds the sweep itself here.
public static class RecurringRuns
{
    /// <summary>Asked when the folder a repeat's runs start in no longer exists.</summary>
    public const string FolderGoneQuestion = "This task repeats, but the folder its runs start in is gone. Set the repeat again with a folder (Repeat in its menu, or task repeat <id> <schedule> --folder <path>).";

    /// <summary>Asked when a run could not be started; the thread carries what Claude Code said.</summary>
    // Only setting the repeat again answers it (final review, item 3): "Wake now" does nothing on a task that is waiting
    // on Petre, so the question no longer offers it.
    // Each next time tries again by itself (Deskbar task 91dbb922), so nothing has to be done once the cause is gone.
    public const string StartFailedQuestion = "This task repeats, but its last run could not start; what Claude Code said is in the thread. Deskbar tries again at the next time. Set the repeat again once it can run to clear this sooner.";

    // The question as builds before task 91dbb922 asked it: a task may still wait on it after an update.
    const string OldStartFailedQuestion = "This task repeats, but its last run could not start; what Claude Code said is in the thread. Set the repeat again once it can run.";

    /// <summary>
    /// Whether a question is one of the two above. SetRepeat uses it: setting the repeat again is the answer to either, so
    /// a task waiting on one goes back to Backlog. Any other question is Petre's to answer and stays.
    /// </summary>
    public static bool IsRepeatQuestion(Maybe<string> question) =>
        question.HasValue && question.Value is FolderGoneQuestion or StartFailedQuestion or OldStartFailedQuestion;

    /// <summary>
    /// Whether a recurring task's run is over although the task still says In progress: no session of it is live, and its
    /// LATEST session (by Joined, the one SessionKeeper would resume) was ended by the user (End, End all sessions),
    /// replaced by /clear or moved to another task. Nothing resumes such a session (TaskSession.EndedByUser, Replaced,
    /// Moved), so the run would otherwise stay "in progress" for ever and every later occurrence would be skipped
    /// (Deskbar task cc981378). Only the latest counts because every run joins a fresh session and the earlier runs'
    /// sessions stay on the task merely ended (measured: 22, 36 and 4 of them on the live recurring tasks). A latest
    /// session that merely ended (a crash, a reboot, a closed terminal) does not count: the keeper resumes it in its turn,
    /// so that run is still in flight. A task with no session at all does not count either: it was set In progress by
    /// hand, and what to do with it is the user's call.
    /// </summary>
    public static bool RunIsOver(TaskItem task) =>
        !task.Sessions.Any(s => s.IsLive)
        && task.Sessions.MaxBy(s => s.Joined) is { } latest && (latest.EndedByUser || latest.Replaced || latest.Moved);

    /// <summary>The thread note for an occurrence skipped because the repeat's folder is gone.</summary>
    public static string FolderGoneNote(string folder) => $"Scheduled run skipped: {folder} no longer exists.";

    // AN OCCURRENCE SKIPPED BECAUSE THE LAST RUN IS STILL GOING SAYS SO (Deskbar-reports #118, Deskbar task 69f8d16e).
    // Rules 3 and 4 below used to drop such an occurrence with a trace line only: an hourly check whose 07:42 run was still
    // working at 09:45 lost its 08:42 and 09:42 runs, and neither the user nor the parent task overseeing it heard a word.
    // Now every such skip leaves a folded line on the task's thread (there to open, asking nothing), naming the time that
    // was skipped and how long the run has gone on, and the FIRST skip of a run also wakes the parent task's session, if
    // the task has an open parent: the parent is the one that oversees the repeat and can decide whether a run that long
    // is a problem. Later skips of the same run only add their line, so a run stuck overnight costs the parent one turn,
    // not one an hour. Since task 91dbb922 only a run that is really working skips one, and the user gets an alert too. Which skip is the first is read from the thread itself (OverrunPrefix after the run began), so it
    // needs no state of its own and survives a restart.

    /// <summary>How every overrun note begins; <see cref="Decide"/> finds the earlier skips of a run by it.</summary>
    public const string OverrunPrefix = "Scheduled run of ";

    /// <summary>
    /// The folded thread line for an occurrence skipped because the last run is still going: the time skipped, and when
    /// the run began and how long it has gone on, when that is known (a start still in flight has no session yet).
    /// Times are in the user's zone; a day other than the skip's own is named, so a run going past midnight reads right.
    /// </summary>
    public static string OverrunNote(DateTimeOffset due, Maybe<DateTimeOffset> since, DateTimeOffset now, TimeZoneInfo zone) =>
        $"{OverrunPrefix}{Clock(due, now, zone)} skipped: " + Going("the", since, now, zone);

    // What holds the occurrence, in words. A known start: that run, and how long it has gone on. No start known (a start
    // still in flight, a task set In progress by hand with no session, or a Claude Code row still listed for a run whose
    // session the board already ended): only that a run of it still counts as going, since anything more would be a guess.
    static string Going(string article, Maybe<DateTimeOffset> since, DateTimeOffset now, TimeZoneInfo zone) =>
        since.Map(s => $"{article} run that began at {Clock(s, now, zone)} is still going, {Took(now - s)} so far.")
            .GetValueOrDefault($"{article} last run still counts as going (a session of it is listed, or it is In progress).");

    /// <summary>
    /// What the parent task's session is told on a run's first skipped occurrence: which subtask, the time skipped, how long
    /// its run has gone on, and that the later skips of this run go on the subtask's thread only.
    /// </summary>
    public static string OverrunNudge(TaskItem task, DateTimeOffset due, Maybe<DateTimeOffset> since, DateTimeOffset now, TimeZoneInfo zone) =>
        $"Your subtask {task.Id} \"{task.Title}\" repeats, and its run due at {Clock(due, now, zone)} was skipped: "
        + Going("its", since, now, zone)
        + " Deskbar starts one run of a task at a time, so each later time this run is still going is skipped too, with a"
        + " folded line on the subtask's thread and no further message to you. Look at the subtask if a run this long is"
        + " not what you expect of it.";

    // "08:42", or "Mon 08:42" when that moment is not on the same local day as now.
    static string Clock(DateTimeOffset at, DateTimeOffset now, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(at, zone);
        var today = TimeZoneInfo.ConvertTime(now, zone);
        // Invariant culture: the thread is written in English whatever the machine's culture names its days.
        return local.ToString(local.Date == today.Date ? "HH:mm" : "ddd HH:mm", CultureInfo.InvariantCulture);
    }

    // "2h 03m", or "45m" under an hour.
    static string Took(TimeSpan span) =>
        span < TimeSpan.Zero ? "0m"
        : span.TotalHours >= 1 ? $"{(int)span.TotalHours}h {span.Minutes:00}m"
        : $"{span.Minutes}m";

    // When the run that is still going began: the latest session's first join, if that session is live or the task is
    // still In progress (a session that merely ended is resumed by the keeper, so the run it began is the one going on).
    // Otherwise none: what holds the occurrence is a start still in flight (RecurringRunner's `starting`), whose session
    // has not joined yet, and the latest session on the task belongs to an earlier run.
    static Maybe<DateTimeOffset> RunSince(TaskItem task) =>
        task.Sessions.MaxBy(s => s.Joined) is { } latest && (latest.IsLive || task.Status is TaskStatus.InProgress)
            ? Maybe.From(latest.FirstJoined.GetValueOrDefault(latest.Joined))
            : Maybe<DateTimeOffset>.None;

    // Whether this run already had an occurrence skipped: an overrun note of Deskbar's on the thread since the run began.
    // With no known start there is no "this run" to count from, so it answers yes and the parent is not told at all (review
    // of the branch): a task set In progress by hand with no session, or a listed row of a session the board already
    // ended, would otherwise wake the parent at every occurrence for as long as it lasted. The thread line still says it.
    static bool SkippedBefore(TaskItem task, Maybe<DateTimeOffset> since) =>
        since.HasNoValue || task.Comments.Any(c =>
            c.ByDeskbar && c.At >= since.Value && c.Markdown.StartsWith(OverrunPrefix, StringComparison.Ordinal));

    // The task's parent, when it has one that is open: the task told about a run's first skip.
    static Maybe<TaskItem> OpenParent(TaskBoard board, TaskItem task) =>
        task.ParentId.Bind(id => board.Tasks.TryFirst(t => t.Id == id && t.IsOpen));

    // --- a run that holds the next one up (Deskbar task 91dbb922) -------------------------------------------------------
    //
    // THE USER: "we need hourly checks even if previous ones had a question or didn't end", "and i need to be alerted". An
    // hourly check finished at 20:29, its session stayed listed, and the next eight checks were dropped, each with a folded
    // line nobody opened (Deskbar-reports #190; #148 is the same with a run left In progress for weeks). So a run that is
    // due now STARTS, and what is left of the last run makes way for it:
    //   * the last run is not working (finished, gone quiet, waiting on an answer, or silent for StuckAfter in the middle of
    //     a turn): Deskbar ends its session and starts the new run (TakeOver). Two sessions cannot share a task
    //     (TaskBoard.Holder makes the second one stand down), so ending the old one is the only way the new one can work;
    //   * it asked the user something: the question stays open in front of them through the new run (TaskBoard.Join,
    //     MarkDone), it only no longer holds the schedule;
    //   * it is really working: it is left alone, since ending it would throw its work away and a job that takes longer
    //     than its interval would never finish once. That is the one ordinary skip left, and it is an alert.
    // AN ALERT is a question of Deskbar's on the task, because a question is what already reaches the user everywhere: the
    // bar, the Inbox, the chime, and the project's assistant (AssistantWakes), which passes it on. It asks for no answer and
    // goes by itself with the run it is about (WithoutAlert: the next session's join, the run's done, its session's end).
    // One alert stands at a time: later skips add their folded line only. It never replaces a question of the task's own.

    /// <summary>How long a run may show no sign of life in the middle of a turn before the next run takes over.</summary>
    // As long as BackgroundWork.StaleAfter gives a silent helper: a command in the foreground may run ten minutes.
    public static readonly TimeSpan StuckAfter = TimeSpan.FromMinutes(30);

    /// <summary>How lately a session open in a window must have shown a sign of life to count as in use by the user.</summary>
    public static readonly TimeSpan InUseWithin = TimeSpan.FromMinutes(10);

    /// <summary>How lately an In progress run wrote its transcript to count as working though its turn reads as over.</summary>
    // Another program's Stop hook that blocks the stop leaves a running turn counted as ended (ClaudeRunning's header).
    public static readonly TimeSpan WroteWithin = TimeSpan.FromMinutes(2);

    /// <summary>
    /// What the last run is doing, from what the App reads off the machine. <paramref name="held"/>: a session of the task
    /// still runs or is listed. <paramref name="working"/>: one is in a turn, helpers of its own included.
    /// <paramref name="waitsOnOwnJob"/>: one waits on a command or a watch it started; that is work only while the run is
    /// not finished. <paramref name="lastSign"/>: its transcript's last write, none when it cannot be read here (a session
    /// on a server), and then nothing is called stuck.
    /// </summary>
    public static RunPresence PresenceOf(TaskItem task, bool held, bool working, bool waitsOnOwnJob, bool windowOpen,
        Maybe<DateTimeOffset> lastSign, DateTimeOffset now) =>
        !held ? RunPresence.None
        : working || waitsOnOwnJob && !RunFinished(task)
            ? lastSign.Map(at => now - at >= StuckAfter).GetValueOrDefault(false) ? RunPresence.Idle : RunPresence.Working
        // The user may be talking to a finished run in its window: not closed under them while they do.
        : windowOpen && lastSign.Map(at => now - at < InUseWithin).GetValueOrDefault(false) ? RunPresence.Working
        : task.Status is TaskStatus.InProgress && lastSign.Map(at => now - at < WroteWithin).GetValueOrDefault(false) ? RunPresence.Working
        : RunPresence.Idle;

    // Deskbar itself paused the run in the middle of its work, for the usage limits or a busy machine, and carries it on.
    // A new run would only wait behind the same hold, with the paused conversation given up for it. Only the lines that
    // say it still waits: one already told to carry on is judged by what it does.
    static bool Paused(TaskItem task) =>
        task.Status is TaskStatus.InProgress or TaskStatus.WaitingOnYou && !task.IsBetweenRuns
        && (ReserveStop.StoppedForLimits(task.StatusLine) || task.StatusLine.StartsWith(BusyPause.Line, StringComparison.Ordinal)
            || task.StatusLine.StartsWith(BusyPause.ReapLine, StringComparison.Ordinal));

    /// <summary>
    /// Whether something of the last run must be ended before a new one can start: a session still there, or an In progress
    /// run whose latest session merely ended, which the keeper would otherwise resume beside the new one.
    /// </summary>
    public static bool RunToEnd(TaskItem task, RunPresence presence) =>
        presence != RunPresence.None
        || task.Status is TaskStatus.InProgress && task.Sessions.MaxBy(s => s.Joined) is { } latest && StillTheTasks(latest);

    /// <summary>The sessions a takeover ends: every live one, the listed ones, and the latest, which the keeper resumes.</summary>
    public static IReadOnlyList<TaskSession> SessionsToEnd(TaskItem task, Func<TaskSession, bool> listed)
    {
        var latest = task.Sessions.MaxBy(s => s.Joined);
        return task.Sessions.Where(s => StillTheTasks(s) && (s.IsLive || s == latest || listed(s))).ToList();
    }

    /// <summary>Not ended by the user (or by a takeover), replaced by /clear or moved: a session that can still act here.</summary>
    public static bool StillTheTasks(TaskSession session) => !session.EndedByUser && !session.Replaced && !session.Moved;

    /// <summary>How every alert begins (<see cref="IsAlert"/> knows one by it).</summary>
    public const string SkippedPrefix = "A scheduled run was skipped. ";
    public const string WaitsPrefix = "A scheduled run has not started. ";

    /// <summary>Whether a question is one of Deskbar's alerts about a held up run (above), which nobody has to answer.</summary>
    public static bool IsAlert(Maybe<string> question) =>
        question.HasValue && (question.Value.StartsWith(SkippedPrefix, StringComparison.Ordinal)
            || question.Value.StartsWith(WaitsPrefix, StringComparison.Ordinal));

    /// <summary>The alert for a time skipped because the last run is still working.</summary>
    public static string OverrunAlert(DateTimeOffset due, Maybe<DateTimeOffset> since, DateTimeOffset now, TimeZoneInfo zone) =>
        $"{SkippedPrefix}The {Clock(due, now, zone)} run did not start: "
        + since.Map(s => $"the run that began at {Clock(s, now, zone)} is still working, {Took(now - s)} so far.")
            .GetValueOrDefault("the last run is still working.")
        + " Deskbar tries again at the next time, and this goes once that run finishes. To start over now, end its session and press Wake now.";

    /// <summary>The alert for a time skipped because the last run's session could not be ended.</summary>
    public static string NotEndedAlert(DateTimeOffset due, string why, DateTimeOffset now, TimeZoneInfo zone) =>
        $"{SkippedPrefix}The {Clock(due, now, zone)} run did not start: Deskbar could not end the last run's session ({why.Trim().TrimEnd('.')})."
        + " Deskbar tries again at the next time. To start one sooner, end that session and press Wake now.";

    /// <summary>The alert for a run still waiting for its turn, or paused by Deskbar, when the next one is due; <paramref name="line"/> is its status line.</summary>
    public static string StartWaitsAlert(DateTimeOffset due, string line, DateTimeOffset now, TimeZoneInfo zone) =>
        $"{WaitsPrefix}The {Clock(due, now, zone)} run is due and the one before it still waits: {line.Trim().TrimEnd('.')}."
        + " That one goes on by itself once it can. To start a run now, press Wake now.";

    /// <summary>The folded line for a run that took over from the last one.</summary>
    public static string TakeOverNote(DateTimeOffset due, Maybe<DateTimeOffset> since, DateTimeOffset now, TimeZoneInfo zone) =>
        since.Map(s => $"Deskbar ended the session of the run that began at {Clock(s, now, zone)}, which was no longer working,")
            .GetValueOrDefault("Deskbar ended the last run's session, which was no longer working,")
        + $" so the {Clock(due, now, zone)} run could start.";

    /// <summary>
    /// The task without Deskbar's alert, when it waits on one: back where the run it was about left it (In progress while a
    /// session is live, else between runs), Claude's again, the alert folded in the thread. Any other task as it is.
    /// </summary>
    public static TaskItem WithoutAlert(TaskItem task, DateTimeOffset now) =>
        task.Status is TaskStatus.WaitingOnYou && IsAlert(task.Question)
            ? task with
            {
                Status = task.Sessions.Any(s => s.IsLive) ? TaskStatus.InProgress : TaskStatus.Backlog,
                Question = Maybe<string>.None, Assignee = Assignee.Claude,
                Comments = task.Comments.Select(c => c.Asks && c.ByDeskbar && c.Settled.HasNoValue ? c with { Settled = now } : c).ToArray(),
            }
            : task;

    /// <summary>
    /// Whether the open question was asked before the run that now finishes and nobody has answered it: that run's done must
    /// not take it from the user (TaskBoard.MarkDone). A question the run itself asked goes with its done, as before.
    /// </summary>
    public static bool QuestionOutlivesRun(TaskItem task) =>
        task.Status is TaskStatus.WaitingOnYou && task.Question.HasValue && !IsAlert(task.Question) && !IsRepeatQuestion(task.Question)
        && RepliedTasks.AskedAt(task) is var asked
        && task.Sessions.MaxBy(s => s.Joined) is { } latest && latest.FirstJoined.GetValueOrDefault(latest.Joined) > asked
        && !task.Comments.Any(c => MemoryStops.IsUsersReply(c) && c.At > asked);

    /// <summary>
    /// Whether the task's last run finished and nothing has begun since: the task is between runs, or it waits on the user
    /// only for a question that is not that run's (an earlier run's, or one of Deskbar's own about a run that did not
    /// start) and the run has said `task done`. Its session then has no work left, so it is not kept warm
    /// (KeepWarm.Candidates), and the next run ends it without a word (Deskbar-reports #216: an hourly check with an old
    /// question open was warmed after every run and then called "no longer working" five times in a row).
    /// </summary>
    // Not finished any more once a newer session joins (a new run), the finished session asks something itself, or the user
    // writes on the task: his words are that session's to read.
    public static bool RunFinished(TaskItem task) =>
        task.IsBetweenRuns
        || task is { Repeat.HasValue: true, Status: TaskStatus.WaitingOnYou, RunDoneAt: { HasValue: true, Value: var done } }
            && task.Sessions.MaxBy(s => s.Joined) is { } latest && done >= latest.FirstJoined.GetValueOrDefault(latest.Joined)
            && (done >= RepliedTasks.AskedAt(task) || IsAlert(task.Question) || IsRepeatQuestion(task.Question))
            && !task.Comments.Any(c => MemoryStops.IsUsersReply(c) && c.At > done);

    // THE SWEEP'S DECISION (task 0b78269e, plan task 4). Pure: the runner asks the machine the two questions it passes in,
    // applies what comes back and never decides anything itself, so every rule below is testable without a disk, a process
    // or a clock.
    //
    // Rules, in this order, for each OPEN task that has a repeat (a closed task gets nothing, however late):
    //   1. No NextRun yet            -> Schedule (the next occurrence worked out from now and stored).
    //   2. NextRun still ahead       -> nothing.
    //   3. The user holds the task   -> Skip, without a word: they said "not now" (ReserveStop.HeldByHand).
    //      This rule and rule 5 are not asked for a run the user wants now (`byUser`: Wake now, their comment): it goes.
    //   4. The last run is working   -> Overrun: skipped, never queued (a queue would answer a long run with a burst of runs
    //      behind it), said on the thread, alerted, and the open parent's session told on the run's first skip.
    //   5. The run before still waits for its turn (UsagePace.StartQueuedLine), or Deskbar paused it (Paused) -> StartWaits: an alert, and that start stays
    //      the one that goes.
    //   6. The folder is missing     -> FolderGone; once asked, Skip while it stays missing.
    //   7. Something of the last run is left (RunToEnd) -> TakeOver: end it, then start.
    //   8. Otherwise                 -> Start, carrying the repeat so exactly what was scheduled starts.
    // A question, the user's to answer or one of the two above, is no reason to skip: a start that failed is tried again at
    // every time, and a folder that came back runs again by itself. A Done task between runs reaches rule 8: a recurring
    // task's done ends a run, it does not end the task.
    //
    // No skip moves NextRun here: the runner re-schedules from now (spec: no catch-up, ever), which is also why six missed
    // hours make ONE Start and not six.
    public static IReadOnlyList<RunDecision> Plan(
        TaskBoard board, DateTimeOffset now, Func<TaskItem, RunPresence> presence, Func<string, bool> folderExists,
        Func<Guid, bool>? byUser = null) =>
        board.Tasks
            .Where(t => t.IsOpen && t.Repeat.HasValue)
            .Select(t => Decide(board, t, now, presence, folderExists, byUser?.Invoke(t.Id) == true))
            .OfType<RunDecision>()
            .ToList();

    static RunDecision? Decide(TaskBoard board, TaskItem task, DateTimeOffset now, Func<TaskItem, RunPresence> presence, Func<string, bool> folderExists, bool byUser) =>
        task.NextRun.HasNoValue ? new RunDecision.Schedule(task.Id)
        : task.NextRun.Value > now ? null
        : !byUser && ReserveStop.HeldByHand(task.StatusLine) ? new RunDecision.Skip(task.Id, "the user holds the task")
        // Asked once, and only for a task that is due: the App looks at transcripts for it.
        : DecideDue(board, task, presence(task), folderExists, byUser);

    static RunDecision DecideDue(TaskBoard board, TaskItem task, RunPresence found, Func<string, bool> folderExists, bool byUser) =>
        found == RunPresence.Working ? Overrun(board, task)
        : !byUser && (Paused(task) || found == RunPresence.None && task.StatusLine.StartsWith(UsagePace.StartQueuedLine, StringComparison.Ordinal))
            ? new RunDecision.StartWaits(task.Id, task.NextRun.Value, task.StatusLine)
        : !folderExists(task.Repeat.Value.Folder)
            ? task.Status is TaskStatus.WaitingOnYou && task.Question == FolderGoneQuestion
                ? new RunDecision.Skip(task.Id, "its folder is still gone")
                : new RunDecision.FolderGone(task.Id, task.Repeat.Value.Folder)
        : RunToEnd(task, found) ? new RunDecision.TakeOver(task.Id, task.Repeat.Value, task.NextRun.Value, RunSince(task)) { Finished = RunFinished(task) }
        : new RunDecision.Start(task.Id, task.Repeat.Value);

    static RunDecision.Overrun Overrun(TaskBoard board, TaskItem task)
    {
        var since = RunSince(task);
        var parent = SkippedBefore(task, since) ? Maybe<TaskItem>.None : OpenParent(board, task);
        return new RunDecision.Overrun(task.Id, task.NextRun.Value, since, parent.Map(p => p.Id))
        {
            // A parent that repeats itself and sleeps between its own runs is written to, not woken (review of the branch):
            // a message to a task between runs makes the comment waker start it a fresh, unscheduled run (WakePlan.FreshRun),
            // and that run would not even see the message, which never reached the parent's thread. A folded line there is
            // read by its next scheduled run instead. TaskService.TellTheBuilder leaves such a parent out for the same reason.
            ParentBetweenRuns = parent.Map(p => p.IsBetweenRuns).GetValueOrDefault(false),
        };
    }
}

/// <summary>What the last run of a recurring task is doing (RecurringRuns.PresenceOf).</summary>
public enum RunPresence
{
    /// <summary>No session of it is there.</summary>
    None,

    /// <summary>A session is there and does nothing, or has been silent too long: the next run may take over.</summary>
    Idle,

    /// <summary>It is working, or the user is using its session: left alone.</summary>
    Working,
}

/// <summary>What the sweep decided for one recurring task (RecurringRuns.Plan).</summary>
public abstract record RunDecision(Guid TaskId)
{
    /// <summary>Start a run now with this repeat's model and folder.</summary>
    public sealed record Start(Guid TaskId, TaskRepeat Repeat) : RunDecision(TaskId);

    /// <summary>End what is left of the last run (since <paramref name="Since"/>, when known), then start this one.</summary>
    public sealed record TakeOver(Guid TaskId, TaskRepeat Repeat, DateTimeOffset Due, Maybe<DateTimeOffset> Since) : RunDecision(TaskId)
    {
        /// <summary>That run finished (RecurringRuns.RunFinished): only its idle session is left, so the thread says nothing.</summary>
        public bool Finished { get; init; }
    }

    /// <summary>The run before still waits for its turn (<paramref name="Line"/>, its status line): alert, start nothing more.</summary>
    public sealed record StartWaits(Guid TaskId, DateTimeOffset Due, string Line) : RunDecision(TaskId);

    /// <summary>The occurrence is dropped for this reason; the keeper schedules the next one from now.</summary>
    public sealed record Skip(Guid TaskId, string Why) : RunDecision(TaskId);

    /// <summary>
    /// The occurrence due at <paramref name="Due"/> is dropped because the last run is still going (since
    /// <paramref name="Since"/>, when known): the keeper schedules the next one from now, leaves the folded
    /// RecurringRuns.OverrunNote on the thread and, when <paramref name="TellParent"/> names a task (the open parent, on
    /// the run's first skip only, and only when the run's start is known), wakes that task's session with
    /// RecurringRuns.OverrunNudge, or, when the parent is a repeating task between its own runs
    /// (<see cref="ParentBetweenRuns"/>), leaves the same words folded on its thread for its next run.
    /// </summary>
    public sealed record Overrun(Guid TaskId, DateTimeOffset Due, Maybe<DateTimeOffset> Since, Maybe<Guid> TellParent) : RunDecision(TaskId)
    {
        /// <summary>The parent repeats and is between its runs: write to its thread rather than wake it.</summary>
        public bool ParentBetweenRuns { get; init; }
    }

    /// <summary>The repeat's folder no longer exists: ask the question, leave the note.</summary>
    public sealed record FolderGone(Guid TaskId, string Folder) : RunDecision(TaskId);

    /// <summary>The task repeats but has no NextRun: work one out from now.</summary>
    public sealed record Schedule(Guid TaskId) : RunDecision(TaskId);
}
