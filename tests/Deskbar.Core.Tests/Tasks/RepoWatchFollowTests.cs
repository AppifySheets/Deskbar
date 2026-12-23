using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;

namespace Deskbar.Core.Tests.Tasks;

// Following a merge commit's runs (Deskbar task c8e6967d): the rules in RepoWatch.Follow, with runs given as values.
public sealed class RepoWatchFollowTests
{
    static readonly DateTimeOffset Since = new(2026, 11, 27, 10, 0, 0, TimeSpan.Zero);
    static readonly PullRequestLink Pr = new("AppifySheets", "Deskbar", 7);
    static readonly Guid TaskId = Guid.NewGuid();
    static readonly FollowedMerge Merge = new(TaskId, Pr, "abc1234", Since);

    static RepoWatchState Following => RepoWatchState.Empty with { Following = [Merge] };

    static RunFacts Done(string name, string conclusion) => new(name, $"https://x/{name}", true, conclusion);

    static readonly RunFacts Running = new("Deploy", "https://x/Deploy", false, "");

    static FollowStep Follow(IReadOnlyList<RunFacts> runs, TimeSpan after) =>
        RepoWatch.Follow(Following, Merge, runs, Since + after);

    // A PULL REQUEST'S OWN RUN IS NOT THE MERGE'S (Deskbar-reports #192): when the merge commit is the pull request's own
    // head, gh lists the pull request's run on it too. Its failure says nothing of main, so the follow goes on with
    // main's runs, and it is neither waited for nor taken for a run a newer merge cancelled.
    [Theory]
    [InlineData("pull_request")]
    [InlineData("pull_request_target")]
    public void ThePullRequestsOwnRunIsNotFollowed(string pullRequestEvent)
    {
        RunFacts Pull(string conclusion, bool finished = true) =>
            new("Pull request tests", "https://x/pr", finished, conclusion) { Event = pullRequestEvent };
        var build = Done("Build", "success") with { Event = "push" };

        var goesOn = Follow([Pull("failure"), Running], TimeSpan.FromMinutes(5));
        Assert.Single(goesOn.State.Following);
        Assert.Empty(goesOn.Nudges);
        Assert.Empty(goesOn.Red);
        Assert.Empty(goesOn.State.Breakers);

        // Failed or still running, it does not hold the end back, and the end does not name it.
        Assert.All([Pull("failure"), Pull("", finished: false)], pull =>
        {
            var done = Follow([pull, build], TimeSpan.FromMinutes(5));
            Assert.Empty(done.Red);
            var text = Assert.Single(done.Nudges).Text;
            Assert.Contains("Build (", text);
            Assert.DoesNotContain("Pull request tests", text);
        });

        // Alone, main's own runs may just not have started: the ten minutes count as for no runs at all.
        Assert.Single(Follow([Pull("success")], TimeSpan.FromMinutes(5)).State.Following);
        Assert.Contains("no workflow runs started", Assert.Single(Follow([Pull("success")], TimeSpan.FromMinutes(10)).Nudges).Text);

        Assert.Empty(RepoWatch.Superseded([Pull("cancelled"), build]));
    }

    // Review finding on task c8e6967d: a follow whose runs look keeps failing still ends after three hours.
    [Fact]
    public void GiveUpEndsTheFollowAfterThreeHoursAndNotBefore()
    {
        var early = RepoWatch.GiveUp(Following, Merge, Since.AddHours(3).AddSeconds(-1));
        Assert.Single(early.State.Following);
        Assert.Empty(early.Nudges);
        Assert.Empty(early.Red);

        var late = RepoWatch.GiveUp(Following, Merge, Since.AddHours(3));
        Assert.Empty(late.State.Following);
        Assert.Contains("after 3 hours", Assert.Single(late.Nudges).Text);
        Assert.Equal(TaskId, late.Nudges[0].TaskId);
    }

    // REPORT #163 (task dc47def0): a give-up on a red main woke every waiting session to learn that main is red. Now it
    // ends quietly and leaves the task on the red main's waiting list, whose green nudge is its one wake.
    static readonly FollowedMerge OnMain = Merge with { Base = "main" };

    static RepoWatchState RedUnder(Func<RedMain, RedMain> shape) =>
        RepoWatchState.Empty with
        {
            Following = [OnMain],
            RedMains = new Dictionary<string, RedMain>
            {
                ["appifysheets/deskbar"] = shape(new RedMain("main", "def456", ["Build"], "https://x/Build", Since.AddMinutes(-30))),
            },
        };

    static RedMain RedOf(FollowStep step) => step.State.RedMains["appifysheets/deskbar"];

    [Fact]
    public void GiveUpOnARedMainEndsQuietlyAndPutsTheMergeOnTheWaitingList()
    {
        // Nobody owns the fix yet, so ReleaseBlocked told nobody: the give-up still wakes nobody.
        var step = RepoWatch.GiveUp(RedUnder(red => red), OnMain, Since.AddHours(3));

        Assert.Empty(step.State.Following);
        Assert.Empty(step.Nudges);
        Assert.Empty(step.Red);
        var waiter = Assert.Single(RedOf(step).Told);
        Assert.Equal(new StoodDown(TaskId, Pr) { Merged = true }, waiter);
    }

    [Fact]
    public void GiveUpOnARedMainBeforeItsLimitChangesNothing()
    {
        var state = RedUnder(red => red);

        var step = RepoWatch.GiveUp(state, OnMain, Since.AddHours(3).AddSeconds(-1));

        Assert.Same(state, step.State);
        Assert.Empty(step.Nudges);
    }

    [Fact]
    public void GiveUpOnARedMainThatToldTheTaskAddsNoSecondEntry()
    {
        // Told about the pull request while it was open: marked merged, so the green nudge says carry on, not rerun checks.
        var step = RepoWatch.GiveUp(RedUnder(red => red with { Owner = Guid.NewGuid(), Told = [new StoodDown(TaskId, Pr)] }), OnMain, Since.AddHours(3));

        Assert.Empty(step.Nudges);
        Assert.True(Assert.Single(RedOf(step).Told).Merged);
    }

    [Fact]
    public void GiveUpOnARedMainTheTaskFixesLeavesTheWaitingListAlone()
    {
        var owner = RepoWatch.GiveUp(RedUnder(red => red with { Owner = TaskId }), OnMain, Since.AddHours(3));
        var sharer = RepoWatch.GiveUp(RedUnder(red => red with { Owner = Guid.NewGuid(), Sharers = [TaskId] }), OnMain, Since.AddHours(3));

        Assert.All(new[] { owner, sharer }, step =>
        {
            Assert.Empty(step.State.Following);
            Assert.Empty(step.Nudges);
            Assert.Empty(RedOf(step).Told);
        });
    }

    [Fact]
    public void GiveUpOnARedMainPutsTheAwaitedCulpritOnTheWaitingList()
    {
        // GreenNudges never tells Awaits, so without the list a green before its snooze ends would leave it untold.
        var step = RepoWatch.GiveUp(RedUnder(red => red with { Awaits = TaskId }), OnMain, Since.AddHours(3));

        Assert.Empty(step.Nudges);
        Assert.Equal(TaskId, Assert.Single(RedOf(step).Told).TaskId);
    }

    [Fact]
    public void GiveUpWithTheRedMainOnAnotherBranchIsTheUsualThreeHours()
    {
        var onRelease = OnMain with { Base = "release" };

        var step = RepoWatch.GiveUp(RedUnder(red => red) with { Following = [onRelease] }, onRelease, Since.AddHours(3));

        Assert.Empty(step.State.Following);
        Assert.Contains("after 3 hours", Assert.Single(step.Nudges).Text);
        Assert.Empty(RedOf(step).Told);
    }

    [Fact]
    public void RedRunEndsFollowAndReportsIt()
    {
        var step = Follow([Done("Build", "failure"), Running], TimeSpan.FromMinutes(3));

        Assert.Empty(step.State.Following);
        var red = Assert.Single(step.Red);
        Assert.Equal(new RedRun(TaskId, "AppifySheets/Deskbar", "Build", "https://x/Build", Since.AddMinutes(3)), red);
        var nudge = Assert.Single(step.Nudges);
        Assert.Equal(TaskId, nudge.TaskId);
        Assert.Contains("Build failed on the merge commit of Deskbar PR #7: https://x/Build", nudge.Text);
    }

    [Fact]
    public void AllGreenNudgesOnce()
    {
        var step = Follow([Done("Build", "success"), Done("Release", "success")], TimeSpan.FromMinutes(5));

        Assert.Empty(step.State.Following);
        Assert.Empty(step.Red);
        var nudge = Assert.Single(step.Nudges);
        Assert.Contains("Build (success), Release (success)", nudge.Text);
        Assert.Contains("released, deployed, done", nudge.Text);
    }

    // Review focus 1: release.yml cancels an older build when a newer merge lands; that is not a failure. Since Deskbar
    // task 08bafb3c it does not end the follow either: the run that took over carries the merge's commit, so the session
    // is told when THAT run finishes (the tests below).
    [Fact]
    public void CancelledIsNotRed()
    {
        var step = Follow([Done("Release", "cancelled")], TimeSpan.FromMinutes(5));

        Assert.Empty(step.Red);
        Assert.Empty(step.Nudges);
        Assert.Single(step.State.Following);
    }

    // A RUN A NEWER MERGE CANCELLED (Deskbar task 08bafb3c, seen on PR 792): the follow goes on to the run that took over.

    static readonly DateTimeOffset Pushed = Since.AddSeconds(-20);

    // A run of one workflow on push, started `after` the merge's own push, with its own link.
    static RunFacts Release(string id, TimeSpan after, bool finished, string conclusion) =>
        new("Release", $"https://x/Release/{id}", finished, conclusion) { CreatedAt = Pushed + after, Event = "push" };

    static readonly RunFacts OwnCancelled = Release("own", TimeSpan.Zero, true, "cancelled");

    static readonly RunFacts StoreSkipped = Done("Store submission", "skipped");

    static FollowStep FollowLater(IReadOnlyList<RunFacts> later, TimeSpan after) =>
        RepoWatch.Follow(Following, Merge, [OwnCancelled, StoreSkipped], Since + after, later: later);

    [Fact]
    public void SupersededNamesTheCancelledRunsOnceAllFinishedAndNoneFailed()
    {
        Assert.Equal([OwnCancelled], RepoWatch.Superseded([OwnCancelled, StoreSkipped]));
        Assert.Empty(RepoWatch.Superseded([OwnCancelled, Running]));
        Assert.Empty(RepoWatch.Superseded([OwnCancelled, Done("Build", "failure")]));
        Assert.Empty(RepoWatch.Superseded([Done("Build", "success")]));
        Assert.Empty(RepoWatch.Superseded([]));
    }

    [Fact]
    public void NoLaterRunYetKeepsFollowing()
    {
        var step = FollowLater([OwnCancelled], TimeSpan.FromMinutes(5));

        Assert.Empty(step.Nudges);
        Assert.Empty(step.Red);
        Assert.Single(step.State.Following);
    }

    [Fact]
    public void ALaterRunStillRunningKeepsFollowingAndIsTheRunWaitedFor()
    {
        var newer = Release("newer", TimeSpan.FromMinutes(1), false, "");
        var step = FollowLater([newer, OwnCancelled], TimeSpan.FromMinutes(5));

        Assert.Empty(step.Nudges);
        var wait = RepoWatch.RunWaitOf(step.State, TaskId).Value;
        Assert.Equal("Waits for Release on the merge of Deskbar PR #7", wait.Words);
        Assert.Equal(newer.Url, wait.Run.Value.Url);
    }

    [Fact]
    public void TheLaterRunFinishingEndsTheFollowWithItsLink()
    {
        var newer = Release("newer", TimeSpan.FromMinutes(1), true, "success");
        var step = FollowLater([newer, OwnCancelled], TimeSpan.FromMinutes(20));

        Assert.Empty(step.State.Following);
        Assert.Empty(step.Red);
        var text = Assert.Single(step.Nudges).Text;
        Assert.Contains("Release (cancelled, a newer run took over), Store submission (skipped).", text);
        Assert.Contains("The Release run that took over carries this merge's commit and finished: success, https://x/Release/newer.", text);
        Assert.Contains("released, deployed, done", text);
    }

    // A burst of three merges: the second one's run was cancelled too, so the third one's carries this commit.
    [Fact]
    public void ALaterRunCancelledInTurnHandsOnToTheNextOne()
    {
        var second = Release("second", TimeSpan.FromMinutes(1), true, "cancelled");
        var third = Release("third", TimeSpan.FromMinutes(2), true, "success");
        var step = FollowLater([third, second, OwnCancelled], TimeSpan.FromMinutes(20));

        Assert.Contains("https://x/Release/third", Assert.Single(step.Nudges).Text);
        Assert.DoesNotContain("https://x/Release/second", step.Nudges[0].Text);
    }

    [Fact]
    public void ALaterRunThatFailedIsRedForThisMergeToo()
    {
        var newer = Release("newer", TimeSpan.FromMinutes(1), true, "failure");
        var step = FollowLater([newer, OwnCancelled], TimeSpan.FromMinutes(20));

        Assert.Empty(step.State.Following);
        Assert.Equal(new RedRun(TaskId, "AppifySheets/Deskbar", "Release", newer.Url, Since.AddMinutes(20)), Assert.Single(step.Red));
        Assert.Contains("was cancelled by a newer merge", Assert.Single(step.Nudges).Text);
        Assert.Contains(newer.Url, step.Nudges[0].Text);
    }

    // Only a run started after the cancelled one, by the same event, carries its commit: an older run, a hand-started
    // one (workflow_dispatch) and another workflow's do not.
    [Fact]
    public void OlderRunsOtherEventsAndOtherWorkflowsDoNotCount()
    {
        var older = Release("older", TimeSpan.FromMinutes(-5), true, "success");
        var dispatched = Release("dispatched", TimeSpan.FromMinutes(1), true, "success") with { Event = "workflow_dispatch" };
        var build = new RunFacts("Build", "https://x/Build/1", true, "success") { CreatedAt = Pushed.AddMinutes(1), Event = "push" };
        var step = FollowLater([older, dispatched, build, OwnCancelled], TimeSpan.FromMinutes(20));

        Assert.Empty(step.Nudges);
        Assert.Single(step.State.Following);
    }

    // Review findings: gh gives whole seconds, so a push in the same second still takes over; a cancelled run with no start
    // time finds no successor (gh's list holds older runs too, and the oldest of those is no successor).
    [Fact]
    public void ARunInTheSameSecondTakesOverAndNoStartTimeFindsNone()
    {
        var sameSecond = Release("same", TimeSpan.Zero, true, "success");
        Assert.Contains(sameSecond.Url, Assert.Single(FollowLater([sameSecond, OwnCancelled], TimeSpan.FromMinutes(20)).Nudges).Text);

        var undated = OwnCancelled with { CreatedAt = null };
        var step = RepoWatch.Follow(Following, Merge, [undated], Since.AddMinutes(20),
            later: [Release("older", TimeSpan.FromMinutes(-5), true, "success"), sameSecond]);
        Assert.Empty(step.Nudges);
        Assert.Single(step.State.Following);
    }

    // Three hours still end a follow whose run never got a successor.
    [Fact]
    public void AFollowWaitingForALaterRunStillEndsAfterThreeHours()
    {
        var step = FollowLater([OwnCancelled], TimeSpan.FromHours(3));

        Assert.Empty(step.State.Following);
        Assert.Contains("after 3 hours", Assert.Single(step.Nudges).Text);
    }

    [Fact]
    public void RunningRunsWait()
    {
        var step = Follow([Done("Build", "success"), Running], TimeSpan.FromMinutes(30));

        Assert.Single(step.State.Following);
        Assert.Empty(step.Nudges);
        Assert.Empty(step.Red);
    }

    [Fact]
    public void NoRunsAfterTenMinutes()
    {
        var step = Follow([], TimeSpan.FromMinutes(10));

        Assert.Empty(step.State.Following);
        Assert.Contains("no workflow runs started", Assert.Single(step.Nudges).Text);
    }

    [Fact]
    public void NoRunsBeforeTenMinutesWaits()
    {
        var step = Follow([], TimeSpan.FromMinutes(9));

        Assert.Single(step.State.Following);
        Assert.Empty(step.Nudges);
    }

    [Fact]
    public void GivesUpAfterThreeHours()
    {
        var step = Follow([Running], TimeSpan.FromHours(3));

        Assert.Empty(step.State.Following);
        Assert.Contains("after 3 hours", Assert.Single(step.Nudges).Text);
    }
}
