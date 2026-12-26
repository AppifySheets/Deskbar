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

    // Task 777a8519: a session whose Stop hook came after its last prompt waits on a background job of its own, even when
    // `claude agents` still lists it busy/working (measured 2026-11-28, 23:24 to 00:13). It holds no slot. A prompt after
    // the Stop starts a turn again, and a session the hooks have said nothing about is read from the list, as before.
    [Fact]
    public void A_session_whose_stop_came_after_its_last_prompt_does_not_count()
    {
        var listed = new[]
        {
            Agent("waits", busy: true),
            Agent("again", busy: true),
            Agent("stopOnly", busy: true),
            Agent("unheard", busy: true),
        };
        var started = new Dictionary<string, DateTimeOffset>
        {
            ["waits"] = Now.AddMinutes(-50),
            ["again"] = Now.AddMinutes(-1),
        };
        var ended = new Dictionary<string, DateTimeOffset>
        {
            ["waits"] = Now.AddMinutes(-49),
            ["again"] = Now.AddMinutes(-2),
            ["stopOnly"] = Now.AddMinutes(-10),
        };

        Assert.Equal(2, ClaudeRunning.Count(listed, NoneWoken, Now, started, ended));
        Assert.Equal(4, ClaudeRunning.Count(listed, NoneWoken, Now));
    }

    // A session Deskbar just woke still counts for the grace even if its old Stop is the latest mark: its new prompt is
    // seconds away, and without this a burst of wakes inside one poll would all see free slots.
    [Fact]
    public void A_session_just_woken_counts_for_the_grace_whatever_its_old_stop_says()
    {
        var ended = new Dictionary<string, DateTimeOffset> { ["w1"] = Now.AddMinutes(-30) };
        var woken = new Dictionary<string, DateTimeOffset> { ["w1"] = Now.AddSeconds(-5) };

        Assert.Equal(1, ClaudeRunning.Count([Agent("w1", busy: true)], woken, Now, new Dictionary<string, DateTimeOffset>(), ended));
    }

    // Deskbar-reports #20: InTurn is the one rule for "in a turn" outside the count too (the machine-busy pause, the
    // waker's holds). A session listed busy/working whose Stop came after its last prompt is NOT in a turn: it waits on a
    // background build or a Monitor of its own. A prompt after the Stop is, a busy/done row or one with no process is not,
    // and with no hooks heard the list decides. A tie counts as in a turn, the safe side, as in Count.
    [Fact]
    public void In_a_turn_takes_the_hooks_over_a_working_row()
    {
        var started = new Dictionary<string, DateTimeOffset>
        {
            ["waits"] = Now.AddMinutes(-50),
            ["again"] = Now.AddMinutes(-1),
            ["tie"] = Now.AddMinutes(-5),
        };
        var ended = new Dictionary<string, DateTimeOffset>
        {
            ["waits"] = Now.AddMinutes(-49),
            ["again"] = Now.AddMinutes(-2),
            ["tie"] = Now.AddMinutes(-5),
        };

        Assert.False(ClaudeRunning.InTurn(Agent("waits", busy: true), started, ended));
        Assert.True(ClaudeRunning.InTurn(Agent("again", busy: true), started, ended));
        Assert.True(ClaudeRunning.InTurn(Agent("tie", busy: true), started, ended));
        Assert.True(ClaudeRunning.InTurn(Agent("unheard", busy: true), started, ended));
        Assert.False(ClaudeRunning.InTurn(Agent("again", busy: true, state: "done"), started, ended));
        Assert.False(ClaudeRunning.InTurn(Agent("again", busy: false), started, ended));
        Assert.False(ClaudeRunning.InTurn(Agent("again", busy: true, process: false), started, ended));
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

    // Deskbar-reports #205: a hosted session's server lists it busy while a background command of its own runs, and its
    // move waited for a turn that had long ended. The Stop hook settles it, once it has stood for a moment.
    [Fact]
    public void A_hosted_session_whose_stop_hook_came_is_in_no_turn_though_its_server_says_busy()
    {
        var stopped = new Dictionary<string, DateTimeOffset> { ["s"] = Now };
        var prompted = new Dictionary<string, DateTimeOffset> { ["s"] = Now.AddMinutes(-4) };
        bool InTurn(TimeSpan after, bool busy = true) => ClaudeRunning.HostedInTurn("s", busy, prompted, stopped, Now + after);

        Assert.True(InTurn(TimeSpan.FromSeconds(1)));
        Assert.False(InTurn(ClaudeRunning.HostedStopSettles));
        Assert.False(InTurn(TimeSpan.FromSeconds(1), busy: false));

        // The command's end starts a new turn: its prompt is later than the Stop.
        prompted["s"] = Now.AddMinutes(50);
        Assert.True(InTurn(TimeSpan.FromMinutes(51)));
        // No hook heard: the server's word stands.
        Assert.True(ClaudeRunning.HostedInTurn("other", true, prompted, stopped, Now.AddHours(1)));
    }
}
