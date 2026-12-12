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
        public InboxPlace Place { get; set; } = new(Workspace, @"C:\repos\briefs");
        public TaskService Tasks { get; }
        public TaskFromThread From { get; }

        public Click(Func<TaskBoard, TaskBoard>? arrange = null)
        {
            Tasks = new TaskService(new MemoryStore { Stored = arrange?.Invoke(TaskBoard.Empty) ?? TaskBoard.Empty }, () => Now);
            Tasks.Load();
            From = new TaskFromThread(Tasks,
                _ =>
                {
                    Reads++;
                    return Task.FromResult(Answer);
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
}
