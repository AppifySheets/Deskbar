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

    // Deskbar task 20813a7f: the iam.ge loop merged Deskbar's pull requests because one iam.ge task once had a Deskbar pull
    // request. A repository goes to the project whose tasks have the most pull requests in it, counted per task; one only
    // this project works in stays its own.
    [Fact]
    public void A_project_loops_only_over_the_repositories_it_owns()
    {
        var deskbarSpace = Guid.NewGuid();
        var iamSpace = Guid.NewGuid();
        var deskbar = new TaskProject(Guid.NewGuid(), "Deskbar", [deskbarSpace]);
        var iam = new TaskProject(Guid.NewGuid(), "iam.ge", [iamSpace]);
        TaskItem In(Guid space, string title, params PullRequestLink[] prs) => Task(title, prs) with { WorkspaceId = space };
        var board = new TaskBoard(
        [
            In(deskbarSpace, "bar 1", new PullRequestLink("AppifySheets", "Deskbar", 1)),
            In(deskbarSpace, "bar 2", new PullRequestLink("AppifySheets", "Deskbar", 2)),
            // Many pull requests in one task count once: this task alone does not outweigh the two Deskbar tasks above.
            In(iamSpace, "connector", new PullRequestLink("AppifySheets", "Deskbar", 3), new PullRequestLink("AppifySheets", "Deskbar", 4),
                new PullRequestLink("AppifySheets", "Deskbar", 5), new PullRequestLink("AppifySheets", "iam.ge", 6)),
            In(iamSpace, "portal", new PullRequestLink("AppifySheets", "personalized-health", 7)),
        ]);

        Assert.Equal(["appifysheets/iam.ge", "appifysheets/personalized-health"], MergeLoop.Repositories(board, [deskbar, iam], iam));
        Assert.Equal(["appifysheets/deskbar"], MergeLoop.Repositories(board, [deskbar, iam], deskbar));
    }

    // A tie keeps the repository in every tied project: neither loses a repository it works in as much as the other.
    [Fact]
    public void A_tie_keeps_the_repository_in_both_projects()
    {
        var a = new TaskProject(Guid.NewGuid(), "A", [Guid.NewGuid()]);
        var b = new TaskProject(Guid.NewGuid(), "B", [Guid.NewGuid()]);
        var board = new TaskBoard(
        [
            Task("a", new PullRequestLink("AppifySheets", "shared", 1)) with { WorkspaceId = a.Workspaces[0] },
            Task("b", new PullRequestLink("AppifySheets", "shared", 2)) with { WorkspaceId = b.Workspaces[0] },
        ]);

        Assert.Equal(["appifysheets/shared"], MergeLoop.Repositories(board, [a, b], a));
        Assert.Equal(["appifysheets/shared"], MergeLoop.Repositories(board, [a, b], b));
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

    // Deskbar-reports #172: Deskbar is asked before every merge, inside the loop, since main can go red while it runs.
    [Fact]
    public void The_script_asks_whether_a_red_main_holds_each_pull_request_before_merging_it()
    {
        var script = MergeLoop.Script(["appifysheets/deskbar"]).ReplaceLineEndings("\n");
        var asks = script.IndexOf("task red-main holds \"$repo#$n\"", StringComparison.Ordinal);

        Assert.InRange(asks, script.IndexOf("for n in $numbers", StringComparison.Ordinal), script.IndexOf("gh pr merge", StringComparison.Ordinal));
        Assert.Contains("echo \"HELD $repo#$n: ", script);
        // A run that held any is not finished: exit 0 would close its block, and the held ones need it again.
        Assert.EndsWith("[ \"$failed\" -eq 0 ] && [ \"$held\" -eq 0 ]", script);
    }

    // The assistant tells the user about the red main; it sends nothing to the held pull requests' own tasks.
    [Fact]
    public void Held_pull_requests_are_told_to_the_user_and_not_handed_to_their_tasks()
    {
        var held = Task("Held work", new PullRequestLink("AppifySheets", "Deskbar", 12));
        const string output = "HELD appifysheets/deskbar#12: main is red: Build failed\nmerged 0, failed 0, held 1";

        var handOff = MergeLoop.HandOff(output, [held]);

        Assert.Empty(MergeLoop.Failures(output));
        Assert.Contains("Do not hand those to their tasks", handOff);
        Assert.DoesNotContain(held.Id.ToString(), handOff);
        // With a failure beside it, both parts are there.
        var both = MergeLoop.HandOff($"{output}\nFAILED appifysheets/deskbar#13 (CONFLICTING): no", [held]);
        Assert.Contains("FAILED appifysheets/deskbar#13", both);
        Assert.Contains("Do not hand those to their tasks", both);
    }

    const string Guarded = "appifysheets/personalized-health";

    // Deskbar-reports #194: only personalized-health's pull requests need their check green; every other loop is unchanged.
    [Fact]
    public void The_script_checks_the_tests_only_where_a_repository_requires_them()
    {
        var plain = MergeLoop.Script(["appifysheets/deskbar"]);
        Assert.DoesNotContain("gh pr checks", plain);
        Assert.DoesNotContain("--match-head-commit", plain);
        Assert.Contains("--rebase 2>&1", plain);

        var script = MergeLoop.Script(["appifysheets/deskbar", Guarded]).ReplaceLineEndings("\n");
        var checks = script.IndexOf("gh pr checks", StringComparison.Ordinal);
        Assert.Contains($"if [ \"$repo\" = \"{Guarded}\" ]; then", script);
        // The commit is read before its check, and both before the merge, which takes only that commit.
        Assert.InRange(checks, script.IndexOf("headRefOid", StringComparison.Ordinal), script.IndexOf("gh pr merge", StringComparison.Ordinal));
        Assert.Contains("--rebase \"${match[@]}\"", script);
        Assert.Contains("merges only when its \"Tests passed\" check is green", MergeLoop.Message("iam.ge", [Guarded]));
        Assert.DoesNotContain("Tests passed", MergeLoop.Message("Deskbar", ["appifysheets/deskbar"]));
    }

    // A red or absent check goes to the pull request's own task; one still running or unreadable only to the user.
    [Fact]
    public void Only_a_red_or_absent_check_is_handed_to_its_task()
    {
        TaskItem Of(int number) => Task($"Work {number}", new PullRequestLink("AppifySheets", "personalized-health", number));
        var (red, absent, running, unread) = (Of(1), Of(2), Of(3), Of(4));
        var output = $"""
            HELD {Guarded}#1: its "Tests passed" check is red
            HELD {Guarded}#2: its "Tests passed" check never ran, or was cancelled or skipped
            HELD {Guarded}#3: its "Tests passed" check is still running
            HELD {Guarded}#4: its "Tests passed" check could not be read: HTTP 502
            merged 0, failed 0, held 4
            """;

        var handOff = MergeLoop.HandOff(output, [red, absent, running, unread]);

        Assert.Contains(red.Id.ToString(), handOff);
        Assert.Contains(absent.Id.ToString(), handOff);
        Assert.DoesNotContain(running.Id.ToString(), handOff);
        Assert.DoesNotContain(unread.Id.ToString(), handOff);
        Assert.Contains($"HELD {Guarded}#3", handOff);
        // No main is red here, so nothing is said about one.
        Assert.False(MergeLoop.HeldAny(output));
        Assert.DoesNotContain("main is red", handOff);
        Assert.True(MergeLoop.HeldAny($"{output}\nHELD {Guarded}#5: main is red: Build failed"));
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
