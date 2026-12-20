using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

/// <summary>A compaction ManagerCompaction.Plan asked for: the manager's session, its last call, and its listed row if it runs.</summary>
public sealed record ManagerCompactionStep(string SessionId, UsageCall LastCall, Maybe<ClaudeAgent> Running);

// COMPACTING THE MANAGER ONCE IT HAS GONE COLD (task a9ca4329, 2026-11-29). The user: "i think manager can also be
// cleared often", then "maybe compact the manager more often?".
//
// WHY. The manager (a Fable 5.2 background session, one per day) is woken cold several times a day, and each cold first
// call rewrites its whole context into the cache at the 1-hour price, $16 a million on Fable. Measured on the 27 to 28
// November manager: cold first calls of 99K, 119K, 189K, 217K and 309K tokens, about $15 that day just reloading it.
//
// WHY COLD AND NOT WHILE WARM (the task's title said warm). A prompt cache is per model, and the compaction runs on Sonnet
// (ResumeCompaction.CompactModel), so a warm Fable cache saves the compaction nothing. Compacting on Fable while warm
// would read cheaply, but costs a Fable turn that is wasted whenever no wake follows. So the manager is compacted once its
// cache has expired anyway, in the background, while nobody waits on it, and every later wake, page message, click and
// usage alert finds it small.
//
// THE ARITHMETIC, for a manager whose last prompt was P tokens. Without: the next cold call writes P at $16/M. With: Sonnet
// reads P at about $2/M, then the cold call writes what is kept, about 35K of system prompt and tools plus a 10K to 15K
// summary, about 50K, at $16/M. It pays from about 60K; BigPrompt is 80K to leave a margin. At 100K it saves about $0.60 per
// cold wake. Since PR 765 the manager also runs with --autocompact 100000, so this keeps it between 80K and 100K small.
//
// THE RULE (Plan, pure): today's manager (yesterday's is never resumed again), its transcript's last call big, on a dear
// model and older than its cache's life (ResumeCompaction.VerdictOf with BigPrompt), and nobody using it:
//   * not listed busy, and not listed without a process (resuming such a row is untested ground: left alone);
//   * its terminal window not open (stopping it would cut the user's view off);
//   * not held by a usage limit (the compaction would be refused too);
//   * no resume of it by Deskbar within Grace (the poll may not show the turn that resume started yet);
//   * not tried already for this same last call, so a compaction that failed is not retried on every 15-second tick.
// A compaction leaves a compact_boundary after the last call, so LastCall reads none and the rule never repeats itself.
//
// TWO CALLERS (task dc345fc4). The quiet tick, which compacts and resumes the manager bare; and every wake (an event wake,
// a usage alert, a relay), which asks the same rule just before it delivers and, when it says compact, compacts first and
// resumes the manager WITH the wake instead of handing it to the waiter. The wake needs its own ask: a wake that waits on
// the usage pace keeps the tick from its quiet branch, so the cold moment passes with no compaction (measured 2026-11-29,
// see ManagerActions.ColdStep).
public static class ManagerCompaction
{
    /// <summary>The smallest last prompt, in tokens, worth compacting the manager for (see the arithmetic).</summary>
    public const long BigPrompt = 80_000;

    /// <summary>How long after Deskbar resumed the manager no compaction is tried.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(5);

    /// <summary>The key that says a compaction was tried for this last call (see the rule).</summary>
    public static string KeyOf(string sessionId, UsageCall call) => $"{sessionId}@{call.At:O}";

    /// <summary>The compaction to run now, or none (see the rule above).</summary>
    /// <param name="tail">The manager's transcript tail.</param>
    /// <param name="lastResume">When Deskbar last resumed the manager, if it has.</param>
    /// <param name="tried">KeyOf the last compaction tried, if any.</param>
    /// <param name="cacheSince">When the signed-in Claude account last changed: a last call before it is cold, whatever its
    /// age (task f6fc30fc, ResumeCompaction.Warm).</param>
    public static Maybe<ManagerCompactionStep> Plan(ManagerRecord record, IReadOnlyList<string> tail, IReadOnlyCollection<ClaudeAgent> listed,
        DateOnly today, DateTimeOffset now, bool windowOpen, bool heldByLimit, DateTimeOffset? lastResume, string? tried,
        DateTimeOffset? cacheSince = null)
    {
        if (record.Day != today || windowOpen || heldByLimit) return Maybe<ManagerCompactionStep>.None;
        if (lastResume is { } resumed && now - resumed < Grace) return Maybe<ManagerCompactionStep>.None;
        var row = listed.TryFirst(agent => agent.SessionId == record.SessionId);
        // Nor while it waits on a permission question (task 1e8c8b98): that lists as not busy, and the stop would throw it away.
        if (row.HasValue && (row.Value.Busy || row.Value.WaitsOnPrompt || !row.Value.HasProcess)) return Maybe<ManagerCompactionStep>.None;
        // The step and the tried-key are keyed on the last billed call, so a manager with none (only refused wakes since it
        // began or was compacted, which ResumeCompaction can now judge big, task d0f0c630) is left to its next billed call.
        if (ResumeCompaction.LastCall(tail) is not { HasValue: true } lastCall) return Maybe<ManagerCompactionStep>.None;
        if (ResumeCompaction.VerdictOf(tail, now, BigPrompt, cacheSince) != ResumeCompaction.Verdict.Compact) return Maybe<ManagerCompactionStep>.None;
        var last = lastCall.Value;
        return KeyOf(record.SessionId, last) == tried
            ? Maybe<ManagerCompactionStep>.None
            : new ManagerCompactionStep(record.SessionId, last, row);
    }
}
