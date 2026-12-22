using System.Collections.Immutable;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// WHAT A SESSION WHOSE TURN IS OVER STILL HAS RUNNING (Deskbar task a4094a85; a user's report: the task page's header said
// "Claude is idle" while the page's own card said "Running in the background · 1").
//
// A session that hands its work to background subagents ends its turn at once, and its subagents work on for ten or twenty
// minutes. By the turn alone (ClaudeActivity) the task read idle all that time. This record says, for one such session,
// what its transcript shows still running, read by the same ClaudeChatReader that draws the page's card, so the header and
// the card agree, with one exception, the second sign below, where the header says agents work and the card shows none:
//   * AGENTS OUT: a subagent launched (or started again with SendMessage) that has not reported back. That is work being
//     spent, so ClaudeActivity counts the session working. Measured over this machine's subagent transcripts on 2026-12-12
//     (110 runs, timestamps only): the gaps between a running subagent's writes are 0.5 s at the median and 57 s at p99, but
//     31 runs had a silence over 2 minutes inside the run, almost all a subagent waiting on its own command (a build, a
//     test run). So the file's write time alone (ReserveStop.SubagentsWithin's test, 2 minutes) would flip the task to
//     idle in the middle of a run; "launched and not reported" does not.
//     A WORKFLOW RUN counts the same way (Deskbar task b67fb992): its agents call the model until it reports. Measured
//     2026-12-22: with one agent inside a 200 s command nothing under the run's folder was written for 166 s, so here too
//     the write time alone would have read idle in the middle of the run. Its sign of life is the newest write by any of
//     its agents (SubagentFiles.LastWriteOf).
//   * STALE AFTER 30 MINUTES: a subagent counts only while it showed life within StaleAfter, the later of its own file's
//     last write and its launch. A subagent silent that long inside a live process is hung or blocked, and "working" over
//     it would be the "stuck for an hour" complaint of task c33113c5 again. Ten of the 110 runs had a silence over 10
//     minutes, so a shorter bound would cut real runs.
//   * A SECOND SIGN, only where the first says nothing is out: a subagent's file written after the session's own turn
//     ended, within WroteWithin (WroteSinceTurnEnded). Measured 2026-12-12 on a live run: a subagent started a build of its
//     own in the background and stopped to wait for it. Claude Code wrote a report for it into the parent's transcript with
//     "completed" (its summary said it was waiting on its own background work), and the parent's next turn line carried no
//     pending agent count, so the first sign ended. Minutes later the build finished, the subagent carried on by itself and
//     worked five more minutes, and nothing in the parent's transcript said so. Only its own file grew. Why after the
//     turn's end: when a subagent really finishes, its report starts a turn of the parent, which ends later than the
//     subagent's last write, so the sign goes off by itself and cannot hold the task "working" once the work is done. Why 2
//     minutes: it is the owner's own test for "subagents still write" (ReserveStop.SubagentsWithin).
//   * ONLY A COMMAND OR A MONITOR: not work (it waits, it spends nothing), so the session stays idle, as task c33113c5
//     decided. But "idle" undersells it, as RepoWatch.RunWaitOf found for a session waiting on a CI run: the task's page
//     names the wait in place of "Claude is idle" (WaitWords), "Command is running" while a background command runs,
//     "Watching, wakes by itself" for a Monitor only. A Monitor past its timeout (BackgroundJob.Until) is gone, as the
//     page's card has it.
public sealed record SessionBackground(bool AgentsOut)
{
    /// <summary>Nothing running, or nothing known: the session is judged by its turn alone.</summary>
    public static readonly SessionBackground None = new(false);

    /// <summary>The page's words for the wait (see the header); null with no command or Monitor running.</summary>
    public string? WaitWords { get; init; }

    /// <summary>
    /// The ids of the commands and Monitors <see cref="WaitWords"/> speaks of, for StalledTasks: a session that said it
    /// waits on one of them is not asked again while it runs (Deskbar task 94286255). Empty with none running.
    /// </summary>
    public IReadOnlySet<string> WaitJobs { get; init; } = ImmutableHashSet<string>.Empty;
}

public static class BackgroundWork
{
    /// <summary>How long a subagent may show no life before it stops counting as working (see the header).</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(30);

    /// <summary>How recent a subagent's write must be for the second sign (see the header); the reserve stop's own test.</summary>
    public static readonly TimeSpan WroteWithin = ReserveStop.SubagentsWithin;

    /// <summary>
    /// The second sign (see the header): true when the session's turn ended at a known time and some subagent file was
    /// written after it and no longer ago than WroteWithin.
    /// </summary>
    public static bool WroteSinceTurnEnded(IEnumerable<DateTimeOffset> subagentWrites, Maybe<DateTimeOffset> turnEnded, DateTimeOffset now) =>
        turnEnded.HasValue && subagentWrites.Any(wrote => wrote > turnEnded.Value && now - wrote <= WroteWithin);

    /// <summary>
    /// What the session's running jobs (ChatProgress.Background) mean for its state (see the header).
    /// <paramref name="wroteAt"/> gives the last write of a subagent's own file, or of any agent of a Workflow run; none
    /// when there is no file yet (SubagentFiles.LastWriteOf).
    /// </summary>
    public static SessionBackground Of(IReadOnlyList<BackgroundJob> jobs, Func<BackgroundJob, Maybe<DateTimeOffset>> wroteAt, DateTimeOffset now) =>
        new(jobs.Any(job => job.Kind is BackgroundKind.Agent or BackgroundKind.Workflow && AliveWithin(job, wroteAt, now)))
        {
            WaitWords = WaitWordsOf(jobs, now),
            WaitJobs = jobs.Where(job => job.Kind == BackgroundKind.Command || Watches(job, now)).Select(job => job.Id).ToImmutableHashSet(StringComparer.Ordinal),
        };

    public const string CommandWords = "Command is running";
    public const string WatchWords = "Watching, wakes by itself";

    /// <summary>The page's words for a session waiting on a job of its own (see the header); null with none running.</summary>
    public static string? WaitWordsOf(IReadOnlyList<BackgroundJob> jobs, DateTimeOffset now) =>
        jobs.Any(job => job.Kind == BackgroundKind.Command) ? CommandWords
        : jobs.Any(job => Watches(job, now)) ? WatchWords
        : null;

    // A Monitor still inside its timeout.
    static bool Watches(BackgroundJob job, DateTimeOffset now) =>
        job.Kind == BackgroundKind.Monitor && !job.Until.Map(until => until <= now).GetValueOrDefault(false);

    // The later of the subagent's last write and its launch (a subagent just launched or started again may not have
    // written yet) within StaleAfter. Neither known: not counted, the turn's word stands.
    static bool AliveWithin(BackgroundJob job, Func<BackgroundJob, Maybe<DateTimeOffset>> wroteAt, DateTimeOffset now)
    {
        var wrote = wroteAt(job);
        var last = wrote.HasValue && job.Since.HasValue ? (wrote.Value > job.Since.Value ? wrote.Value : job.Since.Value)
            : wrote.HasValue ? wrote.Value
            : job.Since.HasValue ? job.Since.Value
            : (DateTimeOffset?)null;
        return last is { } at && now - at < StaleAfter;
    }
}
