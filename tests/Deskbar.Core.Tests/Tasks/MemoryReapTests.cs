using System.Collections.Immutable;
using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// A background command Claude Code stopped for low memory (Deskbar task c8277135): MemoryReap reads from the transcript that
// the session still waits to be asked to run it again, and BusyPause marks its task and sends it back once memory has room.
public sealed class MemoryReapTests
{
    static readonly DateTimeOffset Stop = new(2026, 12, 4, 12, 10, 58, TimeSpan.Zero);
    static readonly Guid TaskA = Guid.Parse("f79630f2-d10f-43a5-8855-12597b3d534e");
    static readonly IReadOnlySet<string> None = ImmutableHashSet<string>.Empty;

    // The notification as Claude Code 2.1.336 wrote it on 2026-12-04 (session 47ef0643), shortened to the parts read.
    static string Notification(DateTimeOffset at, string status = "killed", bool sidechain = false) =>
        JsonSerializer.Serialize(new
        {
            isSidechain = sidechain,
            type = "user",
            message = new
            {
                role = "user",
                content = $"<task-notification>\n<task-id>bg9uk9ach</task-id>\n<tool-use-id>toolu_suite</tool-use-id>\n<status>{status}</status>\n<summary>Background command \"Run the full L6.2 suite\" was stopped because the system is running low on memory</summary>\n<note>Do not start it again on your own.</note>\n</task-notification>",
            },
            timestamp = at.ToString("O"),
        });

    static string Reply(DateTimeOffset at, string text) =>
        JsonSerializer.Serialize(new
        {
            isSidechain = false,
            type = "assistant",
            message = new { model = "claude-opus-5-5", role = "assistant", stop_reason = "end_turn", content = new object[] { new { type = "text", text } } },
            timestamp = at.ToString("O"),
        });

    static string BackgroundBash(DateTimeOffset at, bool sidechain = false) =>
        JsonSerializer.Serialize(new
        {
            isSidechain = sidechain,
            type = "assistant",
            message = new
            {
                model = "claude-opus-5-5",
                role = "assistant",
                stop_reason = "tool_use",
                content = new object[] { new { type = "tool_use", id = "toolu_1", name = "Bash", input = new { command = "dotnet test", run_in_background = true } } },
            },
            timestamp = at.ToString("O"),
        });

    // A foreground command call (no run_in_background), as the measured session's own rerun after its second stop.
    static string ForegroundBash(DateTimeOffset at, string command, string id = "toolu_2") =>
        JsonSerializer.Serialize(new
        {
            isSidechain = false,
            type = "assistant",
            message = new
            {
                model = "claude-opus-5-5",
                role = "assistant",
                stop_reason = "tool_use",
                content = new object[] { new { type = "tool_use", id, name = "Bash", input = new { command, timeout = 600000 } } },
            },
            timestamp = at.ToString("O"),
        });

    // The background call the stop names (its tool-use id), before the stop.
    static string SuiteStarted(DateTimeOffset at) =>
        JsonSerializer.Serialize(new
        {
            isSidechain = false,
            type = "assistant",
            message = new
            {
                model = "claude-opus-5-5",
                role = "assistant",
                stop_reason = "tool_use",
                content = new object[] { new { type = "tool_use", id = "toolu_suite", name = "Bash", input = new { command = " dotnet test tests/L6.2 ", run_in_background = true } } },
            },
            timestamp = at.ToString("O"),
        });

    static string ToolResult(DateTimeOffset at, string text) =>
        JsonSerializer.Serialize(new
        {
            isSidechain = false,
            type = "user",
            message = new { role = "user", content = new object[] { new { type = "tool_result", tool_use_id = "toolu_1", content = text } } },
            timestamp = at.ToString("O"),
        });

    static string Prompt(DateTimeOffset at, string text) =>
        JsonSerializer.Serialize(new { isSidechain = false, type = "user", message = new { role = "user", content = text }, timestamp = at.ToString("O") });

    static Maybe<DateTimeOffset> Waiting(params string[] lines) => MemoryReap.Waiting(lines, Stop.AddHours(1));

    [Fact]
    public void A_stop_the_session_answered_with_a_finished_turn_waits() =>
        Assert.Equal(Maybe.From(Stop), Waiting(Notification(Stop), Reply(Stop.AddSeconds(5), "Say run the tests when the PC has memory.")));

    // The session is still in the turn the notification started: the caller leaves it alone until it ends.
    [Fact]
    public void A_stop_whose_turn_is_still_running_does_not_wait_yet() =>
        Assert.Equal(Maybe<DateTimeOffset>.None, Waiting(Notification(Stop)));

    [Fact]
    public void A_command_finished_normally_is_no_stop() =>
        Assert.Equal(Maybe<DateTimeOffset>.None, Waiting(Notification(Stop, status: "completed"), Reply(Stop.AddSeconds(5), "done")));

    // A grep that printed these words is a tool's result (a list), never the notification (a string).
    [Fact]
    public void The_words_in_a_tool_result_are_no_stop() =>
        Assert.Equal(Maybe<DateTimeOffset>.None, Waiting(
            ToolResult(Stop, "<status>killed</status> was stopped because the system is running low on memory"),
            Reply(Stop.AddSeconds(5), "found it")));

    [Fact]
    public void A_subagents_stop_is_not_the_sessions() =>
        Assert.Equal(Maybe<DateTimeOffset>.None, Waiting(Notification(Stop, sidechain: true), Reply(Stop.AddSeconds(5), "ok")));

    // Petre said "run the tests" and the session started the suite again: it no longer waits for Deskbar.
    [Fact]
    public void Running_a_background_command_again_ends_the_wait() =>
        Assert.Equal(Maybe<DateTimeOffset>.None, Waiting(
            Notification(Stop), Reply(Stop.AddSeconds(5), "Say run the tests."),
            Prompt(Stop.AddMinutes(30), "run the tests"), BackgroundBash(Stop.AddMinutes(30)),
            ToolResult(Stop.AddMinutes(30), "started"), Reply(Stop.AddMinutes(31), "Running.")));

    // After its second stop the measured session ran the suite itself, in the foreground.
    [Fact]
    public void Running_the_stopped_command_in_the_foreground_ends_the_wait() =>
        Assert.Equal(Maybe<DateTimeOffset>.None, Waiting(
            SuiteStarted(Stop.AddMinutes(-5)), Notification(Stop),
            ForegroundBash(Stop.AddMinutes(2), "dotnet test tests/L6.2"), ToolResult(Stop.AddMinutes(9), "Passed"),
            Reply(Stop.AddMinutes(10), "The suite passed.")));

    // The measured session's first answer to the stop ran `deskbar.cmd task ask`: any other command is no rerun.
    [Fact]
    public void Another_command_after_the_stop_does_not_end_the_wait() =>
        Assert.Equal(Maybe.From(Stop), Waiting(
            SuiteStarted(Stop.AddMinutes(-5)), Notification(Stop),
            ForegroundBash(Stop.AddSeconds(3), "\"$APPDATA/Deskbar/deskbar.cmd\" task ask - --session s1"), ToolResult(Stop.AddSeconds(4), "{}"),
            Reply(Stop.AddSeconds(5), "Say run the tests.")));

    // Past MaxWait the line goes and the task is back with the keeper's and the stalled rules.
    [Fact]
    public void A_stop_older_than_the_longest_wait_is_no_longer_waited_on() =>
        Assert.Equal(Maybe<DateTimeOffset>.None, MemoryReap.Waiting(
            [Notification(Stop), Reply(Stop.AddSeconds(5), "Say run the tests.")], Stop + MemoryReap.MaxWait + TimeSpan.FromMinutes(1)));

    [Fact]
    public void A_subagents_background_command_does_not_end_the_wait() =>
        Assert.Equal(Maybe.From(Stop), Waiting(
            Notification(Stop), BackgroundBash(Stop.AddSeconds(3), sidechain: true), Reply(Stop.AddSeconds(5), "Say run the tests.")));

    // Deskbar's own carry-on landed: the session was told, so the same stop is not marked again.
    [Fact]
    public void Deskbars_carry_on_ends_the_wait() =>
        Assert.Equal(Maybe<DateTimeOffset>.None, Waiting(
            Notification(Stop), Reply(Stop.AddSeconds(5), "Say run the tests."),
            Prompt(Stop.AddMinutes(20), "Deskbar's watch: " + BusyPause.ReapCarryOnMessage), Reply(Stop.AddMinutes(21), "The suite was not needed after all.")));

    // A later stop after the carry-on is a new wait.
    [Fact]
    public void A_stop_after_the_carry_on_waits_again() =>
        Assert.Equal(Maybe.From(Stop.AddMinutes(25)), Waiting(
            Notification(Stop), Reply(Stop.AddSeconds(5), "Say run the tests."),
            Prompt(Stop.AddMinutes(20), BusyPause.ReapCarryOnMessage), BackgroundBash(Stop.AddMinutes(20)),
            Notification(Stop.AddMinutes(25)), Reply(Stop.AddMinutes(25).AddSeconds(5), "Stopped again.")));

    // A suite that itself fills the memory is stopped every time: from the third stop in twelve hours Deskbar lets it be.
    [Fact]
    public void Three_stops_in_the_window_end_the_sending_back() =>
        Assert.Equal(Maybe<DateTimeOffset>.None, Waiting(
            Notification(Stop.AddMinutes(-40)), Reply(Stop.AddMinutes(-40), "a"),
            Notification(Stop.AddMinutes(-20)), Reply(Stop.AddMinutes(-20), "b"),
            Notification(Stop), Reply(Stop.AddSeconds(5), "c")));

    [Fact]
    public void Stops_older_than_the_window_do_not_count() =>
        Assert.Equal(Maybe.From(Stop), Waiting(
            Notification(Stop.AddHours(-20)), Reply(Stop.AddHours(-20), "a"),
            Notification(Stop.AddHours(-15)), Reply(Stop.AddHours(-15), "b"),
            Notification(Stop), Reply(Stop.AddSeconds(5), "c")));

    // THE PLAN (BusyPause with the candidate's Reaped).

    static BusyCandidate Candidate(bool inTurn = false, string line = "", DateTimeOffset? reaped = null, bool sent = false, bool done = false,
        bool background = true) =>
        new(TaskA, "s1", background, inTurn, line, Maybe<DateTimeOffset>.None, CarryOnSent: sent, Done: done,
            Reaped: reaped is { } at ? Maybe.From(at) : Maybe<DateTimeOffset>.None);

    static IReadOnlyList<BusyStep> Plan(BusyCandidate candidate, bool busy = false, bool mayCarryOn = true, bool room = true, DateTimeOffset? now = null) =>
        BusyPause.Plan(busy ? Maybe.From(Stop) : Maybe<DateTimeOffset>.None, mayCarryOn, [candidate], None,
            new ReapRoom(room, now ?? Stop.AddMinutes(10), TimeSpan.FromMinutes(2)));

    [Fact]
    public void A_waiting_session_whose_turn_ended_is_marked() =>
        Assert.Equal([new BusyStep.MarkReap(TaskA, "s1", Stop)], Plan(Candidate(reaped: Stop), room: false));

    // As the pause: in an interactive session Petre is at the keyboard and decides himself.
    [Fact]
    public void An_interactive_session_is_not_marked() =>
        Assert.Empty(Plan(Candidate(reaped: Stop, background: false), room: false));

    // A comment of Petre's clears the line while the session answers, and the turn's end marks the same stop again: the
    // thread's note is not written twice.
    [Fact]
    public void The_note_is_written_once_per_stop()
    {
        TaskItem With(params TaskComment[] comments) =>
            new(TaskA, "task", Guid.NewGuid(), Deskbar.Core.Tasks.TaskStatus.InProgress, "", Maybe<string>.None, Stop, Stop, Stop, [], comments);
        TaskComment Note(string? by, DateTimeOffset at) => new(Guid.NewGuid(), by is null ? Maybe<string>.None : Maybe.From(by), at, BusyPause.ReapNote);

        Assert.True(BusyPause.ReapNotedSince(With(Note(TaskComment.DeskbarAuthor, Stop.AddMinutes(1))), Stop));
        Assert.False(BusyPause.ReapNotedSince(With(Note(TaskComment.DeskbarAuthor, Stop.AddMinutes(-1))), Stop));
        Assert.False(BusyPause.ReapNotedSince(With(Note(null, Stop.AddMinutes(1))), Stop));
        Assert.False(BusyPause.ReapNotedSince(With(), Stop));
    }

    [Fact]
    public void Nothing_is_marked_while_its_turn_runs() =>
        Assert.Empty(Plan(Candidate(inTurn: true, reaped: Stop)));

    // The session's own question about it may stand, but the reserve's or Petre's hold says more and is not written over.
    [Fact]
    public void Another_record_is_not_written_over() =>
        Assert.Empty(Plan(Candidate(reaped: Stop, line: ReserveStop.CarryOnLine), room: false));

    [Fact]
    public void Once_memory_has_room_it_is_told_to_run_it_again() =>
        Assert.Equal([new BusyStep.CarryOn(TaskA, "s1", Reaped: true)], Plan(Candidate(reaped: Stop, line: BusyPause.ReapLine)));

    [Fact]
    public void It_waits_while_memory_has_no_room() =>
        Assert.Empty(Plan(Candidate(reaped: Stop, line: BusyPause.ReapLine), room: false));

    // The averages lag the shortage: a stop a moment ago is not sent back however calm the last window looked.
    [Fact]
    public void It_waits_a_window_after_the_stop() =>
        Assert.Empty(Plan(Candidate(reaped: Stop, line: BusyPause.ReapLine), now: Stop.AddMinutes(1)));

    [Fact]
    public void It_waits_while_the_machine_is_busy_or_the_usage_lets_nothing_go()
    {
        Assert.Empty(Plan(Candidate(reaped: Stop, line: BusyPause.ReapLine), busy: true));
        Assert.Empty(Plan(Candidate(reaped: Stop, line: BusyPause.ReapLine), mayCarryOn: false));
    }

    // A task paused for the busy machine whose session also waits on a stop waits for memory, and gets the stop's words.
    [Fact]
    public void A_busy_pause_over_a_stop_waits_for_memory_too()
    {
        Assert.Empty(Plan(Candidate(reaped: Stop, line: BusyPause.Line), room: false));
        Assert.Equal([new BusyStep.CarryOn(TaskA, "s1", Reaped: true)], Plan(Candidate(reaped: Stop, line: BusyPause.Line)));
    }

    // Petre told it to run the tests: the transcript no longer shows it waiting, so the line goes.
    [Fact]
    public void The_line_goes_once_the_transcript_no_longer_shows_a_wait() =>
        Assert.Equal([new BusyStep.ClearLine(TaskA, "s1")], Plan(Candidate(line: BusyPause.ReapLine)));

    [Fact]
    public void The_line_goes_when_the_session_works_again() =>
        Assert.Equal([new BusyStep.ClearLine(TaskA, "s1")], Plan(Candidate(inTurn: true, reaped: Stop, line: BusyPause.ReapLine)));

    [Fact]
    public void The_line_goes_when_the_task_is_done() =>
        Assert.Equal([new BusyStep.ClearLine(TaskA, "s1")], Plan(Candidate(reaped: Stop, line: BusyPause.ReapLine, done: true)));

    // Sent and still undelivered: not sent twice.
    [Fact]
    public void A_carry_on_already_sent_is_not_sent_again() =>
        Assert.Empty(Plan(Candidate(reaped: Stop, line: BusyPause.CarryOnLine, sent: true)));

    [Fact]
    public void The_reap_line_counts_as_marked() =>
        Assert.True(BusyPause.Marked(BusyPause.ReapLine));

    [Fact]
    public void The_carry_on_carries_the_marker_the_reader_looks_for() =>
        Assert.Contains(MemoryReap.ToldMarker, BusyPause.ReapCarryOnMessage);
}
