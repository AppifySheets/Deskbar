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
    public const string StartFailedQuestion = "This task repeats, but its last run could not start; what Claude Code said is in the thread. Set the repeat again once it can run.";

    /// <summary>
    /// Whether a question is one of the two above. SetRepeat uses it: setting the repeat again is the answer to either, so
    /// a task waiting on one goes back to Backlog. Any other question is Petre's to answer and stays.
    /// </summary>
    public static bool IsRepeatQuestion(Maybe<string> question) =>
        question.HasValue && question.Value is FolderGoneQuestion or StartFailedQuestion;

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
    // not one an hour. Which skip is the first is read from the thread itself (OverrunPrefix after the run began), so it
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

    // THE SWEEP'S DECISION (task 0b78269e, plan task 4). Pure: the keeper (a later task) asks the machine the two
    // questions it passes in, applies what comes back and never decides anything itself, so every rule below is testable
    // without a disk, a process or a clock.
    //
    // Rules, in this order, for each OPEN task that has a repeat (a closed task gets nothing, however late):
    //   1. No NextRun yet            -> Schedule (the keeper works the next occurrence out from now and stores it).
    //   2. NextRun still ahead       -> nothing.
    //   3. Waiting                   -> Skip, without a word: a question Petre has to answer, already in front of him.
    //      This also covers a task already waiting with either repeat question, so a folder that stays gone says so once
    //      and not on every sweep. It is checked before rules 4 and 5, so a waiting task's listed session tells no one.
    //   4. A session of it is listed, or it is In progress -> Overrun. At most one run per task: an occurrence that finds
    //      the last one alive or in flight (the keeper looks after an In progress run) is dropped, never queued, because a
    //      queue would answer a long run with a burst of runs behind it. It is dropped out loud, though (OverrunNote,
    //      Deskbar-reports #118): a folded line on the thread, and the open parent's session told on the run's first skip.
    //      EXCEPT an In progress run that is over (RunIsOver: every session of it ended by the user, cleared or moved to
    //      another task). Nothing resumes such a session, so the run can never end by itself, and skipping it would skip
    //      every later occurrence too, silently and for good (Deskbar task cc981378, 2026-12-15: the hourly overseer's
    //      session was ended by hand at 13:50, the task stayed In progress, came back as "No Claude session of this task
    //      can be reached", and the 14:48 run was skipped as "a run is already in progress"). Such a task goes on to rule 5
    //      and starts a fresh run, which reads the thread when it joins. TaskBoard.EndedByUser now also ends the run at
    //      once, so this branch mostly catches a task that was ended before that rule existed, or by /clear or a move.
    //   5. The folder is missing     -> FolderGone (the keeper asks the question and leaves a note on the thread).
    //   6. Otherwise                 -> Start, carrying the repeat so the keeper starts exactly what was scheduled.
    // A Done task between runs reaches rule 6: a recurring task's done ends a run, it does not end the task.
    //
    // Every skip is a skip, not a queue, and none of them moves NextRun here: the keeper re-schedules from now after a
    // skip (spec: no catch-up, ever), which is also why six missed hours make ONE Start and not six.
    public static IReadOnlyList<RunDecision> Plan(
        TaskBoard board, DateTimeOffset now, Func<TaskItem, bool> running, Func<string, bool> folderExists) =>
        board.Tasks
            .Where(t => t.IsOpen && t.Repeat.HasValue)
            .Select(t => Decide(board, t, now, running, folderExists))
            .OfType<RunDecision>()
            .ToList();

    static RunDecision? Decide(TaskBoard board, TaskItem task, DateTimeOffset now, Func<TaskItem, bool> running, Func<string, bool> folderExists) =>
        task.NextRun.HasNoValue ? new RunDecision.Schedule(task.Id)
        : task.NextRun.Value > now ? null
        // Waiting comes before the overrun rules: a task waiting on its user stays as quiet as it was, whether or not its
        // session is still listed, since the question already in front of the user says more than a skipped time would.
        : task.Status is TaskStatus.WaitingOnYou ? new RunDecision.Skip(task.Id, "the task is waiting on a question")
        : running(task) || task.Status is TaskStatus.InProgress && !RunIsOver(task) ? Overrun(board, task)
        : !folderExists(task.Repeat.Value.Folder) ? new RunDecision.FolderGone(task.Id, task.Repeat.Value.Folder)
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

/// <summary>What the sweep decided for one recurring task (RecurringRuns.Plan).</summary>
public abstract record RunDecision(Guid TaskId)
{
    /// <summary>Start a run now with this repeat's model and folder.</summary>
    public sealed record Start(Guid TaskId, TaskRepeat Repeat) : RunDecision(TaskId);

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
