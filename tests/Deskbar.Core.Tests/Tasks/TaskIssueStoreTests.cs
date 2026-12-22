using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;

namespace Deskbar.Core.Tests.Tasks;

// Issues on a task (TaskItem.Issues): added once, remembered between looks, kept in tasks.json, and a look that tells
// something writes a Deskbar line and wakes the session through the watch's quiet road.
public sealed class TaskIssueStoreTests : IDisposable
{
    static readonly DateTimeOffset clock = new(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);
    static readonly IssueLink Issue3 = new("octo-org", "briefs", 3);

    readonly string dir = Path.Combine(Path.GetTempPath(), "deskbar-issues-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    sealed class MemoryStore : ITaskStore
    {
        public TaskBoard Stored { get; set; } = TaskBoard.Empty;

        public Result<TaskBoard> Load() => Stored;

        public Result Save(TaskBoard board) => Result.Success();
    }

    static (TaskBoard Board, TaskItem Task) Made()
    {
        var made = TaskBoard.Empty.Create("Shop task", Maybe<Guid>.None, new TaskSession("s1", @"C:\briefs", clock, Maybe<DateTimeOffset>.None), clock, Guid.NewGuid()).Value;
        return (made.Board, made.Task);
    }

    static (TaskService Service, Guid Id, List<WatchNudge> Nudges) Service(TaskBoard board, Guid id)
    {
        var service = new TaskService(new MemoryStore { Stored = board }, () => clock);
        service.Load();
        var nudges = new List<WatchNudge>();
        service.WatchNudges.Subscribe(nudges.Add);
        return (service, id, nudges);
    }

    [Fact]
    public void An_issue_is_added_once_with_its_side()
    {
        var (board, task) = Made();
        var added = board.AddIssue(task.Id, Issue3, IssueSide.Filed, clock).Value;
        var again = added.AddIssue(task.Id, new IssueLink("Octo-Org", "Briefs", 3), IssueSide.Picked, clock).Value;
        Assert.Same(added, again);
        Assert.Equal([new TaskIssue(Issue3, IssueSide.Filed, 0, false)], again.Tasks.Single().Issues);
    }

    // Task issue: Briefing starts like Filed (seen from comment 0, no Since), and the word "briefing" survives tasks.json.
    [Fact]
    public void A_briefing_issue_starts_like_a_filed_one_and_reads_back()
    {
        var (board, task) = Made();
        var added = board.AddIssue(task.Id, Issue3, IssueSide.Briefing, clock).Value;
        Assert.Equal([new TaskIssue(Issue3, IssueSide.Briefing, 0, false)], added.Tasks.Single().Issues);

        Directory.CreateDirectory(dir);
        var store = new JsonTaskStore(dir);
        Assert.True(store.Save(added).IsSuccess);
        Assert.Equal(IssueSide.Briefing, store.Load().Value.Tasks.Single().Issues.Single().Side);

        File.WriteAllText(Path.Combine(dir, "tasks.json"), File.ReadAllText(Path.Combine(dir, "tasks.json")).Replace("\"briefing\"", "\"nonsense\""));
        Assert.Equal(IssueSide.Filed, store.Load().Value.Tasks.Single().Issues.Single().Side);
    }

    // Task issue (TaskIssueWriter): the record of the last write to the task's own issue survives tasks.json in UTC, is
    // written through TaskService without moving UpdatedAt or writing a line, and a task without one reads as none.
    [Fact]
    public void A_briefing_sync_reads_back_and_moves_nothing_else()
    {
        var (board, task) = Made();
        var (service, id, _) = Service(board, task.Id);
        var sync = new BriefingSync("0123456789abcdef", "Shop task", true, new DateTimeOffset(2026, 12, 2, 14, 0, 0, TimeSpan.FromHours(4)));

        Assert.True(service.BriefingWritten(id, sync).IsSuccess);
        var written = service.Board.Tasks.Single();
        Assert.Equal(sync, written.BriefingSync.Value);
        Assert.Equal(task.UpdatedAt, written.UpdatedAt);
        Assert.Equal(task.Comments, written.Comments);

        Directory.CreateDirectory(dir);
        var store = new JsonTaskStore(dir);
        Assert.True(store.Save(service.Board).IsSuccess);
        var read = store.Load().Value.Tasks.Single().BriefingSync.Value;
        Assert.Equal(sync, read);
        Assert.Equal(TimeSpan.Zero, read.At.Offset);

        Assert.True(store.Save(board).IsSuccess);
        Assert.False(store.Load().Value.Tasks.Single().BriefingSync.HasValue);
        Assert.DoesNotContain("briefingSync", File.ReadAllText(Path.Combine(dir, "tasks.json")));
    }

    // Final review, minors: a record with no hash yet (only a close was written) keeps Finished across a restart, so the
    // close is not sent again; the "creating" mark (final review F4) survives as any record does.
    [Fact]
    public void A_briefing_sync_without_a_hash_and_the_creating_mark_read_back()
    {
        var (board, task) = Made();
        var closedOnly = new BriefingSync("", "", true, clock);
        Directory.CreateDirectory(dir);
        var store = new JsonTaskStore(dir);

        Assert.True(store.Save(board.BriefingWritten(task.Id, closedOnly).Value).IsSuccess);
        Assert.Equal(closedOnly, store.Load().Value.Tasks.Single().BriefingSync.Value);

        var mark = BriefingSync.Creating("octo-org/briefs", "Shop task", clock);
        Assert.True(store.Save(board.BriefingWritten(task.Id, mark).Value).IsSuccess);
        var read = store.Load().Value.Tasks.Single().BriefingSync.Value;
        Assert.Equal(mark, read);
        Assert.Equal("octo-org/briefs", read.CreatingIn.Value);
    }

    // Final review F4: a Filed thread becomes Briefing in place, keeping where the comment watch stood; an issue the
    // writer adopted starts unlooked-at from the given moment, so its old comments wake nobody.
    [Fact]
    public void A_filed_issue_is_resided_and_an_adopted_briefing_starts_unlooked_at()
    {
        var (board, task) = Made();
        var filed = board.AddIssue(task.Id, Issue3, IssueSide.Filed, clock).Value
            .RememberIssue(task.Id, new TaskIssue(Issue3, IssueSide.Filed, 12, false)).Value;

        var resided = filed.ResideIssue(task.Id, Issue3, IssueSide.Briefing).Value;
        Assert.Equal([new TaskIssue(Issue3, IssueSide.Briefing, 12, false)], resided.Tasks.Single().Issues);
        Assert.Same(resided, resided.ResideIssue(task.Id, Issue3, IssueSide.Briefing).Value);
        Assert.True(board.ResideIssue(task.Id, Issue3, IssueSide.Briefing).IsFailure);

        var adopted = board.AddIssue(task.Id, Issue3, IssueSide.Briefing, clock, since: clock.AddMinutes(5)).Value;
        Assert.Equal([new TaskIssue(Issue3, IssueSide.Briefing, null, false, clock.AddMinutes(5))], adopted.Tasks.Single().Issues);
    }

    [Fact]
    public void A_picked_up_issue_starts_unlooked_at()
    {
        var (board, task) = Made();
        Assert.Null(board.AddIssue(task.Id, Issue3, IssueSide.Picked, clock).Value.Tasks.Single().Issues.Single().LastComment);
    }

    [Fact]
    public void A_look_that_tells_writes_a_line_wakes_the_session_and_is_remembered()
    {
        var (board, task) = Made();
        var (service, id, nudges) = Service(board.AddIssue(task.Id, Issue3, IssueSide.Filed, clock).Value, task.Id);
        var comment = new IssueComment(41, "jane", TaskIssues.ExecutorMarker + "\nWhich shop?", "https://github.com/octo-org/briefs/issues/3#issuecomment-41", null, "MEMBER");

        service.IssueLooked(id, Issue3, new IssueFacts(false, "", [comment]), "jane");

        var after = service.Board.Tasks.Single();
        Assert.Equal(41, after.Issues.Single().LastComment);
        Assert.Contains(after.Comments, c => c.ByDeskbar && c.Markdown.Contains("Which shop?"));
        Assert.Contains("Which shop?", Assert.Single(nudges).Text);
        Assert.Equal(id, nudges[0].TaskId);
    }

    [Fact]
    public void A_look_with_nothing_new_writes_and_wakes_nothing()
    {
        var (board, task) = Made();
        var (service, id, nudges) = Service(board.AddIssue(task.Id, Issue3, IssueSide.Filed, clock).Value, task.Id);
        var before = service.Board.Tasks.Single().Comments.Count;

        service.IssueLooked(id, Issue3, new IssueFacts(false, "", [new IssueComment(5, "jane", TaskIssues.BusinessMarker + "\nmine", "u")]), "jane");

        Assert.Empty(nudges);
        Assert.Equal(before, service.Board.Tasks.Single().Comments.Count);
        Assert.Equal(5, service.Board.Tasks.Single().Issues.Single().LastComment);
    }

    // Task a0b3ec76: an unmarked comment under the shared login wakes the session unless one of the task's own sessions
    // posted it (the PostToolUse hook tells CommentsPosted); the posted id is forgotten once a look has passed it.
    [Fact]
    public void An_unmarked_same_login_comment_wakes_unless_the_task_posted_it()
    {
        var (board, task) = Made();
        var (service, id, nudges) = Service(board.AddIssue(task.Id, Issue3, IssueSide.Filed, clock).Value
            .RememberIssue(task.Id, new TaskIssue(Issue3, IssueSide.Filed, 10, false)).Value, task.Id);
        IssueComment Unmarked(long n, string text) =>
            new(n, "jane", text, $"https://github.com/octo-org/briefs/issues/3#issuecomment-{n}", null, "MEMBER");

        service.CommentsPosted(id, [new PostedComment(Issue3, 11)]);
        service.IssueLooked(id, Issue3, new IssueFacts(false, "", [Unmarked(11, "my own reply")]), "jane");
        Assert.Empty(nudges);

        service.IssueLooked(id, Issue3, new IssueFacts(false, "", [Unmarked(11, "my own reply"), Unmarked(12, "the other PC's answer")]), "jane");
        Assert.Contains("the other PC's answer", Assert.Single(nudges).Text);
        Assert.Equal(12, service.Board.Tasks.Single().Issues.Single().LastComment);
    }

    // Deskbar-reports #136: the author session asked a colleague on its own pull request with the asker marker and the hook
    // never reported the comment's id. The look still knows it as the task's own; a second task on this board that asked
    // on the same pull request makes such a comment the other side's again, since it may be that task's.
    [Fact]
    public void An_own_ask_on_ones_own_pull_request_does_not_wake_without_the_hook()
    {
        var pull = new IssueLink("o", "r", 7, IssueKind.PullRequest);
        IssueComment Ask(long n, string text) =>
            new(n, "jane", text + "\n" + TaskIssues.AskerMarker, $"https://github.com/o/r/pull/7#issuecomment-{n}", null, "MEMBER");
        var (board, task) = Made();
        var owned = board.AddIssue(task.Id, pull, IssueSide.Author, clock).Value
            .RememberIssue(task.Id, new TaskIssue(pull, IssueSide.Author, 10, false)).Value;

        var (service, id, nudges) = Service(owned, task.Id);
        service.IssueLooked(id, pull, new IssueFacts(false, "", [Ask(11, "Please merge this.")]), "jane");
        Assert.Empty(nudges);
        Assert.Equal(11, service.Board.Tasks.Single().Issues.Single().LastComment);

        var asker = owned.Create("Asking task", Maybe<Guid>.None, new TaskSession("s2", @"C:\other", clock, Maybe<DateTimeOffset>.None), clock, Guid.NewGuid()).Value;
        var both = asker.Board.AddIssue(asker.Task.Id, pull, IssueSide.Asked, clock).Value;
        var (shared, sharedId, sharedNudges) = Service(both, task.Id);
        shared.IssueLooked(sharedId, pull, new IssueFacts(false, "", [Ask(11, "Why this way?")]), "jane");
        Assert.Contains("Why this way?", Assert.Single(sharedNudges).Text);
    }

    [Fact]
    public void The_issues_survive_a_save_and_a_load()
    {
        var (board, task) = Made();
        var saved = board.AddIssue(task.Id, Issue3, IssueSide.Filed, clock).Value
            .RememberIssue(task.Id, new TaskIssue(Issue3, IssueSide.Filed, 77, true)).Value
            .AddIssue(task.Id, new IssueLink("octo-org", "briefs", 4), IssueSide.Picked, clock).Value;
        var store = new JsonTaskStore(dir);

        Assert.True(store.Save(saved).IsSuccess);
        Assert.Contains("\"issues\"", File.ReadAllText(Path.Combine(dir, "tasks.json")));
        Assert.Equal(saved.Tasks.Single().Issues, store.Load().Value.Tasks.Single().Issues);
    }

    // A pull request is a thread the watch follows too (PR comment watch): its kind and its two new sides survive a save.
    [Theory]
    [InlineData(IssueSide.Asked)]
    [InlineData(IssueSide.Author)]
    public void Pull_request_thread_round_trips(IssueSide side)
    {
        var (board, task) = Made();
        var pull = new IssueLink("o", "r", 7, IssueKind.PullRequest);
        var saved = board.AddIssue(task.Id, pull, side, clock).Value
            .RememberIssue(task.Id, new TaskIssue(pull, side, 12, false, clock)).Value;
        var store = new JsonTaskStore(dir);

        Assert.True(store.Save(saved).IsSuccess);
        var loaded = store.Load().Value.Tasks.Single().Issues.Single();
        Assert.Equal(new TaskIssue(pull, side, 12, false, clock), loaded);
        Assert.Equal(IssueKind.PullRequest, loaded.Link.Kind);
    }


    // Deskbar-reports #109: a pull request's review mark (TaskIssue.LastReview) survives a save and a load, and a thread
    // without one reads back without one.
    [Fact]
    public void The_review_mark_round_trips()
    {
        var (board, task) = Made();
        var pull = new IssueLink("o", "r", 7, IssueKind.PullRequest);
        var other = new IssueLink("o", "r", 8, IssueKind.PullRequest);
        var added = board.AddIssue(task.Id, pull, IssueSide.Asked, clock).Value.AddIssue(task.Id, other, IssueSide.Asked, clock).Value;
        var looked = added.Tasks.Single().Issues.Single(i => i.Link.Number == 7) with { LastComment = 5, LastReview = 6321814820 };
        var saved = added.RememberIssue(task.Id, looked).Value;
        var store = new JsonTaskStore(dir);

        Assert.True(store.Save(saved).IsSuccess);
        var issues = new JsonTaskStore(dir).Load().Value.Tasks.Single().Issues;
        Assert.Equal(6321814820, issues.Single(i => i.Link.Number == 7).LastReview);
        Assert.Null(issues.Single(i => i.Link.Number == 8).LastReview);
    }

    // Deskbar task 384cf3ad: the mark of a pull request's comments on lines of the code (TaskIssue.LastLineComment)
    // survives a save and a load, and a thread without one reads back without one.
    [Fact]
    public void The_line_comment_mark_round_trips()
    {
        var (board, task) = Made();
        var pull = new IssueLink("o", "r", 7, IssueKind.PullRequest);
        var other = new IssueLink("o", "r", 8, IssueKind.PullRequest);
        var added = board.AddIssue(task.Id, pull, IssueSide.Author, clock).Value.AddIssue(task.Id, other, IssueSide.Author, clock).Value;
        var looked = added.Tasks.Single().Issues.Single(i => i.Link.Number == 7) with { LastComment = 5, LastLineAt = clock, LastLineComment = 2617263482 };
        var saved = added.RememberIssue(task.Id, looked).Value;

        Assert.True(new JsonTaskStore(dir).Save(saved).IsSuccess);
        var issues = new JsonTaskStore(dir).Load().Value.Tasks.Single().Issues;
        Assert.Equal(2617263482, issues.Single(i => i.Link.Number == 7).LastLineComment);
        Assert.Equal(clock, issues.Single(i => i.Link.Number == 7).LastLineAt);
        Assert.Null(issues.Single(i => i.Link.Number == 8).LastLineComment);
        Assert.Null(issues.Single(i => i.Link.Number == 8).LastLineAt);
    }

    // Final review of PR 2, I1: the click-origin bit (TaskIssue.Clicked) survives a save and a load, is written only when
    // true, and anything but true reads as false.
    [Fact]
    public void A_clicked_thread_round_trips_and_only_true_is_written()
    {
        var (board, task) = Made();
        var pull = new IssueLink("o", "r", 7, IssueKind.PullRequest);
        var other = new IssueLink("o", "r", 8, IssueKind.PullRequest);
        var saved = board.AddIssue(task.Id, pull, IssueSide.Picked, clock, null, clicked: true).Value
            .AddIssue(task.Id, other, IssueSide.Picked, clock).Value;
        var store = new JsonTaskStore(dir);

        Assert.True(store.Save(saved).IsSuccess);
        var issues = store.Load().Value.Tasks.Single().Issues;
        Assert.True(issues.Single(i => i.Link.Number == 7).Clicked);
        Assert.False(issues.Single(i => i.Link.Number == 8).Clicked);
        var json = File.ReadAllText(Path.Combine(dir, "tasks.json"));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(json, "\"clicked\""));

        var odd = System.Text.RegularExpressions.Regex.Replace(json, "\"clicked\"\\s*:\\s*true", "\"clicked\":\"yes\"");
        Assert.NotEqual(json, odd);
        File.WriteAllText(Path.Combine(dir, "tasks.json"), odd);
        Assert.False(new JsonTaskStore(dir).Load().Value.Tasks.Single().Issues.Single(i => i.Link.Number == 7).Clicked);
    }

    // Deskbar task 7e033766: the review bit (TaskIssue.Reviews) survives a save and a load and is written only when true.
    [Fact]
    public void A_reviewed_thread_round_trips_and_only_true_is_written()
    {
        var (board, task) = Made();
        var pull = new IssueLink("o", "r", 7, IssueKind.PullRequest);
        var other = new IssueLink("o", "r", 8, IssueKind.PullRequest);
        var saved = board.AddIssue(task.Id, pull, IssueSide.Picked, clock, null, reviews: true).Value
            .AddIssue(task.Id, other, IssueSide.Picked, clock).Value;
        var store = new JsonTaskStore(dir);

        Assert.True(store.Save(saved).IsSuccess);
        var issues = store.Load().Value.Tasks.Single().Issues;
        Assert.True(issues.Single(i => i.Link.Number == 7).Reviews);
        Assert.False(issues.Single(i => i.Link.Number == 8).Reviews);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(Path.Combine(dir, "tasks.json")), "\"reviews\""));
    }

    // Deskbar task ea466083: a comment the task's session posts on its thread marks the thread announced (TaskIssue.Announced),
    // which survives a save and a load and is written only when true; a thread the task does not hold changes nothing.
    // TaskIssue.HeardClosed (Deskbar task b33b9d9f): set by the close itself, kept across a restart, written only when true.
    [Fact]
    public void A_closed_tasks_threads_are_marked_heard_and_the_mark_round_trips()
    {
        var made = TaskBoard.Empty.AddNote("Shop task", Maybe<Guid>.None, DateTimeOffset.UnixEpoch, Guid.NewGuid()).Value;
        var open = made.Board.AddIssue(made.Task.Id, new IssueLink("octo-org", "briefs", 3), IssueSide.Picked, DateTimeOffset.UnixEpoch).Value;
        var store = new JsonTaskStore(dir);
        string Written() => File.ReadAllText(Path.Combine(dir, "tasks.json"));

        Assert.True(store.Save(open).IsSuccess);
        Assert.DoesNotContain("heardClosed", Written());

        Assert.True(store.Save(open.Close(made.Task.Id, DateTimeOffset.UnixEpoch).Value).IsSuccess);
        Assert.Contains("heardClosed", Written());
        Assert.True(store.Load().Value.Tasks.Single().Issues.Single().HeardClosed);
    }

    [Fact]
    public void A_posted_comment_marks_the_thread_announced_and_it_round_trips()
    {
        var (board, task) = Made();
        var other = new IssueLink("octo-org", "briefs", 4);
        var store = new JsonTaskStore(dir);
        var service = new TaskService(store, () => clock);
        Assert.True(store.Save(board.AddIssue(task.Id, Issue3, IssueSide.Picked, clock).Value.AddIssue(task.Id, other, IssueSide.Picked, clock).Value).IsSuccess);
        service.Load();

        service.CommentsPosted(task.Id, [new PostedComment(Issue3, 11), new PostedComment(new IssueLink("octo-org", "briefs", 9), 12)]);

        var issues = new JsonTaskStore(dir).Load().Value.Tasks.Single().Issues;
        Assert.True(issues.Single(i => i.Link.Number == 3).Announced);
        Assert.False(issues.Single(i => i.Link.Number == 4).Announced);
        Assert.Equal(2, issues.Count);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(Path.Combine(dir, "tasks.json")), "\"announced\""));
    }

    // Deskbar task ea466083, review: a look that finds this login's own marked comment on the thread marks it announced,
    // so a task in flight before the field existed is not asked for its opening comment again. Another login's comment,
    // or one without this side's marker, does not.
    [Fact]
    public void A_look_that_finds_this_sides_comment_marks_the_thread_announced()
    {
        var (board, task) = Made();
        var (service, id, _) = Service(board.AddIssue(task.Id, Issue3, IssueSide.Picked, clock).Value, task.Id);
        IssueComment Said(long n, string login, string text) =>
            new(n, login, text, $"https://github.com/octo-org/briefs/issues/3#issuecomment-{n}", null, "MEMBER");

        service.IssueLooked(id, Issue3, new IssueFacts(false, "", [Said(1, "lika", $"please do it\n{TaskIssues.ExecutorMarker}"), Said(2, "jane", "unmarked")]), "jane");
        Assert.False(service.Board.Tasks.Single().Issues.Single().Announced);

        service.IssueLooked(id, Issue3, new IssueFacts(false, "", [Said(3, "jane", $"Started on this.\n\n{TaskIssues.ExecutorMarker}")]), "jane");
        Assert.True(service.Board.Tasks.Single().Issues.Single().Announced);
    }

    [Fact]
    public void Stored_issue_reads_unchanged()
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "tasks.json"), """
            {"version":2,"tasks":[{"id":"6e4dc116-25fd-4f3a-9c1e-0d2b3a4c5d6e","title":"t","status":"InProgress",
             "created":"2026-11-25T10:00:00Z","updatedAt":"2026-11-25T10:00:00Z",
             "issues":[{"url":"https://github.com/o/r/issues/3","side":"picked","lastComment":5}]}]}
            """);

        var issue = new JsonTaskStore(dir).Load().Value.Tasks.Single().Issues.Single();

        Assert.Equal(IssueKind.Issue, issue.Link.Kind);
        Assert.Equal(IssueSide.Picked, issue.Side);
        Assert.Equal(5, issue.LastComment);
    }

    [Fact]
    public void No_issues_write_no_field()
    {
        var (board, _) = Made();
        Assert.True(new JsonTaskStore(dir).Save(board).IsSuccess);
        Assert.DoesNotContain("\"issues\"", File.ReadAllText(Path.Combine(dir, "tasks.json")));
    }

    [Theory]
    [InlineData("\"issues\": 5", 0)]
    [InlineData("\"issues\": [5, {\"url\":\"nonsense\"}, {\"url\":\"https://github.com/octo-org/briefs/issues/3\",\"side\":\"picked\",\"lastComment\":\"x\"}]", 1)]
    public void An_odd_field_never_fails_the_file(string field, int expected)
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "tasks.json"), $$"""
            {"version":2,"tasks":[{"id":"6e4dc116-25fd-4f3a-9c1e-0d2b3a4c5d6e","title":"t","status":"InProgress",
             "created":"2026-11-25T10:00:00Z","updatedAt":"2026-11-25T10:00:00Z",{{field}}}]}
            """);

        var loaded = new JsonTaskStore(dir).Load();
        Assert.True(loaded.IsSuccess, loaded.IsFailure ? loaded.Error : "");
        Assert.Equal(expected, loaded.Value.Tasks.Single().Issues.Count);
    }
}
