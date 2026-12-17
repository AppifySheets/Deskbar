using System.Collections.Immutable;

namespace Deskbar.Core.Tasks;

// THE MEMORY TRIP (section 1 of docs/superpowers/specs/2026-12-05-memory-investigator-design.md, "The trips"). When the
// memory-in-use average reaches the machine-busy threshold (BusySettings.Memory, 90% by default), the memory investigator
// is started. This is a second reader of the same samples the busy hold uses (MachineLoad), kept apart on purpose:
//   * it trips whether or not the hold is switched on (`settings.On` is ignored): the hold is Petre's choice about queueing
//     Deskbar's own work, the investigation is about freeing memory, and a PC out of memory needs it either way;
//   * it looks at MEMORY ONLY. A busy CPU frees nothing by stopping a session's tests, so CPU alone never trips it;
//   * it trips ONCE per spell: Tripped is true only on the move from under to over, and Over turns false again only when
//     the average falls under the threshold minus MachineLoad.MemoryGap, the same hysteresis the busy hold uses, so a
//     reading hovering around 90% does not start a session a minute.
// Like MachineLoad.Next, nothing is decided until the samples cover a whole window (right after a start or a sleep).
//
// A PURE CLASS: the samples and the settings in, the state out. ClaudeSessions keeps the state (a later task).

/// <summary>What the memory watch knows: the samples of the last window, and whether the average is over the threshold.</summary>
/// <param name="Samples">The readings of the last window, oldest first.</param>
/// <param name="Over">Whether the average has reached the threshold and not yet fallen under the release level.</param>
public sealed record MemoryWatchState(ImmutableQueue<LoadSample> Samples, bool Over)
{
    /// <summary>Nothing seen yet.</summary>
    public static MemoryWatchState Empty { get; } = new(ImmutableQueue<LoadSample>.Empty, false);
}

public static class MemoryWatch
{
    // The samples must span this share of the window before they decide anything, as MachineLoad.Next has it: samples come
    // a second apart, so a full window's first sample is about a second younger than the window itself.
    const double Covered = 0.9;

    /// <summary>The state after one more sample, and whether this sample is the one that tripped it (see the header).</summary>
    public static (MemoryWatchState State, bool Tripped) Next(MemoryWatchState state, LoadSample sample, BusySettings settings)
    {
        var from = sample.At - settings.Window;
        var samples = ImmutableQueue.CreateRange(state.Samples.Where(s => s.At > from && s.At <= sample.At).Append(sample));
        var held = state with { Samples = samples };
        // Not enough samples to span the window: decide nothing, the state stays as it was.
        if (sample.At - samples.Peek().At < settings.Window * Covered) return (held, false);
        var average = Average(held);
        // Under the threshold, or already over: no new trip. Falling under the release level ends the spell.
        if (state.Over) return (average < settings.Memory - MachineLoad.MemoryGap ? held with { Over = false } : held, false);
        return average >= settings.Memory ? (held with { Over = true }, true) : (held, false);
    }

    /// <summary>The memory average over the samples held; 0 without samples.</summary>
    public static double Average(MemoryWatchState state) =>
        state.Samples.IsEmpty ? 0 : state.Samples.Average(s => s.Memory);
}

public static class MemoryInvestigations
{
    /// <summary>After a memory investigation closes, no new one starts for this long, whatever the signal (section 5).</summary>
    public static readonly TimeSpan Gap = TimeSpan.FromMinutes(30);

    /// <summary>The investigations a day may start sessions for, by default (the setting `memory-investigations-per-day`).</summary>
    public const int PerDay = 4;

    /// <summary>The model by default (the setting `memory-investigator-model`).</summary>
    public const string DefaultModel = "sonnet";

    /// <summary>The signal of a trip from the memory average.</summary>
    public const string BusySignal = "memory";

    /// <summary>The signal of a trip from Claude Code stopping a command for low memory.</summary>
    public const string ReapSignal = "low-memory-stop";

    /// <summary>
    /// The earlier memory alarms a NEW alarm replaces: the tasks of <paramref name="past"/> that are still on the board and
    /// open, each once. Why (2026-12-17): an investigator often ends on a question to the user, and once it has waited
    /// UsageInvestigations.WaitingTakesLines the next trip opens a new alarm and leaves the old one open, so five of them
    /// stacked up in the task list. Their questions are stale by then (memory has changed, and the new investigator takes a
    /// fresh snapshot), so the new alarm closes them. <paramref name="past"/> must not hold the new alarm's own record.
    /// Four are left open: a pinned task (only the user's own hand closes it, as every automatic closer checks); a snoozed
    /// one (the user set it aside for later, as RepliedTasks.SetAside leaves snoozed tasks alone); one the user has replied
    /// to since its ask (the reply does not end the wait at once, and closing would lose his answer, for instance an
    /// approved `memory stop`); and one with a pull request (a session on the alarm went on to real work, and a close would
    /// skip the refusal for an unmerged pull request).
    /// </summary>
    public static IReadOnlyList<TaskItem> Replaced(IReadOnlyList<UsageInvestigation> past, TaskBoard board) =>
        past.Select(p => p.TaskId).Distinct()
            .SelectMany(id => board.Tasks.Where(t => t.Id == id && UsageInvestigations.IsOpen(t)))
            .Where(t => !t.PinnedOnTop && !t.IsSnoozed && t.PullRequests.Count == 0)
            .Where(t => !t.Comments.Any(c => MemoryStops.IsUsersReply(c) && c.At > RepliedTasks.AskedAt(t)))
            .ToList();
}
