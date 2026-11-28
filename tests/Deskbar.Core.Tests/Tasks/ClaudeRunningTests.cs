using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// C2 of the limit-resume fix (2026-11-28): how many sessions count as running for the cap on running task sessions, and
// the order the waiting ones go in.
public class ClaudeRunningTests
{
    static readonly DateTimeOffset Now = new(2026, 11, 28, 14, 0, 0, TimeSpan.Zero);

    static readonly IReadOnlyDictionary<string, DateTimeOffset> NoneWoken = new Dictionary<string, DateTimeOffset>();

    static ClaudeAgent Agent(string id, bool busy, string? state = "working", bool process = true) =>
        new(id, id[..2], @"E:\repos\X", true, busy, "") { State = Maybe.From(state!), HasProcess = process };

    [Fact]
    public void Only_a_turn_in_flight_in_a_running_process_counts()
    {
        var listed = new[]
        {
            Agent("w1", busy: true),
            Agent("w2", busy: true, state: null),
            Agent("idle", busy: false, state: "done"),
            // Busy only on a background job of its own: its turn is over.
            Agent("job", busy: true, state: "done"),
            Agent("asks", busy: true, state: "blocked"),
            // Listed with no process: Claude Code still lists an ended background session.
            Agent("ghost", busy: true, process: false),
        };

        Assert.Equal(2, ClaudeRunning.Count(listed, NoneWoken, Now));
    }

    // A session just woken is listed late or idle for its first seconds: it counts for the grace, once.
    [Fact]
    public void A_session_woken_within_the_grace_counts_until_the_list_shows_it()
    {
        var woken = new Dictionary<string, DateTimeOffset>
        {
            ["w1"] = Now.AddSeconds(-5),
            ["fresh"] = Now.AddSeconds(-5),
            ["start:task"] = Now.AddSeconds(-10),
            ["old"] = Now - SessionKeeper.Grace,
        };

        Assert.Equal(3, ClaudeRunning.Count([Agent("w1", busy: true)], woken, Now));
    }

    [Fact]
    public void Free_slots_never_go_below_zero()
    {
        Assert.Equal(3, ClaudeRunning.FreeSlots(10, 7));
        Assert.Equal(0, ClaudeRunning.FreeSlots(10, 12));
    }

    // The queue's order: waiting on the user, in progress, backlog; important first within a status; then the latest.
    [Fact]
    public void The_queue_goes_in_the_keepers_order_with_important_tasks_first()
    {
        static TaskItem Task(string title, TaskStatus status, bool important, int updatedMinutes) =>
            new(Guid.NewGuid(), title, Maybe<Guid>.None, status, "", Maybe<string>.None, Now.AddDays(-1),
                Now.AddMinutes(updatedMinutes), Now.AddDays(-1), [], []) { Important = important };
        var tasks = new[]
        {
            Task("backlog", TaskStatus.Backlog, false, -1),
            Task("progress, recent", TaskStatus.InProgress, false, -1),
            Task("progress, important", TaskStatus.InProgress, true, -30),
            Task("waiting", TaskStatus.WaitingOnYou, false, -60),
        };

        var ordered = SessionKeeper.QueueOrder(tasks, task => Maybe.From(task)).Select(t => t.Title);

        Assert.Equal(["waiting", "progress, important", "progress, recent", "backlog"], ordered);
    }
}
