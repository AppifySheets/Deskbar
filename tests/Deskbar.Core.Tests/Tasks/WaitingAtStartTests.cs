using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// A `claude --bg` session waiting on a question at its start (WaitingAtStart, Deskbar-reports #32): on a colleague's
// machine every session Deskbar started in one repository stopped at "approve 8 new project MCP servers", listed in
// `claude agents --json` as "blocked" with no pid and no transcript. These tests pin how such a session is told apart
// from an ordinary finished one (which is also listed with no pid; no transcript, and not older than a week), what the waits say, and that comments and keep-warm
// start or resume nothing more on its task.
public sealed class WaitingAtStartTests
{
    static readonly DateTimeOffset At = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
    const string Folder = @"E:\repos\TaskSpaces";

    static TaskSession Session(string id, int joinedMinutes = 0) => new(id, Folder, At.AddMinutes(joinedMinutes), Maybe<DateTimeOffset>.None);

    static TaskItem Task(TaskStatus status, params TaskSession[] sessions) =>
        new(Guid.NewGuid(), "report 32", Guid.NewGuid(), status, "", Maybe<string>.None, At, At, At, sessions, []);

    // A background row; `process` false is a row with no "pid", as the waiting session and an ended one both are.
    static ClaudeAgent Row(string sessionId, bool process) =>
        new(sessionId, sessionId[..8], Folder, true, false, "") { HasProcess = process, State = Maybe.From("blocked") };

    // The row's StartedAt, as claude agents --json writes it; `ageDays` before At.
    static ClaudeAgent Aged(string sessionId, double ageDays) => Row(sessionId, process: false) with { StartedAt = Maybe.From(At.AddDays(-ageDays)) };

    // --- the end of a start wait (ClaudeSessions.Found) -----------------------------------------------------------

    // The report's case: listed, no process, no transcript at all.
    [Fact]
    public void A_row_with_no_process_and_no_transcript_waits_at_the_wait_end() =>
        Assert.True(WaitingAtStart.AtWaitEnd(Row("aaaaaaaa-1", process: false), transcriptExists: false, At));

    // Any transcript means the session took a turn, however briefly, so it is not stuck on a question. This is also why a
    // RESUME never counts: a resumed session has its old transcript (see the header; a resume often forks to a new id).
    [Fact]
    public void A_row_with_a_transcript_does_not_wait() =>
        Assert.False(WaitingAtStart.AtWaitEnd(Row("aaaaaaaa-1", process: false), transcriptExists: true, At));

    [Fact]
    public void A_row_with_a_process_or_no_row_at_all_does_not_wait()
    {
        Assert.False(WaitingAtStart.AtWaitEnd(Row("aaaaaaaa-1", process: true), transcriptExists: false, At));
        // Truly not listed: the old "did not list it" wording stays for this case.
        Assert.False(WaitingAtStart.AtWaitEnd(Maybe<ClaudeAgent>.None, transcriptExists: false, At));
    }

    // --- the 7-day guard: Claude Code cleans old transcripts up -----------------------------------------------------

    // A finished session from weeks ago has lost its transcript to the cleanup and is listed with no pid: not a stuck start.
    [Fact]
    public void An_old_row_with_no_transcript_is_a_cleaned_up_session_not_a_stuck_start()
    {
        Assert.False(WaitingAtStart.AtWaitEnd(Aged("aaaaaaaa-1", 8), transcriptExists: false, At));
        Assert.False(WaitingAtStart.Waits(Session("aaaaaaaa-1"), [Aged("aaaaaaaa-1", 8)], _ => true, At));
        Assert.True(WaitingAtStart.Of(Task(TaskStatus.InProgress, Session("aaaaaaaa-1")), [Aged("aaaaaaaa-1", 8)], _ => true, At).HasNoValue);
    }

    [Fact]
    public void A_row_inside_the_week_still_waits()
    {
        Assert.True(WaitingAtStart.AtWaitEnd(Aged("aaaaaaaa-1", 6.9), transcriptExists: false, At));
        Assert.True(WaitingAtStart.Waits(Session("aaaaaaaa-1"), [Aged("aaaaaaaa-1", 6.9)], _ => true, At));
    }

    // A row that carries no StartedAt cannot be called old, so the other tests alone decide.
    [Fact]
    public void A_row_with_no_start_time_counts_as_recent() =>
        Assert.True(WaitingAtStart.Recent(Row("aaaaaaaa-1", process: false), At));

    // --- one session, and a task (Waits, Of) ------------------------------------------------------------------------

    [Fact]
    public void Waits_needs_a_row_with_no_process_and_an_unbegun_session()
    {
        var session = Session("aaaaaaaa-1");

        Assert.True(WaitingAtStart.Waits(session, [Row("aaaaaaaa-1", process: false)], _ => true, At));
        Assert.False(WaitingAtStart.Waits(session, [Row("aaaaaaaa-1", process: true)], _ => true, At));
        Assert.False(WaitingAtStart.Waits(session, [], _ => true, At));
        Assert.False(WaitingAtStart.Waits(session, [Row("aaaaaaaa-1", process: false)], _ => false, At));
        Assert.False(WaitingAtStart.Waits(session with { ReplacedAt = At }, [Row("aaaaaaaa-1", process: false)], _ => true, At));
    }

    [Fact]
    public void Of_picks_the_newest_waiting_session_of_the_task()
    {
        var task = Task(TaskStatus.InProgress, Session("aaaaaaaa-1", 0), Session("bbbbbbbb-2", 10));

        var waiting = WaitingAtStart.Of(task, [Row("aaaaaaaa-1", process: false), Row("bbbbbbbb-2", process: false)], _ => true, At);

        Assert.Equal("bbbbbbbb-2", waiting.Value.Id);
    }

    // A session of the task that runs can read the comment, so the usual roads apply.
    [Fact]
    public void Of_is_none_while_another_session_of_the_task_runs()
    {
        var task = Task(TaskStatus.InProgress, Session("aaaaaaaa-1", 0), Session("bbbbbbbb-2", 10));

        Assert.True(WaitingAtStart.Of(task, [Row("aaaaaaaa-1", process: true), Row("bbbbbbbb-2", process: false)], _ => true, At).HasNoValue);
    }

    [Fact]
    public void Of_leaves_out_a_session_the_user_ended()
    {
        var task = Task(TaskStatus.InProgress, Session("aaaaaaaa-1") with { EndedByUserAt = At });

        Assert.True(WaitingAtStart.Of(task, [Row("aaaaaaaa-1", process: false)], _ => true, At).HasNoValue);
    }

    // --- the words ------------------------------------------------------------------------------------------------

    [Fact]
    public void The_start_line_says_the_session_started_and_waits_on_a_question()
    {
        var line = WaitingAtStart.StartedLine("aaaaaaaa", Folder);

        Assert.StartsWith(
            $"Claude started session aaaaaaaa in {Folder}, but it is waiting on a question before it can begin, such as approving the project's MCP servers or trusting the folder. Open it to answer; it joins the task once it runs.",
            line);
        Assert.DoesNotContain("did not list it", line);
        Assert.DoesNotContain("\u2014", line);
    }

    [Fact]
    public void Says_knows_every_waiting_line_and_not_the_old_not_listed_one()
    {
        Assert.True(WaitingAtStart.Says(WaitingAtStart.StartedLine("aaaaaaaa", Folder)));
        Assert.True(WaitingAtStart.Says(WaitingAtStart.ManagerLine("aaaaaaaa", Folder)));
        Assert.True(WaitingAtStart.Says(WaitingAtStart.CommentLine("aaaaaaaa-1")));
        Assert.False(WaitingAtStart.Says("Claude started session aaaaaaaa, but did not list it within 12 seconds. It joins the task when it appears."));
        Assert.False(WaitingAtStart.Says(LateListing.Line("aaaaaaaa", Folder, 12)));
    }

    // A late listing (LateListing) is a different case: the session is not listed yet and needs nothing, while a waiting
    // one is listed and needs the user. Each caller's check must know its own lines and not the other's.
    [Fact]
    public void LateListing_says_its_own_line_only()
    {
        var line = LateListing.Line("aaaaaaaa", Folder, 12);
        Assert.True(LateListing.Says(line));
        Assert.Contains("12 seconds", line, StringComparison.Ordinal);
        Assert.DoesNotContain("could not", line, StringComparison.OrdinalIgnoreCase);
        Assert.False(LateListing.Says(WaitingAtStart.StartedLine("aaaaaaaa", Folder)));
        Assert.False(LateListing.Says(WaitingAtStart.ManagerLine("aaaaaaaa", Folder)));
        Assert.False(LateListing.Says("claude exited with code 1."));
    }

    // The roads that would start or resume another session on such a task are pinned beside their own tests:
    // CommentWakeTests (WakePlan.WaitsAtStart), KeepWarmTests and SessionKeeperTests.
}
