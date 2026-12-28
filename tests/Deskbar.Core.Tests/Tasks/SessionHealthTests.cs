using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// `task health` (Deskbar-reports #37): the state and the reason for each way a session can stand (SessionHealth).
public sealed class SessionHealthTests
{
    const string Id = "06904f81-e558-47b0-82f3-b6deb7063a40";
    static readonly DateTimeOffset Now = new(2026, 12, 29, 10, 0, 0, TimeSpan.Zero);
    static readonly TaskSession Session = new(Id, @"E:\repos\Work", Now.AddMinutes(-5), Maybe<DateTimeOffset>.None);

    static ClaudeAgent Row(bool busy = false, string state = "done", bool process = true) =>
        new(Id, Id[..8], Session.Folder, true, busy, "") { State = state, HasProcess = process, Pid = process ? 42 : Maybe<int>.None, StartedAt = Now.AddMinutes(-5) };

    static HealthFacts Facts(IReadOnlyCollection<ClaudeAgent> listed, bool transcript = true, bool folder = true, params SessionProcess[] processes) =>
        new(Result.Success(listed), Now, Maybe.From<IReadOnlyList<SessionProcess>>(processes)) { TranscriptExists = _ => transcript, FolderExists = _ => folder };

    static SessionCondition Of(HealthFacts facts, TaskSession? session = null) => SessionHealth.Of(session ?? Session, facts, Now);

    [Fact]
    public void A_listed_process_is_working_idle_starting_or_waiting()
    {
        Assert.Equal((SessionHealth.Working, true), Short(Of(Facts([Row(busy: true, state: "working")]))));
        Assert.Equal((SessionHealth.Idle, true), Short(Of(Facts([Row()]))));
        Assert.Contains("background job", Of(Facts([Row(busy: true)])).Why);
        Assert.Equal((SessionHealth.Starting, false), Short(Of(Facts([Row()], transcript: false))));
        Assert.Equal((SessionHealth.WaitsOnQuestion, true), Short(Of(Facts([Row(state: "blocked") with { Waiting = true }]))));
        Assert.Equal([42], Of(Facts([Row()])).Pids);
    }

    static (string, bool) Short(SessionCondition condition) => (condition.State, condition.Reachable);

    // A session stuck on its start question has a process the list leaves out (HostedBook, "THE WAITING CASE"), so finding
    // that process must not hide the reason. One whose job record is final died instead.
    [Fact]
    public void Listed_with_no_process_and_no_transcript_waits_at_its_start()
    {
        var stuck = Facts([Row(state: "blocked", process: false)], transcript: false, processes: new SessionProcess(77, Id));

        Assert.Equal((SessionHealth.WaitsAtStart, false), Short(Of(stuck)));
        Assert.Equal([77], Of(stuck).Pids);
        Assert.Equal(SessionHealth.WaitsAtStart, Of(stuck with { JobRecord = _ => new HostedOutcome("blocked", "stuck on a startup dialog", null) }).State);
        Assert.Equal(SessionHealth.Lost, Of(Facts([Row(process: false)], transcript: false) with { JobRecord = _ => new HostedOutcome("failed", null, null) }).State);
    }

    [Fact]
    public void A_running_session_whose_folder_is_gone_is_not_reached() =>
        Assert.Equal((SessionHealth.Idle, false), Short(Of(Facts([Row()], folder: false))));

    // The two rows a slow or a Windows Server machine gives for a session that runs all the same.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_process_the_list_misses_is_named(bool listed)
    {
        var condition = Of(Facts(listed ? [Row(state: "blocked", process: false)] : [], transcript: listed, processes: new SessionProcess(77, Id.ToUpperInvariant())));

        Assert.Equal((SessionHealth.NotListed, false), Short(condition));
        Assert.Equal([77], condition.Pids);
        Assert.Contains("77", condition.Why);
    }

    [Fact]
    public void Nothing_running_is_ended_while_it_can_be_resumed_and_lost_once_it_cannot()
    {
        Assert.Equal((SessionHealth.Ended, true), Short(Of(Facts([]))));
        Assert.Equal((SessionHealth.Ended, true), Short(Of(Facts([Row(state: "blocked", process: false)]))));
        Assert.Equal((SessionHealth.Lost, false), Short(Of(Facts([], transcript: false))));
        Assert.Contains(Session.Folder, Of(Facts([], folder: false)).Why);
    }

    [Fact]
    public void An_unreadable_list_says_why_and_a_process_still_counts()
    {
        var unread = Facts([]) with { Listed = Result.Failure<IReadOnlyCollection<ClaudeAgent>>("timed\r\nout") };

        Assert.Equal((SessionHealth.Unknown, false), Short(Of(unread)));
        Assert.EndsWith("timed out", Of(unread).Why);
        Assert.Equal(SessionHealth.NotListed, Of(unread with { Processes = Maybe.From<IReadOnlyList<SessionProcess>>([new(77, Id)]) }).State);
    }

    [Fact]
    public void The_boards_word_comes_before_the_list()
    {
        var facts = Facts([Row(busy: true, state: "working")]);

        Assert.Equal(SessionHealth.Moved, Of(facts, Session with { MovedAt = Now }).State);
        Assert.Equal(SessionHealth.Replaced, Of(facts, Session with { ReplacedAt = Now }).State);
        // Its process survived the End, which is worth saying.
        var ended = Of(facts, Session with { EndedByUserAt = Now });
        Assert.Equal((SessionHealth.EndedByUser, false), Short(ended));
        Assert.Contains("42", ended.Why);
    }

    [Theory]
    [InlineData(HostedState.Running, true, null, SessionHealth.Working, true)]
    [InlineData(HostedState.Running, false, null, SessionHealth.Idle, true)]
    [InlineData(HostedState.Running, false, HostedBook.WaitingProblem, SessionHealth.WaitsAtStart, false)]
    [InlineData(HostedState.Starting, false, null, SessionHealth.Starting, false)]
    [InlineData(HostedState.Refused, false, "no room", SessionHealth.Lost, false)]
    [InlineData(HostedState.Ended, false, null, SessionHealth.Ended, true)]
    public void A_servers_session_stands_as_its_row_says(string state, bool busy, string? problem, string expected, bool reachable)
    {
        var row = new HostedRow(Guid.NewGuid(), state, Id[..8], Id, busy, problem, Now);

        var condition = OnServer(new HostedHealth("IT-PC094", true, true, row));

        Assert.Equal((expected, reachable), Short(condition));
        Assert.Contains("IT-PC094", condition.Why);
    }

    // This PC's own list is empty for it, which says nothing about a session on a server.
    static SessionCondition OnServer(HostedHealth server) =>
        Of(Facts([]) with { Hosted = _ => server }, Session with { Host = Guid.NewGuid() });

    [Fact]
    public void A_server_that_is_away_silent_or_has_forgotten_it_says_so()
    {
        Assert.Equal(SessionHealth.ServerAway, OnServer(new HostedHealth("IT-PC094", false, true, Maybe<HostedRow>.None)).State);
        Assert.Equal(SessionHealth.Unknown, OnServer(new HostedHealth("IT-PC094", true, false, Maybe<HostedRow>.None)).State);
        Assert.Equal(SessionHealth.Lost, OnServer(new HostedHealth("IT-PC094", true, true, Maybe<HostedRow>.None)).State);
    }

    // The report's case: `claude --bg` printed a short id and the list never showed it.
    [Fact]
    public void An_unlisted_start_runs_died_or_cannot_be_told()
    {
        var start = new UnlistedStart(Id[..8], Session.Folder, Now, HoldsTask: true);

        Assert.Equal(SessionHealth.NotListed, SessionHealth.Of(start, Facts([], processes: new SessionProcess(77, Id)), Now).State);
        Assert.Equal(SessionHealth.Lost, SessionHealth.Of(start, Facts([]), Now).State);
        Assert.Equal(SessionHealth.Unknown, SessionHealth.Of(start, Facts([]) with { Processes = Maybe<IReadOnlyList<SessionProcess>>.None }, Now).State);
        // The list read for the answer may show it before Deskbar's own poll has joined it.
        Assert.Equal(SessionHealth.Idle, SessionHealth.Of(start, Facts([Row()]), Now).State);
    }

    static TaskItem Task(TaskStatus status, IReadOnlyList<TaskSession> sessions, params TaskComment[] comments) =>
        new(Guid.NewGuid(), "Fix it", Guid.NewGuid(), status, "", Maybe<string>.None, Now, Now, Now, sessions, comments);

    static TaskComment Said(string text, int minutesAgo, string? by = TaskComment.DeskbarAuthor) =>
        new(Guid.NewGuid(), Maybe.From(by!), Now.AddMinutes(-minutesAgo), text);

    [Fact]
    public void The_latest_failed_start_is_read_from_Deskbars_lines_only()
    {
        var task = Task(TaskStatus.InProgress, [Session],
            Said("Could not start a Claude session in E:\\repos\\Work:\n\nclaude is missing", 20),
            Said(LateListing.Line("06904f81", @"E:\repos\Work", 12), 10),
            Said("Resumed by Deskbar at 10:00", 2),
            Said("Could not start the engine", 1, by: null));

        var trouble = SessionHealth.TroubleOf(task).Value;

        Assert.True(LateListing.Says(trouble.Text));
        Assert.True(trouble.JoinedSince);
        Assert.True(SessionHealth.TroubleOf(Task(TaskStatus.InProgress, [], Said("Resumed by Deskbar at 10:00", 2))).HasNoValue);
    }

    // The question that follows a failed resume has no reason in it; the line before it does.
    [Fact]
    public void A_failed_resume_gives_Claudes_words() =>
        Assert.Contains("not trusted", SessionHealth.TroubleOf(Task(TaskStatus.WaitingOnYou, [Session],
            Said("Could not resume this session:\n\nWorkspace not trusted", 2), Said(SessionKeeper.ResumeFailed, 1))).Value.Text);

    [Theory]
    [InlineData("06904f81 waits")]
    [InlineData("trust")]
    public void A_start_waiting_on_a_question_is_a_trouble_too(string which) =>
        Assert.True(SessionHealth.TroubleOf(Task(TaskStatus.WaitingOnYou, [], Said(which == "trust"
            ? TrustQuestion.Text(@"E:\repos\Work", "Workspace not trusted")
            : WaitingAtStart.StartedLine("06904f81", @"E:\repos\Work"), 1))).HasValue);

    [Fact]
    public void The_whole_board_lists_only_what_needs_a_look()
    {
        var gone = Facts([], transcript: false);

        Assert.True(SessionHealth.NeedsALook(Task(TaskStatus.InProgress, [Session]), gone, Now));
        Assert.False(SessionHealth.NeedsALook(Task(TaskStatus.Done, [Session]), gone, Now));
        Assert.False(SessionHealth.NeedsALook(Task(TaskStatus.InProgress, [Session]), Facts([Row()]), Now));
        Assert.False(SessionHealth.NeedsALook(Task(TaskStatus.InProgress, [Session with { EndedByUserAt = Now }]), gone, Now));
        Assert.True(SessionHealth.NeedsALook(Task(TaskStatus.Backlog, [], Said("Could not start a Claude session in E:\\x:\n\nno", 1)), gone, Now));
        Assert.True(SessionHealth.NeedsALook(Task(TaskStatus.Backlog, []), gone with { Unlisted = _ => [new("06904f81", "", Now, true)] }, Now));
        // A good session settles it, whatever the thread says and whichever session joined last.
        var skipped = Said("The 10:00 run did not start: the last one still works", 1);
        Assert.False(SessionHealth.NeedsALook(Task(TaskStatus.InProgress, [Session], skipped), Facts([Row()]), Now));
        var later = new TaskSession("11111111-aaaa", Session.Folder, Now, Now);
        Assert.False(SessionHealth.NeedsALook(Task(TaskStatus.InProgress, [Session, later]), Facts([Row()]) with { TranscriptExists = s => s.Id == Id }, Now));
        Assert.False(SessionHealth.NeedsALook(Task(TaskStatus.InProgress, [Session with { Joined = Now }]), Facts([Row()], transcript: false), Now));
        Assert.False(SessionHealth.NeedsALook(Task(TaskStatus.Closed, []), gone with { Unlisted = _ => [new("06904f81", "", Now, true)] }, Now));
    }
}
