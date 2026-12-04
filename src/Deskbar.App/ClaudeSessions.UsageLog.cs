using System.Collections.Immutable;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE USAGE LOG, FED (Deskbar task 3206e543, docs/superpowers/specs/2026-12-01-usage-log-design.md; the file, the line
// format and every event's words are Core's UsageLog). This half hands it what ClaudeSessions decides:
//
//   * readings (NoteUsage), pace changes (CurrentPace), alarm trips and the hold's start, moves and end
//     (ClaudeSessions.Alarm.cs), starts past the pace (StartAnyway), keep-warm pings and compactions, each where it is
//     decided, through Log;
//   * tasks held back and let go, read once a poll from Deskbar's own status lines (UsageWaits.Step over WaitPrefixes),
//     so every road that writes one of those lines is covered, roads added later included;
//   * the sessions started past the pace, kept here (startedAnyway) so the footer counts them apart: "8/6 +6 anyway"
//     where it read "14/6" on 2026-11-30 and nothing said that the manager had started 24 tasks with `--anyway`.
//
// The App sets UsageLog once it has built it. Until then, and in tests that never set it, nothing is logged.
public sealed partial class ClaudeSessions
{
    /// <summary>The usage log (Core's UsageLog) the App keeps in the state folder; none, nothing is logged.</summary>
    public UsageLog? UsageLog { get; set; }

    // One event now. Safe from any thread (UsageLog locks).
    void Log(UsageEventKind kind, Maybe<Guid> taskId, string text) =>
        UsageLog?.Record(new UsageEvent(scheduler.Now, kind, taskId, text));

    // A task's title for a log line, cut to a readable length; the id's first eight characters for a task gone.
    string TitleOf(Guid taskId) =>
        Current(taskId).Map(task => LogTitle(task.Title)).GetValueOrDefault($"task {taskId.ToString()[..8]}");

    /// <summary>A task's title as the usage log writes it: one line, at most 60 characters.</summary>
    internal static string LogTitle(string title) =>
        UsageEvents.Clean(title) is var clean && clean.Length > 60 ? clean[..57].TrimEnd() + "..." : UsageEvents.Clean(title);

    // --- waits and goes ------------------------------------------------------------------------------------------------

    // The status lines Deskbar writes on a task it holds back, by their opening words. Each road that holds a task writes
    // one of these (see the header), so the log's waits and goes come from them alone.
    static readonly IReadOnlyList<string> WaitPrefixes =
    [
        StartQueuedLine,
        ResumeQueuedLine,
        ReserveStop.Line,
        ReserveStop.CarryOnLine,
        // ReserveStop.HeldLine and its legacy form both begin so.
        "Held by you",
        // LimitLine and the other "Stopped on the usage limit..." lines NoteLimits writes.
        "Stopped on the usage limit",
        BusyPause.Line,
        BusyPause.CarryOnLine,
        // A command Claude Code stopped for low memory, waiting for the room (Deskbar task c8277135).
        BusyPause.ReapLine,
    ];

    ImmutableDictionary<Guid, UsageWait> usageWaits = ImmutableDictionary<Guid, UsageWait>.Empty;

    // Whether the first poll since Deskbar started has read the waiting lines (review of PR 1): the status lines are kept
    // in tasks.json across a restart and the waits here are not, so without this every task still waiting got a second
    // "waits" line at each restart, and its "goes" line counted from the restart.
    bool usageWaitsSeeded;

    // Once a poll, after every road that writes a waiting line has run: the waits and goes since the last poll, and the
    // starts past the pace brought up to date. The marks are kept whether or not a log is set (review of PR 1), since the
    // footer's count reads them too.
    void NoteUsageLogTick(DateTimeOffset now)
    {
        NoteStartedAnyway(now);
        if (UsageLog is not { } log) return;
        var lines = tasks.Board.Tasks.Where(task => task.IsOpen)
            .ToDictionary(task => task.Id, task => (task.StatusLine, LogTitle(task.Title)));
        var (after, events) = UsageWaits.Step(usageWaits, lines, WaitPrefixes, now);
        if (!usageWaitsSeeded)
        {
            // The first poll: no lines for what was already waiting, and each wait dated from its last "waits" line before
            // the restart when the log has one, so its "goes" line says the whole wait.
            usageWaitsSeeded = true;
            usageWaits = UsageWaits.Seeded(after, log.Events);
            return;
        }
        usageWaits = after;
        events.ToList().ForEach(log.Record);
    }

    // --- started past the pace -----------------------------------------------------------------------------------------

    // A task started with Start anyway: when, and whether its session has been seen in a turn since. Kept until that turn
    // ends, or for AnywayUnseenFor when the session never comes up (a reevaluation lost on the way).
    sealed record AnywayMark(DateTimeOffset At, bool SeenWorking);

    ImmutableDictionary<Guid, AnywayMark> startedAnyway = ImmutableDictionary<Guid, AnywayMark>.Empty;

    // Long enough for CommentWaker's one-at-a-time queue: on 2026-11-30, 22 reevaluations took six minutes to go out.
    static readonly TimeSpan AnywayUnseenFor = TimeSpan.FromMinutes(30);

    // Whether one of the task's sessions is in a turn now, as the cap counts it (ClaudeRunning).
    bool TaskWorking(Guid taskId) =>
        Current(taskId) is { HasValue: true } task
        && lastLive.Any(agent => task.Value.Sessions.Any(session => session.Id == agent.SessionId)
            && ClaudeRunning.InTurn(agent, tasks.TurnsStarted, tasks.TurnsEnded));

    void MarkStartedAnyway(Guid taskId) => startedAnyway = startedAnyway.SetItem(taskId, new AnywayMark(scheduler.Now, false));

    // Each poll: a mark whose session is working is seen; one seen before and not working now has ended its turn and
    // goes; one never seen goes after AnywayUnseenFor; a closed task's goes.
    void NoteStartedAnyway(DateTimeOffset now) =>
        startedAnyway = startedAnyway
            .Select(pair => (pair.Key, Mark: pair.Value, Working: TaskWorking(pair.Key), Open: Current(pair.Key).Map(t => t.IsOpen).GetValueOrDefault(false)))
            .Where(item => item.Open && (item.Working || !item.Mark.SeenWorking && now - item.Mark.At < AnywayUnseenFor))
            .ToImmutableDictionary(item => item.Key, item => item.Mark with { SeenWorking = item.Mark.SeenWorking || item.Working });

    // The tasks started anyway whose session is in a turn now: the footer counts them apart.
    IReadOnlyList<Guid> RunningAnyway() => startedAnyway.Keys.Where(TaskWorking).ToList();
}
