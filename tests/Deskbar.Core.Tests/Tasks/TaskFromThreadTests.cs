using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;

namespace Deskbar.Core.Tests.Tasks;

// The "Start a Deskbar task" button's click (TaskFromThread, spec docs/superpowers/specs/2026-12-10-task-issue-design.md,
// "The button" steps 1 to 4): the task that already holds the thread is opened without reading anything, else one is made
// through the inbox's take path, assigned to the person and starting nothing. gh is a fake that counts its reads.
public sealed class TaskFromThreadTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);
    static readonly IssueLink Thread = new("octo-org", "briefs", 3);
    static readonly IssueLink Pull = new("octo-org", "briefs", 9, IssueKind.PullRequest);
    static readonly Guid Workspace = Guid.Parse("33333333-3333-3333-3333-333333333333");
    const string Me = "octo-me";

    sealed class MemoryStore : ITaskStore
    {
        public TaskBoard Stored { get; set; } = TaskBoard.Empty;

        public Result<TaskBoard> Load() => Stored;

        public Result Save(TaskBoard board) => Result.Success();
    }

    sealed class Click
    {
        public int Reads { get; private set; }
        public List<string> Placed { get; } = [];
        public Result<ThreadFacts> Answer { get; set; } = Result.Success(Facts());
        // When set, a read waits for it (a gh call still out); the test completes it.
        public TaskCompletionSource? Gate { get; set; }
        public InboxPlace Place { get; set; } = new(Workspace, @"C:\repos\briefs");
        public TaskService Tasks { get; }
        public TaskFromThread From { get; }

        public Click(Func<TaskBoard, TaskBoard>? arrange = null)
        {
            Tasks = new TaskService(new MemoryStore { Stored = arrange?.Invoke(TaskBoard.Empty) ?? TaskBoard.Empty }, () => Now);
            Tasks.Load();
            From = new TaskFromThread(Tasks,
                async _ =>
                {
                    Reads++;
                    if (Gate is { } gate) await gate.Task;
                    return Answer;
                },
                () => Me,
                repo =>
                {
                    Placed.Add(repo);
                    return Place;
                });
        }
    }

    static ThreadFacts Facts(string body = "Please look at this.", string[]? labels = null, string[]? assignees = null) =>
        new("Fix the thing", body, "dana", "MEMBER", true, labels ?? [], assignees ?? []);

    // A board with one task holding the thread on the given side.
    static Func<TaskBoard, TaskBoard> Holding(IssueLink link, IssueSide side, Guid id, DateTimeOffset? updated = null) => board =>
    {
        var made = board.AddNote("Holder", Maybe<Guid>.None, updated ?? Now, id).Value;
        return made.Board.AddIssue(id, link, side, updated ?? Now, null).Value;
    };

    [Fact]
    public async Task A_thread_held_as_briefing_opens_that_task_and_reads_nothing()
    {
        var id = Guid.NewGuid();
        var click = new Click(Holding(Thread, IssueSide.Briefing, id));

        var opened = await click.From.Open(Thread);

        Assert.Equal(id, opened.Value);
        Assert.Equal(0, click.Reads);
        Assert.Single(click.Tasks.Board.Tasks);
    }

    [Fact]
    public async Task A_thread_held_as_picked_opens_that_task()
    {
        var id = Guid.NewGuid();
        var click = new Click(Holding(Thread, IssueSide.Picked, id));

        Assert.Equal(id, (await click.From.Open(Thread)).Value);
        Assert.Equal(0, click.Reads);
    }

    [Fact]
    public async Task A_new_thread_makes_one_task_assigned_to_me_and_starts_nothing()
    {
        var click = new Click();

        var made = await click.From.Open(Thread);

        var task = Assert.Single(click.Tasks.Board.Tasks);
        Assert.Equal(task.Id, made.Value);
        Assert.Equal("Fix the thing", task.Title);
        Assert.Equal(Assignee.Me, task.Assignee);
        Assert.Equal(Workspace, task.WorkspaceId.Value);
        Assert.Equal(IssueSide.Picked, Assert.Single(task.Issues).Side);
        Assert.Empty(task.Sessions);
        Assert.Equal(["octo-org/briefs"], click.Placed);
        Assert.Contains(Thread.Url, task.Description);
        Assert.Contains("Please look at this.", task.Description);
    }

    [Fact]
    public async Task Clicking_twice_makes_one_task()
    {
        var click = new Click();

        var first = await click.From.Open(Thread);
        var second = await click.From.Open(Thread);

        Assert.Equal(first.Value, second.Value);
        Assert.Single(click.Tasks.Board.Tasks);
        Assert.Equal(1, click.Reads);
    }

    [Fact]
    public async Task A_failed_read_makes_no_task()
    {
        var click = new Click { };
        click.Answer = Result.Failure<ThreadFacts>("gh: HTTP 404: Not Found\nsecond line");

        var made = await click.From.Open(Thread);

        Assert.True(made.IsFailure);
        Assert.Contains("briefs#3", made.Error);
        Assert.Contains("HTTP 404", made.Error);
        Assert.DoesNotContain("second line", made.Error);
        Assert.Empty(click.Tasks.Board.Tasks);
    }

    [Fact]
    public async Task A_thread_naming_a_task_on_this_board_is_related_to_it()
    {
        var other = Guid.NewGuid();
        var click = new Click(board => board.AddNote("Other", Maybe<Guid>.None, Now, other).Value.Board);
        click.Answer = Result.Success(Facts(body: $"The brief.\n\n<!-- deskbar:task {other} -->"));

        var made = await click.From.Open(Thread);

        var task = click.Tasks.Board.Tasks.Single(t => t.Id == made.Value);
        Assert.Contains(other, task.Related);
    }

    [Fact]
    public async Task An_unassigned_claude_issue_is_unclaimed()
    {
        var click = new Click();
        click.Answer = Result.Success(Facts(labels: ["claude"]));

        var made = await click.From.Open(Thread);

        Assert.True(click.Tasks.Board.Tasks.Single(t => t.Id == made.Value).Unclaimed);
    }

    [Fact]
    public async Task A_claude_thread_assigned_to_someone_else_is_not_unclaimed()
    {
        var click = new Click();
        click.Answer = Result.Success(Facts(labels: ["claude"], assignees: ["someone-else"]));

        var made = await click.From.Open(Thread);

        Assert.False(click.Tasks.Board.Tasks.Single(t => t.Id == made.Value).Unclaimed);
    }

    [Fact]
    public async Task An_unlabelled_thread_is_not_unclaimed()
    {
        var click = new Click();
        click.Answer = Result.Success(Facts());

        var made = await click.From.Open(Thread);

        Assert.False(click.Tasks.Board.Tasks.Single(t => t.Id == made.Value).Unclaimed);
    }

    [Fact]
    public async Task A_claude_issue_assigned_only_to_me_is_unclaimed()
    {
        var click = new Click();
        click.Answer = Result.Success(Facts(labels: ["claude"], assignees: [Me]));

        var made = await click.From.Open(Thread);

        Assert.True(click.Tasks.Board.Tasks.Single(t => t.Id == made.Value).Unclaimed);
    }

    [Fact]
    public async Task A_claude_issue_assigned_to_me_and_someone_else_is_not_unclaimed()
    {
        var click = new Click();
        click.Answer = Result.Success(Facts(labels: ["claude"], assignees: [Me, "someone-else"]));

        var made = await click.From.Open(Thread);

        Assert.False(click.Tasks.Board.Tasks.Single(t => t.Id == made.Value).Unclaimed);
    }

    [Fact]
    public async Task An_unassigned_claude_pull_request_is_not_unclaimed()
    {
        var click = new Click();
        click.Answer = Result.Success(Facts(labels: ["claude"]));

        var made = await click.From.Open(Pull);

        Assert.False(click.Tasks.Board.Tasks.Single(t => t.Id == made.Value).Unclaimed);
    }

    // An Asked holder put a question on the thread; it is not the work the thread asks for, so a click makes that work's task.
    [Fact]
    public async Task An_asked_holder_does_not_count()
    {
        var click = new Click(Holding(Thread, IssueSide.Asked, Guid.NewGuid()));

        var made = await click.From.Open(Thread);

        Assert.Equal(1, click.Reads);
        Assert.Equal(2, click.Tasks.Board.Tasks.Count);
        Assert.Contains(click.Tasks.Board.Tasks, t => t.Id == made.Value && t.Issues.Any(i => i.Side == IssueSide.Picked));
    }

    [Fact]
    public async Task The_newest_holder_wins()
    {
        var older = Guid.NewGuid();
        var newer = Guid.NewGuid();
        var click = new Click(board => Holding(Thread, IssueSide.Picked, newer, Now.AddHours(1))(Holding(Thread, IssueSide.Briefing, older, Now)(board)));

        Assert.Equal(newer, (await click.From.Open(Thread)).Value);
    }

    [Fact]
    public async Task Two_clicks_while_the_read_is_out_make_one_task()
    {
        var click = new Click { Gate = new TaskCompletionSource() };

        var first = click.From.Open(Thread);
        var second = click.From.Open(Thread);
        click.Gate.SetResult();

        var ids = await Task.WhenAll(first, second);
        Assert.Equal(ids[0].Value, ids[1].Value);
        Assert.Single(click.Tasks.Board.Tasks);
        Assert.Equal(1, click.Reads);
    }

    [Fact]
    public async Task A_holder_that_appears_while_the_read_is_out_is_returned_without_a_take()
    {
        var click = new Click { Gate = new TaskCompletionSource() };

        var open = click.From.Open(Thread);
        // The inbox took the thread meanwhile.
        click.Tasks.TakeThread(new InboxThread(Thread, "Taken", "", "dana", "MEMBER", Now, false), "dana", new InboxPlace(Maybe<Guid>.None, Maybe<string>.None), Maybe<Guid>.None);
        var taken = click.Tasks.Board.Tasks.Single();
        click.Gate.SetResult();

        Assert.Equal(taken.Id, (await open).Value);
        Assert.Single(click.Tasks.Board.Tasks);
    }

    // Final review of PR 2, I2: the owner clicking the button atop their own pull request (held as Author by the task that
    // made it) opens that task: nothing is read, nothing is taken, no second task asks the first.
    [Fact]
    public async Task A_pull_request_held_as_author_opens_that_task_without_a_read_or_a_take()
    {
        var id = Guid.NewGuid();
        var click = new Click(Holding(Pull, IssueSide.Author, id));

        var opened = await click.From.Open(Pull);

        Assert.Equal(id, opened.Value);
        Assert.Equal(0, click.Reads);
        var task = Assert.Single(click.Tasks.Board.Tasks);
        Assert.Equal(IssueSide.Author, Assert.Single(task.Issues).Side);
    }

    // Final review of PR 2, M4: a closed thread is nobody's to take, so its click-made task is never Unclaimed, whatever
    // its labels and assignees say.
    [Fact]
    public async Task A_closed_claude_issue_is_not_unclaimed()
    {
        var click = new Click { Answer = Result.Success(Facts(labels: ["claude"]) with { Open = false }) };

        var made = await click.From.Open(Thread);

        Assert.False(click.Tasks.Board.Tasks.Single(t => t.Id == made.Value).Unclaimed);
        Assert.False((Facts(labels: ["claude"]) with { Open = false }).FreeForClaude(Thread, Maybe.From(Me)));
        Assert.True(Facts(labels: ["claude"]).FreeForClaude(Thread, Maybe.From(Me)));
    }

    // Final review of PR 2, I1: a click on someone's pull request asks its owner, so its thread is marked as a click's and
    // writes the asker marker; the same pull request taken by the inbox is answered for its owner, with the author marker.
    [Fact]
    public async Task A_clicked_pull_request_asks_and_an_inbox_taken_one_answers()
    {
        var click = new Click();

        var made = await click.From.Open(Pull);

        var clicked = Assert.Single(click.Tasks.Board.Tasks.Single(t => t.Id == made.Value).Issues);
        Assert.True(clicked.Clicked);
        Assert.Equal(TaskIssues.AskerMarker, TaskIssues.OwnMarker(clicked));

        var inbox = new Click();
        var taken = inbox.Tasks.TakeThread(new InboxThread(Pull, "Why this way?", "", "dana", "MEMBER", Now, false), "dana",
            new InboxPlace(Maybe<Guid>.None, Maybe<string>.None), Maybe<Guid>.None).Value;
        var answered = Assert.Single(taken.Issues);
        Assert.False(answered.Clicked);
        Assert.Equal(TaskIssues.AuthorMarker, TaskIssues.OwnMarker(answered));
    }

    // A clicked issue keeps the executor marker: the clicker works on what the issue asks, as a pick-up does.
    [Fact]
    public async Task A_clicked_issue_keeps_the_executor_marker()
    {
        var click = new Click();

        var made = await click.From.Open(Thread);

        var issue = Assert.Single(click.Tasks.Board.Tasks.Single(t => t.Id == made.Value).Issues);
        Assert.True(issue.Clicked);
        Assert.Equal(TaskIssues.ExecutorMarker, TaskIssues.OwnMarker(issue));
    }

    // Final review of PR 2, M12: the person's Start anyway on an Unclaimed task writes the line, then clears the mark, so the
    // start that follows makes no claim. A task that is not Unclaimed is refused and nothing is written.
    [Fact]
    public async Task Starting_without_a_claim_writes_the_line_and_clears_the_mark()
    {
        var click = new Click { Answer = Result.Success(Facts(labels: ["claude"])) };
        var made = await click.From.Open(Thread);
        Assert.True(click.Tasks.Board.Tasks.Single().Unclaimed);

        Assert.True(click.Tasks.StartedWithoutClaim(made.Value).IsSuccess);

        var task = click.Tasks.Board.Tasks.Single();
        Assert.False(task.Unclaimed);
        Assert.Equal(TaskService.StartedWithoutClaimLine, task.Comments[^1].Markdown);
        Assert.Equal("Started without a claim: another Claude may be working on this thread.", TaskService.StartedWithoutClaimLine);

        var comments = task.Comments.Count;
        Assert.True(click.Tasks.StartedWithoutClaim(made.Value).IsFailure);
        Assert.Equal(comments, click.Tasks.Board.Tasks.Single().Comments.Count);
        Assert.True(click.Tasks.StartedWithoutClaim(Guid.NewGuid()).IsFailure);
    }

    // Final review of PR 2, M1: the clicker sees another PC's claim on the thread as a line before pressing Start; the
    // comment watch (TaskService.IssueLooked) hands the task's Unclaimed mark to the look.
    [Fact]
    public async Task An_unclaimed_task_shows_another_pcs_claim_as_a_line()
    {
        var click = new Click { Answer = Result.Success(Facts(labels: ["claude"])) };
        var made = await click.From.Open(Thread);
        var claim = new IssueComment(5, "bob", InboxRules.ClaimBody(Guid.NewGuid(), "bob", "PC1"),
            "https://github.com/octo-org/briefs/issues/3#issuecomment-5", Now.AddMinutes(1), "MEMBER");

        click.Tasks.IssueLooked(made.Value, Thread, new IssueFacts(false, "", [claim]), Me);

        Assert.Contains(click.Tasks.Board.Tasks.Single().Comments, c => c.Markdown.StartsWith("Taken on GitHub: Taken by bob's Claude on PC1.", StringComparison.Ordinal));
    }
}
