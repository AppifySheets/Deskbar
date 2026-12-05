using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// The manager's machine-load lines (src/Deskbar.Core/Tasks/MachineLoadReport.cs, task 42c36ad7): which open tasks the
// machine-busy hold keeps back and how, and the two lines `task overview` opens with.
public class MachineLoadReportTests
{
    readonly DateTimeOffset clock = new(2026, 12, 4, 11, 53, 0, TimeSpan.Zero);
    readonly TaskService service;
    static readonly BusySettings Defaults = new(true, MachineLoad.DefaultCpu, MachineLoad.DefaultMemory, MachineLoad.DefaultMinutes);

    public MachineLoadReportTests() =>
        service = new TaskService(new MemoryStore(), () => clock, filesRoot: @"C:\S");

    sealed class MemoryStore : ITaskStore
    {
        public Result<TaskBoard> Load() => TaskBoard.Empty;

        public Result Save(TaskBoard board) => Result.Success();
    }

    // An open note with the given status line.
    Guid WithLine(string title, string line)
    {
        var task = service.AddNote(title, Maybe<Guid>.None, Quadrant.IV, Maybe<Guid>.None).Value;
        Assert.True(service.SetStatusLine(task.Id, line).IsSuccess);
        return task.Id;
    }

    [Fact]
    public void Held_names_each_way_the_hold_keeps_a_task_back()
    {
        var paused = WithLine("Paused", BusyPause.Line);
        var told = WithLine("Told", BusyPause.CarryOnLine + CarryOnWait.Joint + "machine busy");
        // A carry-on the cap or the usage holds is theirs, not the machine's (task f60e7e6f), and so is a bare one.
        WithLine("Told, capped", BusyPause.CarryOnLine + CarryOnWait.Joint + "10 task sessions are running, the most Deskbar runs at once");
        WithLine("Told, bare", BusyPause.CarryOnLine);
        var start = WithLine("Start", UsagePace.StartQueuedLine + "machine busy");
        var resume = WithLine("Resume", UsagePace.ResumeQueuedLine + "machine busy");
        var asked = WithLine("Asked", "Running the tests");
        WithLine("Usage", UsagePace.StartQueuedLine + "usage reserve until the 13:00 reset");
        WithLine("Free", "Writing the plan");

        var held = MachineLoadReport.Held(service.Board.Pile(), [asked], busy: true).ToDictionary(h => h.TaskId, h => h.How);

        Assert.Equal(new Dictionary<Guid, string>
        {
            [paused] = "paused, waits for the calm",
            [told] = "told to carry on, waits for the calm",
            [start] = "start waits",
            [resume] = "resume waits",
            [asked] = "asked to finish its step",
        }, held);
    }

    // Task 635f96d2: the Inbox's "Machine busy" section and the Claude card's chip count read the same lines Held does, the
    // queued ones only while Deskbar reads Claude's activity (nothing takes a leftover one back otherwise). Never the
    // usage's queued words, the cap's, or a line a session wrote.
    [Theory]
    [InlineData(BusyPause.Line, false, true)]
    [InlineData(BusyPause.CarryOnLine + CarryOnWait.Joint + "machine busy", false, true)]
    [InlineData(ReserveStop.CarryOnLine + CarryOnWait.Joint + "machine busy", false, true)]
    [InlineData(BusyPause.CarryOnLine, false, false)]
    [InlineData(BusyPause.CarryOnLine + CarryOnWait.Joint + "10 task sessions are running, the most Deskbar runs at once", true, false)]
    [InlineData(BusyPause.ReapLine, false, true)]
    [InlineData(UsagePace.StartQueuedLine + "machine busy", true, true)]
    [InlineData(UsagePace.ResumeQueuedLine + "machine busy", true, true)]
    [InlineData(UsagePace.StartQueuedLine + "machine busy", false, false)]
    [InlineData(UsagePace.StartQueuedLine + "usage reserve until the 13:00 reset", true, false)]
    [InlineData(UsagePace.ResumeQueuedLine + "10 task sessions are running", true, false)]
    [InlineData("Running the tests", true, false)]
    [InlineData("", true, false)]
    public void Waits_for_machine_reads_only_the_holds_own_lines(string line, bool readsQueue, bool waits) =>
        Assert.Equal(waits, MachineLoadReport.WaitsForMachine(line, readsQueue));

    // A closed task holds nothing, even with a stale line or a pause in memory.
    [Fact]
    public void Held_leaves_out_a_closed_task()
    {
        var paused = WithLine("Paused", BusyPause.Line);
        Assert.True(service.SetStatus(paused, Deskbar.Core.Tasks.TaskStatus.Done).IsSuccess);
        Assert.True(service.Close(paused).IsSuccess);

        Assert.Empty(MachineLoadReport.Held(service.Board.Tasks, [paused], busy: true));
    }

    // Review: a landed pause BusyPause cannot mark because the reserve stop's or the user's hold line is on the task is
    // that hold's, not the machine's; and after the calm a paused task waits for its carry-on, not for the calm.
    [Fact]
    public void Another_holds_line_wins_over_a_pause_and_a_calm_machine_says_the_carry_on_waits()
    {
        var reserved = WithLine("Reserved", ReserveStop.Line + "the 13:00 reset");
        var mine = WithLine("Mine", ReserveStop.HeldLine);
        var paused = WithLine("Paused", BusyPause.Line);

        var held = MachineLoadReport.Held(service.Board.Pile(), [reserved, mine], busy: false);

        Assert.Equal([(paused, "paused, calm now, its carry-on waits its turn")], held.Select(h => (h.TaskId, h.How)));
    }

    [Fact]
    public void Calm_machine_reads_not_busy_with_the_averages_and_both_thresholds()
    {
        var text = MachineLoadReport.OverviewLines(Defaults, new MachineLoadNow(67.6, 67.2, Maybe<DateTimeOffset>.None, "", []), [], TimeZoneInfo.Utc);

        Assert.Equal(
            "machine: not busy | CPU 68%, memory 67% over the last 2 min | busy at CPU 80% or memory 90%, calm again under CPU 60% and memory 85%\n"
            + "held for the machine: none", text);
    }

    [Fact]
    public void Busy_machine_says_since_when_why_and_which_tasks_wait()
    {
        var paused = WithLine("Paused", BusyPause.Line);
        var load = new MachineLoadNow(88, 77, clock, "the CPU averaged 88% over the last 2 minutes", []);
        var held = MachineLoadReport.Held(service.Board.Pile(), [], busy: true);

        var text = MachineLoadReport.OverviewLines(Defaults, load, held, TimeZoneInfo.Utc);

        Assert.StartsWith("machine: busy since 11:53, Deskbar's own starts, resumes and messages wait (the CPU averaged 88% over the last 2 minutes) | CPU 88%, memory 77%", text);
        Assert.EndsWith($"\nheld for the machine: {paused.ToString()[..8]} paused, waits for the calm", text);
    }

    [Fact]
    public void Hold_turned_off_and_no_readings_say_so()
    {
        var off = MachineLoadReport.OverviewLines(Defaults with { On = false }, new MachineLoadNow(95, 50, Maybe<DateTimeOffset>.None, "", []), [], TimeZoneInfo.Utc);
        var unread = MachineLoadReport.OverviewLines(Defaults, Maybe<MachineLoadNow>.None, [], TimeZoneInfo.Utc);

        Assert.StartsWith("machine: hold off, Deskbar's work never waits for the load | CPU 95%, memory 50%", off);
        Assert.StartsWith("machine: not busy | no load readings yet | busy at CPU 80%", unread);
    }
}
