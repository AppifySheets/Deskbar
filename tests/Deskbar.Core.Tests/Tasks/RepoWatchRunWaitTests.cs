using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;

namespace Deskbar.Core.Tests.Tasks;

// What a task's page says its session waits for while Deskbar follows the runs on its merge (task 6467ebcd,
// RepoWatch.RunWaitOf), in place of "Claude is idle". The runs reach the memory through Follow, as in the app.
public sealed class RepoWatchRunWaitTests
{
    static readonly DateTimeOffset Since = new(2026, 12, 5, 7, 11, 0, TimeSpan.Zero);
    static readonly PullRequestLink Pr = new("AppifySheets", "personalized-health", 709);
    static readonly PullRequestLink Other = new("AppifySheets", "personalized-health", 710);
    static readonly Guid TaskId = Guid.NewGuid();
    static readonly FollowedMerge Merge = new(TaskId, Pr, "abc1234", Since);

    static RepoWatchState Following(params FollowedMerge[] merges) => RepoWatchState.Empty with { Following = merges };

    static RunFacts Running(string name) => new(name, $"https://x/{name}", false, "");

    static RunFacts Done(string name) => new(name, $"https://x/{name}", true, "success");

    // One look at the merge's runs, a few minutes in, as RepoWatchPoll gives them.
    static RepoWatchState Looked(RepoWatchState state, FollowedMerge merge, params RunFacts[] runs) =>
        RepoWatch.Follow(state, merge, runs, Since.AddMinutes(3)).State;

    [Fact]
    public void NoFollowIsNoWait() =>
        Assert.Equal(Maybe<RunWait>.None, RepoWatch.RunWaitOf(Following(Merge), Guid.NewGuid()));

    [Fact]
    public void BeforeAnyRunIsSeenItSaysCi()
    {
        var wait = RepoWatch.RunWaitOf(Following(Merge), TaskId).Value;

        Assert.Equal("Waits for CI on the merge of personalized-health PR #709", wait.Words);
        Assert.False(wait.Run.HasValue);
    }

    [Fact]
    public void ARunningRunIsNamedAndLinked()
    {
        var state = Looked(Following(Merge), Merge, Done("Lint"), Running("Build"));

        var wait = RepoWatch.RunWaitOf(state, TaskId).Value;

        Assert.Equal("Waits for Build on the merge of personalized-health PR #709", wait.Words);
        Assert.Equal("https://x/Build", wait.Run.Value.Url);
    }

    [Fact]
    public void SeveralRunningRunsAreNamedInASentence()
    {
        var state = Looked(Following(Merge), Merge, Running("Build"), Running("Release"), Running("Docs"));

        Assert.Equal("Waits for Build, Release and Docs on the merge of personalized-health PR #709", RepoWatch.RunWaitOf(state, TaskId).Value.Words);
    }

    [Fact]
    public void TwoFollowedMergesOfOneTaskAreBothNamed()
    {
        var second = new FollowedMerge(TaskId, Other, "def5678", Since);

        Assert.Equal("Waits for CI on the merge of personalized-health PR #709 and personalized-health PR #710",
            RepoWatch.RunWaitOf(Following(Merge, second), TaskId).Value.Words);
    }

    // The follow ends when every run finished; the wait goes with it, and so do the runs it saw.
    [Fact]
    public void TheWaitEndsWithTheFollow()
    {
        var watching = Looked(Following(Merge), Merge, Running("Build"));
        var ended = Looked(watching, Merge, Done("Build"));

        Assert.Empty(ended.Following);
        Assert.Empty(ended.RunsSeen);
        Assert.Equal(Maybe<RunWait>.None, RepoWatch.RunWaitOf(ended, TaskId));
    }

    // Another task following the same pull request's merge has runs of its own in the memory, not this task's.
    [Fact]
    public void RunsAreKeptPerTask()
    {
        var otherTask = new FollowedMerge(Guid.NewGuid(), Pr, "abc1234", Since);
        var state = Looked(Following(Merge, otherTask), otherTask, Running("Build"));

        Assert.Equal("Waits for CI on the merge of personalized-health PR #709", RepoWatch.RunWaitOf(state, TaskId).Value.Words);
        Assert.Equal("Waits for Build on the merge of personalized-health PR #709", RepoWatch.RunWaitOf(state, otherTask.TaskId).Value.Words);
    }
}
