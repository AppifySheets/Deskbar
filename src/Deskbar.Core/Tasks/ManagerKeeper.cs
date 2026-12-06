using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

/// <summary>What ManagerKeeper.Plan asks ManagerActions to do on a tick of the sessions poll.</summary>
public abstract record ManagerKeepStep
{
    ManagerKeepStep() { }

    /// <summary>Nothing this tick, and why (for the tests; ManagerActions traces only the resumes it makes).</summary>
    public sealed record Nothing(string Why) : ManagerKeepStep;

    /// <summary>
    /// The stored manager is not running and its conversation is on disk: a bare resume (ManagerSession.ResumeArguments)
    /// brings it back with every option it was started with, remote control included, and takes no turn.
    /// </summary>
    public sealed record Resume(string SessionId) : ManagerKeepStep;
}

// KEEPING THE MANAGER RUNNING (task 21fa2d8a, 2026-12-06). The user: "always have a manager session running and with
// remote control on so that i can interact with it with my phone".
//
// WHY IT STOPS. The manager starts with --remote-control (ManagerSession.StartArguments, task 1c9eefdf), so while it runs
// it is listed in the Claude phone app as "Deskbar manager". But Claude Code's daemon retires a background session that
// has been idle for about an hour, and sooner when memory runs low (its own log shows it doing so all day). A retired
// manager is gone from the phone until something resumes it: an event wake, a page message or a click on the Manager
// button, all of which need the PC. Away from the desk, the phone then has nothing to talk to.
//
// WHAT THE KEEPER DOES. On a quiet tick it brings back the STORED manager (ManagerRecord), whatever its day, with a bare
// resume, and that is all it ever does. It never starts one, and never stops one:
//   * Today's record: the day's manager comes back.
//   * An earlier day's record: yesterday's manager comes back, and the phone keeps talking to it overnight. The day turns
//     over only by the user's own click or page message (ManagerSession.Next), as before. A first version started a new
//     manager quietly at midnight, and the review of this change showed what that broke: a today record every day made
//     the event wakes, the away relay and the usage alerts run all day without the user having opened the manager (the
//     opt-in ManagerWakes keys on: record.Day == today); the first click of the day no longer ran the overview; and the
//     unattended stop of yesterday's manager, decided on a poll up to fifteen seconds old, could cut off a turn the phone
//     had just started or throw away a permission question waiting on the user.
//   * An older record (two days or more): nothing. The cold compaction shrinks only today's manager
//     (ManagerCompaction.Plan), so a manager kept for days would grow, and every phone message to it would rewrite its
//     whole context into the cache cold (review of this change). Yesterday's covers the night; past that, the next
//     click starts a fresh one.
//   * No transcript on disk: nothing to resume; the next click starts a new manager, as it would have.
//   * Something already runs in the manager folder (the stored one, or one whose id was never stored): nothing. Claiming
//     an unknown one stays the click's (ManagerSession.Next, Claim).
//
// WHY IT COSTS NOTHING. Measured on 2026-12-06 with claude 2.1.337 and throwaway sessions: `claude stop`, then a bare
// `claude --bg --resume <full id>`, brings back the SAME session id and the SAME bridgeSessionId (~/.claude/sessions/
// <pid>.json), so the phone keeps the same entry and its conversation, and the resume makes no API call. So the keeper is
// not held by the usage pace (sessions.StopsAutomaticWork) and records no wake: no turn runs.
//
// WHAT HOLDS IT.
//   * Retry: one resume per ten minutes at most. A resume that worked shows in the next poll as running, so the spacing
//     only matters for one that failed (a CLI error) or a manager the daemon retires again at once (memory pressure),
//     which must not repeat every fifteen seconds.
//   * MemoryCeiling: with memory in use averaging 90% or more (the machine-busy sample, ClaudeSessions.MachineLoadNow) the
//     manager is left down, since the daemon retires idle sessions under memory pressure and the keeper must not fight it.
//   * The setting (AppState.KeepManagerRunning), checked by the caller.
//   * Only once a manager has been used on this machine: there is no record to keep before that, so a user who never
//     opened the manager does not get a Fable session they never asked for.
public static class ManagerKeeper
{
    /// <summary>The least time between two of the keeper's resumes (see above).</summary>
    public static readonly TimeSpan Retry = TimeSpan.FromMinutes(10);

    /// <summary>Memory in use, in percent, at or above which the keeper leaves the manager down (see above).</summary>
    public const double MemoryCeiling = 90;

    /// <summary>
    /// The keeper's step for this tick (see above). `stored` is the manager's record, `today` the local day, `listed` the rows,
    /// `transcriptExists` whether a session's transcript is on disk, `inManagerFolder` whether a listed row runs in the
    /// manager's folder (ManagerSession.IsManager), `lastTried` when the keeper last resumed the manager, and `memoryInUse`
    /// the machine's averaged memory in use, none before the first sample.
    /// </summary>
    public static ManagerKeepStep Plan(ManagerRecord stored, DateOnly today, IReadOnlyCollection<ClaudeAgent> listed,
        Func<string, bool> transcriptExists, Func<ClaudeAgent, bool> inManagerFolder, DateTimeOffset now,
        Maybe<DateTimeOffset> lastTried, Maybe<double> memoryInUse) =>
        // Only rows a process runs (task 7e59e27c): an ended background session stays listed with no pid and runs nothing.
        listed.Any(agent => agent.HasProcess && (agent.SessionId == stored.SessionId || agent.Background && inManagerFolder(agent)))
            ? new ManagerKeepStep.Nothing("a manager runs")
            : stored.Day < today.AddDays(-1) ? new ManagerKeepStep.Nothing("its manager is older than yesterday's; the next click starts one")
            : !transcriptExists(stored.SessionId) ? new ManagerKeepStep.Nothing("its conversation is gone; the next click starts one")
            : lastTried.HasValue && now - lastTried.Value < Retry ? new ManagerKeepStep.Nothing("resumed less than ten minutes ago")
            : memoryInUse.HasValue && memoryInUse.Value >= MemoryCeiling ? new ManagerKeepStep.Nothing("memory is short")
            : new ManagerKeepStep.Resume(stored.SessionId);
}
