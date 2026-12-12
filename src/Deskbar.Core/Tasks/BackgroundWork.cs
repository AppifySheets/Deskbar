using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// WHAT A SESSION WHOSE TURN IS OVER STILL HAS RUNNING (Deskbar task a4094a85; a user's report: the task page's header said
// "Claude is idle" while the page's own card said "Running in the background · 1").
//
// A session that hands its work to background subagents ends its turn at once, and its subagents work on for ten or twenty
// minutes. By the turn alone (ClaudeActivity) the task read idle all that time. This record says, for one such session,
// what its transcript shows still running, read by the same ClaudeChatReader that draws the page's card, so the header and
// the card cannot disagree:
//   * AGENTS OUT: a subagent launched (or started again with SendMessage) that has not reported back. That is work being
//     spent, so ClaudeActivity counts the session working. Measured over this machine's subagent transcripts on 2026-12-12
//     (110 runs, timestamps only): the gaps between a running subagent's writes are 0.5 s at the median and 57 s at p99, but
//     31 runs had a silence over 2 minutes inside the run, almost all a subagent waiting on its own command (a build, a
//     test run). So the file's write time alone (ReserveStop.SubagentsWithin's test, 2 minutes) would flip the task to
//     idle in the middle of a run; "launched and not reported" does not.
//   * STALE AFTER 30 MINUTES: a subagent counts only while it showed life within StaleAfter, the later of its own file's
//     last write and its launch. A subagent silent that long inside a live process is hung or blocked, and "working" over
//     it would be the "stuck for an hour" complaint of task c33113c5 again. Ten of the 110 runs had a silence over 10
//     minutes, so a shorter bound would cut real runs.
//   * ONLY A COMMAND OR A MONITOR: not work (it waits, it spends nothing), so the session stays idle, as task c33113c5
//     decided.
public sealed record SessionBackground(bool AgentsOut)
{
    /// <summary>Nothing running, or nothing known: the session is judged by its turn alone.</summary>
    public static readonly SessionBackground None = new(false);
}

public static class BackgroundWork
{
    /// <summary>How long a subagent may show no life before it stops counting as working (see the header).</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(30);

    /// <summary>
    /// What the session's running jobs (ChatProgress.Background) mean for its state (see the header).
    /// <paramref name="agentWrote"/> gives a subagent's own file's last write, none when it has no file yet.
    /// </summary>
    public static SessionBackground Of(IReadOnlyList<BackgroundJob> jobs, Func<string, Maybe<DateTimeOffset>> agentWrote, DateTimeOffset now) =>
        new(jobs.Any(job => job.Kind == BackgroundKind.Agent && AliveWithin(job, agentWrote, now)));

    // The later of the subagent's last write and its launch (a subagent just launched or started again may not have
    // written yet) within StaleAfter. Neither known: not counted, the turn's word stands.
    static bool AliveWithin(BackgroundJob job, Func<string, Maybe<DateTimeOffset>> agentWrote, DateTimeOffset now)
    {
        var wrote = agentWrote(job.Id);
        var last = wrote.HasValue && job.Since.HasValue ? (wrote.Value > job.Since.Value ? wrote.Value : job.Since.Value)
            : wrote.HasValue ? wrote.Value
            : job.Since.HasValue ? job.Since.Value
            : (DateTimeOffset?)null;
        return last is { } at && now - at < StaleAfter;
    }
}
