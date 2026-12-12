using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Tasks;
using Xunit;

namespace Deskbar.Core.Tests.Tasks;

// `task pr <url> --remove` (Deskbar-reports #59): a pull request recorded on a task by mistake, such as a colleague's
// noted only as a reference, comes off again, so the minute watch stops asking the session about it.
public sealed class RemovePullRequestTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 12, 18, 0, 0, TimeSpan.Zero);
    static readonly PullRequestLink Theirs = new("gepha-geo", "gpc-backend-api", 1879);
    static readonly PullRequestLink Mine = new("gepha-geo", "gpc-backend-api", 1880);

    static (TaskBoard Board, Guid Id) WithBoth()
    {
        var made = TaskBoard.Empty.Create("Backend fix", Maybe<Guid>.None,
            new TaskSession("s1", @"C:\repos\gpc", Now, Maybe<DateTimeOffset>.None), Now, Guid.NewGuid()).Value;
        var board = made.Board.AddPullRequest(made.Task.Id, Theirs, Now).Value.AddPullRequest(made.Task.Id, Mine, Now).Value;
        return (board, made.Task.Id);
    }

    [Fact]
    public void Removing_takes_it_off_the_task_and_its_own_thread_with_it()
    {
        var (board, id) = WithBoth();

        var task = board.RemovePullRequest(id, Theirs, Now).Value.Tasks.Single(t => t.Id == id);

        Assert.Equal([Mine.Key], task.PullRequests.Select(p => p.Key));
        Assert.DoesNotContain(task.Issues, i => i.Link.Key == Theirs.Key);
        Assert.Contains(task.Issues, i => i.Link.Key == Mine.Key);
    }

    // Off the task, the watch no longer has it in flight, so no nudge can name it.
    [Fact]
    public void A_removed_pull_request_is_no_longer_watched()
    {
        var (board, id) = WithBoth();

        var flying = RepoWatch.InFlight(board.RemovePullRequest(id, Theirs, Now).Value, RepoWatchState.Empty);

        Assert.DoesNotContain(flying.Values.SelectMany(x => x), x => x.Link.Key == Theirs.Key);
    }

    [Fact]
    public void A_deploy_pull_request_comes_off_too()
    {
        var (board, id) = WithBoth();
        var deploy = board.AddDeployPullRequest(id, Theirs, Now).Value;

        var task = deploy.RemovePullRequest(id, Theirs, Now).Value.Tasks.Single(t => t.Id == id);

        Assert.Empty(task.DeployPullRequests);
    }

    // A mistyped link is reported, not silently ignored.
    [Fact]
    public void One_the_task_does_not_list_fails()
    {
        var (board, id) = WithBoth();

        Assert.True(board.RemovePullRequest(id, new PullRequestLink("gepha-geo", "gpc-backend-api", 1), Now).IsFailure);
    }
}
