using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE STATUS LOG (task 521d2b07; spec docs/superpowers/specs/2026-11-25-task-stats-design.md, "Where the history comes
// from"). Until this existed nothing recorded WHEN a task's status changed, so the stats could only guess a finish time
// from Raised and UpdatedAt. TaskBoard has a dozen paths that move a status (join, ask, answered, done, close, reopen,
// undo, a status by hand, a session's end, a parent reopened by its subtask...), and instrumenting each would leave the
// next one added to forget. So the log is written in ONE place, after the fact: TaskService.Commit hands this the board
// before and the board after every change, and each task whose status differs gets one entry. A task that is new on the
// board gets none (its Created already says when it began), and a deleted one is simply gone.
//
// WHO AND WHY (Deskbar task 7cbffc3d). Each entry also carries who moved it and, when known, why: the cause TaskService
// has in effect while the change runs (TaskService.Because, set by the control pipe, the hooks, the user's input and
// Deskbar's own rules), and a reason read off the change itself (a close that marked a duplicate). The task's page draws
// the entries that matter to a reader as centred lines in its chat (Shown, Line), and the status chip's tooltip gives the
// latest (Tip). Petre's pick on the mockup (option A): only closing, reopening, Done and Backlog get a line. In progress
// and Waiting on you flip with every question and answer, which the chat already shows as bubbles.
public static class TaskStatusLog
{
    /// <summary>
    /// <paramref name="after"/>, with a <see cref="StatusChange"/> appended to every task whose status differs from its
    /// status in <paramref name="before"/>. The same board instance when no status moved, so a caller can tell.
    /// <paramref name="cause"/> is who did it (none: nobody said), and <paramref name="reason"/> reads a reason off one
    /// task's change (the task before, the task after), which wins over the cause's own.
    /// </summary>
    public static TaskBoard Logged(TaskBoard before, TaskBoard after, DateTimeOffset at, Maybe<StatusCause> cause = default,
        Func<TaskItem, TaskItem, Maybe<string>>? reason = null)
    {
        var was = before.Tasks.ToDictionary(t => t.Id);
        bool Moved(TaskItem t) => was.TryGetValue(t.Id, out var old) && old.Status != t.Status;
        StatusChange Entry(TaskItem t) => new(at, was[t.Id].Status, t.Status)
        {
            By = cause.Map(c => c.By),
            Session = cause.Bind(c => c.Session),
            Why = (reason?.Invoke(was[t.Id], t) ?? Maybe<string>.None).Or(cause.Bind(c => c.Why)),
        };
        return after.Tasks.Any(Moved)
            ? new TaskBoard(after.Tasks.Select(t => Moved(t) ? t with { StatusLog = [.. t.StatusLog, Entry(t)] } : t).ToArray())
            : after;
    }

    static bool Finished(TaskStatus status) => status is TaskStatus.Done or TaskStatus.Closed;

    /// <summary>
    /// Whether the change gets a line in the task's chat (option A): it closed the task, reopened it (out of Done or
    /// Closed), finished it, or put it back in the Backlog. In progress and Waiting on you alone do not.
    /// </summary>
    public static bool Shown(StatusChange change) =>
        Finished(change.To) || Finished(change.From) || change.To == TaskStatus.Backlog;

    /// <summary>
    /// The changes the chat draws, in order: those <see cref="Shown"/> picks, less a close undone within its undo window.
    /// The panel's Undo (Ruling 31: an undo is exactly undo) reopens the task to the status it had, a few seconds after
    /// closing it; the log keeps both, since they happened, but two lines saying "Closed" and "Reopened" for a slip the
    /// user took back at once would be noise in the conversation.
    /// </summary>
    public static IReadOnlyList<StatusChange> ShownOf(IReadOnlyList<StatusChange> log) =>
        log.Where((change, i) => Shown(change) && !Undone(log, i) && !(i > 0 && Undone(log, i - 1))).ToArray();

    // The close at `i`, taken back by the next change: back to the status it left, within UndoGrace.
    static bool Undone(IReadOnlyList<StatusChange> log, int i) =>
        i + 1 < log.Count && log[i].To == TaskStatus.Closed && log[i + 1].From == TaskStatus.Closed
        && log[i + 1].To == log[i].From && log[i + 1].At - log[i].At <= UndoGrace;

    // The panel's undo window is six seconds (TasksBoard's pending closes); a little more covers a slow click.
    static readonly TimeSpan UndoGrace = TimeSpan.FromSeconds(15);

    /// <summary>What happened, in a few words: "Closed", "Done", "Reopened", "Moved to Backlog".</summary>
    public static string What(StatusChange change) => change.To switch
    {
        TaskStatus.Closed => "Closed",
        TaskStatus.Done => "Done",
        // Deskbar-reports #137: from a finished status too, since it never reopens anything.
        TaskStatus.WaitingOnOthers => "Waiting on others",
        TaskStatus.Backlog when Finished(change.From) => "Reopened to Backlog",
        TaskStatus.Backlog => "Moved to Backlog",
        TaskStatus.WaitingOnYou when !Finished(change.From) => "Waiting on you",
        TaskStatus.InProgress when !Finished(change.From) => "In progress",
        _ => "Reopened",
    };

    /// <summary>Who did it, as the line says it after the change's words ("by Claude"), or empty when nobody was named.</summary>
    public static string ByWords(StatusChange change) =>
        change.By.Map(by => by switch
        {
            StatusActor.You => "by you",
            StatusActor.Claude => change.Session.Map(s => $"by Claude (session {Short(s)})").GetValueOrDefault("by Claude"),
            StatusActor.Manager => "by the manager",
            StatusActor.Command => "by a Deskbar command",
            _ => "by Deskbar",
        }).GetValueOrDefault("");

    /// <summary>
    /// The chat line, as markdown: "Closed by Claude (session 695096b6) as a duplicate of [title](link)". The time is the
    /// chat's to add, like every Deskbar line's.
    /// </summary>
    public static string Line(StatusChange change) =>
        string.Join(" ", new[] { What(change), ByWords(change), change.Why.GetValueOrDefault("") }.Where(part => part.Length > 0));

    /// <summary>
    /// The status chip's tooltip: the latest change as its line, with when ("Closed by you at 14:02 on 4 Dec"), or none
    /// when the log is empty (a task that never moved, or one made before the log began).
    /// </summary>
    public static Maybe<string> Tip(TaskItem task, Func<DateTimeOffset, string> when) =>
        task.StatusLog.Count == 0 ? Maybe<string>.None : TipOf(task.StatusLog[^1], when);

    static string TipOf(StatusChange last, Func<DateTimeOffset, string> when) =>
        string.Join(" ", new[] { What(last), ByWords(last), $"at {when(last.At)}", PlainWhy(last) }.Where(part => part.Length > 0));

    // A tooltip is plain text, so a markdown link in the reason keeps its words alone.
    static string PlainWhy(StatusChange change) =>
        System.Text.RegularExpressions.Regex.Replace(change.Why.GetValueOrDefault(""), @"\[([^\]]*)\]\([^)]*\)", "$1");

    static string Short(string session) => session.Length > 8 ? session[..8] : session;
}
