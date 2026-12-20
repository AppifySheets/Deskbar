using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// Deskbar task e9aff00f: the merge loop the project line's button posts on the assistant's page (MergeLoop).
public class MergeLoopTests
{
    static readonly DateTimeOffset At = new(2026, 12, 20, 9, 0, 0, TimeSpan.Zero);

    static TaskItem Task(string title, params PullRequestLink[] pullRequests) =>
        new(Guid.NewGuid(), title, Maybe<Guid>.None, TaskStatus.InProgress, "", Maybe<string>.None, At, At, At, [], [])
        {
            PullRequests = pullRequests,
        };

    // Every repository once, lower-cased and sorted, from pull requests and deploy pull requests alike.
    [Fact]
    public void Repositories_are_the_tasks_pull_requests_repositories_each_once()
    {
        var tasks = new[]
        {
            Task("a", new PullRequestLink("AppifySheets", "Deskbar", 1), new PullRequestLink("AppifySheets", "deskbar", 2)),
            Task("b") with { DeployPullRequests = [new PullRequestLink("AppifySheets", "stacks", 12)] },
            Task("c", new PullRequestLink("AppifySheets", "iam.ge", 3)),
        };

        Assert.Equal(["appifysheets/deskbar", "appifysheets/iam.ge", "appifysheets/stacks"], MergeLoop.Repositories(tasks));
    }

    // Nothing a task stored can put shell syntax into the script the user runs.
    [Fact]
    public void A_repository_that_is_not_owner_and_name_is_left_out()
    {
        var tasks = new[] { Task("a", new PullRequestLink("x;rm", "-rf $(boom)", 1), new PullRequestLink("AppifySheets", "Deskbar", 2)) };

        Assert.Equal(["appifysheets/deskbar"], MergeLoop.Repositories(tasks));
    }

    // The point of the task: no pull request number in the script, only the repositories; drafts are left out by GitHub's
    // own listing, and every merge is Rebase and merge.
    [Fact]
    public void The_script_names_repositories_and_no_pull_request()
    {
        var script = MergeLoop.Script(["appifysheets/deskbar", "appifysheets/stacks"]);

        Assert.Contains("for repo in appifysheets/deskbar appifysheets/stacks; do", script);
        Assert.Contains("select(.isDraft | not)", script);
        Assert.Contains("gh pr merge \"$n\" --repo \"$repo\" --rebase", script);
        Assert.DoesNotContain("--squash", script);
    }

    // The card holds the script in a bash block, which the page draws with Run here.
    [Fact]
    public void The_message_carries_the_script_in_a_bash_block()
    {
        var message = MergeLoop.Message("Deskbar", ["appifysheets/deskbar"]);

        Assert.Contains("```bash\n" + MergeLoop.Script(["appifysheets/deskbar"]).ReplaceLineEndings("\n") + "\n```", message.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void Failures_are_read_from_the_FAILED_lines_each_once()
    {
        var output = """
            MERGED appifysheets/deskbar#10
            FAILED appifysheets/deskbar#11 (CONFLICTING): Pull request is not mergeable
            FAILED appifysheets/deskbar#11 (CONFLICTING): again
            FAILED appifysheets/stacks#0 (LIST): could not resolve
            merged 1, failed 2
            """;

        var failures = MergeLoop.Failures(output);

        Assert.Equal(["appifysheets/deskbar#11", "appifysheets/stacks#0"], failures.Select(f => f.Key));
        Assert.Equal("FAILED appifysheets/deskbar#11 (CONFLICTING): Pull request is not mergeable", failures[0].Line);
    }

    // Everything merged: the reply goes to the assistant as it is, with nothing to hand on.
    [Fact]
    public void No_failure_hands_nothing_on() =>
        Assert.Equal("", MergeLoop.HandOff("MERGED appifysheets/deskbar#10\nmerged 1, failed 0", []));

    // Each failure names the task that owns its pull request: the open one, else says the closed one needs a new task,
    // else that no task has it.
    [Fact]
    public void Each_failure_names_its_pull_requests_task()
    {
        var open = Task("Fix the bar", new PullRequestLink("AppifySheets", "Deskbar", 11));
        var closed = Task("Old work", new PullRequestLink("AppifySheets", "Deskbar", 12)) with { Status = TaskStatus.Closed };
        var output = """
            FAILED appifysheets/deskbar#11 (CONFLICTING): not mergeable
            FAILED appifysheets/deskbar#12 (CONFLICTING): not mergeable
            FAILED appifysheets/deskbar#13 (BLOCKED): required check
            """;

        var handOff = MergeLoop.HandOff(output, [open, closed]);

        Assert.Contains($"its task: {open.Id} \"Fix the bar\"", handOff);
        Assert.Contains($"its task {closed.Id} \"Old work\" is closed: file a new task for it", handOff);
        Assert.Contains("no task has it: file a new task for it (https://github.com/appifysheets/deskbar/pull/13)", handOff);
        Assert.Contains("Never merge, rebase or push anything yourself.", handOff);
    }
}
