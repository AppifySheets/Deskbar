using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Remote;

// A HOSTED SESSION THAT STOPPED ON THE USAGE LIMIT STARTS AGAIN BY ITSELF (Deskbar task 9c6fceac, Petre 2026-12-20: "these
// tasks never resumed. should have"; also task e9fe74ae and Deskbar-reports #154 and #162).
//
// What happened: the Claude account signed in on the server IT-PC094 hit its weekly limit on 2026-12-19. Every task session
// started there answered only "You've hit your weekly limit · resets Dec 24, 6am" (the transcript's last entry is an API
// error, "apiError": "usage_limit_reached", with `resetsAt`), sat idle until Claude Code's daemon retired it about an hour
// later, and ended. HostedStarts.Ended saw a session that ended "without a status line, question or comment of its own" and
// asked, on each task separately, where to start it again (StartAgainQuestion). Six tasks asked the same question in one
// night, and none of them ever carried on by itself.
//
// On this PC the same stop is handled: the keeper reads the limit from the transcript and resumes the session after its
// reset (SessionKeeper.WakeAfterLimit). It leaves hosted sessions alone on purpose, since the server decides those for its
// own sessions, but the server never adopts them (they belong to no task there), so nobody resumed them at all.
//
// The rule here, read every minute by HostedStarts over the mirrored transcripts (Remote.HostedTranscripts):
//
//   * a task whose LAST session ran on a paired server, ended on its own (not by Petre, not replaced or moved away), with
//     nothing live on the task, and whose transcript ends on a usage-limit error, is STOPPED ON THE LIMIT (Stopped below);
//   * such a task asks nothing: a start-again question already asked about it is settled (Settled), and its status line
//     says when it starts again (Line);
//   * it starts again by itself (a fresh start in its folder, placed as any start is) once the limit's reset time has
//     passed (AfterReset after `resetsAt`, as the keeper waits), or sooner once a live session on the same server has been
//     answered by the API after the limit was hit: that proves the account there works again (the limit was lifted, or
//     the server was signed into another account), and waiting until the reset would leave the task idle for days for
//     nothing. The early start is taken once per server and reset time, so a wrong proof costs one more limit hit, not a
//     loop.
public static class HostedLimitResume
{
    /// <summary>How long after the limit's reset time the task starts again (SessionKeeper waits the same).</summary>
    public static readonly TimeSpan AfterReset = TimeSpan.FromMinutes(2);

    // How the status line opens, whatever the machine and the time; IsLine checks it.
    const string Opening = "Stopped on the usage limit on ";

    /// <summary>The status line of a task stopped on the limit: where, and when it starts again by itself.</summary>
    public static string Line(string machine, DateTimeOffset resetsAt) =>
        $"{Opening}{machine}; starts again by itself at {resetsAt.ToLocalTime():ddd d MMM HH:mm}, or sooner once Claude answers there again.";

    /// <summary>Whether a status line is <see cref="Line"/>'s.</summary>
    public static bool IsLine(string? line) => (line ?? "").StartsWith(Opening, StringComparison.Ordinal);

    /// <summary>Deskbar's line in the thread when it settles a start-again question asked about a task stopped on the limit.</summary>
    public const string Settled =
        "Its session had stopped on the usage limit, so there is nothing to choose: Deskbar starts it again by itself once the limit lifts.";

    /// <summary>
    /// The session a task stopped with, when it may be one stopped on the limit: the task is open and in progress, or waits
    /// only on the start-again question; nothing is live on it; and its last session ran on a server and ended on its own.
    /// Whether that session's transcript ends on the limit is the caller's to read. None for any other task.
    /// </summary>
    public static Maybe<TaskSession> Stopped(TaskItem task) =>
        task.IsOpen
        && (task.Status == TaskStatus.InProgress && task.Question.HasNoValue || StartAgainQuestion.Asks(task))
        && !task.Sessions.Any(s => s.IsLive)
        && task.Sessions.MaxBy(s => s.Joined) is { Hosted: true, EndedByUser: false, Replaced: false, Moved: false } last
            ? last
            : Maybe<TaskSession>.None;

    /// <summary>
    /// Whether the task starts again now: the reset time is <see cref="AfterReset"/> behind, or the account on the server
    /// is seen working again (<paramref name="liftSeen"/>).
    /// </summary>
    public static bool Due(DateTimeOffset resetsAt, DateTimeOffset now, bool liftSeen) =>
        liftSeen || now >= resetsAt + AfterReset;
}
